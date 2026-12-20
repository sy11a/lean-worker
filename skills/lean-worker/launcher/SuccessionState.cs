// The succession's state row (spec R7, design §3.3-3.4): <state>/succession/<track@>.json, schema
// lean-worker.succession/1 — {schema, track, predecessor, successor, step, attempts, notice?, reason?,
// needsAttention?, at, pendingPrompt?}, mode 0600, written atomically (V2HomeFiles) under a 0700 folder never used
// through a link (the succession lock's folder rules). One row per track: the ladder writes it before the spawn and
// updates it at every step, so a killed verb's row says where it died and `status` (slice 4) and the notices read it
// as a cache. Every decision is re-derived from the server (R3's rule); the row is never a source — a file that
// cannot be read or written costs the notices only and never blocks the ladder.
//
// The ONE exception to "never a source" is R9's pending-prompt rung (the #491 revert seam): the pendingPrompt
// object — {session, target, attempt, at}: the reverted session's id, the boundary target the stage call named, the
// prompt id this attempt derives from them, the ISO time — is AUTHORITATIVE until the rung retires it. It rides the
// SAME row object (follow-up 3 of the re-review 4: the file is per track, so the pending-prompt fields COEXIST with
// the ladder's row — a revert arm's row names the same session for predecessor and successor with step
// "pending-prompt"; a ladder's row never carries the object). The write-back is VERIFIED for this one row (the
// read-back checks THIS attempt's session, target and attempt — a swallowed write or a stale row fails it); every
// other row keeps the swallowed-write posture. "Delete the row" (the rung's retirement) removes exactly the
// pendingPrompt object: the row object itself stays (the ladder's cache carrier), and the ladder's first write
// retires any pendingPrompt by not carrying it — <see cref="With"/> drops it on purpose.

using System.Globalization;
using System.Text.Json.Nodes;

namespace LeanWorker;

internal sealed record SuccessionState(string Schema, string Track, string Predecessor, string Successor, string Step, int Attempts, string? Notice, string? Reason, bool NeedsAttention, string At, PendingPrompt? PendingPrompt = null)
{
    public const string SchemaName = "lean-worker.succession/1";

    /// <summary>
    /// The folder of the state rows under the state root (design §3.3).
    /// </summary>
    public const string FolderName = "succession";

    /// <summary>
    /// The suffix of a row: <c>&lt;track@&gt;.json</c> (the track with every '/' as '@', <see cref="RunRecords.TrackFolder"/>, the succession lock's rule).
    /// </summary>
    public const string Suffix = ".json";

    /// <summary>
    /// The path of <paramref name="track"/>'s row under the state root <paramref name="stateRoot"/>.
    /// </summary>
    public static string PathFor(string stateRoot, string track) =>
        Path.Combine(stateRoot, FolderName, RunRecords.TrackFolder(track) + Suffix);

    /// <summary>
    /// The row as it is written: the design's five keys ({predecessor, successor, step, attempts, at}) with the
    /// schema and track, then notice, reason and needsAttention when set (the failed step's row carries its reason).
    /// </summary>
    public JsonObject ToJson()
    {
        JsonObject o = new()
        {
            ["schema"] = Schema,
            ["track"] = Track,
            ["predecessor"] = Predecessor,
            ["successor"] = Successor,
            ["step"] = Step,
            ["attempts"] = Attempts,
        };
        if (Notice is { } notice)
        {
            o["notice"] = notice;
        }

        if (Reason is { } reason)
        {
            o["reason"] = reason;
        }

        if (NeedsAttention)
        {
            o["needsAttention"] = true;
        }

        if (PendingPrompt is { } pending)
        {
            o["pendingPrompt"] = new JsonObject
            {
                ["session"] = pending.Session,
                ["target"] = pending.Target,
                ["attempt"] = pending.Attempt,
                ["handoff"] = pending.Handoff,
                ["at"] = pending.At,
            };
        }

        o["at"] = At;
        return o;
    }

    /// <summary>
    /// The row in <paramref name="node"/>, or null when it is not a row of this shape (a cache is read leniently:
    /// an unreadable row costs the notices, never a decision).
    /// </summary>
    public static SuccessionState? Read(JsonNode? node)
    {
        if (node is not JsonObject o
            || Json.Str(o, "schema") is not { } schema || schema is not SchemaName
            || Json.Str(o, "predecessor") is not { } predecessor
            || Json.Str(o, "successor") is not { } successor
            || Json.Str(o, "step") is not { } step
            || o["attempts"] is not JsonValue attempts || !attempts.TryGetValue(out int count)
            || Json.Str(o, "at") is not { } at)
        {
            return null;
        }

        return new SuccessionState(schema, Json.Str(o, "track") ?? string.Empty, predecessor, successor, step, Math.Max(0, count),
            Json.Str(o, "notice"), Json.Str(o, "reason"), Json.Bool(o, "needsAttention"), at, PendingPrompt.Read(o));
    }

    /// <summary>
    /// The row read from <paramref name="path"/>, or null when it is absent or not of this shape. A file that cannot
    /// be read is no row (a cache: the ladder runs the same without it).
    /// </summary>
    public static SuccessionState? ReadFile(string path)
    {
        try
        {
            return Read(StrictJson.Parse(File.ReadAllBytes(path)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException
                                   or System.Text.Json.JsonException or LaunchException)
        {
            return null;
        }
    }

    /// <summary>
    /// Writes <paramref name="row"/> to <paramref name="path"/> atomically (mode 0600), the folder made 0700 when
    /// missing and never used through a link. Null path (no state root is known) and a row that cannot be written
    /// are no-ops, noted nowhere: the ladder's posture is the server's state, not this file's.
    /// </summary>
    public static void WriteFile(string? path, SuccessionState row)
    {
        if (path is null || !OperatingSystem.IsLinux())
        {
            return;
        }

        try
        {
            string folder = Path.GetDirectoryName(path)!;
            RefuseLink(folder);
            _ = Directory.CreateDirectory(folder, V2HomeFiles.Mode700);
            RefuseLink(folder);
            V2HomeFiles.WriteAtomic(path, Json.Utf8.GetBytes(row.ToJson().ToJsonString()), V2HomeFiles.Mode600);
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException))
        {
            // A state row that cannot be written never stops the ladder (design §3.3: a cache for status and the
            // notice only); a refusal of the write itself (a link swapped in, an unwritable folder) lands here.
        }
    }

    private static void RefuseLink(string path)
    {
        if (!ResolvedPath.IsLink(path))
        {
            return;
        }

        throw new LaunchException($"{ContextLine.Escape(path)} is a symbolic link; the succession's state row is not written through one (spec R7)");
    }

    /// <summary>
    /// This row at <paramref name="step"/> with the attempt count, the time of <paramref name="clock"/>, and the
    /// failure posture of <paramref name="notice"/> and <paramref name="reason"/> (null: a step on the way, no
    /// failure) — the object the ladder writes at each step. The write DROPS any pendingPrompt the row carried (R9
    /// (d)'s retirement backstop: a ladder row never carries one — a pending-prompt row is retired by being
    /// overwritten without the object).
    /// </summary>
    public SuccessionState With(TimeProvider clock, string step, int attempts, string? notice = null, string? reason = null, bool needsAttention = false) =>
        new(Schema, Track, Predecessor, Successor, step, attempts, notice, reason, needsAttention, IsoTime(clock), PendingPrompt: null);

    /// <summary>
    /// The ISO 8601 UTC time the row's <c>at</c> carries (the plugin writes ISO times into reloadFailed; the row does the same).
    /// </summary>
    public static string IsoTime(TimeProvider clock) =>
        clock.GetUtcNow().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
}
