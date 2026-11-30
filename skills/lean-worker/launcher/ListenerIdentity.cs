using System.Globalization;

namespace LeanWorker;

/// <summary>
/// The process that must hold the server side of the opencode 2 server connection (<see cref="ListenerCheck"/>): an
/// exact cgroup path (the default: the unit's own <c>ControlGroup</c>, read by <see cref="UnitCgroup"/>; or a cgroup
/// path the harness gives) or a process id (the harness's server). Given in-process only
/// (<see cref="Options.ServerListener"/>, the <see cref="ServerProbe"/> constructor): no flag, variable or file sets it.
/// </summary>
internal sealed class ListenerIdentity
{
    private ListenerIdentity(string? cgroupPath, int? pid)
    {
        CgroupPath = cgroupPath;
        Pid = pid;
    }

    /// <summary>
    /// The cgroup the holder must be in (or below); null when <see cref="Pid"/> is set.
    /// </summary>
    public string? CgroupPath { get; }

    /// <summary>
    /// The holder's process id; null when <see cref="CgroupPath"/> is set.
    /// </summary>
    public int? Pid { get; }

    /// <summary>
    /// A process in the cgroup <paramref name="cgroupPath"/>, which starts with <c>/</c>: its cgroup path is exactly
    /// that, or continues it with <c>/</c> (a sub-cgroup). A path that only ends the same way does not match.
    /// </summary>
    public static ListenerIdentity Cgroup(string cgroupPath)
    {
        ArgumentException.ThrowIfNullOrEmpty(cgroupPath);
        return cgroupPath.StartsWith('/')
            ? new(cgroupPath: cgroupPath, pid: null)
            : throw new ArgumentException("a cgroup path starts with /", nameof(cgroupPath));
    }

    /// <summary>
    /// The process <paramref name="pid"/> itself.
    /// </summary>
    public static ListenerIdentity Process(int pid)
    {
        return pid > 0
            ? new(cgroupPath: null, pid: pid)
            : throw new ArgumentOutOfRangeException(nameof(pid), pid, "a process id is positive");
    }

    /// <summary>
    /// Whether a process whose cgroup path is <paramref name="cgroup"/> is in <see cref="CgroupPath"/>: the same
    /// path, or that path followed by <c>/</c> and more. False for a process identity or a null path.
    /// </summary>
    public bool Contains(string? cgroup)
    {
        return CgroupPath is { } path && cgroup is not null
            && (string.Equals(cgroup, path, StringComparison.Ordinal) || cgroup.StartsWith(path + "/", StringComparison.Ordinal));
    }

    public override string ToString()
    {
        return Pid is { } pid
            ? "process " + pid.ToString(CultureInfo.InvariantCulture)
            : "a process in cgroup " + ContextLine.Escape(CgroupPath!);
    }
}
