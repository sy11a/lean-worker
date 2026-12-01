namespace LeanWorker;

/// <summary>
/// What <see cref="WorkerProcess.RunAsync"/> needs to run an opencode 2 run client (spec L1-L4, W5): the run ends when
/// the session ends (<see cref="WaitSessionEnded"/>, the follower's), not when the client exits; a stop the follower
/// asks for (<see cref="Request"/>: the cap, no-usage, a metering failure; it cancels <see cref="Requested"/>) or the
/// timeout runs <see cref="Stop"/> (<see cref="V2Stop"/>: interrupt, wait, SIGTERM, SIGKILL) instead of v1's tree kill.
/// </summary>
internal sealed class V2Drive(Func<CancellationToken, Task> waitSessionEnded, Func<IStopTarget, string, Task> stop) : IDisposable
{
    /// <summary>
    /// How long the client may take to exit on its own after the session ended, before it is stopped.
    /// </summary>
    public static readonly TimeSpan ClientGrace = TimeSpan.FromSeconds(30);

    private readonly CancellationTokenSource _requested = new();
    private readonly object _gate = new();
    private WorkerStop? _reason;

    /// <summary>
    /// Waits for the session's end.
    /// </summary>
    public Func<CancellationToken, Task> WaitSessionEnded { get; } = waitSessionEnded;

    /// <summary>
    /// The stop of the run client for a reason (<see cref="V2Stop.StopAsync"/>).
    /// </summary>
    public Func<IStopTarget, string, Task> Stop { get; } = stop;

    /// <summary>
    /// Cancelled once a stop is asked for.
    /// </summary>
    public CancellationToken Requested => _requested.Token;

    /// <summary>
    /// The first stop asked for (later ones change nothing), or null.
    /// </summary>
    public WorkerStop? Reason
    {
        get
        {
            lock (_gate)
            {
                return _reason;
            }
        }
    }

    public void Request(WorkerStop reason)
    {
        lock (_gate)
        {
            if (_reason is not null)
            {
                return;
            }

            _reason = reason;
        }

        // The callbacks (the launcher's wait, then the stop) run on a pool thread, never on the follower's, which
        // has to go on reading the events the stop waits for.
        _ = _requested.CancelAsync();
    }

    public void Dispose() => _requested.Dispose();
}
