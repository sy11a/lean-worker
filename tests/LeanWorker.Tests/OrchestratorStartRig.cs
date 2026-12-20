using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// One <c>LeanWorker opencode2 orchestrator</c> start in-process (the setup of <see cref="OrchestratorCommandTests"/>): a
/// temp git repository <see cref="RepoName"/>, a v2 home pinning both plugins, a password file and runtime.json against
/// <see cref="FakeV2Server"/>, a temp state directory for the Claude records and the track's lock (#273), a fake /proc and
/// a fixed clock. Every run must never print the password.
/// </summary>
[UnsupportedOSPlatform("windows")]
internal sealed class OrchestratorStartRig : IDisposable
{
    public const string RepoName = "main-repo";
    public const string ListTrack = "GET /api/session?parentID=null&archived=false&limit=50";
    public const int ClaudePid = 4242;
    public const long ClaudeTicks = 5_000;

    /// <summary>
    /// The creation time (ms) <see cref="FakeV2Server"/> gives every session, the start's own among them.
    /// </summary>
    public const long CreatedAt = 1_700_000_000_000;

    private const string PasswordText = "pw-orchestrator-lock-secret-3e7";

    private static readonly DateTimeOffset _now = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);

    private readonly TempDirs _dirs = new();
    private readonly string _base;
    private readonly string _realHome;
    private readonly string _home;
    private readonly string _passwordFile;
    private readonly string _state;
    private readonly OpencodeVersions _versions;

    public OrchestratorStartRig()
    {
        _base = ResolvedPath.Of(_dirs.Create("lw-orch-lock"));
        _state = Path.Combine(_base, "lw-state");
        _realHome = Directory.CreateDirectory(Path.Combine(_base, "realhome")).FullName;
        _home = Path.Combine(_base, "v2");
        _versions = V2Fixture.PinnedHome(_home, [V2WorkerChecks.GuardName, V2WorkerChecks.ReloadName]);
        Server.Plugins = _ => V2Fixture.Listed(_home, (V2WorkerChecks.GuardName, "active"), (V2WorkerChecks.ReloadName, "active"));
        _passwordFile = Path.Combine(_base, "state", "opencode2", "server.password");
        _ = Directory.CreateDirectory(Path.GetDirectoryName(_passwordFile)!);
        File.WriteAllText(_passwordFile, PasswordText + "\n");
        File.SetUnixFileMode(_passwordFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    public FakeV2Server Server { get; } = new();

    public FakeProcRoot Proc { get; } = new();

    public string RecordFile => ClaudeRecordSource.RecordPath(_state, RepoName)!;

    /// <summary>
    /// The track's lock: <c>&lt;state&gt;/orchestrators/&lt;track@&gt;.lock</c>, the session-start hook's.
    /// </summary>
    public string LockFile => OrchestratorFiles.LockPath(Path.GetDirectoryName(RecordFile)!, RepoName);

    public void Dispose()
    {
        Server.Dispose();
        Proc.Dispose();
        _dirs.Dispose();
    }

    /// <summary>
    /// The host of a run in <paramref name="cwd"/>: the real checks of a v2 launch against the fake server, the fixed
    /// clock, the temp state directory and the fake /proc.
    /// </summary>
    public OrchestratorCommand.Host Host(string cwd)
    {
        string json = "{\"schema\":1,\"opencodeDefault\":\"v1\",\"opencode2\":{\"url\":\"" + FakeV2Server.Url + "\",\"home\":\"" + _home + "\",\"passwordFile\":\"" + _passwordFile + "\"}}";
        RuntimeConfig config = RuntimeConfig.Parse(json, Path.Combine(_base, RuntimeConfig.FileName), _ => null, _realHome);
        IReadOnlyList<string> v1 = [.. V2Home.V1Folders.Select(f => Path.Combine(_realHome, f))];
        OpencodeVersions versions = _versions;
        FakeV2Server server = Server;
        return new(cwd, async token => await Opencode2Runtime.ConnectAsync(config, v1, versions, server, listener: null, token), new FakeClock(_now))
        {
            StateRoot = _state,
            Proc = Proc.Fs,
            Versions = versions,
        };
    }

    public static async Task<(int Code, string Stdout, string Stderr)> RunAsync(OrchestratorCommand.Host host, params string[] args)
    {
        await using StringWriter output = new();
        await using StringWriter error = new();
        int code = await OrchestratorCommand.RunAsync(args, output, error, host);
        Assert.DoesNotContain(PasswordText, output + "\n" + error, StringComparison.Ordinal);
        return (code, output.ToString(), error.ToString());
    }

    /// <summary>
    /// A git repository <see cref="RepoName"/> with one commit; its directory.
    /// </summary>
    public async Task<string> NewRepoAsync()
    {
        string main = Directory.CreateDirectory(Path.Combine(_base, RepoName)).FullName;
        await GitAsync(main, "init", "-q", "-b", "main");
        await GitAsync(main, "-c", "user.name=T", "-c", "user.email=t@example.com", "-c", "commit.gpgsign=false", "commit", "-q", "--allow-empty", "-m", "base");
        V2Fixture.StageProfiles(main);
        return main;
    }

    private static async Task GitAsync(string dir, params string[] args)
    {
        Git.Result result = await Git.RunResultAsync(dir, args) ?? throw new InvalidOperationException("git did not run");
        Assert.True(result.ExitCode is 0, $"git {string.Join(' ', args)} failed: {result.Stderr}");
    }

    /// <summary>
    /// The track's lock, held by the test (as another start or a hook would hold it) until disposed.
    /// </summary>
    public async Task<FileStream> HoldAsync()
    {
        _ = Directory.CreateDirectory(Path.GetDirectoryName(LockFile)!);
        FileStream held = await HeldFile.OpenAsync(LockFile, TimeProvider.System, TimeSpan.Zero, OrchestratorFiles.What, OrchestratorFiles.Rule, TestContext.Current.CancellationToken);
        return held;
    }

    /// <summary>
    /// The start's lock is released: the test can take it at once.
    /// </summary>
    public async Task AssertLockFreeAsync()
    {
        await using FileStream again = await HoldAsync();
    }

    /// <summary>
    /// The running Claude record of the track (its pid live in the fake /proc), as the session-start hook writes it.
    /// </summary>
    public string WriteClaudeRecord()
    {
        Proc.Add(ClaudePid, ClaudeTicks, comm: "claude");
        _ = Directory.CreateDirectory(Path.GetDirectoryName(RecordFile)!);
        File.WriteAllText(RecordFile, new JsonObject
        {
            ["schema"] = 1,
            ["track"] = RepoName,
            ["sessionId"] = "c0ffee",
            ["pid"] = ClaudePid,
            ["transcriptPath"] = null,
            ["startedAt"] = StatusDocs.Stamp(_now - TimeSpan.FromHours(1)),
            ["startTicks"] = ClaudeTicks,
            ["bootId"] = FakeProcRoot.DefaultBoot,
        }.ToJsonString());
        return RecordFile;
    }

    /// <summary>
    /// Every request the server saw, as "METHOD path".
    /// </summary>
    public string[] Calls() => [.. Server.Requests.Select(r => r.Method + " " + r.PathAndQuery)];

    /// <summary>
    /// The id of the one session the start created.
    /// </summary>
    public string CreatedId() => JsonNode.Parse(Assert.Single(Server.Creates).Body!)!["id"]!.GetValue<string>();
}
