using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// #376 through whole launches (<see cref="RunAsyncGolden.RunAsync"/>, the working directory set in the options hook; a
/// refusal is the <see cref="LaunchException"/> the launcher exits 2 on): a git marker of every kind in
/// <c>.lean-worker/</c>, in <c>.lean-worker/inbox/</c> or in the task's folder refuses the <c>--task</c> launch naming it,
/// with no worker, no run, no worktree or branch, and the <c>profiles.json</c> the plant would have made the launch read
/// (a FIFO; every launch bounded) never opened; an empty <c>.git</c> folder there is accepted; the normal uses still
/// launch in the root the rule gives; an unknown git verdict of the cwd or the task's folder refuses; a task folder that
/// does not exist is "task file not found" before any profile is read; gate round 2 checks round 1's placing again; and at
/// run end a marker that appeared in the launcher's state folders leaves the run unverified (the note, no
/// <c>continue:</c>/<c>escalate:</c>, its continuation refused), while one that was there before the run, or lies three
/// levels down, is not blamed on it.
/// </summary>
[Collection("launcher-process-state")]
[UnsupportedOSPlatform("windows")]
public sealed class TaskRootLaunchTests : IDisposable
{
    internal const string GitEntryAppearedBelow =
        "git: a git marker (.git, HEAD, commondir) appeared in the launcher's state folders (.lean-worker, the runs root) during the run, " +
        "or they could not be scanned; its git metadata is not verified and the next launch from there is refused until it is removed";

    /// <summary>
    /// One main-chain step of 90,000 input tokens of claude-haiku-4-5 (over the 40 % line), then a success result.
    /// </summary>
    private const string LineStream =
        "printf '%s\\n' '{\"type\":\"assistant\",\"message\":{\"id\":\"m1\",\"model\":\"claude-haiku-4-5\",\"usage\":{\"input_tokens\":90000,\"output_tokens\":1000}}}'\n" +
        RunAsyncGolden.SuccessStream;

    private const string Haiku = "anthropic/claude-haiku-4-5";
    private const string Next = "anthropic/claude-sonnet-9-9";

    // A FIFO read that blocked would never return: every launch is bounded.
    private static readonly TimeSpan _noHang = TimeSpan.FromSeconds(90);

    private readonly TempDirs _dirs = new();

    public void Dispose() => _dirs.Dispose();

    private static string Q(string s) => ContinueFromRunFilesLaunchTests.Q(s);

    private static async Task<(int Code, string Stdout)> BoundedAsync(Task<(int Code, string Stdout)> launch)
    {
        (int Code, string Stdout) result = await launch.WaitAsync(_noHang, TimeProvider.System, TestContext.Current.CancellationToken);
        return result;
    }

    /// <summary>
    /// The options hook of a <c>--task</c> launch of <paramref name="taskFile"/> from <paramref name="cwd"/> with
    /// <paramref name="runsRoot"/> (null: the default <c>.lean-worker</c>).
    /// </summary>
    private static Action<Options> Launching(string cwd, string taskFile, string? runsRoot, Action<Options>? more = null)
    {
        return o =>
        {
            Directory.SetCurrentDirectory(cwd);
            o.TaskFile = taskFile;
            o.RunsRoot = runsRoot;
            more?.Invoke(o);
        };
    }

    private static Action<Options> ContinuingIn(string cwd, string runDir)
    {
        return o =>
        {
            Directory.SetCurrentDirectory(cwd);
            o.TaskFile = null;
            o.ContinueFrom = runDir;
        };
    }

    private static async Task<(int Code, string Stdout)> LaunchAsync(string cwd, string taskDir, string? runsRoot, string shell, Action<Options>? more = null)
    {
        (int Code, string Stdout) result = await BoundedAsync(RunAsyncGolden.RunAsync(taskDir, RunAsyncGolden.Worker(shell), Launching(cwd, Path.Combine(taskDir, "task.md"), runsRoot, more)));
        return result;
    }

    private async Task<(string Repo, string TaskDir)> InRepoAsync()
    {
        string repo = await ContinueFromTrustTests.NewRepoAsync(_dirs.Create("lw-trl-repo"));
        return (repo, TaskRootTests.TaskIn(repo, ".lean-worker", "inbox", "job"));
    }

    private string Plain(string prefix) => ResolvedPath.Of(_dirs.Create(prefix));

    private string MarkFile(string name) => Path.Combine(_dirs.Create("lw-trl-mark"), name);

    private static async Task<string> PwdAsync(string pwd) => (await File.ReadAllTextAsync(pwd, TestContext.Current.CancellationToken)).Trim();

    private static string[] RunDirs(string runsRoot) =>
        Directory.Exists(Path.Combine(runsRoot, "runs")) ? [.. Directory.GetDirectories(Path.Combine(runsRoot, "runs")).Order(StringComparer.Ordinal)] : [];

    private static void AssertNoRun(string runsRoot)
    {
        Assert.Empty(RunDirs(runsRoot));
        Assert.False(File.Exists(Path.Combine(runsRoot, "runs.jsonl")), "a ledger row was written");
    }

    // ---- a marker on the task's path ----

    /// <summary>
    /// Every marker kind in <c>.lean-worker/</c>, <c>.lean-worker/inbox/</c> and the task's folder, with a FIFO
    /// <c>profiles.json</c> in the <c>.lean-worker</c> beside the plant (where the launch would read it, had git's nearest
    /// root become the plant's folder), launched from the repository with a worktree asked for: exit 2 naming the marker,
    /// no worker, no run, no branch or worktree, the FIFO never opened.
    /// </summary>
    [Theory]
    [InlineData(".lean-worker/", "a .git folder")]
    [InlineData(".lean-worker/", "a .git file")]
    [InlineData(".lean-worker/", "a dangling .git link")]
    [InlineData(".lean-worker/", "HEAD")]
    [InlineData(".lean-worker/", "commondir")]
    [InlineData("inbox/", "a .git folder")]
    [InlineData("inbox/", "a .git file")]
    [InlineData("inbox/", "a dangling .git link")]
    [InlineData("inbox/", "HEAD")]
    [InlineData("inbox/", "commondir")]
    [InlineData("the task's folder", "a .git folder")]
    [InlineData("the task's folder", "a .git file")]
    [InlineData("the task's folder", "a dangling .git link")]
    [InlineData("the task's folder", "HEAD")]
    [InlineData("the task's folder", "commondir")]
    [InlineData(".lean-worker/", "a repository (git init)")]
    [InlineData("inbox/", "a repository (git init)")]
    [InlineData("the task's folder", "a repository (git init)")]
    public async Task A_git_marker_on_the_tasks_path_is_exit_2_naming_it_with_no_worker_no_run_and_no_profile_readAsync(string place, string kind)
    {
        (string repo, string taskDir) = await InRepoAsync();
        string folder = TaskRootTests.PlaceOf(place, repo, taskDir);
        string marker = Path.Combine(folder, ".git");
        if (kind is "a repository (git init)")
        {
            // A repository git takes: before #376 the launch's root, its .lean-worker/profiles.json the one read.
            await TaskRootTests.GitAsync(folder, "init", "-b", "main");
            Assert.Equal(folder, await RepoToken.RootAsync(taskDir));
        }
        else
        {
            marker = ContinueRootTests.Plant(folder, kind)!;
        }
        string profiles = Path.Combine(Directory.CreateDirectory(Path.Combine(folder, ".lean-worker")).FullName, "profiles.json");
        await Fifo.MakeAsync(profiles);
        string ran = MarkFile("worker-ran");

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () =>
            await LaunchAsync(repo, taskDir, runsRoot: null, "touch " + Q(ran), o => o.Worktree = "trl-branch"));

        Assert.Equal(TaskRootTests.MarkerRefusal(taskDir, repo, repo, marker), ex.Message);
        Assert.False(File.Exists(ran), "the worker ran");
        AssertNoRun(Path.Combine(repo, ".lean-worker"));
        await ContinueFromTrustLaunchTests.AssertNoBranchAsync(repo, "trl-branch");
        Assert.Equal(EntryType.Other, NativeMethods.IdentityOf(profiles)!.Value.Type);
    }

    [Theory]
    [InlineData(".lean-worker/")]
    [InlineData("inbox/")]
    [InlineData("the task's folder")]
    public async Task An_empty_dot_git_folder_on_the_tasks_path_is_accepted_and_the_worker_runs_in_the_repositoryAsync(string place)
    {
        (string repo, string taskDir) = await InRepoAsync();
        Assert.Null(ContinueRootTests.Plant(TaskRootTests.PlaceOf(place, repo, taskDir), "an empty .git folder"));
        string pwd = MarkFile("pwd");

        (int code, string stdout) = await LaunchAsync(repo, taskDir, runsRoot: null, "pwd -P > " + Q(pwd));

        Assert.Equal(0, code);
        Assert.Equal(repo, await PwdAsync(pwd));
        // The runs root is the default, relative to the cwd (the repository): the run line names it so.
        Assert.Equal(Path.Combine(repo, RunAsyncGolden.RunDirFrom(stdout)), Assert.Single(RunDirs(Path.Combine(repo, ".lean-worker"))));
    }

    // ---- the normal uses ----

    /// <summary>
    /// The normal uses still launch, the worker in the root the table gives: the repository (from its root, from a
    /// subfolder with the task relative), another repository whose <c>.lean-worker</c> holds the task and a worktree
    /// whose <c>.lean-worker</c> holds it (both named on purpose with <c>--workspace</c>, #120; without it:
    /// <see cref="Another_trees_launcher_state_refuses_naming_the_task_file_and_both_rootsAsync"/>), a worktree made by
    /// <c>--worktree</c> from the repository, the cwd for a task in an
    /// absolute runs root outside every repository and for a task outside any repository, the inner repository of a nested
    /// checkout.
    /// </summary>
    [Theory]
    [InlineData("from the repository root")]
    [InlineData("from a subfolder, the task relative")]
    [InlineData("another repository's .lean-worker by path")]
    [InlineData("a worktree's .lean-worker")]
    [InlineData("--worktree")]
    [InlineData("an absolute --runs-root outside every repository")]
    [InlineData("a task outside any repository")]
    [InlineData("a nested checkout")]
    public async Task The_normal_uses_launch_in_the_root_the_rule_givesAsync(string use)
    {
        string pwd = MarkFile("pwd");
        (string repo, string taskDir) = await InRepoAsync();
        Use u = await UseOfAsync(use, repo, taskDir);

        (int code, _) = await BoundedAsync(RunAsyncGolden.RunAsync(taskDir, RunAsyncGolden.Worker("pwd -P > " + Q(pwd)), Launching(u.Cwd, u.TaskFile, u.RunsRoot, u.More)));

        Assert.Equal(0, code);
        if (use is "--worktree")
        {
            Assert.StartsWith(Path.Combine(Path.GetDirectoryName(repo)!, ".worktrees") + "/", await PwdAsync(pwd), StringComparison.Ordinal);
            return;
        }

        Assert.Equal(u.Expected, await PwdAsync(pwd));
    }

    /// <summary>
    /// One normal use: the cwd, the task file, the runs root, the root the worker must run in, more options.
    /// </summary>
    private sealed record Use(string Cwd, string TaskFile, string? RunsRoot, string Expected, Action<Options>? More = null);

    private async Task<Use> UseOfAsync(string use, string repo, string taskDir)
    {
        string inRepo = Path.Combine(taskDir, "task.md");
        if (use is "from a subfolder, the task relative")
        {
            return new Use(Directory.CreateDirectory(Path.Combine(repo, "sub")).FullName, Path.Combine(".lean-worker", "inbox", "job", "task.md"), RunsRoot: null, repo);
        }

        if (use is "another repository's .lean-worker by path")
        {
            string y = await ContinueFromTrustTests.NewRepoAsync(_dirs.Create("lw-trl-y"));
            return new Use(repo, Path.Combine(TaskRootTests.TaskIn(y, ".lean-worker", "inbox", "job"), "task.md"), RunsRoot: null, y, o => o.WorkspaceOverride = y);
        }

        if (use is "a worktree's .lean-worker")
        {
            string wt = Path.Combine(_dirs.Create("lw-trl-wt"), "wt");
            await TaskRootTests.GitAsync(repo, "worktree", "add", "-b", "lw-trl-wt", wt);
            wt = ResolvedPath.Of(wt);
            return new Use(repo, Path.Combine(TaskRootTests.TaskIn(wt, ".lean-worker", "inbox", "job"), "task.md"), RunsRoot: null, wt, o => o.WorkspaceOverride = wt);
        }

        if (use is "--worktree")
        {
            return new Use(repo, inRepo, RunsRoot: null, repo, o =>
            {
                o.Worktree = "trl-wt";
                o.WorktreeBase = "HEAD";
            });
        }

        if (use is "an absolute --runs-root outside every repository" or "a task outside any repository")
        {
            string cwd = Plain("lw-trl-cwd");
            string runsRoot = Plain("lw-trl-r");
            string folder = use is "a task outside any repository" ? TaskRootTests.TaskIn(Plain("lw-trl-plain"), "job") : TaskRootTests.TaskIn(runsRoot, "inbox", "job");
            return new Use(cwd, Path.Combine(folder, "task.md"), runsRoot, cwd);
        }

        if (use is "a nested checkout")
        {
            string inner = await ContinueFromTrustTests.NewRepoAsync(Directory.CreateDirectory(Path.Combine(repo, "nested")).FullName);
            return new Use(repo, Path.Combine(TaskRootTests.TaskIn(inner, "docs", "job"), "task.md"), RunsRoot: null, inner);
        }

        Assert.Equal("from the repository root", use);
        return new Use(repo, inRepo, RunsRoot: null, repo);
    }

    // ---- #120: the workspace follows the caller ----

    private static void AssertOutsideWorkspace(LaunchException ex, string taskDir, string placed, string workspace)
    {
        Assert.StartsWith(
            $"--task: the task file {Path.Combine(taskDir, "task.md")} lives in {placed}, outside the workspace {workspace} the launch would run in (#120",
            ex.Message, StringComparison.Ordinal);
        Assert.EndsWith($"launch from {placed}, or pass --workspace {placed} to run there on purpose", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("another repository's .lean-worker by path")]
    [InlineData("a worktree's .lean-worker")]
    public async Task Another_trees_launcher_state_refuses_naming_the_task_file_and_both_rootsAsync(string use)
    {
        (string repo, string taskDir) = await InRepoAsync();
        Use u = await UseOfAsync(use, repo, taskDir);
        string ran = MarkFile("worker-ran");

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () =>
            await BoundedAsync(RunAsyncGolden.RunAsync(taskDir, RunAsyncGolden.Worker("touch " + Q(ran)), Launching(u.Cwd, u.TaskFile, u.RunsRoot))));

        AssertOutsideWorkspace(ex, Path.GetDirectoryName(u.TaskFile)!, u.Expected, repo);
        Assert.False(File.Exists(ran), "the worker ran");
        AssertNoRun(Path.Combine(repo, ".lean-worker"));
        AssertNoRun(Path.Combine(u.Expected, ".lean-worker"));
    }

    [Fact]
    public async Task A_named_runs_root_keeps_the_placement_in_another_treeAsync()
    {
        (string repo, string taskDir) = await InRepoAsync();
        string y = await ContinueFromTrustTests.NewRepoAsync(_dirs.Create("lw-trl-y"));
        string other = TaskRootTests.TaskIn(y, ".lean-worker", "inbox", "job");
        string pwd = MarkFile("pwd");

        (int code, _) = await LaunchAsync(repo, other, Path.Combine(y, ".lean-worker"), "pwd -P > " + Q(pwd));

        Assert.Equal(0, code);
        Assert.Equal(y, await PwdAsync(pwd));
    }

    // With --workspace every placement must lie in it: another tree's state, and a task outside any launcher state.
    [Theory]
    [InlineData(".lean-worker")]
    [InlineData("docs")]
    public async Task A_workspace_override_refuses_a_placement_outside_itAsync(string folder)
    {
        (string repo, _) = await InRepoAsync();
        string y = await ContinueFromTrustTests.NewRepoAsync(_dirs.Create("lw-trl-y"));
        string other = TaskRootTests.TaskIn(y, folder, "inbox", "job");
        string ran = MarkFile("worker-ran");

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () =>
            await LaunchAsync(repo, other, runsRoot: null, "touch " + Q(ran), o => o.WorkspaceOverride = repo));

        AssertOutsideWorkspace(ex, other, y, repo);
        Assert.False(File.Exists(ran), "the worker ran");
    }

    [Fact]
    public async Task A_workspace_that_is_no_directory_refuses_the_launchAsync()
    {
        (string repo, string taskDir) = await InRepoAsync();
        string missing = Path.Combine(repo, "no-such-folder");

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () =>
            await LaunchAsync(repo, taskDir, runsRoot: null, "true", o => o.WorkspaceOverride = missing));

        Assert.Equal($"--workspace: no directory {missing}", ex.Message);
        AssertNoRun(Path.Combine(repo, ".lean-worker"));
    }

    [Fact]
    public async Task A_workspace_override_on_a_continued_run_is_refused_not_ignoredAsync()
    {
        (string repo, string taskDir) = await InRepoAsync();

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () =>
            await LaunchAsync(repo, taskDir, runsRoot: null, "true", o =>
            {
                o.TaskFile = null;
                o.ContinueFrom = taskDir;
                o.WorkspaceOverride = repo;
            }));

        Assert.Equal("--workspace names the workspace of a --task launch; a --continue-from launch is placed by its run directory", ex.Message);
    }

    [Fact]
    public void The_workspace_option_is_parsed() => Assert.Equal("/some/tree", Options.Parse(["--workspace", "/some/tree"]).WorkspaceOverride);

    // ---- an unknown verdict, a missing folder ----

    /// <summary>
    /// The cwd a folder git cannot read (a task in a healthy repository), or the task's folder under one (the cwd outside
    /// git): exit 2 with the whole message, no worker, no run.
    /// </summary>
    [Theory]
    [InlineData("the cwd")]
    [InlineData("the task's folder")]
    public async Task An_unknown_git_verdict_is_exit_2_with_no_workerAsync(string whose)
    {
        string broken = Plain("lw-trl-broken");
        await TaskRootTests.BreakAsync(broken, "a broken gitdir: file");
        string runsRoot = Plain("lw-trl-r");
        string cwd = broken;
        string taskDir = (await InRepoAsync()).TaskDir;
        string expected = TaskRootTests.UnknownVerdict(TaskRootTests.CwdWhat, broken);
        if (whose is "the task's folder")
        {
            cwd = Plain("lw-trl-cwd");
            taskDir = TaskRootTests.TaskIn(broken, "sub", "job");
            expected = TaskRootTests.UnknownVerdict(TaskRootTests.TaskWhat, taskDir);
        }

        string ran = MarkFile("worker-ran");

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await LaunchAsync(cwd, taskDir, runsRoot, "touch " + Q(ran)));

        Assert.Equal(expected, ex.Message);
        Assert.False(File.Exists(ran), "the worker ran");
        AssertNoRun(runsRoot);
    }

    /// <summary>
    /// A task whose folder does not exist, the runs root's <c>profiles.json</c> a FIFO: "task file not found", before any
    /// profile is read (the FIFO never opened), no run.
    /// </summary>
    [Fact]
    public async Task A_task_folder_that_does_not_exist_is_task_file_not_found_before_any_profile_is_readAsync()
    {
        string runsRoot = Plain("lw-trl-r");
        string profiles = Path.Combine(runsRoot, "profiles.json");
        await Fifo.MakeAsync(profiles);
        string missing = Path.Combine(runsRoot, "inbox", "gone");
        string ran = MarkFile("worker-ran");

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await LaunchAsync(Plain("lw-trl-cwd"), missing, runsRoot, "touch " + Q(ran)));

        Assert.Equal(TaskRootTests.NotFound(missing, missing), ex.Message);
        Assert.False(File.Exists(ran), "the worker ran");
        AssertNoRun(runsRoot);
        Assert.Equal(EntryType.Other, NativeMethods.IdentityOf(profiles)!.Value.Type);
    }

    // ---- gate round 2 ----

    /// <summary>
    /// A gate that fails round 1 with one finding and is clean in round 2; round 1's worker plants a non-empty
    /// <c>.git</c> in <c>.lean-worker/inbox/</c> on the task's path: round 2 (round 1's placing kept) checks again and is
    /// refused, exit 2, before its worker; round 1's run stays, no round-2 run dir.
    /// </summary>
    [Fact]
    public async Task Gate_round_two_is_refused_when_round_ones_worker_planted_a_marker_on_the_tasks_pathAsync()
    {
        (string repo, string taskDir) = await InRepoAsync();
        string root = Path.Combine(repo, ".lean-worker");
        string script = await GateLoopTests.WriteSequenceScriptAsync(_dirs.Create("lw-trl-gate"), (1, 1), (0, 0));
        RunAsyncGolden.WriteProfile(root, "test", GateLoopTests.GateProfile(script));
        string flags = _dirs.Create("lw-trl-flags");
        string dotGit = Path.Combine(root, "inbox", ".git");
        string flag = Q(Path.Combine(flags, "round1"));
        string shell = "if [ ! -e " + flag + " ]; then : > " + flag + "; mkdir -p " + Q(Path.Combine(dotGit, "objects")) + "; fi\n" +
                       "pwd -P >> " + Q(Path.Combine(flags, "pwd"));

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await LaunchAsync(repo, taskDir, root, shell));

        Assert.True(File.Exists(Path.Combine(flags, "round1")), "round 1's worker did not run");
        Assert.Equal([repo], await File.ReadAllLinesAsync(Path.Combine(flags, "pwd"), TestContext.Current.CancellationToken));
        Assert.Equal(TaskRootTests.MarkerRefusal(taskDir, repo, repo, dotGit), ex.Message);
        string first = Assert.Single(RunDirs(root));
        Assert.False(first.EndsWith("-gate2", StringComparison.Ordinal), first);
        Assert.Contains(GitEntryAppearedBelow, RunAsyncGolden.Notes_(RunAsyncGolden.Summary(first)), StringComparer.Ordinal);
    }

    // ---- the run-end check ----

    private static Action<Options> WrapUp(string cwd, string taskDir)
    {
        return o =>
        {
            Directory.SetCurrentDirectory(cwd);
            o.TaskFile = Path.Combine(taskDir, "task.md");
            o.Mode = "lean";
        };
    }

    private static string ContinueLine(string runDir) => "\ncontinue: --continue-from \"" + Path.GetFileName(runDir) + "\" (fresh worker";

    /// <summary>
    /// A wrap-up run (lean mode, one step over the 40 % line) of the task in <paramref name="taskDir"/> from
    /// <paramref name="cwd"/>, runs root <paramref name="root"/>, the worker running <paramref name="shell"/> first.
    /// </summary>
    private static async Task<(string Stdout, string RunDir, JsonObject Summary)> WrapUpAsync(string root, string cwd, string taskDir, string shell)
    {
        (_, string stdout) = await BoundedAsync(RunAsyncGolden.RunAsync(root, shell + "\n" + LineStream, WrapUp(cwd, taskDir)));
        string runDir = RunAsyncGolden.RunDirFrom(stdout);
        JsonObject s = RunAsyncGolden.Summary(runDir);
        Assert.True(s["wrapped_up"]!.GetValue<bool>(), s.ToJsonString());
        return (stdout, runDir, s);
    }

    /// <summary>
    /// The worker plants a marker in <c>.lean-worker/</c> (a <c>HEAD</c>), the inbox (a non-empty <c>.git</c> folder), the
    /// runs folder (a <c>.git</c> file) or its own run dir (a <c>commondir</c>), in a repository: the run records
    /// <c>git_metadata_verified: false</c> with the note and offers no <c>continue:</c> line; continuing it is refused before
    /// a worker: by the root rule (exit 2, naming the marker) where the marker lies on the run dir's path, else as an
    /// unverified run (exit 1).
    /// </summary>
    [Theory]
    [InlineData(".lean-worker/")]
    [InlineData("inbox/")]
    [InlineData("runs/")]
    [InlineData("the run dir")]
    public async Task A_marker_that_appears_in_launcher_state_during_the_run_leaves_it_unverified_and_its_continuation_refusedAsync(string place)
    {
        (string repo, string taskDir) = await InRepoAsync();
        string root = Path.Combine(repo, ".lean-worker");
        string shell = place switch
        {
            ".lean-worker/" => "printf 'ref: refs/heads/main\\n' > " + Q(Path.Combine(root, "HEAD")),
            "inbox/" => "mkdir -p " + Q(Path.Combine(root, "inbox", ".git", "objects")),
            "runs/" => "printf 'gitdir: /nonexistent-lw-trl/.git\\n' > " + Q(Path.Combine(root, "runs", ".git")),
            _ => "for d in " + Q(Path.Combine(root, "runs")) + "/*/; do printf '..\\n' > \"${d}commondir\"; done",
        };

        (string stdout, string runDir, JsonObject s) = await WrapUpAsync(root, repo, taskDir, shell);
        string marker = place switch
        {
            ".lean-worker/" => Path.Combine(root, "HEAD"),
            "inbox/" => Path.Combine(root, "inbox", ".git"),
            "runs/" => Path.Combine(root, "runs", ".git"),
            _ => Path.Combine(runDir, "commondir"),
        };

        Assert.True(Path.Exists(marker), "the worker did not plant " + marker);
        Assert.False(s["git_metadata_verified"]!.GetValue<bool>(), s.ToJsonString());
        Assert.Contains(GitEntryAppearedBelow, RunAsyncGolden.Notes_(s), StringComparer.Ordinal);
        Assert.DoesNotContain("continue:", stdout, StringComparison.Ordinal);

        string ran = MarkFile("worker-ran");
        async Task<(int Code, string Stdout)> AgainAsync() =>
            await BoundedAsync(RunAsyncGolden.RunAsync(root, RunAsyncGolden.Worker("touch " + Q(ran)), ContinuingIn(repo, runDir)));
        if (place is "inbox/")
        {
            (int code, string refused) = await AgainAsync();
            Assert.Equal(1, code);
            Assert.Contains("continue: refused: the run at " + runDir + " could not verify the repository's own git metadata (git metadata not verified).", refused, StringComparison.Ordinal);
        }
        else
        {
            LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await AgainAsync());
            Assert.Equal(ContinueRootTests.MarkerRefusal(runDir, repo, repo, marker), ex.Message);
        }

        Assert.False(File.Exists(ran), "the worker ran although the continuation was refused");
        Assert.Equal([runDir], RunDirs(root));
    }

    /// <summary>
    /// Outside git (the workspace a plain folder, an absolute runs root R): a <c>.git</c> the worker makes in
    /// <c>R/inbox/</c> leaves the run unverified (the field present, false), the note, no line; its continuation refused.
    /// </summary>
    [Fact]
    public async Task A_marker_that_appears_in_the_runs_root_outside_git_leaves_the_run_unverifiedAsync()
    {
        string workspace = Plain("lw-trl-ws");
        string root = _dirs.NewRoot();
        string taskDir = TaskRootTests.TaskIn(root, "inbox", "job");

        (string stdout, string runDir, JsonObject s) = await WrapUpAsync(root, workspace, taskDir, "mkdir -p " + Q(Path.Combine(root, "inbox", ".git", "objects")));

        Assert.False(s["git_metadata_verified"]!.GetValue<bool>(), s.ToJsonString());
        Assert.Contains(GitEntryAppearedBelow, RunAsyncGolden.Notes_(s), StringComparer.Ordinal);
        Assert.DoesNotContain("continue:", stdout, StringComparison.Ordinal);

        string ran = MarkFile("worker-ran");
        (int code, string refused) = await BoundedAsync(RunAsyncGolden.RunAsync(root, RunAsyncGolden.Worker("touch " + Q(ran)), ContinuingIn(workspace, runDir)));

        Assert.Equal(1, code);
        Assert.Contains("continue: refused:", refused, StringComparison.Ordinal);
        Assert.Contains("git metadata not verified", refused, StringComparison.Ordinal);
        Assert.False(File.Exists(ran), "the worker ran although the continuation was refused");
    }

    /// <summary>
    /// A failed run (a chain with a next model) whose worker plants a <c>.git</c> in the inbox: no <c>escalate:</c> line,
    /// no <c>escalate_to</c> in the summary or the ledger, unverified, the note.
    /// </summary>
    [Fact]
    public async Task A_failed_run_whose_worker_plants_a_marker_in_the_inbox_offers_no_escalate_lineAsync()
    {
        (string repo, string taskDir) = await InRepoAsync();
        string root = Path.Combine(repo, ".lean-worker");
        RunAsyncGolden.WriteProfile(root, "chain", new JsonObject { ["model"] = new JsonArray(Haiku, Next) });

        (_, string stdout) = await BoundedAsync(RunAsyncGolden.RunAsync(root,
            "mkdir -p " + Q(Path.Combine(root, "inbox", ".git", "objects")) + "\n" + RunAsyncGolden.ErrorStream,
            Launching(repo, Path.Combine(taskDir, "task.md"), root, o =>
            {
                o.Model = null;
                o.Profile = "chain";
            })));
        JsonObject s = RunAsyncGolden.Summary(RunAsyncGolden.RunDirFrom(stdout));

        Assert.False(s["git_metadata_verified"]!.GetValue<bool>(), s.ToJsonString());
        Assert.Contains(GitEntryAppearedBelow, RunAsyncGolden.Notes_(s), StringComparer.Ordinal);
        Assert.DoesNotContain("escalate:", stdout, StringComparison.Ordinal);
        Assert.DoesNotContain("continue:", stdout, StringComparison.Ordinal);
        Assert.Null(s["escalate_to"]);
        string[] ledger = await File.ReadAllLinesAsync(Path.Combine(root, "runs.jsonl"), TestContext.Current.CancellationToken);
        Assert.Null(JsonNode.Parse(ledger[^1])!["escalate_to"]);
    }

    /// <summary>
    /// A marker that was there before the run (another task's folder in the inbox, off this task's path, so the launch is
    /// not refused) is in the before-scan too: not blamed on the run, which is verified and offers the line.
    /// </summary>
    [Fact]
    public async Task A_marker_that_was_there_before_the_run_is_not_blamed_on_itAsync()
    {
        (string repo, string taskDir) = await InRepoAsync();
        string root = Path.Combine(repo, ".lean-worker");
        string before = ContinueRootTests.Plant(Directory.CreateDirectory(Path.Combine(root, "inbox", "other")).FullName, "a .git folder")!;
        Assert.Contains(before, GitPlaces.Below([root])!, StringComparer.Ordinal);

        (string stdout, string runDir, JsonObject s) = await WrapUpAsync(root, repo, taskDir, "true");

        Assert.True(s["git_metadata_verified"]!.GetValue<bool>(), s.ToJsonString());
        Assert.DoesNotContain(GitEntryAppearedBelow, RunAsyncGolden.Notes_(s), StringComparer.Ordinal);
        Assert.Contains(ContinueLine(runDir), stdout, StringComparison.Ordinal);
    }

    /// <summary>
    /// The stated limit: a marker the worker makes three levels below <c>.lean-worker/</c> (in a folder inside the task's
    /// folder) is not seen at run end (verified, the line offered); the next launch of a task under it is refused by the
    /// root rule.
    /// </summary>
    [Fact]
    public async Task A_marker_three_levels_down_is_not_seen_at_run_end_and_the_next_launch_through_it_is_refusedAsync()
    {
        (string repo, string taskDir) = await InRepoAsync();
        string root = Path.Combine(repo, ".lean-worker");
        string deeper = Path.Combine(taskDir, "deeper");

        (string stdout, string runDir, JsonObject s) = await WrapUpAsync(root, repo, taskDir, "mkdir -p " + Q(Path.Combine(deeper, ".git", "objects")));

        Assert.True(Directory.Exists(Path.Combine(deeper, ".git", "objects")), "the worker did not plant the marker");
        Assert.True(s["git_metadata_verified"]!.GetValue<bool>(), s.ToJsonString());
        Assert.DoesNotContain(GitEntryAppearedBelow, RunAsyncGolden.Notes_(s), StringComparer.Ordinal);
        Assert.Contains(ContinueLine(runDir), stdout, StringComparison.Ordinal);

        string next = TaskRootTests.TaskIn(deeper, "job");
        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await Workspace.PlaceTaskAsync(next, runsRoot: null, repo));
        Assert.Equal(TaskRootTests.MarkerRefusal(next, repo, repo, Path.Combine(deeper, ".git")), ex.Message);
    }
}
