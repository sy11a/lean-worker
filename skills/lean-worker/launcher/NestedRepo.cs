// #376 (M2): a repository nested inside an enclosing working tree that has launcher state. A worker can plant `R/sub/.git`
// with `R/sub/.lean-worker/profiles.json` beside it; launched from `R/sub` with a relative path, git's root of the cwd is
// then `R/sub`, and the launch would read the plant's profiles and git config. Nothing kept in R's git data proves that a
// nested checkout is real: a worker can add a worktree, write a gitlink into HEAD's tree, or leave `R/sub/.git` with a commit
// for the orchestrator's own `git add -A && git commit` to store as a gitlink (#376 fix round 2). So a nested repository is
// refused whenever an enclosing working tree with a `.lean-worker` folder of its own lies above it (up to a bound); an
// enclosing tree without `.lean-worker` (a dotfiles repository in the home folder) refuses nothing by itself. The walk goes
// up one enclosing working tree at a time (git's root of the folder above the previous one), each strictly above the last,
// so it ends at the file system root at the latest; an unknown git verdict on the way refuses (exit 2), as does an answer
// that is not strictly above.

namespace LeanWorker;

internal static class NestedRepo
{
    private const string StateFolder = ".lean-worker";

    /// <summary>
    /// #376: refuses (a <see cref="LaunchException"/>, exit 2) the working tree <paramref name="inner"/> (a git root) when an
    /// enclosing working tree with a <c>.lean-worker</c> folder lies above it, no further up than <paramref name="stopAt"/>
    /// (null: no bound), or when git's verdict on a folder on the way is unknown. <paramref name="why"/> is what the refusal
    /// tells the operator to do instead.
    /// </summary>
    internal static async Task CheckEnclosingAsync(string inner, string? stopAt, string flag, string why)
    {
        ArgumentNullException.ThrowIfNull(inner);
        string start = RootRule.Real(inner) ?? throw new LaunchException($"{flag}: the repository {ContextLine.Escape(inner)} cannot be resolved (#376); look at it and launch again");
        string? bound = stopAt is null ? null : RootRule.Real(stopAt);
        string current = start;
        while (Path.GetDirectoryName(current) is { } parent)
        {
            (string? root, bool outside, _) = await RepoToken.ProbeAsync(parent).ConfigureAwait(false);
            if (root is null)
            {
                if (outside)
                {
                    return;
                }

                throw new LaunchException(RootRule.Unknown(flag, "the folder above the repository", parent, "the nested repository's") +
                                          $" (#376: {ContextLine.Escape(start)} lies in it)");
            }

            string enclosing = RootRule.Real(root) ?? root;
            if (!ResolvedPath.IsAtOrUnder(current, enclosing) || ContinueFrom.SamePath(current, enclosing))
            {
                throw new LaunchException($"{flag}: git's root of {ContextLine.Escape(parent)} is {ContextLine.Escape(enclosing)}, which does not hold " +
                                          $"{ContextLine.Escape(current)} (#376: the enclosing working tree cannot be told); look at it and launch again");
            }

            if (bound is not null && !ResolvedPath.IsAtOrUnder(enclosing, bound))
            {
                return;
            }

            if (Directory.Exists(Path.Combine(enclosing, StateFolder)))
            {
                throw new LaunchException($"{flag}: the repository {ContextLine.Escape(start)} lies inside the working tree {ContextLine.Escape(enclosing)}, which has a " +
                                          ".lean-worker folder (#376: a repository planted in a subfolder would become the workspace root, with its profiles and " +
                                          $"git config, and nothing in the enclosing tree's git data proves a nested checkout real); {why}");
            }

            current = enclosing;
        }
    }
}
