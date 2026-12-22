// runtime.json (spec 0.4, S2, section 13): which opencode runtime a run uses by default, and where the opencode 2
// server, its password file and the v2 home are. Read from the config directory (ConfigDir) with the same rules as
// context-line.json: strict JSON, no duplicate key, unknown keys an error, schema 1. A missing file means v1 and no
// server. Nothing is guessed: the server's URL comes from this file only (no default port, no service.json).

using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LeanWorker;

internal sealed class RuntimeConfig
{
    public const string FileName = "runtime.json";
    public const string V1 = "v1";
    public const string V2 = "v2";

    /// <summary>
    /// The v2 home when the file names none (section 13), under the user's home.
    /// </summary>
    public static readonly string[] DefaultHomeParts = [".local", "share", "lean-worker", "opencode2"];

    /// <summary>
    /// The unit when the file names none (S1).
    /// </summary>
    public const string DefaultUnit = "lean-worker-opencode2.service";

    /// <summary>
    /// The machine's managed opencode service port (S1): never the v2 server's.
    /// </summary>
    public const int ManagedServicePort = 49374;

    private static readonly string[] _topKeys = ["schema", "opencodeDefault", "opencode2", "wake"];
    private static readonly string[] _opencode2Keys = ["home", "url", "passwordFile", "unit"];
    private static readonly string[] _wakeKeys = ["relay"];

    private RuntimeConfig(string file, bool present, string opencodeDefault, Opencode2Config? opencode2, string? wakeRelay = null)
    {
        File = file;
        Present = present;
        OpencodeDefault = opencodeDefault;
        Opencode2 = opencode2;
        WakeRelay = wakeRelay;
    }

    /// <summary>
    /// <c>wake.relay</c>: the absolute path of the <c>msg-relay</c> command a v2 run's wake to a Claude owner runs (spec
    /// K3); null when the file names none (the command is then looked up on PATH).
    /// </summary>
    public string? WakeRelay { get; }

    /// <summary>
    /// The file's path (whether or not it exists).
    /// </summary>
    public string File { get; }

    /// <summary>
    /// Whether the file exists.
    /// </summary>
    public bool Present { get; }

    /// <summary>
    /// <c>v1</c> or <c>v2</c>: the runtime of an opencode run without <c>--opencode</c> (0.4). <c>v1</c> when the file
    /// or the key is missing.
    /// </summary>
    public string OpencodeDefault { get; }

    /// <summary>
    /// The server settings; null when the file has no <c>opencode2</c> block (no server).
    /// </summary>
    public Opencode2Config? Opencode2 { get; }

    /// <summary>
    /// Loads <c>runtime.json</c> from <paramref name="dir"/>. A missing file (or config directory) is v1 with no
    /// server; an unreadable, malformed or invalid file throws <see cref="LaunchException"/> naming the file and the
    /// rule. <paramref name="env"/> and <paramref name="home"/> give the defaults of the paths (the state directory,
    /// the home a <c>~</c> stands for).
    /// </summary>
    public static RuntimeConfig Load(ConfigDir dir, Func<string, string?> env, string home)
    {
        ArgumentNullException.ThrowIfNull(dir);
        string file = dir.File(FileName);
        string? text;
        try { text = ContextLine.Read(file, optional: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new LaunchException($"{file} could not be read: {ContextLine.Escape(ex.Message)}");
        }

        return text is null ? new RuntimeConfig(file, present: false, V1, opencode2: null) : Parse(text, file, env, home);
    }

    /// <summary>
    /// The file for this process's environment (<see cref="ConfigDir.FromEnvironment"/>).
    /// </summary>
    public static RuntimeConfig FromEnvironment() =>
        Load(ConfigDir.FromEnvironment(), name => Environment.GetEnvironmentVariable(name), Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

    /// <summary>
    /// Parses and validates the file's text. Any failure is a <see cref="LaunchException"/>.
    /// </summary>
    internal static RuntimeConfig Parse(string text, string file, Func<string, string?> env, string home)
    {
        ArgumentNullException.ThrowIfNull(env);
        return ContextLine.Strict(file, () => ParseDocument(text, file, env, home));
    }

    private static RuntimeConfig ParseDocument(string text, string file, Func<string, string?> env, string home)
    {
        JsonObject doc = ContextLine.SchemaOneDocument(text, file, _topKeys);
        string opencodeDefault = V1;
        if (doc.ContainsKey("opencodeDefault"))
        {
            string value = Text(doc["opencodeDefault"], file, "opencodeDefault");
            opencodeDefault = value is V1 or V2
                ? value
                : throw new LaunchException($"{file}: opencodeDefault must be \"v1\" or \"v2\", got \"{ContextLine.Escape(value)}\"");
        }

        Opencode2Config? opencode2 = null;
        if (doc.ContainsKey("opencode2"))
        {
            opencode2 = doc["opencode2"] is JsonObject block
                ? ServerBlock(block, file, env, home)
                : throw new LaunchException($"{file}: opencode2 must be an object, got {ContextLine.Kind(doc["opencode2"])}");
        }

        string? wakeRelay = null;
        if (doc.ContainsKey("wake"))
        {
            if (doc["wake"] is not JsonObject wake)
            {
                throw new LaunchException($"{file}: wake must be an object, got {ContextLine.Kind(doc["wake"])}");
            }

            ContextLine.RejectUnknown(wake.Select(kv => kv.Key), _wakeKeys, file, "wake");
            if (wake.ContainsKey("relay"))
            {
                wakeRelay = Expand(Text(wake["relay"], file, "wake.relay"), file, "wake.relay", home);
            }
        }

        return new RuntimeConfig(file, present: true, opencodeDefault, opencode2, wakeRelay);
    }

    private static Opencode2Config ServerBlock(JsonObject block, string file, Func<string, string?> env, string home)
    {
        ContextLine.RejectUnknown(block.Select(kv => kv.Key), _opencode2Keys, file, "opencode2");
        if (!block.ContainsKey("url"))
        {
            throw new LaunchException($"{file}: opencode2.url is required (the server's loopback http URL with its port; nothing guesses one)");
        }

        Uri url = Url(Text(block["url"], file, "opencode2.url"), file);

        string v2Home = block.ContainsKey("home")
            ? Expand(Text(block["home"], file, "opencode2.home"), file, "opencode2.home", home)
            : Path.Combine([HomeOrThrow(home, file, "opencode2.home"), .. DefaultHomeParts]);

        string passwordFile = block.ContainsKey("passwordFile")
            ? Expand(Text(block["passwordFile"], file, "opencode2.passwordFile"), file, "opencode2.passwordFile", home)
            : DefaultPasswordFile(env, home, file);

        string unit = DefaultUnit;
        if (block.ContainsKey("unit"))
        {
            unit = Text(block["unit"], file, "opencode2.unit");
            if (!ValidUnit(unit))
            {
                throw new LaunchException($"{file}: opencode2.unit must be a systemd service name (A-Z, a-z, 0-9 and @._- ending in .service), got \"{ContextLine.Escape(unit)}\"");
            }
        }

        return new Opencode2Config(v2Home, url, passwordFile, unit) { HomeConfigured = block.ContainsKey("home") };
    }

    /// <summary>
    /// <c>&lt;state&gt;/opencode2/server.password</c> (plan G2 ruling): outside the v2 home, so a tool shell whose
    /// <c>HOME</c> is the v2 home does not find it there.
    /// </summary>
    private static string DefaultPasswordFile(Func<string, string?> env, string home, string file)
    {
        string? state = StatusIndex.StateRoot(name => name is "HOME" ? home : env(name));
        return state is null
            ? throw new LaunchException($"{file}: opencode2.passwordFile is not set and no state directory is known (HOME, XDG_STATE_HOME and {StatusIndex.StateDirVariable} give no absolute path)")
            : Path.Combine(ConfigDir.Clean(state, "the state directory"), "opencode2", "server.password");
    }

    private static string Text(JsonNode? node, string file, string where)
    {
        if (node is not JsonValue v || v.GetValueKind() is not JsonValueKind.String || !v.TryGetValue(out string? s))
        {
            throw new LaunchException($"{file}: {where} must be a string, got {ContextLine.Shown(node)}");
        }

        ContextLine.RefuseCharacters(s, file, where);
        return s.Length is 0 ? throw new LaunchException($"{file}: {where} must not be empty") : s;
    }

    /// <summary>
    /// <c>~</c> or <c>~/...</c> expanded to <paramref name="home"/> (no <c>~user</c>); the result must be a plain
    /// absolute path (<see cref="ConfigDir.Clean"/>).
    /// </summary>
    private static string Expand(string value, string file, string where, string home)
    {
        string path = value;
        if (value is "~" || value.StartsWith("~/", StringComparison.Ordinal))
        {
            path = HomeOrThrow(home, file, where) + value[1..];
        }
        else if (value.StartsWith('~'))
        {
            throw new LaunchException($"{file}: {where} may start with ~ or ~/ only (no ~user), got \"{ContextLine.Escape(value)}\"");
        }

        return Path.IsPathFullyQualified(path)
            ? ConfigDir.Clean(path, $"{file}: {where}")
            : throw new LaunchException($"{file}: {where} must be an absolute path (or start with ~/), got \"{ContextLine.Escape(value)}\"");
    }

    private static string HomeOrThrow(string home, string file, string where)
    {
        return !string.IsNullOrEmpty(home) && Path.IsPathFullyQualified(home)
            ? Path.TrimEndingDirectorySeparator(ConfigDir.Clean(home, "the home directory"))
            : throw new LaunchException($"{file}: {where} needs the home directory, which is not an absolute path");
    }

    /// <summary>
    /// The server URL: <c>http</c>, an IP loopback literal host (127.0.0.0/8 or ::1; a host name is refused, as it
    /// could resolve elsewhere), an explicit port from 1 to 65535 that is not 80 and not the managed service's, and
    /// nothing else (no
    /// user, path, query or fragment).
    /// </summary>
    private static Uri Url(string text, string file)
    {
        string bad = $"{file}: opencode2.url must be a loopback http URL like http://127.0.0.1:4296, got \"{ContextLine.Escape(text)}\"";
        if (PortAbove65535(text))
        {
            // Uri.TryCreate refuses such a port itself, which would read as a scheme error.
            throw new LaunchException(bad + " (the port must be 1 to 65535, and not 0)");
        }

        if (!Uri.TryCreate(text, UriKind.Absolute, out Uri? url) || url.Scheme != Uri.UriSchemeHttp)
        {
            throw new LaunchException(bad + " (the scheme must be http)");
        }

        if (url.HostNameType is not (UriHostNameType.IPv4 or UriHostNameType.IPv6) || !IPAddress.TryParse(url.DnsSafeHost, out IPAddress? ip) || !IPAddress.IsLoopback(ip))
        {
            throw new LaunchException(bad + " (the host must be a loopback IP address: 127.0.0.1 or [::1])");
        }

        if (url.IsDefaultPort)
        {
            throw new LaunchException(bad + " (it must name its port, and not 80)");
        }

        if (url.Port is < 1 or > 65535)
        {
            throw new LaunchException(bad + " (the port must be 1 to 65535, and not 0)");
        }

        if (url.Port is ManagedServicePort)
        {
            throw new LaunchException(bad + $" ({ManagedServicePort} is the machine's managed opencode service, never the v2 server, S1)");
        }

        if (url.UserInfo.Length > 0 || url.AbsolutePath is not "/" || url.Query.Length > 0 || url.Fragment.Length > 0)
        {
            throw new LaunchException(bad + " (no user, path, query or fragment)");
        }

        return url;
    }

    /// <summary>
    /// Whether <paramref name="text"/>, read as <c>scheme://[user@]host:port...</c>, names a port of digits only that is
    /// above 65535.
    /// </summary>
    private static bool PortAbove65535(string text)
    {
        int scheme = text.IndexOf("://", StringComparison.Ordinal);
        if (scheme < 0)
        {
            return false;
        }

        string rest = text[(scheme + 3)..];
        int end = rest.IndexOfAny(['/', '?', '#']);
        string authority = end < 0 ? rest : rest[..end];
        int colon = authority.LastIndexOf(':');
        if (colon < 0 || colon < authority.LastIndexOf(']'))
        {
            return false;
        }

        string port = authority[(colon + 1)..].TrimStart('0');
        return port.Length > 0 && port.All(c => char.IsAsciiDigit(c))
            && (port.Length > 5 || int.Parse(port, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture) > 65535);
    }

    private static bool ValidUnit(string unit)
    {
        return unit.Length is > 8 and <= 255 && unit.EndsWith(".service", StringComparison.Ordinal)
            && unit.All(c => c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '@' or '.' or '_' or '-');
    }
}
