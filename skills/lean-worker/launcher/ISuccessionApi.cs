// The read model of the succession decision (spec R7, design §3.1): what the six-part signal reads per track, from
// the server and the filesystem, never from a cache. SuccessionCommand's adapter binds Opencode2Api (the verified
// connection), the context line, #298's handoff read and the track registry to it; a unit test gives a fake (the
// IWakeSessions pattern) and scripts every row of the decision table.

using System.Text.Json.Nodes;

namespace LeanWorker;

internal interface ISuccessionApi
{
    /// <summary>
    /// The first page of <c>GET /api/session?parentID=null&amp;archived=false</c> (<paramref name="cursor"/> null), or
    /// the page <paramref name="cursor"/> (a previous page's <c>cursor.next</c>) names (I7). The plan pages to the end
    /// itself, at most <see cref="SuccessionPlan.MaxPages"/> pages.
    /// </summary>
    Task<SessionPage> ListSessionsAsync(string? cursor, CancellationToken cancellationToken);

    /// <summary>
    /// The archived listing (<c>archived=true</c>), which the loop guard's 24 h cap reads. The default models a
    /// server with no archived root session: one empty last page.
    /// </summary>
    Task<SessionPage> ListArchivedSessionsAsync(string? cursor, CancellationToken cancellationToken) =>
        Task.FromResult(new SessionPage([], Next: null));

    /// <summary>
    /// <c>GET /api/session/&lt;id&gt;</c>: the session, or null when the server answers 404. Signal 6 asks it for the
    /// successor's deterministic id: a 200 resumes the ladder at its step, it does not skip.
    /// </summary>
    Task<SessionInfo?> GetSessionAsync(string id, CancellationToken cancellationToken);

    /// <summary>
    /// Teaches the connection the project context the caller holds for session <paramref name="id"/> (signals 1 and
    /// 6 ask it for the successor's deterministic id: an archived successor is in no live list, and its project is
    /// the candidate's own answer's — the spawn ran in the predecessor's project), so the read that follows is
    /// scoped. The real server keeps the learned map; this default models a fake that keeps none: its reads go
    /// without the header, the pre-scoping shape.
    /// </summary>
    void Seed(string id, string? project) => _ = (id, project);

    /// <summary>
    /// <c>GET /api/session/&lt;id&gt;/message</c>, every page, oldest first: the fill and the crossing step, the
    /// handoff's write evidence, the ended turn, the finished steps the loop guard counts.
    /// </summary>
    Task<IReadOnlyList<JsonObject>> MessagesAsync(string id, CancellationToken cancellationToken);

    /// <summary>
    /// Whether <c>GET /api/session/active</c> lists <paramref name="id"/> (signal 3's second leg).
    /// </summary>
    Task<bool> IsActiveAsync(string id, CancellationToken cancellationToken);

    /// <summary>
    /// <c>GET /api/model?location[directory]=&lt;directory&gt;</c>: the answer the R2 divisor reads
    /// (<see cref="ModelLimits.FromApiModel"/>), null when the call fails — the fill is then unreadable and the
    /// session is not exhausted (fail closed).
    /// </summary>
    Task<JsonNode?> ModelsAsync(string directory, CancellationToken cancellationToken);

    /// <summary>
    /// The model's line and window (<c>context-line --model … --json</c>'s resolved: the line the fill meets and the
    /// window that is the divisor when GET /api/model lists no limit, #280), null when they cannot be read (fail
    /// closed, C3: not exhausted).
    /// </summary>
    ContextLineResolution? LineFor(string model);

    /// <summary>
    /// The handoff file read back through #298's safe open.
    /// </summary>
    SuccessionHandoffRead ReadHandoff(string path);

    /// <summary>
    /// The registered repository root of a track's repo part, asked with the owner session's own directory
    /// (repositories.json's entry — the track registry the Q1 ruling synthesises the successor's handoff path from:
    /// <c>&lt;root&gt;/.lean-worker/handoff.md</c>). The registry stores only the entry's identity (its git common
    /// dir), not the root; the root the track's handoff convention lives under is the session's own directory when
    /// that directory belongs to the registered repo — a linked worktree's root is the worktree, not the common dir.
    /// Null when the repo is not registered, the registry or git cannot be read, or the directory cannot be shown to
    /// belong to the registered repo (the path then cannot be synthesised and the verb refuses; the succession never
    /// invents a handoff).
    /// </summary>
    Task<string?> RegisteredRootAsync(string repo, string directory);

    /// <summary>
    /// Whether the reload plugin covers a session at <paramref name="directory"/>: the plugin is listed ACTIVE there
    /// from its pinned folder (<c>GET /api/plugin?location[directory]=&lt;directory&gt;</c>, matched by
    /// <see cref="OrchestratorReads.ReloadProblem"/>'s rule — R1's own location check). R9's transition rule (the
    /// re-review 4's follow-up 5): the revert arm REFUSES on a covered session until the plugin-obligations slice
    /// deploys the arbitration hold and the revert detection — the plugin's built drive would fork the track against
    /// a mid-flight revert, and its kept marks would block the new life — and the landed fallback runs there
    /// unchanged. Fail closed: a cover check that cannot be read counts covered. The default (a fake that keeps no
    /// plugin list) models covered, so the landed fakes' decisions stay the fallback's; the revert arm's tests give
    /// a fake that answers false.
    /// </summary>
    Task<bool> ReloadCoversAsync(string directory, CancellationToken cancellationToken) => Task.FromResult(true);
}
