namespace LeanWorker.Tests;

/// <summary>
/// The wake seams of an in-process launch (P3-09, spec K4; plan section 4: through <see cref="Options"/>, never the
/// environment): one send, no wait between sends, a msg-relay runner that never starts a process
/// (<see cref="NoRelay"/>), and a msg-relay lookup that never searches the real PATH (<see cref="FakeRelayPath"/>), so
/// no launch test waits the 3 retries 20 s apart, messages a real relay or depends on the host's PATH.
/// </summary>
internal static class WakeSeams
{
    /// <summary>
    /// The msg-relay path the test lookup answers: absolute, never started (the test runner starts nothing).
    /// </summary>
    public const string FakeRelayPath = "/nonexistent/lean-worker-test/msg-relay";

    /// <summary>
    /// Sets the seams on <paramref name="o"/> (a relay runner or lookup the test set already is kept).
    /// </summary>
    public static void NoWait(Options o)
    {
        ArgumentNullException.ThrowIfNull(o);
        o.WakeRetries = 0;
        o.WakeRetryWait = TimeSpan.Zero;
        o.WakeRelayRunner ??= new NoRelay();
        o.WakeRelayLookup ??= _ => FakeRelayPath;
    }

    /// <summary>
    /// A msg-relay runner that starts nothing and answers "could not be started" (<see cref="RelayRun.NotStarted"/>);
    /// counts its calls.
    /// </summary>
    internal sealed class NoRelay : IWakeRelay
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public Task<RelayRun> RunAsync(string command, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken)
        {
            _ = Interlocked.Increment(ref _calls);
            return Task.FromResult(RelayRun.NotStarted);
        }
    }
}
