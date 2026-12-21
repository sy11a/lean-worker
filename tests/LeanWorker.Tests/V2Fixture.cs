using System.Runtime.Versioning;
using System.Text.Json.Nodes;

namespace LeanWorker.Tests;

/// <summary>
/// The shared seams every v2 test fixture needs since P3-05: the V3 off keys of a test <c>opencode.json</c>
/// (<c>formatter</c>, <c>lsp</c>, <c>snapshots</c> and <c>automations</c> exactly <c>false</c>, <see cref="PluginPins.OffKeys"/>), and for a
/// v2 launch that must pass the launch checks: an accepted entry that pins <c>lean-worker-guard</c> with its real
/// folder hash, the sandbox probe answering "runs", and a fake server listing the guard active
/// (<see cref="FakeV2Server.PluginHome"/>; the create's <c>permissions</c> echoed on the confirm).
/// </summary>
[UnsupportedOSPlatform("windows")]
internal static class V2Fixture
{
    /// <summary>
    /// The off keys as JSON members, in <see cref="PluginPins.OffKeys"/>' order (#466 added <c>automations</c>).
    /// </summary>
    public const string OffMembers = "\"formatter\":false,\"lsp\":false,\"snapshots\":false,\"automations\":false";

    /// <summary>
    /// The smallest global config that passes V3: update disabled, the off keys, no plugin.
    /// </summary>
    public const string MinimalConfig = "{\"update\":\"disable\"," + OffMembers + "}";

    /// <summary>
    /// The folder hash of the shipped guard (<see cref="Opencode2Install.EmbeddedPluginFiles"/>), by the definition of
    /// spec V3 (<see cref="Opencode2Rig.ExpectedHash"/>).
    /// </summary>
    public static string GuardHash { get; } = Opencode2Rig.ExpectedHash(Opencode2Install.EmbeddedPluginFiles(V2WorkerChecks.GuardName));

    /// <summary>
    /// P3-12: the folder hash of the shipped reload plugin (<c>lean-worker-reload</c>), by the same definition.
    /// </summary>
    public static string ReloadHash { get; } = Opencode2Rig.ExpectedHash(Opencode2Install.EmbeddedPluginFiles(V2WorkerChecks.ReloadName));

    /// <summary>
    /// P3-12: writes the shipped files of the plugin <paramref name="name"/> into <c>&lt;home&gt;/plugins/&lt;name&gt;</c>;
    /// returns that folder.
    /// </summary>
    public static string InstallPlugin(string home, string name)
    {
        string folder = Path.Combine(home, "plugins", name);
        foreach (PluginFile file in Opencode2Install.EmbeddedPluginFiles(name))
        {
            string path = Path.Combine(folder, file.RelativePath);
            _ = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, file.Content);
        }

        return folder;
    }

    /// <summary>
    /// The model of <see cref="StageProfiles"/>'s default profile, as <c>&lt;providerID&gt;/&lt;modelID&gt;</c>.
    /// </summary>
    public const string DefaultModel = "zai-coding-plan/glm-5.3-flash";

    /// <summary>
    /// #490: <c>&lt;root&gt;/.lean-worker/profiles.json</c> whose default profile is an opencode one on
    /// <see cref="DefaultModel"/>, so an orchestrator start without <c>--model</c> resolves.
    /// </summary>
    public static void StageProfiles(string root) =>
        WriteProfiles(root, "{\"defaultProfile\":\"oc\",\"profiles\":{\"oc\":{\"runtime\":\"opencode\",\"model\":\"" + DefaultModel + "\"}}}");

    public static void WriteProfiles(string root, string json)
    {
        string folder = Directory.CreateDirectory(Path.Combine(root, ".lean-worker")).FullName;
        File.WriteAllText(Path.Combine(folder, "profiles.json"), json);
    }

    /// <summary>
    /// P3-12: the v2 home <paramref name="home"/> with exactly the shipped plugin folders <paramref name="names"/>
    /// installed (any other plugin folder removed) and listed in its global config (<see cref="MinimalConfig"/>'s keys
    /// plus <c>plugins</c>); returns the accepted list whose 2.4.2 entry pins them with their real hashes.
    /// </summary>
    public static OpencodeVersions PinnedHome(string home, params string[] names)
    {
        ArgumentNullException.ThrowIfNull(names);
        string plugins = Path.Combine(home, "plugins");
        if (Directory.Exists(plugins))
        {
            Directory.Delete(plugins, recursive: true);
        }

        Dictionary<string, string> pins = new(StringComparer.Ordinal);
        JsonArray listed = [];
        foreach (string name in names)
        {
            listed.Add(InstallPlugin(home, name));
            pins[name] = Opencode2Rig.ExpectedHash(Opencode2Install.EmbeddedPluginFiles(name));
        }

        JsonObject config = WithOffKeys(new JsonObject { ["update"] = "disable" });
        config["plugins"] = listed;
        string folder = Directory.CreateDirectory(Path.Combine(home, ".config", "opencode")).FullName;
        File.WriteAllText(Path.Combine(folder, "opencode.json"), config.ToJsonString() + "\n");
        return OpencodeVersions.ForTestEntries([new OpencodeVersion("2.4.2", string.Empty, string.Empty, string.Empty, pins)]);
    }

    /// <summary>
    /// P3-12: a plugin list as 2.4.2 answers <c>GET /api/plugin</c>: each named folder of <paramref name="home"/> local,
    /// with its status.
    /// </summary>
    public static JsonArray Listed(string home, params (string Name, string Status)[] plugins)
    {
        ArgumentNullException.ThrowIfNull(plugins);
        JsonArray list = [];
        foreach ((string name, string status) in plugins)
        {
            list.Add(new JsonObject
            {
                ["name"] = name,
                ["source"] = new JsonObject { ["type"] = "local", ["path"] = Path.Combine(home, "plugins", name) },
                ["state"] = new JsonObject { ["status"] = status },
            });
        }

        return list;
    }

    /// <summary>
    /// <paramref name="json"/> with <see cref="OffMembers"/> as the first members of its first object (the text after
    /// its first <c>{</c>), so a test's config keeps its own keys, order and faults and only gains the off keys.
    /// </summary>
    public static string WithOffKeys(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        int open = json.IndexOf('{', StringComparison.Ordinal);
        if (open < 0)
        {
            return json;
        }

        string rest = json[(open + 1)..];
        string separator = rest.TrimStart().StartsWith('}') ? string.Empty : ",";
        return json[..(open + 1)] + OffMembers + separator + rest;
    }

    /// <summary>
    /// <paramref name="config"/> with the off keys set to <c>false</c> (for a config built as a <see cref="JsonObject"/>).
    /// </summary>
    public static JsonObject WithOffKeys(JsonObject config)
    {
        ArgumentNullException.ThrowIfNull(config);
        foreach (string key in PluginPins.OffKeys)
        {
            config[key] = false;
        }

        return config;
    }

    /// <summary>
    /// The accepted list of a v2 launch test: <paramref name="version"/> pinning the guard (and nothing else).
    /// </summary>
    public static OpencodeVersions Accepted(string version = "2.4.2")
    {
        Dictionary<string, string> plugins = new(StringComparer.Ordinal) { [V2WorkerChecks.GuardName] = GuardHash };
        return OpencodeVersions.ForTestEntries([new OpencodeVersion(version, string.Empty, string.Empty, string.Empty, plugins)]);
    }

    /// <summary>
    /// The seams of a v2 launch that must pass the P3-05 checks: <paramref name="server"/> as the server (listing the
    /// guard of <paramref name="home"/> active), the guard-pinning accepted list, the sandbox probe answering "runs";
    /// and the run's wake (P3-09, spec K4) sent once, without the 3 retries 20 s apart, never through a real msg-relay
    /// (<see cref="WakeSeams.NoWait"/>). A wake test sets its own retries after this.
    /// </summary>
    public static void Launch(Options o, FakeV2Server server, string home)
    {
        ArgumentNullException.ThrowIfNull(o);
        ArgumentNullException.ThrowIfNull(server);
        server.PluginHome ??= home;
        o.ServerHandler = server;
        o.AcceptedVersions = Accepted(server.Version);
        o.SandboxProbe = () => null;
        WakeSeams.NoWait(o);
    }
}
