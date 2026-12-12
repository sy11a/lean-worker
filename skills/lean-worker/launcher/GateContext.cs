// What a gate round N+1 needs to know about the chain so far. Round 1 passes null; subsequent rounds are
// built by the launcher from the previous round's GateOutcome. The frozen Specs are round 1's gate
// commands — the launcher uses them instead of re-reading profiles.json, so a worker cannot swap a gate
// command for the next round. The frozen TrustSnapshot, TrustPaths, FixedSources and GatePathNames are round 1's
// before-worker trust snapshot, its fixed trust-path list, those paths' sources and its gate-PATH listing
// — every later round compares against them, so a detached process cannot re-baseline the trust
// check by surviving into the next round. PostGateOutputs
// carries the previous round's post-gate re-hash of the declared outputs that are in the trusted set; the
// next round's baseline is round 1's snapshot with exactly those keys replaced.

namespace LeanWorker;

/// <summary>
/// What a gate round N+1 needs to know about the chain so far. Round 1 passes null; subsequent rounds are
/// built by the launcher from the previous round's <see cref="GateOutcome"/>. The frozen <c>Specs</c>
/// are round 1's gate commands — one spec for the single-command form, one per entry for the commands
/// form: the launcher uses them instead of re-reading <c>profiles.json</c>, so a worker cannot change a
/// gate command for the next round. Each spec also carries the round-1 resolved gate executable
/// (<c>ResolvedExecutable</c>, the absolute path hashed as <c>TrustSource.Executable</c>) and the
/// round-1 gate PATH (<c>GatePath</c>, the absolute-only PATH of the GateTrust header's rule), which
/// every round starts the gate with verbatim — the gate
/// runner never searches PATH again. The frozen
/// <c>TrustSnapshot</c>, <c>TrustPaths</c> and <c>FixedSources</c> are round 1's
/// before-worker trust snapshot, its fixed trust-path list and those paths' sources: every later round
/// compares against round 1's snapshot (before its worker, before its gate,
/// after its gate) instead of taking a fresh baseline that a tampering process could hide in, and the
/// report-path rule reads round 1's sources so a later round cannot re-derive them from a tree the
/// worker has already changed. <c>GatePathNames</c> is round 1's listing of the gate PATH's
/// directories (entry names plus per-entry metadata), the baseline every later round's pre-gate and
/// after-gate listing is compared against.
/// <c>PostGateOutputs</c> is the one patch over that frozen baseline: the
/// declared gate outputs that are in the trusted set, re-hashed after the previous round's clean
/// after-gate check — the gate legitimately rewrote exactly those paths, so their keys carry the
/// post-gate values while everything else keeps round 1's value. The launcher always supplies the
/// trust fields when it continues a chain; they are optional only so a hand-built context can omit
/// them (no trust checks run then).
/// </summary>
internal sealed record GateContext(
    string ChainId,
    int Round,
    List<int> Counts,
    decimal ChainCostUsd,
    string OriginalTask,
    string OriginalName,
    Gate.GateResult Feedback,
    IReadOnlyList<GateSpec> Specs,
    GateTrust.Snapshot? TrustSnapshot = null,
    IReadOnlyList<string>? TrustPaths = null,
    IReadOnlyDictionary<string, HashSet<GateTrust.TrustSource>>? FixedSources = null,
    GateTrust.PathNamesSnapshot? GatePathNames = null,
    GateTrust.Snapshot? PostGateOutputs = null)
{
    /// <summary>
    /// Round 1's model pick (Z54): a later round of the roles model runs it again, never a fresh pick.
    /// </summary>
    public ChainEntry? Picked { get; init; }

    /// <summary>
    /// Round 1's fallback text (Z53): the chain story the wake and the result block keep from round 2 on.
    /// </summary>
    public string Fallback { get; init; } = string.Empty;
}
