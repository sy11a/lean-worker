// The two actions of `status --watch` on v2 (spec T4; plan P3-10): interrupt the selected row's session (L4: the request
// V2Stop sends, POST /api/session/<id>/interrupt) and send it a message (K3: POST /api/session/<id>/synthetic with a
// msg_ id and delivery steer). No model is asked; the operator picks the row (up/down or k/j), presses i or m, types the
// message (m), and confirms with y; any other key at a confirmation cancels. The row's session is fixed when the action
// is chosen, so a redraw that moves the rows cannot change which session the confirmation acts on.
//   - The target is checked twice: at the choice (a row whose session is archived, or whose run's recorded session the
//     server shows as another run's, "session mismatch", is refused) and right before the call: GET /api/session/<id>,
//     and the call is refused as "target changed" when the session is archived or gone, or (a run's row) its
//     metadata.run is no longer the run id (K3: an archived session runs a synthetic message's turn and stays archived).
//   - The message id is made when the send is confirmed and kept per (session, text): a retry of the same text to the
//     same session after an unknown outcome reuses it (K2: the same id to the same session gives no second turn), also
//     after sends to other sessions in between. A retry that ends before its POST (its re-check failed or refused)
//     keeps the id; only a call with that id that answered drops it (N2).
//     Once the POST was sent, a timeout or a failure is "outcome unknown (msg_... may have landed)", never "failed".
//   - An interrupt carries no id (#267): after one whose outcome is unknown, the session's Busy time its re-check saw is
//     kept; a retry whose re-check shows another Busy is refused ("the session's turn changed since; choose again"), and the kept
//     time dropped, so choosing again interrupts the turn running now. An interrupt that answered drops it too.
//   - When the selected row goes away, no row is selected and i or m is refused until up/down selects one (#264 m10).
//   - q, or a stop signal (Ctrl+C is SIGINT on Unix), with an action in flight waits for its answer up to CallWait
//     ("q again to abandon"; a second signal abandons too); the final answer, or "outcome unknown" when abandoned, is
//     printed on the restored terminal (StatusWatch.Unified). The call's deadline is CallWait only: the signal does not
//     cut it (N1).
//
// Concurrency: keys are handled on the draw loop; the call itself runs on a task of its own (on a connection opened for
// it and closed after, bounded by CallWait), so a slow server never holds up the table; its answer is shown in the
// footer when it lands. One action runs at a time: a second one is refused while the first is in flight. Every text
// shown is cleaned (TerminalText); the typed message keeps printable characters only, at most MaxMessage of them.

using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace LeanWorker;

/// <summary>
/// The actions of one watch. <paramref name="over"/> ends a call still in flight once the watch is over: after its final
/// line was fixed (the quitting wait ended or was abandoned), or when the host's token ended the watch. A stop signal
/// does not cancel it (N1: the call's own deadline is CallWait; the watch waits for its answer as q does).
/// </summary>
internal sealed class WatchActions(Func<CancellationToken, Task<(IStatusServer? Server, string? Problem)>> open, CancellationToken over)
{
    /// <summary>
    /// The longest message typed.
    /// </summary>
    public const int MaxMessage = 2000;

    /// <summary>
    /// The longest an action's call may take, the connection included.
    /// </summary>
    public static readonly TimeSpan CallWait = TimeSpan.FromSeconds(20);

    /// <summary>
    /// The footer's key line while no prompt is open.
    /// </summary>
    public const string Keys = "keys: up/down select, i interrupt, m message, a acknowledge, q quit";

    private readonly object _gate = new();
    private Mode _mode = Mode.Browse;
    private string _typed = string.Empty;
    private Target? _target;
    private string? _answer;
    private bool _busy;
    private bool _quitting;
    private string? _inFlight;
    private string? _inFlightId;
    // N2: per (session, text), the id of a send whose outcome is unknown; kept until a call with that id settles it.
    private readonly Dictionary<(string Session, string Text), string> _unsettled = [];
    // #267: per session, the Busy time the re-check of an interrupt whose outcome is unknown saw; kept until an interrupt
    // of that session answers, or a retry finds another Busy (a new turn began since).
    private readonly Dictionary<string, double?> _interruptBusy = new(StringComparer.Ordinal);
    // #264 m10: the selected row went away; no row is selected until up/down picks one.
    private bool _selectionLost;
    private long _version;

    /// <summary>
    /// What a key did besides the actions' own work.
    /// </summary>
    internal enum Outcome
    {
        None,
        Quit,
        Acknowledge,
    }

    private enum Mode
    {
        Browse,
        ConfirmInterrupt,
        Typing,
        ConfirmSend,
    }

    /// <summary>
    /// The session an action acts on, as fixed at the choice: its id, how it is named, and the run id its
    /// <c>metadata.run</c> must hold (a run's row; null for a session's own row).
    /// </summary>
    private sealed record Target(string Session, string Shown, string? Run, string? Project);

    /// <summary>
    /// The key of the selected row (<see cref="StatusListing.RowKey"/>), kept across redraws; null: none yet.
    /// </summary>
    public string? Selected { get; private set; }

    /// <summary>
    /// Counts every change the footer shows (a prompt, an answer).
    /// </summary>
    public long Version => Interlocked.Read(ref _version);

    /// <summary>
    /// Whether an action's call is in flight.
    /// </summary>
    public bool InFlight
    {
        get
        {
            lock (_gate)
            {
                return _busy;
            }
        }
    }

    /// <summary>
    /// The last action's answer (null: none yet).
    /// </summary>
    public string? Answer
    {
        get
        {
            lock (_gate)
            {
                return _answer;
            }
        }
    }

    /// <summary>
    /// The index of the selected row in <paramref name="rows"/>: the first row before any was selected; -1 (none) once
    /// the selected row is gone, until up/down selects one again (#264 m10: a key pressed right after a redraw never
    /// lands on another row).
    /// </summary>
    public int IndexIn(IReadOnlyList<StatusRow> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        if (_selectionLost)
        {
            return -1;
        }

        int at = Selected is { } key ? IndexOf(rows, key) : -1;
        if (at < 0 && Selected is not null)
        {
            Selected = null;
            _selectionLost = true;
            return -1;
        }

        if (at < 0 && rows.Count > 0)
        {
            Selected = StatusListing.RowKey(rows[0]);
            at = 0;
        }

        return at;
    }

    /// <summary>
    /// The footer's answer when an action is asked for after the selected row went away (#264 m10).
    /// </summary>
    public const string NoSelection = "the selected row is gone; select a row (up/down) first";

    /// <summary>
    /// Whether the watch is quitting (q, or a stop signal, with an action in flight).
    /// </summary>
    public bool IsQuitting
    {
        get
        {
            lock (_gate)
            {
                return _quitting;
            }
        }
    }

    private static int IndexOf(IReadOnlyList<StatusRow> rows, string key)
    {
        for (int i = 0; i < rows.Count; i++)
        {
            if (string.Equals(StatusListing.RowKey(rows[i]), key, StringComparison.Ordinal))
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>
    /// One key, with the rows as last drawn.
    /// </summary>
    public Outcome Key(ConsoleKeyInfo key, IReadOnlyList<StatusRow> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        Mode mode;
        lock (_gate)
        {
            mode = _mode;
        }

        Outcome outcome = mode switch
        {
            Mode.Browse => Browse(key, rows),
            Mode.Typing => Type(key),
            _ => Confirm(key, mode),
        };
        Bump();
        return outcome;
    }

    /// <summary>
    /// The watch is quitting with an action in flight: the footer says it waits for the answer, q again abandons it.
    /// </summary>
    public void Quitting()
    {
        lock (_gate)
        {
            _quitting = true;
            _mode = Mode.Browse;
        }

        Bump();
    }

    /// <summary>
    /// The line printed on the restored terminal when the watch ends: the answer of an action that ended while the
    /// watch was quitting, or "outcome unknown" for one still in flight (abandoned); null when no action was waited for.
    /// </summary>
    public string? FinalLine()
    {
        lock (_gate)
        {
            if (_busy)
            {
                return "outcome unknown" + (_inFlightId is { } id ? " (" + id + " may have landed)" : string.Empty) + ": " + (_inFlight ?? "the action")
                       + " was abandoned before it answered";
            }

            return _quitting ? _answer : null;
        }
    }

    private Outcome Browse(ConsoleKeyInfo key, IReadOnlyList<StatusRow> rows)
    {
        if (StatusWatch.Quits(key))
        {
            return Outcome.Quit;
        }

        if (StatusWatch.Acknowledges(key))
        {
            return Outcome.Acknowledge;
        }

        int at = IndexIn(rows);
        int step = Step(key);
        if (step is not 0)
        {
            // From no selection (the selected row went away), up or down selects the first row.
            Select(rows, at < 0 ? 0 : at + step);
        }
        else if (key.KeyChar is 'i' or 'm' && at >= 0)
        {
            Choose(rows[at], key.KeyChar is 'i' ? Mode.ConfirmInterrupt : Mode.Typing);
        }
        else if (key.KeyChar is 'i' or 'm' && _selectionLost)
        {
            lock (_gate)
            {
                _answer = NoSelection;
            }

            Bump();
        }

        return Outcome.None;
    }

    // -1 for up (or k), 1 for down (or j), 0 for any other key.
    private static int Step(ConsoleKeyInfo key)
    {
        if (key.Key is ConsoleKey.UpArrow || key.KeyChar is 'k')
        {
            return -1;
        }

        return key.Key is ConsoleKey.DownArrow || key.KeyChar is 'j' ? 1 : 0;
    }

    private void Select(IReadOnlyList<StatusRow> rows, int at)
    {
        if (rows.Count is 0)
        {
            return;
        }

        Selected = StatusListing.RowKey(rows[Math.Clamp(at, 0, rows.Count - 1)]);
        _selectionLost = false;
    }

    /// <summary>
    /// Opens the prompt of an action on <paramref name="row"/>'s session, fixed now; a row without one, with an
    /// archived one, or whose run's recorded session is another run's (m9) is refused. The row's project (its
    /// answer's projectID) goes with the target: the action's fresh connection reads the re-check scoped with it.
    /// </summary>
    private void Choose(StatusRow row, Mode mode)
    {
        (string? session, string? run, string? project, string? refused) = TargetOf(row);
        lock (_gate)
        {
            if (session is null)
            {
                _answer = refused ?? "this row has no opencode 2 session to act on";
                return;
            }

            _target = new Target(session, UnifiedTable.Describe(row) + " session " + TerminalText.Clean(session, ServerSession.MaxId), run, project);
            _typed = string.Empty;
            _mode = mode;
        }
    }

    /// <summary>
    /// The session an action on <paramref name="row"/> acts on, the run id its metadata must name (a run's row), and
    /// the project its answer named (the re-check's header), or why the row is refused.
    /// </summary>
    private static (string? Session, string? Run, string? Project, string? Refused) TargetOf(StatusRow row)
    {
        if (row.Session is { } s)
        {
            return s.Archived ? (null, null, null, "session " + TerminalText.Clean(s.Id, ServerSession.MaxId) + " is archived and is not acted on (K3)") : (s.Id, null, s.Project, null);
        }

        if (row.Record is not null || row.Wake is not null || StatusMerge.SessionId(row) is not { } id)
        {
            return (null, null, null, null);
        }

        if (row.SessionMismatch)
        {
            return (null, null, null, StatusMerge.MismatchNote + ": the session run " + TerminalText.Clean(row.RunId, 64) + " recorded belongs to another run; not acted on");
        }

        return row.JoinedSession is { Archived: true }
            ? (null, null, null, "session " + TerminalText.Clean(id, ServerSession.MaxId) + " is archived and is not acted on (K3)")
            : (id, row.RunId, row.JoinedSession?.Project, null);
    }

    private Outcome Type(ConsoleKeyInfo key)
    {
        lock (_gate)
        {
            if (key.Key is ConsoleKey.Escape)
            {
                Cancel("message cancelled");
            }
            else if (key.Key is ConsoleKey.Enter)
            {
                _mode = _typed.Trim().Length > 0 ? Mode.ConfirmSend : Mode.Typing;
            }
            else if (key.Key is ConsoleKey.Backspace)
            {
                _typed = _typed.Length > 0 ? _typed[..^1] : _typed;
            }
            else if (!char.IsControl(key.KeyChar) && !TerminalText.Unsafe(key.KeyChar) && _typed.Length < MaxMessage)
            {
                _typed += key.KeyChar;
            }
        }

        return Outcome.None;
    }

    private Outcome Confirm(ConsoleKeyInfo key, Mode mode)
    {
        Target target;
        string text;
        string? messageId = null;
        lock (_gate)
        {
            if (key.KeyChar is not ('y' or 'Y') || _target is not { } t)
            {
                Cancel(mode is Mode.ConfirmSend ? "message not sent" : "interrupt not sent");
                return Outcome.None;
            }

            if (_busy)
            {
                Cancel("an action is still running; try again when it answered");
                return Outcome.None;
            }

            target = t;
            text = _typed;
            if (mode is Mode.ConfirmSend)
            {
                // The id is made now and kept with its session and text: a retry of an unsettled send reuses it (K2).
                messageId = _unsettled.TryGetValue((target.Session, text), out string? kept) ? kept : NewMessageId();
            }

            _busy = true;
            _mode = Mode.Browse;
            _inFlight = mode is Mode.ConfirmSend ? "the message to " + target.Shown : "the interrupt of " + target.Shown;
            _inFlightId = messageId;
            _answer = (mode is Mode.ConfirmSend ? "sending " + messageId + " to " : "interrupting ") + target.Shown + " ...";
        }

        _ = Task.Run(async () => await RunAsync(mode, target, text, messageId).ConfigureAwait(false), CancellationToken.None);
        return Outcome.None;
    }

    private void Cancel(string answer)
    {
        _mode = Mode.Browse;
        _target = null;
        _typed = string.Empty;
        _answer = answer;
    }

    /// <summary>
    /// The call of one action on a connection of its own: the target checked again, then the call; its answer (or why
    /// it was refused, or that its outcome is unknown) goes to the footer.
    /// </summary>
    private async Task RunAsync(Mode mode, Target target, string text, string? messageId)
    {
        string answer;
        Call call = new();
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(over);
        deadline.CancelAfter(CallWait);
        try
        {
            (IStatusServer? server, string? problem) = await open(deadline.Token).ConfigureAwait(false);
            if (server is null)
            {
                answer = "not sent: " + (problem ?? "no opencode 2 server");
            }
            else
            {
                using (server)
                {
                    answer = await CallAsync(server, mode, target, text, messageId, call, deadline.Token).ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
        {
            string why = deadline.IsCancellationRequested && !over.IsCancellationRequested ? "no answer in time" : ServerSource.Problem(ex);
            answer = call.Posted
                ? (mode is Mode.ConfirmSend ? "outcome unknown (" + messageId + " may have landed): " : "outcome unknown (the interrupt may have landed): ")
                  + why + "; " + target.Shown + (mode is Mode.ConfirmSend ? "; m with the same text retries with the same id" : string.Empty)
                : "not sent: " + why;
        }

        Settle(mode, target, text, messageId, call, answer);
        Bump();
    }

    /// <summary>
    /// The end of one call: what it leaves for a retry (a send's id, an interrupt's Busy time, #267) and its answer.
    /// </summary>
    private void Settle(Mode mode, Target target, string text, string? messageId, Call call, string answer)
    {
        lock (_gate)
        {
            if (mode is Mode.ConfirmSend)
            {
                // N2: a send that did not provably land keeps its id for a retry of the same text to the same session; a
                // call that ended before its POST (the re-check failed or refused, no connection) leaves a kept id as it
                // was, since the earlier POST may still have landed; only a call that answered settles it.
                if (call.Posted && !call.Done)
                {
                    _unsettled[(target.Session, text)] = messageId!;
                }
                else if (call.Done)
                {
                    _ = _unsettled.Remove((target.Session, text));
                }
            }
            else if (call.Posted && !call.Done)
            {
                // #267: an interrupt carries no id; the turn its first unknown attempt aimed at is told by the session's
                // Busy time at that attempt's re-check (the first one is kept).
                _ = _interruptBusy.TryAdd(target.Session, call.Busy);
            }
            else if (call.Done)
            {
                _ = _interruptBusy.Remove(target.Session);
            }

            _answer = answer;
            _busy = false;
            _inFlight = null;
            _inFlightId = null;
        }
    }

    /// <summary>
    /// The target checked again (M2), then the action's call; the answer for the footer.
    /// </summary>
    private async Task<string> CallAsync(IStatusServer server, Mode mode, Target target, string text, string? messageId, Call call, CancellationToken token)
    {
        (string? changed, ServerSession? session) = await RecheckAsync(server, target, token).ConfigureAwait(false);
        if (changed is not null || session is null)
        {
            return "not sent: target changed (" + (changed ?? "the server's answer for the session could not be used") + ")";
        }

        if (mode is Mode.ConfirmSend)
        {
            return await SendAsync(server, target, text, messageId!, call, token).ConfigureAwait(false);
        }

        if (TurnMoved(target.Session, session.Busy))
        {
            return "not sent: the session's turn changed since; choose again";
        }

        call.Busy = session.Busy;
        return await InterruptAsync(server, target, call, token).ConfigureAwait(false);
    }

    /// <summary>
    /// #267: whether a retried interrupt of <paramref name="session"/> would hit a later turn: an earlier attempt's outcome
    /// is unknown and the re-check now shows another <c>Busy</c> time. The kept time is dropped then, so choosing again
    /// interrupts the turn running now.
    /// </summary>
    private bool TurnMoved(string session, double? busy)
    {
        lock (_gate)
        {
            if (!_interruptBusy.TryGetValue(session, out double? kept) || kept == busy)
            {
                return false;
            }

            _ = _interruptBusy.Remove(session);
            return true;
        }
    }

    /// <summary>
    /// Whether a call's request was sent (after it, a failure leaves the outcome unknown) and whether it answered; for an
    /// interrupt, the session's <c>Busy</c> time its re-check saw (#267).
    /// </summary>
    private sealed class Call
    {
        public bool Posted { get; set; }

        public bool Done { get; set; }

        public double? Busy { get; set; }
    }

    /// <summary>
    /// <c>GET /api/session/&lt;id&gt;</c> right before the call (M2), scoped by the target's project seeded first (its
    /// row's answer named it, and the action's fresh connection learned nothing): why the target changed (gone,
    /// archived, another run's, an answer that cannot be used), or null with the session as the server shows it when
    /// it still holds.
    /// </summary>
    private static async Task<(string? Changed, ServerSession? Session)> RecheckAsync(IStatusServer server, Target target, CancellationToken token)
    {
        server.Seed(target.Session, target.Project);
        JsonNode? answer = await server.GetAsync("/api/session/" + Uri.EscapeDataString(target.Session), "GET /api/session/<id>", token).ConfigureAwait(false);
        if (answer is null)
        {
            return ("the server no longer knows the session", null);
        }

        if (ServerSession.Read(answer["data"]) is not { } s || !string.Equals(s.Id, target.Session, StringComparison.Ordinal))
        {
            return ("the server's answer for the session could not be used", null);
        }

        if (s.Archived)
        {
            return ("the session is archived", null);
        }

        return target.Run is { } run && !string.Equals(s.Run, run, StringComparison.Ordinal)
            ? (StatusMerge.MismatchNote + ": the session is no longer run " + TerminalText.Clean(run, 64) + "'s", null)
            : (null, s);
    }

    private static async Task<string> InterruptAsync(IStatusServer server, Target target, Call call, CancellationToken token)
    {
        call.Posted = true;
        bool interrupted = await server.InterruptAsync(target.Session, token).ConfigureAwait(false);
        call.Done = true;
        return interrupted ? "interrupted " + target.Shown : "nothing was running in " + target.Shown + " (interrupted: false)";
    }

    private static async Task<string> SendAsync(IStatusServer server, Target target, string text, string id, Call call, CancellationToken token)
    {
        call.Posted = true;
        await server.SteerAsync(target.Session, id, text, token).ConfigureAwait(false);
        call.Done = true;
        return "message " + id + " sent to " + target.Shown;
    }

    /// <summary>
    /// A fresh message id (K3's form): <c>msg_lw</c> and 24 random hex digits, never a wake's (those are a hash).
    /// </summary>
    internal static string NewMessageId() => SessionMeta.MessageIdPrefix + RandomNumberGenerator.GetHexString(24, lowercase: true);

    /// <summary>
    /// The footer: the open prompt or the keys, then the last answer.
    /// </summary>
    public List<string> Footer()
    {
        lock (_gate)
        {
            string shown = _target?.Shown ?? string.Empty;
            string prompt = _mode switch
            {
                _ when _quitting => "quitting: waiting up to " + ((int)CallWait.TotalSeconds).ToString(System.Globalization.CultureInfo.InvariantCulture)
                                    + " s for the answer of the action in flight; q again to abandon it",
                Mode.ConfirmInterrupt => "interrupt " + shown + "? y to confirm, any other key cancels",
                // The end of a long message stays in view (the frame cuts a line at its width).
                Mode.Typing => "message (Enter to finish, Esc cancels): " + TerminalText.Clean(_typed.Length > 60 ? "..." + _typed[^60..] : _typed, MaxMessage) + "_",
                Mode.ConfirmSend => "send " + _typed.Length.ToString(System.Globalization.CultureInfo.InvariantCulture) + " characters to " + shown + "? y to confirm, any other key cancels",
                _ => Keys,
            };
            return _answer is { } answer ? [prompt, answer] : [prompt];
        }
    }

    private void Bump() => _ = Interlocked.Increment(ref _version);
}
