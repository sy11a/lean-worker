using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// "context-line fill --transcript" (spec C4), through the context-line command entry: the --json shape and the
/// plain line, the model from the transcript or --model (an alias resolving), and the exits 2 (C5, C3, no model, a
/// missing transcript).
/// </summary>
public sealed class ContextLineFillCommandTests : IDisposable
{
    private readonly ContextLineFiles _files = new();

    public ContextLineFillCommandTests()
    {
        _ = _files.WriteShipped(new JsonObject
        {
            ["schema"] = 1,
            ["default"] = 0.40,
            ["models"] = new JsonObject
            {
                ["anthropic/claude-opus-5-5"] = new JsonObject { ["window"] = 1000000 },
                ["anthropic/claude-test-1"] = new JsonObject { ["window"] = 1000 },
                ["acme/m"] = new JsonObject { ["line"] = 0.30, ["window"] = 2000 },
                // An index initializer: when the alias resolves to claude-opus-5-5 it overwrites that entry alike.
                [FillGauge.Key("anthropic", OpusAlias)] = new JsonObject { ["window"] = 1000000 },
            },
        }.ToJsonString());
    }

    public void Dispose() => _files.Dispose();

    /// <summary>
    /// What "opus" resolves to through the price book the command reads.
    /// </summary>
    private static string OpusAlias => Commands.LoadPrices(new Dictionary<string, string?>(StringComparer.Ordinal)).ResolveAlias("anthropic", "opus");

    private string Transcript(params string[] lines)
    {
        string path = Path.Combine(_files.Root, "transcript.jsonl");
        File.WriteAllText(path, string.Join('\n', lines));
        return path;
    }

    private string Fixture() => Transcript(ClaudeTranscriptFillTests.Fixture);

    private (int Code, string Out, string Err) Run(params string[] args) => RunWith(_files.Shipped, args);

    private (int Code, string Out, string Err) RunWith(string shipped, params string[] args)
    {
        using StringWriter stdout = new();
        using StringWriter stderr = new();
        int code = Commands.ContextLineCommand(["fill", .. args], stdout, stderr, _files.Config, shipped);
        return (code, stdout.ToString(), stderr.ToString());
    }

    private static string Only(string output)
    {
        string[] lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        return Assert.Single(lines);
    }

    // ---- output

    [Fact]
    public void Json_has_the_shape_and_values_of_the_last_call_after_the_compaction()
    {
        (int code, string output, string err) = Run("--transcript", Fixture(), "--json");

        Assert.Equal(0, code);
        Assert.Equal(string.Empty, err);
        JsonObject doc = JsonNode.Parse(Only(output))!.AsObject();
        Assert.Equal(["schema", "model", "tokens", "window", "share", "line", "source", "at_or_above_line", "compacted_before", "compacted_after", "steps_since_compaction"],
            doc.Select(kv => kv.Key), StringComparer.Ordinal);
        Assert.Equal(1, (int)doc["schema"]!);
        Assert.Equal("anthropic/claude-opus-5-5", (string)doc["model"]!);
        Assert.Equal(231000, (long)doc["tokens"]!);
        Assert.Equal(1000000, (long)doc["window"]!);
        Assert.Equal(0.231, (double)doc["share"]!);
        Assert.Equal(0.40, (double)doc["line"]!);
        Assert.Equal("default (shipped)", (string)doc["source"]!["line"]!);
        Assert.Equal("shipped", (string)doc["source"]!["window"]!);
        Assert.False((bool)doc["at_or_above_line"]!);
        Assert.Equal(305962, (long)doc["compacted_before"]!);
        Assert.Equal(17532, (long)doc["compacted_after"]!);
        Assert.Equal(2, (long)doc["steps_since_compaction"]!);
    }

    [Fact]
    public void Plain_is_one_line_with_the_fill_the_line_and_the_model()
    {
        (int code, string output, string err) = Run("--transcript", Fixture());

        Assert.Equal(0, code);
        Assert.Equal(string.Empty, err);
        Assert.Equal("fill 23% (231000 / 1000000) line 40% anthropic/claude-opus-5-5", Only(output));
    }

    [Fact]
    public void The_real_shipped_file_gives_the_opus_window()
    {
        (int code, string output, _) = RunWith(ContextLine.ShippedPath(), "--transcript", Fixture(), "--json");

        Assert.Equal(0, code);
        JsonObject doc = JsonNode.Parse(output)!.AsObject();
        Assert.Equal(1000000, (long)doc["window"]!);
        Assert.Equal("shipped", (string)doc["source"]!["window"]!);
    }

    [Fact]
    public void A_fill_at_the_line_is_at_or_above_it()
    {
        string path = Transcript(ClaudeTranscriptFillTests.CallOf("a", 400, "claude-test-1"));

        (int code, string json, _) = Run("--transcript", path, "--json");
        (_, string plain, _) = Run("--transcript", path);

        Assert.Equal(0, code);
        JsonObject doc = JsonNode.Parse(json)!.AsObject();
        Assert.Equal(0.4, (double)doc["share"]!);
        Assert.True((bool)doc["at_or_above_line"]!);
        Assert.Equal("fill 40% (400 / 1000) line 40% anthropic/claude-test-1 at or above the line", Only(plain));
    }

    [Fact]
    public void A_fill_just_below_the_line_is_not_at_or_above_it()
    {
        string path = Transcript(ClaudeTranscriptFillTests.CallOf("a", 399, "claude-test-1"));

        (_, string json, _) = Run("--transcript", path, "--json");
        (_, string plain, _) = Run("--transcript", path);

        Assert.False((bool)JsonNode.Parse(json)!["at_or_above_line"]!);
        Assert.DoesNotContain("at or above", plain, StringComparison.Ordinal);
    }

    [Fact]
    public void No_step_since_the_compaction_gives_null_tokens_share_and_mark()
    {
        string path = Transcript(ClaudeTranscriptFillTests.CallOf("old", 300000), ClaudeTranscriptFillTests.Boundary(305962, 17532));

        (int code, string json, _) = Run("--transcript", path, "--json");
        (_, string plain, _) = Run("--transcript", path);

        Assert.Equal(0, code);
        JsonObject doc = JsonNode.Parse(json)!.AsObject();
        Assert.True(doc.ContainsKey("tokens"));
        Assert.Null(doc["tokens"]);
        Assert.Null(doc["share"]);
        Assert.Null(doc["at_or_above_line"]);
        Assert.Equal(0, (long)doc["steps_since_compaction"]!);
        Assert.Equal(305962, (long)doc["compacted_before"]!);
        Assert.Equal(17532, (long)doc["compacted_after"]!);
        Assert.Equal("anthropic/claude-opus-5-5", (string)doc["model"]!);
        Assert.Equal("fill - (no step since the compaction at 305962 tokens; window 1000000) line 40% anthropic/claude-opus-5-5", Only(plain));
    }

    [Fact]
    public void Without_a_compaction_compacted_before_and_after_are_null()
    {
        (_, string json, _) = Run("--transcript", Transcript(ClaudeTranscriptFillTests.CallOf("a", 1000)), "--json");

        JsonObject doc = JsonNode.Parse(json)!.AsObject();
        Assert.Null(doc["compacted_before"]);
        Assert.Null(doc["compacted_after"]);
        Assert.Equal(1, (long)doc["steps_since_compaction"]!);
    }

    // ---- the model

    [Fact]
    public void The_model_is_anthropic_and_the_transcripts_last_model_id()
    {
        string path = Transcript(ClaudeTranscriptFillTests.CallOf("a", 100, "claude-opus-5-5"), ClaudeTranscriptFillTests.CallOf("b", 200, "claude-test-1"));

        (_, string json, _) = Run("--transcript", path, "--json");

        JsonObject doc = JsonNode.Parse(json)!.AsObject();
        Assert.Equal("anthropic/claude-test-1", (string)doc["model"]!);
        Assert.Equal(1000, (long)doc["window"]!);
    }

    [Fact]
    public void Model_overrides_the_transcripts_model()
    {
        (int code, string json, _) = Run("--transcript", Fixture(), "--model", "acme/m", "--json");

        Assert.Equal(0, code);
        JsonObject doc = JsonNode.Parse(json)!.AsObject();
        Assert.Equal("acme/m", (string)doc["model"]!);
        Assert.Equal(2000, (long)doc["window"]!);
        Assert.Equal(0.30, (double)doc["line"]!);
        Assert.Equal("shipped", (string)doc["source"]!["line"]!);
        Assert.Equal(231000, (long)doc["tokens"]!);
        Assert.True((bool)doc["at_or_above_line"]!);
    }

    [Fact]
    public void An_alias_model_resolves_through_the_price_book()
    {
        Assert.StartsWith("claude-opus-", OpusAlias, StringComparison.Ordinal);

        (int code, string json, _) = Run("--transcript", Fixture(), "--model", "anthropic/opus", "--json");

        Assert.Equal(0, code);
        JsonObject doc = JsonNode.Parse(json)!.AsObject();
        Assert.Equal("anthropic/" + OpusAlias, (string)doc["model"]!);
        Assert.Equal(1000000, (long)doc["window"]!);
    }

    // ---- exits 2

    private const string NopeMessage = "no context limit for zai/nope: add a window entry to context-line.json (see lean-worker context-line)";

    [Fact]
    public void A_model_with_no_window_exits_2_with_the_c5_error_object_under_json()
    {
        (int code, string output, string err) = Run("--transcript", Fixture(), "--model", "zai/nope", "--json");

        Assert.Equal(2, code);
        Assert.Equal(string.Empty, err);
        Assert.Equal(new JsonObject { ["error"] = NopeMessage }.ToJsonString(), Only(output));
    }

    [Fact]
    public void A_model_with_no_window_exits_2_with_the_c5_message_on_stderr()
    {
        (int code, string output, string err) = Run("--transcript", Fixture(), "--model", "zai/nope");

        Assert.Equal(2, code);
        Assert.Equal(string.Empty, output);
        Assert.Equal(NopeMessage, Only(err));
    }

    [Fact]
    public void A_transcript_model_with_no_window_exits_2_naming_it()
    {
        (int code, string output, _) = Run("--transcript", Transcript(ClaudeTranscriptFillTests.CallOf("a", 100, "claude-unknown-9")), "--json");

        Assert.Equal(2, code);
        Assert.StartsWith("no context limit for anthropic/claude-unknown-9", (string)JsonNode.Parse(output)!["error"]!, StringComparison.Ordinal);
    }

    [Fact]
    public void An_invalid_user_file_exits_2_with_the_message_on_stderr_without_json()
    {
        _ = _files.WriteUser(/*lang=json,strict*/ """{"schema":2}""");

        (int code, string output, string err) = Run("--transcript", Fixture());

        Assert.Equal(2, code);
        Assert.Equal(string.Empty, output);
        Assert.Contains("context-line.json invalid", err, StringComparison.Ordinal);
        Assert.Contains(_files.UserFile, err, StringComparison.Ordinal);
        Assert.Contains("schema must be the number 1", err, StringComparison.Ordinal);
    }

    [Fact]
    public void An_invalid_user_file_exits_2_with_an_error_object_under_json()
    {
        _ = _files.WriteUser(/*lang=json,strict*/ """{"schema":1,"models":{"a/b":{"line":0.45}}}""");

        (int code, string output, string err) = Run("--transcript", Fixture(), "--json");

        Assert.Equal(2, code);
        Assert.Equal(string.Empty, err);
        JsonObject doc = JsonNode.Parse(output)!.AsObject();
        Assert.Equal(["error"], doc.Select(kv => kv.Key), StringComparer.Ordinal);
        Assert.Contains(_files.UserFile, (string)doc["error"]!, StringComparison.Ordinal);
        Assert.Contains("needs a non-empty \"reason\"", (string)doc["error"]!, StringComparison.Ordinal);
    }

    [Fact]
    public void No_assistant_call_and_no_model_exits_2_asking_for_model()
    {
        string path = Transcript(/*lang=json,strict*/ """{"type":"user","isSidechain":false,"message":{"role":"user","content":"start"}}""");

        (int code, string json, string jsonErr) = Run("--transcript", path, "--json");
        (int plainCode, string plain, string err) = Run("--transcript", path);

        Assert.Equal((2, 2), (code, plainCode));
        Assert.Equal(string.Empty, jsonErr);
        Assert.Contains("--model", (string)JsonNode.Parse(json)!["error"]!, StringComparison.Ordinal);
        Assert.Equal(string.Empty, plain);
        Assert.Contains("--model", err, StringComparison.Ordinal);
    }

    [Fact]
    public void No_assistant_call_with_a_model_reads_null_tokens()
    {
        string path = Transcript(/*lang=json,strict*/ """{"type":"user","isSidechain":false,"message":{"role":"user","content":"start"}}""");

        (int code, string json, _) = Run("--transcript", path, "--model", "acme/m", "--json");

        Assert.Equal(0, code);
        JsonObject doc = JsonNode.Parse(json)!.AsObject();
        Assert.Null(doc["tokens"]);
        Assert.Equal(0, (long)doc["steps_since_compaction"]!);
    }

    [Fact]
    public void No_compaction_and_no_assistant_call_with_a_model_says_no_step_yet()
    {
        string path = Transcript(/*lang=json,strict*/ """{"type":"user","isSidechain":false,"message":{"role":"user","content":"start"}}""");

        (int code, string plain, string err) = Run("--transcript", path, "--model", "acme/m");

        Assert.Equal(0, code);
        Assert.Equal(string.Empty, err);
        Assert.Equal("fill - (no step yet; window 2000) line 30% acme/m", Only(plain));
    }

    [Fact]
    public void A_compaction_and_no_call_after_it_with_a_model_still_says_no_step_since_the_compaction()
    {
        string path = Transcript(ClaudeTranscriptFillTests.Boundary(305962, 17532));

        (int code, string plain, string err) = Run("--transcript", path, "--model", "acme/m");

        Assert.Equal(0, code);
        Assert.Equal(string.Empty, err);
        Assert.Equal("fill - (no step since the compaction at 305962 tokens; window 2000) line 30% acme/m", Only(plain));
    }

    [Fact]
    public void A_missing_transcript_exits_2()
    {
        string path = Path.Combine(_files.Root, "missing.jsonl");

        (int code, string json, string jsonErr) = Run("--transcript", path, "--json");
        (int plainCode, string plain, string err) = Run("--transcript", path);

        Assert.Equal((2, 2), (code, plainCode));
        Assert.Equal(string.Empty, jsonErr);
        Assert.Equal($"transcript not found: {path}", (string)JsonNode.Parse(json)!["error"]!);
        Assert.Equal(string.Empty, plain);
        Assert.Contains("transcript not found", err, StringComparison.Ordinal);
        Assert.Contains(path, err, StringComparison.Ordinal);
    }

    [Fact]
    public void A_missing_transcript_option_is_a_launch_failure()
    {
        LaunchException ex = Assert.Throws<LaunchException>(() => Run("--json"));

        Assert.Contains("--transcript", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void An_unknown_option_is_a_launch_failure()
    {
        LaunchException ex = Assert.Throws<LaunchException>(() => Run("--transcript", Fixture(), "--bogus", "x"));

        Assert.Contains("unknown option '--bogus'", ex.Message, StringComparison.Ordinal);
    }
}
