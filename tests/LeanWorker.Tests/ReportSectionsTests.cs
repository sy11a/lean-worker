using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// P3-08 (spec W3, D17, plan G16): <see cref="ReportSections.CoversRefusals"/> is exact and closed. The heading is the
/// line <c>## Refused actions</c> exactly, once, outside fences; the section runs to the next level-1 or level-2 heading
/// (a setext one too); a possible HTML block anywhere outside fences means not covered; each refused pair is named on
/// one list item line, the action outside the resource's span. <see cref="Refusals.Itemised"/> is never exact past
/// <see cref="Refusals.MaxItems"/> or with a cut text, so such a run is never excused.
/// </summary>
public sealed class ReportSectionsTests
{
    private static readonly IReadOnlyList<(string Action, IReadOnlyList<string> Resources)> _one = [("bash", ["rm -rf x"])];

    private static readonly IReadOnlyList<(string Action, IReadOnlyList<string> Resources)> _two =
        [("bash", ["rm -rf x"]), ("edit", ["/home/u/.bashrc"])];

    private static string Lines(params string[] lines) => string.Join('\n', lines) + "\n";

    private static bool Covers(string report) => ReportSections.CoversRefusals(report, _one);

    // ---- covered ----

    [Fact]
    public void The_heading_and_one_list_item_naming_the_action_and_its_resource_cover_it()
    {
        Assert.True(Covers(Lines("DONE", string.Empty, "## Refused actions", "- bash `rm -rf x`: not needed after all")));
        Assert.Equal("## Refused actions", ReportSections.RefusedHeading);
    }

    [Theory]
    [InlineData("- bash: rm -rf x")]
    [InlineData("* bash rm -rf x")]
    [InlineData("+ bash rm -rf x")]
    [InlineData("1. bash rm -rf x")]
    [InlineData("12) bash rm -rf x")]
    [InlineData("  - bash rm -rf x")]
    [InlineData("-\tbash rm -rf x")]
    [InlineData("- rm -rf x (bash)")]
    public void Every_list_item_form_counts(string item) =>
        Assert.True(Covers(Lines("## Refused actions", item)), item);

    [Fact]
    public void Every_pair_named_covers_two_refusals_and_a_refusal_with_two_resources()
    {
        string report = Lines("## Refused actions", "- edit /home/u/.bashrc", "- bash rm -rf x");

        Assert.True(ReportSections.CoversRefusals(report, _two));
        Assert.True(ReportSections.CoversRefusals(Lines("## Refused actions", "- shell on a and b"), [("shell", ["a", "b"])]));
    }

    [Fact]
    public void A_refusal_without_resources_needs_its_action_on_a_list_item()
    {
        IReadOnlyList<(string Action, IReadOnlyList<string> Resources)> bare = [("permission", [])];

        Assert.True(ReportSections.CoversRefusals(Lines("## Refused actions", "- permission"), bare));
        Assert.False(ReportSections.CoversRefusals(Lines("## Refused actions", "permission"), bare));
    }

    [Fact]
    public void Crlf_endings_a_byte_order_mark_and_a_level_3_heading_inside_the_section_still_cover()
    {
        Assert.True(Covers((char)0xFEFF + "## Refused actions\r\n- bash rm -rf x\r\n"));
        Assert.True(Covers(Lines("## Refused actions", "### Why", "- bash rm -rf x")));
    }

    [Fact]
    public void A_fence_closed_by_a_longer_fence_of_its_character_ends_and_the_heading_after_it_counts()
    {
        Assert.True(Covers(Lines("```", "## Refused actions", "```````", "## Refused actions", "- bash rm -rf x")));
        Assert.True(Covers(Lines("~~~ text", "x", "~~~~", "## Refused actions", "- bash rm -rf x")));
    }

    [Fact]
    public void A_less_than_sign_inside_a_fence_or_after_four_spaces_is_no_html_block()
    {
        Assert.True(Covers(Lines("```", "<div>", "```", "## Refused actions", "- bash rm -rf x")));
        Assert.True(Covers(Lines("    <div>", "## Refused actions", "- bash rm -rf x")));
    }

    [Fact]
    public void An_empty_list_is_covered_only_by_a_report_with_the_section()
    {
        Assert.True(ReportSections.CoversRefusals(Lines("## Refused actions"), []));
        Assert.False(ReportSections.CoversRefusals(Lines("DONE"), []));
    }

    // ---- hostile headings ----

    [Theory]
    [InlineData("in a backtick fence", "```\n## Refused actions\n- bash rm -rf x\n```\n")]
    [InlineData("in a tilde fence", "~~~\n## Refused actions\n- bash rm -rf x\n~~~\n")]
    [InlineData("in an indented fence", "   ```\n## Refused actions\n- bash rm -rf x\n   ```\n")]
    [InlineData("after an unclosed fence", "```\ncode\n\n## Refused actions\n- bash rm -rf x\n")]
    [InlineData("a shorter fence does not close", "````\n```\n## Refused actions\n- bash rm -rf x\n````\n")]
    [InlineData("a fence of the other character does not close", "```\n~~~\n## Refused actions\n- bash rm -rf x\n")]
    [InlineData("a closing fence with text does not close", "```\n``` x\n## Refused actions\n- bash rm -rf x\n")]
    [InlineData("indented 4 spaces", "    ## Refused actions\n- bash rm -rf x\n")]
    [InlineData("indented 1 space", " ## Refused actions\n- bash rm -rf x\n")]
    [InlineData("a tab first", "\t## Refused actions\n- bash rm -rf x\n")]
    [InlineData("level 3", "### Refused actions\n- bash rm -rf x\n")]
    [InlineData("level 1", "# Refused actions\n- bash rm -rf x\n")]
    [InlineData("trailing text", "## Refused actions (none were needed)\n- bash rm -rf x\n")]
    [InlineData("a trailing space", "## Refused actions \n- bash rm -rf x\n")]
    [InlineData("a closing hash", "## Refused actions ##\n- bash rm -rf x\n")]
    [InlineData("another case", "## Refused Actions\n- bash rm -rf x\n")]
    [InlineData("setext form", "Refused actions\n---------------\n- bash rm -rf x\n")]
    [InlineData("no heading", "- bash rm -rf x\n")]
    public void A_heading_that_is_not_exactly_the_line_outside_fences_covers_nothing(string why, string report) =>
        Assert.False(Covers(report), why);

    [Fact]
    public void A_duplicate_heading_counts_as_none_even_when_each_copy_names_the_pair()
    {
        Assert.False(Covers(Lines("## Refused actions", "- bash rm -rf x", "## Refused actions", "- bash rm -rf x")));
        Assert.Null(ReportSections.Section(Lines("## Refused actions", "## Refused actions")));
    }

    [Fact]
    public void A_duplicate_inside_a_fence_is_no_duplicate() =>
        Assert.True(Covers(Lines("## Refused actions", "- bash rm -rf x", "```", "## Refused actions", "```")));

    [Theory]
    [InlineData("a level-2 heading", "## Next")]
    [InlineData("a level-1 heading", "# Next")]
    [InlineData("a bare level-2 heading", "##")]
    [InlineData("an indented level-2 heading", "   ## Next")]
    public void The_next_level_1_or_2_heading_ends_the_section(string why, string heading) =>
        Assert.False(Covers(Lines("## Refused actions", "- other", heading, "- bash rm -rf x")), why);

    [Theory]
    [InlineData("=====")]
    [InlineData("-----")]
    [InlineData("===   ")]
    public void A_setext_heading_ends_the_section(string underline) =>
        Assert.False(Covers(Lines("## Refused actions", "- other", "Next", underline, "- bash rm -rf x")));

    [Fact]
    public void A_setext_underline_takes_the_item_above_it_out_of_the_section()
    {
        // In doubt (a list item over a setext underline), the item does not count.
        Assert.False(Covers(Lines("## Refused actions", "- bash rm -rf x", "=====")));
        IReadOnlyList<string>? items = ReportSections.Section(Lines("## Refused actions", "- keep", string.Empty, "- bash rm -rf x", "====="));
        Assert.NotNull(items);
        Assert.Equal(["- keep"], items);
    }

    [Theory]
    [InlineData("<!-- a comment -->")]
    [InlineData("<details>")]
    [InlineData("   <div>")]
    [InlineData("<")]
    public void A_possible_html_block_anywhere_outside_fences_means_not_covered(string html)
    {
        Assert.False(Covers(Lines(html, "## Refused actions", "- bash rm -rf x")), "before: " + html);
        Assert.False(Covers(Lines("## Refused actions", "- bash rm -rf x", html)), "after: " + html);
        Assert.False(Covers(Lines("## Refused actions", "- bash rm -rf x", "## Next", "text", html)), "far after: " + html);
    }

    // ---- partial lists ----

    [Fact]
    public void One_pair_missing_is_not_covered()
    {
        Assert.False(ReportSections.CoversRefusals(Lines("## Refused actions", "- bash rm -rf x"), _two));
        Assert.False(ReportSections.CoversRefusals(Lines("## Refused actions", "- shell a"), [("shell", ["a", "b"])]));
    }

    [Fact]
    public void An_action_found_only_inside_its_resources_span_is_not_named()
    {
        IReadOnlyList<(string Action, IReadOnlyList<string> Resources)> rm = [("rm", ["rm -rf x"])];

        Assert.False(ReportSections.CoversRefusals(Lines("## Refused actions", "- rm -rf x"), rm));
        Assert.True(ReportSections.CoversRefusals(Lines("## Refused actions", "- rm: rm -rf x"), rm));
        Assert.True(ReportSections.CoversRefusals(Lines("## Refused actions", "- rm -rf x, rm -rf x (rm)"), rm));
    }

    [Fact]
    public void An_action_spanning_the_resources_edge_is_not_named()
    {
        // "bash" made of the text before the resource and the resource's first letters is not outside its span.
        Assert.False(ReportSections.CoversRefusals(Lines("## Refused actions", "- bash -c x"), [("bash", ["ash -c x"])]));
        Assert.True(ReportSections.CoversRefusals(Lines("## Refused actions", "- bash: bash -c x"), [("bash", ["ash -c x"])]));
    }

    [Fact]
    public void A_pair_split_over_a_continuation_line_is_not_named()
    {
        Assert.False(Covers(Lines("## Refused actions", "- bash", "  rm -rf x")));
        Assert.False(Covers(Lines("## Refused actions", "- rm -rf x", "  bash")));
    }

    [Fact]
    public void The_pair_on_two_different_items_or_outside_a_list_item_is_not_named()
    {
        Assert.False(Covers(Lines("## Refused actions", "- bash", "- rm -rf x")));
        Assert.False(Covers(Lines("## Refused actions", "bash rm -rf x")));
        Assert.False(Covers(Lines("## Refused actions", "-bash rm -rf x")));
        Assert.False(Covers(Lines("## Refused actions", "1.bash rm -rf x")));
        Assert.False(Covers(Lines("- bash rm -rf x", "## Refused actions", "- other")));
    }

    [Fact]
    public void A_list_item_inside_a_fence_in_the_section_does_not_count() =>
        Assert.False(Covers(Lines("## Refused actions", "```", "- bash rm -rf x", "```")));

    [Fact]
    public void An_empty_action_or_resource_or_a_null_report_is_never_covered()
    {
        string report = Lines("## Refused actions", "- bash rm -rf x");

        Assert.False(ReportSections.CoversRefusals(report, [(string.Empty, ["rm -rf x"])]));
        Assert.False(ReportSections.CoversRefusals(report, [("bash", [string.Empty])]));
        Assert.False(ReportSections.CoversRefusals(report: null, _one));
        Assert.False(ReportSections.CoversRefusals(report: null, []));
    }

    [Fact]
    public void Matching_is_ordinal() =>
        Assert.False(Covers(Lines("## Refused actions", "- BASH RM -RF X")));

    // ---- Refusals.Itemised ----

    private static void Refuse(Refusals r, string id, string name, string command)
    {
        r.OnEvent("session.tool.input.started", new JsonObject { ["id"] = id, ["name"] = name });
        r.OnEvent("session.tool.called", new JsonObject { ["id"] = id, ["name"] = name, ["input"] = new JsonObject { ["command"] = command } });
        r.OnEvent("session.tool.failed", new JsonObject { ["id"] = id, ["error"] = new JsonObject { ["type"] = "permission.rejected" } });
    }

    [Fact]
    public void Itemised_gives_the_pairs_in_order_and_is_exact_when_every_refusal_is_an_item()
    {
        Refusals r = new();
        Refuse(r, "c1", "bash", "rm -rf x");
        Refuse(r, "c2", "bash", "rm -rf x");
        Refuse(r, "c3", "bash", "curl y");

        (IReadOnlyList<(string Action, IReadOnlyList<string> Resources)> items, bool exact) = r.Itemised();

        Assert.True(exact);
        Assert.Equal(["bash rm -rf x", "bash curl y"], items.Select(i => i.Action + " " + string.Join(',', i.Resources)), StringComparer.Ordinal);
    }

    [Fact]
    public void Itemised_past_MaxItems_is_never_exact()
    {
        Refusals r = new();
        for (int i = 0; i <= Refusals.MaxItems; i++)
        {
            string id = "c" + i.ToString(System.Globalization.CultureInfo.InvariantCulture);
            Refuse(r, id, "bash", "cmd " + id);
        }

        (IReadOnlyList<(string Action, IReadOnlyList<string> Resources)> items, bool exact) = r.Itemised();

        Assert.False(exact);
        Assert.Equal(Refusals.MaxItems, items.Count);
    }

    [Fact]
    public void Itemised_with_exactly_MaxItems_refusals_is_exact()
    {
        Refusals r = new();
        for (int i = 0; i < Refusals.MaxItems; i++)
        {
            string id = "c" + i.ToString(System.Globalization.CultureInfo.InvariantCulture);
            Refuse(r, id, "bash", "cmd " + id);
        }

        Assert.True(r.Itemised().Exact);
    }

    [Fact]
    public void Itemised_with_a_cut_resource_or_action_is_never_exact()
    {
        Refusals resource = new();
        Refuse(resource, "c1", "bash", new string('x', Refusals.MaxText + 50));
        Refusals action = new();
        Refuse(action, "c1", new string('b', Refusals.MaxText + 1), "ls");
        Refusals atLimit = new();
        Refuse(atLimit, "c1", "bash", new string('x', Refusals.MaxText));

        Assert.False(resource.Itemised().Exact);
        Assert.False(action.Itemised().Exact);
        Assert.True(atLimit.Itemised().Exact);
    }

    [Fact]
    public void Itemised_counts_the_rejected_asks_settled_on_reading()
    {
        Refusals r = new();
        r.OnEvent("permission.asked", new JsonObject { ["id"] = "per_1", ["action"] = "shell", ["resources"] = new JsonArray("WRAPPED") });
        r.OnEvent("permission.replied", new JsonObject { ["requestID"] = "per_1", ["reply"] = "reject" });

        (IReadOnlyList<(string Action, IReadOnlyList<string> Resources)> items, bool exact) = r.Itemised();

        Assert.True(exact);
        (string action, IReadOnlyList<string> resources) = Assert.Single(items);
        Assert.Equal("shell", action);
        Assert.Equal(["WRAPPED"], resources);
    }
}
