// #373, #376: the rule a workspace root is placed by, shared by a continued run (ContinueRoot) and a --task launch
// (Workspace.PlaceTaskAsync). The launcher's own workspace is git's root of the cwd under #243's verdict (an unknown verdict
// refused); a runs root known from the cwd (ContinueFrom.RunsRootOwnersAsync) is owned by that workspace or by the worktree
// whose .lean-worker it is; and a git marker (`.git` folder or file, `HEAD`, `commondir`, as GitPlaces.Entries finds them;
// an empty `.git` folder is none) in a folder from just below the root (the floor) down to and including the placed folder
// refuses the launch, since git would take that folder for a repository. Nothing here follows a recorded pointer.
// #376 fix round 1 (M1): a path is placed by its absolute path AS WRITTEN against the runs roots (their listed and their
// real forms; Holding); a symbolic link followed below the launcher state that holds it refuses (LinkBelow); and a later
// round re-checks a placing the same way for both flags (Recheck).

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
    /// #376 fix round 1: the form of the folder <paramref name="top"/> (its full path as listed, else its real path) at or
    /// under which <paramref name="written"/> (a full path, no link resolved) lies; null when it lies under neither.
    /// </summary>
    internal static string? Holding(string written, string top)
    {
        string listed = Path.TrimEndingDirectorySeparator(Path.GetFullPath(top));
        if (ResolvedPath.IsAtOrUnder(written, listed))
        {
            return listed;
        }

        return Real(top) is { } real && ResolvedPath.IsAtOrUnder(written, real) ? real : null;
    }

    /// <summary>
    /// #376 fix round 1: the first symbolic link followed, resolving <paramref name="written"/>, below
    /// <paramref name="top"/> (a form of a folder <paramref name="written"/> lies at or under, as <see cref="Holding"/>
    /// gives it), at its real location (escaped for display); null when none is. A link at or above <paramref name="top"/>
    /// (the top itself a link, a link in the path to it) is not below it. Resolving <paramref name="top"/> walks the same
    /// components first, so its links are the first ones <paramref name="written"/>'s resolution follows.
    /// </summary>
    internal static string? LinkBelow(string written, string top)
    {
        _ = ResolvedPath.OfWithLinks(written, out IReadOnlyList<string> links);
        _ = ResolvedPath.OfWithLinks(Path.GetFullPath(top), out IReadOnlyList<string> above);
        return links.Count > above.Count ? ContextLine.Escape(links[above.Count]) : null;
    }

    /// <summary>
    /// #376 fix round 1: the refusal (a <see cref="LaunchException"/>, exit 2) of a link <see cref="LinkBelow"/> finds below
    /// <paramref name="top"/> on <paramref name="written"/>'s path, given with <paramref name="flag"/>.
    /// </summary>
    internal static void RefuseLinkBelow(string flag, string written, string top)
    {
        if (LinkBelow(written, top) is not { } link)
        {
            return;
        }

        throw new LaunchException($"{flag}: the path {ContextLine.Escape(written)} follows the symbolic link {link} below the launcher state " +
                                  $"{ContextLine.Escape(top)} (#376: a link there would move the workspace root to wherever it leads); " +
                                  "give the path without it, or look at it, remove it, and launch again");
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
    /// #373, #376: the re-check of a placed folder (round 1 after placing it, every later gate round on round 1's placing),
    /// shared by a continued run and a <c>--task</c> launch: <paramref name="real"/> (the folder's real path now) must still
    /// be <paramref name="placed"/>, and no git marker may lie in a folder from just below <paramref name="floor"/> (none
    /// when null) down to and including it. <paramref name="subject"/> starts each refusal ("--task: the task's folder"),
    /// <paramref name="moved"/> ends the first, <paramref name="why"/> explains the second. A refusal is a
    /// <see cref="LaunchException"/> (exit 2).
    /// </summary>
    internal static void Recheck(string subject, string placed, string real, string? floor, string root, string moved, string why)
    {
        string shown = ContextLine.Escape(placed);
        if (!ContinueFrom.SamePath(real, placed))
        {
            throw new LaunchException($"{subject} {shown} now resolves to {ContextLine.Escape(real)}{moved}");
        }

        if (floor is null || MarkerBelow(real, floor) is not { } marker)
        {
            return;
        }

        throw new LaunchException($"{subject} {shown} (workspace root {ContextLine.Escape(root)}) has a git marker on its path below " +
                                  $"{ContextLine.Escape(floor)}: {marker} ({why}); look at it, remove it, and launch again");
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
