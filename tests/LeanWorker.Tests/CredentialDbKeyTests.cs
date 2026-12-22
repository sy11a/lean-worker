using System.Globalization;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The third provider-key source: opencode2's credential database (<c>credential</c> table, the value a JSON
/// envelope <c>{"type":"api","key":"..."}</c>), resolved after the provider's keyEnv variable and opencode's legacy
/// auth.json. Every fixture is synthetic (keys created in-test, temp stores only); the pins cover disclosure (P1),
/// fail-closed absence and generic refusal (P2), the HasKey probe (P3), resolution order (P4), and the unchanged
/// transport through env only and an in-memory quota header (P5).
/// </summary>
[Collection("launcher-process-state")]
public sealed class CredentialDbKeyTests : IDisposable
{
    private const string KeyEnv = "LW_TEST_CREDDB_KEY";
    private const string CredentialSchema =
        "CREATE TABLE credential (integration_id TEXT NOT NULL, value TEXT NOT NULL, active INTEGER NOT NULL, time_updated INTEGER NOT NULL)";

    private readonly IsolatedHome _home = new();
    private readonly TempDirs _dirs = new();
    private readonly string _dbPath;

    public CredentialDbKeyTests()
    {
        _dbPath = Path.Combine(_dirs.Create("lw-cred-db"), "opencode.db");
        Environment.SetEnvironmentVariable(KeyEnv, value: null);
        Runtimes.DbPathOverride = null;
    }

    public void Dispose()
    {
        Runtimes.DbPathOverride = null;
        Environment.SetEnvironmentVariable(KeyEnv, value: null);
        _dirs.Dispose();
        _home.Dispose();
    }

    private static string SyntheticKey() => "sk-fixture-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant();

    private static string Envelope(string key) => new JsonObject { ["type"] = "api", ["key"] = key }.ToJsonString();

    private static Provider Provider(string name, string? keyEnv = null) =>
        new(name, keyEnv is null ? [] : new JsonObject { ["keyEnv"] = keyEnv });

    private static SqliteConnection Connect(string path, SqliteOpenMode mode)
    {
        SqliteConnectionStringBuilder builder = new() { DataSource = path, Mode = mode, Pooling = false };
        return new SqliteConnection(builder.ToString());
    }

    private static void CreateDb(string path, params (string Provider, string Value, int Active, long Updated)[] rows)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using SqliteConnection conn = Connect(path, SqliteOpenMode.ReadWriteCreate);
        conn.Open();
        using (SqliteCommand create = conn.CreateCommand())
        {
            create.CommandText = CredentialSchema;
            _ = create.ExecuteNonQuery();
        }

        foreach ((string provider, string value, int active, long updated) in rows)
        {
            using SqliteCommand insert = conn.CreateCommand();
            insert.CommandText =
                "INSERT INTO credential (integration_id, value, active, time_updated) VALUES (@p, @v, @a, @t)";
            _ = insert.Parameters.AddWithValue("@p", provider);
            _ = insert.Parameters.AddWithValue("@v", value);
            _ = insert.Parameters.AddWithValue("@a", active);
            _ = insert.Parameters.AddWithValue("@t", updated);
            _ = insert.ExecuteNonQuery();
        }
    }

    private static void CreateOtherTableDb(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using SqliteConnection conn = Connect(path, SqliteOpenMode.ReadWriteCreate);
        conn.Open();
        using SqliteCommand command = conn.CreateCommand();
        command.CommandText = "CREATE TABLE other (id INTEGER)";
        _ = command.ExecuteNonQuery();
    }

    private static void CreateDriftedCredentialDb(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using SqliteConnection conn = Connect(path, SqliteOpenMode.ReadWriteCreate);
        conn.Open();
        using SqliteCommand command = conn.CreateCommand();
        command.CommandText = "CREATE TABLE credential (integration_id TEXT, value TEXT)";
        _ = command.ExecuteNonQuery();
    }

    private void WriteAuth(string provider, string key)
    {
        string dir = Path.Combine(_home.Home, ".local", "share", "opencode");
        Directory.CreateDirectory(dir);
        JsonObject entries = new() { [provider] = new JsonObject { ["type"] = "api", ["key"] = key } };
        File.WriteAllText(Path.Combine(dir, "auth.json"), entries.ToJsonString());
    }

    private static LaunchException AssertRefusedGeneric(Provider p)
    {
        LaunchException ex = Assert.Throws<LaunchException>(() => Runtimes.ProviderKey(p));
        Assert.StartsWith($"no API key for provider '{p.Name}'", ex.Message, StringComparison.Ordinal);
        Assert.Contains(p.KeyEnv ?? "keyEnv", ex.Message, StringComparison.Ordinal);
        Assert.Contains("auth.json", ex.Message, StringComparison.Ordinal);
        Assert.Contains("opencode2", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("SELECT", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("time_updated", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("integration_id", ex.Message, StringComparison.OrdinalIgnoreCase);
        return ex;
    }

    private static void AssertDirectoryLeaksNothing(string dir, params string[] needles)
    {
        if (!Directory.Exists(dir))
        {
            return;
        }

        foreach (string file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
        {
            byte[] bytes = File.ReadAllBytes(file);
            foreach (string needle in needles)
            {
                byte[] bytesOfNeedle = Encoding.UTF8.GetBytes(needle);
                Assert.True(bytes.AsSpan().IndexOf(bytesOfNeedle) < 0, $"{Path.GetFileName(file)} contains key material");
            }
        }
    }

    private static void AssertDbSourceAbsent(Provider p)
    {
        Assert.Null(Runtimes.StoredDbKey(p));
        Assert.False(Runtimes.HasStoredDbKey(p));
        Assert.False(Runtimes.HasKey(p));
        _ = AssertRefusedGeneric(p);
    }

    private static string RepoRoot()
    {
        DirectoryInfo? d = new(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "skills", "lean-worker", "launcher", "prices.json")))
        {
            d = d.Parent;
        }

        return d?.FullName ?? throw new InvalidOperationException("no repository root above " + AppContext.BaseDirectory);
    }

    // ---- P4: resolution order ----

    [Fact]
    public void P4_resolution_order_is_env_then_auth_json_then_db()
    {
        string envKey = SyntheticKey();
        string authKey = SyntheticKey();
        string dbKey = SyntheticKey();
        Provider p = Provider("deepseek", KeyEnv);
        WriteAuth("deepseek", authKey);
        CreateDb(_dbPath, ("deepseek", Envelope(dbKey), 1, 10));
        Runtimes.DbPathOverride = _dbPath;

        Environment.SetEnvironmentVariable(KeyEnv, envKey);
        try
        {
            Assert.Equal(envKey, Runtimes.ProviderKey(p));
            Environment.SetEnvironmentVariable(KeyEnv, value: null);
            Assert.Equal(authKey, Runtimes.ProviderKey(p));
            WriteAuth("another-provider", authKey);
            Assert.Equal(dbKey, Runtimes.ProviderKey(p));
        }
        finally
        {
            Environment.SetEnvironmentVariable(KeyEnv, value: null);
        }
    }

    [Fact]
    public void P4_a_malformed_auth_json_is_absent_and_resolution_falls_through_to_the_db()
    {
        string dbKey = SyntheticKey();
        string authDir = Path.Combine(_home.Home, ".local", "share", "opencode");
        Directory.CreateDirectory(authDir);
        File.WriteAllText(Path.Combine(authDir, "auth.json"), "{not json");
        CreateDb(_dbPath, ("deepseek", Envelope(dbKey), 1, 10));
        Runtimes.DbPathOverride = _dbPath;
        Provider p = Provider("deepseek", KeyEnv);

        Assert.False(Runtimes.HasStoredKey(p));
        Assert.True(Runtimes.HasKey(p));
        Assert.Equal(dbKey, Runtimes.ProviderKey(p));
    }

    [Fact]
    [UnsupportedOSPlatform("windows")]
    public void P4_an_unreadable_auth_json_is_absent_and_resolution_falls_through_to_the_db()
    {
        Assert.SkipWhen(Environment.IsPrivilegedProcess, "running as root: chmod 000 does not stop a privileged process from reading");
        string dbKey = SyntheticKey();
        string authDir = Path.Combine(_home.Home, ".local", "share", "opencode");
        Directory.CreateDirectory(authDir);
        string auth = Path.Combine(authDir, "auth.json");
        File.WriteAllText(auth, new JsonObject { ["deepseek"] = new JsonObject { ["type"] = "api", ["key"] = SyntheticKey() } }.ToJsonString());
        File.SetUnixFileMode(auth, UnixFileMode.None);
        try
        {
            CreateDb(_dbPath, ("deepseek", Envelope(dbKey), 1, 10));
            Runtimes.DbPathOverride = _dbPath;
            Provider p = Provider("deepseek", KeyEnv);

            Assert.False(Runtimes.HasStoredKey(p));
            Assert.True(Runtimes.HasKey(p));
            Assert.Equal(dbKey, Runtimes.ProviderKey(p));
        }
        finally
        {
            File.SetUnixFileMode(auth, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    [Fact]
    public void P4_an_explicit_opencode2_home_in_runtime_json_locates_the_db()
    {
        string sentinel = SyntheticKey();
        string v2Home = _dirs.Create("lw-cred-v2home");
        string db = Path.Combine(v2Home, ".local", "share", "opencode", "opencode.db");
        CreateDb(db, ("deepseek", Envelope(sentinel), 1, 10));
        JsonObject doc = new()
        {
            ["schema"] = 1,
            ["opencode2"] = new JsonObject
            {
                ["url"] = "http://127.0.0.1:4296",
                ["home"] = v2Home,
                ["passwordFile"] = Path.Combine(_home.Config, "server.password"),
            },
        };
        File.WriteAllText(Path.Combine(_home.Config, RuntimeConfig.FileName), doc.ToJsonString());
        Provider p = Provider("deepseek", KeyEnv);

        Assert.Equal(sentinel, Runtimes.ProviderKey(p));
        Assert.True(Runtimes.HasStoredDbKey(p));
        Assert.True(Runtimes.HasKey(p));
    }

    // ---- P2: fail-closed and generic refusal ----

    [Fact]
    public void P2_a_missing_db_file_is_absent()
    {
        Assert.False(File.Exists(_dbPath));
        Runtimes.DbPathOverride = _dbPath;

        AssertDbSourceAbsent(Provider("deepseek", KeyEnv));
    }

    [Fact]
    public void P2_a_db_without_the_credential_table_is_absent()
    {
        CreateOtherTableDb(_dbPath);
        Runtimes.DbPathOverride = _dbPath;

        AssertDbSourceAbsent(Provider("deepseek", KeyEnv));
    }

    [Fact]
    public void P2_a_drifted_credential_schema_is_absent()
    {
        CreateDriftedCredentialDb(_dbPath);
        Runtimes.DbPathOverride = _dbPath;

        AssertDbSourceAbsent(Provider("deepseek", KeyEnv));
    }

    [Fact]
    public void P2_a_file_that_is_not_a_sqlite_db_is_absent()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_dbPath)!);
        File.WriteAllText(_dbPath, "not a sqlite database");
        Runtimes.DbPathOverride = _dbPath;

        AssertDbSourceAbsent(Provider("deepseek", KeyEnv));
    }

    [Fact]
    public async Task P2_a_locked_db_is_absent_within_the_short_timeout_and_refuses_genericallyAsync()
    {
        string sentinel = SyntheticKey();
        CreateDb(_dbPath, ("deepseek", Envelope(sentinel), 1, 10));
        Runtimes.DbPathOverride = _dbPath;
        Provider p = Provider("deepseek", KeyEnv);

        CancellationToken cancel = TestContext.Current.CancellationToken;
        await using SqliteConnection locker = Connect(_dbPath, SqliteOpenMode.ReadWrite);
        await locker.OpenAsync(cancel);
        await using (SqliteCommand begin = locker.CreateCommand())
        {
            begin.CommandText = "BEGIN EXCLUSIVE";
            _ = await begin.ExecuteNonQueryAsync(cancel);
        }

        try
        {
            Task<LaunchException> probe = Task.Run(() => AssertRefusedGeneric(p), TestContext.Current.CancellationToken);
            LaunchException ex;
            try
            {
                ex = await probe.WaitAsync(TimeSpan.FromSeconds(15), TimeProvider.System, cancel);
            }
            catch (TimeoutException)
            {
                Assert.Fail("the locked DB read did not fail closed within 15 s");
                return;
            }

            Assert.DoesNotContain(sentinel, ex.Message, StringComparison.Ordinal);
        }
        finally
        {
            await using SqliteCommand rollback = locker.CreateCommand();
            rollback.CommandText = "ROLLBACK";
            _ = await rollback.ExecuteNonQueryAsync(cancel);
        }
    }

    [Fact]
    public void P2_empty_malformed_and_raw_db_values_fail_closed_without_echoing_them()
    {
        string truncated = SyntheticKey();
        string raw = SyntheticKey();
        string quoted = SyntheticKey();
        string array = SyntheticKey();
        string[] payloads =
        [
            string.Empty,
            " \t ",
            "{\"type\":\"api\",\"key\":\"" + truncated,
            raw,
            "\"" + quoted + "\"",
            "{\"type\":\"api\"}",
            "{\"type\":\"api\",\"key\":\"\"}",
            "{\"type\":\"api\",\"key\":\"   \"}",
            "{\"type\":\"api\",\"key\":123}",
            "{\"type\":\"api\",\"key\":null}",
            "[{\"key\":\"" + array + "\"}]",
            "null",
        ];
        (string Provider, string Value, int Active, long Updated)[] rows =
            [.. payloads.Select((value, i) => (string.Create(CultureInfo.InvariantCulture, $"bad{i}"), value, 1, 10L))];
        CreateDb(_dbPath, rows);
        Runtimes.DbPathOverride = _dbPath;

        for (int i = 0; i < payloads.Length; i++)
        {
            Provider p = Provider(string.Create(CultureInfo.InvariantCulture, $"bad{i}"), KeyEnv);
            Assert.Null(Runtimes.StoredDbKey(p));
            Assert.False(Runtimes.HasStoredDbKey(p));
            Assert.False(Runtimes.HasKey(p));
            LaunchException ex = AssertRefusedGeneric(p);
            Assert.DoesNotContain(truncated, ex.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(raw, ex.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(quoted, ex.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(array, ex.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void P2_runtime_json_without_an_explicit_opencode2_home_leaves_the_db_source_absent()
    {
        string sentinel = SyntheticKey();
        string defaultDb = Path.Combine(_home.Home, ".local", "share", "lean-worker", "opencode2", ".local", "share", "opencode", "opencode.db");
        CreateDb(defaultDb, ("deepseek", Envelope(sentinel), 1, 10));
        Provider p = Provider("deepseek", KeyEnv);
        string runtimeFile = Path.Combine(_home.Config, RuntimeConfig.FileName);

        // No runtime.json at all.
        AssertDbSourceAbsent(p);

        // schema only: no opencode2 block.
        File.WriteAllText(runtimeFile, "{\"schema\":1}");
        AssertDbSourceAbsent(p);

        // opencode2 block without home: the default v2 home is not used for the credential DB.
        File.WriteAllText(
            runtimeFile,
            "{\"schema\":1,\"opencode2\":{\"url\":\"http://127.0.0.1:4296\",\"passwordFile\":\"" +
            Path.Combine(_home.Config, "server.password") + "\"}}");
        AssertDbSourceAbsent(p);

        // Malformed runtime.json: absent, never a crash.
        File.WriteAllText(runtimeFile, "{not json");
        AssertDbSourceAbsent(p);
    }

    // ---- P6: read-only connection and the envelope type law ----

    [Fact]
    public void P6_the_db_connection_is_read_only_and_the_fixture_file_is_not_modified()
    {
        string sentinel = SyntheticKey();
        CreateDb(_dbPath, ("deepseek", Envelope(sentinel), 1, 10));
        Runtimes.DbPathOverride = _dbPath;
        Provider p = Provider("deepseek", KeyEnv);

        SqliteConnectionStringBuilder parsed = new(Runtimes.DbConnectionString(_dbPath));
        Assert.Equal(SqliteOpenMode.ReadOnly, parsed.Mode);
        Assert.Equal(_dbPath, parsed.DataSource);
        Assert.Equal(3, parsed.DefaultTimeout);

        byte[] before = SHA256.HashData(File.ReadAllBytes(_dbPath));
        DateTime beforeWrite = File.GetLastWriteTimeUtc(_dbPath);
        Assert.Equal(sentinel, Runtimes.ProviderKey(p));
        Assert.Equal(before, SHA256.HashData(File.ReadAllBytes(_dbPath)));
        Assert.Equal(beforeWrite, File.GetLastWriteTimeUtc(_dbPath));
        string[] files = [.. Directory.GetFiles(Path.GetDirectoryName(_dbPath)!).Select(f => Path.GetFileName(f)!)];
        Assert.Equal(["opencode.db"], files);
    }

    [Fact]
    public void P6_only_the_api_envelope_type_yields_a_key()
    {
        string apiKey = SyntheticKey();
        string oauthKey = SyntheticKey();
        string untypedKey = SyntheticKey();
        string upperKey = SyntheticKey();
        CreateDb(
            _dbPath,
            ("api-provider", Envelope(apiKey), 1, 10),
            ("oauth-provider", "{\"type\":\"oauth\",\"key\":\"" + oauthKey + "\"}", 1, 10),
            ("untyped-provider", "{\"key\":\"" + untypedKey + "\"}", 1, 10),
            ("upper-provider", "{\"type\":\"API\",\"key\":\"" + upperKey + "\"}", 1, 10));
        Runtimes.DbPathOverride = _dbPath;

        Provider api = Provider("api-provider", KeyEnv);
        Assert.True(Runtimes.HasKey(api));
        Assert.Equal(apiKey, Runtimes.ProviderKey(api));

        foreach (string name in (string[])["oauth-provider", "untyped-provider", "upper-provider"])
        {
            Provider p = Provider(name, KeyEnv);
            Assert.Null(Runtimes.StoredDbKey(p));
            Assert.False(Runtimes.HasKey(p));
            LaunchException ex = AssertRefusedGeneric(p);
            Assert.DoesNotContain(oauthKey, ex.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(untypedKey, ex.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(upperKey, ex.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void P2_a_missing_native_sqlite_library_is_absent_in_the_catch()
    {
        string runtimes = File.ReadAllText(Path.Combine(RepoRoot(), "skills", "lean-worker", "launcher", "Runtimes.cs"));
        int start = runtimes.IndexOf("public static string? StoredDbKey(Provider p)", StringComparison.Ordinal);
        int end = runtimes.IndexOf("internal static string DbConnectionString", start, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start, "StoredDbKey not found in Runtimes.cs");
        string body = runtimes[start..end];
        Assert.Contains("TypeInitializationException", body, StringComparison.Ordinal);
        Assert.Contains("DllNotFoundException", body, StringComparison.Ordinal);
    }

    // ---- P1: disclosure ----

    [Fact]
    public async Task P1_the_db_key_reaches_only_the_child_env_and_leaks_nowhere_elseAsync()
    {
        string sentinel = SyntheticKey();
        string authSentinel = SyntheticKey();
        LaunchCapture run = await RunClaudeWithDbKeyAsync(sentinel, authSentinel);

        Assert.Equal(0, run.Code);
        Assert.Equal("mmx", Json.Str(RunAsyncGolden.Summary(run.RunDir), "provider"));
        Assert.Equal(sentinel, await File.ReadAllTextAsync(run.EnvCapture, Encoding.UTF8, TestContext.Current.CancellationToken));

        string argv = await File.ReadAllTextAsync(run.ArgvCapture, Encoding.UTF8, TestContext.Current.CancellationToken);
        Assert.DoesNotContain(sentinel, argv, StringComparison.Ordinal);
        Assert.DoesNotContain(authSentinel, argv, StringComparison.Ordinal);
        Assert.DoesNotContain(sentinel, run.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain(authSentinel, run.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain(sentinel, run.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain(authSentinel, run.Stderr, StringComparison.Ordinal);
        AssertDirectoryLeaksNothing(run.RunDir, sentinel, authSentinel);
        AssertDirectoryLeaksNothing(run.Root, sentinel, authSentinel);
        AssertDirectoryLeaksNothing(run.StateDir, sentinel, authSentinel);

        LaunchException refused = AssertRefusedGeneric(Provider("not-registered", KeyEnv));
        Assert.DoesNotContain(sentinel, refused.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(authSentinel, refused.Message, StringComparison.Ordinal);
    }

    // ---- P3: the HasKey probe ----

    [Fact]
    public void P3_has_key_probes_the_db_without_exposing_the_value()
    {
        string sentinel = SyntheticKey();
        CreateDb(_dbPath, ("deepseek", Envelope(sentinel), 1, 10));
        Runtimes.DbPathOverride = _dbPath;
        Provider p = Provider("deepseek", KeyEnv);

        using StringWriter outWriter = new();
        using StringWriter errWriter = new();
        TextWriter oldOut = Console.Out;
        TextWriter oldErr = Console.Error;
        bool has;
        Console.SetOut(outWriter);
        Console.SetError(errWriter);
        try
        {
            has = Runtimes.HasKey(p);
        }
        finally
        {
            Console.SetOut(oldOut);
            Console.SetError(oldErr);
        }

        Assert.True(has);
        Assert.True(Runtimes.HasStoredDbKey(p));
        Assert.DoesNotContain(sentinel, outWriter.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(sentinel, errWriter.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void P3_the_latest_active_row_wins_and_an_inactive_row_is_not_a_key()
    {
        string older = SyntheticKey();
        string newer = SyntheticKey();
        string inactive = SyntheticKey();
        CreateDb(
            _dbPath,
            ("deepseek", Envelope(older), 1, 10),
            ("deepseek", Envelope(newer), 1, 20),
            ("deepseek", Envelope(inactive), 0, 30),
            ("minimax", Envelope(inactive), 0, 40));
        Runtimes.DbPathOverride = _dbPath;
        Provider deepseek = Provider("deepseek", KeyEnv);

        Assert.True(Runtimes.HasKey(deepseek));
        Assert.Equal(newer, Runtimes.ProviderKey(deepseek));
        AssertDbSourceAbsent(Provider("minimax", KeyEnv));
    }

    // ---- P5: transport unchanged ----

    [Fact]
    public async Task P5_the_db_key_reaches_the_claude_runtime_through_env_not_argvAsync()
    {
        string sentinel = SyntheticKey();
        LaunchCapture run = await RunClaudeWithDbKeyAsync(sentinel, SyntheticKey());

        Assert.Equal(0, run.Code);
        Assert.Equal(sentinel, await File.ReadAllTextAsync(run.EnvCapture, Encoding.UTF8, TestContext.Current.CancellationToken));
        string argv = await File.ReadAllTextAsync(run.ArgvCapture, Encoding.UTF8, TestContext.Current.CancellationToken);
        Assert.True(argv.Trim().Length > 0, "the stub saw no argv");
        Assert.DoesNotContain(sentinel, argv, StringComparison.Ordinal);
    }

    [Fact]
    public async Task P5_the_quota_authorization_header_stays_in_memoryAsync()
    {
        string sentinel = SyntheticKey();
        CreateDb(_dbPath, ("mmx", Envelope(sentinel), 1, 10));
        Runtimes.DbPathOverride = _dbPath;
        await using QuotaServer server = new(QuotaServer.Minimax(80));
        Provider p = new("mmx", new JsonObject
        {
            ["quota"] = new JsonObject { ["adapter"] = "minimax", ["url"] = server.Url },
        });

        await using StringWriter outWriter = new();
        await using StringWriter errWriter = new();
        TextWriter oldOut = Console.Out;
        TextWriter oldErr = Console.Error;
        QuotaReading reading;
        Console.SetOut(outWriter);
        Console.SetError(errWriter);
        try
        {
            reading = Quota.Read(p);
        }
        finally
        {
            Console.SetOut(oldOut);
            Console.SetError(oldErr);
        }

        string? header = Assert.Single(server.Authorizations);
        Assert.Equal($"Bearer {sentinel}", header);
        Assert.DoesNotContain(sentinel, reading.ToJson().ToJsonString(), StringComparison.Ordinal);
        Assert.DoesNotContain(sentinel, outWriter.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(sentinel, errWriter.ToString(), StringComparison.Ordinal);
        AssertDirectoryLeaksNothing(_home.Root, sentinel);
    }

    // ---- full launches ----

    private sealed record LaunchCapture(
        int Code, string Stdout, string Stderr, string RunDir, string Root, string StateDir, string EnvCapture, string ArgvCapture);

    /// <summary>
    /// A full in-process launch with the claude stub on a non-Anthropic provider (mmx/m1, claude runtime): the fixture
    /// DB holds <paramref name="dbSentinel"/> for mmx and the fixture auth.json holds <paramref name="authSentinel"/>
    /// for another provider, so the DB source is the one that resolves. The stub records its ANTHROPIC_AUTH_TOKEN and
    /// its argv (outside the run dir); stdout and stderr are captured.
    /// </summary>
    private async Task<LaunchCapture> RunClaudeWithDbKeyAsync(string dbSentinel, string authSentinel)
    {
        WriteAuth("another-provider", authSentinel);
        CreateDb(_dbPath, ("mmx", Envelope(dbSentinel), 1, 10));
        Runtimes.DbPathOverride = _dbPath;

        string root = _dirs.NewRoot();
        string xdg = _dirs.Create("lw-cred-xdg");
        _ = Directory.CreateDirectory(Path.Combine(xdg, "lean-worker"));
        await File.WriteAllTextAsync(Path.Combine(xdg, "lean-worker", "prices.json"), """
            {"rates":{"USD":1},
             "providers":{"mmx":{"billing":"metered","anthropicBaseUrl":"http://127.0.0.1:1"}},
             "models":{"mmx/m1":{"input":1,"output":1}}}
            """, TestContext.Current.CancellationToken);
        string cache = _dirs.Create("lw-cred-cache");
        string state = _dirs.Create("lw-cred-state");
        string capture = _dirs.Create("lw-cred-capture");
        string envFile = Path.Combine(capture, "token.txt");
        string argvFile = Path.Combine(capture, "argv.txt");
        string script =
            "printf '%s' \"$ANTHROPIC_AUTH_TOKEN\" > '" + envFile + "'\n"
            + ": > '" + argvFile + "'\n"
            + "for a in \"$@\"; do printf '%s\\n' \"$a\" >> '" + argvFile + "'; done\n"
            + RunAsyncGolden.SuccessStream;

        await using StringWriter errWriter = new();
        TextWriter oldErr = Console.Error;
        int code;
        string stdout;
        Console.SetError(errWriter);
        try
        {
            (code, stdout) = await RunAsyncGolden.RunAsync(root, script, o =>
            {
                o.Model = "mmx/m1";
                o.Mode = "auto";
            }, stateDir: state, environment: [("XDG_CONFIG_HOME", xdg), ("XDG_CACHE_HOME", cache), (KeyEnv, null)]);
        }
        finally
        {
            Console.SetError(oldErr);
        }

        string runDir = stdout.Split('\n')
            .FirstOrDefault(line => line.StartsWith("run:", StringComparison.Ordinal)) is { } runLine
            ? runLine.Split("run:", 2)[1].Trim()
            : string.Empty;
        return new LaunchCapture(code, stdout, errWriter.ToString(), runDir, root, state, envFile, argvFile);
    }
}
