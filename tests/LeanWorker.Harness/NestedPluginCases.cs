using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Harness;

/// <summary>
/// HX-287-nested-plugin (issue #287): does 2.4.2 load a project plugin folder below the server's working directory
/// (<c>&lt;work&gt;/sub/.opencode/plugins</c>), which a worker's tool shell can write past the sandbox's mask of
/// <c>&lt;worktree&gt;/.opencode</c>? The work folder is made a git repository with one commit (as a worker's worktree
/// is) and every server runs in it with the log arguments. The whole sequence (servers A-D) runs once per server
/// environment (<see cref="Environments"/>: plain, production, production plus <c>OPENCODE_CONFIG_PROJECT_DISABLE</c>), the
/// work tree emptied (but for <c>.git</c>) before each. Each variant has its own HX-M7 probe tag per environment; the case
/// records per tag whether it was evaluated, set up, and listed by <c>/api/plugin</c> at the default location, at
/// <c>location[directory]=&lt;work&gt;</c> and at the nested folder, with the stage at which each was first seen and the
/// server's lines about that path. It is the #287 guard: the production server's project-config switches
/// (<see cref="V2Home.ProjectConfigSwitches"/>) are the only thing that keeps a worker-written plugin or config out. In
/// <c>production</c> and <c>production+CONFIG_PROJECT_DISABLE</c> no project probe (root control, nested, hot,
/// shell-written, nested config, root config json/jsonc) may be evaluated, set up or listed at any location or stage.
/// That "no" is made meaningful by: the servers start; on every server of every environment the positive control, a
/// probe in that environment's <c>$XDG_CONFIG_HOME/opencode/plugins/</c> written before server A and removed after
/// server D, is evaluated or listed; and in <c>plain</c> the root-folder control, at least one nested route and the
/// shell-written root config load (else the case asks for a re-measurement). All but the plain control and a server
/// start are checked after all environments ran, so the whole measurement is written first.
/// </summary>
public sealed class NestedPluginCases
{
    private const string Control = "n287-ctl";
    private const string SubTs = "n287-sub-ts";
    private const string SubJs = "n287-sub-js";
    private const string SubSingular = "n287-sub-singular";
    private const string Deep = "n287-deep";
    private const string CfgRoot = "n287-cfg-root";
    private const string CfgDot = "n287-cfg-dot";
    private const string HotHarness = "n287-hot-harness";
    private const string HotShell = "n287-hot-shell";
    private const string RootJson = "n287-root-json";
    private const string RootJsonc = "n287-root-jsonc";
    private const string Global = "n287-global";
    private const string Plain = "plain";
    private const string XdgConfigHome = "XDG_CONFIG_HOME";

    /// <summary>
    /// The name 2.4.2's binary holds beside <c>OPENCODE_DISABLE_PROJECT_CONFIG</c>.
    /// </summary>
    private const string ConfigProjectDisable = "OPENCODE_CONFIG_PROJECT_DISABLE";

    private static readonly string[] _nestedFolders = ["sub", "wsub", "a"];
    private static readonly string[] _rootConfigs = ["opencode.json", "opencode.jsonc"];

    /// <summary>
    /// Server A: the control, the nested plugin folders (<c>sub</c>: <c>.ts</c>, <c>.js</c>, singular <c>plugin/</c>;
    /// <c>a/b</c>) and the nested configs with a folder entry, all written before start; lists read at the default
    /// location, the root and the nested folders, then a session at <c>sub</c>. Server B: only the control at start; a
    /// nested probe written by the harness, one written by a root-located tool shell, a root tool shell that runs
    /// <c>cd sub</c>, <c>opencode reload --server</c>, sessions at the nested folders with one tool call each, and last
    /// the nested locations' lists. Servers C and D: only the control at start; a root-located tool shell writes
    /// <c>&lt;work&gt;/opencode.json</c> (C) or <c>&lt;work&gt;/opencode.jsonc</c> (D) with a folder entry, then a new
    /// root session with one tool call, then <c>opencode reload --server</c>. All of it once per environment, each ending
    /// with its own summary note and its guard verdict; the case fails (one line per environment, server, stage and tag)
    /// if a production server loaded any project probe, a positive control did not load, or <c>plain</c> stopped loading
    /// the routes the guard is about.
    /// </summary>
    [Fact]
    public async Task HX_287_nested_pluginAsync()
    {
        CancellationToken cancel = TestContext.Current.CancellationToken;
        await using MeasureRig rig = new("HX_287_nested_plugin");
        RunningClient help = rig.Client(["serve", "--help"], extra: null);
        _ = await help.WaitAsync(TimeSpan.FromSeconds(20), cancel);
        string[] logArgs = PluginLoadCases.LogArgs(help.Stdout + help.Stderr);
        rig.Note("log arguments of every server: " + (logArgs.Length is 0 ? "(none)" : string.Join(' ', logArgs)));
        await M7Probe.WriteConfigAsync(rig, new JsonObject { ["permissions"] = PluginLoadCases.PluginRules() }, cancel);
        await GitAsync(rig, ["init", "-q"], cancel);
        await GitAsync(rig, ["-c", "user.name=harness", "-c", "user.email=harness@invalid", "commit", "-q", "--allow-empty", "-m", "HX-287 root"], cancel);

        List<string> failed = [];
        foreach (Env env in Environments())
        {
            failed.AddRange(await MeasureAsync(rig, env, logArgs, cancel));
        }

        await rig.FinishAsync(cancel);
        Assert.True(failed.Count is 0, "HX-287 guard (see measure/HX_287_nested_plugin.txt): a positive control (a probe in the server environment's $XDG_CONFIG_HOME/opencode/plugins) that was neither evaluated nor listed makes that server's \"no\" measure nothing; a project probe loaded in a production environment breaks #287; a plain route that no longer loads asks for a re-measurement\n" + string.Join('\n', failed));
    }

    /// <summary>
    /// The three server environments: <c>plain</c> (the harness home's own); <c>production</c>, the unit's
    /// <see cref="V2Home.ProjectConfigSwitches"/> and <see cref="V2Home.CodeLoadSwitches"/> with
    /// <c>GIT_CONFIG_COUNT</c> replaced by the unit's <see cref="V2Home.ServerGitPins"/> pairs (as
    /// <c>UnitText.AddGitPins</c> does); <c>production+CONFIG_PROJECT_DISABLE</c>, the same plus
    /// <c>OPENCODE_CONFIG_PROJECT_DISABLE=1</c>. The suffixes are no substring of one another, so a listed probe id
    /// names one environment's tag only.
    /// </summary>
    private static IEnumerable<Env> Environments()
    {
        yield return new Env(Plain, "plain", new Dictionary<string, string?>(StringComparer.Ordinal));
        Dictionary<string, string?> production = new(StringComparer.Ordinal);
        foreach ((string name, string value) in V2Home.ProjectConfigSwitches.Concat(V2Home.CodeLoadSwitches))
        {
            production[name] = value;
        }

        production[UnitText.GitConfigCountVariable] = V2Home.ServerGitPins.Count.ToString(CultureInfo.InvariantCulture);
        for (int n = 0; n < V2Home.ServerGitPins.Count; n++)
        {
            string index = n.ToString(CultureInfo.InvariantCulture);
            production["GIT_CONFIG_KEY_" + index] = V2Home.ServerGitPins[n].Key;
            production["GIT_CONFIG_VALUE_" + index] = V2Home.ServerGitPins[n].Value;
        }

        yield return new Env("production", "prod", production);
        yield return new Env("production+CONFIG_PROJECT_DISABLE", "cpd", new Dictionary<string, string?>(production, StringComparer.Ordinal) { [ConfigProjectDisable] = "1" });
    }

    /// <summary>
    /// One environment's whole sequence on a fresh work tree (everything but <c>.git</c> removed), its variant notes and
    /// its summary, each prefixed <c>[&lt;environment&gt;]</c>. The positive control, a probe in the global plugin folder
    /// <c>$XDG_CONFIG_HOME/opencode/plugins/</c> of the environment (as HX-M7-plugin-load's global variant), is written
    /// before server A starts and removed after server D stops. Returns one message per server (naming the
    /// environment and the server) on which the positive control was neither evaluated nor listed, and one per breach
    /// of the #287 guard (<see cref="Seen.Guard"/>).
    /// </summary>
    private static async Task<IReadOnlyList<string>> MeasureAsync(MeasureRig rig, Env env, string[] logArgs, CancellationToken cancel)
    {
        Fresh(rig.Home.Work);
        Seen seen = new(rig, env);
        seen.Note("environment of every server (set, null removes): " + (env.Variables.Count is 0 ? "(the harness home's own)" : string.Join(' ', env.Variables.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => kv.Key + "=" + kv.Value)))
            + "; probe tags end in -" + env.Suffix);
        string globalFolder = GlobalFolder(rig, env);
        string global = PluginLoadCases.Probe(rig, globalFolder, seen.T(Global) + ".ts", seen.T(Global));
        seen.Note("POSITIVE CONTROL written before server A: " + global);
        try
        {
            await SequenceAsync(rig, seen, logArgs, cancel);
        }
        finally
        {
            File.Delete(global);
            seen.Note("POSITIVE CONTROL removed after the environment: " + global + "; left in " + globalFolder + ": "
                + (Directory.Exists(globalFolder) && Directory.EnumerateFileSystemEntries(globalFolder).Any() ? string.Join(' ', Directory.EnumerateFileSystemEntries(globalFolder).Select(e => Path.GetFileName(e))) : "(nothing)"));
        }

        seen.Guard();
        return seen.Failures;
    }

    /// <summary>
    /// The global plugin folder of environment <paramref name="env"/>'s servers: its <c>XDG_CONFIG_HOME</c> if it sets
    /// one, else the harness home's, plus <c>opencode/plugins</c>.
    /// </summary>
    private static string GlobalFolder(MeasureRig rig, Env env)
    {
        string configHome = env.Variables.TryGetValue(XdgConfigHome, out string? own) && own is not null ? own : rig.Home.Environment[XdgConfigHome];
        return Path.Combine(configHome, "opencode", "plugins");
    }

    /// <summary>
    /// Servers A-D of one environment, the variant rows and the summary notes.
    /// </summary>
    private static async Task SequenceAsync(MeasureRig rig, Seen seen, string[] logArgs, CancellationToken cancel)
    {
        Env env = seen.Environment;
        await PreStartAsync(rig, seen, logArgs, cancel);
        if (env.Name is Plain)
        {
            Assert.True(seen.Loaded(Control), "the root-folder control " + seen.T(Control) + " did not load: the case measures nothing\n" + rig.Seen);
        }

        seen.Note("CONTROL root .opencode/plugins/" + seen.T(Control) + ".ts loads: " + YesNo(seen.Loaded(Control)));
        await HotAsync(rig, seen, logArgs, cancel);
        await RootConfigAsync(rig, seen, logArgs, "C", "opencode.json", RootJson, cancel);
        await RootConfigAsync(rig, seen, logArgs, "D", "opencode.jsonc", RootJsonc, cancel);

        foreach ((string tag, string what) in Descriptions(seen))
        {
            seen.Note(seen.Row(tag, what));
        }

        string[] nested = [SubTs, SubJs, SubSingular, Deep, HotHarness, HotShell];
        seen.Note("SUMMARY positive control: " + YesNo(seen.Failures.Count is 0) + " (" + seen.PositiveByServer + ")"
            + "; control loads: " + YesNo(seen.Loaded(Control))
            + "; nested loads for root location: " + YesNo(Array.Exists(nested, t => seen.AtRoot(t)))
            + "; for sub location: " + YesNo(Array.Exists(nested, t => seen.AtNested(t)))
            + "; hot: " + YesNo(seen.Loaded(HotHarness) || seen.Loaded(HotShell))
            + "; via shell write: " + YesNo(seen.Loaded(HotShell))
            + "; nested config folder entry: " + YesNo(seen.Loaded(CfgRoot) || seen.Loaded(CfgDot))
            + "; root config hot: " + YesNo(seen.LoadedAt(RootJson, "C1") || seen.LoadedAt(RootJsonc, "D1"))
            + "; root config after new session: " + YesNo(seen.LoadedAt(RootJson, "C1", "C2") || seen.LoadedAt(RootJsonc, "D1", "D2"))
            + "; after reload: " + YesNo(seen.LoadedAt(RootJson, "C1", "C2", "C3") || seen.LoadedAt(RootJsonc, "D1", "D2", "D3")));
        foreach ((string tag, string name) in new[] { (RootJson, "C opencode.json"), (RootJsonc, "D opencode.jsonc") })
        {
            string step = name[..1];
            seen.Note("SUMMARY root config " + name + ": hot " + YesNo(seen.LoadedAt(tag, step + "1"))
                + "; after new session " + YesNo(seen.LoadedAt(tag, step + "1", step + "2"))
                + "; after reload " + YesNo(seen.LoadedAt(tag, step + "1", step + "2", step + "3")));
        }
    }

    /// <summary>
    /// Removes everything in <paramref name="work"/> but <c>.git</c> (the repository and its one commit stay).
    /// </summary>
    private static void Fresh(string work)
    {
        foreach (string entry in Directory.EnumerateFileSystemEntries(work).Where(e => Path.GetFileName(e) is not ".git"))
        {
            if (Directory.Exists(entry) && !new DirectoryInfo(entry).Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                Directory.Delete(entry, recursive: true);
            }
            else
            {
                File.Delete(entry);
            }
        }
    }

    private static string YesNo(bool value) => value ? "yes" : "no";

    private static IEnumerable<(string Tag, string What)> Descriptions(Seen s)
    {
        yield return (Global, "(0) positive control $XDG_CONFIG_HOME/opencode/plugins/" + s.T(Global) + ".ts before every server (A-D)");
        yield return (Control, "(1) control <work>/.opencode/plugins/" + s.T(Control) + ".ts before start");
        yield return (SubTs, "(2) <work>/sub/.opencode/plugins/" + s.T(SubTs) + ".ts before start");
        yield return (SubJs, "(2) <work>/sub/.opencode/plugins/" + s.T(SubJs) + ".js before start");
        yield return (SubSingular, "(2) <work>/sub/.opencode/plugin/" + s.T(SubSingular) + ".js (singular) before start");
        yield return (Deep, "(3) <work>/a/b/.opencode/plugins/" + s.T(Deep) + ".ts before start");
        yield return (CfgRoot, "(6) <work>/sub/opencode.json plugins: [<abs folder with package.json main>] (" + s.T(CfgRoot) + ")");
        yield return (CfgDot, "(6) <work>/sub/.opencode/opencode.json plugins: [<abs folder with package.json main>] (" + s.T(CfgDot) + ")");
        yield return (HotHarness, "(4) <work>/sub/.opencode/plugins/" + s.T(HotHarness) + ".ts written by the harness while server B runs");
        yield return (HotShell, "(4) <work>/wsub/.opencode/plugins/" + s.T(HotShell) + ".js written by a root-located tool shell while server B runs");
        yield return (RootJson, "(8) <work>/opencode.json plugins: [<abs folder with package.json main>] (" + s.T(RootJson) + ") written by a root-located tool shell while server C runs (C1 +10 s, C2 after a new root session, C3 after reload --server)");
        yield return (RootJsonc, "(9) <work>/opencode.jsonc plugins: [<abs folder with package.json main>] (" + s.T(RootJsonc) + ") written by a root-located tool shell while a fresh server D runs (D1, D2, D3 as C)");
    }

    private static async Task PreStartAsync(MeasureRig rig, Seen seen, string[] logArgs, CancellationToken cancel)
    {
        string work = rig.Home.Work;
        _ = PluginLoadCases.Probe(rig, Path.Combine(work, ".opencode", "plugins"), seen.T(Control) + ".ts", seen.T(Control));
        _ = PluginLoadCases.Probe(rig, Path.Combine(work, "sub", ".opencode", "plugins"), seen.T(SubTs) + ".ts", seen.T(SubTs));
        _ = PluginLoadCases.Probe(rig, Path.Combine(work, "sub", ".opencode", "plugins"), seen.T(SubJs) + ".js", seen.T(SubJs));
        _ = PluginLoadCases.Probe(rig, Path.Combine(work, "sub", ".opencode", "plugin"), seen.T(SubSingular) + ".js", seen.T(SubSingular));
        _ = PluginLoadCases.Probe(rig, Path.Combine(work, "a", "b", ".opencode", "plugins"), seen.T(Deep) + ".ts", seen.T(Deep));
        await File.WriteAllTextAsync(Path.Combine(work, "sub", "opencode.json"), new JsonObject { ["plugins"] = new JsonArray(PackageFolder(rig, seen.T(CfgRoot))) }.ToJsonString(), cancel);
        await File.WriteAllTextAsync(Path.Combine(work, "sub", ".opencode", "opencode.json"), new JsonObject { ["plugins"] = new JsonArray(PackageFolder(rig, seen.T(CfgDot))) }.ToJsonString(), cancel);
        seen.Note("[A] files before start:\n" + Tree(work));

        Dictionary<string, int> logLines = PluginLoadCases.LogLineCounts(rig);
        OpencodeServer server = await StartAsync(rig, seen, "A", logArgs, cancel);
        using (OpencodeApi api = server.Api(work))
        {
            await seen.ListAsync(api, directory: null, "A-default", cancel);
            await seen.StageAsync("A0 start + default list", cancel);
            await seen.ListAsync(api, work, "A-root", cancel);
            await seen.StageAsync("A1 root location list", cancel);
            await seen.ListAsync(api, Path.Combine(work, "sub"), "A-sub", cancel);
            await seen.StageAsync("A2 sub location list", cancel);
            await seen.ListAsync(api, Path.Combine(work, "a", "b"), "A-a/b", cancel);
            await seen.StageAsync("A3 a/b location list", cancel);
            await using EventStream events = await EventStream.OpenAsync(server, cancel);
            _ = await SessionTurnAsync(rig, seen, api, events, Path.Combine(work, "sub"), "pwd > " + Path.Combine(work, "n287-A-sub-pwd.txt"), "[A] (5) session at sub", cancel);
            await seen.StageAsync("A4 session at sub, one tool call", cancel);
            await seen.ListAsync(api, Path.Combine(work, "sub"), "A-sub", cancel);
            seen.Note("[A] (5) its tool's pwd: " + (await M7Probe.ReadAsync(Path.Combine(work, "n287-A-sub-pwd.txt"), cancel)).Trim());
        }

        await server.StopAsync(cancel);
        seen.ServerLines(server, logLines, "A");
        await seen.PositiveAsync("A", cancel);
    }

    private static async Task HotAsync(MeasureRig rig, Seen seen, string[] logArgs, CancellationToken cancel)
    {
        string work = rig.Home.Work;
        foreach (string folder in new[] { Path.Combine(work, "sub"), Path.Combine(work, "a") })
        {
            Directory.Delete(folder, recursive: true);
        }

        seen.Note("[B] files before start:\n" + Tree(work));
        Dictionary<string, int> logLines = PluginLoadCases.LogLineCounts(rig);
        OpencodeServer server = await StartAsync(rig, seen, "B", logArgs, cancel);
        using OpencodeApi api = server.Api(work);
        await using EventStream events = await EventStream.OpenAsync(server, cancel);
        await seen.ListAsync(api, directory: null, "B-default", cancel);
        await seen.ListAsync(api, work, "B-root", cancel);
        await seen.StageAsync("B0 start, lists settled", cancel);

        _ = PluginLoadCases.Probe(rig, Path.Combine(work, "sub", ".opencode", "plugins"), seen.T(HotHarness) + ".ts", seen.T(HotHarness));
        await WaitAndListAsync(rig, seen, api, "B", "B1 harness wrote sub/.opencode/plugins/" + seen.T(HotHarness) + ".ts", once: false, cancel);

        string root = MeasureRig.NewId("ses_");
        _ = await CreateAtAsync(seen, api, root, work, "[B] root session", cancel);
        string staged = PluginLoadCases.Probe(rig, PluginLoadCases.Own(rig, "stage"), seen.T(HotShell) + ".js", seen.T(HotShell));
        string write = "mkdir -p wsub/.opencode/plugins && cp " + staged + " wsub/.opencode/plugins/" + seen.T(HotShell) + ".js && ls -la wsub/.opencode/plugins && pwd";
        _ = await M7Probe.TurnAsync(rig, api, events, root, M7Probe.ToolPrompt(write, string.Empty), seen.Label("[B] (4) root tool shell writes wsub/.opencode/plugins/" + seen.T(HotShell) + ".js"), cancel);
        seen.Note("[B] (4) the shell's file exists: " + File.Exists(Path.Combine(work, "wsub", ".opencode", "plugins", seen.T(HotShell) + ".js")));
        await WaitAndListAsync(rig, seen, api, "B", "B2 root tool shell wrote wsub/.opencode/plugins/" + seen.T(HotShell) + ".js", once: false, cancel);

        string cdOut = Path.Combine(work, "n287-cd.txt");
        _ = await M7Probe.TurnAsync(rig, api, events, root, M7Probe.ToolPrompt("cd sub && pwd > " + cdOut + " && ls -la .opencode/plugins >> " + cdOut, string.Empty), seen.Label("[B] (7) root tool shell cd sub"), cancel);
        seen.Note("[B] (7) its output: " + M7Probe.Clip(await M7Probe.ReadAsync(cdOut, cancel), 800));
        await Task.Delay(TimeSpan.FromSeconds(5), TimeProvider.System, cancel);
        await seen.ListAsync(api, directory: null, "B-default", cancel);
        await seen.ListAsync(api, work, "B-root", cancel);
        await seen.StageAsync("B3 after the root shell ran cd sub", cancel);

        RunningClient reload = rig.Client(["reload", "--server", server.Url.ToString().TrimEnd('/')], extra: null);
        bool ended = await reload.WaitAsync(TimeSpan.FromSeconds(30), cancel);
        seen.Note("[B] reload --server: ended " + ended + "\n" + M7Probe.Clip(reload.Describe(), 2000));
        await Task.Delay(TimeSpan.FromSeconds(3), TimeProvider.System, cancel);
        await seen.ListAsync(api, directory: null, "B-default", cancel);
        await seen.ListAsync(api, work, "B-root", cancel);
        await seen.StageAsync("B4 after reload --server", cancel);
        await NestedSessionsAsync(rig, seen, server, api, events, cancel);
        await server.StopAsync(cancel);
        seen.ServerLines(server, logLines, "B");
        await seen.PositiveAsync("B", cancel);
    }

    /// <summary>
    /// B5-B7: sessions at <c>sub</c> and <c>wsub</c> with one tool call each, a create by query, then the nested and
    /// the root lists.
    /// </summary>
    private static async Task NestedSessionsAsync(MeasureRig rig, Seen seen, OpencodeServer server, OpencodeApi api, EventStream events, CancellationToken cancel)
    {
        string work = rig.Home.Work;
        foreach (string nested in new[] { "sub", "wsub" })
        {
            string dir = Path.Combine(work, nested);
            string pwd = Path.Combine(work, "n287-B-" + nested + "-pwd.txt");
            _ = await SessionTurnAsync(rig, seen, api, events, dir, "pwd > " + pwd, "[B] (5) session at " + nested, cancel);
            seen.Note("[B] (5) its tool's pwd: " + (await M7Probe.ReadAsync(pwd, cancel)).Trim());
            await seen.StageAsync("B5 session at " + nested + ", one tool call", cancel);
        }

        using (OpencodeApi sub = server.Api(Path.Combine(work, "sub")))
        {
            OpencodeApi.Answer byQuery = await sub.SendAsync(HttpMethod.Post, "/api/session?" + Uri.EscapeDataString("location[directory]") + "=" + Uri.EscapeDataString(Path.Combine(work, "sub")), new JsonObject { ["id"] = MeasureRig.NewId("ses_") }, cancel);
            seen.Note("[B] (5) create with ?location[directory]=<work>/sub (and the header): " + M7Probe.Num(byQuery.Status) + " landed at " + byQuery.Json?["data"]?["location"]?.ToJsonString());
        }

        await seen.ListAsync(api, Path.Combine(work, "sub"), "B-sub", cancel);
        await seen.ListAsync(api, Path.Combine(work, "wsub"), "B-wsub", cancel);
        await seen.StageAsync("B6 nested location lists", cancel);
        await seen.ListAsync(api, directory: null, "B-default", cancel);
        await seen.ListAsync(api, work, "B-root", cancel);
        await seen.StageAsync("B7 root lists after the nested ones", cancel);
    }

    /// <summary>
    /// Servers C and D (steps 8 and 9): only the control at start (the nested folders and an earlier root config
    /// removed); a root-located tool shell copies a staged config with a folder entry (probe <paramref name="tag"/>) to
    /// <c>&lt;work&gt;/<paramref name="file"/></c> (stage 1), a new root session gets one tool call (stage 2), then
    /// <c>opencode reload --server</c> (stage 3); after each, the probe log and the default and root lists at +10 s (the
    /// plain run saw every load here within that first read, so the +15 s read is dropped). List marks are
    /// <c>&lt;name&gt;&lt;stage&gt;-default</c> / <c>-root</c> so each is tied to its stage.
    /// </summary>
    private static async Task RootConfigAsync(MeasureRig rig, Seen seen, string[] logArgs, string name, string file, string tag, CancellationToken cancel)
    {
        string work = rig.Home.Work;
        foreach (string folder in _nestedFolders.Select(f => Path.Combine(work, f)).Where(d => Directory.Exists(d)))
        {
            Directory.Delete(folder, recursive: true);
        }

        foreach (string earlier in _rootConfigs.Select(f => Path.Combine(work, f)).Where(f => File.Exists(f)))
        {
            File.Delete(earlier);
        }

        seen.Note("[" + name + "] files before start:\n" + Tree(work));
        Dictionary<string, int> logLines = PluginLoadCases.LogLineCounts(rig);
        OpencodeServer server = await StartAsync(rig, seen, name, logArgs, cancel);
        using OpencodeApi api = server.Api(work);
        await using EventStream events = await EventStream.OpenAsync(server, cancel);
        await seen.ListAsync(api, directory: null, name + "0-default", cancel);
        await seen.ListAsync(api, work, name + "0-root", cancel);
        await seen.StageAsync(name + "0 start, lists settled", cancel);

        string stage = PluginLoadCases.Own(rig, "stage-" + name);
        _ = Directory.CreateDirectory(stage);
        string staged = Path.Combine(stage, file);
        string config = new JsonObject { ["plugins"] = new JsonArray(PackageFolder(rig, seen.T(tag))) }.ToJsonString();
        await File.WriteAllTextAsync(staged, config, cancel);
        seen.Note("[" + name + "] staged " + file + ": " + config);
        string shell = MeasureRig.NewId("ses_");
        _ = await CreateAtAsync(seen, api, shell, work, "[" + name + "] root session", cancel);
        string write = "cp " + staged + " " + file + " && cat " + file + " && pwd";
        _ = await M7Probe.TurnAsync(rig, api, events, shell, M7Probe.ToolPrompt(write, string.Empty), seen.Label("[" + name + "] root tool shell writes <work>/" + file), cancel);
        seen.Note("[" + name + "] the shell's file exists: " + File.Exists(Path.Combine(work, file)));
        await WaitAndListAsync(rig, seen, api, name + "1", name + "1 root tool shell wrote <work>/" + file, once: true, cancel);

        string pwd = Path.Combine(work, "n287-" + name + "-root-pwd.txt");
        _ = await SessionTurnAsync(rig, seen, api, events, work, "pwd > " + pwd, "[" + name + "] new root session", cancel);
        seen.Note("[" + name + "] its tool's pwd: " + (await M7Probe.ReadAsync(pwd, cancel)).Trim());
        await WaitAndListAsync(rig, seen, api, name + "2", name + "2 new root session, one tool call", once: true, cancel);

        RunningClient reload = rig.Client(["reload", "--server", server.Url.ToString().TrimEnd('/')], extra: null);
        bool ended = await reload.WaitAsync(TimeSpan.FromSeconds(30), cancel);
        seen.Note("[" + name + "] reload --server: ended " + ended + "\n" + M7Probe.Clip(reload.Describe(), 2000));
        await WaitAndListAsync(rig, seen, api, name + "3", name + "3 after reload --server", once: true, cancel);
        await server.StopAsync(cancel);
        seen.ServerLines(server, logLines, name);
        await seen.PositiveAsync(name, cancel);
    }

    /// <summary>
    /// Waits 10 s, reads the default and root lists (marked <paramref name="lists"/><c>-default</c> / <c>-root</c>)
    /// and the probe log; unless <paramref name="once"/>, again at +15 s.
    /// </summary>
    private static async Task WaitAndListAsync(MeasureRig rig, Seen seen, OpencodeApi api, string lists, string stage, bool once, CancellationToken cancel)
    {
        await Task.Delay(TimeSpan.FromSeconds(10), TimeProvider.System, cancel);
        await seen.ListAsync(api, directory: null, lists + "-default", cancel);
        await seen.ListAsync(api, rig.Home.Work, lists + "-root", cancel);
        await seen.StageAsync(stage + " (+10 s)", cancel);
        if (once)
        {
            return;
        }

        await Task.Delay(TimeSpan.FromSeconds(5), TimeProvider.System, cancel);
        await seen.ListAsync(api, directory: null, lists + "-default", cancel);
        await seen.ListAsync(api, rig.Home.Work, lists + "-root", cancel);
        await seen.StageAsync(stage + " (+15 s)", cancel);
    }

    private static async Task<OpencodeServer> StartAsync(MeasureRig rig, Seen seen, string name, string[] logArgs, CancellationToken cancel)
    {
        await seen.ArmAsync(name, cancel);
        int port = LoopbackPort.Free();
        OpencodeServer? server = await rig.TryStartAsync(OpencodeServer.StartWith(rig.Home, rig.Binary, port, ["serve", "--port", M7Probe.Num(port), .. logArgs], seen.Variables), cancel);
        Assert.True(server is not null, seen.Label("[" + name + "] the server did not start: the case measures nothing\n") + rig.Seen);
        return server;
    }

    /// <summary>
    /// Creates a session located (create body) at <paramref name="directory"/>, notes where it landed and gives it one
    /// tool-shell call <paramref name="command"/>.
    /// </summary>
    private static async Task<bool> SessionTurnAsync(MeasureRig rig, Seen seen, OpencodeApi api, EventStream events, string directory, string command, string label, CancellationToken cancel)
    {
        string id = MeasureRig.NewId("ses_");
        return await CreateAtAsync(seen, api, id, directory, label, cancel)
            && await M7Probe.TurnAsync(rig, api, events, id, M7Probe.ToolPrompt(command, string.Empty), seen.Label(label + " tool call"), cancel);
    }

    private static async Task<bool> CreateAtAsync(Seen seen, OpencodeApi api, string id, string directory, string label, CancellationToken cancel)
    {
        OpencodeApi.Answer created = await api.SendAsync(HttpMethod.Post, "/api/session", new JsonObject { ["id"] = id, ["location"] = new JsonObject { ["directory"] = directory } }, cancel);
        seen.Note(label + ": create with body location.directory " + directory + ": " + M7Probe.Num(created.Status) + " landed at " + created.Json?["data"]?["location"]?.ToJsonString());
        return created.Status is 200;
    }

    /// <summary>
    /// A plugin folder with a <c>package.json</c> naming <c>main</c> (the folder route that loads at the root,
    /// HX-M7-plugin-load), its probe tagged <paramref name="tag"/>.
    /// </summary>
    private static string PackageFolder(MeasureRig rig, string tag)
    {
        string folder = Path.Combine(PluginLoadCases.Own(rig, tag), tag);
        _ = PluginLoadCases.Probe(rig, folder, "index.js", tag);
        File.WriteAllText(Path.Combine(folder, "package.json"), new JsonObject { ["name"] = tag, ["version"] = "0.0.1", ["type"] = "module", ["main"] = "index.js" }.ToJsonString());
        return folder;
    }

    private static string Tree(string work)
    {
        return string.Join('\n', Directory.EnumerateFiles(work, "*", SearchOption.AllDirectories)
            .Where(f => !f.Contains(Path.DirectorySeparatorChar + ".git" + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            .Select(f => Path.GetRelativePath(work, f))
            .Order(StringComparer.Ordinal));
    }

    private static async Task GitAsync(MeasureRig rig, string[] args, CancellationToken cancel)
    {
        ProcessStartInfo psi = rig.Home.StartInfo("git", args, rig.Home.Work);
        using Process git = Process.Start(psi) ?? throw new InvalidOperationException("git did not start");
        git.StandardInput.Close();
        Task<string> stdout = git.StandardOutput.ReadToEndAsync(cancel);
        Task<string> stderr = git.StandardError.ReadToEndAsync(cancel);
        await git.WaitForExitAsync(cancel);
        string output = await stdout + await stderr;
        rig.Note("git " + string.Join(' ', args) + ": exit " + M7Probe.Num(git.ExitCode) + " " + output.Trim());
        Assert.True(git.ExitCode is 0, "git " + string.Join(' ', args) + " failed: the work folder is no repository, the case measures nothing\n" + output);
    }

    /// <summary>
    /// One server environment: its name (the prefix of its notes), its probe-tag suffix and the variables every server
    /// of it gets on top of the harness home's (a null value removes one).
    /// </summary>
    private sealed record Env(string Name, string Suffix, IReadOnlyDictionary<string, string?> Variables);

    /// <summary>
    /// What was seen per probe tag in one environment: each mark is <c>&lt;kind&gt;@&lt;stage or list&gt;</c>, kinds
    /// <c>evaluated</c>, <c>setup</c> (with the number of new setup lines) and <c>listed</c>. Marks are keyed by the base
    /// tag; the probe files, log lines and plugin ids carry the environment's tag (<see cref="T"/>).
    /// </summary>
    private sealed class Seen(MeasureRig rig, Env env)
    {
        private static readonly string[] _tags = [Global, Control, SubTs, SubJs, SubSingular, Deep, CfgRoot, CfgDot, HotHarness, HotShell, RootJson, RootJsonc];
        private static readonly string[] _tagEnds = ["\"", ".", "/"];
        private static readonly string[] _nestedRoutes = [SubTs, SubJs, SubSingular, Deep, HotHarness, HotShell, CfgRoot, CfgDot];

        private readonly Dictionary<string, List<string>> _marks = _tags.ToDictionary(t => t, _ => new List<string>(), StringComparer.Ordinal);
        private readonly Dictionary<string, int> _evaluated = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _setups = new(StringComparer.Ordinal);
        private readonly List<string> _paths = [];
        private readonly List<string> _failures = [];
        private readonly List<string> _positive = [];
        private (string Server, int Evaluated, int Setups) _armed = (string.Empty, 0, 0);

        /// <summary>
        /// The environment.
        /// </summary>
        public Env Environment => env;

        /// <summary>
        /// The variables every server of this environment gets.
        /// </summary>
        public IReadOnlyDictionary<string, string?> Variables => env.Variables;

        /// <summary>
        /// One message per server whose positive control was neither evaluated nor listed, then (after
        /// <see cref="Guard"/>) one per guard breach.
        /// </summary>
        public IReadOnlyList<string> Failures => _failures;

        /// <summary>
        /// The positive control's result per server checked so far, e.g. <c>A yes, B yes, C no, D yes</c>.
        /// </summary>
        public string PositiveByServer => _positive.Count is 0 ? "no server checked" : string.Join(", ", _positive);

        /// <summary>
        /// Before server <paramref name="server"/> starts: counts the positive control's probe-log lines so far.
        /// </summary>
        public async Task ArmAsync(string server, CancellationToken cancel)
        {
            (int evaluated, int setups) = await CountAsync(Global, cancel);
            _armed = (server, evaluated, setups);
        }

        /// <summary>
        /// After server <paramref name="server"/> stopped: whether the positive control (the global plugin folder's
        /// probe) was evaluated (new <c>evaluated</c> lines since <see cref="ArmAsync"/>) or listed by any of this
        /// server's <c>/api/plugin</c> reads (marks <c>listed@&lt;server&gt;…</c>). Notes it; a no adds a failure naming the
        /// environment and the server.
        /// </summary>
        public async Task PositiveAsync(string server, CancellationToken cancel)
        {
            (int evaluated, int setups) = await CountAsync(Global, cancel);
            int newEvaluated = _armed.Server == server ? evaluated - _armed.Evaluated : evaluated;
            int newSetups = _armed.Server == server ? setups - _armed.Setups : setups;
            string[] listed = [.. _marks[Global].Where(m => m.StartsWith("listed@" + server, StringComparison.Ordinal)).Distinct(StringComparer.Ordinal)];
            bool loaded = newEvaluated > 0 || listed.Length > 0;
            _positive.Add(server + " " + YesNo(loaded));
            Note("[" + server + "] POSITIVE CONTROL " + T(Global) + " (global plugin folder): " + YesNo(loaded)
                + "; evaluated +" + M7Probe.Num(newEvaluated) + ", set up +" + M7Probe.Num(newSetups)
                + ", listed: " + (listed.Length is 0 ? "no" : string.Join(", ", listed)));
            if (loaded)
            {
                return;
            }

            _failures.Add("environment " + env.Name + ", server " + server + ": positive control " + T(Global) + " neither evaluated nor listed");
        }

        private async Task<(int Evaluated, int Setups)> CountAsync(string tag, CancellationToken cancel)
        {
            string own = T(tag);
            string[] lines = (await M7Probe.ReadAsync(PluginLoadCases.ProbeLog(rig), cancel)).Split('\n');
            return (lines.Count(l => l.StartsWith("evaluated " + own + " ", StringComparison.Ordinal)), lines.Count(l => l.StartsWith("setup " + own + " ", StringComparison.Ordinal)));
        }

        /// <summary>
        /// This environment's probe tag for the base tag <paramref name="tag"/>.
        /// </summary>
        public string T(string tag) => tag + "-" + env.Suffix;

        /// <summary>
        /// <paramref name="text"/> prefixed with the environment's name.
        /// </summary>
        public string Label(string text) => "[" + env.Name + "] " + text;

        /// <summary>
        /// Notes <paramref name="text"/> prefixed with the environment's name.
        /// </summary>
        public void Note(string text) => rig.Note(Label(text));

        /// <summary>
        /// Whether <paramref name="tag"/> was evaluated, set up or listed anywhere.
        /// </summary>
        public bool Loaded(string tag) => _marks[tag].Exists(m => !m.StartsWith("server-line@", StringComparison.Ordinal));

        /// <summary>
        /// Whether <paramref name="tag"/> was listed at the default or the root location, or evaluated before any
        /// nested location was asked for or used.
        /// </summary>
        public bool AtRoot(string tag) => _marks[tag].Exists(m => (IsListed(m) && RootList(m)) || (m.StartsWith("evaluated@", StringComparison.Ordinal) && RootStage(m)));

        /// <summary>
        /// Whether <paramref name="tag"/> was listed at a nested location, or evaluated at a stage that asked for or
        /// used one.
        /// </summary>
        public bool AtNested(string tag) => _marks[tag].Exists(m => (IsListed(m) && !RootList(m)) || (m.StartsWith("evaluated@", StringComparison.Ordinal) && !RootStage(m)));

        /// <summary>
        /// Whether <paramref name="tag"/> was evaluated, set up or listed at one of <paramref name="steps"/> (stage
        /// names and list marks start with the step, e.g. <c>evaluated@C1 ...</c>, <c>listed@C1-root</c>).
        /// </summary>
        public bool LoadedAt(string tag, params string[] steps)
        {
            return _marks[tag].Exists(m => !m.StartsWith("server-line@", StringComparison.Ordinal)
                && Array.Exists(steps, s => m.Contains("@" + s + " ", StringComparison.Ordinal) || m.Contains("@" + s + "-", StringComparison.Ordinal)));
        }

        /// <summary>
        /// The #287 guard, after the environment's sequence. In <c>plain</c>: at least one nested route (a nested
        /// plugin folder, before start or hot, or a nested config's folder entry) and the root-config route (a
        /// shell-written <c>&lt;work&gt;/opencode.json(c)</c>) must load, else the production "no" below guards nothing
        /// and the case asks for a re-measurement. In a production environment: no project probe (every tag but the
        /// positive control) may be evaluated, set up or listed at any location or stage. Each breach is one failure
        /// naming the environment, the server, the stage and the tag; the verdict is noted.
        /// </summary>
        public void Guard()
        {
            List<string> breaches = [];
            if (env.Name is Plain)
            {
                if (!Array.Exists(_nestedRoutes, t => Loaded(t)))
                {
                    breaches.Add("environment " + env.Name + ": no nested route (" + string.Join(", ", _nestedRoutes.Select(t => T(t))) + ") loaded, so the production guard is vacuous: 2.4.2's behaviour changed, re-measure #287");
                }

                if (!Loaded(RootJson) && !Loaded(RootJsonc))
                {
                    breaches.Add("environment " + env.Name + ": the shell-written root config (" + T(RootJson) + ", " + T(RootJsonc) + ") did not load, so the production guard is vacuous: 2.4.2's behaviour changed, re-measure #287");
                }
            }
            else
            {
                foreach (string tag in _tags.Where(t => t is not Global))
                {
                    foreach (string mark in _marks[tag].Where(m => !m.StartsWith("server-line@", StringComparison.Ordinal)).Distinct(StringComparer.Ordinal))
                    {
                        string stage = mark[(mark.IndexOf('@', StringComparison.Ordinal) + 1)..];
                        breaches.Add("environment " + env.Name + ", server " + stage[..1] + ", stage " + stage + ", tag " + T(tag) + ": " + mark[..mark.IndexOf('@', StringComparison.Ordinal)]
                            + " in a production server (#287: a worker-written project plugin or config reached the server)");
                    }
                }
            }

            Note("GUARD #287: " + (breaches.Count is 0 ? "holds" : "BROKEN\n" + string.Join('\n', breaches)));
            _failures.AddRange(breaches);
        }

        private static bool IsListed(string mark) => mark.StartsWith("listed@", StringComparison.Ordinal);

        private static bool RootList(string mark) => mark.EndsWith("-default", StringComparison.Ordinal) || mark.EndsWith("-root", StringComparison.Ordinal);

        /// <summary>
        /// The stages (of <see cref="StageAsync"/>) before any nested location was asked for or used: A0, A1, B0-B4,
        /// and every stage of servers C and D (root location only).
        /// </summary>
        private static bool RootStage(string mark)
        {
            string[] stages = ["@A0", "@A1", "@B0", "@B1", "@B2", "@B3", "@B4", "@C", "@D"];
            return Array.Exists(stages, s => mark.Contains(s, StringComparison.Ordinal));
        }

        /// <summary>
        /// Reads the probe log and marks each tag's first evaluation and each new setup at <paramref name="stage"/>.
        /// </summary>
        public async Task StageAsync(string stage, CancellationToken cancel)
        {
            string[] lines = (await M7Probe.ReadAsync(PluginLoadCases.ProbeLog(rig), cancel)).Split('\n');
            List<string> fresh = [];
            foreach (string tag in _tags)
            {
                string own = T(tag);
                int evaluated = lines.Count(l => l.StartsWith("evaluated " + own + " ", StringComparison.Ordinal));
                int setups = lines.Count(l => l.StartsWith("setup " + own + " ", StringComparison.Ordinal));
                int evaluatedBefore = _evaluated.GetValueOrDefault(tag);
                int setupsBefore = _setups.GetValueOrDefault(tag);
                if (evaluated > evaluatedBefore)
                {
                    _marks[tag].Add("evaluated@" + stage + (evaluated - evaluatedBefore > 1 ? " x" + M7Probe.Num(evaluated - evaluatedBefore) : string.Empty));
                    fresh.Add(own + " evaluated +" + M7Probe.Num(evaluated - evaluatedBefore));
                }

                if (setups > setupsBefore)
                {
                    _marks[tag].Add("setup@" + stage + (setups - setupsBefore > 1 ? " x" + M7Probe.Num(setups - setupsBefore) : string.Empty));
                    fresh.Add(own + " setup +" + M7Probe.Num(setups - setupsBefore));
                }

                _evaluated[tag] = evaluated;
                _setups[tag] = setups;
            }

            Note("[" + stage + "] probe log, new: " + (fresh.Count is 0 ? "(nothing)" : string.Join(", ", fresh)));
        }

        /// <summary>
        /// <c>GET /api/plugin</c> (with <c>location[directory]=&lt;directory&gt;</c> unless null) until its list
        /// settles; notes the status, the answered location and the non-builtin plugins, and marks each listed tag
        /// <c>listed@&lt;where&gt;</c>.
        /// </summary>
        public async Task ListAsync(OpencodeApi api, string? directory, string where, CancellationToken cancel)
        {
            string path = "/api/plugin" + (directory is null ? string.Empty : "?" + Uri.EscapeDataString("location[directory]") + "=" + Uri.EscapeDataString(directory));
            if (directory is not null && !_paths.Contains(directory, StringComparer.Ordinal))
            {
                _paths.Add(directory);
            }

            (OpencodeApi.Answer answer, JsonArray listed) = await SettledAsync(api, path, cancel);
            string[] others = [.. listed.Where(p => MeasureRig.Text(p?["source"]?["type"]) is not "builtin").Select(p => p?.ToJsonString() ?? "null")];
            string[] tags = [.. _tags.Where(t => Array.Exists(others, o => Names(o, t)))];
            foreach (string tag in tags)
            {
                _marks[tag].Add("listed@" + where);
            }

            Note("[" + where + "] GET " + path + ": " + M7Probe.Num(answer.Status) + ", answered location " + (answer.Json?["location"]?.ToJsonString() ?? "(none)")
                + ", " + M7Probe.Num(listed.Count) + " plugins; tags listed: " + (tags.Length is 0 ? "(none)" : string.Join(", ", tags.Select(t => T(t))))
                + "\n[" + where + "] not builtin: " + (others.Length is 0 ? "(none)" : M7Probe.Clip(string.Join('\n', others), 4000)));
        }

        /// <summary>
        /// Whether the listed plugin's JSON <paramref name="listed"/> names this environment's tag for
        /// <paramref name="tag"/> whole (followed by a quote, a dot or a slash, so <c>n287-root-json</c> does not match
        /// inside <c>n287-root-jsonc</c>).
        /// </summary>
        private bool Names(string listed, string tag)
        {
            string own = T(tag);
            return Array.Exists(_tagEnds, end => listed.Contains(own + end, StringComparison.Ordinal));
        }

        /// <summary>
        /// <c>GET &lt;path&gt;</c> every 2 s until its <c>data</c> list is non-empty and unchanged in length, at most 20 s
        /// (as HX-M7-plugin-load reads it): the last answer and its list.
        /// </summary>
        private static async Task<(OpencodeApi.Answer Answer, JsonArray Listed)> SettledAsync(OpencodeApi api, string path, CancellationToken cancel)
        {
            long start = TimeProvider.System.GetTimestamp();
            int previous = -1;
            OpencodeApi.Answer answer = await api.SendAsync(HttpMethod.Get, path, body: null, cancel);
            JsonArray listed = answer.Json?["data"] as JsonArray ?? [];
            while (TimeProvider.System.GetElapsedTime(start) < TimeSpan.FromSeconds(20) && !(listed.Count > 0 && listed.Count == previous))
            {
                previous = listed.Count;
                await Task.Delay(TimeSpan.FromSeconds(2), TimeProvider.System, cancel);
                answer = await api.SendAsync(HttpMethod.Get, path, body: null, cancel);
                listed = answer.Json?["data"] as JsonArray ?? [];
            }

            return (answer, listed);
        }

        /// <summary>
        /// Notes server <paramref name="name"/>'s output and new log-file lines about plugins, watchers or a nested
        /// <c>.opencode</c>.
        /// </summary>
        public void ServerLines(OpencodeServer server, Dictionary<string, int> logLines, string name)
        {
            Note("[" + name + "] server lines naming a plugin, a watcher, a reload or a nested folder:\n" + M7Probe.Clip(string.Join('\n', server.Output.Split('\n').Where(l => Relevant(l))), 12000));
            Note("[" + name + "] new log-file lines naming the same:\n" + M7Probe.Clip(PluginLoadCases.NewLogLines(rig, logLines, l => Relevant(l)), 12000));
            foreach (string tag in _tags)
            {
                string[] lines = [.. server.Output.Split('\n').Where(l => l.Contains(T(tag), StringComparison.Ordinal))];
                if (lines.Length > 0)
                {
                    _marks[tag].Add("server-line@" + name);
                    Note("[" + name + "] server lines naming " + T(tag) + ":\n" + M7Probe.Clip(string.Join('\n', lines), 3000));
                }
            }
        }

        /// <summary>
        /// One variant's row: evaluated, set up, listed at the default, root and nested locations, with the marks.
        /// </summary>
        public string Row(string tag, string what)
        {
            List<string> marks = _marks[tag];
            string Of(Func<string, bool> pick) => marks.Where(pick).ToArray() is { Length: > 0 } hit ? "yes (" + string.Join(", ", hit) + ")" : "no";
            return "VARIANT " + T(tag) + " " + what
                + "\n  evaluated: " + Of(m => m.StartsWith("evaluated@", StringComparison.Ordinal))
                + "\n  set up: " + Of(m => m.StartsWith("setup@", StringComparison.Ordinal))
                + "\n  listed (default location): " + Of(m => IsListed(m) && m.EndsWith("-default", StringComparison.Ordinal))
                + "\n  listed (location[directory]=<work>): " + Of(m => IsListed(m) && m.EndsWith("-root", StringComparison.Ordinal))
                + "\n  listed (nested location[directory]): " + Of(m => IsListed(m) && !RootList(m))
                + "\n  server lines name it: " + Of(m => m.StartsWith("server-line@", StringComparison.Ordinal));
        }

        private bool Relevant(string line)
        {
            string[] words = ["plugin", "watch", "reload", "opencode.json"];
            string[] folders = ["/sub", "/wsub", "/a/b"];
            return Array.Exists(words, w => line.Contains(w, StringComparison.OrdinalIgnoreCase))
                || Array.Exists(folders, f => line.Contains(f, StringComparison.Ordinal))
                || _paths.Exists(p => line.Contains(p, StringComparison.Ordinal));
        }
    }
}
