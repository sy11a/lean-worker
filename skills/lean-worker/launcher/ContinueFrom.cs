// Spec W4 (plan P3-07): a continued run. `--continue-from <run>` names a stopped run by its run dir, or by its run id,
// which the per-user run index resolves (its pointers name either record layout, T6: <runs-root>/runs/<run>/ or
// <state>/runs/<track@>/<run>/). The previous run's report.md is copied into the continued run's inbox as
// previous-report.md (a previous run without one is refused, exit 2), and the run records which run it continues
// (continuesFrom, its run id) and its generation (the previous one's + 1; a run that continues nothing is generation
// 1), in summary.json, status.json and, for a v2 run, its worker session's metadata.

using System.Globalization;
using System.Text.Json.Nodes;

namespace LeanWorker;

internal static class ContinueFrom
{
    /// <summary>
    /// The name the previous run's report gets in the continued run's inbox.
    /// </summary>
    public const string PreviousReportFile = "previous-report.md";

    /// <summary>
    /// The report file of a run dir.
    /// </summary>
    public const string ReportFile = "report.md";

    /// <summary>
    /// The generation of a run that continues nothing.
    /// </summary>
    public const int FirstGeneration = 1;

    /// <summary>
    /// The run dir <paramref name="value"/> names: itself when it is a directory or no run id (the caller's own
    /// not-found error then names what was given); else the run dir the index's pointers name for that run id
    /// (<paramref name="env"/> gives the state directory, <see cref="StatusIndex.Folder"/>), or <paramref name="value"/>
    /// unchanged when none does. Two different run dirs under one run id are a <see cref="LaunchException"/> (exit 2):
    /// the caller names the run dir instead.
    /// </summary>
    public static string Resolve(string value, Func<string, string?> env)
    {
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(env);
        if (Directory.Exists(value) || OwnerKeys.RunId(value) is not { } run || StatusIndex.Folder(env) is not { } folder)
        {
            return value;
        }

        ReadBudget budget = ReadBudget.Default();
        (List<string> names, _) = StatusIndex.List(folder, budget);
        IEnumerable<string> named = names.Order(StringComparer.Ordinal)
            .Select(name => PointerOf(folder, name, budget))
            .OfType<StatusIndexScan.Pointer>()
            .Where(p => string.Equals(p.RunId, run, StringComparison.Ordinal))
            .Select(p => p.RunDir)
            .Distinct(StringComparer.Ordinal);
        List<string> dirs = [.. named];
        return dirs.Count switch
        {
            0 => value,
            1 => dirs[0],
            _ => throw new LaunchException($"--continue-from {ContextLine.Escape(run)}: the run index names {dirs.Count.ToString(CultureInfo.InvariantCulture)} run dirs for that run id " +
                                           $"({string.Join(", ", dirs.Select(d => ContextLine.Escape(d)))}); pass the run dir instead"),
        };
    }

    /// <summary>
    /// The run id of the run in <paramref name="runDir"/> (its folder name).
    /// </summary>
    public static string RunOf(string runDir) => Path.GetFileName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(runDir)));

    /// <summary>
    /// The generation of a run that continues the one whose summary is <paramref name="previous"/>: its
    /// <c>generation</c> + 1; a summary without one (written before W4, or by a run that continued nothing) counts as
    /// generation 1.
    /// </summary>
    public static int Generation(JsonObject? previous)
    {
        int prior = previous?["generation"] is JsonValue value && value.TryGetValue(out int g) && g >= FirstGeneration ? g : FirstGeneration;
        return prior == int.MaxValue ? prior : prior + 1;
    }

    /// <summary>
    /// Why the run in <paramref name="runDir"/> cannot be continued for want of its report, or null when it has one:
    /// the continuation hands the report on (W4), so a run without one is refused (exit 2).
    /// </summary>
    public static string? MissingReport(string runDir)
    {
        string path = Path.Combine(runDir, ReportFile);
        return File.Exists(path)
            ? null
            : $"--continue-from needs the previous run's {ReportFile}, and {ContextLine.Escape(Path.GetFullPath(path))} does not exist (W4): " +
              "that run left no report to continue from; start a fresh run with --task instead";
    }

    /// <summary>
    /// Copies the report of the run in <paramref name="previousRunDir"/> to <c>previous-report.md</c> in
    /// <paramref name="inbox"/> (made when missing; an earlier copy is replaced) and returns the copy's path.
    /// </summary>
    public static string CopyReport(string previousRunDir, string inbox)
    {
        _ = Directory.CreateDirectory(inbox);
        string target = Path.Combine(inbox, PreviousReportFile);
        File.Copy(Path.Combine(previousRunDir, ReportFile), target, overwrite: true);
        return target;
    }

    private static StatusIndexScan.Pointer? PointerOf(string folder, string name, ReadBudget budget)
    {
        StatusFile.Content content = StatusFile.Read(Path.Combine(folder, name), budget);
        return content.Bytes is { } bytes && StatusFile.ParseObject(bytes, out _) is { } doc ? StatusIndexScan.Parse(name, doc) : null;
    }
}
