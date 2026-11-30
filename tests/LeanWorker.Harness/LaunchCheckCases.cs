using System.Globalization;
using System.Net.Sockets;
using System.Runtime.Versioning;
using Xunit;

namespace LeanWorker.Harness;

/// <summary>
/// The launch checks of a v2 run (spec S4, V1; plan P3-01) against the real opencode 2.4.2 server in a temp home:
/// HX-S4-server-down and HX-V1-version-refused. The launcher runs in-process (<see cref="Launcher.RunAsync"/>) with
/// <c>--opencode v2</c>; runtime.json, the password file (the default one under the state directory), the runs root and
/// a stub <c>opencode</c> on PATH (which records that it was started) all live in the case's temp root, reached through
/// LEAN_WORKER_CONFIG_DIR and LEAN_WORKER_STATE_DIR. The process environment is changed for the launch only, so the
/// cases run alone (<see cref="LauncherInProcessDefinition"/>).
/// </summary>
[Collection(LauncherInProcessDefinition.Name)]
[UnsupportedOSPlatform("windows")]
public sealed class LaunchCheckCases : IAsyncDisposable
{
    private const string Unit = "lean-worker-opencode2.service";
    private const string NotBuiltYet = "the opencode 2 runtime is not built yet (phase 3)";

    private readonly V1Sentinel _sentinel = new();
    private readonly HarnessHome _home;
    private readonly StubModel _stub;
    private readonly string _config;
    private readonly string _state;
    private readonly string _runsRoot;
    private readonly string _stubBin;
    private readonly string _marker;
    private readonly string _userHome;
    private readonly string _cache;
    private OpencodeServer? _server;

    /// <summary>
    /// A fresh temp home whose config points at a fresh stub model, and the launcher's folders in its root.
    /// </summary>
    public LaunchCheckCases()
    {
        _home = HarnessHome.Create();
        _stub = StubModel.Start();
        _home.WriteConfig(_stub.BaseUrl);
        _config = Directory.CreateDirectory(Path.Combine(_home.Root, "lw-config")).FullName;
        _state = Directory.CreateDirectory(Path.Combine(_home.Root, "lw-state")).FullName;
        _runsRoot = Directory.CreateDirectory(Path.Combine(_home.Root, "lw-runs")).FullName;
        _stubBin = Directory.CreateDirectory(Path.Combine(_home.Root, "lw-bin")).FullName;
        _userHome = Directory.CreateDirectory(Path.Combine(_home.Root, "lw-user-home")).FullName;
        _cache = Directory.CreateDirectory(Path.Combine(_home.Root, "lw-cache")).FullName;
        _marker = Path.Combine(_home.Root, "opencode-started");
        File.WriteAllText(Path.Combine(_runsRoot, "project.md"), "notes");
        File.WriteAllText(Path.Combine(_runsRoot, "task.md"), "do nothing");
        string stub = Path.Combine(_stubBin, "opencode");
        File.WriteAllText(stub, "#!/bin/sh\nprintf '%s\\n' \"$*\" >> '" + _marker + "'\nexit 1\n");
        File.SetUnixFileMode(stub, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    /// <summary>
    /// Spec S4: with no server listening at runtime.json's URL the launch exits 8 with S4's exact text, starts nothing
    /// (no opencode process, so no <c>--standalone</c>, and no server on the port) and writes no run; with the 2.4.2
    /// server running and a wrong password in the password file it exits 8 as well.
    /// </summary>
    [Fact]
    public async Task HX_S4_server_downAsync()
    {
        int port = FreePort();
        string url = "http://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture);
        WriteRuntime(url);
        WritePassword(_home.Password);

        LaunchRefusedException down = await RefusedAsync();

        Assert.Equal(LaunchRefused.ServerDown, down.ExitCode);
        Assert.Equal("opencode 2 server at " + url + " does not answer; start " + Unit, down.Message);
        AssertNothingStarted(port);

        OpencodeServer server = await StartServerAsync();
        WriteRuntime(server.Url.ToString());
        WritePassword(_home.Password + "-wrong");

        LaunchRefusedException refused = await RefusedAsync();

        Assert.Equal(LaunchRefused.ServerDown, refused.ExitCode);
        Assert.Equal("opencode 2 server at " + ServerProbe.Shown(server.Url) + " does not answer; start " + Unit, refused.Message);
        Assert.Contains("refused the password (HTTP 401)", refused.Detail, StringComparison.Ordinal);
        Assert.False(server.HasExited, "the server stopped:\n" + server.Output);
        AssertNoRun();

        await FinishAsync();
    }

    /// <summary>
    /// Spec V1: the running 2.4.2 server with the right password: the shipped (empty) list refuses it with exit 9 and
    /// V1's exact text; a list given in-process that holds 2.4.2 lets the check pass, and the run stops at the "not
    /// built yet" stub (exit 2), still before anything is written or started.
    /// </summary>
    [Fact]
    public async Task HX_V1_version_refusedAsync()
    {
        OpencodeServer server = await StartServerAsync();
        WriteRuntime(server.Url.ToString());
        WritePassword(_home.Password);
        string shown = ServerProbe.Shown(server.Url);

        LaunchRefusedException refused = await RefusedAsync();

        Assert.Equal(LaunchRefused.VersionRefused, refused.ExitCode);
        Assert.Equal("opencode 2 server at " + shown + " runs version " + OpencodeBinary.Version + ", which is not accepted (opencode-versions.json accepts: none yet)", refused.Message);
        AssertNoRun();

        // P3-02 (V3): a passing launch needs a global config of the allowed keys only; the stub provider block the server
        // started with is not one of them (the server has read it already). If the server's own writes into the home
        // (.cache, .local) are refused by an allow-list, the launch below fails with that entry named: a production
        // finding, not a case to bend.
        await File.WriteAllTextAsync(_home.ConfigFile, "{\"update\":\"disable\"}\n", TestContext.Current.CancellationToken);
        LaunchException passed = await Assert.ThrowsAsync<LaunchException>(async () => await LaunchAsync(OpencodeVersions.ForTest([OpencodeBinary.Version])));

        Assert.IsNotType<LaunchRefusedException>(passed);
        Assert.StartsWith(NotBuiltYet, passed.Message, StringComparison.Ordinal);
        Assert.Contains(OpencodeBinary.Version, passed.Message, StringComparison.Ordinal);
        Assert.False(server.HasExited, "the server stopped:\n" + server.Output);
        AssertNoRun();

        await FinishAsync();
    }

    /// <summary>
    /// Stops what the case started: the server is killed with its tree when the case failed, else stopped.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (_server is not null)
        {
            await _server.DisposeAsync();
        }

        await _stub.DisposeAsync();
        _home.Dispose();
    }

    private static int FreePort() => LoopbackPort.Free();

    private void WriteRuntime(string url)
    {
        string json = "{\"schema\":1,\"opencodeDefault\":\"v1\",\"opencode2\":{\"url\":\"" + url.TrimEnd('/') + "\",\"home\":\"" + _home.Home + "\"}}";
        File.WriteAllText(Path.Combine(_config, RuntimeConfig.FileName), json);
    }

    /// <summary>
    /// The default password file, <c>&lt;state&gt;/opencode2/server.password</c>, mode 600.
    /// </summary>
    private void WritePassword(string password)
    {
        string file = Path.Combine(_state, "opencode2", "server.password");
        _ = Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, password + "\n");
        File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    /// <summary>
    /// One launch with the shipped list of accepted versions, which must be refused (exit 8 or 9).
    /// </summary>
    private async Task<LaunchRefusedException> RefusedAsync()
    {
        LaunchRefusedException ex = await Assert.ThrowsAsync<LaunchRefusedException>(async () => await LaunchAsync(accepted: null));
        Assert.DoesNotContain(_home.Password, ex.Message + ex.Detail, StringComparison.Ordinal);
        return ex;
    }

    /// <summary>
    /// One in-process launch of the case's task as an opencode run with <c>--opencode v2</c>; the process environment
    /// (config and state directories, PATH with the stub first) and the working directory are set for the call only.
    /// </summary>
    private async Task<int> LaunchAsync(OpencodeVersions? accepted)
    {
        Dictionary<string, string?> old = new(StringComparer.Ordinal);
        // Review m7: HOME and the cache in the case's root too (beside the v2 home, never containing it), the other XDG
        // folders falling back into that HOME, so the launch reads neither the real runtime.json nor the real home's v1
        // folders through them.
        (string Name, string? Value)[] vars =
        [
            (ConfigDir.OverrideVariable, _config),
            (StatusIndex.StateDirVariable, _state),
            ("HOME", _userHome),
            ("XDG_CACHE_HOME", _cache),
            ("XDG_DATA_HOME", null),
            ("XDG_STATE_HOME", null),
            ("XDG_CONFIG_HOME", null),
            ("PATH", _stubBin + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH")),
            ("ANTHROPIC_API_KEY", "dummy-test-key"),
        ];
        string oldCwd = Directory.GetCurrentDirectory();
        try
        {
            foreach ((string name, string? value) in vars)
            {
                old[name] = Environment.GetEnvironmentVariable(name);
                Environment.SetEnvironmentVariable(name, value);
            }

            Directory.SetCurrentDirectory(_home.Work);
            Options o = Options.Parse(["--task", Path.Combine(_runsRoot, "task.md"), "--runs-root", _runsRoot, "--runtime", "opencode",
                "--model", "anthropic/claude-haiku-4-5", "--name", "hx-launch", "--opencode", "v2",
            ]);
            o.AcceptedVersions = accepted;
            // The harness's server is no systemd unit: the listener check expects its process instead (review M2).
            o.ServerListener = _server is null ? null : ListenerIdentity.Process(_server.ProcessId);
            return await Launcher.RunAsync(o);
        }
        finally
        {
            Directory.SetCurrentDirectory(oldCwd);
            foreach ((string name, string? value) in old)
            {
                Environment.SetEnvironmentVariable(name, value);
            }
        }
    }

    /// <summary>
    /// No opencode process was started (the stub never ran, so no <c>--standalone</c> either), nothing listens on the
    /// configured port, and no run was written.
    /// </summary>
    private void AssertNothingStarted(int port)
    {
        Assert.False(File.Exists(_marker), "the launcher started opencode: " + (File.Exists(_marker) ? File.ReadAllText(_marker) : string.Empty));
        using TcpClient client = new();
        _ = Assert.ThrowsAny<SocketException>(() => client.Connect("127.0.0.1", port));
        AssertNoRun();
    }

    /// <summary>
    /// The runs root holds only its task and notes (no run dir, no ledger), the run index has no pointer, and the stub
    /// opencode never ran.
    /// </summary>
    private void AssertNoRun()
    {
        Assert.False(File.Exists(_marker), "the launcher started opencode: " + (File.Exists(_marker) ? File.ReadAllText(_marker) : string.Empty));
        Assert.Equal(["project.md", "task.md"], Directory.GetFileSystemEntries(_runsRoot).Select(e => Path.GetFileName(e)).Order(StringComparer.Ordinal), StringComparer.Ordinal);
        string index = Path.Combine(_state, "runs");
        Assert.True(!Directory.Exists(index) || !Directory.EnumerateFileSystemEntries(index).Any(), "an index entry exists in " + index);
    }

    private async Task<OpencodeServer> StartServerAsync()
    {
        string binary = OpencodeBinary.Require(OpencodeBinary.Version);
        _server = OpencodeServer.Start(_home, binary);
        await _server.WaitUntilAnsweringAsync(TestContext.Current.CancellationToken);
        return _server;
    }

    private async Task FinishAsync()
    {
        if (_server is not null)
        {
            await _server.StopAsync(TestContext.Current.CancellationToken);
        }

        _ = _sentinel.Report();
    }
}
