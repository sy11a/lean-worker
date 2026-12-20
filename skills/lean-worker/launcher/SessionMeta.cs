// The metadata the launcher puts on every opencode 2 session it creates (spec I4, I6, plan G6), read and written
// strictly: {track, role, run, owner, generation, runDir?, handoff?, predecessor?, blocked?}. A worker carries runDir (the guard
// needs its report.md path), an orchestrator carries handoff (R2 reads the handoff path from here); a successor (I6)
// carries predecessor. Opencode keeps metadata opaque, so a session made by someone else (a TUI's own session, another
// tool) may hold anything: TrackSessions reads this shape only for sessions whose metadata names the track it looks
// for. Unknown keys are refused. W2's blocked ("budget", a worker's only) is set by the launcher's PATCH at the cap, never
// on create. R4's reloadFailed ({at, cause}, an orchestrator's only) is written by the reload plugin (P3-13), never by the
// launcher: it is read so that a track whose reload failed is still found (I3, K3), and kept on a write-back.
//
// The session id is chosen by the launcher (I4): "ses_lw" + the first 24 hex digits of SHA-256 of "<track>/<run>", the
// input and digits of K2's message id ("msg_lw" + the same digits). POST /api/session with an id that exists returns
// that session unchanged, so a create is always confirmed against this metadata (Opencode2Api.ConfirmAsync).

using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace LeanWorker;

internal sealed record SessionMeta(string Track, string Role, string Run, string Owner, int Generation, string? RunDir, string? Handoff, string? Predecessor)
{
    /// <summary>
    /// W2: <c>blocked</c>, set by the launcher's PATCH at the cap (only on a worker, only <see cref="BlockedBudget"/>);
    /// the guard then refuses every tool but a write of <c>&lt;runDir&gt;/report.md</c>. Null on create.
    /// </summary>
    public string? Blocked { get; init; }

    /// <summary>
    /// R4: the cause of <c>reloadFailed</c> (<c>no-handoff</c>, <c>successor-create</c>, <c>successor-first-step</c>, or
    /// what the plugin wrote, at most <see cref="MaxReloadText"/> characters), null when the key is absent or null.
    /// </summary>
    public string? ReloadFailedCause { get; init; }

    /// <summary>
    /// R4: the <c>at</c> of <c>reloadFailed</c> (the plugin writes an ISO 8601 time), null when absent.
    /// </summary>
    public string? ReloadFailedAt { get; init; }

    /// <summary>
    /// The longest <c>reloadFailed</c> text kept (a longer one is cut).
    /// </summary>
    public const int MaxReloadText = 100;

    /// <summary>
    /// The one value of <see cref="Blocked"/> (W2).
    /// </summary>
    public const string BlockedBudget = "budget";

    /// <summary>
    /// This metadata with <c>blocked: "budget"</c> (W2), checked.
    /// </summary>
    public SessionMeta WithBudgetBlock() => Checked(this with { Blocked = BlockedBudget });

    /// <summary>
    /// The id of the cap's one steer to the worker session of run <paramref name="run"/> (W2): <c>msg_lw</c> + 24 hex of
    /// SHA-256 of <c>&lt;track&gt;/&lt;run&gt;/budget</c>, never a wake's id (a run id holds no '/'), so a retry with
    /// it never doubles the turn (K5 b).
    /// </summary>
    public static string BudgetSteerId(string track, string run) => MessageIdPrefix + Hash(track, run + "/budget");

    public const string Worker = "worker";
    public const string Orchestrator = "orchestrator";

    /// <summary>
    /// The prefix of a launcher-chosen session id (I4, measured on 2.4.2 in HX-R3-succession).
    /// </summary>
    public const string SessionIdPrefix = "ses_lw";

    /// <summary>
    /// The prefix of a launcher-chosen message id (K2).
    /// </summary>
    public const string MessageIdPrefix = "msg_lw";

    private const int HashDigits = 24;

    private static readonly HashSet<string> _keys = new(StringComparer.Ordinal)
    {
        "track", "role", "run", "owner", "generation", "runDir", "handoff", "predecessor", "blocked", "reloadFailed",
    };

    /// <summary>
    /// A worker session's metadata (I4): its track is the owner track (the role tells a worker from the orchestrator
    /// of the same track, I3 and K3 match <c>role: orchestrator</c>).
    /// </summary>
    public static SessionMeta ForWorker(string ownerTrack, string run, int generation, string runDir) =>
        Checked(new SessionMeta(ownerTrack, Worker, run, ownerTrack, generation, runDir, Handoff: null, Predecessor: null));

    /// <summary>
    /// An orchestrator session's metadata (I2, G6, G7): an orchestrator owns its own track.
    /// </summary>
    public static SessionMeta ForOrchestrator(string track, string run, int generation, string handoff, string? predecessor = null) =>
        Checked(new SessionMeta(track, Orchestrator, run, track, generation, RunDir: null, handoff, predecessor));

    /// <summary>
    /// The session id of this metadata: <see cref="SessionId(string, string)"/> of its track and run.
    /// </summary>
    public string SessionId() => SessionId(Track, Run);

    /// <summary>
    /// <c>ses_lw</c> + the first 24 hex digits (lower case) of SHA-256 of <c>&lt;track&gt;/&lt;run&gt;</c> (I4, as K2).
    /// </summary>
    public static string SessionId(string track, string run) => SessionIdPrefix + Hash(track, run);

    /// <summary>
    /// <c>msg_lw</c> + the same digits (K2): the id of the wake for run <paramref name="run"/> of owner track
    /// <paramref name="track"/>.
    /// </summary>
    public static string MessageId(string track, string run) => MessageIdPrefix + Hash(track, run);

    /// <summary>
    /// The id of a succession's successor session (I6's digits with the generation, spec R7): <see cref="SessionIdPrefix"/>
    /// + 24 hex of SHA-256 of <c>&lt;track&gt;/&lt;run&gt;#&lt;generation&gt;</c> — the same in the reload plugin (R3) and
    /// in the succeed verb, so the two race harmlessly on one id and the server answers an existing one unchanged.
    /// </summary>
    public static string SuccessorId(string track, string run, int generation) =>
        SessionIdPrefix + Hash(track, run + "#" + generation.ToString(CultureInfo.InvariantCulture));

    /// <summary>
    /// The id of the succession's prompt to the successor (R7's ladder): <see cref="MessageIdPrefix"/> + 24 hex of
    /// SHA-256 of the successor id NUL <c>succession</c> (the plugin's steer id inputs), so a double delivery is the
    /// server's id dedupe no-op.
    /// </summary>
    public static string SuccessionSteerId(string successorId) => MessageIdPrefix + HashNull(successorId, "succession");

    /// <summary>
    /// The id of the line steer the reload plugin posts at the context line (R2): <see cref="MessageIdPrefix"/> + 24
    /// hex of SHA-256 of the session id NUL <c>line</c>. A session whose messages list it was blocked at its line.
    /// This is the UNSALTED shape — the first life's key, the current plugin's. The salted shape of a later life is
    /// <see cref="SaltedLineSteerId"/>; the verb matches BOTH (R9 (a)'s transition rule).
    /// </summary>
    public static string LineSteerId(string sessionId) => MessageIdPrefix + HashNull(sessionId, "line");

    /// <summary>
    /// The id of the line steer of a life whose oldest row is <paramref name="oldestRowId"/> (R9 (a), the salted
    /// shape): <see cref="MessageIdPrefix"/> + 24 hex of SHA-256 of the session id NUL <c>line</c> NUL the oldest-row
    /// id — the same three-part shape the post-revert prompt id of R9 (c) salts with. It CHANGES across a revert (a
    /// commit on the oldest row empties the listing; the new life's oldest row is a new row), so the new life's
    /// handoff steer is not dropped as a duplicate of the previous life's. The LAUNCHER never generates this key (no
    /// steer is posted under it — the plugin-obligations slice's build posts the salted ones); the verb computes it
    /// only to MATCH a listed steer, both shapes at once, so a salted plugin and the current plugin are both found
    /// (R9 (a)'s transition rule, the design's dependency line: no salted plugin build before this read is published).
    /// </summary>
    public static string SaltedLineSteerId(string sessionId, string oldestRowId) => MessageIdPrefix + HashNull(sessionId, "line\0" + oldestRowId);

    /// <summary>
    /// The id of the post-revert succession prompt (R9 (c)): <see cref="MessageIdPrefix"/> + 24 hex of SHA-256 of the
    /// session id NUL <c>succession</c> NUL the boundary target — the session is its own successor, no separate
    /// successor id enters the hash, and the salt is the boundary target the stage call itself names (the REVERTED
    /// life's oldest row). It differs per life (each life stages on its own oldest row), so a second revert-restart
    /// never reuses a prompt id an earlier life already delivered.
    /// </summary>
    public static string RevertPromptId(string sessionId, string boundaryTarget) => MessageIdPrefix + HashNull(sessionId, "succession\0" + boundaryTarget);

    private static string Hash(string track, string run)
    {
        ArgumentNullException.ThrowIfNull(track);
        ArgumentNullException.ThrowIfNull(run);
        return Convert.ToHexString(SHA256.HashData(Json.Utf8.GetBytes(track + "/" + run)))[..HashDigits].ToLowerInvariant();
    }

    private static string HashNull(string a, string b) =>
        Convert.ToHexString(SHA256.HashData(Json.Utf8.GetBytes(a + "\0" + b)))[..HashDigits].ToLowerInvariant();

    /// <summary>
    /// The metadata object as it is sent: the five keys, then the optional ones that are set.
    /// </summary>
    public JsonObject ToJson()
    {
        JsonObject o = new()
        {
            ["track"] = Track,
            ["role"] = Role,
            ["run"] = Run,
            ["owner"] = Owner,
            ["generation"] = Generation,
        };
        (string Key, string? Value)[] optional = [("runDir", RunDir), ("handoff", Handoff), ("predecessor", Predecessor), ("blocked", Blocked)];
        foreach ((string key, string? value) in optional.Where(p => p.Value is not null))
        {
            o[key] = value;
        }

        if (ReloadFailedCause is not null)
        {
            o["reloadFailed"] = new JsonObject { ["at"] = ReloadFailedAt, ["cause"] = ReloadFailedCause };
        }

        return o;
    }

    /// <summary>
    /// The metadata in <paramref name="o"/>, checked as <see cref="Checked"/> does; any other key, a missing required
    /// key or a value of another type is a <see cref="LaunchException"/> naming <paramref name="session"/>.
    /// </summary>
    public static SessionMeta Read(JsonObject o, string session)
    {
        ArgumentNullException.ThrowIfNull(o);
        string where = $"the metadata of session {ContextLine.Escape(session)}";
        foreach ((string key, JsonNode? _) in o)
        {
            if (!_keys.Contains(key))
            {
                throw new LaunchException($"{where} has the unknown key \"{ContextLine.Escape(key)}\"");
            }
        }

        if (o["generation"] is not JsonValue g || !g.TryGetValue(out int generation))
        {
            throw new LaunchException($"{where} has no integer \"generation\"");
        }

        try
        {
            (string? at, string? cause) = ReloadFailed(o);
            return Checked(new SessionMeta(Required(o, "track"), Required(o, "role"), Required(o, "run"),
                Required(o, "owner"), generation, Optional(o, "runDir"), Optional(o, "handoff"), Optional(o, "predecessor"))
            {
                Blocked = Optional(o, "blocked"),
                ReloadFailedAt = at,
                ReloadFailedCause = cause,
            });
        }
        catch (LaunchException ex)
        {
            throw new LaunchException($"{where} is not the launcher's: {ex.Message}");
        }
    }

    /// <summary>
    /// <paramref name="meta"/> when it holds: track and owner are track names (I1), role is worker or orchestrator,
    /// run is a run id (<see cref="OwnerKeys.RunId"/>), generation is 1 or more; a worker has an absolute runDir and no
    /// handoff, an orchestrator an absolute handoff and no runDir; a predecessor is a session id and comes only with a
    /// generation above 1.
    /// </summary>
    public static SessionMeta Checked(SessionMeta meta)
    {
        ArgumentNullException.ThrowIfNull(meta);
        if (!OwnerKeys.ValidTrack(meta.Track) || !OwnerKeys.ValidTrack(meta.Owner))
        {
            throw new LaunchException("track and owner must be track names <repo> or <repo>/<name> (I1)");
        }

        if (OwnerKeys.RunId(meta.Run) is null)
        {
            throw new LaunchException($"the run \"{ContextLine.Escape(meta.Run)}\" is not a run id (letters, digits, '.', '_' and '-')");
        }

        if (meta.Generation < 1)
        {
            throw new LaunchException("the generation must be 1 or more");
        }

        CheckRole(meta);
        if (meta.Blocked is { } blocked && (!string.Equals(blocked, BlockedBudget, StringComparison.Ordinal) || meta.Role is not Worker))
        {
            throw new LaunchException($"blocked is \"{BlockedBudget}\" on a worker session only (W2)");
        }

        if (meta.Predecessor is { } predecessor && (meta.Generation < 2 || !predecessor.StartsWith("ses", StringComparison.Ordinal)))
        {
            throw new LaunchException("a predecessor is a session id (ses...) and comes with a generation above 1 (I6)");
        }

        return meta;
    }

    /// <summary>
    /// G6: a worker carries an absolute runDir and no handoff, an orchestrator an absolute handoff and no runDir.
    /// </summary>
    private static void CheckRole(SessionMeta meta)
    {
        switch (meta.Role)
        {
            case Worker when !Absolute(meta.RunDir) || meta.Handoff is not null:
                throw new LaunchException("a worker session carries an absolute runDir and no handoff (G6)");
            case Orchestrator when !Absolute(meta.Handoff) || meta.RunDir is not null:
                throw new LaunchException("an orchestrator session carries an absolute handoff and no runDir (G6)");
            case Worker or Orchestrator:
                break;
            default:
                throw new LaunchException($"the role \"{ContextLine.Escape(meta.Role)}\" is not {Worker} or {Orchestrator}");
        }
    }

    private static bool Absolute(string? path) => path is not null && Path.IsPathFullyQualified(path);

    /// <summary>
    /// R4's <c>reloadFailed</c>: absent or null is none; an object gives its <c>at</c> and <c>cause</c> (each a string,
    /// cut at <see cref="MaxReloadText"/>; a cause that is not a string reads <c>unknown</c>); a string is the cause
    /// itself; any other value reads <c>unknown</c>. Never refused: a track whose reload failed must stay findable (I3, K3).
    /// </summary>
    private static (string? At, string? Cause) ReloadFailed(JsonObject o)
    {
        if (!o.TryGetPropertyValue("reloadFailed", out JsonNode? node) || node is null)
        {
            return (null, null);
        }

        if (node is not JsonObject failed)
        {
            return (null, Text(node) ?? "unknown");
        }

        return (Text(failed["at"]), Text(failed["cause"]) ?? "unknown");

        static string? Text(JsonNode? n) => n is JsonValue v && v.TryGetValue(out string? s) && s.Length > 0 ? TerminalText.Clean(s, MaxReloadText) : null;
    }

    private static string Required(JsonObject o, string key) =>
        Optional(o, key) ?? throw new LaunchException($"it has no string \"{key}\"");

    private static string? Optional(JsonObject o, string key)
    {
        if (!o.TryGetPropertyValue(key, out JsonNode? node))
        {
            return null;
        }

        return node is JsonValue v && v.TryGetValue(out string? s) && s is not null
            ? s
            : throw new LaunchException($"its \"{key}\" is not a string");
    }
}
