// The evidence block: the launcher's own record of what the run did, written next to the worker's
// report so a reader sees the facts and not only the worker's prose. The lines are built from the
// summary the launcher fills, so they cannot drift from summary.json.

using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace LeanWorker;

/// <summary>
/// The evidence block the launcher appends to the run report: the run's status, exit code, terminal
/// reason and duration, the gate's results and the files the run changed, as plain Markdown lines.
/// The lines are built from the summary object the launcher writes to <c>summary.json</c> — the same
/// values, never recomputed — and the worker's own text is left untouched: the block is added after
/// it, separated by a blank line, and never truncated.
/// </summary>
internal static class EvidenceBlock
{
    /// <summary>
    /// The heading the block starts with in the report file.
    /// </summary>
    public const string Heading = "## Evidence (written by the launcher)";

    /// <summary>
    /// The evidence lines of one run, in the order they appear in the block: the run's status, exit
    /// code, terminal reason and duration; for a <c>no-usage</c> run why it ended; one line per gate command (its outcome, exit code and
    /// duration) with its report path on a line of its own when it has one, or a single "not run"
    /// line when no gate ran; then one line per changed file, one line per file outside the write
    /// scope and one line per file the launcher could not read; then the files of the repository's
    /// own git metadata the run changed; then the worktree's line; then the number of processes
    /// the worker left behind. Every value is put on one line, so nothing in it can start a line
    /// of its own.
    /// </summary>
    public static List<string> Build(JsonObject summary, IReadOnlyList<string>? unverified = null,
        IReadOnlyList<string>? gitTamper = null, int leftovers = -1, IReadOnlyList<string>? configChanged = null)
    {
        string status = OneLine(Json.Str(summary, "status") ?? "(none)");
        string terminalReason = OneLine(Json.Str(summary, "terminal_reason") ?? "(none)");
        string exitCode = Json.Num(summary["exit_code"]).ToString(CultureInfo.InvariantCulture);
        string durationMs = Json.Num(summary["duration_ms"]).ToString(CultureInfo.InvariantCulture);

        List<string> lines =
        [
            $"- status: {status}",
            $"- exit_code: {exitCode}",
            $"- terminal_reason: {terminalReason}",
            $"- duration_ms: {durationMs}",
        ];
        lines.AddRange(NoUsageLines(summary, status));
        lines.AddRange(GateLines(summary["gate"] as JsonObject));
        lines.AddRange(QuotaCapLines(summary));
        lines.AddRange(BaseLines(summary));
        lines.AddRange(ChangedLines(summary));
        lines.AddRange(RoleScopeLines(summary));
        lines.AddRange(UnverifiedLines(unverified));
        lines.AddRange(GitTamperLines(gitTamper));
        // Z4 (D29): the launcher's own configuration files the run changed (config.json, profiles.json, prices.json).
        lines.AddRange(PathLines(configChanged, "config-changed"));
        lines.AddRange(WorktreeLines(summary["worktree"] as JsonObject));
        lines.AddRange(LeftoverLines(leftovers));
        return lines;
    }

    /// <summary>
    /// Why a <c>no-usage</c> run ended (spec C6): the longest streak of steps without token numbers
    /// (<c>no_usage_steps_max</c>), which reached the rule's count when the launcher stopped the worker. Any
    /// other status has no line.
    /// </summary>
    private static List<string> NoUsageLines(JsonObject summary, string status)
    {
        if (status is not "no-usage")
        {
            return [];
        }

        string steps = Json.Num(summary["no_usage_steps_max"]).ToString(CultureInfo.InvariantCulture);
        return [$"- no-usage: {steps} steps in a row without token numbers"];
    }

    /// <summary>
    /// The git-tamper lines: one per file of the repository's own git metadata (the config, the
    /// hooks, the worktree's own config) the run changed. The run had no business there.
    /// </summary>
    private static List<string> GitTamperLines(IReadOnlyList<string>? gitTamper) =>
        PathLines(gitTamper, "git-tamper");

    /// <summary>
    /// The cap line (issue #401): a run the launcher classified as a pool-cap death names the window
    /// that capped, its percent, and the adapter's reset time when it has one. A run with no
    /// <c>quota_cap</c> in its summary (no re-read, no reading, the end shape not a cap death) has no line.
    /// </summary>
    private static List<string> QuotaCapLines(JsonObject summary)
    {
        if (summary["quota_cap"] is not JsonObject cap)
        {
            return [];
        }

        string window = OneLine(Json.Str(cap, "window") ?? "(none)");
        string percent = Json.Dec(cap, "percent")?.ToString("0.#", CultureInfo.InvariantCulture) ?? "(none)";
        string reset = Json.Str(cap, "resets_at") is { } r ? $" (resets {ResetText(r)})" : string.Empty;
        return [$"- quota cap: {window} at {percent}%{reset}"];
    }

    /// <summary>
    /// A reset time as the block shows it: the summary's ISO stamp in local wall-clock form, or the
    /// raw value when it does not parse.
    /// </summary>
    internal static string ResetText(string iso)
    {
        return DateTimeOffset.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTimeOffset t)
            ? t.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)
            : iso;
    }

    /// <summary>
    /// The base lines: the commit the workspace's HEAD named when the run started, then the diff
    /// against it as <c>git diff --stat</c> printed it — one line per stat line (its indent trimmed),
    /// <c>none</c> when the diff was empty. No lines when the run has no base commit (the workspace
    /// was not a git tree), and no diff line when the stat was not read (the changed-files pass was
    /// skipped on a tampered or unverifiable git metadata, or the diff call failed).
    /// </summary>
    private static List<string> BaseLines(JsonObject summary)
    {
        List<string> lines = [];
        if (Json.Str(summary, "base_commit") is not { Length: > 0 } baseCommit)
        {
            return lines;
        }

        lines.Add($"- base commit: {OneLine(baseCommit)}");
        string? stat = Json.Str(summary, "base_diff_stat");
        if (stat is null)
        {
            return lines;
        }

        if (stat.Length is 0)
        {
            // A clean tree against the base.
            lines.Add("- base diff: none");
            return lines;
        }

        lines.AddRange(stat.Split('\n')
            .Select(l => l.TrimEnd('\r').TrimStart())
            .Where(l => l.Length > 0)
            .Select(l => $"- base diff: {OneLine(l)}"));
        return lines;
    }

    /// <summary>
    /// The leftovers line: how many processes of the worker's own group were still alive when the
    /// worker exited. The launcher signalled the group right after, so they are gone. The line is
    /// left out when the count is not known (-1).
    /// </summary>
    private static List<string> LeftoverLines(int leftovers)
    {
        return leftovers switch
        {
            LeftoversUnknown => ["- leftovers: unknown"],
            < 0 => [],
            _ => [$"- leftovers: {leftovers.ToString(CultureInfo.InvariantCulture)}"],
        };
    }

    /// <summary>
    /// The leftovers of an opencode 2 run (plan G3): its tool processes are children of the server, not of the run
    /// client, so no group of the run holds them and their number cannot be known; the line reads <c>unknown</c>.
    /// </summary>
    public const int LeftoversUnknown = -2;

    /// <summary>
    /// The unverified lines: one per path the launcher could not read in either snapshot, so it
    /// could not tell whether the run changed it. The run says so instead of counting the path as
    /// unchanged.
    /// </summary>
    private static List<string> UnverifiedLines(IReadOnlyList<string>? unverified) =>
        PathLines(unverified, "unverified");

    /// <summary>
    /// The lines of one kind of path: one line per path, each of them named by its kind, and none
    /// when there is no path to name.
    /// </summary>
    private static List<string> PathLines(IReadOnlyList<string>? paths, string kind)
    {
        if (paths is null || paths.Count is 0)
        {
            return [];
        }

        return [.. paths.Select(path => $"- {kind}: {OneLine(path)}")];
    }

    /// <summary>
    /// The worker's own text of a report file: everything before the launcher's evidence block.
    /// (<see cref="Split"/> gives the block itself too, for the continuation's pass-through.)
    /// </summary>
    public static string WorkerText(string report) => Split(report).Worker;

    /// <summary>
    /// The two parts of a report file: the worker's own text and, when the report carries one, the
    /// launcher's evidence block after it (from its heading to the end, verbatim). The cut is at the
    /// last heading that starts a line (the launcher's own trailing block), so a worker text that
    /// mentions the heading inside a line keeps all of its own words. A report without the block
    /// gives the whole text and a null block.
    /// </summary>
    public static (string Worker, string? Block) Split(string report)
    {
        int cut = LastBlockStart(report);
        return cut < 0 ? (report, null) : (report[..cut], report[cut..]);
    }

    /// <summary>
    /// Where the launcher's own evidence block starts: the last occurrence of the heading that begins
    /// a line — at the very start of the text or right after a newline. The launcher appends its
    /// block last, so that is the one occurrence that is cut away.
    /// </summary>
    private static int LastBlockStart(string report)
    {
        int cut = -1;
        int index = report.IndexOf(Heading, StringComparison.Ordinal);
        while (index >= 0)
        {
            if (index is 0 || report[index - 1] is '\n')
            {
                cut = index;
            }

            index = report.IndexOf(Heading, index + 1, StringComparison.Ordinal);
        }

        return cut;
    }

    /// <summary>
    /// The report file's content: the worker's own text, unchanged, then a blank line and the
    /// evidence block. The text is never edited or cut — the block only follows it.
    /// </summary>
    public static string Render(string report, IReadOnlyList<string> lines)
    {
        string nl = Environment.NewLine;
        StringBuilder sb = new(report);
        if (report.Length > 0)
        {
            if (!report.EndsWith('\n'))
            {
                sb.Append(nl);
            }

            sb.Append(nl);
        }

        sb.Append(Heading);
        foreach (string line in lines)
        {
            sb.Append(nl);
            sb.Append(line);
        }

        return sb.ToString();
    }

    /// <summary>
    /// The gate lines: one per command that ran, in profile order, or the single "not run" line
    /// when the run had no gate. The commands form lists its own commands; the single-command
    /// (legacy) form has no per-command array, and its one aggregate result is the one command.
    /// </summary>
    private static List<string> GateLines(JsonObject? gate)
    {
        if (gate is null)
        {
            return ["- gate: not run"];
        }

        List<string> lines = [];
        if (gate["commands"] is JsonArray commands)
        {
            int index = 0;
            foreach (JsonNode? command in commands)
            {
                if (command is JsonObject entry)
                {
                    lines.AddRange(GateCommandLines(entry, index));
                }

                index++;
            }
        }

        return lines.Count > 0 ? lines : GateCommandLines(gate, 0);
    }

    /// <summary>
    /// One gate command's lines: its name (or its index when it has none), its outcome, its exit code
    /// and its duration in seconds; then its report path on its own indented line when the gate wrote
    /// one.
    /// </summary>
    private static List<string> GateCommandLines(JsonObject command, int index)
    {
        string name = Json.Str(command, "name") ?? string.Empty;
        string label = OneLine(name.Length > 0 ? name : index.ToString(CultureInfo.InvariantCulture));
        string outcome = OneLine(Json.Str(command, "outcome") ?? "(none)");
        string exitCode = Json.Num(command["exit_code"]).ToString(CultureInfo.InvariantCulture);
        string duration = Seconds(Json.Num(command["duration_ms"]));

        List<string> lines = [$"- gate {label}: {outcome} (exit {exitCode}, {duration}s)"];
        string? reportPath = Json.Str(command, "report_path");
        if (reportPath is { Length: > 0 })
        {
            lines.Add($"  - report_path: {OneLine(reportPath)}");
        }

        return lines;
    }

    /// <summary>
    /// The changed-file lines: one per file the run changed, then one per file outside the write
    /// scope. A run that changed nothing says so.
    /// </summary>
    private static List<string> ChangedLines(JsonObject summary)
    {
        List<string> changed = Json.StrList(summary, "changed_files") ?? [];
        List<string> outOfScope = Json.StrList(summary, "out_of_scope") ?? [];

        List<string> lines = [];
        if (changed.Count is 0)
        {
            lines.Add("- changed: none");
        }
        else
        {
            lines.AddRange(changed.Select(path => $"- changed: {OneLine(path)}"));
        }

        lines.AddRange(outOfScope.Select(path => $"- OUT OF SCOPE: {OneLine(path)}"));
        return lines;
    }

    /// <summary>
    /// The role-scope lines (Z56): one per declared test path a run whose role keeps none of them wrote — the run
    /// ends out-of-scope over them, and each line names the file. A run with none has no line.
    /// </summary>
    private static List<string> RoleScopeLines(JsonObject summary)
    {
        List<string> roleOutOfScope = Json.StrList(summary, "role_out_of_scope") ?? [];
        return [.. roleOutOfScope.Select(path => $"- OUT OF SCOPE (role {OneLine(Json.Str(summary, "role") ?? "code")} keeps no test paths): {OneLine(path)}")];
    }

    /// <summary>
    /// The worktree line: what became of the worktree the run owned — its action, its reason and
    /// its path. A run without a worktree has no line.
    /// </summary>
    private static List<string> WorktreeLines(JsonObject? worktree)
    {
        if (worktree is null)
        {
            return [];
        }

        string action = OneLine(Json.Str(worktree, "action") ?? "(none)");
        string reason = OneLine(Json.Str(worktree, "reason") ?? "(none)");
        string path = OneLine(Json.Str(worktree, "path") ?? "(none)");
        return [$"- worktree: {action} {reason} {path}"];
    }

    /// <summary>
    /// A value on one line: every character that could end the line — a carriage return, a line feed,
    /// any other control character, and the line and paragraph separators — becomes the two characters
    /// <c>\n</c>. A path from <c>git status -z</c> or a message from a gate can carry a newline, and
    /// without this it would start a line of its own in the block.
    /// </summary>
    internal static string OneLine(string value)
    {
        StringBuilder sb = new(value.Length);
        foreach (char c in value)
        {
            if (c is '\r' or '\n' || char.IsControl(c) || c is '\u2028' or '\u2029')
            {
                sb.Append("\\n");
            }
            else
            {
                sb.Append(c);
            }
        }

        return sb.ToString();
    }

    /// <summary>
    /// A duration in whole milliseconds as seconds, at most three decimals.
    /// </summary>
    private static string Seconds(long durationMs)
    {
        double seconds = Math.Round(durationMs / 1000d, 3, MidpointRounding.ToEven);
        return seconds.ToString("0.###", CultureInfo.InvariantCulture);
    }
}
