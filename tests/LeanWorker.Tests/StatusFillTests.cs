using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// What `status` shows of the context fill (spec C1, C3): the FILL cell (<c>~</c> when stale, a trailing <c>!</c>
/// at the run's line) and the <c>context-line.json invalid:</c> line under the header of the plain listing and of the
/// watch table.
/// </summary>
public sealed class StatusFillTests : IDisposable
{
    private const string Invalid = "context-line.json invalid: /cfg/context-line.json: models.a/b.window must be a positive integer";

    private readonly TempDirs _dirs = new();
    private readonly FakeProcRoot _proc = new();
    private readonly FakeClock _clock = new(StatusDocs.Now);
    private readonly ContextLineFiles _files = new();

    public void Dispose()
    {
        _proc.Dispose();
        _dirs.Dispose();
        _files.Dispose();
    }

    private static JsonObject FillOf(double share, double? line = 0.4) =>
        new() { ["share"] = share, ["tokens"] = 1000, ["divisor"] = 200000, ["line"] = line, ["source"] = "server" };

    /// <summary>
    /// The FILL cell of a running row in a frame of 140 columns.
    /// </summary>
    private static string Cell(JsonNode? fill, bool stale = false)
    {
        StatusRow row = StatusTableRows.Running("fill-run", d =>
        {
            // A document read from a file holds parsed numbers, which Json.Dec reads; built nodes hold doubles.
            d["live"]!["fill"] = fill is null ? null : JsonNode.Parse(fill.ToJsonString());
            d["live"]!["fill_stale"] = stale;
        });
        return CellOf(row);
    }

    private static string CellOf(StatusRow row)
    {
        List<string> frame = StatusTableRows.Frame(StatusTableRows.Data([row]), 140);
        string titles = StatusTableRows.Plain(frame[1]);
        int at = titles.IndexOf("FILL", StringComparison.Ordinal) + "FILL".Length - 6;
        return StatusTableRows.Plain(frame[2])[at..(at + 6)].Trim();
    }

    [Theory]
    [InlineData(0.37, "37%")]
    [InlineData(0.0, "0%")]
    [InlineData(0.005, "1%")]
    [InlineData(0.004, "0%")]
    [InlineData(0.399, "40%")]
    [InlineData(1.0, "100%!")]
    [InlineData(9.99, "999%!")]
    public void The_cell_is_the_share_as_a_whole_percent_with_a_mark_only_at_or_above_the_line(double share, string text) =>
        Assert.Equal(text, Cell(FillOf(share)));

    [Theory]
    [InlineData(0.4, "40%!")]
    [InlineData(0.55, "55%!")]
    [InlineData(0.3999, "40%")]
    public void The_mark_is_at_the_line_exactly_and_above(double share, string text) => Assert.Equal(text, Cell(FillOf(share)));

    [Fact]
    public void A_stale_fill_has_a_tilde_first_and_keeps_the_mark()
    {
        Assert.Equal("~37%", Cell(FillOf(0.37), stale: true));
        Assert.Equal("~40%!", Cell(FillOf(0.4), stale: true));
        Assert.Equal("~100%!", Cell(FillOf(1.0), stale: true));
    }

    [Fact]
    public void The_mark_follows_the_lines_recorded_with_the_fill_not_a_fixed_one()
    {
        Assert.Equal("30%!", Cell(FillOf(0.3, line: 0.3)));
        Assert.Equal("50%", Cell(FillOf(0.5, line: 0.8)));
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(-0.1)]
    public void A_line_that_is_not_positive_gives_no_mark(double line) => Assert.Equal("50%", Cell(FillOf(0.5, line)));

    [Fact]
    public void A_fill_without_a_line_gives_no_mark() => Assert.Equal("90%", Cell(FillOf(0.9, line: null)));

    [Fact]
    public void No_fill_a_null_fill_or_a_share_out_of_range_is_a_dash()
    {
        Assert.Equal("-", Cell(fill: null));
        Assert.Equal("-", Cell(FillOf(10.0)));
        Assert.Equal("-", Cell(FillOf(-0.01)));
        Assert.Equal("-", Cell(new JsonObject { ["tokens"] = 5 }));
        Assert.Equal("-", Cell(new JsonObject { ["share"] = "half" }));
        Assert.Equal("-", Cell(JsonValue.Create(0.5)));
    }

    [Fact]
    public void An_old_run_without_the_fill_keys_is_a_dash()
    {
        StatusRow row = StatusTableRows.Running("old-run", d =>
        {
            _ = d["live"]!.AsObject().Remove("fill");
            _ = d["live"]!.AsObject().Remove("fill_stale");
        });

        Assert.Equal("-", CellOf(row));
    }

    // ---- the C3 line in the watch table

    [Fact]
    public void The_watch_table_shows_the_error_line_under_the_header_and_above_the_titles()
    {
        StatusTable.FrameData data = StatusTableRows.Data([StatusTableRows.Running()]) with { HeaderError = Invalid };

        List<string> frame = StatusTableRows.Frame(data, 140);

        Assert.Equal(Invalid, StatusTableRows.Plain(frame[1]).TrimEnd());
        Assert.StartsWith("STATE", StatusTableRows.Plain(frame[2]), StringComparison.Ordinal);
        Assert.Equal(StatusTableRows.Frame(StatusTableRows.Data([StatusTableRows.Running()]), 140).Count + 1, frame.Count);
    }

    [Fact]
    public void The_error_line_is_red_when_the_table_is_coloured_and_plain_otherwise()
    {
        StatusTable.FrameData plain = StatusTableRows.Data([StatusTableRows.Running()], color: false) with { HeaderError = Invalid };
        StatusTable.FrameData coloured = StatusTableRows.Data([StatusTableRows.Running()], color: true) with { HeaderError = Invalid };

        string noColour = StatusTableRows.Frame(plain, 140)[1];
        string red = StatusTableRows.Frame(coloured, 140)[1];

        Assert.DoesNotContain(StatusTableRows.Esc, noColour, StringComparison.Ordinal);
        Assert.StartsWith("\u001b[31m", red, StringComparison.Ordinal);
        Assert.Contains(Invalid, red, StringComparison.Ordinal);
    }

    [Fact]
    public void The_error_line_is_cut_to_the_width_of_the_frame()
    {
        StatusTable.FrameData data = StatusTableRows.Data([StatusTableRows.Running()]) with { HeaderError = Invalid + new string('x', 300) };

        List<string> frame = StatusTableRows.Frame(data, 100);

        Assert.True(StatusTableRows.Columns(frame[1]) <= 100);
    }

    // ---- the C3 line in the plain listing

    private async Task<(int Code, string[] Lines)> ListAsync(Func<string?> error, params string[] args)
    {
        string root = _dirs.Create("lw-fill-status");
        StatusEnvironment env = StatusEnvironment.None with { ContextLineError = error };
        await using StringWriter output = new();
        int code = await StatusCommand.RunAsync(["--here", "--runs-root", root, .. args], output, new StatusReader(_proc.Fs, _clock, FakeProcRoot.DefaultBoot), root, env);
        return (code, StatusIndexRig.Lines(output.ToString()));
    }

    [Fact]
    public async Task The_plain_listing_shows_the_error_line_under_the_header_and_exits_0Async()
    {
        (int code, string[] lines) = await ListAsync(() => "/cfg/context-line.json: bad");

        Assert.Equal(0, code);
        Assert.Equal("context-line.json invalid: /cfg/context-line.json: bad", lines[1]);
        Assert.DoesNotContain("invalid", lines[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_usable_context_line_json_adds_no_lineAsync()
    {
        (_, string[] withNone) = await ListAsync(() => null);
        (_, string[] without) = await ListAsync(() => "x");

        Assert.DoesNotContain(withNone, l => l.Contains("invalid", StringComparison.Ordinal));
        Assert.Equal(withNone.Length + 1, without.Length);
    }

    [Fact]
    public async Task The_json_form_carries_no_error_lineAsync()
    {
        (int code, string[] lines) = await ListAsync(() => "bad", "--json");

        Assert.Equal(0, code);
        Assert.DoesNotContain(lines, l => l.Contains("context-line.json invalid", StringComparison.Ordinal));
        _ = JsonNode.Parse(string.Join('\n', lines));
    }

    [Fact]
    public void The_error_line_has_the_terminal_escapes_of_the_reason_cleaned()
    {
        string line = StatusCommand.ContextLineErrorLine("a\u001b[31mred\u0007 bell");

        Assert.StartsWith("context-line.json invalid: ", line, StringComparison.Ordinal);
        Assert.DoesNotContain('\u001b', line);
        Assert.DoesNotContain('\u0007', line);
    }

    // ---- the check that gives the reason

    [Fact]
    public void A_loadable_context_line_gives_no_reason() => Assert.Null(StatusEnvironment.CheckContextLine(() => _files.Config, _files.Shipped));

    [Fact]
    public void An_invalid_user_file_gives_the_reason_with_the_file_name()
    {
        _ = _files.WriteUser("not json");

        string? reason = StatusEnvironment.CheckContextLine(() => _files.Config, _files.Shipped);

        Assert.NotNull(reason);
        Assert.Contains(ContextLine.FileName, reason, StringComparison.Ordinal);
    }

    [Fact]
    public void An_invalid_shipped_file_gives_a_reason()
    {
        _ = _files.WriteShipped("""{"schema":1,"models":{"a/b":{"window":0}}}""");

        Assert.NotNull(StatusEnvironment.CheckContextLine(() => _files.Config, _files.Shipped));
    }

    [Fact]
    public void A_config_dir_that_cannot_be_resolved_gives_its_message()
    {
        string? reason = StatusEnvironment.CheckContextLine(() => throw new LaunchException("LEAN_WORKER_CONFIG_DIR must be absolute"), _files.Shipped);

        Assert.Equal("LEAN_WORKER_CONFIG_DIR must be absolute", reason);
    }

    [Fact]
    public void A_test_environment_does_not_check_the_file() => Assert.Null(StatusEnvironment.None.ContextLineError());
}
