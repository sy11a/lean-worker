namespace LeanWorker;

internal enum SuccessionDeclarationKind
{
    /// <summary>
    /// The handoff declares a next round.
    /// </summary>
    Continue,

    /// <summary>
    /// The handoff declares no mintable work: a parked lane.
    /// </summary>
    None,

    /// <summary>
    /// The handoff carries no Succession: line at all.
    /// </summary>
    Missing,

    /// <summary>
    /// The handoff's Succession: line reads as neither continue nor none.
    /// </summary>
    Malformed,
}
