using System.Runtime.Versioning;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// #376 fix round 3 through its seams (<see cref="NestedRepo.CheckEnclosingAsync"/>, <see cref="NestedRepo.RefuseMovedRoot"/>,
/// <see cref="Workspace.ResolveRelativeAsync"/>, <see cref="Workspace.PlaceTaskAsync"/>): no answer of git decides which
/// folders the nested-repository walk looks at. A planted <c>.git</c> with <c>core.worktree</c> set to <c>/</c> or to an
/// ancestor of R is refused for a relative path (git's root of the cwd is not the nearest <c>.git</c>), and the walk reaches R
/// on the file system whatever git says at a plant between; a <c>.lean-worker</c> entry of any kind (a file, a link, a
/// dangling link, a FIFO) is probed and named; an ancestor without one is not probed (a dotfiles repository, a stray
/// <c>HEAD</c>); an unknown verdict of an ancestor with one refuses; row 2's walk includes W and never goes above it, and
/// row 2's marker scan refuses a plant whose <c>core.worktree</c> holds the task.
/// </summary>
[Collection("launcher-process-state")]
[UnsupportedOSPlatform("windows")]
public sealed class TaskRootWalkTests : IDisposable
{
    private const string Relative = TaskRootLinkTests.Relative;

    private const string Flag = "the relative path " + Relative;

    private readonly TempDirs _dirs = new();

    public void Dispose() => _dirs.Dispose();

    // ---- the refusals, whole ----

    internal static string MovedRoot(string flag, string folder, string root, string nearest)
    {
        return flag + ": git's root of " + folder + " is " + root + ", but the nearest .git at or above it is in " + nearest +
               " (#376: a core.worktree or a moved git dir in a planted .git would choose the workspace root and the folders checked above it); " +
               "look at its git config and launch from the git root";
    }

    internal static string Nested(string flag, string start, string tree, string kind, string why)
    {
        return flag + ": the repository " + start + " lies inside " + tree + ", which has " + kind + " (#376: a repository planted in a " +
               "subfolder would become the workspace root, with its profiles and git config, and nothing in the enclosing tree's git data proves a nested checkout real); " + why;
    }

    private static string Unknown(string flag, string folder, string start) =>
        RootRule.Unknown(flag, "the folder above the repository", folder, "the nested repository's") + " (#376: " + start + " lies in it)";

    // ---- fixtures ----

    private string Plain(string prefix) => ResolvedPath.Of(_dirs.Create(prefix));

    private async Task<string> RepoAsync() => ResolvedPath.Of(await ContinueFromTrustTests.NewRepoAsync(_dirs.Create("lw-trw-repo")));

    /// <summary>
    /// <paramref name="dir"/> made a repository whose <c>core.worktree</c> is <paramref name="worktree"/>.
    /// </summary>
    private static async Task PlantWorktreeAsync(string dir, string worktree)
    {
        await TaskRootTests.GitAsync(dir, "init", "-b", "main");
        await TaskRootTests.GitAsync(dir, "config", "core.worktree", worktree);
    }

    /// <summary>
    /// <c>.lean-worker</c> in <paramref name="dir"/> made as <paramref name="kind"/>; returns how the refusal names it.
    /// </summary>
    internal static async Task<string> StateEntryAsync(TempDirs dirs, string dir, string kind)
    {
        string entry = Path.Combine(dir, ".lean-worker");
        if (kind is "a folder")
        {
            _ = Directory.CreateDirectory(entry);
            return "a .lean-worker folder";
        }

        if (kind is "a file")
        {
            await File.WriteAllTextAsync(entry, "x", TestContext.Current.CancellationToken);
            return "a file named .lean-worker (taken as launcher state)";
        }

        if (kind is "a link to a folder")
        {
            _ = Directory.CreateSymbolicLink(entry, dirs.Create("lw-trw-state"));
            return "a .lean-worker symbolic link (taken as launcher state wherever it leads)";
        }

        if (kind is "a dangling link")
        {
            _ = File.CreateSymbolicLink(entry, "/nonexistent-lw-trw/state");
            return "a .lean-worker symbolic link (taken as launcher state wherever it leads)";
        }

        Assert.Equal("a FIFO", kind);
        await Fifo.MakeAsync(entry);
        Assert.Equal(EntryType.Other, NativeMethods.IdentityOf(entry)!.Value.Type);
        return "an entry named .lean-worker (taken as launcher state)";
    }

    // ---- 1, 2: core.worktree moves git's root of the cwd ----

    /// <summary>
    /// The plant <c>R/sub/.git</c> with <c>core.worktree</c> <c>/</c> or R's parent (no <c>.lean-worker</c> there), a
    /// relative launch from <c>R/sub</c>: git's root of the cwd is not R/sub, the nearest <c>.git</c>: refused
    /// (<see cref="NestedRepo.RefuseMovedRoot"/>), with or without R's <c>.lean-worker</c>.
    /// </summary>
    [Theory]
    [InlineData("/", true)]
    [InlineData("/", false)]
    [InlineData("R's parent", true)]
    [InlineData("R's parent", false)]
    public async Task A_planted_core_worktree_at_the_cwd_is_refused_as_a_moved_rootAsync(string worktree, bool withState)
    {
        (string repo, string sub, _, _) = await TaskRootLinkTests.PlantAsync(_dirs, withState, fifo: false);
        string moved = worktree is "/" ? "/" : Path.GetDirectoryName(repo)!;
        Assert.False(Path.Exists(Path.Combine(moved, ".lean-worker")), "the moved root has launcher state");
        await TaskRootTests.GitAsync(sub, "config", "core.worktree", moved);
        Assert.Equal(moved, await RepoToken.RootAsync(sub));

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await Workspace.ResolveRelativeAsync(Relative, sub));
        LaunchException direct = Assert.Throws<LaunchException>(() => NestedRepo.RefuseMovedRoot("--x", sub, moved));

        Assert.Equal(MovedRoot(Flag, sub, moved, sub), ex.Message);
        Assert.Equal(MovedRoot("--x", sub, moved, sub), direct.Message);
    }

    /// <summary>
    /// The plant <c>R/a/.git</c> between R and the cwd <c>R/a/b</c> (no <c>.git</c> at the cwd): with <c>core.worktree</c>
    /// <c>/</c> or R's parent refused as a moved root naming R/a; without it git's root is R/a and the walk refuses at R
    /// (its <c>.lean-worker</c>, verdict inside).
    /// </summary>
    [Theory]
    [InlineData("/")]
    [InlineData("R's parent")]
    [InlineData("none")]
    public async Task A_plant_between_R_and_the_cwd_is_refused_moved_or_notAsync(string worktree)
    {
        string repo = await RepoAsync();
        _ = Directory.CreateDirectory(Path.Combine(repo, ".lean-worker"));
        string a = Directory.CreateDirectory(Path.Combine(repo, "a")).FullName;
        string b = Directory.CreateDirectory(Path.Combine(a, "b")).FullName;
        _ = TaskRootTests.TaskIn(b, ".lean-worker", "inbox", "x");
        if (worktree is "none")
        {
            await TaskRootTests.GitAsync(a, "init", "-b", "main");
        }
        else
        {
            await PlantWorktreeAsync(a, worktree is "/" ? "/" : Path.GetDirectoryName(repo)!);
        }

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await Workspace.ResolveRelativeAsync(Relative, b));

        string expected = worktree switch
        {
            "/" => MovedRoot(Flag, b, "/", a),
            "R's parent" => MovedRoot(Flag, b, Path.GetDirectoryName(repo)!, a),
            _ => TaskRootLinkTests.NestedRefusal(Flag, a, repo, TaskRootLinkTests.RelativeWhy),
        };
        Assert.Equal(expected, ex.Message);
    }

    /// <summary>
    /// The walk itself: a nested repository <c>R/a/b</c> below a plant <c>R/a/.git</c> whose <c>core.worktree</c> is
    /// <c>/</c> or R's parent: the walk reaches R on the file system whatever git says at R/a and refuses there, both
    /// directly and for a relative path from R/a/b (whose own root passes the moved-root check). A plain plant without
    /// launcher state in an R without one refuses nothing.
    /// </summary>
    [Theory]
    [InlineData("/")]
    [InlineData("R's parent")]
    [InlineData("a plain plant, no state in R")]
    public async Task The_walk_reaches_R_whatever_git_says_at_a_plant_belowAsync(string worktree)
    {
        string repo = await RepoAsync();
        if (worktree is not "a plain plant, no state in R")
        {
            _ = Directory.CreateDirectory(Path.Combine(repo, ".lean-worker"));
        }

        string a = Directory.CreateDirectory(Path.Combine(repo, "a")).FullName;
        if (worktree is "a plain plant, no state in R")
        {
            await TaskRootTests.GitAsync(a, "init", "-b", "main");
        }
        else
        {
            await PlantWorktreeAsync(a, worktree is "/" ? "/" : Path.GetDirectoryName(repo)!);
        }

        string b = Directory.CreateDirectory(Path.Combine(a, "b")).FullName;
        await TaskRootTests.GitAsync(b, "init", "-b", "main");
        _ = TaskRootTests.TaskIn(b, ".lean-worker", "inbox", "x");
        Assert.Equal(b, await RepoToken.RootAsync(b));

        if (worktree is "a plain plant, no state in R")
        {
            await NestedRepo.CheckEnclosingAsync(b, stopAt: null, "--x", "do y");
            Assert.Equal(Relative, await Workspace.ResolveRelativeAsync(Relative, b));
            return;
        }

        LaunchException direct = await Assert.ThrowsAsync<LaunchException>(async () => await NestedRepo.CheckEnclosingAsync(b, stopAt: null, "--x", "do y"));
        LaunchException relative = await Assert.ThrowsAsync<LaunchException>(async () => await Workspace.ResolveRelativeAsync(Relative, b));

        Assert.Equal(TaskRootLinkTests.NestedRefusal("--x", b, repo, "do y"), direct.Message);
        Assert.Equal(TaskRootLinkTests.NestedRefusal(Flag, b, repo, TaskRootLinkTests.RelativeWhy), relative.Message);
    }

    // ---- 3: the kinds of a .lean-worker entry ----

    /// <summary>
    /// R's <c>.lean-worker</c> a file, a link to a folder, a dangling link or a FIFO: taken as launcher state, probed,
    /// the refusal naming what it is.
    /// </summary>
    [Theory]
    [InlineData("a file")]
    [InlineData("a link to a folder")]
    [InlineData("a dangling link")]
    [InlineData("a FIFO")]
    public async Task A_lean_worker_entry_of_any_kind_above_the_repository_is_probed_and_namedAsync(string kind)
    {
        (string repo, string sub, _, _) = await TaskRootLinkTests.PlantAsync(_dirs, withState: false, fifo: false);
        string named = await StateEntryAsync(_dirs, repo, kind);

        LaunchException relative = await Assert.ThrowsAsync<LaunchException>(async () => await Workspace.ResolveRelativeAsync(Relative, sub));
        LaunchException direct = await Assert.ThrowsAsync<LaunchException>(async () => await NestedRepo.CheckEnclosingAsync(sub, stopAt: null, "--x", "do y"));

        Assert.Equal(Nested(Flag, sub, "the working tree " + repo, named, TaskRootLinkTests.RelativeWhy), relative.Message);
        Assert.Equal(Nested("--x", sub, "the working tree " + repo, named, "do y"), direct.Message);
    }

    /// <summary>
    /// The lstat the walk judges an entry by (<see cref="GitPlaces.EntryKind"/>) throws when the name cannot be examined
    /// (its folder not searchable), which <see cref="NestedRepo"/> turns into a refusal; a missing name is null. (A folder
    /// on the walk is an ancestor of a path that was resolved, so it is searchable: the refusal itself is not reachable
    /// through the walk without root.)
    /// </summary>
    [Fact]
    public void An_entry_that_cannot_be_examined_throws_instead_of_counting_as_none()
    {
        Assert.SkipWhen(Environment.IsPrivilegedProcess, "running as root: chmod 000 does not stop a privileged process");
        string locked = Directory.CreateDirectory(Path.Combine(Plain("lw-trw-locked"), "locked")).FullName;
        _ = Directory.CreateDirectory(Path.Combine(locked, ".lean-worker"));
        Assert.Null(GitPlaces.EntryKind(Path.Combine(Path.GetDirectoryName(locked)!, ".lean-worker")));
        File.SetUnixFileMode(locked, UnixFileMode.None);
        try
        {
            Exception? ex = Record.Exception(() => GitPlaces.EntryKind(Path.Combine(locked, ".lean-worker")));
            Assert.True(ex is IOException or UnauthorizedAccessException, "not refused: " + (ex?.GetType().Name ?? "no exception"));
        }
        finally
        {
            File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    /// <summary>
    /// An empty real <c>.git</c> folder at the cwd is no entry (git skips it too): git's root R passes the moved-root
    /// check and the relative path resolves.
    /// </summary>
    [Fact]
    public async Task An_empty_git_folder_at_the_cwd_is_no_entry_and_the_root_git_gives_passesAsync()
    {
        string repo = await RepoAsync();
        string sub = Directory.CreateDirectory(Path.Combine(repo, "sub")).FullName;
        _ = Directory.CreateDirectory(Path.Combine(sub, ".git"));
        _ = TaskRootTests.TaskIn(sub, "x");
        Assert.Equal(repo, await RepoToken.RootAsync(sub));

        NestedRepo.RefuseMovedRoot("--x", sub, repo);
        Assert.Equal("x/task.md", await Workspace.ResolveRelativeAsync("x/task.md", sub));
    }

    // ---- 4: a dotfiles-style parent ----

    /// <summary>
    /// A repository above (a dotfiles repository in the home folder) or a plain folder with a stray <c>HEAD</c>, neither with
    /// a <c>.lean-worker</c> entry: not probed, nothing refused.
    /// </summary>
    [Theory]
    [InlineData("a repository")]
    [InlineData("a stray HEAD")]
    public async Task A_parent_without_a_lean_worker_entry_refuses_nothingAsync(string parentIs)
    {
        string parent = Plain("lw-trw-home");
        if (parentIs is "a repository")
        {
            await TaskRootTests.GitAsync(parent, "init", "-b", "main");
            Assert.Equal(parent, await RepoToken.RootAsync(parent));
        }
        else
        {
            await TaskRootTests.BreakAsync(parent, "a stray HEAD");
        }

        string w = await ContinueFromTrustTests.NewRepoAsync(parent);
        _ = TaskRootTests.TaskIn(w, "x");

        await NestedRepo.CheckEnclosingAsync(w, stopAt: null, "--x", "do y");
        Assert.Equal("x/task.md", await Workspace.ResolveRelativeAsync("x/task.md", w));
    }

    // ---- 5: an unknown verdict of an ancestor with an entry ----

    /// <summary>
    /// The parent has a <c>.lean-worker</c> folder and git cannot judge it (a corrupt config, a broken <c>gitdir:</c> file;
    /// a stray <c>HEAD</c>: <see cref="TaskRootLinkTests"/>): refused with the unknown-verdict message naming it.
    /// </summary>
    [Theory]
    [InlineData("a corrupt config")]
    [InlineData("a broken gitdir: file")]
    public async Task An_unknown_verdict_of_an_ancestor_with_launcher_state_is_refused_naming_itAsync(string how)
    {
        string parent = Plain("lw-trw-p");
        await TaskRootTests.BreakAsync(parent, how);
        _ = Directory.CreateDirectory(Path.Combine(parent, ".lean-worker"));
        string w = await ContinueFromTrustTests.NewRepoAsync(parent);
        _ = TaskRootTests.TaskIn(w, "x");

        LaunchException relative = await Assert.ThrowsAsync<LaunchException>(async () => await Workspace.ResolveRelativeAsync("x/task.md", w));
        LaunchException direct = await Assert.ThrowsAsync<LaunchException>(async () => await NestedRepo.CheckEnclosingAsync(w, stopAt: null, "--x", "do y"));

        Assert.Equal(Unknown("the relative path x/task.md", parent, w), relative.Message);
        Assert.Equal(Unknown("--x", parent, w), direct.Message);
    }

    // ---- 6: row 2 ----

    /// <summary>
    /// Row 2 (the absolute task <c>W/.../sub/.lean-worker/inbox/x</c>, the cwd W): the bound is inclusive, W's own entry of
    /// any kind is probed and named; a plain folder between W and the nested root with a <c>.lean-worker</c> folder is
    /// probed too (it lies in W's tree; git's root of it is W).
    /// </summary>
    [Theory]
    [InlineData("W", "a file")]
    [InlineData("W", "a dangling link")]
    [InlineData("a plain folder in W", "a folder")]
    public async Task Row_two_probes_W_itself_and_every_folder_up_to_itAsync(string where, string kind)
    {
        string w = await RepoAsync();
        string holder = where is "W" ? w : Directory.CreateDirectory(Path.Combine(w, "m")).FullName;
        string named = await StateEntryAsync(_dirs, holder, kind);
        string sub = Directory.CreateDirectory(Path.Combine(holder, "sub")).FullName;
        await TaskRootTests.GitAsync(sub, "init", "-b", "main");
        string taskDir = TaskRootTests.TaskIn(sub, ".lean-worker", "inbox", "x");

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await Workspace.PlaceTaskAsync(taskDir, runsRoot: null, w));

        string tree = where is "W" ? "the working tree " + w : "the folder " + holder + " (git's root of it: " + w + ")";
        Assert.Equal(Nested("--task", sub, tree, named, TaskRootLinkTests.RowTwoWhy), ex.Message);
    }

    /// <summary>
    /// Row 2 never goes above W: W's parent has a <c>.lean-worker</c> folder and a stray <c>HEAD</c> (an unknown verdict if it
    /// were probed), W none: the nested root inside W is placed.
    /// </summary>
    [Fact]
    public async Task Row_two_never_looks_above_WAsync()
    {
        string parent = Plain("lw-trw-p");
        await TaskRootTests.BreakAsync(parent, "a stray HEAD");
        _ = Directory.CreateDirectory(Path.Combine(parent, ".lean-worker"));
        string w = await ContinueFromTrustTests.NewRepoAsync(parent);
        string sub = Directory.CreateDirectory(Path.Combine(w, "sub")).FullName;
        await TaskRootTests.GitAsync(sub, "init", "-b", "main");
        string taskDir = TaskRootTests.TaskIn(sub, ".lean-worker", "inbox", "x");

        Assert.Equal(new Workspace.TaskPlace(sub, taskDir, sub), await Workspace.PlaceTaskAsync(taskDir, runsRoot: null, w));
        await NestedRepo.CheckEnclosingAsync(sub, w, "--x", "do y");
        LaunchException above = await Assert.ThrowsAsync<LaunchException>(async () => await NestedRepo.CheckEnclosingAsync(sub, stopAt: null, "--x", "do y"));
        Assert.Equal(Unknown("--x", parent, sub), above.Message);
    }

    /// <summary>
    /// Row 2's marker scan: a plant at the anchor's holder (<c>W/sub/.git</c>) whose <c>core.worktree</c> is W holds the
    /// task, so the floor is W and the plant's <c>.git</c> on the task path is refused (<see cref="RootRule.MarkerBelow"/>);
    /// one whose <c>core.worktree</c> is a folder that does not hold the task is placed there (the listed route: the floor
    /// falls back to the holder, the plant at the floor is not scanned).
    /// </summary>
    [Theory]
    [InlineData("W")]
    [InlineData("a folder outside")]
    public async Task Row_two_refuses_a_plant_at_the_holder_whose_core_worktree_holds_the_taskAsync(string worktree)
    {
        string w = await RepoAsync();
        string sub = Directory.CreateDirectory(Path.Combine(w, "sub")).FullName;
        string moved = worktree is "W" ? w : Plain("lw-trw-out");
        await PlantWorktreeAsync(sub, moved);
        string taskDir = TaskRootTests.TaskIn(sub, ".lean-worker", "inbox", "x");
        Assert.Equal(moved, await RepoToken.RootAsync(sub));

        if (worktree is "a folder outside")
        {
            Assert.Equal(new Workspace.TaskPlace(moved, taskDir, sub), await Workspace.PlaceTaskAsync(taskDir, runsRoot: null, w));
            return;
        }

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await Workspace.PlaceTaskAsync(taskDir, runsRoot: null, w));

        Assert.Equal(TaskRootTests.MarkerRefusal(taskDir, w, w, Path.Combine(sub, ".git")), ex.Message);
    }
}
