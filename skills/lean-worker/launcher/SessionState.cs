// What the follower reads from GET /api/session/<id> (api.json, MEASURED.md): outcome (absent until the first execution
// ends; succeeded, failed or interrupted), time.busy and time.idle. 2.4.2 has no "lost" state: a session cut by a
// plain serve restart stays busy without idle, no outcome and not active (S6).

using System.Text.Json;
using System.Text.Json.Nodes;

namespace LeanWorker;

internal sealed record SessionState(string Id, string? Outcome, double? Busy, double? Idle)
{
    /// <summary>
    /// The session's execution has ended: an outcome, and idle not before the last busy.
    /// </summary>
    public bool Ended => Outcome is not null && Idle is { } idle && (Busy is not { } busy || idle >= busy);

    /// <summary>
    /// Busy without a later idle: an execution started and has not ended (or was cut by a restart).
    /// </summary>
    public bool BusyWithoutIdle => Busy is { } busy && (Idle is not { } idle || idle < busy);

    /// <summary>
    /// The state in <paramref name="node"/> (the answer's data); the id is required, the rest optional, a value of
    /// another type is a <see cref="LaunchException"/> naming <paramref name="what"/>.
    /// </summary>
    public static SessionState Read(JsonNode? node, string what)
    {
        SessionInfo info = SessionInfo.Read(node, what);
        JsonObject o = (JsonObject)node!;
        string? outcome = null;
        if (o.TryGetPropertyValue("outcome", out JsonNode? oc) && oc is not null)
        {
            outcome = oc is JsonValue v && v.TryGetValue(out string? s) && s is "succeeded" or "failed" or "interrupted"
                ? s
                : throw SessionInfo.Bad(what, $"session {ContextLine.Escape(info.Id)} has an outcome that is not succeeded, failed or interrupted");
        }

        JsonObject time = (JsonObject)o["time"]!;
        return new SessionState(info.Id, outcome, Number(time, "busy", info.Id, what), Number(time, "idle", info.Id, what));
    }

    private static double? Number(JsonObject time, string key, string id, string what)
    {
        if (!time.TryGetPropertyValue(key, out JsonNode? node) || node is null)
        {
            return null;
        }

        return node is JsonValue v && v.GetValueKind() is JsonValueKind.Number && v.TryGetValue(out double d)
            ? d
            : throw SessionInfo.Bad(what, $"session {ContextLine.Escape(id)} has a time.{key} that is not a number");
    }
}
