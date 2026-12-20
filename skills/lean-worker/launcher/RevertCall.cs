// The revert seam's typed outcome (spec R9, L5; the #491 slice 1): the outcome of one revert call. The busy 409
// (`SessionBusyError`) is a TYPED outcome the verb's arm rides out — retried after the session goes idle, bounded —
// never a fatal of the call: it is returned, not thrown. A refused call (any other HTTP error) is returned too: the
// arm's rungs branch on it (a refused stage needs no cleanup, a refused commit — and a stage that answered WRONG —
// clears before the fallback). Only a refusal of the connection itself (exit 8: LaunchRefusedException) and a
// transport failure propagate as exceptions, as every call's does.

namespace LeanWorker;

/// <summary>
/// The outcome of one revert-seam call: <see cref="Done"/> (the stage answered 200 with the staged boundary, the
/// commit and the clear answered 204), <see cref="Busy"/> (the 409 of a session with a turn in flight — ridden out),
/// or <see cref="Refused"/> (any other HTTP error; <see cref="RevertResult.Reason"/> carries it).
/// <see cref="WrongAnswer"/> is not a seam answer of its own: the arm's ride-out maps a <see cref="Done"/> stage
/// answer whose boundary names ANOTHER target than the one asked for to it — the typed signal that a boundary DOES
/// stand (on that other message) and must be cleared before any fallback step.
/// </summary>
internal enum RevertCall
{
    Done,
    Busy,
    Refused,
    WrongAnswer,
}
