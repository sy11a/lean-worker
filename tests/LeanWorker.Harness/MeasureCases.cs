using System.Globalization;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Harness;

/// <summary>
/// Cases that measure and pin what opencode 2.4.2 does for the open items 1-3 of the spec (issue #181): a server
/// restart with a session in flight (S6), a client that dies (L3), the states a reader sees (T3), the succession
/// primitives (R3) and wakes around a succession (K5). Each asserts what was observed; MEASURED.md says it in words.
/// </summary>
public sealed class MeasureCases
{
    private static readonly TimeSpan _end = TimeSpan.FromSeconds(30);

    /// <summary>
    /// S6: a session in flight (a model call held by SLOW), the server SIGTERMed and started again on the same home
    /// and port; plain <c>serve --port</c> leaves the session unfinished and does not resume it, <c>serve --service</c>
    /// resumes it to <c>succeeded</c>.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HX_S6_restart_in_flightAsync(bool service)
    {
        CancellationToken cancel = TestContext.Current.CancellationToken;
        await using MeasureRig rig = new("HX_S6_restart_in_flight_" + (service ? "service" : "plain"));
        int port = LoopbackPort.Free();
        OpencodeServer first = await rig.StartAsync(port, service, cancel);
        using OpencodeApi api = first.Api(rig.Home.Work);
        if (service)
        {
            await PinServiceRegistrationAsync(rig, api, first, cancel);
        }

        string id = MeasureRig.NewId("ses_");
        JsonNode? created = await rig.CreateSessionAsync(api, id, metadata: null, cancel);

        // serve --service files a session under $HOME whatever x-opencode-directory says; plain serve follows the header.
        Assert.Equal(service ? rig.Home.Home : rig.Home.Work, MeasureRig.Text(created?["location"]?["directory"]));
        RunningClient client = rig.Run(first, id, "SLOW=6 restart");
        await rig.WaitRunningAsync(api, id, 1, cancel);
        int callsBefore = rig.AgentCalls;
        await first.StopAsync(cancel);
        Assert.True(await client.WaitAsync(TimeSpan.FromSeconds(10), cancel), "the client outlived the server\n" + rig.Seen);
        rig.Note("after SIGTERM of the server: " + client.Describe());
        Assert.Equal(1, client.ExitCode);
        Assert.Contains("\"type\":\"error\"", client.Stdout, StringComparison.Ordinal);

        _ = await rig.StartAsync(port, service, cancel);
        await rig.NoteSessionAsync(api, id, "right after the restart", cancel);
        await (service ? AssertResumedAsync(rig, api, id, callsBefore, cancel) : AssertNotResumedAsync(rig, api, id, callsBefore, cancel));
        await rig.FinishAsync(cancel);
    }

    /// <summary>
    /// L3: <c>run --server</c> with a held model call, the client killed with SIGKILL: the session keeps running and
    /// ends <c>succeeded</c>; what the experimental session log returns before and while it is followed.
    /// </summary>
    [Fact]
    public async Task HX_L3_client_diesAsync()
    {
        CancellationToken cancel = TestContext.Current.CancellationToken;
        await using MeasureRig rig = new("HX_L3_client_dies");
        OpencodeServer server = await rig.StartAsync(LoopbackPort.Free(), service: false, cancel);
        using OpencodeApi api = server.Api(rig.Home.Work);
        string id = MeasureRig.NewId("ses_");
        _ = await rig.CreateSessionAsync(api, id, metadata: null, cancel);
        RunningClient client = rig.Run(server, id, "SLOW=6 client dies");
        await rig.WaitRunningAsync(api, id, 1, cancel);
        await client.KillHardAsync(cancel);
        Assert.True(client.HasExited, "SIGKILL did not end the client\n" + rig.Seen);
        Assert.Equal("running", await MeasureRig.ActiveAsync(api, id, cancel));

        string log = "/api/experimental/session/" + id + "/log";
        IReadOnlyList<string> stored = await ReadLogAsync(rig, api, log + "?after=0", "log?after=0 while running", TimeSpan.FromSeconds(3), cancel);
        int seq = SyncedSeq(stored);
        Task<(int Status, IReadOnlyList<string> Lines)> follow = api.ReadLinesAsync(
            log + "?after=" + Num(seq) + "&follow=true",
            line => line.Contains("\"session.execution.succeeded\"", StringComparison.Ordinal),
            TimeSpan.FromSeconds(15),
            cancel);

        bool succeeded = await MeasureRig.WaitOutcomeAsync(api, id, "succeeded", _end, cancel);
        (int followed, IReadOnlyList<string> followLines) = await follow;
        rig.Note("log?after=" + Num(seq) + "&follow=true " + Num(followed) + " (15 s):\n" + string.Join('\n', followLines));
        IReadOnlyList<string> after = await ReadLogAsync(rig, api, log + "?after=0", "log?after=0 at the end", TimeSpan.FromSeconds(3), cancel);
        using OpencodeApi bare = server.Api(directory: null);
        IReadOnlyList<string> bareLines = await ReadLogAsync(rig, bare, log + "?after=0", "log?after=0 without x-opencode-directory", TimeSpan.FromSeconds(3), cancel);
        OpencodeApi.Answer messages = await api.SendAsync(HttpMethod.Get, "/api/session/" + id + "/message", body: null, cancel);
        rig.Note("messages at the end: " + messages);

        Assert.True(succeeded, "the session did not end succeeded after its client was killed\n" + rig.Seen);
        Assert.Equal(1, rig.AgentCalls);
        Assert.Equal(200, followed);

        // 2.4.2: the log answers with its watermark only, never with a stored or a live durable event.
        Assert.All(stored.Concat(followLines).Concat(after).Concat(bareLines), line => Assert.Contains("\"log.synced\"", line, StringComparison.Ordinal));
        Assert.True(SyncedSeq(after) > seq, "the log's watermark did not move while the session ran\n" + rig.Seen);
        Assert.Contains("\"type\":\"assistant\"", messages.Body, StringComparison.Ordinal);

        await rig.FinishAsync(cancel);
    }

    /// <summary>
    /// T3: the states a reader sees through <c>GET /api/session/active</c> and <c>GET /api/session/&lt;id&gt;</c> for a
    /// slow step, a hung model call, a killed client, a SIGTERMed client and an interrupt through the API.
    /// </summary>
    [Fact]
    public async Task HX_T3_statesAsync()
    {
        CancellationToken cancel = TestContext.Current.CancellationToken;
        await using MeasureRig rig = new("HX_T3_states");
        OpencodeServer server = await rig.StartAsync(LoopbackPort.Free(), service: false, cancel);
        using OpencodeApi api = server.Api(rig.Home.Work);

        await SlowStepAsync(rig, server, api, cancel);
        await HungThenInterruptAsync(rig, server, api, cancel);
        await KilledClientAsync(rig, server, api, cancel);
        await TerminatedClientAsync(rig, server, api, cancel);

        await rig.FinishAsync(cancel);
    }

    /// <summary>
    /// R3 by API: a predecessor with orchestrator metadata runs a step, a successor with generation 2 and the
    /// predecessor's id is prompted, its first step ends, the predecessor is archived; the root listing of not archived
    /// sessions then holds the successor only, and both keep their metadata.
    /// </summary>
    [Fact]
    public async Task HX_R3_succession_primitivesAsync()
    {
        CancellationToken cancel = TestContext.Current.CancellationToken;
        await using MeasureRig rig = new("HX_R3_succession_primitives");
        OpencodeServer server = await rig.StartAsync(LoopbackPort.Free(), service: false, cancel);
        using OpencodeApi api = server.Api(rig.Home.Work);
        const string Track = "lw-harness/r3";

        string predecessor = MeasureRig.NewId("ses_");
        JsonObject first = new() { ["track"] = Track, ["role"] = "orchestrator", ["generation"] = 1 };
        _ = await rig.CreateSessionAsync(api, predecessor, (JsonObject)first.DeepClone(), cancel);
        await rig.PromptAsync(api, predecessor, "PROMPT_TOKENS=4 predecessor step", cancel);
        Assert.True(await MeasureRig.WaitOutcomeAsync(api, predecessor, "succeeded", _end, cancel), "the predecessor's step did not succeed\n" + rig.Seen);

        string successor = MeasureRig.NewId("ses_");
        JsonObject second = new() { ["track"] = Track, ["role"] = "orchestrator", ["generation"] = 2, ["predecessor"] = predecessor };
        _ = await rig.CreateSessionAsync(api, successor, (JsonObject)second.DeepClone(), cancel);
        await PromptUntilStepEndedAsync(rig, api, successor, cancel);

        OpencodeApi.Answer archive = await api.SendAsync(HttpMethod.Patch, "/api/session/" + predecessor, new JsonObject { ["archived"] = true }, cancel);
        rig.Note("archive the predecessor: " + archive);
        Assert.Equal(204, archive.Status);

        OpencodeApi.Answer listing = await api.SendAsync(HttpMethod.Get, "/api/session?parentID=null&archived=false", body: null, cancel);
        rig.Note("listing not archived: " + listing);
        string[] listed = [.. (listing.Json?["data"] as JsonArray ?? []).Select(s => MeasureRig.Text(s?["id"]) ?? string.Empty)];
        Assert.Equal([successor], listed);
        OpencodeApi.Answer archivedListing = await api.SendAsync(HttpMethod.Get, "/api/session?parentID=null&archived=true", body: null, cancel);
        rig.Note("listing archived=true: " + archivedListing);

        (_, JsonNode? pred) = await MeasureRig.SessionAsync(api, predecessor, cancel);
        (_, JsonNode? succ) = await MeasureRig.SessionAsync(api, successor, cancel);
        rig.Note("predecessor after: " + pred?.ToJsonString() + "\nsuccessor after: " + succ?.ToJsonString());
        Assert.True(JsonNode.DeepEquals(first, pred?["metadata"]), "predecessor metadata changed\n" + rig.Seen);
        Assert.True(JsonNode.DeepEquals(second, succ?["metadata"]), "successor metadata changed\n" + rig.Seen);
        Assert.NotNull(pred?["time"]?["archived"]);
        Assert.Equal("succeeded", MeasureRig.Text(pred?["outcome"]));

        await rig.FinishAsync(cancel);
    }

    /// <summary>
    /// K5: <c>POST /api/session/&lt;id&gt;/synthetic</c> with a launcher id to an idle live session (delivered, one
    /// call), the same id again (no second call), the same id to another session, and a new id to an archived session.
    /// </summary>
    [Fact]
    public async Task HX_K5_wake_successionAsync()
    {
        CancellationToken cancel = TestContext.Current.CancellationToken;
        await using MeasureRig rig = new("HX_K5_wake_succession");
        OpencodeServer server = await rig.StartAsync(LoopbackPort.Free(), service: false, cancel);
        using OpencodeApi api = server.Api(rig.Home.Work);

        string wake = await WakeLiveTwiceAsync(rig, api, cancel);
        await WakeElsewhereAsync(rig, api, wake, cancel);
        await WakeArchivedAsync(rig, api, cancel);

        await rig.FinishAsync(cancel);
    }

    private static string Num(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static async Task AssertResumedAsync(MeasureRig rig, OpencodeApi api, string id, int callsBefore, CancellationToken cancel)
    {
        bool resumed = await MeasureRig.WaitOutcomeAsync(api, id, "succeeded", _end, cancel);
        await rig.NoteSessionAsync(api, id, "service, end", cancel);
        JsonArray? messages = JsonNode.Parse(rig.Stub.AgentBodies[^1])?["messages"] as JsonArray;
        rig.Note("the resumed agent call's last two messages: " + string.Join(" | ", (messages ?? []).TakeLast(2).Select(m => m?.ToJsonString())));
        Assert.True(resumed, "serve --service did not resume the session to succeeded\n" + rig.Seen);
        Assert.Equal(callsBefore + 1, rig.AgentCalls);
        Assert.StartsWith("The server restarted while you were working.", MeasureRig.Text(messages?[^1]?["content"]) ?? string.Empty, StringComparison.Ordinal);
    }

    private static async Task AssertNotResumedAsync(MeasureRig rig, OpencodeApi api, string id, int callsBefore, CancellationToken cancel)
    {
        await Task.Delay(TimeSpan.FromSeconds(10), TimeProvider.System, cancel);
        (int status, JsonNode? session) = await MeasureRig.SessionAsync(api, id, cancel);
        await rig.NoteSessionAsync(api, id, "plain, 10 s after the restart", cancel);
        Assert.Equal(200, status);
        Assert.Null(MeasureRig.Text(session?["outcome"]));
        Assert.Null(await MeasureRig.ActiveAsync(api, id, cancel));
        Assert.Equal(callsBefore, rig.AgentCalls);
        Assert.NotNull(session?["time"]?["busy"]);
        Assert.Null(session?["time"]?["idle"]);
    }

    private static async Task<IReadOnlyList<string>> ReadLogAsync(MeasureRig rig, OpencodeApi api, string path, string label, TimeSpan limit, CancellationToken cancel)
    {
        (int status, IReadOnlyList<string> lines) = await api.ReadLinesAsync(path, _ => false, limit, cancel);
        rig.Note(label + " " + Num(status) + ":\n" + string.Join('\n', lines));
        Assert.Equal(200, status);
        Assert.NotEmpty(lines);
        return lines;
    }

    private static async Task SlowStepAsync(MeasureRig rig, OpencodeServer server, OpencodeApi api, CancellationToken cancel)
    {
        string slow = MeasureRig.NewId("ses_");
        _ = await rig.CreateSessionAsync(api, slow, metadata: null, cancel);
        RunningClient client = rig.Run(server, slow, "SLOW=3 slow step");
        await rig.WaitRunningAsync(api, slow, rig.AgentCalls + 1, cancel);
        await rig.NoteSessionAsync(api, slow, "slow step, during", cancel);
        Assert.Null(await MeasureRig.OutcomeAsync(api, slow, cancel));
        Assert.True(await MeasureRig.WaitOutcomeAsync(api, slow, "succeeded", _end, cancel), "slow step did not succeed\n" + rig.Seen);
        Assert.True(await client.WaitAsync(TimeSpan.FromSeconds(10), cancel), "the slow step's client did not end\n" + rig.Seen);
        rig.Note("slow step client: " + client.Describe());
        await rig.NoteSessionAsync(api, slow, "slow step, after", cancel);
        Assert.Equal(0, client.ExitCode);
    }

    private static async Task HungThenInterruptAsync(MeasureRig rig, OpencodeServer server, OpencodeApi api, CancellationToken cancel)
    {
        string hung = MeasureRig.NewId("ses_");
        _ = await rig.CreateSessionAsync(api, hung, metadata: null, cancel);
        RunningClient client = rig.Run(server, hung, "HANG hung call");
        await rig.WaitRunningAsync(api, hung, rig.AgentCalls + 1, cancel);
        await Task.Delay(TimeSpan.FromSeconds(8), TimeProvider.System, cancel);
        await rig.NoteSessionAsync(api, hung, "hung call, 8 s in", cancel);
        Assert.Equal("running", await MeasureRig.ActiveAsync(api, hung, cancel));
        Assert.Null(await MeasureRig.OutcomeAsync(api, hung, cancel));

        OpencodeApi.Answer interrupt = await api.SendAsync(HttpMethod.Post, "/api/session/" + hung + "/interrupt", body: null, cancel);
        rig.Note("interrupt of the hung session: " + interrupt);
        bool interrupted = await MeasureRig.WaitOutcomeAsync(api, hung, "interrupted", _end, cancel);
        _ = await client.WaitAsync(TimeSpan.FromSeconds(10), cancel);
        rig.Note("hung client after the interrupt: " + client.Describe());
        await rig.NoteSessionAsync(api, hung, "hung call, after the interrupt", cancel);
        OpencodeApi.Answer again = await api.SendAsync(HttpMethod.Post, "/api/session/" + hung + "/interrupt", body: null, cancel);
        rig.Note("second interrupt: " + again);
        Assert.Equal(200, interrupt.Status);
        Assert.True(interrupt.Json?["interrupted"]?.GetValue<bool>(), "the first interrupt found nothing running\n" + rig.Seen);
        Assert.False(again.Json?["interrupted"]?.GetValue<bool>(), "the second interrupt found something running\n" + rig.Seen);
        Assert.True(interrupted, "the interrupt did not end the hung session interrupted\n" + rig.Seen);
        Assert.Equal(1, client.ExitCode);
        Assert.Contains("\"type\":\"aborted\"", client.Stdout, StringComparison.Ordinal);
    }

    private static async Task KilledClientAsync(MeasureRig rig, OpencodeServer server, OpencodeApi api, CancellationToken cancel)
    {
        string killed = MeasureRig.NewId("ses_");
        _ = await rig.CreateSessionAsync(api, killed, metadata: null, cancel);
        RunningClient client = rig.Run(server, killed, "SLOW=4 killed client");
        await rig.WaitRunningAsync(api, killed, rig.AgentCalls + 1, cancel);
        await client.KillHardAsync(cancel);
        await rig.NoteSessionAsync(api, killed, "killed client, right after SIGKILL", cancel);
        Assert.Equal("running", await MeasureRig.ActiveAsync(api, killed, cancel));
        Assert.True(await MeasureRig.WaitOutcomeAsync(api, killed, "succeeded", _end, cancel), "the session of a killed client did not succeed\n" + rig.Seen);
        await rig.NoteSessionAsync(api, killed, "killed client, end", cancel);
    }

    private static async Task TerminatedClientAsync(MeasureRig rig, OpencodeServer server, OpencodeApi api, CancellationToken cancel)
    {
        string termed = MeasureRig.NewId("ses_");
        _ = await rig.CreateSessionAsync(api, termed, metadata: null, cancel);
        RunningClient client = rig.Run(server, termed, "SLOW=8 terminated client");
        await rig.WaitRunningAsync(api, termed, rig.AgentCalls + 1, cancel);
        bool ended = await client.TerminateAsync(TimeSpan.FromSeconds(10), cancel);
        rig.Note("SIGTERMed client ended " + ended.ToString() + ": " + client.Describe());
        bool interrupted = await MeasureRig.WaitOutcomeAsync(api, termed, "interrupted", TimeSpan.FromSeconds(10), cancel);
        await rig.NoteSessionAsync(api, termed, "SIGTERMed client, after", cancel);
        Assert.True(ended, "the client did not end on SIGTERM\n" + rig.Seen);
        Assert.Equal(143, client.ExitCode);
        Assert.True(interrupted, "the session of a SIGTERMed client is not interrupted\n" + rig.Seen);
    }

    private static async Task PromptUntilStepEndedAsync(MeasureRig rig, OpencodeApi api, string session, CancellationToken cancel)
    {
        Task<(int Status, IReadOnlyList<string> Lines)> events = api.ReadLinesAsync(
            "/api/event",
            line => line.Contains("\"session.step.ended\"", StringComparison.Ordinal) && line.Contains(session, StringComparison.Ordinal),
            _end,
            cancel);
        await Task.Delay(TimeSpan.FromSeconds(1), TimeProvider.System, cancel);
        await rig.PromptAsync(api, session, "PROMPT_TOKENS=4 read the handoff", cancel);
        (int status, IReadOnlyList<string> lines) = await events;
        string? stepEnded = lines.LastOrDefault(line => line.Contains("\"session.step.ended\"", StringComparison.Ordinal));
        rig.Note("first session.step.ended of the successor (" + Num(status) + "): " + (stepEnded ?? "(none)"));
        Assert.True(stepEnded?.Contains(session, StringComparison.Ordinal) is true, "no session.step.ended of the successor\n" + rig.Seen);
    }

    private static async Task<string> WakeLiveTwiceAsync(MeasureRig rig, OpencodeApi api, CancellationToken cancel)
    {
        string live = MeasureRig.NewId("ses_");
        _ = await rig.CreateSessionAsync(api, live, metadata: null, cancel);
        await rig.PromptAsync(api, live, "PROMPT_TOKENS=4 first step", cancel);
        Assert.True(await MeasureRig.WaitOutcomeAsync(api, live, "succeeded", _end, cancel), "the live session's step did not succeed\n" + rig.Seen);
        await Task.Delay(TimeSpan.FromSeconds(1), TimeProvider.System, cancel);
        int calls = rig.AgentCalls;

        // (a) an idle live session: delivered, one stub call.
        string wake = MeasureRig.NewId("msg_");
        OpencodeApi.Answer delivered = await SyntheticAsync(api, live, wake, "PROMPT_TOKENS=6 wake one", cancel);
        rig.Note("(a) synthetic to the idle live session: " + delivered);
        Assert.Equal(200, delivered.Status);
        Assert.True(await rig.WaitAgentCallsAboveAsync(calls, _end, cancel), "the wake started no call\n" + rig.Seen);
        Assert.True(await MeasureRig.WaitOutcomeAsync(api, live, "succeeded", _end, cancel), "the woken session did not end succeeded\n" + rig.Seen);
        await Task.Delay(TimeSpan.FromSeconds(2), TimeProvider.System, cancel);
        Assert.Equal(calls + 1, rig.AgentCalls);
        Assert.Contains("wake one", rig.Stub.AgentBodies[^1], StringComparison.Ordinal);

        // (b) the same id again to the same session: no second call.
        OpencodeApi.Answer repeated = await SyntheticAsync(api, live, wake, "PROMPT_TOKENS=6 wake one", cancel);
        rig.Note("(b) the same id again: " + repeated);
        Assert.Equal(200, repeated.Status);
        await Task.Delay(TimeSpan.FromSeconds(5), TimeProvider.System, cancel);
        Assert.Equal(calls + 1, rig.AgentCalls);
        return wake;
    }

    private static async Task WakeElsewhereAsync(MeasureRig rig, OpencodeApi api, string wake, CancellationToken cancel)
    {
        int calls = rig.AgentCalls;
        string other = MeasureRig.NewId("ses_");
        _ = await rig.CreateSessionAsync(api, other, metadata: null, cancel);
        OpencodeApi.Answer elsewhere = await SyntheticAsync(api, other, wake, "PROMPT_TOKENS=6 wake one", cancel);
        rig.Note("(c) the same id to another session: " + elsewhere);
        await Task.Delay(TimeSpan.FromSeconds(3), TimeProvider.System, cancel);
        Assert.Equal(409, elsewhere.Status);
        Assert.Equal(calls, rig.AgentCalls);
    }

    private static async Task WakeArchivedAsync(MeasureRig rig, OpencodeApi api, CancellationToken cancel)
    {
        string archived = MeasureRig.NewId("ses_");
        _ = await rig.CreateSessionAsync(api, archived, metadata: null, cancel);
        await rig.PromptAsync(api, archived, "PROMPT_TOKENS=4 before archive", cancel);
        Assert.True(await MeasureRig.WaitOutcomeAsync(api, archived, "succeeded", _end, cancel), "the step before the archive did not succeed\n" + rig.Seen);
        OpencodeApi.Answer archive = await api.SendAsync(HttpMethod.Patch, "/api/session/" + archived, new JsonObject { ["archived"] = true }, cancel);
        Assert.Equal(204, archive.Status);
        await Task.Delay(TimeSpan.FromSeconds(1), TimeProvider.System, cancel);
        int calls = rig.AgentCalls;
        (_, JsonNode? before) = await MeasureRig.SessionAsync(api, archived, cancel);
        OpencodeApi.Answer toArchived = await SyntheticAsync(api, archived, MeasureRig.NewId("msg_"), "PROMPT_TOKENS=6 wake archived", cancel);
        rig.Note("(d) synthetic to an archived session: " + toArchived);
        bool started = await rig.WaitAgentCallsAboveAsync(calls, TimeSpan.FromSeconds(10), cancel);
        _ = await MeasureRig.WaitOutcomeAsync(api, archived, "succeeded", _end, cancel);
        await rig.NoteSessionAsync(api, archived, "(d) archived session after the wake", cancel);
        (_, JsonNode? after) = await MeasureRig.SessionAsync(api, archived, cancel);
        Assert.Equal(200, toArchived.Status);
        Assert.True(started, "the wake of the archived session started no call\n" + rig.Seen);
        Assert.NotNull(after?["time"]?["archived"]);
        Assert.Equal(before?["time"]?["archived"]?.ToJsonString(), after?["time"]?["archived"]?.ToJsonString());
        Assert.Equal(calls + 1, rig.AgentCalls);
        OpencodeApi.Answer listing = await api.SendAsync(HttpMethod.Get, "/api/session?parentID=null&archived=false", body: null, cancel);
        Assert.DoesNotContain(archived, listing.Body, StringComparison.Ordinal);
    }

    private static async Task PinServiceRegistrationAsync(MeasureRig rig, OpencodeApi api, OpencodeServer server, CancellationToken cancel)
    {
        OpencodeApi.Answer info = await api.SendAsync(HttpMethod.Get, "/api/info", body: null, cancel);
        string registration = Path.Combine(rig.Home.Environment["XDG_STATE_HOME"], "opencode", "service.json");
        string registered = File.Exists(registration) ? await File.ReadAllTextAsync(registration, cancel) : "(absent)";
        rig.Note("service /api/info: " + info + "\nregistration " + registered);
        int? pid = info.Json?["pid"]?.GetValue<int>();
        Assert.Equal(server.ProcessId, pid);
        Assert.False(server.HasExited, "serve --service detached from the started process\n" + rig.Seen);
        Assert.Equal(pid, JsonNode.Parse(registered)?["pid"]?.GetValue<int>());
    }

    private static async Task<OpencodeApi.Answer> SyntheticAsync(OpencodeApi api, string session, string id, string text, CancellationToken cancel)
    {
        OpencodeApi.Answer answer = await api.SendAsync(HttpMethod.Post, "/api/session/" + session + "/synthetic", new JsonObject { ["id"] = id, ["text"] = text, ["delivery"] = "steer" }, cancel);
        return answer;
    }

    private static int SyncedSeq(IReadOnlyList<string> lines)
    {
        foreach (string line in lines)
        {
            if (line.StartsWith("data: ", StringComparison.Ordinal) && line.Contains("\"log.synced\"", StringComparison.Ordinal))
            {
                return JsonNode.Parse(line["data: ".Length..])?["seq"]?.GetValue<int>() ?? 0;
            }
        }

        return 0;
    }
}
