// One page of GET /api/session (SessionsResponse of the 2.4.2 openapi.json): data (the sessions) and cursor, both
// required; cursor.next is the opaque cursor of the next page, absent or null on the last one (spec I7).

using System.Text.Json.Nodes;

namespace LeanWorker;

internal sealed record SessionPage(IReadOnlyList<SessionInfo> Sessions, string? Next)
{
    /// <summary>
    /// The page in <paramref name="node"/>; a missing required key or a value of another type is a
    /// <see cref="LaunchException"/>.
    /// </summary>
    public static SessionPage Read(JsonNode? node, string what)
    {
        if (node is not JsonObject o || o["data"] is not JsonArray data || o["cursor"] is not JsonObject cursor)
        {
            throw SessionInfo.Bad(what, "the page is not an object with a data array and a cursor object");
        }

        string? next = null;
        if (cursor.TryGetPropertyValue("next", out JsonNode? n) && n is not null)
        {
            next = n is JsonValue v && v.TryGetValue(out string? s) && s is { Length: > 0 }
                ? s
                : throw SessionInfo.Bad(what, "cursor.next is not a non-empty string");
        }

        return new SessionPage([.. data.Select(item => SessionInfo.Read(item, what))], next);
    }
}
