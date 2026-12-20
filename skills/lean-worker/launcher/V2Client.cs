// The worker step of a v2 run (spec I4, L1-L4, W5, S6), so LaunchRun only picks it: For builds the run client's command
// (the worker session's id is known from the run before it exists); RunAsync creates and confirms the worker session
// (agent and model by id in the create body, A1/A8; the system notes as its instruction entry, A1/G1), subscribes the
// follower (GET /api/event on a task of its own) before the client starts, runs the client through WorkerProcess with the drive (the run ends with the session, the stop is
// V2Stop's), waits for the session's end (bounded), then stops the follower; Finish settles the outcome from the
// session's end. The steps the follower and the stop take are appended to <run>/stderr.txt.launcher.

using System.Globalization;

namespace LeanWorker;

internal sealed class V2Client
{
    /// <summary>
    /// How long the run waits for the session's end after the client step returned (the stop already waited).
    /// </summary>
    public static readonly TimeSpan EndWait = TimeSpan.FromSeconds(30);

    // #249: the bound of the one re-read of the session's messages after the stop of a run whose final turn steered.
    internal static readonly TimeSpan LateTurnReadTimeout = TimeSpan.FromSeconds(15);

    // How often WaitOwnEndAsync reads the session after a crashed end.
    private static readonly TimeSpan _ownEndPoll = TimeSpan.FromSeconds(1);

    /// <summary>
    /// #351: how often the run's sweep re-checks the guard (one GET per tick, <see cref="V2WorkerChecks.SweepTickAsync"/>).
    /// </summary>
    public static readonly TimeSpan SweepStep = TimeSpan.FromSeconds(30);

    /// <summary>
    /// #351, round 3: how many consecutive sweep ticks without an answer the run rides out before it is stopped with
    /// the sweep's verdict — four ticks, about two minutes of <see cref="SweepStep"/>. A shorter outage rides out to
    /// the next tick (the server restarting under the run); an outage this long cannot vouch for the guard, and the
    /// post-run check still decides.
    /// </summary>
    public const int MaxBlindTicks = 4;

    private readonly V2Connection _server;
    private readonly string _ownerTrack;
    private readonly string _sessionId;
    private readonly RunSpec _spec;
    private readonly string _workingDirectory;
    private readonly string _logPath;
    private readonly object _logGate = new();

    /// <summary>
    /// The create's confirmed session (2026-12-20 review's MAJOR): its <see cref="SessionInfo.ProjectId"/> seeds the
    /// fresh <see cref="Opencode2Api"/> the follower, the stop and the final turn run on — instances that never saw
    /// the create answer.
    /// </summary>
    private SessionInfo? _session;

    private V2Client(V2Connection server, string ownerTrack, string sessionId, RunSpec spec, string workingDirectory, Prepared client, string logPath)
    {
        _server = server;
        _ownerTrack = ownerTrack;
        _sessionId = sessionId;
        _spec = spec;
        _workingDirectory = workingDirectory;
        Prepared = client;
        _logPath = logPath;
    }

    /// <summary>
    /// The run client's command (<see cref="Opencode2Runtime.ClientCommand(V2Home, V2Connection, string, string)"/>).
    /// </summary>
    public Prepared Prepared { get; }

    /// <summary>
    /// The session's end once <see cref="RunAsync"/> returned; null when it did not end in time.
    /// </summary>
    public SessionEnd? End { get; private set; }

    /// <summary>
    /// The follower met a metering failure (L2).
    /// </summary>
    public bool MeteringFailed { get; private set; }

    /// <summary>
    /// The follower's resumed-after-restart note (S6), or null.
    /// </summary>
    public string? ResumedAfterRestart { get; private set; }

    /// <summary>
    /// The stop's note of a session still running after it (M5), or null; the run is then never a success.
    /// </summary>
    public string? StillRunning { get; private set; }

    /// <summary>
    /// The follower's notes for the summary.
    /// </summary>
    public IReadOnlyList<string> Notes { get; private set; } = [];

    /// <summary>
    /// For a v2 run (<see cref="Options.Opencode2Server"/> set): the client of the run in <paramref name="spec"/>'s run
    /// dir, its worker session's id known (<see cref="Opencode2Runtime.WorkerMeta"/>) and the client's command built;
    /// the session is created in <see cref="RunAsync"/>. Null for any other run.
    /// </summary>
    public static V2Client? For(Options o, RunSpec spec, string workingDirectory, string stderrPath)
    {
        ArgumentNullException.ThrowIfNull(o);
        ArgumentNullException.ThrowIfNull(spec);
        if (o.Opencode2Server is not { } server)
        {
            return null;
        }

        // I5 refused a v2 launch without an owner track before anything was written.
        string ownerTrack = o.OwnerTrack ?? throw new LaunchException(OwnerKeys.NoTrackRefusal);
        V2Home home = o.Opencode2Home ?? throw new InvalidOperationException("a v2 run without its checked home");
        string passwordFile = o.Opencode2PasswordFile ?? throw new InvalidOperationException("a v2 run without its password file");
        string id = Opencode2Runtime.WorkerMeta(ownerTrack, spec.RunDir).SessionId();
        Prepared client = Opencode2Runtime.ClientCommand(home, server, id, workingDirectory);
        SandboxPaths sandbox = new(Path.GetFullPath(workingDirectory), home.Root, passwordFile, spec.RunDir, NativeMethods.EffectiveUid());
        return new V2Client(server, ownerTrack, id, spec, workingDirectory, client, stderrPath + ".launcher")
        {
            _sandbox = sandbox,
            _home = home,
            _entry = o.Opencode2Entry,
            _stopClock = o.StopClock,
        };
    }

    /// <summary>
    /// A round's arming of the launch's wake stop handler (<see cref="RoundWake.Arm"/>, review P3-09 m1).
    /// </summary>
    public static void ArmWake(Options o, V2Connection? server, string runDir) => RoundWake.Arm(o, server, runDir);

    /// <summary>
    /// The launcher's arming: through the server the round captured in <paramref name="outcome"/>
    /// (<see cref="Outcome.RoundServer"/>, #261).
    /// </summary>
    public static void ArmRoundWake(Options o, Outcome outcome, string runDir) => ArmWake(o, outcome?.RoundServer, runDir);

    /// <summary>
    /// The launcher's wake of the chain a round ends: through the server that round captured in
    /// <paramref name="outcome"/> (<see cref="Outcome.RoundServer"/>, #261; null: no wake); never throws.
    /// </summary>
    public static async Task<string?> WakeRoundEndAsync(Options o, RunStatus? live, string runDir, (string Status, int ExitCode) end, Outcome outcome,
        string stderrPath, params string?[] excluded)
    {
        string? state = await WakeChainEndAsync(o, outcome?.RoundServer, live, runDir, end, outcome!, stderrPath, excluded).ConfigureAwait(false);
        return state;
    }

    /// <summary>
    /// The wake of the chain a round ends (<see cref="RoundWake.SendAsync"/>, review P3-09 M3) through that round's own
    /// <paramref name="server"/> (null: the round was not a v2 run, no wake; #261); never throws.
    /// </summary>
    public static async Task<string?> WakeChainEndAsync(Options o, V2Connection? server, RunStatus? live, string runDir, (string Status, int ExitCode) end,
        Outcome outcome, string stderrPath, params string?[] excluded)
    {
        string? state = await RoundWake.SendAsync(o, server, live, runDir, end, outcome, stderrPath, excluded).ConfigureAwait(false);
        return state;
    }

    /// <summary>
    /// At the chain's end (spec K1-K5, plan G13: v1 and Claude-worker runs keep the unit's completion notice, so they get
    /// none; review P3-09 M3: Launcher.RunAsync calls it through LaunchRun.WakeAsync, after the result block or after an
    /// exception): the wake of the v2 run in <paramref name="runDir"/> that ended with <paramref name="end"/> (its status
    /// and the launcher's exit code), with its refused actions from <paramref name="outcome"/>, its sends noted next to
    /// the run's stderr path (<paramref name="round"/>), unless the round's gate goes on to another round (the chain's
    /// last round wakes). A msg-relay found on PATH may not lie in <paramref name="excluded"/> (null: the run dir only);
    /// <paramref name="stop"/> is the stop handler the round armed (null: one is armed for the wake).
    /// <see cref="RunWake"/> sends it through <paramref name="server"/>, the server of the round that ends the chain
    /// (<see cref="Outcome.RoundServer"/>, captured by that round right after its runtime was resolved, #261): null when
    /// that round was not a v2 run, and then there is no launcher wake (G13: the unit's own notice wakes it), whatever
    /// another round of the chain used. Returns the wake's end state (<c>delivered</c> or <c>undelivered</c>), null when
    /// there was none. Never throws (m6), and changes neither the status nor the exit code.
    /// </summary>
    public static async Task<string?> WakeOwnerAsync(Options o, V2Connection? server, RunStatus? live, string runDir, (string Status, int ExitCode) end,
                                                     Outcome outcome, (string StderrPath, bool ChainGoesOn) round, IReadOnlyList<string>? excluded = null,
                                                     RunWake.WakeStop? stop = null)
    {
        // Decided by the round that ends the chain (#261), never by the shared options' current server.
        if (server is null || o?.OwnerTrack is null || round.ChainGoesOn || string.IsNullOrEmpty(runDir))
        {
            return null;
        }

        string notePath = Path.Combine(runDir, "stderr.txt.launcher");
        try
        {
            IReadOnlyList<string> refused;
            try
            {
                refused = outcome?.RefusedLines() ?? [];
            }
            catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
            {
                // The wake still goes; summary.json and the result block list what was refused.
                refused = [];
            }

            notePath = (string.IsNullOrEmpty(round.StderrPath) ? Path.Combine(runDir, "stderr.txt") : round.StderrPath) + ".launcher";
            RunWake.Ended ended = new(runDir, end.Status, end.ExitCode, refused, notePath, excluded ?? [runDir], outcome?.ModelLine, outcome?.ReviewLine);
            return await RunWake.SendAsync(o, server, live, ended, stop).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
        {
            // RunWake.SendAsync throws nothing itself; this keeps anything around it from reaching the launch's catch, and
            // still says so in the launcher log and on stderr (issue #262: never silently nothing).
            RunWake.Note(notePath, "wake failed: " + ex.Message);
            await RunWake.ErrorLineAsync($"wake: not delivered to track {ContextLine.Escape(o.OwnerTrack)}: {ContextLine.Escape(ex.Message)}; see {ContextLine.Escape(notePath)} (K4)").ConfigureAwait(false);
            try
            {
                live?.Wake(UndeliveredLog.Undelivered);
            }
            catch (Exception write) when (write is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
            {
                // The launcher log line above still says it.
            }

            return UndeliveredLog.Undelivered;
        }
    }

    /// <summary>
    /// The note naming the worker session: its id, track and generation (W4).
    /// </summary>
    private string SessionNote() => string.Create(CultureInfo.InvariantCulture, $"opencode 2 session {_sessionId} (track {_ownerTrack}, worker, generation {_spec.Generation})");

    // The paths the session's floor and its tool-shell sandbox are built from (spec P1, section 8a).
    private SandboxPaths? _sandbox;

    // The checked home and the accepted version entry: the plugin list is checked against them again for the session's
    // location after the create and after the run (spec P2; null only in a unit test that builds no launch).
    private V2Home? _home;
    private OpencodeVersion? _entry;

    // The stop's clock (<see cref="Options.StopClock"/>): null is V2Stop's own TimeProvider.System.
    private TimeProvider? _stopClock;

    // The floor the worker session was created with: the cap's second lock keeps it ahead of its deny-all (W2).
    private System.Text.Json.Nodes.JsonArray? _floor;

    // #234: the git-copy import of the run (the plan resolved at launch, before the worker), or null.
    internal GitImport.Plan? ImportPlan { get; private set; }

    /// <summary>
    /// #351: why the sweep found the guard lost or the answer foreign during the run (the check after the run, m8,
    /// would find the same too; this one found it first), or null. The run is then never a success and was stopped.
    /// </summary>
    public string? GuardLost { get; private set; }

    /// <summary>
    /// #351, the sweep: every <see cref="SweepStep"/> while the run client works, ONE
    /// <c>GET /api/plugin?location[directory]=&lt;the session's directory&gt;</c> (<see cref="V2WorkerChecks.SweepTickAsync"/>):
    /// the guard must still be active for the session's location, the answer still be for it, and the list still hold
    /// only the pinned plugins. A definitive failure (a <see cref="LaunchException"/> that is neither the exit-8
    /// refusal the transport wraps nor a 5xx answer) notes <see cref="GuardLost"/> — the run is never a success — and
    /// asks the stop, so a lost guard stops the run the way the post-run check fails it (V2Client.PluginsAfterRunAsync,
    /// m8). A transport failure is ridden out: the next tick reads again, and the post-run check decides. These are
    /// (a) a socket error (<see cref="HttpRequestException"/> or <see cref="IOException"/>), (b) the exit-8 refusal
    /// <see cref="V2Call"/> wraps every timeout, socket failure and refused password in
    /// (<see cref="LaunchRefusedException"/> with <see cref="LaunchRefused.ServerDown"/>), and (c) a 5xx answer (an
    /// HTTP status of 500 or more, a <see cref="LaunchException"/> with its <see cref="LaunchException.HttpStatus"/>:
    /// the server restarting under the run, as L3 reads it). The ride-out is bounded (<see cref="MaxBlindTicks"/>):
    /// a run of consecutive ticks with no answer stops the run with the same verdict — a server that cannot be read
    /// that long cannot vouch for the guard — and the post-run check still decides. Ends with
    /// <paramref name="cancellationToken"/>.
    /// </summary>
    private async Task SweepAsync(Action<WorkerStop> requestStop, CancellationToken cancellationToken)
    {
        if (_home is not { } home || _entry is not { } entry)
        {
            return;
        }

        int blind = 0;
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(SweepStep, TimeProvider.System, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            try
            {
                await V2WorkerChecks.SweepTickAsync(_server, home, entry, _workingDirectory, cancellationToken).ConfigureAwait(false);
                blind = 0;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException
                || (ex is LaunchRefusedException refused && refused.ExitCode is LaunchRefused.ServerDown)
                || ex is LaunchException { HttpStatus: >= 500 })
            {
                // Not a verdict: the server did not answer (a socket error, or the exit-8 refusal V2Call wraps every
                // timeout and socket failure in, #351 round 2) or is restarting under the run (a 5xx, as L3 reads
                // it). The next tick reads again; the post-run check decides — until the ride-out limit.
                blind++;
                Log($"the guard re-check could not read the plugin list this tick ({blind.ToString(CultureInfo.InvariantCulture)} without an answer, {MaxBlindTicks.ToString(CultureInfo.InvariantCulture)} is the limit): " + LaunchException.ShownOf(ex));
                if (blind >= MaxBlindTicks)
                {
                    LostGuard($"the guard re-check got no answer from the opencode 2 server for {blind.ToString(CultureInfo.InvariantCulture)} consecutive ticks, so whether the guard is still active cannot be read any more (D16, spec P2); the run is stopped and the plugin check after the run decides", requestStop);
                    return;
                }
            }
            catch (Exception ex) when (ex is LaunchException)
            {
                LostGuard("the guard re-check failed during the run (D16, spec P2): " + ex.Message, requestStop);
                return;
            }
        }
    }

    /// <summary>
    /// The run's guard re-check (<see cref="SweepAsync"/>) with the cancellation that ends it (the WatchFeed shape:
    /// the loops held, cancelled first, then awaited).
    /// </summary>
    private sealed class Sweep : IDisposable
    {
        private readonly CancellationTokenSource _checks = new();
        private readonly List<Task> _running = [];

        public void Start(Func<CancellationToken, Task> run) => _running.Add(run(_checks.Token));

        public void Dispose() => _checks.Dispose();

        /// <summary>
        /// Cancelled first, then awaited: a tick's stop request lands before the after-work reads its verdict, and the
        /// sweep's own handling never lets a cancelled tick throw.
        /// </summary>
        public async Task EndAsync()
        {
            await _checks.CancelAsync().ConfigureAwait(false);
            try
            {
                await Task.WhenAll(_running).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is LaunchException or HttpRequestException or IOException or OperationCanceledException)
            {
                // The sweep's own handling has covered every verdict.
            }
        }
    }

    private Sweep StartSweep(Action<WorkerStop> requestStop)
    {
        Sweep sweep = new();
        sweep.Start(async token => await SweepAsync(requestStop, token).ConfigureAwait(false));
        return sweep;
    }

    /// <summary>
    /// #351: the sweep's verdict is kept once (the note of the run), and the session is stopped like any other stop
    /// the run asks for (N1).
    /// </summary>
    private void LostGuard(string why, Action<WorkerStop> requestStop)
    {
        if (GuardLost is not null)
        {
            return;
        }

        GuardLost = why;
        Log(why);
        requestStop(WorkerStop.MeteringFailure);
    }

    /// <summary>
    /// #234: the private git dir copy of this run's git-writing profile imported into the real git dir (its new
    /// objects and its branch ref; <see cref="GitImport.ImportAsync"/>, pinned config). Called by LaunchRun's
    /// after-worker pass with <paramref name="trusted"/> = no git metadata tampering found: an untrusted repository
    /// takes nothing (a note, not a failure — the run is already out of scope). Returns why the import refused or
    /// failed, or null when nothing is wrong (nothing to import, or the commit landed): the caller fails the run
    /// with a non-null answer (#234 round 2 — the worker's report may name a commit that did not land, so the run
    /// must not stay a success), and the notes carry the same why.
    /// </summary>
    internal async Task<string?> ImportGitCopyAsync(bool trusted, List<string> notes)
    {
        ArgumentNullException.ThrowIfNull(notes);
        if (ImportPlan is not { } plan)
        {
            return null;
        }

        if (!trusted)
        {
            notes.Add("git-copy: the private git dir copy is not imported: the run's git metadata changed, so the repository is out of scope (git-metadata)");
            return null;
        }

        string? failed = await GitImport.ImportAsync(plan, notes).ConfigureAwait(false);
        return failed;
    }

    /// <summary>
    /// The plugin check after the run (m8): why it failed (a plugin outside the pinned set appeared, or the guard is no
    /// longer active, during the run), or null. The run is then never a success.
    /// </summary>
    public string? PluginsAfterRun { get; private set; }

    /// <summary>
    /// The worker step: the worker session created with its agent, model and floor and confirmed (its id noted in
    /// <paramref name="notes"/> and recorded in status.json; the system notes, <c>system.md</c> of the run dir, as its
    /// instruction entry), the follower subscribed (its first connection's failure is thrown: exit 8 for a server that
    /// does not answer), the client run with <paramref name="taskText"/> on stdin and its stdout kept as
    /// <paramref name="streamPath"/> (never metered, L2), the session's end awaited, the follower stopped. The cap
    /// flag is set only for a stop the meter asked for (cap or no-usage).
    /// </summary>
    public async Task<(int ExitCode, bool TimedOut, bool CapKilled)> RunAsync(string taskText, string streamPath, string stderrPath, int timeoutMinutes,
                                                                               Meter meter, Outcome outcome, RunStatus? live, List<string> notes)
    {
        ArgumentNullException.ThrowIfNull(notes);
        ArgumentNullException.ThrowIfNull(outcome);
        outcome.Refused ??= new Refusals();
        await CreateSessionAsync().ConfigureAwait(false);

        // M1: the guard must be active for the session's own location, not only the server's default one; before the
        // client starts, so a refusal runs no tool. #350: a null version entry is refused, never skipped silently.
        if (_home is { } home)
        {
            await V2WorkerChecks.CheckPluginsAtAsync(_server, home, EntryOrRefuse(), _workingDirectory, CancellationToken.None).ConfigureAwait(false);
        }

        notes.Add(SessionNote());
        live?.SessionCreated(_sessionId);
        using Opencode2Api api = SeededApi();
        V2Drive? drive = null;
        void RequestStop(WorkerStop reason) => drive?.Request(reason);
        SessionFollower follower = Follower(api, meter, outcome, live, reason => RequestStop(reason));
        V2Stop stop = new(api, _sessionId, line => Log(line), _stopClock);
        drive = new V2Drive(async token => await follower.WaitEndedAsync(token).ConfigureAwait(false),
            async (target, why) =>
            {
                // #339: an end the follower recorded before the stop began (a steer's late turn) proves nothing: the stop must not trust it.
                await stop.StopAsync(target, async token => await WaitOwnEndAsync(follower, api, token).ConfigureAwait(false), why,
                    () => follower.End is { Outcome: not null and not SessionEnd.Crashed }, CancellationToken.None).ConfigureAwait(false);
                if (stop.StillRunning is not { } running)
                {
                    return;
                }

                // The session runs on past its stop: status shows it (a later real end overwrites the state).
                live?.SessionNote(running);
                live?.SessionEnded(V2Stop.StillRunningState);
            },
            async (code, token) => await follower.ClientExitedAsync(code, token).ConfigureAwait(false),
            async () => await InterruptQuietlyAsync(api).ConfigureAwait(false),
            () => follower.End is { Outcome: not SessionEnd.Crashed },
            follower.FinalTurn);
        using V2Drive driven = drive;
        using Sweep sweep = StartSweep(reason => RequestStop(reason));
        try
        {
            return await WhileFollowingAsync(follower, async () =>
            {
                (int exitCode, bool timedOut, bool capKilled) = await Launcher.RunWorkerAsync(Prepared, taskText, streamPath, stderrPath, timeoutMinutes,
                    _ => true, _ => false, live, drive).ConfigureAwait(false);
                await WaitEndAsync(follower).ConfigureAwait(false);

                // The stop reason read again after the end wait: a cap reached on a step metered during the stop, the
                // client's grace or this wait is the run's stop too, never a success (minor 1).
                return (exitCode, timedOut, (capKilled && Prepared.StoppedByMeter) || drive.Reason is WorkerStop.Meter);
            }).ConfigureAwait(false);
        }
        finally
        {
            // The sweep first (a tick's stop request lands before the after-work reads its verdict), cancelled, then awaited.
            await sweep.EndAsync().ConfigureAwait(false);
            await AfterRunAsync(follower, stop, outcome, live).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// #350: the version entry the guard-active check before the run client starts needs; a missing one (production
    /// <see cref="Options"/> always sets it) is refused, naming what could not be checked — never a silent skip.
    /// </summary>
    private OpencodeVersion EntryOrRefuse() =>
        _entry ?? throw new LaunchException("the guard-active check before the run client starts has no opencode 2 version entry, so whether the guard is active for " + ContextLine.Escape(_workingDirectory) + " cannot be checked (M1, spec P2)");

    /// <summary>
    /// The run's follower, with the cap's final turn (W2: the budget wrapup.json written on the follower's thread, the
    /// metadata block, the permissions lock over the session's floor, one steer, then the one stop, with a deadline)
    /// that <paramref name="requestStop"/> stops.
    /// </summary>
    private SessionFollower Follower(Opencode2Api api, Meter meter, Outcome outcome, RunStatus? live, Action<WorkerStop> requestStop)
    {
        SessionFollower follower = new(api, _sessionId, meter, outcome, live, _spec.Model, requestStop, line => Log(line));
        follower.FinalTurn = new V2FinalTurn(api, _sessionId, Opencode2Runtime.WorkerMeta(_ownerTrack, _spec.RunDir, _spec.Generation), _floor,
            _spec.RunDir, () => follower.End is not null, requestStop, line => Log(line), () => meter.WriteBudgetMarkerFile())
        {
            // #251: refusals after the permissions lock ("No tool named X") are counted from the PATCH on.
            LockActive = () => (outcome.Refused ??= new Refusals()).LockActive(),
        };
        return follower;
    }

    /// <summary>
    /// After the run, the follower stopped: its end, failures and notes kept (a failed step of the cap's final turn
    /// too); the refusals settled (M6: the rejected asks no failure joined are counted now); the plugin list checked
    /// again (m8). The sweep was cancelled and awaited by the caller first.
    /// </summary>
    private async Task AfterRunAsync(SessionFollower follower, V2Stop stop, Outcome outcome, RunStatus? live)
    {
        // #249: a steer sent as the session ended may have started a turn the follower (stopped at the end) never saw;
        // the follower has stopped and the run's stop has completed here, so one bounded re-read meters it (never throws).
        // M2: it waits (bounded) for the session to be idle first; one still active is StillRunning (never a success).
        string? lateRunning = null;
        if (follower.FinalTurn is { Steers: > 0 })
        {
            lateRunning = await follower.MeterAfterStopAsync(LateTurnReadTimeout).ConfigureAwait(false);
            if (lateRunning is not null && stop.StillRunning is null)
            {
                live?.SessionNote(lateRunning);
                live?.SessionEnded(V2Stop.StillRunningState);
            }
        }

        End = follower.End;
        MeteringFailed = follower.MeteringFailed;
        ResumedAfterRestart = follower.ResumedAfterRestart;
        StillRunning = stop.StillRunning ?? lateRunning;
        outcome.Denials = outcome.Refused?.Total ?? outcome.Denials;
        PluginsAfterRun = await PluginsAfterRunAsync().ConfigureAwait(false);
        List<string> all = [.. follower.Notes];
        if (StillRunning is { } running)
        {
            all.Add(running);
        }

        if (PluginsAfterRun is { } drift)
        {
            all.Add(drift);
        }

        // #351: the sweep's mid-run verdict of a lost or foreign guard.
        if (GuardLost is { } lost)
        {
            all.Add(lost);
        }

        // W2: a failed step of the cap's final turn (the run was stopped at once) is named in the summary.
        if (follower.FinalTurn?.Failure is { } failed)
        {
            all.Add(failed);
        }

        Notes = all;
    }

    /// <summary>
    /// m8: the plugin list checked again for the session's location after the run (a plugin dropped into a project
    /// plugin folder during the run is hot-loaded by the server); the failure as a note, or null.
    /// </summary>
    private async Task<string?> PluginsAfterRunAsync()
    {
        if (_home is not { } home || _entry is not { } entry)
        {
            return null;
        }

        try
        {
            await V2WorkerChecks.CheckPluginsAtAsync(_server, home, entry, _workingDirectory, CancellationToken.None).ConfigureAwait(false);
            return null;
        }
        catch (Exception ex) when (ex is LaunchException or HttpRequestException or IOException or OperationCanceledException)
        {
            Log("plugin check after the run failed: " + ex.Message);
            return "the plugin check after the run failed (D16, spec P2): " + ex.Message;
        }
    }

    /// <summary>
    /// What V2Stop waits for: the session's own end. The follower's own end (crashed: the server lost, a restart that
    /// cut the session, the client gone while the session was not running) is not the session's: from then on the
    /// session's state on the server decides (its outcome, or the session gone), read every second; a state that cannot
    /// be read is not an end. So a stop after a crashed end goes on to its confirm and records a session still running.
    /// A follower that stopped without an end (it died on an exception: a metering failure) will bring no end either, so
    /// the server is read the same way then (minor C), not only after a crashed end.
    /// </summary>
    private async Task WaitOwnEndAsync(SessionFollower follower, ISessionApi api, CancellationToken cancellationToken)
    {
        Task<SessionEnd> ended = follower.WaitEndedAsync(cancellationToken);
        _ = await Task.WhenAny(ended, follower.WaitStoppedAsync(cancellationToken)).ConfigureAwait(false);

        // The end is written before the follower stops, so a stopped follower without one has none to bring.
        bool deadFollower = !ended.IsCompleted && follower.HasStopped && follower.End is null;
        if (!deadFollower)
        {
            SessionEnd end = await ended.ConfigureAwait(false);
            if (end.Outcome is not SessionEnd.Crashed)
            {
                return;
            }
        }

        while (true)
        {
            try
            {
                SessionState? state = await api.SessionStateAsync(_sessionId, cancellationToken).ConfigureAwait(false);
                if (state?.Ended is not false)
                {
                    return;
                }
            }
            catch (LaunchException)
            {
                // Unreadable: not an end; the stop's confirm records it.
            }

            await Task.Delay(_ownEndPoll, TimeProvider.System, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The interrupt of a run that failed on the way (W5 before the client's group is signalled); never throws.
    /// </summary>
    private async Task InterruptQuietlyAsync(Opencode2Api api)
    {
        try
        {
            bool interrupted = await api.InterruptAsync(_sessionId, CancellationToken.None).ConfigureAwait(false);
            Log($"interrupt after a launcher failure: {(interrupted ? "interrupted" : "nothing was running")}");
        }
        catch (Exception ex) when (ex is LaunchException or HttpRequestException or IOException or OperationCanceledException)
        {
            Log("interrupt after a launcher failure failed: " + ex.Message);
        }
    }

    /// <summary>
    /// The worker session (spec I4, L1, A1/A8): created with the build agent and the model by id and confirmed under
    /// the id the client's command names, then the system notes as its instruction entry (A1/G1).
    /// </summary>
    private async Task CreateSessionAsync()
    {
        string systemFile = Path.Combine(_spec.RunDir, "system.md");
        string? instructions = File.Exists(systemFile)
            ? await File.ReadAllTextAsync(systemFile, Json.Utf8, CancellationToken.None).ConfigureAwait(false)
            : null;
        // The session's directory is checked again (a worktree is made after the launch checks, D16 item 1); the floor
        // and the sandbox folders exist before the session does.
        SandboxPaths sandbox = _sandbox ?? throw new InvalidOperationException("a v2 client without its sandbox paths");
        V2WorkerChecks.RefuseProjectPlugins(_workingDirectory);
        await V2WorkerChecks.RefuseSubmodulesAsync(_workingDirectory).ConfigureAwait(false);
        WorkerSessionBody body = Opencode2Runtime.WorkerBody(_spec, sandbox);
        _floor = body.Permissions;
        FloorV2.CreateSandboxFolders(sandbox);
        // #234: the private git dir copy of a git-writing profile (made before the session exists; null when there is
        // nothing to copy), with the pin and the launch-time branch sha resolved here, before the worker runs.
        ImportPlan = FloorV2.GitWritable(_spec) ? await GitImport.PlanAsync(sandbox).ConfigureAwait(false) : null;
        _session = await Opencode2Runtime.CreateConfirmedWorkerSessionAsync(_server, _ownerTrack, _spec.RunDir, _workingDirectory,
            body, instructions, _spec.Generation, CancellationToken.None).ConfigureAwait(false);
        _ = string.Equals(_session.Id, _sessionId, StringComparison.Ordinal)
            ? _session.Id
            : throw new LaunchException($"the opencode 2 session {ContextLine.Escape(_session.Id)} is not {_sessionId}, the one the run client names");
    }

    /// <summary>
    /// The run's api, opened fresh and seeded with the create's confirmed session's project (2026-12-20 review's
    /// MAJOR): the follower, the stop and the final turn run on it, and its session-scoped calls are scoped from the
    /// first one on.
    /// </summary>
    private Opencode2Api SeededApi()
    {
        Opencode2Api api = new(_server);
        if (_session is { } session)
        {
            api.Seed(session.Id, session.ProjectId);
        }

        return api;
    }

    /// <summary>
    /// Runs <paramref name="body"/> while <paramref name="follower"/> follows on a task of its own: the body starts
    /// only once the first event stream is open (so no event of the client is missed); the follower is stopped after.
    /// </summary>
    private async Task<T> WhileFollowingAsync<T>(SessionFollower follower, Func<Task<T>> body)
    {
        using CancellationTokenSource cancel = new();
        Task following = Task.Run(async () => await follower.RunAsync(cancel.Token).ConfigureAwait(false), cancel.Token);
        try
        {
            Task<long> connected = follower.WaitConnectedAsync(cancel.Token);
            if (await Task.WhenAny(connected, following).ConfigureAwait(false) != connected)
            {
                await following.ConfigureAwait(false);
                throw new LaunchException("the event stream of the opencode 2 server ended before it opened");
            }

            long pid = await connected.ConfigureAwait(false);
            Log($"GET /api/event open (server pid {pid.ToString(CultureInfo.InvariantCulture)}); starting the run client");
            return await body().ConfigureAwait(false);
        }
        finally
        {
            await cancel.CancelAsync().ConfigureAwait(false);
            try
            {
                await following.ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is LaunchException or HttpRequestException or IOException or OperationCanceledException)
            {
                Log("follower stopped: " + ex.Message);
            }
        }
    }

    /// <summary>
    /// After the client step: the session's end, up to <see cref="EndWait"/>.
    /// </summary>
    private async Task WaitEndAsync(SessionFollower follower)
    {
        using CancellationTokenSource wait = new(EndWait, TimeProvider.System);
        try
        {
            _ = await follower.WaitEndedAsync(wait.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Log($"the session did not end within {EndWait.TotalSeconds.ToString(CultureInfo.InvariantCulture)} s after the client step");
        }
    }

    /// <summary>
    /// Settles <paramref name="o"/> from the session's end (<see cref="Finish(Outcome, SessionEnd, bool, bool)"/>),
    /// adds the follower's notes to <paramref name="notes"/>, and returns the run's status when the session decides it
    /// (<c>crashed</c>: a session a plain serve restart cut, or a server lost for good, S6; <c>error</c>: a metering
    /// failure, L2, a session resumed after a restart, S6, or one still running after its stop, W5, so a wrap-up never
    /// turns it into <c>wrapped-up</c>), else null.
    /// </summary>
    public string? Finish(Outcome o, List<string> notes)
    {
        ArgumentNullException.ThrowIfNull(notes);
        notes.AddRange(Notes);
        bool error = ResumedAfterRestart is not null || StillRunning is not null || PluginsAfterRun is not null || GuardLost is not null;
        Finish(o, End, MeteringFailed, error);
        if (End?.Outcome is SessionEnd.Crashed)
        {
            return "crashed";
        }

        return MeteringFailed || error ? "error" : null;
    }

    /// <summary>
    /// W2: after the worker step, the worker's own <c>report.md</c> in the run dir (the launcher writes report.md only
    /// later; the guard lets a blocked session write only that file), read once with the launcher's bounded, no-link
    /// read (<see cref="ContinueFrom.ReadRunReport"/>); null when there is none, and one the read refuses (a link, not a
    /// regular file, over 1 MiB) is noted in <paramref name="notes"/> and not used.
    /// </summary>
    public string? WorkerReport(List<string> notes)
    {
        ArgumentNullException.ThrowIfNull(notes);
        string? report = ContinueFrom.RunReportText(_spec.RunDir, out string? problem);
        if (report is not null)
        {
            notes.Add("the report is the worker's own report.md (W2)");
        }
        else if (problem is not null)
        {
            notes.Add($"the worker's report.md {problem}; it is not used (W2)");
        }

        return report;
    }

    /// <summary>
    /// The outcome of a v2 run from its session's end (not the client's exit, L1): a result needs text, a last step
    /// that did not ask for tools and <c>succeeded</c>; a session that did not succeed, a metering failure, or a
    /// session resumed after a server restart (its cut call redone) is an error, never a clean success.
    /// </summary>
    public static void Finish(Outcome o, SessionEnd? end, bool meteringFailed, bool resumed)
    {
        ArgumentNullException.ThrowIfNull(o);
        bool succeeded = end?.Outcome is "succeeded";
        // #121b: the final step's own reason decides — a step that finished on the provider's error reasons
        // produced nothing usable, so text an earlier step of the message left is not a result, whatever the
        // session's end says.
        bool failed = o.LastStepReason is "error" or "content-filter" or "other" or "unknown" && o.LastStepOutput is 0;
        o.HasResult = !failed && succeeded && o.Texts.Count > 0 && o.LastStepReason is not "tool-calls";
        // The provider's finish reason of the final step is the run's terminal reason (#115, #121b).
        if (o.LastStepReason is "length" or "error" or "content-filter" or "other" or "unknown")
        {
            o.TerminalReason = o.LastStepReason;
        }

        o.TerminalReason ??= end?.Outcome;
        o.IsError = !succeeded || meteringFailed || resumed;
        o.Report = string.Join('\n', o.Texts).Trim();
        o.Subtype = o.IsError ? "error" : "success";
    }

    /// <summary>
    /// The log, best effort (minor 5): a log that cannot be written must not abort the stop, the interrupt or the
    /// follower halfway; the run's status and notes still say what happened.
    /// </summary>
    private void Log(string line)
    {
        try
        {
            lock (_logGate)
            {
                File.AppendAllText(_logPath, $"{DateTimeOffset.Now.ToString("o", CultureInfo.InvariantCulture)} opencode 2: {line}{Environment.NewLine}", Json.Utf8);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // Dropped: the log is the only thing lost.
        }
    }
}
