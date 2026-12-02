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
    public async Task<int?> RunAsync(string command, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(arguments);
        if (!Path.IsPathFullyQualified(command))
        {
            // Never a bare or relative name: Process would look it up in the current directory before PATH (review
            // P3-09 M4). The launcher resolves msg-relay itself (WakeRelayPath); anything else is not started.
            return null;
        }

        ProcessStartInfo info = new(command)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (string argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        using Process process = new() { StartInfo = info };
        try
        {
            if (!process.Start())
            {
                return null;
            }
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            return null;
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
            Kill(process);
            cancellationToken.ThrowIfCancellationRequested();
            return null;
        }

        return process.ExitCode;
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
