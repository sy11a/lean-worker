// `LeanWorker opencode2 install <version>` (spec 0.5, S1, V3, section 13; operator ruling G2): installs an accepted
// opencode 2 version into the v2 home of runtime.json. The platform package's tarball is fetched (https), its sha512
// checked against the version's entry before anything is unpacked, unpacked by the launcher itself (PackageTarball: no
// npm, no install script; no link, device or escaping name) into a fresh folder and swapped into <home>/lib/<version>/;
// the <home>/bin/opencode link is replaced atomically; the pinned plugin folders are copied from the launcher's
// embedded sources and checked against their hashes; the global config, service.json, the password file and the git
// identity are written atomically. It never writes outside the home except the password file, never starts the binary
// and never runs systemctl. The seams (download, git, plugin sources, accepted list, v1 folders) are in-process only.

using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LeanWorker;

internal sealed class Opencode2Install
{
    /// <summary>
    /// The largest tarball fetched.
    /// </summary>
    public const long MaxTarballBytes = 512L * 1024 * 1024;

    /// <summary>
    /// The binary inside the platform package (0.5).
    /// </summary>
    public const string BinaryInPackage = "package/bin/opencode";

    /// <summary>
    /// The prefix of the embedded plugin sources' resource names (LeanWorker.csproj): <c>LeanWorker.opencode2/&lt;name&gt;/&lt;path&gt;</c>.
    /// </summary>
    public const string PluginResourcePrefix = "LeanWorker.opencode2/";

    /// <summary>
    /// The shortest password kept from an existing <c>service.json</c>: as long as one the install makes (32 random
    /// bytes in unpadded base64url).
    /// </summary>
    private const int PasswordLength = 43;

    public required RuntimeConfig Config { get; init; }

    /// <summary>
    /// The accepted list (<see cref="OpencodeVersions.Shipped"/>; a test gives its own, G15).
    /// </summary>
    public required OpencodeVersions Versions { get; init; }

    /// <summary>
    /// The v1 folders the home is guarded against (<see cref="V2Home.ThisUsersV1Folders"/>).
    /// </summary>
    public required IReadOnlyList<string> V1Folders { get; init; }

    /// <summary>
    /// The tarball download (<see cref="TarballDownload"/>; a test gives a local file).
    /// </summary>
    public required ITarballDownload Download { get; init; }

    /// <summary>
    /// A key of the operator's global git config to its value or null (<see cref="GitIdentity.GlobalValueAsync"/>).
    /// </summary>
    public required Func<string, Task<string?>> GitConfig { get; init; }

    /// <summary>
    /// A plugin name to its source files, empty when there is none (<see cref="EmbeddedPluginFiles"/>).
    /// </summary>
    public required Func<string, IReadOnlyList<PluginFile>> PluginFiles { get; init; }

    /// <summary>
    /// R5's <c>compaction.buffer</c> (plan G17, <see cref="LeanWorker.CompactionBuffer.ForHost"/>): computed from the
    /// context lines in use before the first write, so an invalid <c>context-line.json</c> refuses the install. A test
    /// gives its own.
    /// </summary>
    public Func<CompactionBuffer> Compaction { get; init; } = () => CompactionBuffer.ForHost();

    /// <summary>
    /// The install as the shipped launcher runs it: runtime.json from the environment, the embedded list and plugin
    /// sources, the https download, the operator's git.
    /// </summary>
    public static Opencode2Install ForHost()
    {
        return new Opencode2Install
        {
            Config = RuntimeConfig.FromEnvironment(),
            Versions = OpencodeVersions.Shipped(),
            V1Folders = V2Home.ThisUsersV1Folders(),
            Download = new TarballDownload(),
            GitConfig = async key => await GitIdentity.GlobalValueAsync(key).ConfigureAwait(false),
            PluginFiles = name => EmbeddedPluginFiles(name),
        };
    }

    /// <summary>
    /// The platform package's tarball (0.5).
    /// </summary>
    public static Uri PackageUrl(string version) =>
        new($"https://registry.npmjs.org/@opencode/cli-linux-x64/-/cli-linux-x64-{version}.tgz", UriKind.Absolute);

    /// <summary>
    /// Whether <paramref name="version"/> can name a folder and a URL path segment: 1 to 64 characters of
    /// <c>A-Z a-z 0-9 . + -</c>, starting with a letter or digit.
    /// </summary>
    public static bool ValidVersion(string version) =>
        version.Length is > 0 and <= 64 && char.IsAsciiLetterOrDigit(version[0]) && version.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '+' or '-');

    /// <summary>
    /// Installs <paramref name="version"/> (see the file's header). Every refusal is a <see cref="LaunchException"/>
    /// (exit 2), and everything that can refuse without writing (the version, the home check, the password file's
    /// place, another config file, the git identity, the plugin sources, a non-folder at lib, bin or plugins) runs before
    /// the first write. A later failure leaves the previous <c>lib/&lt;version&gt;</c>, link and plugin folders in place
    /// up to the step that failed, and no temp entry behind.
    /// </summary>
    public async Task<Opencode2InstallResult> RunAsync(string version, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(version);
        if (!OperatingSystem.IsLinux())
        {
            throw new LaunchException("opencode2 install runs on Linux only (the package is @opencode/cli-linux-x64)");
        }

        Opencode2Config server = Config.Opencode2 ?? throw new LaunchException(Config.Present
            ? $"opencode2 install needs the opencode2 block (with its url) in {Config.File}"
            : $"opencode2 install needs {Config.File} with an opencode2 block (with its url); the file does not exist");
        OpencodeVersion entry = Accepted(version);

        V2Home home = V2Home.Create(server.Home, V1Folders);
        Opencode2Runtime.RefusePasswordInsideHome(server.PasswordFile, home);
        PluginPins.RefuseUnlistedEntries(home, entry, "the install is refused");
        string gitText = await GitIdentity.ConfigTextAsync(GitConfig).ConfigureAwait(false);
        SortedDictionary<string, IReadOnlyList<PluginFile>> sources = Sources(entry);
        CompactionBuffer compaction = Compaction();
        CreateFolders(home);

        await InstallPackageAsync(version, entry.Integrity, home, cancellationToken).ConfigureAwait(false);
        string target = Path.Combine(home.Lib(version), "package", "bin", "opencode");
        V2HomeFiles.ReplaceLink(home.Binary, target);

        List<(string Name, string Folder, string Hash)> plugins = [];
        foreach ((string name, IReadOnlyList<PluginFile> files) in sources)
        {
            string folder = Path.Combine(home.Plugins, name);
            InstallPlugin(folder, files, entry.Plugins[name]);
            plugins.Add((name, folder, entry.Plugins[name]));
        }

        bool kept = WriteSettings(home, server, [.. plugins.Select(p => p.Folder)], compaction.Value);
        string gitConfig = Path.Combine(home.Root, PluginPins.GitConfigName);
        V2HomeFiles.WriteAtomic(gitConfig, Json.Utf8.GetBytes(gitText), V2HomeFiles.Mode600);

        home.Check();
        PluginPins.Check(home, entry);
        return new Opencode2InstallResult(version, home.Root, home.Lib(version), home.Binary, target, plugins,
            home.ConfigFile, home.ServiceFile, server.Url.Port, kept, server.PasswordFile, gitConfig, server.Unit)
        {
            Compaction = compaction,
        };
    }

    /// <summary>
    /// The source files of the plugin folder <paramref name="name"/> embedded in the launcher (never read from disk):
    /// the resources <c>LeanWorker.opencode2/&lt;name&gt;/&lt;path&gt;</c>; empty when the launcher ships none.
    /// </summary>
    public static IReadOnlyList<PluginFile> EmbeddedPluginFiles(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        System.Reflection.Assembly assembly = typeof(Opencode2Install).Assembly;
        string prefix = PluginResourcePrefix + name + "/";
        List<PluginFile> files = [];
        foreach (string resource in assembly.GetManifestResourceNames())
        {
            string normal = resource.Replace('\\', '/');
            if (!normal.StartsWith(prefix, StringComparison.Ordinal))
            {
                continue;
            }

            using Stream stream = assembly.GetManifestResourceStream(resource)
                ?? throw new LaunchException($"the embedded plugin file {ContextLine.Escape(resource)} cannot be read (a build error)");
            using MemoryStream copy = new();
            stream.CopyTo(copy);
            files.Add(new PluginFile(normal[prefix.Length..], copy.ToArray()));
        }

        return files;
    }

    private OpencodeVersion Accepted(string version)
    {
        string list = Versions.Accepted.Count is 0 ? "none yet" : string.Join(", ", Versions.Accepted.Select(v => ContextLine.Escape(v)));
        OpencodeVersion entry = (Versions.Accepts(version) ? Versions.Entry(version) : null)
            ?? throw new LaunchException($"opencode 2 version \"{ContextLine.Escape(version)}\" is not accepted (opencode-versions.json accepts: {list}); a version is added only by a pull request with a battery run (V2)");
        if (!ValidVersion(version))
        {
            throw new LaunchException($"opencode 2 version \"{ContextLine.Escape(version)}\" cannot name a folder or a package (A-Z, a-z, 0-9 and .+- only)");
        }

        if (!OpencodeVersions.IsHash(entry.Integrity, OpencodeVersions.IntegrityPrefix, 64))
        {
            throw new LaunchException($"opencode-versions.json gives version {ContextLine.Escape(version)} no valid integrity (sha512-<base64>), so its package cannot be checked (0.5)");
        }

        foreach ((string name, string hash) in entry.Plugins)
        {
            if (!PluginPins.ValidName(name) || !OpencodeVersions.IsHash(hash, OpencodeVersions.PluginHashPrefix, 32))
            {
                throw new LaunchException($"opencode-versions.json pins the plugin \"{ContextLine.Escape(name)}\" of version {ContextLine.Escape(version)} with no valid name or hash (V3)");
            }
        }

        return entry;
    }

    private SortedDictionary<string, IReadOnlyList<PluginFile>> Sources(OpencodeVersion entry)
    {
        SortedDictionary<string, IReadOnlyList<PluginFile>> sources = new(StringComparer.Ordinal);
        foreach (string name in entry.Plugins.Keys)
        {
            IReadOnlyList<PluginFile> files = PluginFiles(name);
            if (files.Count is 0)
            {
                throw new LaunchException($"opencode-versions.json pins the plugin folder {ContextLine.Escape(name)} for version {ContextLine.Escape(entry.Version)}, but this launcher ships no such plugin (skills/lean-worker/opencode2/{ContextLine.Escape(name)}/)");
            }

            foreach (PluginFile file in files)
            {
                _ = PackageTarball.SafeRelative(file.RelativePath, $"the plugin {name}'s file");
            }

            sources[name] = files;
        }

        return sources;
    }

    /// <summary>
    /// Refuses a non-folder at <c>lib</c>, <c>bin</c> or <c>plugins</c>, creates the home's folders (mode 700 where
    /// they are new) and checks the home again.
    /// </summary>
    private static void CreateFolders(V2Home home)
    {
        if (OperatingSystem.IsWindows())
        {
            throw V2HomeFiles.Unsupported();
        }

        string lib = Path.Combine(home.Root, "lib");
        string bin = Path.Combine(home.Root, "bin");
        foreach (string folder in (string[])[lib, bin, home.Plugins])
        {
            V2HomeFiles.RefuseNonFolderAt(folder);
        }

        foreach (string folder in (string[])[home.Root, lib, bin, home.Plugins, Path.GetDirectoryName(home.ConfigFile)!, home.DataHome, home.StateHome, home.CacheHome])
        {
            _ = Directory.CreateDirectory(folder, V2HomeFiles.Mode700);
        }

        home.Check();
    }

    private async Task InstallPackageAsync(string version, string integrity, V2Home home, CancellationToken cancellationToken)
    {
        string lib = Path.Combine(home.Root, "lib");
        string tarball = Path.Combine(lib, ".download-" + V2HomeFiles.Token() + ".tgz");
        string unpacked = Path.Combine(lib, ".unpack-" + V2HomeFiles.Token());
        Uri url = PackageUrl(version);
        if (OperatingSystem.IsWindows())
        {
            throw V2HomeFiles.Unsupported();
        }

        try
        {
            await FetchAndUnpackAsync(url, integrity, version, tarball, unpacked, cancellationToken).ConfigureAwait(false);
            string binary = Path.Combine(unpacked, "package", "bin", "opencode");
            if (PluginPins.Entry(binary) is not { Type: EntryType.Regular })
            {
                throw new LaunchException($"the package {url} has no regular file {BinaryInPackage} (0.5)");
            }

            File.SetUnixFileMode(binary, File.GetUnixFileMode(binary) | UnixFileMode.UserExecute);
            V2HomeFiles.Swap(unpacked, home.Lib(version));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or FormatException
                                       or ArgumentException or OverflowException)
        {
            // ArgumentException: invalid UTF-8 in a tar name or pax record (DecoderFallbackException); OverflowException:
            // an octal field or a pax length out of range. Both are a malformed package, refused like the rest.
            throw new LaunchException($"cannot install the package {url}: {ContextLine.Escape(ex.Message)}");
        }
        finally
        {
            V2HomeFiles.RemoveIfPresent(unpacked);
            V2HomeFiles.RemoveIfPresent(tarball);
        }
    }

    /// <summary>
    /// Fetches the tarball at <paramref name="url"/> into the new file <paramref name="tarball"/> (mode 600, capped),
    /// refuses it unless its sha512 is <paramref name="integrity"/>, and only then unpacks it into the new folder
    /// <paramref name="unpacked"/>.
    /// </summary>
    private async Task FetchAndUnpackAsync(Uri url, string integrity, string version, string tarball, string unpacked, CancellationToken cancellationToken)
    {
        if (OperatingSystem.IsWindows())
        {
            throw V2HomeFiles.Unsupported();
        }

        FileStreamOptions options = new() { Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite, UnixCreateMode = V2HomeFiles.Mode600 };
        FileStream stream = new(tarball, options);
        await using (stream.ConfigureAwait(false))
        {
            await Download.FetchAsync(url, stream, MaxTarballBytes, cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            if (stream.Length > MaxTarballBytes)
            {
                throw new LaunchException($"the package {url} is larger than the cap of {MaxTarballBytes.ToString(CultureInfo.InvariantCulture)} bytes");
            }

            _ = stream.Seek(0, SeekOrigin.Begin);
            string actual = OpencodeVersions.IntegrityPrefix + Convert.ToBase64String(await SHA512.HashDataAsync(stream, cancellationToken).ConfigureAwait(false));
            if (!string.Equals(actual, integrity, StringComparison.Ordinal))
            {
                throw new LaunchException($"the package {url} has the integrity {actual}, not the {integrity} opencode-versions.json lists for {ContextLine.Escape(version)}; nothing was unpacked (0.5)");
            }

            _ = stream.Seek(0, SeekOrigin.Begin);
            _ = Directory.CreateDirectory(unpacked, V2HomeFiles.Mode700);
            PackageTarball.Unpack(stream, unpacked);
        }
    }

    /// <summary>
    /// Writes the plugin's <paramref name="files"/> into a fresh folder next to <paramref name="folder"/>, refuses it
    /// unless its <see cref="PluginPins.FolderHash"/> is <paramref name="pinned"/>, then swaps it into place.
    /// </summary>
    private static void InstallPlugin(string folder, IReadOnlyList<PluginFile> files, string pinned)
    {
        string fresh = Path.Combine(Path.GetDirectoryName(folder)!, "." + Path.GetFileName(folder) + ".new-" + V2HomeFiles.Token());
        try
        {
            V2HomeFiles.WriteTree(fresh, files);
            string actual = PluginPins.FolderHash(fresh);
            if (!string.Equals(actual, pinned, StringComparison.Ordinal))
            {
                throw new LaunchException($"the plugin folder {ContextLine.Escape(Path.GetFileName(folder))} this launcher ships hashes to {actual}, not the {pinned} opencode-versions.json pins (V3); nothing was installed for it");
            }

            V2HomeFiles.Swap(fresh, folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new LaunchException($"cannot install the plugin folder {ContextLine.Escape(folder)}: {ContextLine.Escape(ex.Message)}");
        }
        finally
        {
            V2HomeFiles.RemoveIfPresent(fresh);
        }
    }

    /// <summary>
    /// Writes the global config (<c>{"update": "disable", "formatter": false, "lsp": false, "snapshots": false, "automations": false, "plugins": [...]}</c>
    /// with R5's <c>compaction.buffer</c>), <c>service.json</c>
    /// (<c>{port, password}</c>) and the password file, all mode 600; returns whether the password was kept.
    /// </summary>
    private static bool WriteSettings(V2Home home, Opencode2Config server, string[] pluginFolders, string buffer)
    {
        if (OperatingSystem.IsWindows())
        {
            throw V2HomeFiles.Unsupported();
        }

        JsonObject config = new()
        {
            ["update"] = "disable",
            ["formatter"] = false,
            ["lsp"] = false,
            ["snapshots"] = false,
            // #466: the fourth off key, in PluginPins.OffKeys' order. Without it 2.4.2 enables its automations
            // (at/every/cron and MCP-event actions, shell among them, run by the server process on a timer, outside
            // the run/wake/verdict machinery); an unguarded orchestrator session could create one.
            ["automations"] = false,
            ["plugins"] = new JsonArray([.. pluginFolders.Select(p => (JsonNode?)JsonValue.Create(p))]),
            ["compaction"] = new JsonObject { ["buffer"] = buffer },
        };
        V2HomeFiles.WriteAtomic(home.ConfigFile, Json.Utf8.GetBytes(config.ToJsonString(Json.Indented) + "\n"), V2HomeFiles.Mode600);

        V2AgentFile.Stage(home, provider: null, model: null);

        (string password, bool kept) = ServicePassword(home.ServiceFile);
        JsonObject service = new() { ["port"] = server.Url.Port, ["password"] = password };
        V2HomeFiles.WriteAtomic(home.ServiceFile, Json.Utf8.GetBytes(service.ToJsonString(Json.Indented) + "\n"), V2HomeFiles.Mode600);

        // Operator ruling G2: the clients' copy, outside the home; its folder made mode 700 when it is new.
        string folder = Path.GetDirectoryName(server.PasswordFile)!;
        if (PluginPins.Entry(folder) is null)
        {
            _ = Directory.CreateDirectory(folder, V2HomeFiles.Mode700);
        }

        V2HomeFiles.WriteAtomic(server.PasswordFile, Json.Utf8.GetBytes(password + "\n"), V2HomeFiles.Mode600);
        return kept;
    }

    /// <summary>
    /// The server's password: the one <paramref name="serviceFile"/> already holds when it is a regular file no one else
    /// can access with a valid password (kept), else a new one (32 random bytes, base64url). A symlink or other entry
    /// at the path refuses.
    /// </summary>
    private static (string Password, bool Kept) ServicePassword(string serviceFile)
    {
        V2HomeFiles.RefuseNonRegularAt(serviceFile);
        if (OperatingSystem.IsWindows())
        {
            throw V2HomeFiles.Unsupported();
        }

        if (PluginPins.Entry(serviceFile) is { Type: EntryType.Regular } && (File.GetUnixFileMode(serviceFile) & ServerPassword.GroupOrOther) is UnixFileMode.None
            && ExistingPassword(serviceFile) is { } kept)
        {
            return (kept, true);
        }

        return (Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_'), false);
    }

    /// <summary>
    /// The password in an existing <c>service.json</c> when the file is strict JSON with a string <c>password</c> of at
    /// least <see cref="PasswordLength"/> base64url characters; null otherwise (the file is then replaced).
    /// </summary>
    private static string? ExistingPassword(string serviceFile)
    {
        try
        {
            string? text = ContextLine.Read(serviceFile, optional: true);
            return text is not null
                && ContextLine.Strict(serviceFile, () => ContextLine.Document(text, serviceFile))["password"] is JsonValue v
                && v.GetValueKind() is JsonValueKind.String && v.TryGetValue(out string? password)
                && password.Length is >= PasswordLength and <= 256 && password.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
                ? password
                : null;
        }
        catch (LaunchException)
        {
            return null;
        }
    }
}
