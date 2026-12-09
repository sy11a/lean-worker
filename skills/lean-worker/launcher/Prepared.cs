using System.Diagnostics;

namespace LeanWorker;

/// <summary>
/// A prepared worker start. <c>Env</c> may hold a secret (the v2 run client's <c>OPENCODE_PASSWORD</c>, decision
/// #232): it is only read by <c>WorkerProcess.StartInfo</c> and must never be formatted, so <see cref="ToString"/>
/// leaves it out.
/// </summary>
internal sealed record Prepared(
    string Executable,
    List<string> Args,
    Dictionary<string, string?> Env,
    string CommandText,
    string? ScratchDirectory,
    string? WorkingDirectory = null)
{
    /// <summary>
    /// The worker's own process group: the worker leads one (Linux, through setsid), so the
    /// processes it leaves behind can be signalled after it exits — they are reparented to init
    /// then and out of a tree kill's reach (issue #116). Without setsid there is no group of its
    /// own, and the run says so.
    /// </summary>
    public WorkerGroup Group { get; init; } = new();

    /// <summary>
    /// The processes of the worker's group that were still alive when the worker exited; -1 when
    /// there was no group of its own or its id could not be read.
    /// </summary>
    public int Leftovers => Group.Leftovers;

    /// <summary>
    /// The reason of the stream thread's first stop of the worker (<c>WorkerProcess.StopOnce</c>), set once the
    /// stream is done; null when the stream thread never stopped it. Later stops keep it.
    /// </summary>
    public WorkerStop? FirstStop { get; set; }

    /// <summary>
    /// The first stop came from the line callback (the meter's cap or its no-usage stop), not a metering failure.
    /// </summary>
    public bool StoppedByMeter => FirstStop is WorkerStop.Meter;

    /// <summary>
    /// The note of a run whose worker had no process group of its own (or whose group could not
    /// be read), or whose group still had members after the SIGKILL (or after the SIGTERM, the SIGKILL withheld, or
    /// the survivors unreadable: #368 n2): null when the group worked.
    /// </summary>
    public string? GroupNote()
    {
        if (!Group.Available)
        {
            return ProcessGroup.UnavailableNote;
        }

        if (Group.Leftovers < 0)
        {
            return ProcessGroup.UnknownNote;
        }

        // #368 n2: a withheld SIGKILL whose survivors could not be counted (the listing unreadable) is said as such —
        // never read silently as none left, and never as processes the kill could not end (none was sent).
        if (Group.KillWithheld && Group.SurvivorsUnreadable && Group.Leftovers > 0)
        {
            return ProcessGroup.WithheldUnreadableNote();
        }

        if (Group.Survivors <= 0)
        {
            return null;
        }

        // #318 m-b: a withheld SIGKILL is said as such, never as processes the kill could not end.
        return Group.KillWithheld ? ProcessGroup.WithheldNote(Group.Survivors) : ProcessGroup.SurvivedNote(Group.Survivors);
    }

    /// <summary>
    /// Puts the worker into a process group of its own: setsid makes it a session (and group)
    /// leader, and --wait keeps the launcher's own exit code the worker's.
    /// </summary>
    public void ApplyGroup(ProcessStartInfo psi)
    {
        if (!Group.Available)
        {
            return;
        }

        psi.FileName = ProcessGroup.SetsidPath;
        psi.ArgumentList.Insert(0, Executable);
        psi.ArgumentList.Insert(0, "--wait");
    }

    /// <summary>
    /// Reads the group the worker leads, from the process it was started as. Without a group of
    /// its own there is nothing to read.
    /// </summary>
    public async Task ResolveGroupAsync(int pid)
    {
        if (!Group.Available)
        {
            return;
        }

        Group.Resolved(await ProcessGroup.ResolveAsync(pid).ConfigureAwait(false));
    }

    /// <summary>
    /// The end of the group after the worker exited: the members that are still alive are counted,
    /// the group is signalled, and the ones that survive five seconds are killed. Without a group of
    /// its own nothing is signalled. The finish and the survivor count run on the group's own
    /// <see cref="WorkerGroup.Host"/> (#368 n2).
    /// </summary>
    public async Task FinishGroupAsync()
    {
        if (!Group.Available)
        {
            return;
        }

        Group.Finished(await ProcessGroup.FinishAsync(Group.GroupId, Group.Host).ConfigureAwait(false));
    }

    /// <summary>
    /// The record's text, in place of the generated one: only the executable, the command text and the directories,
    /// never <c>Env</c>, which may hold a secret.
    /// </summary>
    public override string ToString() =>
        $"Prepared {{ Executable = {Executable}, CommandText = {CommandText}, ScratchDirectory = {ScratchDirectory}, WorkingDirectory = {WorkingDirectory} }}";
}
