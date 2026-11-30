using System.Globalization;
using System.Net;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The run hardening of P3-01 (spec 0.4, S2, S4, V1): the opencode runtime version is resolved after the model is
/// picked and before the first side effect. A v2 launch refused by the server checks exits 8 or 9 with no worktree, run
/// dir, status.json, index pointer or ledger line; a broken runtime.json refuses only an opencode run; a claude run
/// never reads it; v1 is untouched by a missing one; a v2 run that passes the checks stops at the "not built yet" stub
/// (exit 2). The server is a fake HTTP handler (Options.ServerHandler) in-process, and a loopback listener for the two
/// launcher processes that show Program's exit codes. runtime.json, the password file and the v2 home live in temp
/// folders of the test. (A class of its own beside RunHardeningTests, whose coupling is at its limit.)
/// </summary>
[Collection("launcher-process-state")]
[UnsupportedOSPlatform("windows")]
public sealed class RunHardeningOpencode2Tests : IDisposable
{
    private const string V2Url = "http://127.0.0.1:4296";
    private const string V2Down = "opencode 2 server at http://127.0.0.1:4296 does not answer; start lean-worker-opencode2.service";
    private const string NotBuiltYet = "the opencode 2 runtime is not built yet (phase 3)";
    private const string Branch = "oc2-wt";
    internal const string PasswordText = "pw-test";

    internal const string OpencodeSuccess = """
        printf '%s\n' '{"type":"text","sessionID":"s1","part":{"messageID":"m1","text":"DONE"}}'
        printf '%s\n' '{"type":"step_finish","sessionID":"s1","part":{"id":"p1","reason":"stop","tokens":{"input":10,"output":5,"reasoning":0,"cache":{"write":0,"read":0}}}}'
        """;

    private readonly TempDirs _dirs = new();
    private readonly string _marker;

    public RunHardeningOpencode2Tests() => _marker = Path.Combine(_dirs.Create("lw-oc2-mark"), "worker-ran");

    public void Dispose() => _dirs.Dispose();

    /// <summary>
    /// The server of a v2 launch: answers every request with <paramref name="status"/> and <paramref name="body"/>
    /// and counts the requests.
    /// </summary>
    internal sealed class InfoHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    internal static InfoHandler Version(string version) => new(HttpStatusCode.OK, "{\"version\":\"" + version + "\"}");

    private static async Task GitAsync(string dir, params string[] args)
    {
        Git.Result result = await Git.RunResultAsync(dir, args) ?? throw new InvalidOperationException("git did not run");
        Assert.True(result.ExitCode is 0, $"git {string.Join(' ', args)} failed: {result.Stderr}");
    }

    /// <summary>
    /// A git repository with one commit, whose .lean-worker folder is the runs root (task and project notes in it).
    /// </summary>
    private async Task<(string Repo, string Root)> NewRepoAsync()
    {
        string repo = _dirs.Create("lw-oc2-repo");
        await GitAsync(repo, "init", "-b", "main");
        await File.WriteAllTextAsync(Path.Combine(repo, "README.md"), "base\n", TestContext.Current.CancellationToken);
        await GitAsync(repo, "add", "--", "README.md");
        await GitAsync(repo, "-c", "user.name=T", "-c", "user.email=t@example.com", "-c", "commit.gpgsign=false", "commit", "-m", "base");
        string root = Path.Combine(repo, ".lean-worker");
        _ = Directory.CreateDirectory(root);
        await File.WriteAllTextAsync(Path.Combine(root, "project.md"), RunAsyncGolden.Notes, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(root, "task.md"), "do nothing", TestContext.Current.CancellationToken);
        return (repo, root);
    }

    /// <summary>
    /// The folders of one v2 launch: a config directory (runtime.json written when <paramref name="runtimeJson"/> is
    /// given, with &lt;HOME&gt; replaced by a v2 home of the test), and a state directory (with the default password
    /// file, mode 600, when <paramref name="password"/>).
    /// </summary>
    private (string Config, string State) Opencode2Files(string? runtimeJson, bool password = true)
    {
        (string config, string state, _) = Opencode2Files(_dirs, runtimeJson, password);
        return (config, state);
    }

    /// <summary>
    /// <see cref="Opencode2Files(string?, bool)"/> in folders of <paramref name="dirs"/>; also returns the v2 home.
    /// </summary>
    internal static (string Config, string State, string Home) Opencode2Files(TempDirs dirs, string? runtimeJson, bool password = true)
    {
        string config = dirs.Create("lw-oc2-config");
        string state = dirs.Create("lw-oc2-state");
        string v2Home = dirs.Create("lw-oc2-home");
        if (runtimeJson is not null)
        {
            File.WriteAllText(Path.Combine(config, RuntimeConfig.FileName), runtimeJson.Replace("<HOME>", v2Home, StringComparison.Ordinal));
        }

        if (password)
        {
            string file = Path.Combine(state, "opencode2", "server.password");
            _ = Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, PasswordText + "\n");
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        return (config, state, v2Home);
    }

    /// <summary>
    /// A runtime.json with an opencode2 block whose home is &lt;HOME&gt; (see <see cref="Opencode2Files(string?, bool)"/>),
    /// with <c>unit</c> and <c>passwordFile</c> when given.
    /// </summary>
    internal static string RuntimeJson(string opencodeDefault = "v1", string address = V2Url, string? unit = null, string? passwordFile = null)
    {
        return "{\"schema\":1,\"opencodeDefault\":\"" + opencodeDefault + "\",\"opencode2\":{\"url\":\"" + address + "\",\"home\":\"<HOME>\""
               + (unit is null ? string.Empty : ",\"unit\":\"" + unit + "\"")
               + (passwordFile is null ? string.Empty : ",\"passwordFile\":\"" + passwordFile + "\"") + "}}";
    }

    /// <summary>
    /// Launches <paramref name="root"/>'s task in-process as a <paramref name="runtime"/> run with the stub worker
    /// <paramref name="script"/>, the config and state directories of <paramref name="folders"/>, then
    /// <paramref name="configure"/> on the options.
    /// </summary>
    internal static async Task<(int Code, string Stdout)> LaunchAsync(string root, string script, (string Config, string State) folders, Action<Options> configure,
        string runtime = "opencode", params (string Name, string? Value)[] environment)
    {
        (int code, string stdout) = await RunAsyncGolden.RunAsync(root, script, o =>
        {
            o.Runtime = runtime;
            o.Mode = runtime is "opencode" ? "auto" : "bare";
            configure(o);
        }, stateDir: folders.State, environment: [(ConfigDir.OverrideVariable, folders.Config), .. environment], stubName: runtime);
        Assert.Contains("run:", stdout, StringComparison.Ordinal);
        return (code, stdout);
    }

    private string Touching(string stream) => "touch '" + _marker + "'\n" + stream;

    /// <summary>
    /// Nothing of a run exists: the worker never ran, the runs root holds only its task and notes (no run dir, no
    /// status.json, no system file, no ledger), and the run index has no pointer.
    /// </summary>
    private void AssertNothingWritten(string root, string state) => AssertNothingWritten(_marker, root, state);

    /// <summary>
    /// <see cref="AssertNothingWritten(string, string)"/> for a worker that touches <paramref name="marker"/>.
    /// </summary>
    internal static void AssertNothingWritten(string marker, string root, string state)
    {
        Assert.False(File.Exists(marker), "the worker ran");
        Assert.Equal(["project.md", "task.md"], Directory.GetFileSystemEntries(root).Select(e => Path.GetFileName(e)).Order(StringComparer.Ordinal), StringComparer.Ordinal);
        Assert.False(File.Exists(Path.Combine(root, "runs.jsonl")), "a ledger line was written");
        Assert.Empty(Directory.GetFiles(root, "status.json", SearchOption.AllDirectories));
        string index = Path.Combine(state, "runs");
        Assert.True(!Directory.Exists(index) || !Directory.EnumerateFileSystemEntries(index).Any(), "an index entry exists in " + index);
    }

    /// <summary>
    /// The worktree the run asked for (<see cref="Branch"/>) was not made: no branch, no second worktree, no
    /// .worktrees folder beside the repository.
    /// </summary>
    private static async Task AssertNoWorktreeAsync(string repo)
    {
        Git.Result branch = await Git.RunResultAsync(repo, "rev-parse", "--verify", "--quiet", "refs/heads/" + Branch) ?? throw new InvalidOperationException("git did not run");
        Assert.NotEqual(0, branch.ExitCode);
        Git.Result list = await Git.RunResultAsync(repo, "worktree", "list", "--porcelain") ?? throw new InvalidOperationException("git did not run");
        _ = Assert.Single(list.Stdout.Split('\n'), l => l.StartsWith("worktree ", StringComparison.Ordinal));
        Assert.False(Directory.Exists(Path.Combine(Path.GetDirectoryName(repo)!, ".worktrees", Path.GetFileName(repo))), "a worktree folder exists");
    }

    private static void Worktree(Options o)
    {
        o.Name = "job";
        o.Worktree = Branch;
        o.WorktreeBase = "HEAD";
    }

    private static string Status(string stdout) => RunAsyncGolden.Summary(RunAsyncGolden.RunDirFrom(stdout))["status"]!.GetValue<string>();

    // ---- exit 8 and 9 before any side effect ----

    [Fact]
    public async Task A_v2_launch_whose_server_refuses_the_password_exits_8_before_any_side_effectAsync()
    {
        (string repo, string root) = await NewRepoAsync();
        (string Config, string State) folders = Opencode2Files(RuntimeJson());
        using InfoHandler server = new(HttpStatusCode.Unauthorized, "{}");

        LaunchRefusedException ex = await Assert.ThrowsAsync<LaunchRefusedException>(async () => await LaunchAsync(root, Touching(OpencodeSuccess), folders, o =>
        {
            Worktree(o);
            o.Opencode = "v2";
            o.ServerHandler = server;
        }));

        Assert.Equal(LaunchRefused.ServerDown, ex.ExitCode);
        Assert.Equal(V2Down, ex.Message);
        Assert.Equal(1, server.Calls);
        AssertNothingWritten(root, folders.State);
        await AssertNoWorktreeAsync(repo);
    }

    [Fact]
    public async Task A_v2_launch_whose_server_does_not_answer_exits_8_before_any_side_effectAsync()
    {
        (string repo, string root) = await NewRepoAsync();
        string port = FreePort();
        (string Config, string State) folders = Opencode2Files(RuntimeJson(address: "http://127.0.0.1:" + port));

        LaunchRefusedException ex = await Assert.ThrowsAsync<LaunchRefusedException>(async () => await LaunchAsync(root, Touching(OpencodeSuccess), folders, o =>
        {
            Worktree(o);
            o.Opencode = "v2";
        }));

        Assert.Equal(LaunchRefused.ServerDown, ex.ExitCode);
        Assert.Equal("opencode 2 server at http://127.0.0.1:" + port + " does not answer; start lean-worker-opencode2.service", ex.Message);
        AssertNothingWritten(root, folders.State);
        await AssertNoWorktreeAsync(repo);
    }

    [Fact]
    public async Task A_v2_launch_without_its_password_file_exits_8_and_never_calls_the_serverAsync()
    {
        string root = _dirs.NewRoot();
        (string Config, string State) folders = Opencode2Files(RuntimeJson(), password: false);
        using InfoHandler server = Version("2.4.2");

        LaunchRefusedException ex = await Assert.ThrowsAsync<LaunchRefusedException>(async () => await LaunchAsync(root, Touching(OpencodeSuccess), folders, o =>
        {
            o.Opencode = "v2";
            o.ServerHandler = server;
        }));

        Assert.Equal(LaunchRefused.ServerDown, ex.ExitCode);
        Assert.StartsWith($"the opencode 2 password file {Path.Combine(folders.State, "opencode2", "server.password")} cannot be used: it does not exist", ex.Message, StringComparison.Ordinal);
        Assert.Equal(0, server.Calls);
        AssertNothingWritten(root, folders.State);
    }

    [Fact]
    public async Task A_v2_launch_whose_server_version_is_not_shipped_exits_9_before_any_side_effectAsync()
    {
        (string repo, string root) = await NewRepoAsync();
        (string Config, string State) folders = Opencode2Files(RuntimeJson());
        using InfoHandler server = Version("2.4.2");

        LaunchRefusedException ex = await Assert.ThrowsAsync<LaunchRefusedException>(async () => await LaunchAsync(root, Touching(OpencodeSuccess), folders, o =>
        {
            Worktree(o);
            o.Opencode = "v2";
            o.ServerHandler = server;
        }));

        Assert.Equal(LaunchRefused.VersionRefused, ex.ExitCode);
        Assert.Equal("opencode 2 server at http://127.0.0.1:4296 runs version 2.4.2, which is not accepted (opencode-versions.json accepts: none yet)", ex.Message);
        AssertNothingWritten(root, folders.State);
        await AssertNoWorktreeAsync(repo);
    }

    [Fact]
    public async Task OpencodeDefault_v2_in_runtime_json_runs_the_checks_without_the_flagAsync()
    {
        string root = _dirs.NewRoot();
        (string Config, string State) folders = Opencode2Files(RuntimeJson(opencodeDefault: "v2"));
        using InfoHandler server = Version("2.4.2");

        LaunchRefusedException ex = await Assert.ThrowsAsync<LaunchRefusedException>(async () =>
            await LaunchAsync(root, Touching(OpencodeSuccess), folders, o => o.ServerHandler = server));

        Assert.Equal(LaunchRefused.VersionRefused, ex.ExitCode);
        Assert.Equal(1, server.Calls);
        AssertNothingWritten(root, folders.State);
    }

    [Fact]
    public async Task The_opencode_flag_v1_wins_over_opencodeDefault_v2Async()
    {
        string root = _dirs.NewRoot();
        (string Config, string State) folders = Opencode2Files(RuntimeJson(opencodeDefault: "v2"));
        using InfoHandler server = Version("2.4.2");

        (int code, string stdout) = await LaunchAsync(root, OpencodeSuccess, folders, o =>
        {
            o.Opencode = "v1";
            o.ServerHandler = server;
        });

        Assert.Equal(0, code);
        Assert.Equal("success", Status(stdout));
        Assert.Equal(0, server.Calls);
    }

    // ---- the stub after the checks ----

    [Fact]
    public async Task A_v2_launch_that_passes_the_checks_stops_at_the_not_built_yet_stub_before_any_side_effectAsync()
    {
        (string repo, string root) = await NewRepoAsync();
        (string config, string state, string home) = Opencode2Files(_dirs, RuntimeJson());
        (string Config, string State) folders = (config, state);
        // V3: the home's global config is valid (update disabled, no plugin).
        string configFolder = Path.Combine(home, ".config", "opencode");
        _ = Directory.CreateDirectory(configFolder);
        await File.WriteAllTextAsync(Path.Combine(configFolder, "opencode.json"), "{\"update\":\"disable\"}\n", TestContext.Current.CancellationToken);
        using InfoHandler server = Version("2.4.2");

        // A LaunchException that is not a refusal: exit 2 (Program).
        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await LaunchAsync(root, Touching(OpencodeSuccess), folders, o =>
        {
            Worktree(o);
            o.Opencode = "v2";
            o.ServerHandler = server;
            o.AcceptedVersions = OpencodeVersions.ForTest(["2.4.2"]);
        }));

        Assert.IsNotType<LaunchRefusedException>(ex);
        Assert.StartsWith(NotBuiltYet, ex.Message, StringComparison.Ordinal);
        Assert.Contains("2.4.2", ex.Message, StringComparison.Ordinal);
        Assert.Equal(1, server.Calls);
        AssertNothingWritten(root, folders.State);
        await AssertNoWorktreeAsync(repo);
    }

    // ---- refusals of a v2 launch with exit 2 ----

    [Fact]
    public async Task A_v2_launch_without_an_opencode2_block_exits_2_and_never_calls_the_serverAsync()
    {
        string root = _dirs.NewRoot();
        (string Config, string State) folders = Opencode2Files("{\"schema\":1}");
        using InfoHandler server = Version("2.4.2");

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await LaunchAsync(root, Touching(OpencodeSuccess), folders, o =>
        {
            o.Opencode = "v2";
            o.ServerHandler = server;
        }));

        Assert.IsNotType<LaunchRefusedException>(ex);
        Assert.Contains("needs the opencode2 block", ex.Message, StringComparison.Ordinal);
        Assert.Equal(0, server.Calls);
        AssertNothingWritten(root, folders.State);
    }

    [Fact]
    public async Task A_v2_launch_without_runtime_json_exits_2_and_never_calls_the_serverAsync()
    {
        string root = _dirs.NewRoot();
        (string Config, string State) folders = Opencode2Files(runtimeJson: null);
        using InfoHandler server = Version("2.4.2");

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await LaunchAsync(root, Touching(OpencodeSuccess), folders, o =>
        {
            o.Opencode = "v2";
            o.ServerHandler = server;
        }));

        Assert.IsNotType<LaunchRefusedException>(ex);
        Assert.Contains("the file does not exist", ex.Message, StringComparison.Ordinal);
        Assert.Equal(0, server.Calls);
        AssertNothingWritten(root, folders.State);
    }

    [Fact]
    public async Task A_v2_home_inside_a_v1_folder_of_the_home_exits_2_and_never_calls_the_serverAsync()
    {
        string root = _dirs.NewRoot();
        string fakeHome = _dirs.Create("lw-oc2-realhome");
        string inside = Path.Combine(fakeHome, ".local", "share", "opencode", "v2");
        (string Config, string State) folders = Opencode2Files(RuntimeJson().Replace("<HOME>", inside, StringComparison.Ordinal));
        using InfoHandler server = Version("2.4.2");

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await LaunchAsync(root, Touching(OpencodeSuccess), folders, o =>
        {
            o.Opencode = "v2";
            o.ServerHandler = server;
        }, environment: [("HOME", fakeHome)]));

        Assert.IsNotType<LaunchRefusedException>(ex);
        Assert.Contains("is or is inside the v1 folder", ex.Message, StringComparison.Ordinal);
        Assert.Equal(0, server.Calls);
        Assert.False(Directory.Exists(Path.Combine(fakeHome, ".local")), "the check created a folder in the home");
        AssertNothingWritten(root, folders.State);
    }

    // ---- runtime.json and the runtimes ----

    [Fact]
    public async Task A_broken_runtime_json_refuses_an_opencode_run_without_the_flag_with_exit_2Async()
    {
        string root = _dirs.NewRoot();
        (string Config, string State) folders = Opencode2Files("{\"schema\":1,\"opencodeDefault\":\"v3\"}");

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await LaunchAsync(root, Touching(OpencodeSuccess), folders, _ => { }));

        Assert.IsNotType<LaunchRefusedException>(ex);
        Assert.StartsWith(Path.Combine(folders.Config, RuntimeConfig.FileName), ex.Message, StringComparison.Ordinal);
        Assert.EndsWith("; pass --opencode v1 to run on opencode 1 meanwhile", ex.Message, StringComparison.Ordinal);
        AssertNothingWritten(root, folders.State);
    }

    /// <summary>
    /// Review m6: a file that is not JSON at all says how to run meanwhile too.
    /// </summary>
    [Fact]
    public async Task A_runtime_json_that_is_not_json_names_the_v1_flag_in_its_refusalAsync()
    {
        string root = _dirs.NewRoot();
        (string Config, string State) folders = Opencode2Files("not json at all");

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await LaunchAsync(root, Touching(OpencodeSuccess), folders, _ => { }));

        Assert.IsNotType<LaunchRefusedException>(ex);
        Assert.Contains(Path.Combine(folders.Config, RuntimeConfig.FileName), ex.Message, StringComparison.Ordinal);
        Assert.EndsWith("; pass --opencode v1 to run on opencode 1 meanwhile", ex.Message, StringComparison.Ordinal);
        AssertNothingWritten(root, folders.State);
    }

    [Fact]
    public async Task A_broken_runtime_json_does_not_touch_an_opencode_run_with_the_flag_v1Async()
    {
        string root = _dirs.NewRoot();
        (string Config, string State) folders = Opencode2Files("not json at all");

        (int code, string stdout) = await LaunchAsync(root, OpencodeSuccess, folders, o => o.Opencode = "v1");

        Assert.Equal(0, code);
        Assert.Equal("success", Status(stdout));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("v1")]
    [InlineData("v2")]
    public async Task A_claude_run_never_reads_runtime_jsonAsync(string? flag)
    {
        string root = _dirs.NewRoot();
        (string Config, string State) folders = Opencode2Files("not json at all");
        using InfoHandler server = Version("2.4.2");

        (int code, string stdout) = await LaunchAsync(root, RunAsyncGolden.SuccessStream, folders, o =>
        {
            o.Opencode = flag;
            o.ServerHandler = server;
        }, runtime: "claude");

        Assert.Equal(0, code);
        JsonObject summary = RunAsyncGolden.Summary(RunAsyncGolden.RunDirFrom(stdout));
        Assert.Equal("success", summary["status"]!.GetValue<string>());
        Assert.Equal(0, server.Calls);
        string[] notes = RunAsyncGolden.Notes_(summary);
        if (flag is null)
        {
            Assert.DoesNotContain(notes, n => n.Contains("--opencode", StringComparison.Ordinal));
        }
        else
        {
            Assert.Contains($"--opencode {flag} ignored: the run's runtime is claude", notes, StringComparer.Ordinal);
        }
    }

    [Fact]
    public async Task A_v1_opencode_run_is_untouched_by_a_missing_runtime_jsonAsync()
    {
        string root = _dirs.NewRoot();
        (string Config, string State) folders = Opencode2Files(runtimeJson: null, password: false);

        (int code, string stdout) = await LaunchAsync(root, OpencodeSuccess, folders, _ => { });

        Assert.Equal(0, code);
        JsonObject summary = RunAsyncGolden.Summary(RunAsyncGolden.RunDirFrom(stdout));
        Assert.Equal("success", summary["status"]!.GetValue<string>());
        Assert.Equal("opencode", summary["runtime"]!.GetValue<string>());
        Assert.DoesNotContain(RunAsyncGolden.Notes_(summary), n => n.Contains("opencode 2", StringComparison.Ordinal) || n.Contains(RuntimeConfig.FileName, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_v1_opencode_run_is_untouched_by_a_runtime_json_whose_default_is_v1Async()
    {
        string root = _dirs.NewRoot();
        (string Config, string State) folders = Opencode2Files(RuntimeJson(), password: false);
        using InfoHandler server = Version("2.4.2");

        (int code, string stdout) = await LaunchAsync(root, OpencodeSuccess, folders, o => o.ServerHandler = server);

        Assert.Equal(0, code);
        Assert.Equal("success", Status(stdout));
        Assert.Equal(0, server.Calls);
    }

    // ---- Program's exit codes, in a launcher process ----

    internal static string FreePort()
    {
        using System.Net.Sockets.TcpListener probe = new(IPAddress.Loopback, 0);
        probe.Start();
        return ((IPEndPoint)probe.LocalEndpoint).Port.ToString(CultureInfo.InvariantCulture);
    }

    private async Task<LauncherProcess.Result> LaunchProcessAsync(string root, (string Config, string State) folders)
    {
        string stub = await LauncherProcess.StubAsync(_dirs, "opencode", "touch '" + _marker + "'\n");
        string cwd = _dirs.Create("lw-oc2-cwd");
        string[] args = ["--task", Path.Combine(root, "task.md"), "--runs-root", root, "--runtime", "opencode", "--model", "anthropic/claude-haiku-4-5", "--opencode", "v2"];
        // Review m7: HOME and the cache in temp folders, the other XDG folders falling back into that HOME, so the
        // launcher process reads neither the real runtime.json nor the real home's v1 folders through them.
        return await LauncherProcess.RunAsync(
            LauncherProcess.StartInfo(args, cwd, folders.State,
                (ConfigDir.OverrideVariable, folders.Config),
                ("HOME", _dirs.Create("lw-oc2-userhome")),
                ("XDG_CACHE_HOME", _dirs.Create("lw-oc2-cache")),
                ("XDG_DATA_HOME", null),
                ("XDG_STATE_HOME", null),
                ("XDG_CONFIG_HOME", null),
                ("PATH", stub + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH")),
                ("ANTHROPIC_API_KEY", "dummy-test-key")),
            TimeSpan.FromSeconds(60));
    }

    /// <summary>
    /// This process's systemd service, when its cgroup (unified hierarchy) ends in a service name runtime.json's
    /// <c>unit</c> accepts; null otherwise. A launcher process has no in-process seam, so its listener check expects
    /// a process inside <c>opencode2.unit</c>: a listener in this process passes when that unit is this process's own.
    /// </summary>
    private static string? OwnServiceUnit()
    {
        string? path = File.ReadLines("/proc/self/cgroup").Select(l => l.Split(':', 3))
            .Where(p => p.Length is 3 && p[0] is "0" && p[1].Length is 0).Select(p => p[2]).FirstOrDefault();
        string? leaf = path?[(path.LastIndexOf('/') + 1)..];
        return leaf is { Length: > 8 and <= 255 } && leaf.EndsWith(".service", StringComparison.Ordinal)
               && leaf.All(c => char.IsAsciiLetterOrDigit(c) || c is '@' or '.' or '_' or '-')
            ? leaf
            : null;
    }

    private static string Seen(LauncherProcess.Result result) =>
        "exit " + result.ExitCode.ToString(CultureInfo.InvariantCulture) + "\nstdout:\n" + result.Stdout + "\nstderr:\n" + result.Stderr;

    [Fact]
    public async Task The_launcher_process_exits_8_with_S4s_text_when_no_server_listensAsync()
    {
        string root = _dirs.NewRoot();
        string port = FreePort();
        (string Config, string State) folders = Opencode2Files(RuntimeJson(address: "http://127.0.0.1:" + port));

        LauncherProcess.Result result = await LaunchProcessAsync(root, folders);

        Assert.True(result.ExitCode is LaunchRefused.ServerDown, Seen(result));
        Assert.Contains("LEAN-WORKER LAUNCH FAILED: opencode 2 server at http://127.0.0.1:" + port + " does not answer; start lean-worker-opencode2.service",
            result.Stdout.Split('\n'), StringComparer.Ordinal);
        Assert.Contains("lean-worker: ", result.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain(PasswordText, result.Stdout + result.Stderr, StringComparison.Ordinal);
        AssertNothingWritten(root, folders.State);
    }

    /// <summary>
    /// The listener is this test process. A launcher process has no in-process seam, so the listener check expects a
    /// process inside runtime.json's unit: the unit is this process's own service (its cgroup), when it runs in one.
    /// Elsewhere the case is skipped;
    /// <see cref="RunHardeningOpencode2ChecksTests.A_v2_launch_whose_verified_listener_runs_an_unlisted_version_exits_9_and_got_the_passwordAsync"/>
    /// proves the same through the seam in-process.
    /// </summary>
    [Fact]
    public async Task The_launcher_process_exits_9_with_V1s_text_for_a_version_the_shipped_list_lacksAsync()
    {
        string? unit = OwnServiceUnit();
        Assert.SkipWhen(unit is null, "this test process is not inside a systemd service, so no unit name matches its listener (the in-process twin covers exit 9)");
        string root = _dirs.NewRoot();
        string port = FreePort();
        (string Config, string State) folders = Opencode2Files(RuntimeJson(address: "http://127.0.0.1:" + port, unit: unit));
        Task<string?> served = ServeInfoOnceAsync("http://127.0.0.1:" + port + "/", "{\"version\":\"2.4.2\"}");

        LauncherProcess.Result result = await LaunchProcessAsync(root, folders);
        string? authorization = await served;

        Assert.True(result.ExitCode is LaunchRefused.VersionRefused, Seen(result));
        Assert.Contains("LEAN-WORKER LAUNCH FAILED: opencode 2 server at http://127.0.0.1:" + port + " runs version 2.4.2, which is not accepted (opencode-versions.json accepts: none yet)",
            result.Stdout.Split('\n'), StringComparer.Ordinal);
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("opencode:" + PasswordText)), authorization);
        Assert.DoesNotContain(PasswordText, result.Stdout + result.Stderr, StringComparison.Ordinal);
        AssertNothingWritten(root, folders.State);
    }

    /// <summary>
    /// Listens on <paramref name="prefix"/> (before the first await, so the caller can start a client at once), answers
    /// one request with 200 and <paramref name="body"/> and returns the request's Authorization header (null when the
    /// path was not /api/info). Fails when no request comes within 60 s.
    /// </summary>
    internal static async Task<string?> ServeInfoOnceAsync(string prefix, string body)
    {
        using HttpListener listener = new();
        listener.Prefixes.Add(prefix);
        listener.Start();
        HttpListenerContext context = await listener.GetContextAsync().WaitAsync(TimeSpan.FromSeconds(60), TimeProvider.System, TestContext.Current.CancellationToken);
        string? authorization = context.Request.Url?.AbsolutePath is "/api/info" ? context.Request.Headers["Authorization"] : null;
        byte[] bytes = Encoding.UTF8.GetBytes(body);
        context.Response.StatusCode = 200;
        context.Response.ContentType = "application/json";
        context.Response.ContentLength64 = bytes.Length;
        await context.Response.OutputStream.WriteAsync(bytes, TestContext.Current.CancellationToken);
        context.Response.Close();
        return authorization;
    }
}
