// The accepted opencode 2 versions (spec V1, V2, V3, section 13): opencode-versions.json, embedded in the launcher at
// build time and never read from disk at run time, so no file, environment variable or flag can widen it (plan G15).
// A version is accepted by exact string equality: no ranges, no prefixes. The list starts empty: no v2 launch is
// possible before the first battery pull request adds a version. Each entry carries the package's integrity (0.5)
// and the plugin folder hashes (V3) that `opencode2 install` and the V3 check hold the v2 home to.

using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LeanWorker;

internal sealed class OpencodeVersions
{
    /// <summary>
    /// The embedded resource's name (LeanWorker.csproj).
    /// </summary>
    public const string ResourceName = "LeanWorker.opencode-versions.json";

    /// <summary>
    /// The prefix of an entry's <c>integrity</c>: the npm sha512 integrity of the platform package's tarball.
    /// </summary>
    public const string IntegrityPrefix = "sha512-";

    /// <summary>
    /// The prefix of a plugin folder hash (<see cref="PluginPins.FolderHash"/>).
    /// </summary>
    public const string PluginHashPrefix = "sha256-";

    private const string Source = "opencode-versions.json (embedded)";

    private static readonly string[] _topKeys = ["schema", "accepted"];
    private static readonly string[] _entryKeys = ["version", "integrity", "battery", "added", "plugins"];

    private static readonly Lazy<OpencodeVersions> _shipped = new(() => LoadShipped());

    private readonly IReadOnlyList<OpencodeVersion> _entries;

    private OpencodeVersions(IReadOnlyList<OpencodeVersion> entries)
    {
        _entries = entries;
        Accepted = [.. entries.Select(e => e.Version)];
    }

    /// <summary>
    /// The accepted versions, in the file's order.
    /// </summary>
    public IReadOnlyList<string> Accepted { get; }

    /// <summary>
    /// The list built into this launcher.
    /// </summary>
    public static OpencodeVersions Shipped() => _shipped.Value;

    /// <summary>
    /// A list given in-process, for a unit test or the harness (G15): each version with no integrity (an install of it
    /// refuses) and no plugins. Only code in this assembly and its friend assemblies can call it; the shipped launcher
    /// has no flag, variable or file that reaches it.
    /// </summary>
    internal static OpencodeVersions ForTest(IEnumerable<string> accepted)
    {
        ArgumentNullException.ThrowIfNull(accepted);
        return new OpencodeVersions([.. accepted.Select(v => new OpencodeVersion(v, string.Empty, string.Empty, string.Empty, new Dictionary<string, string>(StringComparer.Ordinal)))]);
    }

    /// <summary>
    /// A list of full entries given in-process, for a unit test or the harness (G15): an install test's integrity and
    /// plugin hashes. Not validated (a test may give a malformed entry on purpose); reached by no flag, variable or file.
    /// </summary>
    internal static OpencodeVersions ForTestEntries(IEnumerable<OpencodeVersion> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        return new OpencodeVersions([.. entries]);
    }

    /// <summary>
    /// Whether <paramref name="version"/> is in the list, compared as an exact ordinal string.
    /// </summary>
    public bool Accepts(string version) => Accepted.Contains(version, StringComparer.Ordinal);

    /// <summary>
    /// The entry of <paramref name="version"/> (exact ordinal compare); null when it is not listed.
    /// </summary>
    public OpencodeVersion? Entry(string version) => _entries.FirstOrDefault(e => string.Equals(e.Version, version, StringComparison.Ordinal));

    private static OpencodeVersions LoadShipped()
    {
        using Stream stream = typeof(OpencodeVersions).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new LaunchException($"{Source} is missing from the launcher (a build error)");
        using StreamReader reader = new(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true));
        return Parse(reader.ReadToEnd(), Source);
    }

    /// <summary>
    /// Parses and validates the file (section 13): schema 1, known keys only, each entry an object with a non-empty
    /// string <c>version</c> listed once, an <c>integrity</c> <c>sha512-&lt;base64 of 64 bytes&gt;</c>, non-empty strings
    /// <c>battery</c> and <c>added</c>, and a <c>plugins</c> object (possibly empty) mapping a plugin folder name
    /// (<see cref="PluginPins.ValidName"/>) to <c>sha256-&lt;base64 of 32 bytes&gt;</c>; all five are required. Any
    /// failure is a <see cref="LaunchException"/>.
    /// </summary>
    internal static OpencodeVersions Parse(string text, string source) => ContextLine.Strict(source, () => ParseDocument(text, source));

    private static OpencodeVersions ParseDocument(string text, string source)
    {
        JsonObject doc = ContextLine.SchemaOneDocument(text, source, _topKeys);
        if (doc["accepted"] is not JsonArray entries)
        {
            throw new LaunchException($"{source}: accepted must be an array, got {ContextLine.Kind(doc["accepted"])}");
        }

        List<OpencodeVersion> accepted = [];
        for (int i = 0; i < entries.Count; i++)
        {
            string where = $"accepted[{i.ToString(CultureInfo.InvariantCulture)}]";
            if (entries[i] is not JsonObject entry)
            {
                throw new LaunchException($"{source}: {where} must be an object, got {ContextLine.Kind(entries[i])}");
            }

            ContextLine.RejectUnknown(entry.Select(kv => kv.Key), _entryKeys, source, where);
            string version = Text(entry, "version", source, where);
            if (accepted.Exists(e => string.Equals(e.Version, version, StringComparison.Ordinal)))
            {
                throw new LaunchException($"{source}: {where}.version \"{version}\" is listed twice");
            }

            string integrity = Text(entry, "integrity", source, where);
            if (!IsHash(integrity, IntegrityPrefix, 64))
            {
                throw new LaunchException($"{source}: {where}.integrity must be \"{IntegrityPrefix}\" and the base64 of a 64-byte sha512 digest, got \"{ContextLine.Escape(integrity)}\"");
            }

            string battery = Text(entry, "battery", source, where);
            string added = Text(entry, "added", source, where);
            accepted.Add(new OpencodeVersion(version, integrity, battery, added, Plugins(entry, source, where)));
        }

        return new OpencodeVersions(accepted);
    }

    private static string Text(JsonObject entry, string key, string source, string where)
    {
        if (entry[key] is not JsonValue v || v.GetValueKind() is not JsonValueKind.String || !v.TryGetValue(out string? s) || s.Length is 0)
        {
            throw new LaunchException($"{source}: {where}.{key} must be a non-empty string, got {(entry.ContainsKey(key) ? ContextLine.Shown(entry[key]) : "nothing (it is required)")}");
        }

        ContextLine.RefuseCharacters(s, source, $"{where}.{key}");
        return s;
    }

    private static Dictionary<string, string> Plugins(JsonObject entry, string source, string where)
    {
        if (entry["plugins"] is not JsonObject plugins)
        {
            throw new LaunchException($"{source}: {where}.plugins must be an object (possibly empty), got {(entry.ContainsKey("plugins") ? ContextLine.Kind(entry["plugins"]) : "nothing (it is required)")}");
        }

        Dictionary<string, string> hashes = new(StringComparer.Ordinal);
        foreach ((string name, JsonNode? value) in plugins)
        {
            ContextLine.RefuseCharacters(name, source, $"{where}.plugins key");
            if (!PluginPins.ValidName(name))
            {
                throw new LaunchException($"{source}: {where}.plugins key \"{ContextLine.Escape(name)}\" is not a plugin folder name (a-z, 0-9 and ._- starting with a letter or digit, at most {PluginPins.MaxNameLength.ToString(CultureInfo.InvariantCulture)} characters)");
            }

            if (value is not JsonValue v || v.GetValueKind() is not JsonValueKind.String || !v.TryGetValue(out string? hash) || !IsHash(hash, PluginHashPrefix, 32))
            {
                throw new LaunchException($"{source}: {where}.plugins.{name} must be \"{PluginHashPrefix}\" and the base64 of a 32-byte sha256 digest, got {ContextLine.Shown(value)}");
            }

            hashes[name] = hash;
        }

        return hashes;
    }

    /// <summary>
    /// Whether <paramref name="text"/> is <paramref name="prefix"/> followed by canonical padded base64 of exactly
    /// <paramref name="bytes"/> bytes.
    /// </summary>
    internal static bool IsHash(string text, string prefix, int bytes)
    {
        if (!text.StartsWith(prefix, StringComparison.Ordinal))
        {
            return false;
        }

        string b64 = text[prefix.Length..];
        byte[] buffer = new byte[bytes + 3];
        return Convert.TryFromBase64String(b64, buffer, out int written) && written == bytes
            && string.Equals(Convert.ToBase64String(buffer, 0, written), b64, StringComparison.Ordinal);
    }
}
