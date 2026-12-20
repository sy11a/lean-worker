using System.Text.Json.Nodes;

namespace LeanWorker;

/// <summary>
/// What the plan decided for one track: spawn (the ladder executes <see cref="SuccessionSpawn"/>; in a dry-run it
/// prints only), skip (nothing to do now; the tick asks again), or refuse (exit 2; an operator looks).
/// </summary>
internal sealed record SuccessionDecision(SuccessionKind Kind, string Reason, bool NeedsAttention, bool Resume, SuccessionSpawn? Spawn)
{
    public static SuccessionDecision Skip(string reason, bool needsAttention = false) => new(SuccessionKind.Skip, reason, needsAttention, Resume: false, Spawn: null);

    public static SuccessionDecision Refuse(string reason, bool needsAttention = false) => new(SuccessionKind.Refuse, reason, needsAttention, Resume: false, Spawn: null);

    /// <summary>
    /// The decision as the tick's <c>--json</c> reads it (slice 4's contract, pinned here; the #491 revert seam
    /// grows the vocabulary, not the keys): <c>track</c>, <c>decision</c> ("spawn" | "skip" | "refuse" | "revert"),
    /// <c>reason</c>, <c>predecessor</c> and <c>successor</c> (null when the decision names none; a revert names the
    /// same session for both — the session is its own successor), <c>resume</c>, <c>needsAttention</c>,
    /// <c>dryRun</c>. The verb run's own outcome reads off the exit and the acting decision: a revert arm that hands
    /// over to the fallback prints a second object, decision "spawn", the failed rung in its reason (the tick reads
    /// the last object on stdout).
    /// </summary>
    public JsonObject ToJson(string track, bool dryRun)
    {
        return new JsonObject
        {
            ["track"] = track,
            ["decision"] = Kind switch
            {
                SuccessionKind.Spawn => "spawn",
                SuccessionKind.Skip => "skip",
                SuccessionKind.Revert => "revert",
                _ => "refuse",
            },
            ["reason"] = Reason,
            ["predecessor"] = Spawn?.PredecessorId,
            ["successor"] = Kind is SuccessionKind.Revert ? Spawn?.PredecessorId : Spawn?.SuccessorId,
            ["resume"] = Resume,
            ["needsAttention"] = NeedsAttention,
            ["dryRun"] = dryRun,
        };
    }
}
