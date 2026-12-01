using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The skill text of P3-07 (spec W1, W4, W6): SKILL.md section 0 says that wrapUpAt is removed (a v2 run with it is
/// refused, exit 2; any other run ignores it with the launcher's own warning), section 5 lists the end states in the
/// order <see cref="RunEnd.Order"/> holds them, with the exit code <see cref="RunEnd.ExitCode"/> gives each, and the
/// wrap-up paragraph names what a continuation records (previous-report.md, continuesFrom, generation).
/// </summary>
public sealed partial class StatusSkillTextTests
{
    private const string SetupSection = "## 0. Project setup";
    private const string EndSection = "## 5. When it wraps up or fails";

    private static string Skill() => File.ReadAllText(Path.Combine(SkillDir(), "SKILL.md"));

    // The text of the "## " section that starts with <heading>, up to the next "## " heading.
    private static string SectionOf(string skill, string heading)
    {
        int start = skill.IndexOf(heading, StringComparison.Ordinal);
        Assert.True(start >= 0, "SKILL.md has no '" + heading + "' section");
        int next = skill.IndexOf("\n## ", start + heading.Length, StringComparison.Ordinal);
        return next >= 0 ? skill[start..next] : skill[start..];
    }

    private static string OneLine(string text) => string.Join(' ', text.Split(['\n', '\r', ' '], StringSplitOptions.RemoveEmptyEntries));

    [Fact]
    public void W1_section_0_says_wrapUpAt_is_removed_refused_on_v2_and_warned_about_with_the_launchers_own_text()
    {
        string setup = OneLine(SectionOf(Skill(), SetupSection));

        Assert.Contains("A profile has no wrap-up share", setup, StringComparison.Ordinal);
        Assert.Contains("context fill reaches the model's line in `" + ContextLine.FileName + "`", setup, StringComparison.Ordinal);
        Assert.Contains("`wrapUpAt` is removed", setup, StringComparison.Ordinal);
        Assert.Contains("an opencode v2 run that names it is refused (exit 2)", setup, StringComparison.Ordinal);
        Assert.Contains("`" + Options.WrapUpAtWarningStart + "`", setup, StringComparison.Ordinal);
    }

    [Fact]
    public void W1_no_skill_text_recommends_the_wrap_up_flag()
    {
        foreach ((string file, string text) in Texts())
        {
            Assert.False(text.Contains("--wrap-up-at", StringComparison.Ordinal), file + " names --wrap-up-at");
            Assert.False(text.Contains("\"wrapUpAt\"", StringComparison.Ordinal), file + " shows a wrapUpAt key");
        }
    }

    [Fact]
    public void W6_section_5_names_the_end_states_in_the_order_the_launcher_decides_them()
    {
        string end = SectionOf(Skill(), EndSection);
        string order = end[..end.IndexOf("| Status |", StringComparison.Ordinal)];

        int[] firsts = [.. RunEnd.Order.Select(s => order.IndexOf("`" + s + "`", StringComparison.Ordinal))];

        Assert.All(RunEnd.Order.Zip(firsts), p => Assert.True(p.Second >= 0, p.First + " is not in the order paragraph"));
        Assert.Equal([.. firsts.Order()], firsts);
        Assert.Contains("(reserved, not produced yet)", OneLine(order), StringComparison.Ordinal);
    }

    [Fact]
    public void W6_section_5s_table_gives_every_end_the_launchers_exit_code()
    {
        string end = SectionOf(Skill(), EndSection);
        List<(string Statuses, string Exit)> rows = [.. end.Split('\n')
            .Where(l => l.StartsWith("| `", StringComparison.Ordinal))
            .Select(l => l.Split('|'))
            .Select(c => (c[1], c[2].Trim())),
        ];

        foreach (string status in RunEnd.Order)
        {
            string exit = Assert.Single(rows, r => r.Statuses.Contains("`" + status + "`", StringComparison.Ordinal)).Exit;
            Assert.Equal(RunEnd.ExitCode(status).ToString(System.Globalization.CultureInfo.InvariantCulture), exit);
        }

        Assert.Contains("| launch refused (profile, identity, line file, unknown limit, a `wrapUpAt` on v2, a continuation without a report) | 2 |", end, StringComparison.Ordinal);
    }

    [Fact]
    public void W4_the_wrap_up_paragraph_names_the_copy_the_two_fields_the_run_id_and_the_refusal()
    {
        string end = OneLine(SectionOf(Skill(), EndSection));

        Assert.Contains("`status: wrapped-up` (exit 3): the worker's context fill reached the model's line", end, StringComparison.Ordinal);
        Assert.Contains("`--continue-from \"<run-dir>\"`", end, StringComparison.Ordinal);
        Assert.Contains("the run id alone works too", end, StringComparison.Ordinal);
        Assert.Contains("inbox as `" + ContinueFrom.PreviousReportFile + "`", end, StringComparison.Ordinal);
        Assert.Contains("records `continuesFrom` (the previous run id)", end, StringComparison.Ordinal);
        Assert.Contains("`generation` (the previous one's + 1) in `summary.json` and `status.json`", end, StringComparison.Ordinal);
        Assert.Contains("A run without a `" + ContinueFrom.ReportFile + "` cannot be continued (exit 2)", end, StringComparison.Ordinal);
    }
}
