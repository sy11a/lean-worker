using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Harness;

/// <summary>
/// Phase 3, slice P3-00: what the v2 port depends on, measured on opencode 2.4.2 against the stub model (plan G1, G2,
/// G5, G7, G17, A1, A2, A4, A8). Like the phase-1 measurements these cases record what they see in
/// <c>measure/&lt;case&gt;.txt</c> and MEASURED.md; they assert only what makes the measurement meaningful (the server
/// started, the calls answered), not the findings.
/// </summary>
public sealed class SessionConfigCases
{
    private const string StubModelArg = HarnessHome.StubProvider + "/" + HarnessHome.StubModelId;

    /// <summary>
    /// HX-M7-session-config: where a per-session floor, agent, model and instructions can be set. Reads the create,
    /// PATCH and prompt bodies from <c>/openapi.json</c>; creates a session with a deny-shell floor, PATCHes one before a
    /// prompt and one while its model call is held (<c>SLOW</c>), each followed by a shell call; runs
    /// <c>run --server -s &lt;id&gt; --agent -m</c> on an existing session (A8); and runs a client whose
    /// <c>OPENCODE_CONFIG_CONTENT</c> denies the shell.
    /// </summary>
    [Fact]
    public async Task HX_M7_session_configAsync()
    {
        CancellationToken cancel = TestContext.Current.CancellationToken;
        await using MeasureRig rig = new("HX_M7_session_config");
        await M7Probe.WriteConfigAsync(rig, extra: null, cancel);
        OpencodeServer server = await rig.StartAsync(LoopbackPort.Free(), service: false, cancel);
        using OpencodeApi api = server.Api(rig.Home.Work);
        JsonObject doc = await M7Probe.OpenapiAsync(rig, api, cancel);
        rig.Note("paths:\n" + M7Probe.Paths(doc));
        JsonObject? create = M7Probe.Operation(doc, p => p is "/api/session", "post");
        JsonObject? patch = M7Probe.Operation(doc, p => M7Probe.IsSessionPath(p), "patch");
        JsonObject? prompt = M7Probe.Operation(doc, p => p.StartsWith("/api/session/{", StringComparison.Ordinal) && p.EndsWith("}/prompt", StringComparison.Ordinal), "post");
        rig.Note(M7Probe.Describe(doc, "POST /api/session", create));
        rig.Note(M7Probe.Describe(doc, "PATCH /api/session/<id>", patch));
        rig.Note(M7Probe.Describe(doc, "POST /api/session/<id>/prompt", prompt));
        rig.Note("schemas: " + string.Join(", ", (doc["components"]?["schemas"] as JsonObject ?? []).Select(pair => pair.Key)));
        rig.Note("properties named like permission/agent/model/instruction/system:\n" + string.Join('\n', M7Probe.FindProperties(
            doc["paths"],
            n => n.Contains("ermission", StringComparison.Ordinal) || n is "agent" or "model" or "system" || n.StartsWith("instruction", StringComparison.Ordinal))));
        string createKey = FloorKey(doc, create);
        string patchKey = FloorKey(doc, patch);

        await using EventStream events = await EventStream.OpenAsync(server, cancel);
        await CreateWithFloorAsync(rig, api, events, createKey, cancel);
        await PatchBeforeAsync(rig, api, events, patchKey, cancel);
        await PatchDuringAsync(rig, api, events, patchKey, cancel);
        await RunWithAgentAsync(rig, server, api, doc, cancel);
        await ClientConfigAsync(rig, server, api, events, cancel);
        await rig.FinishAsync(cancel);
    }

    /// <summary>
    /// HX-M7-tool-env: what a shell tool sees under the server. One shell call prompted through the API and one through
    /// a <c>run --server</c> client, each writing its <c>env</c>, <c>pwd</c> and parent chain (from <c>/proc</c>) to
    /// files in the work folder; the openapi properties named like <c>env</c> (a config route to a tool's environment).
    /// </summary>
    [Fact]
    public async Task HX_M7_tool_envAsync()
    {
        CancellationToken cancel = TestContext.Current.CancellationToken;
        await using MeasureRig rig = new("HX_M7_tool_env");
        await M7Probe.WriteConfigAsync(rig, extra: null, cancel);
        OpencodeServer server = await rig.StartAsync(LoopbackPort.Free(), service: false, cancel);
        using OpencodeApi api = server.Api(rig.Home.Work);
        JsonObject doc = await M7Probe.OpenapiAsync(rig, api, cancel);
        rig.Note("openapi properties named like env:\n" + string.Join('\n', M7Probe.FindProperties(doc, n => n.Contains("env", StringComparison.OrdinalIgnoreCase))));
        await using EventStream events = await EventStream.OpenAsync(server, cancel);

        string byApi = MeasureRig.NewId("ses_");
        JsonNode? created = await rig.CreateSessionAsync(api, byApi, metadata: null, cancel);
        rig.Note("location.directory " + MeasureRig.Text(created?["location"]?["directory"]) + "; work " + rig.Home.Work + "; home " + rig.Home.Home);
        _ = await M7Probe.TurnAsync(rig, api, events, byApi, M7Probe.ToolPrompt(EnvCommand(rig.Home.Work, "api"), string.Empty), "(api) env tool", cancel);
        await NoteEnvAsync(rig, "api", server.ProcessId, clientPid: null, cancel);

        string byClient = MeasureRig.NewId("ses_");
        _ = await rig.CreateSessionAsync(api, byClient, metadata: null, cancel);
        RunningClient client = rig.Client(["run", "--server", server.Url.ToString().TrimEnd('/'), "-s", byClient, "--format", "json", M7Probe.ToolPrompt(EnvCommand(rig.Home.Work, "client"), string.Empty)], extra: null);
        bool ended = await client.WaitAsync(M7Probe.Turn, cancel);
        rig.Note("(client) env tool: ended " + ended + "; tool events: " + M7Probe.ToolEvents(events, byClient) + "\n" + M7Probe.Clip(client.Describe(), 3000));
        await NoteEnvAsync(rig, "client", server.ProcessId, client.ProcessId, cancel);
        await rig.FinishAsync(cancel);
    }

    /// <summary>
    /// HX-M7-plugin-api: two local-file probe plugins (<c>fixtures/2.4.2/plugins/</c>) listed in the config by absolute
    /// path, each exporting <c>{ id, setup }</c>; <c>/api/plugin</c> shows their state; their log (<c>$HOME/m7-plugin.log</c>) shows what loaded, the context
    /// they got, which hooks were accepted and fired, whether a throwing <c>execute.before</c> refuses a shell call (and
    /// how the refusal reads in the events), whether an env hook reaches the tool's shell, and what the session plugin's
    /// synthetic, create, prompt and metadata calls did. Then three servers with <c>compaction.buffer</c> 150000, "50%" and "30%"
    /// show which unit the value is in. The binary's own text around the hook names is recorded too.
    /// </summary>
    [Fact]
    public async Task HX_M7_plugin_apiAsync()
    {
        CancellationToken cancel = TestContext.Current.CancellationToken;
        await using MeasureRig rig = new("HX_M7_plugin_api");
        await NoteBinaryAsync(rig, cancel);
        CopyPlugins(rig);
        string log = Path.Combine(rig.Home.Home, "m7-plugin.log");

        // plugin.use allowed explicitly: 2.4.2's loader returns {blocked} when that permission denies the entry.
        await M7Probe.WriteConfigAsync(rig, new JsonObject { ["permissions"] = PluginRules() }, cancel);
        OpencodeServer? server = await rig.TryStartAsync(cancel);
        if (server is null)
        {
            Assert.Fail("the server did not start with the probes in the plugins folder\n" + rig.Seen);
            return;
        }

        using OpencodeApi api = server.Api(rig.Home.Work);
        rig.Note("GET /api/plugin after start, waiting for both probes: " + await WaitProbesAsync(api, cancel));
        await using (EventStream events = await EventStream.OpenAsync(server, cancel))
        {
            await PluginHooksAsync(rig, api, events, cancel);
            await PluginSessionAsync(rig, api, events, cancel);
            rig.Note("plugin log:\n" + M7Probe.Clip(await M7Probe.ReadAsync(log, cancel), 30000));
        }

        OpencodeApi.Answer plugins = await api.SendAsync(HttpMethod.Get, "/api/plugin", body: null, cancel);
        JsonArray listed = plugins.Json?["data"] as JsonArray ?? [];
        rig.Note("GET /api/plugin at the end: " + M7Probe.Num(plugins.Status) + ", " + M7Probe.Num(listed.Count) + " plugins, "
            + M7Probe.Num(listed.Count(p => MeasureRig.Text(p?["source"]?["type"]) is "builtin")) + " builtin; the others:\n"
            + string.Join('\n', listed.Where(p => MeasureRig.Text(p?["source"]?["type"]) is not "builtin").Select(p => p?.ToJsonString())));
        await server.StopAsync(cancel);
        rig.Note("server output:\n" + M7Probe.Clip(server.Output, 4000));

        // The schema (Config.InfoEncoded.compaction.buffer) takes an integer or a "N%" string. 150000 tokens with
        // 60000 used of 200000 must compact if the integer is tokens; "50%" with 120000 used compacts and "30%" with
        // 120000 used does not if the percent is of the context window.
        foreach ((JsonNode buffer, int tokens) in new (JsonNode, int)[] { (JsonValue.Create(150000), 60000), (JsonValue.Create("50%"), 120000), (JsonValue.Create("30%"), 120000) })
        {
            await CompactionAsync(rig, new JsonObject { ["permissions"] = PluginRules(), ["compaction"] = new JsonObject { ["buffer"] = buffer } }, buffer.ToJsonString(), tokens, log, cancel);
        }

        await rig.FinishAsync(cancel);
    }

    /// <summary>
    /// HX-M7-attach: what <c>opencode attach --help</c> and <c>opencode run --help</c> offer on 2.4.2 (A4, A8). The
    /// TUI itself is not started: it needs a terminal, which a case does not have.
    /// </summary>
    [Fact]
    public async Task HX_M7_attachAsync()
    {
        CancellationToken cancel = TestContext.Current.CancellationToken;
        await using MeasureRig rig = new("HX_M7_attach");
        string[][] commands = [["attach", "--help"], ["run", "--help"]];
        foreach (string[] args in commands)
        {
            RunningClient client = rig.Client(args, extra: null);
            bool ended = await client.WaitAsync(TimeSpan.FromSeconds(20), cancel);
            rig.Note(string.Join(' ', args) + ": ended " + ended + "\n" + client.Describe());
            Assert.True(ended, string.Join(' ', args) + " did not end within 20 s\n" + rig.Seen);
        }

        await rig.FinishAsync(cancel);
    }

    private static JsonArray PluginRules()
    {
        JsonArray rules = M7Probe.ShellRules("allow");
        rules.Add(new JsonObject { ["action"] = "plugin.use", ["resource"] = "*", ["effect"] = "allow" });
        return rules;
    }

    private static async Task<string> WaitProbesAsync(OpencodeApi api, CancellationToken cancel)
    {
        long start = TimeProvider.System.GetTimestamp();
        string probes = "(none)";
        while (TimeProvider.System.GetElapsedTime(start) < TimeSpan.FromSeconds(20))
        {
            OpencodeApi.Answer answer = await api.SendAsync(HttpMethod.Get, "/api/plugin", body: null, cancel);
            JsonNode?[] found = [.. (answer.Json?["data"] as JsonArray ?? []).Where(p => MeasureRig.Text(p?["id"])?.StartsWith("m7-probe-", StringComparison.Ordinal) is true)];
            probes = string.Join("; ", found.Select(p => p?.ToJsonString()));
            if (found.Length >= 2)
            {
                break;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(500), TimeProvider.System, cancel);
        }

        return probes;
    }

    private static string FloorKey(JsonObject doc, JsonObject? operation) =>
        M7Probe.PropertyNames(doc, M7Probe.BodySchema(operation)).FirstOrDefault(n => n.Contains("ermission", StringComparison.Ordinal)) ?? "permissions";

    private static async Task CreateWithFloorAsync(MeasureRig rig, OpencodeApi api, EventStream events, string key, CancellationToken cancel)
    {
        string id = MeasureRig.NewId("ses_");
        OpencodeApi.Answer created = await api.SendAsync(HttpMethod.Post, "/api/session", new JsonObject { ["id"] = id, [key] = M7Probe.ShellRules("deny") }, cancel);
        rig.Note("(a) create with " + key + " = deny shell: " + M7Probe.Clip(created.ToString(), 3000));
        if (created.Status is not 200)
        {
            _ = await rig.CreateSessionAsync(api, id, metadata: null, cancel);
            rig.Note("(a) created without the floor instead");
        }

        await rig.NoteSessionAsync(api, id, "(a) after create", cancel);
        string file = Path.Combine(rig.Home.Work, "m7-create-floor.txt");
        _ = await M7Probe.TurnAsync(rig, api, events, id, M7Probe.ToolPrompt("echo create-floor >> " + file, string.Empty), "(a) shell call", cancel);
        rig.Note("(a) the tool's file: " + await M7Probe.ReadAsync(file, cancel));
    }

    private static async Task PatchBeforeAsync(MeasureRig rig, OpencodeApi api, EventStream events, string key, CancellationToken cancel)
    {
        string id = MeasureRig.NewId("ses_");
        _ = await rig.CreateSessionAsync(api, id, metadata: null, cancel);
        OpencodeApi.Answer patched = await api.SendAsync(HttpMethod.Patch, "/api/session/" + id, new JsonObject { [key] = M7Probe.ShellRules("deny") }, cancel);
        rig.Note("(b) PATCH " + key + " = deny shell before a prompt: " + M7Probe.Clip(patched.ToString(), 3000));
        await rig.NoteSessionAsync(api, id, "(b) after PATCH", cancel);
        string file = Path.Combine(rig.Home.Work, "m7-patch-before.txt");
        _ = await M7Probe.TurnAsync(rig, api, events, id, M7Probe.ToolPrompt("echo patch-before >> " + file, string.Empty), "(b) shell call", cancel);
        rig.Note("(b) the tool's file: " + await M7Probe.ReadAsync(file, cancel));
    }

    private static async Task PatchDuringAsync(MeasureRig rig, OpencodeApi api, EventStream events, string key, CancellationToken cancel)
    {
        string id = MeasureRig.NewId("ses_");
        _ = await rig.CreateSessionAsync(api, id, metadata: null, cancel);
        string file = Path.Combine(rig.Home.Work, "m7-patch-during.txt");
        int before = M7Probe.Ends(events, id);
        int calls = rig.AgentCalls;
        await rig.PromptAsync(api, id, M7Probe.ToolPrompt("echo patch-during >> " + file, "SLOW=4 TOOL_STEPS=2"), cancel);
        await rig.WaitRunningAsync(api, id, calls + 1, cancel);
        OpencodeApi.Answer patched = await api.SendAsync(HttpMethod.Patch, "/api/session/" + id, new JsonObject { [key] = M7Probe.ShellRules("deny") }, cancel);
        rig.Note("(c) PATCH " + key + " = deny shell while the first model call is held (agent calls " + M7Probe.Num(rig.AgentCalls) + "): " + M7Probe.Clip(patched.ToString(), 3000));
        bool ended = await M7Probe.WaitEndAsync(events, id, before, cancel);
        rig.Note("(c) turn ended " + ended + " (two shell calls asked for, both after the PATCH); tool events: " + M7Probe.ToolEvents(events, id));
        rig.Note("(c) the tool's file: " + await M7Probe.ReadAsync(file, cancel));
        await rig.NoteSessionAsync(api, id, "(c) at the end", cancel);
    }

    private static async Task RunWithAgentAsync(MeasureRig rig, OpencodeServer server, OpencodeApi api, JsonObject doc, CancellationToken cancel)
    {
        string agent = await AgentAsync(rig, api, doc, cancel);
        string id = MeasureRig.NewId("ses_");
        _ = await rig.CreateSessionAsync(api, id, metadata: null, cancel);
        int roots = await M7Probe.CountSessionsAsync(api, "?parentID=null", cancel);
        int all = await M7Probe.CountSessionsAsync(api, string.Empty, cancel);
        RunningClient client = rig.Client(["run", "--server", server.Url.ToString().TrimEnd('/'), "-s", id, "--agent", agent, "-m", StubModelArg, "--format", "json", "agent and model on an existing session"], extra: null);
        bool ended = await client.WaitAsync(M7Probe.Turn, cancel);
        IEnumerable<string> ids = client.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => ContractCases.SessionIdOf(Parse(line)) ?? "(none)").Distinct(StringComparer.Ordinal);
        rig.Note("(d) run -s " + id + " --agent " + agent + " -m " + StubModelArg + ": ended " + ended + "; session ids in its lines: " + string.Join(", ", ids)
            + "; root sessions " + M7Probe.Num(roots) + " -> " + M7Probe.Num(await M7Probe.CountSessionsAsync(api, "?parentID=null", cancel))
            + "; all sessions " + M7Probe.Num(all) + " -> " + M7Probe.Num(await M7Probe.CountSessionsAsync(api, string.Empty, cancel)) + "\n" + M7Probe.Clip(client.Describe(), 3000));
        await rig.NoteSessionAsync(api, id, "(d) after the run", cancel);
        OpencodeApi.Answer messages = await api.SendAsync(HttpMethod.Get, "/api/session/" + id + "/message", body: null, cancel);
        rig.Note("(d) messages: " + M7Probe.Clip(messages.ToString(), 4000));
    }

    private static async Task<string> AgentAsync(MeasureRig rig, OpencodeApi api, JsonObject doc, CancellationToken cancel)
    {
        string? path = (doc["paths"] as JsonObject ?? []).Select(p => p.Key).FirstOrDefault(p => p is "/api/agent" or "/api/agents");
        if (path is null)
        {
            rig.Note("(d) no /api/agent route; the agent is build");
            return "build";
        }

        OpencodeApi.Answer agents = await api.SendAsync(HttpMethod.Get, path, body: null, cancel);
        rig.Note("(d) GET " + path + ": " + M7Probe.Clip(agents.ToString(), 3000));
        // The id (build, plan), not the display name (Build, Plan): `run --agent Build` fails "Agent not found".
        string[] names = [.. (agents.Json?["data"] as JsonArray ?? agents.Json as JsonArray ?? [])
            .Select(a => MeasureRig.Text(a?["id"]) ?? MeasureRig.Text(a?["name"]))
            .OfType<string>(),
        ];
        string chosen = names.FirstOrDefault(n => n is "plan") ?? names.FirstOrDefault() ?? "build";
        rig.Note("(d) agents " + string.Join(", ", names) + "; chosen " + chosen);
        return chosen;
    }

    private static async Task ClientConfigAsync(MeasureRig rig, OpencodeServer server, OpencodeApi api, EventStream events, CancellationToken cancel)
    {
        string id = MeasureRig.NewId("ses_");
        _ = await rig.CreateSessionAsync(api, id, metadata: null, cancel);
        string file = Path.Combine(rig.Home.Work, "m7-client-config.txt");
        Dictionary<string, string> extra = new(StringComparer.Ordinal)
        {
            ["OPENCODE_CONFIG_CONTENT"] = new JsonObject { ["permissions"] = M7Probe.ShellRules("deny") }.ToJsonString(),
        };
        RunningClient client = rig.Client(["run", "--server", server.Url.ToString().TrimEnd('/'), "-s", id, "--format", "json", M7Probe.ToolPrompt("echo client-config >> " + file, string.Empty)], extra);
        bool ended = await client.WaitAsync(M7Probe.Turn, cancel);
        rig.Note("(e) client with OPENCODE_CONFIG_CONTENT denying the shell: ended " + ended + "; tool events: " + M7Probe.ToolEvents(events, id) + "\n" + M7Probe.Clip(client.Describe(), 3000));
        rig.Note("(e) the tool's file: " + await M7Probe.ReadAsync(file, cancel));
    }

    internal static string EnvCommand(string work, string tag)
    {
        return "env > " + work + "/m7-env-" + tag + ".txt; pwd > " + work + "/m7-pwd-" + tag + ".txt; p=$$; for i in 1 2 3 4 5 6 7 8; do "
            + "echo \"$p $(cut -d' ' -f4 /proc/$p/stat) $(cat /proc/$p/comm)\"; p=$(cut -d' ' -f4 /proc/$p/stat); [ \"$p\" -le 1 ] && break; done > "
            + work + "/m7-chain-" + tag + ".txt";
    }

    internal static async Task NoteEnvAsync(MeasureRig rig, string tag, int serverPid, int? clientPid, CancellationToken cancel)
    {
        string work = rig.Home.Work;
        Dictionary<string, string> env = new(StringComparer.Ordinal);
        foreach (string line in (await M7Probe.ReadAsync(work + "/m7-env-" + tag + ".txt", cancel)).Split('\n'))
        {
            int eq = line.IndexOf('=', StringComparison.Ordinal);
            if (eq > 0)
            {
                env[line[..eq]] = line[(eq + 1)..];
            }
        }

        string[] shown = ["HOME", "XDG_DATA_HOME", "XDG_STATE_HOME", "XDG_CONFIG_HOME", "XDG_CACHE_HOME", "XDG_RUNTIME_DIR", "TMPDIR", "PATH", "PWD", "SHELL", "USER", "OPENCODE_DISABLE_AUTOUPDATE", "OPENCODE_DISABLE_MODELS_FETCH", "OPENCODE", "M7_PLUGIN_ENV"];
        string password = env.TryGetValue("OPENCODE_PASSWORD", out string? value) ? "present, " + (value == rig.Home.Password ? "equal to" : "not equal to") + " the server password" : "absent";
        rig.Note("(" + tag + ") tool env: " + string.Join("; ", shown.Select(n => n + "=" + (env.TryGetValue(n, out string? v) ? v : "(absent)"))) + "; OPENCODE_PASSWORD " + password);
        rig.Note("(" + tag + ") tool env names: " + string.Join(' ', env.Keys.Order(StringComparer.Ordinal)));
        rig.Note("(" + tag + ") tool pwd: " + (await M7Probe.ReadAsync(work + "/m7-pwd-" + tag + ".txt", cancel)).Trim());
        IEnumerable<string> chain = (await M7Probe.ReadAsync(work + "/m7-chain-" + tag + ".txt", cancel)).Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line =>
        {
            string pid = line.Split(' ')[0];
            if (pid == M7Probe.Num(serverPid))
            {
                return line + " <= the server";
            }

            return clientPid is int c && pid == M7Probe.Num(c) ? line + " <= the run client" : line;
        });
        rig.Note("(" + tag + ") tool process chain (pid ppid comm), server pid " + M7Probe.Num(serverPid) + (clientPid is int cp ? ", client pid " + M7Probe.Num(cp) : string.Empty) + ":\n" + string.Join('\n', chain));
    }

    private static async Task NoteBinaryAsync(MeasureRig rig, CancellationToken cancel)
    {
        byte[] binary = await File.ReadAllBytesAsync(rig.Binary, cancel);
        rig.Note("binary " + M7Probe.Num(binary.Length) + " bytes; its text around the plugin names:");
        foreach (string needle in new[] { "execute.before", "shell.env", ".hook(\"", "synthetic(", "event.subscribe", "PluginInput", "definePlugin", "compaction.buffer", "type:\"local\",path", "PluginModule.load", "\"plugin.use\"", "[\"plugins\"" })
        {
            rig.Note(M7Probe.Around(binary, needle, max: 4, before: 300, after: 700));
        }
    }

    private static void CopyPlugins(MeasureRig rig)
    {
        // The global plugins folder: 2.4.2 loads every .ts/.js file there without a config entry, while a `plugins`
        // entry naming a file is skipped ("configured plugin path must be a directory", HX-M7-plugin-load).
        string source = Path.Combine(ContractFixture.Folder, OpencodeBinary.Version, "plugins");
        string target = Path.Combine(Path.GetDirectoryName(rig.Home.ConfigFile)!, "plugins");
        _ = Directory.CreateDirectory(target);
        File.Copy(Path.Combine(source, "m7-probe-hooks.ts"), Path.Combine(target, "m7-probe-hooks.ts"));
        File.Copy(Path.Combine(source, "m7-probe-session.ts"), Path.Combine(target, "m7-probe-session.ts"));
    }

    private static async Task PluginHooksAsync(MeasureRig rig, OpencodeApi api, EventStream events, CancellationToken cancel)
    {
        string work = rig.Home.Work;
        string allowed = MeasureRig.NewId("ses_");
        _ = await rig.CreateSessionAsync(api, allowed, metadata: null, cancel);
        _ = await M7Probe.TurnAsync(rig, api, events, allowed, M7Probe.ToolPrompt("echo allowed > " + work + "/m7-allowed.txt; env > " + work + "/m7-env-plugin.txt", string.Empty), "(a) allowed shell call", cancel);
        rig.Note("(a) file: " + (await M7Probe.ReadAsync(work + "/m7-allowed.txt", cancel)).Trim() + "; event types: " + M7Probe.Types(events, allowed));
        await NoteEnvAsync(rig, "plugin", serverPid: 0, clientPid: null, cancel);

        string refused = MeasureRig.NewId("ses_");
        _ = await rig.CreateSessionAsync(api, refused, metadata: null, cancel);
        _ = await M7Probe.TurnAsync(rig, api, events, refused, M7Probe.ToolPrompt("echo M7_REFUSE > " + work + "/m7-refused.txt", string.Empty), "(b) shell call the probe's execute.before throws for", cancel);
        rig.Note("(b) file: " + (await M7Probe.ReadAsync(work + "/m7-refused.txt", cancel)).Trim() + "; event types: " + M7Probe.Types(events, refused));
        rig.Note("(b) session.tool.failed events:\n" + M7Probe.EventsOf(events, refused, "session.tool.failed"));
        rig.Note("(b) session.tool.success events:\n" + M7Probe.EventsOf(events, refused, "session.tool.success"));
        rig.Note("(b) the session's messages after the refusal: " + M7Probe.Clip((await api.SendAsync(HttpMethod.Get, "/api/session/" + refused + "/message", body: null, cancel)).ToString(), 4000));

        // The probe's execute.before replaces M7_REWRITE_FROM by M7_REWRITE_TO in a shell command's text, and adds an
        // env field to the input of a call holding M7_ENVTRY.
        string rewrite = MeasureRig.NewId("ses_");
        _ = await rig.CreateSessionAsync(api, rewrite, metadata: null, cancel);
        _ = await M7Probe.TurnAsync(rig, api, events, rewrite, M7Probe.ToolPrompt("echo M7_REWRITE_FROM > " + work + "/m7-rewrite.txt", string.Empty), "(b2) shell call the probe rewrites", cancel);
        rig.Note("(b2) file: " + (await M7Probe.ReadAsync(work + "/m7-rewrite.txt", cancel)).Trim() + "; tool events: " + M7Probe.ToolEvents(events, rewrite));
        rig.Note("(b2) session.tool.called events:\n" + M7Probe.EventsOf(events, rewrite, "session.tool.called"));
        string envTry = MeasureRig.NewId("ses_");
        _ = await rig.CreateSessionAsync(api, envTry, metadata: null, cancel);
        _ = await M7Probe.TurnAsync(rig, api, events, envTry, M7Probe.ToolPrompt("echo M7_ENVTRY; env > " + work + "/m7-env-input.txt", string.Empty), "(b3) shell call whose input the probe gives an env", cancel);
        string envInput = await M7Probe.ReadAsync(work + "/m7-env-input.txt", cancel);
        rig.Note("(b3) tool events: " + M7Probe.ToolEvents(events, envTry) + "; M7_PLUGIN_ENV in the tool's env: "
            + (envInput.Split('\n').FirstOrDefault(l => l.StartsWith("M7_PLUGIN_ENV=", StringComparison.Ordinal)) ?? "(absent)")
            + "; OPENCODE_PASSWORD in it: " + envInput.Split('\n').Any(l => l.StartsWith("OPENCODE_PASSWORD=", StringComparison.Ordinal)));
        rig.Note("(b3) failures: " + M7Probe.EventsOf(events, envTry, "session.tool.failed"));

        // The probe's permission.hook("evaluate") sets effect "deny" for a call holding M7_PDENY.
        string denied = MeasureRig.NewId("ses_");
        _ = await rig.CreateSessionAsync(api, denied, metadata: null, cancel);
        _ = await M7Probe.TurnAsync(rig, api, events, denied, M7Probe.ToolPrompt("echo M7_PDENY > " + work + "/m7-pdeny.txt", string.Empty), "(b4) shell call the probe's evaluate hook denies", cancel);
        rig.Note("(b4) file: " + (await M7Probe.ReadAsync(work + "/m7-pdeny.txt", cancel)).Trim() + "; tool events: " + M7Probe.ToolEvents(events, denied) + "; event types: " + M7Probe.Types(events, denied));
        rig.Note("(b4) session.tool.failed events:\n" + M7Probe.EventsOf(events, denied, "session.tool.failed"));
    }

    private static async Task PluginSessionAsync(MeasureRig rig, OpencodeApi api, EventStream events, CancellationToken cancel)
    {
        string spawn = MeasureRig.NewId("ses_");
        _ = await rig.CreateSessionAsync(api, spawn, new JsonObject { ["m7"] = "spawn" }, cancel);
        _ = await M7Probe.TurnAsync(rig, api, events, spawn, "M7_SPAWN hi", "(c) the session plugin's trigger turn", cancel);
        long start = TimeProvider.System.GetTimestamp();
        while (TimeProvider.System.GetElapsedTime(start) < TimeSpan.FromSeconds(20)
            && !(rig.Stub.Bodies.Any(b => b.Contains("M7_SYNTHETIC", StringComparison.Ordinal)) && rig.Stub.Bodies.Any(b => b.Contains("M7_CHILD", StringComparison.Ordinal))))
        {
            await Task.Delay(TimeSpan.FromMilliseconds(250), TimeProvider.System, cancel);
        }

        await events.WaitQuietAsync(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(10), cancel);
        rig.Note("(c) stub calls carrying M7_SYNTHETIC: " + M7Probe.Num(rig.Stub.Bodies.Count(b => b.Contains("M7_SYNTHETIC", StringComparison.Ordinal)))
            + ", M7_CHILD: " + M7Probe.Num(rig.Stub.Bodies.Count(b => b.Contains("M7_CHILD", StringComparison.Ordinal))));
        rig.Note("(c) spawn session event types: " + M7Probe.Types(events, spawn));
        await rig.NoteSessionAsync(api, spawn, "(c) the spawn session", cancel);
        OpencodeApi.Answer list = await api.SendAsync(HttpMethod.Get, "/api/session", body: null, cancel);
        rig.Note("(c) all sessions: " + M7Probe.Clip(list.ToString(), 6000));
        rig.Note("(c) rpc.* events on /api/event (a plugin's own events): " + M7Probe.Clip(string.Join('\n', events.Events
            .Where(e => EventStream.TypeOf(e)?.StartsWith("rpc.", StringComparison.Ordinal) is true).Select(e => e.ToJsonString())), 3000));
    }

    private static async Task CompactionAsync(MeasureRig rig, JsonObject extra, string buffer, int tokens, string log, CancellationToken cancel)
    {
        string label = "(d) compaction.buffer " + buffer;
        long logBefore = File.Exists(log) ? new FileInfo(log).Length : 0;
        await M7Probe.WriteConfigAsync(rig, extra, cancel);
        OpencodeServer? server = await rig.TryStartAsync(cancel);
        if (server is null)
        {
            rig.Note(label + ": the server did not start with it");
            return;
        }

        using OpencodeApi api = server.Api(rig.Home.Work);
        rig.Note(label + ": probes " + await WaitProbesAsync(api, cancel));
        await using (EventStream events = await EventStream.OpenAsync(server, cancel))
        {
            string id = MeasureRig.NewId("ses_");
            _ = await rig.CreateSessionAsync(api, id, metadata: null, cancel);
            int calls = rig.Stub.Calls;
            _ = await M7Probe.TurnAsync(rig, api, events, id, "PROMPT_TOKENS=" + M7Probe.Num(tokens) + " fill", label + ", first prompt (" + M7Probe.Num(tokens) + " prompt tokens of 200000)", cancel);
            _ = await M7Probe.TurnAsync(rig, api, events, id, "after", label + ", second prompt", cancel);
            await events.WaitQuietAsync(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(10), cancel);
            IEnumerable<string> bodies = rig.Stub.Bodies.Skip(calls).Select(b => (b.Contains("\"tools\"", StringComparison.Ordinal) ? "agent: " : "side: ") + M7Probe.Clip(LastMessage(b), 160));
            rig.Note(label + ": event types " + M7Probe.Types(events, id) + "\n" + label + ": stub calls since the start: " + string.Join(" | ", bodies));
            rig.Note(label + ": compaction events: " + M7Probe.Clip(string.Join('\n', events.Events.Where(e => EventStream.TypeOf(e)?.Contains("compact", StringComparison.OrdinalIgnoreCase) is true).Select(e => e.ToJsonString())), 4000));
            await rig.NoteSessionAsync(api, id, label + ", at the end", cancel);
        }

        await server.StopAsync(cancel);
        string all = await M7Probe.ReadAsync(log, cancel);
        rig.Note(label + ": plugin log lines naming compaction since this server started:\n" + M7Probe.Clip(
            string.Join('\n', all[(int)Math.Min(logBefore, all.Length)..].Split('\n').Where(l => l.Contains("ompact", StringComparison.Ordinal) && l.Contains("fired", StringComparison.Ordinal))), 4000));
        rig.Note(label + ": server output:\n" + M7Probe.Clip(server.Output, 3000));
    }

    private static string LastMessage(string body)
    {
        JsonNode? last = (Parse(body)?["messages"] as JsonArray)?.LastOrDefault();
        return last?["content"]?.ToJsonString() ?? "(none)";
    }

    private static JsonNode? Parse(string text)
    {
        try
        {
            return JsonNode.Parse(text);
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }
}
