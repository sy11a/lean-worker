using System.Globalization;
using System.Text.Json.Nodes;
using Continuation = LeanWorker.ContinueFrom;

namespace LeanWorker;

internal sealed class Options
{
    public const string Usage = """
        LeanWorker: run one task in a minimal-context worker (Claude Code or opencode).
        Exit codes: 0 = worker finished without error (or a gate chain ended clean); 1 = worker reported an error
        (or the provider's output limit truncated the run, or it ended budget-exceeded, no-usage, out-of-scope, ...);
        2 = launcher failed (or the launch was refused); 3 = worker wrapped up (its context fill reached the line of
        context-line.json); 4 = a gate chain ended stuck (no decrease in two consecutive rounds, max rounds reached, or cost
        cap exceeded); 5 = a gate chain ended in an error; 8 = the opencode 2 server does not answer (or refuses the
        password, or gives no version); 9 = the opencode 2 server's version is not accepted.

          --task <file>              task prompt (required unless --continue-from)
          --continue-from <run>      fresh worker on a stopped run (its run dir as a path, or its run id, no '/',
                                     looked up in the run index only): its original task + its report as the handoff, report.md copied to
                                     <runs-root>/inbox/<name>/previous-report.md; refused (exit 2) without a report
                                     (replaces --task; profile defaults to that run's; model/runtime can be overridden)
          --profile <name>           profile from <runs-root>/profiles.json (default: its defaultProfile)
          --role <name>              the role the whole launch runs as in a repository with .lean-worker/config.json
                                      (default code): code | tests | review | research, or one a tier adds (Z50);
                                      its tools, command patterns, permission mode, budget ceiling AND its chain come
                                      from the role (no chain is built in: a launch of a role whose tiers set none
                                      refuses, exit 2, naming the key to set). A run keeps its role (--continue-from
                                      across roles refuses). With test paths declared a tests run writes only those
                                      and any other role none of them (out-of-scope otherwise), and roles.tests.family
                                      names the family the picked model must be. With that file --profile is refused
                                      (exit 2), and --max-budget-usd, --allow, --tools, --permission-mode and
                                      --no-gate that would loosen the role are refused too
          --review-of <run>          the run this launch reviews (its run dir, or its run id through the run index):
                                      with review.crossFamily set, a reviewer of the coder's family refuses (exit 2)
          --system <file>            per-task notes, appended after <runs-root>/project.md
          --name <name>              run name (default: the task file's folder name)
          --runtime <claude|opencode> worker runtime (default claude; profile key "runtime")
          --opencode <v1|v2>         opencode runtime version for an opencode run (default: opencodeDefault in
                                     runtime.json in the config directory, else v1); v2 checks the opencode 2 server
                                     of runtime.json first (exit 8 when it does not answer, 9 when its version is not
                                     accepted); ignored, with a note, for a claude run; a v2 run needs an owner
                                     track (exit 2 without one) and creates its worker session on the server
          --model <id>               override the profile's model (or model chain); provider/model, e.g.
                                     zai-coding-plan/glm-5.3; a bare id is an Anthropic model
          --effort <level>           low | medium | high | xhigh | max (claude runtime)
          --variant <name>           opencode model variant (profile key "variant")
          --tools <A,B,C>            built-in tools available to the worker (Claude Code names)
          --allow <pattern>          pre-approved tool pattern, repeatable, e.g. --allow "Bash(git diff:*)"
          --write-scope <glob>       a path the task may write, repeatable, relative to the git root (e.g. "src/Foo/**");
                                     files the run changed outside it are reported (profile key "writeScope")
          --mcp-config <file>        MCP servers for this run only (claude runtime; always --strict-mcp-config)
          --max-budget-usd <n>       spend cap for the run, metered by the launcher with prices.json
          --wrap-up-at <share>       removed (W1): the run wraps up when its context fill reaches the model's line
                                     (context-line.json); refused on an opencode v2 run (exit 2), ignored with a
                                     WARNING on any other run (so is the profile key "wrapUpAt")
          --prices <file>            price file merged over the shipped and user ones (default <runs-root>/prices.json)
          --permission-mode <mode>   acceptEdits | dontAsk | plan | manual | auto | bypassPermissions
          --runs-root <dir>          default .lean-worker
          --workspace <dir>          the workspace root of a --task launch, instead of the launcher's working
                                     directory's tree (#120): the worker, the write scope and the gate run there;
                                     a task placed in another tree's launcher state refuses (exit 2, naming both)
          --worktree <branch>        run the worker in a new worktree of this repository, created from
                                      --worktree-base (needs --name) at <parent>/.worktrees/<repo>/<name>;
                                      the worktree is removed again when the run leaves it empty
          --worktree-base <ref>      the ref the new worktree is branched from (default: worktree.base of
                                      config.json, else the default branch of origin, the one the sweep
                                      compares the worktrees against)
          --worktree-key <k>         run the worker in the train's worktree named by this key (Z30): the key
                                      names the worktree and its branch (<repo> or <repo>/<name>, I1's
                                      character rule), the worktree is created from --worktree-base on
                                      first use and reused after; one run at a time (a second launch on the
                                      key refuses as busy, exit 2), a failed run holds the train until a
                                      launch names it (--after <run>), and the sweep removes the worktree
                                      when its branch is merged and no run holds its claim. Without a key
                                      the task's `scope:` line names it; without either the worktree
                                      policy's default applies (checkout: the workspace as it is; task: a
                                      run-owned worktree that goes when it is left empty)
          --after <run>              the run this launch follows on its worktree key (Z34): after a run that
                                      did not end success the next launch on the key refuses until it names
                                      that run; the named run is recorded in this one. Naming the run the
                                      owner track's dispatch lease holds also takes that lease over (#20:
                                      the escape from the busy refusal)
          --claude-settings <file>   passed to claude as --settings (e.g. an apiKeyHelper for --bare)
          --timeout-minutes <n>      kill the worker after n minutes (default 60)
          --report-max-chars <n>     truncate the printed report (default 6000)
          --no-project-notes         do not give the worker <runs-root>/project.md
          --replace-system-prompt    replace Claude Code's system prompt instead of appending
          --mode <auto|bare|lean>    claude runtime. bare = claude --bare (API key; skips hooks, so no wrap-up);
                                     lean = the same minimal profile from flags (subscription login, key, or another
                                     provider). auto (default) = lean
          --no-bare                  alias for --mode lean
          --keep-claude-md           do not exclude CLAUDE.md / AGENTS.md / .claude/rules (opencode: keep project config)
          --keep-memory              lean mode: keep auto memory (off by default)
          --cache-ttl <5m|1h|default> prompt-cache lifetime for the worker (default 5m; profile key "cacheTtl")
          --keep-hooks               lean mode: load the user's settings, hooks and plugins (off by default; profile
                                     key "keepHooks": true). Managed (organisation) hooks always run.
          --no-user-env              lean mode: do not carry the user settings' env block into the worker
          --no-gate                  do not run the profile's gate (profile key "gate")
          --gate-max-rounds <n>      overrides gate.maxRounds for this run (profile key "gate.maxRounds")
          --owner <key>              the owner `status` lists this run under (default: LEAN_WORKER_OWNER, the
                                     enclosing lean-worker run, else the calling session); pass
                                     "$(lean-worker status --whoami --key)" from a launch that does not inherit
                                     the session's environment
          --owner-track <track>      the owner track of the run, <repo> or <repo>/<name> (default:
                                     LEAN_WORKER_TRACK, else the repository's name when the launch has a
                                     calling session); `status --owner track:<track>` lists the run; required
                                     for an opencode v2 run. One launch at a time per track (#20): the launch
                                      holds the track's dispatch lease (<state>/tracks/<track@>.lease.json)
                                      until its whole gate chain ends, and a second launch on the track refuses
                                      (exit 2) while another is in flight (a live launcher whose run has no end
                                      recorded) — the refusal names the run; re-launch with --after <run> to
                                      follow it or --continue-from <run> to continue it, or remove the lease
                                      file once nothing of the track runs. A provably dead holder's lease is
                                      taken over; runs of other tracks are never affected

        Other commands:
          pr-check [--base <ref>]    the pre-CI check (Z73): the repository's full verify tier, then each required
                                     review class (the operator's minimum ones plus the classes the change's delta
                                     matches, Z70) must have a finished review with no open MAJOR (Z71); a miss
                                     refuses exit 2 (`review: missing` / `review: major-open`). The skill text
                                     forbids a pull request without a green check
          repo add [--name <n>] [<path>]
                                     register the repository (its git common directory) in the operator's repositories.json
                                     of the config directory
          repo trust [<path>]        print each code-class value of the repository's .lean-worker/config.json (an explicit
                                     step's command, an explicit command pattern) and the forge write target it names, and
                                     pin the SHA-256 of the canonical JSON of the code-class values in the registry entry
          config check [<path>]      per key of the repository's config.json (and the operator's tiers): the effective value,
                                     its tier (cli|override|repository|machine|built-in), the trust class it was honoured under
                                     or why it was refused, and the digest; exit 0, or 2 when anything is refused
          hook --run-dir <dir>       the worker's pre-tool hook (installed by the launcher)
          hook session-start [--track <repo>[/<name>]]
                                     the Claude Code SessionStart hook of an orchestrator session: records it as its
                                     track's orchestrator (<state>/orchestrators/<track@>.json, a `status` row), or
                                     tells it the track is taken; always exits 0 (install.sh --add-session-hook)
          quota [--provider <name>] [--json] [--max-age <seconds>]
                                     subscription quota of every provider with a quota adapter (e.g. zai-coding-plan)
          cost --claude <session-id|file.jsonl> [--provider <name>] | --opencode <session-id>
                                     price a manual session with prices.json
          stats [--since <yyyy-mm-dd>] [--json]
                                     runs per profile and model: success rate (worker status or gate clean), wrap-ups, escalations,
                                     cost per success, quota used; --json for other tools (schema_version as in runs.jsonl)
          profiles [--runs-root <dir>] [--json]
                                     the profiles <runs-root>/profiles.json maps: name, runtime, model (a chain as "a -> b"),
                                     the default marked, so a delegator reads the local mapping instead of trusting memory
          prices                     the merged price book: sources and each entry's date
          context-line [--model <provider/model>] [--json]
                                     the context line: the shipped context-line.json with the user's
                                     ($LEAN_WORKER_CONFIG_DIR, else $XDG_CONFIG_HOME/lean-worker, else ~/.config/lean-worker)
                                     laid over it per model; --model resolves one model's line and window; an invalid
                                     file exits 2 ({"error": ...} on stdout with --json, the message on stderr without)
          context-line fill --transcript <path> [--model <provider/model>] [--json]
                                     a Claude Code session's fill from its transcript (.jsonl): the last main-chain
                                     call after the last compaction (input + cache creation + cache read + output) over
                                     the window of the model's context-line.json entry, against its line; the model is
                                     --model (an alias resolves), else anthropic/<the transcript's last model>; no call
                                     since the compaction gives null tokens; an invalid file, a missing transcript or
                                     no window exits 2, as context-line does
          status [--owner <key> | --all | --here [--runs-root <dir>] | --run <dir>] [--since <dur>] [--json]
          status --whoami [--key]
                                     live state of the calling session's runs (default; through the per-user index
                                     $XDG_STATE_HOME/lean-worker/runs), of one owner's, of every indexed run, of this
                                     repository's runs (<git root>/.lean-worker) or of one run, from each run's
                                     status.json: phase, calls, cost, last tool, and whether the launcher is alive
                                     (orphaned / lost when it died); --since (default 24h for --here and --all, none
                                     for an owner) limits ended and legacy rows; --whoami prints the caller's owner
                                     keys (--key: the one to pass to a launch's --owner); reaps index entries of runs
                                     ended over 7 days ago; LEAN_WORKER_STATUS=off stops the launcher writing
                                     status.json and its index entry
          run [--track <t>] [--owner-track <o>] [--run <id>] [--deadline <dur>] [--note <text>] -- <command> [args…]
                                     background work's only door (docs/spec/lw-runs-waits.md, U1-U6): stamps and
                                     launches one transient systemd user service (systemd-run --user, --collect) and
                                     returns at once; its end wakes the owner track (ExecStopPost of sessionctl's
                                     edge hook) and is registered with lw wait; writes nothing but the launch stamp
                                     <state>/sessionctl/launches/<unit>.json; an argument containing $ is refused
          wait [--for <unit>] [--deadline <dur>] [--note <text>] [--owner-track <o>]
                                     register a wait and be woken (A1-A4): one wait record in
                                     <state>/sessionctl/waits/ and one line on stdout — end your turn; the wake
                                     arrives later as a delivered message (unit waits wake at the unit's end, timed
                                     waits at the deadline); never blocks, polls or sleeps
          sweep-worktrees [--repo <path>]... [--root <dir>] [--older-than-days <n>] [--apply] [--protect <glob>]...
                                     sweep the linked worktrees of the repositories (--repo, or every repository
                                     under --root; default the parent of this repository): one line per worktree,
                                     REMOVE|KEEP <reason> <path> (merged, landed, dirty, unmerged, locked, protected,
                                     nested, in-use, young, missing); a clean worktree whose branch landed in
                                     origin/<default branch>, that no process works in and that is older than
                                     --older-than-days (default 3) goes; --apply removes it (a dry run otherwise);
                                     locked or protected worktrees (*-pinned, pinned, --protect) stay
          sweep-runs [--older-than-days <n>] [--apply]
                                     remove the opencode 2 run records (<state>/runs/<track@>/<run>/) that ended more
                                     than --older-than-days (default 30) ago, after appending one line per run to
                                     <state>/verdicts.jsonl; live runs and links are never swept; a dry run without
                                     --apply; v1 and Claude records are not touched
          opencode2 install <version>
                                     install an accepted opencode 2 version (opencode-versions.json) into the v2 home
                                     of runtime.json: package integrity checked before unpacking, lib/<version>/, the
                                     bin/opencode link, pinned plugin folders, global config ("update": "disable"),
                                     service.json and the password file (mode 600), .gitconfig (your git user.name and
                                     user.email only); never starts the server
          opencode2 unit [--output <file>]
                                     the systemd user unit of the opencode 2 server (serve --service) from
                                     runtime.json, printed or written to <file> (mode 644); never runs systemctl
          opencode2 unit --sweep-timer
                                     prints lean-worker-sweep-runs.timer (daily, Persistent=true) and its .service
                                     (sweep-runs --apply); never writes or enables them
          opencode2 orchestrator [--track <track>] [--handoff <path>]
                                     create an orchestrator session on the opencode 2 server (track: the repository's
                                     name; handoff: <git root>/.lean-worker/handoff.md) and print its id and the TUI
                                     command; exit 2 while the track has a live orchestrator session
        """;

    public string? TaskFile;
    public string? Profile;

    /// <summary>
    /// <c>--role</c> (Z50): the role the whole launch runs as in a repository that configures roles — its tools,
    /// command patterns, permission mode, budget ceiling and its chain (no chain is built in, Z51). Null is
    /// <c>code</c>. The role goes into the run record's <c>role</c>, never into the session's metadata.
    /// </summary>
    public string? Role;

    /// <summary>
    /// <c>--review-of &lt;run&gt;</c> (Z56): the run this launch reviews — its run dir as a path, or its run id
    /// (no '/', through the run index). The refusal rule of this slice: with <c>review.crossFamily</c> set, a
    /// reviewer of the reviewed run's (the coder's) family refuses (exit 2). The review rounds themselves are
    /// slice 5's (Z70-Z74).
    /// </summary>
    public string? ReviewOf;

    /// <summary>
    /// The run dir <see cref="ResolveReviewOfAsync"/> accepted for <see cref="ReviewOf"/> (pinned like
    /// <see cref="ContinueFromRun"/> when it was given as a run id); null for a run dir given as a path.
    /// </summary>
    internal Continuation.ValidatedRun? ReviewOfRun;

    private bool _reviewOfResolved;

    /// <summary>
    /// Z56: resolves <see cref="ReviewOf"/> once (a run id through the run index, like
    /// <see cref="ResolveContinueFromRunAsync"/>; a path as given, retried against the git root when relative and
    /// missing).
    /// </summary>
    internal async Task ResolveReviewOfAsync()
    {
        if (ReviewOf is null || _reviewOfResolved)
        {
            return;
        }

        bool byId = Continuation.RunIdForm(ReviewOf) is not null;
        Continuation.ValidatedRun resolved = await Continuation.ResolveGivenAsync(ReviewOf, RunsRoot, Directory.GetCurrentDirectory(), name => Environment.GetEnvironmentVariable(name)).ConfigureAwait(false);
        ReviewOf = resolved.Path;
        ReviewOfRun = byId ? resolved : null;
        _reviewOfResolved = true;
    }

    /// <summary>
    /// Z2: the repository's <c>.lean-worker/config.json</c>, read once by round 1 of a chain (<see cref="RepoConfigRead"/>) from
    /// the placed workspace root; a later gate round reuses the frozen read. Null: the repository has none.
    /// </summary>
    internal RepoConfig? RepoConfig;

    /// <summary>
    /// Whether round 1 has read <see cref="RepoConfig"/> (null after a read is a repository without the file).
    /// </summary>
    internal bool RepoConfigRead;

    public string? SystemFile;
    public string? Name;
    public string? Model;
    public string? Effort;
    public string? Variant;
    public string? McpConfig;
    public string? PermissionMode;
    public string? RunsRoot;
    public string? ClaudeSettings;
    public string? CacheTtl;
    public string? ContinueFrom;
    public string? Runtime;
    public string? PricesFile;
    public List<string>? Tools;
    public List<string> AllowedTools = [];
    public List<string> WriteScope = [];
    public decimal? MaxBudgetUsd;
    /// <summary>
    /// A <c>--wrap-up-at</c> given (W1 removed it): only whether it was named matters (G11: a v2 run refuses it, any
    /// other run ignores it with a warning); the value plays no part.
    /// </summary>
    public decimal? WrapUpAt;

    /// <summary>
    /// W4: the run id this run continues (round 1 of a <c>--continue-from</c> run; null otherwise), set by
    /// <see cref="ResolveContinuation"/>.
    /// </summary>
    internal string? ContinuesFrom;

    /// <summary>
    /// #245: the run dir <see cref="ResolveContinueFromRunAsync"/> accepted from the run index, pinned to the folder that
    /// was validated (its device, inode and birth time, #374 n2; Linux; off Linux its <c>Folder</c> is null and the reads
    /// go by its validated real path); null for a
    /// run dir given as a path. Every read of the continued run's report checks it
    /// (<see cref="Continuation.MissingReport(string, Continuation.ValidatedRun?)"/>). Kept for every gate round of the
    /// chain (#373 fix round 1): resolved once, in round 1.
    /// </summary>
    internal Continuation.ValidatedRun? ContinueFromRun;

    /// <summary>
    /// #373 fix round 1: whether <see cref="ResolveContinueFromRunAsync"/> has resolved <see cref="ContinueFrom"/> (round
    /// 1 of a chain): a later round keeps <see cref="ContinueFromRun"/> instead of resolving the resolved path again
    /// (which would drop the pin).
    /// </summary>
    private bool _continueFromResolved;

    /// <summary>
    /// #373 fix round 1: where round 1 placed the continued run (<see cref="ContinueRoot.PlaceAsync"/>); a later gate
    /// round keeps its root and checks the run dir again (<see cref="ContinueRoot.Check"/>).
    /// </summary>
    private ContinueRoot.Placed? _continuePlaced;

    /// <summary>
    /// #376: where round 1 placed the task (<see cref="Workspace.PlaceTaskAsync"/>); a later gate round keeps its root and
    /// checks the task's folder again (<see cref="Workspace.CheckTask"/>).
    /// </summary>
    private Workspace.TaskPlace? _taskPlaced;

    /// <summary>
    /// W4: the run's generation: the continued run's + 1, else 1 (<see cref="ResolveContinuation"/>).
    /// </summary>
    internal int Generation = Continuation.FirstGeneration;

    /// <summary>
    /// W4, #372: a <see cref="ContinueFrom"/> spelled as a run id (no <c>/</c>; <see cref="Continuation.RunIdForm"/>) is
    /// the run dir the run index names for it (either record layout, T6), accepted only in a runs root known from
    /// <paramref name="cwd"/> (<see cref="Continuation.KnownRunsRootsAsync"/>) or a track folder of the state directory,
    /// and refused (exit 2) when the index resolves none: a folder of that name is never taken for it. Any other value is
    /// a path, retried against <paramref name="cwd"/>'s git root when relative and missing
    /// (<see cref="Continuation.ResolveGivenAsync"/>). Resolved once: a later gate round of the chain (the same options)
    /// keeps round 1's run dir and <see cref="ContinueFromRun"/> (#373 fix round 1).
    /// </summary>
    internal async Task ResolveContinueFromRunAsync(string cwd)
    {
        if (_continueFromResolved)
        {
            return;
        }

        ContinueFromRun = null;
        if (ContinueFrom is null)
        {
            return;
        }

        bool byId = Continuation.RunIdForm(ContinueFrom) is not null;
        Continuation.ValidatedRun resolved = await Continuation.ResolveGivenAsync(ContinueFrom, RunsRoot, cwd, name => Environment.GetEnvironmentVariable(name)).ConfigureAwait(false);
        ContinueFrom = resolved.Path;
        ContinueFromRun = byId ? resolved : null;
        _continueFromResolved = true;
    }

    /// <summary>
    /// #373: the workspace root of the continued run, never git's root of a run dir in a known runs root or the state
    /// directory (<see cref="ContinueRoot.PlaceAsync"/>: the workspace that owns the runs root, a git marker below it
    /// refused, #243's verdict, the pin of <see cref="ContinueFromRun"/> checked again; on every platform but the pin).
    /// Round 1 places the run; a later gate round keeps that root and runs the checks again
    /// (<see cref="ContinueRoot.Check"/>). A refusal is a <see cref="LaunchException"/> (exit 2).
    /// </summary>
    internal async Task<string> ContinueFromWorkspaceAsync(string cwd)
    {
        string runDir = ContinueFrom ?? throw new InvalidOperationException("a continuation without --continue-from");
        if (_continuePlaced is { } kept)
        {
            return ContinueRoot.Check(runDir, ContinueFromRun, kept).Root;
        }

        _continuePlaced = await ContinueRoot.PlaceAsync(runDir, ContinueFromRun, RunsRoot, cwd, name => Environment.GetEnvironmentVariable(name)).ConfigureAwait(false);
        return _continuePlaced.Root;
    }

    /// <summary>
    /// #376: the workspace root of a <c>--task</c> launch, never git's nearest root of a task folder that lies in launcher
    /// state (<see cref="Workspace.PlaceTaskAsync"/>: the workspace owning the runs root, a git marker below it refused,
    /// #243's verdict). #120: without an explicitly named <c>--runs-root</c>, the launcher state the task sits in must
    /// be the workspace's own — the cwd's tree, or the <c>--workspace</c> override — and a task placed by another
    /// tree's launcher state refuses (exit 2, naming the task file and both roots), so a launch meant for one
    /// checkout never silently runs in the task file's tree. Round 1 places the task; a later gate round keeps that
    /// root and checks the task's folder again (<see cref="Workspace.CheckTask"/>). A refusal is a
    /// <see cref="LaunchException"/> (exit 2).
    /// </summary>
    internal async Task<string> TaskWorkspaceAsync(string cwd)
    {
        string taskPath = Path.GetFullPath(TaskFile ?? throw new InvalidOperationException("a task launch without --task"));
        string taskDir = Path.GetDirectoryName(taskPath)!;
        string taskName = Path.GetFileName(taskPath);
        if (_taskPlaced is { } kept)
        {
            return Workspace.CheckTask(taskDir, kept, taskName).Root;
        }

        // #120: the explicit override, resolved once with round 1's placing. Null: the workspace follows the cwd
        // (the git verdict PlaceTaskAsync resolves for it; its refusal behaviour is unchanged, #380 n1). The
        // refusal of another tree's launcher state holds while the runs root is the unnamed default: with
        // --runs-root named the operator has chosen the tree, and the placement stands.
        string? workspaceRoot = WorkspaceOverride is null ? null : WorkspaceRootOverride();
        bool refuseOutside = RunsRoot is null || WorkspaceOverride is not null;
        _taskPlaced = await Workspace.PlaceTaskAsync(taskDir, RunsRoot, cwd, taskName, workspaceRoot, refuseOutsideWorkspace: refuseOutside).ConfigureAwait(false);
        return _taskPlaced.Root;
    }

    /// <summary>
    /// The resolved <c>--workspace</c> value (#120): its full path, which must be a directory. A missing directory
    /// refuses the launch (exit 2) before anything runs.
    /// </summary>
    private string WorkspaceRootOverride()
    {
        string full = Path.GetFullPath(WorkspaceOverride ?? throw new InvalidOperationException("a workspace override without --workspace"));
        if (!Directory.Exists(full))
        {
            throw new LaunchException($"--workspace: no directory {ContextLine.Escape(full)}");
        }

        return full;
    }

    /// <summary>
    /// #374 n1: the <c>--continue-from</c> value of the printed <c>continue:</c> and <c>escalate:</c> lines for the run in
    /// <paramref name="runDir"/>: its run id when the run index resolves it to that run dir, else its absolute path
    /// (<see cref="Continuation.ContinueValueAsync"/>).
    /// </summary>
    internal async Task<string> ContinueValueAsync(string runDir)
    {
        string value = await Continuation.ContinueValueAsync(runDir, RunsRoot, Directory.GetCurrentDirectory(), name => Environment.GetEnvironmentVariable(name)).ConfigureAwait(false);
        return value;
    }

    /// <summary>
    /// W4: the text of the continued run's report.md, read under <see cref="Continuation.MissingReport(string, Continuation.ValidatedRun?)"/>'s
    /// rules (a report they refuse is a <see cref="LaunchException"/>, exit 2), a leading byte order mark dropped.
    /// </summary>
    internal string PreviousReportText() =>
        Continuation.ReportText(ContinueFrom ?? throw new InvalidOperationException("a continuation without --continue-from"), ContinueFromRun);

    /// <summary>
    /// #359: the text of the continued run's summary.json, read as its report.md is (<see cref="PreviousRunFileText"/>).
    /// </summary>
    internal string? PreviousSummaryText() => PreviousRunFileText(Continuation.SummaryFile);

    /// <summary>
    /// #359: the text of the continued run's task.md, read as its report.md is (<see cref="PreviousRunFileText"/>).
    /// </summary>
    internal string? PreviousTaskText() => PreviousRunFileText(Continuation.TaskFile);

    /// <summary>
    /// #359: the text of <paramref name="file"/> (summary.json, task.md) of the continued run, read as its report.md is
    /// (<see cref="Continuation.RunFileText"/>: through the pinned run dir, <see cref="ContinueFromRun"/>); null when it is
    /// not there; a read the rules refuse is a <see cref="LaunchException"/> (exit 2).
    /// </summary>
    private string? PreviousRunFileText(string file) =>
        Continuation.RunFileText(ContinueFrom ?? throw new InvalidOperationException("a continuation without --continue-from"), ContinueFromRun, file);

    /// <summary>
    /// W4: the continuation of the run in <see cref="ContinueFrom"/>, whose summary is <paramref name="previous"/>: a
    /// run without its report.md is refused (exit 2); <see cref="ContinuesFrom"/> (in <paramref name="firstRound"/>
    /// only: a later gate round continues nothing itself) and <see cref="Generation"/> are set.
    /// </summary>
    internal void ResolveContinuation(JsonObject previous, bool firstRound)
    {
        string run = ContinueFrom ?? throw new InvalidOperationException("a continuation without --continue-from");
        if (Continuation.MissingReport(run, ContinueFromRun) is { } missing)
        {
            throw new LaunchException(missing);
        }

        ContinuesFrom = firstRound ? Continuation.RunOf(run) : null;
        Generation = Continuation.Generation(previous);
    }

    /// <summary>
    /// W4: copies the continued run's report.md to <c>previous-report.md</c> in <paramref name="inbox"/> and returns
    /// the note that says so; null when this run continues nothing (<see cref="ContinuesFrom"/>).
    /// </summary>
    internal string? CopyPreviousReport(string inbox)
    {
        if (ContinuesFrom is null || ContinueFrom is null)
        {
            return null;
        }

        string copy = Path.GetFullPath(Continuation.CopyReport(ContinueFrom, inbox, ContinueFromRun));
        return string.Create(CultureInfo.InvariantCulture, $"continues {ContinuesFrom} (generation {Generation}); its report is in {copy}");
    }

    /// <summary>
    /// The start of the G11 warning a v1 or Claude run gives for a <c>wrapUpAt</c> it ignores.
    /// </summary>
    internal const string WrapUpAtWarningStart = "WARNING: wrapUpAt is removed (W1)";

    /// <summary>
    /// G11 (operator ruling, 2026-11-30): why a v2 run that names a <c>wrapUpAt</c> (in <paramref name="source"/>) is
    /// refused (exit 2).
    /// </summary>
    internal static string WrapUpAtRefusal(string source)
    {
        return $"wrapUpAt is removed (W1), and {source} names it: an opencode v2 run is refused with it. " +
               $"Remove it; the run wraps up when its context fill reaches the model's line ({ContextLine.FileName}).";
    }

    /// <summary>
    /// G11: the warning a v1 or Claude run gives for the <c>wrapUpAt</c> in <paramref name="source"/>, which it ignores.
    /// </summary>
    internal static string WrapUpAtWarning(string source) =>
        $"{WrapUpAtWarningStart}: {source} is ignored; the run wraps up when its context fill reaches the model's line ({ContextLine.FileName})";

    public int TimeoutMinutes = 60;
    public int ReportMaxChars = 6000;
    public bool NoProjectNotes;
    public bool ReplaceSystemPrompt;
    public bool KeepClaudeMd;
    public bool KeepMemory;
    public bool KeepHooks;
    public bool NoUserEnv;
    public bool NoGate;
    public int? GateMaxRounds;
    public bool Help;
    public string Mode = "auto";

    // The owner key the run records for `status` (--owner), already checked.
    public string? Owner;

    // The owner track of the run: --owner-track (already checked) until ResolveOwnerTrackAsync, the
    // track resolved for the launch after it (null: none).
    public string? OwnerTrack;

    private bool _ownerTrackResolved;

    // The worktree the run owns (--worktree): the branch and the ref it is branched from.
    public string? Worktree;
    public string? WorktreeBase;

    // The worktree key of the launch (--worktree-key, Z30): names the worktree and its branch, I1's character
    // rule (checked here, so a bad key refuses before anything starts). Null: the scope the task declares,
    // else the worktree policy's default.
    public string? WorktreeKey;

    // The run this launch follows on its worktree key (--after, Z34): a failed run on the key holds the
    // train until a launch names it; the named run is recorded in this run.
    public string? AfterRun;

    // The held claim of the launch's keyed worktree (Z31): taken by round 1 and held across the gate chain's
    // rounds — one run on the key at a time, the chain included — and released when the chain's last round
    // ends (or the launch fails). Null for a launch without a key. Carried on the options the way the read
    // config is (one launch, many rounds).
    internal FileStream? TrainClaim;

    // The per-track dispatch lease this launch holds (defect 2, #20-class): taken after the owner track resolves
    // (a trackless launch holds none), rewritten by each round with the round's run dir, released when the whole
    // chain ends. Null also when the platform cannot judge a holder's liveness (never Linux: there a lease that
    // cannot carry a checkable identity refuses the launch instead) or no state directory is known. Carried on the
    // options like the train claim: one launch, many rounds.
    internal TrackLeases.Held? TrackLease;

    // The workspace a --task launch runs in (--workspace, #120): the explicit override of the
    // launcher's working directory. Null: the workspace follows the cwd.
    public string? WorkspaceOverride;

    // --opencode: "v1" or "v2" (already checked); null: runtime.json's opencodeDefault, else v1 (spec 0.4).
    public string? Opencode;

    /// <summary>
    /// The accepted opencode 2 versions for this launch, given in-process by a unit test or the harness (plan G15);
    /// null: the list built into the launcher. No flag, environment variable or file sets it.
    /// </summary>
    internal OpencodeVersions? AcceptedVersions;

    /// <summary>
    /// The HTTP handler of the server probe, given in-process by a unit test; null: a direct socket handler. No flag,
    /// environment variable or file sets it.
    /// </summary>
    internal HttpMessageHandler? ServerHandler;

    /// <summary>
    /// Who must hold the server's listening socket, given in-process by the harness, whose server is not a systemd unit
    /// (its cgroup or pid); null: a process inside <c>opencode2.unit</c>. No flag, environment variable or file sets it.
    /// </summary>
    internal ListenerIdentity? ServerListener;

    /// <summary>
    /// The opencode 2 server a v2 run passed its checks against (<see cref="ResolveOpencodeAsync"/>); null for every
    /// other run. Every call the run makes to the server goes through it.
    /// </summary>
    internal V2Connection? Opencode2Server;

    /// <summary>
    /// --opencode v1|v2 (spec 0.4), checked here, so another value is a usage error before anything starts.
    /// </summary>
    private bool TrySetOpencode(string arg, Func<string> next)
    {
        if (arg is not "--opencode")
        {
            return false;
        }

        string value = next();
        Opencode = value is RuntimeConfig.V1 or RuntimeConfig.V2
            ? value
            : throw new LaunchException($"invalid --opencode '{ContextLine.Escape(value)}' (v1 | v2)");
        return true;
    }

    /// <summary>
    /// The opencode runtime version of a run whose runtime is <paramref name="runtimeName"/> (spec 0.4), resolved right
    /// after the price book and model chain, before the model is picked (a quota adapter can write its cache) and
    /// before the worktree: <c>--opencode</c>, else <c>opencodeDefault</c> of <c>runtime.json</c>, else v1. A claude
    /// run never reads <c>runtime.json</c> (a <c>--opencode</c> given to it is noted in <paramref name="notes"/> and
    /// ignored), and neither does an opencode run with <c>--opencode v1</c>. An opencode run without the flag reads it:
    /// a missing file is v1, a broken one refuses that run (exit 2, no silent fall-back to v1, which could override an
    /// intended v2 default; the message says to pass <c>--opencode v1</c> meanwhile). On v2 the server checks run
    /// (<see cref="Opencode2Runtime.ConnectAsync"/>: exit 2, 8 or 9) against this user's v1 folders
    /// (<see cref="V2Home.ThisUsersV1Folders"/>), then the owner track is resolved in <paramref name="root"/> (spec I5:
    /// none is exit 2, still before any side effect); the verified server is left in <see cref="Opencode2Server"/> for
    /// the worker session (I4) and the v2 run stops at the stub after it until the v2 client exists (P3-04). Nothing
    /// here writes anything.
    /// </summary>
    internal async Task ResolveOpencodeAsync(string runtimeName, List<string> notes, string root, string? v2Refusal = null)
    {
        ArgumentNullException.ThrowIfNull(notes);
        Opencode2Server = null;
        if (runtimeName is not "opencode")
        {
            if (Opencode is { } ignored)
            {
                notes.Add($"--opencode {ignored} ignored: the run's runtime is {runtimeName}");
            }

            return;
        }

        RuntimeConfig? config = Opencode is null ? LoadRuntimeConfig() : null;
        if ((Opencode ?? config!.OpencodeDefault) is not RuntimeConfig.V2)
        {
            return;
        }

        // What the launch asked for that a v2 run refuses (G11: a wrapUpAt), before the server is asked anything.
        if (v2Refusal is not null)
        {
            throw new LaunchException(v2Refusal);
        }

        config ??= LoadRuntimeConfig();
        OpencodeVersions accepted = AcceptedVersions ?? OpencodeVersions.Shipped();
        (V2Connection server, V2Home home) = await Opencode2Runtime.ConnectAsync(config, V2Home.ThisUsersV1Folders(),
            accepted, ServerHandler, ServerListener, CancellationToken.None).ConfigureAwait(false);
        await ResolveOwnerTrackAsync(root, required: true).ConfigureAwait(false);

        // P3-05 (spec P2, section 8a; plan section 9, D16): the guard pinned, no project plugin folder, no submodule (N2), the sandbox
        // runnable, the server's plugin list only the pinned folders with the guard active; each refusal is exit 2.
        OpencodeVersion entry = accepted.Entry(server.Version)
            ?? throw new LaunchException($"opencode-versions.json has no entry for the accepted version {ContextLine.Escape(server.Version)}");
        V2WorkerChecks.RequireGuardPin(entry);
        foreach (string directory in new[] { root, Environment.CurrentDirectory }.Where(d => d.Length > 0).Distinct(StringComparer.Ordinal))
        {
            V2WorkerChecks.RefuseProjectPlugins(directory);
            await V2WorkerChecks.RefuseSubmodulesAsync(directory).ConfigureAwait(false);
        }

        if ((SandboxProbe ?? V2WorkerChecks.SandboxProblem)() is { } problem)
        {
            throw new LaunchException($"the tool-shell sandbox cannot run, so no v2 worker starts (spec P2): {problem}");
        }

        await V2WorkerChecks.CheckPluginsAsync(server, home, entry, CancellationToken.None).ConfigureAwait(false);
        Opencode2Server = server;
        Opencode2Home = home;
        Opencode2Entry = entry;
        Opencode2PasswordFile = config.Opencode2!.PasswordFile;
        WakeRelay = config.WakeRelay;
    }

    /// <summary>
    /// <c>runtime.json</c>'s <c>wake.relay</c> of a v2 run (the msg-relay command its wake to a Claude owner runs, spec
    /// K3); null: msg-relay on PATH, searched by the launcher itself outside the run's own trees
    /// (<see cref="WakeRelayPath"/>), and for every other run.
    /// </summary>
    internal string? WakeRelay;

    /// <summary>
    /// In-process seams for tests and the harness only (plan section 4: the rig shortens the wake's waits through these,
    /// never through the environment): the wake's retry count and wait (null: <see cref="WakeSender.DefaultRetries"/>,
    /// <see cref="WakeSender.DefaultRetryWait"/>), its clock, its msg-relay runner (null: <see cref="LeanWorker.WakeRelay"/>)
    /// its log's path (null: <see cref="UndeliveredLog.ForHost"/>), and its msg-relay lookup without <c>wake.relay</c>
    /// (given the folders a hit may not lie in; null: <see cref="WakeRelayPath.Find"/> over this process's PATH). No
    /// flag, environment variable or file sets them.
    /// </summary>
    internal int? WakeRetries;

    internal TimeSpan? WakeRetryWait;
    internal TimeProvider? WakeClock;
    internal TimeProvider? StopClock;
    internal IWakeRelay? WakeRelayRunner;
    internal string? WakeLogPath;
    internal Func<IReadOnlyList<string>, string?>? WakeRelayLookup;

    /// <summary>
    /// The launch's wake stop handler while it is armed (<see cref="RoundWake"/>): from the record of the chain's end
    /// (or a failure) to the end of the wake. Launch state, like the owner track; nothing sets it from outside.
    /// </summary>
    internal RunWake.WakeStop? WakeStop;

    /// <summary>
    /// The accepted version entry of a v2 run's server (its pinned plugins, which the worker step checks the plugin
    /// list against again for the session's location, spec P2); null for every other run.
    /// </summary>
    internal OpencodeVersion? Opencode2Entry;

    /// <summary>
    /// The checked v2 home of a v2 run (its client's binary and environment, spec L1); null for every other run.
    /// </summary>
    internal V2Home? Opencode2Home;

    /// <summary>
    /// The server's password file of a v2 run (<c>runtime.json</c>'s <c>passwordFile</c>): the floor denies reading it
    /// and the sandbox hides it (spec P1, section 8a); null for every other run.
    /// </summary>
    internal string? Opencode2PasswordFile;

    /// <summary>
    /// Whether the run's record lives in the state directory (spec T6, plan G10): a v2 run's, once
    /// <see cref="ResolveOpencodeAsync"/> passed it; v1 and Claude runs keep the runs root.
    /// </summary>
    internal bool StateRecord => Opencode2Server is not null;

    /// <summary>
    /// <paramref name="spec"/> for a v2 run carries the verified v2 home its agent file is staged in; any other run's
    /// spec is returned as it is.
    /// </summary>
    internal RunSpec WithAgentStage(RunSpec spec) => StateRecord ? spec with { StageV2Home = Opencode2Home } : spec;

    /// <summary>
    /// The folder the run dir is claimed in (spec T6, plan G10): a v2 run's is <c>&lt;state&gt;/runs/&lt;track@&gt;</c>
    /// (<see cref="RunRecords.TrackRunsForHost"/>, with <see cref="OwnerTrack"/>, which a v2 launch always has, else
    /// <c>_</c>); every other run's is <c>&lt;runs-root&gt;/runs</c> under <paramref name="runsRoot"/>. A track that
    /// cannot name a folder, or no state directory, is a <see cref="LaunchException"/> (exit 2). Nothing is made here.
    /// </summary>
    internal string RecordsFolder(string runsRoot) => StateRecord ? RunRecords.TrackRunsForHost(OwnerTrack) : Path.Combine(runsRoot, "runs");

    /// <summary>
    /// Makes a v2 run's record folder <paramref name="folder"/> (<see cref="RunRecords.Ensure"/>: 0700, never through
    /// a link); nothing for every other run, whose runs folder the claim makes as before.
    /// </summary>
    internal void EnsureRecordsFolder(string folder)
    {
        if (!StateRecord)
        {
            return;
        }

        RunRecords.Ensure(folder);
    }

    /// <summary>
    /// In-process seam for tests only: replaces <see cref="V2WorkerChecks.SandboxProblem"/> (null: the sandbox runs; a
    /// text: why not). No flag, environment variable or file sets it.
    /// </summary>
    internal Func<string?>? SandboxProbe;

    /// <summary>
    /// <see cref="RuntimeConfig.FromEnvironment"/>; a broken file's refusal (exit 2) also says how to run meanwhile
    /// (review m6).
    /// </summary>
    private static RuntimeConfig LoadRuntimeConfig()
    {
        try
        {
            return RuntimeConfig.FromEnvironment();
        }
        catch (LaunchException ex) when (ex is not LaunchRefusedException)
        {
            throw new LaunchException(ex.Message + "; pass --opencode v1 to run on opencode 1 meanwhile");
        }
    }

    public static Options Parse(string[] args)
    {
        Options o = new();
        ArgReader.Read(args, (arg, next) => o.TrySetText(arg, next) || o.TrySetWorktree(arg, next) || o.TrySetOwner(arg, next)
                                            || o.TrySetOpencode(arg, next) || o.TrySetRoles(arg, next) || o.TrySetParsed(arg, next) || o.TrySetFlag(arg));

        return o;
    }

    /// <summary>
    /// --owner: the owner key the run records (section 4.4 of docs/research/live-status/README.md),
    /// checked here, so a key the index could not hold is a usage error before anything starts.
    /// </summary>
    /// <summary>
    /// Resolves <see cref="OwnerTrack"/> once for the launch (spec I5), in the repository
    /// <paramref name="root"/>; a gate chain's later rounds keep it, and its warnings are not repeated.
    /// <paramref name="required"/> (an opencode 2 launch): no track is a <see cref="LaunchException"/> (exit 2) with
    /// <see cref="OwnerKeys.NoTrackRefusal"/>, in every round; v1 goes on with the warning.
    /// </summary>
    internal async Task ResolveOwnerTrackAsync(string root, bool required = false)
    {
        string? track = _ownerTrackResolved
            ? OwnerTrack
            : await OwnerKeys.TrackAtLaunchAsync(OwnerTrack, Owner, root, name => Environment.GetEnvironmentVariable(name),
                async dir => await Git.RepositoryNameAsync(dir).ConfigureAwait(false), Console.Error, required).ConfigureAwait(false);
        _ownerTrackResolved = true;
        OwnerTrack = track ?? (required ? throw new LaunchException(OwnerKeys.NoTrackRefusal) : null);
    }

    /// <summary>
    /// Takes or renews the launch's per-track dispatch lease (defect 2, #20-class) for the round's run dir: the
    /// owner track must already be resolved. A launch whose track already has an in-flight run (a live launcher
    /// whose run has not ended) refuses here (exit 2) naming it; naming that run with --after, or continuing it
    /// with --continue-from, takes the lease over; a dead holder's lease is taken without a word. Each round of the
    /// gate chain renews the lease with its own run dir, so the in-flight check always reads the live round's
    /// status; the whole chain releases the lease once, at its end (<see cref="ReleaseTrackLeaseAsync"/>). Never
    /// called for a launch without an owner track.
    /// </summary>
    internal async Task HoldTrackLeaseAsync(string runDir)
    {
        if (OwnerTrack is null)
        {
            return;
        }

        TrackLease = await TrackLeases.HoldAsync(OwnerTrack, runDir, ContinuesFrom, AfterRun,
            name => Environment.GetEnvironmentVariable(name), ProcFs.Host, ProcFs.Host.BootId(), TimeProvider.System).ConfigureAwait(false);
    }

    /// <summary>
    /// Releases the launch's track lease at the chain's end (best effort, never throws): only a file that still
    /// holds this launcher's identity is removed; a stolen one is the thief's. A launch that holds none does nothing.
    /// </summary>
    internal async Task ReleaseTrackLeaseAsync()
    {
        if (TrackLease is not { } held)
        {
            return;
        }

        TrackLease = null;
        _ = await TrackLeases.ReleaseAsync(held, ProcFs.Host, ProcFs.Host.BootId(), TimeProvider.System).ConfigureAwait(false);
    }

    private bool TrySetOwner(string arg, Func<string> next)
    {
        if (arg is "--owner-track")
        {
            string track = next();
            if (!OwnerKeys.ValidTrack(track))
            {
                throw new LaunchException("--owner-track needs a track <repo> or <repo>/<name>, each part 1 to " +
                                          $"{OwnerKeys.TrackPartLength} characters of A-Z, a-z, 0-9 and ._-");
            }

            OwnerTrack = track;
            return true;
        }

        if (arg is not "--owner")
        {
            return false;
        }

        string key = next();
        if (!OwnerKeys.Valid(key))
        {
            throw new LaunchException($"--owner needs a key of 1 to {OwnerKeys.MaxLength} characters of A-Z, a-z, 0-9 and _.:@/- " +
                                      "(for example the output of `status --whoami --key`)");
        }

        Owner = key;
        return true;
    }

    private bool TrySetText(string arg, Func<string> next)
    {
        switch (arg)
        {
            case "--task": { TaskFile = next(); return true; }
            case "--continue-from": { ContinueFrom = next(); return true; }
            case "--profile": { Profile = next(); return true; }
            case "--system": { SystemFile = next(); return true; }
            case "--name": { Name = next(); return true; }
            case "--runtime": { Runtime = next(); return true; }
            case "--model": { Model = next(); return true; }
            case "--effort": { Effort = next(); return true; }
            case "--variant": { Variant = next(); return true; }
            case "--mcp-config": { McpConfig = next(); return true; }
            case "--prices": { PricesFile = next(); return true; }
            case "--permission-mode": { PermissionMode = next(); return true; }
            case "--runs-root": { RunsRoot = next(); return true; }
            case "--claude-settings": { ClaudeSettings = next(); return true; }
            case "--mode": { Mode = next(); return true; }
            case "--cache-ttl": { CacheTtl = next(); return true; }
        }

        return false;
    }

    /// <summary>
    /// The worktree options: the branch a run-owned worktree checks out and the ref it is branched from; the
    /// worktree key of a train (Z30, I1's character rule, refused here before anything starts); the run a
    /// launch follows on its key (--after, Z34); and the workspace override of a <c>--task</c> launch
    /// (<c>--workspace</c>, #120).
    /// </summary>
    private bool TrySetWorktree(string arg, Func<string> next)
    {
        switch (arg)
        {
            case "--worktree": { Worktree = next(); return true; }
            case "--worktree-base": { WorktreeBase = next(); return true; }
            case "--worktree-key":
                {
                    string key = next();
                    if (!OwnerKeys.ValidTrack(key))
                    {
                        throw new LaunchException("--worktree-key needs a key <repo> or <repo>/<name>, each part 1 to " +
                                                  $"{OwnerKeys.TrackPartLength} characters of A-Z, a-z, 0-9 and ._- (the key names the worktree and its branch, Z30)");
                    }

                    WorktreeKey = key;
                    return true;
                }

            case "--after": { AfterRun = next(); return true; }
            case "--workspace": { WorkspaceOverride = next(); return true; }
        }

        return false;
    }

    /// <summary>
    /// The role options (Z50, Z56): <c>--role</c> and <c>--review-of</c>, kept out of the text setter's switch.
    /// </summary>
    private bool TrySetRoles(string arg, Func<string> next)
    {
        switch (arg)
        {
            case "--role": { Role = next(); return true; }
            case "--review-of": { ReviewOf = next(); return true; }
        }

        return false;
    }

    private bool TrySetParsed(string arg, Func<string> next)
    {
        switch (arg)
        {
            case "--tools": { Tools = [.. next().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)]; return true; }
            case "--allow": { AllowedTools.Add(next()); return true; }
            case "--write-scope": { WriteScope.Add(next()); return true; }
            case "--max-budget-usd": { MaxBudgetUsd = decimal.Parse(next(), CultureInfo.InvariantCulture); return true; }
            case "--wrap-up-at": { WrapUpAt = decimal.Parse(next(), CultureInfo.InvariantCulture); return true; }
            case "--timeout-minutes": { TimeoutMinutes = int.Parse(next(), CultureInfo.InvariantCulture); return true; }
            case "--report-max-chars": { ReportMaxChars = int.Parse(next(), CultureInfo.InvariantCulture); return true; }
            case "--gate-max-rounds": { GateMaxRounds = int.Parse(next(), CultureInfo.InvariantCulture); return true; }
        }

        return false;
    }

    private bool TrySetFlag(string arg)
    {
        switch (arg)
        {
            case "--no-project-notes": { NoProjectNotes = true; return true; }
            case "--replace-system-prompt": { ReplaceSystemPrompt = true; return true; }
            case "--no-bare": { Mode = "lean"; return true; }
            case "--keep-claude-md": { KeepClaudeMd = true; return true; }
            case "--keep-memory": { KeepMemory = true; return true; }
            case "--keep-hooks": { KeepHooks = true; return true; }
            case "--no-user-env": { NoUserEnv = true; return true; }
            case "--no-hooks": { return true; } // hooks are off by default; accepted for compatibility
            case "--no-gate": { NoGate = true; return true; }
            case "-h" or "--help": { Help = true; return true; }
        }

        return false;
    }
}