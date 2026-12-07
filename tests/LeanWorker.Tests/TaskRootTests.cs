using System.Runtime.Versioning;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// #376, the root of a <c>--task</c> launch through its seams (<see cref="Workspace.PlaceTaskAsync"/>,
/// <see cref="Workspace.CheckTask"/>, <see cref="Options.TaskWorkspaceAsync"/>, <see cref="RootRule"/>): a task in a runs
/// root known from the cwd is placed in the workspace owning it (the launcher's own, a worktree for its own
/// <c>.lean-worker</c>), a task elsewhere under a <c>.lean-worker</c> or a known runs root outside its owner in git's root
/// of that anchor's parent, any other task in git's root of its folder; a git marker (a non-empty <c>.git</c> folder, a
/// <c>.git</c> file or dangling link, a <c>HEAD</c>, a <c>commondir</c>) in a folder from just below the floor down to and
/// including the task's folder refuses (exit 2), naming it; an empty <c>.git</c> folder is none; an unknown git verdict
/// (of the cwd, of the task's folder, of the folder holding its launcher state) refuses; a task folder that does not exist
/// is "task file not found"; a later gate round keeps round 1's root and checks again. And the run-end scan below the
/// workspace (<see cref="GitPlaces.Below"/>, <see cref="GitPlaces.AppearedBelow"/>, <see cref="GitPlaces.StateFolders"/>):
/// <see cref="GitPlaces.BelowDepth"/> levels, no link followed, <see cref="GitPlaces.BelowFolders"/> folders at most.
/// </summary>
[Collection("launcher-process-state")]
[UnsupportedOSPlatform("windows")]
public sealed class TaskRootTests : IDisposable
{
    private readonly TempDirs _dirs = new();

    public void Dispose() => _dirs.Dispose();

    // ---- the refusals, whole ----

    internal static string MarkerRefusal(string folder, string root, string floor, string marker)
    {
        return "--task: the task's folder " + folder + " (workspace root " + root + ") has a git marker on its path below " + floor + ": " + marker +
               " (#376: git would take that folder for a repository, and the launch would read the profiles and gates beside it); look at it, remove it, and launch again";
    }

    internal static string UnknownVerdict(string what, string path)
    {
        return "--task: git could not tell whether " + what + " " + path + " lies in a repository (#243: git failing is not outside git), " +
               "so the task's workspace root is unknown; look at its git markers and launch again";
    }

    internal static string NotFound(string taskDir, string real) => "task file not found: " + Path.Combine(taskDir, "task.md") + " (its folder " + real + " does not exist)";

    internal static string Moved(string folder, string now) =>
        "--task: the task's folder " + folder + " now resolves to " + now + " (#376: the workspace root was placed for the folder round 1 found); look at it and launch again";

    internal const string CwdWhat = "the launcher's working directory";
    internal const string TaskWhat = "the task's folder";
    internal const string StateWhat = "the folder holding the task's launcher state";

    // ---- fixtures ----

    /// <summary>
    /// The folder of <paramref name="place"/> for a task in <c>&lt;repo&gt;/.lean-worker/inbox/job/</c>.
    /// </summary>
    internal static string PlaceOf(string place, string repo, string taskDir)
    {
        return place switch
        {
            ".lean-worker/" => Path.Combine(repo, ".lean-worker"),
            "inbox/" => Path.Combine(repo, ".lean-worker", "inbox"),
            "the task's folder" => taskDir,
            _ => throw new ArgumentException("no such place: " + place, nameof(place)),
        };
    }

    /// <summary>
    /// A task (<c>task.md</c>) in <paramref name="parts"/>, made; returns its folder.
    /// </summary>
    internal static string TaskIn(params string[] parts)
    {
        string dir = Path.Combine(parts);
        _ = Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "task.md"), "do nothing");
        return dir;
    }

    internal static async Task GitAsync(string dir, params string[] args)
    {
        Git.Result result = await Git.RunResultAsync(dir, args) ?? throw new InvalidOperationException("git did not run");
        Assert.True(result.ExitCode is 0, $"git {string.Join(' ', args)} failed: {result.Stderr}");
    }

    /// <summary>
    /// A repository (one commit) at its real path, with a task in <c>.lean-worker/inbox/job/</c>.
    /// </summary>
    private async Task<(string Repo, string TaskDir)> InRepoAsync()
    {
        string repo = await ContinueFromTrustTests.NewRepoAsync(_dirs.Create("lw-tr-repo"));
        return (repo, TaskIn(repo, ".lean-worker", "inbox", "job"));
    }

    private string Plain(string prefix) => ResolvedPath.Of(_dirs.Create(prefix));

    /// <summary>
    /// <paramref name="dir"/> made a folder git cannot read: a <c>.git</c> file that leads nowhere, a repository whose
    /// config cannot be parsed, or a stray <c>HEAD</c> (a bare-style repository).
    /// </summary>
    internal static async Task BreakAsync(string dir, string how)
    {
        if (how is "a broken gitdir: file")
        {
            await File.WriteAllTextAsync(Path.Combine(dir, ".git"), "gitdir: /nonexistent-lw-tr/.git\n", TestContext.Current.CancellationToken);
        }
        else if (how is "a corrupt config")
        {
            await GitAsync(dir, "init", "-b", "main");
            await File.WriteAllTextAsync(Path.Combine(dir, ".git", "config"), "[core\n\tbare = \n[[[\n", TestContext.Current.CancellationToken);
        }
        else
        {
            await File.WriteAllTextAsync(Path.Combine(dir, "HEAD"), "ref: refs/heads/main\n", TestContext.Current.CancellationToken);
        }

        Git.Result? probe = await Git.RunUntranslatedResultAsync(dir, "rev-parse", "--show-toplevel");
        Assert.NotNull(probe);
        Assert.NotEqual(0, probe.ExitCode);
    }

    // ---- markers in launcher state on the task's path ----

    /// <summary>
    /// Every marker kind in <c>.lean-worker/</c>, in <c>.lean-worker/inbox/</c> and in the task's folder: refused, naming
    /// it, the root and the floor the repository (the cwd; no runs root given, and the absolute one).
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
    public async Task A_git_marker_in_launcher_state_on_the_tasks_path_is_refused_naming_itAsync(string place, string kind)
    {
        (string repo, string taskDir) = await InRepoAsync();
        string marker = ContinueRootTests.Plant(PlaceOf(place, repo, taskDir), kind)!;

        LaunchException byDefault = await Assert.ThrowsAsync<LaunchException>(async () => await Workspace.PlaceTaskAsync(taskDir, runsRoot: null, repo));
        LaunchException given = await Assert.ThrowsAsync<LaunchException>(async () => await Workspace.PlaceTaskAsync(taskDir, Path.Combine(repo, ".lean-worker"), repo));

        Assert.Equal(MarkerRefusal(taskDir, repo, repo, marker), byDefault.Message);
        Assert.Equal(MarkerRefusal(taskDir, repo, repo, marker), given.Message);
    }

    [Theory]
    [InlineData(".lean-worker/")]
    [InlineData("inbox/")]
    [InlineData("the task's folder")]
    public async Task An_empty_dot_git_folder_in_launcher_state_is_no_markerAsync(string place)
    {
        (string repo, string taskDir) = await InRepoAsync();
        Assert.Null(ContinueRootTests.Plant(PlaceOf(place, repo, taskDir), "an empty .git folder"));

        Assert.Equal(new Workspace.TaskPlace(repo, taskDir, repo), await Workspace.PlaceTaskAsync(taskDir, runsRoot: null, repo));
        Assert.Equal(repo, await Workspace.ResolveAsync(taskDir, repo));
    }

    /// <summary>
    /// A scratch repository the worker made in a run dir that holds a task: git's nearest root of the task's folder would be
    /// that scratch repository; refused instead.
    /// </summary>
    [Fact]
    public async Task A_scratch_repository_in_a_run_dir_holding_the_task_is_refusedAsync()
    {
        string repo = await ContinueFromTrustTests.NewRepoAsync(_dirs.Create("lw-tr-repo"));
        string scratch = Path.Combine(repo, ".lean-worker", "runs", "20261206-120000-job", "scratch");
        string taskDir = TaskIn(scratch, "job");
        await GitAsync(scratch, "init", "-b", "main");
        Assert.Equal(scratch, await RepoToken.RootAsync(taskDir));

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await Workspace.PlaceTaskAsync(taskDir, runsRoot: null, repo));

        Assert.Equal(MarkerRefusal(taskDir, repo, repo, Path.Combine(scratch, ".git")), ex.Message);
    }

    // ---- the normal uses ----

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task A_task_in_the_repositorys_own_lean_worker_is_placed_in_the_repository_from_its_root_and_a_subfolderAsync(bool fromSubfolder, bool absoluteRunsRoot)
    {
        (string repo, string taskDir) = await InRepoAsync();
        string cwd = fromSubfolder ? Directory.CreateDirectory(Path.Combine(repo, "sub")).FullName : repo;

        Workspace.TaskPlace placed = await Workspace.PlaceTaskAsync(taskDir, absoluteRunsRoot ? Path.Combine(repo, ".lean-worker") : null, cwd);

        Assert.Equal(new Workspace.TaskPlace(repo, taskDir, repo), placed);
    }

    /// <summary>
    /// A task in another repository Y's <c>.lean-worker</c> given by its path from a cwd in X (no runs root, or
    /// <c>Y/.lean-worker</c> as the runs root): the root is Y, the floor Y; a marker in <c>Y/.lean-worker/inbox</c> refused.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task A_task_in_another_repositorys_lean_worker_is_placed_in_that_repositoryAsync(bool givenRunsRoot, bool planted)
    {
        string x = await ContinueFromTrustTests.NewRepoAsync(_dirs.Create("lw-tr-x"));
        string y = await ContinueFromTrustTests.NewRepoAsync(_dirs.Create("lw-tr-y"));
        string taskDir = TaskIn(y, ".lean-worker", "inbox", "job");
        string? runsRoot = givenRunsRoot ? Path.Combine(y, ".lean-worker") : null;

        if (!planted)
        {
            Assert.Equal(new Workspace.TaskPlace(y, taskDir, y), await Workspace.PlaceTaskAsync(taskDir, runsRoot, x));
            return;
        }

        string marker = ContinueRootTests.Plant(Path.Combine(y, ".lean-worker", "inbox"), "a .git folder")!;
        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await Workspace.PlaceTaskAsync(taskDir, runsRoot, x));
        Assert.Equal(MarkerRefusal(taskDir, y, y, marker), ex.Message);
    }

    /// <summary>
    /// A task in a linked worktree's <c>.lean-worker</c>, from the main checkout or from the worktree: the root is the
    /// worktree (its own <c>.git</c> file lies in the floor and refuses nothing); a marker in its <c>.lean-worker/</c> refused.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task A_task_in_a_worktrees_lean_worker_is_placed_in_that_worktreeAsync(bool fromWorktree, bool planted)
    {
        string repo = await ContinueFromTrustTests.NewRepoAsync(_dirs.Create("lw-tr-repo"));
        string wt = Path.Combine(_dirs.Create("lw-tr-wt"), "wt");
        await GitAsync(repo, "worktree", "add", "-b", "lw-tr-wt", wt);
        wt = ResolvedPath.Of(wt);
        string taskDir = TaskIn(wt, ".lean-worker", "inbox", "job");
        string cwd = fromWorktree ? wt : repo;

        if (!planted)
        {
            Assert.Equal(new Workspace.TaskPlace(wt, taskDir, wt), await Workspace.PlaceTaskAsync(taskDir, runsRoot: null, cwd));
            return;
        }

        string marker = ContinueRootTests.Plant(Path.Combine(wt, ".lean-worker"), "a .git file")!;
        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await Workspace.PlaceTaskAsync(taskDir, runsRoot: null, cwd));
        Assert.Equal(MarkerRefusal(taskDir, wt, wt, marker), ex.Message);
    }

    /// <summary>
    /// A task in an absolute <c>--runs-root</c> R outside every repository: the root is the cwd (outside git, or the cwd's
    /// repository root as the cwd), the floor R's parent; a marker in R, in <c>R/inbox</c> or the task's folder refused.
    /// </summary>
    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(false, "R")]
    [InlineData(false, "R/inbox")]
    [InlineData(true, "the task's folder")]
    public async Task A_task_in_an_absolute_runs_root_outside_every_repository_is_placed_in_the_cwdAsync(bool cwdInRepo, string? place)
    {
        string cwd = cwdInRepo ? await ContinueFromTrustTests.NewRepoAsync(_dirs.Create("lw-tr-repo")) : Plain("lw-tr-cwd");
        string r = Plain("lw-tr-r");
        string taskDir = TaskIn(r, "inbox", "job");
        Assert.Null(await RepoToken.RootAsync(taskDir));
        string floor = Path.GetDirectoryName(r)!;
        string? folder = place switch
        {
            "R" => r,
            "R/inbox" => Path.Combine(r, "inbox"),
            "the task's folder" => taskDir,
            _ => null,
        };

        if (folder is null)
        {
            Assert.Equal(new Workspace.TaskPlace(cwd, taskDir, floor), await Workspace.PlaceTaskAsync(taskDir, r, cwd));
            return;
        }

        string marker = ContinueRootTests.Plant(folder, "a .git file")!;
        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await Workspace.PlaceTaskAsync(taskDir, r, cwd));
        Assert.Equal(MarkerRefusal(taskDir, cwd, floor, marker), ex.Message);
    }

    /// <summary>
    /// A task outside any repository and any launcher state keeps the cwd, no floor; a task in a repository outside its
    /// launcher state takes git's root of its folder, no floor (unchanged).
    /// </summary>
    [Fact]
    public async Task A_task_outside_launcher_state_keeps_gits_root_of_its_folder_or_the_cwdAsync()
    {
        string cwd = Plain("lw-tr-cwd");
        string outside = TaskIn(Plain("lw-tr-plain"), "job");
        string repo = await ContinueFromTrustTests.NewRepoAsync(_dirs.Create("lw-tr-repo"));
        string inDocs = TaskIn(repo, "docs", "job");

        Assert.Equal(new Workspace.TaskPlace(cwd, outside, Floor: null), await Workspace.PlaceTaskAsync(outside, runsRoot: null, cwd));
        Assert.Equal(new Workspace.TaskPlace(repo, inDocs, Floor: null), await Workspace.PlaceTaskAsync(inDocs, runsRoot: null, cwd));
        Assert.Equal(cwd, await Workspace.ResolveAsync(outside, cwd));
    }

    /// <summary>
    /// A nested checkout (a repository inside another, launched from the outer one): a task in its <c>docs/</c> takes the
    /// inner repository (no floor); a task in its <c>.lean-worker</c> the inner repository too, floor the inner one.
    /// </summary>
    [Fact]
    public async Task A_task_in_a_nested_checkout_is_placed_in_the_inner_repositoryAsync()
    {
        string outer = await ContinueFromTrustTests.NewRepoAsync(_dirs.Create("lw-tr-outer"));
        string inner = Path.Combine(outer, "inner");
        _ = Directory.CreateDirectory(inner);
        await GitAsync(inner, "init", "-b", "main");
        string inDocs = TaskIn(inner, "docs", "job");
        string inState = TaskIn(inner, ".lean-worker", "inbox", "job");

        Assert.Equal(new Workspace.TaskPlace(inner, inDocs, Floor: null), await Workspace.PlaceTaskAsync(inDocs, runsRoot: null, outer));
        Assert.Equal(new Workspace.TaskPlace(inner, inState, inner), await Workspace.PlaceTaskAsync(inState, runsRoot: null, outer));
    }

    /// <summary>
    /// #376 fix round 1 (M1): a task folder that is itself a symbolic link below the launcher state (to a real task folder
    /// in the same inbox) is refused, naming the link; the task by its real path is placed as before.
    /// </summary>
    [Fact]
    public async Task A_task_folder_that_is_a_link_below_the_launcher_state_is_refused_naming_itAsync()
    {
        (string repo, string taskDir) = await InRepoAsync();
        string link = Path.Combine(repo, ".lean-worker", "inbox", "link");
        _ = Directory.CreateSymbolicLink(link, taskDir);

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await Workspace.PlaceTaskAsync(link, runsRoot: null, repo));

        Assert.Equal("--task: the path " + link + " follows the symbolic link " + link + " below the launcher state " + Path.Combine(repo, ".lean-worker") +
                     " (#376: a link there would move the workspace root to wherever it leads); give the path without it, or look at it, remove it, and launch again", ex.Message);
        Assert.Equal(new Workspace.TaskPlace(repo, taskDir, repo), await Workspace.PlaceTaskAsync(taskDir, runsRoot: null, repo));
    }

    // ---- an unknown verdict, a missing folder ----

    [Theory]
    [InlineData("a broken gitdir: file")]
    [InlineData("a corrupt config")]
    [InlineData("a stray HEAD")]
    public async Task The_cwds_unknown_git_verdict_is_refusedAsync(string how)
    {
        string cwd = Plain("lw-tr-cwd");
        await BreakAsync(cwd, how);
        (_, string taskDir) = await InRepoAsync();

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await Workspace.PlaceTaskAsync(taskDir, runsRoot: null, cwd));

        Assert.Equal(UnknownVerdict(CwdWhat, cwd), ex.Message);
    }

    /// <summary>
    /// The task's folder (no launcher state on its path) or the folder holding its <c>.lean-worker</c> under a <c>.git</c>
    /// file git cannot follow: refused, naming that folder.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_task_folders_unknown_git_verdict_is_refusedAsync(bool inState)
    {
        string cwd = Plain("lw-tr-cwd");
        string broken = Plain("lw-tr-broken");
        await BreakAsync(broken, "a broken gitdir: file");
        string taskDir = inState ? TaskIn(broken, ".lean-worker", "inbox", "job") : TaskIn(broken, "sub", "job");

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await Workspace.PlaceTaskAsync(taskDir, runsRoot: null, cwd));

        Assert.Equal(inState ? UnknownVerdict(StateWhat, broken) : UnknownVerdict(TaskWhat, taskDir), ex.Message);
    }

    [Fact]
    public async Task A_task_folder_that_does_not_exist_is_task_file_not_foundAsync()
    {
        (string repo, _) = await InRepoAsync();
        string missing = Path.Combine(repo, ".lean-worker", "inbox", "gone");

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await Workspace.PlaceTaskAsync(missing, runsRoot: null, repo));

        Assert.Equal(NotFound(missing, missing), ex.Message);
    }

    // ---- the re-check of a later round ----

    /// <summary>
    /// <see cref="Workspace.CheckTask"/> on round 1's placing: the same placing back with nothing changed; a marker planted
    /// since refused; the task's folder swapped for a link to another folder refused as moved.
    /// </summary>
    [Fact]
    public async Task CheckTask_refuses_a_marker_planted_since_and_a_moved_folderAsync()
    {
        (string repo, string taskDir) = await InRepoAsync();
        Workspace.TaskPlace placed = await Workspace.PlaceTaskAsync(taskDir, runsRoot: null, repo);
        Assert.Same(placed, Workspace.CheckTask(taskDir, placed));

        string marker = ContinueRootTests.Plant(Path.Combine(repo, ".lean-worker", "inbox"), "a .git file")!;
        Assert.Equal(MarkerRefusal(taskDir, repo, repo, marker), Assert.Throws<LaunchException>(() => Workspace.CheckTask(taskDir, placed)).Message);

        File.Delete(marker);
        string elsewhere = TaskIn(Plain("lw-tr-else"), "job");
        Directory.Delete(taskDir, recursive: true);
        _ = Directory.CreateSymbolicLink(taskDir, elsewhere);
        Assert.Equal(Moved(taskDir, elsewhere), Assert.Throws<LaunchException>(() => Workspace.CheckTask(taskDir, placed)).Message);
    }

    /// <summary>
    /// Through the options a gate chain shares: round 1 places the task in the repository; a later round keeps that root
    /// from another repository, and from a subfolder that became a repository since; a marker planted since refused.
    /// </summary>
    [Fact]
    public async Task A_later_round_keeps_round_ones_root_and_checks_the_markers_againAsync()
    {
        (string repo, string taskDir) = await InRepoAsync();
        string other = await ContinueFromTrustTests.NewRepoAsync(_dirs.Create("lw-tr-other"));
        string sub = Directory.CreateDirectory(Path.Combine(repo, "sub")).FullName;
        Options o = new() { TaskFile = Path.Combine(taskDir, "task.md") };

        Assert.Equal(repo, await o.TaskWorkspaceAsync(sub));
        await GitAsync(sub, "init", "-b", "main");
        Assert.Equal(sub, await RepoToken.RootAsync(sub));
        Assert.Equal(repo, await o.TaskWorkspaceAsync(sub));
        Assert.Equal(repo, await o.TaskWorkspaceAsync(other));

        string marker = ContinueRootTests.Plant(taskDir, "HEAD")!;
        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await o.TaskWorkspaceAsync(repo));
        Assert.Equal(MarkerRefusal(taskDir, repo, repo, marker), ex.Message);
    }

    // ---- RootRule ----

    [Fact]
    public async Task GitRootAsync_is_gits_root_inside_the_given_folder_outside_and_refuses_an_unknown_verdictAsync()
    {
        string repo = await ContinueFromTrustTests.NewRepoAsync(_dirs.Create("lw-tr-repo"));
        string sub = Directory.CreateDirectory(Path.Combine(repo, "sub")).FullName;
        string plain = Plain("lw-tr-plain");
        string broken = Plain("lw-tr-broken");
        await BreakAsync(broken, "a broken gitdir: file");

        Assert.Equal(repo, await RootRule.GitRootAsync(sub, plain, "unused"));
        Assert.Equal(sub, await RootRule.GitRootAsync(plain, sub, "unused"));
        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await RootRule.GitRootAsync(broken, plain, "the refusal"));
        Assert.Equal("the refusal", ex.Message);
        Assert.Equal(UnknownVerdict(TaskWhat, broken), RootRule.Unknown("--task", TaskWhat, broken, "the task's"));
    }

    [Fact]
    public void Floor_is_the_roots_real_path_when_it_holds_the_folder_else_the_given_one_and_null_when_unresolvable()
    {
        string top = Plain("lw-tr-floor");
        string root = Directory.CreateDirectory(Path.Combine(top, "root")).FullName;
        string inside = Directory.CreateDirectory(Path.Combine(root, "a", "b")).FullName;
        string outside = Directory.CreateDirectory(Path.Combine(top, "else", "b")).FullName;
        string link = Path.Combine(top, "link");
        _ = Directory.CreateSymbolicLink(link, root);
        string loop = Path.Combine(top, "loop");
        _ = File.CreateSymbolicLink(loop, loop);

        Assert.Equal(root, RootRule.Floor(inside, root, "given"));
        Assert.Equal(root, RootRule.Floor(inside, link, "given"));
        Assert.Equal("given", RootRule.Floor(outside, root, "given"));
        Assert.Null(RootRule.Floor(inside, loop, "given"));
        Assert.Null(RootRule.Real(loop));
        Assert.Equal(root, RootRule.Real(link));
    }

    [Fact]
    public void MarkerBelow_names_the_first_marker_below_the_floor_never_one_in_it_or_above()
    {
        string top = Plain("lw-tr-mb");
        string floor = Directory.CreateDirectory(Path.Combine(top, "floor")).FullName;
        string mid = Directory.CreateDirectory(Path.Combine(floor, "mid")).FullName;
        string leaf = Directory.CreateDirectory(Path.Combine(mid, "leaf")).FullName;
        _ = ContinueRootTests.Plant(top, "a .git file");
        _ = ContinueRootTests.Plant(floor, "a .git folder");

        Assert.Null(RootRule.MarkerBelow(leaf, floor));

        string inLeaf = ContinueRootTests.Plant(leaf, "commondir")!;
        Assert.Equal(inLeaf, RootRule.MarkerBelow(leaf, floor));
        string inMid = ContinueRootTests.Plant(mid, "HEAD")!;
        Assert.Equal(inLeaf, RootRule.MarkerBelow(leaf, floor));
        File.Delete(inLeaf);
        Assert.Equal(inMid, RootRule.MarkerBelow(leaf, floor));
    }

    [Fact]
    public void MarkerBelow_is_a_reason_when_a_name_on_the_path_cannot_be_examined()
    {
        Assert.SkipWhen(Environment.IsPrivilegedProcess, "needs a non-root POSIX user (chmod has no effect for root)");
        Assert.SkipUnless(OperatingSystem.IsLinux(), "the per-name lstat is Linux only");
        string floor = Plain("lw-tr-mbx");
        string mid = Directory.CreateDirectory(Path.Combine(floor, "mid")).FullName;
        string leaf = Directory.CreateDirectory(Path.Combine(mid, "leaf")).FullName;
        File.SetUnixFileMode(mid, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        try
        {
            Assert.Equal("a name on its path cannot be examined", RootRule.MarkerBelow(leaf, floor));
        }
        finally
        {
            File.SetUnixFileMode(mid, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    // ---- GitPlaces.Below, AppearedBelow, StateFolders ----

    /// <summary>
    /// The markers in a top and two levels below it (each kind; an empty <c>.git</c> folder is none); one three levels down
    /// is not found (the stated limit); a missing top has none.
    /// </summary>
    [Fact]
    public void Below_finds_markers_two_levels_down_and_not_three()
    {
        string top = Plain("lw-tr-below");
        string one = Directory.CreateDirectory(Path.Combine(top, "inbox")).FullName;
        string two = Directory.CreateDirectory(Path.Combine(one, "job")).FullName;
        string three = Directory.CreateDirectory(Path.Combine(two, "deeper")).FullName;
        string other = Directory.CreateDirectory(Path.Combine(top, "runs", "r1")).FullName;
        string[] expected =
        [
            ContinueRootTests.Plant(top, "a .git file")!,
            ContinueRootTests.Plant(one, "HEAD")!,
            ContinueRootTests.Plant(two, "a dangling .git link")!,
            // A .git folder two levels down: its own HEAD lies three levels down, so only the folder is named.
            ContinueRootTests.Plant(other, "a .git folder")!,
            ContinueRootTests.Plant(Path.Combine(top, "runs"), "commondir")!,
        ];
        _ = ContinueRootTests.Plant(three, "a .git folder");
        Assert.Null(ContinueRootTests.Plant(Directory.CreateDirectory(Path.Combine(top, "runs", "r2")).FullName, "an empty .git folder"));

        string[] sorted = [.. expected.Order(StringComparer.Ordinal)];
        Assert.Equal(sorted, GitPlaces.Below([top]));
        Assert.Equal(2, GitPlaces.BelowDepth);
        Assert.Empty(GitPlaces.Below([Path.Combine(top, "missing")])!);
        Assert.Empty(GitPlaces.Below([])!);
    }

    /// <summary>
    /// A top given through a link is scanned at its real path; below it no symlinked folder is entered (a link to a folder
    /// holding a <c>.git</c>), while a <c>.git</c> link is itself a marker.
    /// </summary>
    [Fact]
    public void Below_takes_a_top_at_its_real_path_and_never_enters_a_symlinked_folder()
    {
        string top = Plain("lw-tr-below");
        string elsewhere = Directory.CreateDirectory(Path.Combine(Plain("lw-tr-else"), "repo")).FullName;
        _ = ContinueRootTests.Plant(elsewhere, "a .git folder");
        _ = Directory.CreateDirectory(Path.Combine(elsewhere, "child", ".git", "objects"));
        string inbox = Directory.CreateDirectory(Path.Combine(top, "inbox")).FullName;
        _ = Directory.CreateSymbolicLink(Path.Combine(inbox, "job"), elsewhere);
        _ = Directory.CreateSymbolicLink(Path.Combine(top, "runs"), Path.GetDirectoryName(elsewhere)!);
        string linkedTop = Path.Combine(Plain("lw-tr-link"), "state");
        _ = Directory.CreateSymbolicLink(linkedTop, top);

        Assert.Empty(GitPlaces.Below([top])!);

        string dotGitLink = Path.Combine(inbox, ".git");
        _ = Directory.CreateSymbolicLink(dotGitLink, elsewhere);
        Assert.Equal([dotGitLink], GitPlaces.Below([linkedTop]));
    }

    [Fact]
    public void Below_is_null_when_a_folder_below_cannot_be_listed()
    {
        Assert.SkipWhen(Environment.IsPrivilegedProcess, "needs a non-root POSIX user (chmod has no effect for root)");
        string top = Plain("lw-tr-below");
        string inbox = Directory.CreateDirectory(Path.Combine(top, "inbox", "job")).FullName;
        string locked = Path.GetDirectoryName(inbox)!;
        File.SetUnixFileMode(locked, UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        try
        {
            Assert.Null(GitPlaces.Below([top]));
            Assert.True(GitPlaces.AppearedBelow([], [top]));
        }
        finally
        {
            File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    /// <summary>
    /// The folder bound: <see cref="GitPlaces.BelowFolders"/> is a constant, so it is reached by giving one empty top that
    /// many times (each examined once per listing): at the bound a list, one more folder null ("cannot judge").
    /// </summary>
    [Fact]
    public void Below_is_null_past_the_folder_bound()
    {
        string top = Plain("lw-tr-bound");

        Assert.Empty(GitPlaces.Below(Enumerable.Repeat(top, GitPlaces.BelowFolders))!);
        Assert.Null(GitPlaces.Below(Enumerable.Repeat(top, GitPlaces.BelowFolders + 1)));
    }

    [Fact]
    public void AppearedBelow_is_true_for_a_new_marker_or_a_scan_that_could_not_judge_and_false_otherwise()
    {
        string top = Plain("lw-tr-below");
        string job = Directory.CreateDirectory(Path.Combine(top, "inbox", "job")).FullName;
        string before = ContinueRootTests.Plant(Path.Combine(top, "inbox"), "a .git file")!;
        IReadOnlyList<string> scanned = GitPlaces.Below([top])!;
        Assert.Equal([before], scanned);

        Assert.False(GitPlaces.AppearedBelow(scanned, [top]));
        Assert.True(GitPlaces.AppearedBelow(before: null, [top]));

        _ = ContinueRootTests.Plant(job, "commondir");
        Assert.True(GitPlaces.AppearedBelow(scanned, [top]));

        File.Delete(Path.Combine(job, "commondir"));
        File.Delete(before);
        Assert.False(GitPlaces.AppearedBelow(scanned, [top]));

        _ = Directory.CreateDirectory(Path.Combine(job, ".git"));
        Assert.False(GitPlaces.AppearedBelow(scanned, [top]));
        _ = Directory.CreateDirectory(Path.Combine(job, ".git", "objects"));
        Assert.True(GitPlaces.AppearedBelow(scanned, [top]));
    }

    [Fact]
    public void StateFolders_are_the_workspaces_lean_worker_the_invoking_repositorys_and_the_runs_root_each_once()
    {
        string cwd = Directory.GetCurrentDirectory();

        Assert.Equal(["/w/.lean-worker"], GitPlaces.StateFolders("/w", invoking: null, "/w/.lean-worker"));
        Assert.Equal(["/wt/.lean-worker", "/w/.lean-worker", "/r"], GitPlaces.StateFolders("/wt", "/w", "/r"));
        Assert.Equal(["/w/.lean-worker", Path.Combine(cwd, "rr")], GitPlaces.StateFolders("/w", invoking: null, "rr"));
    }
}
