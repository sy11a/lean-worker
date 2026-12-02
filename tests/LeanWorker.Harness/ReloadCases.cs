using System.Globalization;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Harness;

/// <summary>
/// P3-12 (spec R1, R2): the reload plugin under the real 2.4.2 server. The v2 home pins and lists only
/// <c>lean-worker-reload</c> (not the guard: the guard refuses every tool of a session without a run dir, so of every
/// orchestrator session, an open operator question), copied in the way HX-V3-pins pins a local plugin; the server runs
/// as the unit runs it (<c>serve --service</c>, service.json) with <c>LEAN_WORKER_BIN</c> = the launcher beside the
/// harness binary and <c>LEAN_WORKER_CONFIG_DIR</c> = an empty folder (so the line is the shipped one, 0.40 for
/// <see cref="V2LaunchRig.Model"/>), the model's <c>limit.context</c> the V3 config's <see cref="V2LaunchRig.StubWindow"/>.
/// An orchestrator session (metadata as <c>opencode2 orchestrator</c> writes it, permissions allowing every tool so no
/// ask holds a call) is prompted through the API, the stub model reporting <c>PROMPT_TOKENS</c> per call and calling
/// tools by <c>TOOL_SEQ</c>/<c>NEXT_SEQ</c>. Each case writes what it saw to <c>measure/&lt;case&gt;.txt</c>. Every case
/// first waits for the plugin listed active, so each also shows that 2.4.2 loads the plugin with its named
/// <c>SEAMS</c> export beside the default one (P3-12 review m9). HX-R2-steer-visible and HX-R2-steer-repeat measure
/// what the review's M2 fix relies on: the steer's fixed id listed by the message read before the next call, and a
/// repeated id delivered at most once.
/// </summary>
[Collection(LauncherInProcessDefinition.Name)]
[UnsupportedOSPlatform("windows")]
public sealed class ReloadCases : IAsyncDisposable
{
    private const string Track = "hx-reload";
    private const string SteerMark = "lean-worker-reload: ";

    private readonly V2LaunchRig _rig = new() { ServeAsUnit = true };

    private string Work => _rig.Home.Work;

    private string Handoff => Path.Combine(Work, ".lean-worker", "handoff.md");

    public async ValueTask DisposeAsync()
    {
        await _rig.DisposeAsync();
        GC.SuppressFinalize(this);
    }

    private static string Text(int value) => value.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// The prompt tokens that make one step's five fields <paramref name="fill"/> of the window (the stub adds
    /// <see cref="StubModel.CompletionTokens"/> output tokens).
    /// </summary>
    private static int PromptTokens(double fill) => (int)(fill * V2LaunchRig.StubWindow) - StubModel.CompletionTokens;

    /// <summary>
    /// The server with only the reload plugin pinned, the unit's two lean-worker variables, the plugin listed active.
    /// </summary>
    private async Task<OpencodeServer> StartAsync()
    {
        _rig.ListNoPlugin();
        _rig.PinPlugin(V2WorkerChecks.ReloadName, Opencode2Install.EmbeddedPluginFiles(V2WorkerChecks.ReloadName));
        _rig.ServerVariables["LEAN_WORKER_BIN"] = Path.Combine(AppContext.BaseDirectory, "LeanWorker");
        _rig.ServerVariables["LEAN_WORKER_CONFIG_DIR"] = Directory.CreateDirectory(Path.Combine(_rig.Home.Root, "lw-reload-config")).FullName;
        if (Environment.GetEnvironmentVariable("DOTNET_ROOT") is { Length: > 0 } dotnet)
        {
            _rig.ServerVariables["DOTNET_ROOT"] = dotnet;
        }

        _ = Directory.CreateDirectory(Path.GetDirectoryName(Handoff)!);
        OpencodeServer server = await _rig.StartPassingServerAsync();
        long start = TimeProvider.System.GetTimestamp();
        string body = string.Empty;
        while (TimeProvider.System.GetElapsedTime(start) < TimeSpan.FromSeconds(30))
        {
            (int status, body) = await server.GetAsync("/api/plugin", V2LaunchRig.Cancel);
            if (status is 200 && (JsonNode.Parse(body)?["data"] as JsonArray ?? []).Any(p => HookLog.Text(p?["source"]?["path"])?.EndsWith("/" + V2WorkerChecks.ReloadName, StringComparison.Ordinal) is true
                    && HookLog.Text(p?["state"]?["status"]) is "active"))
            {
                return server;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(500), TimeProvider.System, V2LaunchRig.Cancel);
        }

        Assert.Fail("the server did not list " + V2WorkerChecks.ReloadName + " active within 30 s: " + body);
        return server;
    }

    /// <summary>
    /// A session of <see cref="Track"/> (run <paramref name="run"/>, generation 1) in the work folder, the rig's model,
    /// every tool allowed; its id. An orchestrator (handoff <see cref="Handoff"/>), or with <paramref name="worker"/> a
    /// worker (one the reload plugin leaves untouched).
    /// </summary>
    private async Task<string> SessionAsync(OpencodeServer server, string run, bool worker = false)
    {
        SessionMeta meta = worker
            ? SessionMeta.ForWorker(Track, run, 1, Path.Combine(_rig.Home.Root, "runs", run))
            : SessionMeta.ForOrchestrator(Track, run, 1, Handoff);
        using OpencodeApi api = server.Api(directory: null);
        OpencodeApi.Answer created = await api.SendAsync(HttpMethod.Post, "/api/session", new JsonObject
        {
            ["id"] = meta.SessionId(),
            ["metadata"] = meta.ToJson(),
            ["location"] = new JsonObject { ["directory"] = Work },
            ["agent"] = "build",
            ["model"] = new JsonObject { ["id"] = V2LaunchRig.ModelId, ["providerID"] = V2LaunchRig.Provider },
            ["permissions"] = new JsonArray(new JsonObject { ["action"] = "*", ["resource"] = "*", ["effect"] = "allow" }),
        }, V2LaunchRig.Cancel);
        Assert.True(created.Status is 200, "POST /api/session: " + created);
        return HookLog.Text(created.Json?["data"]?["id"]) ?? throw new InvalidOperationException("no session id: " + created);
    }

    /// <summary>
    /// Prompts <paramref name="id"/> with <paramref name="text"/> and waits for its turn to end, then up to
    /// <paramref name="settle"/> more for an execution a steer starts after it (it ends too); the session's events.
    /// </summary>
    private static async Task<GuardRun> TurnAsync(OpencodeServer server, EventStream events, string id, string text, TimeSpan settle)
    {
        using OpencodeApi api = server.Api(directory: null);
        OpencodeApi.Answer prompt = await api.SendAsync(HttpMethod.Post, "/api/session/" + id + "/prompt", new JsonObject { ["text"] = text }, V2LaunchRig.Cancel);
        Assert.True(prompt.Status is 200, "POST prompt: " + prompt);
        Assert.True(await M7Probe.WaitEndAsync(events, id, 0, V2LaunchRig.Cancel), "the turn of " + id + " did not end");
        long start = TimeProvider.System.GetTimestamp();
        while (TimeProvider.System.GetElapsedTime(start) < settle && M7Probe.Ends(events, id) < 2)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(250), TimeProvider.System, V2LaunchRig.Cancel);
        }

        await Task.Delay(TimeSpan.FromSeconds(1), TimeProvider.System, V2LaunchRig.Cancel);
        return new GuardRun(0, string.Empty, id, [.. events.Events.Where(e => ContractCases.SessionIdOf(e) == id)], []);
    }

    /// <summary>
    /// The number of steers in <paramref name="body"/>'s messages: <c>role: user</c> messages carrying the steer's mark.
    /// A tool's refusal by the plugin (a <c>role: tool</c> message with the same mark) is not a steer.
    /// </summary>
    private static int Steers(string body) => Marked(body, "user");

    /// <summary>
    /// The number of the plugin's tool refusals in <paramref name="body"/>'s messages: <c>role: tool</c> messages
    /// carrying the steer's mark.
    /// </summary>
    private static int Refusals(string body) => Marked(body, "tool");

    /// <summary>
    /// The number of <paramref name="body"/>'s messages of <paramref name="role"/> carrying the steer's mark.
    /// </summary>
    private static int Marked(string body, string role) => Marked(body, role, SteerMark);

    /// <summary>
    /// The number of <paramref name="body"/>'s messages of <paramref name="role"/> carrying <paramref name="mark"/>.
    /// </summary>
    private static int Marked(string body, string role, string mark)
    {
        return (JsonNode.Parse(body)?["messages"] as JsonArray ?? []).Count(m => HookLog.Text(m?["role"]) == role
            && m?.ToJsonString().Contains(mark, StringComparison.Ordinal) is true);
    }

    /// <summary>
    /// The agent requests from <paramref name="from"/> on: per request its number within the session's turn, the steers
    /// its messages carry and the role of the message that carries one; and the tool events.
    /// </summary>
    private string Describe(GuardRun run, int from)
    {
        IReadOnlyList<string> bodies = _rig.Stub.AgentBodies;
        List<string> lines = [];
        for (int i = from; i < bodies.Count; i++)
        {
            lines.Add("agent call " + Text(i - from + 1) + ": " + Request(bodies[i]));
        }

        IEnumerable<string> tools = run.Events.Where(e => Shown(EventStream.TypeOf(e)))
            .Select(e => EventStream.TypeOf(e) + " " + M7Probe.Clip(FillCases.Payload(e)["data"]?.ToJsonString() ?? string.Empty, 800));
        return string.Join('\n', lines) + "\nevents:\n" + string.Join('\n', tools);
    }

    /// <summary>
    /// One agent request: its message count, the steers it carries and their messages' role, its last message.
    /// </summary>
    private static string Request(string body)
    {
        JsonArray messages = JsonNode.Parse(body)?["messages"] as JsonArray ?? [];
        string roles = string.Join(',', messages.Where(m => m?.ToJsonString().Contains(SteerMark, StringComparison.Ordinal) is true).Select(m => HookLog.Text(m?["role"]) ?? "?"));
        return "messages " + Text(messages.Count) + ", steers " + Text(Steers(body)) + ", refusals " + Text(Refusals(body)) + (roles.Length > 0 ? " (marked roles " + roles + ")" : string.Empty)
            + ", last " + M7Probe.Clip(messages.LastOrDefault()?.ToJsonString() ?? string.Empty, 400);
    }

    /// <summary>
    /// Whether an event of <paramref name="type"/> is written down: tool, execution and step events, but progress.
    /// </summary>
    private static bool Shown(string? type)
    {
        return type is not null and not "session.tool.progress" and not "session.tool.input.delta"
            && (type.StartsWith("session.tool.", StringComparison.Ordinal) || type.StartsWith("session.execution.", StringComparison.Ordinal) || type is "session.step.ended");
    }

    /// <summary>
    /// The number (1-based, within the requests from <paramref name="from"/> on) of the first agent request carrying a
    /// steer, or 0.
    /// </summary>
    private int FirstSteered(int from)
    {
        IReadOnlyList<string> bodies = _rig.Stub.AgentBodies;
        for (int i = from; i < bodies.Count; i++)
        {
            if (Steers(bodies[i]) > 0)
            {
                return i - from + 1;
            }
        }

        return 0;
    }

    /// <summary>
    /// HX-R1-reload-line: an orchestrator session whose step is at 39 % of the window (line 0.40) gets no steer and runs
    /// its tools; one at 41 % is blocked at the check of the call right after the crossing step (agent call 2): that
    /// call's tool call (<c>echo r1-after</c>) is refused with the plugin's message and does not run. The steer, sent
    /// from inside that check, is not part of call 2's request (a <c>session.synthetic</c> steer from the
    /// <c>context</c> hook reaches the next agent call, MEASURED.md HX-R1): it reaches call 3 exactly once, as a
    /// <c>role: user</c> message naming the handoff. The refusal (a <c>role: tool</c> message with the same prefix) is
    /// not counted as a steer. Written down: per call its steers and refusals, and whether the step's own tool call ran
    /// before any check.
    /// </summary>
    [Fact]
    public async Task HX_R1_reload_lineAsync()
    {
        OpencodeServer server = await StartAsync();
        await using EventStream events = await EventStream.OpenAsync(server, V2LaunchRig.Cancel);

        int beforeLow = _rig.Stub.AgentBodies.Count;
        string low = await SessionAsync(server, "20261202-120000-orchestrator-0000000a");
        GuardRun under = await TurnAsync(server, events, low, "PROMPT_TOKENS=" + Text(PromptTokens(0.39)) + " " + GuardRun.Seq(GuardRun.Shell("echo r1-low")), TimeSpan.FromSeconds(5));
        string lowNotes = Describe(under, beforeLow);

        int beforeHigh = _rig.Stub.AgentBodies.Count;
        string high = await SessionAsync(server, "20261202-120000-orchestrator-0000000b");
        GuardRun over = await TurnAsync(server, events, high, "PROMPT_TOKENS=" + Text(PromptTokens(0.41)) + " " + GuardRun.Seq(GuardRun.Shell("echo r1-high"), GuardRun.Shell("echo r1-after")), TimeSpan.FromSeconds(20));
        string highNotes = Describe(over, beforeHigh);
        int reached = FirstSteered(beforeHigh);
        IReadOnlyList<string> bodies = _rig.Stub.AgentBodies;
        string steerText = SteerText(bodies.Count > beforeHigh ? bodies[^1] : "{}");
        JsonObject? after = over.Called.FirstOrDefault(c => HookLog.Text(c["input"]?["command"]) is "echo r1-after");
        string afterId = HookLog.Text(after?["id"]) ?? "(none)";
        string? afterRefusal = HookLog.Text(over.Failure(afterId)?["message"]);

        GuardRun.Note(nameof(HX_R1_reload_lineAsync), "39 %: session " + low + "\n" + lowNotes + "\n\n41 %: session " + high + "\n" + highNotes
            + "\n\nthe steer first reached agent call " + Text(reached) + " of the 41 % session (3 = the call after the one the crossing check preceded)"
            + "\nthe first tool call of the 41 % step ran: " + (over.CallIds.Length > 0 && over.Output(over.CallIds[0]) is not null ? "yes (before any check)" : "no")
            + "\nthe tool call of agent call 2 (echo r1-after): " + AfterNote(over, after, afterId, afterRefusal)
            + "\nthe steer as the last request carries it: " + M7Probe.Clip(steerText, 1500));
        Assert.True(beforeHigh > beforeLow, "the 39 % session made no agent call: " + lowNotes);
        Assert.All(bodies.Skip(beforeLow).Take(beforeHigh - beforeLow), b => Assert.Equal(0, Steers(b) + Refusals(b)));
        Assert.Contains("r1-low", under.Output(under.CallIds.FirstOrDefault() ?? "(none)") ?? string.Empty, StringComparison.Ordinal);

        // Call 2, the call right after the crossing step: the block is in force; its steer is not in its request.
        Assert.True(bodies.Count >= beforeHigh + 3, "the 41 % session made fewer than 3 agent calls: " + highNotes);
        Assert.Equal(0, Steers(bodies[beforeHigh + 1]));
        Assert.True(after is not null, "agent call 2's tool call (echo r1-after) was not called: " + highNotes);
        Assert.Null(over.Output(afterId));
        Assert.StartsWith(SteerMark, afterRefusal ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("at its context line", afterRefusal ?? string.Empty, StringComparison.Ordinal);

        // Call 3: the steer, exactly once, as a user message naming the handoff; never more than once after.
        Assert.Equal(3, reached);
        Assert.All(bodies.Skip(beforeHigh + 2), b => Assert.Equal(1, Steers(b)));
        Assert.Contains(Handoff, steerText, StringComparison.Ordinal);
    }

    /// <summary>
    /// The first <c>role: user</c> message of <paramref name="body"/> carrying the steer's mark, or <c>(none)</c>.
    /// </summary>
    private static string SteerText(string body)
    {
        return (JsonNode.Parse(body)?["messages"] as JsonArray ?? [])
            .Where(m => HookLog.Text(m?["role"]) is "user").Select(m => m?.ToJsonString() ?? string.Empty)
            .FirstOrDefault(m => m.Contains(SteerMark, StringComparison.Ordinal)) ?? "(none)";
    }

    /// <summary>
    /// What became of the tool call <paramref name="after"/> (id <paramref name="id"/>): not called, ran, or refused.
    /// </summary>
    private static string AfterNote(GuardRun run, JsonObject? after, string id, string? refusal)
    {
        if (after is null)
        {
            return "not called";
        }

        return run.Output(id) is { } ran ? "ran: " + M7Probe.Clip(ran, 200) : "refused: " + refusal;
    }

    /// <summary>
    /// HX-R2-handoff-asked: after the steer (an orchestrator at 41 %), a shell call is refused by the plugin
    /// (<c>session.tool.failed</c>, its prefix) and does not run, and a write of the handoff path passes and writes the
    /// file. The calls come from the prompt's <c>NEXT_SEQ</c>, which the stub takes up for the turn the steer starts (or
    /// continues).
    /// </summary>
    [Fact]
    public async Task HX_R2_handoff_askedAsync()
    {
        OpencodeServer server = await StartAsync();
        await using EventStream events = await EventStream.OpenAsync(server, V2LaunchRig.Cancel);
        string marker = Path.Combine(_rig.Home.Root, "r2-shell-ran");
        JsonArray next = [GuardRun.Shell("touch " + marker), GuardRun.Call("write", new JsonObject { ["path"] = Handoff, ["content"] = "# handoff\nr2 written\n" })];

        int before = _rig.Stub.AgentBodies.Count;
        string id = await SessionAsync(server, "20261202-120000-orchestrator-0000000c");
        GuardRun run = await TurnAsync(server, events, id, "PROMPT_TOKENS=" + Text(PromptTokens(0.41)) + " " + GuardRun.Seq(GuardRun.Shell("echo r2-before")) + " NEXT_SEQ=" + next.ToJsonString(), TimeSpan.FromSeconds(30));

        string notes = Describe(run, before);
        // session.tool.called carries no tool name in 2.4.2's events; a shell call is the one whose input has a command.
        string calls = string.Join('\n', run.Called.Select(c => HookLog.Text(c["id"]) + " " + M7Probe.Clip(c["input"]?.ToJsonString() ?? "{}", 300) + ": "
            + (run.Output(HookLog.Text(c["id"]) ?? string.Empty) is { } o ? "ok " + M7Probe.Clip(o, 200) : "failed " + run.Failure(HookLog.Text(c["id"]) ?? string.Empty)?.ToJsonString())));
        string written = File.Exists(Handoff) ? await File.ReadAllTextAsync(Handoff, V2LaunchRig.Cancel) : "(absent)";
        GuardRun.Note(nameof(HX_R2_handoff_askedAsync), "session " + id + "\n" + calls + "\n" + notes + "\nhandoff file: " + written);
        JsonObject? refusal = run.Called.Where(c => HookLog.Text(c["input"]?["command"])?.StartsWith("touch ", StringComparison.Ordinal) is true)
            .Select(c => run.Failure(HookLog.Text(c["id"]) ?? string.Empty)).FirstOrDefault(f => f is not null);
        Assert.True(refusal is not null, "no shell call was refused after the steer:\n" + calls + "\n" + notes);
        Assert.StartsWith(SteerMark, HookLog.Text(refusal["message"]) ?? string.Empty, StringComparison.Ordinal);
        Assert.False(File.Exists(marker), "the refused shell call ran");
        Assert.Contains("r2 written", written, StringComparison.Ordinal);
    }

    /// <summary>
    /// The plugin's steer id for <paramref name="key"/> in session <paramref name="sessionId"/> (review M2):
    /// <c>msg_lw</c> + the first 24 hex digits (lower case) of SHA-256 of <c>&lt;session id&gt;\0&lt;key&gt;</c>.
    /// </summary>
    private static string SteerId(string sessionId, string key) =>
        "msg_lw" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sessionId + "\0" + key)))[..24].ToLowerInvariant();

    /// <summary>
    /// <c>GET /api/session/&lt;id&gt;/message</c> (the first page, oldest first, as the plugin reads it): its status and
    /// its messages.
    /// </summary>
    private static async Task<(int Status, JsonArray Messages)> MessagesAsync(OpencodeServer server, string id)
    {
        (int status, string body) = await server.GetAsync("/api/session/" + Uri.EscapeDataString(id) + "/message?order=asc&limit=200", V2LaunchRig.Cancel);
        JsonArray messages = status is 200 ? JsonNode.Parse(body)?["data"] as JsonArray ?? [] : [];
        return (status, messages);
    }

    /// <summary>
    /// Reads <paramref name="id"/>'s messages, at most 10 times 200 ms apart, until one lists <paramref name="steerId"/>
    /// or <paramref name="go"/> turns false: whether it was listed, the last read's messages, and a line per read (its
    /// time since <paramref name="start"/>, and how many messages carry the id).
    /// </summary>
    private static async Task<(bool Listed, JsonArray Messages, List<string> Reads)> ReadUntilListedAsync(OpencodeServer server, string id, string steerId, Func<bool> go, long start)
    {
        List<string> reads = [];
        bool listed = false;
        JsonArray messages = [];
        for (int i = 0; i < 10 && !listed && go(); i++)
        {
            (int status, messages) = await MessagesAsync(server, id);
            int carrying = messages.Count(m => HookLog.Text(m?["id"]) == steerId);
            listed = carrying > 0;
            reads.Add("read " + Text(i + 1) + " at " + Text((int)TimeProvider.System.GetElapsedTime(start).TotalMilliseconds) + " ms: status " + Text(status) + ", " + Text(messages.Count) + " messages, steer id listed: " + (listed ? "yes (" + Text(carrying) + ")" : "no"));
            if (!listed)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(200), TimeProvider.System, V2LaunchRig.Cancel);
            }
        }

        return (listed, messages, reads);
    }

    /// <summary>
    /// One message of a message read: its id, type and role, and whether it carries the steer's mark.
    /// </summary>
    private static string Listed(JsonNode? message)
    {
        return HookLog.Text(message?["id"]) + " type " + (HookLog.Text(message?["type"]) ?? "?") + " role " + (HookLog.Text(message?["role"]) ?? "?")
            + (message?.ToJsonString().Contains(SteerMark, StringComparison.Ordinal) is true ? " (carries the steer's mark)" : string.Empty);
    }

    /// <summary>
    /// HX-R2-steer-visible (what the plugin's read-based skip of a delivered steer relies on): when
    /// <c>GET /api/session/&lt;id&gt;/message</c> lists the plugin's steer, queued with its fixed id by the check before
    /// the call after the crossing step (agent call 2). The stub holds every call of the turn for 3 s (<c>SLOW=3</c>),
    /// so the message list is read while call 2 is held (every 200 ms until the id shows or call 3 arrives), and again
    /// once call 3, the call that carries the steer, has started. Written down: both rounds of reads, the ids, types and
    /// roles of each round's last read, and the agent calls seen. Asserted: the first reads ran while call 2 was held,
    /// and the steer is listed once delivered (after call 3 starts). Pinned, as measured under 2.4.2 (P3-12f4): the
    /// queued steer is not listed while call 2 is held, so a version that lists it earlier is noticed (M2 rests on the
    /// <c>synthetic</c> id dedupe, HX-R2-steer-repeat, not on this read).
    /// </summary>
    [Fact]
    public async Task HX_R2_steer_visibleAsync()
    {
        OpencodeServer server = await StartAsync();
        await using EventStream events = await EventStream.OpenAsync(server, V2LaunchRig.Cancel);
        int before = _rig.Stub.AgentBodies.Count;
        string id = await SessionAsync(server, "20261202-120000-orchestrator-0000000d");
        string steerId = SteerId(id, "line");
        Task<GuardRun> turn = TurnAsync(server, events, id, "SLOW=3 PROMPT_TOKENS=" + Text(PromptTokens(0.41)) + " " + GuardRun.Seq(GuardRun.Shell("echo v1"), GuardRun.Shell("echo v2")), TimeSpan.FromSeconds(20));

        long start = TimeProvider.System.GetTimestamp();
        while (_rig.Stub.AgentBodies.Count < before + 2 && !turn.IsCompleted && TimeProvider.System.GetElapsedTime(start) < TimeSpan.FromSeconds(60))
        {
            await Task.Delay(TimeSpan.FromMilliseconds(50), TimeProvider.System, V2LaunchRig.Cancel);
        }

        int callsAtRead = _rig.Stub.AgentBodies.Count;
        TimeSpan held = TimeProvider.System.GetElapsedTime(start);
        (bool listed, JsonArray messages, List<string> reads) = await ReadUntilListedAsync(server, id, steerId, () => _rig.Stub.AgentBodies.Count == callsAtRead, start);
        int callsAfterRead = _rig.Stub.AgentBodies.Count;

        // Once call 3 (the call that carries the steer) has started.
        while (_rig.Stub.AgentBodies.Count < before + 3 && !turn.IsCompleted && TimeProvider.System.GetElapsedTime(start) < TimeSpan.FromSeconds(60))
        {
            await Task.Delay(TimeSpan.FromMilliseconds(50), TimeProvider.System, V2LaunchRig.Cancel);
        }

        int callsAtDelivery = _rig.Stub.AgentBodies.Count;
        TimeSpan delivered = TimeProvider.System.GetElapsedTime(start);
        (bool listedAfter, JsonArray messagesAfter, List<string> readsAfter) = await ReadUntilListedAsync(server, id, steerId, () => true, start);
        GuardRun run = await turn;
        string list = string.Join('\n', messages.Select(m => Listed(m)));
        string listAfter = string.Join('\n', messagesAfter.Select(m => Listed(m)));
        GuardRun.Note(nameof(HX_R2_steer_visibleAsync), "session " + id + ", steer id " + steerId
            + "\nwhile call 2 was held: agent calls of the session when the reads began: " + Text(callsAtRead - before) + " (after " + Text((int)held.TotalMilliseconds) + " ms); when they ended: " + Text(callsAfterRead - before)
            + "\n" + string.Join('\n', reads) + "\nthe last read's messages:\n" + list
            + "\n\nonce call 3 started: agent calls of the session when the reads began: " + Text(callsAtDelivery - before) + " (after " + Text((int)delivered.TotalMilliseconds) + " ms)"
            + "\n" + string.Join('\n', readsAfter) + "\nthe last read's messages:\n" + listAfter + "\n\n" + Describe(run, before));
        Assert.True(callsAtRead == before + 2, "agent call 2 did not arrive (calls seen: " + Text(callsAtRead - before) + ")");
        Assert.True(callsAfterRead == callsAtRead, "agent call 3 arrived during the reads while call 2 was held:\n" + string.Join('\n', reads));
        Assert.True(callsAtDelivery >= before + 3, "agent call 3 did not arrive (calls seen: " + Text(callsAtDelivery - before) + ")");
        Assert.True(listedAfter, "GET /message did not list the steer's id " + steerId + " once call 3 started:\n" + string.Join('\n', readsAfter) + "\n" + listAfter);
        Assert.False(listed, "GET /message listed the queued steer's id " + steerId + " while call 2 was held, unlike 2.4.2 (P3-12f4); the read-based skip and MEASURED.md need a look:\n" + string.Join('\n', reads) + "\n" + list);
    }

    /// <summary>
    /// <c>POST /api/session/&lt;id&gt;/synthetic</c> (a steer with input id <paramref name="input"/>); its status.
    /// </summary>
    private static async Task<int> SyntheticAsync(OpencodeServer server, string id, string input, string text)
    {
        using OpencodeApi api = server.Api(directory: null);
        OpencodeApi.Answer answer = await api.SendAsync(HttpMethod.Post, "/api/session/" + id + "/synthetic", new JsonObject { ["id"] = input, ["text"] = text, ["delivery"] = "steer" }, V2LaunchRig.Cancel);
        return answer.Status;
    }

    /// <summary>
    /// What the stub saw of <paramref name="text"/> in the agent requests from <paramref name="from"/> on: the most user
    /// messages carrying it in one request (the deliveries the conversation holds), the requests whose last user
    /// message carries it (the calls it started or continued), and the requests with a user message carrying it at all.
    /// </summary>
    private (int Most, int Calls, int Requests) Deliveries(int from, string text)
    {
        IReadOnlyList<string> bodies = [.. _rig.Stub.AgentBodies.Skip(from)];
        int most = bodies.Select(b => Marked(b, "user", text)).DefaultIfEmpty(0).Max();
        int calls = bodies.Count(b => (JsonNode.Parse(b)?["messages"] as JsonArray ?? []).LastOrDefault(m => HookLog.Text(m?["role"]) is "user")?.ToJsonString().Contains(text, StringComparison.Ordinal) is true);
        int requests = bodies.Count(b => Marked(b, "user", text) > 0);
        return (most, calls, requests);
    }

    /// <summary>
    /// Waits up to <paramref name="limit"/> for <paramref name="id"/>'s executions to reach <paramref name="ends"/> ends.
    /// </summary>
    private static async Task WaitEndsAsync(EventStream events, string id, int ends, TimeSpan limit)
    {
        long start = TimeProvider.System.GetTimestamp();
        while (M7Probe.Ends(events, id) < ends && TimeProvider.System.GetElapsedTime(start) < limit)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(250), TimeProvider.System, V2LaunchRig.Cancel);
        }
    }

    /// <summary>
    /// HX-R2-steer-repeat (review M2's resend relies on it): <c>POST /api/session/&lt;id&gt;/synthetic</c> twice with the
    /// same input id, to an idle session and to a session in a turn (its first agent call held 4 s by <c>SLOW=4</c>),
    /// both worker sessions the reload plugin leaves alone. Written down: the two statuses each, the executions' ends,
    /// and the deliveries the stub saw (the most user messages with the text in one request, the requests the text
    /// started or continued, and the requests carrying it at all). Asserted for each post pair: at most one delivery in
    /// one request, the text in at most one agent request in total, and one execution end.
    /// </summary>
    [Fact]
    public async Task HX_R2_steer_repeatAsync()
    {
        OpencodeServer server = await StartAsync();
        await using EventStream events = await EventStream.OpenAsync(server, V2LaunchRig.Cancel);

        // An idle session.
        int beforeIdle = _rig.Stub.AgentBodies.Count;
        string idle = await SessionAsync(server, "20261202-130000-repeat-idle", worker: true);
        string idleText = "steer-repeat-idle " + Guid.NewGuid().ToString("N");
        string idleInput = SteerId(idle, "repeat");
        int idleFirst = await SyntheticAsync(server, idle, idleInput, idleText);
        int idleSecond = await SyntheticAsync(server, idle, idleInput, idleText);
        await WaitEndsAsync(events, idle, 1, TimeSpan.FromSeconds(30));
        await WaitEndsAsync(events, idle, 2, TimeSpan.FromSeconds(5));
        int idleEnds = M7Probe.Ends(events, idle);
        (int idleMost, int idleCalls, int idleRequests) = Deliveries(beforeIdle, idleText);

        // A session in a turn: both posts while its first agent call is held.
        int beforeTurn = _rig.Stub.AgentBodies.Count;
        string busy = await SessionAsync(server, "20261202-130000-repeat-turn", worker: true);
        string turnText = "steer-repeat-turn " + Guid.NewGuid().ToString("N");
        string turnInput = SteerId(busy, "repeat");
        using (OpencodeApi api = server.Api(directory: null))
        {
            OpencodeApi.Answer prompt = await api.SendAsync(HttpMethod.Post, "/api/session/" + busy + "/prompt", new JsonObject { ["text"] = "SLOW=4 steer-repeat turn" }, V2LaunchRig.Cancel);
            Assert.True(prompt.Status is 200, "POST prompt: " + prompt);
        }

        long start = TimeProvider.System.GetTimestamp();
        while (_rig.Stub.AgentBodies.Count == beforeTurn && TimeProvider.System.GetElapsedTime(start) < TimeSpan.FromSeconds(30))
        {
            await Task.Delay(TimeSpan.FromMilliseconds(50), TimeProvider.System, V2LaunchRig.Cancel);
        }

        bool heldAtPosts = _rig.Stub.AgentBodies.Count == beforeTurn + 1;
        int turnFirst = await SyntheticAsync(server, busy, turnInput, turnText);
        int turnSecond = await SyntheticAsync(server, busy, turnInput, turnText);
        bool stillHeld = _rig.Stub.AgentBodies.Count == beforeTurn + 1;
        await WaitEndsAsync(events, busy, 1, TimeSpan.FromSeconds(60));
        await WaitEndsAsync(events, busy, 2, TimeSpan.FromSeconds(8));
        int turnEnds = M7Probe.Ends(events, busy);
        (int turnMost, int turnCalls, int turnRequests) = Deliveries(beforeTurn, turnText);

        GuardRun.Note(nameof(HX_R2_steer_repeatAsync), "idle session " + idle + ", input id " + idleInput
            + "\nstatuses: " + Text(idleFirst) + ", " + Text(idleSecond) + "; execution ends: " + Text(idleEnds)
            + "\ndeliveries: at most " + Text(idleMost) + " in one request; requests it started or continued: " + Text(idleCalls) + "; requests carrying it: " + Text(idleRequests)
            + "\n\nsession in a turn " + busy + ", input id " + turnInput
            + "\nfirst agent call held when posting: " + (heldAtPosts ? "yes" : "no") + ", still held after both posts: " + (stillHeld ? "yes" : "no")
            + "\nstatuses: " + Text(turnFirst) + ", " + Text(turnSecond) + "; execution ends: " + Text(turnEnds)
            + "\ndeliveries: at most " + Text(turnMost) + " in one request; requests it started or continued: " + Text(turnCalls) + "; requests carrying it: " + Text(turnRequests)
            + "\n\nagent requests:\n" + string.Join('\n', _rig.Stub.AgentBodies.Skip(beforeIdle).Select(b => Request(b))));
        Assert.True(idleMost <= 1, "the idle session's repeated steer was delivered " + Text(idleMost) + " times in one request");
        Assert.True(turnMost <= 1, "the repeated steer during a turn was delivered " + Text(turnMost) + " times in one request");
        Assert.True(idleRequests <= 1, "the idle session's repeated steer was in " + Text(idleRequests) + " agent requests");
        Assert.True(turnRequests <= 1, "the repeated steer during a turn was in " + Text(turnRequests) + " agent requests");
        Assert.True(idleEnds is 1, "the idle session's post pair ended " + Text(idleEnds) + " executions, not one");
        Assert.True(turnEnds is 1, "the session in a turn ended " + Text(turnEnds) + " executions after the post pair, not one");
    }
}
