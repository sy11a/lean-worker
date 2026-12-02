namespace LeanWorker;

/// <summary>
/// The runner of <c>msg-relay</c> for a wake to a Claude owner (spec K3, plan A9): <see cref="WakeRelay"/> is the real
/// one (a child process, argv only); a unit test gives a fake.
/// </summary>
internal interface IWakeRelay
{
    /// <summary>
    /// Runs <paramref name="command"/> (an absolute path; the real runner starts nothing else and returns null) with <paramref name="arguments"/> and no
    /// shell, for at most <paramref name="timeout"/>; returns its exit code (0: delivered), or null when it could not be
    /// started or did not end in time (it is killed then). <paramref name="cancellationToken"/> kills it too and throws.
    /// </summary>
    Task<int?> RunAsync(string command, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken);
}
