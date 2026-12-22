// Runtimes: how a worker is started and how its output stream is read. Claude Code (`claude -p`) and
// opencode (`opencode run`) are supported; both stream JSON lines the launcher meters live.

using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace LeanWorker;

internal static class Runtimes
{
    /// <summary>
    /// Resolves the named runtime ("claude" or "opencode").
    /// </summary>
    public static IRuntime Get(string name)
    {
        return name switch
        {
            "claude" => new ClaudeRuntime(),
            "opencode" => new OpencodeRuntime(),
            _ => throw new LaunchException($"invalid runtime '{name}' (claude | opencode)"),
        };
    }

    /// <summary>
    /// The command that runs this launcher's `hook` subcommand, for the worker's pre-tool hook.
    /// </summary>
    public static string HookCommand(string runDir)
    {
        string self = Environment.ProcessPath ?? throw new LaunchException("cannot locate the launcher executable");
        string dll = Path.Combine(AppContext.BaseDirectory, "LeanWorker.dll");
        string exe = Path.GetFileNameWithoutExtension(self).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
            ? $"{Q(self)} {Q(dll)}"
            : Q(self);
        return $"{exe} hook --run-dir {Q(Path.GetFullPath(runDir))}";
    }

    /// <summary>
    /// The run id the worker's environment carries as LEAN_WORKER_RUN_ID: the run dir's name.
    /// </summary>
    public static string RunId(string runDir) => Path.GetFileName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(runDir)));

    private static string Q(string s) => "\"" + s.Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";

    /// <summary>
    /// Test seam (the injectable-path precedent): a fixture credential DB path overriding the one derived from
    /// runtime.json. Null derives the path from <c>opencode2.home</c>; the tests live in the serialized
    /// launcher-process-state collection and restore it.
    /// </summary>
    internal static string? DbPathOverride { get; set; }

    private const int DbTimeoutSeconds = 3;

    private const string CredentialQuery =
        "SELECT value FROM credential WHERE integration_id = @p AND active = 1 ORDER BY time_updated DESC LIMIT 1";

    /// <summary>
    /// The API key for a non-Anthropic provider, from the three sources in order: its keyEnv variable, then
    /// opencode's legacy stored logins (auth.json), then opencode2's credential database.
    /// </summary>
    public static string ProviderKey(Provider p)
    {
        if (p.KeyEnv is { } env && Environment.GetEnvironmentVariable(env) is { Length: > 0 } fromEnv)
        {
            return fromEnv;
        }

        if (StoredKey(p) is { } key)
        {
            return key;
        }

        if (StoredDbKey(p) is { } fromDb)
        {
            return fromDb;
        }

        throw new LaunchException($"no API key for provider '{p.Name}': set {p.KeyEnv ?? "its keyEnv variable"}, log in with `opencode auth login` (auth.json), or register it with opencode2 so its credential DB holds it");
    }

    /// <summary>
    /// Z52: whether the machine holds a key the entry's runtime would use, probed without reading it
    /// (<see cref="ProviderKey"/>'s sources): the provider's keyEnv variable, else opencode's stored login, else
    /// opencode2's credential database. A provider that names no keyEnv (anthropic) rides the launch's own key check
    /// or the operator's login — a login cannot be probed, so such an entry is never called unavailable for its key.
    /// </summary>
    public static bool HasKey(Provider p)
    {
        return p.KeyEnv is null
            || Environment.GetEnvironmentVariable(p.KeyEnv) is { Length: > 0 }
            || HasStoredKey(p)
            || HasStoredDbKey(p);
    }

    /// <summary>
    /// The key <see cref="ProviderKey"/> finds in opencode's stored logins (auth.json); a missing, malformed or
    /// unreadable auth.json is absent (null), never an exception, so resolution falls through to the next source.
    /// </summary>
    private static string? StoredKey(Provider p)
    {
        try
        {
            string auth = Path.Combine(DataHome(), "opencode", "auth.json");
            return File.Exists(auth) && Json.ParseLenient(File.ReadAllText(auth))[p.Name] is JsonObject entry
                && Json.Str(entry, "key") is { Length: > 0 } key
                ? key
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>
    /// Whether <see cref="ProviderKey"/> finds a key in opencode's stored logins (auth.json), without exposing it.
    /// </summary>
    public static bool HasStoredKey(Provider p) => StoredKey(p) is not null;

    /// <summary>
    /// The third source's probe: whether opencode2's credential database holds a usable key for <paramref name="p"/>,
    /// through the same read and envelope parse as <see cref="StoredDbKey"/>, so a key is never observable here.
    /// </summary>
    public static bool HasStoredDbKey(Provider p) => StoredDbKey(p) is not null;

    /// <summary>
    /// The key opencode2's credential database holds for <paramref name="p"/>: the row in the <c>credential</c>
    /// table for the provider (latest active one) carries a JSON envelope <c>{"type":"api","key":"..."}</c>; the
    /// inner key is returned. Every absence or failure (no config home, missing file, missing table, drifted schema,
    /// lock timeout, malformed envelope, a type other than <c>api</c>, empty key) is null — fail-closed, and
    /// a missing native SQLite library is absent too, never echoing the value or raw SQL.
    /// </summary>
    public static string? StoredDbKey(Provider p)
    {
        string? db = DbPathOverride ?? ConfigDbPath();
        if (db is null || !File.Exists(db))
        {
            return null;
        }

        try
        {
            using SqliteConnection sqlite = new(DbConnectionString(db));
            sqlite.Open();
            using SqliteCommand command = sqlite.CreateCommand();
            command.CommandText = CredentialQuery;
            command.CommandTimeout = DbTimeoutSeconds;
            _ = command.Parameters.AddWithValue("@p", p.Name);
            object? scalar = command.ExecuteScalar();
            return scalar is string value ? EnvelopeKey(value) : null;
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException or FormatException or TypeInitializationException or DllNotFoundException)
        {
            return null;
        }
    }

    /// <summary>
    /// The opencode2 credential DB connection string: read-only, short timeout. The read-only mode is part of the
    /// key source's contract (the launcher never writes the credential store).
    /// </summary>
    internal static string DbConnectionString(string db)
    {
        SqliteConnectionStringBuilder connection = new()
        {
            DataSource = db,
            Mode = SqliteOpenMode.ReadOnly,
            DefaultTimeout = DbTimeoutSeconds,
        };
        return connection.ToString();
    }

    private static string? EnvelopeKey(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        try
        {
            return JsonNode.Parse(value) is JsonObject entry
                && Json.Str(entry, "type") is "api"
                && Json.Str(entry, "key") is { Length: > 0 } key
                && !string.IsNullOrWhiteSpace(key)
                ? key
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// The opencode2 credential DB path from the machine's runtime.json; null when there is no readable config or
    /// no explicit <c>opencode2.home</c> (the source is then absent — no error, no message).
    /// </summary>
    private static string? ConfigDbPath()
    {
        try
        {
            return DbPathFor(RuntimeConfig.FromEnvironment());
        }
        catch (Exception ex) when (ex is LaunchException or IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// The credential DB path for <paramref name="config"/>: <c>&lt;opencode2.home&gt;/.local/share/opencode/opencode.db</c>
    /// when runtime.json names <c>opencode2.home</c>, else null.
    /// </summary>
    internal static string? DbPathFor(RuntimeConfig? config)
    {
        return config?.Opencode2 is { HomeConfigured: true, Home: var home }
            ? Path.Combine(home, ".local", "share", "opencode", "opencode.db")
            : null;
    }

    public static string DataHome()
    {
        return Environment.GetEnvironmentVariable("XDG_DATA_HOME") is { Length: > 0 } x ? x
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share");
    }

    public static string Quote(string s)
    {
        if (s.Length is 0)
        {
            return "\"\"";
        }

        if (s.Contains(' ', StringComparison.Ordinal) || s.Contains('(', StringComparison.Ordinal) || s.Contains('"', StringComparison.Ordinal))
        {
            return $"\"{s}\"";
        }

        return s;
    }
}