using System.Globalization;
using System.Net;
using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The shared pieces of the wake's launch tests (P3-09, <see cref="WakeLaunchTests"/>, <see cref="WakeChainEndTests"/>):
/// a full in-process v2 launch through <see cref="Launcher.RunAsync"/> against <see cref="FakeV2Server"/> (the launch of
/// <see cref="Opencode2WorkerSessionTests"/>, its seams through <see cref="WakeSeams"/>), with an orchestrator session of
/// the owner track listed or not and the synthetic posts answered 200; and what a test reads back (the run dirs of the
/// launch's state directory, status.json, undelivered.jsonl, the one synthetic post, the launcher's log).
/// </summary>
[UnsupportedOSPlatform("windows")]
internal static class WakeLaunchRig
{
    public const string Track = Opencode2WorkerSessionTests.LaunchTrack;
    public const string Orchestrator = "ses_orchestrator1";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>
    /// The orchestrator session of <see cref="Track"/> (generation 1, not archived), as 2.4.2 lists it.
    /// </summary>
    public static JsonObject OrchestratorSession() =>
        FakeV2Server.Session(Orchestrator, "/work/repo", SessionMeta.ForOrchestrator(Track, "20261201-000000-orch", 1, "/work/repo/.lean-worker/handoff.md").ToJson());

    public static bool IsSynthetic(FakeV2Server.Seen r) => r.Method is "POST" && r.PathAndQuery.EndsWith("/synthetic", StringComparison.Ordinal);

    public static bool IsSynthetic(HttpRequestMessage request) =>
        request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith("/synthetic", StringComparison.Ordinal);

    /// <summary>
    /// The synthetic posts answered 200 as 2.4.2 does (the item); everything else by the fake server.
    /// </summary>
    public static HttpResponseMessage? AcceptSynthetic(HttpRequestMessage request) =>
        IsSynthetic(request) ? FakeV2Server.Answer(HttpStatusCode.OK, "{\"data\":{\"type\":\"synthetic\"}}") : null;

    /// <summary>
    /// A fake server that passes the launch checks and accepts synthetic posts, with <see cref="OrchestratorSession"/>
    /// listed when <paramref name="orchestrator"/>.
    /// </summary>
    public static FakeV2Server Server(bool orchestrator)
    {
        FakeV2Server server = new() { Pid = Environment.ProcessId, Instructions = new(StringComparer.Ordinal), Before = (r, _) => Task.FromResult(AcceptSynthetic(r)) };
        if (orchestrator)
        {
            server.Sessions.Add(OrchestratorSession());
        }

        return server;
    }

    /// <summary>
    /// One v2 launch of <see cref="Track"/> in folders of <paramref name="dirs"/>, then <paramref name="configure"/> on
    /// the options (after the fixture's seams).
    /// </summary>
    public static async Task<Opencode2WorkerSessionTests.Launched> LaunchAsync(TempDirs dirs, FakeV2Server server, Action<Options>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(dirs);
        string marks = dirs.Create("lw-wake-mark");
        Opencode2WorkerSessionTests.Launched run = await Opencode2WorkerSessionTests.LaunchAsync(dirs, server, Path.Combine(marks, "client-ran"),
            Path.Combine(marks, "v1-stub-ran"), new Opencode2WorkerSessionTests.AtSubscribe(), configure);
        return run;
    }

    /// <summary>
    /// A launch expected to throw out of <see cref="Launcher.RunAsync"/>: the exception and the launch's state directory
    /// (the run index folder it ran with).
    /// </summary>
    public static async Task<(Exception Thrown, string State)> LaunchThrowingAsync(TempDirs dirs, FakeV2Server server, Action<Options>? configure = null)
    {
        string? state = null;
        Exception thrown = await Assert.ThrowsAnyAsync<Exception>(async () => await LaunchAsync(dirs, server, o =>
        {
            state = Environment.GetEnvironmentVariable(StatusIndex.StateDirVariable);
            configure?.Invoke(o);
        }));
        Assert.NotNull(state);
        return (thrown, state);
    }

    /// <summary>
    /// The run dirs (those with a status.json) under the launch's state directory <paramref name="state"/>, by path.
    /// </summary>
    public static string[] RunDirs(string state) =>
        [.. Directory.GetFiles(Path.Combine(state, "runs"), "status.json", SearchOption.AllDirectories).Select(f => Path.GetDirectoryName(f)!).Order(StringComparer.Ordinal)];

    public static string LauncherLog(string runDir)
    {
        string log = Path.Combine(runDir, "stderr.txt.launcher");
        return File.Exists(log) ? File.ReadAllText(log) : "(no launcher log)";
    }

    public static string Why(Opencode2WorkerSessionTests.Launched run)
    {
        ArgumentNullException.ThrowIfNull(run);
        return "code " + run.Code.ToString(CultureInfo.InvariantCulture) + ", summary " + RunAsyncGolden.Summary(run.RunDir).ToJsonString() + "\n" + LauncherLog(run.RunDir);
    }

    /// <summary>
    /// The run ended <c>success</c> with exit 0 and its status.json says <c>wake: <paramref name="wake"/></c>.
    /// </summary>
    public static void AssertSuccessWith(Opencode2WorkerSessionTests.Launched run, string wake)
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
    /// The body of the one synthetic post (to <see cref="Orchestrator"/>): <c>{id, text, delivery}</c>, the wake of the
    /// run in <paramref name="runDir"/>, whose first line says <paramref name="status"/> and <paramref name="exit"/>.
    /// </summary>
    public static JsonObject OnePostBody(FakeV2Server server, string runDir, string status, int exit)
    {
        ArgumentNullException.ThrowIfNull(server);
        FakeV2Server.Seen post = Assert.Single(server.Requests, r => IsSynthetic(r));
        Assert.Equal("/api/session/" + Orchestrator + "/synthetic", post.PathAndQuery);
        JsonObject body = JsonNode.Parse(post.Body!)!.AsObject();
        string runName = Path.GetFileName(runDir);
        Assert.Equal(["id", "text", "delivery"], body.Select(kv => kv.Key), StringComparer.Ordinal);
        Assert.Equal(Wake.IdOf(Track, runName), body["id"]!.GetValue<string>());
        string first = "lean-worker run " + runName + " (track " + Track + ") ended: " + status + ", exit " + exit.ToString(CultureInfo.InvariantCulture) + "\nreport: ";
        Assert.StartsWith(first, body["text"]!.GetValue<string>(), StringComparison.Ordinal);
        return body;
    }

    /// <summary>
    /// The lines of undelivered.jsonl under <paramref name="state"/>, parsed (none when it does not exist).
    /// </summary>
    public static async Task<JsonObject[]> WakeLinesAsync(string state)
    {
        string path = UndeliveredLog.PathIn(state);
        return File.Exists(path)
            ? [.. (await File.ReadAllLinesAsync(path, Token)).Where(l => l.Length > 0).Select(l => JsonNode.Parse(l)!.AsObject())]
            : [];
    }

    public static string? Str(JsonObject line, string key) => line?[key]?.GetValue<string>();

    /// <summary>
    /// The states of <paramref name="lines"/> in order.
    /// </summary>
    public static string[] States(JsonObject[] lines) => [.. lines.Select(l => Str(l, "state") ?? "(none)")];

    /// <summary>
    /// The options of a v2 run whose server is <paramref name="server"/> (as the checks leave it) and owner track
    /// <see cref="Track"/>, its wake log in a temp folder of <paramref name="dirs"/>.
    /// </summary>
    public static Options V2Options(TempDirs dirs, FakeV2Server server)
    {
        ArgumentNullException.ThrowIfNull(dirs);
        Options o = new()
        {
            OwnerTrack = Track,
            Opencode2Server = V2Connection.ForTest(new Uri(FakeV2Server.Url), "pw-test", "lean-worker-opencode2.service", "2.4.2", server),
            WakeLogPath = UndeliveredLog.PathIn(dirs.Create("lw-wake-state")),
        };
        WakeSeams.NoWait(o);
        return o;
    }
}
