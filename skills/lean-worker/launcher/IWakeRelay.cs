namespace LeanWorker;

/// <summary>
/// The runner of <c>msg-relay</c> for a wake to a Claude owner (spec K3, plan A9): <see cref="WakeRelay"/> is the real
/// one (a child process, argv only); a unit test gives a fake.
/// </summary>
internal interface IWakeRelay
{
    /// <summary>
    /// Runs <paramref name="command"/> (an absolute path; the real runner starts nothing else) with <paramref name="arguments"/> and no
    /// shell, for at most <paramref name="timeout"/>; returns how it ended (<see cref="RelayRun"/>): its exit code (0:
    /// delivered), killed (its process group) at the time limit (#256: whether it delivered is unknown), or not started.
    /// <paramref name="cancellationToken"/> kills it too: a relay that had started returns <see cref="RelayRun.KilledOnStop"/>
    /// (m3: unknown as well); a cancellation before the start may throw. #319 m4: a runner throws only before the relay
    /// started (the sender retries a throw as a plain failure); once it started, a failure is the ending
    /// <see cref="RelayRun.Faulted"/> (unknown, never run again: a retry could deliver the wake twice).
    /// </summary>
    Task<RelayRun> RunAsync(string command, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken);
}
