using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// Spec row Z71 (epic #326, slice 5, D36): a review's findings section is read strictly — one that cannot be read counts as no
/// review. A MAJOR leads to a fix run and one follow-up review (<c>--review-of &lt;fix run&gt;</c>), up to <c>rounds.major</c> under
/// the operator's ceiling; past it the launcher stops and reports. The fix run and its follow-up are the orchestrator's orders
/// (off the skill text), never the launcher's.
/// </summary>
[Collection("launcher-process-state")]
[UnsupportedOSPlatform("windows")]
public sealed class ReviewRowsZ71Tests : IDisposable
{
    private readonly TempDirs _dirs = new();

    public void Dispose() => _dirs.Dispose();

    // ---- the strict read

    [Fact]
    public void A_well_formed_section_reads_into_major_and_minor_rows_with_file_line_and_text()
    {
        const string report = "Summary.\n\n## Findings\n- MAJOR src/a.cs:12: the lock is never released\n\n- minor docs/b.md:3: a typo: teh\n- minor src/c.cs:100: naming\n\n## Notes\n- not a finding line, after the section\n";

        IReadOnlyList<ReviewPolicy.Finding>? findings = ReviewPolicy.ReadFindings(report);

        Assert.NotNull(findings);
        Assert.Equal(
            [
                new ReviewPolicy.Finding("MAJOR", "src/a.cs", 12, "the lock is never released"),
                new ReviewPolicy.Finding("minor", "docs/b.md", 3, "a typo: teh"),
                new ReviewPolicy.Finding("minor", "src/c.cs", 100, "naming"),
            ],
            findings);
    }

    [Fact]
    public void A_section_with_no_finding_lines_is_a_readable_review_with_no_findings()
    {
        Assert.Empty(ReviewPolicy.ReadFindings("## Findings\n")!);
        Assert.Empty(ReviewPolicy.ReadFindings("text\n## Findings\n\n\n## Next\n- whatever\n")!);
    }

    [Fact]
    public void The_section_reads_whatever_the_line_endings_and_trailing_blanks()
    {
        IReadOnlyList<ReviewPolicy.Finding>? findings = ReviewPolicy.ReadFindings("## Findings  \r\n- MAJOR a.cs:1: x  \r\n- minor b.cs:2: y\r\n");

        Assert.Equal(["x", "y"], findings!.Select(f => f.Text), StringComparer.Ordinal);
    }

    public static TheoryData<string, string> Unreadable { get; } = new()
    {
        { "no section at all\n- MAJOR a.cs:1: x\n", "missing header" },
        { string.Empty, "empty report" },
        { "### Findings\n- MAJOR a.cs:1: x\n", "wrong heading level" },
        { "# Findings\n- MAJOR a.cs:1: x\n", "wrong heading level (one)" },
        { "## findings\n- MAJOR a.cs:1: x\n", "wrong heading case" },
        { "## Findings and notes\n- MAJOR a.cs:1: x\n", "heading with more text" },
        { "## Findings\n* MAJOR a.cs:1: x\n", "wrong bullet" },
        { "## Findings\nMAJOR a.cs:1: x\n", "no bullet" },
        { "## Findings\n- major a.cs:1: x\n", "severity case" },
        { "## Findings\n- MINOR a.cs:1: x\n", "severity case (minor)" },
        { "## Findings\n- Minor a.cs:1: x\n", "severity case (Minor)" },
        { "## Findings\n- BLOCKER a.cs:1: x\n", "unknown severity" },
        { "## Findings\n- MAJOR a.cs: x\n", "no line number" },
        { "## Findings\n- MAJOR a.cs x\n", "no file:line at all" },
        { "## Findings\n- MAJOR a.cs:one: x\n", "line is not a number" },
        { "## Findings\n- MAJOR a.cs:0: x\n", "line zero" },
        { "## Findings\n- MAJOR :3: x\n", "no path" },
        { "## Findings\n- MAJOR a.cs:3:\n", "no text" },
        { "## Findings\n- MAJOR a.cs:3 x\n", "no colon after the line" },
        { "## Findings\nThe code looks fine.\n", "prose in the section" },
        { "## Findings\n- MAJOR a.cs:1: x\nand some prose\n", "prose after a good line" },
        { "## Findings\n- minor a.cs:1: x\n- MAJOR b.cs:two: y\n", "one bad line spoils the section" },
    };

    [Theory]
    [MemberData(nameof(Unreadable))]
    public void A_section_that_cannot_be_read_counts_as_no_review(string report, string why) =>
        Assert.True(ReviewPolicy.ReadFindings(report) is null, why);

    [Fact]
    public void A_finding_whose_text_is_only_blanks_is_not_a_readable_finding()
    {
        // FINDING (s5ft1): FindingLine's `:\s*(?<text>.+)$` lets `.+` take the last blank, so a line with no text but trailing
        // blanks reads as a MAJOR with an empty text, while the same line without the blanks is refused (the row above).
        Assert.True(ReviewPolicy.ReadFindings("## Findings\n- MAJOR a.cs:3:   \n") is null);
    }

    // ---- the verdict a report gets from a launch

    private static async Task<(string Stdout, JsonObject Summary)> ReviewedAsync(ReviewPolicyRig rig, string report, Action<Options>? configure = null)
    {
        string coder = await rig.CoderAsync();
        (int code, string stdout) = await rig.ReviewAsync(coder, report, configure);
        Assert.Equal(0, code);
        return (stdout, RunAsyncGolden.Summary(RunAsyncGolden.RunDirFrom(stdout)));
    }

    [Fact]
    public async Task An_unreadable_findings_section_is_the_verdict_missing_and_a_readable_one_is_cleanAsync()
    {
        using ReviewPolicyRig rig = await ReviewPolicyRig.CreateAsync();
        rig.Rig.WriteDoc(ReviewPolicyRig.Doc());

        (string stdout, JsonObject summary) = await ReviewedAsync(rig, "I reviewed it. Looks good.");

        Assert.StartsWith("missing", ReviewPolicyRig.BlockLine(stdout), StringComparison.Ordinal);
        Assert.Equal("missing", summary["review"]!["verdict"]!.GetValue<string>());
        (stdout, summary) = await ReviewedAsync(rig, ReviewPolicyRig.Findings());
        Assert.StartsWith("clean (majors 0, minors 0; rounds 1 of 3)", ReviewPolicyRig.BlockLine(stdout), StringComparison.Ordinal);
        Assert.Equal("clean", summary["review"]!["verdict"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_major_in_a_readable_section_is_major_openAsync()
    {
        using ReviewPolicyRig rig = await ReviewPolicyRig.CreateAsync();
        rig.Rig.WriteDoc(ReviewPolicyRig.Doc());

        (string stdout, JsonObject summary) = await ReviewedAsync(rig, ReviewPolicyRig.Findings("- MAJOR src/a.cs:1: broken", "- minor src/b.cs:2: style"));

        Assert.StartsWith("major-open (majors 1, minors 1, not filed; rounds 1 of 3)", ReviewPolicyRig.BlockLine(stdout), StringComparison.Ordinal);
        Assert.Equal(1, summary["review"]!["majors"]!.GetValue<int>());
        Assert.Equal(1, summary["review"]!["minors"]!.GetValue<int>());
    }

    [Fact]
    public async Task A_findings_section_with_one_bad_line_hides_a_major_it_could_not_read_so_it_is_missing_not_cleanAsync()
    {
        using ReviewPolicyRig rig = await ReviewPolicyRig.CreateAsync();
        rig.Rig.WriteDoc(ReviewPolicyRig.Doc());

        (string stdout, _) = await ReviewedAsync(rig, ReviewPolicyRig.Findings("- MAJOR src/a.cs: no line number"));

        Assert.StartsWith("missing", ReviewPolicyRig.BlockLine(stdout), StringComparison.Ordinal);
    }

    // ---- the rounds accounting over the ledger's ancestry

    private async Task<string> LedgerAsync(params JsonObject[] rows)
    {
        string path = Path.Combine(_dirs.Create("lw-ledger"), "runs.jsonl");
        await File.WriteAllLinesAsync(path, rows.Select(r => r.ToJsonString()), TestContext.Current.CancellationToken);
        return path;
    }

    private static JsonObject Run(string id, string? continuesFrom = null)
    {
        JsonObject row = new() { ["run_dir"] = "/runs/" + id, ["role"] = "code" };
        if (continuesFrom is not null)
        {
            row["continuesFrom"] = continuesFrom;
        }

        return row;
    }

    [Fact]
    public async Task The_first_review_of_a_run_is_round_1_and_an_absent_ledger_counts_nothingAsync()
    {
        (int round, bool exhausted, string? note) = await ReviewPolicy.RoundsAsync(runsJsonl: null, "20261213-000000-c1", 2);
        Assert.Equal((1, false, null), (round, exhausted, note));

        string missing = Path.Combine(_dirs.Create("lw-nope"), "runs.jsonl");
        (round, exhausted, note) = await ReviewPolicy.RoundsAsync(missing, "20261213-000000-c1", 2);
        Assert.Equal((1, false, null), (round, exhausted, note));

        string ledger = await LedgerAsync(Run("20261213-000000-c1"));
        (round, _, _) = await ReviewPolicy.RoundsAsync(ledger, "20261213-000000-c1", 2);
        Assert.Equal(1, round);
    }

    [Fact]
    public async Task Each_review_of_a_run_of_the_ancestry_adds_a_round_and_others_do_notAsync()
    {
        // c2 continued c1 (the fix run continues the coder); r1 reviewed c1; r2 reviewed c2; x1 reviewed an unrelated run.
        string ledger = await LedgerAsync(
            Run("c1"),
            Run("c2", continuesFrom: "c1"),
            Run("other"),
            ReviewPolicyRig.ReviewRow("r1", "major-open", [], reviewOf: "c1"),
            ReviewPolicyRig.ReviewRow("r2", "major-open", [], reviewOf: "c2"),
            ReviewPolicyRig.ReviewRow("x1", "major-open", [], reviewOf: "other"),
            new JsonObject { ["run_dir"] = "/runs/t1", ["role"] = "tests", ["review_of"] = "c1" });

        (int onC2, _, _) = await ReviewPolicy.RoundsAsync(ledger, "c2", 9);
        (int onC1, _, _) = await ReviewPolicy.RoundsAsync(ledger, "c1", 9);
        (int onOther, _, _) = await ReviewPolicy.RoundsAsync(ledger, "other", 9);
        (int onFresh, _, _) = await ReviewPolicy.RoundsAsync(ledger, "never-reviewed", 9);

        Assert.Equal(3, onC2);
        Assert.Equal(2, onC1);
        Assert.Equal(2, onOther);
        Assert.Equal(1, onFresh);
    }

    [Fact]
    public async Task The_ancestry_is_walked_through_a_chain_and_a_cycle_does_not_loopAsync()
    {
        string ledger = await LedgerAsync(
            Run("c1", continuesFrom: "c3"),
            Run("c2", continuesFrom: "c1"),
            Run("c3", continuesFrom: "c2"),
            ReviewPolicyRig.ReviewRow("r1", "major-open", [], reviewOf: "c1"));

        (int round, _, string? note) = await ReviewPolicy.RoundsAsync(ledger, "c3", 9);

        Assert.Equal(2, round);
        Assert.Null(note);
    }

    [Fact]
    public async Task A_round_at_the_limit_is_allowed_and_one_past_it_is_exhaustedAsync()
    {
        string ledger = await LedgerAsync(
            Run("c1"),
            ReviewPolicyRig.ReviewRow("r1", "major-open", [], reviewOf: "c1"),
            ReviewPolicyRig.ReviewRow("r2", "major-open", [], reviewOf: "c1"));

        (int third, bool thirdExhausted, _) = await ReviewPolicy.RoundsAsync(ledger, "c1", 3);
        (int overTwo, bool overTwoExhausted, _) = await ReviewPolicy.RoundsAsync(ledger, "c1", 2);
        (int overOne, bool overOneExhausted, _) = await ReviewPolicy.RoundsAsync(ledger, "c1", 1);

        Assert.Equal((3, false), (third, thirdExhausted));
        Assert.Equal((3, true), (overTwo, overTwoExhausted));
        Assert.Equal((3, true), (overOne, overOneExhausted));
    }

    [Fact]
    public async Task A_link_of_the_chain_that_is_not_in_the_ledger_is_a_note_on_the_verdict_not_a_silent_lower_countAsync()
    {
        string ledger = await LedgerAsync(Run("c2", continuesFrom: "c1-gone"));

        (int round, _, string? note) = await ReviewPolicy.RoundsAsync(ledger, "c2", 3);

        Assert.Equal(1, round);
        Assert.NotNull(note);
        Assert.Contains("c1-gone", note, StringComparison.Ordinal);
        Assert.Contains("not in this runs root", note, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_ledger_line_that_is_not_a_row_is_skippedAsync()
    {
        string path = Path.Combine(_dirs.Create("lw-ledger2"), "runs.jsonl");
        await File.WriteAllTextAsync(path, "not json\n\n[1]\n" + ReviewPolicyRig.ReviewRow("r1", "clean", [], reviewOf: "c1").ToJsonString() + "\n", TestContext.Current.CancellationToken);

        (int round, _, _) = await ReviewPolicy.RoundsAsync(path, "c1", 3);

        Assert.Equal(2, round);
    }

    // ---- the limit: rounds.major under the operator's ceiling

    [Fact]
    public async Task The_limit_is_the_repositorys_under_the_operators_else_the_built_in_ceilingAsync()
    {
        using RepoRig rig = await RepoRig.CreateAsync();

        RepoConfig none = await rig.HonouredAsync("\"worktree\": {\"default\": \"checkout\"}");
        Assert.Equal(TierConfig.MajorRoundsCeiling, none.RoundsMajor());
        Assert.Equal(3, TierConfig.MajorRoundsCeiling);

        RepoConfig own = await rig.HonouredAsync("\"review\": {\"rounds\": {\"major\": 2}}");
        Assert.Equal(2, own.RoundsMajor());

        await rig.RegisterAsync(defaultsJson: "{\"review\": {\"rounds\": {\"major\": 1}}}");
        RepoConfig operatorOnly = await rig.HonouredAsync("\"worktree\": {\"default\": \"checkout\"}");
        Assert.Equal(1, operatorOnly.RoundsMajor());
        LaunchException over = await rig.RefusedAsync("""{"schema": 1, "review": {"rounds": {"major": 2}}}""");
        Assert.Contains("over the 1 the operator allows", over.Message, StringComparison.Ordinal);
    }

    // ---- past the limit the verdict stops and says so

    private static ReviewPolicy.Outcome Outcome(string verdict, int round, int limit, bool exhausted, int majors = 1) =>
        new(verdict, Note: null, [.. Enumerable.Range(1, majors).Select(i => new ReviewPolicy.Finding("MAJOR", "a.cs", i, "x"))], [], [], round, limit, MinorsState: null, [], exhausted);

    [Fact]
    public void A_major_open_verdict_past_the_limit_names_review_rounds_major_and_one_within_it_does_not()
    {
        string stopped = Outcome("major-open", round: 4, limit: 3, exhausted: true).Line();
        string within = Outcome("major-open", round: 3, limit: 3, exhausted: false).Line();

        Assert.Equal("major-open (majors 1, minors 0; rounds 4 of 3; stopped: review.rounds.major reached)", stopped);
        Assert.Equal("major-open (majors 1, minors 0; rounds 3 of 3)", within);
        Assert.DoesNotContain("stopped", within, StringComparison.Ordinal);
    }

    [Fact]
    public void A_clean_or_missing_verdict_past_the_limit_has_nothing_to_stop()
    {
        Assert.DoesNotContain("stopped", Outcome("clean", 5, 3, exhausted: true, majors: 0).Line(), StringComparison.Ordinal);
        Assert.DoesNotContain("stopped", Outcome("missing", 5, 3, exhausted: true, majors: 0).Line(), StringComparison.Ordinal);
    }

    [Fact]
    public void The_stop_rides_the_summary_section_as_rounds_exhausted()
    {
        JsonObject stopped = Outcome("major-open", 4, 3, exhausted: true).ToJson();
        JsonObject within = Outcome("major-open", 2, 3, exhausted: false).ToJson();

        Assert.True(stopped["rounds_exhausted"]!.GetValue<bool>());
        Assert.Equal(3, stopped["rounds_major"]!.GetValue<int>());
        Assert.Equal(4, stopped["round"]!.GetValue<int>());
        Assert.False(within.ContainsKey("rounds_exhausted"));
    }

    [Fact]
    public async Task A_launch_past_rounds_major_stops_and_reports_in_the_result_block_and_the_summaryAsync()
    {
        using ReviewPolicyRig rig = await ReviewPolicyRig.CreateAsync();
        rig.Rig.WriteDoc(ReviewPolicyRig.Doc(", \"review\": {\"rounds\": {\"major\": 1}}"));
        string coder = await rig.CoderAsync();
        string coderId = Path.GetFileName(coder);

        (int c1, string first) = await rig.ReviewAsync(coder, ReviewPolicyRig.Findings("- MAJOR a.cs:1: bad"));
        (int c2, string second) = await rig.ReviewAsync(coder, ReviewPolicyRig.Findings("- MAJOR a.cs:1: still bad"));

        Assert.Equal((0, 0), (c1, c2));
        Assert.Equal("major-open (majors 1, minors 0; rounds 1 of 1)", ReviewPolicyRig.BlockLine(first));
        Assert.Equal("major-open (majors 1, minors 0; rounds 2 of 1; stopped: review.rounds.major reached)", ReviewPolicyRig.BlockLine(second));
        JsonObject review = RunAsyncGolden.Summary(RunAsyncGolden.RunDirFrom(second))["review"]!.AsObject();
        Assert.True(review["rounds_exhausted"]!.GetValue<bool>());
        Assert.Equal(coderId, RunAsyncGolden.Summary(RunAsyncGolden.RunDirFrom(second))["review_of"]!.GetValue<string>());
    }

    // ---- the fix run and the follow-up are the orchestrator's orders

    [Fact]
    public async Task The_launcher_runs_no_fix_and_no_follow_up_of_its_own_after_a_major_it_ends_with_the_one_reviewAsync()
    {
        using ReviewPolicyRig rig = await ReviewPolicyRig.CreateAsync();
        rig.Rig.WriteDoc(ReviewPolicyRig.Doc());
        string coder = await rig.CoderAsync();
        int rowsBefore = (await File.ReadAllLinesAsync(rig.Ledger, TestContext.Current.CancellationToken)).Length;
        int runsBefore = Directory.GetDirectories(Path.Combine(rig.Repo, ".lean-worker", "runs")).Length;

        (int code, string stdout) = await rig.ReviewAsync(coder, ReviewPolicyRig.Findings("- MAJOR a.cs:1: bad"));

        Assert.Equal(0, code);
        Assert.Equal(runsBefore + 1, Directory.GetDirectories(Path.Combine(rig.Repo, ".lean-worker", "runs")).Length);
        Assert.Equal(rowsBefore + 1, (await File.ReadAllLinesAsync(rig.Ledger, TestContext.Current.CancellationToken)).Length);
        Assert.DoesNotContain("fix run", stdout, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void The_skill_text_gives_the_fix_run_and_the_follow_up_to_the_orchestrator_and_stops_at_the_limit()
    {
        string skill = File.ReadAllText(SkillPath());

        Assert.Contains("A **MAJOR** means you order a fix run and then one follow-up review of the fix's delta", skill, StringComparison.Ordinal);
        Assert.Contains("`--review-of <fix run id>`", skill, StringComparison.Ordinal);
        Assert.Contains("`review.rounds.major`", skill, StringComparison.Ordinal);
        Assert.Contains("past it the launcher stops and says so in the verdict — order no further round", skill, StringComparison.Ordinal);
    }

    internal static string SkillPath()
    {
        for (DirectoryInfo? d = new(AppContext.BaseDirectory); d is not null; d = d.Parent)
        {
            string path = Path.Combine(d.FullName, "skills", "lean-worker", "SKILL.md");
            if (File.Exists(path))
            {
                return path;
            }
        }

        throw new FileNotFoundException("SKILL.md");
    }
}
