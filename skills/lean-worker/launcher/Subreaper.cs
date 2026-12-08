// The descendants the worker leaves behind that its process group cannot reach (#116): a child of
// the worker that left the group (setsid, setpgid, a double fork) is out of a group signal's reach,
// and it reparents to init the moment the worker exits — free to race the worktree decision's
// symlink checks before the deletes. With the launcher as its descendants' subreaper
// (prctl(PR_SET_CHILD_SUBREAPER), Linux only), those orphans are reparented to the launcher
// instead: right after the worker exits they are the launcher's own children, a /proc scan names
// them by their parent pid, and they are killed before the run decides anything over the worktree.
// Where the mechanism is missing (off Linux, or an old kernel without the prctl) nothing changes:
// the group kill alone remains, and the run says so as before (process-group: unavailable).

namespace LeanWorker;

/// <summary>
/// The sweep of the worker's orphaned descendants (issue #116): the launcher becomes its
/// descendants' subreaper before the worker starts (<see cref="Arm"/>), the children it already has
/// are snapshotted so they are never swept (<see cref="Children"/>), and after the worker's own
/// group was signalled the orphans it collected — the live processes whose parent is now the
/// launcher and that were not its children before — are killed, and reaped by pid only
/// (<see cref="Sweep"/>).
/// Linux only; the fallback is the current kill path (the process group's, and the tree kill of a
/// worker still running).
/// </summary>
internal static class Subreaper
{
    private static readonly ProcFs _proc = ProcFs.Host;

    // The sweep's reap window and tick, in milliseconds: a couple of seconds, long enough for a SIGKILLed
    // process to die and be collected, short enough that the run never waits on one that will not die.
    private const int ReapWindowMs = 2_000;
    private const int ReapTickMs = 10;

    /// <summary>
    /// Whether the sweep can run at all: Linux with prctl. Off it, <see cref="Arm"/> answers false
    /// and the caller skips the sweep.
    /// </summary>
    public static bool Available => OperatingSystem.IsLinux();

    /// <summary>
    /// Makes this launcher the subreaper of its descendants, so the worker's orphaned children are
    /// reparented here when the worker exits. Must run before the worker starts. False when the
    /// platform has no prctl or the call failed: no sweep then, the group kill alone remains.
    /// </summary>
    public static bool Arm() => NativeMethods.BecomeSubreaper();

    /// <summary>
    /// The pids of this process's live children right now (a /proc scan over the parent pid). The
    /// snapshot is taken before the worker starts, so the sweep can tell the launcher's own
    /// children (a v2 run's server, for one) from the orphans the worker leaves: only the new ones
    /// are swept.
    /// </summary>
    public static IReadOnlySet<int> Children()
    {
        HashSet<int> children = [];
        if (_proc.Pids() is not { } pids)
        {
            return children;
        }

        int me = Environment.ProcessId;
        foreach (int pid in pids)
        {
            if (_proc.ParentOf(pid)?.Ppid == me)
            {
                children.Add(pid);
            }
        }

        return children;
    }

    /// <summary>
    /// Kills the worker's orphaned descendants: every live process whose parent is this launcher
    /// now and that was not in <paramref name="before"/> (the launcher's own children before the
    /// worker started — a v2 run's server among them — is never swept). A candidate counts as the
    /// worker's only when its session says it escaped the worker's group: it made a session of its
    /// own (<c>setsid</c>, session == own pid), moved to another group of the worker's session
    /// (<c>setpgid</c>, session == <paramref name="workerPid"/>), or its session's leader is
    /// provably dead (a double fork's intermediate that died; its sid is that intermediate's pid).
    /// A process of an unrelated session with a living leader (another program's child this
    /// process happens to host) is spared. Each hit gets a SIGKILL: the run must go on, and a
    /// descendant that ignores SIGTERM has held the run already long enough. Afterwards only the
    /// pids that were signalled are reaped — <c>waitpid(pid, WNOHANG)</c> per pid in a bounded
    /// loop — and never <c>waitpid(-1)</c>: the launcher's other children are .NET Process objects
    /// (the v2 server, a concurrent git call) that wait on their own pids, and a child reaped out
    /// from under one can FailFast the runtime when its waitpid then finds no child. Returns how
    /// many were signalled.
    /// </summary>
    public static int Sweep(IReadOnlySet<int> before, int workerPid)
    {
        ArgumentNullException.ThrowIfNull(before);
        if (_proc.Pids() is not { } pids)
        {
            return 0;
        }

        int me = Environment.ProcessId;
        List<int> killed = [];
        foreach (int pid in pids)
        {
            if (pid == me || before.Contains(pid))
            {
                continue;
            }

            // A stat line that cannot be read is not an orphan to kill: the entry may be gone
            // already, and a process of another user (hidepid) was never this launcher's child.
            if (_proc.ParentOf(pid)?.Ppid != me)
            {
                continue;
            }

            ProcProbe probe = _proc.Stat(pid);
            if (probe.Kind is not ProbeKind.Present || probe.Stat.Exited)
            {
                continue;
            }

            if (!EscapedTheWorker(pid, probe.Stat, workerPid))
            {
                continue;
            }

            if (NativeMethods.Signal(pid, NativeMethods.SigKill))
            {
                killed.Add(pid);
            }
        }

        int signalled = killed.Count;
        ReapKilled(killed);
        return signalled;
    }

    /// <summary>
    /// Reaps exactly the pids the sweep signalled, never a blanket reap: <c>waitpid(pid, WNOHANG)</c> per
    /// signalled pid, ticked until the window (<see cref="ReapWindowMs"/>) is spent or none is left. A signalled
    /// process that dies within the window is collected; one that outlives it is left a zombie — that is
    /// deliberate, not a gap to close with <c>waitpid(-1)</c>: the zombie is already dead and holds only its pid
    /// slot until the launcher exits, while the blanket wait would reap children the launcher's own Process
    /// objects are still waiting on and can FailFast the runtime when their waitpid then finds no child.
    /// </summary>
    private static void ReapKilled(List<int> killed)
    {
        long start = Environment.TickCount64;
        while (killed.Count > 0 && Environment.TickCount64 - start < ReapWindowMs)
        {
            _ = killed.RemoveAll(pid => NativeMethods.ReapChild(pid) is not 0);
            if (killed.Count > 0)
            {
                Thread.Sleep(ReapTickMs);
            }
        }
    }

    /// <summary>
    /// Whether a live child of the launcher (<see cref="Sweep"/>'s candidates) plausibly was the
    /// worker's: its own session (a setsid escapee), the worker's session (a setpgid escapee that
    /// stayed in it), or a session whose leader is gone (a double fork's intermediate died). A
    /// session whose leader cannot be read spares the candidate: the launcher does not kill a
    /// process it cannot pin on the worker.
    /// </summary>
    private static bool EscapedTheWorker(int pid, ProcStat stat, int workerPid)
    {
        int sid = stat.Session;
        if (sid == pid || sid == workerPid)
        {
            return true;
        }

        ProcProbe leader = _proc.Stat(sid);
        return leader.Kind is ProbeKind.Absent || (leader.Kind is ProbeKind.Present && leader.Stat.Exited);
    }
}
