// The real msg-relay runner of a wake (spec K3, plan A9): a child process started from argv (no shell), only from an
// absolute path (a bare name is never started: review P3-09 M4), its stdin closed
// and its output read and dropped (never kept: it is not the launcher's to log), killed with its whole tree when it
// outlives its time limit or the wake is cancelled. Its environment is the launcher's, as a command line run today has.
// Its process group (#256) is told once, right after the start (m2), and finished after a kill and after a normal exit;
// a relay that exited before its group was told has its group (its own pid, setsid in place) finished only while members
// started before its exit are left in it (#313).

using System.ComponentModel;
using System.Diagnostics;

namespace LeanWorker;

internal sealed class WakeRelay : IWakeRelay
{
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

        return await EndAsync(process, grouped, timeout, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The started relay's end: its output drained, its group told (m2), waited for up to <paramref name="timeout"/>,
    /// killed (its group, then its tree) on the time limit or a stop, its group finished after a normal exit too.
    /// </summary>
    private static async Task<RelayRun> EndAsync(Process process, bool grouped, TimeSpan timeout, CancellationToken cancellationToken)
    {
        process.StandardInput.Close();
        _ = DrainAsync(process.StandardOutput.BaseStream);
        _ = DrainAsync(process.StandardError.BaseStream);
        using CancellationTokenSource limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        // m2: the group is told once, now, from the live child (never again after it may have exited and been reaped);
        // members left in it keep its id reserved, so it is still this relay's group when it is finished below.
        int group = grouped ? await GroupAsync(process).ConfigureAwait(false) : 0;
        long? ended;
        try
        {
            await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
            // #313: the moment the exit was seen, read at once, for a group the read above missed (the relay was gone).
            bool missed = grouped && group is 0;
            ended = missed ? ProcFs.Host.UptimeTicks() : null;
        }
        catch (OperationCanceledException)
        {
            // m1: an exit seen before any signal is the relay's own end (a killed relay reports 128 + the signal; a
            // relay that traps the SIGTERM and exits 0 is never taken for a delivery, as it is not looked at here).
            bool exitedFirst = Exited(process);
            await KillAsync(process, group).ConfigureAwait(false);
            if (exitedFirst)
            {
                return RelayRun.Exited(process.ExitCode);
            }

            // #256, m3: started, then killed: whether it delivered is unknown, on the time limit and on a stop alike.
            return cancellationToken.IsCancellationRequested ? RelayRun.KilledOnStop : RelayRun.KilledOnTimeLimit;
        }

        // m2: what the relay left in its group after a normal exit is finished too (bounded, as on a kill). #313: also
        // after a fast exit the read above missed.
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
    /// told, or when that cannot be checked.
    /// </summary>
    private static int LeftGroup(Process process, long? ended)
    {
        if (ended is not { } end)
        {
            return 0;
        }

        try
        {
            int pid = process.Id;
            return ProcessGroup.LeftBehind(pid, end) ? pid : 0;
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
    /// seconds: <see cref="ProcessGroup.FinishAsync"/>, bounded), then its tree (what is left of it).
    /// </summary>
    private static async Task KillAsync(Process process, int group)
    {
        await FinishGroupAsync(group).ConfigureAwait(false);
        Kill(process);
    }

    /// <summary>
    /// Finishes the relay's group <paramref name="group"/> told at the start (none: nothing).
    /// <see cref="ProcessGroup.FinishAsync"/> never signals 0, 1 or the launcher's own group.
    /// </summary>
    private static async Task FinishGroupAsync(int group)
    {
        if (group <= 1)
        {
            return;
        }

        _ = await ProcessGroup.FinishAsync(group).ConfigureAwait(false);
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
