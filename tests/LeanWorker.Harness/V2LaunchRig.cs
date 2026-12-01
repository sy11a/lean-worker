using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Xunit;
using Xunit.v3;

namespace LeanWorker.Harness;

/// <summary>
/// The folders and the in-process launch of a v2 case against the real opencode 2.4.2 server in a temp home
/// (<see cref="LaunchCheckCases"/>, <see cref="IdentityCases"/>): runtime.json, the password file (the default one under
/// the state directory), the runs root and a stub <c>opencode</c> on PATH (which records that it was started) all live in
/// the case's temp root, reached through LEAN_WORKER_CONFIG_DIR and LEAN_WORKER_STATE_DIR. The process environment is
/// changed for the call only, so the cases run alone (<see cref="LauncherInProcessDefinition"/>).
/// Isolation (P3-04 round 2): a rig refuses a case outside a collection that never runs in parallel, and refuses to be
/// made while another rig's launch environment is still in place (a launch of an earlier case still running); one
/// launch environment at a time; a launch still running when the case ends (one the case ran in the background and
/// failed before awaiting) is waited for when the rig is disposed, and a disposed rig makes no launch environment; and
/// the rig reads the real home once, before any launch, so nothing of the case resolves a harness path (the fetched
/// binary) from a HOME a launch environment changed.
/// </summary>
[UnsupportedOSPlatform("windows")]
internal sealed class V2LaunchRig : IAsyncDisposable
{
    public const string Unit = "lean-worker-opencode2.service";

    /// <summary>
    /// How long the dispose waits for a background launch to end once the server is stopped (the follower's reconnect
    /// window, the stop's waits and the client's grace fit in it).
    /// </summary>
    private static readonly TimeSpan _launchDrain = TimeSpan.FromMinutes(5);

    /// <summary>
    /// The rig whose launch environment is in place (its root), or null.
    /// </summary>
    private static string? _environmentOwner;

    /// <summary>
    /// The owner track of the rig's passing launches.
    /// </summary>
    public const string Track = "hx-track";

    /// <summary>
    /// The variables that give a launch an owner track (the track variable, and a calling session whose repository
    /// name would be used); every call clears them.
    /// </summary>
    private static readonly string[] _trackVariables =
    [
        OwnerKeys.TrackVariable, OwnerKeys.OwnerVariable, OwnerKeys.RunIdVariable, OwnerKeys.ClaudeSessionVariable, OwnerKeys.ClaudePidVariable,
        OwnerKeys.OpencodeSessionVariable, OwnerKeys.OpencodePidVariable,
    ];

    private readonly V1Sentinel _sentinel;
    private readonly StubModel _stub;
    private readonly string _config;
    private readonly string _stubBin;
    private readonly string _userHome;
    private readonly string _cache;
    private bool _disposed;

    /// <summary>
    /// A fresh temp home whose config points at a fresh stub model, and the launcher's folders in its root.
    /// </summary>
    public V2LaunchRig()
    {
        RequireAlone();
        _sentinel = new V1Sentinel();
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
    /// The fetched 2.4.2 binary under the real home the rig read when it was made (never the HOME of a launch
    /// environment, which may be in place while a background launch runs).
    /// </summary>
    private string Binary => OpencodeBinary.Require(OpencodeBinary.Version, Home.RealHome);

    /// <summary>
    /// The rig's case runs alone: its collection never runs in parallel with another (the launch environment changes
    /// the process's HOME, XDG folders, PATH and working directory), and no earlier rig's launch environment is still in
    /// place (a harness home made now would see that HOME).
    /// </summary>
    private static void RequireAlone()
    {
        if (TestContext.Current.TestCollection is not IXunitTestCollection { DisableParallelization: true })
        {
            throw new InvalidOperationException("harness guard: a V2LaunchRig case changes the process environment; put its class in the "
                + LauncherInProcessDefinition.Name + " collection (DisableParallelization); nothing is started");
        }

        string? owner = Volatile.Read(ref _environmentOwner);
        _ = owner is null
            ? owner
            : throw new InvalidOperationException("harness guard: the launch environment of the rig in " + owner
                + " is still in place (a launch of an earlier case still runs); nothing is started");
    }

    /// <summary>
    /// Starts the 2.4.2 server in the temp home and waits until it answers.
    /// </summary>
    public async Task<OpencodeServer> StartServerAsync()
    {
        string binary = Binary;
        Server = OpencodeServer.Start(Home, binary);
        await Server.WaitUntilAnsweringAsync(Cancel);
        return Server;
    }

    /// <summary>
    /// The server started, runtime.json and the right password written, the global config V3 accepts, and the v2 home
    /// as P3-04's run client needs it (<see cref="WriteClientHome"/>).
    /// </summary>
    public async Task<OpencodeServer> StartPassingServerAsync()
    {
        OpencodeServer server = await StartServerAsync();
        WriteRuntime(server.Url.ToString());
        WritePassword(Home.Password);
        WriteV3Config();
        WriteClientHome(server.Url.Port);
        return server;
    }

    /// <summary>
    /// P3-04 (spec L1, section 9): the run client is <c>&lt;v2 home&gt;/bin/opencode</c>, the link install writes (here to
    /// the 2.4.2 binary), and finds the server's password the way the v2 home gives it to every client:
    /// <c>.config/opencode/service.json</c> = <c>{port, password}</c>, mode 600 (spec section 2), never a password variable.
    /// </summary>
    public void WriteClientHome(int port)
    {
        string link = Path.Combine(Home.Home, "bin", "opencode");
        if (!File.Exists(link))
        {
            _ = Directory.CreateDirectory(Path.GetDirectoryName(link)!);
            _ = File.CreateSymbolicLink(link, Binary);
        }

        string settings = Path.Combine(Path.GetDirectoryName(Home.ConfigFile)!, "service.json");
        File.WriteAllText(settings, new JsonObject { ["port"] = port, ["password"] = Home.Password }.ToJsonString());
        File.SetUnixFileMode(settings, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    /// <summary>
    /// S6: the server stopped and a new <c>serve</c> started on the same port in the same home (another process);
    /// returns it once it answers. The rig disposes the new one.
    /// </summary>
    public async Task<OpencodeServer> RestartServerAsync()
    {
        OpencodeServer old = Server ?? throw new InvalidOperationException("no server to restart");
        await old.StopAsync(Cancel);
        await old.DisposeAsync();
        Server = OpencodeServer.StartOnPort(Home, Binary, old.Url.Port);
        await Server.WaitUntilAnsweringAsync(Cancel);
        return Server;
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
    /// A launch that passes the checks with <paramref name="ownerTrack"/> (P3-04: past the old stub, the run client of
    /// the v2 home drives its worker session to its end; the v1 opencode on PATH never starts): status.json records the
    /// session's id, which is returned. The run's own verdict is HX-L1-client's to check.
    /// </summary>
    public async Task<string> PassingLaunchAsync(string ownerTrack)
    {
        _ = await LaunchAsync(OpencodeVersions.ForTest([OpencodeBinary.Version]), ownerTrack);

        Assert.False(File.Exists(Marker), "the launcher started the v1 opencode on PATH");
        string status = Assert.Single(Directory.GetFiles(RunsRoot, "status.json", SearchOption.AllDirectories));
        string? id = JsonNode.Parse(await File.ReadAllTextAsync(status, Cancel))?["session_id"]?.GetValue<string>();
        Assert.NotNull(id);
        Assert.StartsWith(SessionMeta.SessionIdPrefix, id, StringComparison.Ordinal);
        return id;
    }

    /// <summary>
    /// One full v2 run of <paramref name="task"/> with the owner track <see cref="Track"/>, 2.4.2 accepted, the options
    /// changed by <paramref name="configure"/> and the launcher's environment by <paramref name="extra"/> (a null value
    /// removes a variable); returns the exit code and the run dir.
    /// </summary>
    public async Task<(int Code, string RunDir)> RunAsync(string task, Action<Options>? configure = null, params (string Name, string? Value)[] extra)
    {
        await File.WriteAllTextAsync(Path.Combine(RunsRoot, "task.md"), task, Cancel);
        Options o = Options.Parse(["--task", Path.Combine(RunsRoot, "task.md"), "--runs-root", RunsRoot, "--runtime", "opencode",
            "--model", "anthropic/claude-haiku-4-5", "--name", "hx-run", "--opencode", "v2",
        ]);
        o.AcceptedVersions = OpencodeVersions.ForTest([OpencodeBinary.Version]);
        o.OwnerTrack = Track;
        o.ServerListener = Server is null ? null : ListenerIdentity.Process(Server.ProcessId);
        configure?.Invoke(o);
        int code;
        using (LaunchEnvironment(Home.Work, extra))
        {
            code = await Launcher.RunAsync(o);
        }

        string status = Directory.GetFiles(RunsRoot, "status.json", SearchOption.AllDirectories).OrderByDescending(f => File.GetLastWriteTimeUtc(f)).First();
        return (code, Path.GetDirectoryName(status)!);
    }

    /// <summary>
    /// The run's summary.json.
    /// </summary>
    public static JsonObject Summary(string runDir) => JsonNode.Parse(File.ReadAllText(Path.Combine(runDir, "summary.json")))!.AsObject();

    /// <summary>
    /// The launcher's own log of the run (the follower's and the stop's steps).
    /// </summary>
    public static string LauncherLog(string runDir)
    {
        string path = Path.Combine(runDir, "stderr.txt.launcher");
        return File.Exists(path) ? File.ReadAllText(path) : string.Empty;
    }

    /// <summary>
    /// The launch environment in <paramref name="cwd"/> until the scope is disposed: the config and state directories,
    /// HOME and the cache in the case's root (review m7: beside the v2 home, never containing it; the other XDG folders
    /// falling back into that HOME, so nothing reads the real runtime.json or the real home's v1 folders), PATH with the
    /// stub first, and no variable that gives an owner track. Dispose puts everything back. One launch environment at a
    /// time in the process: a second one, of this rig or another, is refused while the first is in place.
    /// </summary>
    public IDisposable LaunchEnvironment(string cwd, params (string Name, string? Value)[] extra)
    {
        // A launch a case started in the background must not change the environment after its case ended.
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);
        if (Interlocked.CompareExchange(ref _environmentOwner, Home.Root, comparand: null) is { } owner)
        {
            throw new InvalidOperationException("harness guard: the launch environment of the rig in " + owner + " is already in place; one launch at a time");
        }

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
            .. extra,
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
    /// Puts the working directory and the variables a launch environment changed back, then lets the next launch
    /// environment in.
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

            Volatile.Write(ref _environmentOwner, null);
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
    /// Stops what the case started: the server is killed with its tree when the case failed, else stopped; then a
    /// launch still running (a case that ran it on a task of its own, L3 and S6, and failed before awaiting it) is waited
    /// for until its launch environment is gone, before the next case; a launch that had not entered it yet is refused
    /// from now on. One that does not end within the drain fails the dispose (and the next rig refuses to start).
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        Volatile.Write(ref _disposed, value: true);
        if (Server is not null)
        {
            await Server.DisposeAsync();
        }

        long start = TimeProvider.System.GetTimestamp();
        while (Volatile.Read(ref _environmentOwner) == Home.Root && TimeProvider.System.GetElapsedTime(start) < _launchDrain)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(100), TimeProvider.System, CancellationToken.None);
        }

        bool ended = Volatile.Read(ref _environmentOwner) != Home.Root;
        await _stub.DisposeAsync();
        Home.Dispose();
        if (!ended)
        {
            throw new InvalidOperationException("harness guard: a background launch of the rig in " + Home.Root + " did not end within "
                + _launchDrain.TotalMinutes.ToString(System.Globalization.CultureInfo.InvariantCulture) + " min of its server's stop; its launch environment is still in place");
        }
    }
}
