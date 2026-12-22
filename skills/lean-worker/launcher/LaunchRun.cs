// LeanWorker: a single run. Each phase is its own method; RunAsync drives them in order and returns the exit code.

using System.Globalization;
using System.Text.Json.Nodes;

namespace LeanWorker;

internal sealed class LaunchRun
{
    private readonly Options _o;

    // LoadProfileAsync
    private string _runsRoot = string.Empty;
    private JsonObject? _prevSummary;

    /// <summary>
    /// #359: the continued run's task.md, read once through the pinned run dir (<see cref="LoadPrevious"/>).
    /// </summary>
    private string? _prevTask;
    private string? _profileName;
    private JsonObject? _profile;

    // The launch's role (Z50-Z53, Z56): the name the run record carries, the role as the tiers leave it (its
    // chain, its family, its declared test paths), the run --review-of names, and the refusals a role decides.
    // The review policy's doing (Z71-Z74) is the review role's doing and lives on RoleLaunch.
    private RoleLaunch _roles = RoleLaunch.Inactive;

    // The workspace root (Workspace.ResolveAsync): the git working tree of the task file or
    // continue-from run dir, else that directory itself. Every anchor that used to read the
    // launcher's own working directory reads this instead — the worker's cwd/PWD, the write-scope
    // snapshot, the <repo> token, gate command resolution and the gate child's cwd.
    // With --worktree it becomes the worktree the run owns: the worker, the write scope and the
    // gate work there, while the run directory and the ledger stay in the repository the launcher
    // was called in.
    private string _workspaceRoot = string.Empty;

    // The repository the launcher was called in: the worktree is created there and removed from
    // there, and the run's own bookkeeping (the run directory, the ledger) stays there.
    private string _invokingRoot = string.Empty;

    // The worktree this run owns (--worktree): created before the worker starts, and removed again
    // when the run leaves nothing behind. It carries what became of it, which the summary and the
    // evidence block record.
    private WorktreeRun? _worktree;

    // The train this run works in (the worktree policy, Z30-Z35): the key the keyed worktree is declared by
    // (--worktree-key, else the scope the task declares), and the pull-request unit the repository names
    // (worktree.pullRequest, train by default). Null for a launch without a key: today's --worktree and
    // checkout runs. The claim itself is held on the options (one launch, many rounds, one claim), and the
    // run never decides over a train's worktree (Z35) — the sweep does, on merge.
    private string? _trainKey;
    private string? _trainPullRequest;

    // ResolvePriceBookAndChain (price book + context line + runtime policy + chain), before the worktree
    private PriceBook? _prices;
    private readonly List<string> _notes = [];
    private ModelChain? _models;
    private bool _runtimeDefaulted;
    private string _runtimeName = string.Empty;

    // The launch's chain (Z50): the role's chain of entries in a repository that configures roles, else today's
    // profile chain. The picked model and its fallback line come out of the pick (Z51-Z53).
    private string _fallback = string.Empty;

    // ResolveSettings (options)
    private string _effort = string.Empty;
    private string? _variant;
    private List<string> _tools = [];
    private List<string> _allowed = [];
    private List<string> _denied = [];
    private List<string>? _writeScope;
    private decimal _budget;
    private List<GateSpec>? _gates;

    // ResolveSettings (hooks)
    private string _permissionMode = string.Empty;
    private string? _mcpConfig;
    private bool _keepHooks;
    private string _cacheTtl = string.Empty;

    // ValidateInputsAsync
    private bool _hasKey;

    // PickModel
    private string _provider = string.Empty;
    private string _model = string.Empty;
    private string _pickReason = string.Empty;
    private QuotaReading? _quotaBefore;

    // Model / runtime resolution
    private Provider? _providerInfo;
    private IRuntime? _runtime;
    private string? _traitsKey;

    // CheckModelRefusals: the model's price-book id (its alias resolved) and its price note, for ApplyModelTraits.
    private string _priced = string.Empty;
    private string? _priceNote;

    // ResolveFillLimit: the chosen model's fill gauge, with its context limit and line (spec C1, C3, C5).
    private FillGauge? _fill;

    // ResolveMode
    private string _mode = string.Empty;
    private bool _wrapUp;
    private string _billing = string.Empty;

    // PrepareTaskAsync
    private string _taskText = string.Empty;
    private string _name = string.Empty;
    private DateTimeOffset _started;
    public string RunDir { get; private set; } = string.Empty;

    // WriteSystemAsync
    private string? _runSystem;

    // ExecuteAsync
    private Meter? _meter;
    private readonly Outcome _outcome = new();
    private string _stderrPath = string.Empty;
    private int _exitCode;

    // The launcher's exit code for this round (Launcher.ChainExitCode over the round's code), shown on the result
    // block's status line (#248).
    private int _launcherExit;
    private bool _timedOut;
    private bool _capKilled;

    // The worker was stopped because NoUsageRule.Steps steps in a row had no token numbers (spec C6, W6).
    private bool _noUsageKilled;
    private TimeSpan _elapsed;
    private List<string>? _changed;
    private List<string>? _outOfScope;

    // The paths the launcher could not read in either snapshot: it could not tell whether the run
    // changed them, so it reports them (a note and an evidence line each) instead of counting
    // them as unchanged.
    private List<string> _unverified = [];

    // The files of the repository's own git metadata (the config, the hooks, the worktree's own
    // config) the run changed: the write-scope snapshot is git-status based and never sees them,
    // so they are watched on their own (issue #114).
    private List<string> _gitTamper = [];

    // Whether the after-worker pass of the git metadata watch ran: it is the verdict over the
    // repository's own metadata. Without that verdict the launcher does not know whether the run
    // touched the metadata, and no decision over the repository may be made (issue #114).
    private bool _gitTamperKnown;

    // The watched files of the repository's own git metadata that are unreadable (a config git
    // refuses) in both passes over an agreeing state: the launcher cannot tell whether the run
    // changed them, so it reports them and withholds the clean verdict (issue #114), never
    // counting them as unchanged.
    private List<string> _gitUnverified = [];

    // Where the workspace stands towards git, taken once before the worker (#243, #358, RepoToken.ProbeAsync):
    // inside a working tree the run's own git metadata (the config, the hooks) is watched and the
    // summary carries the verdict over it; really outside one there is no metadata and the summary
    // leaves the verdict out (issue #114); unknown (git failed) counts as a repository not checked.
    // Inside: a root resolved; outside: _gitOutside; unknown: neither (also before the probe).
    private bool _gitInside;
    private bool _gitOutside;

    // The .git entries along the workspace's path when the probe ran (RepoToken.Appeared compares).
    private IReadOnlyList<string>? _gitEntries;

    // Whether a .git entry appeared along the workspace's path while the worker ran, in a workspace
    // that was outside git before it (#243): the run is then no longer "outside git".
    private bool _gitAppeared;

    // #376: the launcher state folders watched below the workspace (its .lean-worker, the invoking repository's with
    // --worktree, the runs root), and the git markers and folder links in and below them when the probe ran
    // (RepoToken.BelowVerdict compares).
    private List<string> _stateTops = [];
    private IReadOnlyList<string>? _gitBelow;

    // Why the run the caller wanted to continue was refused: its summary records git tamper, so a
    // fresh worker would run on a repository whose config carries what that run planted. Null when
    // there is no refusal (issue #114).
    private string? _continueRefusal;

    // The processes of the worker's own group that were still alive when the worker exited: they
    // are signalled right after (issue #116). -1 when the worker had no group of its own.
    private int _leftovers = -1;
    // A v2 run's status when its session decides it (crashed, error), else null (V2Client.Finish).
    private string? _v2Status;

    // The v2 client of this round's run (null: not a v2 run); its #234 import plan runs in AfterWorkerAsync.
    private V2Client? _v2Client;

    // The snapshots taken before the worker, compared with the ones taken after it.
    private WriteScope.Snapshot? _treeBefore;
    private WriteScope.Snapshot? _invokingBefore;
    private WriteScope.Snapshot? _gitBefore;
    private QuotaReading? _quotaAfter;

    // The workspace's HEAD when the run started (issue #401) and the diff of the working tree
    // against it, read in the changed-files pass. Null when the workspace was not a git tree
    // (no base), and the stat also null when the changed-files pass was skipped or the diff failed.
    private string? _baseCommit;
    private string? _baseDiffStat;

    // The cap classification of this end (issue #401), decided with the status in
    // ComputeSummaryStatsAsync, before the summary and the result block are built: the window that
    // capped, its percent, and the adapter's reset time when it has one. Null when the end was not
    // classified.
    private string? _quotaCapWindow;
    private decimal? _quotaCapPercent;
    private DateTimeOffset? _quotaCapReset;

    // Status
    private string _status = string.Empty;

    // The live status file (status.json): null before the run dir exists and with LEAN_WORKER_STATUS=off.
    private RunStatus? _live;
    private bool _summaryWritten;

    // Gate chain (round 1 has no GateContext; round N+1 builds it from round N's GateOutcome).
    /// <summary>
    /// The chain loop reads <c>LastGate</c> to decide whether to start the next round; the rest are the chain
    /// state at this round (chain id, round number, all counts so far, summed worker cost, original task text
    /// and name, and round 1's gate specs propagated to later rounds). All are null/empty/zero for the first
    /// round until the gate runs.
    /// </summary>
    public GateContext? GateContext { get; }
    public Gate.GateResult? GateResult { get; private set; }
    public GateOutcome? LastGate { get; private set; }

    /// <summary>
    /// True when the chain goes on to another round: this round's gate decided <c>continue</c> AND the round ended
    /// <c>success</c>. A round that ended anything else (W3's <c>permission-denied</c> after a gate with findings, ...)
    /// ends the chain with its own code, so a later clean round can never hide its refusals (review P3-08 M1). The
    /// chain loop, the live status's end, the worktree's keep and the result block's gate line all read this one rule.
    /// </summary>
    public bool ContinuesChain => LastGate is { Decision: GateChain.Continue } && _status is "success";

    public string ChainId { get; private set; } = string.Empty;
    public int Round { get; } = 1;
    public IReadOnlyList<int> Counts { get; private set; } = [];
    public decimal ChainCostUsd { get; private set; }
    public string OriginalTask { get; private set; } = string.Empty;
    public string OriginalName { get; private set; } = string.Empty;
    public IReadOnlyList<GateSpec>? InitialGateSpecs { get; private set; }

    /// <summary>
    /// The chain-level fields (maxRounds, maxTotalUsd, the frozen gate PATH, the warnings, trust)
    /// live identically on every element of <see cref="_gates"/> — the commands form copies them in
    /// at profile-load time — so the first element speaks for the chain.
    /// </summary>
    private GateSpec ChainGate => NonNull(_gates)[0];

    // Trust boundary. Round 1 collects the fixed part of the trust set (gate.trust globs, argv file
    // entries, the resolved gate executable, the prices file) and hashes everything before its worker;
    // both are frozen into GateContext, and every later round compares against round 1's snapshot
    // (before its worker, before its gate, after its gate). The fixed paths' per-path sources come
    // along, frozen too: they tell the report-path rule where a path is trusted from. Nothing is
    // excluded from a comparison by default — not even entries of the gate's own argv; only the
    // profile's declared gate.outputs leave the after-gate comparison, because the gate is expected
    // to write exactly those paths. After a clean after-gate check the declared outputs that are in
    // the trusted set are re-hashed (PostGateOutputs): the gate legitimately rewrote them after
    // round 1's baseline was taken, so the next round's baseline is round 1's snapshot with exactly
    // those keys replaced. Everything else keeps round 1's value.
    // The gate's PATH directories get the same treatment without hashing: round 1 records the entries
    // directly in each (the frozen GatePath, the GateTrust header's rule) into GatePathNames, and
    // every pre-gate and after-gate check compares the listing again — an added or removed name, a
    // changed length, mtime or link target, and any change of a directory's own state is a trust
    // violation.
    public GateTrust.Snapshot? TrustSnapshot { get; private set; }
    public IReadOnlyList<string>? TrustPaths { get; private set; }
    public IReadOnlyDictionary<string, HashSet<GateTrust.TrustSource>>? FixedSources { get; private set; }

    /// <summary>
    /// Round 1's listing of the gate PATH's directories, the baseline the pre-gate and
    /// after-gate listing checks compare against; frozen into the gate context for later rounds.
    /// Null when no gate PATH was resolved.
    /// </summary>
    public GateTrust.PathNamesSnapshot? GatePathNames { get; private set; }

    /// <summary>
    /// The declared gate outputs that are trusted inputs, re-hashed after this round's clean
    /// after-gate checks — one fragment per command that ran, merged over each other. The chain loop
    /// hands it to the next round's <see cref="GateContext"/>, whose baseline is round 1's snapshot
    /// with exactly these keys replaced; it also drives <see cref="RoundBaseline"/> inside this round
    /// (after the first clean command, the next command's checks compare against
    /// TrustSnapshot merged with PostGateOutputs); null when there is no trust snapshot or no
    /// declared output in the trusted set.
    /// </summary>
    public GateTrust.Snapshot? PostGateOutputs { get; private set; }

    /// <summary>
    /// TrustSnapshot with this round's PostGateOutputs merged over it: round 1's snapshot accepts the
    /// previous round's post-gate writes (PostGateOutputs from the previous round, carried in
    /// GateContext, was merged into TrustSnapshot in SnapshotTrustAsync) plus this round's clean
    /// earlier commands' writes (PostGateOutputs, accumulated below). Null only when no trust
    /// snapshot exists (a hand-built context without the trust fields).
    /// </summary>
    private GateTrust.Snapshot? RoundBaseline
    {
        get
        {
            if (TrustSnapshot is null)
            {
                return null;
            }

            return PostGateOutputs is null ? TrustSnapshot : MergePostGateOutputs(TrustSnapshot, PostGateOutputs);
        }
    }

    // BuildSummary (stats)
    private List<Usage> _calls = [];
    private string _reportedModel = string.Empty;
    private bool AliasResolved => PriceBook.IsAlias(_model) && _reportedModel.Length > 0 && _reportedModel != _model;
    private JsonObject _tok = [];
    private long _first;
    private long _peak;
    private Usage? _firstCall;
    private double? _firstCallCacheReadShare;
    private int _hookChecks;
    private string? _next;
    private JsonObject _summary = [];
    private string _report = string.Empty;
    private List<string> _evidence = [];

    public LaunchRun(Options o, GateContext? gateContext = null)
    {
        _o = o;
        GateContext = gateContext;
        Round = gateContext?.Round ?? 1;
        Counts = gateContext?.Counts ?? [];
        ChainCostUsd = gateContext?.ChainCostUsd ?? 0m;
        ChainId = gateContext?.ChainId ?? string.Empty;
        OriginalTask = gateContext?.OriginalTask ?? string.Empty;
        OriginalName = gateContext?.OriginalName ?? string.Empty;
        InitialGateSpecs = gateContext?.Specs;
    }

    public async Task<int> RunAsync()
    {
        try
        {
            await ResolveWorkspaceAsync().ConfigureAwait(false);
            await LoadProfileAsync().ConfigureAwait(false);
            if (await ContinueRefusalExitAsync().ConfigureAwait(false) is { } refused)
            {
                return refused;
            }

            ResolvePriceBookAndChain(); // C3, then C5 and the model's refusals (#212): all before the worktree
            await ResolveRuntimeVersionAsync().ConfigureAwait(false); // 0.4, G11, I5, S4, V1: 2/8/9 before PickModel
            await ValidateInputsAsync().ConfigureAwait(false);
            await PickModelAsync().ConfigureAwait(false); // then ResolveFillLimit
            CheckModelRefusals();
            await PrepareWorktreeAsync().ConfigureAwait(false);
            ResolveSettings();
            ApplyModelTraits();
            await ResolveRepoTokenAsync().ConfigureAwait(false);
            ResolveMode();
            await SnapshotTrustAsync().ConfigureAwait(false);
            await PrepareTaskAsync().ConfigureAwait(false);
            // The repository the launcher was called in (round 1 resolves it for the whole chain).
            await _o.ResolveOwnerTrackAsync(GitLabelBase()).ConfigureAwait(false);
            // The per-track dispatch lease (#20): the track is known and this round's run dir claimed — a second
            // launch on the track refuses here (exit 2) while another launch of it is in flight. Each round
            // renews the lease with its own run dir; the whole chain releases it once, at its end.
            await _o.HoldTrackLeaseAsync(RunDir).ConfigureAwait(false);
            await OpenStatusAsync().ConfigureAwait(false);
            await WriteSystemAsync().ConfigureAwait(false);
            await ExecuteAsync().ConfigureAwait(false);
            await DecideStatusAsync().ConfigureAwait(false); // W6 order, the gate, then W3 in full
            _live?.Finishing();
            await FinishWorktreeAsync().ConfigureAwait(false);
            await ComputeSummaryStatsAsync().ConfigureAwait(false);
            _live?.AddNoteTo(_notes);
            BuildSummary();
            await WriteSummaryAsync().ConfigureAwait(false);
            // The exit code: 0 for a success, 3 for a wrap-up (the run continues on the operator's go), 1 for
            // every other status — a failed run, and a run the provider's output limit truncated (#115) alike.
            int code = _status switch { "success" => 0, "wrapped-up" => 3, _ => 1 }; // W6 (RunEnd.ExitCode)
            // A gate that goes on to another round is recorded with the end (status --wait does not
            // take this round's end as the chain's while no later round is seen).
            RecordEnd(code);
            await PrintAsync(code).ConfigureAwait(false);
            // The wake is Launcher.RunAsync's, at the chain's end whatever ends it (review P3-09 M3): WakeAsync.
            return code;
        }
        catch (Exception ex)
        {
            // The status file records the failure (with the summary's status when it was written).
            RecordFailure(ex);
            // A launch that dies leaves the worktree behind as well: the same decision as after a
            // finished run, reported on the error stream (the run's own report is never written).
            // A launch that died before the after-worker pass could say whether the run touched
            // the repository's own git metadata keeps it as "unverified" (issue #114).
            await FinishWorktreeOnFailureAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// The refused continuation's early exit (issue #114): the run the caller wanted to continue changed the
    /// repository's own git metadata, and the operator has to look at that first. The refusal is a failed run
    /// (exit 1), not a launcher error: nothing was started and nothing is left behind. Null: no refusal.
    /// </summary>
    private async Task<int?> ContinueRefusalExitAsync()
    {
        if (_continueRefusal is not { } refusal)
        {
            return null;
        }

        await Console.Out.WriteLineAsync($"continue: refused: {refusal}").ConfigureAwait(false);
        return 1;
    }

    /// <summary>
    /// The round's end in status.json, the gate's continue with it; the chain's last round first arms the wake's stop
    /// handler, so it is there before Finish lets the run's own handlers go and no stop signal between the end and the
    /// wake's first send finds none (review P3-09 m1).
    /// </summary>
    private void RecordEnd(int code)
    {
        if (!ContinuesChain)
        {
            ArmWake();
        }

        _live?.Finish(_status, Launcher.ChainExitCode(LastGate, code), ContinuesChain ? GateChain.Continue : null);
    }

    /// <summary>
    /// The round's failure in status.json (with the summary's status when it was written); an exception ends the chain,
    /// so the wake's stop handler is armed first, before Fail lets the run's own go (m1).
    /// </summary>
    private void RecordFailure(Exception ex)
    {
        ArmWake();
        _live?.Fail(LaunchException.ShownOf(ex), _summaryWritten ? _status : null);
    }

    /// <summary>
    /// Arms the wake's stop handler once, for a round that is a v2 run (its own server, #261) with an owner track and a
    /// run dir. Never throws.
    /// </summary>
    private void ArmWake() => V2Client.ArmRoundWake(_o, _outcome, RunDir);

    /// <summary>
    /// The wake of the chain this round ends (spec K1-K5, review P3-09 M3), from <see cref="Launcher.RunAsync"/>:
    /// <paramref name="status"/> (null: this round's status) and the launcher's <paramref name="exitCode"/>. Nothing for
    /// a round that is not a v2 run, has no owner track or no run dir: whether it wakes, and through which server, is this
    /// round's own server (<see cref="Outcome.RoundServer"/>, #261), never a later round's. Never throws, and changes neither the
    /// status nor the exit code; the stop handler armed for it is let go afterwards.
    /// </summary>
    internal async Task<string?> WakeAsync(string? status, int exitCode)
    {
        // The folders a msg-relay found on PATH may not lie in (M4): the repository, the worktree, the run dir.
        string? state = await V2Client.WakeRoundEndAsync(_o, _live, RunDir, (status ?? _status, exitCode), _outcome, _stderrPath,
            _invokingRoot, _workspaceRoot, _worktree?.WorktreePath, RunDir).ConfigureAwait(false);
        return state;
    }

    // Resolved before everything else: LoadProfileAsync reads a relative --continue-from and
    // anchors the runs root on the workspace, and ResolveGate (inside ResolveSettings) anchors
    // gate specs on it. A relative task or continue-from path that misses under the launcher's
    // cwd is retried against that cwd's git root first, so the anchor itself is as right as the
    // checkout can make it. The note is the first one the run prints: it says where the worker
    // ran and which directory was ignored, and everything after it (profiles, prices, gates) is
    // read from that workspace.
    private async Task ResolveWorkspaceAsync()
    {
        if (_o.WorkspaceOverride is not null && _o.TaskFile is null)
        {
            // #120: the override names the workspace of a --task launch; a continued run is placed by its run
            // directory (#373), so the flag has no meaning there and is refused instead of ignored.
            throw new LaunchException("--workspace names the workspace of a --task launch; a --continue-from launch is placed by its run directory");
        }

        if (_o.TaskFile is null && _o.ContinueFrom is null)
        {
            // ValidateInputsAsync (still later in RunAsync) reports the missing-input error; there
            // is no anchor to resolve yet.
            return;
        }

        string cwd = Directory.GetCurrentDirectory();
        if (_o.TaskFile is not null)
        {
            _o.TaskFile = await Workspace.ResolveRelativeAsync(_o.TaskFile, cwd).ConfigureAwait(false);
        }

        if (_o.ContinueFrom is not null)
        {
            // W4, #372: a run id (no '/') only through the run index (either record layout, T6), accepted only under a
            // runs root the launcher knows from here or a track folder of the state directory, never as a folder of
            // that name; a path as given, retried against the git root when relative and missing.
            await _o.ResolveContinueFromRunAsync(cwd).ConfigureAwait(false);
        }

        // #373, #376: the root is the workspace owning the runs root the task or the continued run lies in, never git's
        // nearest root of a folder in launcher state, a git marker below it refused; a later gate round keeps round 1's root
        // and checks again (Options.TaskWorkspaceAsync, Options.ContinueFromWorkspaceAsync).
        _workspaceRoot = _o.TaskFile is not null
            ? await _o.TaskWorkspaceAsync(cwd).ConfigureAwait(false)
            : await _o.ContinueFromWorkspaceAsync(cwd).ConfigureAwait(false);
        if (_workspaceRoot.Equals(cwd, StringComparison.Ordinal))
        {
            return;
        }

        _notes.Add(_o.WorkspaceOverride is null
            ? $"workspace {_workspaceRoot} (anchored on the task's location; the launcher's own cwd {cwd} is ignored)"
            : $"workspace {_workspaceRoot} (--workspace, #120; the launcher's own cwd {cwd} is ignored)");
    }

    /// <summary>
    /// The worktree the run works in: created before the worker starts, and the workspace root from then on,
    /// so the worker, the write scope and the gate all work in it. The run's own bookkeeping stays in the
    /// repository the launcher was called in: the run directory, the ledger and the profiles are read from
    /// there, so the ledger holds one row per run.
    /// A keyed launch (Z30) works in the train's worktree: the key (--worktree-key, else the scope the task
    /// declares, else nothing) names the worktree and its branch, the claim is taken before anything of the
    /// train is touched (Z31, busy refuses exit 2), a failed predecessor holds the train until this launch
    /// names it (Z34), and the worktree is created from the base on first use and reused after. Without a
    /// key the policy's default applies (Z30): checkout — the workspace as it is — or task, a run-owned
    /// worktree that goes when it is left empty (today's <c>--worktree</c> machinery).
    /// </summary>
    private async Task PrepareWorktreeAsync()
    {
        _trainKey = await ResolveWorktreeKeyAsync().ConfigureAwait(false);
        _ = _o.Worktree is not null && _trainKey is not null ? throw new LaunchException(
            "--worktree cannot be combined with a worktree key (--worktree-key or the task's scope line): a key names its worktree and its branch (Z30)") : 0;
        if (_trainKey is not null)
        {
            await PrepareTrainAsync().ConfigureAwait(false);
            return;
        }

        if (_o.Worktree is null)
        {
            await PreparePolicyWorktreeAsync().ConfigureAwait(false);
            return;
        }

        _invokingRoot = _workspaceRoot;
        // The setup to copy: the .lean-worker folder of the repository the launcher was called in.
        string setup = Path.Combine(_invokingRoot, ".lean-worker");
        _worktree = await Workspace.WorktreeAsync(_o, _invokingRoot, setup, GateContext is not null).ConfigureAwait(false);
        _workspaceRoot = _worktree.WorktreePath;
        _notes.Add(EvidenceBlock.OneLine($"worktree {_worktree.WorktreePath} (branch {_worktree.Branch}, from {_worktree.Base})"));
        _notes.AddRange(_worktree.ContinueNote is { Length: > 0 } note ? [EvidenceBlock.OneLine(note)] : []);
    }

    /// <summary>
    /// The launch's worktree key (Z30): <c>--worktree-key</c> (its character rule was checked when the
    /// options were read), else the scope the task declares — a <c>scope:</c> line in the task's text, the
    /// same declaration the backlog adapter reads; a declared token that fails the key's character rule
    /// refuses (exit 2) — else null (the policy's default applies).
    /// </summary>
    private async Task<string?> ResolveWorktreeKeyAsync() =>
        Workspace.Key(_o.WorktreeKey, await DeclaredTaskTextAsync().ConfigureAwait(false));

    /// <summary>
    /// The task text the worktree key is read from: a gate round builds on round 1's original task; a
    /// continuation on the run it continues (its task.md, already read); a fresh launch on the task file
    /// (validated to exist before this runs). Null when the launch has no task text yet.
    /// </summary>
    private async Task<string?> DeclaredTaskTextAsync()
    {
        if (GateContext is not null)
        {
            return GateContext.OriginalTask;
        }

        if (_o.ContinueFrom is not null)
        {
            return _prevTask;
        }

        return _o.TaskFile is null ? null : await File.ReadAllTextAsync(_o.TaskFile, Json.Utf8, CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>
    /// The train (Z30-Z35): the claim is taken first — a busy key refuses before anything of the train is
    /// touched (Z31) — then a failed predecessor's hold is checked (Z34), and only then the worktree is
    /// created from the base on first use or reused. Later rounds of the gate chain keep round 1's claim
    /// (held on the options) and reuse the worktree it created.
    /// </summary>
    private async Task PrepareTrainAsync()
    {
        string key = _trainKey!;
        _invokingRoot = _workspaceRoot;
        string setup = Path.Combine(_invokingRoot, ".lean-worker");
        (_, string? policyBase, string? pullRequest) = _config.WorktreePolicy() ?? default;
        _trainPullRequest = pullRequest;
        _worktree = await Workspace.KeyedWorktreeAsync(_o, _invokingRoot, key, _o.WorktreeBase ?? policyBase, setup, GateContext is not null).ConfigureAwait(false);
        _workspaceRoot = _worktree.WorktreePath;
        _notes.Add(EvidenceBlock.OneLine($"worktree {_worktree.WorktreePath} (branch {_worktree.Branch}, from {_worktree.Base}, key {key})"));
        _notes.AddRange(_worktree.ContinueNote is { Length: > 0 } note ? [EvidenceBlock.OneLine(note)] : []);
    }

    /// <summary>
    /// A launch without a key (Z30): the policy's <c>default</c> decides — <c>checkout</c> (or nothing set)
    /// keeps the workspace as it is (today's default), <c>task</c> gives the run a worktree of its own that
    /// goes when it is left empty: the same machinery as <c>--worktree</c>, the branch and the folder named
    /// after the run. A repository without config.json has no policy: checkout.
    /// </summary>
    private async Task PreparePolicyWorktreeAsync()
    {
        (string? policyDefault, string? policyBase, _) = _config.WorktreePolicy() ?? default;
        if (policyDefault is not "task")
        {
            return;
        }

        string? name = PolicyRunName();
        _ = name is { Length: > 0 } ? 0 : throw new LaunchException(
            "worktree.default task gives the run a worktree of its own, and the run has no name for one: pass --name <name> (Z30)");
        string branch = Launcher.SafeName(name);
        _invokingRoot = _workspaceRoot;
        string setup = Path.Combine(_invokingRoot, ".lean-worker");
        string baseRef = await WorktreeRun.PolicyBaseRefAsync(_invokingRoot, _o.WorktreeBase ?? policyBase).ConfigureAwait(false);
        _worktree = GateContext is not null
            ? await WorktreeRun.ReuseAsync(_invokingRoot, branch, baseRef, name, setup).ConfigureAwait(false)
            : await WorktreeRun.CreateAsync(_invokingRoot, branch, baseRef, name, setup).ConfigureAwait(false);
        _workspaceRoot = _worktree.WorktreePath;
        _notes.Add(EvidenceBlock.OneLine($"worktree {_worktree.WorktreePath} (branch {_worktree.Branch}, from {_worktree.Base})"));
        _notes.AddRange(_worktree.ContinueNote is { Length: > 0 } note ? [EvidenceBlock.OneLine(note)] : []);
    }

    /// <summary>
    /// The name a policy task worktree is named after, derived the way the run dir's name is (PrepareTaskAsync):
    /// --name, else the task file's folder name, else the continued run's name, else the gate round's.
    /// </summary>
    private string? PolicyRunName()
    {
        if (GateContext is not null)
        {
            return $"{GateContext.OriginalName}-gate{GateContext.Round.ToString(CultureInfo.InvariantCulture)}";
        }

        if (_o.Name is { Length: > 0 } given)
        {
            return given;
        }

        if (_o.TaskFile is not null)
        {
            string folder = Path.GetDirectoryName(Path.GetFullPath(_o.TaskFile))!;
            return Path.GetFileName(folder) is { Length: > 0 } folderName ? folderName : folder;
        }

        return _o.ContinueFrom is not null ? Json.Str(_prevSummary, "name") ?? "continuation" : null;
    }

    /// <summary>
    /// The worktree after the worker: it goes when it holds no change and its branch no commit
    /// beyond the base, and it stays otherwise. A gate chain that continues keeps it for the next
    /// round. A run that touched the repository's own git metadata keeps it as well: the decision
    /// runs git over that repository, and a worker that planted a clean filter there would have it
    /// run under the decision (issue #114). A train's worktree (Z35) is never decided over by the
    /// run: it stays, and the sweep removes it when its branch is merged and no run holds its claim;
    /// the claim is released when the chain's last round ends.
    /// </summary>
    private async Task FinishWorktreeAsync()
    {
        WorktreeRun? worktree = _worktree;
        if (worktree is null || worktree.Action.Length > 0)
        {
            return;
        }

        if (_trainKey is not null)
        {
            worktree.KeepForTrain();
            if (!ContinuesChain)
            {
                await Workspace.ReleaseClaimAsync(_o, _trainKey, worktree.WorktreePath, worktree.Branch, RunDir, _status).ConfigureAwait(false);
            }

            return;
        }

        if (ContinuesChain)
        {
            // The chain continues: the worktree stays for the next round.
            worktree.KeepForChain();
            return;
        }

        if (!TamperAllowsDecision())
        {
            // The repository is not trusted: the worktree stays, and the reason says why.
            worktree.KeepForTamper(TamperReason());
            return;
        }

        // The decision runs over the repository the before-worker snapshot resolved: the pins of
        // the workspace (the calls in the worktree) and of the invoking repository (the calls in
        // the repository). A snapshot that carries none leaves the pin to the worktree itself,
        // which resolved one when it was created (also before the worker ran).
        await worktree.FinishAsync(_gitBefore, _invokingBefore).ConfigureAwait(false);
        _notes.AddRange(worktree.Note is { Length: > 0 } note ? [EvidenceBlock.OneLine(note)] : []);
    }

    /// <summary>
    /// The worktree after a failed launch: the same decision as after a finished run, so a launch
    /// that dies before the worker leaves the worktree behind as well. A launch that died before
    /// the after-worker pass could say whether the run touched the repository's own git metadata
    /// keeps it as "unverified": nothing may be decided over a repository the launcher cannot
    /// vouch for (issue #114). A train's worktree is never decided over (Z35); the claim is
    /// released, and a run with a run dir has its end recorded first (Z34).
    /// </summary>
    private async Task FinishWorktreeOnFailureAsync()
    {
        WorktreeRun? worktree = _worktree;
        if (_trainKey is not null)
        {
            worktree?.KeepForTrain();
            await Workspace.ReleaseClaimAsync(_o, _trainKey, worktree?.WorktreePath ?? _workspaceRoot, worktree?.Branch ?? string.Empty,
                RunDir, _status).ConfigureAwait(false);
            if (worktree is not null)
            {
                await Console.Error.WriteLineAsync($"worktree: {worktree.Action} {EvidenceBlock.OneLine(worktree.Reason)} {EvidenceBlock.OneLine(worktree.WorktreePath)}").ConfigureAwait(false);
            }

            return;
        }

        if (worktree is null)
        {
            return;
        }

        try
        {
            if (worktree.Action.Length is 0)
            {
                if (TamperAllowsDecision())
                {
                    // Pinned to the repository the before-worker snapshot resolved, like the
                    // decision after a finished run.
                    await worktree.FinishAsync(_gitBefore, _invokingBefore).ConfigureAwait(false);
                }
                else
                {
                    worktree.KeepForTamper(TamperReason());
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or FormatException)
        {
            await Console.Error.WriteLineAsync($"worktree: kept (the decision failed: {EvidenceBlock.OneLine(ex.Message)}) {EvidenceBlock.OneLine(worktree.WorktreePath)}").ConfigureAwait(false);
            return;
        }

        await Console.Error.WriteLineAsync($"worktree: {worktree.Action} {EvidenceBlock.OneLine(worktree.Reason)} {EvidenceBlock.OneLine(worktree.WorktreePath)}").ConfigureAwait(false);
    }

    /// <summary>
    /// Whether the launcher may decide over the worktree: only when it knows that the run did not
    /// touch the repository's own git metadata. A finding means the repository is not trusted any
    /// more (the worker planted a filter or a hook there); no verdict means the launcher never got
    /// to look (the after pass did not run); a watched file that stayed unreadable over an
    /// agreeing state means the launcher cannot tell whether the run changed it (<see
    /// cref="_gitUnverified"/>) — none of the three decides.
    /// </summary>
    private bool TamperAllowsDecision() => _gitTamperKnown && _gitTamper.Count is 0 && _gitUnverified.Count is 0;

    /// <summary>
    /// #243, #357: whether the run may offer a continuation, the <c>continue:</c> line of a wrap-up and the
    /// <c>escalate:</c> line of a failed run alike (one rule for both, and for the summary's <c>escalate_to</c>):
    /// exactly when the summary's <c>git_metadata_verified</c> is not false (<see cref="GitMetadataVerified"/>; outside
    /// git offered, git's verdict unknown not offered, inside git a known verdict and no findings), so neither line
    /// invites a continuation that <c>--continue-from</c> then refuses, nor one it would accept only by mistake.
    /// </summary>
    private bool ContinuationAllowed() => GitMetadataVerified() is not false;

    /// <summary>
    /// #243, #358: the one verdict over the repository's own git metadata, for the summary and the <c>continue:</c>
    /// line alike. Null (the field left out) only when the workspace is really outside git: the probe before the
    /// worker said so (<see cref="RepoToken.ProbeAsync"/>), no other sign of git was seen (no worktree, no git snapshot,
    /// no finding), and no <c>.git</c> entry appeared along the path while the worker ran. False when git's verdict is
    /// unknown (git failed: not started, a timeout, a refusal, a broken repository) or a <c>.git</c> entry appeared.
    /// Inside a working tree, the rule of the worktree decision (<see cref="TamperAllowsDecision"/>, issue #114).
    /// </summary>
    private bool? GitMetadataVerified()
    {
        if (_gitOutside)
        {
            bool quiet = !_gitAppeared && _worktree is null && _gitBefore is null && _treeBefore is null && _invokingBefore is null && _gitTamper.Count is 0;
            return quiet ? null : false;
        }

        // #376: a marker that appeared below the workspace (CheckGitAppeared) is a repository the launcher never watched.
        return _gitInside && !_gitAppeared && TamperAllowsDecision();
    }

    /// <summary>
    /// The reason a worktree is kept because the repository's own git metadata cannot be trusted:
    /// the finding itself when there is one, the missing verdict otherwise.
    /// </summary>
    private string TamperReason() => _gitTamper.Count > 0 ? WorktreeKeptGitMetadata : WorktreeKeptUnverified;

    /// <summary>
    /// The reason a worktree is kept because the run changed the repository's own git metadata:
    /// the decision would run git over a repository the worker tampered with.
    /// </summary>
    private const string WorktreeKeptGitMetadata = "git-metadata";

    /// <summary>
    /// The reason a worktree is kept because the launcher does not know whether the run changed
    /// the repository's own git metadata: the after pass did not run.
    /// </summary>
    private const string WorktreeKeptUnverified = "unverified";

    // The repository's .lean-worker/config.json as this launch reads it (Z1-Z4): inactive when the repository has none.
    private readonly LaunchConfig _config = new();

    private async Task LoadProfileAsync()
    {
        await _config.ReadAsync(_o, _workspaceRoot, _notes).ConfigureAwait(false); // Z2, Z3: once, before any side effect, from the placed root
        _runsRoot = ResolveRunsRoot(_o.RunsRoot ?? ".lean-worker");
        if (_o.ContinueFrom is not null)
        {
            _prevSummary = LoadPrevious(_o.ContinueFrom);
            if (_continueRefusal is not null)
            {
                return;
            }
        }

        // The launch's role (Z50): its name, the role as the tiers leave it, the run it reviews (--review-of,
        // Z56) — and the refusals a role decides: a continuation across roles (Z56), a review-of without the
        // roles model, a review-of whose run has no readable summary.
        _roles = await RoleLaunch.ForAsync(_o, _config, _prevSummary, _notes).ConfigureAwait(false);
        if (_config.Active)
        {
            // Z1 (D24): the closed model. A repository that configures roles is not run by a profile: none is read, so no
            // allowedTools widens the floor and no gate argv runs as the user; the role's ceilings stand in for one.
            _profile = _config.RoleProfile(_o.Role);
            _profileName = null;
            return;
        }

        _profileName = _o.Profile ?? Json.Str(_prevSummary, "profile");
        JsonObject? profile = null;
        string profilesPath = Path.Combine(_runsRoot, "profiles.json");
        string? stagedFrom = null;
        if (!File.Exists(profilesPath))
        {
            // #362: the runs root of an existing worktree gets the setup the --worktree path would
            // have staged, so the launch does not die at once on the missing profiles.
            (stagedFrom, string? staged) = await StageSetupAsync().ConfigureAwait(false);
            if (staged is not null)
            {
                _notes.Add(EvidenceBlock.OneLine(staged));
            }
        }

        if (File.Exists(profilesPath))
        {
            JsonObject doc;
            try { doc = Json.ParseLenient(await File.ReadAllTextAsync(profilesPath, CancellationToken.None).ConfigureAwait(false)).AsObject(); }
            catch (Exception ex) { throw new LaunchException($"profiles.json is not valid JSON: {ex.Message}"); }
            _profileName ??= Json.Str(doc, "defaultProfile");
            if (_profileName is not null)
            {
                profile = doc["profiles"]?[_profileName] as JsonObject
                    ?? throw new LaunchException($"profile '{_profileName}' not found in {profilesPath}");
            }
        }
        else if (_profileName is not null && _o.ContinueFrom is null)
        {
            throw new LaunchException($"--profile given but {profilesPath} does not exist{SetupToCopy(stagedFrom, profilesPath)}");
        }
        _profile = profile;
    }

    /// <summary>
    /// #362: when the runs root has no profiles.json and the launcher runs in a linked worktree of
    /// another tree, the setup files the worktree's runs root lacks are staged from the main
    /// worktree's <c>.lean-worker</c> — the same set, the same never-overwrite rule and the same
    /// no-symlink refusal as the --worktree path's copy (<see cref="WorktreeRun.StageSetup"/>, which
    /// reads the same <c>SetupFiles</c> set) — so the launch of an existing worktree starts like a
    /// --worktree one does: with the profiles, the project notes, the code notes and the system
    /// notes of the repository. The staging runs only when the runs root is the worktree's own
    /// <c>.lean-worker</c> — the runs root the --worktree path stages into as well; a --runs-root
    /// anywhere else (a temp one, a shared one) gets nothing from the main tree, so a launch from a
    /// foreign runs root neither gains the setup nor fails on a link in it. Returns the main
    /// worktree the setup was looked for in (null when the launcher did not run in a linked
    /// worktree, or the runs root is not the worktree's own <c>.lean-worker</c>) and the one-line
    /// note of what was created (null when nothing was).
    /// </summary>
    private async Task<(string? MainRoot, string? Note)> StageSetupAsync()
    {
        string cwd = Directory.GetCurrentDirectory();
        string? root = await WorktreeRun.RootAsync(cwd).ConfigureAwait(false);
        if (string.IsNullOrEmpty(root))
        {
            return (null, null);
        }

        string own = Path.Combine(root, ".lean-worker");
        if (!string.Equals(Path.GetFullPath(_runsRoot), Path.GetFullPath(own), StringComparison.Ordinal))
        {
            return (null, null);
        }

        string? main = await WorktreeRun.MainWorktreeAsync(cwd).ConfigureAwait(false);
        if (main is null)
        {
            return (null, null);
        }

        string setup = Path.Combine(main, ".lean-worker");
        if (!Directory.Exists(setup))
        {
            return (main, null);
        }

        List<string> staged = WorktreeRun.StageSetup(setup, _runsRoot);
        if (staged.Count is 0)
        {
            return (main, null);
        }

        string created = string.Join(", ", staged.Select(f => f[".lean-worker/".Length..]));
        return (main, $"setup: created {created} from {setup} (the runs root of this worktree had none)");
    }

    /// <summary>
    /// The copy commands a launch refusal names when the main worktree has no profiles.json to
    /// stage either (#362): the setup a fresh launch starts from, copied from the lean-worker
    /// skill's templates, where <c>&lt;skill-dir&gt;</c> is the folder the lean-worker SKILL.md
    /// sits in. Empty without a main worktree (the launch is not in one; the bare message stands).
    /// </summary>
    private static string SetupToCopy(string? mainRoot, string profilesPath)
    {
        if (mainRoot is null)
        {
            return string.Empty;
        }

        string dir = Path.GetDirectoryName(profilesPath)!;
        return $"; its main worktree {mainRoot} has no profiles.json to stage either; copy the templates and launch again: " +
               $"cp '<skill-dir>/templates/profiles.json' '{profilesPath}' && cp '<skill-dir>/templates/project.md' '{Path.Combine(dir, "project.md")}'";
    }

    /// <summary>
    /// The summary of the run <paramref name="previous"/> a continuation continues, checked: a finished run dir
    /// (summary.json + task.md), else exit 2; a run that touched or could not verify the repository's own git
    /// metadata sets <see cref="_continueRefusal"/> (exit 1, issue #114); a run without its report.md is refused
    /// (exit 2, W4). Records <see cref="Options.ContinuesFrom"/> (round 1 only) and <see cref="Options.Generation"/> (W4).
    /// #359: summary.json and task.md are read once each, as report.md is (<see cref="Options.PreviousSummaryText"/>:
    /// through the run dir pinned at the validation, #245); a read the rules refuse is exit 2 before the verdict, and
    /// task.md's text is kept for <see cref="PrepareTaskAsync"/> (<see cref="_prevTask"/>), never read again by path.
    /// #374 n4: a task.md read they refuse still exits 2, but the #114 verdict is taken first — when the summary records
    /// git tamper, the refusal names it (the tamper hint is never lost to the task's own refusal).
    /// </summary>
    private JsonObject LoadPrevious(string previous)
    {
        string? summaryText = _o.PreviousSummaryText();
        string? taskText;
        try
        {
            taskText = _o.PreviousTaskText();
        }
        catch (LaunchException refused)
        {
            // #374 n4: the task.md read refused (a link, a FIFO, over the cap): the launch still exits 2 with this
            // refusal, but the #114 verdict on the summary (already read) runs first — a tampered run's refusal names
            // the tamper too, so the operator sees it though the task never got read. A summary that does not parse
            // carries no verdict; the plain refusal stands.
            if (summaryText is not null && TamperProbe(summaryText) is { } probe && SummaryHasGitTamper(probe))
            {
                throw new LaunchException($"{refused.Message}; the run's summary also records git tamper: {TamperRefusal()}");
            }

            throw;
        }

        if (summaryText is null || taskText is null)
        {
            throw new LaunchException($"--continue-from needs a finished run dir (summary.json + task.md): {previous}");
        }

        _prevTask = taskText;
        JsonObject prevSummary = Json.ParseLenient(summaryText).AsObject();
        if (SummaryHasGitTamper(prevSummary))
        {
            // The run changed the repository's own git metadata: a fresh worker would run on a
            // repository whose config carries what that run planted (issue #114). The operator
            // has to look at the metadata first.
            _continueRefusal = TamperRefusal();
            return prevSummary;
        }

        if (SummaryGitMetadataUnverified(prevSummary))
        {
            // The run could not vouch for the repository's own git metadata: the watch over it
            // never started, so the launcher cannot tell whether that run changed it. A fresh
            // worker would run on a repository whose config may carry what that run planted
            // (issue #114). The operator has to look at the metadata first.
            _continueRefusal = UnverifiedRefusal();
            return prevSummary;
        }

        // W4: the continuation hands the previous report on (a run without one is refused, exit 2). A later gate round
        // continues nothing itself (as continued_from); it keeps its chain's generation.
        _o.ResolveContinuation(prevSummary, firstRound: GateContext is null);
        return prevSummary;
    }

    /// <summary>
    /// Why a run whose summary records git tamper is not continued: the operator has to look at
    /// the repository's own git metadata first (issue #114).
    /// </summary>
    private string TamperRefusal()
    {
        return $"the run at {_o.ContinueFrom} changed the repository's own git metadata (git tamper). " +
            "Look at the metadata (the changed files are in the run's summary.json) before continuing it.";
    }

    /// <summary>
    /// Why a run whose summary says that the git metadata was not verified is not continued: the
    /// launcher cannot tell whether that run changed the repository's own git metadata, and a
    /// fresh worker would run on a repository whose config may carry what that run planted
    /// (issue #114).
    /// </summary>
    private string UnverifiedRefusal()
    {
        return $"the run at {_o.ContinueFrom} could not verify the repository's own git metadata (git metadata not verified). " +
            "Look at the metadata before continuing it.";
    }

    /// <summary>
    /// Whether a run's summary says that the repository's own git metadata was not verified: the
    /// watch over it never started, so the launcher cannot tell whether that run changed it. Such
    /// a run is not continued either: every later git call runs what the run may have planted
    /// (issue #114).
    ///
    /// A summary written before the field existed says nothing about the verdict and is accepted:
    /// only a summary that states the metadata was not verified is refused.
    /// </summary>
    private static bool SummaryGitMetadataUnverified(JsonObject summary) => summary["git_metadata_verified"] is JsonValue value && value.TryGetValue(out bool verified) && !verified;

    /// <summary>
    /// Whether a run's summary records git tamper: the files of the repository's own git metadata
    /// (the config, the hooks) the run changed. A run that changed them is not continued: every
    /// later git call runs what the run planted (issue #114).
    ///
    /// The summary records the findings twice — as a note of the run ("git-tamper: ...") and as an
    /// evidence line ("- git-tamper: ...") — and both are read. A summary that lists the findings
    /// in a "git_tamper" array of its own is refused as well.
    /// </summary>
    private static bool SummaryHasGitTamper(JsonObject summary)
    {
        if (summary["git_tamper"] is JsonArray tamper && tamper.Count > 0)
        {
            return true;
        }

        return HasGitTamperLine(Json.StrList(summary, "notes"), "git-tamper: ")
            || HasGitTamperLine(Json.StrList(summary, "evidence_lines"), "- git-tamper:");
    }

    /// <summary>
    /// Whether a list of the summary holds a line that names a git-tamper finding.
    /// </summary>
    private static bool HasGitTamperLine(List<string>? lines, string prefix)
    {
        if (lines is null)
        {
            return false;
        }

        foreach (string line in lines)
        {
            if (line.StartsWith(prefix, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// #374 n4: the summary text of the continued run as an object, for the tamper verdict the task.md-refusal wrap
    /// takes; null when it does not parse as one (no verdict there — the plain refusal stands, as before this probe).
    /// </summary>
    private static JsonObject? TamperProbe(string summaryText)
    {
        try
        {
            return Json.ParseLenient(summaryText).AsObject();
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// What names a <c>wrapUpAt</c> for this launch (W1 removed it), or null: <c>--wrap-up-at</c>, else the profile's
    /// <c>wrapUpAt</c> key (whatever its value).
    /// </summary>
    private string? WrapUpAtSource()
    {
        if (_o.WrapUpAt is not null)
        {
            return "--wrap-up-at";
        }

        return _profile?.ContainsKey("wrapUpAt") is true ? $"the profile '{_profileName}' (key \"wrapUpAt\")" : null;
    }

    /// <summary>
    /// G11 (operator ruling, 2026-11-30): a v2 run that names a <c>wrapUpAt</c> is refused (exit 2) with the reason;
    /// null when the launch names none. <see cref="Options.ResolveOpencodeAsync"/> throws it once the run is v2.
    /// </summary>
    private string? WrapUpAtRefusal() => WrapUpAtSource() is { } source ? Options.WrapUpAtRefusal(source) : null;

    /// <summary>
    /// The runtime version (spec 0.4; <see cref="Options.ResolveOpencodeAsync"/>: exit 2, 8 or 9 before PickModel),
    /// with G11: a v2 run that names a <c>wrapUpAt</c> is refused there (exit 2); a v1 or Claude run that names one
    /// ignores it, says so on stderr (once per chain, in round 1) and wraps up on the line.
    /// </summary>
    private async Task ResolveRuntimeVersionAsync()
    {
        await CheckRuntimeAsync().ConfigureAwait(false);
        if (GateContext is not null || WrapUpAtSource() is not { } source)
        {
            return;
        }

        await Console.Error.WriteLineAsync(Options.WrapUpAtWarning(source)).ConfigureAwait(false);
    }

    private string _checkedRuntime = string.Empty;

    /// <summary>
    /// The server/version check of the run's current runtime (exit 2, 8 or 9), and the round's own server captured
    /// (#261). Run again after the pick when the picked entry's runtime is not the one checked (Z54): a refusal
    /// there is final, never answered by another entry.
    /// </summary>
    private async Task CheckRuntimeAsync(bool afterPick = false)
    {
        if (afterPick && string.Equals(_runtimeName, _checkedRuntime, StringComparison.Ordinal))
        {
            return;
        }

        _checkedRuntime = _runtimeName;
        await _o.ResolveOpencodeAsync(_runtimeName, _notes, GitLabelBase(), WrapUpAtRefusal()).ConfigureAwait(false);
        if (afterPick)
        {
            ResolveRecordsFolder(); // the check moved the run to or from v2 (T6): the records folder follows
        }

        // #261: the round's own server, captured before anything else can change the shared options' one.
        _outcome.CaptureRoundServer(_o);
    }

    /// <summary>
    /// The runs root: the operator's value, or the default ".lean-worker". An absolute root is
    /// used as given. A relative root is anchored on the workspace (the task's own git root),
    /// and the workspace comes first: when the task's repo and the launcher's cwd disagree, the
    /// profiles, the prices, the gate specs and the run record come from the task's repo — never
    /// from the shell the launcher was typed into, whose own ".lean-worker" is not read when the
    /// task's repo carries one. A relative root that misses under the workspace root falls back
    /// exactly as before (the cwd's own, relative), and a task outside any tree keeps the cwd
    /// bit-for-bit: the workspace is then the cwd and nothing is re-anchored.
    /// </summary>
    private string ResolveRunsRoot(string runsRoot)
    {
        // A fully qualified root is used as given. A rooted one that is not ("\x", "C:x"; Windows
        // only) goes on below and comes back unchanged too: Path.Combine keeps a rooted second path.
        if (Path.IsPathFullyQualified(runsRoot))
        {
            return runsRoot;
        }

        string cwd = Directory.GetCurrentDirectory();
        if (_workspaceRoot.Length is 0 || _workspaceRoot.Equals(cwd, StringComparison.Ordinal))
        {
            return runsRoot;
        }

        string candidate = Path.Combine(_workspaceRoot, runsRoot);
        return Directory.Exists(candidate) ? candidate : runsRoot;
    }

    /// <summary>
    /// The folder the run dir is claimed in (<see cref="PrepareTaskAsync"/>), resolved once the runtime version is known
    /// (<see cref="Options.ResolveOpencodeAsync"/>).
    /// </summary>
    private string _recordsFolder = string.Empty;

    /// <summary>
    /// Whether the run's record lives in the state directory (spec T6, plan G10): v2 runs only.
    /// </summary>
    private bool StateRecord => _o.StateRecord;

    /// <summary>
    /// The folder the run dir is claimed in (spec T6, plan G10; <see cref="Options.RecordsFolder"/>): a v2 run's is
    /// <c>&lt;state&gt;/runs/&lt;track@&gt;</c>, so its worktree keeps <c>.lean-worker/inbox/</c> only; every other
    /// run's is <c>&lt;runs-root&gt;/runs</c> as before. A track that cannot name a folder, or no state directory,
    /// refuses the launch here (exit 2), before the worktree or any other side effect. Nothing is made here.
    /// </summary>
    private void ResolveRecordsFolder() => _recordsFolder = _o.RecordsFolder(_runsRoot);

    /// <summary>
    /// The settings anchored on the workspace (after the worktree): options, the gate, the hook settings and the
    /// MCP config they name. The price book, the context line, the runtime policy and the model chain are
    /// resolved before the worktree (<see cref="ResolvePriceBookAndChain"/>).
    /// </summary>
    private void ResolveSettings()
    {
        ResolveOptions();
        ResolveHookSettings();
        ValidateMcpConfig();
    }

    // The explicit --prices / profile "prices" path (null = the default <runs-root>/prices.json, which the
    // trust walk already covers); hashed with the trusted set when it lies outside the runs root.
    private string? _pricesFile;

    private void ResolvePriceBookAndChain()
    {
        _pricesFile = _o.PricesFile ?? Json.Str(_profile, "prices");
        _prices = PriceBook.Load(_runsRoot, _pricesFile, adopting: _config.Active);
        // The notes list is append-only: the price book's warnings join the notes collected so
        // far (the workspace note is the first of them) instead of replacing them.
        _notes.AddRange(_prices.Warnings);
        // context-line.json (an invalid file refuses the launch, C3) and the runtime policy: the runtime is
        // resolved per model, --runtime, then runtimeByProvider[provider], then the profile's runtime, then the
        // provider's default. A chain entry's own {runtime, model} is the entry's runtime instead (Z51).
        _models = ModelChain.Load(_o.Runtime, _profile);
        _runtimeName = _models.RuntimeName;
        _config.CheckModels(_prices, _models); // Z3: an unknown model or family refuses before any side effect
        _roles.ResolveChain(_o.Model, _profile, GateContext); // Z50, Z51: the launch's chain (a role without one refuses, exit 2)
    }

    private void ResolveOptions()
    {
        _effort = _o.Effort ?? Json.Str(_profile, "effort") ?? "medium";
        _variant = _o.Variant ?? Json.Str(_profile, "variant");
        _tools = _o.Tools ?? Json.StrList(_profile, "tools") ?? ["Read", "Edit", "Write", "Glob", "Grep", "Bash"];
        _allowed = _o.AllowedTools.Count > 0 ? _o.AllowedTools : Json.StrList(_profile, "allowedTools") ?? [];
        // The deny floor + the profile's optional deniedTools (no duplicates, floor first); nothing removes the floor.
        if (_tools.Contains("Bash", StringComparer.OrdinalIgnoreCase))
        {
            _denied = [.. Launcher.DeniedFloor];
            foreach (string entry in Json.StrList(_profile, "deniedTools") ?? [])
            {
                if (!_denied.Contains(entry, StringComparer.Ordinal))
                {
                    _denied.Add(entry);
                }
            }
        }
        // The paths the task may write; a continuation keeps its original run's scope. In a repository that
        // configures roles the declared test paths rule (Z56): a tests run writes only those, any other role none
        // of them — the command line is a lookup tier, so a --write-scope that would loosen the role's rule refuses.
        _writeScope = _roles.Scope(_o.WriteScope, CurrentScope()) ?? _writeScope;
        _budget = _o.MaxBudgetUsd ?? Json.Dec(_profile, "maxBudgetUsd") ?? 2m;
        // No wrap-up share: the run wraps up at the line (W1); a wrapUpAt was refused or warned about (G11).
        ResolveGate();
    }

    /// <summary>
    /// The paths the options and the profile give a run to write: the command line's, else the profile's
    /// <c>writeScope</c>, else the continued run's own (a continuation keeps its original run's scope).
    /// </summary>
    private List<string>? CurrentScope()
    {
        return _o.WriteScope.Count > 0 ? _o.WriteScope
            : Json.StrList(_profile, "writeScope") ?? Json.StrList(_prevSummary, "write_scope");
    }

    private void ResolveGate()
    {
        // Round N+1: use the round-1 specs the launcher passed in. The worker cannot change a gate
        // command for the next round, so we never re-read profiles.json here.
        List<GateSpec>? specs;
        if (InitialGateSpecs is not null)
        {
            specs = [.. InitialGateSpecs];
        }
        else
        {
            if (_o.NoGate)
            {
                return;
            }

            // Z65: the gate of a repository that configures roles is the verify pipeline's fast tier — the one reader
            // (VerifyCommand) as a gate command, the gate's chain and trust checks unchanged. A repository without
            // steps runs as today (no gate).
            if (_config.Active)
            {
                specs = _config.VerifyGate(_workspaceRoot, _runsRoot) is { } verify ? [verify] : null;
            }
            else
            {
                specs = GateSpec.FromProfileAll(_profile, _workspaceRoot);
            }

            if (specs is null)
            {
                if (_o.GateMaxRounds is not null)
                {
                    throw new LaunchException(_config.Active
                        ? "--gate-max-rounds needs verify steps (this repository's effective pipeline is empty)"
                        : "--gate-max-rounds needs a profile with a gate");
                }

                return;
            }

            if (_o.GateMaxRounds is { } rounds)
            {
                if (rounds <= 0)
                {
                    throw new LaunchException("--gate-max-rounds must be a positive integer");
                }

                specs = [.. specs.Select(s => s with { MaxRounds = rounds })];
            }
        }

        // The cost cap is chain-wide: the same value (the profile's, or the default 3 x budget)
        // covers every command's rounds together.
        _gates = [.. specs.Select(s => s with { MaxTotalUsd = s.MaxTotalUsd ?? (3m * _budget) })];
        FreezeRound1GateResolution();
        InitialGateSpecs = _gates;
        NoteGate(_gates);
    }

    /// <summary>
    /// Round 1's one resolution of every gate command's argv[0] and of the PATH, frozen on the specs
    /// the chain carries into every round. Later rounds return immediately: the frozen values are
    /// reused unchanged.
    /// </summary>
    private void FreezeRound1GateResolution()
    {
        List<GateSpec> gates = NonNull(_gates);
        // Round 1 resolves each command's argv[0] exactly once, to the absolute path the trust check
        // hashes as TrustSource.Executable (CollectFixedPathsAsync adds exactly this string); later
        // rounds reuse the value frozen on the round-1 spec, which the chain carries in
        // GateContext.Specs. Gate.BuildStartInfo starts exactly this path — there is no PATH search at
        // gate time — so an executable the worker plants in an earlier PATH directory after this
        // lookup can never be swapped in for a later round. An unresolvable argv[0] is a launch error
        // (exit 2) before the worker starts.
        //
        // The same freeze covers the gate's PATH: built once from the launcher's PATH by keeping only
        // the absolute entries (the GateTrust header's rule), it is what every round hands every gate
        // command as PATH and what the listing trust check watches; a PATH re-read at gate time would
        // let a later round pick up directories the worker created. One value serves every command —
        // they are one chain's tools. A PATH with no absolute entry left is refused here (exit 2): an
        // empty PATH would make the gate resolve bare command names in its current directory. The
        // early return below requires every spec to carry both frozen values: a hand-built spec that
        // is missing either is resolved the same way round 1 is (its argv[0] strictly resolved, the
        // same PATH handed to every command).
        if (gates.TrueForAll(g => g.ResolvedExecutable is not null && g.GatePath is not null))
        {
            return;
        }

        string cwd = _workspaceRoot;
        string gatePath = GateTrust.BuildGatePath();
        _gates = [.. gates.Select(g => g with { ResolvedExecutable = GateTrust.ResolveExecutableStrict(g.Command, cwd), GatePath = gatePath })];
    }

    private void NoteGate(IReadOnlyList<GateSpec>? gates)
    {
        if (gates is null)
        {
            return;
        }

        // Legacy stays one argv on the note line; the commands form names each command.
        string what = gates[0].Name is null
            ? string.Join(' ', gates[0].Command)
            : string.Join("; ", gates.Select(g => $"{g.Name}={string.Join(' ', g.Command)}"));
        _notes.Add(string.Create(CultureInfo.InvariantCulture, $"gate: {what} (rounds {gates[0].MaxRounds}, ${gates[0].MaxTotalUsd:0.####})"));
    }

    private void ResolveHookSettings()
    {
        _permissionMode = _o.PermissionMode ?? Json.Str(_profile, "permissionMode") ?? "acceptEdits";
        _mcpConfig = _o.McpConfig ?? Json.Str(_profile, "mcpConfig");
        // Lean mode keeps the user's hooks, plugins and settings out of the worker unless the profile keeps them.
        _keepHooks = _o.KeepHooks || Json.Bool(_profile, "keepHooks");
        // Worker calls follow each other within seconds, so the 5-minute cache is enough. A subscription login
        // would otherwise write the cache with the 1-hour TTL, which costs 2x base input instead of 1.25x.
        _cacheTtl = _o.CacheTtl ?? Json.Str(_profile, "cacheTtl") ?? "5m";
        if (_cacheTtl is not ("5m" or "1h" or "default"))
        {
            throw new LaunchException($"invalid cache TTL '{_cacheTtl}' (5m | 1h | default)");
        }

        if (!Launcher.Efforts.Contains(_effort, StringComparer.Ordinal))
        {
            throw new LaunchException($"invalid effort '{_effort}'");
        }

        if (Launcher.PermissionModes.Contains(_permissionMode, StringComparer.Ordinal))
        {
            return;
        }

        throw new LaunchException($"invalid permission mode '{_permissionMode}'");
    }

    /// <summary>
    /// The launch's input files and its API key (<c>_hasKey</c>, which <see cref="SelectModel"/> needs), checked
    /// before the worktree, after the run's record folder (<see cref="ResolveRecordsFolder"/>: a v2 track that cannot
    /// name one is refused here, exit 2). The MCP config comes from the hook settings and is checked after them
    /// (<see cref="ValidateMcpConfig"/>).
    /// </summary>
    private async Task ValidateInputsAsync()
    {
        ResolveRecordsFolder();
        if (_o.TaskFile is null && _o.ContinueFrom is null)
        {
            throw new LaunchException("--task <file> or --continue-from <run-dir> is required");
        }

        if (_o.TaskFile is not null && !File.Exists(_o.TaskFile))
        {
            throw new LaunchException($"task file not found: {_o.TaskFile}");
        }

        if (_o.SystemFile is not null && !File.Exists(_o.SystemFile))
        {
            throw new LaunchException($"system file not found: {_o.SystemFile}");
        }

        if (_o.ClaudeSettings is not null && !File.Exists(_o.ClaudeSettings))
        {
            throw new LaunchException($"settings file not found: {_o.ClaudeSettings}");
        }
        // An API key: the environment, or an apiKeyHelper in --claude-settings. Any other settings file is not a key.
        _hasKey = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY"))
                 || (_o.ClaudeSettings is not null && Json.ParseLenient(await File.ReadAllTextAsync(_o.ClaudeSettings, CancellationToken.None).ConfigureAwait(false))["apiKeyHelper"] is not null);
    }

    /// <summary>
    /// The MCP config named by the options or the profile must exist.
    /// </summary>
    private void ValidateMcpConfig()
    {
        if (_mcpConfig is null || File.Exists(_mcpConfig))
        {
            return;
        }

        throw new LaunchException($"MCP config not found: {_mcpConfig}");
    }

    /// <summary>
    /// Picks the model (<see cref="ModelChain.Pick"/>): the first available entry of the launch's chain (Z52 — a
    /// known context limit, a key, a runtime that can run it, quota headroom; the two softenings stay and are
    /// noted). Every skip is a note, and the pick's <c>fallback</c> line names the model that ran and why (Z53):
    /// the result block's model line and the wake carry it. The role's two refusals over the pick (Z56, both exit 2,
    /// before any side effect): a tests launch's model must be of <c>roles.tests.family</c>, and a
    /// <c>--review-of</c> reviewer of the coder's family refuses while <c>review.crossFamily</c> is set.
    /// </summary>
    private async Task PickModelAsync()
    {
        SelectModel();
        await CheckRuntimeAsync(afterPick: true).ConfigureAwait(false);
        ResolveFillLimit();
    }

    private void SelectModel()
    {
        ModelChain models = NonNull(_models);
        _ = _roles.Pick(models, NonNull(_prices), _hasKey, _notes);
        _provider = models.Provider;
        _model = models.Model;
        _pickReason = models.Reason;
        _quotaBefore = models.QuotaBefore;
        _runtimeName = models.RuntimeName;
        _runtime = models.Runtime;
        _runtimeDefaulted = models.RuntimeDefaulted;
        _fallback = _roles.Fallback(GateContext, models.Fallback); // N3: round 1's text only under the pin
        _roles.RecordPick(_provider, _model, _runtimeName);
        _roles.RefuseCrossFamily(_provider, _model, _config.CrossFamily());
        _outcome.ModelLine = RoleLaunch.ModelLine(_provider, _model, _fallback); // Z53: the wake names the model that ran and why
    }

    /// <summary>
    /// The context of the next gate round with round 1's pick (Z54): the chain's next round runs it again.
    /// </summary>
    internal GateContext WithPick(GateContext next) => _roles.Carry(next, GateContext, _fallback);

    /// <summary>
    /// The model's two refusals (exit 2), before the worktree exists (issue #212): an alias of an Anthropic-priced
    /// provider on another runtime, and a model without a price under <c>unknownModel: "error"</c>. Keeps the
    /// price-book id and the price note for <see cref="ApplyModelTraits"/>, which notes them.
    /// </summary>
    private void CheckModelRefusals()
    {
        PriceBook prices = NonNull(_prices);
        if (PriceBook.IsAlias(_model) && prices.Provider(_provider).PriceAs is "anthropic" && _runtimeName is not "claude")
        {
            throw new LaunchException($"model alias {_model} works only with the claude runtime; name the model id");
        }

        _priced = prices.ResolveAlias(_provider, _model);
        _ = prices.Resolve(_provider, _priced, out _priceNote); // fails under unknownModel: "error"
    }

    private void ApplyModelTraits()
    {
        PriceBook prices = NonNull(_prices);
        _providerInfo = prices.Provider(_provider);
        if (_runtimeDefaulted && _runtimeName is not "claude")
        {
            _notes.Add($"runtime {_runtimeName}: provider {_provider} has no Anthropic-compatible endpoint in the price book");
        }
        string priced = _priced; // resolved, and its price checked, by CheckModelRefusals
        if (priced != _model)
        {
            _notes.Add($"model alias {_model} -> {priced} (price book)");
        }
        // What the model needs, whichever provider serves it: extra pre-approved commands and a note.
        (string? traitsKey, List<string> allowed, string? traitsNote) = prices.ApplyTraits(priced, _allowed, _tools);
        _allowed = allowed;
        if (traitsNote is not null)
        {
            _notes.Add(traitsNote);
        }

        _traitsKey = traitsKey;
        if (_priceNote is not { } priceNote)
        {
            return;
        }

        _notes.Add(priceNote);
    }

    /// <summary>
    /// The chosen model's fill gauge, its context limit resolved once before the worker starts
    /// (<see cref="ModelChain.Gauge"/>): an unknown limit (C5) refuses the launch with exit 2, before the
    /// worktree, the run dir and the index entry exist (an invalid context-line.json, C3, already refused it).
    /// </summary>
    private void ResolveFillLimit()
    {
        _fill = NonNull(_models).Gauge(NonNull(_prices));
        _outcome.Fill = _fill;
    }

    private async Task ResolveRepoTokenAsync()
    {
        // The workspace's place towards git, decided here, before the worker (#243, #358): the
        // summary's git_metadata_verified and the continue: line both follow it (GitMetadataVerified).
        (string? root, _gitOutside, _gitEntries) = await RepoToken.ProbeAsync(_workspaceRoot).ConfigureAwait(false);
        _gitInside = root is not null;
        // #376: and the git markers below it, in the launcher's state folders, for the after-worker check.
        _stateTops = RepoToken.StateFolders(_workspaceRoot, _invokingRoot.Length is 0 ? null : _invokingRoot, _runsRoot);
        _gitBelow = RepoToken.MarkersBelow(_stateTops);
        _allowed = RepoToken.Expand(_allowed, root);
        _denied = RepoToken.ExpandDenied(_denied, root);
    }

    private void ResolveMode()
    {
        Provider providerInfo = NonNull(_providerInfo);
        // claude runtime: bare = `claude --bare` (API key only, skips all hooks, so no wrap-up);
        // lean = the same minimal profile from flags, for a subscription login, a key, or another provider.
        string mode = "n/a";
        if (_runtimeName is "claude")
        {
            mode = _o.Mode switch
            {
                // Wrap-up is always on now (W1), and bare mode would turn it off: auto is lean.
                "auto" => "lean",
                "bare" or "lean" => _o.Mode,
                _ => throw new LaunchException($"invalid mode '{_o.Mode}' (auto | bare | lean)"),
            };
            if (mode is "bare" && (!_hasKey || _provider is not "anthropic"))
            {
                throw new LaunchException("--mode bare needs ANTHROPIC_API_KEY (or --claude-settings with an apiKeyHelper) and an Anthropic model: --bare never reads " +
                                          "OAuth or the keychain. With a subscription login (e.g. Enterprise), use --mode lean or leave --mode auto.");
            }
        }
        _mode = mode;
        // W1: every run wraps up at the line, except a bare one (no hook can block its tools).
        _wrapUp = mode is not "bare";
        if (mode is "bare")
        {
            _notes.Add("bare mode skips hooks, so wrap-up is off; the budget is still enforced");
        }

        _billing = Launcher.Billing(providerInfo, _runtimeName, _hasKey);
    }

    private async Task PrepareTaskAsync()
    {
        string taskText;
        string name;
        if (GateContext is not null)
        {
            // Gate round: original task text (cut at any continuation/gate headings) plus a fresh gate section.
            taskText = BuildGateTaskText(GateContext);
            name = $"{GateContext.OriginalName}-gate{GateContext.Round.ToString(CultureInfo.InvariantCulture)}";
        }
        else if (_o.ContinueFrom is not null)
        {
            // Fresh worker, not a resumed session: the original task plus the previous run's handoff.
            name = _o.Name ?? Json.Str(_prevSummary, "name") ?? "continuation";
            taskText = ContinuationTaskText();
        }
        else
        {
            string taskPath = Path.GetFullPath(_o.TaskFile!);
            taskText = await File.ReadAllTextAsync(taskPath, Json.Utf8, CancellationToken.None).ConfigureAwait(false);
            // The task's folder name (the folder itself when that is the root, as DirectoryInfo.Name gives it).
            string folder = Path.GetDirectoryName(taskPath)!;
            name = _o.Name ?? (Path.GetFileName(folder) is { Length: > 0 } folderName ? folderName : folder);
        }
        _taskText = taskText;
        _name = name;
        if (GateContext is null)
        {
            // Round 1: the chain id is this run's directory; the original task and name come from the file.
            OriginalTask = taskText;
            OriginalName = name;
        }
        string safeName = Launcher.SafeName(name);
        _started = DateTimeOffset.Now;
        // A run dir of the same name (same name, same second) gets the launcher's pid as a suffix. A v2 run's folder
        // under the state directory is made first (0700; refused when it or <state>/runs is a link, T6).
        _o.EnsureRecordsFolder(_recordsFolder);
        RunDir = Launcher.ClaimRunDir(_recordsFolder, string.Create(CultureInfo.InvariantCulture, $"{_started:yyyyMMdd-HHmmss}-{safeName}"), Environment.ProcessId);
        if (GateContext is null)
        {
            // Round 1 anchors the chain; later rounds inherit round 1's run-dir name as their chain id.
            ChainId = Path.GetFileName(RunDir);
        }
        await File.WriteAllTextAsync(Path.Combine(RunDir, "task.md"), taskText, Json.Utf8, CancellationToken.None).ConfigureAwait(false);
        // W4: the previous run's report.md, into this run's inbox (<runs-root>/inbox/<name>/previous-report.md).
        string? copied = _o.CopyPreviousReport(Path.Combine(_runsRoot, "inbox", safeName));
        _notes.AddRange(copied is null ? [] : [EvidenceBlock.OneLine(copied)]);
    }

    /// <summary>
    /// The live status file (status.json), right after the run dir exists: what it records about
    /// this run from its start. A v2 run creates its worker session in the worker step (<see cref="V2Client.RunAsync"/>).
    /// </summary>
    private Task OpenStatusAsync()
    {
        // W1: no dollar share, so wrap_up_usd is null; W4: the continuation's predecessor and generation.
        _live = RunStatus.Open(RunDir, _name, ChainId, Round, _profileName, _runtimeName, _provider, _model,
            _budget, wrapUpUsd: null, _o.TimeoutMinutes, _started, _worktree?.WorktreePath, _o.Owner, _o.OwnerTrack,
            _o.ContinuesFrom, _o.Generation, _config.Sha256, _config.CodeDigest);
        return Task.CompletedTask;
    }

    /// <summary>
    /// A task text without its continuation and gate sections: the part that is the original task
    /// (a fresh worker gets it, and a gate round builds on it).
    /// </summary>
    private static string CutSections(string text)
    {
        int cut = text.IndexOf(Launcher.ContinuationHeading, StringComparison.Ordinal);
        if (cut >= 0)
        {
            text = text[..cut];
        }

        cut = text.IndexOf(Launcher.GateHeading, StringComparison.Ordinal);
        if (cut >= 0)
        {
            text = text[..cut];
        }

        return text;
    }

    /// <summary>
    /// The continuation's task text (issue #359, #401): the previous run's task.md as
    /// <c>LoadPrevious</c> read it (through the pinned run dir; never read again by path), cut at its
    /// section headings, then the continuation heading, the previous run's evidence block handed
    /// through — the launcher's own record of that run, under its own heading, which already names
    /// the launcher as its author — and the previous WORKER's text under an explicit fenced label,
    /// marked as claims to verify. The report-length cap stays the read's own
    /// (<c>ContinueFrom.ReportLimit</c>, 1 MiB): what was read is what is handed on, no second cut.
    /// </summary>
    private string ContinuationTaskText()
    {
        string prevTask = CutSections(_prevTask ?? throw new InvalidOperationException("a continuation whose task.md was not read"));
        string nl = Environment.NewLine;
        (string workerText, string? evidence) = EvidenceBlock.Split(_o.PreviousReportText());
        string claims = workerText.Trim();
        // A fence one longer than any backtick run in the claims: the worker's own text can never
        // close it early.
        string fence = new('`', Math.Max(4, LongestBacktickRun(claims) + 1));
        return prevTask.TrimEnd() + nl + nl + Launcher.ContinuationHeading + nl + nl +
               $"A previous worker on this task stopped before finishing (status: {Json.Str(_prevSummary, "status")}). Its report is below. " +
               "Check the current state first (for example `git status` and `git diff --stat`) and do not redo finished work." +
               (evidence is null ? string.Empty : nl + nl + evidence.Trim()) +
               nl + nl + fence + "the previous worker's claims — verify them" + nl +
               (claims.Length > 0 ? claims : "(the previous worker left no report)") + nl + fence + nl;
    }

    /// <summary>
    /// The length of the longest run of backtick characters in <paramref name="text"/>: the
    /// continuation's fence is one longer than it, so the worker's own text can never close the
    /// fence a shorter run would end.
    /// </summary>
    private static int LongestBacktickRun(string text)
    {
        int longest = 0;
        int run = 0;
        foreach (char c in text)
        {
            run = c is '`' ? run + 1 : 0;
            longest = Math.Max(longest, run);
        }

        return longest;
    }

    private static string BuildGateTaskText(GateContext context)
    {
        string nl = Environment.NewLine;
        string baseText = CutSections(context.OriginalTask ?? string.Empty).TrimEnd();
        // The commands form's aggregate Feedback is already the whole text under the heading (the
        // instruction line with the per-command counts, then one section per command with findings);
        // the single-command form builds its text here, exactly as before.
        if (GateRound.IsMulti(context.Specs))
        {
            return baseText + nl + nl + Launcher.GateHeading + nl + nl + context.Feedback.Feedback;
        }

        Gate.GateResult feedback = context.Feedback;
        int findings = feedback.Count ?? 0;
        int previousRound = context.Round - 1;
        string reportPath = feedback.ReportPath is { Length: > 0 } ? feedback.ReportPath : "(no report)";
        string instruction = string.Create(CultureInfo.InvariantCulture,
            $"The previous worker finished, but the gate command still reports {findings} finding(s) (round {previousRound.ToString(CultureInfo.InvariantCulture)}). Fix them; do not redo finished work. Check the current state first (git status, git diff --stat).");
        return baseText + nl + nl + Launcher.GateHeading + nl + nl + instruction + nl + nl +
               $"Full report: {reportPath}" + nl + nl + feedback.Feedback;
    }

    private async Task WriteSystemAsync()
    {
        // The worker's system notes = project notes + per-task system file. The path passed to the worker is
        // content-addressed, so it is the same in every run with identical content: opencode prints the file
        // path into the system prompt, and a per-run path breaks Anthropic's prompt cache for repeated tasks.
        List<string> parts = [];
        string projectNotes = Path.Combine(_runsRoot, "project.md");
        if (!_o.NoProjectNotes && File.Exists(projectNotes))
        {
            parts.Add(await File.ReadAllTextAsync(projectNotes, Json.Utf8, CancellationToken.None).ConfigureAwait(false));
        }

        if (_o.SystemFile is not null)
        {
            parts.Add(await File.ReadAllTextAsync(_o.SystemFile, Json.Utf8, CancellationToken.None).ConfigureAwait(false));
        }

        string? runSystem = null;
        if (parts.Count > 0)
        {
            string content = string.Join(Environment.NewLine + Environment.NewLine, parts);
            // A v2 run's client reads system.md of its run dir (V2Client), so it writes no shared copy under the runs
            // root: its worktree keeps .lean-worker/inbox/ only (T6).
            if (!StateRecord)
            {
                string sha12 = Launcher.Sha12(content);
                runSystem = Path.GetFullPath(Path.Combine(_runsRoot, "system", $"{sha12}.md"));
                Launcher.AtomicWrite(runSystem, content);
            }

            await File.WriteAllTextAsync(Path.Combine(RunDir, "system.md"), content, Json.Utf8, CancellationToken.None).ConfigureAwait(false);
        }
        _runSystem = runSystem;
    }

    private async Task ExecuteAsync()
    {
        Provider providerInfo = NonNull(_providerInfo);
        IRuntime runtime = NonNull(_runtime);
        PriceBook prices = NonNull(_prices);
        RunSpec spec = _o.WithAgentStage(new(RunDir, _provider, _model, _effort, _variant, _tools, _allowed, _denied, _budget, _wrapUp, _permissionMode,
            _mcpConfig, _runSystem, _o.ReplaceSystemPrompt, _mode, _cacheTtl, _o.KeepClaudeMd, _o.KeepMemory, _keepHooks,
            !_o.NoUserEnv, _o.ClaudeSettings, providerInfo, _workspaceRoot, _o.Generation));
        // Locals declared before the try: needed by code after the try and the lambda inside.
        _meter = new Meter(prices, _provider, RunDir, _budget, _wrapUp, Meter.HandoffInstruction, NonNull(_fill));
        Meter meter = _meter;
        _stderrPath = Path.Combine(RunDir, "stderr.txt");
        Outcome outcome = _outcome;
        string model = _model;
        string? reportedModel = null;
        RunStatus? live = _live;
        live?.Track(meter, outcome, runtime);
        // A v2 run (spec L1-L4): the session is created and followed through the API, the client's stdout is run.log only.
        V2Client? v2 = V2Client.For(_o, spec, _workspaceRoot, _stderrPath);
        _v2Client = v2;
        Prepared prepared = v2?.Prepared ?? runtime.Prepare(spec);
        string streamPath = Path.Combine(RunDir, v2 is null ? "stream.jsonl" : "run.log");
        int exitCode;
        bool timedOut;
        bool capKilled;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(RunDir, "command.txt"), prepared.CommandText, Json.Utf8, CancellationToken.None).ConfigureAwait(false);
            await TakeBeforeSnapshotsAsync().ConfigureAwait(false);
            (exitCode, timedOut, capKilled) = v2 is null
                ? await Launcher.RunWorkerAsync(prepared, _taskText, streamPath, _stderrPath, _o.TimeoutMinutes,
                    line => runtime.Record(line), line => HandleUsageLine(line, runtime, outcome, meter, model, ref reportedModel, live),
                    live).ConfigureAwait(false)
                : await v2.RunAsync(_taskText, streamPath, _stderrPath, _o.TimeoutMinutes, meter, outcome, live, _notes).ConfigureAwait(false);
        }
        finally
        {
            RemoveScratch(prepared.ScratchDirectory);
        }
        _reportedModel = reportedModel ?? string.Empty;
        _exitCode = exitCode;
        _timedOut = timedOut;
        RecordKill(capKilled, prepared.StoppedByMeter, meter);
        RecordWorkerEnd(prepared, runtime, v2);
        await AfterWorkerAsync(providerInfo).ConfigureAwait(false);
    }

    /// <summary>
    /// What the worker's end leaves: for v1, the processes the worker left behind (its own group was signalled right
    /// after it exited) and the outcome from its stream; for v2, the outcome and status from the session's end, and
    /// leftovers unknown (tool processes are children of the server, out of the client group's reach, plan G3).
    /// </summary>
    private void RecordWorkerEnd(Prepared prepared, IRuntime runtime, V2Client? v2)
    {
        if (v2 is not null)
        {
            _leftovers = EvidenceBlock.LeftoversUnknown;
            _v2Status = v2.Finish(_outcome, _notes);
            _workerReport = v2.WorkerReport(_notes);
            return;
        }

        _leftovers = prepared.Leftovers;
        if (prepared.GroupNote() is { } groupNote)
        {
            _notes.Add(groupNote);
        }

        runtime.Finish(_outcome, _exitCode);
    }

    /// <summary>
    /// After the worker step: the elapsed time, the after snapshots and the quota re-read.
    /// </summary>
    private async Task AfterWorkerAsync(Provider providerInfo)
    {
        _elapsed = DateTimeOffset.Now - _started;
        // The git metadata first, straight after the worker exited: a worker that changed the
        // repository's own git metadata planted a clean filter, and `git status` (the changed-files
        // pass) would run it. The metadata pass runs no git, so it sees the tampering as it is.
        await SnapshotGitMetadataAsync().ConfigureAwait(false);
        await _config.CompareAsync(_runsRoot, _workspaceRoot, _invokingRoot, _notes).ConfigureAwait(false);
        CheckGitAppeared();
        // #234: the private git dir copy of a git-writing profile is imported before the changed-files
        // pass sees the repository — never when the metadata watch found tampering (the repository is then
        // out of scope, and the import writes nothing into it). A refused or failed import fails the run
        // (#234 round 2): the worker's report may name a commit that did not land, so the run must not stay
        // a success; it gets the error the session's end would have given it, and the notes carry why.
        if (_v2Client is { } client)
        {
            string? failedImport = await client.ImportGitCopyAsync(trusted: _gitTamper.Count is 0, _notes).ConfigureAwait(false);
            if (failedImport is not null)
            {
                _v2Status ??= "error";
            }
        }

        await SnapshotChangedAsync().ConfigureAwait(false);
        _notes.AddRange(NonNull(_meter).Notes);

        _quotaAfter = _quotaBefore is null ? null : QuotaReading.ReadAfter(providerInfo, _notes);
    }

    /// <summary>
    /// Why the launcher stopped the worker, if it did. One kill covers every stop the stream thread asks for
    /// (<c>WorkerProcess.StopOnce</c>): the budget cap, the no-usage rule (C6) and a metering failure; the first
    /// stop's reason decides. When the meter callback stopped first, the kill is no-usage's exactly when the meter
    /// granted its no-usage stop: on the line that reached the cap the cap wins (W6, checked first on that line),
    /// and once the cap is reached the meter grants no no-usage stop, so a later grant means no-usage came first.
    /// A metering failure's kill stays the cap's, whatever later lines do (they are still metered after the kill).
    /// A worker that finished on its own at the third step still reads no-usage: the stop is asked on that line,
    /// as the cap's is.
    /// </summary>
    private void RecordKill(bool killed, bool stoppedByMeter, Meter meter)
    {
        _noUsageKilled = stoppedByMeter && meter.NoUsageStopped;
        // W2/G12: a run that reached the cap is budget-exceeded even when its final turn ended on its own (no kill).
        _capKilled = !_noUsageKilled && (killed || meter.CapReached);
    }

    /// <summary>
    /// The result block's note on a stop: at the budget, or for steps without token numbers (C6).
    /// </summary>
    private string StopText()
    {
        if (_capKilled)
        {
            return ", STOPPED at the budget";
        }

        return _noUsageKilled ? ", STOPPED: no token numbers" : string.Empty;
    }

    /// <summary>
    /// The snapshots taken before the worker: the working tree's own, the invoking repository's
    /// (--worktree) and the git metadata the run shares with the repository. Each of them is
    /// compared with the snapshot taken after the worker.
    /// </summary>
    private async Task TakeBeforeSnapshotsAsync()
    {
        _treeBefore = await WriteScope.TakeAsync(_workspaceRoot, _runsRoot).ConfigureAwait(false);
        await _config.SnapshotAsync(_runsRoot, _workspaceRoot, _invokingRoot).ConfigureAwait(false);
        // The base commit (#401): the workspace's HEAD the run started from, read before the worker
        // runs (an unpinned call, like every before-worker one; WriteScope.BaseCommitAsync). Null
        // when the workspace is not a git tree, git is missing, or the tree has no commit yet; the
        // evidence block and the summary then carry no base at all.
        _baseCommit = await WriteScope.BaseCommitAsync(_workspaceRoot).ConfigureAwait(false);
        // With --worktree the repository the launcher was called in gets its own snapshot: the
        // worker works in the worktree, so anything that changes there is work outside it.
        _invokingBefore = await SnapshotInvokingAsync().ConfigureAwait(false);
        // The git metadata (the config, the hooks) is watched on its own: the write scope is
        // git-status based and never sees it (issue #114).
        _gitBefore = await SnapshotGitMetadataBeforeAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// The git metadata snapshot taken before the worker: the git dirs git resolves and the hashes
    /// of the watched files. Null when the tree is not a git tree (or git is missing), and null
    /// when the metadata cannot be read at all: the watch did not start, so the launcher has no
    /// verdict over the metadata later on.
    /// </summary>
    private async Task<WriteScope.Snapshot?> SnapshotGitMetadataBeforeAsync()
    {
        try
        {
            return await WriteScope.TakeGitMetadataAsync(_workspaceRoot, GitLabelBase()).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not AccessViolationException and not StackOverflowException)
        {
            return null;
        }
    }

    /// <summary>
    /// #243: in a workspace that was outside git before the worker, whether the worker created a git marker (a
    /// <c>.git</c> that is not an empty folder, a <c>HEAD</c>, a <c>commondir</c>) in it or in a folder above it
    /// (<see cref="RepoToken.Appeared"/>, no git run). One that did leaves a repository the
    /// launcher never watched: the run is then reported as unverified (no <c>continue:</c> line,
    /// <c>git_metadata_verified: false</c>), with a note.
    /// </summary>
    private void CheckGitAppeared()
    {
        // #376: below the workspace too, inside git or out: a marker that appeared in the launcher's state folders (the
        // inbox, the runs folder, a run dir) would place the next launch's root there.
        // #376 fix round 1: a symbolic link to a folder that appeared there counts too (named in its note), and the markers
        // and links that were there before the run are named, not blamed on it (m3).
        (bool unverified, List<string> belowNotes) = RepoToken.BelowVerdict(_gitBelow, _stateTops);
        _gitAppeared |= unverified;
        _notes.AddRange(belowNotes);

        if (!_gitOutside || !RepoToken.Appeared(_gitEntries, _workspaceRoot))
        {
            return;
        }

        _gitAppeared = true;
        _notes.Add(GitEntryAppeared);
    }

    /// <summary>
    /// The note when a <c>.git</c> entry appeared along the workspace's path while the worker ran (#243).
    /// </summary>
    private const string GitEntryAppeared = "git: a .git entry appeared in the workspace (or a folder above it) during the run; its git metadata is not verified";

    /// <summary>
    /// The note when the changed-files pass is skipped: the run changed the repository's own git
    /// metadata, and the git-status pass would run the clean filter the worker planted.
    /// </summary>
    private const string ChangedFilesSkipped = "changed-files: skipped, the run changed the repository's git metadata";

    /// <summary>
    /// The note when the changed-files pass is skipped because the launcher has no verdict over
    /// the repository's own git metadata: the watch never started, so it cannot tell whether the
    /// run changed it.
    /// </summary>
    private const string ChangedFilesUnverified = "changed-files: skipped, the git metadata could not be verified";

    /// <summary>
    /// The changed-files bookkeeping after the worker: the workspace's after-worker snapshot, the
    /// changed list and the out-of-scope list it yields, then the invoking repository's comparison
    /// (--worktree) on top.
    /// </summary>
    private async Task SnapshotChangedAsync()
    {
        if (!TamperAllowsDecision())
        {
            // The run changed the repository's own git metadata, or the launcher never got a verdict
            // over it: the working tree is not trusted any more. `git status` would run the clean
            // filter the worker planted (the launcher's own -c options stop the fsmonitor and the
            // hooks, not the filters). The changed files stay unknown — the "could not tell" path —
            // and the note says why. A workspace that is not a git tree has no changed-files pass
            // to skip: nothing was lost there, so nothing is reported.
            _changed = null;
            _outOfScope = null;
            if (_treeBefore is not null || _invokingBefore is not null)
            {
                _notes.Add(_gitTamper.Count > 0 ? ChangedFilesSkipped : ChangedFilesUnverified);
            }

            return;
        }

        WriteScope.Snapshot? treeBefore = _treeBefore;
        WriteScope.Snapshot? invokingBefore = _invokingBefore;
        // The after snapshot is pinned to the git dir, the work tree and the common git dir the
        // before pass resolved: a worker that rewrote the ".git" of the working tree or planted a
        // "commondir" file cannot move the call to a repository of its own, whose config would run
        // its clean filter (issue #114).
        WriteScope.Snapshot? treeAfter = treeBefore is null ? null : await WriteScope.TakeAsync(treeBefore, _runsRoot).ConfigureAwait(false);
        _changed = treeBefore is null || treeAfter is null ? null : WriteScope.Changed(treeBefore, treeAfter);
        _outOfScope = _changed is null || _writeScope is null ? null : [.. _changed.Where(f => !WriteScope.InScope(f, _writeScope))];
        // The paths both snapshots could not read (issue #118): the launcher could not tell whether
        // the run changed them, so it says so instead of counting them as unchanged.
        _unverified = treeBefore is null || treeAfter is null ? [] : WriteScope.Unverified(treeBefore, treeAfter);
        // The invoking repository's comparison (--worktree): every path that changed in the
        // repository the launcher was called in joins the out-of-scope report, prefixed with
        // <invoking>/ so it reads as the invoking repo's.
        _outOfScope = await AddInvokingOutOfScopeAsync(_outOfScope, invokingBefore).ConfigureAwait(false);
        // The base diff (#401), in this same pass — no second walk of the tree: one pinned
        // `git diff --stat <base>` over the working tree (WriteScope.BaseDiffStatAsync), so a
        // successor sees at a glance what the run's work looks like against the commit it started
        // from. Skipped with the pass itself: a run whose git metadata was tampered with (or cannot
        // be vouched for) gets no git call of the launcher's, so the stat stays unread (null) and
        // the evidence block carries the base commit alone. Empty output (a clean tree) is kept
        // as "" — the block says "none".
        _baseDiffStat = _baseCommit is null || treeBefore is null
            ? null
            : await WriteScope.BaseDiffStatAsync(treeBefore, _baseCommit).ConfigureAwait(false);
        NoteRoleScope();
        foreach (string path in _unverified)
        {
            _notes.Add($"unverified: {EvidenceBlock.OneLine(path)}");
        }
    }

    /// <summary>
    /// Z56: a run whose role keeps none of the declared test paths ends out of scope over every one it wrote —
    /// the file named in the note, the evidence block and the summary (<see cref="Status"/>'s out-of-scope rule).
    /// </summary>
    private void NoteRoleScope()
    {
        if (_changed is null || _roles.ForbiddenPaths.Count is 0)
        {
            return;
        }

        _roles.OutOfScope.AddRange(_changed.Where(f => WriteScope.InScope(f, _roles.ForbiddenPaths)));
        foreach (string path in _roles.OutOfScope)
        {
            _notes.Add($"role-out-of-scope: {EvidenceBlock.OneLine(path)}");
        }
    }

    /// <summary>
    /// The directory the labels of the watched git metadata are relative to: the repository that
    /// owns the git dir. A run that owns a worktree shares the git dir of the repository the
    /// launcher was called in, so that is the one the labels name.
    /// </summary>
    private string GitLabelBase() => _invokingRoot.Length > 0 ? _invokingRoot : _workspaceRoot;

    /// <summary>
    /// The git metadata after the worker: the watched files that differ from the before-worker
    /// snapshot are out-of-scope findings — the run changed the repository's own git metadata
    /// (the config, the hooks), which every later git call runs: the launcher's own and the
    /// operator's next session (issue #114). The after pass hashes the very directories the
    /// before pass resolved, and its one git call — the shared config's snapshot — runs pinned to
    /// them (GitMetadata: the pin names the dirs and the path resolved before the worker), so a
    /// worker that redirected the worktree to a copy of the git dir it made cannot hide behind
    /// the copy. Every error of the pass is a finding of its own: the launcher cannot tell whether
    /// the run changed the metadata, and that is never silence. A watched file that stayed
    /// unreadable over an agreeing state (a config git refuses in both passes) is not a finding —
    /// it is reported as unverified, and the clean verdict is withheld.
    /// </summary>
    private async Task SnapshotGitMetadataAsync()
    {
        WriteScope.Snapshot? before = _gitBefore;
        if (before is null)
        {
            // The watch never started: the launcher has no verdict over the metadata.
            return;
        }

        WriteScope.Snapshot? after;
        try
        {
            after = await WriteScope.TakeGitMetadataAsync(before, GitLabelBase()).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not AccessViolationException and not StackOverflowException)
        {
            // The pass failed: the metadata cannot be read after the run, and that is a finding.
            _gitTamperKnown = true;
            AddGitTamper(GitMetadataUnreadable);
            return;
        }

        // The pass ran: the launcher knows now whether the run touched the metadata.
        _gitTamperKnown = true;
        if (after is null)
        {
            // The metadata could not be read after the run: the launcher cannot tell whether the
            // run changed it, and that is a finding, never silence (issue #114).
            AddGitTamper(GitMetadataUnreadable);
            return;
        }

        _gitTamper = WriteScope.Changed(before, after);
        foreach (string path in _gitTamper)
        {
            _notes.Add($"git-tamper: {EvidenceBlock.OneLine(path)}");
        }

        AddGitUnverified(before, after);

        // A symlink under the git folders git writes loose objects and reflogs into (logs/, objects/): git outside the
        // sandbox would follow it. The sandbox cannot write the real git dir in any mode (the git-copy mode writes the
        // copy, #234), so a link here predates the run or was planted another way — still a finding: an error note and
        // a tamper finding, so the git-status pass is skipped (spec 8a).
        foreach (string link in WriteScope.GitSymlinks(before, GitLabelBase()))
        {
            _notes.Add($"error: a symlink under the git dir's writable folders: {EvidenceBlock.OneLine(link)}");
            AddGitTamper(GitSymlinkPrefix + link);
        }

        // A watched file that was readable before the run and cannot be read after it: the
        // launcher cannot tell whether the run changed it, and that is a finding too.
        if (WriteScope.UnreadableNow(before, after).Count is 0)
        {
            return;
        }

        AddGitTamper(GitMetadataUnreadable);
    }

    /// <summary>
    /// The finding of a git metadata watch that is not a path: the metadata could not be read
    /// after the run, so the launcher cannot tell whether the run changed it.
    /// </summary>
    private const string GitMetadataUnreadable = "git-metadata: unreadable after the run";

    /// <summary>
    /// The watched files of the git metadata that are unreadable in both passes over the same
    /// state (a config git refuses over an unchanged file): not a change the launcher can blame on
    /// the run, but no clean watch either — each one is a note, and the verdict over the metadata
    /// is that the launcher could not verify it (<see cref="TamperAllowsDecision"/>).
    /// </summary>
    private void AddGitUnverified(WriteScope.Snapshot before, WriteScope.Snapshot after)
    {
        _gitUnverified = WriteScope.Unverified(before, after);
        foreach (string path in _gitUnverified)
        {
            _notes.Add($"unverified: {EvidenceBlock.OneLine(path)}");
        }
    }

    /// <summary>
    /// The finding of a symlink under the git dir's writable folders (logs/, objects/; WriteScope.GitSymlinks).
    /// </summary>
    private const string GitSymlinkPrefix = "git-symlink: ";

    /// <summary>
    /// A finding of the git metadata watch, noted and kept once.
    /// </summary>
    private void AddGitTamper(string finding)
    {
        if (_gitTamper.Contains(finding, StringComparer.Ordinal))
        {
            return;
        }

        _gitTamper.Add(finding);
        _notes.Add($"git-tamper: {EvidenceBlock.OneLine(finding)}");
    }

    /// <summary>
    /// Prefix of an invoking-repository path in the out-of-scope reporting: the workspace's own
    /// out-of-scope paths are repository-relative, so the prefix is what says the path is the
    /// invoking repo's, not the workspace's.
    /// </summary>
    private const string InvokingPrefix = "<invoking>/";

    /// <summary>
    /// What the launcher itself writes in the invoking repository, and its snapshot therefore
    /// ignores: the run directories and the ledger, both under the runs root — the same two paths
    /// <see cref="PrepareTaskAsync"/> and <see cref="WriteSummaryAsync"/> build their writes from.
    /// </summary>
    private (string RunsDir, string Ledger) InvokingExcludes() =>
        (Path.Combine(_runsRoot, "runs"), Path.Combine(_runsRoot, "runs.jsonl"));

    /// <summary>
    /// The note when the invoking repository's snapshot cannot be taken or compared (--worktree):
    /// the check is reported, never skipped silently. The reason names what failed.
    /// </summary>
    private const string InvokingUncheckedReason = "git could not be run or its status could not be read";

    /// <summary>
    /// Records the note and answers null, so the snapshot call sites can fold the report into the
    /// null path they already handle.
    /// </summary>
    private WriteScope.Snapshot? NoteInvokingUnchecked(string reason)
    {
        _notes.Add($"invoking repository not checked: {reason}");
        return null;
    }

    /// <summary>
    /// The invoking repository's before-worker snapshot (--worktree): the same snapshot mechanism
    /// the workspace gets (<see cref="WriteScope.Snapshot"/>), over the repository the launcher was
    /// called in. Null without --worktree — the workspace's own snapshot covers the repository then.
    /// A snapshot that comes back null, or one that fails, is noted (never skipped silently).
    /// </summary>
    private async Task<WriteScope.Snapshot?> SnapshotInvokingAsync()
    {
        if (_invokingRoot.Length is 0)
        {
            return null;
        }

        try
        {
            (string runsDir, string ledger) = InvokingExcludes();
            return await WriteScope.TakeAsync(_invokingRoot, runsDir, ledger).ConfigureAwait(false)
                ?? NoteInvokingUnchecked(InvokingUncheckedReason);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return NoteInvokingUnchecked(EvidenceBlock.OneLine(ex.Message));
        }
    }

    /// <summary>
    /// The out-of-scope list with the invoking repository's changes added (--worktree): the paths
    /// that changed between its before-worker and after-worker snapshots — every one of them, the
    /// run's write scope speaks about the workspace — each prefixed so it reads as the invoking
    /// repo's, and reported (and warned about) beside the workspace's own out-of-scope writes.
    /// Returns <paramref name="outOfScope"/> unchanged without --worktree, without a before
    /// snapshot, or when nothing changed there. An after-snapshot that comes back null, or one
    /// that fails, is noted (never skipped silently).
    /// </summary>
    private async Task<List<string>?> AddInvokingOutOfScopeAsync(List<string>? outOfScope, WriteScope.Snapshot? invokingBefore)
    {
        if (invokingBefore is null)
        {
            return outOfScope;
        }

        WriteScope.Snapshot? invokingAfter;
        try
        {
            (string runsDir, string ledger) = InvokingExcludes();
            // Pinned to the git dir, the work tree and the common git dir of the before snapshot,
            // like the workspace's own after snapshot: the worker must not be able to move the call
            // (issue #114).
            invokingAfter = await WriteScope.TakeAsync(invokingBefore, runsDir, ledger).ConfigureAwait(false)
                ?? NoteInvokingUnchecked(InvokingUncheckedReason);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            invokingAfter = NoteInvokingUnchecked(EvidenceBlock.OneLine(ex.Message));
        }

        if (invokingAfter is null)
        {
            return outOfScope;
        }

        List<string> changed = WriteScope.Changed(invokingBefore, invokingAfter);
        // The paths the launcher could not read in the invoking repository: reported like the
        // repository's other paths, prefixed so it reads as the invoking repo's.
        _unverified.AddRange(WriteScope.Unverified(invokingBefore, invokingAfter).Select(f => InvokingPrefix + f));
        return changed.Count is 0 ? outOfScope : [.. outOfScope ?? [], .. changed.Select(f => InvokingPrefix + f)];
    }

    private static bool HandleUsageLine(string line, IRuntime runtime, Outcome outcome, Meter meter, string model, ref string? reportedModel, RunStatus? live)
    {
        if (Json.TryParseObject(line) is not { } obj)
        {
            return false;
        }

        // Parse feeds the fill gauge with a finished step (C1, C6), so the no-usage streak is current after it, and the
        // W1 wrap-up is checked against the line right after (wrapup.json before this line's status write). Whether
        // this line finished a step (G12's final step is counted by it) the meter reads from the gauge itself.
        Usage? u = runtime.Parse(obj, outcome);
        _ = meter.CheckLine();
        if (u is not null && reportedModel is null && u.Model.Length > 0)
        {
            reportedModel = u.Model;
        }

        // A step without token numbers can carry no usage at all (opencode's step_finish without tokens). At a stop
        // (the cap without a final turn, the final step over, no-usage) this line's status write is skipped (finishing
        // and done show the final counters), and the stop goes through the stream thread's one kill.
        bool stop = meter.MeterLine(u is null || u.Model.Length > 0 ? u : u with { Model = model });
        if (!stop)
        {
            live?.OnLine(runtime, obj, usage: u is not null);
        }

        return stop;
    }

    private async Task SnapshotTrustAsync()
    {
        if (_gates is null)
        {
            return;
        }

        if (GateContext is not null)
        {
            // Round N+1: compare against round 1's before-worker snapshot and reuse its fixed path
            // list, so whatever a tampering process left on disk when this round started cannot
            // become the new baseline. Only the walks meant to catch new files (runs root, config
            // walk) are re-collected, inside RunGateAsync's checks. Round 1's gate.trust warnings
            // ride along on the frozen specs: gate.json records them, the result block notes them.
            // The one exception to "round 1's values": the declared outputs the previous round's
            // gate legitimately rewrote (PostGateOutputs, hashed after its clean after-gate check)
            // replace those keys, or this round's pre-gate check would fail on the gate's own
            // round-1 write.
            TrustSnapshot = GateContext.PostGateOutputs is null
                ? GateContext.TrustSnapshot
                : MergePostGateOutputs(NonNull(GateContext.TrustSnapshot), GateContext.PostGateOutputs);
            TrustPaths = GateContext.TrustPaths;
            FixedSources = GateContext.FixedSources;
            GatePathNames = GateContext.GatePathNames;
            if (ChainGate.Warnings is { Count: > 0 } frozen)
            {
                _notes.AddRange(frozen);
            }

            return;
        }

        // Round 1: hash the trusted files before the worker runs — and before the run directory is
        // created, so an exit-2 refusal below (a declared output that is a trusted input, a bad
        // trusted value) leaves no half-made run directory behind. Nothing the launcher writes
        // until the worker starts is in the trust set anyway: task.md, system.md and command.txt
        // live in the run directory, the content-addressed system notes under system/, and the
        // runs-root walk skips runs/ and system/. The fixed part of the list (gate.trust globs,
        // argv entries, the resolved executable) is resolved once and reused for every later hash
        // in the whole chain. RunGateAsync hashes again before and after the gate and refuses the
        // gate if anything changed (a worker could otherwise swap the gate command or its report
        // path).
        TrustPaths = await CollectFixedPathsAsync().ConfigureAwait(false);
        (List<string> snapshotPaths, IReadOnlyDictionary<string, HashSet<GateTrust.TrustSource>> snapshotSources) =
            await CollectCheckPathsAsync(_noExclusions).ConfigureAwait(false);
        // A declared output that is also a trusted input is a configuration mistake, not tampering:
        // refuse it here, before the worker starts, as a launch error (exit 2).
        ValidateDeclaredOutputs(snapshotSources);
        TrustSnapshot = await GateTrust.HashAsync(snapshotPaths).ConfigureAwait(false);
        RefuseBadSnapshotValues(snapshotSources);
        // The gate PATH's directories: one listing each, frozen as the baseline the pre-gate
        // and after-gate checks compare against (the GateTrust header's rule), with the
        // inside-the-working-tree refusal round 1 makes before the worker runs.
        await FreezeGatePathNamesAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Round 1's listing of the gate PATH's directories, frozen as the baseline the pre-gate and
    /// after-gate checks compare against (the GateTrust header's rule), plus the round-1 refusal of
    /// a PATH that reaches into the working tree (<see cref="RefuseGatePathInsideWorkingTree"/>).
    /// FreezeRound1GateResolution set both ResolvedExecutable and GatePath (or refused the launch),
    /// so this is non-null for every round-1 gate. Later rounds reuse the frozen listing and never
    /// re-run the refusal. Runs before the run directory is created, so a refusal (exit 2) leaves
    /// no half-made run directory behind.
    /// </summary>
    private async Task FreezeGatePathNamesAsync()
    {
        string? gatePath = ChainGate.GatePath;
        if (gatePath is null)
        {
            return;
        }

        GatePathNames = GateTrust.SnapshotPathNames(GateTrust.SplitGatePath(gatePath));
        string workspace = _workspaceRoot;
        RefuseGatePathInsideWorkingTree(await RepoToken.RootAsync(workspace).ConfigureAwait(false) ?? workspace, workspace, _invokingRoot.Length is 0 ? null : _invokingRoot);
    }

    /// <summary>
    /// Round-1 refusal of a gate PATH that reaches into the working tree: a PATH directory at or
    /// under the git root, the working directory or the runs root lets the worker (and anything it
    /// spawns) write the gate's own PATH, and a symlink entry whose final target lies there lets it
    /// rewrite what the link resolves to while the PATH directory's listing stays intact — the
    /// listing check would only notice after a full worker run, and the restore-mtime gap can hide
    /// it altogether. With <c>--worktree</c> the repository the launcher was called in
    /// (<paramref name="invokingRoot"/>) is refused like the rest: the worker does not live in it,
    /// but it holds the launcher's own bookkeeping (the run directory, the ledger), and the same
    /// message form names a PATH directory found there. A PATH directory whose listing can be
    /// neither read nor confirmed missing is refused in its own right: an unreadable directory is
    /// invisible to every later listing comparison (baseline and current would both say
    /// <c>unreadable</c>), so a worker that can write it could plant a tool the gate would still
    /// run. Both sides of every inside-the-working-tree comparison are canonicalised
    /// (<see cref="GateTrust.Canonical"/>), so a PATH entry through a symlinked directory or a git
    /// root behind a symlinked home is judged by the files the paths really name, and a link on the
    /// way to a PATH directory or to a final target is refused in its own right when the link path
    /// itself sits in the tree: the worker can retarget it even though the resolution lands outside
    /// today. Like every other round-1 refusal this is a launch error (exit 2), thrown before the
    /// run directory is created; the frozen listing the later rounds compare against exists only
    /// when this check passed.
    /// </summary>
    private void RefuseGatePathInsideWorkingTree(string gitRoot, string workingDirectory, string? invokingRoot)
    {
        // The roots, canonicalised once for this check: every comparison below runs against the
        // same resolved trees. The invoking root is null without --worktree (the git root and the
        // working directory are that repository then).
        string gitRootCanonical = CanonicalRootOrRefuse(gitRoot, $"git root '{gitRoot}'").Path;
        string workingDirectoryCanonical = CanonicalRootOrRefuse(workingDirectory, $"working directory '{workingDirectory}'").Path;
        string runsRootCanonical = CanonicalRootOrRefuse(Path.GetFullPath(_runsRoot), $"runs root '{Path.GetFullPath(_runsRoot)}'").Path;
        string? invokingRootCanonical = invokingRoot is null ? null : CanonicalRootOrRefuse(invokingRoot, $"invoking repository '{invokingRoot}'").Path;
        string? gatePath = ChainGate.GatePath;
        if (gatePath is not null)
        {
            foreach (string dir in GateTrust.SplitGatePath(gatePath))
            {
                GateTrust.CanonicalPath canonical = GateTrust.Canonical(dir);
                RefuseUnresolvedCanonical(canonical, $"gate PATH directory '{dir}'");
                RefuseCanonicalInsideWorkingTree(
                    canonical,
                    gitRootCanonical,
                    workingDirectoryCanonical,
                    runsRootCanonical,
                    invokingRootCanonical,
                    $"gate PATH directory '{dir}'",
                    $"gate PATH directory '{dir}' is inside the working tree");
            }
        }

        RefuseGatePathListingDangers(gitRootCanonical, workingDirectoryCanonical, runsRootCanonical, invokingRootCanonical);
    }

    /// <summary>
    /// The second half of the round-1 gate PATH refusal, over the frozen listings: a directory whose
    /// listing can be neither read nor confirmed missing is refused in its own right (an unreadable
    /// directory is invisible to every later listing comparison — baseline and current would both
    /// say <c>unreadable</c> — so a worker that can write it could plant a tool the gate would still
    /// run; a missing directory the gate never sees entries from is fine), and a readable
    /// directory's symlink entries are judged like the directories themselves: a final target at or
    /// under the working tree, or reached through a link that sits there, is refused — and so is an
    /// entry whose own canonical resolution gives up (a link loop, too many links), which like an
    /// unreadable directory is invisible to the later entry comparison.
    /// </summary>
    private void RefuseGatePathListingDangers(string gitRootCanonical, string workingDirectoryCanonical, string runsRootCanonical, string? invokingRootCanonical)
    {
        if (GatePathNames is null)
        {
            return;
        }

        foreach ((string directory, GateTrust.PathNameListing listing) in GatePathNames.Directories)
        {
            if (!listing.Readable && listing.Reason is not "missing")
            {
                throw new LaunchException($"gate PATH directory '{directory}' cannot be listed: {listing.Reason}");
            }

            if (!listing.Readable)
            {
                continue;
            }

            foreach ((string name, GateTrust.PathEntry entry) in listing.Entries)
            {
                // A merely dangling link (its canonical path resolves, the target does not exist)
                // stays recorded, not refused: a stale link in a system PATH directory is common,
                // and a target appearing later is caught by the entry comparison.
                if (entry.FinalTarget is not { } target || target is "dangling")
                {
                    continue;
                }

                string entryPath = Path.Combine(directory, name);
                GateTrust.CanonicalPath canonical = GateTrust.Canonical(entryPath);
                if (!canonical.Resolved)
                {
                    throw new LaunchException($"gate PATH entry '{entryPath}' cannot be resolved: {canonical.Unreadable}");
                }

                RefuseCanonicalInsideWorkingTree(
                    canonical,
                    gitRootCanonical,
                    workingDirectoryCanonical,
                    runsRootCanonical,
                    invokingRootCanonical,
                    $"gate PATH entry '{entryPath}'",
                    $"gate PATH entry '{entryPath}' links into the working tree: {target}");
            }
        }
    }

    /// <summary>
    /// Whether <paramref name="path"/> (canonical) is at or under any of the canonical roots the
    /// round-1 refusal judges the gate PATH by: the git root, the working directory, the runs root —
    /// and the invoking repository when the run owns a worktree (null otherwise).
    /// </summary>
    private static bool InsideWorkingTree(string path, string gitRoot, string workingDirectory, string runsRoot, string? invokingRoot)
    {
        return GateTrust.IsAtOrUnder(path, gitRoot)
            || GateTrust.IsAtOrUnder(path, workingDirectory)
            || GateTrust.IsAtOrUnder(path, runsRoot)
            || (invokingRoot is not null && GateTrust.IsAtOrUnder(path, invokingRoot));
    }

    /// <summary>
    /// The round-1 refusal shared by a gate PATH directory and a listing entry: the canonical path
    /// itself, or any link on the way to it, at or under the working tree is a launch error —
    /// <paramref name="insideMessage"/> names the first case, <paramref name="label"/> the path in
    /// the "resolves into the working tree" message.
    /// </summary>
    private static void RefuseCanonicalInsideWorkingTree(GateTrust.CanonicalPath canonical, string gitRootCanonical, string workingDirectoryCanonical, string runsRootCanonical, string? invokingRootCanonical, string label, string insideMessage)
    {
        if (InsideWorkingTree(canonical.Path, gitRootCanonical, workingDirectoryCanonical, runsRootCanonical, invokingRootCanonical))
        {
            throw new LaunchException(insideMessage);
        }

        if (canonical.Links.FirstOrDefault(link => InsideWorkingTree(link, gitRootCanonical, workingDirectoryCanonical, runsRootCanonical, invokingRootCanonical)) is not { } via)
        {
            return;
        }

        throw new LaunchException($"{label} resolves into the working tree via '{via}'");
    }

    /// <summary>
    /// The canonical form of a root for the round-1 refusals, or a launch error when the resolution
    /// gives up (a link loop): the check must not guess from a half-resolved path.
    /// </summary>
    private static GateTrust.CanonicalPath CanonicalRootOrRefuse(string path, string what)
    {
        GateTrust.CanonicalPath canonical = GateTrust.Canonical(path);
        RefuseUnresolvedCanonical(canonical, what);
        return canonical;
    }

    /// <summary>
    /// The launch error for a path whose canonical resolution gives up (<see cref="GateTrust.CanonicalPath.Unreadable"/>).
    /// </summary>
    private static void RefuseUnresolvedCanonical(GateTrust.CanonicalPath canonical, string what)
    {
        if (canonical.Resolved)
        {
            return;
        }

        throw new LaunchException($"{what} {canonical.Unreadable}");
    }

    /// <summary>
    /// The part of the trust set that is fixed for the whole chain: every gate command's resolved
    /// executable and argv file entries, and the gate.trust literals and glob matches. Resolved
    /// once, before round 1's worker, so glob matches and argv entries never pick up files the
    /// worker or the gate create later. Each executable enters as its spec's
    /// <c>ResolvedExecutable</c> — the exact string round 1 resolved and the gate will start — so
    /// the hashed path and the started path are the same value. The per-path sources are frozen
    /// with the list: the report-path rule asks where a path is trusted from, and a later round
    /// must not re-derive that from a tree the worker has already changed. gate.trust and the
    /// prices file enter through the first command's collection only (they are chain-level, and the
    /// glob warnings must not repeat per command); the paths of all commands are unioned in order,
    /// deduped, into one shared sources dictionary. A gate.trust glob that
    /// matched no file becomes a warning on every spec (recorded in each gate.json) and a note in
    /// the result block.
    /// </summary>
    private async Task<List<string>> CollectFixedPathsAsync()
    {
        List<GateSpec> gates = NonNull(_gates);
        string cwd = _workspaceRoot;
        string root = await RepoToken.RootAsync(cwd).ConfigureAwait(false) ?? cwd;
        List<string> warnings = [];
        Dictionary<string, HashSet<GateTrust.TrustSource>> sources = new(GateTrust.PathComparer);
        List<string> paths = [];
        HashSet<string> dedupe = new(GateTrust.PathComparer);
        for (int i = 0; i < gates.Count; i++)
        {
            IReadOnlyList<string>? trust = i is 0 ? gates[0].Trust : null;
            string? pricesFile = i is 0 ? _pricesFile : null;
            foreach (string path in GateTrust.CollectChainPaths(_runsRoot, root, cwd, gates[i].Command, trust, pricesFile, warnings, sources, gates[i].ResolvedExecutable))
            {
                if (dedupe.Add(path))
                {
                    paths.Add(path);
                }
            }
        }

        if (_config.File is { } configFile && dedupe.Add(configFile))
        {
            // Z2: the repository's config.json joins the trust set the gate hashes (D28).
            paths.Add(configFile);
            sources[configFile] = [GateTrust.TrustSource.RepoConfig];
        }

        FixedSources = sources;
        if (warnings.Count > 0)
        {
            _gates = [.. gates.Select(g => g with { Warnings = warnings })];
            InitialGateSpecs = _gates;
            _notes.AddRange(warnings);
        }

        return paths;
    }

    /// <summary>
    /// The paths for one trust check: the chain's fixed list plus the volatile walks re-collected now
    /// (runs-root files and the config-file walk, which are meant to catch new files), minus the
    /// caller's exclusions — empty for the before-worker and before-gate checks (nothing is excluded
    /// by default, the gate's argv entries included), the declared gate outputs for the after-gate
    /// check (the gate is expected to write exactly those). Also returns the per-path sources for
    /// this check (round 1's frozen fixed-path sources, deep-copied, plus the volatile walks'
    /// sources recorded now), so the report-path rule can ask where a path is trusted from whether
    /// or not an exclusion dropped it from the path list.
    /// </summary>
    private async Task<(List<string> Paths, IReadOnlyDictionary<string, HashSet<GateTrust.TrustSource>> Sources)> CollectCheckPathsAsync(IReadOnlySet<string> exclusions)
    {
        string cwd = _workspaceRoot;
        string root = await RepoToken.RootAsync(cwd).ConfigureAwait(false) ?? cwd;
        Dictionary<string, HashSet<GateTrust.TrustSource>> sources = new(GateTrust.PathComparer);
        foreach ((string path, HashSet<GateTrust.TrustSource> fixedSources) in NonNull(FixedSources))
        {
            sources[path] = [.. fixedSources];
        }

        List<string> volatilePaths = GateTrust.CollectVolatilePaths(_runsRoot, cwd, root, sources);
        List<string> paths = [];
        HashSet<string> dedupe = new(GateTrust.PathComparer);
        foreach (string path in NonNull(TrustPaths).Concat(volatilePaths))
        {
            if (!exclusions.Contains(path) && dedupe.Add(path))
            {
                paths.Add(path);
            }
        }

        return (paths, sources);
    }

    /// <summary>
    /// Shared empty exclusion set: the before-worker snapshot and the pre-gate comparison exclude
    /// nothing. No argv entry is ever excluded by default — the old runnable-argv heuristic (argv
    /// position, execute bits) missed wrappers such as <c>env VAR=1 sh gate.sh</c>, where the report
    /// is neither argv[0] nor argv[1] and carries no execute bit, so guessing was dropped in favour
    /// of the profile's explicit <c>gate.outputs</c> declaration.
    /// </summary>
    private static readonly IReadOnlySet<string> _noExclusions = new HashSet<string>(GateTrust.PathComparer);

    /// <summary>
    /// The profile's declared <c>gate.outputs</c> for one command, resolved against the git root (or
    /// the working directory when not in git) — the same anchor the trust entries resolve against.
    /// Absolute entries are used as-is, normalised by <see cref="ResolveOutputEntry"/>.
    /// </summary>
    private static List<string> DeclaredOutputPaths(GateSpec spec, int index, string anchor)
    {
        if (spec.Outputs is not { Count: > 0 })
        {
            return [];
        }

        string label = OutputLabel(spec, index);
        List<string> resolved = new(spec.Outputs.Count);
        foreach (string entry in spec.Outputs)
        {
            resolved.Add(ResolveOutputEntry(entry, anchor, label));
        }

        return resolved;
    }

    /// <summary>
    /// One command's declared gate outputs as the exclusion set of its after-gate trust comparison:
    /// the gate is expected to write them, so they leave both sides of that one comparison. The
    /// before-worker snapshot, the pre-gate comparison and every other command's comparison exclude
    /// nothing (<see cref="_noExclusions"/>) — the worker and the other commands must not change a
    /// declared output either; only the command that declared it, after its pre-gate check, may.
    /// </summary>
    private static IReadOnlySet<string> DeclaredOutputExclusions(GateSpec spec, int index, string anchor)
    {
        List<string> outputs = DeclaredOutputPaths(spec, index, anchor);
        return outputs.Count is 0 ? _noExclusions : new HashSet<string>(outputs, GateTrust.PathComparer);
    }

    /// <summary>
    /// How a spec's outputs are named in profile errors: the legacy <c>gate</c> for a
    /// single-command gate, <c>gate.commands[k]</c> for the commands form (k the profile-order
    /// index, passed in by the caller so it matches the loop that produced the spec).
    /// </summary>
    private static string OutputLabel(GateSpec spec, int index) =>
        spec.Name is null ? "gate" : $"gate.commands[{index.ToString(CultureInfo.InvariantCulture)}]";

    // (The anchor the declared outputs resolve against is the workspace root, the same one the
    // trust entries resolve against.)

    private static string ResolveOutputEntry(string entry, string anchor, string label) => GateSpec.ResolveOutputEntry(entry, anchor, label);

    /// <summary>
    /// Refuses a round-1 snapshot value in a bad state (<see cref="GateTrust.IsBadValue"/>: nonregular
    /// or unreadable) — a directory, a device such as <c>/dev/null</c> named in the argv, a dangling
    /// link, one the open could not read in time. The chain would
    /// refuse it at the pre-gate check anyway ("is not a regular file", exit 5) — after a full worker
    /// run, on every launch. It is a configuration mistake, not tampering, so it fails here as a
    /// launch error (exit 2) naming the path and the trust sources it came from, before the worker
    /// starts — the same rule as the directory-literal refusal.
    /// </summary>
    private void RefuseBadSnapshotValues(IReadOnlyDictionary<string, HashSet<GateTrust.TrustSource>> sources)
    {
        foreach ((string path, string value) in NonNull(TrustSnapshot).Hashes)
        {
            if (!GateTrust.IsBadValue(value))
            {
                continue;
            }

            string source = sources.TryGetValue(path, out HashSet<GateTrust.TrustSource>? set) && set.Count > 0
                ? string.Join(", ", set.Order().Select(s => SourceName(s)))
                : "unknown source";
            throw new LaunchException($"trusted path '{path}' ({source}) is not a regular file: {value}");
        }
    }

    private static string SourceName(GateTrust.TrustSource source)
    {
        return source switch
        {
            GateTrust.TrustSource.ArgvEntry => "argv entry",
            GateTrust.TrustSource.Executable => "the resolved gate executable",
            GateTrust.TrustSource.TrustEntry => "a gate.trust entry",
            GateTrust.TrustSource.PricesFile => "the prices file",
            GateTrust.TrustSource.RepoConfig => "the repository's config.json",
            GateTrust.TrustSource.ConfigWalk => "the config walk",
            GateTrust.TrustSource.RunsRootWalk => "the runs-root walk",
            _ => source.ToString(),
        };
    }

    /// <summary>
    /// Refuses, per command, a declared output that is also a trusted gate input from any source
    /// other than an argv entry: the resolved executable, a gate.trust literal or glob match, the
    /// prices file, a config-walk file (<c>global.json</c>, <c>nuget.config</c>,
    /// <c>dotnet-tools.json</c>, <c>.config/dotnet-tools.json</c>) or a runs-root file. The config
    /// walk adds its candidate paths whether or not they exist, so a declared output with a
    /// config-walk file name is already refused by that check — no file-name rule is needed on top.
    /// The one refusal that applies whether or not the file is in the trusted set yet is the
    /// runs-root one: the moment the gate creates an output at or under the runs root outside the
    /// launcher's own bookkeeping subtrees, a later round's runs-root walk picks it up and the
    /// pre-gate check fails on the launcher's own tree. Like the walk's skip set, <c>runs/</c>,
    /// <c>inbox/</c> and <c>system/</c> under the runs root are exempt — the walk never descends
    /// into them, so an output there can never trip a later round (and <c>inbox/</c> is a likely
    /// place for scratch output). An argv entry is allowed as a trusted input: the operator may pin
    /// the very file the gate writes to (e.g. <c>sh gate.sh artifacts/check.sarif</c> with the path
    /// in the argv and in <c>gate.outputs</c>) — it is compared before the gate, and only the
    /// after-gate comparison excludes it. An output declared by two different commands is refused
    /// too: each command's after-gate exclusion is its own outputs only, so a shared declaration
    /// would let whichever command ran first rewrite the other's trusted input unnoticed. Runs with
    /// the round-1 snapshot, before the run directory is created: a collision is a profile mistake,
    /// so it fails as a launch error (exit 2), not as a trust violation.
    /// </summary>
    private void ValidateDeclaredOutputs(IReadOnlyDictionary<string, HashSet<GateTrust.TrustSource>> sources)
    {
        List<GateSpec> gates = NonNull(_gates);
        if (gates.TrueForAll(g => g.Outputs is not { Count: > 0 }))
        {
            return;
        }

        string anchor = _workspaceRoot;
        string runsRoot = Path.GetFullPath(_runsRoot);
        // Both sides of the runs-root comparison are canonicalised: a declared output that reaches
        // the runs root through a symlink — or a bookkeeping subtree (runs/, inbox/, system/)
        // someone replaced with a symlink pointing out of the root — is judged by where the paths
        // really resolve.
        GateTrust.CanonicalPath runsRootCanonical = CanonicalRootOrRefuse(runsRoot, $"runs root '{runsRoot}'");
        GateTrust.CanonicalPath runsDirCanonical = CanonicalRootOrRefuse(Path.Combine(runsRoot, "runs"), $"runs root subtree '{Path.Combine(runsRoot, "runs")}'");
        GateTrust.CanonicalPath inboxDirCanonical = CanonicalRootOrRefuse(Path.Combine(runsRoot, "inbox"), $"runs root subtree '{Path.Combine(runsRoot, "inbox")}'");
        GateTrust.CanonicalPath systemDirCanonical = CanonicalRootOrRefuse(Path.Combine(runsRoot, "system"), $"runs root subtree '{Path.Combine(runsRoot, "system")}'");
        // The same subtrees AddRunsRootFiles never descends into: the launcher's own bookkeeping.
        Dictionary<string, int> claimed = new(GateTrust.PathComparer);
        for (int k = 0; k < gates.Count; k++)
        {
            if (gates[k].Outputs is not { Count: > 0 } outputs)
            {
                continue;
            }

            string label = OutputLabel(gates[k], k);
            for (int i = 0; i < outputs.Count; i++)
            {
                string full = ResolveOutputEntry(outputs[i], anchor, label);
                if (claimed.TryGetValue(full, out int owner) && owner != k)
                {
                    throw new LaunchException($"{label}.outputs[{i.ToString(CultureInfo.InvariantCulture)}] '{full}' is declared by two gate commands");
                }

                claimed[full] = k;
                if (sources.TryGetValue(full, out HashSet<GateTrust.TrustSource>? set)
                    && set.Any(s => s is not GateTrust.TrustSource.ArgvEntry))
                {
                    throw new LaunchException($"{label}.outputs[{i.ToString(CultureInfo.InvariantCulture)}] '{full}' is a trusted gate input");
                }

                GateTrust.CanonicalPath fullCanonical = GateTrust.Canonical(full);
                RefuseUnresolvedCanonical(fullCanonical, $"{label}.outputs[{i.ToString(CultureInfo.InvariantCulture)}] '{full}'");
                if (GateTrust.IsAtOrUnder(fullCanonical.Path, runsRootCanonical.Path)
                    && !GateTrust.IsAtOrUnder(fullCanonical.Path, runsDirCanonical.Path)
                    && !GateTrust.IsAtOrUnder(fullCanonical.Path, inboxDirCanonical.Path)
                    && !GateTrust.IsAtOrUnder(fullCanonical.Path, systemDirCanonical.Path))
                {
                    throw new LaunchException($"{label}.outputs[{i.ToString(CultureInfo.InvariantCulture)}] '{full}' is at or under the runs root outside runs/");
                }
            }
        }
    }

    /// <summary>
    /// The run's end (W6, in the order of <c>RunEnd.Order</c>): the worker step's (<see cref="WorkerStatus"/>), then
    /// the wrap-up at the line (W1), then <c>out-of-scope</c>, last <c>permission-denied</c> (W3).
    /// </summary>
    private string Status()
    {
        Meter meter = NonNull(_meter);
        string status = WorkerStatus();
        // A v2 status the session decided (a metering failure's error, a crash) is never turned into a wrap-up: exit 3
        // invites a continuation, and an unmetered run must not be one of those.
        if (meter.WrappedUp && _v2Status is null && status is "success" or "error")
        {
            status = "wrapped-up";
        }

        if ((status is "success" or "wrapped-up") && (_gitTamper.Count > 0 || _config.Changed.Count > 0 || _roles.OutOfScope.Count > 0 || TestsWroteOutside()))
        {
            // The run changed the repository's own git metadata (out of scope whatever the worker said, issue
            // #114), one of the launcher's own configuration files (Z4), a declared test path its role keeps
            // none of, or — a tests run — a path outside the declared ones (Z56). The status is not a success, so the run exits 1 like every other non-success. A
            // wrap-up counts too: it exits 3 and invites a continuation, and such a run must not be one of those.
            status = "out-of-scope";
        }

        // W3 (D17): a refused permission request replaces success and wrapped-up, after out-of-scope, unless the worker
        // ended success, at least one gate is configured, every gate passed and the report names each refusal. Before
        // the gate has run on a success with a gate configured the rule waits (the gate runs only on a success);
        // DecideStatusAsync decides again after it.
        return _outcome.RefusalStatus(status, gates: _gates is { Count: > 0 }, gatePending: !_gateDecided,
            gateClean: LastGate is { Decision: GateChain.Clean }, report: ReportBody());
    }

    /// <summary>
    /// Z56, the tests half: a <c>tests</c> run's write scope is the declared test paths, so a write outside them is
    /// not a warning only — the run ends out-of-scope (the files stay named in the WARNING and the summary).
    /// </summary>
    private bool TestsWroteOutside() => _roles is { Active: true, Name: "tests" } && _outOfScope is { Count: > 0 };

    // Set once RunGateAsync returned: Status() then applies W3 in full.
    private bool _gateDecided;

    /// <summary>
    /// The worker step's status (<see cref="Status"/>), the gate on a success, then the status again with W3 in full
    /// (the gate runs only on a success, so W3 waits for it there).
    /// </summary>
    private async Task DecideStatusAsync()
    {
        _status = Status();
        await RunGateAsync().ConfigureAwait(false);
        _gateDecided = true;
        _status = Status();
    }

    /// <summary>
    /// The text report.md is written with (before its evidence block): a v2 worker's own <c>report.md</c> when it left
    /// one (the guard lets a blocked run write only that file, W2; <see cref="V2Client.WorkerReport"/>), else the
    /// worker's final message.
    /// </summary>
    private string ReportBody() => _workerReport ?? _outcome.Report;

    // W2: a v2 worker's own report.md (read once after the worker step), or null.
    private string? _workerReport;

    /// <summary>
    /// The line of the run's fill as the result block shows it ("40%").
    /// </summary>
    private static string LinePercent(double line) => (line * 100).ToString("0.##", CultureInfo.InvariantCulture) + "%";

    /// <summary>
    /// The why of the model line (Z53): the fallback line when the launch fell back down its chain, else the pick's own reason.
    /// </summary>
    private string ModelWhy() => _fallback.Length > 0 ? _fallback : _pickReason;

    /// <summary>
    /// The status the worker step alone gives, before a wrap-up or git tampering changes it.
    /// </summary>
    private string WorkerStatus()
    {
        if (_capKilled)
        {
            return "budget-exceeded";
        }

        if (_noUsageKilled)
        {
            // C6: the launcher stopped the worker after NoUsageRule.Steps steps in a row without token numbers.
            // A worker that ended on its own at that step reads no-usage too: the stop is asked on the line
            // that completes the streak, as the cap's is on the line that reaches it.
            return "no-usage";
        }

        if (_v2Status is { } v2Status)
        {
            // A v2 session a plain serve restart cut, or a server lost for good (S6): crashed, the note says which.
            // L2: an event the follower depends on could not be read; the run was stopped: error.
            return v2Status;
        }

        if (_outcome.Truncated)
        {
            // The provider's output limit cut the last step off and that step produced nothing:
            // the run was truncated, not finished (issue #115). It is never a success, even when
            // the worker itself exited cleanly.
            return "truncated";
        }

        if (!_outcome.HasResult)
        {
            if (_timedOut)
            {
                return "timed-out";
            }

            return _exitCode is not 0 ? "crashed" : "no-result";
        }

        return _outcome.IsError ? "error" : "success";
    }

    /// <summary>
    /// The cap-death gate (issue #401): whether this run's end shape is an upstream refusal a pool
    /// cap could have caused. Exactly: the run ended <c>error</c> — not a crash, a timeout, a
    /// budget stop or a no-usage stop — the end carried the worker harness's own error report
    /// (<see cref="Outcome.HasResult"/> and <see cref="Outcome.UpstreamErrorReported"/>: the
    /// harness rode the provider's refusal out and ended the run itself — claude's result line
    /// with <c>is_error</c> true, the usage-limit ride-out, or opencode's error event), and no
    /// launcher-side v2 status decided the end (<c>_v2Status</c> null: a metering failure, an
    /// unreadable event, a resumed session or a still-running stop never saw the provider). The
    /// exit-code-derived <see cref="Outcome.IsError"/> never decides here: on the v1 opencode
    /// runtime any non-zero exit sets it, so a local crash after a text-producing step would
    /// otherwise end <c>error</c> with a result — and a local crash while the pool is busy is not
    /// a cap death.
    /// </summary>
    private bool UpstreamRefusalEnd =>
        _status is "error" && _v2Status is null && _outcome.HasResult && _outcome.UpstreamErrorReported;

    /// <summary>
    /// The cap classification (issue #401): on an upstream-refusal end of a run whose provider
    /// carries a readable quota (a subscription-billed provider with a quota adapter — the only
    /// runs that have an after-reading at all), the first window of the reading at or over its
    /// threshold (<see cref="QuotaReading.CappedParts"/>, the provider's own
    /// <c>quota.maxPercent</c> — the shipped books give 90 for the 5h and 85 for the weekly
    /// window) names the cap. When the re-read failed or no reading exists (claude-family legs on
    /// <c>billing: auto</c> read no quota), there is nothing to classify and the field is absent —
    /// today's behavior.
    /// </summary>
    private void DecideQuotaCap()
    {
        if (!UpstreamRefusalEnd || _quotaAfter is not { } after || after.CappedParts(NonNull(_providerInfo)) is not { } capped)
        {
            return;
        }

        _quotaCapWindow = capped.Name;
        _quotaCapPercent = capped.Percent;
        _quotaCapReset = capped.Reset;
    }

    /// <summary>
    /// Whether this end was classified as a cap death (<see cref="DecideQuotaCap"/>).
    /// </summary>
    private bool QuotaCapped => _quotaCapWindow is not null;

    private async Task RunGateAsync()
    {
        // The gate only runs after a successful worker (a non-success status ends the chain with the
        // today's exit code; --no-gate or no profile key skips it).
        if (_gates is null || _status is not "success")
        {
            return;
        }

        _live?.GateStarted(Round, ChainGate.MaxRounds);

        // One round: every command in profile order, each between its own two trust checks. A
        // finding never stops the round (the worker should see every tool's findings at once); the
        // first error — or trust violation — does, because an error already ends the chain and a
        // violation means the inputs of every later command are tampered. Commands that did not run
        // are simply absent from the results. The round's pre-round flag — true only when the round
        // ended on a pre-check violation before the first command — is forwarded to
        // GateRound.Aggregate, which then leaves the message unprefixed (no command ran,
        // the worker is the cause; legacy single-command text).
        List<Gate.GateResult> results = [];
        bool preRound = false;
        for (int i = 0; i < _gates.Count; i++)
        {
            (string? violation, Gate.GateResult result, bool preCheckViolation) = await RunOneGateCommandAsync(_gates[i], i).ConfigureAwait(false);
            results.Add(result);
            if (violation is not null || result.Outcome is "error")
            {
                preRound = i is 0 && preCheckViolation;
                break;
            }
        }

        FinishRound(results, preRound);
    }

    /// <summary>
    /// One command of the round: its trusted run, then — when the trust check fired — the failure
    /// result <see cref="Gate.WriteFailureAsync"/> records for it (the gate's real exit code, count
    /// and duration stay when the gate already ran; only the outcome and error are replaced). The
    /// third element is true only when the violation came from the pre-gate check (no gate ran):
    /// the round loop combines it with the index to decide whether the aggregate error is the
    /// pre-round, unprefixed form.
    /// </summary>
    private async Task<(string? Violation, Gate.GateResult Result, bool PreCheckViolation)> RunOneGateCommandAsync(GateSpec spec, int index)
    {
        (string? violation, Gate.GateResult? gateRan, bool preCheckViolation) = await RunTrustedGateAsync(spec, index).ConfigureAwait(false);
        Gate.GateResult result = violation is null
            ? gateRan!
            : await Gate.WriteFailureAsync(RunDir, spec, violation, gateRan).ConfigureAwait(false);
        return (violation, result, preCheckViolation);
    }

    /// <summary>
    /// Runs one gate command between the two trust checks. Both compare against round 1's
    /// before-worker snapshot (patched with this round's earlier command outputs), never against a
    /// fresh baseline: a later round must not accept whatever is on disk when it starts, or a
    /// tampering process that survives into it would hide. Returns the trust violation message (null
    /// when clean) and the gate result when the gate ran. After a clean after-gate check, the
    /// declared outputs that are in the trusted set are re-hashed into <see cref="PostGateOutputs"/>
    /// (and this round's baseline) so the next round accepts the gate's own write and nothing else.
    /// The third tuple element, PreCheckViolation, is true only when the violation came from the
    /// pre-gate check (the trust or PATH check before the gate ran): a gate start failure, a
    /// timeout, a cancellation, and a post-gate violation all leave it false — the command did
    /// its run (or tried to), and the chain should name it.
    /// </summary>
    private async Task<(string? Violation, Gate.GateResult? GateRan, bool PreCheckViolation)> RunTrustedGateAsync(GateSpec spec, int index)
    {
        // Pre-gate: a worker may have swapped a trusted input between round 1's before-worker
        // snapshot and now — or, for the second and later commands, an earlier command of this round
        // may have (the prefix says which). Nothing is excluded: a declared gate output is compared
        // like any other trusted path here, because only the command that declared it may write it,
        // after this check. The check refuses the gate with a precise list of changed paths so the
        // chain ends in `error` instead of running the gate against tampered inputs.
        string changedPrefix = index is 0 ? "the worker changed files the gate trusts: " : "trusted files changed between gate commands: ";
        string? violation;
        try
        {
            violation = TrustSnapshot is not null
                ? await TrustViolationMessageAsync(_noExclusions, reportPath: null, changedPrefix, spec, index).ConfigureAwait(false)
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A trust check that cannot read the tree fails closed as a trust violation (outcome
            // `error`, exit 5) rather than crashing the launch with exit 2.
            return ($"the trusted inputs could not be checked: {ex.Message}", null, PreCheckViolation: true);
        }

        violation ??= GatePathViolation(index is 0 ? "the worker changed a gate PATH directory: " : "a gate PATH directory changed between gate commands: ");

        if (violation is not null)
        {
            return (violation, null, PreCheckViolation: true);
        }

        Gate.GateResult result;
        try
        {
            result = await Gate.RunAsync(spec, RunDir, CancellationToken.None, _workspaceRoot).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A failure inside the gate runner itself (opening the gate log, writing its json) is not
            // a trust-check failure: name the actual cause instead of blaming the trusted inputs.
            return ($"the gate could not be run: {ex.Message}", null, PreCheckViolation: false);
        }

        return (await PostGateCheckAsync(result, spec, index).ConfigureAwait(false), result, PreCheckViolation: false);
    }

    /// <summary>
    /// The after-gate trust check plus the post-gate bookkeeping that follows it when the check is
    /// clean. Post-gate: a process the worker detached can survive the worker's exit and rewrite
    /// a trusted file between the pre-gate check and the gate's end. The pre-gate check
    /// is not enough; we hash a third time after the gate exits and refuse the chain on
    /// any difference from round 1's before-worker snapshot (or a bad state). The
    /// declared gate outputs leave this comparison on both sides — the gate is expected
    /// to write exactly those paths; everything else (the gate's argv entries included)
    /// must match. The gate's report path is checked first, inside the same call: it may
    /// be under this run's directory or a declared output, it is a trust violation when
    /// it is a trusted input from any source, and it is invisible to the trust set
    /// otherwise.
    ///
    /// Remaining gap: a detached process that swaps a trusted file between two hashes and
    /// restores it before the next hash escapes the check. The worker's processes no longer
    /// outlive the run's end: the launcher arms the child subreaper before the worker starts,
    /// signals the worker's process group at its exit, and kills and reaps the escapees the
    /// group cannot reach, by pid (#116, Subreaper.Sweep) — so the swap itself has to happen
    /// while the worker is live, between two hashes.
    /// After a clean check, the declared outputs that are in the trusted set are re-hashed into
    /// <see cref="PostGateOutputs"/> so the next round's baseline accepts the gate's own write and
    /// nothing else.
    /// </summary>
    private async Task<string?> PostGateCheckAsync(Gate.GateResult result, GateSpec spec, int index)
    {
        try
        {
            string? violation = TrustSnapshot is not null
                ? await TrustViolationMessageAsync(DeclaredOutputExclusions(spec, index, _workspaceRoot), result.ReportPath,
                    "trusted files changed while the gate ran: ", spec, index).ConfigureAwait(false)
                : null;

            violation ??= GatePathViolation("a gate PATH directory changed while the gate ran: ");

            if (violation is null)
            {
                await HashRoundOutputsAsync(spec, index).ConfigureAwait(false);
            }

            return violation;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A trust check that cannot read the tree fails closed as a trust violation (outcome
            // `error`, exit 5) rather than crashing the launch with exit 2.
            return $"the trusted inputs could not be checked: {ex.Message}";
        }
    }

    /// <summary>
    /// The listing trust check over the gate PATH's directories against round 1's frozen listing:
    /// one enumeration per directory, no hashing (<see cref="GateTrust.PathNameViolations"/>). Null
    /// when there is no frozen listing or no frozen PATH (a hand-built context without the trust
    /// fields) or nothing changed. A violation here ends the chain with <c>error</c> (exit 5) like
    /// the hash-based checks; <paramref name="prefix"/> says which check found it, and the remedy
    /// hint is appended so the cause is actionable.
    /// </summary>
    private string? GatePathViolation(string prefix)
    {
        string? gatePath = ChainGate.GatePath;
        if (GatePathNames is null || gatePath is null)
        {
            return null;
        }

        IReadOnlyList<string> diffs = GateTrust.PathNameViolations(GatePathNames, GateTrust.SplitGatePath(gatePath));
        return diffs.Count is 0 ? null : prefix + string.Join(", ", diffs) + PathPathHint;
    }

    /// <summary>
    /// Appended to every gate PATH violation: these directories are usually written by installs and
    /// updates, so the message names the remedy (install before launching, or call by absolute path)
    /// instead of leaving the operator to guess why an unrelated install ended the chain.
    /// </summary>
    private const string PathPathHint = " (PATH directories must not change during a gated run; install tools before launching or call them by absolute path)";

    /// <summary>
    /// After one command's clean after-gate check: hashes the declared outputs of that command that
    /// are keys of the round's baseline (the trusted set) and merges the fragment into
    /// <see cref="PostGateOutputs"/> (drives <see cref="RoundBaseline"/> for this round's later
    /// commands and is the patch the chain loop hands the next round, which merges it over round 1's
    /// snapshot, keeping round 1's values everywhere else). The command was allowed to rewrite
    /// exactly those paths, so every later comparison must carry their post-gate values. Nothing to
    /// do when there is no snapshot or none of the command's outputs is in the trusted set.
    /// </summary>
    private async Task HashRoundOutputsAsync(GateSpec spec, int index)
    {
        if (TrustSnapshot is null)
        {
            return;
        }

        GateTrust.Snapshot baseline = NonNull(RoundBaseline);
        List<string> outputs =
            [.. DeclaredOutputPaths(spec, index, _workspaceRoot).Where(p => baseline.Hashes.ContainsKey(p))];
        if (outputs.Count is 0)
        {
            return;
        }

        GateTrust.Snapshot fragment = await GateTrust.HashAsync(outputs).ConfigureAwait(false);
        PostGateOutputs = PostGateOutputs is null ? fragment : MergePostGateOutputs(PostGateOutputs, fragment);
    }

    /// <summary>
    /// Round 1's snapshot with the post-gate declared-output values (<paramref name="postGate"/>)
    /// replacing their keys — nothing else. The merge is anchored on round 1's snapshot every round,
    /// so a value only the gate writes can never leak into the baseline for any other path.
    /// </summary>
    private static GateTrust.Snapshot MergePostGateOutputs(GateTrust.Snapshot baseline, GateTrust.Snapshot postGate)
    {
        Dictionary<string, string> merged = new(baseline.Hashes, GateTrust.PathComparer);
        foreach ((string path, string value) in postGate.Hashes)
        {
            merged[path] = value;
        }

        return new GateTrust.Snapshot(merged);
    }

    /// <summary>
    /// Runs one trust check against the round's baseline (round 1's before-worker snapshot patched
    /// with this round's earlier command outputs). When the gate has already run,
    /// <paramref name="reportPath"/> is the report path it named: it is checked first, because a
    /// trusted input the gate just announced it writes over deserves a precise error instead of a
    /// generic comparison failure (<see cref="GateTrust.ReportPathViolation"/>) — and the report-path
    /// rule's exemption set is <paramref name="spec"/>'s own declared outputs. Then compare the
    /// path sets first (a file that appeared or vanished is reported before anything is hashed),
    /// then hash the stable list and stop at the first entry that differs or sits in a bad state, so
    /// a planted FIFO cannot cost a timeout per entry. Returns null when the tree is clean;
    /// otherwise the error message for the chain's trust violation.
    /// </summary>
    private async Task<string?> TrustViolationMessageAsync(IReadOnlySet<string> exclusions, string? reportPath, string changedPrefix, GateSpec spec, int index)
    {
        GateTrust.Snapshot before = NonNull(RoundBaseline);
        (List<string> paths, IReadOnlyDictionary<string, HashSet<GateTrust.TrustSource>> sources) = await CollectCheckPathsAsync(exclusions).ConfigureAwait(false);

        if (GateTrust.ReportPathViolation(reportPath, sources, DeclaredOutputExclusions(spec, index, _workspaceRoot), RunDir) is { } reportViolation)
        {
            return reportViolation;
        }

        List<string> setDiff = GateTrust.SetDifferences(before, paths, exclusions);
        if (setDiff.Count > 0)
        {
            return $"{changedPrefix}{string.Join(", ", setDiff)}";
        }

        GateTrust.TrustDiff? diff = await GateTrust.FirstDiffAsync(before, paths).ConfigureAwait(false);
        if (diff is null)
        {
            return null;
        }

        // A bad state that round 1's snapshot already had is a configuration problem, not something
        // the worker or the gate did: word the error accordingly instead of accusing a change.
        return diff.IsBad && before.Hashes.TryGetValue(diff.Path, out string? expected) && expected == diff.Value
            ? $"trusted path '{diff.Path}' is not a regular file"
            : $"{changedPrefix}{diff.Path}";
    }

    /// <summary>
    /// The one finish path of a round: aggregate the commands' results into the one
    /// <see cref="Gate.GateResult"/> the chain decision feeds on (for the single-command form that
    /// is the one result itself), then decide. A trust violation needs no forcing here: its result
    /// already carries outcome <c>error</c> (<see cref="Gate.WriteFailureAsync"/>), which
    /// <see cref="GateChain.Decide"/> passes through, and StuckReason is only set on a stuck
    /// decision. The commands form records the per-command results on <see cref="GateOutcome.Commands"/>.
    /// <paramref name="preRoundViolation"/> is true only when the round ended on a pre-check
    /// violation before the first command; the aggregate then leaves the error unprefixed.
    /// </summary>
    private void FinishRound(List<Gate.GateResult> results, bool preRoundViolation)
    {
        List<GateSpec> gates = NonNull(_gates);
        Gate.GateResult aggregate = GateRound.Aggregate(gates, results, Round, RunDir, preRoundViolation);
        GateResult = aggregate;

        List<int> countsIncludingThis = GateContext is null
            ? [aggregate.Count ?? 0]
            : [.. GateContext.Counts, aggregate.Count ?? 0];
        decimal chainCostIncludingThis = ChainCostUsd + NonNull(_meter).Spent;
        decimal maxTotalUsd = ChainGate.MaxTotalUsd ?? 0m;
        int maxRounds = ChainGate.MaxRounds;

        string decision = GateChain.Decide(aggregate, countsIncludingThis, Round, maxRounds, chainCostIncludingThis, maxTotalUsd);
        string? stuckReason = decision is GateChain.Stuck
            ? GateChain.StuckReason(countsIncludingThis, Round, maxRounds, chainCostIncludingThis, maxTotalUsd)
            : null;

        Counts = countsIncludingThis;
        ChainCostUsd = chainCostIncludingThis;
        LastGate = new GateOutcome(decision, aggregate, RunDir, countsIncludingThis, chainCostIncludingThis, stuckReason,
            Commands: GateRound.IsMulti(gates) ? results : null);
    }

    private async Task ComputeSummaryStatsAsync()
    {
        _report = ReportBody();
        Meter meter = NonNull(_meter);
        _calls = meter.Calls();
        _tok = Usage.Totals(_calls, _outcome.Thinking);
        List<long> contexts = [.. _calls.Select(c => c.Context)];
        _first = contexts.Count > 0 ? contexts[0] : 0;
        _peak = contexts.Count > 0 ? contexts.Max() : 0;
        _firstCall = _calls.Count > 0 ? _calls[0] : null;
        double? firstCallCacheReadShare = null;
        if (_firstCall?.Context > 0)
        {
            firstCallCacheReadShare = Math.Round((double)_firstCall.CacheRead / _firstCall.Context, 3, MidpointRounding.ToEven);
        }
        _firstCallCacheReadShare = firstCallCacheReadShare;

        _hookChecks = File.Exists(Path.Combine(RunDir, "hook.log")) ? await Launcher.CountLinesAsync(Path.Combine(RunDir, "hook.log")).ConfigureAwait(false) : 0;
        // A run whose repository metadata the launcher cannot vouch for gets no invitation of its
        // own: the operator has to look at the metadata first, and a fresh worker would run on a
        // repository whose config carries what this one planted (issue #114). #357: the rule of the
        // continue: line (ContinuationAllowed, #243): inside git a known verdict and no findings;
        // really outside git there is no metadata, and the line is offered; git's verdict unknown
        // is no invitation.
        // #401: on a cap-classified end the chain entries of the provider whose window capped are
        // skipped (they would die the same death); every other end keeps today's next.
        DecideQuotaCap();
        if (!ContinuationAllowed() || _status is "wrapped-up" or "success")
        {
            _next = null;
        }
        else
        {
            _next = _roles.Next(QuotaCapped, _provider, _model);
        }

        // The review policy's doing over a launch that reviews a change of the roles model (Z71-Z74), the verdict
        // landing in the summary's review section, the result block and the wake.
        await _roles.ApplyReviewPolicyAsync(_report, _taskText, Path.Combine(_runsRoot, "runs.jsonl"), _notes).ConfigureAwait(false);
        _outcome.ReviewLine = _roles.ReviewLine;
    }

    private void BuildSummary()
    {
        Meter meter = NonNull(_meter);
        _summary = new JsonObject
        {
            // Bumped when a field changes meaning or is removed; added fields keep the version. Rows without it are 0.
            ["schema_version"] = Launcher.RunSchemaVersion,
            ["timestamp"] = _started.ToString("o"),
            ["name"] = _name,
            ["run_dir"] = RunDir,
            ["profile"] = _profileName,
            ["runtime"] = _runtimeName,
            ["provider"] = _provider,
            ["model"] = AliasResolved ? _reportedModel : _model,
            ["model_reason"] = _pickReason.Length > 0 ? _pickReason : null,
            ["effort"] = _effort,
            ["mode"] = _mode,
            ["billing"] = _billing,
            ["cache_ttl"] = _cacheTtl,
            ["hooks"] = (_runtimeName, _mode, _keepHooks) switch
            {
                ("opencode", _, _) => "user plugins off (clean config)",
                (_, "bare", _) => "off (bare)",
                (_, _, true) => "on",
                _ => "off (managed hooks still run)",
            },
            ["status"] = _status,
            ["subtype"] = _outcome.Subtype,
            ["terminal_reason"] = _outcome.TerminalReason,
            ["exit_code"] = _exitCode,
            ["num_turns"] = _outcome.Turns,
            ["api_calls"] = _calls.Count,
            ["duration_ms"] = (long)_elapsed.TotalMilliseconds,
            ["total_cost_usd"] = decimal.Round(meter.Spent, 6, MidpointRounding.ToEven),
            ["reported_cost_usd"] = _outcome.ReportedCost,
            ["budget_usd"] = _budget,
            ["wrap_up_usd"] = null, // W1: no dollar share; the key stays for the ledger's shape (the line: fill.line)
            ["wrapped_up"] = meter.WrappedUp,
            ["hook_checks"] = _hookChecks,
            ["continued_from"] = _o.ContinueFrom is not null && GateContext is null ? Path.GetFullPath(_o.ContinueFrom) : null,
            ["escalate_to"] = _next,
            ["worktree"] = BuildWorktreeSection(),
            ["gate"] = BuildGateSection(),
            ["model_traits"] = _traitsKey,
            ["tokens"] = _tok,
            ["context_first_call"] = _first,
            ["first_call_cache_read"] = JsonValue.Create(_firstCall?.CacheRead),
            ["first_call_cache_read_share"] = JsonValue.Create(_firstCallCacheReadShare),
            ["context_peak"] = _peak,
            ["permission_denials"] = _outcome.Denials,
            ["write_scope"] = _writeScope is null ? null : new JsonArray([.. _writeScope.Select(p => (JsonNode)p)]),
            ["changed_files"] = _changed is null ? null : new JsonArray([.. _changed.Select(p => (JsonNode)p)]),
            ["out_of_scope"] = _outOfScope is null ? null : new JsonArray([.. _outOfScope.Select(p => (JsonNode)p)]),
            ["session_id"] = _outcome.SessionId,
            ["quota_before"] = _quotaBefore?.ToJson(),
            ["quota_after"] = _quotaAfter?.ToJson(),
            ["quota_used_pct"] = Launcher.QuotaDelta(_quotaBefore, _quotaAfter),
            ["notes"] = new JsonArray([.. _notes.Select(n => (JsonNode)n)]),
        };
        AddRecordTail();
    }

    /// <summary>
    /// The summary's <c>quota_cap</c> (issue #401): the classified cap's window, percent and, when
    /// the adapter gives one, the reset time (ISO 8601). Null — the key stays out of summary.json —
    /// when the end was not classified.
    /// </summary>
    private JsonObject? QuotaCapJson()
    {
        if (_quotaCapWindow is not { } window)
        {
            return null;
        }

        JsonObject o = new() { ["window"] = window, ["percent"] = _quotaCapPercent };
        if (_quotaCapReset is { } reset)
        {
            o["resets_at"] = reset.ToString("o");
        }

        return o;
    }

    /// <summary>
    /// The summary's fields after the fixed ones: what the launch asked for, the git metadata verdict and the
    /// context fill (spec C1, C6).
    /// </summary>
    private void AddRecordTail()
    {
        // #401: the base the run started from and the diff against it (additive; null outside git),
        // then the pool-cap classification of an error end — { window, percent, resets_at? }. The
        // quota_cap key goes in only when the end was classified; consumers that do not know an
        // added field ignore it, and the schema version stays.
        _summary["base_commit"] = _baseCommit;
        _summary["base_diff_stat"] = _baseDiffStat;
        if (QuotaCapJson() is { } cap)
        {
            _summary["quota_cap"] = cap;
        }

        if (_outcome.RefusedItems() is { } refused)
        {
            // Spec P5: a v2 run's refused actions, itemised {action, resources, count}; absent for every other run.
            _summary["refused"] = refused;
        }

        if (_o.AfterRun is { } after)
        {
            // Z34: the run this launch follows on its worktree key (a failed run held the train until this
            // launch named it); absent for every other run.
            _summary["after_run"] = after;
        }

        if (StateRecord)
        {
            // Spec T6: when a v2 run's record was closed (UTC), the age `sweep-runs` measures; absent for every other run.
            _summary["ended_at"] = RunStatus.Stamp(DateTimeOffset.UtcNow);
        }

        // W4: the run this one continues (its run id, null when none) and the run's generation.
        _summary["continuesFrom"] = _o.ContinuesFrom;
        _summary["generation"] = _o.Generation;
        AddRoleFields();
        AddRequested();
        AddGitMetadataVerified();
        _config.AddTo(_summary);
        NonNull(_meter).AddFillTo(_summary);
    }

    /// <summary>
    /// The record's role fields (Z50-Z53, Z56), on a launch of the roles model only — a repository without the
    /// file runs as today (Z1), its record untouched: the role the launch ran as, the fallback line of the pick
    /// (Z53), the declared test paths the run wrote (each of them a finding; the run ends out-of-scope over them,
    /// Z56), and the run this launch reviews. Additive fields, so the run schema version stays.
    /// </summary>
    private void AddRoleFields()
    {
        if (!_config.Active)
        {
            return;
        }

        _summary["role"] = _roles.Name;

        if (_fallback.Length > 0)
        {
            _summary["model_fallback"] = _fallback;
        }

        if (_roles.OutOfScope.Count is not 0)
        {
            _summary["role_out_of_scope"] = new JsonArray([.. _roles.OutOfScope.Select(p => (JsonNode)p)]);
        }

        if (_roles.ReviewOfRun is not { } reviewOf)
        {
            return;
        }

        _summary["review_of"] = reviewOf;
        // Z71-Z74: the review policy's verdict over this launch's own report — readable findings or none, the
        // classes the change carried, the minors' fate, the rounds. A change pushed by hand reads its state from
        // here (`review: missing`, `review: major-open`), as the result block and the wake say it.
        _summary["review"] = _roles.ReviewSection();
    }

    /// <summary>
    /// What the launch asked for beside its settings: the owner track (spec I5, null for none) and,
    /// when an alias was resolved, the model requested.
    /// </summary>
    private void AddRequested()
    {
        _summary["owner_track"] = _o.OwnerTrack;
        if (!AliasResolved) { return; }
        _summary["model_requested"] = _model;
    }

    /// <summary>
    /// The verdict over the repository's own git metadata (<see cref="GitMetadataVerified"/>): true when the launcher
    /// knows the run did not touch it, false when it knows it did, when it could not tell (the watch over the metadata
    /// never started) and when git's verdict over the workspace is unknown (#358). A workspace really outside git has
    /// no metadata to watch: the field is left out there, and such a run is not held back by it (issue #114).
    /// </summary>
    private void AddGitMetadataVerified()
    {
        if (GitMetadataVerified() is not { } verified)
        {
            return;
        }

        _summary["git_metadata_verified"] = verified;
    }

    /// <summary>
    /// The worktree section of the summary: the path, the branch, what became of it and why. Null
    /// for a run without a worktree.
    /// </summary>
    private JsonNode? BuildWorktreeSection()
    {
        if (_worktree is null)
        {
            return null;
        }

        JsonObject section = new()
        {
            ["path"] = _worktree.WorktreePath,
            ["branch"] = _worktree.Branch,
            ["action"] = _worktree.Action,
            ["reason"] = _worktree.Reason,
        };
        if (_trainKey is not null)
        {
            // Z30, Z35: the key the train is declared by and the pull-request unit the repository names
            // (train by default — one pull request per key). Only a keyed run carries them.
            section["key"] = _trainKey;
            section["pull_request"] = _trainPullRequest ?? "train";
        }

        return section;
    }

    private JsonNode? BuildGateSection()
    {
        GateOutcome? outcome = LastGate;
        if (outcome is null)
        {
            return null;
        }

        Gate.GateResult result = outcome.Result;
        JsonObject section = new()
        {
            ["chain_id"] = ChainId,
            ["round"] = Round,
            ["outcome"] = result.Outcome,
            ["exit_code"] = result.ExitCode,
            ["count"] = result.Count,
            ["decision"] = outcome.Decision,
            // Whether the chain goes on to another round (ContinuesChain): false on a continue-decision round that
            // did not end success, so a ledger reader does not take "continue" for "the chain goes on". Additive,
            // so the run schema version stays (review P3-08r2 finding 2).
            ["continues"] = ContinuesChain,
            ["error"] = result.Error,
            ["report_path"] = result.ReportPath,
            ["duration_ms"] = (long)result.Duration.TotalMilliseconds,
        };
        // The commands form adds the per-command results (the count vector of the round); the
        // legacy keys above hold the aggregate either way. Only adds a field, so the run schema
        // version stays.
        if (outcome.Commands is not null)
        {
            section["commands"] = GateRound.BuildCommandsJson(NonNull(_gates), outcome.Commands);
        }

        return section;
    }

    private async Task WriteSummaryAsync()
    {
        // The evidence block (issue #107): the launcher's own lines, built from the summary this
        // method writes, so the report carries the run's facts and not only the worker's prose.
        List<string> evidence = EvidenceBlock.Build(_summary, _unverified, _gitTamper, _leftovers, _config.Changed);
        _evidence = evidence;
        _summary["evidence_lines"] = new JsonArray([.. evidence.Select(line => (JsonNode)line)]);
        await Launcher.WritePlainAsync(Path.Combine(RunDir, "summary.json"), _summary.ToJsonString(Json.Indented)).ConfigureAwait(false);
        _summaryWritten = true;
        await Launcher.WritePlainAsync(Path.Combine(RunDir, "report.md"), EvidenceBlock.Render(_report, evidence)).ConfigureAwait(false);
        await File.AppendAllTextAsync(Path.Combine(_runsRoot, "runs.jsonl"), _summary.ToJsonString() + Environment.NewLine, Json.Utf8, CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>
    /// The result block of a round that ended with <paramref name="code"/>; its status line shows the launcher's exit
    /// code (#248: the gate chain's mapping over the round's code, <see cref="Launcher.ChainExitCode"/>), not the
    /// worker's own, so a run W3 made permission-denied reads exit=1, as the launcher exits.
    /// </summary>
    private async Task PrintAsync(int code)
    {
        _launcherExit = Launcher.ChainExitCode(LastGate, code);
        await PrintHeaderAsync().ConfigureAwait(false);
        await PrintNoticesAsync().ConfigureAwait(false);
        if (TamperWarning() is { } warning)
        {
            await Console.Error.WriteLineAsync(warning).ConfigureAwait(false);
        }

        await PrintReportAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// The loud warning for the error stream: the run changed the repository's own git metadata,
    /// which every later git call runs. It goes to the error stream, so it is seen even when the
    /// result block is read on the other one. Null when the run left the git metadata alone.
    /// </summary>
    private string? TamperWarning()
    {
        if (_gitTamper.Count is 0)
        {
            return null;
        }

        string extras = _gitTamper.Count > 5
            ? string.Create(CultureInfo.InvariantCulture, $" (+{_gitTamper.Count - 5} more, see summary.json)")
            : string.Empty;
        return $"WARNING:  the run changed the repository's own git metadata: {string.Join(", ", _gitTamper.Take(5))}{extras}. " +
            "Every later git call runs it (core.fsmonitor, core.hooksPath, a hook of its own); check it before accepting the run.";
    }

    private async Task PrintHeaderAsync()
    {
        CultureInfo ic = CultureInfo.InvariantCulture;
        string N(JsonNode? n) => Json.Num(n).ToString("N0", ic);
        TextWriter w = Console.Out;
        Meter meter = NonNull(_meter);
        await w.WriteLineAsync("LEAN-WORKER RESULT").ConfigureAwait(false);
        await w.WriteLineAsync($"run:      {RunDir}").ConfigureAwait(false);
        await w.WriteLineAsync(string.Create(CultureInfo.InvariantCulture, $"status:   {_status}  (subtype={_outcome.Subtype}, reason={_outcome.TerminalReason}, exit={_launcherExit})")).ConfigureAwait(false);
        string knob = _runtimeName is "opencode" ? $"variant {_variant ?? "default"}" : $"effort {_effort}";
        string modelRef = AliasResolved
            ? $"{_provider}/{_reportedModel} (alias {_model})"
            : $"{_provider}/{_model}";
        // Z53: the why is the fallback line when the launch fell back down its chain (it names the model that ran
        // and why), else the pick's own reason.
        await w.WriteLineAsync($"model:    {modelRef}{(ModelWhy().Length > 0 ? $" ({ModelWhy()})" : string.Empty)}, {knob}, profile {_profileName ?? "(none)"}").ConfigureAwait(false);
        await w.WriteLineAsync(_runtimeName is "opencode"
            ? $"runtime:  opencode, {_summary["hooks"]}"
            : $"runtime:  claude, mode {_mode}, hooks {_summary["hooks"]}, cache {_cacheTtl}").ConfigureAwait(false);
        await w.WriteLineAsync(string.Create(CultureInfo.InvariantCulture, $"work:     {_outcome.Turns} turns, {_calls.Count} API calls, {(int)_elapsed.TotalMinutes}m{_elapsed.Seconds:00}s")).ConfigureAwait(false);
        string costNote = _billing is "subscription" ? "list-price equivalent; subscription, not billed" : "list price; metered";
        string reported = _outcome.ReportedCost is { } rc && Math.Abs(rc - meter.Spent) > Math.Max(0.0005m, meter.Spent * 0.05m) ? string.Create(CultureInfo.InvariantCulture, $"; runtime reported ${rc:0.0000}") : string.Empty;
        await w.WriteLineAsync($"cost:     ${meter.Spent.ToString("0.0000", ic)} ({costNote}{reported})").ConfigureAwait(false);
        string wrapUpText = _wrapUp ? string.Create(CultureInfo.InvariantCulture, $"wrap-up at fill {LinePercent(meter.FillLine)}{(meter.WrappedUp ? " (triggered)" : string.Empty)}, {_hookChecks} hook checks") : "wrap-up off";
        await w.WriteLineAsync($"budget:   ${_budget.ToString("0.####", ic)}, {wrapUpText}{StopText()}").ConfigureAwait(false);
        string? gateLine = FormatGateLine(ic);
        if (gateLine is not null)
        {
            await w.WriteLineAsync(gateLine).ConfigureAwait(false);
        }

        await w.WriteLineAsync($"tokens:   input {N(_tok["input"])} | cache write {N(_tok["cache_write"])} | cache read {N(_tok["cache_read"])} | output {N(_tok["output"])} (thinking {N(_tok["thinking"])})").ConfigureAwait(false);
        string firstShareText = _firstCallCacheReadShare is { } s ? $" (cache read {Math.Round(s * 100, MidpointRounding.ToEven).ToString(ic)}%)" : string.Empty;
        await w.WriteLineAsync($"context:  first call {_first.ToString("N0", ic)}{firstShareText} | peak {_peak.ToString("N0", ic)}").ConfigureAwait(false);
        if (_quotaAfter is not null)
        {
            await w.WriteLineAsync($"quota:    {_quotaAfter.Line(_quotaBefore)}").ConfigureAwait(false);
        }

        await PrintTailAsync(w, ic).ConfigureAwait(false);
    }

    /// <summary>
    /// The last lines of the header: the worktree line (a run without a worktree prints none) and
    /// the files line (a run that recorded no changed files prints none).
    /// </summary>
    private async Task PrintTailAsync(TextWriter w, CultureInfo ic)
    {
        // Z74: the review policy's verdict in the result block — `review: missing`, `review: major-open` or
        // `review: clean`, the same words the summary's review section and the wake carry.
        if (_roles.ReviewBlockLine is { } review)
        {
            await w.WriteLineAsync($"review:   {review}").ConfigureAwait(false);
        }

        if (_worktree is not null)
        {
            await w.WriteLineAsync($"worktree: {_worktree.Action} {EvidenceBlock.OneLine(_worktree.Reason)} {EvidenceBlock.OneLine(_worktree.WorktreePath)}").ConfigureAwait(false);
        }

        if (_changed is null)
        {
            return;
        }

        await w.WriteLineAsync($"files:    {_changed.Count} changed in the working tree{FilesTail(ic)}").ConfigureAwait(false);
    }

    /// <summary>
    /// The tail of the files line. With a write scope: how many changed files are outside it.
    /// Without one: the invoking repository's changes (--worktree) — never "outside the write
    /// scope", there is no scope to be outside of — or the plain no-scope note when nothing was
    /// reported.
    /// </summary>
    private string FilesTail(CultureInfo ic)
    {
        if (_writeScope is not null)
        {
            return string.Create(ic, $", {_outOfScope!.Count} outside the write scope");
        }

        if (_outOfScope is { Count: > 0 } invokingOnly)
        {
            return $", {invokingOnly.Count} changed in the invoking repository";
        }

        return " (no write scope given)";
    }

    private string? FormatGateLine(CultureInfo ic)
    {
        GateOutcome? outcome = LastGate;
        if (outcome is null)
        {
            return null;
        }

        Gate.GateResult result = outcome.Result;
        int n = result.Count ?? 0;
        // The commands form adds the per-command breakdown to the continue and stuck lines; clean
        // and error stay the same text either way.
        string? breakdown = outcome.Commands is null ? null : GateRound.Counts(NonNull(_gates), outcome.Commands);
        if (outcome.Decision is GateChain.Continue && !ContinuesChain)
        {
            // M1: the gate had findings, but the round itself did not end success, so the chain ends here.
            string ended = breakdown is null ? string.Empty : $" ({breakdown})";
            return string.Create(ic, $"gate:     round {Round.ToString(ic)}, {n.ToString(ic)} finding(s){ended}; chain ended: round {_status}");
        }

        // A clean gate on a round that did not end success (W3 made it permission-denied) names the round's
        // status, so the line does not read as an all-clear (review P3-08r2 finding 3).
        string roundStatus = outcome.Decision is GateChain.Clean && _status is not "success" ? $"; round {_status}" : string.Empty;
        return outcome.Decision switch
        {
            GateChain.Clean => string.Create(ic, $"gate:     clean after {Round.ToString(ic)} round(s), findings {string.Join('→', outcome.Counts)}{roundStatus}"),
            GateChain.Continue when breakdown is not null => string.Create(ic, $"gate:     round {Round.ToString(ic)}, {n.ToString(ic)} finding(s) ({breakdown}); starting round {(Round + 1).ToString(ic)}"),
            GateChain.Continue => string.Create(ic, $"gate:     round {Round.ToString(ic)}, {n.ToString(ic)} finding(s); starting round {(Round + 1).ToString(ic)}"),
            GateChain.Stuck when breakdown is not null => string.Create(ic, $"gate:     STUCK after {Round.ToString(ic)} round(s), findings {string.Join('→', outcome.Counts)} ({outcome.StuckReason ?? "stuck"}; last: {breakdown})"),
            GateChain.Stuck => string.Create(ic, $"gate:     STUCK after {Round.ToString(ic)} round(s), findings {string.Join('→', outcome.Counts)} ({outcome.StuckReason ?? "stuck"})"),
            GateChain.Error => $"gate:     ERROR: {result.Error ?? "(no error message)"}",
            _ => null,
        };
    }

    private async Task PrintNoticesAsync()
    {
        foreach (string n in _notes)
        {
            await Console.Out.WriteLineAsync($"note:     {n}").ConfigureAwait(false);
        }

        Meter meter = NonNull(_meter);
        if (meter.WrappedUp && _status is not "out-of-scope" && ContinuationAllowed())
        {
            // A run whose repository metadata the launcher cannot vouch for must not invite a
            // continuation, wrap-up or not: the operator has to look at the metadata first, and a
            // fresh worker would run on a repository whose config may carry what this one planted
            // (issue #114). The rule is ContinuationAllowed's (#243, #357), not the worktree decision's: the summary's
            // git_metadata_verified is not false — inside git a known verdict and no findings; an unknown verdict (the
            // watch never started) is no invitation. Really outside git there is no metadata, and the line is offered;
            // git failing is not "outside git" (GitMetadataVerified).
            // #374 n1: the run id when the run index resolves it to this run dir (the next launch takes the pinned
            // route), else the absolute path.
            string value = await _o.ContinueValueAsync(RunDir).ConfigureAwait(false);
            await Console.Out.WriteLineAsync($"continue: --continue-from \"{value}\" (fresh worker, original task + this handoff; ask the operator first)").ConfigureAwait(false);
        }
        else if (_next is not null)
        {
            string value = await _o.ContinueValueAsync(RunDir).ConfigureAwait(false);
            await PrintEscalateAsync(value).ConfigureAwait(false);
        }

        foreach (string refusal in _outcome.RefusedLines())
        {
            await Console.Out.WriteLineAsync($"refused:  {refusal}").ConfigureAwait(false);
        }

        if (!meter.WrappedUp && _outcome.Denials > 0)
        {
            await Console.Out.WriteLineAsync(string.Create(CultureInfo.InvariantCulture, $"WARNING:  {_outcome.Denials} permission denial(s); see stream.jsonl. Add the needed commands to the profile's allowedTools.")).ConfigureAwait(false);
        }

        if (_outOfScope is not { Count: > 0 })
        {
            return;
        }

        string extras = _outOfScope.Count > 5 ? string.Create(CultureInfo.InvariantCulture, $" (+{_outOfScope.Count - 5} more, see summary.json)") : string.Empty;
        // Without a write scope the list holds only the invoking repository's changes (--worktree),
        // so the warning names them for what they are instead of "outside the write scope".
        string what = _writeScope is null ? "file(s) changed in the invoking repository" : "file(s) changed outside the write scope";
        await Console.Out.WriteLineAsync($"WARNING:  {_outOfScope.Count} {what}: {string.Join(", ", _outOfScope.Take(5))}{extras}. Check them before accepting the run.").ConfigureAwait(false);
        WarnRoleScope();
    }

    /// <summary>
    /// The loud warning for the declared test paths a run whose role keeps none of them wrote (Z56): the run ends
    /// out-of-scope, and the files are named here, in the notes and in the evidence block.
    /// </summary>
    private void WarnRoleScope()
    {
        if (_roles.OutOfScope.Count is 0)
        {
            return;
        }

        string extras = _roles.OutOfScope.Count > 5 ? string.Create(CultureInfo.InvariantCulture, $" (+{_roles.OutOfScope.Count - 5} more, see summary.json)") : string.Empty;
        _ = Console.Out.WriteLineAsync($"WARNING:  {_roles.OutOfScope.Count} declared test path(s) the run wrote, which role {_roles.Name} keeps none of: {string.Join(", ", _roles.OutOfScope.Take(5))}{extras}. The run is out of scope (Z56).").ConfigureAwait(false);
    }

    private async Task PrintEscalateAsync(string value)
    {
        if (!QuotaCapped)
        {
            // The plain end: today's line, byte for byte.
            await Console.Out.WriteLineAsync($"escalate: --continue-from \"{value}\" --model {_next} (next in the profile's chain; ask the operator first)").ConfigureAwait(false);
            return;
        }

        // The cap-classified end (issue #401): the escalate line names the skip (the chain
        // entries of the capped provider were passed over — they would die the same death)
        // and the window's reset time when the adapter has one, and the ready relaunch line
        // waits for the reset. PRINT ONLY: the launcher never relaunches itself (ruling 4);
        // the orchestrator owns restarts.
        string window = EvidenceBlock.OneLine(_quotaCapWindow!);
        string reset = _quotaCapReset is { } r ? $" (resets {r.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)})" : string.Empty;
        await Console.Out.WriteLineAsync($"escalate: --continue-from \"{value}\" --model {_next} (skipped {_provider}: {window} at {_quotaCapPercent!.Value.ToString("0.#", CultureInfo.InvariantCulture)}% capped{reset}; ask the operator first)").ConfigureAwait(false);
        if (_quotaCapReset is not { } t)
        {
            return;
        }

        // The reset time plus two minutes, local wall clock (systemd --on-calendar form).
        string when = t.AddMinutes(2).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        await Console.Out.WriteLineAsync($"resume after reset: systemd-run --user --on-calendar \"{when}\" bash -c 'exec {Launcher.RelaunchCommand($"--continue-from \"{value}\" --model {_next}")}' (print only, the launcher never relaunches itself; ask the operator first)").ConfigureAwait(false);
    }

    private async Task PrintReportAsync()
    {
        await Console.Out.WriteLineAsync("--- worker report ---").ConfigureAwait(false);
        if (_report.Length > _o.ReportMaxChars)
        {
            await Console.Out.WriteLineAsync(_report[.._o.ReportMaxChars]).ConfigureAwait(false);
            await Console.Out.WriteLineAsync($"[truncated; full report: {Path.Combine(RunDir, "report.md")}]").ConfigureAwait(false);
        }
        else if (_report.Length > 0)
        {
            await Console.Out.WriteLineAsync(_report).ConfigureAwait(false);
        }
        else
        {
            await Console.Out.WriteLineAsync("(no report text)").ConfigureAwait(false);
            await Launcher.PrintHeadAsync(_stderrPath, "stderr", 40).ConfigureAwait(false);
        }

        // The evidence block (issue #107): the launcher's own lines, in full. They are the facts of
        // the run, not the worker's prose, so they never count against --report-max-chars.
        await Console.Out.WriteLineAsync(EvidenceBlock.Heading).ConfigureAwait(false);
        foreach (string line in _evidence)
        {
            await Console.Out.WriteLineAsync(line).ConfigureAwait(false);
        }
    }

    private static T NonNull<T>(T? value) where T : class => value ?? throw new InvalidOperationException("LaunchRun phase order violated");

    private void RemoveScratch(string? path)
    {
        if (path is null || !Directory.Exists(path))
        {
            return;
        }

        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch (IOException ex)
        {
            _notes.Add($"config home not removed: {path} ({ex.Message})");
        }
        catch (UnauthorizedAccessException ex)
        {
            _notes.Add($"config home not removed: {path} ({ex.Message})");
        }
    }
}