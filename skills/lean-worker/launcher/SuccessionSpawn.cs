namespace LeanWorker;

/// <summary>
/// The spawn the ladder (slice 3) executes: the deterministic ids, the successor's metadata (inherited, or
/// synthesised per Q1 when the predecessor is not the plugin's), its directory and the handoff path.
/// </summary>
internal sealed record SuccessionSpawn(string PredecessorId, string SuccessorId, SessionMeta Meta, string Directory, string HandoffPath, string? Model);
