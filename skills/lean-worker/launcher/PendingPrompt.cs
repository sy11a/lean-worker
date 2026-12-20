// R9's pending-prompt row (the #491 revert seam): the object that rides the succession state file's track row as
// `pendingPrompt` and is the state bullet's ONE authoritative exception (spec R7 as amended r3/r4, design §4
// slice 1). The schema and the coexistence with the ladder's row are documented on <see cref="SuccessionState"/>.

using System.Text.Json.Nodes;

namespace LeanWorker;

/// <summary>
/// R9's pending-prompt row (the #491 revert seam, the state bullet's ONE authoritative exception): what the commit
/// destroys and only this file holds. <see cref="Session"/> is the reverted session's id (the session is its own
/// successor), <see cref="Target"/> the boundary target the stage call named — the row the commit removes from the
/// listing, the id the post-revert prompt's salt (R9 (c)) needs and nothing server-side carries after the commit —
/// <see cref="Attempt"/> the prompt id THIS attempt derives from session and target, and <see cref="Handoff"/> the
/// handoff path the prompt names (the metadata may carry none on the G-c sessions the verb synthesises for, so the
/// row carries what the plan verified). The read-back of the write verifies the first three against the attempt in
/// hand (the re-review 4's follow-up 3: a swallowed write or a stale row of an earlier attempt fails it, and no
/// commit happens without the verified row). <see cref="At"/> is the ISO time the row was persisted at. Retired (the
/// object leaves the track's row) when the prompt is sent, when the commit is proven never to have happened, when a
/// revert-named park wins, or when the needs-attention park drops it (the re-review 4's follow-up 4) — never while
/// a boundary stands.
/// </summary>
internal sealed record PendingPrompt(string Session, string Target, string Attempt, string Handoff, string? At)
{
    /// <summary>
    /// The pendingPrompt object of a row, or null when the row carries none or not of this shape (a lenient read:
    /// an object without the required string keys is no pending-prompt row).
    /// </summary>
    public static PendingPrompt? Read(JsonObject row)
    {
        return row["pendingPrompt"] is JsonObject p
            && Json.Str(p, "session") is { Length: > 0 } session
            && Json.Str(p, "target") is { Length: > 0 } target
            && Json.Str(p, "attempt") is { Length: > 0 } attempt
            && Json.Str(p, "handoff") is { Length: > 0 } handoff
            ? new PendingPrompt(session, target, attempt, handoff, Json.Str(p, "at"))
            : null;
    }

    /// <summary>
    /// Whether this row is THIS attempt's: the same session, the same boundary target and the same prompt id the
    /// attempt in hand derives — a stale row of an earlier attempt (a different life's target) does not verify.
    /// </summary>
    public bool Verifies(string session, string target, string attempt)
    {
        return string.Equals(Session, session, StringComparison.Ordinal)
            && string.Equals(Target, target, StringComparison.Ordinal)
            && string.Equals(Attempt, attempt, StringComparison.Ordinal);
    }
}
