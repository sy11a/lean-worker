using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Harness;

/// <summary>
/// HX-V3-pins (spec V3, S1; P3-02): opencode 2.4.2 installed by <c>opencode2 install</c> in-process (<see cref="V3Home"/>),
/// servers started as the unit starts them. Part 1: an npm entry is refused by <see cref="PluginPins.Check"/>; the
/// pinned local plugin folder is loaded (listed active by <c>/api/plugin</c>); the check still passes after a start; a
/// one-byte change is refused. Part 2: the project-config switches keep a probe in the home and in a client directory
/// from loading (a hard gate), with a control run without them that must load the config probes (folder entries of a
/// project <c>opencode.json</c>, #307; the nested and hot config routes are HX-287-nested-plugin's). Part 3 (measurements): <c>bunfig.toml</c> and
/// <c>.env</c> in the server's working directory (the allow-list must refuse them), and a pinned plugin's unsatisfied
/// bare import. Part 4: a probe in an ancestor folder of the home must not load (hard gate); what a start and one prompt
/// write into <c>.cache</c> and <c>.local</c>, the default plugins with and without the switch, git in the snapshot
/// folder, and <c>opencode2 check</c> after 2.4.2's own writes. Hard-gate failures and refused writes of 2.4.2 itself
/// are production findings: the case collects them and fails at the end, naming them.
/// </summary>
[UnsupportedOSPlatform("windows")]
public sealed class V3PinsCases
{
    private const string Pinned = "pinned";

    [Fact]
    public async Task HX_V3_pinsAsync()
    {
        CancellationToken cancel = TestContext.Current.CancellationToken;
        await using MeasureRig rig = new("HX_V3_pins");
        List<string> findings = [];
        V3Home v3 = await V3Home.InstallAsync(rig, Plugins(rig, bare: null), cancel);

        NpmEntryRefused(v3);
        await PinnedPluginAsync(v3, findings, cancel);
        await SwitchesAsync(v3, findings, cancel);
        await RuntimeFilesAsync(v3, cancel);
        await AncestorAsync(v3, findings, cancel);
        await StartAndPromptAsync(v3, findings, cancel);
        await BareImportAsync(rig, cancel);
        await DefaultPluginsControlAsync(v3, cancel);

        await rig.FinishAsync(cancel);
        Assert.True(findings.Count is 0, "HX-V3-pins production findings (for the orchestrator):\n" + string.Join('\n', findings) + "\n\nseen:\n" + rig.Seen);
    }

    private static Dictionary<string, IReadOnlyList<PluginFile>> Plugins(MeasureRig rig, string? bare)
    {
        Dictionary<string, IReadOnlyList<PluginFile>> plugins = new(StringComparer.Ordinal) { [V3Home.PinnedName] = V3Home.PluginFolder(rig, Pinned) };
        if (bare is not null)
        {
            plugins["lwbare"] = V3Home.PluginFolder(rig, "bare", "import absent from \"" + bare + "\"; void absent;");
        }

        return plugins;
    }

    private static string Join(IEnumerable<string> lines)
    {
        string text = string.Join('\n', lines);
        return text.Length is 0 ? "(none)" : M7Probe.Clip(text, 4000);
    }

    // ---- part 1 ----

    private static void NpmEntryRefused(V3Home v3)
    {
        PluginPins.Check(v3.Home, v3.Entry);
        // The installed config (update, the off keys formatter/lsp/snapshots/automations = false) with only the plugin list swapped,
        // so the npm entry is the one thing the check can refuse.
        JsonObject npm = JsonNode.Parse(v3.InstalledConfig)!.AsObject();
        npm["plugins"] = new JsonArray("x@^1");
        File.WriteAllText(v3.Home.ConfigFile, npm.ToJsonString());
        LaunchException ex = Assert.Throws<LaunchException>(() => PluginPins.Check(v3.Home, v3.Entry));
        Assert.Contains("npm plugins are not allowed", ex.Message, StringComparison.Ordinal);
        v3.Rig.Note("[part 1] plugins [\"x@^1\"] refused: " + ex.Message);
        File.WriteAllText(v3.Home.ConfigFile, v3.InstalledConfig);
    }

    private static async Task PinnedPluginAsync(V3Home v3, List<string> findings, CancellationToken cancel)
    {
        File.Delete(V3Home.ProbeLog(v3.Rig));
        OpencodeServer? server = await v3.StartAsync(v3.Environment(), cancel);
        Assert.True(server is not null, "the 2.4.2 server did not start on the installed home:\n" + v3.Rig.Seen);
        JsonArray listed = await V3Home.PluginsAsync(server, directory: null, cancel);
        await server.StopAsync(cancel);
        v3.Rig.Note("[part 1] /api/plugin, not builtin: " + Join(V3Home.NotBuiltin(listed)));
        v3.Rig.Note("[part 1] probe log: " + Join(V3Home.ProbeLines(v3.Rig, Pinned)));
        bool active = listed.Any(p => (p?.ToJsonString() ?? string.Empty).Contains("plugins/" + V3Home.PinnedName, StringComparison.Ordinal)
                                      && MeasureRig.Text(p?["state"]?["status"]) is "active");
        if (!active)
        {
            findings.Add("[part 1] the pinned plugin folder " + Path.Combine(v3.Home.Plugins, V3Home.PinnedName)
                + " is not listed active by /api/plugin (the V3 config holds only update and plugins; if loading needs a plugin.use permission, the V3 config cannot carry it): "
                + Join(V3Home.NotBuiltin(listed)));
        }

        CheckStillPasses(v3, "after a start on the freshly installed home", findings);
        OneByteChangeRefused(v3);
    }

    private static void OneByteChangeRefused(V3Home v3)
    {
        string index = Path.Combine(v3.Home.Plugins, V3Home.PinnedName, "index.js");
        byte[] original = File.ReadAllBytes(index);
        byte[] changed = [.. original];
        changed[0] ^= 1;
        File.WriteAllBytes(index, changed);
        LaunchException ex = Assert.Throws<LaunchException>(() => PluginPins.Check(v3.Home, v3.Entry));
        Assert.Contains("hashes to", ex.Message, StringComparison.Ordinal);
        v3.Rig.Note("[part 1] one byte changed, refused: " + ex.Message);
        File.WriteAllBytes(index, original);
    }

    /// <summary>
    /// <c>opencode2 check</c>'s logic (<see cref="Opencode2Runtime.CheckInstalled"/>) on the home; a refusal is a
    /// finding: 2.4.2's own writes would stop the next unit start.
    /// </summary>
    private static void CheckStillPasses(V3Home v3, string when, List<string> findings)
    {
        try
        {
            v3.Rig.Note("opencode2 check " + when + ": passes for " + Opencode2Runtime.CheckInstalled(v3.Home, v3.Versions));
        }
        catch (LaunchException ex)
        {
            findings.Add("opencode2 check " + when + " refuses the home, so the unit's next start would fail: " + ex.Message);
            v3.Rig.Note("opencode2 check " + when + ": REFUSED: " + ex.Message + "\nhome entries:\n" + Join(V3Home.Tree(v3.Home.Root).Where(p => !p.StartsWith("lib/", StringComparison.Ordinal))));
        }
    }

    // ---- part 2 ----

    /// <summary>
    /// Probes in <paramref name="dir"/>: <c>.opencode/plugin/probe.js</c>, <c>.opencode/plugins/probe.js</c>, and an
    /// <c>opencode.json</c> whose <c>plugins</c> lists a probe <em>folder</em> (package.json with main: 2.4.2 drops an
    /// absolute file entry regardless of the switches, MEASURED.md HX-M7-plugin-load, and loads a folder entry,
    /// HX-287-nested-plugin (6)/(8)); <see cref="SwitchesAsync"/> asserts the control row loads it (#307).
    /// </summary>
    private static void PlaceProjectProbes(MeasureRig rig, string dir, string tag)
    {
        foreach (string folder in (string[])["plugin", "plugins"])
        {
            string dot = Directory.CreateDirectory(Path.Combine(dir, ".opencode", folder)).FullName;
            File.WriteAllText(Path.Combine(dot, "probe.js"), V3Home.ProbeModule(rig, tag + "-dotopencode-" + folder));
        }

        string probe = Directory.CreateDirectory(Path.Combine(dir, "v3-config-probe")).FullName;
        foreach (PluginFile file in V3Home.PluginFolder(rig, tag + "-config"))
        {
            File.WriteAllBytes(Path.Combine(probe, file.RelativePath), file.Content);
        }

        File.WriteAllText(Path.Combine(dir, "opencode.json"), new JsonObject { ["plugins"] = new JsonArray(probe) }.ToJsonString());
    }

    private static void RemoveProjectProbes(string dir)
    {
        foreach (string folder in (string[])[".opencode", "v3-config-probe"])
        {
            if (Directory.Exists(Path.Combine(dir, folder)))
            {
                Directory.Delete(Path.Combine(dir, folder), recursive: true);
            }
        }

        File.Delete(Path.Combine(dir, "opencode.json"));
    }

    private static string[] ProbeTags(string tag) => [tag + "-dotopencode-plugin", tag + "-dotopencode-plugins", tag + "-config"];

    /// <summary>
    /// The config probes (the <c>opencode.json</c> folder entries of the home and of the client directory), which the
    /// control row (no project-config switches) must load, so the switches row's "no" for them means something (#307).
    /// </summary>
    private static readonly string[] _configProbes = ["home-config", "client-config"];

    private static async Task SwitchesAsync(V3Home v3, List<string> findings, CancellationToken cancel)
    {
        string client = Directory.CreateDirectory(Path.Combine(v3.Rig.Home.Work, "v3-client")).FullName;
        PlaceProjectProbes(v3.Rig, v3.Home.Root, "home");
        PlaceProjectProbes(v3.Rig, client, "client");
        foreach (bool switches in (bool[])[true, false])
        {
            string label = switches ? "[part 2, the unit's switches]" : "[part 2, control without the project-config switches]";
            string[] loaded = await ProjectProbesAsync(v3, client, v3.Environment(projectSwitches: switches), label, cancel);
            v3.Rig.Note(label + " probes loaded: " + Join(loaded));
            if (switches && loaded.Length > 0)
            {
                findings.Add("[part 2] 2.4.2 loads project config despite OPENCODE_DISABLE_PROJECT_CONFIG and the other switches: " + Join(loaded));
            }

            if (!switches)
            {
                // Not a production finding: a control that does not load the config probes makes the switches row vacuous.
                string[] missing = [.. _configProbes.Where(tag => !loaded.Contains(tag, StringComparer.Ordinal))];
                Assert.True(missing.Length is 0, "[part 2] the control row (no project-config switches) did not load the config probe(s) "
                    + string.Join(", ", missing) + ", so the switches row's \"no\" proves nothing for the config route:\n" + v3.Rig.Seen);
            }
        }

        RemoveProjectProbes(v3.Home.Root);
        RemoveProjectProbes(client);
    }

    /// <summary>
    /// Starts a server in the home with <paramref name="environment"/>, lists the plugins of the home and of a session
    /// whose <c>location.directory</c> is <paramref name="client"/>; the probe tags that logged or were listed.
    /// </summary>
    private static async Task<string[]> ProjectProbesAsync(V3Home v3, string client, IReadOnlyDictionary<string, string?> environment, string label, CancellationToken cancel)
    {
        File.Delete(V3Home.ProbeLog(v3.Rig));
        OpencodeServer? server = await v3.StartAsync(environment, cancel);
        Assert.True(server is not null, label + " the server did not start:\n" + v3.Rig.Seen);
        JsonArray home = await V3Home.PluginsAsync(server, directory: null, cancel);
        using (OpencodeApi api = server.Api(client))
        {
            OpencodeApi.Answer created = await api.SendAsync(HttpMethod.Post, "/api/session",
                new JsonObject { ["id"] = MeasureRig.NewId("ses_"), ["location"] = new JsonObject { ["directory"] = client } }, cancel);
            v3.Rig.Note(label + " session in " + client + ": " + created.Status.ToString(System.Globalization.CultureInfo.InvariantCulture) + " location " + created.Json?["data"]?["location"]?.ToJsonString());
        }

        JsonArray inClient = await V3Home.PluginsAsync(server, client, cancel);
        await server.StopAsync(cancel);
        string[] listed = [.. V3Home.NotBuiltin(home).Concat(V3Home.NotBuiltin(inClient)).Where(p => !p.Contains("plugins/" + V3Home.PinnedName, StringComparison.Ordinal))];
        v3.Rig.Note(label + " listed besides the pinned plugin: " + Join(listed));
        string[] logged = [.. ProbeTags("home").Concat(ProbeTags("client")).Where(t => V3Home.ProbeLines(v3.Rig, t).Length > 0)];
        return [.. logged, .. listed];
    }

    // ---- part 3 ----

    private static async Task RuntimeFilesAsync(V3Home v3, CancellationToken cancel)
    {
        string preload = Path.Combine(v3.Rig.Home.Root, "v3-preload.js");
        string preloadLog = Path.Combine(v3.Rig.Home.Root, "v3-preload.log");
        await File.WriteAllTextAsync(preload, "import { appendFileSync } from \"node:fs\";\nappendFileSync(" + JsonValue.Create(preloadLog).ToJsonString() + ", \"preloaded\\n\");\n", cancel);
        string bunfig = Path.Combine(v3.Home.Root, "bunfig.toml");
        string dotenv = Path.Combine(v3.Home.Root, ".env");
        await File.WriteAllTextAsync(bunfig, "preload = [" + JsonValue.Create(preload).ToJsonString() + "]\n", cancel);
        await File.WriteAllTextAsync(dotenv, "LW_V3_ENV_PROBE=from-dotenv\n", cancel);

        // Not a measurement: the allow-list refuses this home before any server start.
        LaunchException ex = Assert.Throws<LaunchException>(() => PluginPins.Check(v3.Home, v3.Entry));
        Assert.Contains(" exists: the v2 home may hold only", ex.Message, StringComparison.Ordinal);
        v3.Rig.Note("[part 3] the home with bunfig.toml and .env is refused: " + ex.Message);

        File.Delete(V3Home.ProbeLog(v3.Rig));
        OpencodeServer? server = await v3.StartAsync(v3.Environment(), cancel);
        if (server is not null)
        {
            _ = await V3Home.PluginsAsync(server, directory: null, cancel);
            await server.StopAsync(cancel);
        }

        v3.Rig.Note("[part 3] bunfig.toml preload in the server's working directory ran: " + (File.Exists(preloadLog) ? "YES" : "no"));
        v3.Rig.Note("[part 3] .env read (the pinned probe's LW_V3_ENV_PROBE): " + Join(V3Home.ProbeLines(v3.Rig, Pinned)));
        File.Delete(bunfig);
        File.Delete(dotenv);
    }

    private static async Task BareImportAsync(MeasureRig rig, CancellationToken cancel)
    {
        // No network cut: bwrap --unshare-net for one server would also cut the loopback the case talks to it over. The
        // package name is random and absent from the registry, so an install attempt shows in the server's output or as a
        // node_modules folder, never as loaded code.
        string package = "@lw-v3-absent/pkg-" + RandomNumberGenerator.GetHexString(12, lowercase: true);
        V3Home v3;
        try
        {
            v3 = await V3Home.InstallAsync(rig, Plugins(rig, package), cancel);
        }
        catch (LaunchException ex)
        {
            rig.Note("[part 3] bare import not measured: the reinstall with the bare-import plugin is refused: " + ex.Message);
            return;
        }

        SortedSet<string> before = V3Home.Tree(v3.Home.Root);
        OpencodeServer? server = await v3.StartAsync(v3.Environment(), cancel);
        if (server is null)
        {
            rig.Note("[part 3] bare import: the server did not start");
            return;
        }

        JsonArray listed = await V3Home.PluginsAsync(server, directory: null, cancel);
        await server.StopAsync(cancel);
        SortedSet<string> added = V3Home.Tree(v3.Home.Root);
        added.ExceptWith(before);
        rig.Note("[part 3] bare import of " + package + ": plugins " + Join(V3Home.NotBuiltin(listed)));
        rig.Note("[part 3] bare import: server lines naming install, the package or a registry:\n" + Join(server.Output.Split('\n')
            .Where(l => l.Contains("install", StringComparison.OrdinalIgnoreCase) || l.Contains("lw-v3-absent", StringComparison.Ordinal) || l.Contains("registry", StringComparison.OrdinalIgnoreCase))));
        rig.Note("[part 3] bare import: new entries in the home: " + Join(added.Where(p => !p.StartsWith(".local/share/opencode/", StringComparison.Ordinal))));
        await File.WriteAllTextAsync(v3.Home.ConfigFile, v3.InstalledConfig, cancel);
    }

    // ---- part 4 ----

    private static async Task AncestorAsync(V3Home v3, List<string> findings, CancellationToken cancel)
    {
        string ancestor = v3.Rig.Home.Root;
        PlaceProjectProbes(v3.Rig, ancestor, "ancestor");
        File.Delete(V3Home.ProbeLog(v3.Rig));
        OpencodeServer? server = await v3.StartAsync(v3.Environment(), cancel);
        Assert.True(server is not null, "[part 4a] the server did not start:\n" + v3.Rig.Seen);
        JsonArray listed = await V3Home.PluginsAsync(server, directory: null, cancel);
        await server.StopAsync(cancel);
        RemoveProjectProbes(ancestor);
        string[] loaded =
        [
            .. ProbeTags("ancestor").Where(t => V3Home.ProbeLines(v3.Rig, t).Length > 0),
            .. V3Home.NotBuiltin(listed).Where(p => p.Contains("ancestor", StringComparison.Ordinal) || p.Contains(".opencode", StringComparison.Ordinal)),
        ];
        v3.Rig.Note("[part 4a] probes in the ancestor " + ancestor + " loaded: " + Join(loaded));
        if (loaded.Length is 0)
        {
            return;
        }

        findings.Add("[part 4a] 2.4.2 with the unit's environment loads a probe from an ancestor folder of the v2 home: " + Join(loaded));
    }

    private static async Task StartAndPromptAsync(V3Home v3, List<string> findings, CancellationToken cancel)
    {
        SortedSet<string> before = V3Home.Tree(v3.Home.Root);
        // Measurement only: the stub provider block is not a V3 key; the installed config is put back before the check.
        v3.Rig.Home.WriteConfig(v3.Rig.Stub.BaseUrl);
        OpencodeServer? server = await v3.StartAsync(v3.Environment(), cancel);
        Assert.True(server is not null, "[part 4b] the server did not start:\n" + v3.Rig.Seen);
        using (OpencodeApi api = server.Api(v3.Rig.Home.Work))
        {
            string id = MeasureRig.NewId("ses_");
            _ = await v3.Rig.CreateSessionAsync(api, id, metadata: null, cancel);
            await v3.Rig.PromptAsync(api, id, "say done", cancel);
            v3.Rig.Note("[part 4b] the prompt reached the stub: " + (await v3.Rig.WaitAgentCallsAboveAsync(0, TimeSpan.FromSeconds(60), cancel) ? "yes" : "NO"));
        }

        JsonArray listed = await V3Home.PluginsAsync(server, directory: null, cancel);
        await server.StopAsync(cancel);
        NoteWrites(v3, before, listed);
        await File.WriteAllTextAsync(v3.Home.ConfigFile, v3.InstalledConfig, cancel);
        CheckStillPasses(v3, "after a start and one prompt with the unit's environment", findings);
    }

    private static void NoteWrites(V3Home v3, SortedSet<string> before, JsonArray listed)
    {
        SortedSet<string> added = V3Home.Tree(v3.Home.Root);
        added.ExceptWith(before);
        v3.Rig.Note("[part 4b] new entries in .cache: " + Join(added.Where(p => p.StartsWith(".cache/", StringComparison.Ordinal))));
        v3.Rig.Note("[part 4b] new entries in .local (outside the database files): " + Join(added.Where(p => p.StartsWith(".local/", StringComparison.Ordinal)).Take(200)));
        v3.Rig.Note("[part 4b] default or other non-builtin plugins with OPENCODE_DISABLE_DEFAULT_PLUGINS=1: " + Join(V3Home.NotBuiltin(listed)));
        bool sdk = added.Any(p => p.StartsWith(".cache/opencode/node_modules", StringComparison.Ordinal));
        v3.Rig.Note("[part 4b] providers: the stub uses @ai-sdk/openai-compatible; " + (sdk ? "2.4.2 INSTALLED an SDK into .cache/opencode/node_modules" : "no SDK was installed into .cache/opencode (bundled in the binary)"));
        string snapshot = Path.Combine(v3.Home.DataHome, "opencode", "snapshot");
        v3.Rig.Note("[part 4b] .local/share/opencode/snapshot (git run by 2.4.2): " + (Directory.Exists(snapshot) ? "exists: " + Join(V3Home.Tree(snapshot).Take(20)) : "absent"));
    }

    private static async Task DefaultPluginsControlAsync(V3Home v3, CancellationToken cancel)
    {
        SortedSet<string> before = V3Home.Tree(v3.Home.CacheHome);
        OpencodeServer? server = await v3.StartAsync(v3.Environment(defaultPluginsOff: false), cancel);
        if (server is null)
        {
            v3.Rig.Note("[part 4b control] without OPENCODE_DISABLE_DEFAULT_PLUGINS: the server did not start");
            return;
        }

        JsonArray listed = await V3Home.PluginsAsync(server, directory: null, cancel);
        await server.StopAsync(cancel);
        SortedSet<string> added = V3Home.Tree(v3.Home.CacheHome);
        added.ExceptWith(before);
        v3.Rig.Note("[part 4b control] without OPENCODE_DISABLE_DEFAULT_PLUGINS: non-builtin plugins " + Join(V3Home.NotBuiltin(listed)) + "; new entries in .cache: " + Join(added.Take(100)));
    }
}
