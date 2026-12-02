using System.Globalization;

namespace LeanWorker.Tests;

/// <summary>
/// A directory laid out like /proc for the status code: a boot id and one stat file per process
/// the test adds. The real /proc is never read.
/// </summary>
internal sealed class FakeProcRoot : IDisposable
{
    public const string DefaultBoot = "boot-A";

    /// <summary>
    /// The clock ticks per second of the fake's start times (the real sysconf is never asked).
    /// </summary>
    public const long TicksPerSecond = 100;

    public FakeProcRoot(string? bootId = DefaultBoot)
    {
        Root = Directory.CreateTempSubdirectory("lw-proc").FullName;
        Fs = new ProcFs(Root) { TicksPerSecond = TicksPerSecond };
        if (bootId is null)
        {
            return;
        }

        _ = Directory.CreateDirectory(Path.Combine(Root, "sys", "kernel", "random"));
        File.WriteAllText(Path.Combine(Root, "sys", "kernel", "random", "boot_id"), bootId + "\n");
    }

    public string Root { get; }

    public ProcFs Fs { get; }

    /// <summary>
    /// A stat line as the kernel writes it: 22 fields up to the start time, then a few more. The
    /// command name sits in parentheses; a test may give one with spaces and parentheses of its own. The parent pid
    /// (field 4) is 1 unless <paramref name="ppid"/> is given (the session-start hook's walk follows it).
    /// </summary>
    public static string Line(int pid, string comm, char state, int pgrp, int session, long startTicks, int ppid = 1)
    {
        CultureInfo ic = CultureInfo.InvariantCulture;
        string[] rest =
        [
            state.ToString(), ppid.ToString(ic), pgrp.ToString(ic), session.ToString(ic), "0", "-1", "4194560", "100", "0", "0", "0",
            "1", "2", "0", "0", "20", "0", "1", "0", startTicks.ToString(ic), "123456", "789",
        ];
        return pid.ToString(ic) + " (" + comm + ") " + string.Join(' ', rest) + "\n";
    }

    /// <summary>
    /// A live process (state S) whose group and session default to its own pid, as a setsid leader's do, and whose
    /// parent is <paramref name="ppid"/> (default 1).
    /// </summary>
    public void Add(int pid, long startTicks, char state = 'S', int? pgrp = null, int? session = null, string comm = "worker", int ppid = 1) =>
        AddRaw(pid, Line(pid, comm, state, pgrp ?? pid, session ?? pid, startTicks, ppid));

    /// <summary>
    /// The boot time: the <c>btime</c> line of the root's <c>stat</c> (whole seconds since the epoch).
    /// </summary>
    public void Boot(DateTimeOffset at) =>
        File.WriteAllText(Path.Combine(Root, "stat"), "cpu  1 2 3 4\nbtime " + at.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture) + "\nprocesses 42\n");

    /// <summary>
    /// The start ticks (since boot) of a process started at <paramref name="at"/> after a boot at <paramref name="boot"/>.
    /// </summary>
    public static long TicksAt(DateTimeOffset boot, DateTimeOffset at) => (long)((at - boot).TotalSeconds * TicksPerSecond);

    /// <summary>
    /// A process whose stat file holds exactly <paramref name="content"/>.
    /// </summary>
    public void AddRaw(int pid, string content)
    {
        string dir = Path.Combine(Root, pid.ToString(CultureInfo.InvariantCulture));
        _ = Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "stat"), content);
    }

    /// <summary>
    /// A process whose stat entry cannot be read as a file (a directory stands in for a permission error).
    /// </summary>
    public void AddUnreadable(int pid) =>
        Directory.CreateDirectory(Path.Combine(Root, pid.ToString(CultureInfo.InvariantCulture), "stat"));

    public void Remove(int pid) =>
        Directory.Delete(Path.Combine(Root, pid.ToString(CultureInfo.InvariantCulture)), recursive: true);

    public void Dispose()
    {
        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A leftover temp directory must not fail the test that already finished.
        }
    }
}
