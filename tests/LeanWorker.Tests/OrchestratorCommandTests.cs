using System.Net;
using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// <c>LeanWorker opencode2 orchestrator</c> (spec I2, I3, I6, plan G6, G7) in-process through its Host seam: the checks
/// of a v2 launch (<see cref="Opencode2Runtime.ConnectAsync"/> against <see cref="FakeV2Server"/>, a v2 home, a
/// password file and runtime.json in temp folders) come first with their exit codes; I3 refuses a track a live
/// orchestrator session holds; the session is created with role orchestrator, generation 1, the handoff and the git
/// root, and its id and the TUI line are printed. R1 (P3-12, review M1): lean-worker-reload must be listed active at the
/// default location and at the git root before the create (else exit 2, no session), and at the git root again after
/// it (else the new session is archived, exit 2). The repositories are temp git repositories (a main one and a linked
/// worktree). Nothing reads the real home, config or state.
/// </summary>
[UnsupportedOSPlatform("windows")]
public sealed class OrchestratorCommandTests : IDisposable
{
    private const string PasswordText = "pw-orchestrator-secret-91c";
    private const string RepoName = "main-repo";

    private static readonly DateTimeOffset _now = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);

    private readonly TempDirs _dirs = new();
    private readonly FakeV2Server _server = new();
    private readonly string _base;
    private readonly string _realHome;
    private readonly string _home;
    private readonly string _passwordFile;
    private readonly string _state;
    private readonly FakeProcRoot _proc = new();

    /// <summary>
    /// The accepted list of every run (the launch checks' and <see cref="OrchestratorCommand.Host.Versions"/>): 2.4.2
    /// pinning the plugins the home holds (<see cref="WriteHome"/>).
    /// </summary>
    private OpencodeVersions _versions = OpencodeVersions.ForTest(["2.4.2"]);

    public OrchestratorCommandTests()
    {
        _base = ResolvedPath.Of(_dirs.Create("lw-orch"));
        _state = Path.Combine(_base, "lw-state");
        _realHome = Directory.CreateDirectory(Path.Combine(_base, "realhome")).FullName;
        _home = Path.Combine(_base, "v2");
        // P3-12 (spec R1): the 2.4.2 entry pins both plugins with their real folder hashes, both folders are installed and
        // listed in the global config (V3 passes), and the fake server lists both active.
        WriteHome(V2WorkerChecks.GuardName, V2WorkerChecks.ReloadName);
        _server.Plugins = _ => V2Fixture.Listed(_home, (V2WorkerChecks.GuardName, "active"), (V2WorkerChecks.ReloadName, "active"));
        _passwordFile = Path.Combine(_base, "state", "opencode2", "server.password");
        _ = Directory.CreateDirectory(Path.GetDirectoryName(_passwordFile)!);
        File.WriteAllText(_passwordFile, PasswordText + "\n");
        File.SetUnixFileMode(_passwordFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    /// <summary>
    /// The v2 home with exactly the shipped plugin folders <paramref name="names"/> installed, listed in its global config
    /// and pinned by <see cref="_versions"/> with their real hashes (<see cref="V2Fixture.PinnedHome"/>).
    /// </summary>
    private void WriteHome(params string[] names) => _versions = V2Fixture.PinnedHome(_home, names);

    public void Dispose()
    {
        _server.Dispose();
        _proc.Dispose();
        _dirs.Dispose();
    }

    private RuntimeConfig Config
    {
        get
        {
            string json = "{\"schema\":1,\"opencodeDefault\":\"v1\",\"opencode2\":{\"url\":\"" + FakeV2Server.Url + "\",\"home\":\"" + _home + "\",\"passwordFile\":\"" + _passwordFile + "\"}}";
            return RuntimeConfig.Parse(json, Path.Combine(_base, RuntimeConfig.FileName), _ => null, _realHome);
        }
    }

    private IReadOnlyList<string> V1Folders => [.. V2Home.V1Folders.Select(f => Path.Combine(_realHome, f))];

    /// <summary>
    /// The host of a run in <paramref name="cwd"/>: the real checks of a v2 launch against the fake server, 2.4.2
    /// accepted (pinning the home's plugins, the same list as <see cref="OrchestratorCommand.Host.Versions"/>), the fixed
    /// clock, a temp state directory for the Claude records (T5) and a fake /proc.
    /// </summary>
    private OrchestratorCommand.Host Host(string cwd)
    {
        OpencodeVersions versions = _versions;
        return new(cwd, async token => await Opencode2Runtime.ConnectAsync(Config, V1Folders, versions, _server, listener: null, token),
            new FakeClock(_now))
        {
            StateRoot = _state,
            Proc = _proc.Fs,
            Versions = versions,
        };
    }

    private async Task<(int Code, string Stdout, string Stderr)> RunAsync(string cwd, params string[] args)
    {
        await using StringWriter output = new();
        await using StringWriter error = new();
        int code = await OrchestratorCommand.RunAsync(args, output, error, Host(cwd));
        string all = output + "\n" + error;
        Assert.DoesNotContain(PasswordText, all, StringComparison.Ordinal);
        return (code, output.ToString(), error.ToString());
    }

    private static async Task GitAsync(string dir, params string[] args)
    {
        Git.Result result = await Git.RunResultAsync(dir, args) ?? throw new InvalidOperationException("git did not run");
        Assert.True(result.ExitCode is 0, $"git {string.Join(' ', args)} failed: {result.Stderr}");
    }

    /// <summary>
    /// A git repository <see cref="RepoName"/> with one commit, a sub folder, and a linked worktree beside it.
    /// </summary>
    private async Task<(string Main, string Linked)> NewRepoAsync()
    {
        string main = Directory.CreateDirectory(Path.Combine(_base, RepoName)).FullName;
        string linked = Path.Combine(_base, "elsewhere-linked");
        await GitAsync(main, "init", "-q", "-b", "main");
        await GitAsync(main, "-c", "user.name=T", "-c", "user.email=t@example.com", "-c", "commit.gpgsign=false", "commit", "-q", "--allow-empty", "-m", "base");
        await GitAsync(main, "worktree", "add", "-q", "--detach", linked);
        _ = Directory.CreateDirectory(Path.Combine(main, "sub"));
        // #490: each git root has a default opencode profile, so a start without --model resolves.
        V2Fixture.StageProfiles(main);
        V2Fixture.StageProfiles(linked);
        return (main, linked);
    }

    private static async Task<string> ToplevelAsync(string dir) =>
        Path.GetFullPath((await Git.RunAsync(dir, "rev-parse", "--show-toplevel"))!.Trim());

    private JsonObject CreateBody() => JsonNode.Parse(Assert.Single(_server.Creates).Body!)!.AsObject();

    private void AssertNoSessionCall() => Assert.Empty(_server.SessionCalls);

    // ---- I2: the default track

    [Fact]
    public async Task The_default_track_is_the_main_worktrees_name_from_the_main_a_sub_folder_and_a_linked_worktreeAsync()
    {
        (string main, string linked) = await NewRepoAsync();

        Assert.Equal(RepoName, await OrchestratorCommand.DefaultTrackAsync(main));
        Assert.Equal(RepoName, await OrchestratorCommand.DefaultTrackAsync(Path.Combine(main, "sub")));
        Assert.Equal(RepoName, await OrchestratorCommand.DefaultTrackAsync(linked));
    }

    [Fact]
    public async Task Outside_a_repository_there_is_no_default_trackAsync()
    {
        string outside = _dirs.Create("lw-orch-outside");

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await OrchestratorCommand.DefaultTrackAsync(outside));

        Assert.EndsWith("is not inside a git repository, so it has no default track (I2); pass --track <repo>[/<name>]", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_repository_name_that_is_not_a_track_needs_the_track_optionAsync()
    {
        string bad = Directory.CreateDirectory(Path.Combine(_base, "bad name")).FullName;
        await GitAsync(bad, "init", "-q", "-b", "main");

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await OrchestratorCommand.DefaultTrackAsync(bad));

        Assert.Equal("the repository name \"bad name\" is not a track name (I1); pass --track <repo>[/<name>]", ex.Message);
    }

    // ---- the session

    [Fact]
    public async Task It_creates_an_orchestrator_session_in_the_git_root_and_prints_its_id_and_the_tui_lineAsync()
    {
        (string main, _) = await NewRepoAsync();
        string root = await ToplevelAsync(main);

        (int code, string stdout, string stderr) = await RunAsync(Path.Combine(main, "sub"));

        Assert.True(code is 0, stderr);
        JsonObject body = CreateBody();
        Assert.Equal(["id", "metadata", "location", "model"], body.Select(kv => kv.Key), StringComparer.Ordinal);
        JsonObject meta = body["metadata"]!.AsObject();
        Assert.Equal(["track", "role", "run", "owner", "generation", "handoff"], meta.Select(kv => kv.Key), StringComparer.Ordinal);
        Assert.Equal(RepoName, meta["track"]!.GetValue<string>());
        Assert.Equal("orchestrator", meta["role"]!.GetValue<string>());
        Assert.Equal(RepoName, meta["owner"]!.GetValue<string>());
        Assert.Equal(1, meta["generation"]!.GetValue<int>());
        Assert.Equal(Path.Combine(root, ".lean-worker", "handoff.md"), meta["handoff"]!.GetValue<string>());
        string run = meta["run"]!.GetValue<string>();
        Assert.Matches("^20261130-120000-orchestrator-[0-9a-f]{8}$", run);
        string id = SessionMeta.SessionId(RepoName, run);
        Assert.Equal(id, body["id"]!.GetValue<string>());
        Assert.Equal(root, body["location"]!["directory"]!.GetValue<string>());
        Assert.False(_server.Creates[0].DirectoryHeader);
        string atRoot = "GET " + PluginsAt(root);
        // #228: the track listed again after the create and the check after it; #490: then the model switch (last).
        const string list = "GET /api/session?parentID=null&archived=false&limit=50";
        Assert.Equal(["GET /api/info", "GET /api/plugin", atRoot, list, "POST /api/session", "GET /api/session/" + id, atRoot, list, "POST /api/session/" + id + "/model"],
            _server.Requests.Select(r => r.Method + " " + r.PathAndQuery), StringComparer.Ordinal);
        string[] lines = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length);
        Assert.Equal($"opencode2 orchestrator: session {id} (track {RepoName}, generation 1, handoff {Path.Combine(root, ".lean-worker", "handoff.md")}, directory {root})", lines[0]);
        Assert.Equal($"{_home}/bin/opencode --server {FakeV2Server.Url} -s {id}", lines[1]);
        Assert.Empty(stderr);
    }

    [Fact]
    public async Task From_a_linked_worktree_the_track_is_the_repositorys_and_the_location_the_worktrees_rootAsync()
    {
        (_, string linked) = await NewRepoAsync();

        string root = await ToplevelAsync(linked);

        (int code, _, string stderr) = await RunAsync(linked);

        Assert.True(code is 0, stderr);
        JsonObject body = CreateBody();
        Assert.Equal(RepoName, body["metadata"]!["track"]!.GetValue<string>());
        Assert.Equal(root, body["location"]!["directory"]!.GetValue<string>());
        Assert.Equal(Path.Combine(root, ".lean-worker", "handoff.md"), body["metadata"]!["handoff"]!.GetValue<string>());
    }

    [Fact]
    public async Task The_track_and_handoff_options_are_used_a_relative_handoff_from_the_working_directoryAsync()
    {
        (string main, _) = await NewRepoAsync();
        string cwd = Path.Combine(main, "sub");

        (int code, string stdout, string stderr) = await RunAsync(cwd, "--track", RepoName + "/feature", "--handoff", "notes/h.md");

        Assert.True(code is 0, stderr);
        JsonObject meta = CreateBody()["metadata"]!.AsObject();
        Assert.Equal(RepoName + "/feature", meta["track"]!.GetValue<string>());
        Assert.Equal(RepoName + "/feature", meta["owner"]!.GetValue<string>());
        Assert.Equal(Path.Combine(cwd, "notes", "h.md"), meta["handoff"]!.GetValue<string>());
        Assert.Contains("(track " + RepoName + "/feature, generation 1", stdout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_dispatch_of_opencode2_runs_the_command_with_its_hostAsync()
    {
        (string main, _) = await NewRepoAsync();
        await using StringWriter output = new();
        await using StringWriter error = new();

        int code = await Opencode2Command.RunAsync(["orchestrator", "--track", "other"], output, error, orchestrator: Host(main));

        Assert.True(code is 0, error.ToString());
        Assert.Equal("other", CreateBody()["metadata"]!["track"]!.GetValue<string>());
    }

    // ---- usage errors

    [Theory]
    [InlineData("--track", "a/b/c")]
    [InlineData("--track", "")]
    [InlineData("--handoff")]
    [InlineData("--other", "x")]
    [InlineData("--track", "a", "--track", "b")]
    public async Task A_bad_argument_is_exit_2_before_the_server_is_askedAsync(params string[] args)
    {
        (string main, _) = await NewRepoAsync();

        (int code, string stdout, string stderr) = await RunAsync(main, args);

        Assert.Equal(2, code);
        Assert.Empty(stdout);
        Assert.StartsWith("lean-worker opencode2 orchestrator: ", stderr, StringComparison.Ordinal);
        Assert.Empty(_server.Requests);
    }

    [Fact]
    public async Task Outside_a_repository_it_is_exit_2_before_the_server_is_askedAsync()
    {
        (int code, _, string stderr) = await RunAsync(_dirs.Create("lw-orch-nogit"), "--track", "repo");

        Assert.Equal(2, code);
        Assert.Contains("is not inside a git repository; an orchestrator session is placed in its git root", stderr, StringComparison.Ordinal);
        Assert.Empty(_server.Requests);
    }

    // ---- S4, V1, V3 first

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task A_server_that_refuses_the_password_is_exit_8_and_no_session_callAsync(HttpStatusCode status)
    {
        (string main, _) = await NewRepoAsync();
        _server.Before = (_, _) => Task.FromResult<HttpResponseMessage?>(FakeV2Server.Answer(status, "{}"));

        (int code, string stdout, string stderr) = await RunAsync(main);

        Assert.Equal(LaunchRefused.ServerDown, code);
        Assert.Empty(stdout);
        Assert.StartsWith("lean-worker opencode2 orchestrator: opencode 2 server at " + FakeV2Server.Url + " does not answer", stderr, StringComparison.Ordinal);
        Assert.Contains("lean-worker: ", stderr, StringComparison.Ordinal);
        AssertNoSessionCall();
    }

    [Fact]
    public async Task A_missing_password_file_is_exit_8_and_never_calls_the_serverAsync()
    {
        (string main, _) = await NewRepoAsync();
        File.Delete(_passwordFile);

        (int code, _, _) = await RunAsync(main);

        Assert.Equal(LaunchRefused.ServerDown, code);
        Assert.Empty(_server.Requests);
    }

    [Fact]
    public async Task A_version_that_is_not_accepted_is_exit_9_and_no_session_callAsync()
    {
        (string main, _) = await NewRepoAsync();
        _server.Version = "2.9.9";

        (int code, _, string stderr) = await RunAsync(main);

        Assert.Equal(LaunchRefused.VersionRefused, code);
        Assert.Contains("runs version 2.9.9, which is not accepted", stderr, StringComparison.Ordinal);
        AssertNoSessionCall();
    }

    [Fact]
    public async Task A_home_that_fails_V3_is_exit_2_and_no_session_callAsync()
    {
        (string main, _) = await NewRepoAsync();
        File.Delete(Path.Combine(_home, ".config", "opencode", "opencode.json"));

        (int code, _, string stderr) = await RunAsync(main);

        Assert.Equal(2, code);
        Assert.Contains("(V3)", stderr, StringComparison.Ordinal);
        AssertNoSessionCall();
    }

    // ---- R1 (P3-12): the reload plugin pinned and active

    [Fact]
    public async Task A_version_entry_without_lean_worker_reload_is_exit_2_before_any_session_callAsync()
    {
        (string main, _) = await NewRepoAsync();
        WriteHome(V2WorkerChecks.GuardName);
        _server.Plugins = _ => V2Fixture.Listed(_home, (V2WorkerChecks.GuardName, "active"));

        (int code, string stdout, string stderr) = await RunAsync(main);

        Assert.Equal(2, code);
        Assert.Empty(stdout);
        Assert.Contains("opencode-versions.json does not pin lean-worker-reload for version 2.4.2: without it no orchestrator session would be checked against its context line", stderr, StringComparison.Ordinal);
        Assert.Contains("so no opencode 2 orchestrator starts", stderr, StringComparison.Ordinal);
        AssertNoSessionCall();
        Assert.DoesNotContain(_server.Requests, r => r.PathAndQuery.StartsWith("/api/plugin", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_server_version_with_no_entry_in_the_host_list_is_exit_2Async()
    {
        (string main, _) = await NewRepoAsync();
        await using StringWriter output = new();
        await using StringWriter error = new();
        OpencodeVersions other = OpencodeVersions.ForTest(["2.4.1"]);

        int code = await OrchestratorCommand.RunAsync([], output, error, Host(main) with { Versions = other });

        Assert.Equal(2, code);
        Assert.Contains("opencode-versions.json has no entry for the accepted version 2.4.2", error.ToString(), StringComparison.Ordinal);
        AssertNoSessionCall();
    }

    [Theory]
    [InlineData("failed", "the pinned plugin lean-worker-reload is listed by the opencode 2 server with state failed, not active")]
    [InlineData("loading", "the pinned plugin lean-worker-reload is listed by the opencode 2 server with state loading, not active")]
    [InlineData("absent", "the opencode 2 server does not list lean-worker-reload as an active plugin (GET /api/plugin), so no orchestrator session would be checked against its context line")]
    public async Task A_pinned_reload_plugin_the_server_does_not_list_active_is_exit_2_before_any_session_callAsync(string state, string expected)
    {
        (string main, _) = await NewRepoAsync();
        _server.Plugins = _ => state is "absent"
            ? V2Fixture.Listed(_home, (V2WorkerChecks.GuardName, "active"))
            : V2Fixture.Listed(_home, (V2WorkerChecks.GuardName, "active"), (V2WorkerChecks.ReloadName, state));

        (int code, string stdout, string stderr) = await RunAsync(main);

        Assert.Equal(2, code);
        Assert.Empty(stdout);
        Assert.Contains(expected, stderr, StringComparison.Ordinal);
        AssertNoSessionCall();
        _ = Assert.Single(_server.Requests, r => r.PathAndQuery is "/api/plugin");
    }

    [Fact]
    public async Task The_reload_plugin_listed_active_alone_passes_its_checkAsync()
    {
        (string main, _) = await NewRepoAsync();
        _server.Plugins = _ => V2Fixture.Listed(_home, (V2WorkerChecks.ReloadName, "active"));

        (int code, _, string stderr) = await RunAsync(main);

        Assert.True(code is 0, stderr);
        _ = Assert.Single(_server.Creates);
    }

    [Fact]
    public async Task An_unpinned_local_plugin_beside_the_reload_plugin_is_exit_2Async()
    {
        (string main, _) = await NewRepoAsync();
        _server.Plugins = _ =>
        {
            JsonArray list = V2Fixture.Listed(_home, (V2WorkerChecks.GuardName, "active"), (V2WorkerChecks.ReloadName, "active"));
            list.Add(new JsonObject { ["source"] = new JsonObject { ["type"] = "local", ["path"] = Path.Combine(_base, "elsewhere") }, ["state"] = new JsonObject { ["status"] = "active" } });
            return list;
        };

        (int code, _, string stderr) = await RunAsync(main);

        Assert.Equal(2, code);
        Assert.Contains("which is not a pinned plugin folder of version 2.4.2 (D16)", stderr, StringComparison.Ordinal);
        AssertNoSessionCall();
    }

    // ---- R1 at the git root (P3-12 review M1): before and after the create

    /// <summary>
    /// The path and query of <c>GET /api/plugin</c> for the location <paramref name="directory"/>.
    /// </summary>
    private static string PluginsAt(string directory) => "/api/plugin?" + Uri.EscapeDataString("location[directory]") + "=" + Uri.EscapeDataString(directory);

    private JsonArray BothActive() => V2Fixture.Listed(_home, (V2WorkerChecks.GuardName, "active"), (V2WorkerChecks.ReloadName, "active"));

    /// <summary>
    /// The plugin list at the git root <paramref name="root"/> without a usable lean-worker-reload: not listed, listed
    /// failed, or listed active from the project's own plugin folder (not pinned).
    /// </summary>
    private JsonArray WithoutReload(string how, string root)
    {
        return how switch
        {
            "missing" => V2Fixture.Listed(_home, (V2WorkerChecks.GuardName, "active")),
            "failed" => V2Fixture.Listed(_home, (V2WorkerChecks.GuardName, "active"), (V2WorkerChecks.ReloadName, "failed")),
            _ => ProjectReload(root),
        };
    }

    /// <summary>
    /// The guard active, and lean-worker-reload listed active from the project's own plugin folder under
    /// <paramref name="root"/> (not a pinned folder).
    /// </summary>
    private JsonArray ProjectReload(string root)
    {
        JsonArray list = V2Fixture.Listed(_home, (V2WorkerChecks.GuardName, "active"));
        list.Add(new JsonObject
        {
            ["name"] = V2WorkerChecks.ReloadName,
            ["source"] = new JsonObject { ["type"] = "local", ["path"] = Path.Combine(root, ".opencode", "plugins", V2WorkerChecks.ReloadName) },
            ["state"] = new JsonObject { ["status"] = "active" },
        });
        return list;
    }

    private string[] PluginReads() =>
        [.. _server.Requests.Where(r => r.PathAndQuery.StartsWith("/api/plugin", StringComparison.Ordinal)).Select(r => r.PathAndQuery)];

    [Theory]
    [InlineData("missing", "the opencode 2 server does not list lean-worker-reload as an active plugin")]
    [InlineData("failed", "the pinned plugin lean-worker-reload is listed by the opencode 2 server with state failed, not active")]
    [InlineData("unpinned", "which is not a pinned plugin folder of version 2.4.2 (D16)")]
    public async Task A_reload_plugin_missing_unpinned_or_not_active_at_the_git_root_is_exit_2_and_no_session_is_createdAsync(string how, string expected)
    {
        (string main, _) = await NewRepoAsync();
        string root = await ToplevelAsync(main);
        _server.Plugins = directory => directory is null ? BothActive() : WithoutReload(how, root);

        (int code, string stdout, string stderr) = await RunAsync(Path.Combine(main, "sub"));

        Assert.Equal(2, code);
        Assert.Empty(stdout);
        Assert.StartsWith("lean-worker opencode2 orchestrator: ", stderr, StringComparison.Ordinal);
        Assert.Contains(expected, stderr, StringComparison.Ordinal);
        AssertNoSessionCall();
        Assert.Equal(["/api/plugin", PluginsAt(root)], PluginReads(), StringComparer.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_reload_plugin_gone_at_the_git_root_after_the_create_archives_the_new_session_and_is_exit_2Async(bool archiveAnswers)
    {
        (string main, _) = await NewRepoAsync();
        string root = await ToplevelAsync(main);
        int readsAtRoot = 0;
        _server.Plugins = directory => directory is not null && ++readsAtRoot > 1 ? WithoutReload("missing", root) : BothActive();
        _server.AnswersPatch = archiveAnswers;

        (int code, string stdout, string stderr) = await RunAsync(main);

        Assert.Equal(2, code);
        Assert.Empty(stdout);
        string id = CreateBody()["id"]!.GetValue<string>();
        // #285: an answered archive is read back (GET of the session); a refused one (404) is not.
        string[] expected = ["GET /api/info", "GET /api/plugin", "GET " + PluginsAt(root), "GET /api/session?parentID=null&archived=false&limit=50", "POST /api/session", "GET /api/session/" + id, "GET " + PluginsAt(root), "PATCH /api/session/" + id];
        string[] calls = archiveAnswers ? [.. expected, "GET /api/session/" + id] : expected;
        Assert.Equal(calls,
            _server.Requests.Select(r => r.Method + " " + r.PathAndQuery), StringComparer.Ordinal);
        string patch = Assert.Single(_server.Requests, r => r.Method is "PATCH").Body!;
        Assert.True(JsonNode.DeepEquals(new JsonObject { ["archived"] = true }, JsonNode.Parse(patch)), patch);
        Assert.Equal(archiveAnswers, _server.Find(id)!["time"]!["archived"] is not null);
        Assert.Contains("the opencode 2 server does not list lean-worker-reload as an active plugin", stderr, StringComparison.Ordinal);
        Assert.Contains($"the new orchestrator session {id} " + (archiveAnswers ? "is archived" : "could not be archived ("), stderr, StringComparison.Ordinal);
        Assert.Contains((archiveAnswers ? "is archived" : "archive it by hand") + ", and no orchestrator was started", stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_default_location_check_still_runs_when_the_git_root_lists_the_reload_plugin_activeAsync()
    {
        (string main, _) = await NewRepoAsync();
        _server.Plugins = directory => directory is null ? WithoutReload("missing", main) : BothActive();

        (int code, string stdout, string stderr) = await RunAsync(main);

        Assert.Equal(2, code);
        Assert.Empty(stdout);
        Assert.Contains("the opencode 2 server does not list lean-worker-reload as an active plugin", stderr, StringComparison.Ordinal);
        AssertNoSessionCall();
        Assert.Equal(["/api/plugin"], PluginReads(), StringComparer.Ordinal);
    }

    // ---- I3

    private static JsonObject OrchestratorOf(string track, string run, bool archived, string directory)
    {
        SessionMeta meta = SessionMeta.ForOrchestrator(track, run, 1, "/x/handoff.md");
        return FakeV2Server.Session(meta.SessionId(), directory, meta.ToJson(), archived);
    }

    [Fact]
    public async Task A_live_orchestrator_on_the_track_refuses_the_start_with_exit_2Async()
    {
        (string main, _) = await NewRepoAsync();
        JsonObject live = OrchestratorOf(RepoName, "20261129-080000-orchestrator-00000000", archived: false, main);
        _server.Sessions.Add(live);

        (int code, string stdout, string stderr) = await RunAsync(main);

        Assert.Equal(2, code);
        Assert.Empty(stdout);
        Assert.Contains($"track {RepoName} already has a live orchestrator session ({live["id"]!.GetValue<string>()} generation 1) (I3)", stderr, StringComparison.Ordinal);
        Assert.Empty(_server.Creates);
    }

    [Fact]
    public async Task A_live_orchestrator_on_the_second_page_refuses_tooAsync()
    {
        (string main, _) = await NewRepoAsync();
        for (int i = 0; i < 55; i++)
        {
            _server.Sessions.Add(FakeV2Server.Session("ses_other" + i.ToString(System.Globalization.CultureInfo.InvariantCulture), main, metadata: null));
        }

        _server.Sessions.Add(OrchestratorOf(RepoName, "20261129-080000-orchestrator-00000000", archived: false, main));

        (int code, _, _) = await RunAsync(main);

        Assert.Equal(2, code);
        Assert.Equal(2, _server.Lists.Count);
        Assert.Empty(_server.Creates);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_archived_orchestrator_of_the_track_does_not_hold_itAsync(bool serverListsArchived)
    {
        (string main, _) = await NewRepoAsync();
        _server.IgnoreFilters = serverListsArchived;
        _server.Sessions.Add(OrchestratorOf(RepoName, "20261129-080000-orchestrator-00000000", archived: true, main));

        (int code, _, string stderr) = await RunAsync(main);

        Assert.True(code is 0, stderr);
        _ = Assert.Single(_server.Creates);
    }

    [Fact]
    public async Task A_live_orchestrator_of_another_track_or_a_live_worker_of_this_one_does_not_hold_itAsync()
    {
        (string main, _) = await NewRepoAsync();
        _server.Sessions.Add(OrchestratorOf(RepoName + "/other", "20261129-080000-orchestrator-00000000", archived: false, main));
        SessionMeta worker = SessionMeta.ForWorker(RepoName, "20261129-090000-job", 1, "/x/runs/20261129-090000-job");
        _server.Sessions.Add(FakeV2Server.Session(worker.SessionId(), main, worker.ToJson()));

        (int code, _, string stderr) = await RunAsync(main);

        Assert.True(code is 0, stderr);
        _ = Assert.Single(_server.Creates);
    }

    [Fact]
    public async Task A_session_naming_the_track_with_a_foreign_shape_is_exit_2Async()
    {
        (string main, _) = await NewRepoAsync();
        _server.Sessions.Add(FakeV2Server.Session("ses_foreign", main, new JsonObject { ["track"] = RepoName, ["role"] = "orchestrator" }));

        (int code, _, string stderr) = await RunAsync(main);

        Assert.Equal(2, code);
        Assert.Contains("the metadata of session ses_foreign", stderr, StringComparison.Ordinal);
        Assert.Empty(_server.Creates);
    }

    // ---- I3, a Claude orchestrator record (T5, plan G8)

    private const int ClaudePid = 4242;
    private const long ClaudeTicks = 5_000;

    /// <summary>
    /// The Claude record of <paramref name="track"/> in the temp state directory, as the session-start hook writes it.
    /// </summary>
    private string WriteClaudeRecord(string track = RepoName, long ticks = ClaudeTicks, string boot = FakeProcRoot.DefaultBoot)
    {
        string file = ClaudeRecordSource.RecordPath(_state, track)!;
        _ = Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, new JsonObject
        {
            ["schema"] = 1,
            ["track"] = track,
            ["sessionId"] = "c0ffee",
            ["pid"] = ClaudePid,
            ["transcriptPath"] = null,
            ["startedAt"] = StatusDocs.Stamp(_now - TimeSpan.FromHours(1)),
            ["startTicks"] = ticks,
            ["bootId"] = boot,
        }.ToJsonString());
        return file;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_running_claude_record_of_the_track_refuses_with_exit_2_before_any_server_callAsync(bool trackOption)
    {
        (string main, _) = await NewRepoAsync();
        string track = trackOption ? RepoName + "/feature" : RepoName;
        _proc.Add(ClaudePid, ClaudeTicks, comm: "claude");
        string file = WriteClaudeRecord(track);

        (int code, string stdout, string stderr) = await (trackOption ? RunAsync(main, "--track", track) : RunAsync(main));

        Assert.Equal(2, code);
        Assert.Empty(stdout);
        Assert.Contains($"track {track} already has a live orchestrator: Claude session c0ffee, pid {ClaudePid} (I3, {file}); end that session first", stderr, StringComparison.Ordinal);
        Assert.Empty(_server.Requests);
    }

    [Theory]
    [InlineData("pid gone")]
    [InlineData("pid reused")]
    [InlineData("another boot")]
    [InlineData("another track")]
    public async Task A_claude_record_that_is_not_running_or_of_another_track_does_not_hold_itAsync(string how)
    {
        (string main, _) = await NewRepoAsync();
        if (how is not "pid gone")
        {
            _proc.Add(ClaudePid, how is "pid reused" ? ClaudeTicks + 1 : ClaudeTicks, comm: "claude");
        }

        _ = how switch
        {
            "another boot" => WriteClaudeRecord(boot: "boot-B"),
            "another track" => WriteClaudeRecord(RepoName + "/other"),
            _ => WriteClaudeRecord(),
        };

        (int code, _, string stderr) = await RunAsync(main);

        Assert.True(code is 0, stderr);
        _ = Assert.Single(_server.Creates);
    }

    [Fact]
    public async Task Without_a_state_directory_no_claude_record_is_checkedAsync()
    {
        (string main, _) = await NewRepoAsync();
        _proc.Add(ClaudePid, ClaudeTicks, comm: "claude");
        _ = WriteClaudeRecord();
        await using StringWriter output = new();
        await using StringWriter error = new();

        int code = await OrchestratorCommand.RunAsync([], output, error, Host(main) with { StateRoot = null });

        Assert.True(code is 0, error.ToString());
        _ = Assert.Single(_server.Creates);
    }

    // ---- the parts

    [Fact]
    public void The_tui_line_is_the_homes_binary_with_server_and_session()
    {
        V2Home home = V2Home.Create(_home, V1Folders);

        Assert.Equal($"{_home}/bin/opencode --server http://127.0.0.1:4296 -s ses_lwabc", OrchestratorCommand.TuiLine(home, new Uri("http://127.0.0.1:4296/"), "ses_lwabc"));
    }

    [Fact]
    public void A_new_run_id_is_the_utc_time_and_8_random_hex_digits()
    {
        FakeClock clock = new(new DateTimeOffset(2026, 11, 30, 12, 4, 5, TimeSpan.Zero));

        string first = OrchestratorCommand.NewRunId(clock);
        string second = OrchestratorCommand.NewRunId(clock);

        Assert.Matches("^20261130-120405-orchestrator-[0-9a-f]{8}$", first);
        Assert.NotEqual(first, second, StringComparer.Ordinal);
        Assert.Equal(first, OwnerKeys.RunId(first));
    }
}
