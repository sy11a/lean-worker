// The one table of `status` (spec T2; plan P3-10) when a v2 server is configured, a Claude record exists or a wake is
// open: the columns TRACK, ROLE, STATE, NAME, STEP (the current step or tool), TIME (in it), FILL, COST, VERDICT and NOTE
// (the T8 marks, then the detail). Without any of these the v1 table (StatusTable, StatusText) is drawn unchanged. Every cell passes
// through TerminalText.Clean with its limit, so a server's answer or a run's file can put no escape on the terminal.
// On a terminal the columns are dropped by width in the order FILL, COST, TIME, ROLE, STEP, TRACK, NOTE (FILL first, as
// in the v1 table); STATE, NAME and VERDICT are never dropped, and VERDICT carries a trailing "!" for a marked row so a
// mark stays visible however narrow the window (the verdict is fitted to the column less 2, then " !" appended: the
// mark is never cut).

using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace LeanWorker;

internal static class UnifiedTable
{
    /// <summary>
    /// Reverse video, for the row the watch's actions apply to.
    /// </summary>
    public const string Reverse = "\u001b[7m";

    private const int NameMin = TableLayout.NameMin;
    private const int Gap = TableLayout.Gap;
    private const string Red = "\u001b[31m";
    private const string Yellow = "\u001b[33m";

    // The VERDICT cell's attention mark (T8).
    private const string Mark = " !";

    private static readonly CultureInfo _ic = CultureInfo.InvariantCulture;

    // The longest value of each column the plain output prints, in display order.
    private static readonly int[] _limits = [130, 16, 24, 120, 64, 16, 16, 32, 32, 300];

    private static readonly string[] _titles = ["TRACK", "ROLE", "STATE", "NAME", "STEP", "TIME", "FILL", "COST", "VERDICT", "NOTE"];

    private sealed record Column(int Index, int Width, bool Right);

    private static readonly Column _track = new(0, 16, Right: false);
    private static readonly Column _role = new(1, 6, Right: false);
    private static readonly Column _state = new(2, 11, Right: false);
    private static readonly Column _name = new(3, NameMin, Right: false);
    private static readonly Column _step = new(4, 12, Right: false);
    private static readonly Column _time = new(5, 6, Right: true);
    private static readonly Column _fill = new(6, 6, Right: true);
    private static readonly Column _cost = new(7, 7, Right: true);
    private static readonly Column _verdict = new(8, 19, Right: false);
    private static readonly Column _note = new(9, 12, Right: false);

    /// <summary>
    /// The cells of a row (already filled, <see cref="StatusMerge.Fill"/>), cleaned, in display order.
    /// </summary>
    internal static string[] Cells(StatusRow r, DateTimeOffset now)
    {
        StatusMerge.Cells c = r.Unified ?? new StatusMerge.Cells(Track: "-", Role: "-", r.State, Step: "-", Since: null, Fill: "-", Cost: "-", Verdict: "-", r.Detail);
        string time = c.Since is { } since && now > since ? StatusTable.Short(now - since) : "-";
        string name = new string(' ', 2 * Math.Clamp(r.Depth, 0, StatusLayout.MaxDepth)) + TerminalText.Clean(r.Name, _limits[3]);
        // m5: the verdict is cut to leave room for the mark, never the mark.
        string verdict = r.Marks.Count > 0 ? TerminalText.Clean(c.Verdict, _limits[8] - Mark.Length) + Mark : TerminalText.Clean(c.Verdict, _limits[8]);
        string role = c.Role is SessionMeta.Orchestrator ? "orch" : c.Role;
        string[] raw = [c.Track, role, c.State, name, c.Step, time, c.Fill, c.Cost, verdict, c.Note];
        return [.. raw.Select((cell, i) => i is 3 or 8 ? cell : TerminalText.Clean(cell, _limits[i]))];
    }

    /// <summary>
    /// A cell fitted to its column; a marked row's verdict fitted to the column less the mark, then the mark appended.
    /// </summary>
    private static string FitCell(StatusRow r, string[] cells, Column c, int nameWidth)
    {
        if (c == _verdict && r.Marks.Count > 0 && cells[8].EndsWith(Mark, StringComparison.Ordinal) && c.Width > Mark.Length)
        {
            string verdict = StatusTable.Fit(cells[8][..^Mark.Length], c.Width - Mark.Length, right: false).TrimEnd();
            return StatusTable.Fit(verdict + Mark, c.Width, right: false);
        }

        return StatusTable.Fit(cells[c.Index], c == _name ? nameWidth : c.Width, c.Right);
    }

    /// <summary>
    /// The plain lines: the column titles, then one line per row, the columns padded to the widest value (numbers
    /// right-aligned), the note last and not padded.
    /// </summary>
    public static List<string> Lines(IReadOnlyList<StatusRow> rows, DateTimeOffset now)
    {
        List<string[]> cells = [_titles, .. rows.Select(r => Cells(r, now))];
        int[] widths = [.. Enumerable.Range(0, _titles.Length).Select(c => cells.Max(row => row[c].Length))];
        return [.. cells.Select(row => string.Join("  ", row.Select((cell, c) => Pad(cell, widths[c], c))).TrimEnd())];
    }

    // Numbers right-aligned (time, fill, cost); the note last and not padded; text left-aligned.
    private static string Pad(string cell, int width, int column)
    {
        return column switch
        {
            5 or 6 or 7 => cell.PadLeft(width),
            9 => cell,
            _ => cell.PadRight(width),
        };
    }

    private static string Source(StatusRow r)
    {
        if (r.Session is not null)
        {
            return "server";
        }

        if (r.Record is not null)
        {
            return "record";
        }

        return r.Wake is not null ? "wake" : "index";
    }

    /// <summary>
    /// The one-table fields of a row for --json: its source, the T2 cells and the marks.
    /// </summary>
    public static JsonObject Json(StatusRow r)
    {
        ArgumentNullException.ThrowIfNull(r);
        StatusMerge.Cells? c = r.Unified;
        JsonObject o = new()
        {
            ["source"] = Source(r),
            ["track"] = c?.Track,
            ["role"] = c?.Role,
            ["state"] = c?.State,
            ["step"] = c?.Step,
            ["step_since"] = c?.Since is { } since ? RunStatus.Stamp(since) : null,
            ["fill"] = c?.Fill,
            ["cost"] = c?.Cost,
            ["verdict"] = c?.Verdict,
            ["marks"] = new JsonArray([.. r.Marks.Select(m => (JsonNode?)JsonValue.Create(m))]),
        };
        if (r.Session is { } s)
        {
            o["session_id"] = s.Id;
        }

        return o;
    }

    /// <summary>
    /// The terminal frame (as <see cref="StatusTable.Frame"/>): header, error line, titles, rows (the selected one in
    /// reverse video), then the footer lines of the watch (its prompt, the last action's answer, the keys).
    /// </summary>
    public static List<string> Frame(StatusTable.FrameData data, DateTimeOffset now, int width, int height)
    {
        if (width < StatusTable.MinWidth)
        {
            return [StatusTable.Fit(string.Create(_ic, $"terminal too narrow ({StatusTable.MinWidth} columns needed)"), width, right: false)];
        }

        (List<Column> columns, int nameWidth) = Layout(width);
        List<string> lines = [StatusTable.Fit(StatusTable.Header(data, now), width, right: false)];
        if (data.HeaderError is { } error)
        {
            string text = StatusTable.Fit(TerminalText.Clean(error, StatusText.ScopeLimit), width, right: false).TrimEnd();
            lines.Add(data.Color ? Red + text + StatusTable.Reset : text);
        }

        lines.Add(Join(columns, _titles, nameWidth));
        List<string> footer = [.. data.Footer.Select(f => StatusTable.Fit(TerminalText.Clean(f, StatusText.ScopeLimit), width, right: false).TrimEnd())];
        int room = Math.Max(0, height - lines.Count - footer.Count);
        int shown = data.Rows.Count <= room ? data.Rows.Count : Math.Max(0, room - 1);
        int first = Math.Clamp(data.SelectedIndex - shown + 1, 0, Math.Max(0, data.Rows.Count - shown));
        lines.AddRange(data.Rows.Skip(first).Take(shown).Select((r, i) => RowLine(r, columns, nameWidth, data, now, first + i == data.SelectedIndex)));
        if (shown < data.Rows.Count && room > 0)
        {
            lines.Add(StatusTable.Fit(string.Create(_ic, $"... {data.Rows.Count - shown} more"), width, right: false));
        }

        lines.AddRange(footer);
        return [.. lines.Take(Math.Max(1, height))];
    }

    /// <summary>
    /// The columns that fit: the optional ones dropped in the order FILL, COST, TIME, ROLE, STEP, TRACK, NOTE until the
    /// rest fits; NAME takes what is left up to 28, NOTE anything beyond that.
    /// </summary>
    private static (List<Column> Columns, int NameWidth) Layout(int width)
    {
        Column[] dropOrder = [_fill, _cost, _time, _role, _step, _track, _note];
        return TableLayout.Fit(width, dropOrder, kept => Ordered(kept), c => c.Width, (c, spare) => c == _note ? c with { Width = c.Width + spare } : c);
    }

    private static List<Column> Ordered(HashSet<Column> kept)
    {
        Column[] all = [_track, _role, _state, _name, _step, _time, _fill, _cost, _verdict, _note];
        return [.. all.Where(c => c == _state || c == _name || c == _verdict || kept.Contains(c))];
    }

    private static string Join(List<Column> columns, string[] cells, int nameWidth) =>
        string.Join(new string(' ', Gap), columns.Select(c => StatusTable.Fit(cells[c.Index], c == _name ? nameWidth : c.Width, c.Right))).TrimEnd();

    private static string RowLine(StatusRow r, List<Column> columns, int nameWidth, StatusTable.FrameData data, DateTimeOffset now, bool selected)
    {
        string[] cells = Cells(r, now);
        List<string> fitted = [.. columns.Select(c => FitCell(r, cells, c, nameWidth))];
        bool bold = data.Unacknowledged.Contains(r);
        string attribute = (bold ? StatusTable.Bold : string.Empty) + (selected ? Reverse : string.Empty);
        int state = columns.IndexOf(_state);
        string colour = data.Color ? Colour(r.Unified?.State ?? r.State) : string.Empty;
        if (colour.Length > 0)
        {
            fitted[state] = colour + fitted[state] + StatusTable.Reset + attribute;
        }

        string text = string.Join(new string(' ', Gap), fitted);
        text = selected ? text : text.TrimEnd();
        return attribute.Length > 0 ? attribute + text + StatusTable.Reset : text;
    }

    private static string Colour(string state)
    {
        return state switch
        {
            StatusStates.Failed or StatusStates.Lost or StatusStates.Orphaned or StatusStates.Gone => Red,
            StatusStates.Waiting or StatusStates.Stale or StatusStates.Interrupted => Yellow,
            _ => string.Empty,
        };
    }

    /// <summary>
    /// A line of text that names the selected row for the watch's prompts.
    /// </summary>
    internal static string Describe(StatusRow r)
    {
        StringBuilder sb = new();
        _ = sb.Append(TerminalText.Clean(r.Name, 64));
        if (r.Unified is { } c)
        {
            _ = sb.Append(" (").Append(TerminalText.Clean(c.Track, 64)).Append(", ").Append(TerminalText.Clean(c.Role, 16)).Append(')');
        }

        return sb.ToString();
    }
}
