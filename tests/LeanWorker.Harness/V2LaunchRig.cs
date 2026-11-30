using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Harness;

/// <summary>
/// The folders and the in-process launch of a v2 case against the real opencode 2.4.2 server in a temp home
/// (<see cref="LaunchCheckCases"/>, <see cref="IdentityCases"/>): runtime.json, the password file (the default one under
/// the state directory), the runs root and a stub <c>opencode</c> on PATH (which records that it was started) all live in
/// the case's temp root, reached through LEAN_WORKER_CONFIG_DIR and LEAN_WORKER_STATE_DIR. The process environment is
/// changed for the call only, so the cases run alone (<see cref="LauncherInProcessDefinition"/>).
/// </summary>
[UnsupportedOSPlatform("windows")]
internal sealed class V2LaunchRig : IAsyncDisposable
{
    public const string Unit = "lean-worker-opencode2.service";
    public const string NotBuiltYet = "the opencode 2 runtime is not built yet (phase 3)";

    /// <summary>
    /// The variables that give a launch an owner track (the track variable, and a calling session whose repository
    /// name would be used); every call clears them.
    /// </summary>
    private static readonly string[] _trackVariables =
    [
        OwnerKeys.TrackVariable, OwnerKeys.OwnerVariable, OwnerKeys.RunIdVariable, OwnerKeys.ClaudeSessionVariable, OwnerKeys.ClaudePidVariable,
        OwnerKeys.OpencodeSessionVariable, OwnerKeys.OpencodePidVariable,
    ];

    private readonly V1Sentinel _sentinel = new();
    private readonly StubModel _stub;
    private readonly string _config;
    private readonly string _stubBin;
    private readonly string _userHome;
    private readonly string _cache;

    /// <summary>
    /// A fresh temp home whose config points at a fresh stub model, and the launcher's folders in its root.
    /// </summary>
    public V2LaunchRig()
    {
        Home = HarnessHome.Create();
        _stub = StubModel.Start();
        Home.WriteConfig(_stub.BaseUrl);
        _config = Directory.CreateDirectory(Path.Combine(Home.Root, "lw-config")).FullName;
        State = Directory.CreateDirectory(Path.Combine(Home.Root, "lw-state")).FullName;
        RunsRoot = Directory.CreateDirectory(Path.Combine(Home.Root, "lw-runs")).FullName;
        _stubBin = Directory.CreateDirectory(Path.Combine(Home.Root, "lw-bin")).FullName;
        _userHome = Directory.CreateDirectory(Path.Combine(Home.Root, "lw-user-home")).FullName;
        _cache = Directory.CreateDirectory(Path.Combine(Home.Root, "lw-cache")).FullName;
        Marker = Path.Combine(Home.Root, "opencode-started");
        File.WriteAllText(Path.Combine(RunsRoot, "project.md"), "notes");
        File.WriteAllText(Path.Combine(RunsRoot, "task.md"), "do nothing");
        string stub = Path.Combine(_stubBin, "opencode");
        File.WriteAllText(stub, "#!/bin/sh\nprintf '%s\\n' \"$*\" >> '" + Marker + "'\nexit 1\n");
        File.SetUnixFileMode(stub, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    public HarnessHome Home { get; }

    public string State { get; }

    public string RunsRoot { get; }

    /// <summary>
    /// The file the stub opencode writes when it is started.
    /// </summary>
    public string Marker { get; }

    public OpencodeServer? Server { get; private set; }

    public static CancellationToken Cancel => TestContext.Current.CancellationToken;

    /// <summary>
    /// Starts the 2.4.2 server in the temp home and waits until it answers.
    /// </summary>
    public async Task<OpencodeServer> StartServerAsync()
    {
        string binary = OpencodeBinary.Require(OpencodeBinary.Version);
        Server = OpencodeServer.Start(Home, binary);
        await Server.WaitUntilAnsweringAsync(Cancel);
        return Server;
    }

    /// <summary>
    /// The server started, runtime.json and the right password written, and the global config V3 accepts.
    /// </summary>
    public async Task<OpencodeServer> StartPassingServerAsync()
    {
        OpencodeServer server = await StartServerAsync();
        WriteRuntime(server.Url.ToString());
        WritePassword(Home.Password);
        WriteV3Config();
        return server;
    }

    public void WriteRuntime(string url)
    {
        string json = "{\"schema\":1,\"opencodeDefault\":\"v1\",\"opencode2\":{\"url\":\"" + url.TrimEnd('/') + "\",\"home\":\"" + Home.Home + "\"}}";
        File.WriteAllText(Path.Combine(_config, RuntimeConfig.FileName), json);
    }

    /// <summary>
    /// The default password file, <c>&lt;state&gt;/opencode2/server.password</c>, mode 600.
    /// </summary>
    public void WritePassword(string password)
    {
        string file = Path.Combine(State, "opencode2", "server.password");
        _ = Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, password + "\n");
        File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    /// <summary>
    /// P3-02 (V3): a passing launch needs a global config of the allowed keys only; the stub provider block the server
    /// started with is not one of them (the server has read it already). If the server's own writes into the home
    /// (.cache, .local) are refused by an allow-list, the launch fails with that entry named: a production finding,
    /// not a case to bend.
    /// </summary>
    public void WriteV3Config() => File.WriteAllText(Home.ConfigFile, "{\"update\":\"disable\"}\n");

    /// <summary>
    /// One in-process launch of the case's task as an opencode run with <c>--opencode v2</c>, the accepted list
    /// <paramref name="accepted"/> (null: the shipped one) and <paramref name="ownerTrack"/> (null: none, and none from
    /// the environment either).
    /// </summary>
    public async Task<int> LaunchAsync(OpencodeVersions? accepted, string? ownerTrack = null)
    {
        Options o = Options.Parse(["--task", Path.Combine(RunsRoot, "task.md"), "--runs-root", RunsRoot, "--runtime", "opencode",
            "--model", "anthropic/claude-haiku-4-5", "--name", "hx-launch", "--opencode", "v2",
        ]);
        o.AcceptedVersions = accepted;
        o.OwnerTrack = ownerTrack;
        // The harness's server is no systemd unit: the listener check expects its process instead (review M2).
        o.ServerListener = Server is null ? null : ListenerIdentity.Process(Server.ProcessId);
        using IDisposable scope = LaunchEnvironment(Home.Work);
        return await Launcher.RunAsync(o);
    }

    /// <summary>
    /// A launch that passes the checks with <paramref name="ownerTrack"/>: it stops at the stub (exit 2) after its worker
    /// session exists, opencode never started, and status.json records the session's id, which is returned.
    /// </summary>
    public async Task<string> PassingLaunchAsync(string ownerTrack)
    {
        LaunchException passed = await Assert.ThrowsAsync<LaunchException>(async () => await LaunchAsync(OpencodeVersions.ForTest([OpencodeBinary.Version]), ownerTrack));

        Assert.StartsWith(NotBuiltYet, passed.Message, StringComparison.Ordinal);
        Assert.Contains(OpencodeBinary.Version, passed.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(Home.Password, passed.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(Marker), "the launcher started opencode");
        string status = Assert.Single(Directory.GetFiles(RunsRoot, "status.json", SearchOption.AllDirectories));
        string? id = JsonNode.Parse(await File.ReadAllTextAsync(status, Cancel))?["session_id"]?.GetValue<string>();
        Assert.NotNull(id);
        Assert.StartsWith(SessionMeta.SessionIdPrefix, id, StringComparison.Ordinal);
        return id;
    }

    /// <summary>
    /// The launch environment in <paramref name="cwd"/> until the scope is disposed: the config and state directories,
    /// HOME and the cache in the case's root (review m7: beside the v2 home, never containing it; the other XDG folders
    /// falling back into that HOME, so nothing reads the real runtime.json or the real home's v1 folders), PATH with the
    /// stub first, and no variable that gives an owner track. Dispose puts everything back.
    /// </summary>
    public IDisposable LaunchEnvironment(string cwd)
    {
        Dictionary<string, string?> old = new(StringComparer.Ordinal);
        (string Name, string? Value)[] vars =
        [
            (ConfigDir.OverrideVariable, _config),
            (StatusIndex.StateDirVariable, State),
            ("HOME", _userHome),
            ("XDG_CACHE_HOME", _cache),
            ("XDG_DATA_HOME", null),
            ("XDG_STATE_HOME", null),
            ("XDG_CONFIG_HOME", null),
            ("PATH", _stubBin + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH")),
            ("ANTHROPIC_API_KEY", "dummy-test-key"),
            .. _trackVariables.Select(v => (v, (string?)null)),
        ];
        Restore restore = new(Directory.GetCurrentDirectory(), old);
        try
        {
            foreach ((string name, string? value) in vars)
            {
                old[name] = Environment.GetEnvironmentVariable(name);
                Environment.SetEnvironmentVariable(name, value);
            }

            Directory.SetCurrentDirectory(cwd);
            return restore;
        }
        catch
        {
            restore.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Puts the working directory and the variables a launch environment changed back.
    /// </summary>
    private sealed class Restore(string cwd, Dictionary<string, string?> variables) : IDisposable
    {
        public void Dispose()
        {
            Directory.SetCurrentDirectory(cwd);
            foreach ((string name, string? value) in variables)
            {
                Environment.SetEnvironmentVariable(name, value);
            }
        }
    }

    /// <summary>
    /// The runs root holds only its task and notes (no run dir, no ledger), the run index has no pointer, and the stub
    /// opencode never ran.
    /// </summary>
    public void AssertNoRun()
    {
        Assert.False(File.Exists(Marker), "the launcher started opencode");
        Assert.Equal(["project.md", "task.md"], Directory.GetFileSystemEntries(RunsRoot).Select(e => Path.GetFileName(e)).Order(StringComparer.Ordinal), StringComparer.Ordinal);
        string index = Path.Combine(State, "runs");
        Assert.True(!Directory.Exists(index) || !Directory.EnumerateFileSystemEntries(index).Any(), "an index entry exists in " + index);
    }

    /// <summary>
    /// Stops the server and reports the v1 sentinel.
    /// </summary>
    public async Task FinishAsync()
    {
        if (Server is not null)
        {
            await Server.StopAsync(Cancel);
        }

        _ = _sentinel.Report();
    }

    /// <summary>
    /// Stops what the case started: the server is killed with its tree when the case failed, else stopped.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (Server is not null)
        {
            await Server.DisposeAsync();
        }

        await _stub.DisposeAsync();
        Home.Dispose();
    }
}
