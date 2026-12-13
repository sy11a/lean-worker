using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// Spec row Z73 (epic #326, slice 5, D36): <c>LeanWorker pr-check [--base &lt;ref&gt;]</c> runs the full verify tier through slice 4's
/// reader (a non-green tier refuses, exit 2), then checks each required class for a finished review with no open MAJOR from the
/// runs ledger's <c>review</c> rows — a row without the launcher's verdict section is no review; a miss exits 2 naming
/// <c>review: missing</c> / <c>review: major-open</c>. The verb keeps the session verbs' refusal discipline (exit 2, the reason
/// on the error stream). The skill text forbids a pull request without a green check.
/// </summary>
[Collection("launcher-process-state")]
[UnsupportedOSPlatform("windows")]
public sealed class ReviewRowsZ73Tests : IDisposable
{
    private const string SecurityMinimum = "{\"review\": {\"classes\": {\"security\": [\"src/auth/**\"]}}}";

    private readonly VerifyPipelineRig _rig = VerifyPipelineRig.CreateAsync().GetAwaiter().GetResult();

    private readonly ReviewPolicyRig _scene;

    public ReviewRowsZ73Tests() => _scene = ReviewPolicyRig.Over(_rig.Rig);

    public void Dispose()
    {
        _scene.Dispose();
        _rig.Dispose();
    }

    private static string Steps(params string[] presets) =>
        "\"verify\": {\"steps\": [" + string.Join(", ", presets.Select(s => $"{{\"preset\": \"{s}\"}}")) + "]}";

    private void Ledger(params JsonObject[] rows)
    {
        foreach (JsonObject row in rows)
        {
            _scene.AppendRow(row);
        }
    }

    private async Task<(int Code, string Out)> PrCheckAsync(params string[] args)
    {
        Directory.SetCurrentDirectory(_rig.Repo);
        await using StringWriter output = new();
        int code = await PrCheckCommand.RunAsync(args, output);
        return (code, output.ToString());
    }

    // ---- the full tier first

    [Fact]
    public async Task The_full_tier_runs_first_and_its_full_only_steps_run_with_itAsync()
    {
        _rig.Rig.WriteDoc(Steps("probe-ok", "probe-full-only"));

        (int code, string text) = await PrCheckAsync();

        Assert.Equal(0, code);
        Assert.True(_rig.Ran("probe-full-only"));
        Assert.True(_rig.Ran("probe-ok"));
        string[] lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("pr-check: verify (full tier)", lines[0]);
        Assert.Contains("verify: clean", lines, StringComparer.Ordinal);
        Assert.True(Array.IndexOf(lines, "verify: clean") < lines.Length - 1, text);
        Assert.Equal("pr-check: green (verify clean; no review class is required by this change)", lines[^1]);
    }

    [Fact]
    public async Task A_full_tier_that_is_not_green_refuses_exit_2_and_the_reviews_are_not_judgedAsync()
    {
        await _rig.Rig.RegisterAsync(defaultsJson: SecurityMinimum);
        _rig.Rig.WriteDoc(Steps("probe-ok", "probe-fail"));
        Ledger(ReviewPolicyRig.ReviewRow("r1", "clean", ["security"]));

        (int code, string text) = await PrCheckAsync();

        Assert.Equal(2, code);
        Assert.Contains("verify: probe-fail finding (exit 3)", text, StringComparison.Ordinal);
        Assert.Contains("pr-check: refused (Z73): the full verify tier is not green", text, StringComparison.Ordinal);
        Assert.DoesNotContain("pr-check: class", text, StringComparison.Ordinal);
        Assert.DoesNotContain("green (", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_step_that_cannot_start_refuses_through_the_verify_reader_exit_2Async()
    {
        _rig.Rig.WriteDoc(Steps("probe-nostart"));

        Directory.SetCurrentDirectory(_rig.Repo);
        await using StringWriter output = new();
        _ = await Assert.ThrowsAnyAsync<Exception>(async () => await PrCheckCommand.RunAsync([], output));
        // The verb's discipline (below) turns that refusal into exit 2; the check never reads a review past it.
        Assert.DoesNotContain("pr-check: class", output.ToString(), StringComparison.Ordinal);
    }

    // ---- each required class needs a finished review with no open MAJOR

    [Fact]
    public async Task A_required_class_with_no_finished_review_exits_2_naming_review_missingAsync()
    {
        await _rig.Rig.RegisterAsync(defaultsJson: SecurityMinimum);
        _rig.Rig.WriteDoc(Steps("probe-ok"));

        (int code, string text) = await PrCheckAsync();

        Assert.Equal(2, code);
        Assert.Contains("pr-check: class security: review: missing (no finished review of this change covers it)", text, StringComparison.Ordinal);
        Assert.Contains("pr-check: refused (Z73): 1 of 1 required class(es) without a green review", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_clean_review_that_covers_the_class_is_green_and_names_the_runAsync()
    {
        await _rig.Rig.RegisterAsync(defaultsJson: SecurityMinimum);
        _rig.Rig.WriteDoc(Steps("probe-ok"));
        Ledger(ReviewPolicyRig.ReviewRow("20261213-000000-r1", "clean", ["security"]));

        (int code, string text) = await PrCheckAsync();

        Assert.Equal(0, code);
        Assert.Contains("pr-check: class security: review: clean (run 20261213-000000-r1)", text, StringComparison.Ordinal);
        Assert.EndsWith("pr-check: green (verify clean; every required class has a finished review with no open MAJOR)\n", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_review_that_left_a_major_open_exits_2_naming_review_major_openAsync()
    {
        await _rig.Rig.RegisterAsync(defaultsJson: SecurityMinimum);
        _rig.Rig.WriteDoc(Steps("probe-ok"));
        Ledger(ReviewPolicyRig.ReviewRow("r1", "major-open", ["security"]));

        (int code, string text) = await PrCheckAsync();

        Assert.Equal(2, code);
        Assert.Contains("pr-check: class security: review: major-open (1 of 1 finished review(s) with an open MAJOR)", text, StringComparison.Ordinal);
        Assert.DoesNotContain("review: missing", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_follow_up_review_that_is_clean_after_a_major_makes_the_class_greenAsync()
    {
        await _rig.Rig.RegisterAsync(defaultsJson: SecurityMinimum);
        _rig.Rig.WriteDoc(Steps("probe-ok"));
        Ledger(ReviewPolicyRig.ReviewRow("r1", "major-open", ["security"]), ReviewPolicyRig.ReviewRow("r2", "clean", ["security"], reviewOf: "fix"));

        (int code, string text) = await PrCheckAsync();

        Assert.Equal(0, code);
        Assert.Contains("review: clean (run r2)", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_row_without_the_launchers_verdict_section_is_no_review_at_allAsync()
    {
        await _rig.Rig.RegisterAsync(defaultsJson: SecurityMinimum);
        _rig.Rig.WriteDoc(Steps("probe-ok"));
        Ledger(ReviewPolicyRig.ReviewRow("r1", "clean", ["security"], section: false));
        // A section that names no verdict is none either.
        Ledger(new JsonObject { ["role"] = "review", ["status"] = "success", ["run_dir"] = "/runs/r2", ["review"] = new JsonObject { ["classes"] = new JsonArray("security") } });

        (int code, string text) = await PrCheckAsync();

        Assert.Equal(2, code);
        Assert.Contains("class security: review: missing", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_review_of_an_unreadable_findings_section_covers_the_class_but_is_missing_not_greenAsync()
    {
        await _rig.Rig.RegisterAsync(defaultsJson: SecurityMinimum);
        _rig.Rig.WriteDoc(Steps("probe-ok"));
        Ledger(ReviewPolicyRig.ReviewRow("r1", "missing", ["security"]));

        (int code, string text) = await PrCheckAsync();

        Assert.Equal(2, code);
        Assert.Contains("class security: review: missing (1 finished review(s) cover it, none with a readable findings section)", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("code", "success")]
    [InlineData("review", "failed")]
    [InlineData("review", "out-of-scope")]
    [InlineData("review", "budget-exceeded")]
    public async Task Only_a_finished_review_role_run_counts_not_another_role_nor_a_run_that_did_not_succeedAsync(string role, string status)
    {
        await _rig.Rig.RegisterAsync(defaultsJson: SecurityMinimum);
        _rig.Rig.WriteDoc(Steps("probe-ok"));
        JsonObject row = ReviewPolicyRig.ReviewRow("r1", "clean", ["security"], status: status);
        row["role"] = role;
        Ledger(row);

        (int code, string text) = await PrCheckAsync();

        Assert.Equal(2, code);
        Assert.Contains("class security: review: missing", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_review_that_covers_another_class_does_not_cover_this_oneAsync()
    {
        await _rig.Rig.RegisterAsync(defaultsJson: SecurityMinimum);
        _rig.Rig.WriteDoc(Steps("probe-ok"));
        Ledger(ReviewPolicyRig.ReviewRow("r1", "clean", ["docs"]));

        (int code, string text) = await PrCheckAsync();

        Assert.Equal(2, code);
        Assert.Contains("class security: review: missing", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Each_required_class_is_judged_on_its_own_and_every_miss_is_namedAsync()
    {
        await _rig.Rig.RegisterAsync(defaultsJson: "{\"review\": {\"classes\": {\"security\": [\"src/auth/**\"], \"docs\": [\"docs/**\"], \"perf\": [\"perf/**\"]}}}");
        _rig.Rig.WriteDoc(Steps("probe-ok"));
        Ledger(ReviewPolicyRig.ReviewRow("r1", "clean", ["perf"]), ReviewPolicyRig.ReviewRow("r2", "major-open", ["docs"]));

        (int code, string text) = await PrCheckAsync();

        Assert.Equal(2, code);
        Assert.Contains("pr-check: class perf: review: clean (run r1)", text, StringComparison.Ordinal);
        Assert.Contains("pr-check: class docs: review: major-open", text, StringComparison.Ordinal);
        Assert.Contains("pr-check: class security: review: missing", text, StringComparison.Ordinal);
        Assert.Contains("pr-check: refused (Z73): 2 of 3 required class(es) without a green review", text, StringComparison.Ordinal);
    }

    // ---- the classes come from the change's delta too

    private const string DocsClass = "\"review\": {\"classes\": {\"docs\": [\"docs/**\"]}}";

    [Fact]
    public async Task A_delta_path_matching_a_class_glob_requires_that_classs_review_and_a_change_that_matches_nothing_requires_noneAsync()
    {
        _rig.Rig.WriteDoc(Steps("probe-ok") + ", " + DocsClass);

        (int none, string noneText) = await PrCheckAsync();
        _rig.WriteFile("docs/guide.md");
        (int code, string text) = await PrCheckAsync();

        Assert.Equal(0, none);
        Assert.Contains("no review class is required by this change", noneText, StringComparison.Ordinal);
        Assert.Equal(2, code);
        Assert.Contains("pr-check: change set: ", text, StringComparison.Ordinal);
        Assert.Contains("pr-check: class docs: review: missing", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_delta_class_is_green_once_a_clean_review_covers_itAsync()
    {
        _rig.Rig.WriteDoc(Steps("probe-ok") + ", " + DocsClass);
        _rig.WriteFile("docs/guide.md");
        Ledger(ReviewPolicyRig.ReviewRow("r1", "clean", ["docs"]));

        (int code, _) = await PrCheckAsync();

        Assert.Equal(0, code);
    }

    [Fact]
    public async Task The_base_ref_widens_the_delta_to_what_was_committed_since_itAsync()
    {
        _rig.Rig.WriteDoc(Steps("probe-ok") + ", " + DocsClass);
        _rig.WriteFile("docs/guide.md");
        await _rig.GitAsync("add", "docs/guide.md");
        await _rig.GitAsync("-c", "user.name=T", "-c", "user.email=t@example.com", "-c", "commit.gpgsign=false", "commit", "-m", "docs");

        (int clean, string cleanText) = await PrCheckAsync();
        (int based, string basedText) = await PrCheckAsync("--base", "HEAD~1");

        Assert.Equal(0, clean);
        Assert.Contains("no review class is required", cleanText, StringComparison.Ordinal);
        Assert.Equal(2, based);
        Assert.Contains("pr-check: class docs: review: missing", basedText, StringComparison.Ordinal);
    }

    // ---- the verb's refusal discipline

    private static async Task<(int Code, string Out, string Err)> VerbAsync(string cwd, params string[] args)
    {
        string old = Directory.GetCurrentDirectory();
        TextWriter oldOut = Console.Out;
        TextWriter oldErr = Console.Error;
        await using StringWriter output = new();
        await using StringWriter error = new();
        try
        {
            Directory.SetCurrentDirectory(cwd);
            Console.SetOut(output);
            Console.SetError(error);
            int code = await Commands.PrCheckAsync(args);
            return (code, output.ToString(), error.ToString());
        }
        finally
        {
            Console.SetOut(oldOut);
            Console.SetError(oldErr);
            Directory.SetCurrentDirectory(old);
        }
    }

    [Fact]
    public async Task A_repository_with_no_configuration_refuses_exit_2_with_one_line_on_the_error_streamAsync()
    {
        (int code, string stdout, string stderr) = await VerbAsync(_rig.Repo);

        Assert.Equal(2, code);
        Assert.StartsWith("lean-worker pr-check: no ", stderr, StringComparison.Ordinal);
        _ = Assert.Single(stderr.TrimEnd().Split('\n'));
        Assert.DoesNotContain("launch failed", stderr + stdout, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_refused_configuration_is_exit_2_through_the_verb_not_a_crashAsync()
    {
        _rig.Rig.Write("{\"schema\": 1, \"review\": {\"rounds\": {\"major\": 99}}}");

        (int code, _, string stderr) = await VerbAsync(_rig.Repo);

        Assert.Equal(2, code);
        Assert.StartsWith("lean-worker pr-check: ", stderr, StringComparison.Ordinal);
        Assert.Contains("review.rounds.major", stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_verb_through_the_command_gives_the_same_exit_codes_green_0_and_a_miss_2Async()
    {
        await _rig.Rig.RegisterAsync(defaultsJson: SecurityMinimum);
        _rig.Rig.WriteDoc(Steps("probe-ok"));

        (int miss, string missOut, string missErr) = await VerbAsync(_rig.Repo);
        Ledger(ReviewPolicyRig.ReviewRow("r1", "clean", ["security"]));
        (int green, string greenOut, string greenErr) = await VerbAsync(_rig.Repo);

        Assert.Equal(2, miss);
        Assert.Contains("review: missing", missOut, StringComparison.Ordinal);
        Assert.Equal(string.Empty, missErr);
        Assert.Equal(0, green);
        Assert.Contains("pr-check: green", greenOut, StringComparison.Ordinal);
        Assert.Equal(string.Empty, greenErr);
    }

    // ---- the reviews a launch records are the ones the check reads

    [Fact]
    public async Task A_real_review_launch_writes_the_row_pr_check_reads_clean_passes_and_a_major_refusesAsync()
    {
        await _rig.Rig.RegisterAsync(defaultsJson: SecurityMinimum);
        _rig.Rig.WriteDoc(ReviewPolicyRig.Doc(", " + Steps("probe-ok")));
        ReviewPolicyRig scene = _scene;
        string coder = await scene.CoderAsync();

        (int major, string majorOut) = await scene.ReviewAsync(coder, ReviewPolicyRig.Findings("- MAJOR src/auth/a.cs:1: bad"));
        Assert.Equal(0, major);
        (int refused, string refusedText) = await PrCheckAsync();
        (int clean, _) = await scene.ReviewAsync(coder, ReviewPolicyRig.Findings("- minor src/auth/a.cs:2: nit"));
        (int green, string greenText) = await PrCheckAsync();

        Assert.Equal(0, clean);
        Assert.Equal(2, refused);
        Assert.Contains("class security: review: major-open", refusedText, StringComparison.Ordinal);
        Assert.Equal(0, green);
        Assert.Contains("class security: review: clean", greenText, StringComparison.Ordinal);
        Assert.Contains("security", RunAsyncGolden.Summary(RunAsyncGolden.RunDirFrom(majorOut))["review"]!["classes"]!.ToJsonString(), StringComparison.Ordinal);
    }

    // ---- the skill text

    [Fact]
    public void The_skill_text_forbids_a_pull_request_without_a_green_check_and_names_the_verb()
    {
        string skill = File.ReadAllText(ReviewRowsZ71Tests.SkillPath());

        Assert.Contains("`LeanWorker pr-check [--base <ref>]`", skill, StringComparison.Ordinal);
        Assert.Contains("**The skill text forbids opening a pull request without a green check.**", skill, StringComparison.Ordinal);
        Assert.Contains("A miss refuses with exit 2", skill, StringComparison.Ordinal);
    }
}
