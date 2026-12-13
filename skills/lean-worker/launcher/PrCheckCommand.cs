// Spec Z73 (D36, #325): the pre-CI check — `LeanWorker pr-check [--base <ref>]`. The full verify tier runs through
// the slice-4 reader (VerifyCommand; the repository without a pipeline refuses there first); then each required
// review class — Z70's union over the current change (the operator's machine-wide minimum classes, plus the classes
// the change's own delta matches through the repository's review.classes globs) — must have a finished review with
// a readable findings section and no open MAJOR. The finished reviews are this repository's ended review-role runs
// (the runs ledger's rows; a row without the launcher's verdict section is no review — the strict read counts only
// what a slice-5 launcher wrote). A miss refuses exit 2, saying per class which verdict failed (`review: missing`
// when no finished review covers the class, `review: major-open` when the reviews that cover it left a MAJOR
// standing) — the same words the review launch's result block, summary and wake carry (Z74). The merge itself is
// the forge's (slice 6): pr-check is the launcher's own door, and the skill text forbids a pull request without a
// green check.

using System.Globalization;
using System.Text.Json.Nodes;

namespace LeanWorker;

internal static class PrCheckCommand
{
    private const string MajorOpen = "major-open";
    private const string Clean = "clean";

    /// <summary>
    /// The verb: <c>pr-check [--base &lt;ref&gt;]</c> (Z73). Exit 0 green, 2 at a miss or a refusal.
    /// </summary>
    public static async Task<int> RunAsync(string[] args, TextWriter output)
    {
        string? baseRef = null;
        ArgReader.Read(args, (arg, next) =>
        {
            switch (arg)
            {
                case "--base":
                    {
                        baseRef = next();
                        return true;
                    }

                default:
                    return false;
            }
        });

        string root = await RepoToken.RootAsync(Directory.GetCurrentDirectory()).ConfigureAwait(false) ?? Directory.GetCurrentDirectory();
        RepoConfig config = await RepoConfig.ReadAsync(root).ConfigureAwait(false)
            ?? throw new LaunchException($"no {ContextLine.Escape(RepoConfig.PathIn(root))}: pr-check runs a repository's full verify tier and its review classes (Z73); this repository has no pipeline to run");

        await output.WriteLineAsync("pr-check: verify (full tier)").ConfigureAwait(false);
        int verifyExit = await VerifyCommand.RunAsync(config, root, "full", baseRef, outFile: null, output).ConfigureAwait(false);
        if (verifyExit is not 0)
        {
            await output.WriteLineAsync("pr-check: refused (Z73): the full verify tier is not green").ConfigureAwait(false);
            return 2;
        }

        return await CheckReviewsAsync(config, root, baseRef, output).ConfigureAwait(false);
    }

    /// <summary>
    /// The review half of the check (Z73): the required classes over the current change (Z70), then per class a
    /// finished review with no open MAJOR. A miss refuses exit 2.
    /// </summary>
    private static async Task<int> CheckReviewsAsync(RepoConfig config, string root, string? baseRef, TextWriter output)
    {
        (List<string>? changed, string changeSource) = await VerifyCommand.ChangedFilesAsync(root, baseRef).ConfigureAwait(false);
        List<string> required = [.. ReviewPolicy.RequiredClasses(config, taskText: null, changed)];
        if (required.Count is 0)
        {
            await output.WriteLineAsync("pr-check: green (verify clean; no review class is required by this change)").ConfigureAwait(false);
            return 0;
        }

        string deltaNote = changed is null
            ? "no change set (not a git work tree): the classes are the operator's minimum ones"
            : $"change set: {changeSource} ({changed.Count.ToString(CultureInfo.InvariantCulture)} path(s))";
        await output.WriteLineAsync($"pr-check: {deltaNote}").ConfigureAwait(false);

        List<(string Run, string Verdict, IReadOnlyList<string> Classes)> reviews = await ReviewsAsync(Path.Combine(root, ".lean-worker", "runs.jsonl")).ConfigureAwait(false);
        List<string> misses = [];
        foreach (string cls in required)
        {
            await JudgeAsync(output, misses, cls, reviews).ConfigureAwait(false);
        }

        if (misses.Count is 0)
        {
            await output.WriteLineAsync("pr-check: green (verify clean; every required class has a finished review with no open MAJOR)").ConfigureAwait(false);
            return 0;
        }

        foreach (string miss in misses)
        {
            await output.WriteLineAsync($"pr-check: {miss}").ConfigureAwait(false);
        }

        await output.WriteLineAsync($"pr-check: refused (Z73): {misses.Count.ToString(CultureInfo.InvariantCulture)} of {required.Count.ToString(CultureInfo.InvariantCulture)} required class(es) without a green review").ConfigureAwait(false);
        return 2;
    }

    /// <summary>
    /// One required class's verdict (Z73): the finished reviews that cover it, clean, or the named miss.
    /// </summary>
    private static async Task JudgeAsync(TextWriter output, List<string> misses, string cls,
        List<(string Run, string Verdict, IReadOnlyList<string> Classes)> reviews)
    {
        List<(string Run, string Verdict)> covering = [.. reviews.Where(r => r.Classes.Contains(cls, StringComparer.Ordinal)).Select(r => (r.Run, r.Verdict))];
        if (covering.Count is 0)
        {
            misses.Add($"class {cls}: review: missing (no finished review of this change covers it)");
            return;
        }

        List<(string Run, string Verdict)> clean = [.. covering.Where(r => r.Verdict is Clean)];
        if (clean.Count > 0)
        {
            await output.WriteLineAsync($"pr-check: class {cls}: review: clean (run {clean[0].Run})").ConfigureAwait(false);
            return;
        }

        int open = covering.Count(r => r.Verdict is MajorOpen);
        if (open > 0)
        {
            misses.Add($"class {cls}: review: major-open ({open.ToString(CultureInfo.InvariantCulture)} of {covering.Count.ToString(CultureInfo.InvariantCulture)} finished review(s) with an open MAJOR)");
            return;
        }

        misses.Add($"class {cls}: review: missing ({covering.Count.ToString(CultureInfo.InvariantCulture)} finished review(s) cover it, none with a readable findings section)");
    }

    /// <summary>
    /// The finished review runs of the runs ledger: the rows whose <c>role</c> is <c>review</c> and whose status is a
    /// success, each with the verdict the launcher wrote into its record. A row without that verdict section is no
    /// review here (Z71's strict law: one that cannot be read counts as no review).
    /// </summary>
    private static async Task<List<(string Run, string Verdict, IReadOnlyList<string> Classes)>> ReviewsAsync(string runsJsonl)
    {
        List<(string, string, IReadOnlyList<string>)> reviews = [];
        if (!File.Exists(runsJsonl))
        {
            return reviews;
        }

        foreach (string line in await File.ReadAllLinesAsync(runsJsonl, Json.Utf8, CancellationToken.None).ConfigureAwait(false))
        {
            if (Json.TryParseObject(line) is not { } row
                || Json.Str(row, "role") is not "review"
                || Json.Str(row, "status") is not "success"
                || Json.Str(row, "run_dir") is not { } dir
                || row["review"] is not JsonObject verdict
                || Json.Str(verdict, "verdict") is not { } verdictName)
            {
                continue;
            }

            reviews.Add((ContinueFrom.RunOf(dir), verdictName, Json.StrList(verdict, "classes") ?? []));
        }

        return reviews;
    }
}
