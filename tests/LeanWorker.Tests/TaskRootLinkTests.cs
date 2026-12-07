using System.Runtime.Versioning;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// #376 fix round 1 through its seams: a task is placed by its path as written and a symbolic link followed below the
/// launcher state refuses (M1; <see cref="Workspace.PlaceTaskAsync"/>, <see cref="ContinueRoot.PlaceAsync"/>);
/// <c>.lean-worker</c> itself a link is kept while it stays in its owner; a relative path from a repository nested in an
/// enclosing working tree with a <c>.lean-worker</c> refuses however that tree links it, and so does row 2 from the outer
/// repository (M2, fix round 2; <see cref="NestedRepo.CheckEnclosingAsync"/>, <see cref="Workspace.ResolveRelativeAsync"/>);
/// a relative path naming two different files refuses; a task file that is a link in launcher state refuses (n1).
/// </summary>
[Collection("launcher-process-state")]
[UnsupportedOSPlatform("windows")]
public sealed class TaskRootLinkTests : IDisposable
{
    internal const string RelativeWhy = "give the path absolute if the nested checkout is meant; else look at it and launch from the enclosing working tree";

    internal const string RowTwoWhy = "if that nested checkout's launcher state is meant, start the launcher inside the nested checkout with the task's absolute path";

    private readonly TempDirs _dirs = new();

    public void Dispose() => _dirs.Dispose();

    // ---- the refusals, whole ----

    internal static string LinkRefusal(string flag, string written, string link, string top)
    {
        return flag + ": the path " + written + " follows the symbolic link " + link + " below the launcher state " + top +
               " (#376: a link there would move the workspace root to wherever it leads); give the path without it, or look at it, remove it, and launch again";
    }

    internal static string NestedRefusal(string flag, string start, string enclosing, string why)
    {
        return flag + ": the repository " + start + " lies inside the working tree " + enclosing + ", which has a .lean-worker folder (#376: a repository planted in a " +
               "subfolder would become the workspace root, with its profiles and git config, and nothing in the enclosing tree's git data proves a nested checkout real); " + why;
    }

    internal static string TaskFileLink(string file, string target)
    {
        return "--task: the task file " + file + " is a symbolic link (to " + target + ") (#376: the task text must come from the folder that was placed in launcher state); " +
               "put the task text itself there and launch again";
    }

    internal static string TwoFiles(string path, string here, string there)
    {
        return "the relative path " + path + " names " + here + " under the working directory and " + there +
               " under its git root (#376: a copy planted under a subfolder would replace the one meant); give the path absolute, or launch from the git root";
    }

    // ---- fixtures ----

    internal static async Task CommitAsync(string dir, string message)
    {
        await TaskRootTests.GitAsync(dir, "-c", "user.name=T", "-c", "user.email=t@example.com", "-c", "commit.gpgsign=false", "commit", "--allow-empty", "-m", message);
        Assert.NotNull(await Git.RunAsync(dir, "rev-parse", "--verify", "HEAD"));
    }

    private string Plain(string prefix) => ResolvedPath.Of(_dirs.Create(prefix));

    private async Task<string> RepoAsync() => ResolvedPath.Of(await ContinueFromTrustTests.NewRepoAsync(_dirs.Create("lw-trk-repo")));

    /// <summary>
    /// The M1 rigs: <c>R/.lean-worker/inbox</c> replaced by a link to <c>R/scratch/inbox</c> (<c>R/scratch</c> a repository,
    /// a FIFO <c>R/scratch/.lean-worker/profiles.json</c>), to a folder outside R (a repository with the same FIFO), or into
    /// <c>R/scratch/.lean-worker/inbox</c> (row 2); the task in <c>job/</c> behind the link. Returns R, the task's folder as
    /// written (through the link), and the FIFO.
    /// </summary>
    internal static async Task<(string Repo, string TaskDir, string Fifo)> InboxLinkAsync(TempDirs dirs, string target)
    {
        string repo = await ContinueFromTrustTests.NewRepoAsync(dirs.Create("lw-trk-repo"));
        string state = Directory.CreateDirectory(Path.Combine(repo, ".lean-worker")).FullName;
        string other = target is "outside R"
            ? await ContinueFromTrustTests.NewRepoAsync(dirs.Create("lw-trk-out"))
            : Directory.CreateDirectory(Path.Combine(repo, "scratch")).FullName;
        if (target is not "outside R")
        {
            await TaskRootTests.GitAsync(other, "init", "-b", "main");
        }

        string fifo = Path.Combine(Directory.CreateDirectory(Path.Combine(other, ".lean-worker")).FullName, "profiles.json");
        await Fifo.MakeAsync(fifo);
        string inbox = target is "R/scratch/.lean-worker/inbox" ? Path.Combine(other, ".lean-worker", "inbox") : Path.Combine(other, "inbox");
        _ = TaskRootTests.TaskIn(inbox, "job");
        _ = Directory.CreateSymbolicLink(Path.Combine(state, "inbox"), inbox);
        Assert.True(Directory.Exists(Path.Combine(other, ".git", "objects")), "the repository behind the link has no .git");
        return (repo, Path.Combine(state, "inbox", "job"), fifo);
    }

    // ---- M1: a link below the launcher state ----

    [Theory]
    [InlineData("R/scratch/inbox")]
    [InlineData("outside R")]
    [InlineData("R/scratch/.lean-worker/inbox")]
    public async Task An_inbox_that_is_a_link_is_refused_naming_itAsync(string target)
    {
        (string repo, string taskDir, string fifo) = await InboxLinkAsync(_dirs, target);
        string state = Path.Combine(repo, ".lean-worker");

        LaunchException byDefault = await Assert.ThrowsAsync<LaunchException>(async () => await Workspace.PlaceTaskAsync(taskDir, runsRoot: null, repo));
        LaunchException given = await Assert.ThrowsAsync<LaunchException>(async () => await Workspace.PlaceTaskAsync(taskDir, state, repo));

        Assert.Equal(LinkRefusal("--task", taskDir, Path.Combine(state, "inbox"), state), byDefault.Message);
        Assert.Equal(LinkRefusal("--task", taskDir, Path.Combine(state, "inbox"), state), given.Message);
        Assert.Equal(EntryType.Other, NativeMethods.IdentityOf(fifo)!.Value.Type);
    }

    [Fact]
    public async Task A_continue_from_path_through_a_link_below_runs_is_refused_naming_itAsync()
    {
        string repo = await RepoAsync();
        string scratch = Directory.CreateDirectory(Path.Combine(repo, "scratch")).FullName;
        await TaskRootTests.GitAsync(scratch, "init", "-b", "main");
        string target = Directory.CreateDirectory(Path.Combine(scratch, "20261206-120000-job")).FullName;
        string runs = Directory.CreateDirectory(Path.Combine(repo, ".lean-worker", "runs")).FullName;
        string runDir = Path.Combine(runs, "20261206-120000-job");
        _ = Directory.CreateSymbolicLink(runDir, target);

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await ContinueRoot.PlaceAsync(runDir, pinned: null, runsRoot: null, repo, _ => null));

        Assert.Equal(LinkRefusal("--continue-from", runDir, runDir, runs), ex.Message);
    }

    /// <summary>
    /// <c>.lean-worker</c> itself a link to a folder inside its owner: placed in the owner, by the real path, floor the owner;
    /// a git marker along the real path (the target made a repository) still refused.
    /// </summary>
    [Fact]
    public async Task A_lean_worker_link_inside_its_owner_is_accepted_and_a_marker_on_its_real_path_refusedAsync()
    {
        string repo = await RepoAsync();
        string target = Path.Combine(repo, "state");
        string real = TaskRootTests.TaskIn(target, "inbox", "job");
        _ = Directory.CreateSymbolicLink(Path.Combine(repo, ".lean-worker"), target);
        string taskDir = Path.Combine(repo, ".lean-worker", "inbox", "job");

        Assert.Equal(new Workspace.TaskPlace(repo, real, repo), await Workspace.PlaceTaskAsync(taskDir, runsRoot: null, repo));

        await TaskRootTests.GitAsync(target, "init", "-b", "main");
        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await Workspace.PlaceTaskAsync(taskDir, runsRoot: null, repo));
        Assert.Equal(TaskRootTests.MarkerRefusal(real, repo, repo, Path.Combine(target, ".git")), ex.Message);
    }

    [Fact]
    public async Task A_lean_worker_link_leading_out_of_its_owner_is_refusedAsync()
    {
        string repo = await RepoAsync();
        string outside = Plain("lw-trk-out");
        string real = TaskRootTests.TaskIn(outside, ".lean-worker", "inbox", "job");
        _ = Directory.CreateSymbolicLink(Path.Combine(repo, ".lean-worker"), Path.Combine(outside, ".lean-worker"));
        string taskDir = Path.Combine(repo, ".lean-worker", "inbox", "job");

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await Workspace.PlaceTaskAsync(taskDir, runsRoot: null, repo));

        Assert.Equal("--task: the runs root " + Path.Combine(repo, ".lean-worker") + " lies in its workspace " + repo + " but leads out of it, to " + real +
                     " (#376: a link there would move the workspace root to wherever it leads); look at it and launch again", ex.Message);
    }

    // ---- M2: a nested repository ----

    /// <summary>
    /// The attack rig: R (a repository with <c>.lean-worker</c> unless <paramref name="withState"/> is false), the worker's
    /// plant <c>R/sub</c> (git init, a FIFO <c>R/sub/.lean-worker/profiles.json</c> when <paramref name="fifo"/>), and the
    /// task <c>R/sub/.lean-worker/inbox/x/task.md</c>.
    /// </summary>
    internal static async Task<(string Repo, string Sub, string TaskDir, string? Fifo)> PlantAsync(TempDirs dirs, bool withState = true, bool fifo = true)
    {
        string repo = await ContinueFromTrustTests.NewRepoAsync(dirs.Create("lw-trk-repo"));
        if (withState)
        {
            _ = Directory.CreateDirectory(Path.Combine(repo, ".lean-worker"));
        }

        string sub = Directory.CreateDirectory(Path.Combine(repo, "sub")).FullName;
        await TaskRootTests.GitAsync(sub, "init", "-b", "main");
        string taskDir = TaskRootTests.TaskIn(sub, ".lean-worker", "inbox", "x");
        string? profiles = null;
        if (fifo)
        {
            profiles = Path.Combine(sub, ".lean-worker", "profiles.json");
            await Fifo.MakeAsync(profiles);
        }

        return (repo, sub, taskDir, profiles);
    }

    internal const string Relative = ".lean-worker/inbox/x/task.md";

    [Fact]
    public async Task A_planted_nested_repository_is_refused_for_a_relative_path_naming_both_treesAsync()
    {
        (string repo, string sub, _, string? fifo) = await PlantAsync(_dirs);

        LaunchException relative = await Assert.ThrowsAsync<LaunchException>(async () => await Workspace.ResolveRelativeAsync(Relative, sub));
        LaunchException direct = await Assert.ThrowsAsync<LaunchException>(async () => await NestedRepo.CheckEnclosingAsync(sub, stopAt: null, "--x", "do y"));

        Assert.Equal(NestedRefusal("the relative path " + Relative, sub, repo, RelativeWhy), relative.Message);
        Assert.Equal(NestedRefusal("--x", sub, repo, "do y"), direct.Message);
        Assert.Equal(EntryType.Other, NativeMethods.IdentityOf(fifo!)!.Value.Type);
    }

    /// <summary>
    /// Row 2 from the outer repository: the absolute task <c>R/sub/.lean-worker/inbox/x</c> with the cwd R (which has a
    /// <c>.lean-worker</c>) is refused naming both trees; a middle tree M with a <c>.lean-worker</c> between an R without one
    /// and the nested repository is named instead.
    /// </summary>
    [Theory]
    [InlineData("R has .lean-worker")]
    [InlineData("a middle tree has .lean-worker")]
    public async Task Row_two_from_the_outer_repository_into_a_nested_ones_launcher_state_is_refusedAsync(string how)
    {
        string repo = await RepoAsync();
        string enclosing = repo;
        string outer = repo;
        if (how is "a middle tree has .lean-worker")
        {
            enclosing = Directory.CreateDirectory(Path.Combine(repo, "m")).FullName;
            await TaskRootTests.GitAsync(enclosing, "init", "-b", "main");
        }

        _ = Directory.CreateDirectory(Path.Combine(enclosing, ".lean-worker"));
        string sub = Directory.CreateDirectory(Path.Combine(enclosing, "sub")).FullName;
        await TaskRootTests.GitAsync(sub, "init", "-b", "main");
        string taskDir = TaskRootTests.TaskIn(sub, ".lean-worker", "inbox", "x");

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await Workspace.PlaceTaskAsync(taskDir, runsRoot: null, outer));

        Assert.Equal(NestedRefusal("--task", sub, enclosing, RowTwoWhy), ex.Message);
    }

    // ---- n1: the task file a link ----

    /// <summary>
    /// #376 n1: <c>task.md</c> itself a symbolic link (to a file, or dangling) in a task folder placed in launcher state is
    /// refused naming it: row 1 (the cwd's own runs root), row 2 (under a <c>.lean-worker</c>, the cwd elsewhere), a custom
    /// task file name, and a later gate round (<see cref="Workspace.CheckTask"/>); row 3 (no launcher state) is placed as
    /// before.
    /// </summary>
    [Theory]
    [InlineData("row 1", "a file")]
    [InlineData("row 1", "nowhere")]
    [InlineData("row 2", "a file")]
    [InlineData("row 2", "nowhere")]
    [InlineData("row 1 foo.md", "a file")]
    public async Task A_task_file_that_is_a_link_in_launcher_state_is_refused_naming_itAsync(string row, string to)
    {
        string repo = await RepoAsync();
        string outside = Plain("lw-trk-out");
        string target = to is "a file" ? Path.Combine(outside, "text.md") : "/nonexistent-lw-trk/text.md";
        if (to is "a file")
        {
            await File.WriteAllTextAsync(target, "do something else", TestContext.Current.CancellationToken);
        }

        string name = row is "row 1 foo.md" ? "foo.md" : "task.md";
        string taskDir = Directory.CreateDirectory(Path.Combine(repo, ".lean-worker", "inbox", "job")).FullName;
        string file = Path.Combine(taskDir, name);
        _ = File.CreateSymbolicLink(file, target);
        string cwd = row is "row 2" ? Plain("lw-trk-cwd") : repo;

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await Workspace.PlaceTaskAsync(taskDir, runsRoot: null, cwd, name));

        Assert.Equal(TaskFileLink(file, target), ex.Message);
    }

    [Fact]
    public async Task A_task_file_that_becomes_a_link_is_refused_in_a_later_round_and_one_outside_launcher_state_is_placedAsync()
    {
        string repo = await RepoAsync();
        string taskDir = TaskRootTests.TaskIn(repo, ".lean-worker", "inbox", "job");
        Workspace.TaskPlace placed = await Workspace.PlaceTaskAsync(taskDir, runsRoot: null, repo);
        string file = Path.Combine(taskDir, "task.md");
        string target = Path.Combine(Plain("lw-trk-out"), "text.md");
        await File.WriteAllTextAsync(target, "x", TestContext.Current.CancellationToken);
        File.Delete(file);
        _ = File.CreateSymbolicLink(file, target);

        LaunchException ex = Assert.Throws<LaunchException>(() => Workspace.CheckTask(taskDir, placed));
        Assert.Equal(TaskFileLink(file, target), ex.Message);

        string docs = Directory.CreateDirectory(Path.Combine(repo, "docs", "job")).FullName;
        _ = File.CreateSymbolicLink(Path.Combine(docs, "task.md"), target);
        Assert.Equal(new Workspace.TaskPlace(repo, docs, Floor: null), await Workspace.PlaceTaskAsync(docs, runsRoot: null, repo));
    }

    /// <summary>
    /// M1: the task's own folder a link (to a task folder outside R) below the launcher state: refused naming it.
    /// </summary>
    [Fact]
    public async Task A_task_folder_that_is_a_link_out_of_R_is_refused_naming_itAsync()
    {
        string repo = await RepoAsync();
        string state = Directory.CreateDirectory(Path.Combine(repo, ".lean-worker")).FullName;
        string elsewhere = TaskRootTests.TaskIn(Plain("lw-trk-out"), "job");
        string link = Path.Combine(Directory.CreateDirectory(Path.Combine(state, "inbox")).FullName, "job");
        _ = Directory.CreateSymbolicLink(link, elsewhere);

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await Workspace.PlaceTaskAsync(link, runsRoot: null, repo));

        Assert.Equal(LinkRefusal("--task", link, link, state), ex.Message);
    }

    /// <summary>
    /// The same plant with an absolute path: no M2 check; placed by the rows in <c>R/sub</c> (the stated open route).
    /// </summary>
    [Fact]
    public async Task A_planted_nested_repository_with_an_absolute_task_is_not_checkedAsync()
    {
        (_, string sub, string taskDir, _) = await PlantAsync(_dirs, fifo: false);
        string absolute = Path.Combine(taskDir, "task.md");

        Assert.Equal(absolute, await Workspace.ResolveRelativeAsync(absolute, sub));
        Assert.Equal(new Workspace.TaskPlace(sub, taskDir, sub), await Workspace.PlaceTaskAsync(taskDir, runsRoot: null, sub));
    }

    /// <summary>
    /// #376 fix round 2: nothing in R's git data counts as proof: a nested repository that R links as a worktree
    /// (<c>git worktree add</c> inside R), as a gitlink committed in R's HEAD tree, or through <c>.gitmodules</c> alone is
    /// refused for a relative path like a plain plant; an enclosing tree without <c>.lean-worker</c> refuses nothing.
    /// </summary>
    [Theory]
    [InlineData("a worktree")]
    [InlineData("a gitlink")]
    [InlineData(".gitmodules alone")]
    [InlineData("no .lean-worker in R")]
    public async Task A_nested_repository_is_refused_however_R_links_it_unless_R_has_no_launcher_stateAsync(string how)
    {
        string repo = await RepoAsync();
        if (how is not "no .lean-worker in R")
        {
            _ = Directory.CreateDirectory(Path.Combine(repo, ".lean-worker"));
        }

        string inner = Path.Combine(repo, "sub");
        if (how is "a worktree")
        {
            await TaskRootTests.GitAsync(repo, "worktree", "add", "-b", "lw-trk-wt", inner);
        }
        else
        {
            _ = Directory.CreateDirectory(inner);
            await TaskRootTests.GitAsync(inner, "init", "-b", "main");
            await CommitAsync(inner, "inner");
            if (how is "a gitlink")
            {
                await TaskRootTests.GitAsync(repo, "add", "sub");
                await CommitAsync(repo, "gitlink");
            }
            else if (how is ".gitmodules alone")
            {
                await File.WriteAllTextAsync(Path.Combine(repo, ".gitmodules"), "[submodule \"sub\"]\n\tpath = sub\n\turl = ./sub\n", TestContext.Current.CancellationToken);
                await TaskRootTests.GitAsync(repo, "add", ".gitmodules");
                await CommitAsync(repo, "modules");
            }
        }

        _ = TaskRootTests.TaskIn(inner, ".lean-worker", "inbox", "x");

        if (how is "no .lean-worker in R")
        {
            Assert.Equal(Relative, await Workspace.ResolveRelativeAsync(Relative, inner));
            await NestedRepo.CheckEnclosingAsync(inner, stopAt: null, "--x", "do y");
            return;
        }

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await Workspace.ResolveRelativeAsync(Relative, inner));
        Assert.Equal(NestedRefusal("the relative path " + Relative, inner, repo, RelativeWhy), ex.Message);
    }

    /// <summary>
    /// A worktree of R added outside R (R has a <c>.lean-worker</c>): no enclosing tree, the relative path resolved as before.
    /// </summary>
    [Fact]
    public async Task An_external_worktree_resolves_a_relative_pathAsync()
    {
        string repo = await RepoAsync();
        _ = Directory.CreateDirectory(Path.Combine(repo, ".lean-worker"));
        string wt = Path.Combine(Plain("lw-trk-wt"), "wt");
        await TaskRootTests.GitAsync(repo, "worktree", "add", "-b", "lw-trk-ext", wt);
        _ = TaskRootTests.TaskIn(wt, ".lean-worker", "inbox", "x");

        Assert.Equal(Relative, await Workspace.ResolveRelativeAsync(Relative, wt));
    }

    /// <summary>
    /// #376 fix round 3: the folder above the repository has a <c>.lean-worker</c> folder and a stray <c>HEAD</c>: probed,
    /// git's verdict unknown, refused naming it (without the <c>.lean-worker</c> it is not probed: <see cref="TaskRootWalkTests"/>).
    /// </summary>
    [Fact]
    public async Task An_unknown_verdict_of_a_folder_above_the_repository_with_launcher_state_is_refusedAsync()
    {
        string parent = Plain("lw-trk-p");
        await TaskRootTests.BreakAsync(parent, "a stray HEAD");
        _ = Directory.CreateDirectory(Path.Combine(parent, ".lean-worker"));
        string w = await ContinueFromTrustTests.NewRepoAsync(parent);
        _ = TaskRootTests.TaskIn(w, "x");

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await Workspace.ResolveRelativeAsync("x/task.md", w));

        Assert.Equal(RootRule.Unknown("the relative path x/task.md", "the folder above the repository", parent, "the nested repository's") + " (#376: " + w + " lies in it)", ex.Message);
        Assert.Equal("the relative path x/task.md: git could not tell whether the folder above the repository " + parent + " lies in a repository (#243: git failing is not outside git), " +
                     "so the nested repository's workspace root is unknown; look at its git markers and launch again (#376: " + w + " lies in it)", ex.Message);
    }

    // ---- two files ----

    [Fact]
    public async Task A_relative_path_naming_two_different_files_is_refused_naming_bothAsync()
    {
        string repo = await RepoAsync();
        string sub = Directory.CreateDirectory(Path.Combine(repo, "sub")).FullName;
        string here = TaskRootTests.TaskIn(sub, ".lean-worker", "inbox", "job");
        string there = TaskRootTests.TaskIn(repo, ".lean-worker", "inbox", "job");
        const string path = ".lean-worker/inbox/job/task.md";

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await Workspace.ResolveRelativeAsync(path, sub));

        Assert.Equal(TwoFiles(path, Path.Combine(here, "task.md"), Path.Combine(there, "task.md")), ex.Message);
    }

    [Fact]
    public async Task A_relative_path_reaching_the_same_file_both_ways_is_resolvedAsync()
    {
        string repo = await RepoAsync();
        string sub = Directory.CreateDirectory(Path.Combine(repo, "sub")).FullName;
        _ = TaskRootTests.TaskIn(repo, "docs", "job");
        _ = Directory.CreateSymbolicLink(Path.Combine(sub, "docs"), Path.Combine(repo, "docs"));
        const string path = "docs/job/task.md";

        Assert.Equal(path, await Workspace.ResolveRelativeAsync(path, sub));
    }
}
