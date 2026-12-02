namespace LeanWorker;

/// <summary>
/// What <see cref="WorkerProcess.RunAsync"/> needs to run an opencode 2 run client (spec L1-L4, W5): the run ends when
/// the session ends (<see cref="WaitSessionEnded"/>, the follower's), not when the client exits; a stop the follower
/// asks for (<see cref="Request"/>: the cap, no-usage, a metering failure; it cancels <see cref="Requested"/>) or the
/// timeout runs <see cref="Stop"/> (<see cref="V2Stop"/>: interrupt, wait, SIGTERM, SIGKILL) instead of v1's tree kill.
/// A client that exits before the session's end asks <see cref="ClientExited"/> whether the run goes on (the session
/// runs) or ended (crashed: it never ran). Every end other than the session's own (<see cref="EndedOnItsOwn"/>) runs
/// <see cref="Stop"/> (N1: <see cref="WorkerProcess"/>'s FeedAndFollowAsync, the one place); <see cref="Interrupt"/> is
/// the fallback when that stop itself fails on a launcher failure.
/// </summary>
internal sealed class V2Drive(Func<CancellationToken, Task> waitSessionEnded, Func<IStopTarget, string, Task> stop,
                              Func<int, CancellationToken, Task<bool>> clientExited, Func<Task> interrupt, Func<bool> endedOnItsOwn,
                              V2FinalTurn? finalTurn = null) : IDisposable
{
    /// <summary>
    /// W2: the cap's final turn of the run, or null. Once it started, the run's end always runs <see cref="Stop"/>
    /// (step 5), also after the session ended on its own, and only after its lock and steer are done
    /// (<see cref="V2FinalTurn.CloseAsync"/>), so no steer reaches the session after the stop.
    /// </summary>
    public V2FinalTurn? FinalTurn { get; } = finalTurn;

    /// <summary>
    /// Whether the session ended with its own outcome (succeeded, failed, interrupted), not the follower's crashed.
    /// </summary>
    public bool EndedOnItsOwn => endedOnItsOwn();

    /// <summary>
    /// The client exited with the code before the session's end: true when the run goes on (the session runs), false
    /// when the run ended (the session's end is then recorded as crashed).
    /// </summary>
    public Func<int, CancellationToken, Task<bool>> ClientExited { get; } = clientExited;

    /// <summary>
    /// The interrupt alone (best effort; it never throws), for a path that fails before or inside <see cref="Stop"/>.
    /// </summary>
    public Func<Task> Interrupt { get; } = interrupt;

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
