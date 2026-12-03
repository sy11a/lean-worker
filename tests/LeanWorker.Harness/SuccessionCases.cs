using System.Globalization;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Harness;

/// <summary>
/// P3-13 (spec R3, R4, R5; #279; the change report's open route 1): the reload plugin's succession under the real 2.4.2
/// server. The rig is <see cref="OrchestratorGuardCases"/>' (the guard and the reload plugin pinned and listed active, the
/// unit's lean-worker variables, served as the unit serves it). Sessions are made through the API with the metadata
/// <c>opencode2 orchestrator</c> writes, every tool allowed; the stub model reports <c>PROMPT_TOKENS</c> per call and calls tools
/// by <c>TOOL_SEQ</c>/<c>NEXT_SEQ</c>. The plugin's clocks are its own (drive every 15 s, scan after 10 s then every
/// 60 s, R4's 10 minutes: <c>FAILURE_WAIT_MS</c> is a constant with no environment knob, so only causes that need no
/// wait are driven here). Each case writes what it saw, with the plugin's log lines, to <c>measure/&lt;case&gt;.txt</c>.
/// </summary>
[Collection(LauncherInProcessDefinition.Name)]
[UnsupportedOSPlatform("windows")]
public sealed class SuccessionCases : IAsyncDisposable
{
    private const string Track = "hx-succession";
    private const string Mark = "lean-worker-reload: ";

    private static readonly TimeSpan _drive = TimeSpan.FromSeconds(120);

    private readonly V2LaunchRig _rig = new() { ServeAsUnit = true };

    private string Work => _rig.Home.Work;

    private string Handoff => Path.Combine(Work, ".lean-worker", "handoff.md");

    public async ValueTask DisposeAsync()
    {
        await _rig.DisposeAsync();
        GC.SuppressFinalize(this);
    }

    private static CancellationToken Cancel => V2LaunchRig.Cancel;

    private static string Text(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static int PromptTokens(double fill) => (int)(fill * V2LaunchRig.StubWindow) - StubModel.CompletionTokens;

    /// <summary>
    /// The server with the guard and the reload plugin pinned (and <paramref name="compaction"/> as the config's
    /// <c>compaction.buffer</c> when given), both listed active.
    /// </summary>
    private async Task<OpencodeServer> StartAsync(string? compaction = null)
    {
        _rig.Compaction = compaction;
        ReloadPin.Pin(_rig);
        _ = Directory.CreateDirectory(Path.GetDirectoryName(Handoff)!);
        OpencodeServer server = await _rig.StartPassingServerAsync();
        await ReloadPin.WaitActiveAsync(server, V2WorkerChecks.GuardName);
        await ReloadPin.WaitActiveAsync(server);
        return server;
    }

    /// <summary>
    /// The plugin's successor id of run <paramref name="run"/> of <paramref name="track"/>: <c>ses_lw</c> + 24 hex of
    /// SHA-256 of <c>&lt;track&gt;/&lt;run&gt;#2</c>, which is <see cref="SessionMeta.SessionId(string, string)"/> of the
    /// run <c>&lt;run&gt;#2</c>.
    /// </summary>
    private static string SuccessorId(string track, string run) => SessionMeta.SessionId(track, run + "#2");

    /// <summary>
    /// The plugin's steer id for <paramref name="key"/> in <paramref name="sessionId"/> (as <see cref="ReloadCases"/>).
    /// </summary>
    private static string SteerId(string sessionId, string key) =>
        "msg_lw" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sessionId + "\0" + key)))[..24].ToLowerInvariant();

    /// <summary>
    /// Creates the generation-1 orchestrator session of run <paramref name="run"/> of <paramref name="track"/> (handoff
    /// <see cref="Handoff"/>) in the work folder, the rig's model, every tool allowed; its id.
    /// </summary>
    private async Task<string> OrchestratorAsync(OpencodeServer server, string run, string track = Track)
    {
        SessionMeta meta = SessionMeta.ForOrchestrator(track, run, 1, Handoff);
        string id = await CreateAsync(server, meta.SessionId(), meta.ToJson());
        return id;
    }

    private async Task<string> CreateAsync(OpencodeServer server, string id, JsonObject metadata)
    {
        using OpencodeApi api = server.Api(directory: null);
        OpencodeApi.Answer created = await api.SendAsync(HttpMethod.Post, "/api/session", new JsonObject
        {
            ["id"] = id,
            ["metadata"] = metadata,
            ["location"] = new JsonObject { ["directory"] = Work },
            ["agent"] = "build",
            ["model"] = new JsonObject { ["id"] = V2LaunchRig.ModelId, ["providerID"] = V2LaunchRig.Provider },
            ["permissions"] = new JsonArray(new JsonObject { ["action"] = "*", ["resource"] = "*", ["effect"] = "allow" }),
        }, Cancel);
        Assert.True(created.Status is 200, "POST /api/session: " + created);
        return HookLog.Text(created.Json?["data"]?["id"]) ?? throw new InvalidOperationException("no session id: " + created);
    }

    /// <summary>
    /// Prompts <paramref name="id"/> with <paramref name="text"/>, waits for its turn to end, then up to
    /// <paramref name="settle"/> more for an execution a steer starts (as <see cref="ReloadCases"/>).
    /// </summary>
    private static async Task<GuardRun> TurnAsync(OpencodeServer server, EventStream events, string id, string text, TimeSpan settle)
    {
        using OpencodeApi api = server.Api(directory: null);
        OpencodeApi.Answer prompt = await api.SendAsync(HttpMethod.Post, "/api/session/" + id + "/prompt", new JsonObject { ["text"] = text }, Cancel);
        Assert.True(prompt.Status is 200, "POST prompt: " + prompt);
        Assert.True(await M7Probe.WaitEndAsync(events, id, 0, Cancel), "the turn of " + id + " did not end");
        long start = TimeProvider.System.GetTimestamp();
        while (TimeProvider.System.GetElapsedTime(start) < settle && M7Probe.Ends(events, id) < 2)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(250), TimeProvider.System, Cancel);
        }

        await Task.Delay(TimeSpan.FromSeconds(1), TimeProvider.System, Cancel);
        return new GuardRun(0, string.Empty, id, [.. events.Events.Where(e => ContractCases.SessionIdOf(e) == id)], []);
    }

    /// <summary>
    /// A turn past the line (41 %) whose step after the line steer writes the handoff (as HX-277-orchestrator-guarded-pass):
    /// the R3 trigger by the tool hook, then the turn's end.
    /// </summary>
    private async Task<GuardRun> HandoffTurnAsync(OpencodeServer server, EventStream events, string id, string content)
    {
        JsonArray next = [GuardRun.Call("write", new JsonObject { ["path"] = Handoff, ["content"] = content })];
        GuardRun turn = await TurnAsync(server, events, id, "PROMPT_TOKENS=" + Text(PromptTokens(0.41)) + " " + GuardRun.Seq(GuardRun.Shell("echo r3-before"))
            + " NEXT_SEQ=" + next.ToJsonString(), TimeSpan.FromSeconds(30));
        return turn;
    }

    /// <summary>
    /// <c>GET /api/session/&lt;id&gt;</c>: its <c>data</c>, or null when the status is not 200.
    /// </summary>
    private static async Task<JsonNode?> SessionOfAsync(OpencodeServer server, string id)
    {
        (int status, string body) = await server.GetAsync("/api/session/" + Uri.EscapeDataString(id), Cancel);
        return status is 200 ? JsonNode.Parse(body)?["data"] : null;
    }

    /// <summary>
    /// <c>GET /api/session/&lt;id&gt;/message</c> (the first page, oldest first, as the plugin reads it).
    /// </summary>
    private static async Task<JsonArray> MessagesAsync(OpencodeServer server, string id)
    {
        (int status, string body) = await server.GetAsync("/api/session/" + Uri.EscapeDataString(id) + "/message?order=asc&limit=200", Cancel);
        return status is 200 ? JsonNode.Parse(body)?["data"] as JsonArray ?? [] : [];
    }

    /// <summary>
    /// Whether <paramref name="session"/> shows <paramref name="what"/>: <c>"archived"</c> (a <c>time.archived</c>) or
    /// <c>"reloadFailed"</c> (an object in its metadata).
    /// </summary>
    private static bool Shows(JsonNode? session, string what) =>
        what is "archived" ? Archived(session) : session?["metadata"]?["reloadFailed"] is JsonObject;

    /// <summary>
    /// Reads <paramref name="id"/> every second until it <see cref="Shows"/> <paramref name="what"/> or
    /// <paramref name="limit"/> has passed; whether it does, and the last read.
    /// </summary>
    private static async Task<(bool Held, JsonNode? Session)> SessionUntilAsync(OpencodeServer server, string id, string what, TimeSpan limit)
    {
        long start = TimeProvider.System.GetTimestamp();
        (int status, string body) = await server.GetAsync("/api/session/" + Uri.EscapeDataString(id), Cancel);
        while (!(status is 200 && Shows(JsonNode.Parse(body)?["data"], what)) && TimeProvider.System.GetElapsedTime(start) < limit)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), TimeProvider.System, Cancel);
            (status, body) = await server.GetAsync("/api/session/" + Uri.EscapeDataString(id), Cancel);
        }

        JsonNode? session = status is 200 ? JsonNode.Parse(body)?["data"] : null;
        return (Shows(session, what), session);
    }

    /// <summary>
    /// Reads <paramref name="id"/>'s messages every second until their JSON holds <paramref name="text"/> or
    /// <paramref name="limit"/> has passed; whether it does.
    /// </summary>
    private static async Task<bool> MessagesUntilAsync(OpencodeServer server, string id, string text, TimeSpan limit)
    {
        long start = TimeProvider.System.GetTimestamp();
        string path = "/api/session/" + Uri.EscapeDataString(id) + "/message?order=asc&limit=200";
        (_, string body) = await server.GetAsync(path, Cancel);
        while (!body.Contains(text, StringComparison.Ordinal) && TimeProvider.System.GetElapsedTime(start) < limit)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), TimeProvider.System, Cancel);
            (_, body) = await server.GetAsync(path, Cancel);
        }

        return body.Contains(text, StringComparison.Ordinal);
    }

    /// <summary>
    /// Waits until the server's output has a plugin line for <paramref name="id"/> containing <paramref name="part"/>, or
    /// <paramref name="limit"/> has passed; whether it has.
    /// </summary>
    private static async Task<bool> LineUntilAsync(OpencodeServer server, string id, string part, TimeSpan limit)
    {
        long start = TimeProvider.System.GetTimestamp();
        while (!PluginLines(server, id).Any(l => l.Contains(part, StringComparison.Ordinal)) && TimeProvider.System.GetElapsedTime(start) < limit)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), TimeProvider.System, Cancel);
        }

        return PluginLines(server, id).Any(l => l.Contains(part, StringComparison.Ordinal));
    }

    private static string Json(JsonNode? node) => node?.ToJsonString() ?? "(none)";

    /// <summary>
    /// The stub requests from <paramref name="from"/> on that carry the plugin's line steer text.
    /// </summary>
    private int LineSteers(int from) => _rig.Stub.AgentBodies.Skip(from).Count(b => b.Contains(Mark + "This session's context is at", StringComparison.Ordinal));

    private static bool Archived(JsonNode? session) => session?["time"]?["archived"] is JsonValue;

    /// <summary>
    /// The plugin's log lines in the server's output that name <paramref name="ids"/> (all of them when none is given).
    /// </summary>
    private static string[] PluginLines(OpencodeServer server, params string[] ids)
    {
        IEnumerable<string> lines = server.Output.Split('\n').Where(l => l.Contains(Mark, StringComparison.Ordinal));
        return [.. lines.Where(l => ids.Length is 0 || ids.Any(i => l.Contains(i, StringComparison.Ordinal)))];
    }

    /// <summary>
    /// The messages of <paramref name="id"/> in short: per message its id, type, finish, outcome and its tool parts'
    /// name and status (the shapes R3's read-side trigger assumes: a tool part and an <c>idle</c> message).
    /// </summary>
    private static async Task<string> ShapesAsync(OpencodeServer server, string id)
    {
        JsonArray messages = await MessagesAsync(server, id);
        return string.Join('\n', messages.Select(m => HookLog.Text(m?["id"]) + " type=" + HookLog.Text(m?["type"]) + " finish=" + HookLog.Text(m?["finish"])
            + " outcome=" + HookLog.Text(m?["outcome"]) + " keys=" + string.Join(',', (m as JsonObject)?.Select(p => p.Key) ?? [])
            + " parts=" + M7Probe.Clip((m?["parts"] ?? m?["content"])?.ToJsonString() ?? "-", 400)));
    }

    /// <summary>
    /// HX-R3-succession: an orchestrator past its line (41 %) writes its handoff after the line steer and its turn ends;
    /// within 120 s the plugin creates the successor (the fixed id, generation 2, the predecessor named), prompts it with
    /// the succession steer (listed in its messages, the stub's request carrying the text), its first step finishes, and
    /// the predecessor is archived. Written down: the plugin's lines, both sessions, the predecessor's message shapes
    /// (the tool part and the idle message the read-side trigger assumes), and the successor's model (the plugin's create
    /// gives none).
    /// </summary>
    [Fact]
    public async Task HX_R3_successionAsync()
    {
        OpencodeServer server = await StartAsync();
        await using EventStream events = await EventStream.OpenAsync(server, Cancel);
        const string run = "20261203-010000-orchestrator-000013a1";
        string predecessor = await OrchestratorAsync(server, run);
        string successor = SuccessorId(Track, run);
        int before = _rig.Stub.AgentBodies.Count;

        GuardRun turn = await HandoffTurnAsync(server, events, predecessor, "# handoff\nr3 written\n");
        (bool archived, _) = await SessionUntilAsync(server, predecessor, "archived", _drive);

        JsonNode? next = await SessionOfAsync(server, successor);
        string handoff = File.Exists(Handoff) ? await File.ReadAllTextAsync(Handoff, Cancel) : "(absent)";
        JsonArray nextMessages = await MessagesAsync(server, successor);
        string prompt = SteerId(successor, "succession");
        bool carried = _rig.Stub.AgentBodies.Skip(before).Any(b => b.Contains("continues the work of orchestrator session " + predecessor, StringComparison.Ordinal));
        string seen = "predecessor " + predecessor + ", successor " + successor + "\nhandoff: " + handoff
            + "\nturn calls: " + Text(turn.CallIds.Length) + "\npredecessor archived within " + Text((int)_drive.TotalSeconds) + " s: " + archived
            + "\nsuccessor: " + M7Probe.Clip(next?.ToJsonString() ?? "(404)", 2000) + "\nsuccession steer " + prompt + " listed: "
            + nextMessages.Any(m => HookLog.Text(m?["id"]) == prompt) + "; carried by a stub request: " + carried
            + "\nsuccessor messages:\n" + await ShapesAsync(server, successor) + "\npredecessor messages:\n" + await ShapesAsync(server, predecessor)
            + "\nplugin lines:\n" + string.Join('\n', PluginLines(server, predecessor, successor));
        GuardRun.Note(nameof(HX_R3_successionAsync), seen);

        Assert.True(next is not null, "no successor at " + successor + ":\n" + seen);
        JsonNode? meta = next["metadata"];
        Assert.Equal((2, predecessor, "orchestrator", Track, run, Handoff), (meta?["generation"]?.GetValue<int>(), HookLog.Text(meta?["predecessor"]),
            HookLog.Text(meta?["role"]), HookLog.Text(meta?["track"]), HookLog.Text(meta?["run"]), HookLog.Text(meta?["handoff"])));
        Assert.True(nextMessages.Any(m => HookLog.Text(m?["id"]) == prompt), "the succession steer is not listed in the successor:\n" + seen);
        Assert.True(carried, "no stub request carried the succession steer:\n" + seen);
        Assert.True(archived, "the predecessor was not archived:\n" + seen);
        Assert.Contains(PluginLines(server, predecessor), l => l.Contains("took over (R3)", StringComparison.Ordinal));
    }

    /// <summary>
    /// HX-R4-reload-failures, cause <c>successor-create</c> (the one the rig drives without the 10 minutes): a session
    /// that is not the predecessor's successor already holds the successor's id; the first drive at the line decides R4:
    /// the predecessor's metadata gets <c>reloadFailed {at, cause: "successor-create"}</c> (the rest kept), it is unblocked
    /// (a later shell call runs, no line steer again), and no second session is created. <c>no-handoff</c> and
    /// <c>successor-first-step</c> wait <c>FAILURE_WAIT_MS</c> (10 min, a constant, no environment knob): not driven here
    /// (their decisions are covered through the seams in ReloadPluginTests); a first step that fails at once (an
    /// <c>idle</c> outcome failed) would need a model error the stub gives no marker for.
    /// </summary>
    [Fact]
    public async Task HX_R4_reload_failuresAsync()
    {
        OpencodeServer server = await StartAsync();
        await using EventStream events = await EventStream.OpenAsync(server, Cancel);
        const string run = "20261203-010000-orchestrator-000013b1";
        string successor = SuccessorId(Track, run);
        // A session at the successor's id whose metadata is another run's (not this predecessor's successor).
        _ = await CreateAsync(server, successor, SessionMeta.ForOrchestrator(Track, "20261203-010000-orchestrator-000013b9", 1, Handoff).ToJson());
        string predecessor = await OrchestratorAsync(server, run);

        GuardRun turn = await TurnAsync(server, events, predecessor, "PROMPT_TOKENS=" + Text(PromptTokens(0.41)) + " " + GuardRun.Seq(GuardRun.Shell("echo r4-before")), TimeSpan.FromSeconds(30));
        (bool decided, JsonNode? read) = await SessionUntilAsync(server, predecessor, "reloadFailed", _drive);
        JsonNode? failed = read?["metadata"]?["reloadFailed"];

        string marker = Path.Combine(_rig.Home.Root, "r4-after-failure-ran");
        int bodies = _rig.Stub.AgentBodies.Count;
        GuardRun after = await TurnAsync(server, events, predecessor, "PROMPT_TOKENS=" + Text(PromptTokens(0.42)) + " " + GuardRun.Seq(GuardRun.Shell("touch " + marker)), TimeSpan.FromSeconds(10));
        JsonNode? meta = (await SessionOfAsync(server, predecessor))?["metadata"];
        int steers = LineSteers(bodies);
        string seen = "predecessor " + predecessor + ", wrong session at " + successor + "\nfirst turn calls " + Text(turn.CallIds.Length)
            + "\nreloadFailed within " + Text((int)_drive.TotalSeconds) + " s: " + decided + " " + Json(failed)
            + "\nmetadata after: " + Json(meta) + "\nshell after the failure: " + (File.Exists(marker) ? "ran" : "did not run") + " (" + Text(after.CallIds.Length) + " calls)"
            + "\nrequests after the failure naming the plugin's steer: " + Text(steers)
            + "\nno-handoff, successor-first-step: not driven (FAILURE_WAIT_MS 10 min, a constant, no environment knob)"
            + "\nplugin lines:\n" + string.Join('\n', PluginLines(server, predecessor, successor));
        GuardRun.Note(nameof(HX_R4_reload_failuresAsync), seen);

        Assert.True(decided, "no reloadFailed in the predecessor's metadata:\n" + seen);
        Assert.Equal("successor-create", HookLog.Text(failed?["cause"]));
        Assert.True(DateTimeOffset.TryParse(HookLog.Text(failed?["at"]), CultureInfo.InvariantCulture, DateTimeStyles.None, out _), "reloadFailed.at is not a time:\n" + seen);
        Assert.Equal((Track, run, 1), (HookLog.Text(meta?["track"]), HookLog.Text(meta?["run"]), meta?["generation"]?.GetValue<int>()));
        Assert.True(File.Exists(marker), "the shell call after the failure did not run (still held at the line):\n" + seen);
        Assert.False(Archived(await SessionOfAsync(server, predecessor)), "the predecessor was archived after R4:\n" + seen);
    }

    /// <summary>
    /// HX-R5-compaction-backstop: the config's <c>compaction.buffer</c> as <c>opencode2 install</c> computes it for the
    /// shipped line (0.40: <c>"55%"</c>, native compaction at 45 %); a handoff already on disk; one step at 50 % (past the
    /// line and the compaction start). Expected: native compaction starts, the plugin's compaction hook sets the handoff as
    /// the summary, and the session's messages hold the handoff's text. Written down: every stub request of the turn (so
    /// whether 2.4.2 made a model call for the summary or skipped it), the compaction events and messages.
    /// </summary>
    [Fact]
    public async Task HX_R5_compaction_backstopAsync()
    {
        string buffer = CompactionBuffer.For(ContextLine.Load(new ConfigDir(Path.Combine(_rig.Home.Root, "lw-reload-config")))).Value;
        OpencodeServer server = await StartAsync(buffer);
        await using EventStream events = await EventStream.OpenAsync(server, Cancel);
        const string text = "# handoff\nr5-handoff-marker: the summary is this file\n";
        await File.WriteAllTextAsync(Handoff, text, Cancel);
        string id = await OrchestratorAsync(server, "20261203-010000-orchestrator-000013c1");
        int before = _rig.Stub.AgentBodies.Count;

        GuardRun turn = await TurnAsync(server, events, id, "PROMPT_TOKENS=" + Text(PromptTokens(0.50)) + " " + GuardRun.Seq(GuardRun.Shell("echo r5-a"), GuardRun.Shell("echo r5-b")), TimeSpan.FromSeconds(30));
        bool hooked = await LineUntilAsync(server, id, "compaction:", TimeSpan.FromSeconds(30));

        string config = await File.ReadAllTextAsync(_rig.Home.ConfigFile, Cancel);
        JsonArray messages = await MessagesAsync(server, id);
        bool held = messages.Any(m => m?.ToJsonString().Contains("r5-handoff-marker", StringComparison.Ordinal) is true);
        string[] requests = [.. _rig.Stub.AgentBodies.Skip(before)];
        IEnumerable<string> compactions = turn.Events.Select(e => EventStream.TypeOf(e)).OfType<string>().Where(t => t.Contains("compact", StringComparison.OrdinalIgnoreCase));
        string seen = "buffer " + buffer + "; config: " + config + "\ncompaction hook line within 30 s: " + hooked
            + "\ncompaction events: " + string.Join(", ", compactions) + "\nhandoff text in the messages: " + held
            + "\nstub requests in the turn: " + Text(requests.Length) + "\n" + string.Join('\n', requests.Select((b, i) => "request " + Text(i + 1)
                + ": carries the handoff text " + b.Contains("r5-handoff-marker", StringComparison.Ordinal) + ", last " + M7Probe.Clip((JsonNode.Parse(b)?["messages"] as JsonArray)?.LastOrDefault()?.ToJsonString() ?? string.Empty, 600)))
            + "\nmessages:\n" + await ShapesAsync(server, id) + "\nplugin lines:\n" + string.Join('\n', PluginLines(server, id));
        GuardRun.Note(nameof(HX_R5_compaction_backstopAsync), seen);

        Assert.Contains("\"compaction\":{\"buffer\":\"" + buffer + "\"}", config, StringComparison.Ordinal);
        Assert.True(hooked, "the plugin's compaction hook did not run (no native compaction above the line?):\n" + seen);
        Assert.True(held, "the session's messages do not hold the handoff as the summary:\n" + seen);
    }

    /// <summary>
    /// HX-279-steer-at-turn-end: the crossing step (41 %) is the turn's last call, so no check runs after it and no line
    /// steer is sent in the turn. The plugin's drive (its timer, or the scan's probe of an idle session) finds the turn
    /// ended without the steer listed and posts it with its fixed id; to the idle session it starts one call. Expected
    /// within 120 s: the line steer listed once in the session's messages and carried by a stub request.
    /// </summary>
    [Fact]
    public async Task HX_279_steer_at_turn_endAsync()
    {
        OpencodeServer server = await StartAsync();
        await using EventStream events = await EventStream.OpenAsync(server, Cancel);
        string id = await OrchestratorAsync(server, "20261203-010000-orchestrator-000013d1");
        string steer = SteerId(id, "line");
        int before = _rig.Stub.AgentBodies.Count;

        GuardRun turn = await TurnAsync(server, events, id, "PROMPT_TOKENS=" + Text(PromptTokens(0.41)) + " the crossing step is the last", TimeSpan.FromSeconds(3));
        int inTurn = _rig.Stub.AgentBodies.Count - before;
        bool listed = await MessagesUntilAsync(server, id, "\"" + steer + "\"", _drive);
        await Task.Delay(TimeSpan.FromSeconds(5), TimeProvider.System, Cancel);

        int copies = (await MessagesAsync(server, id)).Count(m => HookLog.Text(m?["id"]) == steer);
        int carried = LineSteers(before);
        string seen = "session " + id + ", line steer " + steer + "\nstub requests in the turn: " + Text(inTurn) + " (" + Text(turn.CallIds.Length) + " tool calls)"
            + "\nlisted within " + Text((int)_drive.TotalSeconds) + " s: " + listed + " (" + Text(copies) + " times); stub requests carrying the plugin's text: " + Text(carried)
            + "\nmessages:\n" + await ShapesAsync(server, id) + "\nplugin lines:\n" + string.Join('\n', PluginLines(server, id));
        GuardRun.Note(nameof(HX_279_steer_at_turn_endAsync), seen);

        Assert.True(listed, "the line steer was never delivered after the turn ended:\n" + seen);
        Assert.True(copies is 1, "the line steer is listed " + Text(copies) + " times:\n" + seen);
        Assert.True(carried >= 1, "no stub request carried the line steer:\n" + seen);
    }

    /// <summary>
    /// HX-R3-reload-realm (the change report's route 1): with the plugins loaded, a probe module is dropped into the global
    /// plugin folder (HX-M7-plugin-load r2: a new file there sets up every plugin again) and the reload plugin's entry is
    /// rewritten unchanged (r1: a rewritten file is evaluated again). The probe logs, when evaluated and at each setup,
    /// whether the reload plugin's <c>Symbol.for("lean-worker-reload.drives")</c> key is on its <c>globalThis</c> and a
    /// setup count it keeps under its own registered symbol. Then a session crosses its line: the plugin's "at its line"
    /// lines for it, the steers each request carries and the refusals show whether an old instance's hooks still fire
    /// beside the new one's. Asserted: only that the probe ran (the reload was triggered).
    /// </summary>
    [Fact]
    public async Task HX_R3_reload_realmAsync()
    {
        // The global plugin folder exists (empty) when the server starts, as in HX-M7-plugin-load's hot-reload run.
        string folder = Path.Combine(Path.GetDirectoryName(_rig.Home.ConfigFile)!, "plugins");
        _ = Directory.CreateDirectory(folder);
        OpencodeServer server = await StartAsync();
        await using EventStream events = await EventStream.OpenAsync(server, Cancel);
        string log = Path.Combine(_rig.Home.Root, "realm-probe.log");
        await File.WriteAllTextAsync(Path.Combine(folder, "hx-realm-probe.js"), RealmProbe(log), Cancel);
        await Task.Delay(TimeSpan.FromSeconds(8), TimeProvider.System, Cancel);
        (_, string afterAdd) = await server.GetAsync("/api/plugin", Cancel);
        string entry = Path.Combine(V2GuardSetup.Folder(_rig.Home.Home, V2WorkerChecks.ReloadName), "index.ts");
        await File.WriteAllBytesAsync(entry, await File.ReadAllBytesAsync(entry, Cancel), Cancel);
        File.SetLastWriteTimeUtc(entry, DateTime.UtcNow);
        await Task.Delay(TimeSpan.FromSeconds(8), TimeProvider.System, Cancel);
        (_, string afterTouch) = await server.GetAsync("/api/plugin", Cancel);

        string id = await OrchestratorAsync(server, "20261203-010000-orchestrator-000013e1");
        int before = _rig.Stub.AgentBodies.Count;
        GuardRun turn = await TurnAsync(server, events, id, "PROMPT_TOKENS=" + Text(PromptTokens(0.41)) + " " + GuardRun.Seq(GuardRun.Shell("echo realm-a"))
            + " NEXT_SEQ=" + new JsonArray(GuardRun.Shell("echo realm-b")).ToJsonString(), TimeSpan.FromSeconds(20));

        string probe = File.Exists(log) ? await File.ReadAllTextAsync(log, Cancel) : "(no probe log)";
        string[] lines = PluginLines(server, id);
        string seen = "probe log:\n" + probe + "\n/api/plugin after the probe was added: " + M7Probe.Clip(Reload(afterAdd), 1500)
            + "\n/api/plugin after index.ts was rewritten: " + M7Probe.Clip(Reload(afterTouch), 1500)
            + "\nsession " + id + ": 'at its line' lines " + Text(lines.Count(l => l.Contains("at its line", StringComparison.Ordinal)))
            + ", 'steer ... sent' lines " + Text(lines.Count(l => l.Contains("(line) sent", StringComparison.Ordinal)))
            + "\nrequests: " + string.Join("; ", _rig.Stub.AgentBodies.Skip(before).Select((b, i) => Text(i + 1) + ": marks " + Text(Count(b, Mark))))
            + "\ntool calls: " + Text(turn.CallIds.Length) + ", refused: " + Text(turn.CallIds.Count(c => turn.Failure(c) is not null))
            + "\nplugin lines:\n" + string.Join('\n', lines) + "\nall plugin lines:\n" + M7Probe.Clip(string.Join('\n', PluginLines(server)), 6000);
        GuardRun.Note(nameof(HX_R3_reload_realmAsync), seen);

        Assert.True(File.Exists(log), "the probe module was never evaluated (no reload was triggered):\n" + seen);
    }

    private static int Count(string text, string part)
    {
        int count = 0;
        for (int at = text.IndexOf(part, StringComparison.Ordinal); at >= 0; at = text.IndexOf(part, at + part.Length, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
    }

    /// <summary>
    /// The reload plugin's and the probe's entries of a <c>/api/plugin</c> body.
    /// </summary>
    private static string Reload(string body)
    {
        IEnumerable<JsonNode?> items = JsonNode.Parse(body)?["data"] as JsonArray ?? [];
        return string.Join("; ", items.Where(p => p?.ToJsonString() is { } s && (s.Contains(V2WorkerChecks.ReloadName, StringComparison.Ordinal) || s.Contains("hx-realm", StringComparison.Ordinal)))
            .Select(p => p?.ToJsonString()));
    }

    /// <summary>
    /// A plugin module (the HX-M7-plugin-load probe's shape) that appends to <paramref name="log"/> when it is evaluated
    /// and at each setup: the reload plugin's drives key on its <c>globalThis</c> and its own setup count.
    /// </summary>
    private static string RealmProbe(string log)
    {
        return string.Join('\n', [
            "// HX-R3-reload-realm probe (P3-13): whether the reload plugin's globalThis key is seen here. Measurement only.",
            "import { appendFileSync } from \"node:fs\";",
            "const log = (s) => { try { appendFileSync(" + JsonValue.Create(log).ToJsonString() + ", s + \"\\n\"); } catch (e) { } };",
            "const drives = () => { const d = globalThis[Symbol.for(\"lean-worker-reload.drives\")]; return d === undefined ? \"absent\" : d instanceof Map ? \"a Map of \" + d.size : typeof d; };",
            "log(\"evaluated \" + import.meta.url + \" drives=\" + drives());",
            "export default {",
            "  id: \"hx-realm-probe\",",
            "  setup: async () => { const k = Symbol.for(\"hx-realm.setups\"); globalThis[k] = (globalThis[k] ?? 0) + 1; log(\"setup \" + globalThis[k] + \" drives=\" + drives()); },",
            "};",
            string.Empty,
        ]);
    }

    /// <summary>
    /// HX-K5-wake-succession re-run against the plugin's succession (not the API-made one of <see cref="WakeCases"/>): an
    /// orchestrator of the launcher's track goes through R3 (its handoff written past the line, the plugin's successor,
    /// the predecessor archived); then a worker run's wake goes to the successor, once, and not to the archived
    /// predecessor. The held variants of WakeCases (the lookup held, the post answered) need its private handler and
    /// a succession at a chosen moment, which the plugin's 15 s drive does not give: not re-run.
    /// </summary>
    [Fact]
    public async Task HX_K5_wake_succession_pluginAsync()
    {
        OpencodeServer server = await StartAsync();
        await using EventStream events = await EventStream.OpenAsync(server, Cancel);
        const string run = "20261203-010000-orchestrator-000013f1";
        string predecessor = await OrchestratorAsync(server, run, V2LaunchRig.Track);
        string successor = SuccessorId(V2LaunchRig.Track, run);
        _ = await HandoffTurnAsync(server, events, predecessor, "# handoff\nk5 written\n");
        (bool archived, _) = await SessionUntilAsync(server, predecessor, "archived", _drive);
        Assert.True(archived, "the plugin's succession did not end:\n" + string.Join('\n', PluginLines(server, predecessor, successor)));

        (int code, string runDir) = await _rig.RunAsync("say hi");

        string marker = "lean-worker run " + Path.GetFileName(runDir) + " (track " + V2LaunchRig.Track + ") ended: ";
        bool reached = await MessagesUntilAsync(server, successor, marker, TimeSpan.FromSeconds(30));
        await Task.Delay(TimeSpan.FromSeconds(3), TimeProvider.System, Cancel);
        bool toPredecessor = (await MessagesAsync(server, predecessor)).ToJsonString().Contains(marker, StringComparison.Ordinal);
        int turns = _rig.Stub.AgentBodies.Count(b => b.Contains(marker, StringComparison.Ordinal));
        string seen = "predecessor " + predecessor + ", successor " + successor + "\nexit " + Text(code) + ", wake in the successor: " + reached
            + ", in the predecessor: " + toPredecessor + ", turns " + Text(turns) + "\nlauncher log:\n" + V2LaunchRig.LauncherLog(runDir)
            + "\nplugin lines:\n" + string.Join('\n', PluginLines(server, predecessor, successor));
        GuardRun.Note(nameof(HX_K5_wake_succession_pluginAsync), seen);

        Assert.True(code is 0, seen);
        Assert.True(reached, "the wake did not reach the plugin's successor:\n" + seen);
        Assert.False(toPredecessor, "the archived predecessor got the wake:\n" + seen);
        Assert.True(turns is 1, seen);
        await _rig.FinishAsync();
    }
}
