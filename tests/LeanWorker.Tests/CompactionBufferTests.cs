using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// R5 (plan G17, P3-13): <see cref="CompactionBuffer"/>, the v2 home config's <c>compaction.buffer</c> as <c>"N%"</c>
/// with N = floor(100 - 5 - the highest line in percent) over the default and every model entry of both
/// context-line.json files (measured: "N%" starts native compaction at (100 - N) % of the window), held at 1; the
/// binary rounding of a line (0.40 * 100 is not 40); the strict "N%" reader V3 uses; the install log's line.
/// </summary>
public sealed class CompactionBufferTests : IDisposable
{
    private const string Signed = "\"reason\":\"big tasks\",\"signedBy\":\"operator\",\"date\":\"2026-12-01\"";

    private readonly ContextLineFiles _files = new();

    public void Dispose() => _files.Dispose();

    private CompactionBuffer Buffer() => CompactionBuffer.For(_files.Load());

    [Fact]
    public void A_highest_line_of_0_40_gives_55_percent_so_compaction_starts_at_45_percent()
    {
        CompactionBuffer buffer = Buffer();

        Assert.Equal("55%", buffer.Value);
        Assert.Equal(0.40, buffer.Highest);
        Assert.False(buffer.Clamped);
        Assert.Equal(5, CompactionBuffer.Margin);
    }

    [Fact]
    public void The_highest_of_the_default_and_every_model_line_of_both_files_counts()
    {
        _ = _files.WriteShipped("{\"schema\":1,\"default\":0.30,\"models\":{\"a/low\":{\"line\":0.20},\"a/win\":{\"window\":1000}}}")
            .WriteUser("{\"schema\":1,\"models\":{\"a/high\":{\"line\":0.45," + Signed + "},\"a/mid\":{\"line\":0.35}}}");

        CompactionBuffer buffer = Buffer();

        Assert.Equal(0.45, buffer.Highest);
        Assert.Equal("50%", buffer.Value);
    }

    [Fact]
    public void A_user_line_replacing_a_higher_shipped_one_lowers_the_highest()
    {
        _ = _files.WriteShipped("{\"schema\":1,\"default\":0.30,\"models\":{\"a/b\":{\"line\":0.50," + Signed + "}}}")
            .WriteUser("{\"schema\":1,\"models\":{\"a/b\":{\"line\":0.32}}}");

        Assert.Equal("63%", Buffer().Value);
    }

    [Theory]
    [InlineData(0.40, "55%")]
    [InlineData(0.07, "88%")]
    [InlineData(0.29, "66%")]
    [InlineData(0.395, "55%")]
    [InlineData(0.3999, "55%")]
    [InlineData(0.3449, "60%")]
    [InlineData(0.12, "83%")]
    public void A_default_line_is_rounded_to_a_millionth_before_the_floor(double line, string expected)
    {
        _ = _files.WriteShipped("{\"schema\":1,\"default\":" + line.ToString(System.Globalization.CultureInfo.InvariantCulture) + ",\"models\":{}}");

        Assert.Equal(expected, Buffer().Value);
    }

    [Theory]
    [InlineData(0.57, "38%", false)]
    [InlineData(0.94, "1%", false)]
    [InlineData(0.95, "1%", true)]
    [InlineData(0.99, "1%", true)]
    public void A_model_line_near_the_top_leaves_at_least_1_percent(double line, string expected, bool clamped)
    {
        _ = _files.WriteUser("{\"schema\":1,\"models\":{\"a/b\":{\"line\":" + line.ToString(System.Globalization.CultureInfo.InvariantCulture) + "," + Signed + "}}}");

        CompactionBuffer buffer = Buffer();

        Assert.Equal(expected, buffer.Value);
        Assert.Equal(clamped, buffer.Clamped);
    }

    [Fact]
    public void An_invalid_context_line_file_refuses()
    {
        _ = _files.WriteUser("{\"schema\":1,\"models\":{\"a/b\":{\"line\":0.45}}}");

        _ = Assert.Throws<LaunchException>(() => Buffer());
    }

    [Theory]
    [InlineData("55%", 55)]
    [InlineData("1%", 1)]
    [InlineData("99%", 99)]
    [InlineData("9%", 9)]
    [InlineData("0%", null)]
    [InlineData("100%", null)]
    [InlineData("05%", null)]
    [InlineData("55", null)]
    [InlineData("%", null)]
    [InlineData("-5%", null)]
    [InlineData("+5%", null)]
    [InlineData(" 5%", null)]
    [InlineData("5 %", null)]
    [InlineData("5.5%", null)]
    [InlineData("٥%", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void Percent_reads_only_1_to_99_followed_by_a_percent_sign(string? text, int? expected) => Assert.Equal(expected, CompactionBuffer.Percent(text));

    [Fact]
    public void The_install_log_line_names_the_string_where_compaction_starts_and_the_line()
    {
        string text = Buffer().Describe();

        Assert.StartsWith("compaction.buffer \"55%\": native compaction starts at 45 % of the context window, 5 points above the highest line in use (40 %)", text, StringComparison.Ordinal);
        Assert.Contains("reinstall after raising a line in context-line.json (R5)", text, StringComparison.Ordinal);
        Assert.DoesNotContain("held", text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_clamped_buffer_says_so_in_the_log_line()
    {
        _ = _files.WriteUser("{\"schema\":1,\"models\":{\"a/b\":{\"line\":0.97," + Signed + "}}}");

        string text = Buffer().Describe();

        Assert.StartsWith("compaction.buffer \"1%\": native compaction starts at 99 % of the context window", text, StringComparison.Ordinal);
        Assert.Contains("(97 %); the highest line leaves no room 5 points above it, so it is held at 99 %", text, StringComparison.Ordinal);
    }
}
