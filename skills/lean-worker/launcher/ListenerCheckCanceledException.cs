// The listener check ended by its caller's cancellation (for example the probe's 5 s of spec S4) while a retryable
// finding was pending (the server side still in SYN_RECV, not accepted yet, ...): still an OperationCanceledException
// with the caller's token, so every cancellation path treats it as before, carrying that finding so the exit-8 "no
// answer" can name it (ListenerCheck.LastFinding, V2Call).

namespace LeanWorker;

/// <summary>
/// A cancellation of <see cref="ListenerCheck.VerifyAsync"/> while <see cref="Finding"/> was the check's last refusal
/// reason.
/// </summary>
internal sealed class ListenerCheckCanceledException : OperationCanceledException
{
    public ListenerCheckCanceledException(string finding, OperationCanceledException inner)
        : base("the listener check was cancelled; its last finding: " + finding, inner, inner?.CancellationToken ?? CancellationToken.None) => Finding = finding;

    /// <summary>
    /// The check's last refusal reason.
    /// </summary>
    public string Finding { get; }
}
