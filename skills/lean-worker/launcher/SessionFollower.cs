// The follower of a v2 run (spec L1-L3, S6; plan P3-04): one GET /api/event reader per run, filtered to the run's
// session and its child sessions (a session.created or session.forked whose parentID is one of them adds it). It feeds
// the Meter (every session.step.ended, priced; deduplicated by its assistantMessageID, so a step seen again after a
// reconnect is not counted twice), the fill gauge (the root session's steps only: a child has a context of its own),
// the Outcome (the root's text, its last step's finish and output, and the refusals of every followed session through
// Refusals, spec P5: permission.rejected, a rejected ask joined to its call's failure, the guard's throw) and the live status (tool
// calls, problems). Refusals are read from the live stream only: one that falls into a stream drop is not counted.
//
// L2, fail closed: the type is checked before the shape. A session.* or permission.* type outside the known set of
// 2.4.2 is a metering failure when it names one of the followed sessions or names none; a known type of these families
// without data.sessionID is one too; on a followed session, a known type missing a field the follower depends on
// (step.ended without assistantMessageID or valid tokens, a re-read step without valid tokens, ...) is one. Any
// exception that ends the follower other than the run's own cancellation is one as well (as v1's pump stops the worker
// in its finally). A metering failure asks for the stop (V2Stop) and the run ends as error. The budget cap starts the
// run's final turn (V2FinalTurn, W2: the lock, one steer, the stop after it) instead of asking the stop at once.
//
// The end of the run is the root session's end (session.execution.succeeded/failed/interrupted, or outcome on a
// re-read), never the client's exit; a client that exits while the session is not running (never started) ends the run
// crashed (ClientExitedAsync). When the stream drops (or is idle and GET /api/info fails or shows another server
// process): the server's identity is read again (ServerIdentity: the pid of the process holding the server side of a
// connection opened for GET /api/info, from its listener check, and its start time from /proc/<pid>/stat); the stream
// is opened again first and only then are GET /api/session/<id>
// and the messages of the root and of every child session (GET /api/session?parentID=..., so a child created during
// the drop is found too) re-read (so nothing falls between the re-read and the live events; the dedup by message id
// absorbs the overlap), the missed steps are fed, and an ended session ends the run; then the identity is read once
// more before the outage ends. A 5xx or 429 during this is a drop too, retried within ReconnectWindow from the drop;
// any other non-200 is a metering failure. Every end that is the follower's own (crashed) is stopped by the launcher
// (WorkerProcess.FeedAndFollowAsync, N1), so a session that runs on is interrupted and confirmed.
//
// A server restart (S6) is a change of the server process, and only that: another pid, or the same pid with another
// start time (an unreadable start time counts as a change, fail closed; unreadable when following begins, the launch
// is refused, exit 8). The identity is recorded when following begins and compared on every reconnect, after the
// catch-up and in the liveness check. A root call counts as open at a drop while no root execution.* event was seen. A plain drop with the same identity is a drop: the
// re-read catches up, with no resume note. A restart stays pending until it is handled (an attempt that fails before
// the re-read does not forget it). Under serve --service the
// session is active again and the cut model call is redone: the run records "resumed after a server restart" naming it
// and is not reported clean; any end of a session that had a call open at a restart carries that note. Under plain
// serve it stays busy without idle and not active, and the run ends crashed with the note "server restarted".
//
// Threads: RunAsync is the only reader and writer of the follower's stream state; the end, the notes and the metering
// flag are under a lock (ClientExitedAsync can end the run from the launcher's thread); the Meter and the gauge lock on
// their own; the Outcome is read by the launcher only after the end was awaited and RunAsync returned.

using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LeanWorker;

internal sealed class SessionFollower
{
    /// <summary>
    /// How long the server may stay unreachable (or its session unreadable) after the stream dropped before the run
    /// ends crashed.
    /// </summary>
    public static readonly TimeSpan ReconnectWindow = TimeSpan.FromMinutes(2);

    /// <summary>
    /// How long after a restart the session has to show up as active (serve --service resumes it at once).
    /// </summary>
    public static readonly TimeSpan ResumeWindow = TimeSpan.FromSeconds(15);

    /// <summary>
    /// How long the stream may stay silent before the server's liveness is checked (the same server process).
    /// </summary>
    public static readonly TimeSpan LivenessStep = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan _pollStep = TimeSpan.FromSeconds(1);

    /// <summary>
    /// The note of a run whose session a plain serve restart cut (S6).
    /// </summary>
    public const string RestartedNote = "server restarted";

    /// <summary>
    /// The start of the note of a run whose session serve --service resumed (plan section 9).
    /// </summary>
    public const string ResumedNote = "resumed after a server restart";

    /// <summary>
    /// The most sessions (the root and its children, at any depth) the follower follows; more is a metering failure.
    /// </summary>
    public const int MaxSessions = 500;

    /// <summary>
    /// The session.* and permission.* event types of opencode 2.4.2 (the V2Event union of
    /// fixtures/2.4.2/openapi.json); any other type of these families on a followed session, or on none, is a metering
    /// failure.
    /// </summary>
    public static readonly IReadOnlySet<string> KnownTypes = new HashSet<string>(StringComparer.Ordinal)
    {
        "session.created", "session.agent.selected", "session.model.selected", "session.moved", "session.renamed",
        "session.metadata.updated", "session.permissions", "session.viewed", "session.archived", "session.unarchived",
        "session.usage.updated", "session.deleted", "session.forked", "session.inbox.delivered", "session.inbox.enqueued",
        "session.inbox.cancelled", "session.inbox.delivery.changed", "session.execution.started",
        "session.execution.succeeded", "session.execution.failed", "session.execution.interrupted",
        "session.instructions.updated", "session.synthetic", "session.skill.activated", "session.shell.started",
        "session.shell.ended", "session.step.started", "session.step.first-token", "session.step.streamed",
        "session.step.ended", "session.step.failed", "session.text.started", "session.text.delta", "session.text.ended",
        "session.reasoning.started", "session.reasoning.delta", "session.reasoning.ended", "session.tool.input.started",
        "session.tool.input.delta", "session.tool.input.ended", "session.tool.called", "session.tool.progress",
        "session.tool.success", "session.tool.failed", "session.retry.scheduled", "session.compaction.started",
        "session.compaction.delta", "session.compaction.ended", "session.compaction.failed", "session.revert.staged",
        "session.revert.cleared", "session.revert.committed", "session.status", "session.idle",
        "permission.asked", "permission.replied",
    };

    private readonly ISessionApi _api;
    private readonly string _root;
    private readonly Meter _meter;
    private readonly Outcome _outcome;
    private readonly RunStatus? _live;
    private readonly string _model;
    private readonly Action<WorkerStop> _requestStop;
    private readonly Action<string> _log;
    private readonly TimeProvider _clock;
    private readonly object _gate = new();
    private readonly HashSet<string> _sessions = new(StringComparer.Ordinal);
    private readonly HashSet<string> _counted = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _stepModels = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _toolNames = new(StringComparer.Ordinal);
    private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _connected = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private SessionEnd? _end;
    private ServerIdentity _server;
    private string? _openStep;
    private string? _openTool;
    private bool _executing;
    private bool _rootExecutionSeen;

    // The current outage (a drop not yet caught up): since when, how many reconnects it took, what was open at the
    // drop, and whether a restart seen in it still waits to be handled (S6). A restart with a root call open at the drop
    // marks the run resumed for good (_resumedCall).
    private bool _outage;
    private long _outageStart;
    private int _attempts;
    private string? _lastDrop;
    private bool _callOpenAtDrop;
    private string? _cutCall;
    private bool _restartPending;
    private bool _resumedCall;

    public SessionFollower(ISessionApi api, string sessionId, Meter meter, Outcome outcome, RunStatus? live, string model,
                           Action<WorkerStop> requestStop, Action<string> log, TimeProvider? clock = null)
    {
        _api = api ?? throw new ArgumentNullException(nameof(api));
        _root = sessionId ?? throw new ArgumentNullException(nameof(sessionId));
        _meter = meter ?? throw new ArgumentNullException(nameof(meter));
        _outcome = outcome ?? throw new ArgumentNullException(nameof(outcome));
        _requestStop = requestStop ?? throw new ArgumentNullException(nameof(requestStop));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        (_live, _model, _clock) = (live, model, clock ?? TimeProvider.System);
        _ = _sessions.Add(sessionId);
        outcome.SessionId = sessionId;
    }

    /// <summary>
    /// The root session's end (or the follower's own: crashed after a restart, the server lost, the client gone
    /// before the session ran); null until then.
    /// </summary>
    public SessionEnd? End => Volatile.Read(ref _end);

    /// <summary>
    /// Completes once <see cref="RunAsync"/> has returned or thrown: the follower reads no more events. Without an
    /// <see cref="End"/> by then (a follower that died on an exception, a metering failure) no end will come from it.
    /// </summary>
    public bool HasStopped => _stopped.Task.IsCompleted;

    /// <summary>
    /// Completes once the follower has stopped (<see cref="HasStopped"/>), true when it stopped without an
    /// <see cref="End"/>; or is cancelled by <paramref name="cancellationToken"/>.
    /// </summary>
    public async Task<bool> WaitStoppedAsync(CancellationToken cancellationToken)
    {
        await _stopped.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        return End is null;
    }

    /// <summary>
    /// W2: the cap's final turn of the run (null: the cap asks the stop at once, as before W2); set before
    /// <see cref="RunAsync"/>.
    /// </summary>
    public V2FinalTurn? FinalTurn { get; set; }

    /// <summary>
    /// A metering failure happened (L2: an unknown event type, an event of another shape, the follower stopped by an
    /// error); the run ends as error.
    /// </summary>
    public bool MeteringFailed { get; private set; }

    /// <summary>
    /// The resumed-after-restart note (with the redone call), or null; the run is then not reported clean.
    /// </summary>
    public string? ResumedAfterRestart { get; private set; }

    /// <summary>
    /// The follower's notes for the summary (a metering failure's reason, the restart notes). Read after
    /// <see cref="RunAsync"/> returned.
    /// </summary>
    public List<string> Notes { get; } = [];

    /// <summary>
    /// Completes with the root session's end (<see cref="End"/>), or is cancelled by <paramref name="cancellationToken"/>.
    /// </summary>
    public async Task<SessionEnd> WaitEndedAsync(CancellationToken cancellationToken)
    {
        await _ended.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        return End ?? throw new InvalidOperationException("the session ended without its end recorded");
    }

    /// <summary>
    /// Completes once the first event stream is open (the client is started only after it, so no event is missed),
    /// with the server's pid; throws what made the first connection fail.
    /// </summary>
    public async Task<long> WaitConnectedAsync(CancellationToken cancellationToken)
    {
        await _connected.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        return _server.Pid;
    }

    /// <summary>
    /// Follows the session to its end (<see cref="WaitEndedAsync"/>) or until <paramref name="cancellationToken"/> is
    /// cancelled. A failure of the first connection faults <see cref="WaitConnectedAsync"/> and is thrown; any other
    /// exception that ends the follower is a metering failure (the stop is asked for), not thrown.
    /// </summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        try
        {
            await FollowToEndAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _ = _stopped.TrySetResult();
        }
    }

    private async Task FollowToEndAsync(CancellationToken cancellationToken)
    {
        try
        {
            _server = await _api.ServerIdentityAsync(cancellationToken).ConfigureAwait(false);

            // S6 compares the start time on every reconnect: one that cannot be read now would make every later
            // silence a restart, so the launch is refused here, before the client starts (minor 8).
            _ = _server.StartTicks ?? throw new LaunchRefusedException(LaunchRefused.ServerDown,
                "cannot identify the opencode 2 server process",
                $"the start time of the server process ({_server}) cannot be read from /proc/<pid>/stat, so a server restart could not be told from a silence (S6)");
        }
        catch (Exception ex) when (ex is LaunchException)
        {
            _ = _connected.TrySetException(ex);
            throw;
        }

        try
        {
            await FollowLoopAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The run's own end.
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && _connected.Task.IsCompletedSuccessfully)
        {
            // Metering stops here: the run is stopped (V2Stop) and ends as error, as v1's pump does in its finally.
            MeteringFailure($"the event follower stopped on {ex.GetType().Name}: {ContextLine.Escape(ex.Message)}");
        }
    }

    private async Task FollowLoopAsync(CancellationToken cancellationToken)
    {
        bool first = true;
        while (!_ended.Task.IsCompleted && !cancellationToken.IsCancellationRequested)
        {
            if (!first)
            {
                BeginOutage();
                if (!await ReconnectAsync(cancellationToken).ConfigureAwait(false))
                {
                    return;
                }
            }

            if (!await FollowGuardedAsync(first, cancellationToken).ConfigureAwait(false))
            {
                return;
            }

            first = false;
        }
    }

    /// <summary>
    /// One subscription with its failures sorted: false when the run is cancelled; a drop (a transport failure, a
    /// refused or non-200 answer) is logged (the caller reconnects); an answer of another shape is a metering failure;
    /// the first connection's failure is thrown.
    /// </summary>
    private async Task<bool> FollowGuardedAsync(bool first, CancellationToken cancellationToken)
    {
        try
        {
            await FollowOnceAsync(first, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex) when (first && !_connected.Task.IsCompleted && ex is LaunchException or HttpRequestException or IOException)
        {
            _ = _connected.TrySetException(ex);
            throw;
        }
        catch (LaunchRefusedException ex)
        {
            Dropped(ex.Shown);
        }
        catch (LaunchException ex) when (Retryable(ex.HttpStatus))
        {
            // A 5xx (the service restarting) or a 429: a drop, retried within the reconnect window.
            Dropped(ex.Message);
        }
        catch (LaunchException ex)
        {
            // Any other 4xx, or an answer of another shape (an event that is not JSON, a re-read that does not parse):
            // fail closed.
            _lastDrop = ex.Message;
            MeteringFailure(ex.Message);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            Dropped(ex.Message);
        }

        return true;
    }

    /// <summary>
    /// The HTTP statuses that are a drop to retry (N1): a 5xx and 429. Any other non-200 is a metering failure.
    /// </summary>
    private static bool Retryable(int? status) => status is (>= 500 and <= 599) or 429;

    private void Dropped(string why)
    {
        _lastDrop = why;
        Log("event stream dropped: " + why);
    }

    /// <summary>
    /// One subscription: open the stream (its first event, server.connected on 2.4.2), then after a drop re-read
    /// what was missed, then read live events until the stream ends, drops or the session ends.
    /// </summary>
    private async Task FollowOnceAsync(bool first, CancellationToken cancellationToken)
    {
        using CancellationTokenSource stream = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        IAsyncEnumerator<JsonObject> events = _api.EventsAsync(stream.Token).GetAsyncEnumerator(stream.Token);
        await using ConfiguredAsyncDisposable eventsDisposal = events.ConfigureAwait(false);
        if (!await events.MoveNextAsync().ConfigureAwait(false))
        {
            throw new IOException("GET /api/event ended before its first event");
        }

        _ = _connected.TrySetResult();
        Handle(events.Current);
        if (!first)
        {
            await CatchUpAsync(cancellationToken).ConfigureAwait(false);
            await SameServerAfterCatchUpAsync(cancellationToken).ConfigureAwait(false);
            EndOutage();
        }

        while (!_ended.Task.IsCompleted && await NextAsync(events, stream, cancellationToken).ConfigureAwait(false))
        {
            Handle(events.Current);
        }

        if (_ended.Task.IsCompleted)
        {
            return;
        }

        Dropped("the event stream ended");
    }

    /// <summary>
    /// Minor 7: the server's identity read again after the catch-up, before the outage ends. A server that restarted
    /// between the identity read of the reconnect and the new stream is marked now (the restart stays pending) and the
    /// subscription ends as a drop, so the next reconnect handles it, instead of a later silence or drop.
    /// </summary>
    private async Task SameServerAfterCatchUpAsync(CancellationToken cancellationToken)
    {
        if (_ended.Task.IsCompleted)
        {
            return;
        }

        ServerIdentity now = await _api.ServerIdentityAsync(cancellationToken).ConfigureAwait(false);
        if (_server.IsSameProcess(now))
        {
            return;
        }

        MarkRestart(now);
        throw new IOException($"the server is another process after the re-read ({now})");
    }

    /// <summary>
    /// The next event; while the stream is silent, every <see cref="LivenessStep"/> the server's identity is read again:
    /// a server that does not answer, or is another process (a restart), ends this subscription as a drop.
    /// </summary>
    private async Task<bool> NextAsync(IAsyncEnumerator<JsonObject> events, CancellationTokenSource stream, CancellationToken cancellationToken)
    {
        Task<bool> next = events.MoveNextAsync().AsTask();
        while (true)
        {
            Task done;
            using (CancellationTokenSource tick = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                done = await Task.WhenAny(next, Task.Delay(LivenessStep, _clock, tick.Token)).ConfigureAwait(false);
                await tick.CancelAsync().ConfigureAwait(false);
            }

            if (done == next)
            {
                return await next.ConfigureAwait(false);
            }

            string? lost = cancellationToken.IsCancellationRequested ? null : await LivenessAsync(cancellationToken).ConfigureAwait(false);
            if (lost is null && !cancellationToken.IsCancellationRequested)
            {
                continue;
            }

            // The pending read is cancelled and awaited before the enumerator is disposed.
            await stream.CancelAsync().ConfigureAwait(false);
            try
            {
                _ = await next.ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or LaunchException or HttpRequestException or IOException)
            {
                // The read this subscription gave up on.
            }

            cancellationToken.ThrowIfCancellationRequested();
            throw new IOException(lost);
        }
    }

    /// <summary>
    /// The liveness check of a silent stream: null when the same server process answers (the same pid and start time),
    /// else why the stream is given up (another process is a restart, kept pending until it is handled).
    /// </summary>
    private async Task<string?> LivenessAsync(CancellationToken cancellationToken)
    {
        ServerIdentity now;
        try
        {
            now = await _api.ServerIdentityAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is LaunchException or HttpRequestException or IOException)
        {
            return $"the event stream was silent for {Seconds(LivenessStep)} s and GET /api/info failed: {LaunchException.ShownOf(ex)}";
        }

        if (_server.IsSameProcess(now))
        {
            return null;
        }

        BeginOutage();
        MarkRestart(now);
        return $"the event stream was silent for {Seconds(LivenessStep)} s and the server is another process ({now})";
    }

    /// <summary>
    /// A drop begins an outage (once): what was open at the drop is kept for the restart handling.
    /// </summary>
    private void BeginOutage()
    {
        if (_outage)
        {
            return;
        }

        _outage = true;
        _outageStart = _clock.GetTimestamp();
        _attempts = 0;
        // A root call is open also while no root execution.* event was seen yet: its start can fall into the drop.
        _callOpenAtDrop = _executing || _openStep is not null || _openTool is not null || !_rootExecutionSeen;
        _cutCall = CutCall();
    }

    /// <summary>
    /// The outage was caught up (the re-read and any restart handling finished).
    /// </summary>
    private void EndOutage()
    {
        _outage = false;
        _attempts = 0;
        _restartPending = false;
        _cutCall = null;
    }

    /// <summary>
    /// S6: the server is another process (another pid, another start time, or a start time that cannot be read).
    /// </summary>
    private void MarkRestart(ServerIdentity now)
    {
        ServerIdentity before = _server;
        _server = now;
        _restartPending = true;
        _resumedCall |= _callOpenAtDrop;
        Log($"server restarted (was {before}, now {now})");
    }

    /// <summary>
    /// The server again after a drop: its identity (another process marks a restart), within <see cref="ReconnectWindow"/>
    /// from the drop, every attempt after the first a poll step later; false when the window ran out (the run ended
    /// crashed).
    /// </summary>
    private async Task<bool> ReconnectAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            if (_attempts++ > 0)
            {
                if (_clock.GetElapsedTime(_outageStart) >= ReconnectWindow)
                {
                    Finish(SessionEnd.Crashed, $"the opencode 2 session could not be followed again for {ReconnectWindow.TotalMinutes.ToString(CultureInfo.InvariantCulture)} min after the event stream dropped: {_lastDrop}");
                    return false;
                }

                await Task.Delay(_pollStep, _clock, cancellationToken).ConfigureAwait(false);
            }
            else if (MeteringFailed)
            {
                await Task.Delay(_pollStep, _clock, cancellationToken).ConfigureAwait(false);
            }

            try
            {
                ServerIdentity now = await _api.ServerIdentityAsync(cancellationToken).ConfigureAwait(false);
                if (!_server.IsSameProcess(now))
                {
                    MarkRestart(now);
                }

                return true;
            }
            catch (Exception ex) when (ex is LaunchRefusedException or HttpRequestException or IOException
                                           || (ex is LaunchException l && Retryable(l.HttpStatus)))
            {
                _lastDrop = "GET /api/info: " + LaunchException.ShownOf(ex);
            }
            catch (LaunchException ex)
            {
                // Any other 4xx, or an answer of another shape: a metering failure (the stop is asked for); the
                // follower goes on trying, so the stop can see the session's end.
                _lastDrop = "GET /api/info: " + ex.Message;
                MeteringFailure(_lastDrop);
            }
        }
    }

    /// <summary>
    /// L3: the session and the messages of it and its children again (the stream is already open), the missed steps
    /// fed; an ended session ends the run; a pending restart (S6: another server process) is handled (a resumed
    /// session noted, a cut one ends the run crashed). A drop with the same server process needs nothing more.
    /// </summary>
    private async Task CatchUpAsync(CancellationToken cancellationToken)
    {
        SessionState? state = await _api.SessionStateAsync(_root, cancellationToken).ConfigureAwait(false);
        if (state is null)
        {
            Finish(SessionEnd.Crashed, $"the opencode 2 session {_root} no longer exists");
            return;
        }

        await ReReadAsync(cancellationToken).ConfigureAwait(false);
        if (state.Ended)
        {
            Finish(state.Outcome!, note: null);
            return;
        }

        if (!_restartPending)
        {
            return;
        }

        await AfterRestartAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The L3 re-read: the messages of the root session and of every child session at any depth (listed by
    /// <c>parentID</c>, so a child created while the stream was down is found and followed from now on). A step a
    /// child finished during the drop is counted, still once, by its message id; the root's newest finished message
    /// gives the report's text.
    /// </summary>
    private async Task ReReadAsync(CancellationToken cancellationToken)
    {
        Queue<string> pending = new([_root]);
        HashSet<string> walked = new(StringComparer.Ordinal) { _root };
        while (pending.TryDequeue(out string? id))
        {
            bool root = string.Equals(id, _root, StringComparison.Ordinal);
            IReadOnlyList<JsonObject> messages = await _api.MessagesAsync(id, cancellationToken).ConfigureAwait(false);
            string? newest = root && messages.LastOrDefault(m => Finished(m)) is { } last ? Json.Str(last, "id") : null;
            foreach (JsonObject message in messages)
            {
                FeedMessage(message, id, root, newest);
            }

            foreach (string child in await _api.ChildSessionsAsync(id, cancellationToken).ConfigureAwait(false))
            {
                if (!walked.Add(child))
                {
                    continue;
                }

                if (walked.Count > MaxSessions)
                {
                    throw new LaunchException($"the opencode 2 session {_root} has more than {MaxSessions.ToString(CultureInfo.InvariantCulture)} child sessions to re-read");
                }

                _ = _sessions.Add(child);
                pending.Enqueue(child);
            }
        }
    }

    /// <summary>
    /// #249 (W2): the one re-read after the run's stop of a run whose final turn sent its steer. A steer sent as the
    /// session ended starts a turn the follower (stopped at the end) never sees; its model calls are billed all the same.
    /// Called only once this follower has stopped (<see cref="RunAsync"/> returned) and V2Stop has completed. Within
    /// <paramref name="timeout"/> it first waits until the session is idle (its active state polled; interrupted once
    /// more if still active after the first poll), then reads the root session's messages once and meters every
    /// FINISHED assistant message (the <see cref="Finished"/> rule of <see cref="FeedMessage"/>) with valid tokens that
    /// was not metered yet (by its message id, so nothing is counted twice). Only the meter is updated (<c>_counted</c>
    /// and the meter's add): not the turns, the last step, the fill gauge or the final-turn hooks. An unfinished message
    /// or one without valid tokens is noted as spend not metered; a failed read is noted with how many were metered
    /// before it. A session still active (or unreadable) when the bound ends is returned as the still-running line
    /// (the run's StillRunning), and nothing is read. Never throws.
    /// </summary>
    public async Task<string?> MeterAfterStopAsync(TimeSpan timeout)
    {
        using CancellationTokenSource bound = new(timeout, _clock);
        if (await StillActiveAfterStopAsync(timeout, bound.Token).ConfigureAwait(false) is { } running)
        {
            string line = $"the opencode 2 session {_root} was still running after the stop (the budget cap's final turn, before the re-read): {running}; a turn the steer started is not metered";
            Log(line);
            return line;
        }

        int metered = 0;
        try
        {
            IReadOnlyList<JsonObject> messages = await _api.MessagesAsync(_root, bound.Token).ConfigureAwait(false);
            int unpriced = 0;
            int unfinished = 0;
            foreach (JsonObject message in messages)
            {
                LateMessage late = MeterLate(message);
                metered += late is LateMessage.Metered ? 1 : 0;
                unfinished += late is LateMessage.Unfinished ? 1 : 0;
                unpriced += late is LateMessage.Unpriced ? 1 : 0;
            }

            if (metered > 0)
            {
                Log($"the budget cap's final turn: {metered.ToString(CultureInfo.InvariantCulture)} model call(s) the follower did not see metered after the stop");
            }

            if (unfinished > 0)
            {
                AddNote($"the budget cap's final turn: {unfinished.ToString(CultureInfo.InvariantCulture)} model call(s) after the follower's end were not finished when re-read; their spend is not metered");
            }

            if (unpriced > 0)
            {
                AddNote($"the budget cap's final turn: {unpriced.ToString(CultureInfo.InvariantCulture)} model call(s) after the follower's end have no valid tokens; their spend is not metered");
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not AccessViolationException and not StackOverflowException)
        {
            AddNote($"the budget cap's final turn: the session's messages could not be re-read after the stop ({metered.ToString(CultureInfo.InvariantCulture)} model call(s) metered before the failure), so a turn the steer started may not be metered: " + ContextLine.Escape(ex.Message));
        }

        return null;
    }

    private enum LateMessage
    {
        Skipped,
        Metered,
        Unfinished,
        Unpriced,
    }

    /// <summary>
    /// One message of the after-stop re-read: an unmetered finished assistant message with valid tokens goes to the
    /// meter only (minor 1: the run has stopped; a cap reached here changes nothing).
    /// </summary>
    private LateMessage MeterLate(JsonObject message)
    {
        if (Json.Str(message, "type") is not "assistant" || Json.Str(message, "id") is not { } id || _counted.Contains(id))
        {
            return LateMessage.Skipped;
        }

        if (!Finished(message))
        {
            return LateMessage.Unfinished;
        }

        if (message["model"] is JsonObject model && Json.Str(model, "id") is { } modelId)
        {
            _ = _stepModels.TryAdd(id, modelId);
        }

        if (!ValidTokens(message["tokens"]))
        {
            return LateMessage.Unpriced;
        }

        if (!_counted.Add(id))
        {
            return LateMessage.Skipped;
        }

        _ = _meter.Add(UsageOf(id, message["tokens"] as JsonObject));
        return LateMessage.Metered;
    }

    /// <summary>
    /// M2 (#249): null once the session is idle (not active) within the bound; otherwise why it is taken as still
    /// running (active at the bound's end, or its state unreadable). Interrupts once more if active after the first poll.
    /// </summary>
    private async Task<string?> StillActiveAfterStopAsync(TimeSpan timeout, CancellationToken bound)
    {
        bool interrupted = false;
        try
        {
            while (true)
            {
                if (!await _api.IsActiveAsync(_root, bound).ConfigureAwait(false))
                {
                    return null;
                }

                if (!interrupted)
                {
                    interrupted = true;
                    Log("the budget cap's final turn: the session is still active after the stop; interrupting it again before the re-read");
                    try
                    {
                        _ = await _api.InterruptAsync(_root, bound).ConfigureAwait(false);
                    }
                    catch (LaunchException ex)
                    {
                        Log("the budget cap's final turn: the interrupt before the re-read failed: " + ex.Message);
                    }
                }

                await Task.Delay(_pollStep, _clock, bound).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (bound.IsCancellationRequested)
        {
            return $"it was still active after {timeout.TotalSeconds.ToString(CultureInfo.InvariantCulture)} s";
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not AccessViolationException and not StackOverflowException)
        {
            return "its state could not be read: " + ContextLine.Escape(ex.Message);
        }
    }

    private void AddNote(string note)
    {
        lock (_gate)
        {
            Notes.Add(note);
        }

        Log(note);
    }

    private static bool Finished(JsonObject message) =>
        Json.Str(message, "type") is "assistant" && Json.Str(message, "id") is not null && Json.Str(message, "finish") is not null;

    /// <summary>
    /// S6 after a restart: the session active again within <see cref="ResumeWindow"/> (serve --service resumed it and
    /// redoes the cut call: noted), ended meanwhile (noted when a call was open at the drop), or still busy without
    /// idle and not active (cut: crashed).
    /// </summary>
    private async Task AfterRestartAsync(CancellationToken cancellationToken)
    {
        long start = _clock.GetTimestamp();
        SessionState? state;
        while (true)
        {
            if (await _api.IsActiveAsync(_root, cancellationToken).ConfigureAwait(false))
            {
                NoteResumed();
                return;
            }

            state = await _api.SessionStateAsync(_root, cancellationToken).ConfigureAwait(false);
            if (state?.Ended is true)
            {
                Finish(state.Outcome!, note: null);
                return;
            }

            if (_clock.GetElapsedTime(start) >= ResumeWindow)
            {
                break;
            }

            await Task.Delay(_pollStep, _clock, cancellationToken).ConfigureAwait(false);
        }

        if (state?.BusyWithoutIdle is false)
        {
            return;
        }

        Finish(SessionEnd.Crashed, RestartedNote);
    }

    /// <summary>
    /// The resumed-after-restart note, once, naming the call open at the drop.
    /// </summary>
    private void NoteResumed()
    {
        lock (_gate)
        {
            NoteResumedLocked();
        }
    }

    private void NoteResumedLocked()
    {
        if (ResumedAfterRestart is not null)
        {
            return;
        }

        ResumedAfterRestart = $"{ResumedNote}; the cut call was redone: {_cutCall ?? CutCall()}";
        Notes.Add(ResumedAfterRestart);
        _live?.SessionNote(ResumedAfterRestart);
    }

    private string CutCall()
    {
        string step = _openStep is { } s
            ? $"model call {ContextLine.Escape(s)} ({ContextLine.Escape(_stepModels.TryGetValue(s, out string? m) ? m : _model)})"
            : "the running model call";
        return _openTool is { } t ? $"{step}, tool call {t}" : step;
    }

    /// <summary>
    /// The run client exited before the session's end (M6 of the review; L3): the run goes on (true) while the
    /// session runs (busy, active) or has ended (its end is on its way); a session that is not running is interrupted
    /// once (a prompt in flight) and, still not running, ends the run crashed with a note naming the exit code.
    /// </summary>
    public async Task<bool> ClientExitedAsync(int exitCode, CancellationToken cancellationToken)
    {
        string code = exitCode.ToString(CultureInfo.InvariantCulture);
        Log($"the run client exited with code {code} before the session ended");
        if (await GoesOnAsync(cancellationToken).ConfigureAwait(false))
        {
            return true;
        }

        try
        {
            _ = await _api.InterruptAsync(_root, cancellationToken).ConfigureAwait(false);
        }
        catch (LaunchException ex)
        {
            Log("interrupt after the client's exit failed: " + ex.Message);
        }

        if (await GoesOnAsync(cancellationToken).ConfigureAwait(false))
        {
            return true;
        }

        Finish(SessionEnd.Crashed, $"the run client exited with code {code} and the session is not running");
        return false;
    }

    private async Task<bool> GoesOnAsync(CancellationToken cancellationToken)
    {
        try
        {
            SessionState? state = await _api.SessionStateAsync(_root, cancellationToken).ConfigureAwait(false);
            if (state is null)
            {
                return false;
            }

            return state.Ended || state.BusyWithoutIdle || await _api.IsActiveAsync(_root, cancellationToken).ConfigureAwait(false);
        }
        catch (LaunchException ex)
        {
            Log("the session's state could not be read after the client's exit; following on: " + ex.Message);
            return true;
        }
    }

    /// <summary>
    /// One event from the stream: the type first, then the shape (L2).
    /// </summary>
    internal void Handle(JsonObject evt)
    {
        ArgumentNullException.ThrowIfNull(evt);
        string type = Json.Str(evt, "type") ?? string.Empty;
        if (!type.StartsWith("session.", StringComparison.Ordinal) && !type.StartsWith("permission.", StringComparison.Ordinal))
        {
            return;
        }

        JsonObject? data = evt["data"] as JsonObject;
        string? session = Json.Str(data, "sessionID");
        if (!KnownTypes.Contains(type))
        {
            if (session is null || _sessions.Contains(session))
            {
                MeteringFailure($"unknown opencode 2 event type {ContextLine.Escape(type)} {(session is null ? "without a session id" : "on session " + ContextLine.Escape(session))} (L2)");
            }

            return;
        }

        if (data is null || session is null)
        {
            MeteringFailure($"the opencode 2 event {type} has no data.sessionID (L2)");
            return;
        }

        if (!Follows(type, data, session))
        {
            return;
        }

        if (Missing(type, data) is { } field)
        {
            MeteringFailure($"the opencode 2 event {type} on session {ContextLine.Escape(session)} has no valid {field} (L2)");
            return;
        }

        // Spec P5: every refusal path (deny, a rejected ask joined to its call's failure, the guard's throw), itemised;
        // the rejected asks no failure joined are counted once the follower stopped (V2Client).
        _outcome.Refused ??= new Refusals();
        Refusals refused = _outcome.Refused;
        refused.OnEvent(type, data);
        _outcome.Denials = refused.Counted;
        bool root = string.Equals(session, _root, StringComparison.Ordinal);
        (StreamActivity? Activity, bool Usage) line = type switch
        {
            "session.step.started" or "session.step.ended" or "session.text.ended" => (null, OnMessageEvent(type, evt, data, root)),
            "session.tool.input.started" => (OnToolStarted(data, root), false),
            "session.tool.success" or "session.tool.failed" => (OnToolEnded(type, data, root), false),
            "session.step.failed" or "session.retry.scheduled" => (StreamActivity.Problem, false),
            _ => (root ? OnExecution(type, data) : null, false),
        };
        _live?.OnLine(line.Activity, line.Usage);
    }

    /// <summary>
    /// The field a known event the follower depends on lacks (its 2.4.2 schema requires it), or null.
    /// </summary>
    private static string? Missing(string type, JsonObject data)
    {
        string[] strings = type switch
        {
            "session.step.started" or "session.step.ended" => ["assistantMessageID"],
            "session.text.ended" => ["assistantMessageID", "text"],
            "session.tool.input.started" => ["id", "name"],
            "session.tool.success" or "session.tool.failed" => ["id"],
            "session.forked" => ["parentID"],
            _ => [],
        };
        if (strings.FirstOrDefault(k => Json.Str(data, k) is null) is { } missing)
        {
            return missing;
        }

        return type switch
        {
            "session.step.started" when Json.Str(data["model"] as JsonObject, "id") is null => "model.id",
            "session.step.ended" when !ValidTokens(data["tokens"]) => "tokens",
            _ => null,
        };
    }

    /// <summary>
    /// A token usage of 2.4.2 (TokenUsage.Info): input, output, reasoning and cache.read/write, each a non-negative
    /// number (also status's orchestrator fill, OrchestratorReads).
    /// </summary>
    internal static bool ValidTokens(JsonNode? node)
    {
        return node is JsonObject tokens && tokens["cache"] is JsonObject cache
            && Count(tokens["input"]) && Count(tokens["output"]) && Count(tokens["reasoning"])
            && Count(cache["read"]) && Count(cache["write"]);

        static bool Count(JsonNode? n) =>
            n is JsonValue v && v.GetValueKind() is JsonValueKind.Number && v.TryGetValue(out double d) && double.IsFinite(d) && d >= 0;
    }

    /// <summary>
    /// Whether the event's session is followed; a session.created or session.forked whose parent is followed adds
    /// the new session (up to <see cref="MaxSessions"/>; more is a metering failure).
    /// </summary>
    private bool Follows(string type, JsonObject data, string session)
    {
        if (type is "session.created" or "session.forked" && Json.Str(data, "parentID") is { } parent && _sessions.Contains(parent)
            && !_sessions.Contains(session))
        {
            if (_sessions.Count >= MaxSessions)
            {
                MeteringFailure($"the opencode 2 session {_root} has more than {MaxSessions.ToString(CultureInfo.InvariantCulture)} child sessions to follow");
                return false;
            }

            _ = _sessions.Add(session);
        }

        return _sessions.Contains(session);
    }

    /// <summary>
    /// A step started or ended, or the root's text ended (each names its assistant message, checked by
    /// <see cref="Missing"/>); returns whether a step was counted now.
    /// </summary>
    private bool OnMessageEvent(string type, JsonObject evt, JsonObject data, bool root)
    {
        string message = Json.Str(data, "assistantMessageID")!;
        switch (type)
        {
            case "session.step.started":
                {
                    _stepModels[message] = Json.Str(data["model"] as JsonObject, "id")!;
                    _openStep = root ? message : _openStep;
                    return false;
                }

            case "session.step.ended":
                {
                    bool counted = Step(message, root, StepTokens.FromV2StepEnded(evt), data["tokens"] as JsonObject, Json.Str(data, "finish"));
                    _openStep = root && _openStep == message ? null : _openStep;
                    return counted;
                }

            default:
                {
                    if (root)
                    {
                        Text(message, Json.Str(data, "text"));
                    }

                    return false;
                }
        }
    }

    private StreamActivity OnToolStarted(JsonObject data, bool root)
    {
        string callId = Json.Str(data, "id")!;
        string name = ContextLine.Escape(Json.Str(data, "name")!);
        _toolNames[callId] = name;
        _openTool = root ? $"{name} {ContextLine.Escape(callId)}" : _openTool;
        return StreamActivity.ToolStart(name, ContextLine.Escape(callId));
    }

    private StreamActivity OnToolEnded(string type, JsonObject data, bool root)
    {
        string callId = Json.Str(data, "id")!;
        string? name = _toolNames.TryGetValue(callId, out string? n) ? n : null;
        // A refusal among the failures is counted by Refusals (Handle), once, on this failure; a rejected ask only fills
        // in its action and resources (spec P5, plan G16).
        bool failed = type is "session.tool.failed";
        _openTool = root ? null : _openTool;
        return StreamActivity.ToolEnd(name ?? "?", ContextLine.Escape(callId), failed ? StreamActivity.Error : StreamActivity.Completed);
    }

    /// <summary>
    /// The root session's execution started (a call is open from now on) or ended (the run's end).
    /// </summary>
    private StreamActivity? OnExecution(string type, JsonObject data)
    {
        _rootExecutionSeen |= type.StartsWith("session.execution.", StringComparison.Ordinal);
        if (type is "session.execution.started")
        {
            _executing = true;
            return null;
        }

        string? outcome = type switch
        {
            "session.execution.succeeded" => "succeeded",
            "session.execution.failed" => "failed",
            "session.execution.interrupted" => "interrupted",
            _ => null,
        };
        if (outcome is null)
        {
            return null;
        }

        bool failed = outcome is "failed";
        if (failed)
        {
            _outcome.Texts.Add(data["error"]?.ToJsonString() ?? "error");
        }

        _executing = false;
        Finish(outcome, note: null);
        return failed ? StreamActivity.Problem : null;
    }

    /// <summary>
    /// One finished step, once per assistant message id: priced by the meter (a cap reached stops the run), fed to
    /// the fill gauge and the no-usage rule when it is the root's. Returns whether it was counted now.
    /// </summary>
    private bool Step(string message, bool root, StepTokens? tokens, JsonObject? raw, string? finish)
    {
        if (!_counted.Add(message))
        {
            return false;
        }

        bool cap = _meter.Add(UsageOf(message, raw));
        if (root)
        {
            RootStep(tokens, raw, finish);
        }

        if (FinalTurn is { } turn)
        {
            // W2: the cap starts the final turn instead of the stop: Reached writes wrapup.json (budget) here, on this
            // thread, before the lock and the one steer start on a pool thread (m1); the root steps after it are
            // counted, so a turn that runs on is stopped (V2FinalTurn.MaxSteps), as is one past V2FinalTurn.Deadline.
            if (cap)
            {
                turn.Reached();
                return true;
            }

            if (root && turn.Started)
            {
                turn.RootStepEnded();
            }
        }

        if (!cap && !(root && _meter.StopForNoUsage()))
        {
            return true;
        }

        _requestStop(WorkerStop.Meter);
        return true;
    }

    private Usage UsageOf(string message, JsonObject? raw)
    {
        string model = _stepModels.TryGetValue(message, out string? m) ? m : _model;
        JsonObject? cache = raw?["cache"] as JsonObject;
        return new Usage(message, model, Json.Count(raw?["input"]), Json.Count(raw?["output"]), Json.Count(raw?["reasoning"]),
            Json.Count(cache?["read"]), Json.Count(cache?["write"]), 0);
    }

    private void RootStep(StepTokens? tokens, JsonObject? raw, string? finish)
    {
        _outcome.Turns++;
        _outcome.LastStepReason = finish;
        _outcome.LastStepOutput = Json.Count(raw?["output"]);
        _outcome.Thinking += Json.Count(raw?["reasoning"]);
        _ = _meter.Fill?.Step(tokens);
        // W1: the root's fill reaching the line wraps the run up (wrapup.json).
        _ = _meter.CheckLine();
    }

    private void Text(string message, string? text)
    {
        if (message != _outcome.LastMessageId)
        {
            _outcome.Texts.Clear();
            _outcome.LastMessageId = message;
        }

        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        _outcome.Texts.Add(text);
    }

    /// <summary>
    /// One message of the L3 re-read: a finished assistant message is a step (counted once, by its id; one without
    /// valid tokens is a metering failure, never priced at $0), and, for the root session, the text of the newest
    /// finished message (or of one counted now) replaces what the stream gave for it.
    /// </summary>
    private void FeedMessage(JsonObject message, string session, bool root, string? newest)
    {
        if (!Finished(message))
        {
            return;
        }

        string id = Json.Str(message, "id")!;
        if (message["model"] is JsonObject model && Json.Str(model, "id") is { } modelId)
        {
            _ = _stepModels.TryAdd(id, modelId);
        }

        if (!ValidTokens(message["tokens"]))
        {
            if (!_counted.Contains(id))
            {
                MeteringFailure($"the re-read message {ContextLine.Escape(id)} of session {ContextLine.Escape(session)} has no valid tokens (L2)");
            }

            return;
        }

        bool counted = Step(id, root, StepTokens.FromV2Message(message), message["tokens"] as JsonObject, Json.Str(message, "finish"));
        if (!root)
        {
            return;
        }

        if ((counted || id == newest) && message["content"] is JsonArray content
            && content.OfType<JsonObject>().Where(p => Json.Str(p, "type") is "text").ToList() is { Count: > 0 } parts)
        {
            _outcome.Texts.Clear();
            _outcome.LastMessageId = id;
            foreach (JsonObject part in parts)
            {
                Text(id, Json.Str(part, "text"));
            }
        }

        _openStep = _openStep == id ? null : _openStep;
    }

    /// <summary>
    /// L2: the run cannot be metered any more; it is stopped (V2Stop) and ends as error.
    /// </summary>
    private void MeteringFailure(string reason)
    {
        lock (_gate)
        {
            if (!MeteringFailed)
            {
                MeteringFailed = true;
                Notes.Add("metering failed: " + reason);
            }
        }

        _requestStop(WorkerStop.MeteringFailure);
        Log("metering failed: " + reason);
    }

    private void Finish(string outcome, string? note)
    {
        lock (_gate)
        {
            if (_ended.Task.IsCompleted)
            {
                return;
            }

            if (_resumedCall && outcome is not SessionEnd.Crashed)
            {
                // S6: a session that had a call open at a restart is never reported clean, however it ends.
                NoteResumedLocked();
            }

            if (note is not null)
            {
                Notes.Add(note);
                _live?.SessionNote(note);
            }

            _live?.SessionEnded(outcome);
            SessionEnd end = new(outcome, note);
            Volatile.Write(ref _end, end);
            _ = _ended.TrySetResult();
        }
    }

    /// <summary>
    /// The log, best effort: a log that cannot be written must not end the follower.
    /// </summary>
    private void Log(string line)
    {
        try
        {
            _log(line);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The run goes on; its status and notes still say what happened.
        }
    }

    private static string Seconds(TimeSpan t) => t.TotalSeconds.ToString(CultureInfo.InvariantCulture);
}
