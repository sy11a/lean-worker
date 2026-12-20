namespace LeanWorker;

/// <summary>
/// The spawn the ladder (slice 3) executes: the deterministic ids, the successor's metadata (inherited, or
/// synthesised per Q1 when the predecessor is not the plugin's), its directory and the handoff path. The model is
/// R3's rule (Q8): the predecessor's newest finished assistant message's "provider/model", else the predecessor
/// session's, else none. The next round is the handoff declaration's digest (WP-L4's shape) the steer carries.
/// </summary>
internal sealed record SuccessionSpawn(string PredecessorId, string SuccessorId, SessionMeta Meta, string Directory, string HandoffPath, string? Model, string? NextRound = null);
