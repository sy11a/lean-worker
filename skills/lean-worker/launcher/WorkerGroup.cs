// The worker's own process group: the worker leads one (Linux, through setsid), so the processes
// it leaves behind can be signalled after it exits. They are reparented to init the moment the
// worker is gone, so a tree kill cannot reach them (issue #116).

namespace LeanWorker;

/// <summary>
/// The process group of the worker: the group it leads and the members of it that were still
/// alive when the worker exited.
/// </summary>
internal sealed class WorkerGroup
{
    /// <summary>
    /// Whether the worker could get a group of its own: Linux with setsid. Without it the worker
    /// runs in the launcher's own group, which is never signalled.
    /// </summary>
    public bool Available { get; init; } = ProcessGroup.Available;

    /// <summary>
    /// #368 n2: the process table the survivors are counted on — the host's (<see cref="GroupHost.System"/>), or a
    /// test's own, so <see cref="Finished"/>'s count and note can be driven against a fake table.
    /// </summary>
    public GroupHost Host { get; init; } = GroupHost.System;

    /// <summary>
    /// The id of the group the worker leads. Zero while it is unknown: the group could not be read.
    /// </summary>
    public int GroupId { get; private set; }

    /// <summary>
    /// The members of the group that were still alive when the worker exited: the processes the
    /// worker left behind. -1 while the group was never established.
    /// </summary>
    public int Leftovers { get; private set; } = -1;

    /// <summary>
    /// The members of the group that were still there after the SIGKILL: zero when none were — or when they could not
    /// be counted (<see cref="SurvivorsUnreadable"/>).
    /// </summary>
    public int Survivors { get; private set; }

    /// <summary>
    /// #368 n2: whether the survivors could not be counted (the process listing could not be read): <see cref="Survivors"/>
    /// is 0 then without meaning none are left.
    /// </summary>
    public bool SurvivorsUnreadable { get; private set; }

    /// <summary>
    /// #318 m-b: whether the SIGKILL was not sent while members were left after the SIGTERM — the group could not be
    /// proven still the worker's, or the scan saw no member it could prove it with (#368 n1): <see cref="Survivors"/>
    /// then got the SIGTERM only, and are never read as having survived a SIGKILL.
    /// </summary>
    public bool KillWithheld { get; private set; }

    /// <summary>
    /// Records the group the worker leads, as read from the process it was started as.
    /// </summary>
    public void Resolved(int groupId) => GroupId = groupId;

    /// <summary>
    /// Records the end of the group: the members that were still alive when it was signalled, and whether the SIGKILL
    /// was withheld.
    /// </summary>
    public void Finished(ProcessGroup.GroupEnd end)
    {
        Leftovers = end.Leftovers;
        KillWithheld = end.KillWithheld;
        // The members that are still there after the end, counted on the host's table (#368 n2: injectable, so a test
        // can drive the count): ProcessGroup.FinishAsync waits for the killed ones to die, so what is left is what the
        // SIGKILL could not end — or, the kill not sent, what only got the SIGTERM. A listing that cannot be read is
        // recorded (Alive answers 0 for it), so the withheld note can say the count is unknown instead of reading as
        // none left. A group that was never signalled (the launcher's own, or one whose id could not be read) has no
        // survivors to report.
        IReadOnlyList<int>? pids = end.Leftovers > 0 ? Host.Pids() : [];
        SurvivorsUnreadable = pids is null;
        Survivors = pids is null ? 0 : ProcessGroup.Alive(GroupId, Host);
    }
}
