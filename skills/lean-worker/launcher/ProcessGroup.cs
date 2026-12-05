// The process group of the worker: setsid gives the worker a session (and with it a process group)
// of its own, and the launcher signals that group after the worker exits.
//
// Nothing here calls into libc: the group a process is in is read from /proc, and the signal to a
// group is sent by the kill program, by its full path.

using System.Diagnostics;
using System.Globalization;

namespace LeanWorker;

/// <summary>
/// The process group of the worker: setsid makes the worker the leader of a group of its own, and
/// the members of that group are signalled after the worker exits — they are reparented to init
/// then and out of a tree kill's reach (issue #116).
/// </summary>
internal static class ProcessGroup
{
    /// <summary>
    /// setsid by its full path: a bare name would be looked up in the PATH, which the worker and
    /// the profile's PATH can change.
    /// </summary>
    internal const string SetsidPath = "/usr/bin/setsid";

    /// <summary>
    /// The note of a run whose worker could not get a process group of its own: whatever the
    /// worker leaves behind stays behind.
    /// </summary>
    internal const string UnavailableNote = "process-group: unavailable";

    /// <summary>
    /// The note of a run whose worker's group could not be read: whatever the worker leaves
    /// behind stays behind.
    /// </summary>
    internal const string UnknownNote = "process-group: unknown";

    /// <summary>
    /// The note of a run whose group still had members after the SIGKILL: the kill cannot be
    /// taken back, so what survived it stays behind.
    /// </summary>
    public static string SurvivedNote(int survivors) =>
        "process-group: " + survivors.ToString(CultureInfo.InvariantCulture) + " processes survived SIGKILL";

    /// <summary>
    /// The signals the group gets: first the one that asks its members to stop, then the one that
    /// leaves nothing behind.
    /// </summary>
    private const string Sigterm = "TERM";

    private const string Sigkill = "KILL";

    /// <summary>
    /// The kill program by its full paths, in the order they are tried: a bare name would be
    /// looked up in the PATH, which the worker and the profile's PATH can change.
    /// </summary>
    private static readonly string[] _killPaths = ["/usr/bin/kill", "/bin/kill"];

    /// <summary>
    /// The number of checks of a group that did not go on SIGTERM: fifty steps of a tenth of a
    /// second are five seconds.
    /// </summary>
    private const int WaitSteps = 50;

    /// <summary>
    /// The number of checks of a group whose members did not die on the SIGKILL: ten steps of a
    /// tenth of a second are one second. A killed process is a zombie at once, so the wait is
    /// short: a process that cannot die must not hold the launcher.
    /// </summary>
    private const int SurvivorSteps = 10;

    /// <summary>
    /// The wait between the two checks of a group that did not go on SIGTERM.
    /// </summary>
    private static readonly TimeSpan _waitStep = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// How long the launcher waits for the kill program before it stops waiting for it.
    /// </summary>
    private const int KillTimeoutMs = 10_000;

    /// <summary>
    /// Whether the worker can get a process group of its own: Linux with /proc, setsid in /usr/bin
    /// and a kill program to signal the group with. Without the kill program the group could not
    /// be emptied, so there is no group to speak of.
    /// </summary>
    public static bool Available =>
        !OperatingSystem.IsWindows() && Directory.Exists("/proc") && File.Exists(SetsidPath) && KillPath() is not null;

    /// <summary>
    /// The group the worker leads: the id of the group it is in. It is read from /proc, so it is
    /// the group the worker really is in. Zero when it cannot be told.
    /// </summary>
    public static async Task<int> ResolveAsync(int pid)
    {
        for (int attempt = 0; attempt < 20; attempt++)
        {
            ProcStat? stat = Stat(pid);
            if (stat is not null)
            {
                // The worker leads its own group: the group is the worker's own id. Nothing else
                // is looked at: a group the worker made for itself is not the launcher's to
                // signal, and a guess would kill a process the worker chose.
                if (stat.Value.Pgrp == pid)
                {
                    return pid;
                }
            }

            await Task.Delay(TimeSpan.FromMilliseconds(25), TimeProvider.System, CancellationToken.None).ConfigureAwait(false);
        }

        return 0;
    }

    /// <summary>
    /// The end of the worker's group: the members that are still alive are counted, the group gets
    /// a SIGTERM, and the members that are still there after five seconds get a SIGKILL. The count
    /// is what the run records: the processes the worker left behind. -1 when the group is not
    /// known (or is the launcher's own group, which is never signalled).
    ///
    /// A SIGKILL is final, but a killed process is still there until the kernel has taken it: the
    /// launcher waits for the killed members to die before it returns, so the members that are
    /// still there afterwards (read with <see cref="Alive"/>) are the ones the kill could not end.
    ///
    /// #318 m2: the SIGKILL goes only to a group still provably the one the SIGTERM went to (<see cref="Kept"/>): the
    /// moment of the SIGTERM is read before it is sent, and before the SIGKILL every live member must have started not
    /// later than that moment, and no process holding the group's id may have started after it. A pid reused within the
    /// wait (the members gone, the id taken by a new process that called setsid) never gets the SIGKILL; neither does a
    /// member the group's own processes started after the SIGTERM (it cannot be told from one in a new group), nor any
    /// group when the moment or a /proc entry cannot be read: the safe side, the SIGTERM stays all they get.
    /// <paramref name="host"/>: the process table, clock and signals (null: <see cref="GroupHost.System"/>; a test's own).
    /// </summary>
    public static async Task<int> FinishAsync(int pgid, GroupHost? host = null)
    {
        host ??= GroupHost.System;
        // A group that cannot be told apart from the launcher's own is never signalled: a wrong id
        // would kill the launcher itself.
        if (pgid <= 1 || pgid == host.OwnGroup())
        {
            return -1;
        }

        int alive = Alive(pgid, host);
        if (alive is 0)
        {
            return alive;
        }

        // #318 m2: read before the SIGTERM, so a process started after it cannot be counted as started before it.
        long? termed = host.UptimeTicks();
        await host.Signal(pgid, Sigterm).ConfigureAwait(false);
        for (int step = 0; step < WaitSteps && Alive(pgid, host) > 0; step++)
        {
            await Task.Delay(_waitStep, host.Clock, CancellationToken.None).ConfigureAwait(false);
        }

        if (termed is { } moment && Kept(host, pgid, moment))
        {
            await host.Signal(pgid, Sigkill).ConfigureAwait(false);
            // The killed members need a moment to die. The wait is short (a second): a process
            // that cannot die must not hold the launcher.
            for (int step = 0; step < SurvivorSteps && Alive(pgid, host) > 0; step++)
            {
                await Task.Delay(_waitStep, host.Clock, CancellationToken.None).ConfigureAwait(false);
            }
        }

        return alive;
    }

    /// <summary>
    /// The processes of a group that are still alive: every process whose stat line names the
    /// group, except the zombies (they are gone; only their entry waits for the parent to reap
    /// them). 0 when the listing cannot be read. <paramref name="host"/>: the process table (null:
    /// <see cref="GroupHost.System"/>; a test's own).
    /// </summary>
    public static int Alive(int pgid, GroupHost? host = null)
    {
        host ??= GroupHost.System;
        int n = 0;
        foreach (int pid in host.Pids() ?? [])
        {
            ProcProbe probe = host.Stat(pid);
            if (probe.Kind is ProbeKind.Present && probe.Stat.Pgrp == pgid && !probe.Stat.Exited)
            {
                n++;
            }
        }

        return n;
    }

    /// <summary>
    /// #318 m2: whether group <paramref name="pgid"/>, signalled at <paramref name="termedTicks"/> (clock ticks since boot),
    /// is still that group: live members are left, every one started not later than that moment, and no process (a zombie
    /// too) holding the id started after it. A new group with the id needs a new process holding it (pid reuse), started
    /// after the old members were gone, so after the moment; its members are its own, started after it too. False when
    /// it cannot be told (<see cref="Count"/>).
    /// </summary>
    private static bool Kept(GroupHost host, int pgid, long termedTicks)
    {
        Census census = Count(host, pgid, termedTicks);
        return census is { Known: true, Members: > 0, LateMember: false, HolderLate: false };
    }

    /// <summary>
    /// #313: whether group <paramref name="pgid"/>, whose leader (process <paramref name="pgid"/>, which called setsid in
    /// place) exited before its group could be read, still has live members, every one of them started not later than
    /// <paramref name="endTicks"/> (the moment the leader's exit was seen, in clock ticks since boot: a stat line's field
    /// 22, <see cref="ProcFs.UptimeTicks"/>). While such members are left the id stays reserved, so the group is still the
    /// leader's. False (finish nothing) when no member is left; when a live process has the id itself (the leader was
    /// reaped, so the number was reused); when any member started later (it may be in a group a process that reused the
    /// id made after the end, and a group signal cannot leave it out); and when a /proc entry or the listing cannot be
    /// read (it cannot be told). #318 m3: an entry whose read failed because the process exited mid-scan (its
    /// <c>/proc/&lt;pid&gt;</c> gone) is absent, not a failure; any other failed read still finishes nothing. A process
    /// holding the id blocks the finish whatever its group, a zombie too. <paramref name="host"/>: the process table
    /// (null: <see cref="GroupHost.System"/>; a test's own).
    /// </summary>
    public static bool LeftBehind(int pgid, long endTicks, GroupHost? host = null)
    {
        if (pgid <= 1)
        {
            return false;
        }

        Census census = Count(host ?? GroupHost.System, pgid, endTicks);
        return census is { Known: true, Members: > 0, LateMember: false, Holder: false };
    }

    /// <summary>
    /// One scan of the process table for group <paramref name="pgid"/> against the moment <paramref name="ticks"/> (clock
    /// ticks since boot): its live members, whether any of them started after the moment, whether a process (a zombie
    /// too) holds the id itself and whether that one started after the moment. Not <see cref="Census.Known"/> when the
    /// listing cannot be read, or a stat read failed while the process's entry is still there (#318 m3: one whose entry
    /// is gone exited mid-scan and is absent).
    /// </summary>
    private static Census Count(GroupHost host, int pgid, long ticks)
    {
        if (host.Pids() is not { } pids)
        {
            return default;
        }

        Census census = new() { Known = true };
        foreach (int pid in pids)
        {
            ProcProbe probe = host.Stat(pid);
            if (probe.Kind is ProbeKind.Failed && !host.Gone(pid))
            {
                return default;
            }

            if (probe.Kind is not ProbeKind.Present)
            {
                continue;
            }

            bool late = probe.Stat.StartTicks > ticks;
            if (pid == pgid)
            {
                census = census with { Holder = true, HolderLate = census.HolderLate || late };
            }

            if (probe.Stat.Pgrp == pgid && !probe.Stat.Exited)
            {
                census = census with { Members = census.Members + 1, LateMember = census.LateMember || late };
            }
        }

        return census;
    }

    /// <summary>
    /// A signal to a whole group: the negative pid addresses the group, not one process. The kill
    /// program sends the signal — by its full path, with the group as its argument and without a
    /// shell around it.
    /// </summary>
    internal static async Task SignalAsync(int pgid, string signal)
    {
        string? kill = KillPath();
        if (kill is null)
        {
            // No kill program: nothing can be signalled.
            return;
        }

        ProcessStartInfo psi = new(kill) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        psi.ArgumentList.Add("-s");
        psi.ArgumentList.Add(signal);
        psi.ArgumentList.Add("--");
        psi.ArgumentList.Add("-" + pgid.ToString(CultureInfo.InvariantCulture));

        try
        {
            using Process? p = Process.Start(psi);
            if (p is null)
            {
                return;
            }

            // The kill program says what it could not do on its error stream: both streams are
            // read to their end, so the launcher waits for the program and not for a pipe.
            Task<string> output = p.StandardOutput.ReadToEndAsync(CancellationToken.None);
            Task<string> error = p.StandardError.ReadToEndAsync(CancellationToken.None);
            using CancellationTokenSource cts = new(KillTimeoutMs);
            try
            {
                await p.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // The kill program did not finish in time: it is killed and the launcher stops
                // waiting for it.
                try { p.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                return;
            }

            _ = await Task.WhenAll(output, error).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            // The kill program could not be run: nothing can be signalled.
        }
    }

    /// <summary>
    /// The kill program by its full path: /usr/bin/kill, else /bin/kill. Null when there is none.
    /// </summary>
    private static string? KillPath()
    {
        foreach (string path in _killPaths)
        {
            if (File.Exists(path))
            {
                return path;
            }
        }

        return null;
    }

    /// <summary>
    /// The group a process is in: the pgrp of its stat line in /proc — the fifth field of the
    /// line, counted after the closing parenthesis of the command name (the name may hold spaces
    /// and parentheses of its own). -1 when it cannot be told: the process is gone or its line
    /// cannot be read.
    /// </summary>
    public static int GroupOf(int pid)
    {
        ProcStat? stat = Stat(pid);
        return stat?.Pgrp ?? -1;
    }

    /// <summary>
    /// The stat line of a process, read from /proc (<see cref="ProcFs.Stat"/>, which counts the
    /// fields after the command name): its state and its process group among them. Null when the
    /// process is gone or its line cannot be read.
    /// </summary>
    private static ProcStat? Stat(int pid)
    {
        ProcProbe probe = ProcFs.Host.Stat(pid);
        return probe.Kind is ProbeKind.Present ? probe.Stat : null;
    }

    /// <summary>
    /// What one scan of the process table found for a group (<see cref="Count"/>): whether it could be told at all, its
    /// live members, whether one started after the moment, whether a process holds the group's id, and whether that one
    /// started after the moment.
    /// </summary>
    private readonly record struct Census(bool Known, int Members, bool LateMember, bool Holder, bool HolderLate);
}
