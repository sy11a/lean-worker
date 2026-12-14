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
// #376 fix round 1 (M1): the first two rows place the task by its absolute path AS WRITTEN (no link resolved) against the
// known runs roots (their listed and their real forms) and the folders named .lean-worker on it; only a written path in no
// launcher state is placed again by its real path (the rows above, then git's root). On a written path in launcher state a
// symbolic link followed below the runs root (or the .lean-worker anchor) refuses, naming it; the runs root (anchor) itself
// may be a link only while it stays inside the folder that owns (holds) it: the real path must lie under that folder's
// real path, and the markers are scanned along the real path. Row 2's root, when git found it strictly inside the
// launcher's own workspace, is refused when that workspace or any folder between them has a .lean-worker entry (NestedRepo,
// fix round 3: every folder on the file system; its own marker is the floor, so the floor cannot judge it). (M2, fix round 2: no worktree or gitlink is proof, a worker can
// forge either) A relative path is refused when the cwd's repository lies inside an enclosing working tree with a
// .lean-worker, and when it names a file under the cwd and another under the cwd's git root. (n1) In the first two rows
// the task file itself must not be a symbolic link: the task text comes from the folder that was placed.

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
    /// not exist, or a git marker lies on its path below the floor. <paramref name="taskName"/> is the task file's name in
    /// that folder. #120: <paramref name="workspaceRoot"/> is the workspace the launch runs in (an explicit
    /// <c>--workspace</c>; null: git's verdict over <paramref name="cwd"/>, as before), and with
    /// <paramref name="refuseOutsideWorkspace"/> a task whose placed root lies outside that workspace refuses,
    /// naming the task file and both roots — the workspace follows the launcher's working directory, never
    /// silently the task file's tree.
    /// </summary>
    internal static async Task<TaskPlace> PlaceTaskAsync(string taskDir, string? runsRoot, string cwd, string taskName = ContinueFrom.TaskFile,
        string? workspaceRoot = null, bool refuseOutsideWorkspace = false)
    {
        ArgumentNullException.ThrowIfNull(taskDir);
        string workspace = workspaceRoot ?? await RootRule.GitRootAsync(cwd, cwd, Unknown("the launcher's working directory", cwd)).ConfigureAwait(false);
        string written = Path.TrimEndingDirectorySeparator(Path.GetFullPath(taskDir));
        string real = ResolvedPath.Of(written);
        if (!Directory.Exists(real))
        {
            throw new LaunchException($"task file not found: {ContextLine.Escape(Path.Combine(taskDir, "task.md"))} (its folder {ContextLine.Escape(real)} does not exist)");
        }

        IReadOnlyList<(string Root, string Owner)> owners = await ContinueFrom.RunsRootOwnersAsync(runsRoot, cwd, workspace).ConfigureAwait(false);
        TaskPlace placed = await InStateAsync(written, real, owners, cwd, workspace).ConfigureAwait(false)
            ?? (string.Equals(written, real, StringComparison.Ordinal) ? null : await InStateAsync(real, real, owners, cwd, workspace).ConfigureAwait(false))
            ?? new TaskPlace(await RootRule.GitRootAsync(real, cwd, Unknown("the task's folder", real)).ConfigureAwait(false), real, Floor: null);
        if (refuseOutsideWorkspace)
        {
            RefuseOutsideWorkspace(taskDir, placed, workspace, taskName, requireStatePlacement: workspaceRoot is null);
        }

        return CheckTask(taskDir, placed, taskName);
    }

    /// <summary>
    /// #120: a task placed in launcher state (a runs root it sits in, <see cref="TaskPlace.Floor"/>) that lies
    /// outside the workspace the launch runs in (<paramref name="workspace"/>: the cwd's git root, or the
    /// <c>--workspace</c> override) is refused, naming the task file and both roots: the workspace follows the
    /// launcher's working directory, so a launch meant for one checkout cannot silently run in another tree's
    /// launcher state — the operator's task would be read, recorded and worked on there. With the
    /// <c>--workspace</c> override every placement must lie in it, a state placement or not. A task outside
    /// launcher state keeps git's root of its own folder (and the below-workspace scan its behaviour, #380).
    /// The task's tree itself is the way out: launch from it, or pass <c>--workspace</c> pointing at it.
    /// <paramref name="taskName"/> is the task file's name as the caller gave it (<c>--task</c>), and the
    /// refusal names that file, not the default task.md.
    /// </summary>
    private static void RefuseOutsideWorkspace(string taskDir, TaskPlace placed, string workspace, string taskName, bool requireStatePlacement)
    {
        if (requireStatePlacement && placed.Floor is null)
        {
            return;
        }

        string realRoot = RootRule.Real(placed.Root) ?? placed.Root;
        string realWorkspace = RootRule.Real(workspace) ?? workspace;
        if (ResolvedPath.IsAtOrUnder(realRoot, realWorkspace))
        {
            return;
        }

        throw new LaunchException(
            $"--task: the task file {ContextLine.Escape(Path.Combine(taskDir, taskName))} lives in {ContextLine.Escape(placed.Root)}, outside the workspace " +
            $"{ContextLine.Escape(workspace)} the launch would run in (#120: the workspace follows the launcher's working directory, so the worker does not silently run in " +
            $"the task file's tree); launch from {ContextLine.Escape(placed.Root)}, or pass --workspace {ContextLine.Escape(placed.Root)} to run there on purpose");
    }

    /// <summary>
    /// #376 fix round 1: the task placed by <paramref name="path"/> (as written, or its real path <paramref name="real"/>)
    /// in launcher state: <see cref="InOwnRunsRoot"/>, else <see cref="UnderStateAsync"/>; null when no launcher state lies
    /// on <paramref name="path"/>.
    /// </summary>
    private static async Task<TaskPlace?> InStateAsync(string path, string real, IReadOnlyList<(string Root, string Owner)> owners, string cwd, string workspace) =>
        InOwnRunsRoot(path, real, owners) ?? await UnderStateAsync(path, real, owners, cwd, workspace).ConfigureAwait(false);

    /// <summary>
    /// #376: the checks of a placed task (round 1 after <see cref="PlaceTaskAsync"/>, every later gate round on round 1's
    /// <paramref name="placed"/>): the task's folder still resolves to the real path it was placed at, and no git marker
    /// lies in a folder from just below <see cref="TaskPlace.Floor"/> down to and including it. For a task placed in launcher
    /// state (a floor), the task file <paramref name="taskName"/> in that folder must not be a symbolic link (#376 n1). Returns
    /// <paramref name="placed"/>; else a <see cref="LaunchException"/> (exit 2).
    /// </summary>
    internal static TaskPlace CheckTask(string taskDir, TaskPlace placed, string taskName = ContinueFrom.TaskFile)
    {
        ArgumentNullException.ThrowIfNull(placed);
        RootRule.Recheck("--task: the task's folder", placed.Folder, ResolvedPath.Of(Path.GetFullPath(taskDir)), placed.Floor, placed.Root,
                         " (#376: the workspace root was placed for the folder round 1 found); look at it and launch again",
                         "#376: git would take that folder for a repository, and the launch would read the profiles and gates beside it");
        string file = Path.Combine(placed.Folder, taskName);
        if (placed.Floor is not null && new FileInfo(file).LinkTarget is { } target)
        {
            throw new LaunchException($"--task: the task file {ContextLine.Escape(file)} is a symbolic link (to {ContextLine.Escape(target)}) (#376: the task text must " +
                                      "come from the folder that was placed in launcher state); put the task text itself there and launch again");
        }

        return placed;
    }

    /// <summary>
    /// The task placed in a runs root known from the cwd (<paramref name="owners"/>) that holds <paramref name="path"/>
    /// (in its listed or its real form, <see cref="RootRule.Holding"/>) and lies in the workspace owning it (the launcher's
    /// own, or a worktree for its .lean-worker): that workspace, markers refused from just below it; null when none does.
    /// A link followed below the runs root refuses; so does a runs root that lies in its owner as written but leads out of
    /// it (its real path outside the owner's). A runs root outside its owner as written is <see cref="UnderStateAsync"/>'s.
    /// </summary>
    private static TaskPlace? InOwnRunsRoot(string path, string real, IReadOnlyList<(string Root, string Owner)> owners)
    {
        foreach ((string root, string owner) in owners)
        {
            if (RootRule.Holding(path, root) is not { } form)
            {
                continue;
            }

            RootRule.RefuseLinkBelow("--task", path, form);
            string realOwner = RootRule.Real(owner) ?? throw Unresolved(owner);
            if (RootRule.Real(form) is { } realRoot && ResolvedPath.IsAtOrUnder(realRoot, realOwner) && ResolvedPath.IsAtOrUnder(real, realOwner))
            {
                return new TaskPlace(owner, real, realOwner);
            }

            if (RootRule.Holding(Path.GetFullPath(root), owner) is not null)
            {
                throw new LaunchException($"--task: the runs root {ContextLine.Escape(Path.GetFullPath(root))} lies in its workspace {ContextLine.Escape(owner)} but leads out of it, to " +
                                          $"{ContextLine.Escape(real)} (#376: a link there would move the workspace root to wherever it leads); look at it and launch again");
            }
        }

        return null;
    }

    /// <summary>
    /// The task placed under launcher state that is not its own workspace's: the innermost of a folder named
    /// <c>.lean-worker</c> on <paramref name="path"/> and a known runs root holding it (one outside its owner). A link
    /// followed below that anchor refuses, and so does a real path outside the folder holding the anchor (the anchor a link
    /// that leads out of it). The root is git's root of that folder (#243's verdict; the cwd really outside git); markers
    /// are refused from just below the root when it holds the task, else from just below that folder. A root git found
    /// strictly inside the launcher's own <paramref name="workspace"/> is refused when that workspace or any folder
    /// between them has a <c>.lean-worker</c> entry and lies in a working tree (<see cref="NestedRepo.CheckEnclosingAsync"/>,
    /// every folder on the file system, fix round 3). Null when no such anchor lies
    /// on the path.
    /// </summary>
    private static async Task<TaskPlace?> UnderStateAsync(string path, string real, IReadOnlyList<(string Root, string Owner)> owners, string cwd, string workspace)
    {
        List<string> anchors = [];
        for (string? dir = path; dir is not null; dir = Path.GetDirectoryName(dir))
        {
            if (string.Equals(Path.GetFileName(dir), StateFolder, StringComparison.Ordinal))
            {
                anchors.Add(dir);
            }
        }

        anchors.AddRange(owners.Select(o => RootRule.Holding(path, o.Root)).OfType<string>());
        if (anchors.Count is 0)
        {
            return null;
        }

        string anchor = anchors.MaxBy(a => a.Length)!;
        RootRule.RefuseLinkBelow("--task", path, anchor);
        string holder = Path.GetDirectoryName(anchor) ?? anchor;
        string parent = RootRule.Real(holder) ?? throw Unresolved(holder);
        if (!ResolvedPath.IsAtOrUnder(real, parent))
        {
            throw new LaunchException($"--task: the launcher state {ContextLine.Escape(anchor)} leads out of the folder holding it, {ContextLine.Escape(parent)}, to " +
                                      $"{ContextLine.Escape(real)} (#376: a link there would move the workspace root to wherever it leads); look at it and launch again");
        }

        string root = await RootRule.GitRootAsync(parent, cwd, Unknown("the folder holding the task's launcher state", parent)).ConfigureAwait(false);
        string floor = RootRule.Floor(real, root, parent) ?? throw Unresolved(root);
        if (ContinueFrom.SamePath(floor, root) && RootRule.Real(workspace) is { } own && ResolvedPath.IsAtOrUnder(floor, own) && !ContinueFrom.SamePath(floor, own))
        {
            // #376: the root's own marker lies at the floor, where the scan does not look: compared with the launcher's
            // workspace instead (fix round 2: refused whenever a tree up to that workspace has a .lean-worker).
            await NestedRepo.CheckEnclosingAsync(root, workspace, "--task",
                "if that nested checkout's launcher state is meant, start the launcher inside the nested checkout with the task's absolute path").ConfigureAwait(false);
        }

        return new TaskPlace(root, real, floor);
    }

    private static LaunchException Unresolved(string root) =>
        new($"--task: the workspace root {ContextLine.Escape(root)} cannot be resolved (#376); look at it and launch again");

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
    /// The launch's worktree key (Z30): the explicit <paramref name="explicitKey"/> (its character rule was
    /// checked when the options were read), else the scope the task declares — a <c>scope:</c> line's token in
    /// the task's text, the one declaration the backlog adapter reads too — held to the key's character rule
    /// (I1's; a declared token that fails it refuses, exit 2), else null: the worktree policy's default
    /// applies. A train is declared by its key and by nothing else (Z32); nothing is inferred here.
    /// </summary>
    internal static string? Key(string? explicitKey, string? taskText)
    {
        if (explicitKey is not null)
        {
            return explicitKey;
        }

        string? declared = WorktreeTrain.DeclaredScope(taskText);
        if (declared is null || WorktreeTrain.ValidKey(declared))
        {
            return declared;
        }

        throw new LaunchException($"the task declares scope \"{ContextLine.Escape(declared)}\", which is not a worktree key (a key is <repo> or "
            + "<repo>/<name>, each part 1 to 64 characters of A-Z, a-z, 0-9 and ._-); name the key with --worktree-key or fix the task's scope line (Z30)");
    }

    /// <summary>
    /// The keyed worktree of a train (Z30-Z35): the claim is taken first — one run on the key at a time (Z31),
    /// a busy key refuses (exit 2) before anything of the train is touched — then a failed predecessor's hold
    /// is checked (<c>--after</c>, Z34), and only then the worktree: created from the base on first use and
    /// reused after. A later gate round keeps round 1's claim (held on <paramref name="o"/>) and reuses the
    /// worktree it created. The base is <paramref name="baseRef"/> when given (--worktree-base), else the
    /// repository's <c>worktree.base</c> as the caller resolved it, else the default branch.
    /// </summary>
    internal static async Task<WorktreeRun> KeyedWorktreeAsync(Options o, string repoRoot, string key, string? baseRef, string setup, bool reuse)
    {
        if (o.TrainClaim is null)
        {
            await WorktreeTrain.ClaimAsync(o, repoRoot, key, o.AfterRun).ConfigureAwait(false);
        }

        return await WorktreeTrain.WorktreeAsync(repoRoot, key, baseRef, setup, reuse).ConfigureAwait(false);
    }

    /// <summary>
    /// Releases the train's claim when the run ends (Z31): the run's end is recorded in the claim's state
    /// while the claim is still held — the last run on the key and the status it ended in (Z34; a launch with
    /// no run dir has no run to record, and the claim's state stays as it was; an unstated status is an
    /// error) — then the claim's stream is disposed and the flock with it. Never throws: a state that cannot
    /// be written is a line on the error stream, and the next launch on the key reads what the file holds.
    /// </summary>
    internal static async Task ReleaseClaimAsync(Options o, string? key, string worktreePath, string branch, string runDir, string status)
    {
        FileStream? claim = o.TrainClaim;
        if (claim is null)
        {
            return;
        }

        o.TrainClaim = null;
        try
        {
            if (runDir.Length > 0 && key is not null)
            {
                string ended = status.Length > 0 ? status : "error";
                await WorktreeTrain.WriteStateAsync(claim, new WorktreeTrain.State(key, worktreePath, branch, runDir, ended)).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            await Console.Error.WriteLineAsync($"worktree: the train's state could not be written: {EvidenceBlock.OneLine(ex.Message)}").ConfigureAwait(false);
        }

        try
        {
            await claim.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            // The flock dies with the process at the latest; nothing else is released here.
        }
    }

    /// <summary>
    /// A relative task / continue-from path that does not exist under <paramref name="cwd"/> is
    /// retried against the git working tree containing it, so a repo-root-relative
    /// <c>.lean-worker/inbox/.../task.md</c> resolves from any subdirectory of the checkout.
    /// Returns the input unchanged when nothing matches, so the caller's own not-found error names
    /// exactly what was given.
    /// #376: in a working tree, a relative path is refused (exit 2) when that tree lies inside an enclosing working tree
    /// with a .lean-worker, whatever links it (M2, <see cref="NestedRepo.CheckEnclosingAsync"/>; an absolute path is never
    /// checked), when git's root of the cwd is not the nearest folder with a .git at or above it (fix round 3, a planted
    /// core.worktree: <see cref="NestedRepo.RefuseMovedRoot"/>), and when it names a file or folder both under the cwd and under the git root
    /// that are not the same (outside finding 1: a planted copy under a subfolder would replace the task text).
    /// </summary>
    public static async Task<string> ResolveRelativeAsync(string path, string cwd)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (Path.IsPathFullyQualified(path))
        {
            return path;
        }

        string here = Path.GetFullPath(path, cwd);
        bool found = File.Exists(here) || Directory.Exists(here);
        string? root = await RepoToken.RootAsync(cwd).ConfigureAwait(false);
        if (root is null)
        {
            return path;
        }

        string shown = ContextLine.Escape(path);
        NestedRepo.RefuseMovedRoot($"the relative path {shown}", cwd, root);
        await NestedRepo.CheckEnclosingAsync(root, stopAt: null, $"the relative path {shown}",
            "give the path absolute if the nested checkout is meant; else look at it and launch from the enclosing working tree").ConfigureAwait(false);
        string candidate = Path.Combine(root, path);
        bool there = File.Exists(candidate) || Directory.Exists(candidate);
        if (found && there && !ContinueFrom.SamePath(ResolvedPath.Of(here), ResolvedPath.Of(Path.GetFullPath(candidate))))
        {
            throw new LaunchException($"the relative path {shown} names {ContextLine.Escape(here)} under the working directory and {ContextLine.Escape(Path.GetFullPath(candidate))} " +
                                      "under its git root (#376: a copy planted under a subfolder would replace the one meant); give the path absolute, or launch from the git root");
        }

        return !found && there ? candidate : path;
    }
}
