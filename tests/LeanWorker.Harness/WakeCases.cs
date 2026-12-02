using System.Globalization;
using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Harness;

/// <summary>
/// P3-09 (spec K1-K5, plan G13): full v2 launches against the real 2.4.2 server whose owner track
/// (<see cref="V2LaunchRig.Track"/>) has orchestrator sessions made through the API (I2 metadata, the stub's model, one
/// step done so each is idle, as in HX-K5-wake-succession). The launcher reaches the server through a forwarding handler
/// (<see cref="WakeHandler"/>, the <c>Options.ServerHandler</c> seam) that records each synthetic post and can lose an
/// answer, answer one post itself, or hold the wake's I7 lookup while the case runs a succession; the retry count and
/// wait are set through the Options seams only. A turn of the wake is a stub agent call whose body holds the wake's
/// first line.
/// Every wake logs its pending line before its first send (review P3-09 m1).
/// HX-K1-wake: the one orchestrator session gets exactly one turn with the verdict.
/// HX-K2-wake-retry: the first post reaches the server but its answer is lost; the retry posts the same id and 2.4.2
/// starts no second turn: one turn, the pending line, the failure's undelivered line, then the delivered line.
/// HX-K3-wake-opencode: an archived predecessor and its live successor: only the successor gets the wake.
/// HX-K5-wake-succession-launcher: a succession between the run's start and its wake (the lookup held until the
/// successor ran a step and the predecessor was archived) delivers to the successor; and a succession at the post
/// whose successor already holds the wake's id (an earlier send that reached it, its answer lost): 2.4.2 answers the
/// post to the predecessor 409 (the K2 conflict), which the launcher counts as delivered, accepted earlier (review
/// P3-09 M1), and sends nothing again; the successor has its one turn, and the same id posted to the predecessor again
/// gets 409 and no turn.
/// </summary>
[Collection(LauncherInProcessDefinition.Name)]
[UnsupportedOSPlatform("windows")]
public sealed class WakeCases : IAsyncDisposable
{
    private static readonly TimeSpan _end = TimeSpan.FromSeconds(30);

    private readonly V2LaunchRig _rig = new() { ServeAsUnit = true };

    public async ValueTask DisposeAsync()
    {
        await _rig.DisposeAsync();
        GC.SuppressFinalize(this);
    }

    private static CancellationToken Cancel => V2LaunchRig.Cancel;

    private static string Text(int value) => value.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// One synthetic post the launcher made: the session, the input id, and the status it got (0: the answer was lost).
    /// </summary>
    internal sealed record Post(string Session, string Id, int Status);

    /// <summary>
    /// The launcher's connection to the real server: every request goes to the server as sent, but
    /// <see cref="BeforeFirstList"/> runs before the first <c>GET /api/session</c> (the wake's I7 lookup) is sent,
    /// <see cref="AtFirstPost"/> runs before the first synthetic post with its session, id and text and may answer it
    /// itself (it is then not sent), and with <see cref="LoseFirstAnswer"/> the first synthetic post is sent and its
    /// answer replaced by a reset connection.
    /// </summary>
    private sealed class WakeHandler : HttpMessageHandler
    {
        private readonly SocketsHttpHandler _socket = new() { UseProxy = false, AllowAutoRedirect = false, UseCookies = false };
        private readonly HttpMessageInvoker _server;
        private readonly List<Post> _posts = [];
        private int _lists;
        private int _synthetic;

        public WakeHandler() => _server = new HttpMessageInvoker(_socket, disposeHandler: false);

        public Func<Task>? BeforeFirstList { get; init; }

        public Func<string, string, string, Task<HttpResponseMessage?>>? AtFirstPost { get; init; }

        public bool LoseFirstAnswer { get; init; }

        public IReadOnlyList<Post> Posts
        {
            get
            {
                lock (_posts)
                {
                    return [.. _posts];
                }
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _server.Dispose();
                _socket.Dispose();
            }

            base.Dispose(disposing);
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path is "/api/session" && Interlocked.Increment(ref _lists) is 1 && BeforeFirstList is { } before)
            {
                await before();
            }

            bool synthetic = request.Method == HttpMethod.Post && path.EndsWith("/synthetic", StringComparison.Ordinal) && request.Content is not null;
            HttpResponseMessage response = synthetic ? await SyntheticAsync(request, path, cancellationToken) : await _server.SendAsync(request, cancellationToken);
            return response;
        }

        /// <summary>
        /// A synthetic post: recorded; the first one answered by <see cref="AtFirstPost"/> or its answer lost when the
        /// case asks for it.
        /// </summary>
        private async Task<HttpResponseMessage> SyntheticAsync(HttpRequestMessage request, string path, CancellationToken cancellationToken)
        {
            string session = Uri.UnescapeDataString(path.Split('/')[3]);
            JsonNode? body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            string id = body?["id"]?.GetValue<string>() ?? "(none)";
            string text = body?["text"]?.GetValue<string>() ?? string.Empty;
            bool first = Interlocked.Increment(ref _synthetic) is 1;
            if (first && AtFirstPost is { } at && await at(session, id, text) is { } early)
            {
                Record(new Post(session, id, (int)early.StatusCode));
                return early;
            }

            HttpResponseMessage response = await _server.SendAsync(request, cancellationToken);
            if (first && LoseFirstAnswer)
            {
                Record(new Post(session, id, 0));
                response.Dispose();
                throw new HttpRequestException("harness: the connection was reset before the answer of the first wake post");
            }

            Record(new Post(session, id, (int)response.StatusCode));
            return response;
        }

        private void Record(Post post)
        {
            lock (_posts)
            {
                _posts.Add(post);
            }
        }
    }

    /// <summary>
    /// A root session of the rig's track with orchestrator metadata of <paramref name="generation"/> (and
    /// <paramref name="predecessor"/>) on the stub's model, prompted once and idle again after its step.
    /// </summary>
    private async Task<string> OrchestratorAsync(OpencodeApi api, int generation, string? predecessor = null)
    {
        string id = MeasureRig.NewId("ses_");
        JsonObject metadata = SessionMeta.ForOrchestrator(V2LaunchRig.Track, "20261202-000000-orch" + Text(generation), generation,
            Path.Combine(_rig.RunsRoot, "handoff.md"), predecessor).ToJson();
        JsonObject body = new()
        {
            ["id"] = id,
            ["metadata"] = metadata,
            ["model"] = new JsonObject { ["id"] = V2LaunchRig.ModelId, ["providerID"] = V2LaunchRig.Provider },
        };
        OpencodeApi.Answer created = await api.SendAsync(HttpMethod.Post, "/api/session", body, Cancel);
        Assert.True(created.Status is 200, "create the orchestrator session: " + created);
        OpencodeApi.Answer prompted = await api.SendAsync(HttpMethod.Post, "/api/session/" + id + "/prompt", new JsonObject { ["text"] = "PROMPT_TOKENS=4 orchestrator step" }, Cancel);
        Assert.True(prompted.Status is 200, "prompt the orchestrator session: " + prompted);
        Assert.True(await MeasureRig.WaitOutcomeAsync(api, id, "succeeded", _end, Cancel), "the orchestrator session's step did not succeed");
        return id;
    }

    /// <summary>
    /// R3's succession by API: a successor of <paramref name="predecessor"/> (generation 2) runs a step, then the
    /// predecessor is archived. Returns the successor.
    /// </summary>
    private async Task<string> SuccessionAsync(OpencodeApi api, string predecessor)
    {
        string successor = await OrchestratorAsync(api, generation: 2, predecessor);
        OpencodeApi.Answer archive = await api.SendAsync(HttpMethod.Patch, "/api/session/" + predecessor, new JsonObject { ["archived"] = true }, Cancel);
        Assert.True(archive.Status is 204, "archive the predecessor: " + archive);
        return successor;
    }

    /// <summary>
    /// The wake's first line up to the verdict: what a stub call of the wake's turn holds.
    /// </summary>
    private static string Marker(string runDir) => "lean-worker run " + Path.GetFileName(runDir) + " (track " + V2LaunchRig.Track + ") ended: ";

    private int Turns(string marker) => _rig.Stub.AgentBodies.Count(b => b.Contains(marker, StringComparison.Ordinal));

    /// <summary>
    /// The stub calls of the wake's turn: waits (up to 30 s) for the first, for <paramref name="session"/> to end its
    /// step, then 3 s more, so a second turn would be seen.
    /// </summary>
    private async Task<int> WakeTurnsAsync(OpencodeApi api, string session, string marker)
    {
        long start = TimeProvider.System.GetTimestamp();
        while (Turns(marker) is 0 && TimeProvider.System.GetElapsedTime(start) < _end)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(250), TimeProvider.System, Cancel);
        }

        _ = await MeasureRig.WaitOutcomeAsync(api, session, "succeeded", _end, Cancel);
        await Task.Delay(TimeSpan.FromSeconds(3), TimeProvider.System, Cancel);
        return Turns(marker);
    }

    private static async Task<bool> HoldsAsync(OpencodeApi api, string session, string marker)
    {
        OpencodeApi.Answer messages = await api.SendAsync(HttpMethod.Get, "/api/session/" + session + "/message", body: null, Cancel);
        return messages.Body.Contains(marker, StringComparison.Ordinal);
    }

    private static string WakeState(string runDir) =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(runDir, "status.json")))?["wake"]?.GetValue<string>() ?? "(no wake key)";

    /// <summary>
    /// The rig's undelivered.jsonl: <c>&lt;state&gt;/wakes/undelivered.jsonl</c> (spec K4).
    /// </summary>
    private string WakeLog => UndeliveredLog.PathIn(_rig.State);

    private string Describe(int code, string runDir, WakeHandler handler)
    {
        string log = File.Exists(WakeLog) ? File.ReadAllText(WakeLog) : "(none)";
        return "exit " + Text(code) + ", status " + V2LaunchRig.Summary(runDir)["status"]?.ToJsonString() + ", wake " + WakeState(runDir)
               + "\nposts: " + string.Join("; ", handler.Posts.Select(p => p.Session + " " + p.Id + " " + Text(p.Status)))
               + "\nundelivered.jsonl:\n" + log + "\nlauncher log:\n" + V2LaunchRig.LauncherLog(runDir);
    }

    [Fact]
    public async Task HX_K1_wakeAsync()
    {
        OpencodeServer server = await _rig.StartPassingServerAsync();
        using OpencodeApi api = server.Api(directory: null);
        string orchestrator = await OrchestratorAsync(api, generation: 1);
        using WakeHandler handler = new();

        (int code, string runDir) = await _rig.RunAsync("say hi", o => o.ServerHandler = handler);

        string marker = Marker(runDir);
        int turns = await WakeTurnsAsync(api, orchestrator, marker);
        string why = Describe(code, runDir, handler) + "\nturns " + Text(turns);
        GuardRun.Note(nameof(HX_K1_wakeAsync), why);
        Assert.True(code is 0, why);
        Assert.True(WakeState(runDir) is "delivered", why);
        Post post = Assert.Single(handler.Posts);
        Assert.Equal(new Post(orchestrator, Wake.IdOf(V2LaunchRig.Track, Path.GetFileName(runDir)), 200), post);
        Assert.True(turns is 1, why);
        Assert.Contains(marker + "success, exit 0", _rig.Stub.AgentBodies.First(b => b.Contains(marker, StringComparison.Ordinal)), StringComparison.Ordinal);
        Assert.True(await HoldsAsync(api, orchestrator, marker), "the orchestrator's messages lack the wake; " + why);
        // The pending line (review P3-09 m1), then the delivery on the first send.
        JsonObject[] lines = await WakeLinesAsync();
        Assert.Equal(["undelivered", "delivered"], lines.Select(l => l["state"]?.GetValue<string>()), StringComparer.Ordinal);
        Assert.Equal(WakeSender.Pending, lines[0]["error"]?.GetValue<string>());
        Assert.Equal((orchestrator, 1), (lines[1]["target"]?.GetValue<string>(), lines[1]["attempt"]?.GetValue<int>()));
        Assert.Empty(_rig.Relay.Calls);
        await _rig.FinishAsync();
    }

    [Fact]
    public async Task HX_K2_wake_retryAsync()
    {
        OpencodeServer server = await _rig.StartPassingServerAsync();
        using OpencodeApi api = server.Api(directory: null);
        string orchestrator = await OrchestratorAsync(api, generation: 1);
        using WakeHandler handler = new() { LoseFirstAnswer = true };

        (int code, string runDir) = await _rig.RunAsync("say hi", o =>
        {
            o.ServerHandler = handler;
            o.WakeRetries = 3;
            o.WakeRetryWait = TimeSpan.FromSeconds(3);
        });

        string marker = Marker(runDir);
        int turns = await WakeTurnsAsync(api, orchestrator, marker);
        string why = Describe(code, runDir, handler) + "\nturns " + Text(turns);
        GuardRun.Note(nameof(HX_K2_wake_retryAsync), why);
        string id = Wake.IdOf(V2LaunchRig.Track, Path.GetFileName(runDir));
        Assert.True(code is 0, why);
        Assert.True(WakeState(runDir) is "delivered", why);
        Assert.Equal([new Post(orchestrator, id, 0), new Post(orchestrator, id, 200)], handler.Posts);
        Assert.True(turns is 1, "the retry with the same id started a second turn; " + why);
        // The pending line (review P3-09 m1), the lost answer's undelivered line, then the retry's delivery.
        JsonObject[] lines = await WakeLinesAsync();
        Assert.Equal(["undelivered", "undelivered", "delivered"], lines.Select(l => l["state"]?.GetValue<string>()), StringComparer.Ordinal);
        Assert.All(lines, l => Assert.Equal(id, l["id"]?.GetValue<string>()));
        Assert.Equal(WakeSender.Pending, lines[0]["error"]?.GetValue<string>());
        Assert.Equal((WakeSender.Opencode, orchestrator), (lines[1]["route"]?.GetValue<string>(), lines[1]["target"]?.GetValue<string>()));
        Assert.Equal(2, lines[2]["attempt"]?.GetValue<int>());
        await _rig.FinishAsync();
    }

    /// <summary>
    /// The lines of the rig's undelivered.jsonl, parsed (none when it does not exist).
    /// </summary>
    private async Task<JsonObject[]> WakeLinesAsync()
    {
        return File.Exists(WakeLog)
            ? [.. (await File.ReadAllLinesAsync(WakeLog, Cancel)).Where(l => l.Length > 0).Select(l => JsonNode.Parse(l)!.AsObject())]
            : [];
    }

    [Fact]
    public async Task HX_K3_wake_opencodeAsync()
    {
        OpencodeServer server = await _rig.StartPassingServerAsync();
        using OpencodeApi api = server.Api(directory: null);
        string predecessor = await OrchestratorAsync(api, generation: 1);
        string successor = await SuccessionAsync(api, predecessor);
        using WakeHandler handler = new();

        (int code, string runDir) = await _rig.RunAsync("say hi", o => o.ServerHandler = handler);

        string marker = Marker(runDir);
        int turns = await WakeTurnsAsync(api, successor, marker);
        string why = Describe(code, runDir, handler) + "\nturns " + Text(turns);
        GuardRun.Note(nameof(HX_K3_wake_opencodeAsync), why);
        Assert.True(code is 0, why);
        Assert.True(WakeState(runDir) is "delivered", why);
        Assert.Equal(successor, Assert.Single(handler.Posts).Session);
        Assert.True(turns is 1, why);
        Assert.True(await HoldsAsync(api, successor, marker), "the successor's messages lack the wake; " + why);
        Assert.False(await HoldsAsync(api, predecessor, marker), "the archived predecessor got the wake; " + why);
        await _rig.FinishAsync();
    }

    /// <summary>
    /// HX-K5-wake-succession-launcher. <paramref name="at"/> "lookup": the succession runs while the wake's I7 lookup is
    /// held (after the run, before the wake); "post": it runs at the first post to the predecessor, and the wake (its id
    /// and text) is posted to the successor before that post goes on to 2.4.2, which answers it 409 (review P3-09 M1:
    /// delivered, accepted earlier, nothing sent again).
    /// </summary>
    [Theory]
    [InlineData("lookup")]
    [InlineData("post")]
    public async Task HX_K5_wake_succession_launcherAsync(string at)
    {
        OpencodeServer server = await _rig.StartPassingServerAsync();
        using OpencodeApi api = server.Api(directory: null);
        string predecessor = await OrchestratorAsync(api, generation: 1);
        string? successor = null;
        using WakeHandler handler = at is "lookup"
            ? new WakeHandler { BeforeFirstList = async () => successor = await SuccessionAsync(api, predecessor) }
            : new WakeHandler
            {
                AtFirstPost = async (_, id, text) =>
                {
                    successor = await SuccessionAsync(api, predecessor);
                    // An earlier send of this wake that reached the successor (its answer lost): the id is on its record.
                    OpencodeApi.Answer earlier = await api.SendAsync(HttpMethod.Post, "/api/session/" + successor + "/synthetic",
                        new JsonObject { ["id"] = id, ["text"] = text, ["delivery"] = "steer" }, Cancel);
                    Assert.True(earlier.Status is 200, "the earlier send to the successor: " + earlier);
                    return null;
                },
            };

        (int code, string runDir) = await _rig.RunAsync("say hi", o => o.ServerHandler = handler);

        string marker = Marker(runDir);
        string id = Wake.IdOf(V2LaunchRig.Track, Path.GetFileName(runDir));
        Assert.NotNull(successor);
        int turns = await WakeTurnsAsync(api, successor, marker);
        string why = at + ": " + Describe(code, runDir, handler) + "\nturns " + Text(turns);
        Post[] expected = at is "lookup" ? [new Post(successor, id, 200)] : [new Post(predecessor, id, 409)];
        string target = at is "lookup" ? successor : WakeSender.AcceptedEarlier;
        Assert.True(code is 0, why);
        Assert.True(WakeState(runDir) is "delivered", why);
        Assert.Equal(expected, handler.Posts);
        Assert.True(turns is 1, why);
        Assert.True(await HoldsAsync(api, successor, marker), "the successor's messages lack the wake; " + why);
        Assert.False(await HoldsAsync(api, predecessor, marker), "the predecessor got the wake; " + why);
        // The pending line (review P3-09 m1), then the delivery on the first send: to the successor, or accepted earlier.
        JsonObject[] lines = await WakeLinesAsync();
        Assert.True(lines.Length is 2, why);
        Assert.Equal(["undelivered", "delivered"], lines.Select(l => l["state"]?.GetValue<string>()), StringComparer.Ordinal);
        Assert.Equal((WakeSender.Opencode, target, 1), (lines[1]["route"]?.GetValue<string>(), lines[1]["target"]?.GetValue<string>(), lines[1]["attempt"]?.GetValue<int>()));
        await AssertSameIdRefusedAsync(api, predecessor, id, marker, why, nameof(HX_K5_wake_succession_launcherAsync) + "_" + at);
        await _rig.FinishAsync();
    }

    /// <summary>
    /// 2.4.2's own answer to the wake's <paramref name="id"/> posted to <paramref name="predecessor"/> after the successor
    /// got it: 409 and no turn (HX-K5-wake-succession c); the measurement noted as <paramref name="name"/>.
    /// </summary>
    private async Task AssertSameIdRefusedAsync(OpencodeApi api, string predecessor, string id, string marker, string why, string name)
    {
        OpencodeApi.Answer again = await api.SendAsync(HttpMethod.Post, "/api/session/" + predecessor + "/synthetic",
            new JsonObject { ["id"] = id, ["text"] = "PROMPT_TOKENS=6 the same wake again", ["delivery"] = "steer" }, Cancel);
        await Task.Delay(TimeSpan.FromSeconds(3), TimeProvider.System, Cancel);
        string seen = why + "\nthe same id to the predecessor: " + again;
        GuardRun.Note(name, seen);
        Assert.True(again.Status is 409, seen);
        Assert.True(Turns(marker) is 1, seen);
    }
}
