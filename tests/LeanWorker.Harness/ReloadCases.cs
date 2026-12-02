using System.Globalization;
using System.Runtime.Versioning;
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
/// tools by <c>TOOL_SEQ</c>/<c>NEXT_SEQ</c>. Each case writes what it saw to <c>measure/&lt;case&gt;.txt</c>.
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
    /// An orchestrator session of <see cref="Track"/> (run <paramref name="run"/>, generation 1, handoff
    /// <see cref="Handoff"/>) in the work folder, the rig's model, every tool allowed; its id.
    /// </summary>
    private async Task<string> OrchestratorAsync(OpencodeServer server, string run)
    {
        SessionMeta meta = SessionMeta.ForOrchestrator(Track, run, 1, Handoff);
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
    private static int Marked(string body, string role)
    {
        return (JsonNode.Parse(body)?["messages"] as JsonArray ?? []).Count(m => HookLog.Text(m?["role"]) == role
            && m?.ToJsonString().Contains(SteerMark, StringComparison.Ordinal) is true);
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
        string low = await OrchestratorAsync(server, "20261202-120000-orchestrator-0000000a");
        GuardRun under = await TurnAsync(server, events, low, "PROMPT_TOKENS=" + Text(PromptTokens(0.39)) + " " + GuardRun.Seq(GuardRun.Shell("echo r1-low")), TimeSpan.FromSeconds(5));
        string lowNotes = Describe(under, beforeLow);

        int beforeHigh = _rig.Stub.AgentBodies.Count;
        string high = await OrchestratorAsync(server, "20261202-120000-orchestrator-0000000b");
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
        string id = await OrchestratorAsync(server, "20261202-120000-orchestrator-0000000c");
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
}
