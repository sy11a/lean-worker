// The follower of a v2 run (spec L1-L3, S6; plan P3-04): one GET /api/event reader per run, filtered to the run's
// session and its child sessions (a session.created whose parentID is one of them adds it). It feeds the Meter (every
// session.step.ended, priced; deduplicated by its assistantMessageID, so a step seen again after a reconnect is not
// counted twice), the fill gauge (the root session's steps only: a child has a context of its own), the Outcome (the
// root's text, its last step's finish and output, refusals from session.tool.failed permission.rejected) and the live
// status (tool calls, problems). An event type of the families it depends on (session.*, permission.*) for one of its
// sessions that is not in the known set of 2.4.2 is a metering failure (L2): the run is stopped and ends as error.
//
// The end of the run is the root session's end (session.execution.succeeded/failed/interrupted, or outcome on a
// re-read), never the client's exit. When the stream drops: the server's pid is read again from /api/info; the stream
// is opened again first and only then are GET /api/session/<id> and /message re-read (so nothing falls between the
// re-read and the live events; the dedup absorbs the overlap), the missed steps are fed, and an ended session ends the
// run. A changed pid is a server restart (S6): under serve --service the session is active again and the cut model
// call is redone (the run records "resumed after a server restart" naming it, and is not reported clean); under plain
// serve it stays busy without idle and not active, and the run ends crashed with the note "server restarted".
//
// Threads: RunAsync is the only reader and writer of the follower's own state; the Meter and the gauge lock on their
// own; the Outcome is read by the launcher only after Ended completed and RunAsync returned.

using System.Globalization;
using System.Text.Json.Nodes;

namespace LeanWorker;

internal sealed class SessionFollower
{
    /// <summary>
    /// How long the server may stay unreachable after the stream dropped before the run ends crashed.
    /// </summary>
    public static readonly TimeSpan ReconnectWindow = TimeSpan.FromMinutes(2);

    /// <summary>
    /// How long after a restart the session has to show up as active (serve --service resumes it at once).
    /// </summary>
    public static readonly TimeSpan ResumeWindow = TimeSpan.FromSeconds(15);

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
    /// The session.* and permission.* event types of opencode 2.4.2 (the V2Event union of
    /// fixtures/2.4.2/openapi.json); any other type of these families on a followed session is a metering failure.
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
    private readonly HashSet<string> _sessions = new(StringComparer.Ordinal);
    private readonly HashSet<string> _counted = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _stepModels = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _toolNames = new(StringComparer.Ordinal);
    private readonly TaskCompletionSource<SessionEnd> _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _connected = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _pid;
    private string? _openStep;
    private string? _openTool;

    public SessionFollower(ISessionApi api, string sessionId, Meter meter, Outcome outcome, RunStatus? live, string model,
                           Action<WorkerStop> requestStop, Action<string> log, TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(api);
        ArgumentNullException.ThrowIfNull(sessionId);
        ArgumentNullException.ThrowIfNull(meter);
        ArgumentNullException.ThrowIfNull(outcome);
        ArgumentNullException.ThrowIfNull(requestStop);
        ArgumentNullException.ThrowIfNull(log);
        _api = api;
        _root = sessionId;
        _meter = meter;
        _outcome = outcome;
        _live = live;
        _model = model;
        _requestStop = requestStop;
        _log = log;
        _clock = clock ?? TimeProvider.System;
        _ = _sessions.Add(sessionId);
        outcome.SessionId = sessionId;
    }

    /// <summary>
    /// The root session's end (or the follower's own: crashed after a restart, or the server lost).
    /// </summary>
    public Task<SessionEnd> Ended => _ended.Task;

    /// <summary>
    /// Completes once the first event stream is open (the client is started only after it, so no event is missed);
    /// faults when the first connection fails.
    /// </summary>
    public Task Connected => _connected.Task;

    /// <summary>
    /// A metering failure happened (L2: an unknown event type, an event that is not JSON); the run ends as error.
    /// </summary>
    public bool MeteringFailed { get; private set; }

    /// <summary>
    /// The resumed-after-restart note (with the redone call), or null; the run is then not reported clean.
    /// </summary>
    public string? ResumedAfterRestart { get; private set; }

    /// <summary>
    /// The follower's notes for the summary (a metering failure's reason, the restart notes).
    /// </summary>
    public List<string> Notes { get; } = [];

    /// <summary>
    /// Follows the session to its end (<see cref="Ended"/>) or until <paramref name="cancellationToken"/> is cancelled.
    /// A failure of the first connection faults <see cref="Connected"/> and is thrown.
    /// </summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        bool first = true;
        try
        {
            _pid = await _api.ServerPidAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is LaunchException)
        {
            _ = _connected.TrySetException(ex);
            throw;
        }

        while (!_ended.Task.IsCompleted && !cancellationToken.IsCancellationRequested)
        {
            bool restarted = false;
            if (!first)
            {
                (bool reached, restarted) = await ReconnectAsync(cancellationToken).ConfigureAwait(false);
                if (!reached)
                {
                    return;
                }
            }

            try
            {
                await FollowOnceAsync(first, restarted, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (first && !_connected.Task.IsCompleted && ex is LaunchException or HttpRequestException or IOException)
            {
                _ = _connected.TrySetException(ex);
                throw;
            }
            catch (LaunchRefusedException ex)
            {
                _log($"event stream dropped: {ex.Message} ({ex.Detail})");
            }
            catch (LaunchException ex)
            {
                // An answer of another shape (an event that is not JSON, a re-read that does not parse): fail closed.
                MeteringFailure(ex.Message);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException)
            {
                _log("event stream dropped: " + ex.Message);
            }

            first = false;
        }
    }

    /// <summary>
    /// One subscription: open the stream (its first event, server.connected on 2.4.2), then after a drop re-read
    /// what was missed, then read live events until the stream ends or the session ends.
    /// </summary>
    private async Task FollowOnceAsync(bool first, bool restarted, CancellationToken cancellationToken)
    {
        IAsyncEnumerator<JsonObject> events = _api.EventsAsync(cancellationToken).GetAsyncEnumerator(cancellationToken);
        await using ConfiguredAsyncDisposable eventsDisposal = events.ConfigureAwait(false);
        if (!await events.MoveNextAsync().ConfigureAwait(false))
        {
            throw new IOException("GET /api/event ended before its first event");
        }

        _ = _connected.TrySetResult();
        Handle(events.Current);
        if (!first)
        {
            await CatchUpAsync(restarted, cancellationToken).ConfigureAwait(false);
        }

        while (!_ended.Task.IsCompleted && await events.MoveNextAsync().ConfigureAwait(false))
        {
            Handle(events.Current);
        }

        if (!_ended.Task.IsCompleted)
        {
            _log("event stream ended");
        }
    }

    /// <summary>
    /// The server again after a drop: its pid within <see cref="ReconnectWindow"/> (else the run ends crashed), and
    /// whether it changed (a restart).
    /// </summary>
    private async Task<(bool Reached, bool Restarted)> ReconnectAsync(CancellationToken cancellationToken)
    {
        long start = _clock.GetTimestamp();
        while (true)
        {
            try
            {
                long pid = await _api.ServerPidAsync(cancellationToken).ConfigureAwait(false);
                bool restarted = pid != _pid;
                _pid = pid;
                if (restarted)
                {
                    _log($"server restarted (pid {pid.ToString(CultureInfo.InvariantCulture)})");
                }

                return (true, restarted);
            }
            catch (LaunchException ex)
            {
                if (_clock.GetElapsedTime(start) >= ReconnectWindow)
                {
                    End(SessionEnd.Crashed, $"the opencode 2 server did not answer for {ReconnectWindow.TotalMinutes.ToString(CultureInfo.InvariantCulture)} min after the event stream dropped: {ex.Message}");
                    return (false, false);
                }
            }

            await Task.Delay(_pollStep, _clock, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// L3: the session and its messages again (the stream is already open), the missed steps fed; an ended session
    /// ends the run; after a restart, a resumed session is noted and a cut one ends the run crashed (S6).
    /// </summary>
    private async Task CatchUpAsync(bool restarted, CancellationToken cancellationToken)
    {
        SessionState? state = await _api.SessionStateAsync(_root, cancellationToken).ConfigureAwait(false);
        if (state is null)
        {
            End(SessionEnd.Crashed, $"the opencode 2 session {_root} no longer exists");
            return;
        }

        foreach (JsonObject message in await _api.MessagesAsync(_root, cancellationToken).ConfigureAwait(false))
        {
            FeedMessage(message);
        }

        if (state.Ended)
        {
            End(state.Outcome!, note: null);
            return;
        }

        if (!restarted)
        {
            return;
        }

        string cut = CutCall();
        long start = _clock.GetTimestamp();
        while (true)
        {
            if (await _api.IsActiveAsync(_root, cancellationToken).ConfigureAwait(false))
            {
                ResumedAfterRestart = $"{ResumedNote}; the cut call was redone: {cut}";
                Notes.Add(ResumedAfterRestart);
                _live?.SessionNote(ResumedAfterRestart);
                return;
            }

            state = await _api.SessionStateAsync(_root, cancellationToken).ConfigureAwait(false);
            if (state?.Ended is true)
            {
                End(state.Outcome!, note: null);
                return;
            }

            if (_clock.GetElapsedTime(start) >= ResumeWindow)
            {
                break;
            }

            await Task.Delay(_pollStep, _clock, cancellationToken).ConfigureAwait(false);
        }

        if (state is null || state.BusyWithoutIdle)
        {
            End(SessionEnd.Crashed, RestartedNote);
        }
    }

    private string CutCall()
    {
        string step = _openStep is { } s
            ? $"model call {s} ({(_stepModels.TryGetValue(s, out string? m) ? m : _model)})"
            : "the running model call";
        return _openTool is { } t ? $"{step}, tool call {t}" : step;
    }

    /// <summary>
    /// One event from the stream.
    /// </summary>
    internal void Handle(JsonObject evt)
    {
        string type = Json.Str(evt, "type") ?? string.Empty;
        JsonObject? data = evt["data"] as JsonObject;
        string? session = Json.Str(data, "sessionID");
        if (type is "session.created" && session is not null && Json.Str(data, "parentID") is { } parent && _sessions.Contains(parent))
        {
            _ = _sessions.Add(session);
        }

        if (session is null || !_sessions.Contains(session))
        {
            return;
        }

        if (!KnownTypes.Contains(type) && (type.StartsWith("session.", StringComparison.Ordinal) || type.StartsWith("permission.", StringComparison.Ordinal)))
        {
            MeteringFailure($"unknown opencode 2 event type {ContextLine.Escape(type)} on session {ContextLine.Escape(session)} (L2)");
            return;
        }

        bool root = string.Equals(session, _root, StringComparison.Ordinal);
        string? message = Json.Str(data, "assistantMessageID");
        StreamActivity? activity = null;
        bool usage = false;
        switch (type)
        {
            case "session.step.started" when message is not null:
                _stepModels[message] = Json.Str(data?["model"] as JsonObject, "id") ?? _model;
                if (root)
                {
                    _openStep = message;
                }

                break;
            case "session.step.ended" when message is not null:
                usage = Step(message, root, StepTokens.FromV2StepEnded(evt), data!["tokens"] as JsonObject, Json.Str(data, "finish"));
                if (root && _openStep == message)
                {
                    _openStep = null;
                }

                break;
            case "session.text.ended" when root && message is not null:
                Text(message, Json.Str(data, "text"));
                break;
            case "session.tool.input.started":
                if (Json.Str(data, "id") is { } callId && Json.Str(data, "name") is { } name)
                {
                    _toolNames[callId] = name;
                    activity = StreamActivity.ToolStart(name, callId);
                    if (root)
                    {
                        _openTool = $"{name} {callId}";
                    }
                }

                break;
            case "session.tool.success" or "session.tool.failed":
                {
                    string? callId = Json.Str(data, "id");
                    string? name = callId is not null && _toolNames.TryGetValue(callId, out string? n) ? n : null;
                    bool failed = type is "session.tool.failed";
                    if (failed && Json.Str(data?["error"] as JsonObject, "type") is "permission.rejected")
                    {
                        // P3-05/P3-08 join this with permission.asked/replied by call id (plan G16).
                        _outcome.Denials++;
                    }

                    activity = StreamActivity.ToolEnd(name ?? "?", callId, failed ? StreamActivity.Error : StreamActivity.Completed);
                    if (root)
                    {
                        _openTool = null;
                    }

                    break;
                }

            case "session.step.failed" or "session.retry.scheduled":
                activity = StreamActivity.Problem;
                break;
            case "session.execution.succeeded" when root:
                End("succeeded", note: null);
                break;
            case "session.execution.failed" when root:
                _outcome.Texts.Add(data?["error"]?.ToJsonString() ?? "error");
                activity = StreamActivity.Problem;
                End("failed", note: null);
                break;
            case "session.execution.interrupted" when root:
                End("interrupted", note: null);
                break;
        }

        _live?.OnLine(activity, usage);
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

        string model = _stepModels.TryGetValue(message, out string? m) ? m : _model;
        JsonObject? cache = raw?["cache"] as JsonObject;
        bool cap = _meter.Add(new Usage(message, model, Json.Num(raw?["input"]), Json.Num(raw?["output"]), Json.Num(raw?["reasoning"]),
            Json.Num(cache?["read"]), Json.Num(cache?["write"]), 0));
        if (root)
        {
            _outcome.Turns++;
            _outcome.LastStepReason = finish;
            _outcome.LastStepOutput = Json.Num(raw?["output"]);
            _outcome.Thinking += Json.Num(raw?["reasoning"]);
            _ = _meter.Fill?.Step(tokens);
        }

        if (cap)
        {
            _requestStop(WorkerStop.Meter);
        }
        else if (root && _meter.StopForNoUsage())
        {
            _requestStop(WorkerStop.Meter);
        }

        return true;
    }

    private void Text(string message, string? text)
    {
        if (message != _outcome.LastMessageId)
        {
            _outcome.Texts.Clear();
            _outcome.LastMessageId = message;
        }

        if (text is { Length: > 0 })
        {
            _outcome.Texts.Add(text);
        }
    }

    /// <summary>
    /// One message of the L3 re-read: a finished assistant message is a step (counted once), and its text the
    /// report's when it is newer than what the stream gave.
    /// </summary>
    private void FeedMessage(JsonObject message)
    {
        if (Json.Str(message, "type") is not "assistant" || Json.Str(message, "id") is not { } id || Json.Str(message, "finish") is not { } finish)
        {
            return;
        }

        if (message["model"] is JsonObject model && Json.Str(model, "id") is { } modelId)
        {
            _ = _stepModels.TryAdd(id, modelId);
        }

        if (!Step(id, root: true, StepTokens.FromV2Message(message), message["tokens"] as JsonObject, finish))
        {
            return;
        }

        if (message["content"] is JsonArray content)
        {
            foreach (JsonObject part in content.OfType<JsonObject>().Where(p => Json.Str(p, "type") is "text"))
            {
                Text(id, Json.Str(part, "text"));
            }
        }

        if (_openStep == id)
        {
            _openStep = null;
        }
    }

    /// <summary>
    /// L2: the run cannot be metered any more; it is stopped (V2Stop) and ends as error.
    /// </summary>
    private void MeteringFailure(string reason)
    {
        _log("metering failed: " + reason);
        if (!MeteringFailed)
        {
            MeteringFailed = true;
            Notes.Add("metering failed: " + reason);
        }

        _requestStop(WorkerStop.MeteringFailure);
    }

    private void End(string outcome, string? note)
    {
        if (note is not null)
        {
            Notes.Add(note);
            _live?.SessionNote(note);
        }

        _live?.SessionEnded(outcome);
        _ = _ended.TrySetResult(new SessionEnd(outcome, note));
    }
}
