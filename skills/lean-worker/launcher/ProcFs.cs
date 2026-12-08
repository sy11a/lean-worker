// The /proc probe of the live status: the stat line of a process, the boot id and a scan for the
// members of a process group. Every read tells three cases apart: the entry is there, it is
// provably absent, or the probe failed (a permission, an unexpected format). Only a provable
// absence may end a run; a failed probe never does.
//
// The root is a parameter so a test can hand it a directory of its own instead of the real /proc.

using System.Globalization;

namespace LeanWorker;

/// <summary>
/// Reads /proc (or the directory a test gives) for the live status.
/// </summary>
internal sealed class ProcFs(string root)
{
    /// <summary>
    /// The real /proc.
    /// </summary>
    public static ProcFs Host { get; } = new("/proc");

    public string Root { get; } = root;

    /// <summary>
    /// The stat line of a process: present, provably absent (no such entry), or failed.
    /// </summary>
    public ProcProbe Stat(int pid)
    {
        if (pid <= 0)
        {
            return ProcProbe.Failed("no pid recorded");
        }

        string path = Path.Combine(Root, pid.ToString(CultureInfo.InvariantCulture), "stat");
        try
        {
            string line = File.ReadAllText(path);
            return ProcStat.Parse(line) is { } stat
                ? ProcProbe.Present(stat)
                : ProcProbe.Failed($"{path}: unexpected format");
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return ProcProbe.Absent;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ProcProbe.Failed($"{path}: {ex.Message}");
        }
    }

    /// <summary>
    /// #318 m3: whether the entry of process <paramref name="pid"/> is provably gone (no <c>&lt;root&gt;/&lt;pid&gt;</c>):
    /// a process that exited (and was reaped) between the listing and its stat read. False when the entry is there or
    /// when that cannot be told (any other failure).
    /// </summary>
    public bool Gone(int pid)
    {
        if (pid <= 0)
        {
            return false;
        }

        try
        {
            _ = File.GetAttributes(Path.Combine(Root, pid.ToString(CultureInfo.InvariantCulture)));
            return false;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// The pids listed in the root (its directories named by a number), in one read of the listing; null when the
    /// listing cannot be read.
    /// </summary>
    public IReadOnlyList<int>? Pids()
    {
        List<string> dirs;
        try
        {
            dirs = [.. Directory.EnumerateDirectories(Root)];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        List<int> pids = [];
        foreach (string dir in dirs)
        {
            if (int.TryParse(Path.GetFileName(dir), NumberStyles.None, CultureInfo.InvariantCulture, out int pid))
            {
                pids.Add(pid);
            }
        }

        return pids;
    }

    /// <summary>
    /// The parent pid and command name of a process (<see cref="ProcStat.Parent"/>); null when its stat line cannot be
    /// read or used.
    /// </summary>
    public (int Ppid, string Command)? ParentOf(int pid)
    {
        if (pid <= 0)
        {
            return null;
        }

        try
        {
            return ProcStat.Parent(File.ReadAllText(Path.Combine(Root, pid.ToString(CultureInfo.InvariantCulture), "stat")));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// #274: the executable of a process (the target of <c>&lt;root&gt;/&lt;pid&gt;/exe</c>, not followed further);
    /// null when it cannot be read (gone, another user's process, a kernel thread).
    /// </summary>
    public string? Exe(int pid) => LinkTarget(pid, "exe");

    /// <summary>
    /// The current directory of a process (the target of <c>&lt;root&gt;/&lt;pid&gt;/cwd</c>, not followed further);
    /// null when it cannot be read (gone, another user's process, a kernel thread).
    /// </summary>
    public string? Cwd(int pid) => LinkTarget(pid, "cwd");

    /// <summary>
    /// The target of the process's link <c>&lt;root&gt;/&lt;pid&gt;/&lt;name&gt;</c>, not followed further; null when the
    /// pid is not positive or the link cannot be read (gone, another user's process, a kernel thread).
    /// </summary>
    private string? LinkTarget(int pid, string name)
    {
        if (pid <= 0)
        {
            return null;
        }

        try
        {
            return new FileInfo(Path.Combine(Root, pid.ToString(CultureInfo.InvariantCulture), name)).LinkTarget;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// The boot id (/proc/sys/kernel/random/boot_id), trimmed; null when it cannot be read.
    /// </summary>
    public string? BootId()
    {
        try
        {
            string id = File.ReadAllText(Path.Combine(Root, "sys", "kernel", "random", "boot_id")).Trim();
            return id.Length > 0 ? id : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// The clock ticks per second of the start times in a stat line (<c>sysconf(_SC_CLK_TCK)</c> on Linux; null elsewhere
    /// or when it cannot be told). A test sets its own.
    /// </summary>
    public long? TicksPerSecond { get; init; } = OperatingSystem.IsLinux() ? NativeMethods.ClockTicks() : null;

    /// <summary>
    /// #313: the time since boot in clock ticks, the unit of a stat line's start time (field 22): the first field of
    /// <c>uptime</c> (seconds since boot, the same boot clock as the start times) times <see cref="TicksPerSecond"/>,
    /// rounded down (a process started at or before this moment has a start time not later than it). Null when either
    /// cannot be told.
    /// </summary>
    public long? UptimeTicks()
    {
        if (TicksPerSecond is not { } hz || hz <= 0)
        {
            return null;
        }

        string text;
        try
        {
            text = File.ReadAllText(Path.Combine(Root, "uptime"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        string[] fields = text.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return fields.Length > 0
               && decimal.TryParse(fields[0], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out decimal seconds)
               && seconds is >= 0 and < 1_000_000_000m
            ? (long)decimal.Floor(seconds * hz)
            : null;
    }

    /// <summary>
    /// The boot time (the <c>btime</c> line of <c>stat</c>, seconds since the epoch); null when it cannot be read.
    /// </summary>
    public DateTimeOffset? BootTime()
    {
        return LineValue(Path.Combine(Root, "stat"), "btime ") is { } value
               && long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out long seconds) && seconds is > 0 and < 253_402_300_799
            ? DateTimeOffset.FromUnixTimeSeconds(seconds)
            : null;
    }

    /// <summary>
    /// The rest of the first line of <paramref name="path"/> that starts with <paramref name="field"/>, trimmed; null when
    /// the file cannot be read or has no such line.
    /// </summary>
    private static string? LineValue(string path, string field)
    {
        string[] lines;
        try
        {
            lines = File.ReadAllLines(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        string? line = Array.Find(lines, l => l.StartsWith(field, StringComparison.Ordinal));
        return line?[field.Length..].Trim();
    }

    /// <summary>
    /// When the process of <paramref name="stat"/> started (the boot time plus its start ticks); null when the boot time
    /// or the tick rate cannot be told.
    /// </summary>
    public DateTimeOffset? StartOf(ProcStat stat)
    {
        if (BootTime() is not { } boot || TicksPerSecond is not { } hz || hz <= 0 || stat.StartTicks < 0)
        {
            return null;
        }

        double seconds = (double)stat.StartTicks / hz;
        return seconds < 1e9 ? boot.AddSeconds(seconds) : null;
    }

    /// <summary>
    /// The signals this process ignores: the <c>SigIgn</c> mask of <c>self/status</c>, bit
    /// <c>n - 1</c> for signal number <c>n</c>; null when the file or the line cannot be read.
    /// </summary>
    public ulong? IgnoredSignals()
    {
        return LineValue(Path.Combine(Root, "self", "status"), "SigIgn:") is { } value
               && ulong.TryParse(value, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out ulong mask)
            ? mask
            : null;
    }

    /// <summary>
    /// Whether some live process (not a zombie) is in group <paramref name="pgid"/> and session
    /// <paramref name="sid"/>. True when one is found; false when the scan read every entry and
    /// found none; null when the scan could not tell (the listing or an entry could not be read).
    /// </summary>
    public bool? HasGroupMember(int pgid, int sid)
    {
        if (Pids() is not { } pids)
        {
            return null;
        }

        bool unsure = false;
        foreach (int pid in pids)
        {
            ProcProbe probe = Stat(pid);
            if (probe.Kind is ProbeKind.Failed)
            {
                unsure = true;
            }
            else if (probe.Kind is ProbeKind.Present && probe.Stat.Pgrp == pgid && probe.Stat.Session == sid && !probe.Stat.Exited)
            {
                return true;
            }
        }

        return unsure ? null : false;
    }
}
