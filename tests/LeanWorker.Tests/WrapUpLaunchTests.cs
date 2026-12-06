using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// Spec W1 with the operator's G11 ruling (P3-07), through whole launches: a v2 run that names a <c>wrapUpAt</c>
/// (<c>--wrap-up-at</c> or a profile key) is refused (a LaunchException, exit 2) before the server is asked anything,
/// with nothing written; a v1 or Claude run that names one says so once on stderr (round 1 only) and wraps up on the
/// context line: a finished step over 40 % of the model's window ends the run <c>wrapped-up</c> (exit 3) with the
/// budget far away. A bare Claude run has no wrap-up. (Its own class: RunHardeningTests is at its coupling limit.)
/// </summary>
[Collection("launcher-process-state")]
[UnsupportedOSPlatform("windows")]
public sealed class WrapUpLaunchTests : IDisposable
{
    private const string Result = """{"type":"result","subtype":"success","terminal_reason":"completed","is_error":false,"result":"DONE","session_id":"s1","total_cost_usd":0.01,"num_turns":2,"permission_denials":[]}""";

    private readonly TempDirs _dirs = new();
    private readonly string _marker;

    public WrapUpLaunchTests() => _marker = Path.Combine(_dirs.Create("lw-wrap-mark"), "worker-ran");

    public void Dispose() => _dirs.Dispose();

    private static string Print(params string[] lines) =>
        string.Join('\n', lines.Select(l => "printf '%s\\n' '" + l + "'")) + "\n";

    // A Claude main-chain call of <input> input tokens and 50 output tokens, finished by its message_delta.
    private static string[] ClaudeCall(string id, long input)
    {
        JsonObject Usage(long output) => new() { ["input_tokens"] = input, ["output_tokens"] = output, ["cache_read_input_tokens"] = 0, ["cache_creation_input_tokens"] = 0 };
        JsonObject message = new() { ["id"] = id, ["model"] = "claude-haiku-4-5", ["usage"] = Usage(0) };
        return
        [
            new JsonObject { ["type"] = "stream_event", ["parent_tool_use_id"] = null, ["event"] = new JsonObject { ["type"] = "message_start", ["message"] = message } }.ToJsonString(),
            new JsonObject { ["type"] = "stream_event", ["parent_tool_use_id"] = null, ["event"] = new JsonObject { ["type"] = "message_delta", ["usage"] = Usage(50) } }.ToJsonString(),
        ];
    }

    // An opencode v1 step of <input> input tokens and 5 output tokens.
    private static string OpencodeStep(string id, long input, string reason)
    {
        JsonObject tokens = new() { ["input"] = input, ["output"] = 5, ["reasoning"] = 0, ["cache"] = new JsonObject { ["write"] = 0, ["read"] = 0 } };
        JsonObject part = new() { ["id"] = id, ["type"] = "step-finish", ["reason"] = reason, ["cost"] = 0, ["tokens"] = tokens };
        return new JsonObject { ["type"] = "step_finish", ["sessionID"] = "s1", ["part"] = part }.ToJsonString();
    }

    private const string OpencodeText = """{"type":"text","sessionID":"s1","part":{"messageID":"m1","text":"DONE"}}""";

    /// <summary>
    /// A Claude worker whose one call (90,000 + 50 tokens of claude-haiku-4-5's 200,000) crosses the 40 % line, then a
    /// success result.
    /// </summary>
    private static string ClaudeOverTheLine() => Print([.. ClaudeCall("m1", 90000), Result]);

    /// <summary>
    /// The same worker kept below the line (10,000 + 50 tokens).
    /// </summary>
    private static string ClaudeBelowTheLine() => Print([.. ClaudeCall("m1", 10000), Result]);

    /// <summary>
    /// Runs a launch with stderr captured; returns the exit code, stdout and the stderr lines that start with the G11
    /// warning.
    /// </summary>
    private static async Task<(int Code, string Stdout, List<string> Warnings)> CapturedAsync(Func<Task<(int Code, string Stdout)>> launch)
    {
        TextWriter oldError = Console.Error;
        await using StringWriter error = new();
        try
        {
            Console.SetError(error);
            (int code, string stdout) = await launch();
            return (code, stdout, [.. error.ToString().Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.StartsWith(Options.WrapUpAtWarningStart, StringComparison.Ordinal))]);
        }
        finally
        {
            Console.SetError(oldError);
        }
    }

    private static JsonObject SummaryOf(string stdout) => RunAsyncGolden.Summary(RunAsyncGolden.RunDirFrom(stdout));

    // ---- v2: refused before the server is asked

    /// <summary>
    /// G11 at its seam: the v2 refusal is thrown once the run is known to be v2, before the server is asked anything.
    /// </summary>
    [Fact]
    public async Task A_v2_run_with_a_refusal_throws_it_before_the_server_is_askedAsync()
    {
        using RunHardeningOpencode2Tests.InfoHandler server = RunHardeningOpencode2Tests.Version("2.4.2");
        Options o = new() { Opencode = "v2", ServerHandler = server };

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await o.ResolveOpencodeAsync("opencode", [], string.Empty, "refused: wrapUpAt"));

        Assert.Equal("refused: wrapUpAt", ex.Message);
        Assert.Equal(0, server.Calls);
        Assert.Null(o.Opencode2Server);
    }

    [Theory]
    [InlineData("claude", null)]
    [InlineData("opencode", "v1")]
    public async Task A_claude_or_v1_run_with_a_refusal_goes_on_and_asks_no_serverAsync(string runtime, string? opencode)
    {
        using RunHardeningOpencode2Tests.InfoHandler server = RunHardeningOpencode2Tests.Version("2.4.2");
        Options o = new() { Opencode = opencode, ServerHandler = server };

        await o.ResolveOpencodeAsync(runtime, [], string.Empty, "refused: wrapUpAt");

        Assert.Equal(0, server.Calls);
        Assert.Null(o.Opencode2Server);
    }

    [Fact]
    public async Task A_v2_launch_with_wrap_up_at_is_refused_before_the_server_is_asked_and_writes_nothingAsync()
    {
        (string repo, string root) = await RunHardeningOpencode2Tests.NewRepoAsync(_dirs);
        (string config, string state, _) = RunHardeningOpencode2Tests.Opencode2Files(_dirs, RunHardeningOpencode2Tests.RuntimeJson());
        using RunHardeningOpencode2Tests.InfoHandler server = RunHardeningOpencode2Tests.Version("2.4.2");

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await RunHardeningOpencode2Tests.LaunchAsync(root,
            "touch '" + _marker + "'\n" + RunHardeningOpencode2Tests.OpencodeSuccess, (config, state), o =>
            {
                o.Opencode = "v2";
                o.ServerHandler = server;
                o.WrapUpAt = 0.3m;
                o.Name = "job";
                o.Worktree = "wrap-wt";
                o.WorktreeBase = "HEAD";
            }));

        Assert.IsNotType<LaunchRefusedException>(ex);
        Assert.Equal(Options.WrapUpAtRefusal("--wrap-up-at"), ex.Message);
        Assert.Equal(0, server.Calls);
        RunHardeningOpencode2Tests.AssertNothingWritten(_marker, root, state);
        Assert.False(Directory.Exists(Path.Combine(Path.GetDirectoryName(repo)!, ".worktrees", Path.GetFileName(repo))), "a worktree folder exists");
    }

    [Fact]
    public async Task A_v2_launch_whose_profile_names_wrapUpAt_is_refused_whatever_its_valueAsync()
    {
        (_, string root) = await RunHardeningOpencode2Tests.NewRepoAsync(_dirs);
        (string config, string state, _) = RunHardeningOpencode2Tests.Opencode2Files(_dirs, RunHardeningOpencode2Tests.RuntimeJson());
        RunAsyncGolden.WriteProfile(root, "p", new JsonObject { ["wrapUpAt"] = 0 });
        using RunHardeningOpencode2Tests.InfoHandler server = RunHardeningOpencode2Tests.Version("2.4.2");

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await RunHardeningOpencode2Tests.LaunchAsync(root,
            "touch '" + _marker + "'\n" + RunHardeningOpencode2Tests.OpencodeSuccess, (config, state), o =>
            {
                o.Opencode = "v2";
                o.ServerHandler = server;
            }));

        Assert.Equal(Options.WrapUpAtRefusal("the profile 'p' (key \"wrapUpAt\")"), ex.Message);
        Assert.Equal(0, server.Calls);
        // profiles.json is the only file the test added to the runs root.
        Assert.False(File.Exists(_marker), "the worker ran");
        Assert.False(File.Exists(Path.Combine(root, "runs.jsonl")), "a ledger line was written");
        Assert.False(Directory.Exists(Path.Combine(root, "runs")), "a run dir was made");
        Assert.True(!Directory.Exists(Path.Combine(state, "runs")) || !Directory.EnumerateFileSystemEntries(Path.Combine(state, "runs")).Any(), "an index entry exists");
    }

    // ---- Claude: warned once, wraps up on the line

    [Fact]
    public async Task A_claude_launch_with_wrap_up_at_warns_once_and_wraps_up_on_the_line_with_exit_3Async()
    {
        string root = _dirs.NewRoot();

        (int code, string stdout, List<string> warnings) = await CapturedAsync(async () => await RunAsyncGolden.RunAsync(root, ClaudeOverTheLine(), o =>
        {
            o.Mode = "lean";
            o.WrapUpAt = 0.9m;
        }));

        Assert.Equal([Options.WrapUpAtWarning("--wrap-up-at")], warnings);
        Assert.Equal(3, code);
        JsonObject s = SummaryOf(stdout);
        Assert.Equal("wrapped-up", s["status"]!.GetValue<string>());
        Assert.True(s["wrapped_up"]!.GetValue<bool>());
        Assert.Null(s["wrap_up_usd"]);
        Assert.True(s["total_cost_usd"]!.GetValue<decimal>() < s["budget_usd"]!.GetValue<decimal>() / 10, s.ToJsonString());
        // #243: this run is really outside git (a temp folder with no .git on its path), so there is no git metadata to
        // vouch for and the continue: line is offered (the field is left out); the git case is
        // GitMetadataHardeningTests.A_clean_wrap_up_is_wrapped_up_exits_3_and_invites_the_continuationAsync, the cases
        // where git fails or a .git appears are GitPlaceLaunchTests.
        Assert.False(s.ContainsKey("git_metadata_verified"), s.ToJsonString());
        // #374 n1: the run is in the launch's run index, so the line names its run id.
        Assert.Contains("\ncontinue: --continue-from \"" + Path.GetFileName(RunAsyncGolden.RunDirFrom(stdout)) + "\" (fresh worker", stdout, StringComparison.Ordinal);
        Assert.Contains("wrap-up at fill 40%", stdout, StringComparison.Ordinal);
        string wrapup = Path.Combine(RunAsyncGolden.RunDirFrom(stdout), "wrapup.json");
        Assert.True(File.Exists(wrapup), "no wrapup.json");
        Assert.Equal(0.4, JsonNode.Parse(await File.ReadAllTextAsync(wrapup, TestContext.Current.CancellationToken))!["fill"]!["line"]!.GetValue<double>());
    }

    [Fact]
    public async Task A_claude_launch_whose_profile_names_wrapUpAt_warns_once_naming_the_profileAsync()
    {
        string root = _dirs.NewRoot();
        RunAsyncGolden.WriteProfile(root, "p", new JsonObject { ["wrapUpAt"] = 0.5 });

        (int code, string stdout, List<string> warnings) = await CapturedAsync(async () => await RunAsyncGolden.RunAsync(root, ClaudeBelowTheLine(), o => o.Mode = "lean"));

        Assert.Equal([Options.WrapUpAtWarning("the profile 'p' (key \"wrapUpAt\")")], warnings);
        Assert.Equal(0, code);
        Assert.Equal("success", SummaryOf(stdout)["status"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_claude_launch_without_wrapUpAt_gives_no_warning_and_still_wraps_up_on_the_lineAsync()
    {
        string root = _dirs.NewRoot();

        (int code, string stdout, List<string> warnings) = await CapturedAsync(async () => await RunAsyncGolden.RunAsync(root, ClaudeOverTheLine(), o => o.Mode = "auto"));

        Assert.Empty(warnings);
        Assert.Equal(3, code);
        Assert.Equal("wrapped-up", SummaryOf(stdout)["status"]!.GetValue<string>());
        Assert.Contains("mode lean", stdout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_bare_claude_launch_over_the_line_does_not_wrap_upAsync()
    {
        string root = _dirs.NewRoot();

        (int code, string stdout, _) = await CapturedAsync(async () => await RunAsyncGolden.RunAsync(root, ClaudeOverTheLine()));

        Assert.Equal(0, code);
        JsonObject s = SummaryOf(stdout);
        Assert.Equal("success", s["status"]!.GetValue<string>());
        Assert.False(s["wrapped_up"]!.GetValue<bool>());
        Assert.False(File.Exists(Path.Combine(RunAsyncGolden.RunDirFrom(stdout), "wrapup.json")), "a bare run wrote wrapup.json");
    }

    // ---- opencode v1: warned once, wraps up on the line

    [Fact]
    public async Task A_v1_launch_with_wrap_up_at_warns_once_and_wraps_up_on_the_line_with_exit_3Async()
    {
        string root = _dirs.NewRoot();
        string script = Print(OpencodeStep("p1", 90000, "tool-calls"), OpencodeText, OpencodeStep("p2", 91000, "stop"));

        (int code, string stdout, List<string> warnings) = await CapturedAsync(async () => await RunAsyncGolden.RunAsync(root, script, o =>
        {
            o.Runtime = "opencode";
            o.Opencode = "v1";
            o.Mode = "auto";
            o.WrapUpAt = 0.3m;
        }, stateDir: _dirs.Create("lw-wrap-state"), stubName: "opencode"));

        Assert.Equal([Options.WrapUpAtWarning("--wrap-up-at")], warnings);
        Assert.Equal(3, code);
        JsonObject s = SummaryOf(stdout);
        Assert.Equal("wrapped-up", s["status"]!.GetValue<string>());
        Assert.True(s["wrapped_up"]!.GetValue<bool>());
        Assert.True(File.Exists(Path.Combine(RunAsyncGolden.RunDirFrom(stdout), "wrapup.json")), "no wrapup.json");
    }

    // ---- a gate chain: the warning in round 1 only

    [Fact]
    public async Task A_gate_chain_whose_profile_names_wrapUpAt_warns_in_round_1_onlyAsync()
    {
        string root = RunAsyncGolden.NewRoot();
        _dirs.Track(root);
        string scratch = _dirs.Create("lw-wrap-gate");
        string gate = await GateLoopTests.WriteSequenceScriptAsync(scratch, (1, 2), (0, 0));
        JsonObject profile = GateLoopTests.GateProfile(gate);
        profile["wrapUpAt"] = 0.5;
        RunAsyncGolden.WriteProfile(root, "test", profile);

        (int code, string stdout, List<string> warnings) = await CapturedAsync(async () => await RunAsyncGolden.RunAsync(root, ClaudeBelowTheLine(), o => o.Mode = "lean"));

        Assert.Equal(0, code);
        Assert.Equal(2, GateLoopTests.RunDirNames(root).Length);
        Assert.Contains("gate:     clean after 2 round(s)", stdout, StringComparison.Ordinal);
        Assert.Equal([Options.WrapUpAtWarning("the profile 'test' (key \"wrapUpAt\")")], warnings);
    }
}
