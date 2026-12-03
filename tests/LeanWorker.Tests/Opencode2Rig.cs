using System.Globalization;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The folders and seams of one <c>opencode2 install</c> test (spec 0.5, S1, V3), all under one temp folder: a fake
/// real home (whose v1 folders the v2 home is guarded against), the v2 home, the state folder holding the password
/// file, and runtime.json's parsed text. The tarball comes from memory through the download seam, the git identity
/// from a dictionary, the plugin sources from <see cref="PluginSources"/>, and the accepted list is built in-process
/// with the tarball's real sha512 and the plugin folders' hashes. Nothing touches the real home, config, state or git.
/// </summary>
[UnsupportedOSPlatform("windows")]
internal sealed class Opencode2Rig : IDisposable
{
    public const string Version = "2.4.2";
    public const int Port = 4296;
    public const string GitName = "Test Operator";
    public const string GitEmail = "operator@example.com";

    /// <summary>
    /// The plugin folder of <see cref="WithProbePlugin"/>.
    /// </summary>
    public const string ProbeName = "probe";

    private readonly TempDirs _dirs = new();

    public Opencode2Rig()
    {
        Base = ResolvedPath.Of(_dirs.Create("lw-oc2i"));
        RealHome = Directory.CreateDirectory(Path.Combine(Base, "realhome")).FullName;
        Home = Path.Combine(Base, "v2");
        State = Path.Combine(Base, "state");
        PasswordFile = Path.Combine(State, "opencode2", "server.password");
        ConfigDirectory = Directory.CreateDirectory(Path.Combine(Base, "config")).FullName;
        V1Folders = [.. V2Home.V1Folders.Select(f => Path.Combine(RealHome, f))];
    }

    public string Base { get; }

    public string RealHome { get; }

    public string Home { get; }

    public string State { get; }

    public string PasswordFile { get; }

    public string ConfigDirectory { get; }

    public IReadOnlyList<string> V1Folders { get; }

    /// <summary>
    /// The bytes the download seam hands out.
    /// </summary>
    public byte[] Tarball { get; set; } = TarBall.Package().Gzip();

    /// <summary>
    /// The plugin sources by name (the seam of the embedded plugin folders).
    /// </summary>
    public Dictionary<string, IReadOnlyList<PluginFile>> PluginSources { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// The operator's global git config as the seam reads it.
    /// </summary>
    public Dictionary<string, string?> Git { get; } = new(StringComparer.Ordinal) { ["user.name"] = GitName, ["user.email"] = GitEmail };

    /// <summary>
    /// The URLs the download seam was asked for.
    /// </summary>
    public List<Uri> Downloads { get; } = [];

    public string ConfigFolder => Path.Combine(Home, ".config", "opencode");

    public string ConfigFile => Path.Combine(ConfigFolder, "opencode.json");

    public string ServiceFile => Path.Combine(ConfigFolder, "service.json");

    public string GitConfigFile => Path.Combine(Home, ".gitconfig");

    public string LibFolder => Path.Combine(Home, "lib", Version);

    public string BinaryLink => Path.Combine(Home, "bin", "opencode");

    public string ProbeFolder => Path.Combine(Home, "plugins", ProbeName);

    /// <summary>
    /// runtime.json with the v2 home, url and password file of this rig.
    /// </summary>
    public RuntimeConfig Config
    {
        get
        {
            string json = "{\"schema\":1,\"opencodeDefault\":\"v1\",\"opencode2\":{\"url\":\"http://127.0.0.1:" + Port.ToString(CultureInfo.InvariantCulture)
                + "\",\"home\":\"" + Home + "\",\"passwordFile\":\"" + PasswordFile + "\"}}";
            return RuntimeConfig.Parse(json, Path.Combine(ConfigDirectory, RuntimeConfig.FileName), _ => null, RealHome);
        }
    }

    /// <summary>
    /// The files of the probe plugin: a package.json naming its main, and the main.
    /// </summary>
    public static IReadOnlyList<PluginFile> ProbeFiles(string body = "export const Probe = async () => ({})\n")
    {
        return
        [
            new("package.json", Encoding.UTF8.GetBytes("{\"name\":\"probe\",\"main\":\"index.js\"}\n")),
            new("index.js", Encoding.UTF8.GetBytes(body)),
        ];
    }

    /// <summary>
    /// Adds the probe plugin to the sources (and so to the entry's <c>plugins</c> map).
    /// </summary>
    public Opencode2Rig WithProbePlugin()
    {
        PluginSources[ProbeName] = ProbeFiles();
        return this;
    }

    /// <summary>
    /// The folder hash of <paramref name="files"/> by the definition of spec V3, computed here independently of
    /// <see cref="PluginPins.FolderHash"/>: for each file in ordinal order of its relative path,
    /// <c>&lt;path&gt;\0&lt;lowercase sha256 hex&gt;\n</c>, all fed into one SHA-256, as <c>sha256-&lt;base64&gt;</c>.
    /// </summary>
    public static string ExpectedHash(IEnumerable<PluginFile> files)
    {
        StringBuilder lines = new();
        foreach (PluginFile file in files.OrderBy(f => f.RelativePath, StringComparer.Ordinal))
        {
            _ = lines.Append(file.RelativePath).Append('\0').Append(Convert.ToHexString(SHA256.HashData(file.Content)).ToLowerInvariant()).Append('\n');
        }

        return "sha256-" + Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(lines.ToString())));
    }

    /// <summary>
    /// The npm integrity of <paramref name="bytes"/>.
    /// </summary>
    public static string Integrity(byte[] bytes) => "sha512-" + Convert.ToBase64String(SHA512.HashData(bytes));

    /// <summary>
    /// The entry of <paramref name="version"/>: the integrity of <see cref="Tarball"/> and the hash of every plugin
    /// source, unless <paramref name="integrity"/> or <paramref name="plugins"/> are given.
    /// </summary>
    public OpencodeVersion Entry(string version = Version, string? integrity = null, IReadOnlyDictionary<string, string>? plugins = null)
    {
        IReadOnlyDictionary<string, string> hashes = plugins ?? PluginSources.ToDictionary(kv => kv.Key, kv => ExpectedHash(kv.Value), StringComparer.Ordinal);
        return new(version, integrity ?? Integrity(Tarball), "https://example.invalid/battery/1", "2026-11-30", hashes);
    }

    /// <summary>
    /// The install with this rig's seams and <paramref name="versions"/> (default: <see cref="Entry"/> only).
    /// </summary>
    public Opencode2Install Install(OpencodeVersions? versions = null)
    {
        return new()
        {
            Config = Config,
            Versions = versions ?? OpencodeVersions.ForTestEntries([Entry()]),
            V1Folders = V1Folders,
            Download = new LocalDownload(this),
            GitConfig = key => Task.FromResult(Git.GetValueOrDefault(key)),
            PluginFiles = name => PluginSources.TryGetValue(name, out IReadOnlyList<PluginFile>? files) ? files : [],
            Compaction = Compaction ?? (() => CompactionBuffer.ForHost()),
        };
    }

    /// <summary>
    /// R5 (P3-13): the install's compaction buffer seam; null keeps the shipped one (the host's context lines).
    /// </summary>
    public Func<CompactionBuffer>? Compaction { get; set; }

    public async Task<Opencode2InstallResult> RunAsync(string version = Version, OpencodeVersions? versions = null)
    {
        Opencode2InstallResult result = await Install(versions).RunAsync(version, TestContext.Current.CancellationToken);
        return result;
    }

    /// <summary>
    /// A home this rig installed; refuses when the install fails.
    /// </summary>
    public async Task<V2Home> InstalledAsync()
    {
        _ = await RunAsync();
        return V2Home.Create(Home, V1Folders);
    }

    /// <summary>
    /// Every path under <paramref name="root"/>, relative to it, a symlink listed but not followed.
    /// </summary>
    public static SortedSet<string> Tree(string root)
    {
        SortedSet<string> paths = new(StringComparer.Ordinal);
        if (!Directory.Exists(root))
        {
            return paths;
        }

        Walk(root, root, paths);
        return paths;
    }

    /// <summary>
    /// The regular files under <paramref name="root"/>, relative to it.
    /// </summary>
    public static string[] Files(string root) =>
        [.. Tree(root).Where(p => PluginPins.Entry(Path.Combine(root, p)) is { Type: EntryType.Regular })];

    public void Dispose() => _dirs.Dispose();

    private static void Walk(string root, string dir, SortedSet<string> paths)
    {
        foreach (string full in Directory.EnumerateFileSystemEntries(dir))
        {
            _ = paths.Add(Path.GetRelativePath(root, full));
            if (PluginPins.Entry(full) is { Type: EntryType.Directory })
            {
                Walk(root, full, paths);
            }
        }
    }

    /// <summary>
    /// The download seam: writes the rig's tarball, records the URL.
    /// </summary>
    private sealed class LocalDownload(Opencode2Rig rig) : ITarballDownload
    {
        public async Task FetchAsync(Uri url, Stream destination, long maxBytes, CancellationToken cancellationToken)
        {
            rig.Downloads.Add(url);
            await destination.WriteAsync(rig.Tarball, cancellationToken);
        }
    }
}
