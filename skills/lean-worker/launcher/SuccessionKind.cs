namespace LeanWorker;

internal enum SuccessionKind
{
    Spawn,
    Skip,
    Refuse,

    /// <summary>
    /// The primary path's verdict (spec R9, design §4 slice 1): the six-part signal holds, the declaration gate
    /// passed, no successor exists, the reload plugin does not cover the session (R9's transition rule) — the
    /// revert-restart arm runs (<see cref="SuccessionRevert"/>): the session is truncated in place under its own id
    /// and prompted from the handoff. The fallback's spawn plan rides along (<see cref="SuccessionDecision.Spawn"/>)
    /// for the rungs that hand over to the landed ladder. The loop guard does not bound this arm (a revert is not a
    /// spawn: no generation is minted, no cap consumed — the design's Q11 holds the revert's own loop bound).
    /// </summary>
    Revert,
}
