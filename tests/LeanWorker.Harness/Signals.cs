using System.Diagnostics;
using System.Globalization;

namespace LeanWorker.Harness;

/// <summary>
/// Sends a POSIX signal to one process id through <c>/bin/sh kill</c> with an explicit PATH and an empty environment.
/// </summary>
internal static class Signals
{
    /// <summary>
    /// <c>kill -s &lt;signal&gt; -- &lt;pid&gt;</c>; a process that is already gone is not an error. At most 10 s.
    /// </summary>
    public static async Task SendAsync(int pid, string signal, CancellationToken cancel)
    {
        if (signal is not ("TERM" or "KILL" or "INT"))
        {
            throw new ArgumentOutOfRangeException(nameof(signal), signal, "TERM, KILL or INT");
        }

        ProcessStartInfo psi = new("/bin/sh") { UseShellExecute = false, RedirectStandardError = true };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("kill -s " + signal + " -- " + pid.ToString(CultureInfo.InvariantCulture) + " 2>/dev/null; exit 0");
        psi.Environment.Clear();
        psi.Environment["PATH"] = HarnessHome.ExplicitPath;
        using Process kill = Process.Start(psi)!;
        await kill.WaitForExitAsync(cancel).WaitAsync(TimeSpan.FromSeconds(10), TimeProvider.System, cancel);
    }

    /// <summary>
    /// Whether a process with <paramref name="pid"/> exists (it may be a zombie).
    /// </summary>
    public static bool Alive(int pid) => Directory.Exists("/proc/" + pid.ToString(CultureInfo.InvariantCulture));
}
