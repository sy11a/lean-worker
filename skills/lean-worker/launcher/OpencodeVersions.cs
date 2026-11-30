// The accepted opencode 2 versions (spec V1, V2, section 13): opencode-versions.json, embedded in the launcher at
// build time and never read from disk at run time, so no file, environment variable or flag can widen it (plan G15).
// A version is accepted by exact string equality: no ranges, no prefixes. The list starts empty: no v2 launch is
// possible before the first battery pull request adds a version.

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

    private const string Source = "opencode-versions.json (embedded)";

    private static readonly string[] _topKeys = ["schema", "accepted"];
    private static readonly string[] _entryKeys = ["version", "integrity", "battery", "added", "plugins"];

    private static readonly Lazy<OpencodeVersions> _shipped = new(() => LoadShipped());

    private OpencodeVersions(IReadOnlyList<string> accepted) => Accepted = accepted;

    /// <summary>
    /// The accepted versions, in the file's order.
    /// </summary>
    public IReadOnlyList<string> Accepted { get; }

    /// <summary>
    /// The list built into this launcher.
    /// </summary>
    public static OpencodeVersions Shipped() => _shipped.Value;

    /// <summary>
    /// A list given in-process, for a unit test or the harness (G15). Only code in this assembly and its friend
    /// assemblies can call it; the shipped launcher has no flag, variable or file that reaches it.
    /// </summary>
    internal static OpencodeVersions ForTest(IEnumerable<string> accepted)
    {
        ArgumentNullException.ThrowIfNull(accepted);
        return new OpencodeVersions([.. accepted]);
    }

    /// <summary>
    /// Whether <paramref name="version"/> is in the list, compared as an exact ordinal string.
    /// </summary>
    public bool Accepts(string version) => Accepted.Contains(version, StringComparer.Ordinal);

    private static OpencodeVersions LoadShipped()
    {
        using Stream stream = typeof(OpencodeVersions).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new LaunchException($"{Source} is missing from the launcher (a build error)");
        using StreamReader reader = new(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true));
        return Parse(reader.ReadToEnd(), Source);
    }

    /// <summary>
    /// Parses and validates the file (section 13): schema 1, known keys only, each entry an object with a non-empty
    /// string <c>version</c>, no version twice. Any failure is a <see cref="LaunchException"/>.
    /// </summary>
    internal static OpencodeVersions Parse(string text, string source) => ContextLine.Strict(source, () => ParseDocument(text, source));

    private static OpencodeVersions ParseDocument(string text, string source)
    {
        JsonObject doc = ContextLine.SchemaOneDocument(text, source, _topKeys);
        if (doc["accepted"] is not JsonArray entries)
        {
            throw new LaunchException($"{source}: accepted must be an array, got {ContextLine.Kind(doc["accepted"])}");
        }

        List<string> accepted = [];
        for (int i = 0; i < entries.Count; i++)
        {
            string where = $"accepted[{i.ToString(CultureInfo.InvariantCulture)}]";
            if (entries[i] is not JsonObject entry)
            {
                throw new LaunchException($"{source}: {where} must be an object, got {ContextLine.Kind(entries[i])}");
            }

            ContextLine.RejectUnknown(entry.Select(kv => kv.Key), _entryKeys, source, where);
            if (entry["version"] is not JsonValue vv || vv.GetValueKind() is not JsonValueKind.String || !vv.TryGetValue(out string? version) || version.Length is 0)
            {
                throw new LaunchException($"{source}: {where}.version must be a non-empty string, got {ContextLine.Shown(entry["version"])}");
            }

            ContextLine.RefuseCharacters(version, source, $"{where}.version");
            if (accepted.Contains(version, StringComparer.Ordinal))
            {
                throw new LaunchException($"{source}: {where}.version \"{version}\" is listed twice");
            }

            accepted.Add(version);
        }

        return new OpencodeVersions(accepted);
    }
}
