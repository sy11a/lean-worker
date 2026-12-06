// #376 (M2): a repository nested inside an enclosing working tree that has launcher state. A worker can plant `R/sub/.git`
// with `R/sub/.lean-worker/profiles.json` beside it; launched from `R/sub` with a relative path, git's root of the cwd is
// then `R/sub`, and the launch would read the plant's profiles and git config. Nothing kept in R's git data proves that a
// nested checkout is real: a worker can add a worktree, write a gitlink into HEAD's tree, or leave `R/sub/.git` with a commit
// for the orchestrator's own `git add -A && git commit` to store as a gitlink (#376 fix round 2). So a nested repository is
// refused whenever a folder above it (up to a bound) that has a `.lean-worker` entry lies in a working tree.
// #376 fix round 3: no answer of git decides which folders are looked at. A planted `R/a/.git` with `core.worktree=/` (or any
// ancestor of R) made git's root of `R/a` jump past R, and the walk that went from one git root to the next never looked
// at R. The walk now goes over every ancestor folder of the nested root's real path on the file system, up to and
// including the bound (row 2: the launcher's workspace) or the file system root. An ancestor is probed only when it has an
// entry named `.lean-worker` (lstat: a folder; a symbolic link, dangling or not, or a file or anything else of that name is
// taken as launcher state too, fail closed); its #243 verdict Inside (whatever root git gives) or Unknown refuses (exit 2,
// naming the nested root and that ancestor), Outside refuses nothing and the walk goes on. An ancestor without one is not
// probed (a dotfiles repository in the home folder refuses nothing), nor is the nested root itself. A planted `.git` in an
// ancestor below R can only add a refusal: the walk reaches R whatever git says there, and R's own verdict is steered only
// by R's `.git` (the #114 watch). RefuseMovedRoot checks git's root of the cwd itself against the file system.

namespace LeanWorker;

internal static class NestedRepo
{
    private const string StateFolder = ".lean-worker";

    private const string DotGit = ".git";

    /// <summary>
    /// #376: refuses (a <see cref="LaunchException"/>, exit 2) the working tree <paramref name="inner"/> (a git root) when a
    /// folder above it, no further up than <paramref name="stopAt"/> (included; null: the file system root; a bound that is
    /// not above it: the file system root too), has a <c>.lean-worker</c> entry and lies in a working tree, or git's verdict
    /// on it is unknown (fix round 3: every ancestor on the file system, see the class). <paramref name="why"/> is what the
    /// refusal tells the operator to do instead.
    /// </summary>
    internal static async Task CheckEnclosingAsync(string inner, string? stopAt, string flag, string why)
    {
        ArgumentNullException.ThrowIfNull(inner);
        string start = RootRule.Real(inner) ?? throw new LaunchException($"{flag}: the repository {ContextLine.Escape(inner)} cannot be resolved (#376); look at it and launch again");
        string? bound = stopAt is null ? null : RootRule.Real(stopAt);
        for (string? folder = Path.GetDirectoryName(start); folder is not null; folder = Path.GetDirectoryName(folder))
        {
            if (StateEntry(flag, start, folder) is { } kind)
            {
                await ProbeAsync(flag, why, start, folder, kind).ConfigureAwait(false);
            }

            if (bound is not null && ContinueFrom.SamePath(folder, bound))
            {
                return;
            }
        }
    }

    /// <summary>
    /// What <paramref name="folder"/>'s entry named <c>.lean-worker</c> is (an lstat, never followed), as the refusal names
    /// it; null when there is none. A name that cannot be examined refuses (exit 2).
    /// </summary>
    private static string? StateEntry(string flag, string start, string folder)
    {
        string path = Path.Combine(folder, StateFolder);
        EntryType? type;
        try
        {
            type = GitPlaces.EntryKind(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new LaunchException($"{flag}: the entry {ContextLine.Escape(path)} above the repository {ContextLine.Escape(start)} cannot be examined ({ContextLine.Escape(ex.Message)}) " +
                                      "(#376: launcher state there would make the repository a nested one); look at it and launch again");
        }

        return type switch
        {
            null => null,
            EntryType.Directory => "a .lean-worker folder",
            EntryType.Symlink => "a .lean-worker symbolic link (taken as launcher state wherever it leads)",
            EntryType.Regular => "a file named .lean-worker (taken as launcher state)",
            _ => "an entry named .lean-worker (taken as launcher state)",
        };
    }

    /// <summary>
    /// #243's verdict on <paramref name="folder"/> (an ancestor of <paramref name="start"/> with a <c>.lean-worker</c>
    /// entry, <paramref name="kind"/>): Inside (whatever root git gives) or Unknown refuses (exit 2); Outside returns.
    /// </summary>
    private static async Task ProbeAsync(string flag, string why, string start, string folder, string kind)
    {
        (string? root, bool outside, _) = await RepoToken.ProbeAsync(folder).ConfigureAwait(false);
        if (root is null)
        {
            if (outside)
            {
                return;
            }

            throw new LaunchException(RootRule.Unknown(flag, "the folder above the repository", folder, "the nested repository's") +
                                      $" (#376: {ContextLine.Escape(start)} lies in it)");
        }

        string tree = RootRule.Real(root) is { } real && ContinueFrom.SamePath(real, folder)
            ? $"the working tree {ContextLine.Escape(folder)}"
            : $"the folder {ContextLine.Escape(folder)} (git's root of it: {ContextLine.Escape(root)})";
        throw new LaunchException($"{flag}: the repository {ContextLine.Escape(start)} lies inside {tree}, which has {kind} (#376: a repository planted in a subfolder " +
                                  "would become the workspace root, with its profiles and git config, and nothing in the enclosing tree's git data proves a nested " +
                                  $"checkout real); {why}");
    }

    /// <summary>
    /// #376 fix round 3: refuses (exit 2) git's root <paramref name="root"/> of <paramref name="folder"/> unless it is the
    /// nearest folder at or above <paramref name="folder"/>'s real path that has an entry named <c>.git</c> (as
    /// <see cref="GitPlaces.Entries"/> finds them: an empty <c>.git</c> folder is none, git skips it too). A planted
    /// <c>.git</c> whose config sets <c>core.worktree</c> (in it, or in the git dir a <c>gitdir:</c> file names) moves git's
    /// answer anywhere, past R or out of it, and the walk above it would then start from a folder the worker chose.
    /// </summary>
    internal static void RefuseMovedRoot(string flag, string folder, string root)
    {
        ArgumentNullException.ThrowIfNull(folder);
        ArgumentNullException.ThrowIfNull(root);
        string? real = RootRule.Real(folder);
        string? realRoot = RootRule.Real(root);
        IReadOnlyList<string>? entries = real is null ? null : GitPlaces.Entries(real);
        if (realRoot is null || entries is null)
        {
            throw new LaunchException($"{flag}: git's root {ContextLine.Escape(root)} of {ContextLine.Escape(folder)} cannot be checked against the .git entries on its path " +
                                      "(a name on it cannot be examined) (#376); look at it and launch again");
        }

        string? nearest = entries.FirstOrDefault(e => string.Equals(Path.GetFileName(e), DotGit, StringComparison.Ordinal)) is { } dotGit ? Path.GetDirectoryName(dotGit) : null;
        if (nearest is not null && ContinueFrom.SamePath(nearest, realRoot))
        {
            return;
        }

        string found = nearest is null ? "no folder at or above it has a .git" : $"the nearest .git at or above it is in {ContextLine.Escape(nearest)}";
        throw new LaunchException($"{flag}: git's root of {ContextLine.Escape(folder)} is {ContextLine.Escape(root)}, but {found} (#376: a core.worktree or a moved git dir in a " +
                                  "planted .git would choose the workspace root and the folders checked above it); look at its git config and launch from the git root");
    }
}
