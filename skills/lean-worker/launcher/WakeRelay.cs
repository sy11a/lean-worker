// The real msg-relay runner of a wake (spec K3, plan A9): a child process started from argv (no shell), only from an
// absolute path (a bare name is never started: review P3-09 M4), its stdin closed
// and its output read and dropped (never kept: it is not the launcher's to log), killed with its whole tree when it
// outlives its time limit or the wake is cancelled. Its environment is the launcher's, as a command line run today has.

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

        process.StandardInput.Close();
        _ = DrainAsync(process.StandardOutput.BaseStream);
        _ = DrainAsync(process.StandardError.BaseStream);
        using CancellationTokenSource limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        try
        {
            await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await KillAsync(process, grouped).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return RelayRun.KilledOnTimeLimit; // #256: started, then killed: whether it delivered is unknown
        }

        return RelayRun.Exited(process.ExitCode);
    }

    /// <summary>
    /// Kills the relay: its process group when it leads one (SIGTERM, then SIGKILL after at most five seconds:
    /// <see cref="ProcessGroup.FinishAsync"/>, bounded), then its tree (what is left of it). The group is the one the
    /// still running relay leads (read from /proc, at most half a second; none told: the tree kill is all there is).
    /// </summary>
    private static async Task KillAsync(Process process, bool grouped)
    {
        int group = 0;
        try
        {
            group = grouped && !process.HasExited ? await ProcessGroup.ResolveAsync(process.Id).ConfigureAwait(false) : 0;
        }
        catch (InvalidOperationException)
        {
            // Gone already.
        }

        if (group > 0)
        {
            _ = await ProcessGroup.FinishAsync(group).ConfigureAwait(false);
        }

        Kill(process);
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
