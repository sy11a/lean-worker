using System.Net;
using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Xunit;
using static LeanWorker.Tests.WakeLaunchRig;

namespace LeanWorker.Tests;

/// <summary>
/// Review P3-09 M3 (fix 2) at the launch (<see cref="WakeLaunchRig"/>, through <see cref="Launcher.RunAsync"/>): a gate
/// chain whose round 1 continued and whose round 2 fails before it claims a run dir (its server check, another check of
/// its resolution, or a refused continuation) still wakes the owner once, from round 1, with status <c>error</c> and the
/// launcher's exit code, through round 1's own server (<see cref="Outcome.RoundServer"/>, #261); a server gone by then
/// leaves the wake <c>undelivered</c> with its log lines and the stderr line; a wake step that throws prints its stderr
/// line. The server password is in none of the stderr, the launcher log or the wake text.
/// </summary>
[Collection("launcher-process-state")]
[UnsupportedOSPlatform("windows")]
public sealed class WakeLaterRoundTests : IDisposable
{
    private const string LookupFailed = "test: the wake's lookup failed";
    private const string SandboxRefusal = "test: the sandbox cannot run in round 2";

    private readonly TempDirs _dirs = new();

    public void Dispose() => _dirs.Dispose();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>
    /// <paramref name="launch"/> with Console.Error captured: its result and what it wrote there.
    /// </summary>
    private static async Task<(T Result, string Stderr)> WithStderrAsync<T>(Func<Task<T>> launch)
    {
        TextWriter oldError = Console.Error;
        await using StringWriter error = new();
        Console.SetError(error);
        try
        {
            T result = await launch();
            return (result, error.ToString());
        }
        finally
        {
            Console.SetError(oldError);
        }
    }

    /// <summary>
    /// A gate chain's scratch folder: the gate (round 1 finds 3 results: continue; round 2's would be clean) and the
    /// file it writes when it ran (<c>n</c>, the first round's gate ran once it exists).
    /// </summary>
    private async Task<(string Gate, string GateRan)> GateAsync()
    {
        string scratch = _dirs.Create("lw-wake-gate");
        string gate = await GateLoopTests.WriteSequenceScriptAsync(scratch, (1, 3), (0, 0));
        return (gate, Path.Combine(scratch, "n"));
    }

    private static void Chain(Options o, string gate) => RunAsyncGolden.WriteProfile(o.RunsRoot!, "test", GateLoopTests.GateProfile(gate));

    private static bool IsInfo(HttpRequestMessage r) => r.Method == HttpMethod.Get && r.RequestUri!.AbsolutePath is "/api/info";

    /// <summary>
    /// Round 1's run dir, the only one of the launch: its chain continued at its gate.
    /// </summary>
    private static string OnlyRound1(string state)
    {
        string round1 = Assert.Single(RunDirs(state));
        Assert.False(round1.EndsWith("-gate2", StringComparison.Ordinal), round1);
        Assert.Equal(GateChain.Continue, StatusFileAssert.Read(round1)["end"]?["gate"]?.GetValue<string>());
        return round1;
    }

    /// <summary>
    /// The wake of <paramref name="round1"/> was delivered by one post saying error and <paramref name="exit"/>: the
    /// pending line, then the delivered one, both of round 1's id; no password in the stderr, the log or the text.
    /// </summary>
    private static async Task AssertDeliveredFromRound1Async(FakeV2Server server, string state, string round1, int exit, string stderr)
    {
        JsonObject body = OnePostBody(server, round1, RunWake.ErrorStatus, exit);
        Assert.Equal(UndeliveredLog.Delivered, StatusFileAssert.Read(round1)["wake"]?.GetValue<string>());
        JsonObject[] lines = await WakeLinesAsync(state);
        Assert.Equal([UndeliveredLog.Undelivered, UndeliveredLog.Delivered], States(lines), StringComparer.Ordinal);
        Assert.Equal(WakeSender.Pending, Str(lines[0], "error"));
        Assert.All(lines, l => Assert.Equal(Wake.IdOf(Track, Path.GetFileName(round1)), Str(l, "id")));
        Assert.Equal((RunWake.ErrorStatus, exit), (Str(lines[0], "status"), lines[0]["exit"]!.GetValue<int>()));
        AssertNoPassword(stderr, LauncherLog(round1), body["text"]!.GetValue<string>());
    }

    private static void AssertNoPassword(params string[] texts) =>
        Assert.All(texts, t => Assert.DoesNotContain(RunHardeningOpencode2Tests.PasswordText, t, StringComparison.Ordinal));

    /// <summary>
    /// Review P3-09 M3 (fix 2): round 2's server check (its <c>GET /api/info</c>, the first after round 1's gate) is
    /// answered 503, so round 2 is refused with exit 8 before it claims a run dir and the shared options' server is
    /// cleared; the wake still goes, once, from round 1 through the server round 1 verified.
    /// </summary>
    [Fact]
    public async Task M3_a_chain_whose_round_2_server_check_fails_wakes_once_from_round_1_with_status_error_and_exit_8Async()
    {
        using FakeV2Server server = Server(orchestrator: true);
        (string gate, string gateRan) = await GateAsync();
        int checks = 0;
        server.Before = (r, _) => Task.FromResult(File.Exists(gateRan) && IsInfo(r) && Interlocked.Increment(ref checks) is 1
            ? FakeV2Server.Answer(HttpStatusCode.ServiceUnavailable, "{}")
            : AcceptSynthetic(r));

        ((Exception thrown, string state), string stderr) = await WithStderrAsync(async () => await LaunchThrowingAsync(_dirs, server, o => Chain(o, gate)));

        Assert.Equal(LaunchRefused.ServerDown, Program.ExitCodeOf(Assert.IsType<LaunchRefusedException>(thrown)));
        Assert.Equal(1, Volatile.Read(ref checks));
        string round1 = OnlyRound1(state);
        await AssertDeliveredFromRound1Async(server, state, round1, LaunchRefused.ServerDown, stderr);
        Assert.DoesNotContain("wake: not delivered", stderr, StringComparison.Ordinal);
    }

    /// <summary>
    /// Review P3-09 M3 (fix 2): as above, but the server is gone from round 1's gate on (every call fails), so round 2's
    /// check is refused with exit 8 and round 1's wake ends undelivered: the pending line, then the line with the reason,
    /// the launcher log's failed send and the stderr line.
    /// </summary>
    [Fact]
    public async Task M3_a_chain_whose_server_is_gone_after_round_1_leaves_round_1s_wake_undelivered_and_says_soAsync()
    {
        using FakeV2Server server = Server(orchestrator: true);
        (string gate, string gateRan) = await GateAsync();
        server.Before = (r, _) => Task.FromResult(File.Exists(gateRan)
            ? throw new HttpRequestException("test: the server is gone")
            : AcceptSynthetic(r));

        ((Exception thrown, string state), string stderr) = await WithStderrAsync(async () => await LaunchThrowingAsync(_dirs, server, o => Chain(o, gate)));

        Assert.Equal(LaunchRefused.ServerDown, Program.ExitCodeOf(Assert.IsType<LaunchRefusedException>(thrown)));
        string round1 = OnlyRound1(state);
        Assert.DoesNotContain(server.Requests, r => IsSynthetic(r));
        // The wake asked the server (its session list) after the gate: it was sent, and failed.
        Assert.Contains(server.Requests, r => r.Method + " " + r.PathAndQuery == Opencode2WorkerSessionTests.WakeList);
        Assert.Equal(UndeliveredLog.Undelivered, StatusFileAssert.Read(round1)["wake"]?.GetValue<string>());
        await AssertUndeliveredFromRound1Async(state, round1, LaunchRefused.ServerDown, stderr);
    }

    /// <summary>
    /// The wake of <paramref name="round1"/> ended undelivered, saying error and <paramref name="exit"/>: the pending
    /// line, then the line with the reason, all of round 1's id; the launcher log's failed send; the stderr line; no
    /// password in any of them.
    /// </summary>
    private static async Task AssertUndeliveredFromRound1Async(string state, string round1, int exit, string stderr)
    {
        string id = Wake.IdOf(Track, Path.GetFileName(round1));
        JsonObject[] lines = await WakeLinesAsync(state);
        string all = string.Join('\n', lines.Select(l => l.ToJsonString()));
        Assert.True(lines.Length >= 2, all);
        Assert.Equal((WakeSender.Pending, WakeSender.Pending), (Str(lines[0], "route"), Str(lines[0], "error")));
        Assert.NotEqual(WakeSender.Pending, Str(lines[^1], "error"), StringComparer.Ordinal);
        Assert.False(string.IsNullOrEmpty(Str(lines[^1], "error")), all);
        Assert.All(lines, l => Assert.Equal((id, UndeliveredLog.Undelivered), (Str(l, "id"), Str(l, "state"))));
        Assert.All(lines, l => Assert.Equal((RunWake.ErrorStatus, exit), (Str(l, "status"), l["exit"]!.GetValue<int>())));
        string log = LauncherLog(round1);
        Assert.Contains("send 1: failed", log, StringComparison.Ordinal);
        Assert.Contains("wake: not delivered to track " + Track + " (id " + id + ")", stderr, StringComparison.Ordinal);
        AssertNoPassword(stderr, log, all);
    }

    /// <summary>
    /// Review P3-09 M3 (fix 2): round 2's resolution is refused by a check after the server's (the sandbox probe,
    /// refusing once round 1's gate ran): exit 2 before round 2 claims a run dir; one wake from round 1, status error.
    /// </summary>
    [Fact]
    public async Task M3_a_chain_whose_round_2_sandbox_check_refuses_wakes_once_from_round_1_with_status_error_and_exit_2Async()
    {
        using FakeV2Server server = Server(orchestrator: true);
        (string gate, string gateRan) = await GateAsync();

        ((Exception thrown, string state), string stderr) = await WithStderrAsync(async () => await LaunchThrowingAsync(_dirs, server, o =>
        {
            Chain(o, gate);
            o.SandboxProbe = () => File.Exists(gateRan) ? SandboxRefusal : null;
        }));

        LaunchException refused = Assert.IsType<LaunchException>(thrown);
        Assert.Contains(SandboxRefusal, refused.Message, StringComparison.Ordinal);
        Assert.Equal(Program.LaunchFailedExitCode, Program.ExitCodeOf(refused));
        string round1 = OnlyRound1(state);
        await AssertDeliveredFromRound1Async(server, state, round1, Program.LaunchFailedExitCode, stderr);
    }

    /// <summary>
    /// A finished run to continue, outside the repository: task.md, report.md and a clean summary.json; and the same
    /// summary recording git tamper, which the gate wrapper copies over the clean one once round 1's gate runs.
    /// </summary>
    private async Task<(string RunDir, string Tampered)> PreviousRunAsync()
    {
        string runDir = Path.Combine(_dirs.Create("lw-wake-prev"), "20261202-000000-job");
        _ = Directory.CreateDirectory(runDir);
        await File.WriteAllTextAsync(Path.Combine(runDir, "task.md"), "do the job", Token);
        await File.WriteAllTextAsync(Path.Combine(runDir, "report.md"), "the previous report", Token);
        JsonObject summary = new() { ["name"] = "job", ["status"] = "wrapped-up", ["profile"] = "test" };
        await File.WriteAllTextAsync(Path.Combine(runDir, "summary.json"), summary.ToJsonString(), Token);
        summary["git_tamper"] = new JsonArray(".git/config");
        string tampered = Path.Combine(_dirs.Create("lw-wake-tamper"), "summary.json");
        await File.WriteAllTextAsync(tampered, summary.ToJsonString(), Token);
        return (runDir, tampered);
    }

    /// <summary>
    /// Review P3-09 M3 (fix 2): the launch continues a run whose summary records git tamper only from round 1's gate on
    /// (the gate writes it), so round 2 returns 1 at the continue refusal before it claims a run dir: round 1 wakes, once,
    /// with status error and exit 1.
    /// </summary>
    [Fact]
    public async Task M3_a_chain_whose_round_2_continuation_is_refused_wakes_once_from_round_1_with_status_error_and_exit_1Async()
    {
        using FakeV2Server server = Server(orchestrator: true);
        (string gate, string gateRan) = await GateAsync();
        (string previous, string tampered) = await PreviousRunAsync();
        string wrapper = Path.Combine(Path.GetDirectoryName(gate)!, "gate-tamper.sh");
        await File.WriteAllTextAsync(wrapper, "#!/bin/sh\n[ -f '" + gateRan + "' ] || cat '" + tampered + "' > '" + Path.Combine(previous, "summary.json") + "'\nexec sh '" + gate + "'\n", Token);

        (Opencode2WorkerSessionTests.Launched run, string stderr) = await WithStderrAsync(async () => await LaunchAsync(_dirs, server, o =>
        {
            // The task file stays: it anchors the workspace in the repository; the continued run is outside it.
            Chain(o, wrapper);
            o.ContinueFrom = previous;
        }));

        Assert.True(run.Code is 1, Why(run));
        Assert.True(File.Exists(gateRan), "round 1's gate did not run");
        string round1 = OnlyRound1(run.State);
        Assert.Equal(round1, run.RunDir);
        // Round 1 continued the clean summary; the tamper the gate wrote is what refused round 2.
        Assert.Equal(Path.GetFullPath(previous), RunAsyncGolden.Summary(round1)["continued_from"]?.GetValue<string>());
        Assert.NotNull(RunAsyncGolden.Summary(previous)["git_tamper"]);
        await AssertDeliveredFromRound1Async(server, run.State, round1, 1, stderr);
    }

    /// <summary>
    /// Review P3-09 M3 (fix 2): a wake step that throws outright (its msg-relay lookup) leaves the wake undelivered with
    /// the launcher log's line and a stderr line that names the track and the reason.
    /// </summary>
    [Fact]
    public async Task M3_a_wake_step_that_throws_prints_its_stderr_line_and_leaves_the_wake_undeliveredAsync()
    {
        using FakeV2Server server = Server(orchestrator: true);

        (Opencode2WorkerSessionTests.Launched run, string stderr) = await WithStderrAsync(async () =>
            await LaunchAsync(_dirs, server, o => o.WakeRelayLookup = _ => throw new InvalidOperationException(LookupFailed)));

        AssertSuccessWith(run, UndeliveredLog.Undelivered);
        Assert.DoesNotContain(server.Requests, r => IsSynthetic(r));
        string log = LauncherLog(run.RunDir);
        Assert.Contains("wake failed: " + LookupFailed, log, StringComparison.Ordinal);
        Assert.Contains("wake: not delivered to track " + Track + ": " + LookupFailed + "; see " + Path.Combine(run.RunDir, "stderr.txt.launcher"), stderr, StringComparison.Ordinal);
        AssertNoPassword(stderr, log);
    }

    /// <summary>
    /// Issue #261 (replaces the M3 test of the removed <c>Options.WakeServer</c>): a round's server is captured on its
    /// own <see cref="Outcome"/> (<see cref="Outcome.CaptureRoundServer"/>) and kept there whatever a later round's
    /// resolution does to the shared options' server: a later round of another runtime (cleared) captures null, a later v2
    /// round refused before the server is asked leaves the earlier capture alone.
    /// </summary>
    [Fact]
    public async Task Issue_261_each_round_captures_its_own_server_and_a_later_resolution_never_changes_an_earlier_rounds_captureAsync()
    {
        using FakeV2Server server = Server(orchestrator: true);
        Options? options = null;
        Opencode2WorkerSessionTests.Launched run = await LaunchAsync(_dirs, server, launched => options = launched);
        AssertSuccessWith(run, UndeliveredLog.Delivered);
        Options o = options!;
        V2Connection verified = Assert.IsType<V2Connection>(o.Opencode2Server);
        Outcome round1 = new();
        round1.CaptureRoundServer(o);
        Assert.Same(verified, round1.RoundServer);

        // A later round of another runtime: the current server is cleared; that round captures none, round 1 keeps its own.
        await o.ResolveOpencodeAsync("claude", [], run.Repo);
        Outcome round2 = new();
        round2.CaptureRoundServer(o);
        Assert.Null(o.Opencode2Server);
        Assert.Null(round2.RoundServer);
        Assert.Same(verified, round1.RoundServer);

        // A later v2 round refused before the server is asked (G11): round 1's capture is untouched.
        LaunchException refused = await Assert.ThrowsAsync<LaunchException>(async () => await o.ResolveOpencodeAsync("opencode", [], run.Repo, v2Refusal: "test: refused"));
        Assert.Equal("test: refused", refused.Message);
        Assert.Same(verified, round1.RoundServer);
        Assert.Null(new Outcome().RoundServer);
    }

    /// <summary>
    /// Issue #261, a mid-chain config change: the shared options' server is round N's (server B), but the wake of the
    /// chain round N-1 ends (its fallback, round N failed before its run dir) goes through round N-1's own server (A);
    /// a later round that is not a v2 run (no captured server) gets no launcher wake although the options still name a
    /// server. Before #261 both went through <c>Options.WakeServer</c>, the current server (B), or the last verified one.
    /// </summary>
    [Fact]
    public async Task Issue_261_a_rounds_wake_goes_through_its_own_server_and_a_later_non_v2_round_gets_no_launcher_wakeAsync()
    {
        using FakeV2Server serverA = Server(orchestrator: true);
        using FakeV2Server serverB = Server(orchestrator: true);
        Options o = V2Options(_dirs, serverA);
        Outcome roundA = new();
        roundA.CaptureRoundServer(o);
        // Round N resolved another server (a config change mid-chain).
        o.Opencode2Server = V2Connection.ForTest(new Uri(FakeV2Server.Url), "pw-other", "lean-worker-opencode2.service", "2.4.2", serverB);
        string runDirA = Path.Combine(_dirs.Create("lw-wake-runs"), "20261203-090000-roundA");
        _ = Directory.CreateDirectory(runDirA);

        string? stateA = await V2Client.WakeRoundEndAsync(o, live: null, runDirA, (RunWake.ErrorStatus, 8), roundA, Path.Combine(runDirA, "stderr.txt"), runDirA);

        Assert.Equal(UndeliveredLog.Delivered, stateA);
        _ = OnePostBody(serverA, runDirA, RunWake.ErrorStatus, 8);
        Assert.Empty(serverB.Requests);

        // A later round that is not a v2 run: its outcome captured no server, so no wake, though o still names B.
        Outcome notV2 = new();
        string runDirC = Path.Combine(_dirs.Create("lw-wake-runs"), "20261203-090100-claude");
        _ = Directory.CreateDirectory(runDirC);
        int beforeA = serverA.Requests.Count;

        string? stateC = await V2Client.WakeRoundEndAsync(o, live: null, runDirC, ("success", 0), notV2, Path.Combine(runDirC, "stderr.txt"), runDirC);

        Assert.Null(stateC);
        Assert.Empty(serverB.Requests);
        Assert.Equal(beforeA, serverA.Requests.Count);
        Assert.False(File.Exists(Path.Combine(runDirC, "stderr.txt.launcher")), "a non-v2 round's wake was noted");
    }
}
