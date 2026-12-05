namespace LeanWorker;

/// <summary>
/// How one msg-relay run of a wake ended (<see cref="IWakeRelay.RunAsync"/>, #256): it exited (<see cref="ExitCode"/>,
/// 0: delivered), it started and was killed (its process group) at its time limit or on a stop (m3: whether it delivered
/// is unknown either way), it started and its end could not be followed (#319 m4: unknown too), or it could not be
/// started. No exit code stands for another end.
/// </summary>
internal readonly record struct RelayRun(RelayRun.Ending End, int ExitCode)
{
    /// <summary>
    /// The relay could not be started (or was refused before it was: not an absolute path).
    /// </summary>
    public static RelayRun NotStarted => new(Ending.NotStarted, 0);

    /// <summary>
    /// The relay started and was killed at its time limit.
    /// </summary>
    public static RelayRun KilledOnTimeLimit => new(Ending.KilledOnTimeLimit, 0);

    /// <summary>
    /// m3: the relay started and was killed because the wake was cancelled (the launcher was stopped).
    /// </summary>
    public static RelayRun KilledOnStop => new(Ending.KilledOnStop, 0);

    /// <summary>
    /// #319 m4: the relay started and its end could not be followed (the runner failed after the start): whether it
    /// delivered is unknown, as on a kill; what was left of it was killed.
    /// </summary>
    public static RelayRun Faulted => new(Ending.Faulted, 0);

    /// <summary>
    /// The relay exited with <paramref name="code"/>.
    /// </summary>
    public static RelayRun Exited(int code) => new(Ending.Exited, code);

    /// <summary>
    /// The five ends of a relay run.
    /// </summary>
    internal enum Ending
    {
        /// <summary>
        /// It exited; <see cref="ExitCode"/> is its exit code.
        /// </summary>
        Exited,

        /// <summary>
        /// It started and was killed at its time limit.
        /// </summary>
        KilledOnTimeLimit,

        /// <summary>
        /// It could not be started.
        /// </summary>
        NotStarted,

        /// <summary>
        /// It started and was killed on a stop (the wake's cancellation).
        /// </summary>
        KilledOnStop,

        /// <summary>
        /// #319 m4: it started and the runner failed after the start (whether it delivered is unknown).
        /// </summary>
        Faulted,
    }
}
