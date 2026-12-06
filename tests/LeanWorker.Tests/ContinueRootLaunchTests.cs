using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// #373 fix round 1 through whole launches (<see cref="RunAsyncGolden.RunAsync"/> with the working directory set in the
/// options hook): a git marker planted in the run dir, in <c>runs/</c> or in <c>.lean-worker/</c> of a run continued from
/// its repository is exit 2 naming it, with no worker, no new run, no inbox, no worktree or branch, and the
/// <c>profiles.json</c> beside the plant (a FIFO; every launch bounded) never read; an empty <c>.git</c> folder there is
/// accepted and the worker runs in the repository's root; a worktree's run runs in that worktree; a v2 run in the
/// launcher's workspace, a marker under the state directory refused; a run under an absolute <c>--runs-root</c> outside
/// the cwd's repository runs in the cwd's repository; a run dir given as a path keeps git's root of its path, an unknown
/// verdict refused; in a gate chain, round 2 checks round 1's placing again: a <c>.git</c> planted in the previous run dir
/// or the previous run dir swapped by round 1's worker refuses round 2, and the plain chain's round 2 runs in the kept root.
/// </summary>
[Collection("launcher-process-state")]
[UnsupportedOSPlatform("windows")]
public sealed class ContinueRootLaunchTests : IDisposable
{
    private const string NotValidated = "is not the folder that was validated";

    private static readonly TimeSpan _nextSecond = TimeSpan.FromMilliseconds(1100);

    // A FIFO read that blocked would never return: every launch is bounded.
    private static readonly TimeSpan _noHang = TimeSpan.FromSeconds(90);

    private readonly TempDirs _dirs = new();

    public void Dispose() => _dirs.Dispose();

    private static string Q(string s) => ContinueFromRunFilesLaunchTests.Q(s);

    private static Func<string, string?> EnvOf(string state) =>
        name => name == StatusIndex.StateDirVariable ? state : null;

    private static async Task<(int Code, string Stdout)> BoundedAsync(Task<(int Code, string Stdout)> launch)
    {
        (int Code, string Stdout) result = await launch.WaitAsync(_noHang, TimeProvider.System, TestContext.Current.CancellationToken);
        return result;
    }

    private static Action<Options> ContinuingIn(string cwd, string value, Action<Options>? more = null)
    {
        return o =>
        {
            Directory.SetCurrentDirectory(cwd);
            o.TaskFile = null;
            o.ContinueFrom = value;
            more?.Invoke(o);
        };
    }

    private static async Task<string> FirstRunAsync(string root, string state)
    {
        (_, string first) = await RunAsyncGolden.RunAsync(root, RunAsyncGolden.ErrorStream, stateDir: state);
        string firstDir = RunAsyncGolden.RunDirFrom(first);
        await Task.Delay(_nextSecond, TimeProvider.System, TestContext.Current.CancellationToken);
        return firstDir;
    }

    private static async Task<string> RunsRootInAsync(string workspace)
    {
        string root = Path.Combine(workspace, ".lean-worker");
        _ = Directory.CreateDirectory(root);
        await File.WriteAllTextAsync(Path.Combine(root, "task.md"), "do nothing", TestContext.Current.CancellationToken);
        return root;
    }

    private static void CopyDirectory(string from, string to)
    {
        _ = Directory.CreateDirectory(to);
        foreach (string file in Directory.GetFiles(from))
        {
            File.Copy(file, Path.Combine(to, Path.GetFileName(file)));
        }

        foreach (string dir in Directory.GetDirectories(from))
        {
            CopyDirectory(dir, Path.Combine(to, Path.GetFileName(dir)));
        }
    }

    private static string[] RunDirs(string root) =>
        [.. Directory.GetDirectories(Path.Combine(root, "runs")).Where(d => Path.GetFileName(d) is not ".git").Order(StringComparer.Ordinal)];

    private static async Task<string> PwdAsync(string pwd) => (await File.ReadAllTextAsync(pwd, TestContext.Current.CancellationToken)).Trim();

    // ---- markers on the path of a run in the repository's runs root ----

    /// <summary>
    /// The first run in <c>&lt;repo&gt;/.lean-worker/runs/</c>; a marker planted in the run dir, in <c>runs/</c> or in
    /// <c>.lean-worker/</c>, a FIFO <c>profiles.json</c> beside it; continued by run id from the repository with a worktree
    /// asked for: exit 2 naming the marker, nothing of a new run, the FIFO still there.
    /// </summary>
    [Theory]
    [InlineData("the run dir", "a .git folder")]
    [InlineData("the run dir", "a .git file")]
    [InlineData("the run dir", "HEAD and commondir")]
    [InlineData("runs/", "a .git folder")]
    [InlineData("runs/", "a .git file")]
    [InlineData("runs/", "HEAD and commondir")]
    [InlineData(".lean-worker/", "a .git folder")]
    [InlineData(".lean-worker/", "a .git file")]
    [InlineData(".lean-worker/", "HEAD and commondir")]
    public async Task A_git_marker_planted_on_the_run_dirs_path_is_exit_2_naming_it_with_no_new_run_and_no_worktreeAsync(string place, string kind)
    {
        string repo = await ContinueFromTrustTests.NewRepoAsync(_dirs.Create("lw-crl-repo"));
        string root = await RunsRootInAsync(repo);
        string state = _dirs.Create("lw-crl-state");
        string firstDir = await FirstRunAsync(root, state);
        string folder = ContinueRootTests.PlaceOf(place, root, firstDir);
        string marker = ContinueRootTests.Plant(folder, kind)!;
        string profiles = Path.Combine(folder, "profiles.json");
        Assert.False(File.Exists(profiles));
        await Fifo.MakeAsync(profiles);
        string ran = Path.Combine(_dirs.Create("lw-crl-mark"), "worker-ran");

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () =>
            await BoundedAsync(RunAsyncGolden.RunAsync(root, RunAsyncGolden.Worker("touch '" + ran + "'"),
                ContinuingIn(repo, Path.GetFileName(firstDir), o => o.Worktree = "crl-branch"), stateDir: state)));

        Assert.Equal(ContinueRootTests.MarkerRefusal(firstDir, repo, repo, marker), ex.Message);
        Assert.False(File.Exists(ran), "the worker ran");
        Assert.Equal([firstDir], RunDirs(root));
        Assert.False(Directory.Exists(Path.Combine(root, "inbox")), "an inbox was made");
        _ = Assert.Single(await File.ReadAllLinesAsync(Path.Combine(root, "runs.jsonl"), TestContext.Current.CancellationToken));
        await ContinueFromTrustLaunchTests.AssertNoBranchAsync(repo, "crl-branch");
        Assert.Equal(EntryType.Other, NativeMethods.IdentityOf(profiles)!.Value.Type);
    }

    /// <summary>
    /// An empty <c>.git</c> folder in any of those places is no marker; from a subfolder of the repository nothing
    /// changes either: exit 0, the worker in the repository's root.
    /// </summary>
    [Theory]
    [InlineData("the run dir", false)]
    [InlineData("runs/", false)]
    [InlineData(".lean-worker/", false)]
    [InlineData(null, true)]
    public async Task An_empty_dot_git_folder_on_the_path_is_accepted_and_the_worker_runs_in_the_repositorys_rootAsync(string? place, bool fromSubfolder)
    {
        string repo = await ContinueFromTrustTests.NewRepoAsync(_dirs.Create("lw-crl-repo"));
        string root = await RunsRootInAsync(repo);
        string state = _dirs.Create("lw-crl-state");
        string firstDir = await FirstRunAsync(root, state);
        if (place is not null)
        {
            Assert.Null(ContinueRootTests.Plant(ContinueRootTests.PlaceOf(place, root, firstDir), "an empty .git folder"));
        }

        string cwd = fromSubfolder ? Directory.CreateDirectory(Path.Combine(repo, "sub")).FullName : repo;
        string pwd = Path.Combine(_dirs.Create("lw-crl-mark"), "pwd");

        (int code, string stdout) = await BoundedAsync(RunAsyncGolden.RunAsync(root, RunAsyncGolden.Worker("pwd -P > '" + pwd + "'"),
            ContinuingIn(cwd, Path.GetFileName(firstDir)), stateDir: state));

        Assert.Equal(0, code);
        Assert.Equal(repo, await PwdAsync(pwd));
        Assert.Equal(Path.GetFileName(firstDir), RunAsyncGolden.Summary(RunAsyncGolden.RunDirFrom(stdout))["continuesFrom"]!.GetValue<string>());
    }

    // ---- a worktree's run ----

    /// <summary>
    /// The first run under a linked worktree's <c>.lean-worker/runs/</c>, continued by run id from the main checkout with
    /// no runs root given: the worker runs in that worktree; a marker in the worktree's <c>.lean-worker/</c> is refused
    /// with the worktree as the floor.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_worktrees_run_runs_in_that_worktree_and_a_marker_below_it_is_refusedAsync(bool planted)
    {
        string repo = await ContinueFromTrustTests.NewRepoAsync(_dirs.Create("lw-crl-repo"));
        string wt = Path.Combine(_dirs.Create("lw-crl-wt"), "wt");
        Git.Result added = await Git.RunResultAsync(repo, "worktree", "add", "-b", "lw-crl-wt", wt) ?? throw new InvalidOperationException("git did not run");
        Assert.True(added.ExitCode is 0, added.Stderr);
        wt = ResolvedPath.Of(wt);
        string wtRoot = await RunsRootInAsync(wt);
        string state = _dirs.Create("lw-crl-state");
        string firstDir = await FirstRunAsync(wtRoot, state);
        string pwd = Path.Combine(_dirs.Create("lw-crl-mark"), "pwd");
        Action<Options> continuing = ContinuingIn(repo, Path.GetFileName(firstDir), o => o.RunsRoot = null);

        if (planted)
        {
            string marker = ContinueRootTests.Plant(wtRoot, "a .git file")!;
            LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () =>
                await BoundedAsync(RunAsyncGolden.RunAsync(wtRoot, RunAsyncGolden.Worker("pwd -P > '" + pwd + "'"), continuing, stateDir: state)));
            Assert.Equal(ContinueRootTests.MarkerRefusal(firstDir, wt, wt, marker), ex.Message);
            Assert.False(File.Exists(pwd), "the worker ran");
            Assert.Equal([firstDir], RunDirs(wtRoot));
            return;
        }

        (int code, _) = await BoundedAsync(RunAsyncGolden.RunAsync(wtRoot, RunAsyncGolden.Worker("pwd -P > '" + pwd + "'"), continuing, stateDir: state));

        Assert.Equal(0, code);
        Assert.Equal(wt, await PwdAsync(pwd));
    }

    // ---- a v2 run ----

    /// <summary>
    /// A copy of a finished run at <c>&lt;state&gt;/runs/repo@oc2/&lt;id&gt;</c>, the only run of that id in that state
    /// directory's index, continued by run id from a working directory outside git: it runs there; a <c>.git</c> folder
    /// in the track folder is refused (the floor the state directory); the empty <c>.git</c> folder of the v2 mask in the
    /// run dir is accepted.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData("a .git folder in the track folder")]
    [InlineData("a .git file in the run dir")]
    [InlineData("an empty .git folder in the run dir")]
    public async Task A_v2_run_runs_in_the_launchers_workspace_and_a_marker_under_the_state_directory_is_refusedAsync(string? plant)
    {
        string root = _dirs.NewRoot();
        string firstDir = await FirstRunAsync(root, _dirs.Create("lw-crl-state"));
        string state = ResolvedPath.Of(_dirs.Create("lw-crl-state2"));
        string track = Path.Combine(StatusIndex.Folder(EnvOf(state))!, "repo@oc2");
        string runDir = Path.Combine(track, Path.GetFileName(firstDir));
        CopyDirectory(firstDir, runDir);
        ContinueFromTrustTests.Point(state, runDir);
        string cwd = ResolvedPath.Of(_dirs.Create("lw-crl-cwd"));
        string pwd = Path.Combine(_dirs.Create("lw-crl-mark"), "pwd");
        string? marker = plant switch
        {
            "a .git folder in the track folder" => ContinueRootTests.Plant(track, "a .git folder"),
            "a .git file in the run dir" => ContinueRootTests.Plant(runDir, "a .git file"),
            "an empty .git folder in the run dir" => ContinueRootTests.Plant(runDir, "an empty .git folder"),
            _ => null,
        };

        async Task<(int Code, string Stdout)> LaunchAsync()
        {
            (int Code, string Stdout) result = await BoundedAsync(RunAsyncGolden.RunAsync(root, RunAsyncGolden.Worker("pwd -P > '" + pwd + "'"),
                ContinuingIn(cwd, Path.GetFileName(firstDir)), stateDir: state));
            return result;
        }

        if (marker is not null)
        {
            LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await LaunchAsync());
            Assert.Equal(ContinueRootTests.MarkerRefusal(runDir, cwd, state, marker), ex.Message);
            Assert.False(File.Exists(pwd), "the worker ran");
            Assert.Equal([firstDir], RunDirs(root));
            return;
        }

        (int code, string stdout) = await LaunchAsync();
        Assert.Equal(0, code);
        Assert.Equal(cwd, await PwdAsync(pwd));
        Assert.Equal(runDir, RunAsyncGolden.Summary(RunAsyncGolden.RunDirFrom(stdout))["continued_from"]!.GetValue<string>());
    }

    // ---- an absolute --runs-root outside the cwd's repository ----

    /// <summary>
    /// The first run under a runs root outside git, continued by run id from a repository: the worker runs in that
    /// repository (the launcher's workspace); a <c>.git</c> folder planted in the runs root is refused, the floor the
    /// runs root's parent.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_run_under_an_absolute_runs_root_outside_the_cwds_repository_runs_in_that_repositoryAsync(bool planted)
    {
        string root = _dirs.NewRoot();
        string state = _dirs.Create("lw-crl-state");
        string firstDir = await FirstRunAsync(root, state);
        string repo = await ContinueFromTrustTests.NewRepoAsync(_dirs.Create("lw-crl-repo"));
        string pwd = Path.Combine(_dirs.Create("lw-crl-mark"), "pwd");
        string? marker = planted ? ContinueRootTests.Plant(root, "a .git folder") : null;

        async Task<(int Code, string Stdout)> LaunchAsync()
        {
            (int Code, string Stdout) result = await BoundedAsync(RunAsyncGolden.RunAsync(root, RunAsyncGolden.Worker("pwd -P > '" + pwd + "'"),
                ContinuingIn(repo, Path.GetFileName(firstDir)), stateDir: state));
            return result;
        }

        if (marker is not null)
        {
            LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await LaunchAsync());
            Assert.Equal(ContinueRootTests.MarkerRefusal(firstDir, repo, ResolvedPath.Of(Path.GetDirectoryName(root)!), marker), ex.Message);
            Assert.False(File.Exists(pwd), "the worker ran");
            Assert.Equal([firstDir], RunDirs(root));
            return;
        }

        (int code, _) = await LaunchAsync();
        Assert.Equal(0, code);
        Assert.Equal(repo, await PwdAsync(pwd));
    }

    // ---- a run dir given as a path ----

    /// <summary>
    /// A copy of a finished run given as a path outside every runs root: in another repository the worker runs in that
    /// repository (git's root of the path, as before); under a <c>.git</c> file git cannot follow the verdict is unknown:
    /// exit 2, whole, no worker.
    /// </summary>
    [Theory]
    [InlineData("in another repository")]
    [InlineData("under a broken gitdir: file")]
    public async Task A_run_dir_given_as_a_path_keeps_gits_root_of_its_path_and_an_unknown_verdict_is_refusedAsync(string row)
    {
        string root = _dirs.NewRoot();
        string state = _dirs.Create("lw-crl-state");
        string firstDir = await FirstRunAsync(root, state);
        string holder;
        if (row is "in another repository")
        {
            holder = await ContinueFromTrustTests.NewRepoAsync(_dirs.Create("lw-crl-other"));
        }
        else
        {
            holder = ResolvedPath.Of(_dirs.Create("lw-crl-broken"));
            _ = ContinueRootTests.Plant(holder, "a .git file");
        }

        string copy = Path.Combine(holder, "sub", Path.GetFileName(firstDir));
        CopyDirectory(firstDir, copy);
        string cwd = ResolvedPath.Of(_dirs.Create("lw-crl-cwd"));
        string pwd = Path.Combine(_dirs.Create("lw-crl-mark"), "pwd");

        async Task<(int Code, string Stdout)> LaunchAsync()
        {
            (int Code, string Stdout) result = await BoundedAsync(RunAsyncGolden.RunAsync(root, RunAsyncGolden.Worker("pwd -P > '" + pwd + "'"),
                ContinuingIn(cwd, copy), stateDir: state));
            return result;
        }

        if (row is "under a broken gitdir: file")
        {
            LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await LaunchAsync());
            Assert.Equal(ContinueRootTests.UnknownVerdict("the run dir", copy), ex.Message);
            Assert.False(File.Exists(pwd), "the worker ran");
            Assert.Equal([firstDir], RunDirs(root));
            return;
        }

        (int code, _) = await LaunchAsync();
        Assert.Equal(0, code);
        Assert.Equal(holder, await PwdAsync(pwd));
    }

    // ---- gate round 2 ----

    /// <summary>
    /// A finished first run outside git and, after it, a gate profile in its runs root whose gate fails round 1 with one
    /// finding and is clean in round 2; the working directory to continue it from (outside git).
    /// </summary>
    private async Task<(string Root, string State, string FirstDir, string Cwd)> GatedAsync()
    {
        string root = _dirs.NewRoot();
        string state = _dirs.Create("lw-crl-state");
        string firstDir = await FirstRunAsync(root, state);
        string script = await GateLoopTests.WriteSequenceScriptAsync(_dirs.Create("lw-crl-gate"), (1, 1), (0, 0));
        RunAsyncGolden.WriteProfile(root, "test", GateLoopTests.GateProfile(script));
        return (root, state, firstDir, ResolvedPath.Of(_dirs.Create("lw-crl-cwd")));
    }

    /// <summary>
    /// The worker's shell: <paramref name="once"/> in round 1 only (a flag file in <paramref name="flagDir"/>), then
    /// <c>pwd -P</c> appended to <c>pwd</c> there, every round.
    /// </summary>
    private static string RoundOne(string flagDir, string once)
    {
        string flag = Q(Path.Combine(flagDir, "round1"));
        return "if [ ! -e " + flag + " ]; then : > " + flag + "; " + once + "; fi\n" +
               "pwd -P >> " + Q(Path.Combine(flagDir, "pwd"));
    }

    /// <summary>
    /// Round 1's worker plants a non-empty <c>.git</c> in the previous run dir, or swaps the previous run dir for a
    /// look-alike: round 2 (the same options, round 1's validated run and placing kept) checks again and is refused,
    /// exit 2, before its worker; round 1's run stays, no round-2 run dir.
    /// </summary>
    [Theory]
    [InlineData("a .git planted in the previous run dir")]
    [InlineData("the previous run dir swapped for a look-alike")]
    public async Task Gate_round_two_checks_the_previous_run_dir_again_and_is_refusedAsync(string row)
    {
        SkipUnlessLinux();
        (string root, string state, string firstDir, string cwd) = await GatedAsync();
        string flags = _dirs.Create("lw-crl-flags");
        string dotGit = Path.Combine(firstDir, ".git");
        string once = row.StartsWith("a .git", StringComparison.Ordinal)
            ? "mkdir -p " + Q(Path.Combine(dotGit, "objects")) + " && printf 'ref: refs/heads/main\\n' > " + Q(Path.Combine(dotGit, "HEAD"))
            : "mv " + Q(firstDir) + " " + Q(Path.Combine(flags, "away")) + " && cp -R " + Q(Path.Combine(flags, "away")) + " " + Q(firstDir);

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () =>
            await BoundedAsync(RunAsyncGolden.RunAsync(root, RunAsyncGolden.Worker(RoundOne(flags, once)),
                ContinuingIn(cwd, Path.GetFileName(firstDir)), stateDir: state)));

        Assert.True(File.Exists(Path.Combine(flags, "round1")), "round 1's worker did not run");
        Assert.Equal([cwd], await File.ReadAllLinesAsync(Path.Combine(flags, "pwd"), TestContext.Current.CancellationToken));
        if (row.StartsWith("a .git", StringComparison.Ordinal))
        {
            Assert.Equal(ContinueRootTests.MarkerRefusal(firstDir, cwd, ResolvedPath.Of(Path.GetDirectoryName(root)!), dotGit), ex.Message);
        }
        else
        {
            Assert.True(Directory.Exists(Path.Combine(flags, "away")), "the validated folder was not moved away");
            Assert.StartsWith(ContinueFromRunFilesLaunchTests.AfterGit + firstDir + " ", ex.Message, StringComparison.Ordinal);
            Assert.Contains(NotValidated, ex.Message, StringComparison.Ordinal);
            Assert.EndsWith(ContinueFromRunFilesLaunchTests.RootEnding, ex.Message, StringComparison.Ordinal);
        }

        string[] dirs = RunDirs(root);
        Assert.Equal(2, dirs.Length);
        Assert.Contains(firstDir, dirs, StringComparer.Ordinal);
        Assert.DoesNotContain(dirs, d => d.EndsWith("-gate2", StringComparison.Ordinal));
    }

    /// <summary>
    /// The plain chain: round 2 passes the checks again and runs in round 1's root (the working directory); both rounds'
    /// run dirs exist, the gate clean after 2 rounds.
    /// </summary>
    [Fact]
    public async Task Gate_round_two_of_a_plain_chain_runs_in_the_kept_rootAsync()
    {
        (string root, string state, string firstDir, string cwd) = await GatedAsync();
        string flags = _dirs.Create("lw-crl-flags");

        (int code, string stdout) = await BoundedAsync(RunAsyncGolden.RunAsync(root, RunAsyncGolden.Worker(RoundOne(flags, ":")),
            ContinuingIn(cwd, Path.GetFileName(firstDir)), stateDir: state));

        Assert.Equal(0, code);
        Assert.Contains("gate:     clean after 2 round(s)", stdout, StringComparison.Ordinal);
        Assert.Equal([cwd, cwd], await File.ReadAllLinesAsync(Path.Combine(flags, "pwd"), TestContext.Current.CancellationToken));
        Assert.Contains(RunDirs(root), d => d.EndsWith("-gate2", StringComparison.Ordinal));
        JsonObject first = RunAsyncGolden.Summary(Assert.Single(RunDirs(root), d => d != firstDir && !d.EndsWith("-gate2", StringComparison.Ordinal)));
        Assert.Equal(Path.GetFileName(firstDir), first["continuesFrom"]!.GetValue<string>());
    }

    private static void SkipUnlessLinux() => Assert.SkipUnless(OperatingSystem.IsLinux(), "the run dir is pinned on Linux only");
}
