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
    /// #318 m-b: the note of a run whose group still had members after the SIGTERM while the SIGKILL was withheld (the
    /// group could not be proven still the worker's, <see cref="FinishAsync"/>): they got the SIGTERM only and stay behind.
    /// </summary>
    public static string WithheldNote(int left) =>
        "process-group: " + left.ToString(CultureInfo.InvariantCulture) + " processes left after SIGTERM, SIGKILL withheld (the group could not be proven the worker's)";

    /// <summary>
    /// #368 n2: the note of a run whose SIGKILL was withheld and whose survivors could not be counted (the process
    /// listing could not be read, so the count reads 0 without meaning none are left): how many are left is not known,
    /// and none of them got the SIGKILL.
    /// </summary>
    public static string WithheldUnreadableNote() =>
        "process-group: processes left after SIGTERM, SIGKILL withheld (the process listing could not be read)";

    /// <summary>
    /// What <see cref="FinishAsync"/> did to a group: <see cref="Leftovers"/> the live members when it began (-1: the
    /// group not known, or the launcher's own: nothing signalled), <see cref="KillWithheld"/> whether the SIGKILL was
    /// not sent while members were left after the SIGTERM — the group could not be proven still the same one (#318),
    /// or the scan saw no member it could prove it with (#368: members that turn up later got the SIGTERM only, and
    /// are never reported as having survived a SIGKILL none got).
    /// </summary>
    internal readonly record struct GroupEnd(int Leftovers, bool KillWithheld);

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
    /// #318 M1/M2: the SIGKILL goes only to a group still provably the one the SIGTERM went to (<see cref="Killable"/>):
    /// the moment of the SIGTERM is read before it is sent, and the SIGKILL is sent when (1) a live member is left — or
    /// none is (#368 n1: a tight fork-and-exit chain slips the listing, a listed parent a zombie or gone when its stat
    /// is read and its child not yet in it, so an empty scan no longer holds the kill back; a SIGKILL to an empty group
    /// is ESRCH, harmless), (2) the process holding the group's id (<c>/proc/&lt;pgid&gt;</c>) is absent or gone, or started
    /// not later than that moment, and (3) every live member is in session <paramref name="pgid"/>. A member started after the
    /// SIGTERM does not withhold the kill (a worker that forks on SIGTERM is killed all the same): the worker's group is
    /// made by setsid in place (pgid == sid), a pid number is not handed out again while it is a live session's or group's
    /// id, and a group can only be joined from its own session, so a member in session <paramref name="pgid"/> is this
    /// group's. A /proc entry that cannot be read (another user's under <c>hidepid</c>) is no member and withholds
    /// nothing, as the pre-#318 rule had it; the holder's entry unreadable withholds the kill unless a member started not
    /// later than the moment is alive (it has kept the id reserved since then, so the holder is not a reuse) — with no
    /// member left there is no such member, so an unreadable holder still does (#368). The moment
    /// unreadable: the holder must be absent. The listing unreadable: no SIGKILL. A scan that sees no member while the
    /// holder is late or unreadable sends none either (#368), and its end reads as withheld (<see cref="GroupEnd"/>:
    /// members seen later are never reported as having survived a SIGKILL none got).
    /// Remaining window (accepted, not provable from /proc): the whole session dies inside the five seconds, the pid
    /// allocator wraps all the way round to the id, and a new process takes it, calls setsid, forks and exits, all before
    /// the SIGKILL: that foreign group gets it. Only the worker could arrange that, and it can signal those itself.
    /// <paramref name="host"/>: the process table, clock and signals (null: <see cref="GroupHost.System"/>; a test's own).
    /// </summary>
    public static async Task<GroupEnd> FinishAsync(int pgid, GroupHost? host = null)
    {
        host ??= GroupHost.System;
        // A group that cannot be told apart from the launcher's own is never signalled: a wrong id
        // would kill the launcher itself.
        if (pgid <= 1 || pgid == host.OwnGroup())
        {
            return new GroupEnd(-1, KillWithheld: false);
        }

        int alive = Alive(pgid, host);
        if (alive is 0)
        {
            return new GroupEnd(alive, KillWithheld: false);
        }

        // #318 m2: read before the SIGTERM, so a process started after it cannot be counted as started before it.
        long? termed = host.UptimeTicks();
        await host.Signal(pgid, Sigterm).ConfigureAwait(false);
        for (int step = 0; step < WaitSteps && Alive(pgid, host) > 0; step++)
        {
            await Task.Delay(_waitStep, host.Clock, CancellationToken.None).ConfigureAwait(false);
        }

        // No moment: no start can be proven not later than it, so only an absent holder passes (long.MinValue).
        KillCall call = Killable(host, pgid, termed ?? long.MinValue);
        if (call is KillCall.Kill)
        {
            await host.Signal(pgid, Sigkill).ConfigureAwait(false);
            // The killed members need a moment to die. The wait is short (a second): a process
            // that cannot die must not hold the launcher.
            for (int step = 0; step < SurvivorSteps && Alive(pgid, host) > 0; step++)
            {
                await Task.Delay(_waitStep, host.Clock, CancellationToken.None).ConfigureAwait(false);
            }
        }

        // #368 n1: a scan that saw no member (Nothing) withheld the kill all the same — the group could not be proven
        // the worker's (the holder late or unreadable) — so members seen later are not read as survivors of a kill.
        return new GroupEnd(alive, KillWithheld: call is not KillCall.Kill);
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
    /// #318 M1/M2: whether group <paramref name="pgid"/>, signalled at <paramref name="termedTicks"/> (clock ticks since
    /// boot), gets the SIGKILL (the rule: <see cref="FinishAsync"/>). <see cref="KillCall.Nothing"/> when no live member
    /// is left and the kill is not provably safe (the holder of the id started after the moment, or its entry cannot be
    /// read: the id may have been reused, so the group the kill would reach may be a foreign one); <see cref="KillCall.Withheld"/>
    /// when members are left but the listing cannot be read, a member is in another session, the holder started after the
    /// moment, or the holder's entry cannot be read while no member started not later than the moment is alive.
    /// #368 n1: an empty scan no longer holds the kill back by itself (a fork-and-exit chain can slip the listing);
    /// the holder proof decides.
    /// </summary>
    private static KillCall Killable(GroupHost host, int pgid, long termedTicks)
    {
        Census census = Count(host, pgid, termedTicks);
        if (!census.Known)
        {
            // The listing cannot be read: members may be left (there were some at the SIGTERM), none can be proven.
            return KillCall.Withheld;
        }

        // The holder proof: absent or gone, or present, readable and started not later than the moment. Unreadable: it
        // can only be vouched for by an early member (one alive now that started not later than the moment kept the id
        // reserved since then, so the holder is not a reuse).
        bool holderOk = !census.HolderLate && (!census.HolderUnreadable || census.EarlyMember);
        if (census.Members is 0)
        {
            // #368 n1: a tight fork-and-exit chain slips the listing (a listed parent a zombie or gone when its stat is
            // read, its child not yet in it), so an empty scan is no proof the group is done: the SIGKILL goes out all
            // the same while the holder proof holds — to an empty group it is ESRCH, harmless, and a member that turned
            // up between the scan and the kill gets it. A foreign member cannot have been seen (there is no member);
            // a late or unreadable holder is the pid-reuse window, and that stays kill-free.
            return holderOk ? KillCall.Kill : KillCall.Nothing;
        }

        return holderOk && !census.ForeignMember ? KillCall.Kill : KillCall.Withheld;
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
        return census is { Known: true, Unreadable: false, HolderUnreadable: false, Members: > 0, LateMember: false, Holder: false };
    }

    /// <summary>
    /// One scan of the process table for group <paramref name="pgid"/> against the moment <paramref name="ticks"/> (clock
    /// ticks since boot): its live members, whether any of them started after the moment or not later than it, whether
    /// one is in another session than <paramref name="pgid"/>, whether a process (a zombie too) holds the id itself and
    /// whether that one started after the moment. Not <see cref="Census.Known"/> when the listing cannot be read. A stat
    /// read that failed while the process's entry is still there is recorded (<see cref="Census.HolderUnreadable"/> for
    /// the holder, else <see cref="Census.Unreadable"/>), not counted as a member; #318 m3: one whose entry is gone exited
    /// mid-scan and is absent.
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
                census = pid == pgid ? census with { HolderUnreadable = true } : census with { Unreadable = true };
                continue;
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
                census = census with
                {
                    Members = census.Members + 1,
                    LateMember = census.LateMember || late,
                    EarlyMember = census.EarlyMember || !late,
                    ForeignMember = census.ForeignMember || probe.Stat.Session != pgid,
                };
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
    /// What one scan of the process table found for a group (<see cref="Count"/>): whether the listing could be read, its
    /// live members, whether one started after the moment, whether one started not later than it, whether one is in
    /// another session than the group's id, whether a process holds the group's id, whether that one started after the
    /// moment, whether the holder's entry could not be read, and whether any other entry could not be read.
    /// </summary>
    private readonly record struct Census(
        bool Known,
        int Members,
        bool LateMember,
        bool EarlyMember,
        bool ForeignMember,
        bool Holder,
        bool HolderLate,
        bool HolderUnreadable,
        bool Unreadable);

    /// <summary>
    /// The SIGKILL decision of <see cref="Killable"/>: <see cref="Nothing"/> no live member left and the kill not
    /// provably safe (#368: the holder late or unreadable — members may still turn up, so the end reads as withheld);
    /// <see cref="Kill"/> the kill; <see cref="Withheld"/> members left but not proven.
    /// </summary>
    private enum KillCall
    {
        Nothing,
        Kill,
        Withheld,
    }
}
