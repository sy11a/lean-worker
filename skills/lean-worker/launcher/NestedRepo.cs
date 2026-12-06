// #376 fix round 1 (M2): a repository nested inside an enclosing working tree that does not register it. A worker can plant
// `R/sub/.git` with `R/sub/.lean-worker/profiles.json` beside it; launched from `R/sub` with a relative path, git's root of
// the cwd is then `R/sub`, and the launch would read the plant's profiles and git config. A nested checkout that is real is
// registered by the tree around it: a worktree in its `git worktree list`, or a gitlink at that path in its HEAD tree (not
// `.gitmodules` alone, which a worker can edit). So a nested repository is accepted only when every enclosing working tree
// up to the first one with a `.lean-worker` folder of its own (the launcher's workspace whose state the plant would borrow)
// reaches it through registered links; an enclosing tree without `.lean-worker` (a dotfiles repository in the home folder)
// refuses nothing by itself. The walk goes up one enclosing working tree at a time (git's root of the folder above the
// previous one), each strictly above the last, so it ends at the file system root at the latest; an unknown git verdict on
// the way refuses (exit 2), as does an answer that is not strictly above.

namespace LeanWorker;

internal static class NestedRepo
{
    /// <summary>
    /// Whether a working tree registers a nested one.
    /// </summary>
    internal enum Registration
    {
        Registered,
        NotRegistered,
        Unknown,
    }

    private const string StateFolder = ".lean-worker";

    /// <summary>
    /// #376 fix round 1: refuses (a <see cref="LaunchException"/>, exit 2) the working tree <paramref name="inner"/> (a git
    /// root) when an enclosing working tree with a <c>.lean-worker</c> folder lies above it, no further up than
    /// <paramref name="stopAt"/> (null: no bound), and does not reach it through registered links
    /// (<see cref="RegisteredAsync"/>), or when git's verdict on a folder on the way is unknown. <paramref name="why"/> is
    /// what the refusal tells the operator to do instead.
    /// </summary>
    internal static async Task CheckEnclosingAsync(string inner, string? stopAt, string flag, string why)
    {
        ArgumentNullException.ThrowIfNull(inner);
        string start = RootRule.Real(inner) ?? throw new LaunchException($"{flag}: the repository {ContextLine.Escape(inner)} cannot be resolved (#376); look at it and launch again");
        string? bound = stopAt is null ? null : RootRule.Real(stopAt);
        string current = start;
        (string Inner, string Enclosing, Registration How)? broken = null;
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

            if (broken is null && await RegisteredAsync(current, enclosing).ConfigureAwait(false) is not Registration.Registered and var how)
            {
                broken = (current, enclosing, how);
            }

            if (broken is { } b && Directory.Exists(Path.Combine(enclosing, StateFolder)))
            {
                throw new LaunchException(Refusal(flag, start, enclosing, b, why));
            }

            current = enclosing;
        }
    }

    /// <summary>
    /// Whether the working tree <paramref name="enclosing"/> registers the working tree <paramref name="inner"/> below it
    /// (both real paths): a worktree in its <c>git worktree list</c>, or a gitlink (mode 160000) at that path in its HEAD
    /// tree. <see cref="Registration.Unknown"/> when git fails on either question.
    /// </summary>
    internal static async Task<Registration> RegisteredAsync(string inner, string enclosing)
    {
        Git.Result? list = await Git.RunResultAsync(enclosing, "worktree", "list", "--porcelain").ConfigureAwait(false);
        if (list is not { ExitCode: 0 })
        {
            return Registration.Unknown;
        }

        const string Worktree = "worktree ";
        foreach (string line in list.Stdout.Split('\n'))
        {
            if (line.StartsWith(Worktree, StringComparison.Ordinal) && RootRule.Real(line[Worktree.Length..].TrimEnd('\r')) is { } listed
                && ContinueFrom.SamePath(listed, inner))
            {
                return Registration.Registered;
            }
        }

        string rel = Path.GetRelativePath(enclosing, inner).Replace(Path.DirectorySeparatorChar, '/');
        int slash = rel.LastIndexOf('/');
        string tree = slash < 0 ? "HEAD^{tree}" : "HEAD:" + rel[..slash];
        string leaf = rel[(slash + 1)..];
        Git.Result? entries = await Git.RunResultAsync(enclosing, "ls-tree", "-z", tree).ConfigureAwait(false);
        if (entries is not { ExitCode: 0 })
        {
            return Registration.Unknown;
        }

        foreach (string entry in entries.Stdout.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            int tab = entry.IndexOf('\t', StringComparison.Ordinal);
            if (tab > 0 && string.Equals(entry[(tab + 1)..], leaf, StringComparison.Ordinal))
            {
                return entry.StartsWith("160000 ", StringComparison.Ordinal) ? Registration.Registered : Registration.NotRegistered;
            }
        }

        return Registration.NotRegistered;
    }

    private static string Refusal(string flag, string start, string enclosing, (string Inner, string Enclosing, Registration How) broken, string why)
    {
        string how = broken.How is Registration.Unknown
            ? "git could not tell whether it registers"
            : "it registers neither as a worktree nor as a gitlink in its HEAD tree";
        return $"{flag}: the repository {ContextLine.Escape(start)} lies inside the working tree {ContextLine.Escape(enclosing)}, which has a .lean-worker " +
               $"folder, and is not registered there ({ContextLine.Escape(broken.Enclosing)}: {how} {ContextLine.Escape(broken.Inner)}) (#376: a repository " +
               $"planted in a subfolder would become the workspace root, with its profiles and git config); {why}";
    }
}
