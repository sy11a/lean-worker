using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The fill through a whole launch (spec C1, C3, C5): the stream's steps give <c>fill</c> in status.json and in
/// summary.json and the ledger row; an invalid context-line.json (C3) and a model with no context limit (C5) refuse
/// the launch (a LaunchException, which Program turns into exit 2) before any run dir exists.
/// </summary>
[Collection("launcher-process-state")]
public sealed class FillLaunchTests : IDisposable
{
    private const string Result = """{"type":"result","subtype":"success","terminal_reason":"completed","is_error":false,"result":"DONE","session_id":"s1","total_cost_usd":0.01,"num_turns":2,"permission_denials":[]}""";

    private readonly TempDirs _dirs = new();

    public void Dispose() => _dirs.Dispose();

    private static string Print(params string[] lines) =>
        string.Join('\n', lines.Select(l => "printf '%s\\n' '" + l + "'")) + "\n";

    private static JsonObject Counts(long input, long output, long read) =>
        new() { ["input_tokens"] = input, ["output_tokens"] = output, ["cache_read_input_tokens"] = read, ["cache_creation_input_tokens"] = 0 };

    private static string Start(string id, JsonObject usage, string? parent = null)
    {
        JsonObject message = new() { ["id"] = id, ["model"] = "claude-haiku-4-5", ["usage"] = usage };
        return new JsonObject { ["type"] = "stream_event", ["parent_tool_use_id"] = parent, ["event"] = new JsonObject { ["type"] = "message_start", ["message"] = message } }.ToJsonString();
    }

    private static string Delta(JsonObject usage, string? parent = null) =>
        new JsonObject { ["type"] = "stream_event", ["parent_tool_use_id"] = parent, ["event"] = new JsonObject { ["type"] = "message_delta", ["usage"] = usage } }.ToJsonString();

    private static string Assistant(string id, JsonObject usage, string? parent = null)
    {
        JsonObject message = new() { ["id"] = id, ["model"] = "claude-haiku-4-5", ["usage"] = usage };
        return new JsonObject { ["type"] = "assistant", ["parent_tool_use_id"] = parent, ["message"] = message }.ToJsonString();
    }

    private static string OpencodeStep(string id, string reason, long input, long output, long read)
    {
        JsonObject tokens = new() { ["input"] = input, ["output"] = output, ["reasoning"] = 0, ["cache"] = new JsonObject { ["write"] = 0, ["read"] = read } };
        JsonObject part = new() { ["id"] = id, ["type"] = "step-finish", ["reason"] = reason, ["tokens"] = tokens, ["cost"] = 0 };
        return new JsonObject { ["type"] = "step_finish", ["sessionID"] = "ses_1", ["part"] = part }.ToJsonString();
    }

    private static JsonObject OutputOnly(long output) => new() { ["output_tokens"] = output };

    private static JsonNode Fill(double share, long tokens, long divisor, string source) =>
        JsonNode.Parse(new JsonObject { ["share"] = share, ["tokens"] = tokens, ["divisor"] = divisor, ["line"] = 0.4, ["source"] = source }.ToJsonString())!;

    private string ConfigWith(string? json)
    {
        string dir = _dirs.Create("lw-fill-config");
        if (json is not null)
        {
            File.WriteAllText(Path.Combine(dir, ContextLine.FileName), json);
        }

        return dir;
    }

    private static void AssertNoRunDir(string root)
    {
        string runs = Path.Combine(root, "runs");
        Assert.True(!Directory.Exists(runs) || !Directory.EnumerateFileSystemEntries(runs).Any(), "a run dir exists in " + runs);
        Assert.False(File.Exists(Path.Combine(root, "runs.jsonl")));
    }

    [Fact]
    public async Task A_claude_launch_records_the_main_chains_fill_in_status_summary_and_ledger_and_ignores_the_sidechainAsync()
    {
        string root = _dirs.NewRoot();
        string script = Print(
            Start("m1", Counts(2000, 0, 17950)),
            Start("sub1", Counts(50000, 0, 0), "toolu_01"),
            Delta(OutputOnly(900), "toolu_01"),
            Assistant("sub1", Counts(50000, 900, 0), "toolu_01"),
            Delta(OutputOnly(50)),
            Assistant("m1", Counts(2000, 50, 17950)),
            Result);

        (int code, string stdout) = await RunAsyncGolden.RunAsync(root, script);

        Assert.Equal(0, code);
        string runDir = RunAsyncGolden.RunDirFrom(stdout);
        JsonObject summary = RunAsyncGolden.Summary(runDir);
        JsonNode expected = Fill(0.1, 20000, 200000, "context-line.json window (shipped)");
        Assert.True(JsonNode.DeepEquals(expected, summary["fill"]), summary["fill"]?.ToJsonString());
        Assert.True(JsonNode.DeepEquals(expected, summary["fill_max"]), summary["fill_max"]?.ToJsonString());
        Assert.Equal(0, summary["no_usage_steps_max"]!.GetValue<int>());
        RunAsyncGolden.AssertSummaryKeys(summary);
        RunAsyncGolden.AssertLedgerHasOneRowEqualTo(root, summary);
        JsonObject live = StatusFileAssert.Read(runDir)["live"]!.AsObject();
        Assert.True(JsonNode.DeepEquals(expected, live["fill"]), live["fill"]?.ToJsonString());
        Assert.False(live["fill_stale"]!.GetValue<bool>());
        Assert.Equal(0, live["no_usage_steps"]!.GetValue<int>());
    }

    [Fact]
    public async Task An_opencode_launch_records_the_last_step_the_highest_step_and_the_longest_streakAsync()
    {
        string root = _dirs.NewRoot();
        string script = Print(
            """{"type":"step_start","sessionID":"ses_1","part":{"id":"s1","type":"step-start"}}""",
            """{"type":"text","sessionID":"ses_1","part":{"messageID":"a","text":"working"}}""",
            OpencodeStep("p1", "tool-calls", 100, 50, 19850),
            OpencodeStep("p2", "tool-calls", 1000, 1000, 38000),
            """{"type":"step_finish","sessionID":"ses_1","part":{"id":"p3","type":"step-finish","reason":"tool-calls"}}""",
            """{"type":"text","sessionID":"ses_1","part":{"messageID":"b","text":"DONE"}}""",
            OpencodeStep("p4", "stop", 3000, 0, 27000));

        (int code, string stdout) = await RunAsyncGolden.RunAsync(root, script, o =>
        {
            o.Runtime = "opencode";
            o.Mode = "auto";
        }, stateDir: _dirs.Create("lw-fill-state"), stubName: "opencode");

        Assert.Equal(0, code);
        string runDir = RunAsyncGolden.RunDirFrom(stdout);
        JsonObject summary = RunAsyncGolden.Summary(runDir);
        Assert.True(JsonNode.DeepEquals(Fill(0.15, 30000, 200000, "context-line.json window (shipped)"), summary["fill"]), summary["fill"]?.ToJsonString());
        Assert.True(JsonNode.DeepEquals(Fill(0.2, 40000, 200000, "context-line.json window (shipped)"), summary["fill_max"]), summary["fill_max"]?.ToJsonString());
        Assert.Equal(1, summary["no_usage_steps_max"]!.GetValue<int>());
        RunAsyncGolden.AssertLedgerHasOneRowEqualTo(root, summary);
        JsonObject live = StatusFileAssert.Read(runDir)["live"]!.AsObject();
        Assert.Equal(30000, live["fill"]!["tokens"]!.GetValue<long>());
        Assert.Equal(0.15, live["fill"]!["share"]!.GetValue<double>());
    }

    [Fact]
    public async Task A_run_with_no_usage_has_no_fill_and_no_streak_in_its_recordAsync()
    {
        string root = _dirs.NewRoot();

        (_, string stdout) = await RunAsyncGolden.RunAsync(root, RunAsyncGolden.SuccessStream);

        JsonObject summary = RunAsyncGolden.Summary(RunAsyncGolden.RunDirFrom(stdout));
        Assert.Null(summary["fill"]);
        Assert.Null(summary["fill_max"]);
        Assert.Equal(0, summary["no_usage_steps_max"]!.GetValue<int>());
    }

    [Theory]
    [InlineData("not json at all")]
    [InlineData("""{"schema": 2, "models": {}}""")]
    [InlineData("""{"schema": 1, "models": {"a/b": {"window": "big"}}}""")]
    [InlineData("""{"schema": 1, "default": 1.5, "models": {}}""")]
    public async Task C3_an_invalid_context_line_json_refuses_the_launch_before_a_run_dir_existsAsync(string content)
    {
        string root = _dirs.NewRoot();
        string config = ConfigWith(content);

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () =>
            await RunAsyncGolden.RunAsync(root, RunAsyncGolden.SuccessStream, environment: [(ConfigDir.OverrideVariable, config)]));

        Assert.Contains(ContextLine.FileName, ex.Message, StringComparison.Ordinal);
        AssertNoRunDir(root);
    }

    [Fact]
    public async Task C5_a_model_with_no_context_limit_refuses_the_launch_naming_the_model_before_a_run_dir_existsAsync()
    {
        string root = _dirs.NewRoot();
        string config = ConfigWith("""{"schema": 1, "models": {"other/model": {"window": 100000}}}""");

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () =>
            await RunAsyncGolden.RunAsync(root, RunAsyncGolden.SuccessStream, o => o.Model = "anthropic/claude-fable-5-1", environment: [(ConfigDir.OverrideVariable, config)]));

        Assert.StartsWith("no context limit for anthropic/claude-fable-5-1", ex.Message, StringComparison.Ordinal);
        Assert.Contains(ContextLine.FileName, ex.Message, StringComparison.Ordinal);
        AssertNoRunDir(root);
    }

    [Fact]
    public async Task C5_a_window_in_the_users_context_line_json_makes_the_same_model_launchAsync()
    {
        string root = _dirs.NewRoot();
        string config = ConfigWith("""{"schema": 1, "models": {"anthropic/claude-fable-5-1": {"window": 500000}}}""");
        string script = Print(Start("m1", Counts(100000, 0, 0)), Delta(OutputOnly(0)), Result);

        (int code, string stdout) = await RunAsyncGolden.RunAsync(root, script, o => o.Model = "anthropic/claude-fable-5-1", environment: [(ConfigDir.OverrideVariable, config)]);

        Assert.Equal(0, code);
        JsonObject summary = RunAsyncGolden.Summary(RunAsyncGolden.RunDirFrom(stdout));
        Assert.True(JsonNode.DeepEquals(Fill(0.2, 100000, 500000, "context-line.json window (user)"), summary["fill"]), summary["fill"]?.ToJsonString());
    }

    [Fact]
    public async Task C5_an_alias_is_resolved_before_the_limit_is_looked_upAsync()
    {
        string root = _dirs.NewRoot();
        string config = ConfigWith(json: null);
        string script = Print(Start("m1", Counts(100000, 0, 0)), Delta(OutputOnly(0)), Result).Replace("claude-haiku-4-5", "claude-haiku-5-5", StringComparison.Ordinal);

        (int code, string stdout) = await RunAsyncGolden.RunAsync(root, script, o => o.Model = "haiku", environment: [(ConfigDir.OverrideVariable, config)]);

        Assert.Equal(0, code);
        JsonObject summary = RunAsyncGolden.Summary(RunAsyncGolden.RunDirFrom(stdout));
        string resolved = "anthropic/" + summary["model"]!.GetValue<string>();
        Assert.NotEqual("anthropic/haiku", resolved, StringComparer.Ordinal);
        long window = ContextLine.Load(new ConfigDir(config)).Resolve(resolved).Window!.Value;
        Assert.Equal(window, summary["fill"]!["divisor"]!.GetValue<long>());
    }
}
