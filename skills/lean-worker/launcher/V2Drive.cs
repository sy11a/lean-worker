namespace LeanWorker;

/// <summary>
/// What <see cref="WorkerProcess.RunAsync"/> needs to run an opencode 2 run client (spec L1-L4, W5): the run ends when
/// the session ends (<paramref name="sessionEnded"/>, the follower's), not when the client exits; a stop the follower
/// asks for (<see cref="Request"/>: the cap, no-usage, a metering failure) or the timeout runs
/// <paramref name="stop"/> (<see cref="V2Stop"/>: interrupt, wait, SIGTERM, SIGKILL) instead of v1's tree kill.
/// </summary>
internal sealed class V2Drive(Task sessionEnded, Func<IStopTarget, string, Task> stop)
{
    /// <summary>
    /// How long the client may take to exit on its own after the session ended, before it is stopped.
    /// </summary>
    public static readonly TimeSpan ClientGrace = TimeSpan.FromSeconds(30);

    private readonly TaskCompletionSource<WorkerStop> _requested = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task SessionEnded { get; } = sessionEnded;

    public Func<IStopTarget, string, Task> Stop { get; } = stop;

    /// <summary>
    /// The first stop asked for (later ones change nothing).
    /// </summary>
    public Task<WorkerStop> Requested => _requested.Task;

    public void Request(WorkerStop reason) => _ = _requested.TrySetResult(reason);
}
