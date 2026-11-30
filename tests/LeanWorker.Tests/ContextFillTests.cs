using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// ContextFill and Fill (spec C1, C5): the share is the last step's five-field sum over the model's divisor; an
/// unknown limit is a C5 error that names the model; the record's form of a fill.
/// </summary>
public sealed class ContextFillTests
{
    [Fact]
    public void The_share_is_the_sum_over_the_divisor_with_the_limits_source()
    {
        StepTokens step = new(Input: 10000, Output: 5, Reasoning: 7, CacheRead: 20000, CacheWrite: 3);
        ModelLimit limit = new(Input: null, 200000, ModelLimits.Server);

        FillResult result = ContextFill.Compute(step, limit, "stub/stub-model");

        Assert.False(result.IsError);
        Assert.Null(result.Rule);
        Assert.Null(result.Error);
        Fill fill = result.Fill!;
        Assert.Equal(30015, fill.Tokens);
        Assert.Equal(200000, fill.Divisor);
        Assert.Equal(30015d / 200000d, fill.Share);
        Assert.Equal("server", fill.Source);
    }

    [Fact]
    public void The_divisor_is_the_smaller_of_input_and_context()
    {
        FillResult result = ContextFill.Compute(new StepTokens(50000, 0, 0, 0, 0), new ModelLimit(100000, 200000, "opencode config"), "p/m");

        Assert.Equal(100000, result.Fill!.Divisor);
        Assert.Equal(0.5, result.Fill.Share);
        Assert.Equal("opencode config", result.Fill.Source);
    }

    [Fact]
    public void Output_reasoning_and_both_cache_fields_count()
    {
        FillResult result = ContextFill.Compute(new StepTokens(1, 2, 4, 8, 16), new ModelLimit(Input: null, 31, "src"), "p/m");

        Assert.Equal(31, result.Fill!.Tokens);
        Assert.Equal(1.0, result.Fill.Share);
    }

    [Fact]
    public void A_step_above_the_limit_is_a_share_above_1() =>
        Assert.Equal(1.5, ContextFill.Compute(new StepTokens(150, 0, 0, 0, 0), new ModelLimit(Input: null, 100, "src"), "p/m").Fill!.Share);

    [Fact]
    public void An_empty_step_is_a_share_of_0() =>
        Assert.Equal(0d, ContextFill.Compute(new StepTokens(0, 0, 0, 0, 0), new ModelLimit(Input: null, 100, "src"), "p/m").Fill!.Share);

    [Theory]
    [InlineData(null, null)]
    [InlineData(null, 0L)]
    [InlineData(100000L, null)]
    public void An_unknown_limit_is_the_C5_error_naming_the_model(long? input, long? context)
    {
        FillResult result = ContextFill.Compute(new StepTokens(1, 1, 1, 1, 1), new ModelLimit(input, context, "server: x not listed"), "minimax-coding-plan/MiniMax-M3");

        Assert.True(result.IsError);
        Assert.Null(result.Fill);
        Assert.Equal("C5", result.Rule);
        Assert.Equal("no context limit for minimax-coding-plan/MiniMax-M3", result.Error);
    }

    [Fact]
    public void The_C5_message_of_a_launch_is_the_same_text_with_the_model_cleaned()
    {
        Assert.Equal("no context limit for a/b", ContextFill.UnknownLimitMessage("a/b"));
        Assert.DoesNotContain('\u001b', ContextFill.UnknownLimitMessage("a\u001b[31m/b"));
        Assert.Equal("C5", ContextFill.UnknownLimitRule);
    }

    [Fact]
    public void The_record_of_a_fill_rounds_the_share_to_4_places_and_carries_the_line_and_source()
    {
        JsonObject json = new Fill(0.123456, 123456, 1000000, "server").ToJson(0.4);

        Assert.Equal(["share", "tokens", "divisor", "line", "source"], json.Select(kv => kv.Key), StringComparer.Ordinal);
        Assert.Equal(0.1235, json["share"]!.GetValue<double>());
        Assert.Equal(123456, json["tokens"]!.GetValue<long>());
        Assert.Equal(1000000, json["divisor"]!.GetValue<long>());
        Assert.Equal(0.4, json["line"]!.GetValue<double>());
        Assert.Equal("server", json["source"]!.GetValue<string>());
    }

    [Fact]
    public void A_failed_result_has_no_fill()
    {
        FillResult failed = FillResult.Failed("C5", "no context limit for a/b");

        Assert.True(failed.IsError);
        Assert.Null(failed.Fill);
        Assert.Equal(("C5", "no context limit for a/b"), (failed.Rule, failed.Error));
    }
}
