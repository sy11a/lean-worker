// The real msg-relay runner of a wake (spec K3, plan A9): a child process started from argv (no shell), only from an
// absolute path (a bare name is never started: review P3-09 M4), its stdin closed
// and its output read and dropped (never kept: it is not the launcher's to log), killed with its whole tree when it
// outlives its time limit or the wake is cancelled. Its environment is the launcher's, as a command line run today has.
// Its process group (#256) is told once, right after the start (m2), and finished after a kill and after a normal exit;
// a relay that exited before its group was told has its group (its own pid, setsid in place) finished only while members
// started before its exit are left in it (#313), also when that exit is first seen at the time limit or on a stop
// (#318 m5). Once it started it never throws: a failure after the start is an unknown ending (#319 m4), and a failure
// after the group's finish was started does not finish the group a second time (#368 n3: the faulted kill then covers
// the tree only).

using System.ComponentModel;
using System.Diagnostics;

namespace LeanWorker;

internal sealed class WakeRelay : IWakeRelay
{
    private readonly GroupHost _host;
    private readonly Func<Process, Task<int>> _group;
    private readonly Func<Process, CancellationToken, Task> _wait;

    /// <summary>
    /// The real runner: the host's process table and signals, the group read from /proc, the relay's real exit.
    /// </summary>
    public WakeRelay()
        : this(GroupHost.System, group: null, wait: null)
    {
    }

    /// <summary>
    /// A test's runner (#318, #319): <paramref name="host"/> for the group's finish and the moment of the exit;
    /// <paramref name="group"/> in place of the read of the group right after the start (0: the read missed it; a throw:
    /// a failure after the start); <paramref name="wait"/> in place of the wait for the exit (one that throws
    /// <see cref="OperationCanceledException"/> after the exit is an exit first seen at the time limit or on a stop).
    /// Null keeps the real one.
    /// </summary>
    internal WakeRelay(GroupHost host, Func<Process, Task<int>>? group, Func<Process, CancellationToken, Task>? wait)
    {
        ArgumentNullException.ThrowIfNull(host);
        _host = host;
        _group = group ?? GroupAsync;
        _wait = wait ?? (async (process, token) => await process.WaitForExitAsync(token).ConfigureAwait(false));
    }

    /// <inheritdoc/>
    public async Task<RelayRun> RunAsync(string command, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(arguments);
        if (!Path.IsPathFullyQualified(command))
        {
            // Never a bare or relative name: Process would look it up in the current directory before PATH (review
            // P3-09 M4). The launcher resolves msg-relay itself (WakeRelayPath); anything else is not started.
            return RelayRun.NotStarted;
        }

        // #256: its own process group (setsid by full path, as the worker's), so the kill reaches what it started; --wait.
        bool grouped = ProcessGroup.Available;
        ProcessStartInfo info = new(grouped ? ProcessGroup.SetsidPath : command)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        if (grouped)
        {
            info.ArgumentList.Add("--wait");
            info.ArgumentList.Add(command);
        }

        arguments.ToList().ForEach(a => info.ArgumentList.Add(a));

        using Process process = new() { StartInfo = info };
        try
        {
            if (!process.Start())
            {
                return RelayRun.NotStarted;
            }
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            return RelayRun.NotStarted;
        }

        // #319 m-d: the group, once told (EndAsync), is known here too, so a failure after that finishes it. #368 n3:
        // whether EndAsync has started a finish of its own is known too, so a failure after that does not finish the
        // group a second time.
        int group = 0;
        bool finishedByEnd = false;
        try
        {
            return await EndAsync(process, grouped, timeout, told => group = told, () => finishedByEnd = true, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
        {
            // #319 m4: started, then the end failed: whether it delivered is unknown (a retry could post the wake twice),
            // so it is never a throw the sender would retry. What is left of it is killed: its group when it was told at
            // the start (#319 m-d: FinishAsync, under the same SIGKILL rule as the other paths), then its tree; an
            // unknown group, the tree only. The group's finish is skipped when EndAsync has started one (#368 n3): the
            // faulted kill then covers the tree only, never a second SIGTERM. A stop asked meanwhile ends it as one.
            await FaultedKillAsync(process, group, finishedByEnd).ConfigureAwait(false);
            return cancellationToken.IsCancellationRequested ? RelayRun.KilledOnStop : RelayRun.Faulted;
        }
    }

    /// <summary>
    /// #319 m-d: the kill after a failure of the end: <see cref="KillAsync"/> (the group told at the start, if any, then
    /// the tree). #368 n3: a group whose finish <see cref="EndAsync"/> has already started is not finished again — the
    /// faulted kill covers the tree only. A failure of the group's finish itself leaves the tree kill, and never
    /// escapes: the run ends faulted.
    /// </summary>
    private async Task FaultedKillAsync(Process process, int group, bool finishedByEnd)
    {
        if (!finishedByEnd)
        {
            try
            {
                await FinishGroupAsync(group).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
            {
                // The group could not be finished: the tree kill below is all there is.
            }
        }

        Kill(process);
    }

    /// <summary>
    /// The started relay's end: its output drained, its group told (m2; handed to <paramref name="told"/> as soon as it
    /// is known), waited for up to <paramref name="timeout"/>, killed (its group, then its tree) on the time limit or a
    /// stop, its group finished after its own exit too. #368 n3: <paramref name="finished"/> is called the moment a
    /// finish of the group is started here (on the kill, and after the exit), so the faulted end never starts a second
    /// one.
    /// </summary>
    private async Task<RelayRun> EndAsync(Process process, bool grouped, TimeSpan timeout, Action<int> told, Action finished, CancellationToken cancellationToken)
    {
        process.StandardInput.Close();
        _ = DrainAsync(process.StandardOutput.BaseStream);
        _ = DrainAsync(process.StandardError.BaseStream);
        using CancellationTokenSource limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        // m2: the group is told once, now, from the live child (never again after it may have exited and been reaped);
        // members left in it keep its id reserved, so it is still this relay's group when it is finished below.
        int group = grouped ? await _group(process).ConfigureAwait(false) : 0;
        told(group);
        try
        {
            await _wait(process, limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // m1: an exit seen before any signal is the relay's own end (a killed relay reports 128 + the signal; a
            // relay that traps the SIGTERM and exits 0 is never taken for a delivery, as it is not looked at here). It
            // is ended below as an exit seen by the wait (#318 m5: its group finished also when the read above missed).
            if (!Exited(process))
            {
                // #368 n3: the kill's finish is the end's own: from here on, a faulted end adds the tree kill only.
                finished();
                await KillAsync(process, group).ConfigureAwait(false);
                // #256, m3: started, then killed: whether it delivered is unknown, on the time limit and on a stop alike.
                return cancellationToken.IsCancellationRequested ? RelayRun.KilledOnStop : RelayRun.KilledOnTimeLimit;
            }
        }

        // #313, #318 m5: the moment the exit was seen, read at once, for a group the read above missed (the relay was
        // gone); then what the relay left in its group is finished (bounded, as on a kill): the group told at the start,
        // else its started pid's group while only members started before that moment are left in it (LeftGroup).
        long? ended = grouped && group is 0 ? _host.UptimeTicks() : null;
        finished();
        await FinishGroupAsync(group > 1 ? group : LeftGroup(process, ended)).ConfigureAwait(false);
        return RelayRun.Exited(process.ExitCode);
    }

    /// <summary>
    /// #313: the group of a relay that exited before <see cref="GroupAsync"/> could read it, when members are left in it.
    /// Grouped (setsid by full path, <c>--wait</c>), the relay is not a group leader when it starts, so setsid calls
    /// setsid() in place and execs: its group id is its started pid. That group is finished only while it holds live
    /// members, all started not later than <paramref name="ended"/> (the moment the exit was seen), and no live process
    /// has the id itself (<see cref="ProcessGroup.LeftBehind"/>): a process that reused the pid and called setsid after
    /// the relay's end is never signalled. 0 (nothing finished) when not grouped, when the moment or the pid cannot be
    /// told, or when that cannot be checked. #318 m5: the same proof holds for an exit first seen at the time limit or
    /// on a stop: it was seen (the process reaped) before any signal, and the moment is read right after that.
    /// </summary>
    private int LeftGroup(Process process, long? ended)
    {
        if (ended is not { } end)
        {
            return 0;
        }

        try
        {
            int pid = process.Id;
            return ProcessGroup.LeftBehind(pid, end, _host) ? pid : 0;
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
        {
            return 0;
        }
    }

    /// <summary>
    /// The group the just started relay leads (setsid: its own pid), read from /proc while it is still this launcher's
    /// unreaped child: a /proc read is kept only when the relay had not exited after it (a pid is not reused before its
    /// process is reaped), so the group is never another process's. 0 when it cannot be told that way (the tree kill is
    /// all there is). At most half a second (<see cref="ProcessGroup.ResolveAsync"/>).
    /// </summary>
    private static async Task<int> GroupAsync(Process process)
    {
        try
        {
            int pid = process.Id;
            int group = await ProcessGroup.ResolveAsync(pid).ConfigureAwait(false);
            return group == pid && !Exited(process) ? group : 0;
        }
        catch (InvalidOperationException)
        {
            return 0;
        }
    }

    /// <summary>
    /// Whether the relay has exited (and been reaped); a process that cannot be asked counts as exited.
    /// </summary>
    private static bool Exited(Process process)
    {
        try
        {
            return process.HasExited;
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            return true;
        }
    }

    /// <summary>
    /// Kills the relay: its process group when one was told at the start (SIGTERM, then SIGKILL after at most five
    /// seconds: <see cref="ProcessGroup.FinishAsync"/>, bounded), then its tree (what is left of it). #318 m-c: the
    /// SIGKILL follows the worker's rule, so a relay that forks on the SIGTERM (members started after it, all in the
    /// relay's session) is still killed.
    /// </summary>
    private async Task KillAsync(Process process, int group)
    {
        await FinishGroupAsync(group).ConfigureAwait(false);
        Kill(process);
    }

    /// <summary>
    /// Finishes the relay's group <paramref name="group"/> (told at the start, or <see cref="LeftGroup"/>; none: nothing).
    /// <see cref="ProcessGroup.FinishAsync"/> never signals 0, 1 or the launcher's own group.
    /// </summary>
    private async Task FinishGroupAsync(int group)
    {
        if (group <= 1)
        {
            return;
        }

        _ = await ProcessGroup.FinishAsync(group, _host).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads <paramref name="stream"/> to its end and drops it, so the child never blocks on a full pipe; a read that
    /// fails (the process disposed) ends it.
    /// </summary>
    private static async Task DrainAsync(Stream stream)
    {
        try
        {
            await stream.CopyToAsync(Stream.Null, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // The output is not kept either way.
        }
    }

    private static void Kill(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            // Gone already.
        }
    }
}
