using System.Net;
using System.Reflection;
using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Xunit;
using static LeanWorker.Tests.WakeLaunchRig;

namespace LeanWorker.Tests;

/// <summary>
/// P3-09 at the launch (spec K1, K3, K4, plan G13): a full in-process v2 launch through <see cref="Launcher.RunAsync"/>
/// (<see cref="WakeLaunchRig"/>). With an orchestrator session on the owner track the run's status.json ends
/// <c>wake: delivered</c> and that session got exactly one synthetic post with the wake's id and text; with none and no
/// relay name, <c>wake: undelivered</c> and its lines in <c>&lt;state&gt;/wakes/undelivered.jsonl</c> (the pending line
/// first, review P3-09 m1); a wake that fails never changes the run's status or exit code; a 409 is a delivery (M1); a
/// stop right after the end is recorded ends the wake undelivered, not pending (m1). G13: a Claude run and a v1 opencode
/// run (owner track and server handler set) have no <c>wake</c> key and make no call; a gate round that continues the
/// chain sends none.
/// </summary>
[Collection("launcher-process-state")]
[UnsupportedOSPlatform("windows")]
public sealed class WakeLaunchTests : IDisposable
{
    private readonly TempDirs _dirs = new();

    public void Dispose() => _dirs.Dispose();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>
    /// The one synthetic post of the run: to <see cref="WakeLaunchRig.Orchestrator"/>, read once more right before it
    /// (K3) and once after it (#255), with the body <c>{id, text, delivery: "steer"}</c>, the wake's id and its first
    /// line; the wake's calls were the last ones.
    /// </summary>
    private static void AssertOnePost(FakeV2Server server, string runDir)
    {
        JsonObject body = OnePostBody(server, runDir, "success", 0);
        Assert.Equal("steer", body["delivery"]!.GetValue<string>());
        string[] calls = [.. server.Requests.Select(r => r.Method + " " + r.PathAndQuery)];
        // #255: the session is read once more after the 200.
        Assert.Equal([Opencode2WorkerSessionTests.WakeList, "GET /api/session/" + Orchestrator, "POST /api/session/" + Orchestrator + "/synthetic", "GET /api/session/" + Orchestrator],
            calls[^4..], StringComparer.Ordinal);
    }

    /// <summary>
    /// undelivered.jsonl under <paramref name="state"/>: the pending line (review P3-09 m1), then one line of the run's
    /// wake, undelivered, route none; both with the run's status and exit code.
    /// </summary>
    private static async Task AssertPendingThenUndeliveredAsync(string state, string runDir)
    {
        JsonObject[] lines = await WakeLinesAsync(state);
        Assert.Equal(2, lines.Length);
        Assert.Equal((WakeSender.Pending, WakeSender.Pending), (Str(lines[0], "route"), Str(lines[0], "error")));
        Assert.Equal(WakeSender.NoRoute, Str(lines[1], "route"));
        foreach (JsonObject line in lines)
        {
            Assert.Equal(Wake.IdOf(Track, Path.GetFileName(runDir)), Str(line, "id"));
            Assert.Equal(UndeliveredLog.Undelivered, Str(line, "state"));
            Assert.Equal("success", Str(line, "status"));
            Assert.Equal(0, line["exit"]!.GetValue<int>());
        }
    }

    [Fact]
    public async Task K1_an_orchestrator_on_the_track_gets_exactly_one_synthetic_post_and_status_json_says_deliveredAsync()
    {
        using FakeV2Server server = Server(orchestrator: true);

        Opencode2WorkerSessionTests.Launched run = await LaunchAsync(_dirs, server);

        AssertSuccessWith(run, UndeliveredLog.Delivered);
        AssertOnePost(server, run.RunDir);
        // The write-ahead pending line (m1), then the delivered line for the same id.
        JsonObject[] lines = await WakeLinesAsync(run.State);
        Assert.Equal([UndeliveredLog.Undelivered, UndeliveredLog.Delivered], States(lines), StringComparer.Ordinal);
        Assert.Equal(WakeSender.Pending, Str(lines[0], "error"));
        Assert.Equal((WakeSender.Opencode, Orchestrator), (Str(lines[1], "route"), Str(lines[1], "target")));
        Assert.All(lines, l => Assert.Equal(Wake.IdOf(Track, Path.GetFileName(run.RunDir)), Str(l, "id")));
    }

    [Fact]
    public async Task K4_no_orchestrator_and_no_relay_name_leave_the_wake_undelivered_logged_and_the_success_run_exits_0Async()
    {
        using FakeV2Server server = Server(orchestrator: false);
        WakeSeams.NoRelay relay = new();

        Opencode2WorkerSessionTests.Launched run = await LaunchAsync(_dirs, server, o =>
        {
            o.WakeRetries = 1;
            o.WakeRelayRunner = relay;
        });

        AssertSuccessWith(run, UndeliveredLog.Undelivered);
        Assert.DoesNotContain(server.Requests, r => IsSynthetic(r));
        Assert.Equal(0, relay.Calls);
        Assert.Equal(2, server.Requests.Count(r => r.Method + " " + r.PathAndQuery == Opencode2WorkerSessionTests.WakeList));
        await AssertPendingThenUndeliveredAsync(run.State, run.RunDir);
        Assert.Contains("send 2: failed (none)", await File.ReadAllTextAsync(Path.Combine(run.RunDir, "stderr.txt.launcher"), Token), StringComparison.Ordinal);
    }

    [Fact]
    public async Task K4_a_server_that_fails_the_wakes_lookup_changes_neither_the_status_nor_the_exit_codeAsync()
    {
        using FakeV2Server server = new() { Pid = Environment.ProcessId, Instructions = new(StringComparer.Ordinal) };
        server.Sessions.Add(OrchestratorSession());
        server.Before = (request, _) => Task.FromResult(request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath is "/api/session"
            ? FakeV2Server.Answer(HttpStatusCode.InternalServerError, "{}")
            : null);

        Opencode2WorkerSessionTests.Launched run = await LaunchAsync(_dirs, server);

        string why = Why(run);
        Assert.True(run.Code is 0, why);
        Assert.Equal("success", RunAsyncGolden.Summary(run.RunDir)["status"]!.GetValue<string>());
        Assert.Equal(UndeliveredLog.Undelivered, StatusFileAssert.Read(run.RunDir)["wake"]?.GetValue<string>());
        Assert.DoesNotContain(server.Requests, r => IsSynthetic(r));
    }

    [Fact]
    public async Task M1_a_409_to_the_wakes_post_is_delivered_with_one_post_no_re_resolve_and_status_json_says_deliveredAsync()
    {
        using FakeV2Server server = Server(orchestrator: true);
        server.Before = (r, _) => Task.FromResult(IsSynthetic(r)
            ? FakeV2Server.Answer(HttpStatusCode.Conflict, "{\"_tag\":\"ConflictError\",\"message\":\"Synthetic input ID conflicts with an existing durable record\"}")
            : null);

        Opencode2WorkerSessionTests.Launched run = await LaunchAsync(_dirs, server, o => o.WakeRetries = 3);

        AssertSuccessWith(run, UndeliveredLog.Delivered);
        _ = Assert.Single(server.Requests, r => IsSynthetic(r));
        Assert.Equal(1, server.Requests.Count(r => r.Method + " " + r.PathAndQuery == Opencode2WorkerSessionTests.WakeList));
        JsonObject[] lines = await WakeLinesAsync(run.State);
        Assert.Equal([UndeliveredLog.Undelivered, UndeliveredLog.Delivered], States(lines), StringComparer.Ordinal);
        Assert.Equal((WakeSender.Opencode, WakeSender.AcceptedEarlier, 1), (Str(lines[1], "route"), Str(lines[1], "target"), lines[1]["attempt"]!.GetValue<int>()));
        Assert.Contains("send 1: delivered (opencode " + WakeSender.AcceptedEarlier + ")", LauncherLog(run.RunDir), StringComparison.Ordinal);
    }

    /// <summary>
    /// The first stop signal's handler of <paramref name="stop"/>, called as the signal would call it (raising a real
    /// signal in the test host could end it); returns once the wake's token is cancelled.
    /// </summary>
    private static async Task SignalAsync(RunWake.WakeStop stop)
    {
        object? held = typeof(RunWake.WakeStop).GetMethod("Signalled", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(stop, parameters: null);
        Assert.True(held is true, "the first stop signal's handler did not hold the default action back");
        for (int i = 0; i < 500 && !stop.Token.IsCancellationRequested; i++)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(20), TimeProvider.System, Token);
        }

        Assert.True(stop.Token.IsCancellationRequested, "the stop did not cancel the wake");
    }

    [Fact]
    public async Task Review_m1_a_stop_right_after_the_end_is_recorded_leaves_the_wake_undelivered_not_pendingAsync()
    {
        using FakeV2Server server = Server(orchestrator: true);
        Options o = V2Options(_dirs, server);
        using StatusRig rig = new(new OpencodeRuntime());

        // The round arms the wake's stop, then records its end (RecordEnd); the first stop signal's handler runs then
        // (called here as the signal would: raising a real signal in the test host could end it).
        V2Client.ArmWake(o, o.Opencode2Server, rig.RunDir);
        RunWake.WakeStop stop = Assert.IsType<RunWake.WakeStop>(o.WakeStop);
        rig.Status.Finish("success", 0);
        await SignalAsync(stop);
        string? state = await V2Client.WakeChainEndAsync(o, o.Opencode2Server, rig.Status, rig.RunDir, ("success", 0), new Outcome(), Path.Combine(rig.RunDir, "stderr.txt"), rig.RunDir);

        Assert.Equal(UndeliveredLog.Undelivered, state);
        Assert.Equal(UndeliveredLog.Undelivered, rig.Disk()["wake"]?.GetValue<string>());
        Assert.Equal("success", rig.Disk()["end"]?["status"]?.GetValue<string>());
        Assert.DoesNotContain(server.Requests, r => IsSynthetic(r));
        Assert.Null(o.WakeStop);
        string[] lines = [.. (await File.ReadAllLinesAsync(o.WakeLogPath!, Token)).Where(l => l.Length > 0)];
        Assert.Equal(2, lines.Length);
        Assert.Contains("stopped before the wake was delivered", lines[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task G13_a_claude_run_has_no_wake_keyAsync()
    {
        string root = _dirs.NewRoot();

        (int code, string stdout) = await RunAsyncGolden.RunAsync(root, RunAsyncGolden.SuccessStream, o => o.OwnerTrack = Track);

        Assert.Equal(0, code);
        Assert.False(StatusFileAssert.Read(RunAsyncGolden.RunDirFrom(stdout)).ContainsKey("wake"), "a Claude run has a wake key");
    }

    [Fact]
    public async Task G13_a_v1_opencode_run_has_no_wake_key_and_never_calls_the_serverAsync()
    {
        string root = _dirs.NewRoot();
        (string config, string state, _) = RunHardeningOpencode2Tests.Opencode2Files(_dirs, RunHardeningOpencode2Tests.RuntimeJson());
        using FakeV2Server server = Server(orchestrator: true);

        (int code, string stdout) = await RunHardeningOpencode2Tests.LaunchAsync(root, RunHardeningOpencode2Tests.OpencodeSuccess, (config, state), o =>
        {
            o.Opencode = "v1";
            o.OwnerTrack = Track;
            o.ServerHandler = server;
        });

        Assert.Equal(0, code);
        Assert.False(StatusFileAssert.Read(RunAsyncGolden.RunDirFrom(stdout)).ContainsKey("wake"), "a v1 run has a wake key");
        Assert.Empty(server.Requests);
        Assert.False(File.Exists(UndeliveredLog.PathIn(state)), "a v1 run wrote a wake line");
    }

    [Fact]
    public async Task G13_a_gate_round_that_continues_the_chain_sends_no_wake_and_its_last_round_doesAsync()
    {
        using FakeV2Server server = Server(orchestrator: true);
        Options o = V2Options(_dirs, server);
        string runDir = Path.Combine(_dirs.Create("lw-wake-runs"), "20261202-101936-gated");
        string stderr = Path.Combine(runDir, "stderr.txt");
        _ = Directory.CreateDirectory(runDir);

        string? continuing = await V2Client.WakeOwnerAsync(o, o.Opencode2Server, live: null, runDir, ("success", 0), new Outcome(), (stderr, ChainGoesOn: true));

        Assert.Null(continuing);
        Assert.Empty(server.Requests);

        string? last = await V2Client.WakeOwnerAsync(o, o.Opencode2Server, live: null, runDir, ("success", 0), new Outcome(), (stderr, ChainGoesOn: false));

        Assert.Equal(UndeliveredLog.Delivered, last);
        _ = Assert.Single(server.Requests, r => IsSynthetic(r));
        Assert.Contains("send 1: delivered (opencode " + Orchestrator + ")", await File.ReadAllTextAsync(stderr + ".launcher", Token), StringComparison.Ordinal);
    }

    [Fact]
    public async Task G13_a_run_without_an_opencode_2_server_or_an_owner_track_sends_no_wakeAsync()
    {
        using FakeV2Server server = Server(orchestrator: true);
        string runDir = Path.Combine(_dirs.Create("lw-wake-runs"), "20261202-101936-plain");
        _ = Directory.CreateDirectory(runDir);
        Options noServer = V2Options(_dirs, server);
        noServer.Opencode2Server = null;
        Options noTrack = V2Options(_dirs, server);
        noTrack.OwnerTrack = null;

        string? withoutServer = await V2Client.WakeOwnerAsync(noServer, noServer.Opencode2Server, live: null, runDir, ("success", 0), new Outcome(), (Path.Combine(runDir, "stderr.txt"), false));
        string? withoutTrack = await V2Client.WakeOwnerAsync(noTrack, noTrack.Opencode2Server, live: null, runDir, ("success", 0), new Outcome(), (Path.Combine(runDir, "stderr.txt"), false));
        // #261: the server passed is the round's own; the options' current one (set here) wakes nothing without it.
        Options optionsOnly = V2Options(_dirs, server);
        string? roundWithoutServer = await V2Client.WakeOwnerAsync(optionsOnly, server: null, live: null, runDir, ("success", 0), new Outcome(), (Path.Combine(runDir, "stderr.txt"), false));

        Assert.Null(withoutServer);
        Assert.Null(withoutTrack);
        Assert.NotNull(optionsOnly.Opencode2Server);
        Assert.Null(roundWithoutServer);
        Assert.Empty(server.Requests);
    }
}
