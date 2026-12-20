// The revert seam's typed result (spec R9, the #491 slice 1): the outcome to branch on, the staged boundary the
// stage's answer names (null on every other call), and the reason a non-done outcome carries.

namespace LeanWorker;

/// <summary>
/// One revert-seam call's result: the outcome to branch on, the staged boundary the stage's answer names (null on
/// every other call), and the reason a non-done outcome carries.
/// </summary>
internal sealed record RevertResult(RevertCall Outcome, SessionRevert? Staged, string? Reason)
{
    public static RevertResult Done(SessionRevert? staged = null) => new(Outcome: RevertCall.Done, Staged: staged, Reason: null);

    public static RevertResult Busy(string reason) => new(RevertCall.Busy, Staged: null, reason);

    public static RevertResult Refused(string reason) => new(RevertCall.Refused, Staged: null, reason);
}
