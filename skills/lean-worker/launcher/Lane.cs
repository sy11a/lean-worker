// One lane of `status --lanes` (issue #344): a checkout of a repository — the main tree or one of
// the sibling worktrees — with its repository (root and folder name, when the launcher's worktree
// layout tells them), its branch, the runs matched to it, its owner record with the /proc census
// of the owner's process, its repository's handoff claim and the flags the view reports.

namespace LeanWorker;

/// <summary>
/// One lane: the checkout, its repository, whether it is the main tree, its branch, the runs
/// matched to it, its owner record and the census of the owner's process, the repository's claim
/// and the flags.
/// </summary>
/// <param name="Path">The checkout's full path.</param>
/// <param name="RepoRoot">The repository's main tree (null when the layout tells none).</param>
/// <param name="Repo">The repository's folder name (empty when unknown).</param>
/// <param name="Main">Whether the checkout is the repository's main tree.</param>
/// <param name="Branch">The checked-out branch, or "-" when git cannot be asked.</param>
/// <param name="Runs">The run rows matched to this lane, in index order.</param>
/// <param name="Owner">The lane's orchestrator record (the newest that matches), or null.</param>
/// <param name="OwnerCwd">The owner process's current directory, when it is running.</param>
/// <param name="OwnerCwdMatch">Whether that directory is the lane itself (null: no census).</param>
/// <param name="Claim">The repository's handoff claim, or null.</param>
/// <param name="Flags">The flags the view reports for the lane.</param>
internal sealed record Lane(
    string Path,
    string? RepoRoot,
    string Repo,
    bool Main,
    string Branch,
    IReadOnlyList<StatusRow> Runs,
    ClaudeRecordSource.Record? Owner,
    string? OwnerCwd,
    bool? OwnerCwdMatch,
    LaneClaim? Claim,
    IReadOnlyList<string> Flags)
{
    /// <summary>
    /// The repository part of an owner track (<c>repo</c> of <c>repo/name</c>); null when
    /// <paramref name="track"/> is not a track name.
    /// </summary>
    public static string? TrackRepo(string? track) =>
        OwnerKeys.ValidTrack(track) ? track!.Split('/')[0] : null;

    /// <summary>
    /// The name part of an owner track (<c>name</c> of <c>repo/name</c>); null when there is none.
    /// </summary>
    public static string? TrackName(string? track)
    {
        if (!OwnerKeys.ValidTrack(track))
        {
            return null;
        }

        string[] parts = track!.Split('/');
        return parts.Length is 2 ? parts[1] : null;
    }
}
