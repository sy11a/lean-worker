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
        Stub = StubModel.Start();
        PinPlugin(V2WorkerChecks.GuardName, V2GuardSetup.GuardFiles());
        _config = Directory.CreateDirectory(Path.Combine(Home.Root, "lw-config")).FullName;
        State = Directory.CreateDirectory(Path.Combine(Home.Root, "lw-state")).FullName;
        RunsRoot = Directory.CreateDirectory(Path.Combine(Home.Root, "lw-runs")).FullName;
        _stubBin = Directory.CreateDirectory(Path.Combine(Home.Root, "lw-bin")).FullName;
        _userHome = Directory.CreateDirectory(Path.Combine(Home.Root, "lw-user-home")).FullName;
        _cache = Directory.CreateDirectory(Path.Combine(Home.Root, "lw-cache")).FullName;
        Marker = Path.Combine(Home.Root, "opencode-started");
        File.WriteAllText(Path.Combine(RunsRoot, "project.md"), "notes");
        File.WriteAllText(Path.Combine(RunsRoot, "task.md"), "do nothing");
        Prices = Path.Combine(Home.Root, "lw-prices.json");
        // The shipped book prices zai-coding-plan as "zai" and bills it as a subscription (a quota read at api.z.ai before
        // the run): here it is metered and priced as itself, so Model's own entry below is the price the run meters.
        File.WriteAllText(Prices, new JsonObject
        {
            ["unknownModel"] = "error",
            ["providers"] = new JsonObject { [Provider] = new JsonObject { ["billing"] = "metered", ["priceAs"] = Provider } },
            ["models"] = new JsonObject { [Model] = new JsonObject { ["input"] = StubInputPrice, ["output"] = StubOutputPrice } },
        }.ToJsonString());
        // The user's context-line.json (the config directory): the stub's window, the limit.context the V3 config gives
        // Model, so the launch's fill gauge has that limit for Model (the shipped window, 1000000, is the real model's).
        File.WriteAllText(Path.Combine(_config, ContextLine.FileName), new JsonObject
        {
            ["schema"] = 1,
            ["models"] = new JsonObject { [Model] = new JsonObject { ["window"] = StubWindow } },
        }.ToJsonString());
        string stub = Path.Combine(_stubBin, "opencode");
        File.WriteAllText(stub, "#!/bin/sh\nprintf '%s\\n' \"$*\" >> '" + Marker + "'\nexit 1\n");
        File.SetUnixFileMode(stub, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    public HarnessHome Home { get; }

    /// <summary>
    /// The shipped <c>lean-worker-guard</c> folder in the v2 home (<c>&lt;home&gt;/plugins/lean-worker-guard</c>), the one
    /// entry of the V3 config's <c>plugins</c> list.
    /// </summary>
    public string GuardFolder => V2GuardSetup.Folder(Home.Home);

    /// <summary>
    /// The pinned plugin folders of the v2 home, in the order of the config's <c>plugins</c> list: the guard first, then
    /// any <see cref="PinPlugin"/> added.
    /// </summary>
    private readonly List<(string Name, string Hash)> _pins = [];

    /// <summary>
    /// The accepted list of every passing launch (P3-05, <see cref="V2GuardSetup.Accepted"/>): every pinned folder.
    /// </summary>
    public OpencodeVersions Accepted => V2GuardSetup.Accepted(_pins);

    /// <summary>
    /// Adds the plugin folder <paramref name="name"/> holding <paramref name="files"/> to the v2 home, pins it in
    /// <see cref="Accepted"/> and lists it after the guard in the config (call before the server starts).
    /// </summary>
    public void PinPlugin(string name, IReadOnlyList<PluginFile> files)
    {
        _pins.Add((name, V2GuardSetup.Install(Home.Home, name, files)));
        WriteV3Config();
    }

    /// <summary>
    /// Whether the server starts as the unit starts it: <c>serve --service</c> in the v2 home, no password variable
    /// (the P3-05 cases); otherwise <c>serve --port</c> with the harness home's <c>OPENCODE_PASSWORD</c>.
    /// </summary>
    public bool ServeAsUnit { get; set; }

    /// <summary>
    /// P3-12: variables added to the server's environment besides the unit's (as the unit gives the server
    /// <c>LEAN_WORKER_BIN</c> and <c>LEAN_WORKER_CONFIG_DIR</c>, plan G18); set before the server starts.
    /// </summary>
    public Dictionary<string, string?> ServerVariables { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Measurements of 2.4.2 itself only (no launch passes after it): the config lists no plugin, so the server runs
    /// without the guard (call before the server starts).
    /// </summary>
    public void ListNoPlugin()
    {
        _pins.Clear();
        WriteV3Config();
    }

    /// <summary>
    /// The provider of <see cref="Model"/>: one 2.4.2 bundles (OpenAI-compatible: LimitCases' a-with-key run reaches the
    /// stub with it and succeeds), pointed at the stub by the V3 config's <c>options.baseURL</c> (P3-04 round 5,
    /// orchestrator decision (b)).
    /// </summary>
    public const string Provider = "zai-coding-plan";

    /// <summary>
    /// The model id of <see cref="Model"/>, one of the provider's bundled models.
    /// </summary>
    public const string ModelId = "glm-5.3";

    /// <summary>
    /// The model every launch of the rig names (round 4: a model the server has no provider for ends the client in
    /// <c>provider.no-route</c>).
    /// </summary>
    public const string Model = Provider + "/" + ModelId;

    /// <summary>
    /// The variable the V3 config's <c>options.apiKey</c> names (<c>{env:ZAI_CODING_PLAN_API_KEY}</c>, the one name V3
    /// allows for this provider). Only the harness server's environment has it; the stub takes any key.
    /// </summary>
    public const string KeyVariable = "ZAI_CODING_PLAN_API_KEY";

    /// <summary>
    /// The stub's list prices (USD per million tokens): small and non-zero, so a run meters a cost and the cap logic
    /// sees it.
    /// </summary>
    public const decimal StubInputPrice = 0.5m;

    public const decimal StubOutputPrice = 1.5m;

    /// <summary>
    /// The stub's context window: the <c>limit.context</c> the V3 config gives <see cref="Model"/> and the window of the
    /// rig's context-line.json.
    /// </summary>
    public const int StubWindow = 200000;

    /// <summary>
    /// The case's prices file (<c>--prices</c>, the project's slot of <see cref="PriceBook.Load"/>): the stub's price and
    /// <c>unknownModel: "error"</c>, so a model without a price fails the launch instead of being priced as another.
    /// </summary>
    public string Prices { get; }

    /// <summary>
    /// The stub model the server's provider calls (its requests show when a step's model call is under way).
    /// </summary>
    public StubModel Stub { get; }

    public string State { get; }

    /// <summary>
    /// Where a v2 run keeps its record (spec T6): <c>&lt;state&gt;/runs/&lt;track@&gt;/&lt;run&gt;/</c> under this folder,
    /// beside the index pointers.
    /// </summary>
    public string Records => Path.Combine(State, "runs");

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
    /// Starts the 2.4.2 server in the temp home (the V3 config in place, <see cref="KeyVariable"/> in its environment) and
    /// waits until it answers and lists <see cref="Model"/> (<see cref="WaitUntilStubListedAsync"/>).
    /// </summary>
    public async Task<OpencodeServer> StartServerAsync()
    {
        Server = StartOn(LoopbackPort.Free());
        await Server.WaitUntilAnsweringAsync(Cancel);
        await WaitUntilStubListedAsync(Server);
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
    /// returns it once it answers and lists <see cref="Model"/> again (<see cref="WaitUntilStubListedAsync"/>), with the
    /// same V3 config and key variable. The rig disposes the new one.
    /// </summary>
    public async Task<OpencodeServer> RestartServerAsync()
    {
        OpencodeServer old = Server ?? throw new InvalidOperationException("no server to restart");
        await old.StopAsync(Cancel);
        await old.DisposeAsync();
        Server = StartOn(old.Url.Port);
        await Server.WaitUntilAnsweringAsync(Cancel);
        await WaitUntilStubListedAsync(Server);
        return Server;
    }

    /// <summary>
    /// <c>opencode serve --port &lt;port&gt;</c> in the temp home with <see cref="KeyVariable"/> set: the only process
    /// that gets it (the launcher and its run client never do).
    /// </summary>
    private OpencodeServer StartOn(int port)
    {
        Dictionary<string, string?> env = V2GuardSetup.UnitVariables(Home.Home);
        env[KeyVariable] = "harness-stub";
        foreach ((string name, string? value) in ServerVariables)
        {
            env[name] = value;
        }

        if (ServeAsUnit)
        {
            // As the unit runs it (plan G5, G2): serve --service in the v2 home, port and password from service.json,
            // no password variable in the server's environment.
            WriteClientHome(port);
            env["OPENCODE_PASSWORD"] = null;
            return OpencodeServer.StartIn(Home, Binary, port, ["serve", "--service"], env, Home.Home, Home.Password);
        }

        return OpencodeServer.StartWith(Home, Binary, port, ["serve", "--port", port.ToString(System.Globalization.CultureInfo.InvariantCulture)], env);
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
    /// P3-02 (V3): the global config the server starts and restarts with and every launch checks, one that passes V3
    /// (<c>PluginPins</c> + <c>ProviderPins</c>) and routes <see cref="Model"/> to the stub: the bundled
    /// <see cref="Provider"/> with <c>options.baseURL</c> = the stub's loopback URL, <c>options.apiKey</c> =
    /// <c>{env:ZAI_CODING_PLAN_API_KEY}</c> (set in the server's environment only, <see cref="StartOn"/>), and
    /// <c>models.glm-5.3</c> with a <c>limit</c> (<see cref="StubWindow"/>); no <c>npm</c>. This is also the shape a real
    /// operator config must have under V3.
    /// The stub-provider route is unreachable under V3 (P3-04 round 4, measured): the harness's own <c>stub</c> provider
    /// block needs <c>npm</c> (without it 2.4.2 answers <c>provider.no-route: Unsupported package for stub/stub-model</c>),
    /// and V3 refuses <c>npm</c>; and 2.4.2 does not keep a block it loaded at start: a run after the config is rewritten
    /// without it ends <c>provider.no-route: Model unavailable: stub/stub-model</c> (2.4.2 uses the current config file).
    /// If the server's own writes into the home (.cache, .local) are refused by an allow-list, the launch fails with that
    /// entry named: a production finding, not a case to bend.
    /// </summary>
    public void WriteV3Config()
    {
        JsonObject config = new()
        {
            ["update"] = "disable",
            ["formatter"] = false,
            ["lsp"] = false,
            ["snapshots"] = false,
            ["plugins"] = new JsonArray([.. _pins.Select(p => (JsonNode?)JsonValue.Create(V2GuardSetup.Folder(Home.Home, p.Name)))]),
            ["provider"] = new JsonObject
            {
                [Provider] = new JsonObject
                {
                    ["options"] = new JsonObject
                    {
                        ["baseURL"] = Stub.BaseUrl.ToString().TrimEnd('/'),
                        ["apiKey"] = "{env:" + KeyVariable + "}",
                    },
                    ["models"] = new JsonObject
                    {
                        [ModelId] = new JsonObject
                        {
                            ["name"] = "GLM-5.3 (harness stub)",
                            ["limit"] = new JsonObject { ["context"] = StubWindow, ["output"] = 8192 },
                        },
                    },
                },
            },
        };
        if (Compaction is { } buffer)
        {
            config["compaction"] = new JsonObject { ["buffer"] = buffer };
        }

        _ = Directory.CreateDirectory(Path.GetDirectoryName(Home.ConfigFile)!);
        File.WriteAllText(Home.ConfigFile, config.ToJsonString() + "\n");
    }

    /// <summary>
    /// P3-13 (R5): the config's <c>compaction.buffer</c> (<c>"N%"</c>, as <c>opencode2 install</c> writes it) written by
    /// <see cref="WriteV3Config"/>; null (the default) writes no <c>compaction</c>, as a config written before P3-13. Set
    /// before the server starts.
    /// </summary>
    public string? Compaction { get; set; }

    /// <summary>
    /// Waits (up to 30 s) until <paramref name="server"/> lists <see cref="Model"/> in <c>GET /api/model</c> of the case's
    /// work folder (the folder the launches run in): the server has loaded the V3 config's provider block (the catalog
    /// fills in stages after a start, MEASURED.md HX-M6-model-limits).
    /// </summary>
    public async Task WaitUntilStubListedAsync(OpencodeServer server)
    {
        ArgumentNullException.ThrowIfNull(server);
        string path = "/api/model?location%5Bdirectory%5D=" + Uri.EscapeDataString(Home.Work);
        long start = TimeProvider.System.GetTimestamp();
        (int status, string body) = (0, string.Empty);
        while (TimeProvider.System.GetElapsedTime(start) < TimeSpan.FromSeconds(30))
        {
            (status, body) = await server.GetAsync(path, Cancel);
            if (status is 200 && Listed(body))
            {
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(500), TimeProvider.System, Cancel);
        }

        Assert.Fail("the server did not list " + Model + " within 30 s: GET /api/model " + status.ToString(System.Globalization.CultureInfo.InvariantCulture) + " " + body);

        static bool Listed(string json)
        {
            return (JsonNode.Parse(json)?["data"] as JsonArray ?? []).OfType<JsonObject>()
                .Any(m => m["providerID"]?.GetValue<string>() + "/" + m["modelID"]?.GetValue<string>() == Model);
        }
    }

    /// <summary>
    /// One in-process launch of the case's task as an opencode run with <c>--opencode v2</c>, the accepted list
    /// <paramref name="accepted"/> (null: the shipped one) and <paramref name="ownerTrack"/> (null: none, and none from
    /// the environment either).
    /// </summary>
    public async Task<int> LaunchAsync(OpencodeVersions? accepted, string? ownerTrack = null)
    {
        Options o = Options.Parse(["--task", Path.Combine(RunsRoot, "task.md"), "--runs-root", RunsRoot, "--runtime", "opencode",
            "--model", Model, "--prices", Prices, "--name", "hx-launch", "--opencode", "v2",
        ]);
        o.AcceptedVersions = accepted;
        o.OwnerTrack = ownerTrack;
        o.SandboxProbe = () => V2GuardSetup.SandboxProbe();
        // The harness's server is no systemd unit: the listener check expects its process instead (review M2).
        o.ServerListener = Server is null ? null : ListenerIdentity.Process(Server.ProcessId);
        Relay.Apply(o);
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
        _ = await LaunchAsync(Accepted, ownerTrack);

        Assert.False(File.Exists(Marker), "the launcher started the v1 opencode on PATH");
        string status = Assert.Single(Directory.GetFiles(Records, "status.json", SearchOption.AllDirectories));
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
            "--model", Model, "--prices", Prices, "--name", "hx-run", "--opencode", "v2",
        ]);
        o.AcceptedVersions = Accepted;
        o.OwnerTrack = Track;
        o.SandboxProbe = () => V2GuardSetup.SandboxProbe();
        o.ServerListener = Server is null ? null : ListenerIdentity.Process(Server.ProcessId);
        Relay.Apply(o);
        configure?.Invoke(o);
        int code;
        using (LaunchEnvironment(Home.Work, extra))
        {
            code = await Launcher.RunAsync(o);
        }

        string status = Directory.GetFiles(Records, "status.json", SearchOption.AllDirectories).OrderByDescending(f => File.GetLastWriteTimeUtc(f)).First();
        return (code, Path.GetDirectoryName(status)!);
    }

    /// <summary>
    /// Makes the launcher of the run in <paramref name="runDir"/> read as gone once <see cref="RunAsync"/> has returned:
    /// the rig runs the launcher in the test host, so the run's status.json and its index pointer name a live process
    /// (the test host) and the run would stay `ending`. Adds 1 to <c>launcher.start_ticks</c> in both files (the pointer is
    /// the <c>.json</c> in the index folder, <see cref="Records"/>, whose <c>run_dir</c> is <paramref name="runDir"/>);
    /// fails when either file or its start ticks is missing.
    /// </summary>
    public async Task EndLauncherAsync(string runDir)
    {
        string status = Path.Combine(runDir, "status.json");
        Assert.True(File.Exists(status), "no status.json in the run dir " + runDir);
        string full = Path.GetFullPath(runDir);
        List<string> pointers = [];
        foreach (string file in Directory.GetFiles(Records, "*.json", SearchOption.TopDirectoryOnly))
        {
            string? dir = JsonNode.Parse(await File.ReadAllTextAsync(file, Cancel))?["run_dir"]?.GetValue<string>();
            if (dir is not null && Path.GetFullPath(dir) == full)
            {
                pointers.Add(file);
            }
        }

        Assert.True(pointers.Count is 1, "the index pointers of " + runDir + " in " + Records + ": " + pointers.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
        await BumpStartTicksAsync(status);
        await BumpStartTicksAsync(pointers[0]);
    }

    private static async Task BumpStartTicksAsync(string path)
    {
        JsonObject doc = JsonNode.Parse(await File.ReadAllTextAsync(path, Cancel))!.AsObject();
        long ticks = 0;
        Assert.True(doc["launcher"]?["start_ticks"] is JsonValue value && value.TryGetValue(out ticks), "no launcher.start_ticks in " + path);
        doc["launcher"]!["start_ticks"] = ticks + 1;
        await File.WriteAllTextAsync(path, doc.ToJsonString(), Cancel);
    }

    /// <summary>
    /// The msg-relay runner of every launch of the rig (P3-09): it records each call and starts nothing, so a harness
    /// launch never messages a real relay (the harness may run inside a session whose MSG_RELAY_NAME is set).
    /// </summary>
    public RecordingRelay Relay { get; } = new();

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
        await Stub.DisposeAsync();
        Home.Dispose();
        if (!ended)
        {
            throw new InvalidOperationException("harness guard: a background launch of the rig in " + Home.Root + " did not end within "
                + _launchDrain.TotalMinutes.ToString(System.Globalization.CultureInfo.InvariantCulture) + " min of its server's stop; its launch environment is still in place");
        }
    }
}
