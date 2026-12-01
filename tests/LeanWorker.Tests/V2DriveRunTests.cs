using System.Diagnostics;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// P3-04 (spec W5, L1-L4; reviews M6, M7, minor 9, N1, A-D of round 4): <see cref="Launcher.RunWorkerAsync"/> with a
/// <see cref="V2Drive"/> of fakes and a real <c>sh</c> client. Every end that is not the session's own outcome runs the
/// stop (a crashed end, a metering failure, a launcher failure at the writers, the wait or the stop itself), the stop
/// comes before the client's group is signalled, a stop that throws is not run twice, and a cap seen after the end or
/// during the stop is still the run's cap; v1 keeps its kill.
/// </summary>
[Collection("launcher-process-state")]
public sealed class V2DriveRunTests : IDisposable
{
    private const string ReadsStdin = "cat >/dev/null; exit 0";
    private const string Sleeps = "cat >/dev/null; sleep 30";

    private readonly string _dir = Directory.CreateTempSubdirectory("lw-v2drive").FullName;

    public void Dispose() => RunAsyncGolden.DeleteTempDir(_dir);

    private static Prepared Shell(string script) => new("/bin/sh", ["-c", script], [], "sh", ScratchDirectory: null);

    private string StreamPath => Path.Combine(_dir, "run.log");

    private string StderrPath => Path.Combine(_dir, "stderr.txt");

    /// <summary>
    /// The drive's fakes and what they saw.
    /// </summary>
    private sealed class Fakes
    {
        private V2Drive? _drive;

        public TaskCompletionSource End { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool OwnEnd { get; set; }

        public Func<V2Drive, CancellationToken, Task>? Wait { get; init; }

        public Func<V2Drive, Task>? OnStop { get; init; }

        public Func<int, Task<bool>>? OnExit { get; init; }

        public List<string> Stops { get; } = [];

        public List<bool> ClientRunningAtStop { get; } = [];

        public List<int> ExitCodes { get; } = [];

        public int Interrupts { get; private set; }

        public V2Drive Drive => _drive ??= New();

        private V2Drive New()
        {
            return new V2Drive(
            async token => await (Wait?.Invoke(_drive!, token) ?? End.Task.WaitAsync(token)),
            async (target, why) =>
            {
                Stops.Add(why);
                ClientRunningAtStop.Add(!target.HasExited);
                await (OnStop?.Invoke(_drive!) ?? Task.CompletedTask);
            },
            async (code, _) =>
            {
                ExitCodes.Add(code);
                return OnExit is null || await OnExit(code);
            },
            () =>
            {
                Interrupts++;
                return Task.CompletedTask;
            },
            () => OwnEnd);
        }
    }

    private async Task<(int ExitCode, bool TimedOut, bool CapKilled)> RunAsync(Prepared prep, Fakes fakes, string? streamPath = null)
    {
        using V2Drive drive = fakes.Drive;
        return await Launcher.RunWorkerAsync(prep, "the task\n", streamPath ?? StreamPath, StderrPath, timeoutMinutes: 5, _ => true, _ => false, live: null, drive);
    }

    // ---- the session's own end, and N1's other ends ----

    [Fact]
    public async Task The_session_own_end_needs_no_stopAsync()
    {
        Fakes fakes = new() { OwnEnd = true };
        fakes.End.SetResult();

        (int code, bool timedOut, bool capKilled) = await RunAsync(Shell(ReadsStdin), fakes);

        Assert.Equal((0, false, false), (code, timedOut, capKilled));
        Assert.Empty(fakes.Stops);
        Assert.Equal(0, fakes.Interrupts);
    }

    [Fact]
    public async Task The_follower_crashed_end_is_stoppedAsync()
    {
        Fakes fakes = new() { OwnEnd = false };
        fakes.End.SetResult();

        (_, _, bool capKilled) = await RunAsync(Shell(ReadsStdin), fakes);

        Assert.Equal(["the run ended without the session's own end"], fakes.Stops);
        Assert.False(capKilled);
    }

    [Fact]
    public async Task A_metering_failure_the_follower_asks_for_is_stopped_and_is_the_run_stopAsync()
    {
        Prepared prep = Shell(ReadsStdin);
        Fakes fakes = new()
        {
            Wait = async (drive, token) =>
            {
                drive.Request(WorkerStop.MeteringFailure);
                await Task.Delay(Timeout.InfiniteTimeSpan, TimeProvider.System, token);
            },
        };

        (_, _, bool capKilled) = await RunAsync(prep, fakes);

        Assert.Equal(["metering failure"], fakes.Stops);
        Assert.True(capKilled);
        Assert.Equal(WorkerStop.MeteringFailure, prep.FirstStop);
        Assert.False(prep.StoppedByMeter);
    }

    [Fact]
    public async Task A_cap_on_the_last_step_with_the_end_winning_is_still_the_capAsync()
    {
        Prepared prep = Shell(ReadsStdin);
        Fakes fakes = new()
        {
            OwnEnd = true,
            Wait = (drive, _) =>
            {
                drive.Request(WorkerStop.Meter);
                return Task.CompletedTask;
            },
        };

        (_, _, bool capKilled) = await RunAsync(prep, fakes);

        Assert.True(capKilled);
        Assert.Equal(WorkerStop.Meter, prep.FirstStop);
        Assert.True(prep.StoppedByMeter);
    }

    [Fact]
    public async Task A_cap_reached_during_the_stop_is_read_again_after_itAsync()
    {
        Prepared prep = Shell(ReadsStdin);
        Fakes fakes = new()
        {
            OnStop = drive =>
            {
                drive.Request(WorkerStop.Meter);
                return Task.CompletedTask;
            },
        };
        fakes.End.SetResult();

        (_, _, bool capKilled) = await RunAsync(prep, fakes);

        _ = Assert.Single(fakes.Stops);
        Assert.True(capKilled);
        Assert.True(prep.StoppedByMeter);
    }

    [Fact]
    public async Task A_client_that_exits_first_asks_whether_the_run_goes_on_and_a_crashed_answer_is_stoppedAsync()
    {
        Fakes? fakes = null;
        fakes = new Fakes
        {
            OnExit = _ =>
            {
                fakes!.End.SetResult();
                return Task.FromResult(false);
            },
        };

        (int code, _, _) = await RunAsync(Shell("exit 3"), fakes);

        Assert.Equal(3, code);
        Assert.Equal([3], fakes.ExitCodes);
        Assert.Equal(["the run ended without the session's own end"], fakes.Stops);
    }

    // ---- launcher failures: the stop before the group kill ----

    [Fact]
    public async Task A_failure_in_the_wait_stops_the_session_while_the_client_still_runs_then_rethrowsAsync()
    {
        Fakes fakes = new() { Wait = (_, _) => throw new InvalidOperationException("wait broke") };
        Stopwatch elapsed = Stopwatch.StartNew();

        InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(async () => await RunAsync(Shell(Sleeps), fakes));

        Assert.Equal("wait broke", ex.Message);
        Assert.Equal(["launcher failure"], fakes.Stops);
        Assert.Equal([true], fakes.ClientRunningAtStop);
        Assert.Equal(0, fakes.Interrupts);
        Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(20), $"took {elapsed.Elapsed}");
    }

    [Fact]
    public async Task A_stop_that_throws_on_the_normal_path_is_not_run_again_the_bare_interrupt_follows_and_its_failure_is_thrownAsync()
    {
        Fakes fakes = new() { OnStop = _ => throw new InvalidOperationException("stop broke") };
        fakes.End.SetResult();

        InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(async () => await RunAsync(Shell(Sleeps), fakes));

        Assert.Equal("stop broke", ex.Message);
        _ = Assert.Single(fakes.Stops);
        Assert.Equal(1, fakes.Interrupts);
    }

    [Fact]
    public async Task A_stop_that_fails_with_any_exception_on_the_failure_path_falls_back_to_the_interrupt_and_the_original_is_thrownAsync()
    {
        Fakes fakes = new()
        {
            Wait = (_, _) => throw new InvalidOperationException("wait broke"),
            OnStop = _ => throw new NotSupportedException("stop broke too"),
        };

        InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(async () => await RunAsync(Shell(Sleeps), fakes));

        Assert.Equal("wait broke", ex.Message);
        Assert.Equal(["launcher failure"], fakes.Stops);
        Assert.Equal(1, fakes.Interrupts);
    }

    [Fact]
    public async Task A_failure_before_the_stdin_write_stops_the_session_and_still_finishes_the_groupAsync()
    {
        Prepared prep = Shell(Sleeps);
        Fakes fakes = new();
        string missing = Path.Combine(_dir, "no-such-folder", "run.log");

        _ = await Assert.ThrowsAsync<DirectoryNotFoundException>(async () => await RunAsync(prep, fakes, missing));

        Assert.Equal(["launcher failure"], fakes.Stops);
        Assert.Equal([true], fakes.ClientRunningAtStop);
        Assert.True(!prep.Group.Available || prep.Leftovers >= 0, "the group was not finished");
    }

    // ---- v1 ----

    [Fact]
    public async Task V1_keeps_its_tree_kill_on_the_capAsync()
    {
        Prepared prep = Shell("echo a; sleep 30");
        Stopwatch elapsed = Stopwatch.StartNew();

        (int code, bool timedOut, bool capKilled) = await Launcher.RunWorkerAsync(prep, string.Empty, StreamPath, StderrPath, timeoutMinutes: 5, _ => true, _ => true);

        Assert.True(capKilled);
        Assert.False(timedOut);
        Assert.NotEqual(0, code);
        Assert.Equal(WorkerStop.Meter, prep.FirstStop);
        Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(10), $"took {elapsed.Elapsed}");
        Assert.Equal(["a"], await File.ReadAllLinesAsync(StreamPath, TestContext.Current.CancellationToken));
    }
}
