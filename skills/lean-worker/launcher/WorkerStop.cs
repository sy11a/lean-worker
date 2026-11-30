namespace LeanWorker;

/// <summary>
/// Why the stream thread stopped the worker (<see cref="WorkerProcess.RunAsync"/>): the line callback asked for it
/// (the meter's cap or its no-usage stop), or metering a line failed.
/// </summary>
internal enum WorkerStop
{
    Meter,
    MeteringFailure,
}
