// The WAITS section of `lw status` (docs/spec/lw-runs-waits.md, section 5, N1-N5): the read-only
// rendering of sessionctl's snapshot (<state>/sessionctl/snapshot.json). lean-worker reads it and
// never writes it, and never derives a wait from its own stores (the 2026-12-06 amendment). A
// state is never derived from the age of a file (T3's rule): the tick writes the state, this view
// reads it — the only age rule is the snapshot's own, stale within two tick periods (N4, the
// external dead-man's reader side of G7). Rows are never dropped and never invented. The view
// never triggers a tick, never delivers, never writes the store.

using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace LeanWorker;

internal static class WaitsView
{
    /// <summary>
    /// Two tick periods (G1's 30 s, G7's watchdog): an older snapshot is stale (N4).
    /// </summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(60);

    /// <summary>
    /// The columns of the section (N3).
    /// </summary>
    internal static readonly string[] Titles = ["STATE", "WAIT", "TRACK", "UNIT/JOB", "DEADLINE", "RENEWED", "NOTE"];

    /// <summary>
    /// The longest value of each column the plain output prints; a longer one is cut with a trailing
    /// cut mark, the way every value from another process's file is.
    /// </summary>
    internal static readonly int[] Limits = [12, 26, 24, 64, 24, 8, 120];

    /// <summary>
    /// The JSON keys of the seven cells, in display order (N5).
    /// </summary>
    private static readonly string[] _cellNames = ["state", "wait", "track", "unit", "deadline", "renewed", "note"];

    /// <summary>
    /// The states that carry the attention mark (N3).
    /// </summary>
    private static readonly string[] _markedStates = ["overdue", "held"];

    private const string Dash = "-";

    /// <summary>
    /// One row of the section: its cells (already cleaned, in display order) and whether it is a
    /// marked row (overdue, held) — a marked row is never cut by the listing's window (N3, T8's shape).
    /// </summary>
    internal sealed record Line(string[] Cells, bool Marked);

    /// <summary>
    /// One read of the snapshot: its header line (N3's counters or N4's stale text) and its rows.
    /// </summary>
    internal sealed record Section(string Header, List<Line> Rows);

    /// <summary>
    /// The section of the snapshot under <paramref name="stateRoot"/>; null when there is none (no
    /// state dir, no snapshot file, or one the view cannot use as N2's schema 1 — the section never
    /// invents a row from a file it cannot read whole).
    /// </summary>
    public static Section? Read(string? stateRoot, DateTimeOffset now)
    {
        if (SessionCtl.Root(stateRoot) is not { } root)
        {
            return null;
        }

        string path = Path.Combine(root, SessionCtl.SnapshotName);
        StatusFile.Content content = StatusFile.Read(path);
        if (content.Bytes is not { } bytes)
        {
            return null;
        }

        try
        {
            return Parse(Json.Utf8.GetString(bytes), path, now);
        }
        catch (Exception ex) when (ex is LaunchException or InvalidOperationException or FormatException or ArgumentException
                                  or System.Text.Json.JsonException or DecoderFallbackException)
        {
            return null;
        }
    }

    /// <summary>
    /// The snapshot's text as the section: the header (N3, or N4's stale text) and the rows of
    /// waits[], units[] and scopes[] (each job its own row). Every value passes through
    /// <see cref="TerminalText.Clean"/>, so the snapshot can put no escape on the terminal.
    /// </summary>
    internal static Section Parse(string text, string file, DateTimeOffset now)
    {
        JsonObject doc = ContextLine.Document(text, file);
        if (doc["schema"] is not JsonValue sv || !sv.TryGetValue(out int schema) || schema is not 1)
        {
            throw new LaunchException($"{file}: schema must be the number 1, got {ContextLine.Shown(doc["schema"])}");
        }

        bool stale = Stale(doc, file, now, out DateTimeOffset generatedAt);
        List<Line> rows = [];
        rows.AddRange(WaitLines(doc, stale));
        rows.AddRange(UnitLines(doc, stale));
        rows.AddRange(ScopeLines(doc, stale));
        return new Section(Header(doc, counters: doc["counters"] as JsonObject, stale, now - generatedAt), rows);
    }

    /// <summary>
    /// Whether the snapshot is stale (N4): older than two tick periods. Its generatedAt must parse.
    /// </summary>
    private static bool Stale(JsonObject doc, string file, DateTimeOffset now, out DateTimeOffset generatedAt)
    {
        generatedAt = StatusReader.Time(Json.Str(doc, "generatedAt"))
            ?? throw new LaunchException($"{file}: generatedAt must be an RFC 3339 time, got {ContextLine.Shown(doc["generatedAt"])}");
        return now > generatedAt && now - generatedAt > StaleAfter;
    }

    /// <summary>
    /// The header line (N3): the counters and the snapshot time, or N4's stale text.
    /// </summary>
    private static string Header(JsonObject doc, JsonObject? counters, bool stale, TimeSpan age)
    {
        if (stale)
        {
            return $"waits: snapshot stale ({StatusText.Duration(age)}); tick dead?";
        }

        return string.Create(CultureInfo.InvariantCulture,
            $"waits: lost {Json.Num(counters?["lost"])} ignored {Json.Num(counters?["ignored"])} held {Json.Num(counters?["held"])}"
            + $" (snapshot {StatusReader.Time(Json.Str(doc, "generatedAt")):yyyy-MM-dd'T'HH:mm:ss'Z'})");
    }

    /// <summary>
    /// The rows of the snapshot's waits[] (N2): one per wait record, the overdue and held ones marked (N3).
    /// </summary>
    private static IEnumerable<Line> WaitLines(JsonObject doc, bool stale)
    {
        List<Line> rows = [];
        if (doc["waits"] is not JsonArray waits)
        {
            return rows;
        }

        foreach (JsonObject w in waits.OfType<JsonObject>())
        {
            // The mark rides the overdue and held states (N3); a stale row reads STATE stale, keeps its note and is
            // still never cut.
            string raw = Text(Json.Str(w, "state"), Limits[0]);
            bool attention = !stale && _markedStates.Contains(raw, StringComparer.Ordinal);
            rows.Add(new Line(
            [
                StateCell(stale, Json.Str(w, "state"), attention),
                Cell(Json.Str(w, "waitId"), Limits[1]),
                Cell(Json.Str(w, "track"), Limits[2]),
                Cell(Json.Str(w, "unit"), Limits[3]),
                Cell(Json.Str(w, "deadline"), Limits[4]),
                Cell(Renewed(StatusProbe.NumOrNull(w["renewed"])), Limits[5]),
                Cell(Json.Str(w, "note"), Limits[6], attention),
            ], attention));
        }

        return rows;
    }

    /// <summary>
    /// The rows one snapshot array yields (N2): one <see cref="Line"/> per object of the array, none
    /// when the snapshot names no array — rows are never invented.
    /// </summary>
    private static List<Line> Rows(JsonNode? items, Func<JsonObject, Line> line)
    {
        List<Line> rows = [];
        if (items is JsonArray array)
        {
            rows.AddRange(array.OfType<JsonObject>().Select(line));
        }

        return rows;
    }

    /// <summary>
    /// The rows of the snapshot's units[] (N2): the tier-1 units the tick watches, the result in the
    /// note when the payload carried one.
    /// </summary>
    private static IEnumerable<Line> UnitLines(JsonObject doc, bool stale)
    {
        return Rows(doc["units"], unit => new Line(
        [
            StateCell(stale, Json.Str(unit, "state")),
            Dash,
            Cell(Json.Str(unit, "track"), Limits[2]),
            Cell(Json.Str(unit, "unit"), Limits[3]),
            Cell(Json.Str(unit, "endedAt"), Limits[4]),
            Dash,
            ResultNote(Json.Str(unit, "result")),
        ], Marked: false));
    }

    /// <summary>
    /// The rows of the snapshot's scopes[] (N2, N3): the session scope as STATE populated/idle, then
    /// one row per per-call job saying ended — an unstamped child has no job row at all (E6, S5 leg 1).
    /// </summary>
    private static IEnumerable<Line> ScopeLines(JsonObject doc, bool stale)
    {
        List<Line> rows = [];
        if (doc["scopes"] is not JsonArray scopes)
        {
            return rows;
        }

        foreach (JsonObject s in scopes.OfType<JsonObject>())
        {
            string track = Cell(Json.Str(s, "track"), Limits[2]);
            rows.Add(new Line(
            [
                StateCell(stale, Json.Str(s, "state"), marked: false),
                Dash,
                track,
                Cell(Json.Str(s, "scope"), Limits[3]),
                Dash,
                Dash,
                Cell(Json.Str(s, "session"), Limits[6]),
            ], Marked: false));
            rows.AddRange(JobLines(s, track, stale));
        }

        return rows;
    }

    private static IEnumerable<Line> JobLines(JsonObject scope, string track, bool stale)
    {
        return Rows(scope["jobs"], job => new Line(
        [
            StateCell(stale, Json.Str(job, "state")),
            Dash,
            track,
            Cell(Json.Str(job, "scope"), Limits[3]),
            Cell(Json.Str(job, "endedAt"), Limits[4]),
            Dash,
            Dash,
        ], Marked: false));
    }

    /// <summary>
    /// A row's STATE cell: the snapshot's state, `stale` for every row of a stale snapshot (N4), the
    /// attention mark (N3) on a marked row.
    /// </summary>
    private static string StateCell(bool stale, string? state, bool marked = false)
    {
        if (stale)
        {
            return "stale";
        }

        return Cell(state, Limits[0], marked);
    }

    /// <summary>
    /// A cell as the view prints it: cleaned, "-" when the snapshot names none, the attention mark
    /// (N3) appended on a marked row.
    /// </summary>
    private static string Cell(string? value, int limit, bool marked = false)
    {
        string cleaned = TerminalText.Clean(value, limit);
        if (cleaned.Length is 0)
        {
            return Dash;
        }

        return marked ? cleaned + " !" : cleaned;
    }

    private static string ResultNote(string? result) =>
        string.IsNullOrEmpty(result) ? Dash : "result " + TerminalText.Clean(result, Limits[6] - "result ".Length);

    private static string Renewed(long? renewed) => renewed is { } n && n > 0 ? string.Create(CultureInfo.InvariantCulture, $"×{n}") : Dash;

    private static string Text(string? value, int limit) => TerminalText.Clean(value, limit);

    /// <summary>
    /// The plain lines of the section: the header, the column titles and one line per row, the
    /// columns padded to the widest value (RENEWED right-aligned), the NOTE last and not padded.
    /// </summary>
    public static List<string> PlainLines(Section section) =>
        TableLayout.PlainLines(Titles.Length, [Titles, .. section.Rows.Select(r => r.Cells)], (cell, width, column) => Pad(cell, width, column));

    private static string Pad(string cell, int width, int column)
    {
        return column switch
        {
            5 => cell.PadLeft(width),
            6 => cell,
            _ => cell.PadRight(width),
        };
    }

    /// <summary>
    /// The section's lines for a frame of <paramref name="width"/> columns: the header and the titles
    /// first, then the rows in display order, each fitted to the width so no line wraps.
    /// </summary>
    public static List<(string Text, bool Marked)> FrameLines(Section section, int width)
    {
        List<string> plain = PlainLines(section);
        List<(string Text, bool Marked)> lines = [(StatusTable.Fit(section.Header, width, right: false).TrimEnd(), false)];
        lines.AddRange(plain.Select((line, i) => (StatusTable.Fit(line, width, right: false).TrimEnd(), i > 0 && section.Rows[i - 1].Marked)));
        return lines;
    }

    /// <summary>
    /// Appends the section to <paramref name="lines"/> within a frame of <paramref name="width"/> by
    /// <paramref name="height"/> that already holds <paramref name="footerCount"/> footer lines: the
    /// header and titles when there is room, then the rows with every marked row shown — a marked
    /// row is never cut by the window (N3, T8's shape) — and a count of the rows left out.
    /// </summary>
    public static void AppendToFrame(List<string> lines, Section? section, int width, int height, int footerCount)
    {
        if (section is null)
        {
            return;
        }

        List<(string Text, bool Marked)> all = FrameLines(section, width);
        int room = height - lines.Count - footerCount;
        if (room <= 0 || all.Count is 0)
        {
            return;
        }

        int fixedLines = Math.Min(2, all.Count);
        int budget = room - fixedLines;
        if (budget < 0)
        {
            // Room only for part of the header and titles: they go, the rows do not pretend to fit.
            lines.AddRange(all.Take(room).Select(l => l.Text));
            return;
        }

        List<(string Text, bool Marked)> rest = [.. all.Skip(fixedLines)];
        List<string> shown = ShownRows(rest, budget, width);
        lines.AddRange(all.Take(fixedLines).Select(l => l.Text));
        lines.AddRange(shown);
    }

    /// <summary>
    /// The line that counts the rows left out of the window.
    /// </summary>
    private static string CutLine(int cut, int width) =>
        StatusTable.Fit(string.Create(CultureInfo.InvariantCulture, $"... {cut} waits not shown"), width, right: false).TrimEnd();

    /// <summary>
    /// The rows of the section a window of <paramref name="budget"/> lines shows, in order, every
    /// marked row among them — a marked row is never cut by the window, unmarked rows give way
    /// (N3) — and, when rows were left out, the line that counts them.
    /// </summary>
    private static List<string> ShownRows(List<(string Text, bool Marked)> rows, int budget, int width)
    {
        int markedCount = rows.Count(l => l.Marked);
        int unmarkedBudget = Math.Max(0, budget - markedCount);
        List<string> shown = [];
        int unmarkedShown = 0;
        int cut = 0;
        foreach ((string text, bool marked) in rows)
        {
            if (marked)
            {
                shown.Add(text);
            }
            else if (unmarkedShown < unmarkedBudget)
            {
                shown.Add(text);
                unmarkedShown++;
            }
            else
            {
                cut++;
            }
        }

        if (cut is 0)
        {
            return shown;
        }

        shown.Add(CutLine(cut, width));
        return shown;
    }

    /// <summary>
    /// The section as the --json document's <c>waits</c> array (N5): one object per row beside the
    /// table rows.
    /// </summary>
    public static JsonArray JsonRows(Section section)
    {
        JsonArray rows = [];
        foreach (Line row in section.Rows)
        {
            JsonObject record = [];
            for (int c = 0; c < _cellNames.Length; c++)
            {
                record[_cellNames[c]] = JsonOrNull(row.Cells[c]);
            }

            record["marked"] = row.Marked;
            rows.Add(record);
        }

        return rows;
    }

    private static JsonNode? JsonOrNull(string cell) => cell is Dash ? null : cell;
}
