using System.Globalization;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json.Nodes;

namespace LeanWorker.Harness;

/// <summary>
/// A v2 home filled by <c>opencode2 install 2.4.2</c> in-process (HX-V3-pins, spec 0.5, S1, V3) inside a
/// <see cref="MeasureRig"/>'s temp home: the tarball from <see cref="PackageTgz"/> through the download seam, the
/// accepted list injected with that tarball's integrity and the pinned plugin folders' hashes, a fixed git identity, the
/// password file in the case's root. Servers start as the unit starts them: <c>serve --service</c> (port and password
/// from service.json), the unit's environment (<see cref="V2Home.Environment"/>), in the working directory asked for.
/// </summary>
[UnsupportedOSPlatform("windows")]
internal sealed class V3Home
{
    /// <summary>
    /// The pinned plugin folder whose probe module logs when it is evaluated and set up.
    /// </summary>
    public const string PinnedName = "lwprobe";

    private V3Home(MeasureRig rig, V2Home home, OpencodeVersion entry, int port, string password)
    {
        Rig = rig;
        Home = home;
        Entry = entry;
        Port = port;
        Password = password;
        InstalledConfig = File.ReadAllText(home.ConfigFile);
    }

    public MeasureRig Rig { get; }

    public V2Home Home { get; }

    public OpencodeVersion Entry { get; }

    public OpencodeVersions Versions => OpencodeVersions.ForTestEntries([Entry]);

    public int Port { get; }

    public string Password { get; }

    /// <summary>
    /// The global config install wrote.
    /// </summary>
    public string InstalledConfig { get; }

    /// <summary>
    /// The file every probe module of the case appends to (in the case's root, outside the v2 home).
    /// </summary>
    public static string ProbeLog(MeasureRig rig) => Path.Combine(rig.Home.Root, "v3-probe.log");

    /// <summary>
    /// A probe module tagged <paramref name="tag"/>: it logs <c>evaluated &lt;tag&gt;</c> and <c>setup &lt;tag&gt;</c>, each
    /// with the value of <c>LW_V3_ENV_PROBE</c> (part 3: a <c>.env</c> the runtime might read).
    /// </summary>
    public static string ProbeModule(MeasureRig rig, string tag, string extraImport = "")
    {
        string log = JsonValue.Create(ProbeLog(rig)).ToJsonString();
        string quoted = JsonValue.Create(tag).ToJsonString();
        return string.Join('\n', [
            "// HX-V3-pins probe (P3-02). Measurement only.",
            "import { appendFileSync } from \"node:fs\";",
            extraImport,
            "const log = (s) => { try { appendFileSync(" + log + ", s + \" env=\" + (process.env.LW_V3_ENV_PROBE ?? \"\") + \"\\n\"); } catch (e) { } };",
            "log(\"evaluated \" + " + quoted + ");",
            "export default { id: \"lw-v3-\" + " + quoted + ", setup: async (ctx) => { log(\"setup \" + " + quoted + "); } };",
            string.Empty,
        ]);
    }

    /// <summary>
    /// The files of a plugin folder whose main is a probe module (<see cref="ProbeModule"/>).
    /// </summary>
    public static IReadOnlyList<PluginFile> PluginFolder(MeasureRig rig, string tag, string extraImport = "")
    {
        return
        [
            new("package.json", Encoding.UTF8.GetBytes("{\"name\":\"lw-v3-" + tag + "\",\"type\":\"module\",\"main\":\"index.js\"}\n")),
            new("index.js", Encoding.UTF8.GetBytes(ProbeModule(rig, tag, extraImport))),
        ];
    }

    /// <summary>
    /// The folder hash of <paramref name="files"/> (<see cref="PluginPins.FolderHash"/> of a copy in the case's root).
    /// </summary>
    public static string HashOf(MeasureRig rig, string name, IReadOnlyList<PluginFile> files)
    {
        string folder = Path.Combine(rig.Home.Root, "plugin-sources", name);
        foreach (PluginFile file in files)
        {
            string path = Path.Combine(folder, file.RelativePath);
            _ = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, file.Content);
        }

        return PluginPins.FolderHash(folder);
    }

    /// <summary>
    /// Installs 2.4.2 into the rig's home with the plugin folders <paramref name="plugins"/> (name to files).
    /// </summary>
    public static async Task<V3Home> InstallAsync(MeasureRig rig, IReadOnlyDictionary<string, IReadOnlyList<PluginFile>> plugins, CancellationToken cancel)
    {
        (byte[] tarball, string integrity, string source) = PackageTgz.Of(OpencodeBinary.Version);
        rig.Note("package: " + source);
        Dictionary<string, string> hashes = plugins.ToDictionary(kv => kv.Key, kv => HashOf(rig, kv.Key, kv.Value), StringComparer.Ordinal);
        OpencodeVersion entry = new(OpencodeBinary.Version, integrity, "harness", "2026-11-30", hashes);
        int port = LoopbackPort.Free();
        string passwordFile = Path.Combine(rig.Home.Root, "lw-state", "opencode2", "server.password");
        string json = "{\"schema\":1,\"opencode2\":{\"url\":\"http://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "\",\"home\":\"" + rig.Home.Home
            + "\",\"passwordFile\":\"" + passwordFile + "\"}}";
        Opencode2Install install = new()
        {
            Config = RuntimeConfig.Parse(json, Path.Combine(rig.Home.Root, "runtime.json"), _ => null, rig.Home.RealHome),
            Versions = OpencodeVersions.ForTestEntries([entry]),
            V1Folders = [.. V2Home.V1Folders.Select(f => Path.Combine(rig.Home.RealHome, f))],
            Download = new Bytes(tarball),
            GitConfig = key => Task.FromResult<string?>(key is "user.name" ? "Harness Operator" : "harness@example.invalid"),
            PluginFiles = name => plugins.TryGetValue(name, out IReadOnlyList<PluginFile>? files) ? files : [],
        };
        Opencode2InstallResult result = await install.RunAsync(OpencodeBinary.Version, cancel);
        rig.Note("installed " + result.Version + " into " + result.Home + "; plugins " + string.Join(", ", result.Plugins.Select(p => p.Name + " " + p.Hash)));
        string password = (await File.ReadAllTextAsync(passwordFile, cancel)).Trim();
        return new V3Home(rig, V2Home.Create(rig.Home.Home, install.V1Folders), entry, port, password);
    }

    /// <summary>
    /// The unit's environment for one server (<see cref="V2Home.Environment"/>, the five isolated variables left to the
    /// harness home, which sets the same paths), no <c>OPENCODE_PASSWORD</c>; without the project-config switches when
    /// <paramref name="projectSwitches"/> is false, without <c>OPENCODE_DISABLE_DEFAULT_PLUGINS</c> when
    /// <paramref name="defaultPluginsOff"/> is false (the controls).
    /// </summary>
    public Dictionary<string, string?> Environment(bool projectSwitches = true, bool defaultPluginsOff = true)
    {
        Dictionary<string, string?> env = new(StringComparer.Ordinal) { ["OPENCODE_PASSWORD"] = null };
        foreach ((string name, string value) in Home.Environment().Where(kv => !V2Home.IsolatedVariables.Contains(kv.Key, StringComparer.Ordinal)))
        {
            env[name] = value;
        }

        foreach (string name in V2Home.ProjectConfigSwitches.Keys.Where(_ => !projectSwitches))
        {
            env[name] = null;
        }

        if (!defaultPluginsOff)
        {
            env["OPENCODE_DISABLE_DEFAULT_PLUGINS"] = null;
        }

        return env;
    }

    /// <summary>
    /// Starts <c>serve --service</c> in <paramref name="workingDirectory"/> (default: the v2 home, as the unit) with
    /// <paramref name="environment"/>; null when it did not answer (noted by the rig).
    /// </summary>
    public async Task<OpencodeServer?> StartAsync(IReadOnlyDictionary<string, string?> environment, CancellationToken cancel, string? workingDirectory = null)
    {
        OpencodeServer server = OpencodeServer.StartIn(Rig.Home, Rig.Binary, Port, ["serve", "--service"], environment, workingDirectory ?? Home.Root, Password);
        OpencodeServer? started = await Rig.TryStartAsync(server, cancel);
        return started;
    }

    /// <summary>
    /// <c>GET /api/plugin</c> (for the project <paramref name="directory"/> when given) until the list settles.
    /// </summary>
    public static async Task<JsonArray> PluginsAsync(OpencodeServer server, string? directory, CancellationToken cancel)
    {
        using OpencodeApi api = server.Api(directory);
        long start = TimeProvider.System.GetTimestamp();
        int previous = -1;
        JsonArray listed = [];
        while (TimeProvider.System.GetElapsedTime(start) < TimeSpan.FromSeconds(20))
        {
            OpencodeApi.Answer answer = await api.SendAsync(HttpMethod.Get, "/api/plugin", body: null, cancel);
            listed = answer.Json?["data"] as JsonArray ?? [];
            if (listed.Count > 0 && listed.Count == previous)
            {
                break;
            }

            previous = listed.Count;
            await Task.Delay(TimeSpan.FromSeconds(2), TimeProvider.System, cancel);
        }

        return listed;
    }

    /// <summary>
    /// The listed plugins that are not builtin, as JSON text.
    /// </summary>
    public static string[] NotBuiltin(JsonArray listed) =>
        [.. listed.Where(p => MeasureRig.Text(p?["source"]?["type"]) is not "builtin").Select(p => p?.ToJsonString() ?? "null")];

    /// <summary>
    /// The probe log lines naming <paramref name="tag"/>.
    /// </summary>
    public static string[] ProbeLines(MeasureRig rig, string tag)
    {
        string log = ProbeLog(rig);
        return File.Exists(log) ? [.. File.ReadAllLines(log).Where(l => l.Contains(" " + tag + " ", StringComparison.Ordinal) || l.EndsWith(" " + tag, StringComparison.Ordinal))] : [];
    }

    /// <summary>
    /// Every path under <paramref name="root"/>, relative to it (links listed, not followed).
    /// </summary>
    public static SortedSet<string> Tree(string root)
    {
        SortedSet<string> paths = new(StringComparer.Ordinal);
        if (Directory.Exists(root))
        {
            foreach (string full in Directory.EnumerateFileSystemEntries(root, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.None, IgnoreInaccessible = true }))
            {
                _ = paths.Add(Path.GetRelativePath(root, full));
            }
        }

        return paths;
    }

    /// <summary>
    /// The download seam: hands out the tarball's bytes.
    /// </summary>
    private sealed class Bytes(byte[] tarball) : ITarballDownload
    {
        public async Task FetchAsync(Uri url, Stream destination, long maxBytes, CancellationToken cancellationToken)
        {
            await destination.WriteAsync(tarball, cancellationToken);
            await destination.FlushAsync(cancellationToken);
        }
    }
}
