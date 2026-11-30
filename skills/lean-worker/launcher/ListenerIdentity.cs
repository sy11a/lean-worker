using System.Globalization;

namespace LeanWorker;

/// <summary>
/// The process that must hold the opencode 2 server's listening socket (<see cref="ListenerCheck"/>): a cgroup path
/// suffix (<see cref="Unit"/>, the default: <c>/&lt;unit&gt;</c>; or a cgroup path the harness gives) or a process id
/// (the harness's server). Given in-process only (<see cref="Options.ServerListener"/>, the <see cref="ServerProbe"/>
/// constructor): no flag, variable or file sets it.
/// </summary>
internal sealed class ListenerIdentity
{
    private ListenerIdentity(string? cgroupSuffix, int? pid)
    {
        CgroupSuffix = cgroupSuffix;
        Pid = pid;
    }

    /// <summary>
    /// The suffix the holder's cgroup path must end with; null when <see cref="Pid"/> is set.
    /// </summary>
    public string? CgroupSuffix { get; }

    /// <summary>
    /// The holder's process id; null when <see cref="CgroupSuffix"/> is set.
    /// </summary>
    public int? Pid { get; }

    /// <summary>
    /// A process inside the systemd unit <paramref name="unit"/> (an already validated service name): its cgroup path
    /// ends in <c>/&lt;unit&gt;</c>.
    /// </summary>
    public static ListenerIdentity Unit(string unit)
    {
        ArgumentException.ThrowIfNullOrEmpty(unit);
        return new(cgroupSuffix: "/" + unit, pid: null);
    }

    /// <summary>
    /// A process whose cgroup path ends with <paramref name="cgroupPath"/>, which starts with <c>/</c> (a full path
    /// matches that cgroup and any cgroup whose path ends the same way).
    /// </summary>
    public static ListenerIdentity Cgroup(string cgroupPath)
    {
        ArgumentException.ThrowIfNullOrEmpty(cgroupPath);
        return cgroupPath.StartsWith('/')
            ? new(cgroupSuffix: cgroupPath, pid: null)
            : throw new ArgumentException("a cgroup path starts with /", nameof(cgroupPath));
    }

    /// <summary>
    /// The process <paramref name="pid"/> itself.
    /// </summary>
    public static ListenerIdentity Process(int pid)
    {
        return pid > 0
            ? new(cgroupSuffix: null, pid: pid)
            : throw new ArgumentOutOfRangeException(nameof(pid), pid, "a process id is positive");
    }

    public override string ToString()
    {
        return Pid is { } pid
            ? "process " + pid.ToString(CultureInfo.InvariantCulture)
            : "a process whose cgroup ends in " + CgroupSuffix;
    }
}
