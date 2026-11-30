// Spec V3: the plugins of the v2 home's global config are pinned. Every entry of `plugin` and `plugins` (2.4.2 reads
// both) is a local plugin folder <home>/plugins/<name> whose content hash is listed for the server's version in
// opencode-versions.json; an npm plugin (name@version) is refused (D16: no npm plugin in the v2 home, as opencode would
// install it with bun into unhashed node_modules). The config has "update": "disable" and only the allowed top-level
// keys, its folder holds only opencode.json and service.json, <home>/.opencode is absent or empty, and the home root
// holds no project config or package manifest (RefusedHomeEntries); a plugin folder is self-contained. The folder hash is one
// definition shared by `opencode2 install` and the launch check:
//   walk the folder without following a link; any entry that is not a regular file or a folder (a symlink included)
//   refuses; for each regular file in ordinal order of its relative path ('/' separators) feed
//   "<relative path>\0<lowercase sha256 hex of the file>\n" into one SHA-256; the hash is "sha256-<base64>".

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LeanWorker;

internal static class PluginPins
{
    /// <summary>
    /// The longest plugin folder name.
    /// </summary>
    public const int MaxNameLength = 100;

    /// <summary>
    /// The most entries the folder hash examines (one more refuses).
    /// </summary>
    public const int MaxEntries = 10_000;

    /// <summary>
    /// The deepest level below the plugin folder the folder hash examines (a deeper entry refuses).
    /// </summary>
    public const int MaxDepth = 32;

    /// <summary>
    /// The only entries the global config folder (<c>&lt;home&gt;/.config/opencode/</c>) may hold; any other one
    /// refuses an install and a launch. opencode reads more than <c>opencode.json</c> from this folder: other config
    /// files (<c>opencode.jsonc</c>, <c>config.json</c>), any <c>.ts</c>/<c>.js</c> file under <c>plugin/</c> or
    /// <c>plugins/</c> with no config entry (<c>HX-M7-plugin-load</c>, A2), and <c>agent/</c>, <c>command/</c>,
    /// <c>mode/</c> and <c>tool/</c> folders that change an agent's tools and permissions. So the folder is closed to
    /// a fixed list instead of a list of known dangers:
    /// <list type="bullet">
    /// <item><c>opencode.json</c>: the global config, written by <c>opencode2 install</c> and checked here (V3).</item>
    /// <item><c>service.json</c>: the server's port and password, written by <c>opencode2 install</c> (plan section 9).</item>
    /// </list>
    /// <c>package.json</c>, <c>bun.lock</c>, <c>node_modules</c> and <c>.gitignore</c> refuse like any other entry:
    /// opencode runs <c>bun install</c> in a config folder holding a <c>package.json</c> (its lifecycle scripts run, a
    /// lockfile can point anywhere, and nothing hashes <c>node_modules</c>), and no npm plugin is allowed (D16).
    /// </summary>
    public static readonly string[] ConfigFolderEntries = ["opencode.json", "service.json"];

    /// <summary>
    /// The entries, relative to the v2 home, that must not exist at all (any type, a symlink included; V3), each
    /// refusing an install and a launch:
    /// <list type="bullet">
    /// <item><c>opencode.json</c>, <c>opencode.jsonc</c>, <c>.claude</c>: the server runs in the home, so opencode reads
    /// them as the project config of its own directory (MAJOR-A; <c>.opencode</c> is checked to be absent or empty).</item>
    /// <item><c>package.json</c>, <c>node_modules</c>, <c>plugins/package.json</c>, <c>plugins/node_modules</c>: a bare
    /// import in a pinned plugin would resolve to unhashed code there (plugin folders must be self-contained), and a
    /// <c>package.json</c> invites a package install.</item>
    /// </list>
    /// </summary>
    public static readonly string[] RefusedHomeEntries =
    [
        "opencode.json",
        "opencode.jsonc",
        ".claude",
        "package.json",
        "node_modules",
        Path.Combine("plugins", "package.json"),
        Path.Combine("plugins", "node_modules"),
    ];

    /// <summary>
    /// The names a plugin folder may not have, as they would sit at a refused <see cref="RefusedHomeEntries"/> path.
    /// </summary>
    private static readonly string[] _reservedNames = ["package.json", "node_modules"];

    /// <summary>
    /// The only top-level keys <c>opencode.json</c> may hold (V3); any other key refuses, as several run programs or
    /// install unpinned packages (<c>provider.*.npm</c>, <c>mcp</c>, <c>formatter</c>, <c>lsp</c>,
    /// <c>experimental.hook</c>). <c>opencode2 install</c> writes no other key.
    /// </summary>
    public static readonly string[] ConfigKeys = ["$schema", "update", "plugin", "plugins"];

    /// <summary>
    /// The two plugin list keys of the global config (2.4.2 reads both).
    /// </summary>
    public static readonly string[] ListKeys = ["plugin", "plugins"];

    private static readonly EnumerationOptions _listing = new()
    {
        RecurseSubdirectories = false,
        AttributesToSkip = FileAttributes.None,
        IgnoreInaccessible = false,
        ReturnSpecialDirectories = false,
    };

    /// <summary>
    /// Whether <paramref name="name"/> is a plugin folder name: a-z, 0-9 and <c>._-</c>, starting with a letter or a
    /// digit, at most <see cref="MaxNameLength"/> characters, and not <c>package.json</c> or <c>node_modules</c>.
    /// </summary>
    public static bool ValidName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return name.Length is > 0 and <= MaxNameLength && (char.IsAsciiLetterLower(name[0]) || char.IsAsciiDigit(name[0]))
            && name.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '.' or '_' or '-')
            && !_reservedNames.Contains(name, StringComparer.Ordinal);
    }

    /// <summary>
    /// The folder hash of <paramref name="folder"/> (this file's header). Throws <see cref="LaunchException"/> when the
    /// folder is missing, a symlink or not a folder, holds an entry that is neither a regular file nor a folder, is
    /// deeper than <see cref="MaxDepth"/> or larger than <see cref="MaxEntries"/>, or cannot be read. Linux only.
    /// </summary>
    public static string FolderHash(string folder)
    {
        ArgumentNullException.ThrowIfNull(folder);
        RequireLinux(folder);
        if (Entry(folder) is not { } top || top.Type is not EntryType.Directory)
        {
            throw new LaunchException($"the plugin folder {ContextLine.Escape(folder)} is missing, a symlink or not a folder (V3)");
        }

        List<(string Relative, string Full)> files = [];
        int entries = 0;
        Collect(folder, string.Empty, 0, files, ref entries);
        files.Sort((a, b) => string.CompareOrdinal(a.Relative, b.Relative));

        using IncrementalHash folderHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach ((string relative, string full) in files)
        {
            string line = relative + "\0" + Convert.ToHexString(FileSha256(full)).ToLowerInvariant() + "\n";
            folderHash.AppendData(Encoding.UTF8.GetBytes(line));
        }

        return OpencodeVersions.PluginHashPrefix + Convert.ToBase64String(folderHash.GetHashAndReset());
    }

    /// <summary>
    /// The V3 check of the v2 home's global config against <paramref name="entry"/> (the accepted entry of the
    /// server's version), each failure a <see cref="LaunchException"/> (exit 2): the config folder holds only
    /// <see cref="ConfigFolderEntries"/>, <c>&lt;home&gt;/.opencode</c> is absent or empty and no
    /// <see cref="RefusedHomeEntries"/> exists (<see cref="RefuseUnlistedConfig"/>); <c>opencode.json</c> present as a
    /// regular file and strict JSON (no duplicate key at any level, no comment, no trailing comma) with only the
    /// top-level <see cref="ConfigKeys"/>; <c>update</c> the string <c>"disable"</c>; <c>plugin</c> and
    /// <c>plugins</c> each absent or an array of strings, every one exactly (no npm plugin, D16)
    /// <c>&lt;home&gt;/plugins/&lt;name&gt;</c> with no symlink on its path, holding a regular <c>package.json</c> whose
    /// <c>main</c> names a regular file inside the folder (no symlink on the way), and whose
    /// <see cref="FolderHash"/> equals <c>entry.Plugins[name]</c>.
    /// </summary>
    public static void Check(V2Home home, OpencodeVersion entry)
    {
        ArgumentNullException.ThrowIfNull(home);
        ArgumentNullException.ThrowIfNull(entry);
        string file = home.ConfigFile;
        RequireLinux(file);
        RefuseUnlistedConfig(home, "the launch is refused");
        JsonObject doc = ReadConfig(file, entry.Version);
        if (doc.Select(p => p.Key).FirstOrDefault(k => !ConfigKeys.Contains(k, StringComparer.Ordinal)) is { } other)
        {
            throw new LaunchException($"{file}: the key \"{ContextLine.Escape(other)}\" is not allowed (V3: the global config holds only {string.Join(", ", ConfigKeys)}; another key can run a program or install an unpinned package); remove it");
        }

        if (doc["update"] is not JsonValue uv || uv.GetValueKind() is not JsonValueKind.String || !uv.TryGetValue(out string? update) || update is not "disable")
        {
            throw new LaunchException($"{file}: update must be the string \"disable\" (V3), got {(doc.ContainsKey("update") ? ContextLine.Shown(doc["update"]) : "nothing")}");
        }

        foreach (string key in ListKeys.Where(k => doc.ContainsKey(k)))
        {
            CheckList(doc[key], key, home, entry, file);
        }
    }

    /// <summary>
    /// The global config <paramref name="file"/> as strict JSON: present, a regular file, no duplicate key, comment or
    /// trailing comma.
    /// </summary>
    private static JsonObject ReadConfig(string file, string version)
    {
        if (Entry(file) is not { } config)
        {
            throw new LaunchException($"the v2 home's global config {ContextLine.Escape(file)} is missing (V3); run LeanWorker opencode2 install {ContextLine.Escape(version)}");
        }

        if (config.Type is not EntryType.Regular)
        {
            throw new LaunchException($"the v2 home's global config {ContextLine.Escape(file)} is not a regular file (a symlink, a folder or a device; V3)");
        }

        string text = ContextLine.Read(file, optional: true)
            ?? throw new LaunchException($"the v2 home's global config {ContextLine.Escape(file)} is missing (V3)");
        return ContextLine.Strict(file, () => ContextLine.Document(text, file));
    }

    private static void CheckList(JsonNode? node, string key, V2Home home, OpencodeVersion entry, string file)
    {
        if (node is not JsonArray list)
        {
            throw new LaunchException($"{file}: {key} must be an array of strings (V3), got {ContextLine.Kind(node)}");
        }

        for (int i = 0; i < list.Count; i++)
        {
            string where = $"{key}[{i.ToString(CultureInfo.InvariantCulture)}]";
            if (list[i] is not JsonValue v || v.GetValueKind() is not JsonValueKind.String || !v.TryGetValue(out string? plugin))
            {
                throw new LaunchException($"{file}: {where} must be a string naming a pinned plugin folder (V3; an object-form entry is refused), got {ContextLine.Kind(list[i])}");
            }

            CheckPlugin(plugin, home, entry, file, where);
        }
    }

    /// <summary>
    /// Refuses when the global config folder of <paramref name="home"/> holds an entry (of any type, a symlink
    /// included) not in <see cref="ConfigFolderEntries"/>, when one of <see cref="RefusedHomeEntries"/> exists (any type,
    /// a symlink included), or when <c>&lt;home&gt;/.opencode</c> is anything but absent or an empty folder (opencode
    /// reads it as a second global config folder); a missing config folder passes. <paramref name="consequence"/> says
    /// what is refused.
    /// </summary>
    internal static void RefuseUnlistedConfig(V2Home home, string consequence)
    {
        ArgumentNullException.ThrowIfNull(home);
        foreach (string relative in RefusedHomeEntries)
        {
            string path = Path.Combine(home.Root, relative);
            if (Entry(path) is not null)
            {
                throw new LaunchException($"{ContextLine.Escape(path)} exists: the v2 home may not hold {string.Join(", ", RefusedHomeEntries)} (V3: opencode reads the server's own folder as a project, and a bare import of a pinned plugin, which must be self-contained, would resolve to unhashed code there), so {consequence}; remove it");
            }
        }

        string folder = Path.GetDirectoryName(home.ConfigFile)!;
        foreach (string path in Listing(folder, consequence))
        {
            string name = Path.GetFileName(path);
            if (!ConfigFolderEntries.Contains(name, StringComparer.Ordinal))
            {
                throw new LaunchException($"{ContextLine.Escape(path)} exists: opencode would read it as config, plugin, agent, command or tool code next to opencode.json, and the folder may hold only {string.Join(", ", ConfigFolderEntries)} (V3), so {consequence}; remove it (move what it holds into your own notes, not into the v2 home)");
            }
        }

        string dot = Path.Combine(home.Root, ".opencode");
        if (Listing(dot, consequence).FirstOrDefault() is not { } inside)
        {
            return;
        }

        throw new LaunchException($"{ContextLine.Escape(inside)} exists: opencode reads {ContextLine.Escape(dot)} as a second global config folder (plugins, agents, commands, config), which must be absent or empty (V3), so {consequence}; remove it");
    }

    /// <summary>
    /// The entries of <paramref name="folder"/>; empty when it does not exist; refuses when it is a symlink or not a
    /// folder, or cannot be read.
    /// </summary>
    private static string[] Listing(string folder, string consequence)
    {
        switch (Entry(folder)?.Type)
        {
            case null:
                return [];
            case EntryType.Directory:
                break;
            default:
                throw new LaunchException($"{ContextLine.Escape(folder)} is a symlink or not a folder (V3), so {consequence}");
        }

        try { return [.. Directory.EnumerateFileSystemEntries(folder, "*", _listing).Order(StringComparer.Ordinal)]; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new LaunchException($"cannot read {ContextLine.Escape(folder)} (V3), so {consequence}: {ContextLine.Escape(ex.Message)}");
        }
    }

    private static void CheckPlugin(string plugin, V2Home home, OpencodeVersion entry, string file, string where)
    {
        string shown = ContextLine.Escape(plugin);
        string prefix = home.Plugins + "/";
        if (!plugin.StartsWith('/'))
        {
            throw new LaunchException($"{file}: {where} \"{shown}\" is not a plugin folder {ContextLine.Escape(prefix)}<name>: npm plugins are not allowed in the v2 home (V3, D16: opencode would install them with bun into code nothing hashes); only the pinned local plugin folders are");
        }

        string name = plugin.StartsWith(prefix, StringComparison.Ordinal) ? plugin[prefix.Length..] : string.Empty;
        if (!ValidName(name))
        {
            throw new LaunchException($"{file}: {where} \"{shown}\" is not a plugin folder of the v2 home: it must be exactly {ContextLine.Escape(prefix)}<name> (V3)");
        }

        if (!entry.Plugins.TryGetValue(name, out string? pinned))
        {
            throw new LaunchException($"{file}: {where} names the plugin folder {shown}, which opencode-versions.json does not pin for version {ContextLine.Escape(entry.Version)} (V3)");
        }

        NoLinkDown("/", plugin, EntryType.Directory, $"{file}: {where}");
        PackageMain(plugin, $"{file}: {where}");
        string actual = FolderHash(plugin);
        if (string.Equals(actual, pinned, StringComparison.Ordinal))
        {
            return;
        }

        throw new LaunchException($"{file}: {where}: the plugin folder {shown} hashes to {actual}, not the {pinned} opencode-versions.json pins for version {ContextLine.Escape(entry.Version)} (V3); reinstall with LeanWorker opencode2 install {ContextLine.Escape(entry.Version)}");
    }

    /// <summary>
    /// The folder's <c>package.json</c> is a regular file of strict JSON whose <c>main</c> is a non-empty string naming
    /// a regular file inside the folder, with no symlink between the folder and it.
    /// </summary>
    private static void PackageMain(string folder, string where)
    {
        string package = Path.Combine(folder, "package.json");
        if (Entry(package) is not { Type: EntryType.Regular })
        {
            throw new LaunchException($"{where}: {ContextLine.Escape(package)} is missing or not a regular file (V3: a plugin folder holds a package.json naming its main)");
        }

        string text = ContextLine.Read(package, optional: true)
            ?? throw new LaunchException($"{where}: {ContextLine.Escape(package)} is missing (V3)");
        JsonObject doc = ContextLine.Strict(package, () => ContextLine.Document(text, package));
        if (doc["main"] is not JsonValue mv || mv.GetValueKind() is not JsonValueKind.String || !mv.TryGetValue(out string? main) || main.Length is 0)
        {
            throw new LaunchException($"{package}: main must be a non-empty string naming the plugin's entry file (V3), got {(doc.ContainsKey("main") ? ContextLine.Shown(doc["main"]) : "nothing")}");
        }

        ContextLine.RefuseCharacters(main, package, "main");
        string full;
        try { full = Path.GetFullPath(main, folder); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new LaunchException($"{package}: main \"{ContextLine.Escape(main)}\" is not a valid path: {ContextLine.Escape(ex.Message)}");
        }

        if (!ResolvedPath.IsAtOrUnder(full, folder) || string.Equals(Path.TrimEndingDirectorySeparator(full), Path.TrimEndingDirectorySeparator(folder), StringComparison.Ordinal))
        {
            throw new LaunchException($"{package}: main \"{ContextLine.Escape(main)}\" leads outside the plugin folder (V3)");
        }

        NoLinkDown(folder, full, EntryType.Regular, $"{package}: main");
    }

    /// <summary>
    /// Every component from below <paramref name="from"/> down to <paramref name="path"/> exists and is not a symlink
    /// (lstat); the intermediate ones are folders and the last is <paramref name="last"/>.
    /// </summary>
    private static void NoLinkDown(string from, string path, EntryType last, string where)
    {
        string current = from;
        string[] parts = Path.GetRelativePath(from, path).Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < parts.Length; i++)
        {
            current = Path.Combine(current, parts[i]);
            EntryType expected = i == parts.Length - 1 ? last : EntryType.Directory;
            if (Entry(current) is not { } e)
            {
                throw new LaunchException($"{where}: {ContextLine.Escape(current)} does not exist (V3)");
            }

            if (e.Type is EntryType.Symlink)
            {
                throw new LaunchException($"{where}: {ContextLine.Escape(current)} is a symlink; no link may sit on a pinned plugin's path (V3)");
            }

            if (e.Type != expected)
            {
                throw new LaunchException($"{where}: {ContextLine.Escape(current)} is not a {(expected is EntryType.Directory ? "folder" : "regular file")} (V3)");
            }
        }
    }

    private static void Collect(string dir, string relative, int depth, List<(string Relative, string Full)> files, ref int entries)
    {
        if (depth > MaxDepth)
        {
            throw new LaunchException($"the plugin folder entry {ContextLine.Escape(dir)} is more than {MaxDepth.ToString(CultureInfo.InvariantCulture)} levels deep (V3)");
        }

        IEnumerable<string> names;
        try { names = [.. Directory.EnumerateFileSystemEntries(dir, "*", _listing)]; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new LaunchException($"cannot read the plugin folder {ContextLine.Escape(dir)}: {ContextLine.Escape(ex.Message)}");
        }

        foreach (string full in names)
        {
            if (++entries > MaxEntries)
            {
                throw new LaunchException($"the plugin folder holds more than {MaxEntries.ToString(CultureInfo.InvariantCulture)} entries (V3)");
            }

            string name = Path.GetFileName(full);
            if (name.Any(c => ContextLine.Refused(c)))
            {
                throw new LaunchException($"the plugin folder entry {ContextLine.Escape(full)} has a control, line-break or bidi character in its name (V3)");
            }

            string rel = relative.Length is 0 ? name : relative + "/" + name;
            switch (Entry(full)?.Type)
            {
                case EntryType.Regular:
                    {
                        files.Add((rel, full));
                        break;
                    }

                case EntryType.Directory:
                    {
                        Collect(full, rel, depth + 1, files, ref entries);
                        break;
                    }

                case EntryType.Symlink:
                    throw new LaunchException($"the plugin folder entry {ContextLine.Escape(full)} is a symlink (V3: a pinned folder holds regular files and folders only)");
                default:
                    throw new LaunchException($"the plugin folder entry {ContextLine.Escape(full)} is not a regular file or a folder (V3)");
            }
        }
    }

    /// <summary>
    /// The sha256 of the regular file at <paramref name="path"/>, read through one handle opened non-blocking (a FIFO
    /// swapped in cannot hang the check) and without following a symlink (one swapped in after the walk's lstat fails
    /// the open), whose type is checked on the handle.
    /// </summary>
    private static byte[] FileSha256(string path)
    {
        try
        {
            int fd = NativeMethods.OpenNonBlocking(path, noFollow: true);
            try
            {
                if (!NativeMethods.StatOf(fd).Regular)
                {
                    throw new LaunchException($"the plugin file {ContextLine.Escape(path)} is not a regular file (V3)");
                }

                using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                byte[] buffer = new byte[64 * 1024];
                int n;
                do
                {
                    n = NativeMethods.ReadFully(fd, buffer);
                    hash.AppendData(buffer, 0, n);
                }
                while (n == buffer.Length);

                return hash.GetHashAndReset();
            }
            finally
            {
                NativeMethods.Close(fd);
            }
        }
        catch (IOException ex)
        {
            throw new LaunchException($"cannot read the plugin file {ContextLine.Escape(path)}: {ContextLine.Escape(ex.Message)}");
        }
    }

    /// <summary>
    /// lstat of <paramref name="path"/> (<see cref="NativeMethods.EntryOf"/>); null when it does not exist; any other
    /// failure refuses.
    /// </summary>
    internal static (EntryType Type, uint Links)? Entry(string path)
    {
        try { return NativeMethods.EntryOf(path); }
        catch (IOException ex)
        {
            throw new LaunchException($"cannot examine {ContextLine.Escape(path)}: {ContextLine.Escape(ex.Message)}");
        }
    }

    private static void RequireLinux(string path)
    {
        if (OperatingSystem.IsLinux())
        {
            return;
        }

        throw new LaunchException($"{ContextLine.Escape(path)}: the plugin pins (V3) can be checked on Linux only");
    }
}
