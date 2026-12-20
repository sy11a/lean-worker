// One opencode 2 session as the launcher reads it (Session.Info of the 2.4.2 openapi.json; api.json's
// "GET /api/session/<id>"; MEASURED.md's shapes): the keys it uses, checked; every other key ignored. Required: id
// (Session.ID, "ses..."), location.directory, time.created (kept, #228) and time.updated. Optional: time.archived (a number when
// set; R3 archives by PATCH {archived: true}) and metadata (an object, opaque to opencode; JSON null counts as none).
// 2.4.2 has no "lost" state: outcome is succeeded, failed or interrupted, and time has created, updated, busy, idle,
// viewed and archived, nothing else.

using System.Text.Json.Nodes;

namespace LeanWorker;

internal sealed record SessionInfo(string Id, string Directory, bool Archived, JsonObject? Metadata)
{
    /// <summary>
    /// The session in <paramref name="node"/>; a missing required key or a value of another type is a
    /// <see cref="LaunchException"/> naming <paramref name="what"/> (the call it came from).
    /// </summary>
    public static SessionInfo Read(JsonNode? node, string what)
    {
        if (node is not JsonObject o)
        {
            throw Bad(what, "a session is not a JSON object");
        }

        string id = Str(o, "id") is { } s && s.StartsWith("ses", StringComparison.Ordinal) ? s : throw Bad(what, "a session has no id \"ses...\"");
        string directory = o["location"] is JsonObject location && Str(location, "directory") is { Length: > 0 } dir
            ? dir
            : throw Bad(what, $"session {ContextLine.Escape(id)} has no location.directory");
        if (o["time"] is not JsonObject time || !IsNumber(time["created"]) || !IsNumber(time["updated"]))
        {
            throw Bad(what, $"session {ContextLine.Escape(id)} has no time.created and time.updated");
        }

        bool archived = ArchivedOf(time, what, id);

        JsonObject? metadata = o.TryGetPropertyValue("metadata", out JsonNode? m) && m is not null
            ? m as JsonObject ?? throw Bad(what, $"session {ContextLine.Escape(id)} has metadata that is not an object")
            : null;
        JsonNode? revert = o.TryGetPropertyValue("revert", out JsonNode? rv) && rv is not null ? rv : null;
        return new SessionInfo(id, directory, archived, metadata) { Created = CreatedOf(time, what, id), Model = ModelRef(o["model"]), ProjectId = Str(o, "projectID"), Revert = revert };
    }

    /// <summary>
    /// Whether <paramref name="time"/> marks the session archived: <c>time.archived</c> present (a number when set;
    /// R3 archives by PATCH <c>{"archived": true}</c>) — a non-number value there is a shape error.
    /// </summary>
    private static bool ArchivedOf(JsonObject time, string what, string id)
    {
        if (!time.TryGetPropertyValue("archived", out JsonNode? at) || at is null)
        {
            return false;
        }

        return IsNumber(at) ? true : throw Bad(what, $"session {ContextLine.Escape(id)} has a time.archived that is not a number");
    }

    /// <summary>
    /// <c>time.created</c> as a finite number of milliseconds; else a <see cref="LaunchException"/>.
    /// </summary>
    private static double CreatedOf(JsonObject time, string what, string id)
    {
        // Read from its JSON text: a number node built in code (an int, a long) gives no double through TryGetValue.
        return time["created"] is JsonValue c && double.TryParse(c.ToJsonString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double ms)
                                              && double.IsFinite(ms)
            ? ms
            : throw Bad(what, $"session {ContextLine.Escape(id)} has a time.created that is not a finite number");
    }

    /// <summary>
    /// <c>time.created</c> (milliseconds since the epoch, as the server gives it): which of two orchestrator sessions of
    /// a track is older (#228). 0 for a session built in code rather than read.
    /// </summary>
    public double Created { get; init; }

    /// <summary>
    /// The session's model ("provider/model" of a model string, or of a ref {providerID, modelID|id}, as the answer
    /// holds it), null when it names none: the successor's model falls back to it when the predecessor's newest
    /// finished assistant message names none (R3's rule, Q8). Kept leniently — every other key of the answer is
    /// ignored, and so is a model of no known shape.
    /// </summary>
    public string? Model { get; init; }

    /// <summary>
    /// The session's project ("projectID" of the answer, an opaque string the server scopes session reads by), null
    /// when the answer names none. Measured live 2026-12-20 (the fleet 2.4.2 after the reinstall): a session-scoped
    /// read without the project context answers a scaffold row with null metadata, null location and no permissions,
    /// so every session-scoped call the launcher makes carries the project it learned (see Opencode2Api).
    /// </summary>
    public string? ProjectId { get; init; }

    /// <summary>
    /// The session row's <c>revert</c> as the answer holds it, null when absent or null: non-null while a revert
    /// boundary is STAGED on the session (R9's measured seam — "the staged boundary shows on the session row as
    /// <c>revert</c>"; the commit clears it to null). Read leniently (the shape is not checked: every caller asks
    /// "is a boundary standing?"), like every key the launcher reads no stricter shape of.
    /// </summary>
    public JsonNode? Revert { get; init; }

    /// <summary>
    /// "provider/model" of a model value: the text itself, or a ref {providerID, modelID|id} (or {provider: {id}, id})
    /// as the create body and the message reads hold it; null when neither shape holds.
    /// </summary>
    internal static string? ModelRef(JsonNode? node)
    {
        return node switch
        {
            JsonValue v when v.TryGetValue(out string? s) && s.Length > 0 => s,
            JsonObject o => (Str(o, "providerID") ?? (o["provider"] is JsonObject p ? Str(p, "id") : null)) is { Length: > 0 } provider
                && (Str(o, "modelID") ?? Str(o, "id")) is { Length: > 0 } id ? provider + "/" + id : null,
            _ => null,
        };
    }

    /// <summary>
    /// The metadata's <c>track</c> when it is a string (any session may hold any metadata; null otherwise).
    /// </summary>
    public string? MetadataTrack => Metadata is { } m ? Str(m, "track") : null;

    internal static LaunchException Bad(string what, string problem) =>
        new($"the opencode 2 server's answer to {what} does not have the expected shape: {problem}");

    private static string? Str(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue(out string? s) ? s : null;

    private static bool IsNumber(JsonNode? node) => node is JsonValue v && v.GetValueKind() is System.Text.Json.JsonValueKind.Number;
}
