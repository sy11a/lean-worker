using System.Diagnostics;
using System.Globalization;
using Xunit;

namespace LeanWorker.Harness;

/// <summary>
/// One opencode client command (for example <c>run --server &lt;url&gt;</c>) with a <see cref="HarnessHome"/>
/// environment, run to its end under a hard time limit.
/// </summary>
internal static class OpencodeClient
{
    /// <summary>
    /// What a finished client printed and how it ended.
    /// </summary>
    internal sealed record Result(int ExitCode, string Stdout, string Stderr);

    /// <summary>
    /// Runs <paramref name="binary"/> with <paramref name="args"/> in the home's work folder; its process tree is
    /// killed and the case fails when <paramref name="limit"/> passes.
    /// </summary>
    public static async Task<Result> RunAsync(HarnessHome home, string binary, IEnumerable<string> args, TimeSpan limit, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(home);
        ProcessStartInfo psi = home.StartInfo(binary, args, home.Work);
        using Process process = Process.Start(psi) ?? throw new InvalidOperationException("opencode did not start");
        process.StandardInput.Close();
        Task<string> stdout = process.StandardOutput.ReadToEndAsync(cancel);
        Task<string> stderr = process.StandardError.ReadToEndAsync(cancel);
        try
        {
            await process.WaitForExitAsync(cancel).WaitAsync(limit, TimeProvider.System, cancel);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            Assert.Fail("opencode " + string.Join(' ', psi.ArgumentList) + " did not end within " + limit.TotalSeconds.ToString(CultureInfo.InvariantCulture) + " s");
        }

        return new Result(process.ExitCode, await stdout, await stderr);
    }
}
