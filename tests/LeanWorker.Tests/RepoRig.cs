using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The scene of the per-repository configuration tests (epic #326, slice 2): a temp git repository (one commit), a temp
/// operator home whose lean-worker config directory the launcher reads (<see cref="IsolatedHome"/>), the shipped role and
/// preset tables, and the registry of the operator. Process-global (the environment): use only in the
/// "launcher-process-state" collection.
/// </summary>
[UnsupportedOSPlatform("windows")]
internal sealed class RepoRig : IDisposable
{
    /// <summary>
    /// A model the machine knows with a limit (shipped context-line.json) and a price.
    /// </summary>
    internal const string Haiku = "anthropic/claude-haiku-4-5";

    /// <summary>
    /// A fictional model the test windows (<see cref="RunAsyncGolden.TestWindows"/>) know.
    /// </summary>
    internal const string Sonnet99 = "anthropic/claude-sonnet-9-9";

    private readonly IsolatedHome _home = new();

    private RepoRig()
    {
        File.WriteAllText(Path.Combine(Config, ContextLine.FileName), RunAsyncGolden.TestWindows);
        Roles = RoleTable.Load(Shipped("roles.json"), Path.Combine(Config, "roles.json"));
        Presets = VerifyPresets.Load(Shipped("verify-presets.json"), Path.Combine(Config, "verify-presets.json"));
    }

    /// <summary>
    /// The repository's real path (the workspace root).
    /// </summary>
    public string Repo { get; private set; } = string.Empty;

    /// <summary>
    /// The operator's lean-worker config directory (the variable the launcher reads points here).
    /// </summary>
    public string Config => _home.Config;

    public string Home => _home.Home;

    public RoleTable Roles { get; }

    public VerifyPresets Presets { get; }

    public string Folder => Path.Combine(Repo, ".lean-worker");

    public string ConfigFile => Path.Combine(Folder, RepoConfig.FileName);

    public string RegistryFile => Path.Combine(Config, RepoRegistry.FileName);

    public TempDirs Dirs { get; } = new();

    public static async Task<RepoRig> CreateAsync()
    {
        RepoRig rig = new();
        try
        {
            rig.Repo = await ContinueFromTrustTests.NewRepoAsync(rig.Dirs.Create("lw-rig"));
            return rig;
        }
        catch
        {
            rig.Dispose();
            throw;
        }
    }

    /// <summary>
    /// The shipped data file of that name (copied next to the launcher, or its source).
    /// </summary>
    public static string Shipped(string name)
    {
        string next = Path.Combine(AppContext.BaseDirectory, name);
        if (File.Exists(next))
        {
            return next;
        }

        for (DirectoryInfo? d = new(AppContext.BaseDirectory); d is not null; d = d.Parent)
        {
            string source = Path.Combine(d.FullName, "skills", "lean-worker", "launcher", name);
            if (File.Exists(source))
            {
                return source;
            }
        }

        throw new FileNotFoundException(name);
    }

    public static string Doc(string body = "") => body.Length is 0 ? """{"schema": 1}""" : "{\"schema\": 1, " + body + "}";

    /// <summary>
    /// Writes the repository's file (its folder first) with this exact text.
    /// </summary>
    public void Write(string json)
    {
        _ = Directory.CreateDirectory(Folder);
        File.WriteAllText(ConfigFile, json);
    }

    /// <summary>
    /// Writes <c>{"schema": 1, <paramref name="body"/>}</c>.
    /// </summary>
    public void WriteDoc(string body = "") => Write(Doc(body));

    public RepoRegistry Registry() => RepoRegistry.Load(RegistryFile, Roles, Presets);

    /// <summary>
    /// The repository's identity as git answers it.
    /// </summary>
    public async Task<string> IdentityAsync(string? root = null) => await RepoRegistry.IdentityAsync(root ?? Repo) ?? throw new InvalidOperationException("no identity");

    /// <summary>
    /// Writes repositories.json with this repository registered (optionally with its write target, its pin, its override
    /// and the machine-wide defaults).
    /// </summary>
    public async Task RegisterAsync(string? backlog = null, string? digest = null, string? overrideJson = null, string? defaultsJson = null, string name = "repo")
    {
        JsonObject entry = new() { ["gitCommonDir"] = await IdentityAsync() };
        if (backlog is not null)
        {
            entry["backlog"] = backlog;
        }

        if (digest is not null)
        {
            entry["codeDigest"] = digest;
        }

        if (overrideJson is not null)
        {
            entry["override"] = JsonNode.Parse(overrideJson);
        }

        JsonObject doc = new() { ["schema"] = 1 };
        if (defaultsJson is not null)
        {
            doc["defaults"] = JsonNode.Parse(defaultsJson);
        }

        doc["repositories"] = new JsonObject { [name] = entry };
        await File.WriteAllTextAsync(RegistryFile, doc.ToJsonString(), TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// Reads the repository's file the way a launch does, against this rig's registry.
    /// </summary>
    public async Task<RepoConfig?> ReadAsync(string? root = null)
    {
        RepoConfig? read = await RepoConfig.ReadAsync(root ?? Repo, Roles, Presets, Registry());
        return read;
    }

    /// <summary>
    /// Reads the repository's file without the trust classes checked (what <c>repo trust</c> and <c>config check</c> do).
    /// </summary>
    public async Task<RepoConfig> ReadUncheckedAsync() =>
        await RepoConfig.ReadAsync(Repo, Roles, Presets, Registry(), checkClasses: false) ?? throw new InvalidOperationException("no config read");

    /// <summary>
    /// Writes the document and reads it; the read must refuse (exit 2), and the refusal is returned.
    /// </summary>
    public async Task<LaunchException> RefusedAsync(string json)
    {
        Write(json);
        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await ReadAsync());
        Assert.True(Program.IsLaunchFailure(ex));
        return ex;
    }

    /// <summary>
    /// Writes <c>{"schema": 1, <paramref name="body"/>}</c> and reads it; it must be honoured.
    /// </summary>
    public async Task<RepoConfig> HonouredAsync(string body)
    {
        WriteDoc(body);
        return await ReadAsync() ?? throw new InvalidOperationException("no config read");
    }

    /// <summary>
    /// The options of a command line (the fields the Z12 refusals look at).
    /// </summary>
    public static Options Cli(decimal? budget = null, string[]? allow = null, string[]? tools = null, string? mode = null, bool noGate = false)
    {
        Options o = new() { MaxBudgetUsd = budget, PermissionMode = mode, NoGate = noGate };
        o.AllowedTools.AddRange(allow ?? []);
        o.Tools = tools?.ToList();
        return o;
    }

    /// <summary>
    /// The launch of this repository: its runs root is <c>.lean-worker</c> (the placed root's own), the worker is the stub.
    /// </summary>
    public async Task<(int Code, string Stdout)> LaunchAsync(string worker = "true", Action<Options>? configure = null, string? runsFolder = null, string? cwd = null)
    {
        string runs = Path.Combine(Repo, runsFolder ?? ".lean-worker");
        _ = Directory.CreateDirectory(runs);
        await File.WriteAllTextAsync(Path.Combine(runs, "task.md"), "do nothing", TestContext.Current.CancellationToken);
        string where = cwd ?? Repo;
        // MASKING, deliberate (s3fr3 rec. 2): RunAsyncGolden's default Model (--model anthropic/claude-haiku-4-5) is NOT cleared
        // here, so these rows (Z50/Z55/Z56) run a one-entry --model chain, not a role's chain. Z56's family and cross-family
        // rows act on that --model pick, and the success rows need a keyed first entry; clearing was not attempted.
        // The role's chain is exercised by RoleRowsZ54Tests (cleared) and the RoleRowsChainCarryTests seams.
        return await RunAsyncGolden.RunAsync(runs, RunAsyncGolden.Worker(worker), o =>
        {
            Directory.SetCurrentDirectory(where);
            configure?.Invoke(o);
        }, environment: [(ConfigDir.OverrideVariable, Config)]);
    }

    /// <summary>
    /// The SHA-256 of the file's bytes, lower-case hex (an independent computation).
    /// </summary>
    public static string Sha(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    public void Dispose()
    {
        _home.Dispose();
        Dirs.Dispose();
    }
}
