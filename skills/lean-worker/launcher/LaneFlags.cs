// The flags of `status --lanes` (issue #344), reported and never acted on: stale-claim (collision) —
// a claim whose derivable owning session is provably dead while a live run started after the claim
// was written runs on the lane that session's own track names (and on no other lane of the
// repository); stale-claim (idle) — a claim older than the repository's newest finished run with
// nothing live or unjudged left; no-claim — a lane with live runs and no claim at all. Nothing
// here restarts, writes or decides: the flags are report text, kept conservative (a session the
// records cannot prove dead never fires the collision flag). The collision stays temporal and
// placement evidence only: the claim's words and where the claim file sits are not judged, so a
// claim copy in the wrong repository, or one whose described step names a live run of another
// lane, is invisible to the flag — do not re-widen the holder rule to the whole repository to make
// up for that blindness; a dead record of a foreign track or foreign lane must never fire another
// lane's collision.

namespace LeanWorker;

internal static class LaneFlags
{
    public const string Collision = "stale-claim (collision)";

    public const string Idle = "stale-claim (idle)";

    public const string NoClaim = "no-claim";

    /// <summary>
    /// Adds the flags of every repository group of lanes (a group is the lanes of one repository
    /// root, or the one lane whose root is unknown) to the lanes themselves.
    /// </summary>
    public static void Attach(IEnumerable<LaneBuilder> lanes, List<ClaudeRecordSource.Record> records)
    {
        foreach (IGrouping<string, LaneBuilder> group in lanes.GroupBy(lane => lane.RepoRoot ?? lane.Path, StringComparer.Ordinal))
        {
            AttachGroup(group, records);
        }
    }

    private static void AttachGroup(IGrouping<string, LaneBuilder> group, List<ClaudeRecordSource.Record> records)
    {
        LaneBuilder first = group.First();
        List<StatusRow> runs = [.. group.SelectMany(lane => lane.Runs)];
        if (first.Claim is { } claim)
        {
            ClaimFlags(group, first, claim, runs, records);
        }

        foreach (LaneBuilder lane in group.Where(lane => lane.Claim is null && lane.Runs.Exists(row => row.Live)))
        {
            lane.Flags.Add(NoClaim);
        }
    }

    private static void ClaimFlags(IGrouping<string, LaneBuilder> group, LaneBuilder first, LaneClaim claim, List<StatusRow> runs,
        List<ClaudeRecordSource.Record> records)
    {
        foreach (LaneBuilder lane in group)
        {
            if (lane.Runs.Exists(row => row.Live && row.StartedAt > claim.Mtime) && OwnerDead(records, lane, claim))
            {
                lane.Flags.Add(Collision);
            }
        }

        bool live = runs.Exists(row => row.Live);
        bool unjudged = runs.Exists(row => row.Liveness is Liveness.Unknown);
        if (!live && !unjudged && NewestFinished(runs) is { } done && done > claim.Mtime)
        {
            (group.FirstOrDefault(lane => lane.Main) ?? first).Flags.Add(Idle);
        }
    }

    /// <summary>
    /// When the newest finished run of the group ended (its end, else its start; null for none).
    /// </summary>
    private static DateTimeOffset? NewestFinished(List<StatusRow> runs)
    {
        DateTimeOffset? newest = null;
        foreach (StatusRow row in runs.Where(row => row.Ended))
        {
            DateTimeOffset? at = row.EndedAt ?? row.StartedAt;
            if (at is { } time && (newest is null || time > newest))
            {
                newest = time;
            }
        }

        return newest;
    }

    /// <summary>
    /// Whether the claim's derivable owning session is provably dead: the newest holder record of
    /// the flagged lane's own track (the placement the ownership also goes by) that was already
    /// running when the claim was written is lost. No holder record at that time is no proof of
    /// death (the records may not cover the lane's track, or its first session took the claim after
    /// it was written), so nothing fires then — a session the records cannot prove dead never fires
    /// the collision flag. A lane whose repository the view cannot name names no track for a record
    /// to carry, so it never collides here either.
    /// </summary>
    private static bool OwnerDead(List<ClaudeRecordSource.Record> records, LaneBuilder lane, LaneClaim claim)
    {
        if (lane.Repo.Length is 0)
        {
            return false;
        }

        return NewestHolder(records, lane, claim) is { } holder && holder.State is StatusStates.Lost;
    }

    /// <summary>
    /// The newest holder record of <paramref name="lane"/>'s own track that was already running when
    /// the claim was written; null when none is. A record of another track of the repository, or of
    /// a lane that is not this one, is never this lane's holder — a dead record may only hold the
    /// lane it actually worked in, and one whose track names no lane here (or that has no start
    /// time) proves nothing: the rule stays silent.
    /// </summary>
    private static ClaudeRecordSource.Record? NewestHolder(List<ClaudeRecordSource.Record> records, LaneBuilder lane, LaneClaim claim)
    {
        ClaudeRecordSource.Record? holder = null;
        foreach (ClaudeRecordSource.Record record in Holders(records))
        {
            if (!Names(record.Track, lane) || record.StartedAt is not { } started || started > claim.Mtime)
            {
                continue;
            }

            if (holder is null || started > (holder.StartedAt ?? DateTimeOffset.MinValue))
            {
                holder = record;
            }
        }

        return holder;
    }

    /// <summary>
    /// Whether <paramref name="track"/> names <paramref name="lane"/>: a track <c>repo/name</c>
    /// names the worktree lane whose folder is <c>name</c>, a track <c>repo</c> the main-tree lane
    /// of <c>repo</c> — the same placement a lane's owner is read by. The track is what a record
    /// reliably offers about the lane its session worked in: a record carries no cwd (the census
    /// that reads one exists only for a running owner, and a dead holder provably has no process),
    /// so no cwd comparison can sharpen a dead record's place.
    /// </summary>
    private static bool Names(string? track, LaneBuilder lane)
    {
        if (Lane.TrackRepo(track) is not { } repo || !repo.Equals(lane.Repo, StringComparison.Ordinal))
        {
            return false;
        }

        return Lane.TrackName(track) is { Length: > 0 } name
            ? !lane.Main && Path.GetFileName(lane.Path).Equals(name, StringComparison.Ordinal)
            : lane.Main;
    }

    /// <summary>
    /// The holder records: none of a refused session's <c>.taken.</c> files, every track usable.
    /// </summary>
    private static IEnumerable<ClaudeRecordSource.Record> Holders(List<ClaudeRecordSource.Record> records) =>
        records.Where(record => record.TakenBy is null && Lane.TrackRepo(record.Track) is not null);
}
