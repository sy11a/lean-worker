using System.Diagnostics;

namespace LeanWorker;

/// <summary>
/// The real run client of a v2 run as <see cref="V2Stop"/> signals it: signals go to its pid only, never a group.
/// </summary>
internal sealed class ClientProcess(Process process) : IStopTarget
{
    public bool HasExited
    {
        get
        {
            try { return process.HasExited; }
            catch (InvalidOperationException) { return true; }
        }
    }

    public void Terminate() => _ = NativeMethods.Signal(process.Id, NativeMethods.SigTerm);

    public void Kill() => _ = NativeMethods.Signal(process.Id, NativeMethods.SigKill);

    public async Task<int> ExitedAsync(CancellationToken cancellationToken)
    {
        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        return process.ExitCode;
    }
}
