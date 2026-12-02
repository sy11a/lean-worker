// Spec W2 on v2 (D13, plan P3-08): the budget cap's final turn of a worker session. At the cap the follower calls
// Reached (once; later calls change nothing), and on a pool thread, never the follower's, the launcher
//   1. PATCHes the session's metadata with blocked: "budget" (the guard then refuses every tool but a write of
//      <runDir>/report.md),
//   2. PATCHes the session's permissions with its floor followed by deny-all-but-that-write (the second lock, measured
//      to apply mid-run in HX-M7-session-config: a call already chosen fails permission.rejected, later steps are not
//      offered the tool),
//   3. sends exactly one steer asking for the report (one input id per run, so a retry never doubles the turn, K5 b),
//      unless the session has already ended (a steer to an ended session would start a turn nobody follows),
//   4. lets that turn end: the run waits for the session's end, but stops it once MaxSteps root steps ended after the
//      cap (the step in flight, the report write, the closing text),
//   5. stops through the one stop (V2Stop, run by WorkerProcess.FeedAndFollowAsync once the turn ended, whatever way).
// A failed PATCH or steer does not leave the run uncapped: the stop is asked at once (fail closed) and Failure names the
// failed step for the summary. The run ends budget-exceeded either way.

using System.Text.Json.Nodes;

namespace LeanWorker;

internal sealed class V2FinalTurn
{
    /// <summary>
    /// The most root steps that may end after the cap's step before the run is stopped: the step in flight when the
    /// lock landed, a write of the report, the closing text.
    /// </summary>
    public const int MaxSteps = 3;

    private readonly ISessionControl _api;
    private readonly string _sessionId;
    private readonly SessionMeta _meta;
    private readonly JsonArray? _floor;
    private readonly string _runDir;
    private readonly Action<WorkerStop> _requestStop;
    private readonly Func<bool> _sessionEnded;
    private readonly Action<string> _log;
    private readonly object _gate = new();
    private readonly TaskCompletionSource _settled = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _started;
    private int _steers;
    private int _steps;
    private string? _failure;

    /// <summary>
    /// The final turn of session <paramref name="sessionId"/> (metadata <paramref name="meta"/>, created with the floor
    /// <paramref name="floor"/>, run dir <paramref name="runDir"/>); <paramref name="sessionEnded"/> says whether the
    /// session's end was seen, <paramref name="requestStop"/> asks the run's one stop.
    /// </summary>
    public V2FinalTurn(ISessionControl api, string sessionId, SessionMeta meta, JsonArray? floor, string runDir,
                       Func<bool> sessionEnded, Action<WorkerStop> requestStop, Action<string> log)
    {
        ArgumentNullException.ThrowIfNull(api);
        ArgumentNullException.ThrowIfNull(sessionId);
        ArgumentNullException.ThrowIfNull(meta);
        ArgumentNullException.ThrowIfNull(runDir);
        ArgumentNullException.ThrowIfNull(sessionEnded);
        ArgumentNullException.ThrowIfNull(requestStop);
        ArgumentNullException.ThrowIfNull(log);
        (_api, _sessionId, _meta, _floor, _runDir) = (api, sessionId, meta, floor, runDir);
        (_sessionEnded, _requestStop, _log) = (sessionEnded, requestStop, log);
    }

    /// <summary>
    /// Whether the cap was reached (<see cref="Reached"/> was called).
    /// </summary>
    public bool Started
    {
        get
        {
            lock (_gate)
            {
                return _started;
            }
        }
    }

    /// <summary>
    /// The steers sent: 0 or 1, never more.
    /// </summary>
    public int Steers
    {
        get
        {
            lock (_gate)
            {
                return _steers;
            }
        }
    }

    /// <summary>
    /// The failed step's note (the run was stopped at once), or null.
    /// </summary>
    public string? Failure
    {
        get
        {
            lock (_gate)
            {
                return _failure;
            }
        }
    }

    /// <summary>
    /// The cap was reached: starts the lock and the steer on a pool thread, once; never throws.
    /// </summary>
    public void Reached()
    {
        lock (_gate)
        {
            if (_started)
            {
                return;
            }

            _started = true;
            if (_closed)
            {
                // The run's stop is under way: nothing more is sent to the session.
                _ = _settled.TrySetResult();
                return;
            }
        }

        _ = Task.Run(async () => await LockAsync().ConfigureAwait(false), CancellationToken.None);
    }

    /// <summary>
    /// The run's end is reached and its stop comes next: no lock or steer starts from now on, and the one under way
    /// is awaited (each call is time-limited), so no steer reaches the session after the stop. Never throws.
    /// </summary>
    public Task CloseAsync()
    {
        lock (_gate)
        {
            _closed = true;
            if (!_started)
            {
                return Task.CompletedTask;
            }
        }

        return _settled.Task.WaitAsync(CancellationToken.None);
    }

    private bool _closed;

    private bool Closed
    {
        get
        {
            lock (_gate)
            {
                return _closed;
            }
        }
    }

    /// <summary>
    /// A root step ended: after the cap's, the <see cref="MaxSteps"/>th asks the stop.
    /// </summary>
    public void RootStepEnded()
    {
        lock (_gate)
        {
            if (!_started || ++_steps != MaxSteps)
            {
                return;
            }
        }

        _log($"the budget cap's final turn: {MaxSteps} steps ended after the cap; stopping the session");
        _requestStop(WorkerStop.Meter);
    }

    /// <summary>
    /// The lock and the steer; <see cref="CloseAsync"/> waits for its end (<c>_settled</c>), whatever way it ends.
    /// </summary>
    private async Task LockAsync()
    {
        try
        {
            if (await LockedAsync().ConfigureAwait(false) && TakeSteer()
                && await StepAsync("the steer asking for the report", async () =>
                    await _api.SteerAsync(_sessionId, SessionMeta.BudgetSteerId(_meta.Track, _meta.Run), SteerText(_runDir), CancellationToken.None).ConfigureAwait(false)).ConfigureAwait(false))
            {
                _log("the budget cap's final turn: session blocked, permissions locked, one steer sent");
            }
        }
        finally
        {
            _ = _settled.TrySetResult();
        }
    }

    /// <summary>
    /// The two PATCHes (unless the run was closed first); whether both held.
    /// </summary>
    private async Task<bool> LockedAsync()
    {
        return !Closed
               && await StepAsync("the metadata PATCH (blocked: budget)", async () =>
                   await _api.PatchSessionAsync(_sessionId, new JsonObject { ["metadata"] = _meta.WithBudgetBlock().ToJson() }, CancellationToken.None).ConfigureAwait(false)).ConfigureAwait(false)
               && await StepAsync("the permissions PATCH (deny all but the report write)", async () =>
                   await _api.PatchSessionAsync(_sessionId, new JsonObject { ["permissions"] = LockRules(_floor, _runDir) }, CancellationToken.None).ConfigureAwait(false)).ConfigureAwait(false);
    }

    /// <summary>
    /// Whether the one steer may be sent now: never twice, never after the session's end was seen or the run was
    /// closed (checked with the count under one lock, so <see cref="CloseAsync"/> either waits for this steer or stops
    /// it here).
    /// </summary>
    private bool TakeSteer()
    {
        bool ended = _sessionEnded();
        lock (_gate)
        {
            if (ended || _closed)
            {
                _log("the budget cap's final turn: the session ended before the steer; none was sent");
                return false;
            }

            if (_steers > 0)
            {
                return false;
            }

            _steers = 1;
            return true;
        }
    }

    /// <summary>
    /// One step of the lock; on a failure the stop is asked at once and the failure noted. Returns whether it held.
    /// </summary>
    private async Task<bool> StepAsync(string step, Func<Task> call)
    {
        try
        {
            await call().ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not AccessViolationException and not StackOverflowException)
        {
            string note = $"the budget cap's final turn: {step} failed, so the session was stopped at once (W2, fail closed): {EvidenceBlock.OneLine(ex.Message)}";
            lock (_gate)
            {
                _failure ??= note;
            }

            _log(note);
            _requestStop(WorkerStop.Meter);
            return false;
        }
    }

    /// <summary>
    /// The second lock: the session's floor (<paramref name="floor"/>, kept so the guard still finds its sandbox and the
    /// floor's denies), then deny every action, then allow only an edit or write of <c>&lt;runDir&gt;/report.md</c> and
    /// the <c>external_directory</c> access that write needs (the run dir lies outside the worktree), each path as
    /// written and as its real path. Rules are matched last-wins, so nothing the floor allowed survives.
    /// </summary>
    internal static JsonArray LockRules(JsonArray? floor, string runDir)
    {
        ArgumentNullException.ThrowIfNull(runDir);
        JsonArray rules = floor is null ? [] : (JsonArray)floor.DeepClone();
        rules.Add(Rule("*", "*", "deny"));
        string dir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(runDir));
        foreach (string root in new[] { dir, Path.TrimEndingDirectorySeparator(ResolvedPath.Of(dir)) }.Distinct(StringComparer.Ordinal))
        {
            string report = Path.Combine(root, ContinueFrom.ReportFile);
            rules.Add(Rule("edit", report, "allow"));
            rules.Add(Rule("write", report, "allow"));
            rules.Add(Rule("external_directory", root, "allow"));
            rules.Add(Rule("external_directory", root + "/*", "allow"));
            rules.Add(Rule("external_directory", report, "allow"));
        }

        return rules;
    }

    /// <summary>
    /// The steer's text: the run is capped, tools are blocked but the report write, the report is due now.
    /// </summary>
    public static string SteerText(string runDir)
    {
        return "The dollar budget of this run is spent. Every tool call is now refused, except writing " +
               Path.Combine(runDir, ContinueFrom.ReportFile) + ". " + Meter.HandoffInstruction;
    }

    private static JsonObject Rule(string action, string resource, string effect) =>
        new() { ["action"] = action, ["resource"] = resource, ["effect"] = effect };
}
