using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The fill gauge fed from the two runtimes' streams (spec C1, C6): opencode step_finish lines (live in status.json
/// and in the meter's summary keys) and Claude's main-chain calls, counted once however they are streamed, with a
/// subagent's (sidechain) lines ignored.
/// </summary>
public sealed class FillStreamTests : IDisposable
{
    private const string StepStart = """{"type":"step_start","sessionID":"ses_1","part":{"id":"s1","type":"step-start"}}""";

    private const string Text = """{"type":"text","sessionID":"ses_1","part":{"messageID":"a","text":"thinking aloud"}}""";

    // 721 + 2343 + 445 + 149184 + 0 = 152693 of 305386: exactly half.
    private const string StepFinish = """{"type":"step_finish","sessionID":"ses_1","part":{"id":"p1","type":"step-finish","reason":"tool-calls","tokens":{"input":721,"output":2343,"reasoning":445,"cache":{"write":0,"read":149184}},"cost":0}}""";

    private const string StepFinishNoTokens = """{"type":"step_finish","sessionID":"ses_1","part":{"id":"p2","type":"step-finish","reason":"tool-calls"}}""";

    private const string StepFinishSmall = """{"type":"step_finish","sessionID":"ses_1","part":{"id":"p3","type":"step-finish","reason":"stop","tokens":{"input":10,"output":20,"reasoning":0,"cache":{"write":0,"read":30}}}}""";

    private const string Sub = "toolu_01";

    private readonly FillGauge _gauge = new(new ModelLimit(Input: null, 305386, ModelLimits.Server), "anthropic/m", 0.4);

    private readonly StatusRig _rig;

    public FillStreamTests() => _rig = new StatusRig(new OpencodeRuntime(), fill: _gauge);

    public void Dispose() => _rig.Dispose();

    private static JsonObject L(string json) => JsonNode.Parse(json)!.AsObject();

    private static JsonObject Counts(long input, long output, long read, long write) =>
        new() { ["input_tokens"] = input, ["output_tokens"] = output, ["cache_read_input_tokens"] = read, ["cache_creation_input_tokens"] = write };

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

    private static FillGauge ClaudeGauge() => new(new ModelLimit(Input: null, 200000, "src"), "anthropic/claude-haiku-4-5", 0.4);

    private static void Feed(ClaudeRuntime runtime, Outcome outcome, params string[] lines)
    {
        foreach (string line in lines)
        {
            _ = runtime.Parse(L(line), outcome);
        }
    }

    // ---- opencode

    [Fact]
    public void A_step_finish_gives_the_fill_live_in_status_json()
    {
        _rig.Feed(StepStart);
        _rig.Feed(Text);
        JsonObject before = _rig.Live();
        Assert.Null(before["fill"]);
        Assert.False(before["fill_stale"]!.GetValue<bool>());
        Assert.Equal(0, before["no_usage_steps"]!.GetValue<int>());

        _rig.Feed(StepFinish);

        JsonObject live = _rig.Live();
        JsonObject fill = live["fill"]!.AsObject();
        Assert.Equal(0.5, fill["share"]!.GetValue<double>());
        Assert.Equal(152693, fill["tokens"]!.GetValue<long>());
        Assert.Equal(305386, fill["divisor"]!.GetValue<long>());
        Assert.Equal(0.4, fill["line"]!.GetValue<double>());
        Assert.Equal("server", fill["source"]!.GetValue<string>());
        Assert.False(live["fill_stale"]!.GetValue<bool>());
    }

    [Fact]
    public void The_fill_is_the_last_step_not_the_running_total()
    {
        _rig.Feed(StepFinish);

        _rig.Feed(StepFinishSmall);

        JsonObject live = _rig.Live();
        Assert.Equal(60, live["fill"]!["tokens"]!.GetValue<long>());
        Assert.Equal(2, live["api_calls"]!.GetValue<int>());
        Assert.Equal(152693, _gauge.Reading.Max!.Tokens);
    }

    [Fact]
    public void A_step_without_tokens_marks_the_fill_stale_in_the_file_when_it_is_next_written_and_the_next_step_clears_it()
    {
        _rig.Feed(StepFinish);

        _rig.Feed(StepFinishNoTokens);
        _rig.Clock.Advance(RunStatus.RefreshAfter);
        _rig.Feed(Text);

        JsonObject stale = _rig.Live();
        Assert.True(stale["fill_stale"]!.GetValue<bool>());
        Assert.Equal(1, stale["no_usage_steps"]!.GetValue<int>());
        Assert.Equal(0.5, stale["fill"]!["share"]!.GetValue<double>());

        _rig.Feed(StepFinishSmall);

        JsonObject fresh = _rig.Live();
        Assert.False(fresh["fill_stale"]!.GetValue<bool>());
        Assert.Equal(0, fresh["no_usage_steps"]!.GetValue<int>());
        Assert.Equal(60, fresh["fill"]!["tokens"]!.GetValue<long>());
    }

    [Fact]
    public void A_step_without_tokens_writes_the_stale_mark_and_the_streak_at_once_without_a_later_line()
    {
        _rig.Feed(StepFinish);
        Assert.False(_rig.Live()["fill_stale"]!.GetValue<bool>());

        _rig.Feed(StepFinishNoTokens);

        JsonObject live = _rig.Live();
        Assert.True(live["fill_stale"]!.GetValue<bool>());
        Assert.Equal(1, live["no_usage_steps"]!.GetValue<int>());

        _rig.Feed(StepFinishNoTokens.Replace("p2", "p2b", StringComparison.Ordinal));

        Assert.Equal(2, _rig.Live()["no_usage_steps"]!.GetValue<int>());
    }

    [Fact]
    public void The_meter_gives_the_summary_keys_fill_max_and_the_longest_streak()
    {
        _rig.Feed(StepFinish);
        _rig.Feed(StepFinishNoTokens);
        _rig.Feed(StepFinishNoTokens.Replace("p2", "p2b", StringComparison.Ordinal));
        _rig.Feed(StepFinishSmall);
        JsonObject summary = [];

        _rig.Meter.AddFillTo(summary);

        Assert.Equal(60, summary["fill"]!["tokens"]!.GetValue<long>());
        Assert.Equal(152693, summary["fill_max"]!["tokens"]!.GetValue<long>());
        Assert.Equal(0.5, summary["fill_max"]!["share"]!.GetValue<double>());
        Assert.Equal(2, summary["no_usage_steps_max"]!.GetValue<int>());
    }

    [Fact]
    public void An_opencode_parse_without_a_gauge_does_not_count()
    {
        Outcome outcome = new();

        _ = new OpencodeRuntime().Parse(L(StepFinish), outcome);

        Assert.Null(outcome.Fill);
    }

    /// <summary>
    /// M1 (issue #185): a step with one bad field and a real number elsewhere is a step with numbers: it resets the
    /// streak and sets a fill from its good fields (the bad one reads as 0, as the meter prices it).
    /// </summary>
    [Theory]
    [InlineData("""{"type":"step_finish","part":{"id":"x","tokens":{"input":"12","output":1}}}""", 1)]
    [InlineData("""{"type":"step_finish","part":{"id":"x","tokens":{"input":1000,"output":null,"reasoning":"n/a","cache":{"read":0.5,"write":-4}}}}""", 1001)]
    [InlineData("""{"type":"step_finish","part":{"id":"x","tokens":{"input":2.9,"output":3,"cache":"none"}}}""", 5)]
    public void A_step_finish_with_one_bad_field_and_numbers_resets_the_streak_and_sets_the_fill(string line, long tokens)
    {
        FillGauge gauge = ClaudeGauge();
        Outcome outcome = new() { Fill = gauge };
        OpencodeRuntime runtime = new();
        _ = runtime.Parse(L(StepFinishNoTokens), outcome);
        Assert.Equal(1, gauge.NoUsageSteps);

        _ = runtime.Parse(L(line), outcome);

        Assert.Equal(0, gauge.NoUsageSteps);
        Assert.Equal(tokens, gauge.Last!.Fill!.Tokens);
        Assert.False(gauge.Stale);
    }

    [Theory]
    [InlineData("""{"type":"step_finish","part":{"id":"x","tokens":{"input":"12","output":null}}}""")]
    [InlineData("""{"type":"step_finish","part":{"id":"x","tokens":{"input":-1}}}""")]
    [InlineData("""{"type":"step_finish","part":{"id":"x","tokens":{"input":0,"output":0,"reasoning":0,"cache":{"read":0,"write":0}}}}""")]
    [InlineData("""{"type":"step_finish","part":{"id":"x"}}""")]
    [InlineData("""{"type":"step_finish"}""")]
    public void A_step_finish_without_usable_numbers_counts_in_the_streak_and_sets_no_fill(string line)
    {
        FillGauge gauge = ClaudeGauge();
        Outcome outcome = new() { Fill = gauge };

        _ = new OpencodeRuntime().Parse(L(line), outcome);

        Assert.Equal(1, gauge.NoUsageSteps);
        Assert.Null(gauge.Last);
        Assert.True(gauge.Stale);
    }

    // ---- claude

    [Fact]
    public void A_streamed_main_call_counts_once_from_its_start_delta_and_assistant_events()
    {
        FillGauge gauge = ClaudeGauge();
        Outcome outcome = new() { Fill = gauge };

        Feed(new ClaudeRuntime(), outcome,
            Start("m1", Counts(2000, 0, 17950, 0)),
            Assistant("m1", Counts(2000, 3, 17950, 0)),
            Delta(new JsonObject { ["output_tokens"] = 50 }),
            Assistant("m1", Counts(2000, 50, 17950, 0)));

        Assert.Equal(20000, gauge.Last!.Fill!.Tokens);
        Assert.Equal(0.1, gauge.Last.Fill.Share);
        Assert.Equal(0, gauge.NoUsageSteps);
        Assert.Equal(20000, gauge.Reading.Max!.Tokens);
    }

    [Fact]
    public void A_call_with_no_numbers_is_one_step_in_the_streak_however_many_events_it_has()
    {
        FillGauge gauge = ClaudeGauge();
        Outcome outcome = new() { Fill = gauge };

        Feed(new ClaudeRuntime(), outcome,
            Start("m1", Counts(0, 0, 0, 0)),
            Delta(new JsonObject { ["output_tokens"] = 0 }),
            Assistant("m1", Counts(0, 0, 0, 0)),
            Assistant("m1", Counts(0, 0, 0, 0)));

        Assert.Equal(1, gauge.NoUsageSteps);
        Assert.Null(gauge.Last);
    }

    [Fact]
    public void The_largest_value_of_each_field_is_kept_across_the_events_of_a_call()
    {
        FillGauge gauge = ClaudeGauge();
        Outcome outcome = new() { Fill = gauge };

        // Anthropic: input and cache in message_start, the output only in message_delta (9 + 322 + 4608).
        Feed(new ClaudeRuntime(), outcome, Start("m1", Counts(9, 4, 0, 4608)), Delta(new JsonObject { ["output_tokens"] = 322 }));
        Assert.Equal(4939, gauge.Last!.Fill!.Tokens);

        // z.ai: everything in message_delta (173 + 13 + 1280).
        Feed(new ClaudeRuntime(), outcome, Start("z1", Counts(0, 0, 0, 0)), Delta(Counts(173, 13, 1280, 0)));
        Assert.Equal(1466, gauge.Last.Fill!.Tokens);
    }

    [Fact]
    public void A_call_that_is_never_streamed_counts_once_at_its_first_assistant_event()
    {
        FillGauge gauge = ClaudeGauge();
        Outcome outcome = new() { Fill = gauge };

        Feed(new ClaudeRuntime(), outcome, Assistant("m1", Counts(1000, 100, 8900, 0)), Assistant("m1", Counts(1000, 100, 8900, 0)));
        Assert.Equal(10000, gauge.Last!.Fill!.Tokens);
        Assert.Equal(0, gauge.NoUsageSteps);

        Feed(new ClaudeRuntime(), outcome, Assistant("m2", Counts(0, 0, 0, 0)));
        Assert.Equal(1, gauge.NoUsageSteps);
    }

    [Fact]
    public void Each_main_call_replaces_the_fill_and_the_max_keeps_the_highest()
    {
        FillGauge gauge = ClaudeGauge();
        Outcome outcome = new() { Fill = gauge };
        ClaudeRuntime runtime = new();

        Feed(runtime, outcome, Start("m1", Counts(2000, 0, 38000, 0)), Delta(new JsonObject { ["output_tokens"] = 0 }));
        Feed(runtime, outcome, Start("m2", Counts(1000, 0, 9000, 0)), Delta(new JsonObject { ["output_tokens"] = 0 }));

        Assert.Equal(10000, gauge.Last!.Fill!.Tokens);
        Assert.Equal(40000, gauge.Reading.Max!.Tokens);
    }

    [Fact]
    public void A_sidechain_call_is_ignored_and_does_not_move_the_main_calls_fill()
    {
        FillGauge gauge = ClaudeGauge();
        Outcome outcome = new() { Fill = gauge };

        Feed(new ClaudeRuntime(), outcome,
            Start("m1", Counts(2000, 0, 17950, 0)),
            Start("sub1", Counts(50000, 0, 0, 0), Sub),
            Delta(new JsonObject { ["output_tokens"] = 900 }, Sub),
            Assistant("sub1", Counts(50000, 900, 0, 0), Sub),
            Delta(new JsonObject { ["output_tokens"] = 50 }),
            Assistant("m1", Counts(2000, 50, 17950, 0)));

        Assert.Equal(20000, gauge.Last!.Fill!.Tokens);
        Assert.Equal(0.1, gauge.Last.Fill.Share);
        Assert.Equal(0, gauge.NoUsageSteps);
        Assert.Equal(20000, gauge.Reading.Max!.Tokens);
    }

    [Fact]
    public void A_stream_of_sidechain_lines_only_sets_nothing_and_counts_no_step()
    {
        FillGauge gauge = ClaudeGauge();
        Outcome outcome = new() { Fill = gauge };

        Feed(new ClaudeRuntime(), outcome,
            Start("sub1", Counts(50000, 0, 0, 0), Sub),
            Delta(new JsonObject { ["output_tokens"] = 900 }, Sub),
            Assistant("sub1", Counts(50000, 900, 0, 0), Sub),
            Assistant("sub2", Counts(0, 0, 0, 0), Sub));

        Assert.Null(gauge.Last);
        Assert.Equal(0, gauge.NoUsageSteps);
        Assert.False(gauge.Stale);
    }

    private static string Synthetic(string id, JsonObject usage)
    {
        JsonObject message = new() { ["id"] = id, ["model"] = ClaudeRuntime.SyntheticModel, ["usage"] = usage };
        return new JsonObject { ["type"] = "assistant", ["parent_tool_use_id"] = null, ["message"] = message }.ToJsonString();
    }

    [Fact]
    public void A_synthetic_assistant_message_is_no_step_it_marks_nothing_stale_and_starts_no_streak()
    {
        FillGauge gauge = ClaudeGauge();
        Outcome outcome = new() { Fill = gauge };

        Feed(new ClaudeRuntime(), outcome, Synthetic("syn0", Counts(0, 0, 0, 0)));
        Assert.Equal(0, gauge.Steps);
        Assert.False(gauge.Stale);
        Assert.Null(gauge.Last);

        Feed(new ClaudeRuntime(), outcome, Assistant("m1", Counts(1000, 100, 8900, 0)), Synthetic("syn1", Counts(0, 0, 0, 0)));

        Assert.Equal(1, gauge.Steps);
        Assert.False(gauge.Stale);
        Assert.Equal(0, gauge.NoUsageSteps);
        Assert.Equal(0, gauge.Reading.NoUsageStepsMax);
        Assert.Equal(10000, gauge.Last!.Fill!.Tokens);
    }

    [Fact]
    public void A_synthetic_assistant_messages_usage_is_still_returned_for_pricing()
    {
        Outcome outcome = new() { Fill = ClaudeGauge() };

        Usage? usage = new ClaudeRuntime().Parse(L(Synthetic("syn1", Counts(7, 0, 0, 0))), outcome);

        Assert.Equal(7, usage!.Input);
        Assert.Equal(0, outcome.Fill!.Steps);
    }

    [Fact]
    public void A_missing_parent_tool_use_id_is_the_main_chain_like_a_null_one()
    {
        FillGauge gauge = ClaudeGauge();
        Outcome outcome = new() { Fill = gauge };
        const string Absent = """{"type":"assistant","message":{"id":"m1","model":"claude-haiku-4-5","usage":{"input_tokens":100,"output_tokens":1,"cache_read_input_tokens":0,"cache_creation_input_tokens":0}}}""";

        _ = new ClaudeRuntime().Parse(L(Absent), outcome);

        Assert.Equal(101, gauge.Last!.Fill!.Tokens);
    }

    [Fact]
    public void A_claude_parse_without_a_gauge_does_not_count_and_still_prices_the_call()
    {
        Outcome outcome = new();

        Usage? usage = new ClaudeRuntime().Parse(L(Assistant("m1", Counts(1, 2, 3, 4))), outcome);

        Assert.Null(outcome.Fill);
        Assert.Equal(1, usage!.Input);
    }
}
