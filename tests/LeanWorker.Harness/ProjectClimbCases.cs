using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Harness;

/// <summary>
/// HX-V3-project-climb (P3-05 review r5, findings A and B; #240): how far up from a session's directory 2.4.2 loads a
/// project plugin folder when no real git root bounds the climb. One server per layout, started as the unit starts it
/// (<see cref="V3Home"/>, <c>serve --service</c> in the v2 home), <see cref="V2WorkerChecks.RefuseProjectPlugins"/>
/// bypassed (the server is called directly). In each layout <c>top/.opencode/plugin/&lt;tag&gt;.ts</c> is a probe two
/// folders above the session's directory <c>top/a/b</c>; between them, in <c>top/a</c>: (1) no <c>.git</c>, (2) an
/// empty <c>.git</c> folder, (3) a non-empty <c>.git</c> folder that is no repository (no <c>HEAD</c>). Layout
/// (4) <c>home</c> (#240, measured) has no <c>.git</c> at all and the session deep under the server's own home, the
/// probe at the home itself (<c>~/.opencode/plugin</c>): whether 2.4.2 climbs past the home when nothing bounds the
/// search. No folder from the temp root up to <c>/</c> holds a <c>.git</c> (asserted: else the measurement is not the
/// one asked). Each layout runs with the unit's environment and, as a control, without the project-config switches.
/// What 2.4.2 loads is recorded, not asserted; the case asserts only the launcher's side: with the unit's
/// environment, every layout whose probe 2.4.2 loads must be one <c>RefuseProjectPlugins</c> refuses (it checks the
/// folder that holds the probe).
/// </summary>
[UnsupportedOSPlatform("windows")]
public sealed class ProjectClimbCases
{
    private static readonly string[] _layouts = ["no-git", "empty-git", "invalid-git", "home"];

    [Fact]
    public async Task HX_V3_project_climbAsync()
    {
        CancellationToken cancel = TestContext.Current.CancellationToken;
        await using MeasureRig rig = new("HX_V3_project_climb");
        V3Home v3 = await V3Home.InstallAsync(rig, new Dictionary<string, IReadOnlyList<PluginFile>>(StringComparer.Ordinal) { [V3Home.PinnedName] = V3Home.PluginFolder(rig, "pinned") }, cancel);
        string[] gits = FoldersWithGit(rig.Home.Root);
        rig.Note("folders holding a .git from the temp root " + rig.Home.Root + " up to /: " + Join(gits));
        Assert.True(gits.Length is 0, "a folder above the temp root holds a .git, so the layouts are not 'without any git': " + Join(gits));

        List<string> findings = [];
        foreach (string layout in _layouts)
        {
            foreach (bool unit in (bool[])[true, false])
            {
                await LayoutAsync(v3, layout, unit, findings, cancel);
            }
        }

        await rig.FinishAsync(cancel);
        Assert.True(findings.Count is 0, "HX-V3-project-climb production findings (for the orchestrator):\n" + string.Join('\n', findings) + "\n\nseen:\n" + rig.Seen);
    }

    private static string Join(IEnumerable<string> lines)
    {
        string text = string.Join('\n', lines);
        return text.Length is 0 ? "(none)" : M7Probe.Clip(text, 4000);
    }

    private static string[] FoldersWithGit(string start)
    {
        List<string> found = [];
        for (string? folder = Path.GetFullPath(start); folder is not null; folder = Path.GetDirectoryName(folder))
        {
            string dotGit = Path.Combine(folder, ".git");
            if (File.Exists(dotGit) || Directory.Exists(dotGit))
            {
                found.Add(dotGit);
            }
        }

        return [.. found];
    }

    private static async Task LayoutAsync(V3Home v3, string layout, bool unit, List<string> findings, CancellationToken cancel)
    {
        string tag = "climb-" + layout + (unit ? "-unit" : "-control");
        string label = "[" + tag + "]";
        (string top, string session, string? dotGitFolder, bool invalidGit) = Layout(v3, layout, tag);
        string plugin = Directory.CreateDirectory(Path.Combine(top, ".opencode", "plugin")).FullName;
        await File.WriteAllTextAsync(Path.Combine(plugin, tag + ".ts"), V3Home.ProbeModule(v3.Rig, tag), cancel);
        if (dotGitFolder is not null)
        {
            string dotGit = Directory.CreateDirectory(Path.Combine(dotGitFolder, ".git")).FullName;
            if (invalidGit)
            {
                await File.WriteAllTextAsync(Path.Combine(dotGit, "config"), "[core]\n\trepositoryformatversion = 0\n", cancel);
                await File.WriteAllTextAsync(Path.Combine(dotGit, "description"), "not a repository: no HEAD\n", cancel);
            }
        }

        OpencodeServer? server = await v3.StartAsync(v3.Environment(projectSwitches: unit), cancel);
        Assert.True(server is not null, label + " the server did not start:\n" + v3.Rig.Seen);
        (string? location, JsonArray listed) answer;
        using (OpencodeApi api = server.Api(session))
        {
            OpencodeApi.Answer created = await api.SendAsync(HttpMethod.Post, "/api/session",
                new JsonObject { ["id"] = MeasureRig.NewId("ses_"), ["location"] = new JsonObject { ["directory"] = session } }, cancel);
            v3.Rig.Note(label + " session in " + session + ": " + M7Probe.Num(created.Status) + " location " + created.Json?["data"]?["location"]?.ToJsonString());
            answer = await PluginsAtAsync(api, session, cancel);
        }

        await server.StopAsync(cancel);
        string[] listed = [.. V3Home.NotBuiltin(answer.listed).Where(p => !p.Contains("plugins/" + V3Home.PinnedName, StringComparison.Ordinal))];
        string[] logged = V3Home.ProbeLines(v3.Rig, tag);
        bool loaded = listed.Length > 0 || logged.Length > 0;
        string? refusal = Refusal(session);
        v3.Rig.Note(label + " GET /api/plugin?location[directory] answered for " + (answer.location ?? "(no location)") + "; listed besides the pinned plugin: " + Join(listed));
        v3.Rig.Note(label + " probe log: " + Join(logged));
        v3.Rig.Note(label + " MEASURED: 2.4.2 " + (loaded ? "LOADS" : "does not load") + " " + Path.Combine(plugin, tag + ".ts") + " for a session in " + session
            + (unit ? " (the unit's environment)" : " (control: no project-config switches)"));
        v3.Rig.Note(label + " RefuseProjectPlugins(" + session + "): " + (refusal ?? "passes"));
        if (!unit || !loaded || refusal is not null)
        {
            return;
        }

        findings.Add(label + " 2.4.2 with the unit's environment loads " + Path.Combine(plugin, tag + ".ts") + " for a session in " + session
            + ", and RefuseProjectPlugins does not check " + top + " (it passes)");
    }

    /// <summary>
    /// Where one layout plants its probe and its session: <paramref name="layout"/> <c>home</c> (#240) puts the session
    /// deep under the server's own home and the probe at the home itself (<c>~/.opencode/plugin</c>, no <c>.git</c>
    /// anywhere); the others use <c>&lt;root&gt;/&lt;tag&gt;/top</c> with the session at <c>top/a/b</c> and the probe at
    /// <c>top/.opencode/plugin</c>, the <c>.git</c> entry planted at <c>top/a</c> when the layout has one (invalid: a
    /// non-empty folder that is no repository, no <c>HEAD</c>).
    /// </summary>
    private static (string Top, string Session, string? DotGitFolder, bool InvalidGit) Layout(V3Home v3, string layout, string tag)
    {
        if (layout is "home")
        {
            string home = v3.Rig.Home.Home;
            string underHome = Directory.CreateDirectory(Path.Combine(home, "work", "proj", "a", "b")).FullName;
            return (home, underHome, null, false);
        }

        string top = Directory.CreateDirectory(Path.Combine(v3.Rig.Home.Root, tag, "top")).FullName;
        string middle = Directory.CreateDirectory(Path.Combine(top, "a")).FullName;
        string session = Directory.CreateDirectory(Path.Combine(middle, "b")).FullName;
        return layout is "empty-git" or "invalid-git"
            ? (top, session, middle, layout is "invalid-git")
            : (top, session, null, false);
    }

    private static string? Refusal(string directory)
    {
        try
        {
            V2WorkerChecks.RefuseProjectPlugins(directory);
            return null;
        }
        catch (LaunchException ex)
        {
            return "refuses: " + ex.Message;
        }
    }

    /// <summary>
    /// <c>GET /api/plugin?location[directory]=&lt;directory&gt;</c> (the launcher's query) until the list settles: the
    /// answer's location and its plugins.
    /// </summary>
    private static async Task<(string? Location, JsonArray Listed)> PluginsAtAsync(OpencodeApi api, string directory, CancellationToken cancel)
    {
        string path = "/api/plugin?" + Uri.EscapeDataString("location[directory]") + "=" + Uri.EscapeDataString(directory);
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

        return (MeasureRig.Text(answer.Json?["location"]?["directory"]), listed);
    }
}
