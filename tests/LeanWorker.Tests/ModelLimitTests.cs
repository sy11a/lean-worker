using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// ModelLimit and ModelLimits (spec C1, C5): the fill's divisor, the limit of a model in a GET /api/model answer
/// (opencode 2.4.2) or in a v1 provider block, and the precedence of the runtime's limit over the context-line
/// window.
/// </summary>
public sealed class ModelLimitTests : IDisposable
{
    // The shape of 2.4.2's GET /api/model (tests/LeanWorker.Harness/LimitCases.cs measured it).
    private const string Answer = """
        {"data":[
          {"providerID":"stub","modelID":"stub-model","name":"stub-model","limit":{"context":200000,"output":8192}},
          {"providerID":"zai-coding-plan","modelID":"glm-5.3","limit":{"context":222222,"input":200000,"output":22222}},
          {"providerID":"zai-coding-plan","modelID":"glm-5.3-flash","limit":{"context":233333,"output":23333}},
          {"providerID":"broken","modelID":"no-limit"},
          {"providerID":"broken","modelID":"zero","limit":{"context":0,"output":5}},
          {"providerID":"broken","modelID":"text","limit":{"context":"200000"}},
          {"providerID":"broken","modelID":"input-only","limit":{"input":1000,"output":5}}
        ]}
        """;

    private readonly ContextLineFiles _files = new();

    public void Dispose() => _files.Dispose();

    private static ModelLimit Api(string providerModel) => ModelLimits.FromApiModel(JsonNode.Parse(Answer), providerModel);

    private static ContextLineResolution Line(long? window, string? windowSource) =>
        new("a/b", 0.40, window, "default (built-in)", windowSource);

    // ---- ModelLimit

    [Theory]
    [InlineData(null, 200000L, 200000L)]
    [InlineData(100000L, 200000L, 100000L)]
    [InlineData(300000L, 200000L, 200000L)]
    [InlineData(200000L, 200000L, 200000L)]
    [InlineData(0L, 200000L, 200000L)]
    [InlineData(-5L, 200000L, 200000L)]
    [InlineData(null, null, null)]
    [InlineData(100000L, null, null)]
    [InlineData(null, 0L, null)]
    [InlineData(100000L, 0L, null)]
    [InlineData(100000L, -1L, null)]
    public void The_divisor_is_the_smaller_of_input_and_context_and_unknown_without_a_context(long? input, long? context, long? divisor)
    {
        ModelLimit limit = new(input, context, "src");

        Assert.Equal(divisor, limit.Divisor);
        Assert.Equal(divisor is not null, limit.IsKnown);
    }

    [Fact]
    public void Unknown_has_no_divisor_and_says_why()
    {
        ModelLimit limit = ModelLimit.Unknown("because");

        Assert.Null(limit.Divisor);
        Assert.False(limit.IsKnown);
        Assert.Equal("because", limit.Source);
    }

    // ---- FromApiModel

    [Fact]
    public void A_listed_model_gives_its_context_with_no_input()
    {
        ModelLimit limit = Api("stub/stub-model");

        Assert.Equal(new ModelLimit(Input: null, 200000, ModelLimits.Server), limit);
        Assert.Equal(200000, limit.Divisor);
    }

    [Fact]
    public void A_listed_model_with_an_input_limit_divides_by_the_smaller()
    {
        ModelLimit limit = Api("zai-coding-plan/glm-5.3");

        Assert.Equal(new ModelLimit(200000, 222222, "server"), limit);
        Assert.Equal(200000, limit.Divisor);
        Assert.Equal(233333, Api("zai-coding-plan/glm-5.3-flash").Divisor);
    }

    [Fact]
    public void A_model_that_is_not_listed_is_unknown_never_zero()
    {
        ModelLimit limit = Api("minimax-coding-plan/MiniMax-M3");

        Assert.False(limit.IsKnown);
        Assert.Null(limit.Context);
        Assert.Equal("server: minimax-coding-plan/MiniMax-M3 not listed", limit.Source);
    }

    [Theory]
    [InlineData("STUB/stub-model")]
    [InlineData("stub/stub")]
    [InlineData("stub-model")]
    [InlineData("stub/stub-model/")]
    public void The_match_is_on_provider_slash_model_exactly(string providerModel) => Assert.False(Api(providerModel).IsKnown);

    [Fact]
    public void An_empty_data_array_lists_no_model()
    {
        ModelLimit limit = ModelLimits.FromApiModel(JsonNode.Parse("""{"data":[]}"""), "stub/stub-model");

        Assert.False(limit.IsKnown);
        Assert.Equal("server: stub/stub-model not listed", limit.Source);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{"data":null}""")]
    [InlineData("""{"data":{"a":1}}""")]
    [InlineData("\"x\"")]
    public void An_answer_without_a_model_list_is_unknown(string answer)
    {
        ModelLimit limit = ModelLimits.FromApiModel(JsonNode.Parse(answer), "stub/stub-model");

        Assert.False(limit.IsKnown);
        Assert.Equal("server: no model list in the answer", limit.Source);
    }

    [Fact]
    public void A_missing_answer_is_unknown() => Assert.False(ModelLimits.FromApiModel(answer: null, "stub/stub-model").IsKnown);

    [Theory]
    [InlineData("broken/no-limit", "server: no limit")]
    [InlineData("broken/zero", "server: no context limit")]
    [InlineData("broken/text", "server: no context limit")]
    [InlineData("broken/input-only", "server: no context limit")]
    public void A_listed_model_without_a_usable_context_is_unknown(string providerModel, string source)
    {
        ModelLimit limit = Api(providerModel);

        Assert.False(limit.IsKnown);
        Assert.Equal(source, limit.Source);
    }

    // ---- FromV1ProviderBlock

    [Fact]
    public void A_v1_model_entry_gives_its_limit_from_the_opencode_config()
    {
        JsonObject entry = JsonNode.Parse("""{"name":"GLM-5.3","limit":{"context":222222,"input":200000,"output":22222}}""")!.AsObject();

        ModelLimit limit = ModelLimits.FromV1ProviderBlock(entry);

        Assert.Equal(new ModelLimit(200000, 222222, ModelLimits.OpencodeConfig), limit);
        Assert.Equal("opencode config", limit.Source);
    }

    [Fact]
    public void A_v1_model_entry_with_only_a_context_divides_by_it() =>
        Assert.Equal(111111, ModelLimits.FromV1ProviderBlock(JsonNode.Parse("""{"limit":{"context":111111,"output":5}}""")!.AsObject()).Divisor);

    [Theory]
    [InlineData("""{"name":"x"}""", "opencode config: no limit")]
    [InlineData("""{"limit":{"output":5}}""", "opencode config: no context limit")]
    [InlineData("""{"limit":{"context":0}}""", "opencode config: no context limit")]
    [InlineData("""{"limit":{"context":-9}}""", "opencode config: no context limit")]
    [InlineData("""{"limit":{"input":9000}}""", "opencode config: no context limit")]
    [InlineData("""{"limit":5}""", "opencode config: no limit")]
    public void A_v1_model_entry_without_a_usable_context_is_unknown(string entry, string source)
    {
        ModelLimit limit = ModelLimits.FromV1ProviderBlock(JsonNode.Parse(entry)!.AsObject());

        Assert.False(limit.IsKnown);
        Assert.Equal(source, limit.Source);
    }

    [Fact]
    public void A_missing_v1_model_entry_is_unknown()
    {
        ModelLimit limit = ModelLimits.FromV1ProviderBlock(modelEntry: null);

        Assert.False(limit.IsKnown);
        Assert.Equal("opencode config: no limit", limit.Source);
    }

    // ---- Resolve

    [Fact]
    public void A_known_runtime_limit_wins_over_the_window()
    {
        ModelLimit runtime = new(Input: null, 150000, ModelLimits.Server);

        ModelLimit limit = ModelLimits.Resolve(runtime, Line(window: 999999, ContextLine.Shipped));

        Assert.Same(runtime, limit);
        Assert.Equal(150000, limit.Divisor);
        Assert.Equal("server", limit.Source);
    }

    [Theory]
    [InlineData(ContextLine.Shipped, "context-line.json window (shipped)")]
    [InlineData(ContextLine.User, "context-line.json window (user)")]
    [InlineData(null, "context-line.json window (user)")]
    public void An_unknown_runtime_limit_falls_back_to_the_window_and_names_its_source(string? windowSource, string source)
    {
        ModelLimit limit = ModelLimits.Resolve(ModelLimit.Unknown("server: a/b not listed"), Line(window: 200000, windowSource));

        Assert.Equal(new ModelLimit(Input: null, 200000, source), limit);
        Assert.Equal(200000, limit.Divisor);
    }

    [Fact]
    public void No_runtime_limit_at_all_uses_the_window()
    {
        ModelLimit limit = ModelLimits.Resolve(runtime: null, Line(window: 1000000, ContextLine.Shipped));

        Assert.Equal(1000000, limit.Divisor);
        Assert.Equal("context-line.json window (shipped)", limit.Source);
    }

    [Fact]
    public void A_runtime_limit_with_no_context_is_not_known_so_the_window_is_used()
    {
        ModelLimit limit = ModelLimits.Resolve(new ModelLimit(Input: 5000, Context: null, "opencode config"), Line(window: 8000, ContextLine.User));

        Assert.Equal(8000, limit.Divisor);
    }

    [Fact]
    public void Neither_source_is_unknown_and_says_what_was_tried()
    {
        ModelLimit withRuntime = ModelLimits.Resolve(ModelLimit.Unknown("server: a/b not listed"), Line(window: null, windowSource: null));
        ModelLimit without = ModelLimits.Resolve(runtime: null, Line(window: null, windowSource: null));

        Assert.False(withRuntime.IsKnown);
        Assert.Equal("server: a/b not listed; no context-line.json window", withRuntime.Source);
        Assert.False(without.IsKnown);
        Assert.Equal("no runtime limit; no context-line.json window", without.Source);
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(-3L)]
    public void A_window_that_is_not_positive_is_no_window(long window) =>
        Assert.False(ModelLimits.Resolve(runtime: null, Line(window, ContextLine.User)).IsKnown);

    [Fact]
    public void Resolve_with_a_context_line_reads_the_window_of_the_model_entry_and_the_user_overlay_wins()
    {
        _ = _files.WriteShipped("""{"schema":1,"default":0.40,"models":{"a/b":{"window":1000000},"c/d":{"window":300000}}}""")
            .WriteUser("""{"schema":1,"models":{"a/b":{"window":400000}}}""");
        ContextLine line = _files.Load();

        ModelLimit user = ModelLimits.Resolve(runtime: null, line, "a/b");
        ModelLimit shipped = ModelLimits.Resolve(runtime: null, line, "c/d");
        ModelLimit none = ModelLimits.Resolve(runtime: null, line, "e/f");
        ModelLimit server = ModelLimits.Resolve(new ModelLimit(Input: null, 5000, ModelLimits.Server), line, "a/b");

        Assert.Equal((400000L, "context-line.json window (user)"), (user.Divisor, user.Source));
        Assert.Equal((300000L, "context-line.json window (shipped)"), (shipped.Divisor, shipped.Source));
        Assert.False(none.IsKnown);
        Assert.Equal((5000L, "server"), (server.Divisor, server.Source));
    }
}
