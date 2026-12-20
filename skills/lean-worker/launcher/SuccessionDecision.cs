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
    /// The decision as the tick's <c>--json</c> reads it (slice 4's contract, pinned here): <c>track</c>,
    /// <c>decision</c> ("spawn" | "skip" | "refuse"), <c>reason</c>, <c>predecessor</c> and <c>successor</c> (null
    /// when the decision names none), <c>resume</c>, <c>needsAttention</c>, <c>dryRun</c>.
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
                _ => "refuse",
            },
            ["reason"] = Reason,
            ["predecessor"] = Spawn?.PredecessorId,
            ["successor"] = Spawn?.SuccessorId,
            ["resume"] = Resume,
            ["needsAttention"] = NeedsAttention,
            ["dryRun"] = dryRun,
        };
    }
}
