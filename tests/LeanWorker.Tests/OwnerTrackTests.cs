using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The owner track on v1 (issue #178, spec I1, I2 and I5): which names are a track, which track a launch gets and
/// which warnings it writes, the owner key `track:&lt;name&gt;`, `owner_track` in status.json and summary.json, the
/// `status --owner track:...` lookup and the repository name git gives. Launches run in this process against the
/// stub runtime with their own run index; the track variable is set through the helper's environment parameter.
/// </summary>
[Collection("launcher-process-state")]
public sealed class OwnerTrackTests : IDisposable
{
    private static readonly string[] _task = ["--task", "task.md"];

    private readonly TempDirs _dirs = new();

    /// <summary>
    /// The v2 home of the last V2Folders (the fake server lists its pinned guard, P3-05).
    /// </summary>
    private string _v2Home = string.Empty;

    public void Dispose() => _dirs.Dispose();

    // Not a literal, so a call that passes "nothing" reads as such.
    private static string? Nothing => null;

    private static string Part(int length) => new('a', length);

    private static Func<string, string?> Env(string? track) =>
        StatusIndexRig.Env(track is null ? [] : [(OwnerKeys.TrackVariable, track)]);

    private static RunOwner Session { get; } = new(["claude-session:s1"], [], OwnerKeys.SourceOwnerEnv, "claude", RelayName: null, ParentRun: null);

    private static RunOwner Nested { get; } = new([], [], OwnerKeys.SourceParentRun, Runtime: null, RelayName: null, ParentRun: "run-1");

    private static (string? Track, List<string> Warnings) Resolve(string? option, string? variable, RunOwner owner, string? repoName)
    {
        List<string> warnings = [];
        string? track = OwnerKeys.TrackAtLaunch(option, Env(variable), owner, repoName, warning => warnings.Add(warning));
        return (track, warnings);
    }

    private static async Task<string> RunGitAsync(string dir, params string[] args)
    {
        string? output = await Git.RunAsync(dir, args);
        Assert.NotNull(output);
        return output;
    }

    // ---- ValidTrack (I1)

    [Theory]
    [InlineData("repo")]
    [InlineData("repo/name")]
    [InlineData("my.repo_1-x/feature.2")]
    public void ValidTrack_accepts_a_repo_and_a_repo_with_a_name(string track) => Assert.True(OwnerKeys.ValidTrack(track));

    [Fact]
    public void ValidTrack_accepts_two_parts_of_64_characters()
    {
        Assert.True(OwnerKeys.ValidTrack(Part(64)));
        Assert.True(OwnerKeys.ValidTrack(Part(64) + "/" + Part(64)));
        Assert.True(OwnerKeys.Valid(OwnerKeys.TrackPrefix + Part(64) + "/" + Part(64)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("a/b/c")]
    [InlineData("/x")]
    [InlineData("x/")]
    [InlineData("/")]
    [InlineData("a b")]
    [InlineData("a:b")]
    [InlineData("a@b")]
    [InlineData("repo/na me")]
    public void ValidTrack_rejects_what_is_not_a_track(string? track) => Assert.False(OwnerKeys.ValidTrack(track));

    [Fact]
    public void ValidTrack_rejects_a_part_of_65_characters()
    {
        Assert.False(OwnerKeys.ValidTrack(Part(65)));
        Assert.False(OwnerKeys.ValidTrack("repo/" + Part(65)));
        Assert.False(OwnerKeys.ValidTrack(Part(65) + "/name"));
    }

    // ---- TrackAtLaunch (I5)

    [Fact]
    public void The_option_beats_the_variable_which_beats_the_repo_name()
    {
        (string? option, List<string> optionWarnings) = Resolve("opt/x", "env/x", Session, "repo");
        (string? variable, List<string> variableWarnings) = Resolve(Nothing, "env/x", Session, "repo");
        (string? repo, List<string> repoWarnings) = Resolve(Nothing, Nothing, Session, "repo");

        Assert.Equal("opt/x", option);
        Assert.Equal("env/x", variable);
        Assert.Equal("repo", repo);
        Assert.Empty(optionWarnings);
        Assert.Empty(variableWarnings);
        Assert.Empty(repoWarnings);
    }

    [Fact]
    public void The_variable_and_the_option_are_used_without_a_calling_session()
    {
        Assert.Equal("opt", Resolve("opt", Nothing, RunOwner.None, "repo").Track);
        Assert.Equal("env", Resolve(Nothing, "env", RunOwner.None, "repo").Track);
    }

    [Theory]
    [InlineData("a/b/c")]
    [InlineData("a b")]
    [InlineData("x:y")]
    public void An_invalid_variable_warns_and_falls_through_to_the_repo_name(string variable)
    {
        (string? track, List<string> warnings) = Resolve(Nothing, variable, Session, "repo");

        Assert.Equal("repo", track);
        string warning = Assert.Single(warnings);
        Assert.StartsWith("WARNING: " + OwnerKeys.TrackVariable + " is not a track name", warning, StringComparison.Ordinal);
    }

    [Fact]
    public void An_invalid_variable_without_a_calling_session_warns_twice_and_gives_no_track()
    {
        (string? track, List<string> warnings) = Resolve(Nothing, "a/b/c", RunOwner.None, "repo");

        Assert.Null(track);
        Assert.Equal(2, warnings.Count);
        Assert.Equal(OwnerKeys.NoTrackWarning, warnings[1]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void With_session_keys_or_a_parent_run_the_repo_name_is_used(bool parentRun)
    {
        (string? track, List<string> warnings) = Resolve(Nothing, Nothing, parentRun ? Nested : Session, "repo");

        Assert.Equal("repo", track);
        Assert.Empty(warnings);
    }

    [Fact]
    public void Without_session_keys_and_without_a_parent_run_there_is_no_track_and_one_warning()
    {
        (string? track, List<string> warnings) = Resolve(Nothing, Nothing, RunOwner.None, "repo");

        Assert.Null(track);
        Assert.Equal([OwnerKeys.NoTrackWarning], warnings);
        Assert.Equal("WARNING: no owner track: pass --owner-track or set LEAN_WORKER_TRACK", OwnerKeys.NoTrackWarning);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("my repo")]
    [InlineData("a/b/c")]
    public void A_repo_name_that_is_not_a_valid_track_gives_no_track(string? repoName)
    {
        (string? track, List<string> warnings) = Resolve(Nothing, Nothing, Session, repoName);

        Assert.Null(track);
        Assert.Equal([OwnerKeys.NoTrackWarning], warnings);
    }

    // ---- the option

    [Fact]
    public void The_option_sets_the_track_and_a_bad_track_is_a_launch_error()
    {
        Assert.Equal("repo/name", Options.Parse([.. _task, "--owner-track", "repo/name"]).OwnerTrack);
        Assert.Null(Options.Parse(_task).OwnerTrack);
        LaunchException ex = Assert.Throws<LaunchException>(() => Options.Parse([.. _task, "--owner-track", "bad/x/y"]));
        Assert.Contains("--owner-track", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_launch_with_a_bad_owner_track_exits_2_and_startsNothingAsync()
    {
        string root = _dirs.NewRoot();
        string state = _dirs.Create("lw-track-state");
        System.Diagnostics.ProcessStartInfo psi = LauncherProcess.StartInfo(
            ["--task", Path.Combine(root, "task.md"), "--runs-root", root, "--owner-track", "bad/x/y"], root, state);

        LauncherProcess.Result result = await LauncherProcess.RunAsync(psi, TimeSpan.FromSeconds(60));

        Assert.Equal(2, result.ExitCode);
        Assert.StartsWith("LEAN-WORKER LAUNCH FAILED: --owner-track", result.Stdout, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(root, "runs")));
        Assert.False(Directory.Exists(Path.Combine(state, "runs")));
    }

    // ---- RunOwner.WithTrack (I1)

    [Fact]
    public void WithTrack_adds_the_track_key_once()
    {
        RunOwner once = Session.WithTrack("repo/name");
        RunOwner twice = once.WithTrack("repo/name");

        Assert.Equal(["claude-session:s1", "track:repo/name"], once.Keys);
        Assert.Equal("repo/name", once.Track);
        Assert.Equal(once.Keys, twice.Keys);
        Assert.Equal(["track:repo"], RunOwner.None.WithTrack("repo").Keys);
        Assert.Equal(["claude-session:s1"], Session.Keys);
    }

    [Fact]
    public void WithTrack_with_null_changesNothing()
    {
        Assert.Same(Session, Session.WithTrack(null));
        Assert.Null(Session.WithTrack(null).Track);
    }

    // ---- status.json, summary.json and the status command

    private static JsonObject OpenAndRead(StatusIndexRig rig, string? track)
    {
        string runDir = Path.Combine(rig.Root, "runs", "20261122-115500-job");
        _ = Directory.CreateDirectory(runDir);
        RunStatusSpec spec = new(runDir, "job", "chain-1", 1, Profile: null, "claude", "anthropic", "claude-haiku-4-5", 3m, WrapUpUsd: null, 60,
            StatusDocs.Now, Worktree: null);

        _ = RunStatus.Open(spec, owner: null, StatusIndexRig.Env(("LEAN_WORKER_STATE_DIR", rig.State), ("CLAUDE_CODE_SESSION_ID", "sess-1")), rig.Proc.Fs,
            rig.Clock, StatusDocs.LauncherPid, handleSignals: false, track);
        return StatusFileAssert.Read(runDir);
    }

    [Fact]
    public void Status_json_carries_the_owner_track_and_its_key()
    {
        using StatusIndexRig rig = new();

        JsonObject doc = OpenAndRead(rig, "repo/name");

        Assert.Equal("repo/name", doc["owner_track"]!.GetValue<string>());
        string[] keys = [.. doc["owner"]!["keys"]!.AsArray().Select(k => k!.GetValue<string>())];
        Assert.Contains("track:repo/name", keys, StringComparer.Ordinal);
        Assert.Contains("claude-session:sess-1", keys, StringComparer.Ordinal);
    }

    [Fact]
    public void Status_json_has_a_null_owner_track_when_there_is_none()
    {
        using StatusIndexRig rig = new();

        JsonObject doc = OpenAndRead(rig, track: null);

        Assert.True(doc.ContainsKey("owner_track"));
        Assert.Null(doc["owner_track"]);
        Assert.DoesNotContain(doc["owner"]!["keys"]!.AsArray(), k => k!.GetValue<string>().StartsWith(OwnerKeys.TrackPrefix, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Status_owner_track_finds_the_run_and_another_track_does_notAsync()
    {
        using StatusIndexRig rig = new();
        _ = OpenAndRead(rig, "repo/name");

        (int found, string foundJson) = await rig.CallAsync("--owner", "track:repo/name", "--json");
        (int other, string otherJson) = await rig.CallAsync("--owner", "track:repo/other", "--json");

        Assert.Equal(0, found);
        Assert.Equal(["job"], StatusIndexRig.JsonNames(foundJson));
        Assert.Equal(0, other);
        Assert.Empty(StatusIndexRig.JsonNames(otherJson));
    }

    [Fact]
    public async Task Summary_json_carries_the_owner_track_from_the_option_and_from_the_variableAsync()
    {
        string optionRoot = RunAsyncGolden.NewRoot();
        string variableRoot = RunAsyncGolden.NewRoot();

        (int optionCode, string optionOut) = await RunAsyncGolden.RunAsync(optionRoot, RunAsyncGolden.SuccessStream, o => o.OwnerTrack = "opt/x",
            environment: [(OwnerKeys.TrackVariable, "env/x")]);
        (int variableCode, string variableOut) = await RunAsyncGolden.RunAsync(variableRoot, RunAsyncGolden.SuccessStream,
            environment: [(OwnerKeys.TrackVariable, "env/x")]);

        Assert.Equal(0, optionCode);
        Assert.Equal(0, variableCode);
        string optionDir = RunAsyncGolden.RunDirFrom(optionOut);
        string variableDir = RunAsyncGolden.RunDirFrom(variableOut);
        Assert.Equal("opt/x", RunAsyncGolden.Summary(optionDir)["owner_track"]!.GetValue<string>());
        Assert.Equal("opt/x", StatusFileAssert.Read(optionDir)["owner_track"]!.GetValue<string>());
        Assert.Equal("env/x", RunAsyncGolden.Summary(variableDir)["owner_track"]!.GetValue<string>());
        Assert.Equal("env/x", StatusFileAssert.Read(variableDir)["owner_track"]!.GetValue<string>());
    }

    [Fact]
    public async Task Summary_json_has_a_null_owner_track_when_the_launch_has_noneAsync()
    {
        string root = RunAsyncGolden.NewRoot();

        (int code, string stdout) = await RunAsyncGolden.RunAsync(root, RunAsyncGolden.SuccessStream, environment: [(OwnerKeys.TrackVariable, null)]);

        Assert.Equal(0, code);
        string runDir = RunAsyncGolden.RunDirFrom(stdout);
        JsonObject summary = RunAsyncGolden.Summary(runDir);
        Assert.True(summary.ContainsKey("owner_track"));
        Assert.Null(summary["owner_track"]);
        Assert.Null(StatusFileAssert.Read(runDir)["owner_track"]);
    }

    // ---- RepositoryNameAsync (I2)

    [Fact]
    public async Task RepositoryName_is_the_main_worktrees_folder_name_from_the_main_and_from_a_linked_worktreeAsync()
    {
        string parent = _dirs.Create("lw-track-repo");
        string main = Path.Combine(parent, "main-repo");
        string linked = Path.Combine(parent, "elsewhere-linked");
        _ = Directory.CreateDirectory(main);
        _ = await RunGitAsync(main, "init", "-q");
        _ = await RunGitAsync(main, "-c", "user.name=t", "-c", "user.email=t@example.invalid", "commit", "-q", "--allow-empty", "-m", "x");
        _ = await RunGitAsync(main, "worktree", "add", "-q", "--detach", linked);
        string sub = Path.Combine(main, "sub");
        _ = Directory.CreateDirectory(sub);

        Assert.Equal("main-repo", await Git.RepositoryNameAsync(main));
        Assert.Equal("main-repo", await Git.RepositoryNameAsync(sub));
        Assert.Equal("main-repo", await Git.RepositoryNameAsync(linked));
    }

    [Fact]
    public async Task RepositoryName_is_null_outside_a_repositoryAsync()
    {
        string outside = _dirs.Create("lw-track-outside");

        Assert.Null(await Git.RepositoryNameAsync(outside));
    }

    // ---- I5 on opencode 2 (P3-03): no owner track is exit 2 after the server checks, before any side effect

    /// <summary>
    /// The environment of a launch with no owner track: no track variable and no calling session (so the repository
    /// name is not used either).
    /// </summary>
    private static (string Name, string? Value)[] NoTrack => [.. EnvScope.OwnerVariables.Select(v => (v, (string?)null)), (OwnerKeys.TrackVariable, null)];

    /// <summary>
    /// A git repository with one commit whose .lean-worker folder is the runs root.
    /// </summary>
    private async Task<(string Repo, string Root)> NewRepoAsync()
    {
        string repo = _dirs.Create("lw-track-v2repo");
        _ = await RunGitAsync(repo, "init", "-q", "-b", "main");
        _ = await RunGitAsync(repo, "-c", "user.name=T", "-c", "user.email=t@example.com", "-c", "commit.gpgsign=false", "commit", "-q", "--allow-empty", "-m", "base");
        string root = Directory.CreateDirectory(Path.Combine(repo, ".lean-worker")).FullName;
        await File.WriteAllTextAsync(Path.Combine(root, "project.md"), RunAsyncGolden.Notes, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(root, "task.md"), "do nothing", TestContext.Current.CancellationToken);
        return (repo, root);
    }

    /// <summary>
    /// A v2 launch (a worktree asked for) of <paramref name="root"/> against <paramref name="server"/> whose worker
    /// would touch <paramref name="marker"/>; what the launcher writes to stderr goes to <paramref name="stderr"/>.
    /// </summary>
    [UnsupportedOSPlatform("windows")]
    private async Task<LaunchException> RefusedV2Async(string root, string marker, (string Config, string State) folders, FakeV2Server server,
        StringWriter stderr, Action<Options>? configure = null, params (string Name, string? Value)[] environment)
    {
        TextWriter oldError = Console.Error;
        Console.SetError(stderr);
        try
        {
            return await Assert.ThrowsAnyAsync<LaunchException>(async () => await RunHardeningOpencode2Tests.LaunchAsync(root, "touch '" + marker + "'\n" + RunHardeningOpencode2Tests.OpencodeSuccess, folders, o =>
            {
                o.Name = "job";
                o.Worktree = "oc2-wt";
                o.WorktreeBase = "HEAD";
                o.Opencode = "v2";
                V2Fixture.Launch(o, server, _v2Home);
                configure?.Invoke(o);
            }, environment: environment));
        }
        finally
        {
            Console.SetError(oldError);
        }
    }

    [UnsupportedOSPlatform("windows")]
    private (string Config, string State) V2Folders()
    {
        (string config, string state, string home) = RunHardeningOpencode2Tests.Opencode2Files(_dirs, RunHardeningOpencode2Tests.RuntimeJson());
        Opencode2WorkerSessionTests.WriteValidGlobalConfig(home);
        _v2Home = home;
        return (config, state);
    }

    private static async Task AssertOnlyTheMainWorktreeAsync(string repo)
    {
        string list = await RunGitAsync(repo, "worktree", "list", "--porcelain");
        _ = Assert.Single(list.Split('\n'), l => l.StartsWith("worktree ", StringComparison.Ordinal));
    }

    [Fact]
    [UnsupportedOSPlatform("windows")]
    public async Task A_v2_launch_without_an_owner_track_exits_2_after_the_server_checks_and_before_any_side_effectAsync()
    {
        (string repo, string root) = await NewRepoAsync();
        (string Config, string State) folders = V2Folders();
        string marker = Path.Combine(_dirs.Create("lw-track-mark"), "worker-ran");
        using FakeV2Server server = new();
        await using StringWriter stderr = new();

        LaunchException ex = await RefusedV2Async(root, marker, folders, server, stderr, environment: NoTrack);

        Assert.IsNotType<LaunchRefusedException>(ex);
        Assert.Equal(OwnerKeys.NoTrackRefusal, ex.Message);
        Assert.Equal("an opencode 2 launch needs an owner track (spec I5): pass --owner-track <repo>[/<name>] or set LEAN_WORKER_TRACK", ex.Message);
        // The server checks ran (S4, V1), and no session route was asked: no session exists.
        Assert.Equal(["GET /api/info"], server.Requests.Select(r => r.Method + " " + r.PathAndQuery), StringComparer.Ordinal);
        Assert.Empty(server.Sessions);
        Assert.DoesNotContain(OwnerKeys.NoTrackWarning, stderr.ToString(), StringComparison.Ordinal);
        RunHardeningOpencode2Tests.AssertNothingWritten(marker, root, folders.State);
        await AssertOnlyTheMainWorktreeAsync(repo);
    }

    [Fact]
    [UnsupportedOSPlatform("windows")]
    public async Task A_v2_launch_without_an_owner_track_whose_server_refuses_exits_8_the_checks_come_firstAsync()
    {
        (string repo, string root) = await NewRepoAsync();
        (string Config, string State) folders = V2Folders();
        string marker = Path.Combine(_dirs.Create("lw-track-mark"), "worker-ran");
        using FakeV2Server server = new() { Before = (_, _) => Task.FromResult<HttpResponseMessage?>(FakeV2Server.Answer(System.Net.HttpStatusCode.Unauthorized, "{}")) };
        await using StringWriter stderr = new();

        LaunchException ex = await RefusedV2Async(root, marker, folders, server, stderr, environment: NoTrack);

        Assert.Equal(LaunchRefused.ServerDown, Assert.IsType<LaunchRefusedException>(ex).ExitCode);
        Assert.Empty(server.SessionCalls);
        RunHardeningOpencode2Tests.AssertNothingWritten(marker, root, folders.State);
        await AssertOnlyTheMainWorktreeAsync(repo);
    }

    [Fact]
    [UnsupportedOSPlatform("windows")]
    public async Task A_v2_launch_with_the_track_variable_passes_I5_and_its_session_carries_that_trackAsync()
    {
        (string repo, string root) = await NewRepoAsync();
        // The run's worktree goes beside the repository (Workspace); removed with the temp folders.
        _dirs.Track(Path.Combine(Path.GetDirectoryName(repo)!, ".worktrees", Path.GetFileName(repo)));
        (string Config, string State) folders = V2Folders();
        string marker = Path.Combine(_dirs.Create("lw-track-mark"), "worker-ran");
        using FakeV2Server server = new();
        await using StringWriter stderr = new();

        LaunchException ex = await RefusedV2Async(root, marker, folders, server, stderr, environment: [.. NoTrack, (OwnerKeys.TrackVariable, "env/x")]);

        // P3-04: the launch goes on past the confirmed session; this fake server stops it at the first new call, the
        // instruction entry's PUT (404). The full drive is Opencode2WorkerSessionTests'.
        Assert.Contains("PUT /api/experimental/session/", ex.Message, StringComparison.Ordinal);
        Assert.Contains("HTTP 404", ex.Message, StringComparison.Ordinal);
        JsonObject session = Assert.Single(server.Sessions);
        Assert.Equal("env/x", session["metadata"]!["track"]!.GetValue<string>());
        Assert.Equal("env/x", session["metadata"]!["owner"]!.GetValue<string>());
    }

    [Fact]
    [UnsupportedOSPlatform("windows")]
    public async Task A_v1_opencode_launch_without_an_owner_track_still_runs_with_the_warning_and_a_null_owner_trackAsync()
    {
        string root = _dirs.NewRoot();
        (string config, string state, _) = RunHardeningOpencode2Tests.Opencode2Files(_dirs, runtimeJson: null, password: false);
        await using StringWriter stderr = new();
        TextWriter oldError = Console.Error;
        Console.SetError(stderr);
        int code;
        string stdout;
        try
        {
            (code, stdout) = await RunHardeningOpencode2Tests.LaunchAsync(root, RunHardeningOpencode2Tests.OpencodeSuccess, (config, state), o => o.Opencode = "v1", environment: NoTrack);
        }
        finally
        {
            Console.SetError(oldError);
        }

        Assert.Equal(0, code);
        string runDir = RunAsyncGolden.RunDirFrom(stdout);
        JsonObject summary = RunAsyncGolden.Summary(runDir);
        Assert.Equal("success", summary["status"]!.GetValue<string>());
        Assert.True(summary.ContainsKey("owner_track"));
        Assert.Null(summary["owner_track"]);
        Assert.Null(StatusFileAssert.Read(runDir)["owner_track"]);
        Assert.False(StatusFileAssert.Read(runDir).ContainsKey("session_id"));
        Assert.Contains(OwnerKeys.NoTrackWarning, stderr.ToString().Split('\n'), StringComparer.Ordinal);
    }
}
