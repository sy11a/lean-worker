// Spec V3 (#231): the origins a provider's options.baseURL may name, per provider id. The pin is on the host (the
// env API key may only reach a host pinned for that provider): the scheme must match and the host must be on the
// provider's list; port and path are free. http:// passes only to a loopback host, for every provider (the
// operator's local proxy or a test stub; the key never leaves the machine). Every remote origin must be https://
// and on the provider's list. The exact list is provider-origins.json, a config surface: the shipped file next to
// the launcher holds every known provider's own API origin, and the operator's file in the lean-worker config
// directory replaces a provider's list wholesale. Fail closed: a file that is missing, unreadable or malformed
// refuses every baseURL, and a provider with no entry may reach no remote host at all.

using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace LeanWorker;

internal sealed partial class ProviderOrigins
{
    public const string FileName = "provider-origins.json";

    /// <summary>
    /// The largest surface file read; a larger one refuses.
    /// </summary>
    private const long MaxBytes = 64 * 1024;

    /// <summary>
    /// A provider id (ordinal) to its pinned (scheme, host) pairs, as parsed (scheme and host lower-cased by <see cref="Uri"/>).
    /// </summary>
    private readonly Dictionary<string, List<(string Scheme, string Host)>> _pinned;

    private ProviderOrigins(Dictionary<string, List<(string Scheme, string Host)>> pinned) => _pinned = pinned;

    /// <summary>
    /// The surface of this host: the shipped file next to the launcher, with the operator's file in the lean-worker
    /// config directory over it (a provider entry there replaces the shipped one). Any failure is a
    /// <see cref="LaunchException"/> (fail closed).
    /// </summary>
    public static ProviderOrigins ForHost() =>
        Load(Path.Combine(AppContext.BaseDirectory, FileName), ConfigDir.FromEnvironment().File(FileName));

    /// <summary>
    /// Loads <paramref name="shippedFile"/> (required) and overlays the operator's <paramref name="userFile"/>
    /// (optional) per provider: an entry there is that provider's exact list.
    /// </summary>
    public static ProviderOrigins Load(string shippedFile, string userFile)
    {
        Dictionary<string, List<(string Scheme, string Host)>> pinned = new(StringComparer.Ordinal);
        Parse(Read(shippedFile, optional: false) ?? throw new LaunchException($"no {FileName} found (expected one next to the launcher: {shippedFile})"), shippedFile, pinned);
        string? userText = Read(userFile, optional: true);
        if (userText is not null)
        {
            Parse(userText, userFile, pinned);
        }

        return new ProviderOrigins(pinned);
    }

    /// <summary>
    /// The surface of one document, parsed by the same rules (the seam of a test).
    /// </summary>
    internal static ProviderOrigins FromJson(JsonObject doc)
    {
        Dictionary<string, List<(string Scheme, string Host)>> pinned = new(StringComparer.Ordinal);
        Providers(doc, "the document", pinned);
        return new ProviderOrigins(pinned);
    }

    /// <summary>
    /// Whether <paramref name="uri"/> (already https://, or http:// to a loopback host, without user info — the shape
    /// check of <see cref="ProviderPins"/>) names a host pinned for <paramref name="providerId"/>: http to a loopback
    /// host for every provider, else the provider's list; a provider with no entry may reach no remote host.
    /// </summary>
    public bool Allows(string providerId, Uri uri)
    {
        ArgumentNullException.ThrowIfNull(providerId);
        ArgumentNullException.ThrowIfNull(uri);
        if (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)
        {
            return true;
        }

        return _pinned.TryGetValue(providerId, out List<(string Scheme, string Host)>? list) && list.Exists(pinned =>
            string.Equals(pinned.Scheme, uri.Scheme, StringComparison.OrdinalIgnoreCase)
            && string.Equals(pinned.Host, uri.Host, StringComparison.OrdinalIgnoreCase));
    }

    // The same shape as a provider id (ProviderPins.ProviderId's pattern).
    [GeneratedRegex(@"^[A-Za-z0-9._-]{1,64}\z", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex ProviderId();

    private static void Parse(string text, string file, Dictionary<string, List<(string Scheme, string Host)>> into)
    {
        JsonObject doc = ContextLine.Document(text, file);
        if (doc.Select(p => p.Key).FirstOrDefault(k => k is not "providers") is { } other)
        {
            throw new LaunchException($"{file}: the key \"{ContextLine.Escape(other)}\" is not allowed (only \"providers\")");
        }

        Providers(doc, file, into);
    }

    private static void Providers(JsonObject doc, string file, Dictionary<string, List<(string Scheme, string Host)>> into)
    {
        if (doc["providers"] is not JsonObject providers)
        {
            throw new LaunchException($"{file}: providers must be an object, got {ContextLine.Kind(doc["providers"])}");
        }

        foreach ((string id, JsonNode? value) in providers)
        {
            if (!ProviderId().IsMatch(id))
            {
                throw new LaunchException($"{file}: the provider id \"{ContextLine.Escape(id)}\" is not [A-Za-z0-9._-]{{1,64}}");
            }

            if (value is not JsonArray list)
            {
                throw new LaunchException($"{file}: providers.{ContextLine.Escape(id)} must be an array of origin strings, got {ContextLine.Kind(value)}");
            }

            List<(string Scheme, string Host)> hosts = [];
            foreach (JsonNode? item in list)
            {
                if (item is not JsonValue v || v.GetValueKind() is not JsonValueKind.String || !v.TryGetValue(out string? origin))
                {
                    throw new LaunchException($"{file}: providers.{ContextLine.Escape(id)} must hold origin strings, got {ContextLine.Kind(item)}");
                }

                if (!Uri.TryCreate(origin, UriKind.Absolute, out Uri? uri) || uri.UserInfo.Length > 0 || uri.Scheme != Uri.UriSchemeHttps)
                {
                    throw new LaunchException($"{file}: providers.{ContextLine.Escape(id)} holds \"{ContextLine.Escape(origin)}\", which is not an https:// origin without user info (http:// to a loopback host is allowed for every provider without an entry; a remote http:// origin is never allowed)");
                }

                hosts.Add((uri.Scheme, uri.Host));
            }

            into[id] = hosts;
        }
    }

    /// <summary>
    /// The text of a regular file of at most <see cref="MaxBytes"/> bytes; null only when <paramref name="optional"/>
    /// and the file does not exist. Any other failure is a <see cref="LaunchException"/> naming the file.
    /// </summary>
    private static string? Read(string file, bool optional)
    {
        if (PluginPins.Entry(file) is not { } entry)
        {
            return optional ? null : throw new LaunchException($"no {FileName} found (expected one next to the launcher: {file})");
        }

        if (entry.Type is not EntryType.Regular)
        {
            throw new LaunchException($"{file} is not a regular file (a folder, a symlink, a FIFO or a device)");
        }

        try
        {
            using FileStream stream = new(file, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length > MaxBytes)
            {
                throw new LaunchException($"{file} is larger than {MaxBytes.ToString(System.Globalization.CultureInfo.InvariantCulture)} bytes");
            }

            using StreamReader reader = new(stream, Encoding.UTF8);
            return reader.ReadToEnd();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            throw new LaunchException($"{file} could not be read: {ContextLine.Escape(ex.Message)}");
        }
    }
}
