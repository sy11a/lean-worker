// The workspace root: where the worker (and the gate) run, anchored on the task's own location
// instead of the directory the launcher was started in. A delegating session hand-types the
// launcher command; a wrong working directory (a typo'd cd, a konsole that fell back to $HOME on a
// missing --workdir) must not silently become the worker's project directory — opencode reads it
// from PWD — or the anchor the write scope is resolved against.
//
// With --worktree the workspace is a worktree of the repository instead of the repository itself:
// the launcher creates it, copies the setup into it and removes it again when the run leaves it
// empty. The run's own bookkeeping (the run directory, the ledger) stays in the repository the
// launcher was called in.

namespace LeanWorker;

// #376: the root of a --task launch is never git's nearest root of the task's folder when that folder lies in launcher
// state (a `.git` a worker leaves in .lean-worker/, .lean-worker/inbox/ or the task's folder would make that folder the
// root, with the profiles and gates beside it). Placed by RootRule, the rule a continued run is placed by (#373):
// - in a runs root known from the cwd (ContinueFrom.RunsRootOwnersAsync) that lies in the workspace owning it (the
//   launcher's own workspace W, git's root of the cwd under #243's verdict; a worktree for its own .lean-worker): that
//   workspace, every git marker from just below it down to the task's folder refused;
// - else under a folder named .lean-worker or a known runs root lying outside its owner (the innermost such anchor):
//   git's root of the anchor's parent (#243's verdict; the cwd really outside git), every marker from just below that
//   root (or below the anchor's parent when the root does not hold the task) down to the task's folder refused;
// - else (no launcher state on the path): git's root of the task's folder (#243's verdict; the cwd really outside git).
// An unknown verdict refuses (exit 2). A later gate round keeps round 1's root and checks again (Options.TaskWorkspaceAsync).

internal static class Workspace
{
    /// <summary>
    /// #376: where a <c>--task</c> launch was placed: its workspace root (<c>Root</c>), the real path of the task's
    /// folder (<c>Folder</c>), and the folder below which, down to the task's folder, no git marker may lie
    /// (<c>Floor</c>; null for a task with no launcher state on its path, whose root git found).
    /// </summary>
    internal sealed record TaskPlace(string Root, string Folder, string? Floor);

    /// <summary>
    /// The name of the launcher's state folder (the default runs root).
    /// </summary>
    private const string StateFolder = ".lean-worker";

    /// <summary>
    /// The workspace root of a task in <paramref name="anchorDir"/> launched from <paramref name="cwd"/> with the default
    /// runs root (<see cref="PlaceTaskAsync"/>). A task outside any tree and outside launcher state keeps the cwd
    /// bit-for-bit; a task in a working tree outside launcher state anchors on that tree's root, so the workspace follows
    /// the work, never the shell the launcher was typed into (a relative <c>--write-scope</c> is "relative to the git
    /// root").
    /// </summary>
    public static async Task<string> ResolveAsync(string anchorDir, string cwd)
    {
        TaskPlace placed = await PlaceTaskAsync(anchorDir, runsRoot: null, cwd).ConfigureAwait(false);
        return placed.Root;
    }

    /// <summary>
    /// #376: places a task whose folder is <paramref name="taskDir"/> (the class rule) and checks it
    /// (<see cref="CheckTask"/>); a <see cref="LaunchException"/> (exit 2) when git's verdict is unknown, the folder does
    /// not exist, or a git marker lies on its path below the floor.
    /// </summary>
    internal static async Task<TaskPlace> PlaceTaskAsync(string taskDir, string? runsRoot, string cwd)
    {
        ArgumentNullException.ThrowIfNull(taskDir);
        string workspace = await RootRule.GitRootAsync(cwd, cwd, Unknown("the launcher's working directory", cwd)).ConfigureAwait(false);
        string real = ResolvedPath.Of(Path.GetFullPath(taskDir));
        if (!Directory.Exists(real))
        {
            throw new LaunchException($"task file not found: {ContextLine.Escape(Path.Combine(taskDir, "task.md"))} (its folder {ContextLine.Escape(real)} does not exist)");
        }

        TaskPlace placed = await InOwnRunsRootAsync(real, runsRoot, cwd, workspace).ConfigureAwait(false)
            ?? await UnderStateAsync(real, runsRoot, cwd, workspace).ConfigureAwait(false)
            ?? new TaskPlace(await RootRule.GitRootAsync(real, cwd, Unknown("the task's folder", real)).ConfigureAwait(false), real, Floor: null);
        return CheckTask(taskDir, placed);
    }

    /// <summary>
    /// #376: the checks of a placed task (round 1 after <see cref="PlaceTaskAsync"/>, every later gate round on round 1's
    /// <paramref name="placed"/>): the task's folder still resolves to the real path it was placed at, and no git marker
    /// lies in a folder from just below <see cref="TaskPlace.Floor"/> down to and including it. Returns
    /// <paramref name="placed"/>; else a <see cref="LaunchException"/> (exit 2).
    /// </summary>
    internal static TaskPlace CheckTask(string taskDir, TaskPlace placed)
    {
        ArgumentNullException.ThrowIfNull(placed);
        string shown = ContextLine.Escape(placed.Folder);
        string real = ResolvedPath.Of(Path.GetFullPath(taskDir));
        if (!ContinueFrom.SamePath(real, placed.Folder))
        {
            throw new LaunchException($"--task: the task's folder {shown} now resolves to {ContextLine.Escape(real)} (#376: the workspace root was placed for the folder " +
                                      "round 1 found); look at it and launch again");
        }

        return placed.Floor is { } floor && RootRule.MarkerBelow(real, floor) is { } marker
            ? throw new LaunchException($"--task: the task's folder {shown} (workspace root {ContextLine.Escape(placed.Root)}) has a git marker on its path below " +
                                        $"{ContextLine.Escape(floor)}: {marker} (#376: git would take that folder for a repository, and the launch would read the " +
                                        "profiles and gates beside it); look at it, remove it, and launch again")
            : placed;
    }

    /// <summary>
    /// The task placed in a runs root known from <paramref name="cwd"/> that holds its folder and lies in the workspace
    /// owning it (the launcher's own, or a worktree for its .lean-worker): that workspace, markers refused from just below
    /// it; null when none does.
    /// </summary>
    private static async Task<TaskPlace?> InOwnRunsRootAsync(string real, string? runsRoot, string cwd, string workspace)
    {
        (string, string Owner)? found = await RootRule.OwnerAsync(runsRoot, cwd, workspace,
            (root, owner) => RootRule.Real(root) is { } realRoot && ResolvedPath.IsAtOrUnder(real, realRoot)
                             && RootRule.Real(owner) is { } realOwner && ResolvedPath.IsAtOrUnder(realRoot, realOwner)).ConfigureAwait(false);
        return found is { } owned && RootRule.Real(owned.Owner) is { } floor ? new TaskPlace(owned.Owner, real, floor) : null;
    }

    /// <summary>
    /// The task placed under launcher state that is not its own workspace's: the innermost of a folder named
    /// <c>.lean-worker</c> on its real path and a known runs root holding it (one outside its owner). The root is git's
    /// root of that anchor's parent (#243's verdict; the cwd really outside git); markers are refused from just below the
    /// root when it holds the task, else from just below the anchor's parent. Null when no such anchor lies on the path.
    /// </summary>
    private static async Task<TaskPlace?> UnderStateAsync(string real, string? runsRoot, string cwd, string workspace)
    {
        List<string> anchors = [];
        for (string? dir = real; dir is not null; dir = Path.GetDirectoryName(dir))
        {
            if (string.Equals(Path.GetFileName(dir), StateFolder, StringComparison.Ordinal))
            {
                anchors.Add(dir);
            }
        }

        foreach ((string known, _) in await ContinueFrom.RunsRootOwnersAsync(runsRoot, cwd, workspace).ConfigureAwait(false))
        {
            if (RootRule.Real(known) is { } realRoot && ResolvedPath.IsAtOrUnder(real, realRoot))
            {
                anchors.Add(realRoot);
            }
        }

        if (anchors.Count is 0)
        {
            return null;
        }

        string anchor = anchors.MaxBy(a => a.Length)!;
        string parent = Path.GetDirectoryName(anchor) ?? anchor;
        string root = await RootRule.GitRootAsync(parent, cwd, Unknown("the folder holding the task's launcher state", parent)).ConfigureAwait(false);
        string floor = RootRule.Floor(real, root, parent)
            ?? throw new LaunchException($"--task: the workspace root {ContextLine.Escape(root)} cannot be resolved (#376); look at it and launch again");
        return new TaskPlace(root, real, floor);
    }

    /// <summary>
    /// The refusal for an unknown verdict of git over <paramref name="what"/> at <paramref name="path"/> (#243).
    /// </summary>
    private static string Unknown(string what, string path) => RootRule.Unknown("--task", what, path, "the task's");

    /// <summary>
    /// The worktree a run owns (--worktree): created at <c>.worktrees/&lt;repository&gt;/&lt;run&gt;</c> in
    /// the parent folder of the repository, with the setup of the repository (<paramref name="setup"/>)
    /// copied into it. The worker, the write scope and the gate work in it, so it is the workspace
    /// root of the run. A later round of the gate chain reuses the worktree the first round created
    /// (<paramref name="reuse"/>).
    /// </summary>
    public static async Task<WorktreeRun> WorktreeAsync(Options o, string repoRoot, string setup, bool reuse)
    {
        (string branch, string name, string baseRef) = await WorktreeFactsAsync(o, repoRoot).ConfigureAwait(false);
        return reuse
            ? await WorktreeRun.ReuseAsync(repoRoot, branch, baseRef, name, setup).ConfigureAwait(false)
            : await WorktreeRun.CreateAsync(repoRoot, branch, baseRef, name, setup).ConfigureAwait(false);
    }

    /// <summary>
    /// The facts a worktree is built from: the branch it checks out, the name of the run (its
    /// folder is named after it) and the ref it is branched from.
    /// </summary>
    private static async Task<(string Branch, string Name, string Base)> WorktreeFactsAsync(Options o, string repoRoot)
    {
        string branch = o.Worktree ?? throw new LaunchException("--worktree needs a branch");
        string name = o.Name ?? throw new LaunchException("--worktree needs --name <name>: the worktree's folder is named after the run");
        string baseRef = await WorktreeRun.BaseRefAsync(repoRoot, o.WorktreeBase).ConfigureAwait(false);
        return (branch, name, baseRef);
    }

    /// <summary>
    /// A relative task / continue-from path that does not exist under <paramref name="cwd"/> is
    /// retried against the git working tree containing it, so a repo-root-relative
    /// <c>.lean-worker/inbox/.../task.md</c> resolves from any subdirectory of the checkout.
    /// Returns the input unchanged when nothing matches, so the caller's own not-found error names
    /// exactly what was given.
    /// </summary>
    public static async Task<string> ResolveRelativeAsync(string path, string cwd)
    {
        if (Path.IsPathFullyQualified(path) || File.Exists(path) || Directory.Exists(path))
        {
            return path;
        }

        string? root = await RepoToken.RootAsync(cwd).ConfigureAwait(false);
        if (root is null)
        {
            return path;
        }

        string candidate = Path.Combine(root, path);
        return File.Exists(candidate) || Directory.Exists(candidate) ? candidate : path;
    }
}
