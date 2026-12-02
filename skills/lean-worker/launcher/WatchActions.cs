// The two actions of `status --watch` on v2 (spec T4; plan P3-10): interrupt the selected row's session (L4: the request
// V2Stop sends, POST /api/session/<id>/interrupt) and send it a message (K3: POST /api/session/<id>/synthetic with a
// fresh msg_ id and delivery steer). No model is asked; the operator picks the row (up/down or k/j), presses i or m,
// types the message (m), and confirms with y; any other key at a confirmation cancels. The row's session is fixed
// when the action is chosen, so a redraw that moves the rows cannot change which session the confirmation acts on.
//
// Concurrency: keys are handled on the draw loop; the call itself runs on a task of its own (on a connection opened for
// it and closed after, bounded by CallWait), so a slow server never holds up the table; its answer is shown in the
// footer when it lands. One action runs at a time: a second one is refused while the first is in flight. Every text
// shown is cleaned (TerminalText); the typed message keeps printable characters only, at most MaxMessage of them.

using System.Security.Cryptography;

namespace LeanWorker;

internal sealed class WatchActions(Func<CancellationToken, Task<(IStatusServer? Server, string? Problem)>> open, CancellationToken stop)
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
    private (string Session, string Shown)? _target;
    private string? _answer;
    private bool _busy;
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
    /// The key of the selected row (<see cref="StatusListing.RowKey"/>), kept across redraws; null: none yet.
    /// </summary>
    public string? Selected { get; private set; }

    /// <summary>
    /// Counts every change the footer shows (a prompt, an answer).
    /// </summary>
    public long Version => Interlocked.Read(ref _version);

    /// <summary>
    /// The index of the selected row in <paramref name="rows"/> (the first row when the selection is gone).
    /// </summary>
    public int IndexIn(IReadOnlyList<StatusRow> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        int at = Selected is { } key ? IndexOf(rows, key) : -1;
        if (at < 0 && rows.Count > 0)
        {
            Selected = StatusListing.RowKey(rows[0]);
            at = 0;
        }

        return at;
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
            Select(rows, at + step);
        }
        else if (key.KeyChar is 'i' or 'm' && at >= 0)
        {
            Choose(rows[at], key.KeyChar is 'i' ? Mode.ConfirmInterrupt : Mode.Typing);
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
    }

    /// <summary>
    /// Opens the prompt of an action on <paramref name="row"/>'s session, fixed now; a row without one is refused.
    /// </summary>
    private void Choose(StatusRow row, Mode mode)
    {
        string? session = row.Session?.Id ?? StatusMerge.SessionId(row);
        lock (_gate)
        {
            if (session is null)
            {
                _answer = "this row has no opencode 2 session to act on";
                return;
            }

            _target = (session, UnifiedTable.Describe(row) + " session " + TerminalText.Clean(session, ServerSession.MaxId));
            _typed = string.Empty;
            _mode = mode;
        }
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
        (string Session, string Shown) target;
        string text;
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
            _busy = true;
            _mode = Mode.Browse;
            _answer = (mode is Mode.ConfirmSend ? "sending to " : "interrupting ") + target.Shown + " ...";
        }

        _ = Task.Run(async () => await RunAsync(mode, target, text).ConfigureAwait(false), CancellationToken.None);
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
    /// The call of one action on a connection of its own; its answer (or why it failed) goes to the footer.
    /// </summary>
    private async Task RunAsync(Mode mode, (string Session, string Shown) target, string text)
    {
        string answer;
        using CancellationTokenSource call = CancellationTokenSource.CreateLinkedTokenSource(stop);
        call.CancelAfter(CallWait);
        try
        {
            (IStatusServer? server, string? problem) = await open(call.Token).ConfigureAwait(false);
            if (server is null)
            {
                answer = "not sent: " + (problem ?? "no opencode 2 server");
            }
            else
            {
                using (server)
                {
                    answer = mode is Mode.ConfirmSend
                        ? await SendAsync(server, target, text, call.Token).ConfigureAwait(false)
                        : await InterruptAsync(server, target, call.Token).ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
        {
            answer = "failed: " + (call.IsCancellationRequested && !stop.IsCancellationRequested ? "no answer in time" : ServerSource.Problem(ex));
        }

        lock (_gate)
        {
            _answer = answer;
            _busy = false;
        }

        Bump();
    }

    private static async Task<string> InterruptAsync(IStatusServer server, (string Session, string Shown) target, CancellationToken token)
    {
        bool interrupted = await server.InterruptAsync(target.Session, token).ConfigureAwait(false);
        return interrupted ? "interrupted " + target.Shown : "nothing was running in " + target.Shown + " (interrupted: false)";
    }

    private static async Task<string> SendAsync(IStatusServer server, (string Session, string Shown) target, string text, CancellationToken token)
    {
        string id = NewMessageId();
        await server.SteerAsync(target.Session, id, text, token).ConfigureAwait(false);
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
