using System.Text.Json.Nodes;

namespace LeanWorker;

/// <summary>
/// One snapshot of a <see cref="FillGauge"/>: the last fill (null before the first step with numbers), whether it
/// is stale (the latest step had no numbers), the steps without numbers in a row, and whether that streak has
/// reached <see cref="NoUsageRule.Steps"/>; the highest fill and the longest streak of the run so far.
/// </summary>
internal sealed record FillReading(FillResult? Last, bool Stale, int NoUsageSteps, bool NoUsageRun, Fill? Max, int NoUsageStepsMax)
{
    /// <summary>
    /// The reading of a run that has no gauge yet: no fill, nothing stale, no streak.
    /// </summary>
    public static FillReading None { get; } = new(Last: null, Stale: false, NoUsageSteps: 0, NoUsageRun: false, Max: null, NoUsageStepsMax: 0);

    /// <summary>
    /// The live keys of status.json: <c>fill</c> (null before a step with numbers), <c>fill_stale</c> and
    /// <c>no_usage_steps</c>.
    /// </summary>
    public void AddLive(JsonObject live, double line)
    {
        live["fill"] = Last?.Fill?.ToJson(line);
        live["fill_stale"] = Stale;
        live["no_usage_steps"] = NoUsageSteps;
    }

    /// <summary>
    /// The keys of summary.json and the runs.jsonl ledger: <c>fill</c> (the last), <c>fill_max</c> and
    /// <c>no_usage_steps_max</c>.
    /// </summary>
    public void AddSummary(JsonObject summary, double line)
    {
        summary["fill"] = Last?.Fill?.ToJson(line);
        summary["fill_max"] = Max?.ToJson(line);
        summary["no_usage_steps_max"] = NoUsageStepsMax;
    }
}
