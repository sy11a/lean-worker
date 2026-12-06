using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// U1 and A1 on the real launcher process: `run` and `wait` as a first word reach their verbs (they were refused as
/// unknown options before), a refusal is exit 2 with its one line on stderr and nothing on stdout, a success is exit 0
/// with its one stdout line, and every other bare first word is refused as ever. The state directory is a folder of the
/// test (StateDirScope's variable), so no real store or run index is touched; nothing here reaches systemd.
/// </summary>
[Collection("launcher-process-state")]
public sealed class SessionVerbProcessTests : IDisposable
{
    private static readonly TimeSpan _limit = TimeSpan.FromSeconds(60);

    private readonly TempDirs _dirs = new();

    public void Dispose() => _dirs.Dispose();

    private async Task<(LauncherProcess.Result Result, string State)> RunAsync(string[] args, string? state = null, string? track = "alpha/beta")
    {
        string folder = state ?? _dirs.Create("lw-verb-state");
        System.Diagnostics.ProcessStartInfo psi = LauncherProcess.StartInfo(args, _dirs.Create("lw-verb-cwd"), folder, (StateDirScope.Variable, folder), ("LEAN_WORKER_TRACK", track));
        LauncherProcess.Result result = await LauncherProcess.RunAsync(psi, _limit);
        return (result, folder);
    }

    [Fact]
    public async Task U1_run_without_a_command_is_the_verbs_refusal_exit_2_one_line_on_stderr_nothing_on_stdoutAsync()
    {
        (LauncherProcess.Result r, string state) = await RunAsync(["run"]);

        Assert.Equal(2, r.ExitCode);
        Assert.Equal(string.Empty, r.Stdout);
        Assert.StartsWith("lean-worker run: a command is required after --", r.Stderr, StringComparison.Ordinal);
        _ = Assert.Single(r.Stderr.TrimEnd().Split('\n'));
        Assert.Empty(Directory.GetFileSystemEntries(state));
    }

    [Fact]
    public async Task U4_run_refuses_a_dollar_argument_naming_it_and_creates_nothingAsync()
    {
        (LauncherProcess.Result r, string state) = await RunAsync(["run", "--", "echo", "$HOME"]);

        Assert.Equal(2, r.ExitCode);
        Assert.Equal(string.Empty, r.Stdout);
        Assert.StartsWith("lean-worker run: an argument containing $ is refused", r.Stderr, StringComparison.Ordinal);
        Assert.Contains("$HOME", r.Stderr, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFileSystemEntries(state));
    }

    [Fact]
    public async Task U5_run_with_no_store_is_refused_naming_the_path_and_the_store_is_not_createdAsync()
    {
        (LauncherProcess.Result r, string state) = await RunAsync(["run", "--", "true"]);

        Assert.Equal(2, r.ExitCode);
        Assert.Equal(string.Empty, r.Stdout);
        Assert.StartsWith("lean-worker run: ", r.Stderr, StringComparison.Ordinal);
        Assert.Contains(Path.Combine(state, "sessionctl") + " is missing; install or enable sessionctl", r.Stderr, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFileSystemEntries(state));
    }

    [Fact]
    public async Task A1_wait_with_no_store_is_refused_and_with_no_owner_track_is_refusedAsync()
    {
        (LauncherProcess.Result noStore, string state) = await RunAsync(["wait"]);
        (LauncherProcess.Result noTrack, _) = await RunAsync(["wait"], track: null);

        Assert.Equal(2, noStore.ExitCode);
        Assert.Equal(string.Empty, noStore.Stdout);
        Assert.Contains("lean-worker wait: ", noStore.Stderr, StringComparison.Ordinal);
        Assert.Contains("is missing; install or enable sessionctl", noStore.Stderr, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFileSystemEntries(state));
        Assert.Equal(2, noTrack.ExitCode);
        Assert.Equal("lean-worker wait: " + OwnerKeys.NoTrackRefusal, noTrack.Stderr.TrimEnd());
    }

    [Fact]
    public async Task A4_wait_with_a_store_registers_one_record_prints_one_line_and_exits_0Async()
    {
        string state = _dirs.Create("lw-verb-store");
        Fs.MakeDir(Path.Combine(state, "sessionctl", "waits"));

        (LauncherProcess.Result r, _) = await RunAsync(["wait", "--note", "x"], state);

        Assert.Equal(0, r.ExitCode);
        Assert.Equal(string.Empty, r.Stderr);
        string[] t = r.Stdout.TrimEnd().Split(' ');
        Assert.Equal(9, t.Length);
        Assert.Equal("waiting", t[0]);
        Assert.True(Shape.Is("w########T######-~~~~", t[1]), t[1]);
        Assert.Equal("until", t[2]);
        Assert.True(Shape.Is("####-##-##T##:##:##.###Z", t[3]), t[3]);
        Assert.Equal("(wake", t[4]);
        Assert.True(Shape.Is("msg_lw~~~~~~~~~~~~~~~~~~~~~~~~);", t[5]), t[5]);
        Assert.Equal("end your turn", string.Join(' ', t[6..]));
        string record = Assert.Single(Directory.GetFiles(Path.Combine(state, "sessionctl", "waits")));
        Assert.Equal(t[1] + ".json", Path.GetFileName(record));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, Fs.Mode(record));
    }

    [Theory]
    [InlineData("frobnicate")]
    [InlineData("runs")]
    [InlineData("waits")]
    [InlineData("running")]
    public async Task U1_any_other_bare_first_word_is_refused_as_before_by_the_launch_pathAsync(string word)
    {
        (LauncherProcess.Result r, string state) = await RunAsync([word]);

        Assert.Equal(2, r.ExitCode);
        Assert.StartsWith("LEAN-WORKER LAUNCH FAILED:", r.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain("lean-worker run:", r.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("lean-worker wait:", r.Stderr, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFileSystemEntries(state));
    }
}
