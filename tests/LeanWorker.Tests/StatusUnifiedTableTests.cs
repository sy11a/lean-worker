using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The one table's drawing (spec T2; plan P3-10, UnifiedTable): the columns TRACK, ROLE, STATE, NAME, STEP, TIME, FILL,
/// COST, VERDICT, NOTE; on a terminal the width drops FILL, COST, TIME, ROLE, STEP, TRACK, NOTE in that order and never
/// STATE, NAME or VERDICT (a marked row's " !" stays in VERDICT at the narrowest width); every cell is cleaned of
/// terminal escapes in the plain lines and in the frame; the --json fields of a row (UnifiedTable.Json); and the
/// selected row and the footer of the watch.
/// </summary>
public sealed partial class StatusUnifiedTableTests
{
    // The verdict (its last character, or the cut mark) then the attention mark.
    [GeneratedRegex("[v~] !", RegexOptions.None, matchTimeoutMilliseconds: 5000)]
    private static partial Regex MarkAfterVerdict();

    private static readonly string[] _all = ["TRACK", "ROLE", "STATE", "NAME", "STEP", "TIME", "FILL", "COST", "VERDICT", "NOTE"];

    private static readonly string[] _dropOrder = ["FILL", "COST", "TIME", "ROLE", "STEP", "TRACK", "NOTE"];

    private static readonly DateTimeOffset _now = StatusDocs.Now;

    /// <summary>
    /// A row already filled with <paramref name="cells"/> (default: a running worker of track repo, in bash for 42 s).
    /// </summary>
    private static StatusRow Filled(string name = "fix-save-w1", StatusMerge.Cells? cells = null, IReadOnlyList<string>? marks = null)
    {
        StatusRow row = StatusTableRows.Running(name);
        return row with
        {
            Unified = cells ?? Cells(state: "running", step: "bash", since: _now - TimeSpan.FromSeconds(42), fill: "14%", cost: "$0.41", note: "last Bash 4s ago"),
            Marks = marks ?? [],
        };
    }

    private static StatusMerge.Cells Cells(string track = "repo", string role = SessionMeta.Worker, string state = "idle", string step = "-", DateTimeOffset? since = null,
        string fill = "-", string cost = "-", string verdict = "-", string note = "-") => new(track, role, state, step, since, fill, cost, verdict, note);

    private static StatusTable.FrameData Data(params StatusRow[] rows) => StatusTableRows.Data(rows) with { Unified = true };

    [Fact]
    public void The_plain_lines_have_the_T2_columns_in_order()
    {
        List<string> lines = UnifiedTable.Lines([Filled()], _now);

        Assert.Equal(_all, lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal);
        Assert.Equal(["repo", "worker", "running", "fix-save-w1", "bash", "42s", "14%", "$0.41", "-", "last", "Bash", "4s", "ago"],
            lines[1].Split(' ', StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal);
    }

    [Fact]
    public void A_wide_frame_shows_every_column_and_an_orchestrator_as_orch()
    {
        StatusRow orch = Filled("orch-1", Cells(role: SessionMeta.Orchestrator, note: "session ses_1"));

        List<string> frame = StatusTableRows.Frame(Data(Filled(), orch), 200);

        Assert.Equal(_all, StatusTableRows.Titles(frame), StringComparer.Ordinal);
        Assert.Contains(" orch ", StatusTableRows.Plain(frame[3]), StringComparison.Ordinal);
    }

    [Fact]
    public void The_width_drops_FILL_COST_TIME_ROLE_STEP_TRACK_NOTE_in_that_order_and_never_STATE_NAME_or_VERDICT()
    {
        StatusRow marked = Filled("marked-run", marks: [RunEnd.BudgetExceeded]);
        int dropped = 0;
        for (int width = 200; width >= StatusTable.MinWidth; width--)
        {
            List<string> frame = StatusTableRows.Frame(Data(Filled(), marked), width);
            string[] titles = StatusTableRows.Titles(frame);
            string[] gone = [.. _all.Except(titles, StringComparer.Ordinal)];

            Assert.Equal(_dropOrder.Take(gone.Length), gone.Order(Comparer<string>.Create((a, b) => Array.IndexOf(_dropOrder, a) - Array.IndexOf(_dropOrder, b))),
                StringComparer.Ordinal);
            Assert.Equal(_all.Where(t => titles.Contains(t, StringComparer.Ordinal)), titles, StringComparer.Ordinal);
            Assert.All(frame, line => Assert.True(StatusTableRows.Columns(line) <= width, string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{width}: {line}")));
            Assert.Contains(" !", StatusTableRows.Plain(frame[3]), StringComparison.Ordinal);
            Assert.True(gone.Length >= dropped, "a column came back at a narrower width");
            dropped = gone.Length;
        }

        Assert.Equal(_dropOrder.Length, dropped);
        Assert.Equal(["STATE", "NAME", "VERDICT"], StatusTableRows.Titles(StatusTableRows.Frame(Data(Filled()), StatusTable.MinWidth)), StringComparer.Ordinal);
    }

    [Fact]
    public void A_long_verdict_of_a_marked_row_is_cut_never_its_mark_at_any_width()
    {
        // m5: a wake row's verdict is the log's status, up to 64 characters: the verdict is cut, the " !" stays.
        string verdict = new('v', 64);
        StatusRow marked = Filled("wake-row", Cells(state: "failed", verdict: verdict, note: "-"), marks: [StatusMerge.WakeMark]);
        StatusRow plain = Filled("plain-row", Cells(state: "failed", verdict: verdict, note: "-"));

        List<string> lines = UnifiedTable.Lines([marked, plain], _now);

        Assert.Matches(MarkAfterVerdict(), lines[1]);
        Assert.DoesNotContain(" !", lines[2], StringComparison.Ordinal);
        for (int width = 200; width >= StatusTable.MinWidth; width--)
        {
            List<string> frame = StatusTableRows.Frame(Data(plain, marked), width);
            string row = StatusTableRows.Plain(frame[3]);

            Assert.True(MarkAfterVerdict().IsMatch(row), string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{width}: {row}"));
        }

        // At the narrowest width VERDICT is the last column: the row ends with the mark.
        List<string> narrowest = StatusTableRows.Frame(Data(plain, marked), StatusTable.MinWidth);
        Assert.EndsWith(" !", StatusTableRows.Plain(narrowest[3]).TrimEnd(), StringComparison.Ordinal);
        Assert.DoesNotContain(" !", StatusTableRows.Plain(narrowest[2]), StringComparison.Ordinal);
    }

    /// <summary>
    /// The plain line of a Claude record (spec T5) merged and filled as `status` does it.
    /// </summary>
    private static string[] ClaudeLine(ClaudeRecordSource.Record record)
    {
        StatusMerge.Inputs inputs = StatusMergeTests.Inputs(server: null, wakes: null, record);
        StatusScope.Listing merged = StatusMerge.Merge(StatusMergeTests.Listing(since: null), inputs, new StatusMerge.Scope(ExtraRows: true, Track: null));
        List<string> lines = UnifiedTable.Lines([.. StatusMerge.Fill(merged.Rows, inputs)], _now);
        return lines[1].Split(' ', StringSplitOptions.RemoveEmptyEntries);
    }

    [Fact]
    public void A_claude_record_row_shows_no_step_or_cost_and_its_fill()
    {
        ClaudeRecordSource.Record record = new("/state/orchestrators/repo.json", "repo", "c0ffee", 4242, _now - TimeSpan.FromHours(1), StatusStates.Running, Problem: null)
        {
            Fill = "41%!",
        };

        string[] cells = ClaudeLine(record);

        Assert.Equal(["repo", "claude", "running", "claude", "c0ffee", "-", "-", "41%!", "-", "-", "pid", "4242"], cells, StringComparer.Ordinal);
    }

    [Fact]
    public void A_claude_record_row_without_a_fill_shows_a_dash()
    {
        ClaudeRecordSource.Record record = new("/state/orchestrators/repo.json", "repo", "c0ffee", 4242, _now - TimeSpan.FromHours(1), StatusStates.Lost, Problem: null);

        string[] cells = ClaudeLine(record);

        Assert.Equal(["repo", "claude", "lost", "claude", "c0ffee", "-", "-", "-", "-", "-", "pid", "4242"], cells, StringComparer.Ordinal);
    }

    [Fact]
    public void A_frame_below_the_minimum_width_says_so()
    {
        List<string> frame = StatusTableRows.Frame(Data(Filled()), StatusTable.MinWidth - 1);

        Assert.StartsWith("terminal too narrow", Assert.Single(frame), StringComparison.Ordinal);
    }

    private const string Hostile = "\u001b[2J\u001b]0;pwned\u0007x\u009b31m\r\n\b";

    private static StatusRow HostileRow()
    {
        StatusMerge.Cells cells = Cells("t" + Hostile, "r" + Hostile, "s" + Hostile, "p" + Hostile, _now - TimeSpan.FromMinutes(2), "f" + Hostile, "c" + Hostile, "v" + Hostile,
            "note" + Hostile);
        return Filled("n" + Hostile, cells, marks: ["m" + Hostile]);
    }

    private static void AssertClean(string line)
    {
        foreach (char c in line)
        {
            Assert.False(char.IsControl(c), "a control character U+" + ((int)c).ToString("X4", System.Globalization.CultureInfo.InvariantCulture) + " in: " + line.Replace("\u001b", "ESC", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void Every_cell_of_the_plain_lines_is_cleaned_of_escapes_and_controls()
    {
        List<string> lines = UnifiedTable.Lines([HostileRow()], _now);

        Assert.All(lines, line => AssertClean(line));
        Assert.Contains("pwned", lines[1], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(60)]
    [InlineData(100)]
    [InlineData(250)]
    public void Every_cell_of_the_frame_is_cleaned_with_colour_off(int width)
    {
        StatusTable.FrameData data = Data(HostileRow()) with { Footer = ["prompt" + Hostile, "answer" + Hostile] };

        List<string> frame = StatusTableRows.Frame(data, width);

        Assert.All(frame, line => AssertClean(line));
        // The header, the titles, the row and the two footer lines.
        Assert.Equal(5, frame.Count);
    }

    [Fact]
    public void With_colour_on_only_the_tables_own_attributes_are_written()
    {
        StatusTable.FrameData data = StatusTableRows.Data([HostileRow(), Filled("failed-row", Cells(state: "failed", verdict: "error"))], color: true) with
        {
            Unified = true,
            SelectedIndex = 1,
        };

        List<string> frame = StatusTableRows.Frame(data, 160);

        Assert.All(frame, line => AssertClean(StatusTableRows.Plain(line).Replace(UnifiedTable.Reverse, string.Empty, StringComparison.Ordinal)));
        Assert.StartsWith(UnifiedTable.Reverse, frame[3], StringComparison.Ordinal);
        Assert.Contains("\u001b[31mfailed", frame[3], StringComparison.Ordinal);
    }

    [Fact]
    public void The_selected_row_stays_in_view_when_the_rows_do_not_fit_and_the_footer_is_drawn_last()
    {
        StatusRow[] rows = [.. Enumerable.Range(0, 30).Select(i => Filled("row-" + i.ToString("D2", System.Globalization.CultureInfo.InvariantCulture)))];
        StatusTable.FrameData data = Data(rows) with { SelectedIndex = 25, Footer = [WatchActions.Keys] };

        List<string> frame = StatusTable.Frame(data, _now, 120, 12);

        Assert.Equal(12, frame.Count);
        Assert.Contains("row-25", Assert.Single(frame, l => l.StartsWith(UnifiedTable.Reverse, StringComparison.Ordinal)), StringComparison.Ordinal);
        Assert.Equal(WatchActions.Keys, frame[^1]);
        Assert.Contains(frame, l => l.Contains("more", StringComparison.Ordinal));
    }

    [Fact]
    public void The_json_fields_of_a_row_are_its_source_its_cells_and_its_marks()
    {
        StatusMerge.Cells cells = Cells(role: SessionMeta.Orchestrator, state: "waiting", step: "step", since: _now - TimeSpan.FromSeconds(5), cost: "$0.25");
        StatusRow session = Filled("ses_j", cells, marks: [StatusMerge.ReloadMark]) with
        {
            Session = new ServerSession("ses_j"),
        };

        JsonObject o = UnifiedTable.Json(session);

        Assert.Equal("server", o["source"]!.GetValue<string>());
        Assert.Equal("ses_j", o["session_id"]!.GetValue<string>());
        Assert.Equal(("repo", "orchestrator", "waiting", "step", "$0.25"),
            (o["track"]!.GetValue<string>(), o["role"]!.GetValue<string>(), o["state"]!.GetValue<string>(), o["step"]!.GetValue<string>(), o["cost"]!.GetValue<string>()));
        Assert.Equal(StatusDocs.Stamp(_now - TimeSpan.FromSeconds(5)), o["step_since"]!.GetValue<string>());
        Assert.Equal([StatusMerge.ReloadMark], o["marks"]!.AsArray().Select(m => m!.GetValue<string>()), StringComparer.Ordinal);
        Assert.Equal("index", UnifiedTable.Json(Filled())["source"]!.GetValue<string>());
        Assert.False(UnifiedTable.Json(Filled()).ContainsKey("session_id"));
    }
}
