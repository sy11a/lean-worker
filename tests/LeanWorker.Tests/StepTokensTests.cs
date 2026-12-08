using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// StepTokens (spec C1): the tokens of one finished step from an opencode 1.x step_finish line, an opencode 2.x
/// session.step.ended event and a Claude usage object; the sum of all five fields; and what is no token numbers.
/// </summary>
public sealed class StepTokensTests
{
    // The shape of tests/LeanWorker.Harness/fixtures/1.19.6/run-lines.json (step_finish), with values.
    private const string V1Line = """
        {"type":"step_finish","timestamp":1790000000000,"sessionID":"ses_1","part":{"id":"prt_1","messageID":"msg_1","sessionID":"ses_1","type":"step-finish","reason":"tool-calls","cost":0,
         "tokens":{"total":152703,"input":721,"output":2343,"reasoning":445,"cache":{"read":149184,"write":10}}}}
        """;

    private const string V2Event = """
        {"type":"session.step.ended","data":{"sessionID":"ses_1","finish":"stop","tokens":{"input":10000,"output":5,"reasoning":7,"cache":{"read":20000,"write":3}}}}
        """;

    private static JsonObject L(string json) => JsonNode.Parse(json)!.AsObject();

    [Fact]
    public void A_v1_step_finish_gives_the_five_fields_and_ignores_total()
    {
        StepTokens t = StepTokens.FromV1StepFinish(L(V1Line))!;

        Assert.Equal(new StepTokens(721, 2343, 445, 149184, 10), t);
        Assert.Equal(152703, t.Sum);
    }

    [Fact]
    public void A_v2_step_ended_event_gives_the_five_fields()
    {
        StepTokens t = StepTokens.FromV2StepEnded(L(V2Event))!;

        Assert.Equal(new StepTokens(10000, 5, 7, 20000, 3), t);
        Assert.Equal(30015, t.Sum);
    }

    [Fact]
    public void Claude_usage_gives_input_output_cache_read_and_cache_write_with_no_reasoning()
    {
        StepTokens t = StepTokens.FromClaudeUsage(L("""{"input_tokens":2,"output_tokens":4,"cache_read_input_tokens":5215,"cache_creation_input_tokens":4627,"service_tier":"standard"}"""))!;

        Assert.Equal(new StepTokens(2, 4, 0, 5215, 4627), t);
        Assert.Equal(9848, t.Sum);
    }

    [Theory]
    [InlineData("""{"type":"step_finish","part":{"id":"p1"}}""")]
    [InlineData("""{"type":"step_finish"}""")]
    [InlineData("""{"type":"step_finish","part":{"tokens":null}}""")]
    [InlineData("""{"type":"step_finish","part":{"tokens":5}}""")]
    [InlineData("""{"type":"step_finish","part":"x"}""")]
    public void A_v1_line_without_tokens_gives_null(string line) => Assert.Null(StepTokens.FromV1StepFinish(L(line)));

    [Theory]
    [InlineData("""{"type":"session.step.ended","data":{"finish":"stop"}}""")]
    [InlineData("""{"type":"session.step.ended"}""")]
    [InlineData("""{"type":"session.step.ended","data":{"tokens":[1]}}""")]
    public void A_v2_event_without_tokens_gives_null(string evt) => Assert.Null(StepTokens.FromV2StepEnded(L(evt)));

    [Fact]
    public void A_single_missing_field_counts_as_0()
    {
        Assert.Equal(new StepTokens(5, 0, 0, 0, 0), StepTokens.FromV1StepFinish(L("""{"part":{"tokens":{"input":5}}}""")));
        Assert.Equal(new StepTokens(0, 6, 0, 0, 0), StepTokens.FromV1StepFinish(L("""{"part":{"tokens":{"output":6,"cache":{"read":0,"write":0}}}}""")));
        Assert.Equal(new StepTokens(1, 2, 3, 40, 0), StepTokens.FromV1StepFinish(L("""{"part":{"tokens":{"input":1,"output":2,"reasoning":3,"cache":{"read":40}}}}""")));
        Assert.Equal(new StepTokens(1, 2, 3, 0, 50), StepTokens.FromV2StepEnded(L("""{"data":{"tokens":{"input":1,"output":2,"reasoning":3,"cache":{"write":50}}}}""")));
        Assert.Equal(new StepTokens(0, 0, 0, 0, 0), StepTokens.FromV2StepEnded(L("""{"data":{"tokens":{}}}""")));
        Assert.Equal(new StepTokens(0, 9, 0, 0, 0), StepTokens.FromClaudeUsage(L("""{"output_tokens":9}""")));
        Assert.Equal(new StepTokens(0, 0, 0, 0, 0), StepTokens.FromClaudeUsage([]));
    }

    // The five opencode fields set to 7, the one named set to the raw JSON value instead.
    private static string OpencodeTokens(string field, string value)
    {
        string F(string name) => name == field ? value : "7";
        return "{\"input\":" + F("input") + ",\"output\":" + F("output") + ",\"reasoning\":" + F("reasoning")
            + ",\"cache\":{\"read\":" + F("read") + ",\"write\":" + F("write") + "}}";
    }

    // The five fields 7, the one named <paramref name="expected"/>.
    private static StepTokens Sevens(string field, long expected)
    {
        return new(field is "input" or "input_tokens" ? expected : 7, field is "output" or "output_tokens" ? expected : 7,
            field is "reasoning" ? expected : 7, field is "read" or "cache_read_input_tokens" ? expected : 7,
            field is "write" or "cache_creation_input_tokens" ? expected : 7);
    }

    /// <summary>
    /// M1 (issue #185): a field that is not a non-negative integer reads as 0 (a fraction truncated, as the meter's
    /// Json.Num reads it), and the step's other fields still count; the step is never null for it.
    /// </summary>
    [Theory]
    [InlineData("\"5\"", 0)]
    [InlineData("1.5", 1)]
    [InlineData("-1", 0)]
    [InlineData("null", 0)]
    [InlineData("true", 0)]
    [InlineData("[1]", 0)]
    [InlineData("{}", 0)]
    public void A_value_that_is_not_a_non_negative_integer_reads_as_0_and_the_other_fields_count(string value, long expected)
    {
        foreach (string field in new[] { "input", "output", "reasoning", "read", "write" })
        {
            string tokens = OpencodeTokens(field, value);
            Assert.Equal(Sevens(field, expected), StepTokens.FromV1StepFinish(L("{\"part\":{\"tokens\":" + tokens + "}}")));
            Assert.Equal(Sevens(field, expected), StepTokens.FromV2StepEnded(L("{\"data\":{\"tokens\":" + tokens + "}}")));
        }

        string[] claude = ["input_tokens", "output_tokens", "cache_read_input_tokens", "cache_creation_input_tokens"];
        foreach (string field in claude)
        {
            string usage = "{" + string.Join(',', claude.Select(k => "\"" + k + "\":" + (k == field ? value : "7"))) + "}";
            Assert.Equal(Sevens(field, expected) with { Reasoning = 0 }, StepTokens.FromClaudeUsage(L(usage)));
            // The transcript fill's reader keeps the old rule: such a line is skipped (null).
            Assert.Null(StepTokens.FromClaudeUsageStrict(L(usage)));
        }
    }

    [Theory]
    [InlineData("null")]
    [InlineData("5")]
    [InlineData("\"x\"")]
    [InlineData("[1]")]
    public void A_cache_that_is_not_an_object_reads_as_no_cache(string cache)
    {
        Assert.Equal(new StepTokens(1, 2, 0, 0, 0), StepTokens.FromV1StepFinish(L("{\"part\":{\"tokens\":{\"input\":1,\"output\":2,\"cache\":" + cache + "}}}")));
        Assert.Equal(new StepTokens(1, 2, 0, 0, 0), StepTokens.FromV2StepEnded(L("{\"data\":{\"tokens\":{\"input\":1,\"output\":2,\"cache\":" + cache + "}}}")));
    }

    [Fact]
    public void One_bad_field_does_not_spoil_a_step_with_good_ones()
    {
        StepTokens t = StepTokens.FromV1StepFinish(L("""{"part":{"tokens":{"input":100,"output":"7","reasoning":0,"cache":{"read":1,"write":1}}}}"""))!;

        Assert.Equal(new StepTokens(100, 0, 0, 1, 1), t);
        Assert.False(t.IsEmpty);
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("-1000000")]
    [InlineData("-0.5")]
    public void A_negative_field_reads_as_0(string value)
    {
        Assert.Equal(new StepTokens(0, 5, 0, 0, 0), StepTokens.FromV1StepFinish(L("{\"part\":{\"tokens\":{\"input\":" + value + ",\"output\":5}}}")));
        Assert.Equal(new StepTokens(0, 5, 0, 0, 0), StepTokens.FromClaudeUsage(L("{\"input_tokens\":" + value + ",\"output_tokens\":5}")));
        // Alone, it leaves a step without numbers.
        Assert.True(StepTokens.FromV2StepEnded(L("{\"data\":{\"tokens\":{\"input\":" + value + "}}}"))!.IsEmpty);
    }

    [Theory]
    [InlineData("0.5")]
    [InlineData("0.001")]
    [InlineData("1e-3")]
    public void A_positive_fraction_below_1_makes_a_step_with_numbers(string value)
    {
        StepTokens v1 = StepTokens.FromV1StepFinish(L("{\"part\":{\"tokens\":{\"input\":0,\"output\":" + value + "}}}"))!;
        StepTokens v2 = StepTokens.FromV2StepEnded(L("{\"data\":{\"tokens\":{\"cache\":{\"read\":" + value + "}}}}"))!;
        StepTokens claude = StepTokens.FromClaudeUsage(L("{\"input_tokens\":0,\"cache_creation_input_tokens\":" + value + "}"))!;

        Assert.Equal(new StepTokens(0, 1, 0, 0, 0), v1);
        Assert.Equal(new StepTokens(0, 0, 0, 1, 0), v2);
        Assert.Equal(new StepTokens(0, 0, 0, 0, 1), claude);
        Assert.False(v1.IsEmpty || v2.IsEmpty || claude.IsEmpty);
    }

    [Theory]
    [InlineData("2.9", 2)]
    [InlineData("1000000.5", 1000000)]
    [InlineData("1e3", 1000)]
    [InlineData("7.75", 7)]
    [InlineData("1e30", Json.TokenCeiling)]
    public void A_fraction_or_exponent_above_1_is_truncated(string value, long expected) =>
        Assert.Equal(new StepTokens(expected, 0, 0, 0, 0), StepTokens.FromV1StepFinish(L("{\"part\":{\"tokens\":{\"input\":" + value + "}}}")));

    /// <summary>
    /// Issue #217: a count is clamped into [0, <see cref="Json.TokenCeiling"/>], so no sum of fields can wrap negative.
    /// </summary>
    [Theory]
    [InlineData("-9223372036854775808", 0)]
    [InlineData("-1e30", 0)]
    [InlineData("999999999999999", 999999999999999)]
    [InlineData("1000000000000001", Json.TokenCeiling)]
    [InlineData("9223372036854775807", Json.TokenCeiling)]
    public void A_count_is_clamped_between_0_and_the_ceiling(string value, long expected)
    {
        StepTokens step = StepTokens.FromV1StepFinish(L("{\"part\":{\"tokens\":{\"input\":" + value + "}}}"))!;

        Assert.Equal(new StepTokens(expected, 0, 0, 0, 0), step);
    }

    [Fact]
    public void Claude_usage_with_only_bad_fields_is_an_empty_step_not_null()
    {
        StepTokens? t = StepTokens.FromClaudeUsage(L("""{"input_tokens":null,"output_tokens":"9","cache_read_input_tokens":-3,"cache_creation_input_tokens":[1]}"""));

        Assert.Equal(new StepTokens(0, 0, 0, 0, 0), t);
        Assert.True(t!.IsEmpty);
    }

    [Theory]
    [InlineData("""{"input_tokens":5,"output_tokens":6,"cache_read_input_tokens":7,"cache_creation_input_tokens":8}""")]
    [InlineData("""{"output_tokens":6}""")]
    [InlineData("{}")]
    public void The_strict_claude_reader_gives_what_the_lenient_one_gives_for_a_good_usage(string usage) =>
        Assert.Equal(StepTokens.FromClaudeUsage(L(usage)), StepTokens.FromClaudeUsageStrict(L(usage)));

    [Theory]
    [InlineData("""{"input_tokens":5,"output_tokens":null}""")]
    [InlineData("""{"input_tokens":5,"cache_read_input_tokens":"7"}""")]
    [InlineData("""{"input_tokens":5,"cache_creation_input_tokens":0.5}""")]
    [InlineData("""{"input_tokens":-5}""")]
    [InlineData("""{"input_tokens":1e30}""")]
    public void The_strict_claude_reader_gives_null_on_any_bad_field(string usage)
    {
        Assert.Null(StepTokens.FromClaudeUsageStrict(L(usage)));
        Assert.NotNull(StepTokens.FromClaudeUsage(L(usage)));
    }

    [Fact]
    public void A_zero_is_a_number_and_gives_an_empty_step()
    {
        StepTokens t = StepTokens.FromV1StepFinish(L("""{"part":{"tokens":{"input":0,"output":0,"reasoning":0,"cache":{"read":0,"write":0}}}}"""))!;

        Assert.True(t.IsEmpty);
        Assert.Equal(0, t.Sum);
    }

    [Theory]
    [InlineData(1, 0, 0, 0, 0)]
    [InlineData(0, 1, 0, 0, 0)]
    [InlineData(0, 0, 1, 0, 0)]
    [InlineData(0, 0, 0, 1, 0)]
    [InlineData(0, 0, 0, 0, 1)]
    public void Any_one_non_zero_field_is_not_empty_and_counts_in_the_sum(long input, long output, long reasoning, long read, long write)
    {
        StepTokens t = new(input, output, reasoning, read, write);

        Assert.False(t.IsEmpty);
        Assert.Equal(1, t.Sum);
    }

    [Fact]
    public void The_sum_has_all_five_fields_output_and_reasoning_included() =>
        Assert.Equal(1 + 20 + 300 + 4000 + 50000, new StepTokens(1, 20, 300, 4000, 50000).Sum);

    [Theory]
    [InlineData(long.MaxValue, 1, 0, 0, 0)]
    [InlineData(long.MaxValue, long.MaxValue, long.MaxValue, long.MaxValue, long.MaxValue)]
    [InlineData(0, 0, 0, long.MaxValue, long.MaxValue)]
    [InlineData(long.MaxValue - 1, 1, 0, 0, 0)]
    public void The_sum_saturates_at_the_largest_long(long input, long output, long reasoning, long read, long write) =>
        Assert.Equal(long.MaxValue, new StepTokens(input, output, reasoning, read, write).Sum);
}
