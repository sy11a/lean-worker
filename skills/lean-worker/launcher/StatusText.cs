// The one-shot output of `status`: one header line and one line per run, plain text without
// escapes (docs/research/live-status/README.md, section 4.2), and the --json document.

using System.Globalization;
using System.Text.Json.Nodes;

namespace LeanWorker;

internal static class StatusText
{
    public const string ListSchema = "lean-worker.status-list/1";

    private static readonly CultureInfo _ic = CultureInfo.InvariantCulture;

    /// <summary>
    /// The rows in display order: attention first (newest first), then live runs by start, then the
    /// rest, newest first.
    /// </summary>
    public static List<StatusRow> Order(IEnumerable<StatusRow> rows) => [.. rows.OrderBy(r => Group(r)).ThenBy(r => SortKey(r))];

    // Live rows by start (oldest first); attention and ended rows newest first.
    private static long SortKey(StatusRow r) => Group(r) is 1 ? Ticks(r.StartedAt) : -Ticks(r.EndedAt ?? r.StartedAt);

    private static int Group(StatusRow r)
    {
        if (r.Attention)
        {
            return 0;
        }

        return r.Live ? 1 : 2;
    }

    private static long Ticks(DateTimeOffset? t) => t?.UtcTicks ?? 0;

    /// <summary>
    /// The header: what was read and how many runs are live, ended and need attention.
    /// </summary>
    public static string Header(string scope, IReadOnlyCollection<StatusRow> rows, int hidden, string? since)
    {
        int attention = rows.Count(r => r.Attention);
        string text = string.Create(_ic,
            $"lean-worker status: {TerminalText.Clean(scope, ScopeLimit)}, {rows.Count(r => r.Live)} live, {rows.Count(r => r.Ended)} ended, {attention} {(attention is 1 ? "needs" : "need")} attention");
        int legacy = rows.Count(r => r.State is StatusStates.Legacy);
        if (legacy > 0)
        {
            text += string.Create(_ic, $", {legacy} legacy");
        }

        if (hidden > 0)
        {
            text += string.Create(_ic, $", {hidden} older than {since} not shown");
        }

        return text;
    }

    /// <summary>
    /// The longest value of each column the plain output prints (state, name, runtime, model,
    /// calls, cost, elapsed, detail); a longer one is cut with a trailing <see cref="TerminalText.CutMark"/>.
    /// </summary>
    internal static readonly int[] CellLimits = [24, 120, 16, 64, 24, 32, 16, 300];

    /// <summary>
    /// The longest scope the header prints.
    /// </summary>
    internal const int ScopeLimit = 300;

    /// <summary>
    /// The longest OWNER cell (a key's short form).
    /// </summary>
    internal const int OwnerLimit = 40;

    /// <summary>
    /// The run lines, the columns padded to the widest value. Every cell passes through
    /// <see cref="TerminalText.Clean"/> with its column's limit, so one run stays one line whatever
    /// its files hold. A nested row's name is indented two spaces per level (<see cref="StatusRow.Depth"/>);
    /// with <paramref name="ownerColumn"/> an OWNER cell (the run's first owner key, short) follows the name.
    /// </summary>
    public static List<string> Lines(IReadOnlyList<StatusRow> rows, DateTimeOffset now, bool ownerColumn = false)
    {
        List<string[]> cells = [.. rows.Select(r => RowCells(r, now, ownerColumn))];
        int columns = cells.Count > 0 ? cells[0].Length : 0;
        int[] widths = [.. Enumerable.Range(0, columns).Select(c => cells.Max(row => row[c].Length))];
        int shift = ownerColumn ? 1 : 0;
        return [.. cells.Select(row => string.Join("  ", row.Select((cell, c) => Pad(cell, widths[c], c - shift))).TrimEnd())];
    }

    private static string[] RowCells(StatusRow r, DateTimeOffset now, bool ownerColumn)
    {
        string[] cells = [.. Cells(r, now).Select((cell, c) => TerminalText.Clean(cell, CellLimits[c]))];
        cells[1] = new string(' ', 2 * Math.Clamp(r.Depth, 0, StatusLayout.MaxDepth)) + cells[1];
        if (!ownerColumn)
        {
            return cells;
        }

        string owner = r.OwnerKey is { } key ? TerminalText.Clean(OwnerKeys.Short(key), OwnerLimit) : "-";
        return [cells[0], cells[1], owner, .. cells[2..]];
    }

    // Numbers right-aligned (calls, cost, elapsed); text left-aligned; the detail is last and not
    // padded. The column is counted without the OWNER column: every column before the numbers is
    // text, so shifting them by one keeps them left-aligned.
    private static string Pad(string cell, int width, int column)
    {
        return column switch
        {
            4 or 5 or 6 => cell.PadLeft(width),
            7 => cell,
            _ => cell.PadRight(width),
        };
    }

    private static string[] Cells(StatusRow r, DateTimeOffset now)
    {
        if (r.Status is not { } doc)
        {
            return [r.State, r.Name, "-", "-", "-", "-", "-", r.Detail];
        }

        JsonObject? spec = doc["spec"] as JsonObject;
        JsonObject? live = doc["live"] as JsonObject;
        string runtime = Json.Str(spec, "runtime") switch { "claude" => "cc", "opencode" => "oc", { } other => other, null => "-" };
        string calls = Json.Num(live?["api_calls"]).ToString(_ic) + " calls";
        string cost = Money(Json.Dec(live, "cost_usd")) + "/" + Money(Json.Dec(spec, "budget_usd"));
        return [StateText(r, live), r.Name, runtime, Json.Str(spec, "model") ?? "-", calls, cost, Duration(Elapsed(r, doc, live, now)), r.Detail];
    }

    /// <summary>
    /// The STATE cell: the state, or the gate round (gate r2/3) while a gate runs.
    /// </summary>
    internal static string StateText(StatusRow r, JsonObject? live)
    {
        if (r.State is not StatusStates.Gate || StatusProbe.NumOrNull(live?["gate_round"]) is not { } round)
        {
            return r.State;
        }

        string max = StatusProbe.NumOrNull(live?["gate_max_rounds"]) is { } m ? "/" + m.ToString(_ic) : string.Empty;
        return "gate r" + round.ToString(_ic) + max;
    }

    /// <summary>
    /// The run's elapsed time: the writer's monotonic count, plus the time since its last write
    /// while the run is live.
    /// </summary>
    internal static TimeSpan Elapsed(StatusRow r, JsonObject doc, JsonObject? live, DateTimeOffset now)
    {
        // Clamped before any arithmetic: the file's count can be anything (negative, 1e300).
        TimeSpan elapsed = TimeSpan.FromMilliseconds(Math.Clamp(Json.Num(live?["elapsed_ms"]), 0, (long)MaxDuration.TotalMilliseconds));
        if (r.Live && StatusReader.Time(Json.Str(doc, "updated_at")) is { } updated && now > updated)
        {
            elapsed += Clamp(now - updated);
        }

        return Clamp(elapsed);
    }

    /// <summary>
    /// The longest duration shown: anything longer is shown as this.
    /// </summary>
    internal static readonly TimeSpan MaxDuration = TimeSpan.FromDays(3650);

    private static TimeSpan Clamp(TimeSpan t) => t > MaxDuration ? MaxDuration : t;

    /// <summary>
    /// The detail of a live run: the gate round, the last tool and its age, or the quiet age.
    /// </summary>
    public static string LiveDetail(string phase, JsonObject? live, DateTimeOffset now, TimeSpan? quiet)
    {
        if (phase is RunPhase.Done or RunPhase.Failed)
        {
            return $"phase {phase} written, launcher still running";
        }

        if (phase is RunPhase.Gate)
        {
            return StatusProbe.NumOrNull(live?["gate_round"]) is { } round ? "gate round " + round.ToString(_ic) + " running" : "gate running";
        }

        string tool = ToolText(live?["last_tool"] as JsonObject, now);
        if (quiet is { } q)
        {
            return "quiet " + Duration(q) + (tool.Length > 0 ? ", " + tool : string.Empty);
        }

        return tool.Length > 0 ? tool : "-";
    }

    private static string ToolText(JsonObject? tool, DateTimeOffset now)
    {
        if (Json.Str(tool, "name") is not { } name)
        {
            return string.Empty;
        }

        TimeSpan? age = StatusReader.Time(Json.Str(tool, "at")) is { } at && now > at ? now - at : null;
        if (Json.Str(tool, "state") is StreamActivity.Running)
        {
            return age is { } running ? $"{name} running for {Duration(running)}" : $"{name} running";
        }

        return age is { } since ? $"last {name} {Duration(since)} ago" : $"last {name}";
    }

    /// <summary>
    /// The detail of an ended run: the failure message for a launch failure (with the summary's
    /// status when it was written), else the run dir and the turn count.
    /// </summary>
    public static string EndDetail(string runDir, JsonObject doc, JsonObject end)
    {
        if (Json.Str(end, "status") is RunStatus.LaunchFailed)
        {
            string error = Json.Str(end, "error") ?? "launcher failed";
            return Json.Bool(end, "after_summary") ? $"(after summary: {Json.Str(end, "summary_status")}) {error}" : error;
        }

        if (Json.Str(end, "status") is RunStatus.LauncherSignalled)
        {
            return Json.Str(end, "signal") is { } signal ? "(signalled, " + signal + ")" : "(signalled)";
        }

        string turns = StatusProbe.NumOrNull((doc["live"] as JsonObject)?["turns"]) is { } t ? ", " + t.ToString(_ic) + " turns" : string.Empty;
        return runDir + turns + SessionNotes(doc);
    }

    /// <summary>
    /// A v2 run's session notes (spec S6: resumed after a server restart, or server restarted), as "; note" each;
    /// empty without any.
    /// </summary>
    public static string SessionNotes(JsonObject doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        return doc["session_notes"] is JsonArray notes
            ? string.Concat(notes.Select(n => n is JsonValue v && v.TryGetValue(out string? s) ? "; " + s : string.Empty))
            : string.Empty;
    }

    /// <summary>
    /// The --json document: each run its status.json content (or the directory-only fields) plus
    /// the derived state, liveness and detail.
    /// </summary>
    public static JsonObject Document(IEnumerable<StatusRow> rows, DateTimeOffset now) => Document(rows, now, scope: null, caller: null);

    /// <summary>
    /// The --json document with the listing's scope and, for an owner scope, the caller's keys.
    /// </summary>
    public static JsonObject Document(IEnumerable<StatusRow> rows, DateTimeOffset now, string? scope, JsonObject? caller)
    {
        JsonObject doc = new()
        {
            ["schema"] = ListSchema,
            ["generated_at"] = RunStatus.Stamp(now),
        };
        if (scope is not null)
        {
            doc["scope"] = scope;
        }

        if (caller is not null)
        {
            doc["caller"] = caller;
        }

        doc["runs"] = new JsonArray([.. rows.Select(r => (JsonNode)RowJson(r))]);
        return doc;
    }

    private static JsonObject RowJson(StatusRow r)
    {
        JsonObject o = r.Status?.DeepClone().AsObject() ?? FilelessJson(r);
        o["state"] = r.State;
        o["liveness"] = r.Liveness;
        o["detail"] = r.Detail;
        if (r.Quiet is { } q)
        {
            o["quiet_ms"] = (long)Clamp(q).TotalMilliseconds;
        }

        AddListingFields(o, r);
        if (r.Unified is not null)
        {
            // The one table (spec T2): its cells beside the run's own fields.
            o["table"] = UnifiedTable.Json(r);
        }

        return o;
    }

    /// <summary>
    /// The --json object of a row without a status file: a run's directory fields, or for a row of the server, a record
    /// or a wake (no directory) its key.
    /// </summary>
    private static JsonObject FilelessJson(StatusRow r)
    {
        if (r.SourceKey is { } key)
        {
            return new JsonObject
            {
                ["key"] = key,
                ["name"] = r.Name,
                ["started_at"] = r.StartedAt is { } s ? RunStatus.Stamp(s) : null,
                ["ended_at"] = r.EndedAt is { } e ? RunStatus.Stamp(e) : null,
            };
        }

        return new JsonObject
        {
            ["dir"] = Path.GetFullPath(r.Dir),
            ["id"] = Path.GetFileName(Path.TrimEndingDirectorySeparator(r.Dir)),
            ["name"] = r.Name,
            ["started_at"] = r.StartedAt is { } t ? RunStatus.Stamp(t) : null,
            ["summary_status"] = r.SummaryStatus,
        };
    }

    /// <summary>
    /// The fields the listing adds to a row: its gate chain, its nesting level, the index pointer it
    /// was read through; each only when there is one.
    /// </summary>
    private static void AddListingFields(JsonObject o, StatusRow r)
    {
        if (r.Chain is { } chain)
        {
            o["chain"] = chain.DeepClone();
        }

        if (r.Depth > 0)
        {
            o["depth"] = r.Depth;
        }

        if (r.Pointer is not { } pointer)
        {
            return;
        }

        o["pointer"] = pointer;
    }

    /// <summary>
    /// The detail of a row whose content could not be shown.
    /// </summary>
    internal const string UnshowableDetail = "the run's status holds content that cannot be shown";

    /// <summary>
    /// <paramref name="r"/> when both outputs can show it (its plain cells and its --json object are
    /// built and written once here, at <paramref name="now"/>), else an unreadable row for its
    /// directory with a fixed detail: whatever a run's files hold, the failure stays in its row.
    /// </summary>
    public static StatusRow Checked(StatusRow r, DateTimeOffset now)
    {
        try
        {
            _ = Cells(r, now).Select((cell, c) => TerminalText.Clean(cell, CellLimits[c])).ToArray();
            _ = RowJson(r).ToJsonString(Json.Indented);
            return r;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not AccessViolationException and not StackOverflowException)
        {
            string id = Path.GetFileName(Path.TrimEndingDirectorySeparator(r.Dir));
            return new StatusRow(r.Dir, StatusReader.StampName(id), StatusStates.Unreadable, Liveness.Unknown, Status: null,
                UnshowableDetail, r.StartedAt, EndedAt: null, Attention: true, Quiet: null);
        }
    }

    internal static string Money(decimal? usd) => usd is { } d ? "$" + d.ToString("0.00", _ic) : "-";

    /// <summary>
    /// A duration as the table shows it: 45s, 3m41s, 1h02m.
    /// </summary>
    public static string Duration(TimeSpan t)
    {
        if (t < TimeSpan.Zero)
        {
            t = TimeSpan.Zero;
        }

        t = Clamp(t);

        if (t.TotalHours >= 1)
        {
            return string.Create(_ic, $"{(long)t.TotalHours}h{t.Minutes:00}m");
        }

        return t.TotalMinutes >= 1 ? string.Create(_ic, $"{t.Minutes}m{t.Seconds:00}s") : string.Create(_ic, $"{t.Seconds}s");
    }
}
