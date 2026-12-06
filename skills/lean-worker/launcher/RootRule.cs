// #373, #376: the rule a workspace root is placed by, shared by a continued run (ContinueRoot) and a --task launch
// (Workspace.PlaceTaskAsync). The launcher's own workspace is git's root of the cwd under #243's verdict (an unknown verdict
// refused); a runs root known from the cwd (ContinueFrom.RunsRootOwnersAsync) is owned by that workspace or by the worktree
// whose .lean-worker it is; and a git marker (`.git` folder or file, `HEAD`, `commondir`, as GitPlaces.Entries finds them;
// an empty `.git` folder is none) in a folder from just below the root (the floor) down to and including the placed folder
// refuses the launch, since git would take that folder for a repository. Nothing here follows a recorded pointer.

namespace LeanWorker;

internal static class RootRule
{
    /// <summary>
    /// #243: git's root of <paramref name="path"/> inside a working tree, <paramref name="outside"/> (full path) really
    /// outside git, and a <see cref="LaunchException"/> (exit 2) with <paramref name="refusal"/> for an unknown verdict
    /// (git failing is not outside git).
    /// </summary>
    internal static async Task<string> GitRootAsync(string path, string outside, string refusal)
    {
        (string? root, bool isOutside, _) = await RepoToken.ProbeAsync(path).ConfigureAwait(false);
        return root ?? (isOutside ? Path.GetFullPath(outside) : throw new LaunchException(refusal));
    }

    /// <summary>
    /// The refusal of <see cref="GitRootAsync"/> for <paramref name="flag"/> when git's verdict over <paramref name="what"/>
    /// at <paramref name="path"/> is unknown; <paramref name="whose"/> names the root that is then unknown.
    /// </summary>
    internal static string Unknown(string flag, string what, string path, string whose)
    {
        return $"{flag}: git could not tell whether {what} {ContextLine.Escape(path)} lies in a repository " +
               $"(#243: git failing is not outside git), so {whose} workspace root is unknown; look at its git markers and launch again";
    }

    /// <summary>
    /// The first runs root known from <paramref name="cwd"/> (<see cref="ContinueFrom.RunsRootOwnersAsync"/>, in its
    /// order) that <paramref name="holds"/> accepts (given the runs root as listed, not resolved, and its owner), with the
    /// workspace that owns it; null when none does.
    /// </summary>
    internal static async Task<(string RunsRoot, string Owner)?> OwnerAsync(string? runsRoot, string cwd, string workspace, Func<string, string, bool> holds)
    {
        foreach ((string root, string owner) in await ContinueFrom.RunsRootOwnersAsync(runsRoot, cwd, workspace).ConfigureAwait(false))
        {
            if (holds(root, owner))
            {
                return (root, owner);
            }
        }

        return null;
    }

    /// <summary>
    /// The floor of <paramref name="real"/> placed in <paramref name="root"/>: the root's real path when it holds
    /// <paramref name="real"/>, else <paramref name="outside"/>; null when the root cannot be resolved.
    /// </summary>
    internal static string? Floor(string real, string root, string outside)
    {
        if (Real(root) is not { } realRoot)
        {
            return null;
        }

        return ResolvedPath.IsAtOrUnder(real, realRoot) ? realRoot : outside;
    }

    /// <summary>
    /// The first git marker (<see cref="GitPlaces.Entries"/>) in a folder from just below <paramref name="floor"/> down to
    /// and including <paramref name="real"/> (escaped for display), or a reason when the path cannot be judged; null when
    /// there is none.
    /// </summary>
    internal static string? MarkerBelow(string real, string floor)
    {
        if (GitPlaces.Entries(real) is not { } entries)
        {
            return "a name on its path cannot be examined";
        }

        return entries.FirstOrDefault(e => Path.GetDirectoryName(e) is { } dir && !ContinueFrom.SamePath(dir, floor) && ResolvedPath.IsAtOrUnder(dir, floor)) is { } marker
            ? ContextLine.Escape(marker)
            : null;
    }

    /// <summary>
    /// The real path of <paramref name="path"/> (<see cref="ResolvedPath.Of"/> over its full path), null when it cannot be
    /// resolved.
    /// </summary>
    internal static string? Real(string path)
    {
        try
        {
            return ResolvedPath.Of(Path.GetFullPath(path));
        }
        catch (Exception ex) when (ex is LaunchException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }
}
