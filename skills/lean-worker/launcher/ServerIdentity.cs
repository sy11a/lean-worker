using System.Globalization;

namespace LeanWorker;

/// <summary>
/// Which server process answers (S6): its pid from <c>GET /api/info</c> and that process's start time, field 22 of
/// <c>/proc/&lt;pid&gt;/stat</c> in clock ticks since boot (null when it cannot be read). A restart is a change of the
/// process: another pid, or the same pid with another start time; an unreadable start time is one too (fail closed).
/// </summary>
internal readonly record struct ServerIdentity(long Pid, long? StartTicks)
{
    /// <summary>
    /// Whether <paramref name="now"/> is the same server process: the same pid and the same start time, both read.
    /// </summary>
    public bool IsSameProcess(ServerIdentity now) =>
        now.Pid == Pid && StartTicks is { } before && now.StartTicks is { } after && before == after;

    /// <summary>
    /// The identity as the follower logs it: <c>pid 123, start 4567</c> (or <c>start time unreadable</c>).
    /// </summary>
    public override string ToString()
    {
        return StartTicks is { } ticks
            ? string.Create(CultureInfo.InvariantCulture, $"pid {Pid}, start {ticks}")
            : string.Create(CultureInfo.InvariantCulture, $"pid {Pid}, start time unreadable");
    }
}
