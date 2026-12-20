using System.Text.Json;
using System.Text.Json.Nodes;

namespace LeanWorker;

/// <summary>
/// One candidate the verb can act for, read leniently: a session that names the track whose metadata may be the
/// launcher's, partial, or someone else's (Q1's G-c case). A generation the metadata does not give reads as 1 (the
/// lowest), a run that is not a run id as none. The park's cause is read leniently in both of R4's shapes (an
/// object {at, cause} or the cause string itself), null when the key is absent or names none: the revert arm's
/// park precedence (R9 (e), narrowed by the re-review 4's follow-up 2) branches on it.
/// </summary>
internal sealed record TrackCandidate(SessionInfo Info, string? Role, string? Run, int Generation, string? Handoff, bool ReloadFailed, string? ReloadFailedCause)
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

        (bool reloadFailed, string? parkCause) = ParkOf(m);
        return new TrackCandidate(
            info,
            Role: Json.Str(m, "role"),
            Run: OwnerKeys.RunId(Json.Str(m, "run")),
            Generation: generation,
            Handoff: Json.Str(m, "handoff") is { Length: > 0 } handoff ? handoff : null,
            ReloadFailed: reloadFailed,
            ReloadFailedCause: parkCause);
    }

    /// <summary>
    /// The park and its cause in both of R4's shapes: an object {at, cause} gives its cause (null when it names
    /// none), the cause string itself is the cause, any other non-null value counts parked with no cause. The
    /// metadata is read leniently — a candidate's metadata may be anyone's.
    /// </summary>
    private static (bool Failed, string? Cause) ParkOf(JsonObject? m)
    {
        if (m is null || !m.TryGetPropertyValue("reloadFailed", out JsonNode? failed) || failed is null)
        {
            return (false, null);
        }

        return (true, failed switch
        {
            JsonObject o => Json.Str(o, "cause"),
            JsonValue v when v.TryGetValue(out string? cause) && cause.Length > 0 => cause,
            _ => null,
        });
    }
}
