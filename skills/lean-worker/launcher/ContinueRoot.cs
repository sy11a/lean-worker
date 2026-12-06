// #373 (fix round 1): the workspace root of a continued run is never taken from git on the run dir's own path (a `.git`
// a worker leaves in its run dir, in .lean-worker/ or in .lean-worker/runs/ would make that folder the root). It is
// derived from where the run dir lies (its real path):
// - directly in the runs/ folder of a runs root known from the launcher's cwd (ContinueFrom.KnownRunsRootsAsync): the
//   workspace that owns that runs root: the launcher's own workspace (git's root of the cwd, else the cwd) for the given
//   runs root (from the cwd or from its git root), the worktree for a worktree's .lean-worker;
// - in a track folder of the state directory's runs/ (v2): the launcher's own workspace;
// - anywhere else (only a run dir given as a path can lie there; one the index resolved is refused): git's root of the
//   run dir, else the launcher's own workspace (the rule before this fix, with #243's verdict).
// For the first two, a git marker (`.git` folder or file, `HEAD`, `commondir`, as GitPlaces.Entries finds them; an empty
// `.git` folder is none) in any folder from just below the root (or, when the run dir does not lie under the root, just
// below the runs root's parent or the state directory) down to and including the run dir is refused (exit 2, naming it).
// The launcher's own workspace takes #243's verdict (RepoToken.ProbeAsync): git failing is not outside git, so an unknown
// verdict is refused (exit 2), on the cwd and on a given run dir alike. Nothing an index pointer or a summary recorded
// is used. No pin is needed for any of this: it runs off Linux too. On Linux a run dir the index resolved is then opened
// again and must still be the folder that was validated (ContinueFrom.RootRefusal). A gate round after the first keeps
// round 1's root and checks the markers and the pin again (Check).

namespace LeanWorker;

internal static class ContinueRoot
{
    /// <summary>
    /// The workspace root of a continued run (<c>Root</c>), the real path of its run dir as it was placed
    /// (<c>RunDir</c>), and the folder below which, down to the run dir, no git marker may lie (<c>Floor</c>; null for a
    /// run dir given as a path outside every known runs root, whose root git found).
    /// </summary>
    internal sealed record Placed(string Root, string RunDir, string? Floor);

    private const string Ending = " (#373: the workspace root must be proven to hold the run dir that was validated); look at that run dir and launch again";

    /// <summary>
    /// #373: places the continued run in <paramref name="runDir"/> (the class rule) and checks it
    /// (<see cref="Check"/>): a <see cref="LaunchException"/> (exit 2) with the reason when it cannot be placed, a git
    /// marker lies below the root, or the pin of <paramref name="pinned"/> (a run dir the index resolved; null for one
    /// given as a path) no longer holds.
    /// </summary>
    internal static async Task<Placed> PlaceAsync(string runDir, ContinueFrom.ValidatedRun? pinned, string? runsRoot, string cwd, Func<string, string?> env)
    {
        ArgumentNullException.ThrowIfNull(runDir);
        ArgumentNullException.ThrowIfNull(env);
        // #243: the launcher's own workspace: git's root of the cwd inside a working tree, the cwd really outside git,
        // an unknown verdict refused (git failing is not outside git).
        string workspace = await GitRootAsync(cwd, cwd, "the launcher's working directory").ConfigureAwait(false);
        string real = pinned?.Path ?? ResolvedPath.Of(Path.GetFullPath(runDir));
        Placed placed = await InRunsRootAsync(real, runsRoot, cwd, workspace).ConfigureAwait(false) ?? InStateDir(real, workspace, env)
            ?? (pinned is null
                ? new Placed(await GitRootAsync(real, workspace, "the run dir").ConfigureAwait(false), real, Floor: null)
                : throw new LaunchException($"--continue-from: the run dir {ContextLine.Escape(real)} lies in no runs root known from {ContextLine.Escape(cwd)} " +
                                            "and in no track folder of the state directory any more" + Ending));
        return Check(runDir, pinned, placed);
    }

    /// <summary>
    /// #373: the checks of a placed run (round 1 after <see cref="PlaceAsync"/>, and every later gate round on round 1's
    /// <paramref name="placed"/>): the run dir still resolves to the real path it was placed at; no git marker lies in a
    /// folder from just below <see cref="Placed.Floor"/> down to and including it; and, for a run dir the index resolved
    /// (<paramref name="pinned"/>), <see cref="ContinueFrom.RootRefusal"/> (on Linux the pin still holds; the root, when
    /// the run dir lies under it, still holds its real path). Returns <paramref name="placed"/>; else a
    /// <see cref="LaunchException"/> (exit 2).
    /// </summary>
    internal static Placed Check(string runDir, ContinueFrom.ValidatedRun? pinned, Placed placed)
    {
        ArgumentNullException.ThrowIfNull(placed);
        string shown = ContextLine.Escape(placed.RunDir);
        string real = pinned?.Path ?? ResolvedPath.Of(Path.GetFullPath(runDir));
        if (!ContinueFrom.SamePath(real, placed.RunDir))
        {
            throw new LaunchException($"--continue-from: the run dir {shown} now resolves to {ContextLine.Escape(real)}" + Ending);
        }

        if (placed.Floor is { } floor && MarkerBelow(real, floor) is { } marker)
        {
            throw new LaunchException($"--continue-from: the run dir {shown} (workspace root {ContextLine.Escape(placed.Root)}) has a git marker on its path below " +
                                      $"{ContextLine.Escape(floor)}: {marker} (#373: git would take that folder for a repository); look at it, remove it, and launch again");
        }

        bool under = ResolvedPath.IsAtOrUnder(real, Real(placed.Root) ?? placed.Root);
        string? refused = pinned is null ? null : ContinueFrom.RootRefusal(pinned, under ? placed.Root : null);
        return refused is null ? placed : throw new LaunchException(refused);
    }

    /// <summary>
    /// The run placed in the runs root that holds it directly (<c>&lt;runs-root&gt;/runs/&lt;run&gt;</c>), among those known
    /// from <paramref name="cwd"/>, with the workspace that owns it; null when none does.
    /// </summary>
    private static async Task<Placed?> InRunsRootAsync(string real, string? runsRoot, string cwd, string workspace)
    {
        if (Path.GetDirectoryName(real) is not { } parent || Path.GetDirectoryName(parent) is not { } realRunsRoot)
        {
            return null;
        }

        foreach ((string root, string owner) in await ContinueFrom.RunsRootOwnersAsync(runsRoot, cwd, workspace).ConfigureAwait(false))
        {
            if (Real(Path.Combine(root, "runs")) is { } runs && ContinueFrom.SamePath(parent, runs))
            {
                return PlacedIn(real, owner, Path.GetDirectoryName(realRunsRoot) ?? realRunsRoot);
            }
        }

        return null;
    }

    /// <summary>
    /// The v2 run placed in a track folder of the state directory's runs folder, in the launcher's own workspace; null
    /// when it does not lie there.
    /// </summary>
    private static Placed? InStateDir(string real, string workspace, Func<string, string?> env)
    {
        if (StatusIndex.Folder(env) is not { } index || Real(index) is not { } realIndex || Path.GetDirectoryName(real) is not { } track
            || Path.GetDirectoryName(track) is not { } trackParent || !ContinueFrom.SamePath(trackParent, realIndex)
            || !RunRecords.TryTrackOf(Path.GetFileName(track), out _))
        {
            return null;
        }

        return PlacedIn(real, workspace, Path.GetDirectoryName(realIndex) ?? realIndex);
    }

    /// <summary>
    /// The run at <paramref name="real"/> in <paramref name="root"/>: the markers are checked from just below the root
    /// when it holds the run dir, else from just below <paramref name="outside"/> (the runs root's parent, the state
    /// directory).
    /// </summary>
    private static Placed PlacedIn(string real, string root, string outside)
    {
        string realRoot = Real(root) ?? throw new LaunchException($"--continue-from: the workspace root {ContextLine.Escape(root)} cannot be resolved" + Ending);
        return new Placed(root, real, ResolvedPath.IsAtOrUnder(real, realRoot) ? realRoot : outside);
    }

    /// <summary>
    /// #243: git's root of <paramref name="path"/> (the cwd; a run dir given as a path outside every known runs root)
    /// inside a working tree, <paramref name="outside"/> (the cwd; the launcher's workspace) really outside git, and a
    /// <see cref="LaunchException"/> (exit 2) for an unknown verdict.
    /// </summary>
    private static async Task<string> GitRootAsync(string path, string outside, string what)
    {
        (string? root, bool isOutside, _) = await RepoToken.ProbeAsync(path).ConfigureAwait(false);
        return root ?? (isOutside
            ? Path.GetFullPath(outside)
            : throw new LaunchException($"--continue-from: git could not tell whether {what} {ContextLine.Escape(path)} lies in a repository " +
                                        "(#243: git failing is not outside git), so the continued run's workspace root is unknown; look at its git markers and launch again"));
    }

    /// <summary>
    /// The first git marker (<see cref="GitPlaces.Entries"/>) in a folder from just below <paramref name="floor"/> down to
    /// and including <paramref name="real"/>, or a reason when the path cannot be judged; null when there is none.
    /// </summary>
    private static string? MarkerBelow(string real, string floor)
    {
        if (GitPlaces.Entries(real) is not { } entries)
        {
            return "a name on its path cannot be examined";
        }

        return entries.FirstOrDefault(e => Path.GetDirectoryName(e) is { } dir && !ContinueFrom.SamePath(dir, floor) && ResolvedPath.IsAtOrUnder(dir, floor)) is { } marker
            ? ContextLine.Escape(marker)
            : null;
    }

    private static string? Real(string path)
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
