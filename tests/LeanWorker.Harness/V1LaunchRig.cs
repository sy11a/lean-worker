using System.Collections;
using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Harness;

/// <summary>
/// Issue #215: the in-process launch of a v1 run (<c>--opencode v1</c>, <c>opencode run --format json</c>) against the
/// pinned 1.19.6 binary and the stub model, through <see cref="Launcher.RunAsync"/> itself (its stream handler, meter,
/// stop and record). The launch environment (for the call only, <see cref="InProcessLaunch"/>, so the cases run alone
/// in <see cref="LauncherInProcessDefinition"/>) is the harness home's own world: HOME, the four XDG folders and TMPDIR
/// of <see cref="HarnessHome.Environment"/> (the launcher's clean worker config home is made under that TMPDIR), PATH
/// = an <c>opencode</c> link to the fetched binary, then <see cref="HarnessHome.ExplicitPath"/>; the launcher's config
/// and state directories in the case's root; every <c>OPENCODE_*</c> and <c>LEAN_WORKER_*</c> variable of the test
/// process removed first, and no owner-track variable. The worker the launcher starts inherits that environment.
/// The user's v1 config (<see cref="HarnessHome.WriteV1Config"/>, read by the launcher from that XDG_CONFIG_HOME) gives
/// the stub provider block the launcher copies into the worker's config and the model's limit; a prices file and a
/// context-line.json give <see cref="Model"/> a price and a window. The launcher's <c>opencode-plugin.ts</c> must sit
/// next to the harness binaries (the launcher's project copies it there), or the rig refuses the case.
/// Before every launch the harness's own start checks run, as <see cref="HarnessHome.StartInfo"/> runs them before any
/// start: the v1 read-only belt (<see cref="V1ReadOnlyBelt"/>) and the isolation guard (<see cref="HarnessHome.Guard"/>)
/// on the environment the launch puts in place. The real home is read once, when the rig is made.
/// </summary>
[UnsupportedOSPlatform("windows")]
internal sealed class V1LaunchRig : IAsyncDisposable
{
    /// <summary>
    /// The pinned v1 version the rig runs.
    /// </summary>
    public const string Version = "1.19.6";

    /// <summary>
    /// The model every launch names: the stub provider and model of the user's v1 config.
    /// </summary>
    public const string Model = HarnessHome.StubProvider + "/" + HarnessHome.StubModelId;

    /// <summary>
    /// The stub's window: the <c>limit.context</c> the user's v1 config gives <see cref="Model"/>, and its window in
    /// the rig's context-line.json.
    /// </summary>
    public const int StubWindow = 200000;

    /// <summary>
    /// The stub's list prices (USD per million tokens): non-zero, so a step with numbers would meter a cost.
    /// </summary>
    public const decimal StubPrice = 1m;

    private const string PluginFile = "opencode-plugin.ts";

    private readonly V1Sentinel _sentinel;
    private readonly string _config;
    private readonly string _bin;
    private bool _disposed;

    /// <summary>
    /// A fresh harness home with the user's v1 config pointing at a fresh stub model, the launcher's folders in its
    /// root, and the <c>opencode</c> link to the fetched 1.19.6 binary.
    /// </summary>
    public V1LaunchRig()
    {
        InProcessLaunch.RequireAlone(nameof(V1LaunchRig));
        string plugin = Path.Combine(AppContext.BaseDirectory, PluginFile);
        Assert.True(File.Exists(plugin), "the launcher's " + PluginFile + " is not next to the harness binaries (" + plugin + "); nothing is started");
        _sentinel = new V1Sentinel();
        Home = HarnessHome.Create();
        string binary = OpencodeBinary.Require(Version, Home.RealHome);
        Stub = StubModel.Start();
        Home.WriteV1Config(Stub.BaseUrl, []);

        // #347, by design: the rig runs offline. 1.19.6 installs its plugin package from the network into the
        // launcher's fresh config folder, and with the rig's empty ~/.npm such a launch took ~90-110 s longer, nearly
        // all of it npm's audit computing on the CPU (MEASURED.md). The rig cannot fill that folder (the launcher names
        // it anew for each run), so npm in the rig's HOME is offline: the install fails at once, and the launcher's
        // plugin, which is self-contained (it imports only node's own modules), loads without it. So the rig's cases
        // time a launch without the install, not a user's first launch.
        File.WriteAllText(Path.Combine(Home.Home, ".npmrc"), "offline=true\n");
        _config = Directory.CreateDirectory(Path.Combine(Home.Root, "lw-config")).FullName;
        State = Directory.CreateDirectory(Path.Combine(Home.Root, "lw-state")).FullName;
        RunsRoot = Directory.CreateDirectory(Path.Combine(Home.Root, "lw-runs")).FullName;
        _bin = Directory.CreateDirectory(Path.Combine(Home.Root, "lw-bin")).FullName;
        _ = File.CreateSymbolicLink(Path.Combine(_bin, "opencode"), binary);
        File.WriteAllText(Path.Combine(RunsRoot, "project.md"), "notes");
        Prices = Path.Combine(Home.Root, "lw-prices.json");
        InProcessLaunch.WriteMeteredPrices(Prices, HarnessHome.StubProvider, Model, StubPrice, StubPrice);
        InProcessLaunch.WriteWindow(_config, Model, StubWindow);
    }

    public HarnessHome Home { get; }

    public StubModel Stub { get; }

    /// <summary>
    /// The launcher's state directory (the run index).
    /// </summary>
    public string State { get; }

    /// <summary>
    /// The runs root: the task, and the run dirs under <c>runs/</c> with the ledger beside them.
    /// </summary>
    public string RunsRoot { get; }

    /// <summary>
    /// The case's prices file (<see cref="InProcessLaunch.WriteMeteredPrices"/>).
    /// </summary>
    public string Prices { get; }

    /// <summary>
    /// The msg-relay runner of every launch (it starts nothing).
    /// </summary>
    public RecordingRelay Relay { get; } = new();

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    /// <summary>
    /// One v1 run of <paramref name="task"/> in <see cref="HarnessHome.Work"/> with <paramref name="arguments"/> added
    /// to the launcher's; returns the launcher's exit code and the run dir (the one whose summary.json is newest).
    /// </summary>
    public async Task<(int Code, string RunDir)> RunAsync(string task, params string[] arguments)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        string file = Path.Combine(RunsRoot, "task.md");
        await File.WriteAllTextAsync(file, task, Cancel);
        Options o = Options.Parse(["--task", file, "--runs-root", RunsRoot, "--runtime", "opencode", "--model", Model, "--prices", Prices,
            "--name", "hx-v1", "--opencode", "v1", .. arguments,
        ]);
        Relay.Apply(o);

        // The harness's start checks (HarnessHome.StartInfo runs them before any start): the worker is started by the
        // launcher, in the environment below, so they run here, before it is put in place.
        V1ReadOnlyBelt.Require(Home.RealHome);
        HarnessHome.Guard(Home.Environment, Home.Root, Home.RealHome);
        int code;
        using (InProcessLaunch.Enter(Home.Root, Home.Work, Variables()))
        {
            code = await Launcher.RunAsync(o);
        }

        string summary = Directory.GetFiles(Path.Combine(RunsRoot, "runs"), "summary.json", SearchOption.AllDirectories)
            .OrderByDescending(f => File.GetLastWriteTimeUtc(f)).First();
        return (code, Path.GetDirectoryName(summary)!);
    }

    /// <summary>
    /// The launch environment: the test process's <c>OPENCODE_*</c> and <c>LEAN_WORKER_*</c> variables removed, then the
    /// harness home's isolated variables and opencode switches (not its server password), PATH, the launcher's config
    /// and state directories, and no owner-track variable.
    /// </summary>
    private List<(string Name, string? Value)> Variables()
    {
        List<(string Name, string? Value)> vars = [];
        foreach (DictionaryEntry e in Environment.GetEnvironmentVariables())
        {
            if (e.Key is string name && (name.StartsWith("OPENCODE_", StringComparison.Ordinal) || name.StartsWith("LEAN_WORKER_", StringComparison.Ordinal)))
            {
                vars.Add((name, null));
            }
        }

        vars.AddRange(Home.Environment.Where(e => e.Key is not ("OPENCODE_PASSWORD" or "PATH")).Select(e => (e.Key, (string?)e.Value)));
        vars.Add(("PATH", _bin + Path.PathSeparator + HarnessHome.ExplicitPath));
        vars.Add((ConfigDir.OverrideVariable, _config));
        vars.Add((StatusIndex.StateDirVariable, State));
        vars.AddRange(InProcessLaunch.TrackVariables.Select(v => (v, (string?)null)));
        return vars;
    }

    /// <summary>
    /// The lines of the run's <c>stream.jsonl</c> (the worker's kept stream) that parse as objects.
    /// </summary>
    public static List<JsonObject> Stream(string runDir)
    {
        string path = Path.Combine(runDir, "stream.jsonl");
        return !File.Exists(path) ? [] : [.. File.ReadLines(path).Select(l => JsonNode.Parse(l) as JsonObject).OfType<JsonObject>()];
    }

    /// <summary>
    /// What a failing assertion shows: the exit code, summary.json, the launcher's log, the worker's stderr and the
    /// stub's calls.
    /// </summary>
    public string Describe(int code, string runDir)
    {
        string summary = Path.Combine(runDir, "summary.json");
        string stderr = Path.Combine(runDir, "stderr.txt");
        return "launcher exit " + code.ToString(System.Globalization.CultureInfo.InvariantCulture)
            + "\nsummary.json: " + (File.Exists(summary) ? File.ReadAllText(summary) : "(none)")
            + "\nlauncher log:\n" + V2LaunchRig.LauncherLog(runDir)
            + "\nworker stderr:\n" + (File.Exists(stderr) ? File.ReadAllText(stderr) : "(none)")
            + "\nstub calls: " + Stub.Calls.ToString(System.Globalization.CultureInfo.InvariantCulture)
            + ", with tools: " + Stub.AgentBodies.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Reports the v1 sentinel.
    /// </summary>
    public void Finish() => _ = _sentinel.Report();

    /// <summary>
    /// Stops the stub and deletes the home once no launch environment of this rig is in place (waited for up to
    /// <see cref="InProcessLaunch.Drain"/>); one still in place fails the dispose.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        bool ended = await InProcessLaunch.DrainAsync(Home.Root);
        await Stub.DisposeAsync();
        Home.Dispose();
        if (!ended)
        {
            throw new InvalidOperationException("harness guard: a launch of the rig in " + Home.Root + " still had its launch environment in place after "
                + InProcessLaunch.Drain.TotalMinutes.ToString(System.Globalization.CultureInfo.InvariantCulture) + " min");
        }
    }
}
