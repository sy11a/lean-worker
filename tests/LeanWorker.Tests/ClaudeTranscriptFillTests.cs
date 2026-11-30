using System.Globalization;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The fill of a Claude Code session from its transcript (spec C4): the last main-chain call after the last
/// compact_boundary, sidechains and synthetic messages skipped, a repeated message id counted once, hostile lines
/// skipped without throwing.
/// </summary>
public sealed class ClaudeTranscriptFillTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("lw-transcript").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A leftover temp directory must not fail the test that already finished.
        }
    }

    /// <summary>
    /// An assistant entry in the measured shape (Claude Code 2.1.33x): top-level isSidechain, message.id,
    /// message.model without a provider, message.usage with the four fields and a key to ignore.
    /// </summary>
    internal static string Call(string id, string model, long input, long write, long read, long output, bool sidechain = false) =>
        $$$$"""{"type":"assistant","isSidechain":{{{{(sidechain ? "true" : "false")}}}},"message":{"id":"{{{{id}}}}","model":"{{{{model}}}}","content":[{"type":"text"}],"usage":{"input_tokens":{{{{N(input)}}}},"cache_creation_input_tokens":{{{{N(write)}}}},"cache_read_input_tokens":{{{{N(read)}}}},"output_tokens":{{{{N(output)}}}},"service_tier":"standard"}}}""";

    /// <summary>
    /// A call whose four fields sum to <paramref name="sum"/> (all of it in cache_read but 1 of each other field).
    /// </summary>
    internal static string CallOf(string id, long sum, string model = "claude-opus-5-5", bool sidechain = false) =>
        Call(id, model, 1, 1, sum - 3, 1, sidechain);

    internal static string Boundary(long pre, long post, bool sidechain = false) =>
        $$$$"""{"type":"system","subtype":"compact_boundary","isSidechain":{{{{(sidechain ? "true" : "false")}}}},"compactMetadata":{"trigger":"auto","preTokens":{{{{N(pre)}}}},"postTokens":{{{{N(post)}}}}}}""";

    private static string N(long value) => value.ToString(CultureInfo.InvariantCulture);

    private static TranscriptFill Text(string text)
    {
        using StringReader reader = new(text);
        return ClaudeTranscriptFill.Read(reader);
    }

    private static TranscriptFill Lines(params string[] lines) => Text(string.Join('\n', lines) + "\n");

    /// <summary>
    /// The writer's fixture (p5-code/transcript.jsonl): a call before the measured boundary, msg_A, a non-JSON line,
    /// msg_B three times, a sidechain call of 900k, a string usage value, a synthetic message and a torn last line.
    /// </summary>
    internal static readonly string[] Fixture =
    [
        /*lang=json,strict*/ """{"type":"user","isSidechain":false,"message":{"role":"user","content":"start"}}""",
        /*lang=json,strict*/ """{"type":"assistant","isSidechain":false,"message":{"id":"msg_old","model":"claude-fable-5-2","usage":{"input_tokens":3,"cache_creation_input_tokens":5000,"cache_read_input_tokens":300000,"output_tokens":959,"service_tier":"standard"}}}""",
        /*lang=json,strict*/ """{"type":"system","subtype":"compact_boundary","isSidechain":false,"compactMetadata":{"trigger":"auto","preTokens":305962,"postTokens":17532}}""",
        /*lang=json,strict*/ """{"type":"assistant","isSidechain":false,"message":{"id":"msg_A","model":"claude-opus-5-5","usage":{"input_tokens":10,"cache_creation_input_tokens":1000,"cache_read_input_tokens":200000,"output_tokens":50}}}""",
        "not json at all",
        /*lang=json,strict*/ """{"type":"assistant","isSidechain":false,"message":{"id":"msg_B","model":"claude-opus-5-5","content":[{"type":"thinking"}],"usage":{"input_tokens":5,"cache_creation_input_tokens":2000,"cache_read_input_tokens":228000,"output_tokens":995}}}""",
        /*lang=json,strict*/ """{"type":"assistant","isSidechain":false,"message":{"id":"msg_B","model":"claude-opus-5-5","content":[{"type":"text"}],"usage":{"input_tokens":5,"cache_creation_input_tokens":2000,"cache_read_input_tokens":228000,"output_tokens":995}}}""",
        /*lang=json,strict*/ """{"type":"assistant","isSidechain":false,"message":{"id":"msg_B","model":"claude-opus-5-5","content":[{"type":"tool_use"}],"usage":{"input_tokens":5,"cache_creation_input_tokens":2000,"cache_read_input_tokens":228000,"output_tokens":995}}}""",
        /*lang=json,strict*/ """{"type":"assistant","isSidechain":true,"message":{"id":"msg_side","model":"claude-haiku-5-5","usage":{"input_tokens":1,"cache_creation_input_tokens":1,"cache_read_input_tokens":900000,"output_tokens":1}}}""",
        /*lang=json,strict*/ """{"type":"assistant","isSidechain":false,"message":{"id":"msg_bad","model":"claude-opus-5-5","usage":{"input_tokens":"many","cache_creation_input_tokens":1,"cache_read_input_tokens":1,"output_tokens":1}}}""",
        /*lang=json,strict*/ """{"type":"assistant","isSidechain":false,"message":{"id":"msg_syn","model":"<synthetic>","usage":{"input_tokens":0,"cache_creation_input_tokens":0,"cache_read_input_tokens":0,"output_tokens":0}}}""",
        """{"type":"assistant","isSidechain":false,"message":{"id":"msg_torn","model":"claude-opus-5-5","usage":{"input_tok""",
    ];

    // ---- the sum and the boundary

    [Fact]
    public void The_last_main_chain_call_gives_the_sum_of_its_four_usage_fields()
    {
        TranscriptFill fill = Lines(Call("a", "claude-opus-5-5", 10, 1000, 200000, 50), Call("b", "claude-opus-5-5", 5, 2000, 228000, 995));

        Assert.Equal(new StepTokens(5, 995, 0, 228000, 2000), fill.Tokens);
        Assert.Equal(231000, fill.Tokens!.Sum);
        Assert.Equal("claude-opus-5-5", fill.Model);
        Assert.Equal(2, fill.StepsSinceCompaction);
        Assert.False(fill.Compacted);
        Assert.Null(fill.CompactedBefore);
        Assert.Null(fill.CompactedAfter);
    }

    [Fact]
    public void The_writers_fixture_reads_msg_B_after_the_boundary_and_skips_three_lines()
    {
        TranscriptFill fill = Text(string.Join('\n', Fixture));

        Assert.Equal(231000, fill.Tokens!.Sum);
        Assert.Equal("claude-opus-5-5", fill.Model);
        Assert.Equal(2, fill.StepsSinceCompaction);
        Assert.True(fill.Compacted);
        Assert.Equal(305962, fill.CompactedBefore);
        Assert.Equal(17532, fill.CompactedAfter);
        Assert.Equal(3, fill.SkippedLines);
    }

    [Fact]
    public void Calls_before_the_last_boundary_do_not_count()
    {
        TranscriptFill fill = Lines(CallOf("old", 300000), CallOf("old2", 310000), Boundary(305962, 17532), CallOf("new", 20000));

        Assert.Equal(20000, fill.Tokens!.Sum);
        Assert.Equal(1, fill.StepsSinceCompaction);
        Assert.True(fill.Compacted);
        Assert.Equal((305962L, 17532L), (fill.CompactedBefore!.Value, fill.CompactedAfter!.Value));
    }

    [Fact]
    public void A_boundary_with_no_call_after_it_gives_no_tokens_zero_steps_and_its_pre_and_post_tokens()
    {
        TranscriptFill fill = Lines(CallOf("old", 300000, "claude-fable-5-2"), Boundary(305962, 17532));

        Assert.Null(fill.Tokens);
        Assert.Equal(0, fill.StepsSinceCompaction);
        Assert.True(fill.Compacted);
        Assert.Equal(305962, fill.CompactedBefore);
        Assert.Equal(17532, fill.CompactedAfter);
        // The model before the boundary is kept for the window only (writer's choice 1).
        Assert.Equal("claude-fable-5-2", fill.Model);
    }

    [Fact]
    public void A_boundary_followed_only_by_a_sidechain_call_gives_no_tokens()
    {
        TranscriptFill fill = Lines(CallOf("old", 300000), Boundary(305962, 17532), CallOf("side", 900000, "claude-haiku-5-5", sidechain: true));

        Assert.Null(fill.Tokens);
        Assert.Equal(0, fill.StepsSinceCompaction);
    }

    [Fact]
    public void Of_two_boundaries_only_the_last_counts()
    {
        TranscriptFill fill = Lines(CallOf("a", 100000), Boundary(100000, 10000), CallOf("b", 200000), CallOf("c", 210000),
            Boundary(210000, 20000), CallOf("d", 30000));

        Assert.Equal(30000, fill.Tokens!.Sum);
        Assert.Equal(1, fill.StepsSinceCompaction);
        Assert.Equal((210000L, 20000L), (fill.CompactedBefore!.Value, fill.CompactedAfter!.Value));
    }

    [Fact]
    public void Of_two_boundaries_with_a_call_only_between_them_there_is_no_step_since_the_last()
    {
        TranscriptFill fill = Lines(Boundary(100000, 10000), CallOf("b", 200000), Boundary(210000, 20000));

        Assert.Null(fill.Tokens);
        Assert.Equal(0, fill.StepsSinceCompaction);
        Assert.Equal(210000, fill.CompactedBefore);
    }

    [Fact]
    public void A_sidechain_boundary_does_not_reset_the_main_chain()
    {
        TranscriptFill fill = Lines(CallOf("a", 50000), Boundary(1, 1, sidechain: true));

        Assert.Equal(50000, fill.Tokens!.Sum);
        Assert.False(fill.Compacted);
        Assert.Null(fill.CompactedBefore);
    }

    [Fact]
    public void A_boundary_without_compact_metadata_still_resets_with_null_pre_and_post()
    {
        TranscriptFill fill = Lines(CallOf("a", 50000), /*lang=json,strict*/ """{"type":"system","subtype":"compact_boundary","isSidechain":false}""");

        Assert.Null(fill.Tokens);
        Assert.True(fill.Compacted);
        Assert.Null(fill.CompactedBefore);
        Assert.Null(fill.CompactedAfter);
    }

    // ---- sidechain and synthetic

    [Fact]
    public void A_sidechain_call_with_larger_usage_is_ignored()
    {
        TranscriptFill fill = Lines(CallOf("main", 40000), CallOf("side", 900000, "claude-haiku-5-5", sidechain: true));

        Assert.Equal(40000, fill.Tokens!.Sum);
        Assert.Equal("claude-opus-5-5", fill.Model);
        Assert.Equal(1, fill.StepsSinceCompaction);
    }

    [Fact]
    public void A_synthetic_message_is_ignored()
    {
        TranscriptFill fill = Lines(CallOf("main", 40000), CallOf("syn", 900000, "<synthetic>"));

        Assert.Equal(40000, fill.Tokens!.Sum);
        Assert.Equal("claude-opus-5-5", fill.Model);
        Assert.Equal(1, fill.StepsSinceCompaction);
    }

    [Fact]
    public void A_synthetic_message_alone_after_a_boundary_is_no_step()
    {
        TranscriptFill fill = Lines(CallOf("old", 300000), Boundary(305962, 17532), CallOf("syn", 0, "<synthetic>"));

        Assert.Null(fill.Tokens);
        Assert.Equal(0, fill.StepsSinceCompaction);
    }

    // ---- repeated message ids

    [Fact]
    public void One_message_id_repeated_five_times_with_identical_usage_counts_once()
    {
        string entry = CallOf("msg_B", 231000);
        TranscriptFill fill = Lines(entry, entry, entry, entry, entry);

        Assert.Equal(231000, fill.Tokens!.Sum);
        Assert.Equal(1, fill.StepsSinceCompaction);
    }

    [Fact]
    public void Two_different_ids_are_never_added_together()
    {
        TranscriptFill fill = Lines(CallOf("msg_A", 100000), CallOf("msg_B", 200000));

        Assert.Equal(200000, fill.Tokens!.Sum);
        Assert.Equal(2, fill.StepsSinceCompaction);
    }

    [Fact]
    public void The_last_entry_of_a_repeated_id_gives_the_usage()
    {
        TranscriptFill fill = Lines(CallOf("msg_A", 100000), CallOf("msg_A", 100500));

        Assert.Equal(100500, fill.Tokens!.Sum);
        Assert.Equal(1, fill.StepsSinceCompaction);
    }

    // ---- hostile lines

    public static TheoryData<string> Hostile()
    {
        return
        [
            "not json at all",
            "\"assistant\" but no object",
            /*lang=json,strict*/ """["assistant"]""",
            /*lang=json,strict*/ """{"type":"assistant","isSidechain":false,"message":{"id":"s","model":"claude-opus-5-5","usage":{"input_tokens":"900000","cache_creation_input_tokens":1,"cache_read_input_tokens":1,"output_tokens":1}}}""",
            /*lang=json,strict*/ """{"type":"assistant","isSidechain":false,"message":{"id":"n","model":"claude-opus-5-5","usage":{"input_tokens":-5,"cache_creation_input_tokens":1,"cache_read_input_tokens":900000,"output_tokens":1}}}""",
            /*lang=json,strict*/ """{"type":"assistant","isSidechain":false,"message":{"id":"f","model":"claude-opus-5-5","usage":{"input_tokens":1.5,"cache_creation_input_tokens":1,"cache_read_input_tokens":900000,"output_tokens":1}}}""",
            /*lang=json,strict*/ """{"type":"assistant","isSidechain":false,"message":{"id":"h","model":"claude-opus-5-5","usage":{"input_tokens":1e30,"cache_creation_input_tokens":1,"cache_read_input_tokens":900000,"output_tokens":1}}}""",
            /*lang=json,strict*/ """{"type":"assistant","isSidechain":false,"message":{"id":"d","model":"claude-opus-5-5","usage":{"input_tokens":1,"input_tokens":2,"cache_creation_input_tokens":1,"cache_read_input_tokens":900000,"output_tokens":1}}}""",
            /*lang=json,strict*/ """{"type":"assistant","type":"assistant","isSidechain":false,"message":{"id":"t","model":"claude-opus-5-5","usage":{"input_tokens":1,"cache_creation_input_tokens":1,"cache_read_input_tokens":900000,"output_tokens":1}}}""",
            /*lang=json,strict*/ """{"type":"assistant","isSidechain":false,"message":{"id":"m","id":"m2","model":"claude-opus-5-5","usage":{"input_tokens":1,"cache_creation_input_tokens":1,"cache_read_input_tokens":900000,"output_tokens":1}}}""",
            """{"type":"assistant","isSidechain":false,"message":{"id":"c","model":"claude-opus-5-5","usage":{"input_tokens":1,}}}""",
            "{\"type\":\"assistant\",\"deep\":" + new string('[', 200) + new string(']', 200) + "}",
            /*lang=json,strict*/ """{"type":"system","type":"system","subtype":"compact_boundary","isSidechain":false,"compactMetadata":{"preTokens":1,"postTokens":1}}""",
        ];
    }

    [Fact]
    public void A_boundary_with_a_duplicate_key_in_its_metadata_is_skipped_whole()
    {
        // The line is skipped (counted in SkippedLines), so it must not half-apply: no compaction is recorded
        // and the call before it still stands.
        TranscriptFill fill = Lines(CallOf("good", 40000),
            /*lang=json,strict*/ """{"type":"system","subtype":"compact_boundary","isSidechain":false,"compactMetadata":{"preTokens":1,"preTokens":2,"postTokens":3}}""");

        Assert.Equal(1, fill.SkippedLines);
        Assert.Equal(40000, fill.Tokens!.Sum);
        Assert.False(fill.Compacted);
    }

    [Theory]
    [MemberData(nameof(Hostile))]
    public void A_hostile_line_after_a_valid_call_is_skipped_and_the_valid_call_stands(string hostile)
    {
        TranscriptFill fill = Lines(CallOf("good", 40000), hostile);

        Assert.Equal(40000, fill.Tokens!.Sum);
        Assert.Equal(1, fill.StepsSinceCompaction);
        Assert.False(fill.Compacted);
        Assert.Equal(1, fill.SkippedLines);
    }

    [Theory]
    [MemberData(nameof(Hostile))]
    public void A_hostile_line_before_a_valid_call_does_not_stop_the_read(string hostile)
    {
        TranscriptFill fill = Lines(hostile, CallOf("good", 40000));

        Assert.Equal(40000, fill.Tokens!.Sum);
        Assert.Equal(1, fill.StepsSinceCompaction);
    }

    [Fact]
    public void A_torn_last_line_without_a_newline_is_skipped()
    {
        TranscriptFill fill = Text(CallOf("good", 40000) + """

            {"type":"assistant","isSidechain":false,"message":{"id":"torn","model":"claude-opus-5-5","usage":{"input_tok
            """);

        Assert.Equal(40000, fill.Tokens!.Sum);
        Assert.Equal(1, fill.SkippedLines);
    }

    [Fact]
    public void A_last_line_without_a_newline_that_is_whole_counts()
    {
        TranscriptFill fill = Text(CallOf("a", 40000) + "\n" + CallOf("b", 50000));

        Assert.Equal(50000, fill.Tokens!.Sum);
        Assert.Equal(2, fill.StepsSinceCompaction);
    }

    [Fact]
    public void An_over_long_line_is_skipped_and_the_next_line_is_read()
    {
        string huge = CallOf("huge", 900000)[..^1] + ",\"pad\":\"" + new string('x', ClaudeTranscriptFill.MaxLineChars) + "\"}";

        TranscriptFill fill = Lines(CallOf("a", 40000), huge, CallOf("c", 60000));

        Assert.Equal(60000, fill.Tokens!.Sum);
        Assert.Equal(2, fill.StepsSinceCompaction);
        Assert.Equal(1, fill.SkippedLines);
    }

    [Fact]
    public void An_over_long_last_line_is_skipped()
    {
        string huge = CallOf("huge", 900000)[..^1] + ",\"pad\":\"" + new string('x', ClaudeTranscriptFill.MaxLineChars) + "\"}";

        TranscriptFill fill = Text(CallOf("a", 40000) + "\n" + huge);

        Assert.Equal(40000, fill.Tokens!.Sum);
        Assert.Equal(1, fill.SkippedLines);
    }

    [Fact]
    public void A_line_across_the_read_buffer_is_read_whole()
    {
        string padded = CallOf("p", 70000)[..^1] + ",\"pad\":\"" + new string('x', 70000) + "\"}";

        TranscriptFill fill = Lines(CallOf("a", 40000), padded);

        Assert.Equal(70000, fill.Tokens!.Sum);
        Assert.Equal(0, fill.SkippedLines);
    }

    [Fact]
    public void Crlf_line_ends_are_read()
    {
        TranscriptFill fill = Text(CallOf("a", 40000) + "\r\n" + Boundary(40000, 4000) + "\r\n" + CallOf("b", 5000) + "\r\n");

        Assert.Equal(5000, fill.Tokens!.Sum);
        Assert.Equal(4000, fill.CompactedAfter);
        Assert.Equal(0, fill.SkippedLines);
    }

    [Fact]
    public void An_empty_transcript_has_no_tokens_and_no_model()
    {
        TranscriptFill fill = Text(string.Empty);

        Assert.Equal(new TranscriptFill(Tokens: null, Model: null, StepsSinceCompaction: 0, Compacted: false, CompactedBefore: null, CompactedAfter: null, SkippedLines: 0), fill);
    }

    // ---- the file

    [Fact]
    public void A_missing_file_is_a_launch_exception_naming_it()
    {
        string path = Path.Combine(_root, "nope.jsonl");

        LaunchException ex = Assert.Throws<LaunchException>(() => ClaudeTranscriptFill.Last(path));

        Assert.Contains(path, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Last_reads_a_file_and_gives_the_model_id_of_the_last_counted_call()
    {
        string path = Path.Combine(_root, "t.jsonl");
        File.WriteAllLines(path, [CallOf("a", 40000, "claude-fable-5-2"), CallOf("b", 50000, "claude-opus-5-5"), CallOf("s", 1, "claude-haiku-5-5", sidechain: true), CallOf("y", 1, "<synthetic>")]);

        TranscriptFill fill = ClaudeTranscriptFill.Last(path);

        Assert.Equal("claude-opus-5-5", fill.Model);
        Assert.Equal(50000, fill.Tokens!.Sum);
    }

    [Fact]
    public void Last_skips_a_line_with_invalid_utf8_bytes()
    {
        string path = Path.Combine(_root, "bytes.jsonl");
        byte[] bad = [.. "{\"type\":\"assistant\",\"x\":\""u8, 0xFF, 0xC3, .. "\"\n"u8];
        File.WriteAllBytes(path, [.. System.Text.Encoding.UTF8.GetBytes(CallOf("a", 40000) + "\n"), .. bad]);

        TranscriptFill fill = ClaudeTranscriptFill.Last(path);

        Assert.Equal(40000, fill.Tokens!.Sum);
    }
}
