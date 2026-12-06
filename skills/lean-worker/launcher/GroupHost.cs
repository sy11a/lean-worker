// What ProcessGroup reads and sends (#318): the process table, the time since boot, the signal to a group, the clock
// of its waits and the launcher's own group. The host's are /proc, the kill program and the system clock; a test gives
// its own, so every route of a group's finish (a process gone mid-scan, a pid reused between the SIGTERM and the
// SIGKILL) can be driven without real races and without a signal to a real group.

namespace LeanWorker;

/// <summary>
/// The process table, clock and signal <see cref="ProcessGroup"/> works with: <see cref="System"/> on the host, a fake in
/// a test.
/// </summary>
internal sealed class GroupHost
{
    /// <summary>
    /// The host's: /proc (<see cref="ProcFs.Host"/>), the kill program by its full path, the system clock.
    /// </summary>
    public static GroupHost System { get; } = new()
    {
        Pids = () => ProcFs.Host.Pids(),
        Stat = pid => ProcFs.Host.Stat(pid),
        Gone = pid => ProcFs.Host.Gone(pid),
        UptimeTicks = () => ProcFs.Host.UptimeTicks(),
        Signal = async (pgid, signal) => await ProcessGroup.SignalAsync(pgid, signal).ConfigureAwait(false),
        Clock = TimeProvider.System,
        OwnGroup = () => ProcessGroup.GroupOf(Environment.ProcessId),
    };

    /// <summary>
    /// The pids of the process table, read once; null when the listing cannot be read.
    /// </summary>
    public required Func<IReadOnlyList<int>?> Pids { get; init; }

    /// <summary>
    /// The stat probe of one process: present, provably absent, or failed.
    /// </summary>
    public required Func<int, ProcProbe> Stat { get; init; }

    /// <summary>
    /// #318 m3: whether a process's entry is provably gone (it exited between the listing and its stat read).
    /// </summary>
    public required Func<int, bool> Gone { get; init; }

    /// <summary>
    /// #318 m2: the time since boot in clock ticks (the unit of a stat line's start time); null when it cannot be told.
    /// </summary>
    public required Func<long?> UptimeTicks { get; init; }

    /// <summary>
    /// Sends a signal (<c>TERM</c> or <c>KILL</c>) to a whole process group.
    /// </summary>
    public required Func<int, string, Task> Signal { get; init; }

    /// <summary>
    /// The clock of the waits between the checks of a group.
    /// </summary>
    public required TimeProvider Clock { get; init; }

    /// <summary>
    /// The launcher's own process group (never signalled); -1 when it cannot be read.
    /// </summary>
    public required Func<int> OwnGroup { get; init; }
}
