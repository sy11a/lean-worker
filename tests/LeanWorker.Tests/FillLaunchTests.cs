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

    // A model no shipped or test window names (spec C5 refuses it).
    private const string NoLimit = "anthropic/claude-nolimit-0-0";

    private const string NoLimit2 = "anthropic/claude-nolimit-0-1";

    private const string NoLimitNote = "skipped " + NoLimit + ": no context limit (add a window entry to context-line.json)";

    [Fact]
    public async Task C5_a_model_with_no_context_limit_refuses_the_launch_naming_the_model_before_a_run_dir_existsAsync()
    {
        string root = _dirs.NewRoot();
        string config = ConfigWith("""{"schema": 1, "models": {"other/model": {"window": 100000}}}""");

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () =>
            await RunAsyncGolden.RunAsync(root, RunAsyncGolden.SuccessStream, o => o.Model = NoLimit, environment: [(ConfigDir.OverrideVariable, config)]));

        Assert.StartsWith("no context limit for " + NoLimit, ex.Message, StringComparison.Ordinal);
        Assert.Contains(ContextLine.FileName, ex.Message, StringComparison.Ordinal);
        AssertNoRunDir(root);
    }

    // ---- a model chain and the limit (C5)

    private (string Root, Action<Options> Configure) ChainLaunch(params string[] chain)
    {
        string root = _dirs.NewRoot();
        RunAsyncGolden.WriteProfile(root, "chain", new JsonObject { ["model"] = new JsonArray([.. chain.Select(m => (JsonNode)m)]) });
        return (root, _useChainProfile);
    }

    private static readonly Action<Options> _useChainProfile = o =>
    {
        o.Model = null;
        o.Profile = "chain";
    };

    [Fact]
    public async Task C5_a_chain_skips_a_first_model_with_no_limit_with_a_note_and_runs_the_nextAsync()
    {
        (string root, Action<Options> configure) = ChainLaunch(NoLimit, "anthropic/claude-haiku-4-5");
        string script = Print(Start("m1", Counts(20000, 0, 0)), Delta(OutputOnly(0)), Result);

        (int code, string stdout) = await RunAsyncGolden.RunAsync(root, script, configure);

        Assert.Equal(0, code);
        JsonObject summary = RunAsyncGolden.Summary(RunAsyncGolden.RunDirFrom(stdout));
        Assert.Equal("anthropic", summary["provider"]!.GetValue<string>());
        Assert.Equal("claude-haiku-4-5", summary["model"]!.GetValue<string>());
        Assert.Equal("next in chain", summary["model_reason"]!.GetValue<string>());
        Assert.Contains(NoLimitNote, RunAsyncGolden.Notes_(summary), StringComparer.Ordinal);
        Assert.Equal(200000, summary["fill"]!["divisor"]!.GetValue<long>());
    }

    [Fact]
    public async Task C5_a_chain_in_which_no_model_has_a_limit_refuses_the_launch_for_the_first_modelAsync()
    {
        (string root, Action<Options> configure) = ChainLaunch(NoLimit, NoLimit2);

        // A LaunchException is exit 2 (Program).
        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await RunAsyncGolden.RunAsync(root, RunAsyncGolden.SuccessStream, configure));

        Assert.Equal("no context limit for " + NoLimit + ": add a window entry to context-line.json (see lean-worker context-line)", ex.Message);
        AssertNoRunDir(root);
    }

    [Fact]
    public async Task C5_a_chain_of_one_model_with_no_limit_is_not_skipped_and_refuses_the_launchAsync()
    {
        (string root, Action<Options> configure) = ChainLaunch(NoLimit);

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await RunAsyncGolden.RunAsync(root, RunAsyncGolden.SuccessStream, configure));

        Assert.StartsWith("no context limit for " + NoLimit + ":", ex.Message, StringComparison.Ordinal);
        AssertNoRunDir(root);
    }

    // ---- the shipped windows (#183 M1)

    private static string RepoRoot()
    {
        DirectoryInfo? d = new(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "skills", "lean-worker", "launcher", "prices.json")))
        {
            d = d.Parent;
        }

        return d?.FullName ?? throw new InvalidOperationException("no repository root above " + AppContext.BaseDirectory);
    }

    private static JsonObject ShippedBookJson() => JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "prices.json")))!.AsObject();

    // The runtimes a provider's model can run on: opencode always, claude for anthropic and an Anthropic-compatible endpoint.
    private static string[] RuntimesOf(Provider p) => Launcher.DefaultRuntime(p) is "claude" ? ["claude", "opencode"] : ["opencode"];

    // The shipped context-line.json alone: no user file, and no user opencode config (XDG_CONFIG_HOME is empty).
    private EnvScope ShippedOnly() => new((ConfigDir.OverrideVariable, ConfigWith(json: null)), ("XDG_CONFIG_HOME", _dirs.Create("lw-fill-xdg")));

    // The models whose windows are missing for a runtime, under the key the launch looks up (provider + alias-resolved id).
    private static List<string> WithoutWindow(IEnumerable<string> ids, PriceBook book, ContextLine line)
    {
        List<string> missing = [];
        foreach (string id in ids)
        {
            (string provider, string model) = PriceBook.Split(id);
            string resolved = book.ResolveAlias(provider, model);
            missing.AddRange(RuntimesOf(book.Provider(provider))
                .Where(rt => !FillGauge.LimitFor(line, rt, provider, resolved).IsKnown)
                .Select(rt => $"{FillGauge.Key(provider, resolved)} ({id}) on {rt}"));
        }

        return missing;
    }

    [Fact]
    public void Every_model_of_the_shipped_price_book_has_a_shipped_window_on_each_runtime_it_runs_on()
    {
        using EnvScope env = ShippedOnly();
        ContextLine line = ContextLine.Load(ConfigDir.FromEnvironment());
        JsonObject json = ShippedBookJson();
        PriceBook book = PriceBook.FromJson(json);
        string[] models = [.. json["models"]!.AsObject().Select(kv => kv.Key)];

        Assert.False(line.UserFilePresent);
        Assert.NotEmpty(models);
        Assert.Empty(WithoutWindow(models, book, line));
    }

    // A profile's models as the launch reads them: a chain, one model, or "sonnet" without the key.
    private static IEnumerable<string> ModelsOf(JsonNode? profile)
    {
        return profile?["model"] switch
        {
            JsonArray chain => [.. chain.Select(m => m!.GetValue<string>())],
            JsonValue one => [one.GetValue<string>()],
            _ => ["sonnet"],
        };
    }

    [Fact]
    public void Every_model_of_the_repositorys_profiles_has_a_shipped_window_on_each_runtime_it_runs_on()
    {
        // The committed template, not the machine-local, git-ignored .lean-worker/profiles.json.
        string profiles = Path.Combine(RepoRoot(), "skills", "lean-worker", "templates", "profiles.json");
        using EnvScope env = ShippedOnly();
        ContextLine line = ContextLine.Load(ConfigDir.FromEnvironment());
        PriceBook book = PriceBook.FromJson(ShippedBookJson());
        string[] models =
        [
            .. JsonNode.Parse(File.ReadAllText(profiles))!["profiles"]!.AsObject().SelectMany(kv => ModelsOf(kv.Value)),
        ];

        Assert.NotEmpty(models);
        Assert.Empty(WithoutWindow(models, book, line));
    }

    [Theory]
    [InlineData("minimax-coding-plan/MiniMax-M3", "opencode", 1000000)]
    [InlineData("minimax-coding-plan/MiniMax-M3", "claude", 1000000)]
    [InlineData("zai-coding-plan/glm-5.4", "opencode", 1000000)]
    [InlineData("zai-coding-plan/glm-5.3-flash", "opencode", 1000000)]
    [InlineData("minimax/MiniMax-M2.7", "claude", 204800)]
    [InlineData("minimax/MiniMax-M2.7", "opencode", 204800)]
    [InlineData("anthropic/claude-haiku-4-5", "claude", 200000)]
    [InlineData("anthropic/claude-fable-5-1", "claude", 1000000)]
    [InlineData("deepseek/deepseek-v4-pro", "claude", 1048576)]
    [InlineData("zai/glm-5.1", "opencode", 200000)]
    [InlineData("sonnet", "claude", 1000000)]
    [InlineData("opus", "claude", 1000000)]
    public void A_launch_of_a_shipped_model_resolves_its_shipped_window_under_the_launch_key(string id, string runtime, long window)
    {
        using EnvScope env = ShippedOnly();
        PriceBook book = PriceBook.FromJson(ShippedBookJson());
        (string provider, string model) = PriceBook.Split(id);

        FillGauge gauge = FillGauge.ForLaunch(runtime, provider, book.ResolveAlias(provider, model));

        Assert.Equal(window, gauge.Limit.Divisor);
        Assert.Equal("context-line.json window (shipped)", gauge.Limit.Source);
    }

    [Fact]
    public void A_model_with_no_shipped_window_has_no_limit_and_a_launch_of_it_is_refused()
    {
        using EnvScope env = ShippedOnly();

        LaunchException ex = Assert.Throws<LaunchException>(() => FillGauge.ForLaunch("opencode", "zai-coding-plan", "glm-5.1"));

        Assert.StartsWith("no context limit for zai-coding-plan/glm-5.1:", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task C5_a_window_in_the_users_context_line_json_makes_the_same_model_launchAsync()
    {
        string root = _dirs.NewRoot();
        string config = ConfigWith("""{"schema": 1, "models": {"anthropic/claude-nolimit-0-0": {"window": 500000}}}""");
        string script = Print(Start("m1", Counts(100000, 0, 0)), Delta(OutputOnly(0)), Result);

        (int code, string stdout) = await RunAsyncGolden.RunAsync(root, script, o => o.Model = NoLimit, environment: [(ConfigDir.OverrideVariable, config)]);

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
