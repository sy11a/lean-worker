using System.Net;
using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// P3-09 at the launch (spec K1, K3, K4, plan G13): a full in-process v2 launch against <see cref="FakeV2Server"/>
/// (the launch of <see cref="Opencode2WorkerSessionTests"/>). With an orchestrator session on the owner track the run's
/// status.json ends <c>wake: delivered</c> and that session got exactly one synthetic post with the wake's id and
/// text; with none and no relay name, <c>wake: undelivered</c> and its line in <c>&lt;state&gt;/wakes/undelivered.jsonl</c>;
/// a wake that fails never changes the run's status or exit code. G13: a Claude run and a v1 opencode run (owner track
/// and server handler set) have no <c>wake</c> key and make no call; a gate round that continues the chain sends none.
/// </summary>
[Collection("launcher-process-state")]
[UnsupportedOSPlatform("windows")]
public sealed class WakeLaunchTests : IDisposable
{
    private const string Track = Opencode2WorkerSessionTests.LaunchTrack;
    private const string Orchestrator = "ses_orchestrator1";

    private readonly TempDirs _dirs = new();

    public void Dispose() => _dirs.Dispose();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>
    /// The orchestrator session of <see cref="Track"/> (generation 1, not archived), as 2.4.2 lists it.
    /// </summary>
    private static JsonObject OrchestratorSession() =>
        FakeV2Server.Session(Orchestrator, "/work/repo", SessionMeta.ForOrchestrator(Track, "20261201-000000-orch", 1, "/work/repo/.lean-worker/handoff.md").ToJson());

    private static bool IsSynthetic(FakeV2Server.Seen r) => r.Method is "POST" && r.PathAndQuery.EndsWith("/synthetic", StringComparison.Ordinal);

    /// <summary>
    /// The synthetic posts answered 200 as 2.4.2 does (the item); everything else by the fake server.
    /// </summary>
    private static HttpResponseMessage? AcceptSynthetic(HttpRequestMessage request)
    {
        bool synthetic = request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith("/synthetic", StringComparison.Ordinal);
        return synthetic ? FakeV2Server.Answer(HttpStatusCode.OK, "{\"data\":{\"type\":\"synthetic\"}}") : null;
    }

    /// <summary>
    /// A fake server that passes the launch checks and accepts synthetic posts, with <see cref="OrchestratorSession"/>
    /// listed when <paramref name="orchestrator"/>.
    /// </summary>
    private static FakeV2Server Server(bool orchestrator)
    {
        FakeV2Server server = new() { Pid = Environment.ProcessId, Instructions = new(StringComparer.Ordinal), Before = (r, _) => Task.FromResult(AcceptSynthetic(r)) };
        if (orchestrator)
        {
            server.Sessions.Add(OrchestratorSession());
        }

        return server;
    }

    private async Task<Opencode2WorkerSessionTests.Launched> LaunchAsync(FakeV2Server server, Action<Options>? configure = null)
    {
        string marks = _dirs.Create("lw-wake-mark");
        Opencode2WorkerSessionTests.Launched run = await Opencode2WorkerSessionTests.LaunchAsync(_dirs, server, Path.Combine(marks, "client-ran"),
            Path.Combine(marks, "v1-stub-ran"), new Opencode2WorkerSessionTests.AtSubscribe(), configure);
        return run;
    }

    private static string Why(Opencode2WorkerSessionTests.Launched run)
    {
        string log = Path.Combine(run.RunDir, "stderr.txt.launcher");
        return "code " + run.Code.ToString(System.Globalization.CultureInfo.InvariantCulture) + ", summary " + RunAsyncGolden.Summary(run.RunDir).ToJsonString()
               + "\n" + (File.Exists(log) ? File.ReadAllText(log) : "(no launcher log)");
    }

    /// <summary>
    /// The run ended <c>success</c> with exit 0 and its status.json says <c>wake: <paramref name="wake"/></c>.
    /// </summary>
    private static void AssertSuccessWith(Opencode2WorkerSessionTests.Launched run, string wake)
    {
        string why = Why(run);
        Assert.True(run.Code is 0, why);
        Assert.Equal("success", RunAsyncGolden.Summary(run.RunDir)["status"]!.GetValue<string>());
        JsonObject status = StatusFileAssert.Read(run.RunDir);
        Assert.Equal(wake, status["wake"]?.GetValue<string>());
        // The run's end, written before the wake, is what the wake left it.
        Assert.Equal("success", status["end"]?["status"]?.GetValue<string>());
        Assert.Equal(0, status["end"]?["exit_code"]?.GetValue<int>());
    }

    /// <summary>
    /// The one synthetic post of the run: to <see cref="Orchestrator"/>, read once more right before it (K3), with the
    /// body <c>{id, text, delivery: "steer"}</c>, the wake's id and its first line; the wake's calls were the last ones.
    /// </summary>
    private static void AssertOnePost(FakeV2Server server, string runDir)
    {
        FakeV2Server.Seen post = Assert.Single(server.Requests, r => IsSynthetic(r));
        Assert.Equal("/api/session/" + Orchestrator + "/synthetic", post.PathAndQuery);
        JsonObject body = JsonNode.Parse(post.Body!)!.AsObject();
        string runName = Path.GetFileName(runDir);
        Assert.Equal(["id", "text", "delivery"], body.Select(kv => kv.Key), StringComparer.Ordinal);
        Assert.Equal(Wake.IdOf(Track, runName), body["id"]!.GetValue<string>());
        Assert.Equal("steer", body["delivery"]!.GetValue<string>());
        Assert.StartsWith("lean-worker run " + runName + " (track " + Track + ") ended: success, exit 0\nreport: ", body["text"]!.GetValue<string>(), StringComparison.Ordinal);
        string[] calls = [.. server.Requests.Select(r => r.Method + " " + r.PathAndQuery)];
        Assert.Equal([Opencode2WorkerSessionTests.WakeList, "GET /api/session/" + Orchestrator, "POST /api/session/" + Orchestrator + "/synthetic"], calls[^3..], StringComparer.Ordinal);
    }

    /// <summary>
    /// The one line of undelivered.jsonl under <paramref name="state"/>: the run's wake, undelivered, route none, the
    /// run's status and exit code.
    /// </summary>
    private static async Task AssertOneUndeliveredLineAsync(string state, string runDir)
    {
        string[] lines = [.. (await File.ReadAllLinesAsync(UndeliveredLog.PathIn(state), Token)).Where(l => l.Length > 0)];
        JsonObject line = JsonNode.Parse(Assert.Single(lines))!.AsObject();
        Assert.Equal(Wake.IdOf(Track, Path.GetFileName(runDir)), line["id"]!.GetValue<string>());
        Assert.Equal(UndeliveredLog.Undelivered, line["state"]!.GetValue<string>());
        Assert.Equal(WakeSender.NoRoute, line["route"]!.GetValue<string>());
        Assert.Equal("success", line["status"]!.GetValue<string>());
        Assert.Equal(0, line["exit"]!.GetValue<int>());
    }

    [Fact]
    public async Task K1_an_orchestrator_on_the_track_gets_exactly_one_synthetic_post_and_status_json_says_deliveredAsync()
    {
        using FakeV2Server server = Server(orchestrator: true);

        Opencode2WorkerSessionTests.Launched run = await LaunchAsync(server);

        AssertSuccessWith(run, UndeliveredLog.Delivered);
        AssertOnePost(server, run.RunDir);
        Assert.False(File.Exists(UndeliveredLog.PathIn(run.State)), "a delivered wake was logged as undelivered");
    }

    [Fact]
    public async Task K4_no_orchestrator_and_no_relay_name_leave_the_wake_undelivered_logged_and_the_success_run_exits_0Async()
    {
        using FakeV2Server server = Server(orchestrator: false);
        WakeSeams.NoRelay relay = new();

        Opencode2WorkerSessionTests.Launched run = await LaunchAsync(server, o =>
        {
            o.WakeRetries = 1;
            o.WakeRelayRunner = relay;
        });

        AssertSuccessWith(run, UndeliveredLog.Undelivered);
        Assert.DoesNotContain(server.Requests, r => IsSynthetic(r));
        Assert.Equal(0, relay.Calls);
        Assert.Equal(2, server.Requests.Count(r => r.Method + " " + r.PathAndQuery == Opencode2WorkerSessionTests.WakeList));
        await AssertOneUndeliveredLineAsync(run.State, run.RunDir);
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

        Opencode2WorkerSessionTests.Launched run = await LaunchAsync(server);

        string why = Why(run);
        Assert.True(run.Code is 0, why);
        Assert.Equal("success", RunAsyncGolden.Summary(run.RunDir)["status"]!.GetValue<string>());
        Assert.Equal(UndeliveredLog.Undelivered, StatusFileAssert.Read(run.RunDir)["wake"]?.GetValue<string>());
        Assert.DoesNotContain(server.Requests, r => IsSynthetic(r));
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

    /// <summary>
    /// The options of a v2 run whose server is <paramref name="server"/> (as the checks leave it) and owner track
    /// <see cref="Track"/>, its wake log in a temp folder.
    /// </summary>
    private Options V2Options(FakeV2Server server)
    {
        Options o = new()
        {
            OwnerTrack = Track,
            Opencode2Server = V2Connection.ForTest(new Uri(FakeV2Server.Url), "pw-test", "lean-worker-opencode2.service", "2.4.2", server),
            WakeLogPath = UndeliveredLog.PathIn(_dirs.Create("lw-wake-state")),
        };
        WakeSeams.NoWait(o);
        return o;
    }

    [Fact]
    public async Task G13_a_gate_round_that_continues_the_chain_sends_no_wake_and_its_last_round_doesAsync()
    {
        using FakeV2Server server = Server(orchestrator: true);
        Options o = V2Options(server);
        string runDir = Path.Combine(_dirs.Create("lw-wake-runs"), "20261202-101936-gated");
        string stderr = Path.Combine(runDir, "stderr.txt");
        _ = Directory.CreateDirectory(runDir);

        string? continuing = await V2Client.WakeOwnerAsync(o, live: null, runDir, ("success", 0), new Outcome(), (stderr, ChainGoesOn: true));

        Assert.Null(continuing);
        Assert.Empty(server.Requests);

        string? last = await V2Client.WakeOwnerAsync(o, live: null, runDir, ("success", 0), new Outcome(), (stderr, ChainGoesOn: false));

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
        Options noServer = V2Options(server);
        noServer.Opencode2Server = null;
        Options noTrack = V2Options(server);
        noTrack.OwnerTrack = null;

        string? withoutServer = await V2Client.WakeOwnerAsync(noServer, live: null, runDir, ("success", 0), new Outcome(), (Path.Combine(runDir, "stderr.txt"), false));
        string? withoutTrack = await V2Client.WakeOwnerAsync(noTrack, live: null, runDir, ("success", 0), new Outcome(), (Path.Combine(runDir, "stderr.txt"), false));

        Assert.Null(withoutServer);
        Assert.Null(withoutTrack);
        Assert.Empty(server.Requests);
    }
}
