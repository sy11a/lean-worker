using System.Runtime.Versioning;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;
using static LeanWorker.Tests.WakeLaunchRig;

namespace LeanWorker.Tests;

/// <summary>
/// Review P3-09 at the launch (<see cref="WakeLaunchRig"/>, through <see cref="Launcher.RunAsync"/>). M3: a round that
/// throws after the owner track is known wakes the owner with status <c>error</c> and the exit code
/// <see cref="Program.ExitCodeOf"/> gives, and the exception still surfaces; a gate chain whose round 2 throws wakes once,
/// from round 2, or from round 1 when round 2 never claimed a run dir. m6: a wake that throws inside changes neither the
/// status nor the exit code. M4: the msg-relay lookup is given the run's folders, its answer is what msg-relay runs as,
/// and none found is no relay route. m1: the wake's stop is armed before the result block is printed.
/// </summary>
[Collection("launcher-process-state")]
[UnsupportedOSPlatform("windows")]
public sealed class WakeChainEndTests : IDisposable
{
    private const string LookupFailed = "test: the wake's lookup failed";

    private readonly TempDirs _dirs = new();

    public void Dispose() => _dirs.Dispose();

    /// <summary>
    /// The worker session's create (after the owner track, the run dir and status.json exist) meets a server that stops
    /// answering ("down") or a fault no handler maps ("bug"); the rest as <see cref="WakeLaunchRig.Server"/>.
    /// </summary>
    private static Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage?>> FailingCreate(string fault)
    {
        return (r, _) =>
        {
            if (r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath is "/api/session")
            {
                throw fault is "down" ? new HttpRequestException("test: the server stopped answering") : new NotSupportedException("test: a fault no handler maps");
            }

            return Task.FromResult(AcceptSynthetic(r));
        };
    }

    /// <summary>
    /// Review P3-09 M3, m6: the owner is woken once with status error and the code of the exception, which surfaces as
    /// before ("down": exit 8; "bug": the runtime's abort, 134); a wake whose msg-relay lookup throws changes neither.
    /// </summary>
    [Theory]
    [InlineData("down", false, LaunchRefused.ServerDown)]
    [InlineData("bug", false, Program.UnhandledExitCode)]
    [InlineData("down", true, LaunchRefused.ServerDown)]
    [InlineData("bug", true, Program.UnhandledExitCode)]
    public async Task M3_a_round_that_throws_after_the_owner_is_known_wakes_it_with_status_error_and_the_exception_still_surfacesAsync(string fault, bool wakeThrows, int code)
    {
        using FakeV2Server server = Server(orchestrator: true);
        server.Before = FailingCreate(fault);

        Action<Options>? throwingWake = wakeThrows ? o => o.WakeRelayLookup = _ => throw new InvalidOperationException(LookupFailed) : null;

        (Exception thrown, string state) = await LaunchThrowingAsync(_dirs, server, throwingWake);

        Assert.Equal(fault is "down" ? typeof(LaunchRefusedException) : typeof(NotSupportedException), thrown.GetType());
        Assert.Equal(code, Program.ExitCodeOf(thrown));
        string runDir = Assert.Single(RunDirs(state));
        JsonObject status = StatusFileAssert.Read(runDir);
        Assert.Equal("failed", status["phase"]?.GetValue<string>());
        if (wakeThrows)
        {
            Assert.DoesNotContain(server.Requests, r => IsSynthetic(r));
            Assert.Equal(UndeliveredLog.Undelivered, status["wake"]?.GetValue<string>());
            Assert.Contains("wake failed: " + LookupFailed, LauncherLog(runDir), StringComparison.Ordinal);
            return;
        }

        _ = OnePostBody(server, runDir, RunWake.ErrorStatus, code);
        Assert.Equal(UndeliveredLog.Delivered, status["wake"]?.GetValue<string>());
        JsonObject[] lines = await WakeLinesAsync(state);
        Assert.Equal([UndeliveredLog.Undelivered, UndeliveredLog.Delivered], States(lines), StringComparer.Ordinal);
        Assert.Equal((RunWake.ErrorStatus, code), (Str(lines[0], "status"), lines[0]["exit"]!.GetValue<int>()));
    }

    [Fact]
    public async Task M6_a_wake_that_throws_inside_changes_neither_the_status_nor_the_exit_code_of_a_success_runAsync()
    {
        using FakeV2Server server = Server(orchestrator: true);

        Opencode2WorkerSessionTests.Launched run = await LaunchAsync(_dirs, server, o => o.WakeRelayLookup = _ => throw new InvalidOperationException(LookupFailed));

        AssertSuccessWith(run, UndeliveredLog.Undelivered);
        Assert.DoesNotContain(server.Requests, r => IsSynthetic(r));
        Assert.Contains("wake failed: " + LookupFailed, LauncherLog(run.RunDir), StringComparison.Ordinal);
    }

    /// <summary>
    /// Round 2 of a chain fails: "create": the server stops answering at its worker session's create (the launch's second
    /// create; exit 8, round 2 has its run dir); "task": once round 1's gate ran (<paramref name="gateRan"/> exists), the
    /// first request of round 2 (its server check) removes the launch's task file (<paramref name="taskFile"/>), so
    /// round 2 is refused before it claims a run dir (exit 2) while the server keeps answering.
    /// </summary>
    private static Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage?>> FailingRound2(string at, string gateRan, Func<string?> taskFile)
    {
        int creates = 0;
        return (r, _) =>
        {
            bool create = r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath is "/api/session";
            if (at is "create" && create && Interlocked.Increment(ref creates) is 2)
            {
                throw new HttpRequestException("test: the server stopped answering in round 2");
            }

            if (at is "task" && File.Exists(gateRan) && taskFile() is { } task)
            {
                File.Delete(task);
            }

            return Task.FromResult(AcceptSynthetic(r));
        };
    }

    /// <summary>
    /// A launch of a gate chain (round 1's gate finds 3 results: continue; round 2's would be clean) whose round 2 fails
    /// as <see cref="FailingRound2"/> says for <paramref name="at"/>: the exception and the launch's state directory.
    /// </summary>
    private async Task<(Exception Thrown, string State)> FailingChainAsync(FakeV2Server server, string at)
    {
        string scratch = _dirs.Create("lw-wake-gate");
        string gate = await GateLoopTests.WriteSequenceScriptAsync(scratch, (1, 3), (0, 0));
        string? taskFile = null;
        server.Before = FailingRound2(at, Path.Combine(scratch, "n"), () => taskFile);
        return await LaunchThrowingAsync(_dirs, server, o =>
        {
            taskFile = o.TaskFile;
            RunAsyncGolden.WriteProfile(o.RunsRoot!, "test", GateLoopTests.GateProfile(gate));
        });
    }

    /// <summary>
    /// Review P3-09 M3: a gate chain whose round 1 continued and whose round 2 throws wakes once, with status error and
    /// the exception's code: from round 2 when it has a run dir ("create", exit 8), else from round 1 ("task", exit 2).
    /// </summary>
    [Theory]
    [InlineData("create", LaunchRefused.ServerDown)]
    [InlineData("task", Program.LaunchFailedExitCode)]
    public async Task M3_a_chain_whose_round_2_throws_after_round_1_continued_wakes_onceAsync(string at, int code)
    {
        using FakeV2Server server = Server(orchestrator: true);

        (Exception thrown, string state) = await FailingChainAsync(server, at);

        Assert.Equal(code, Program.ExitCodeOf(Assert.IsType<LaunchException>(thrown, exactMatch: false)));
        string[] runs = RunDirs(state);
        string round1 = Assert.Single(runs, d => !d.EndsWith("-gate2", StringComparison.Ordinal));
        string? round2 = runs.SingleOrDefault(d => d.EndsWith("-gate2", StringComparison.Ordinal));
        Assert.Equal(at is "create", round2 is not null);
        Assert.Equal(GateChain.Continue, StatusFileAssert.Read(round1)["end"]?["gate"]?.GetValue<string>());
        string woken = round2 ?? round1;
        // One wake for the chain: one post, from the round that ended it (or the one before it without a run dir).
        _ = OnePostBody(server, woken, RunWake.ErrorStatus, code);
        Assert.Equal(UndeliveredLog.Delivered, StatusFileAssert.Read(woken)["wake"]?.GetValue<string>());
        Assert.True(round2 is null || !StatusFileAssert.Read(round1).ContainsKey("wake"), "the round that continued the chain was woken for");
        Assert.All(await WakeLinesAsync(state), l => Assert.Equal(Wake.IdOf(Track, Path.GetFileName(woken)), Str(l, "id")));
    }

    /// <summary>
    /// A msg-relay runner that records each command with its arguments and answers 0 (delivered).
    /// </summary>
    private sealed class RecordingRelay : IWakeRelay
    {
        public List<(string Command, string[] Arguments)> Calls { get; } = [];

        public Task<RelayRun> RunAsync(string command, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken)
        {
            Calls.Add((command, [.. arguments]));
            return Task.FromResult(RelayRun.Exited(0));
        }
    }

    /// <summary>
    /// Review P3-09 M4: without wake.relay the launch's own lookup is asked, with the run's repository and run dir among
    /// the folders a hit may not lie in; what it finds is what msg-relay runs as, and none found is no relay route.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task M4_the_relay_lookup_gets_the_runs_folders_and_its_answer_is_the_command_or_no_relay_routeAsync(bool found)
    {
        using FakeV2Server server = Server(orchestrator: false);
        RecordingRelay relay = new();
        List<string> excluded = [];
        using EnvScope env = EnvScope.Clean((OwnerKeys.RelayNameVariable, "track-relay"));

        Opencode2WorkerSessionTests.Launched run = await LaunchAsync(_dirs, server, o =>
        {
            o.WakeRelayRunner = relay;
            o.WakeRelayLookup = folders =>
            {
                excluded.AddRange(folders);
                return found ? WakeSeams.FakeRelayPath : null;
            };
        });

        AssertSuccessWith(run, found ? UndeliveredLog.Delivered : UndeliveredLog.Undelivered);
        string[] real = [.. excluded.Select(e => ResolvedPath.Of(e))];
        Assert.Contains(ResolvedPath.Of(run.RunDir), real, StringComparer.Ordinal);
        Assert.Contains(ResolvedPath.Of(run.Repo), real, StringComparer.Ordinal);
        Assert.True(excluded.Count >= 3, string.Join(", ", excluded));
        if (found)
        {
            (string command, string[] arguments) = Assert.Single(relay.Calls);
            Assert.Equal(WakeSeams.FakeRelayPath, command);
            Assert.Equal(["send", "track-relay"], arguments[..2], StringComparer.Ordinal);
            return;
        }

        Assert.Empty(relay.Calls);
        JsonObject last = (await WakeLinesAsync(run.State))[^1];
        Assert.Equal((WakeSender.NoRoute, "track-relay"), (Str(last, "route"), Str(last, "target")));
        Assert.Contains("no msg-relay may be run", Str(last, "error"), StringComparison.Ordinal);
    }

    /// <summary>
    /// Console.Out of a launch, forwarded to <paramref name="inner"/>, noting at each write whether
    /// <paramref name="armed"/> held.
    /// </summary>
    private sealed class WatchedOut(TextWriter inner, Func<bool> armed) : TextWriter
    {
        private readonly List<bool> _armed = [];

        public override Encoding Encoding => inner.Encoding;

        /// <summary>
        /// Whether the stop was armed at each write, in order.
        /// </summary>
        public bool[] Armed
        {
            get
            {
                lock (_armed)
                {
                    return [.. _armed];
                }
            }
        }

        public override void Write(char value) => Write(value.ToString());

        public override void Write(string? value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return;
            }

            lock (_armed)
            {
                _armed.Add(armed());
            }

            inner.Write(value);
        }

        public override void Write(char[] buffer, int index, int count) => Write(new string(buffer, index, count));

        public override void Flush() => inner.Flush();
    }

    [Fact]
    public async Task Review_m1_the_wakes_stop_is_armed_before_the_result_block_and_let_go_after_the_wakeAsync()
    {
        using FakeV2Server server = Server(orchestrator: true);
        Options? options = null;
        WatchedOut? watched = null;

        Opencode2WorkerSessionTests.Launched run = await LaunchAsync(_dirs, server, o =>
        {
            options = o;
            watched = new WatchedOut(Console.Out, () => o.WakeStop is not null);
            Console.SetOut(watched);
        });

        AssertSuccessWith(run, UndeliveredLog.Delivered);
        // The result block is the launch's last output: written with the wake's stop armed, which the wake let go.
        bool[] armed = watched!.Armed;
        Assert.NotEmpty(armed);
        Assert.True(armed[^1], "the end of the result block was written before the wake's stop was armed");
        Assert.Null(options!.WakeStop);
    }
}
