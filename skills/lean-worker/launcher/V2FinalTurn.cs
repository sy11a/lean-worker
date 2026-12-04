// Spec W2 on v2 (D13, plan P3-08): the budget cap's final turn of a worker session. At the cap the follower calls
// Reached (once; later calls change nothing), which first writes <runDir>/wrapup.json (reason: budget) synchronously on
// the follower's thread (the guard treats the marker as blocked, so a tool call chosen before the PATCHes land is
// refused too; review P3-08 m1), then, on a pool thread, never the follower's, the launcher
//   1. PATCHes the session's metadata with blocked: "budget" (the guard then refuses every tool but a write of
//      <runDir>/report.md),
//   2. PATCHes the session's permissions with its floor followed by deny-all-but-that-write (the second lock, measured
//      to apply mid-run in HX-M7-session-config: a call already chosen fails permission.rejected, later steps are not
//      offered the tool),
//   3. sends exactly one steer asking for the report (one input id per run, so a retry never doubles the turn, K5 b),
//      unless the session has already ended (a steer to an ended session would start a turn nobody follows) or the
//      run was closed during the lock (#248: the lock is completed, the log says so, no steer; also when a lock step
//      failed); a turn the steer starts after the follower saw the end is metered by one re-read after the stop, once
//      the session is idle (#249, SessionFollower.MeterAfterStopAsync: finished messages only, the meter only; a
//      session still active after the bound is StillRunning),
//   4. lets that turn end: the run waits for the session's end, but stops it once MaxSteps root steps ended after the
//      cap (the step in flight, the report write, the closing text),
//   5. stops through the one stop (V2Stop, run by WorkerProcess.FeedAndFollowAsync once the turn ended, whatever way).
// From the permissions PATCH on, a "No tool named X" failure counts as a refusal of X (#251, LockActive).
// A failed marker write, PATCH or steer does not leave the run uncapped: the stop is asked at once (fail closed) and
// Failure names each failed step for the summary. A failed lock step does not skip the other lock steps: the marker
// and both PATCHes are each attempted, so one failure never leaves the session less locked than it can be until the
// stop lands (m1); the steer is sent only when every lock step held. The turn has a time bound as well as a step bound:
// Deadline after Reached the stop is asked (m2), so a step that never ends does not run on to the run's timeout. A run
// dir with a glob character (*, ?, [, ]) is never written into the lock's patterns: that PATCH is refused and fails
// closed (m9).

using System.Text.Json.Nodes;

namespace LeanWorker;

internal sealed class V2FinalTurn
{
    /// <summary>
    /// The most root steps that may end after the cap's step before the run is stopped: the step in flight when the
    /// lock landed, a write of the report, the closing text.
    /// </summary>
    public const int MaxSteps = 3;

    /// <summary>
    /// The final turn's time bound (review P3-08 m2): this long after <see cref="Reached"/> the run's stop is asked
    /// (<see cref="WorkerStop.Meter"/>, through the one stop) whatever the steps did. Long enough for the step in flight
    /// to end and the report to be written, short enough that a capped run does not spend its whole timeout.
    /// </summary>
    public static readonly TimeSpan Deadline = TimeSpan.FromMinutes(3);

    private readonly ISessionControl _api;
    private readonly string _sessionId;
    private readonly SessionMeta _meta;
    private readonly JsonArray? _floor;
    private readonly string _runDir;
    private readonly Action<WorkerStop> _requestStop;
    private readonly Func<bool> _sessionEnded;
    private readonly Action<string> _log;
    private readonly Action? _writeMarker;
    private readonly TimeSpan _deadline;
    private readonly object _gate = new();
    private readonly TaskCompletionSource _settled = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _started;
    private int _steers;
    private int _steps;
    private readonly List<string> _failures = [];

    /// <summary>
    /// The final turn of session <paramref name="sessionId"/> (metadata <paramref name="meta"/>, created with the floor
    /// <paramref name="floor"/>, run dir <paramref name="runDir"/>); <paramref name="sessionEnded"/> says whether the
    /// session's end was seen, <paramref name="requestStop"/> asks the run's one stop. <paramref name="writeMarker"/>
    /// writes <c>&lt;runDir&gt;/wrapup.json</c> with the budget reason (<see cref="Meter.WriteBudgetMarkerFile"/>; null:
    /// no marker) and <paramref name="deadline"/> is the turn's time bound (null: <see cref="Deadline"/>); both are the
    /// tests' seams.
    /// </summary>
    public V2FinalTurn(ISessionControl api, string sessionId, SessionMeta meta, JsonArray? floor, string runDir,
                       Func<bool> sessionEnded, Action<WorkerStop> requestStop, Action<string> log,
                       Action? writeMarker = null, TimeSpan? deadline = null)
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
        (_writeMarker, _deadline) = (writeMarker, deadline ?? Deadline);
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
    /// The failed steps' notes, in order and joined with "; " (the run was stopped at once), or null.
    /// </summary>
    public string? Failure
    {
        get
        {
            lock (_gate)
            {
                return _failures.Count is 0 ? null : string.Join("; ", _failures);
            }
        }
    }

    /// <summary>
    /// The cap was reached: writes the budget marker on the caller's (the follower's) thread, then starts the lock and
    /// the steer on a pool thread and the turn's deadline, once; never throws.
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

        // m1: the local marker first, synchronously, so the guard blocks before the PATCHes land; a failed write goes
        // to the stop (fail closed) and the PATCHes are still attempted.
        if (_writeMarker is { } write)
        {
            _ = Step("the wrapup.json write (budget)", write);
        }

        _ = Task.Run(async () => await DeadlineAsync().ConfigureAwait(false), CancellationToken.None);
        _ = Task.Run(async () => await LockAsync().ConfigureAwait(false), CancellationToken.None);
    }

    /// <summary>
    /// m2: <see cref="Deadline"/> after the cap the stop is asked, unless the run was closed (its stop is under way)
    /// first (the timer is left to run out then: it asks nothing). Never throws.
    /// </summary>
    private async Task DeadlineAsync()
    {
        await Task.Delay(_deadline, TimeProvider.System, CancellationToken.None).ConfigureAwait(false);
        if (Closed)
        {
            return;
        }

        _log($"the budget cap's final turn: not ended {_deadline.TotalSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture)} s after the cap; stopping the session");
        _requestStop(WorkerStop.Meter);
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
            bool closedBefore = Closed;
            bool locked = await LockedAsync().ConfigureAwait(false);
            if (!locked && !closedBefore && Closed)
            {
                // #248 (minor 7b): the close came during the lock and a lock step failed (TakeSteer is not reached).
                _log("the budget cap's final turn: the session ended during the lock; a lock step failed, no steer was sent");
            }

            if (locked && TakeSteer()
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
    /// The two PATCHes (unless the run was closed first), each attempted whatever the other did (m1: a failed metadata
    /// PATCH still leaves the permissions lock tried before the stop lands); whether both held and the marker write
    /// (<see cref="Reached"/>) did not fail.
    /// </summary>
    private async Task<bool> LockedAsync()
    {
        if (Closed)
        {
            return false;
        }

        bool metadata = await StepAsync("the metadata PATCH (blocked: budget)", async () =>
            await _api.PatchSessionAsync(_sessionId, new JsonObject { ["metadata"] = _meta.WithBudgetBlock().ToJson() }, CancellationToken.None).ConfigureAwait(false)).ConfigureAwait(false);

        // #251: from the permissions PATCH on (set before it is sent: the server may apply it before its answer comes
        // back), a tool the lock removed fails "No tool named X", counted as a refusal of X.
        NoteLockActive();
        bool permissions = await StepAsync("the permissions PATCH (deny all but the report write)", async () =>
            await _api.PatchSessionAsync(_sessionId, new JsonObject { ["permissions"] = LockRules(_floor, _runDir) }, CancellationToken.None).ConfigureAwait(false)).ConfigureAwait(false);
        lock (_gate)
        {
            return metadata && permissions && _failures.Count is 0;
        }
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
            if (_closed)
            {
                // #248: the run's end (CloseAsync) came while the lock was applied: the lock was still completed (the
                // close waits for it), only the steer is not sent.
                _log("the budget cap's final turn: the session ended during the lock; the lock was completed, no steer was sent");
                return false;
            }

            if (ended)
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
    /// #251: told once, just before the permissions PATCH is sent, that the lock is active (the run's
    /// <see cref="Refusals.LockActive"/>; null: nobody is told). Set before <see cref="Reached"/> can be called.
    /// </summary>
    public Action? LockActive { get; set; }

    /// <summary>
    /// Tells <see cref="LockActive"/>; never throws (a failure is logged, the lock goes on).
    /// </summary>
    private void NoteLockActive()
    {
        try
        {
            LockActive?.Invoke();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not AccessViolationException and not StackOverflowException)
        {
            _log("the budget cap's final turn: the lock could not be noted for the refusals: " + EvidenceBlock.OneLine(ex.Message));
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
            Failed(step, ex);
            return false;
        }
    }

    /// <summary>
    /// The synchronous twin of <see cref="StepAsync"/> (the marker write on the follower's thread).
    /// </summary>
    private bool Step(string step, Action call)
    {
        try
        {
            call();
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not AccessViolationException and not StackOverflowException)
        {
            Failed(step, ex);
            return false;
        }
    }

    /// <summary>
    /// A failed step: noted (each one, in order) and the stop asked at once (fail closed).
    /// </summary>
    private void Failed(string step, Exception ex)
    {
        string note = $"the budget cap's final turn: {step} failed, so the session was stopped at once (W2, fail closed): {EvidenceBlock.OneLine(ex.Message)}";
        lock (_gate)
        {
            _failures.Add(note);
        }

        _log(note);
        _requestStop(WorkerStop.Meter);
    }

    /// <summary>
    /// The second lock: the session's floor (<paramref name="floor"/>, kept so the guard still finds its sandbox and the
    /// floor's denies), then deny every action, then allow only an edit or write of <c>&lt;runDir&gt;/report.md</c> and
    /// the <c>external_directory</c> access that write needs (the run dir lies outside the worktree), each path as
    /// written and as its real path. Rules are matched last-wins, so nothing the floor allowed survives. A run dir (as
    /// written or resolved) holding a glob character (<c>*</c>, <c>?</c>, <c>[</c>, <c>]</c>) would widen the allows, so
    /// it is refused with an <see cref="ArgumentException"/> (m9; the caller's step fails closed and names it).
    /// </summary>
    internal static JsonArray LockRules(JsonArray? floor, string runDir)
    {
        ArgumentNullException.ThrowIfNull(runDir);
        JsonArray rules = floor is null ? [] : (JsonArray)floor.DeepClone();
        rules.Add(Rule("*", "*", "deny"));
        string dir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(runDir));
        string[] roots = [.. new[] { dir, Path.TrimEndingDirectorySeparator(ResolvedPath.Of(dir)) }.Distinct(StringComparer.Ordinal)];
        if (Array.Find(roots, r => r.AsSpan().IndexOfAny(_globChars) >= 0) is { } globbed)
        {
            throw new ArgumentException($"the run dir '{globbed}' holds a glob character (*, ?, [ or ]), so it is not written into the lock's patterns", nameof(runDir));
        }

        foreach (string root in roots)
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

    // m9: the characters a permission pattern reads as a glob.
    private static readonly System.Buffers.SearchValues<char> _globChars = System.Buffers.SearchValues.Create("*?[]");

    private static JsonObject Rule(string action, string resource, string effect) =>
        new() { ["action"] = action, ["resource"] = resource, ["effect"] = effect };
}
