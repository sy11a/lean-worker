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

    [Theory]
    [InlineData("\"5\"")]
    [InlineData("1.5")]
    [InlineData("-1")]
    [InlineData("null")]
    [InlineData("true")]
    [InlineData("[1]")]
    [InlineData("{}")]
    public void A_value_that_is_not_a_non_negative_integer_gives_null_for_every_field(string value)
    {
        foreach (string field in new[] { "input", "output", "reasoning" })
        {
            Assert.Null(StepTokens.FromV1StepFinish(L("{\"part\":{\"tokens\":{\"" + field + "\":" + value + "}}}")));
            Assert.Null(StepTokens.FromV2StepEnded(L("{\"data\":{\"tokens\":{\"" + field + "\":" + value + "}}}")));
        }

        foreach (string field in new[] { "read", "write" })
        {
            Assert.Null(StepTokens.FromV1StepFinish(L("{\"part\":{\"tokens\":{\"cache\":{\"" + field + "\":" + value + "}}}}")));
            Assert.Null(StepTokens.FromV2StepEnded(L("{\"data\":{\"tokens\":{\"cache\":{\"" + field + "\":" + value + "}}}}")));
        }

        foreach (string field in new[] { "input_tokens", "output_tokens", "cache_read_input_tokens", "cache_creation_input_tokens" })
        {
            Assert.Null(StepTokens.FromClaudeUsage(L("{\"" + field + "\":" + value + "}")));
        }
    }

    [Theory]
    [InlineData("null")]
    [InlineData("5")]
    [InlineData("\"x\"")]
    public void A_cache_that_is_not_an_object_gives_null(string cache) =>
        Assert.Null(StepTokens.FromV1StepFinish(L("{\"part\":{\"tokens\":{\"input\":1,\"cache\":" + cache + "}}}")));

    [Fact]
    public void One_bad_field_spoils_a_step_with_good_ones() =>
        Assert.Null(StepTokens.FromV1StepFinish(L("""{"part":{"tokens":{"input":100,"output":"7","reasoning":0,"cache":{"read":1,"write":1}}}}""")));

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
