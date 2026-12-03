using System.Globalization;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Harness;

/// <summary>
/// Phase 3, slice P3-00, part 3: how 2.4.2 takes a local plugin (A2, V3) and how <c>serve</c> takes its password (G2).
/// Like the other HX-M7 cases it records what it sees in <c>measure/HX_M7_plugin_load.txt</c> and MEASURED.md and
/// asserts only what makes the measurement meaningful.
/// </summary>
public sealed class PluginLoadCases
{
    private const string Password = "OPENCODE_PASSWORD";

    private static readonly IReadOnlyDictionary<string, string?> _sameEnvironment = new Dictionary<string, string?>(StringComparer.Ordinal);

    /// <summary>
    /// HX-M7-plugin-load: the binary's loader text, <c>--help</c>, <c>serve --help</c> and <c>plugin --help</c>; then
    /// one server per way a local plugin could be given (config key spellings, entry shapes, URL and relative entries,
    /// a package folder, the global and project plugin folders, the flags), each with a one-line probe that logs when its
    /// module is evaluated and when its setup runs, read back with <c>/api/plugin</c>, the server's own log lines and
    /// the probe log; the <c>opencode plugin</c> command run in the temp home; then G2: a server started without
    /// <c>OPENCODE_PASSWORD</c> in its environment (<c>serve --port</c>, and <c>serve --service</c> with the password in
    /// <c>service.json</c>) and what a tool shell under the second one sees.
    /// </summary>
    [Fact]
    public async Task HX_M7_plugin_loadAsync()
    {
        CancellationToken cancel = TestContext.Current.CancellationToken;
        await using MeasureRig rig = new("HX_M7_plugin_load");
        await ScanAsync(rig, cancel);
        string serveHelp = await HelpAsync(rig, cancel);
        string[] logArgs = LogArgs(serveHelp);
        rig.Note("log arguments of every server: " + (logArgs.Length is 0 ? "(none)" : string.Join(' ', logArgs)));

        List<string> loaded = [];
        foreach ((string name, Func<MeasureRig, string, JsonObject> install, IReadOnlyDictionary<string, string?> environment) in Variants())
        {
            JsonObject extra = install(rig, name);
            extra["permissions"] = PluginRules();
            await M7Probe.WriteConfigAsync(rig, extra, cancel);
            if (await CheckAsync(rig, name, logArgs, environment, cancel))
            {
                loaded.Add(name);
            }

            Clean(rig);
        }

        if (await PluginCommandAsync(rig, logArgs, cancel))
        {
            loaded.Add("plugin-command");
        }

        rig.Note("ways whose probe was evaluated or listed: " + (loaded.Count is 0 ? "(none)" : string.Join(", ", loaded)));
        await ReloadAsync(rig, logArgs, cancel);
        Clean(rig);
        await PasswordAsync(rig, serveHelp, logArgs, cancel);
        await rig.FinishAsync(cancel);
    }

    private static IEnumerable<(string Name, Func<MeasureRig, string, JsonObject> Install, IReadOnlyDictionary<string, string?> Environment)> Variants()
    {
        yield return ("abs-ts", (rig, tag) => new JsonObject { ["plugins"] = new JsonArray(Probe(rig, Own(rig, tag), "probe.ts", tag)) }, _sameEnvironment);
        yield return ("abs-js", (rig, tag) => new JsonObject { ["plugins"] = new JsonArray(Probe(rig, Own(rig, tag), "probe.js", tag)) }, _sameEnvironment);
        yield return ("abs-mjs", (rig, tag) => new JsonObject { ["plugins"] = new JsonArray(Probe(rig, Own(rig, tag), "probe.mjs", tag)) }, _sameEnvironment);
        yield return ("singular-key", (rig, tag) => new JsonObject { ["plugin"] = new JsonArray(Probe(rig, Own(rig, tag), "probe.js", tag)) }, _sameEnvironment);
        yield return ("package-object", (rig, tag) => new JsonObject { ["plugins"] = new JsonArray(new JsonObject { ["package"] = Probe(rig, Own(rig, tag), "probe.js", tag) }) }, _sameEnvironment);
        yield return ("file-url", (rig, tag) => new JsonObject { ["plugins"] = new JsonArray(new Uri(Probe(rig, Own(rig, tag), "probe.js", tag)).AbsoluteUri) }, _sameEnvironment);
        yield return ("relative-entry", (rig, tag) =>
        {
            _ = Probe(rig, Path.Combine(ConfigFolder(rig), "m7rel"), "probe.js", tag);
            return new JsonObject { ["plugins"] = new JsonArray("./m7rel/probe.js") };
        }, _sameEnvironment);
        yield return ("package-folder", (rig, tag) =>
        {
            string main = Path.Combine(Own(rig, tag), "main");
            _ = Probe(rig, main, "index.js", tag + "-main");
            File.WriteAllText(Path.Combine(main, "package.json"), new JsonObject { ["name"] = "m7-load-main", ["version"] = "0.0.1", ["type"] = "module", ["main"] = "index.js" }.ToJsonString());
            string exports = Path.Combine(Own(rig, tag), "exports");
            _ = Probe(rig, exports, "index.js", tag + "-exports");
            File.WriteAllText(Path.Combine(exports, "package.json"), new JsonObject
            {
                ["name"] = "m7-load-exports",
                ["version"] = "0.0.1",
                ["type"] = "module",
                ["main"] = "index.js",
                ["exports"] = new JsonObject { ["."] = "./index.js", ["./server"] = "./index.js" },
            }.ToJsonString());
            return new JsonObject { ["plugins"] = new JsonArray(main, exports) };
        }, _sameEnvironment);
        yield return ("xdg-plugin-folder", (rig, tag) => Folder(rig, Path.Combine(ConfigFolder(rig), "plugin"), tag), _sameEnvironment);
        yield return ("xdg-plugins-folder", (rig, tag) => Folder(rig, Path.Combine(ConfigFolder(rig), "plugins"), tag), _sameEnvironment);
        yield return ("project-plugin-folder", (rig, tag) => Folder(rig, Path.Combine(rig.Home.Work, ".opencode", "plugin"), tag), _sameEnvironment);
        yield return ("project-plugins-folder", (rig, tag) => Folder(rig, Path.Combine(rig.Home.Work, ".opencode", "plugins"), tag), _sameEnvironment);
        yield return ("project-config", (rig, tag) =>
        {
            string dotdir = Probe(rig, Own(rig, tag), "dotdir.js", tag + "-dotdir");
            string root = Probe(rig, Own(rig, tag), "root.js", tag + "-root");
            _ = Directory.CreateDirectory(Path.Combine(rig.Home.Work, ".opencode"));
            File.WriteAllText(Path.Combine(rig.Home.Work, ".opencode", "opencode.json"), new JsonObject { ["plugins"] = new JsonArray(dotdir) }.ToJsonString());
            File.WriteAllText(Path.Combine(rig.Home.Work, "opencode.json"), new JsonObject { ["plugins"] = new JsonArray(root) }.ToJsonString());
            return [];
        }, _sameEnvironment);
        yield return ("all-flags", (rig, tag) => new JsonObject
        {
            ["plugins"] = new JsonArray(Probe(rig, Own(rig, tag), "probe.js", tag)),
            ["experimental"] = new JsonObject { ["all_flags"] = true },
        }, new Dictionary<string, string?>(StringComparer.Ordinal) { ["OPENCODE_FLAGS"] = "all" });
    }

    private static JsonObject Folder(MeasureRig rig, string folder, string tag)
    {
        _ = Probe(rig, folder, "probe.js", tag);
        _ = Probe(rig, folder, "probe-ts.ts", tag + "-ts");
        return [];
    }

    private static string ConfigFolder(MeasureRig rig) => Path.GetDirectoryName(rig.Home.ConfigFile)!;

    /// <summary>
    /// A folder of the temp home (outside the work folder) for the files of way <paramref name="tag"/>.
    /// </summary>
    internal static string Own(MeasureRig rig, string tag) => Path.Combine(rig.Home.Home, "m7", tag);

    /// <summary>
    /// The file every probe appends to.
    /// </summary>
    internal static string ProbeLog(MeasureRig rig) => Path.Combine(rig.Home.Home, "m7-load.log");

    /// <summary>
    /// Writes a probe module to <paramref name="folder"/>/<paramref name="file"/>: it logs <c>evaluated &lt;tag&gt;</c>
    /// when its module runs and <c>setup &lt;tag&gt;</c> with the context's keys when the server calls its setup.
    /// </summary>
    internal static string Probe(MeasureRig rig, string folder, string file, string tag)
    {
        _ = Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, file);
        string log = JsonValue.Create(ProbeLog(rig)).ToJsonString();
        string quoted = JsonValue.Create(tag).ToJsonString();
        File.WriteAllText(path, string.Join('\n', [
            "// HX-M7-plugin-load probe (P3-00): logs when it is evaluated and set up. Measurement only.",
            "import { appendFileSync } from \"node:fs\";",
            "const log = (s) => { try { appendFileSync(" + log + ", s + \"\\n\"); } catch (e) { } };",
            "log(\"evaluated \" + " + quoted + " + \" \" + import.meta.url);",
            "export default {",
            "  id: \"m7-load-\" + " + quoted + ",",
            "  setup: async (ctx) => { log(\"setup \" + " + quoted + " + \" \" + JSON.stringify(Object.keys(ctx ?? {}))); },",
            "};",
            string.Empty,
        ]));
        return path;
    }

    private static void Clean(MeasureRig rig)
    {
        foreach (string dir in new[] { Path.Combine(ConfigFolder(rig), "plugin"), Path.Combine(ConfigFolder(rig), "plugins"), Path.Combine(ConfigFolder(rig), "m7rel"), Path.Combine(rig.Home.Work, ".opencode") })
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }

        File.Delete(Path.Combine(rig.Home.Work, "opencode.json"));
    }

    /// <summary>
    /// The shell tool and <c>plugin.use</c> allowed.
    /// </summary>
    internal static JsonArray PluginRules()
    {
        JsonArray rules = M7Probe.ShellRules("allow");
        rules.Add(new JsonObject { ["action"] = "plugin.use", ["resource"] = "*", ["effect"] = "allow" });
        return rules;
    }

    /// <summary>
    /// Starts a server for the way <paramref name="name"/>, reads <c>/api/plugin</c> until its list settles, stops it and
    /// notes the listed non-builtin plugins, the probe log lines of <paramref name="name"/> and the server's lines naming
    /// a plugin. True when the probe was evaluated or listed.
    /// </summary>
    private static async Task<bool> CheckAsync(MeasureRig rig, string name, string[] logArgs, IReadOnlyDictionary<string, string?> environment, CancellationToken cancel)
    {
        Dictionary<string, int> logLines = LogLineCounts(rig);
        int port = LoopbackPort.Free();
        OpencodeServer? server = await rig.TryStartAsync(OpencodeServer.StartWith(rig.Home, rig.Binary, port, ["serve", "--port", M7Probe.Num(port), .. logArgs], environment), cancel);
        string label = "[" + name + "]";
        if (server is null)
        {
            rig.Note(label + " the server did not start");
            return false;
        }

        using OpencodeApi api = server.Api(rig.Home.Work);
        JsonArray others = await OtherPluginsAsync(rig, api, label, cancel);
        await server.StopAsync(cancel);
        string[] probe = [.. (await M7Probe.ReadAsync(ProbeLog(rig), cancel)).Split('\n').Where(l => l.Contains(" " + name, StringComparison.Ordinal))];
        rig.Note(label + " non-builtin plugins listed: " + (others.Count is 0 ? "(none)" : string.Join('\n', others.Select(p => p?.ToJsonString()))));
        rig.Note(label + " probe log: " + (probe.Length is 0 ? "(nothing)" : string.Join('\n', probe)));
        rig.Note(label + " server lines naming a plugin:\n" + M7Probe.Clip(string.Join('\n', server.Output.Split('\n').Where(l => l.Contains("plugin", StringComparison.OrdinalIgnoreCase))), 5000));
        rig.Note(label + " new log-file lines naming a plugin:\n" + M7Probe.Clip(NewLogLines(rig, logLines, l => l.Contains("plugin", StringComparison.OrdinalIgnoreCase)), 5000));
        return others.Count > 0 || probe.Length > 0;
    }

    private static async Task<JsonArray> OtherPluginsAsync(MeasureRig rig, OpencodeApi api, string label, CancellationToken cancel)
    {
        long start = TimeProvider.System.GetTimestamp();
        int previous = -1;
        JsonArray listed = [];
        OpencodeApi.Answer answer = await api.SendAsync(HttpMethod.Get, "/api/plugin", body: null, cancel);
        while (TimeProvider.System.GetElapsedTime(start) < TimeSpan.FromSeconds(20))
        {
            answer = await api.SendAsync(HttpMethod.Get, "/api/plugin", body: null, cancel);
            listed = answer.Json?["data"] as JsonArray ?? [];
            if (listed.Count > 0 && listed.Count == previous)
            {
                break;
            }

            previous = listed.Count;
            await Task.Delay(TimeSpan.FromSeconds(2), TimeProvider.System, cancel);
        }

        JsonArray others = [.. listed.Where(p => MeasureRig.Text(p?["source"]?["type"]) is not "builtin").Select(p => p?.DeepClone())];
        rig.Note(label + " GET /api/plugin: " + M7Probe.Num(answer.Status) + ", " + M7Probe.Num(listed.Count) + " plugins, " + M7Probe.Num(others.Count) + " not builtin; failed ones: "
            + string.Join("; ", listed.Where(p => MeasureRig.Text(p?["state"]?["status"]) is not "active").Select(p => p?.ToJsonString())));
        return others;
    }

    /// <summary>
    /// The line count of each server log file of the temp home (the probe log not counted).
    /// </summary>
    internal static Dictionary<string, int> LogLineCounts(MeasureRig rig) =>
        LogFiles(rig).ToDictionary(f => f, f => File.ReadAllLines(f).Length, StringComparer.Ordinal);

    private static IEnumerable<string> LogFiles(MeasureRig rig) =>
        Directory.EnumerateFiles(rig.Home.Home, "*.log", SearchOption.AllDirectories).Where(f => !Path.GetFileName(f).StartsWith("m7-", StringComparison.Ordinal));

    /// <summary>
    /// The log-file lines written since <paramref name="before"/> that <paramref name="keep"/> accepts, each with its
    /// file name; <c>(none)</c> when there are none.
    /// </summary>
    internal static string NewLogLines(MeasureRig rig, Dictionary<string, int> before, Func<string, bool> keep)
    {
        List<string> lines = [];
        foreach (string file in LogFiles(rig))
        {
            int skip = before.TryGetValue(file, out int seen) ? seen : 0;
            lines.AddRange(File.ReadAllLines(file).Skip(skip).Where(keep).Select(l => Path.GetFileName(file) + ": " + l));
        }

        return lines.Count is 0 ? "(none)" : string.Join('\n', lines);
    }

    /// <summary>
    /// <c>opencode plugin &lt;path&gt;</c> (then <c>plugin add</c>, <c>plugin install</c>) in the temp home, each until one
    /// changes a config file; then a server reads what it wrote.
    /// </summary>
    private static async Task<bool> PluginCommandAsync(MeasureRig rig, string[] logArgs, CancellationToken cancel)
    {
        const string name = "plugin-command";
        string probe = Probe(rig, Own(rig, name), "probe.js", name);
        await M7Probe.WriteConfigAsync(rig, new JsonObject { ["permissions"] = PluginRules() }, cancel);
        string before = ConfigFiles(rig);
        foreach (string[] args in new[] { new[] { "plugin", probe }, ["plugin", "add", probe], ["plugin", "install", probe], ["plugin", "--global", probe] })
        {
            RunningClient client = rig.Client(args, extra: null);
            bool ended = await client.WaitAsync(TimeSpan.FromSeconds(30), cancel);
            string after = ConfigFiles(rig);
            rig.Note("[" + name + "] " + string.Join(' ', args) + ": ended " + ended + "\n" + M7Probe.Clip(client.Describe(), 3000)
                + "\n[" + name + "] config files " + (after == before ? "unchanged" : "now:\n" + after));
            if (after != before)
            {
                break;
            }
        }

        return await CheckAsync(rig, name, logArgs, _sameEnvironment, cancel);
    }

    /// <summary>
    /// P3-12/13: a probe in the global plugins folder of a running server, then the file edited in place, a second
    /// file added, and <c>opencode reload --server</c> (only when its help offers <c>--server</c>: without it the
    /// command would reach for a background service); after each, the listed plugins and the probe log. Also whether a
    /// session created with another <c>x-opencode-directory</c> lands there.
    /// </summary>
    private static async Task ReloadAsync(MeasureRig rig, string[] logArgs, CancellationToken cancel)
    {
        const string label = "[reload]";
        string folder = Path.Combine(ConfigFolder(rig), "plugins");
        _ = Probe(rig, folder, "probe.js", "reload-v1");
        await M7Probe.WriteConfigAsync(rig, new JsonObject { ["permissions"] = PluginRules() }, cancel);
        RunningClient help = rig.Client(["reload", "--help"], extra: null);
        _ = await help.WaitAsync(TimeSpan.FromSeconds(20), cancel);
        rig.Note(label + " reload --help:\n" + M7Probe.Clip(help.Describe(), 3000));
        int port = LoopbackPort.Free();
        OpencodeServer? server = await rig.TryStartAsync(OpencodeServer.StartWith(rig.Home, rig.Binary, port, ["serve", "--port", M7Probe.Num(port), .. logArgs], _sameEnvironment), cancel);
        if (server is null)
        {
            rig.Note(label + " the server did not start");
            return;
        }

        using OpencodeApi api = server.Api(rig.Home.Work);
        await NoteReloadAsync(rig, api, label + " (r0) at start", cancel);
        _ = Probe(rig, folder, "probe.js", "reload-v2");
        await Task.Delay(TimeSpan.FromSeconds(6), TimeProvider.System, cancel);
        await NoteReloadAsync(rig, api, label + " (r1) after the file was rewritten as reload-v2", cancel);
        _ = Probe(rig, folder, "added.js", "reload-added");
        await Task.Delay(TimeSpan.FromSeconds(6), TimeProvider.System, cancel);
        await NoteReloadAsync(rig, api, label + " (r2) after added.js was written", cancel);
        if ((help.Stdout + help.Stderr).Contains("--server", StringComparison.Ordinal))
        {
            RunningClient reload = rig.Client(["reload", "--server", server.Url.ToString().TrimEnd('/')], extra: null);
            bool ended = await reload.WaitAsync(TimeSpan.FromSeconds(30), cancel);
            rig.Note(label + " (r3) reload --server: ended " + ended + "\n" + M7Probe.Clip(reload.Describe(), 2000));
            await Task.Delay(TimeSpan.FromSeconds(3), TimeProvider.System, cancel);
            await NoteReloadAsync(rig, api, label + " (r3) after reload --server", cancel);
        }
        else
        {
            rig.Note(label + " (r3) reload --help offers no --server; not run");
        }

        string other = Path.Combine(rig.Home.Root, "other");
        _ = Directory.CreateDirectory(other);
        using (OpencodeApi otherApi = server.Api(other))
        {
            OpencodeApi.Answer created = await otherApi.SendAsync(HttpMethod.Post, "/api/session", new JsonObject { ["id"] = MeasureRig.NewId("ses_") }, cancel);
            rig.Note(label + " (l) create with x-opencode-directory " + other + ": " + M7Probe.Num(created.Status) + " location " + created.Json?["data"]?["location"]?.ToJsonString());
        }

        await server.StopAsync(cancel);
        rig.Note(label + " server lines naming a plugin, a watcher or a reload:\n" + M7Probe.Clip(string.Join('\n', server.Output.Split('\n')
            .Where(l => l.Contains("plugin", StringComparison.OrdinalIgnoreCase) || l.Contains("reload", StringComparison.OrdinalIgnoreCase) || l.Contains("watcher", StringComparison.Ordinal))), 6000));
    }

    private static async Task NoteReloadAsync(MeasureRig rig, OpencodeApi api, string label, CancellationToken cancel)
    {
        JsonArray others = await OtherPluginsAsync(rig, api, label, cancel);
        rig.Note(label + ": listed " + string.Join(", ", others.Select(p => MeasureRig.Text(p?["id"]) + " " + p?["state"]?.ToJsonString()))
            + "\n" + label + ": probe log so far:\n" + string.Join('\n', (await M7Probe.ReadAsync(ProbeLog(rig), cancel)).Split('\n').Where(l => l.Contains(" reload-", StringComparison.Ordinal)).Select(l => M7Probe.Clip(l, 200))));
    }

    private static string ConfigFiles(MeasureRig rig)
    {
        return string.Join('\n', Directory.EnumerateFiles(ConfigFolder(rig), "*", SearchOption.AllDirectories)
            .Order(StringComparer.Ordinal)
            .Select(f => f + ": " + M7Probe.Clip(File.ReadAllText(f), 1500)));
    }

    /// <summary>
    /// G2: a <c>serve --port</c> without <c>OPENCODE_PASSWORD</c> (does it start, does it ask for a password), whether
    /// <c>serve --help</c> offers a password flag, a <c>serve --port</c> with only <c>OPENCODE_SERVER_PASSWORD</c>, and a
    /// <c>serve --service</c> whose password is only in <c>service.json</c>; a tool shell's environment under the last two.
    /// </summary>
    private static async Task PasswordAsync(MeasureRig rig, string serveHelp, string[] logArgs, CancellationToken cancel)
    {
        await M7Probe.WriteConfigAsync(rig, extra: null, cancel);
        Dictionary<string, string?> without = new(StringComparer.Ordinal) { [Password] = null };
        int port = LoopbackPort.Free();
        OpencodeServer bare = OpencodeServer.StartWith(rig.Home, rig.Binary, port, ["serve", "--port", M7Probe.Num(port), .. logArgs], without);
        await using (bare)
        {
            rig.Note("(g2-a) serve --port without " + Password + ": " + await InfoStatesAsync(bare, cancel));
            await bare.StopAsync(cancel);
            rig.Note("(g2-a) server output:\n" + M7Probe.Clip(bare.Output, 2500));
        }

        // Not started with a flag: 2.4.2's serve --help (above) offers none for the password.
        rig.Note("(g2-b) serve --help offers --password: " + serveHelp.Contains("--password", StringComparison.Ordinal));

        await AliasAsync(rig, logArgs, cancel);
        port = LoopbackPort.Free();
        string settings = Path.Combine(ConfigFolder(rig), "service.json");
        await File.WriteAllTextAsync(settings, new JsonObject { ["port"] = port, ["password"] = rig.Home.Password }.ToJsonString(), cancel);
        OpencodeServer? service = await rig.TryStartAsync(OpencodeServer.StartWith(rig.Home, rig.Binary, port, ["serve", "--service", .. logArgs], without), cancel);
        if (service is null)
        {
            rig.Note("(g2-c) serve --service with the password only in service.json did not start");
            return;
        }

        rig.Note("(g2-c) serve --service, password only in service.json: " + await InfoStatesAsync(service, cancel));
        rig.Note("(g2-c) the server's own environment has " + Password + ": " + EnvironOf(service.ProcessId));
        await EnvTurnAsync(rig, service, "service", cancel);

        // The session above did not land where the x-opencode-directory header names; the openapi names a
        // location[directory] query parameter and a location field of the create body.
        using OpencodeApi api = service.Api(rig.Home.Work);
        OpencodeApi.Answer byQuery = await api.SendAsync(HttpMethod.Post, "/api/session?location%5Bdirectory%5D=" + Uri.EscapeDataString(rig.Home.Work), new JsonObject { ["id"] = MeasureRig.NewId("ses_") }, cancel);
        rig.Note("(g2-c) create with ?location[directory]=<work>: " + M7Probe.Num(byQuery.Status) + " location " + byQuery.Json?["data"]?["location"]?.ToJsonString());
        string byBody = MeasureRig.NewId("ses_");
        OpencodeApi.Answer created = await api.SendAsync(HttpMethod.Post, "/api/session", new JsonObject { ["id"] = byBody, ["location"] = new JsonObject { ["directory"] = rig.Home.Work } }, cancel);
        rig.Note("(g2-c) create with body location.directory = <work>: " + M7Probe.Clip(created.ToString(), 600));
        if (created.Status is not 200)
        {
            return;
        }

        await using EventStream events = await EventStream.OpenAsync(service, cancel);
        string pwd = rig.Home.Work + "/m7-pwd-body.txt";
        _ = await M7Probe.TurnAsync(rig, api, events, byBody, M7Probe.ToolPrompt("pwd > " + pwd, string.Empty), "(g2-c) pwd tool in the body-located session", cancel);
        rig.Note("(g2-c) its tool's pwd: " + (await M7Probe.ReadAsync(pwd, cancel)).Trim());
    }

    /// <summary>
    /// The binary reads the password as <c>OPENCODE_PASSWORD</c>, else <c>OPENCODE_SERVER_PASSWORD</c>: a server with
    /// only the second, and a tool shell's environment under it.
    /// </summary>
    private static async Task AliasAsync(MeasureRig rig, string[] logArgs, CancellationToken cancel)
    {
        int port = LoopbackPort.Free();
        Dictionary<string, string?> alias = new(StringComparer.Ordinal) { [Password] = null, ["OPENCODE_SERVER_PASSWORD"] = rig.Home.Password };
        OpencodeServer? aliased = await rig.TryStartAsync(OpencodeServer.StartWith(rig.Home, rig.Binary, port, ["serve", "--port", M7Probe.Num(port), .. logArgs], alias), cancel);
        if (aliased is null)
        {
            rig.Note("(g2-d) serve --port with only OPENCODE_SERVER_PASSWORD did not answer with that password");
            return;
        }

        rig.Note("(g2-d) serve --port with only OPENCODE_SERVER_PASSWORD: " + await InfoStatesAsync(aliased, cancel));
        await EnvTurnAsync(rig, aliased, "alias", cancel);
        await aliased.StopAsync(cancel);
    }

    private static async Task EnvTurnAsync(MeasureRig rig, OpencodeServer server, string tag, CancellationToken cancel)
    {
        using OpencodeApi api = server.Api(rig.Home.Work);
        await using EventStream events = await EventStream.OpenAsync(server, cancel);
        string id = MeasureRig.NewId("ses_");
        _ = await rig.CreateSessionAsync(api, id, metadata: null, cancel);
        _ = await M7Probe.TurnAsync(rig, api, events, id, M7Probe.ToolPrompt(SessionConfigCases.EnvCommand(rig.Home.Work, tag), string.Empty), "(" + tag + ") env tool", cancel);
        await SessionConfigCases.NoteEnvAsync(rig, tag, server.ProcessId, clientPid: null, cancel);
    }

    private static async Task<string> InfoStatesAsync(OpencodeServer server, CancellationToken cancel)
    {
        long start = TimeProvider.System.GetTimestamp();
        while (TimeProvider.System.GetElapsedTime(start) < TimeSpan.FromSeconds(30) && !server.HasExited)
        {
            (int with, string? version) = await server.InfoAsync(withPassword: true, cancel);
            (int bare, _) = await server.InfoAsync(withPassword: false, cancel);
            if (with is not 0 || bare is not 0)
            {
                return "GET /api/info with the password " + M7Probe.Num(with) + " (version " + (version ?? "none") + "), without " + M7Probe.Num(bare);
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250), TimeProvider.System, cancel);
        }

        return server.HasExited ? "the server exited" : "no answer within 30 s";
    }

    private static string EnvironOf(int pid)
    {
        try
        {
            string[] names = [.. File.ReadAllText("/proc/" + pid.ToString(CultureInfo.InvariantCulture) + "/environ").Split('\0').Select(e => e.Split('=')[0])];
            return names.Contains(Password, StringComparer.Ordinal) ? "yes" : "no";
        }
        catch (IOException e)
        {
            return "(unreadable: " + e.Message + ")";
        }
        catch (UnauthorizedAccessException e)
        {
            return "(unreadable: " + e.Message + ")";
        }
    }

    private static async Task<string> HelpAsync(MeasureRig rig, CancellationToken cancel)
    {
        string serve = string.Empty;
        foreach (string[] args in new[] { new[] { "--help" }, ["serve", "--help"], ["plugin", "--help"] })
        {
            RunningClient client = rig.Client(args, extra: null);
            bool ended = await client.WaitAsync(TimeSpan.FromSeconds(20), cancel);
            rig.Note(string.Join(' ', args) + ": ended " + ended + "\n" + M7Probe.Clip(client.Describe(), 5000));
            if (args[0] is "serve")
            {
                serve = client.Stdout + client.Stderr;
            }
        }

        return serve;
    }

    /// <summary>
    /// The log arguments <c>serve --help</c> offers: <c>--print-logs</c> and <c>--log-level</c> at debug.
    /// </summary>
    internal static string[] LogArgs(string serveHelp)
    {
        List<string> args = [];
        if (serveHelp.Contains("--print-logs", StringComparison.Ordinal))
        {
            args.Add("--print-logs");
        }

        if (serveHelp.Contains("--log-level", StringComparison.Ordinal))
        {
            args.AddRange(["--log-level", serveHelp.Contains("DEBUG", StringComparison.Ordinal) ? "DEBUG" : "debug"]);
        }

        return [.. args];
    }

    private static async Task ScanAsync(MeasureRig rig, CancellationToken cancel)
    {
        byte[] binary = await File.ReadAllBytesAsync(rig.Binary, cancel);
        string[] needles = [
            "info.plugins", "plugins??", "Plugin entrypoint not found", "\"loading plugin\"", "PluginSupervisor.resolve\")", "failed to load plugin",
            "{plugin,plugins}", "plugins/*", "plugin/*", "function sB(", "\"./server\"", "function wue(",
            "OPENCODE_FLAGS", "OPENCODE_SERVER_PASSWORD", "OPENCODE_PASSWORD", "service.json", "\"print-logs\"", "\"log-level\"",
            "shell.hook(", "cli.reload",
        ];
        foreach (string needle in needles)
        {
            rig.Note(M7Probe.Around(binary, needle, max: 3, before: 400, after: 900));
        }
    }
}
