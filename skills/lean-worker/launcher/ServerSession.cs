// One opencode 2 session as `status` reads it (spec T1-T3, T8): every key checked on its own, since every answer of the
// server is untrusted input and one bad field must not hide a whole table. Only the id is required (a string "ses..." of
// at most MaxId characters; an item without one is refused and counted, never shown). Any other key of the wrong type,
// out of range or too long is dropped (null), never a crash and never a guess. Unlike SessionMeta.Read (which refuses a
// metadata object it does not own whole), the metadata keys are read one by one too: a session made by another tool may
// hold anything, and the table shows what it can.

using System.Text.Json;
using System.Text.Json.Nodes;

namespace LeanWorker;

internal sealed record ServerSession(string Id)
{
    /// <summary>
    /// The longest session id kept.
    /// </summary>
    public const int MaxId = 128;

    /// <summary>
    /// The longest path (location.directory, metadata.runDir) kept.
    /// </summary>
    public const int MaxPath = 4096;

    /// <summary>
    /// The highest cost kept, in USD; a larger or negative one is dropped.
    /// </summary>
    private const decimal MaxCost = 1_000_000m;

    public string? Directory { get; init; }

    /// <summary>
    /// The session's project ("projectID", the opaque string the server scopes session reads by), lenient like the
    /// record's other keys: null when the answer names none. A watch action seeds it for its target
    /// (<see cref="IStatusServer.Seed(string, string?)"/>), so the action's fresh connection reads scoped.
    /// </summary>
    public string? Project { get; init; }

    public bool Archived { get; init; }

    /// <summary>
    /// <c>time.busy</c>, <c>time.idle</c> and <c>time.updated</c> (milliseconds since the epoch), each when it is a number.
    /// </summary>
    public double? Busy { get; init; }

    public double? Idle { get; init; }

    public double? Updated { get; init; }

    /// <summary>
    /// <c>succeeded</c>, <c>failed</c> or <c>interrupted</c>; null for anything else.
    /// </summary>
    public string? Outcome { get; init; }

    public decimal? Cost { get; init; }

    /// <summary>
    /// <c>metadata.track</c> when it is a track name (I1).
    /// </summary>
    public string? Track { get; init; }

    /// <summary>
    /// <c>metadata.role</c> when it is worker or orchestrator.
    /// </summary>
    public string? Role { get; init; }

    /// <summary>
    /// <c>metadata.run</c> when it is a run id.
    /// </summary>
    public string? Run { get; init; }

    public int? Generation { get; init; }

    /// <summary>
    /// <c>metadata.runDir</c> when it is an absolute path.
    /// </summary>
    public string? RunDir { get; init; }

    /// <summary>
    /// R4: <c>metadata.reloadFailed</c> is set (any value but null): the track's reload failed (T8).
    /// </summary>
    public bool ReloadFailed { get; init; }

    /// <summary>
    /// R4: <c>metadata.reloadFailed.cause</c> when it is a string, or <c>reloadFailed</c> itself when it is one (cut at
    /// <see cref="SessionMeta.MaxReloadText"/>, cleaned for the terminal); null otherwise (the mark then shows no cause).
    /// </summary>
    public string? ReloadFailedCause { get; init; }

    /// <summary>
    /// Busy without a later idle: an execution started and has not ended (or was cut by a server restart, S6).
    /// </summary>
    public bool BusyWithoutIdle => Busy is { } busy && (Idle is not { } idle || idle < busy);

    /// <summary>
    /// The session in <paramref name="node"/>, or null when it has no usable id.
    /// </summary>
    public static ServerSession? Read(JsonNode? node)
    {
        if (node is not JsonObject o || Str(o, "id", MaxId) is not { } id || !id.StartsWith("ses", StringComparison.Ordinal))
        {
            return null;
        }

        JsonObject? time = o["time"] as JsonObject;
        ServerSession s = new(id)
        {
            Directory = o["location"] is JsonObject location ? Str(location, "directory", MaxPath) : null,
            Project = Str(o, "projectID", MaxId),
            Archived = time is not null && Number(time["archived"]) is not null,
            Busy = Number(time?["busy"]),
            Idle = Number(time?["idle"]),
            Updated = Number(time?["updated"]),
            Outcome = Str(o, "outcome", 16) is "succeeded" or "failed" or "interrupted" ? Str(o, "outcome", 16) : null,
            Cost = Number(o["cost"]) is { } c && c >= 0 && c <= (double)MaxCost ? (decimal)c : null,
        };
        return o["metadata"] is JsonObject meta ? WithMeta(s, meta) : s;
    }

    private static ServerSession WithMeta(ServerSession s, JsonObject meta)
    {
        string? runDir = Str(meta, "runDir", MaxPath);
        JsonNode? failed = meta.TryGetPropertyValue("reloadFailed", out JsonNode? value) ? value : null;
        return s with
        {
            Track = Str(meta, "track", 200) is { } track && OwnerKeys.ValidTrack(track) ? track : null,
            Role = Str(meta, "role", 16) is SessionMeta.Worker or SessionMeta.Orchestrator ? Str(meta, "role", 16) : null,
            Run = OwnerKeys.RunId(Str(meta, "run", 200)),
            Generation = meta["generation"] is JsonValue g && g.GetValueKind() is JsonValueKind.Number && g.TryGetValue(out int n) && n >= 1 ? n : null,
            RunDir = runDir is not null && Path.IsPathFullyQualified(runDir) ? runDir : null,
            ReloadFailed = failed is not null,
            ReloadFailedCause = (failed is JsonObject f ? Str(f, "cause", 1000) : Str(meta, "reloadFailed", 1000)) is { } cause ? TerminalText.Clean(cause, SessionMeta.MaxReloadText) : null,
        };
    }

    /// <summary>
    /// The string at <paramref name="key"/> when it is one of 1 to <paramref name="max"/> characters, else null.
    /// </summary>
    internal static string? Str(JsonObject o, string key, int max) =>
        o[key] is JsonValue v && v.GetValueKind() is JsonValueKind.String && v.TryGetValue(out string? s) && s.Length is > 0 && s.Length <= max ? s : null;

    /// <summary>
    /// A finite number, else null.
    /// </summary>
    internal static double? Number(JsonNode? node) =>
        node is JsonValue v && v.GetValueKind() is JsonValueKind.Number && v.TryGetValue(out double d) && double.IsFinite(d) ? d : null;
}
