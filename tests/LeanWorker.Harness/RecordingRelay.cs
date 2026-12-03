namespace LeanWorker.Harness;

/// <summary>
/// The msg-relay runner of a harness launch (P3-09, spec K3, plan A9): it starts no process, records the command and
/// arguments of each call and answers <see cref="Answer"/> (by default <see cref="RelayRun.NotStarted"/>: could not be started). <see cref="Apply"/> sets the
/// wake's seams of a launch through <see cref="Options"/> only (plan section 4): one send, no wait, this runner; a wake
/// case sets its own retries and wait after it.
/// </summary>
internal sealed class RecordingRelay : IWakeRelay
{
    /// <summary>
    /// The msg-relay path the harness lookup answers: absolute, never started (this runner starts nothing).
    /// </summary>
    public const string RelayPath = "/nonexistent/lean-worker-harness/msg-relay";

    private readonly List<string[]> _calls = [];

    public RelayRun Answer { get; set; } = RelayRun.NotStarted;

    public IReadOnlyList<string[]> Calls
    {
        get
        {
            lock (_calls)
            {
                return [.. _calls];
            }
        }
    }

    /// <summary>
    /// The wake seams of the launch <paramref name="o"/>: no retry, no wait, this runner, and a msg-relay lookup that
    /// answers <see cref="RelayPath"/> without searching the host's PATH (review P3-09 M4).
    /// </summary>
    public void Apply(Options o)
    {
        ArgumentNullException.ThrowIfNull(o);
        o.WakeRetries = 0;
        o.WakeRetryWait = TimeSpan.Zero;
        o.WakeRelayRunner = this;
        o.WakeRelayLookup = _ => RelayPath;
    }

    public Task<RelayRun> RunAsync(string command, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken)
    {
        lock (_calls)
        {
            _calls.Add([command, .. arguments]);
        }

        return Task.FromResult(Answer);
    }
}
