using System.Runtime.Versioning;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// Review P3-09 M3: the exit code a chain that died with an exception ends with, which its wake says
/// (<see cref="Program.ExitCodeOf"/>): a refused server check's own code (8, 9), 2 for every exception Main reports as a
/// failed launch (<see cref="Program.IsLaunchFailure"/>), else the runtime's abort for an exception Main does not catch;
/// that last code measured on the real launcher process.
/// </summary>
[Collection("launcher-process-state")]
public sealed class ProgramExitCodeTests : IDisposable
{
    private readonly TempDirs _dirs = new();

    public void Dispose() => _dirs.Dispose();

    private static Exception Make(string kind)
    {
        return kind switch
        {
            "launch" => new LaunchException("refused"),
            "server-down" => new LaunchRefusedException(LaunchRefused.ServerDown, "down"),
            "version" => new LaunchRefusedException(LaunchRefused.VersionRefused, "version"),
            "json" => new System.Text.Json.JsonException("bad json"),
            "format" => new FormatException("bad number"),
            "overflow" => new OverflowException("too big"),
            "io" => new IOException("disk"),
            "file-not-found" => new FileNotFoundException("gone"),
            "unauthorized" => new UnauthorizedAccessException("denied"),
            "invalid-operation" => new InvalidOperationException("state"),
            "disposed" => new ObjectDisposedException("disposed"),
            "win32" => new System.ComponentModel.Win32Exception(2, "no such file"),
            "not-supported" => new NotSupportedException("bug"),
            "argument" => new ArgumentOutOfRangeException(nameof(kind), "bug"),
            "key" => new KeyNotFoundException("bug"),
            "http" => new HttpRequestException("transport"),
            "cancelled" => new OperationCanceledException("cancelled"),
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "no such kind"),
        };
    }

    [Theory]
    [InlineData("launch", true, 2)]
    [InlineData("server-down", true, 8)]
    [InlineData("version", true, 9)]
    [InlineData("json", true, 2)]
    [InlineData("format", true, 2)]
    [InlineData("overflow", true, 2)]
    [InlineData("io", true, 2)]
    [InlineData("file-not-found", true, 2)]
    [InlineData("unauthorized", true, 2)]
    [InlineData("invalid-operation", true, 2)]
    [InlineData("disposed", true, 2)]
    [InlineData("win32", true, 2)]
    [InlineData("not-supported", false, 134)]
    [InlineData("argument", false, 134)]
    [InlineData("key", false, 134)]
    [InlineData("http", false, 134)]
    [InlineData("cancelled", false, 134)]
    public void M3_ExitCodeOf_maps_each_exception_as_Main_does(string kind, bool launchFailure, int code)
    {
        Exception ex = Make(kind);

        Assert.Equal(launchFailure, Program.IsLaunchFailure(ex));
        Assert.Equal(code, Program.ExitCodeOf(ex));
    }

    [Fact]
    public void M3_the_codes_are_the_launchers_own()
    {
        Assert.Equal(2, Program.LaunchFailedExitCode);
        Assert.Equal(134, Program.UnhandledExitCode);
    }

    /// <summary>
    /// What the real launcher process ends with when a managed exception is not caught (measured, not assumed): no
    /// command of the launcher lets one leave Main on purpose, so the process is given a startup hook that cannot load,
    /// whose exception the runtime reports as unhandled in the same process, on the same runtime, as one leaving Main.
    /// </summary>
    [Fact]
    [UnsupportedOSPlatform("windows")]
    public async Task M3_an_unhandled_exception_ends_the_launcher_process_with_UnhandledExitCodeAsync()
    {
        string cwd = _dirs.Create("lw-unhandled-cwd");
        string state = _dirs.Create("lw-unhandled-state");
        string hook = Path.Combine(_dirs.Create("lw-unhandled-hook"), "absent-hook.dll");

        LauncherProcess.Result result = await LauncherProcess.RunAsync(
            LauncherProcess.StartInfo(["stats", "--runs-root", cwd], cwd, state, ("DOTNET_STARTUP_HOOKS", hook)), TimeSpan.FromSeconds(60));

        string why = "exit " + result.ExitCode.ToString(System.Globalization.CultureInfo.InvariantCulture) + "\nstdout: " + result.Stdout + "\nstderr: " + result.Stderr;
        Assert.DoesNotContain("LEAN-WORKER LAUNCH FAILED", result.Stdout, StringComparison.Ordinal);
        Assert.Contains("Unhandled exception", result.Stderr, StringComparison.Ordinal);
        Assert.True(result.ExitCode == Program.UnhandledExitCode, why);
    }
}
