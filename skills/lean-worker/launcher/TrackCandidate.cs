using System.Text.Json;
using System.Text.Json.Nodes;

namespace LeanWorker;

/// <summary>
/// One candidate the verb can act for, read leniently: a session that names the track whose metadata may be the
/// launcher's, partial, or someone else's (Q1's G-c case). A generation the metadata does not give reads as 1 (the
/// lowest), a run that is not a run id as none.
/// </summary>
internal sealed record TrackCandidate(SessionInfo Info, string? Role, string? Run, int Generation, string? Handoff, bool ReloadFailed)
{
    /// <summary>
    /// A worker run is never a candidate (design §3.1).
    /// </summary>
    public bool IsWorker => string.Equals(Role, SessionMeta.Worker, StringComparison.Ordinal);

    /// <summary>
    /// Whether the reload plugin classifies it (R1's subject): role orchestrator AND a usable handoff key. Anything
    /// else is the G-c case the verb synthesises for.
    /// </summary>
    public bool Classified => string.Equals(Role, SessionMeta.Orchestrator, StringComparison.Ordinal) && Handoff is { Length: > 0 };

    public static TrackCandidate Of(SessionInfo info)
    {
        JsonObject? m = info.Metadata;
        int generation = 1;
        if (m?["generation"] is JsonValue g && g.GetValueKind() is JsonValueKind.Number && g.TryGetValue(out int n) && n >= 1)
        {
            generation = n;
        }

        return new TrackCandidate(
            info,
            Role: Json.Str(m, "role"),
            Run: OwnerKeys.RunId(Json.Str(m, "run")),
            Generation: generation,
            Handoff: Json.Str(m, "handoff") is { Length: > 0 } handoff ? handoff : null,
            ReloadFailed: m?.TryGetPropertyValue("reloadFailed", out JsonNode? failed) is true && failed is not null);
    }
}
