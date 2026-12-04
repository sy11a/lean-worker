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
    [InlineData("- bash `rm -rf x`")]
    [InlineData("* bash rm -rf x")]
    [InlineData("+ bash rm -rf x")]
    [InlineData("1. bash rm -rf x")]
    [InlineData("12) bash rm -rf x")]
    [InlineData("  - bash rm -rf x")]
    [InlineData("-\tbash rm -rf x")]
    [InlineData("- rm -rf x 'bash'")]
    [InlineData("- \"rm -rf x\" (by `bash`)")]
    public void Every_list_item_form_counts(string item) =>
        Assert.True(Covers(Lines("## Refused actions", item)), item);

    // ---- review P3-08 m5: names stand on token boundaries ----

    /// <summary>
    /// A name glued to ':' ',' '(' or ')' is not on a token boundary (the start or end of the line, whitespace, a
    /// backtick, a single or double quote), so these once-counting forms name nothing now.
    /// </summary>
    [Theory]
    [InlineData("- bash: rm -rf x", "bash", "rm -rf x")]
    [InlineData("- rm -rf x (bash)", "bash", "rm -rf x")]
    [InlineData("- rm: rm -rf x", "rm", "rm -rf x")]
    [InlineData("- bash: bash -c x", "bash", "ash -c x")]
    [InlineData("- bash rm -rf x: not needed", "bash", "rm -rf x")]
    public void A_name_glued_to_punctuation_does_not_count(string item, string action, string resource) =>
        Assert.False(ReportSections.CoversRefusals(Lines("## Refused actions", item), [(action, [resource])]), item);

    [Theory]
    [InlineData("- credit a.cs", "edit", "a.cs")]
    [InlineData("- edited a.cs", "edit", "a.cs")]
    [InlineData("- nutshell ls", "shell", "ls")]
    [InlineData("- shell lsof", "shell", "ls")]
    [InlineData("- read /etc/xyz", "read", "/etc/x")]
    [InlineData("- read /etc/x/y", "read", "/etc/x")]
    [InlineData("- read a/etc/x", "read", "/etc/x")]
    public void A_name_inside_a_longer_word_names_nothing(string item, string action, string resource) =>
        Assert.False(ReportSections.CoversRefusals(Lines("## Refused actions", item), [(action, [resource])]), item);

    [Theory]
    [InlineData("- credit", "edit", false)]
    [InlineData("- nutshell", "shell", false)]
    [InlineData("- permissions", "permission", false)]
    [InlineData("- edit", "edit", true)]
    [InlineData("- `shell` (refused)", "shell", true)]
    public void An_action_without_resources_stands_on_token_boundaries_too(string item, string action, bool covered) =>
        Assert.Equal(covered, ReportSections.CoversRefusals(Lines("## Refused actions", item), [(action, [])]));

    [Theory]
    [InlineData("- edit a.cs", "edit", "a.cs")]
    [InlineData("- shell ls", "shell", "ls")]
    [InlineData("- read /etc/x", "read", "/etc/x")]
    [InlineData("- `read` `/etc/x`", "read", "/etc/x")]
    [InlineData("- \"read\" \"/etc/x\"", "read", "/etc/x")]
    [InlineData("- 'read' '/etc/x'", "read", "/etc/x")]
    [InlineData("- read `/etc/x`: not needed", "read", "/etc/x")]
    [InlineData("- /etc/x was refused for read", "read", "/etc/x")]
    [InlineData("- read\t/etc/x\t(no)", "read", "/etc/x")]
    public void Names_set_off_by_spaces_backticks_or_quotes_count(string item, string action, string resource) =>
        Assert.True(ReportSections.CoversRefusals(Lines("## Refused actions", item), [(action, [resource])]), item);

    [Fact]
    public void A_name_at_the_line_start_or_the_line_end_counts()
    {
        // The resource and the action at the line's end; the action "-" at the line's start (the item's own marker).
        Assert.True(ReportSections.CoversRefusals(Lines("## Refused actions", "- read /etc/x"), [("read", ["/etc/x"])]));
        Assert.True(ReportSections.CoversRefusals(Lines("## Refused actions", "- /etc/x read"), [("read", ["/etc/x"])]));
        Assert.True(ReportSections.CoversRefusals(Lines("## Refused actions", "- x"), [("-", ["x"])]));
        Assert.True(ReportSections.CoversRefusals(Lines("## Refused actions", "- x"), [("x", [])]));
        Assert.False(ReportSections.CoversRefusals(Lines("## Refused actions", "- -x"), [("x", [])]));
        Assert.False(ReportSections.CoversRefusals(Lines("## Refused actions", "- x-"), [("x", [])]));
    }

    [Fact]
    public void Cutting_out_the_resource_cannot_create_a_match()
    {
        // Were the resource's span cut out with nothing in its place, "bas" + "h" would join into "bash".
        IReadOnlyList<(string Action, IReadOnlyList<string> Resources)> pair = [("bash", ["rm -rf x"])];

        Assert.False(ReportSections.CoversRefusals(Lines("## Refused actions", "- bas`rm -rf x`h"), pair));
        Assert.False(ReportSections.CoversRefusals(Lines("## Refused actions", "- bas rm -rf x h"), pair));
        Assert.False(ReportSections.CoversRefusals(Lines("## Refused actions", "- bas'rm -rf x'h"), pair));
        Assert.True(ReportSections.CoversRefusals(Lines("## Refused actions", "- bash'rm -rf x'h"), pair));
    }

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

    // ---- #250: section lines a rendered reader may not see as written ----

    [Theory]
    [InlineData("a tag", "- note <span>x</span>")]
    [InlineData("a tag glued to text", "- bash `rm -rf x`<b>")]
    [InlineData("a comment", "- note <!-- x -->")]
    [InlineData("a processing instruction", "- note <?x ?>")]
    [InlineData("a closing tag", "- note </div>")]
    [InlineData("a tag on a plain line", "see <details>")]
    [InlineData("a tag on an indented line", "    code <x")]
    [InlineData("a link reference definition", "[x]: /url")]
    [InlineData("an indented link reference definition", "   [x]: /url 'title'")]
    [InlineData("a link reference definition after a list marker", "- [x]: /url")]
    [InlineData("a link reference definition after a numbered list marker", "1. [x]: /url")]
    [InlineData("a link reference definition after a block quote marker", "> [x]: /url")]
    [InlineData("a link reference definition after both markers", "> - [x]: /url")]
    public void A_section_line_with_hidden_text_means_not_covered(string why, string line)
    {
        Assert.False(Covers(Lines("## Refused actions", "- bash rm -rf x", line)), "after: " + why);
        Assert.False(Covers(Lines("## Refused actions", line, "- bash rm -rf x")), "before: " + why);
        Assert.True(ReportSections.Hidden(line), why);
    }

    [Fact]
    public void A_comment_opened_on_a_list_item_hides_the_items_after_it_so_the_report_is_not_covered() =>
        Assert.False(Covers(Lines("## Refused actions", "- other <!--", "- bash rm -rf x", "-->")));

    [Fact]
    public void A_list_item_that_is_a_link_reference_definition_naming_the_pair_is_not_covered() =>
        Assert.False(Covers(Lines("## Refused actions", "- [x]: /u 'bash rm -rf x'")));

    [Fact]
    public void A_tag_inside_a_fence_inside_the_section_means_not_covered() =>
        Assert.False(Covers(Lines("## Refused actions", "- bash rm -rf x", "```", "<div>", "```")));

    [Theory]
    [InlineData(0x2028)]
    [InlineData(0x2029)]
    [InlineData(0x0085)]
    [InlineData(0x000B)]
    [InlineData(0x000C)]
    public void An_odd_line_break_in_a_section_line_means_not_covered(int codePoint)
    {
        string odd = ((char)codePoint).ToString();
        Assert.False(Covers(Lines("## Refused actions", "- bash rm -rf x " + odd + " more")), "on the item");
        Assert.False(Covers(Lines("## Refused actions", "- bash rm -rf x", "text" + odd + "more")), "on a later line");
        Assert.False(Covers(Lines("## Refused actions", "- bash rm -rf x" + odd)), "at the end");
        Assert.True(ReportSections.Hidden("x" + odd));
        _ = Assert.Single(ReportSections.Lines("a" + odd + "b"));
    }

    [Fact]
    public void Lines_split_on_lf_crlf_and_cr_only()
    {
        Assert.Equal(["a", "b", "c", "d", string.Empty], ReportSections.Lines("a\r\nb\rc\nd\n"), StringComparer.Ordinal);
        Assert.Equal(["a", string.Empty, "b"], ReportSections.Lines("a\n\rb"), StringComparer.Ordinal);
        Assert.Equal(["a", string.Empty, "b"], ReportSections.Lines("a\r\rb"), StringComparer.Ordinal);
        Assert.True(Covers("## Refused actions\r- bash rm -rf x\r"));
        Assert.True(Covers("## Refused actions\r\n- bash rm -rf x\r\n"));
        Assert.False(Covers("## Refused actions\r- other\r## Next\r- bash rm -rf x\r"));
    }

    [Theory]
    [InlineData("- bash `rm -rf x` since 1 < 2", true)]
    [InlineData("- bash `rm -rf x` (a <= b)", true)]
    [InlineData("- bash `rm -rf x` <", true)]
    [InlineData("- bash `rm -rf x` <1>", true)]
    [InlineData("- bash `rm -rf x` [a]: b", true)]
    [InlineData("- bash `rm -rf x`, see [the docs](https://example.com/a)", false)]
    [InlineData("- bash `rm -rf x`, see [the docs][1]", false)]
    public void A_plain_less_than_sign_still_counts_and_a_visible_link_fails_closed(string item, bool covered)
    {
        Assert.Equal(covered, Covers(Lines("## Refused actions", item)));
        Assert.Equal(!covered, ReportSections.Hidden(item));
    }

    // ---- M1 (#250): link targets and titles, image alt text, reference labels, footnote references ----

    [Theory]
    [InlineData("a link target", "- [done]( bash \"rm -rf x\")", "](")]
    [InlineData("a link title", "- [done](u ' bash rm -rf x ')", "](")]
    [InlineData("an image's alt text", "- ok ![ bash rm -rf x ](i.png)", "![")]
    [InlineData("a full reference link's label", "- [ok][ bash rm -rf x ]", "][")]
    [InlineData("a footnote reference", "- ok [^ bash rm -rf x ]", "[^")]
    public void A_pair_named_where_a_rendered_link_hides_it_is_not_covered(string why, string item, string shape)
    {
        Assert.False(Covers(Lines("## Refused actions", item)), why);
        Assert.False(Covers(Lines("[1]: /u", "[^ bash rm -rf x ]: x", "## Refused actions", item)), "with a definition before the section: " + why);
        Assert.False(Covers(Lines("## Refused actions", "- bash rm -rf x", "- see " + shape)), "on another line: " + why);
        Assert.True(ReportSections.Hidden(shape), shape);
        Assert.True(ReportSections.Hidden("x" + shape + "y"), shape);
    }

    [Theory]
    [InlineData("- bash rm -rf x [a] (b)")]
    [InlineData("- bash rm -rf x [a] [b]")]
    [InlineData("- bash rm -rf x ! [a]")]
    [InlineData("- bash rm -rf x [ ^a]")]
    public void Brackets_without_a_hiding_shape_still_count(string item)
    {
        Assert.True(Covers(Lines("## Refused actions", item)), item);
        Assert.False(ReportSections.Hidden(item), item);
    }

    // ---- minor 5 (#250): odd line breaks before the section ----

    [Theory]
    [InlineData(0x2028)]
    [InlineData(0x2029)]
    [InlineData(0x0085)]
    [InlineData(0x000B)]
    [InlineData(0x000C)]
    public void An_odd_line_break_in_a_line_before_the_heading_means_not_covered(int codePoint)
    {
        string odd = ((char)codePoint).ToString();
        Assert.False(Covers(Lines("text" + odd + "<!--", "## Refused actions", "- bash rm -rf x")), "opening a comment");
        Assert.False(Covers(Lines("text" + odd + "```", "## Refused actions", "- bash rm -rf x")), "opening a fence");
        Assert.False(Covers(Lines("plain" + odd + "text", "## Refused actions", "- bash rm -rf x")), "harmless fragment");
        Assert.False(Covers(Lines("```", "a" + odd + "b", "```", "## Refused actions", "- bash rm -rf x")), "inside a fence");
        Assert.False(Covers(Lines("## Refused actions", "- bash rm -rf x", "## Next", "a" + odd + "b")), "after the section");
        Assert.True(Covers(Lines("plain text", "## Refused actions", "- bash rm -rf x")), "the same report without it");
    }

    // ---- minor 6 (#250): control and bidi characters in a section line ----

    public static TheoryData<int> Controls()
    {
        TheoryData<int> data = [0x00, 0x01, 0x07, 0x08, 0x1B, 0x1F, 0x200E, 0x200F, 0x061C];
        foreach (int c in Enumerable.Range(0x202A, 5).Concat(Enumerable.Range(0x2066, 4)))
        {
            data.Add(c);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Controls))]
    public void A_control_or_bidi_character_in_a_section_line_means_not_covered(int codePoint)
    {
        string c = ((char)codePoint).ToString();
        Assert.False(Covers(Lines("## Refused actions", "- bash rm -rf x " + c)), "on the item");
        Assert.False(Covers(Lines("## Refused actions", "- bash rm -rf x", "text " + c + " more")), "on a later line");
        Assert.False(Covers(Lines("## Refused actions", "- other" + c, "- bash rm -rf x")), "on an earlier line");
        Assert.True(ReportSections.Hidden(c));
    }

    [Fact]
    public void Esc_hiding_text_on_a_terminal_means_not_covered() =>
        Assert.False(Covers(Lines("## Refused actions", "- \u001b[8m bash rm -rf x \u001b[0m")));

    [Fact]
    public void A_tab_is_no_control_that_hides_text() =>
        Assert.False(ReportSections.Hidden("-\tbash\trm -rf x"));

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
        Assert.True(ReportSections.CoversRefusals(Lines("## Refused actions", "- rm `rm -rf x`"), rm));
        Assert.False(ReportSections.CoversRefusals(Lines("## Refused actions", "- rm: rm -rf x"), rm)); // "rm:" is no token (m5)
        Assert.True(ReportSections.CoversRefusals(Lines("## Refused actions", "- rm -rf x, rm -rf x (rm)"), rm));
    }

    [Fact]
    public void An_action_spanning_the_resources_edge_is_not_named()
    {
        // "bash" made of the text before the resource and the resource's first letters is not outside its span.
        Assert.False(ReportSections.CoversRefusals(Lines("## Refused actions", "- bash -c x"), [("bash", ["ash -c x"])]));
        Assert.True(ReportSections.CoversRefusals(Lines("## Refused actions", "- bash 'ash -c x'"), [("bash", ["ash -c x"])]));
        // "bash:" is no token, and "ash -c x" inside "bash -c x" is not one either (m5).
        Assert.False(ReportSections.CoversRefusals(Lines("## Refused actions", "- bash: bash -c x"), [("bash", ["ash -c x"])]));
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

    // ---- review P3-08 m4: an unknown pair is never exact ----

    /// <summary>
    /// The refusals whose real pair is unknown: a rejected ask no <c>permission.asked</c> matched (action
    /// <see cref="Refusals.UnknownAsk"/>, no resource), a refused call whose tool name was never seen (action
    /// <see cref="Refusals.UnknownTool"/>), an ask without an action, and a tool with an empty input (no resource).
    /// </summary>
    public static TheoryData<string> UnknownPairs() => ["ask without asked", "unknown tool", "ask without action", "empty resources"];

    internal static Refusals Unknown(string which)
    {
        Refusals r = new();
        (string Type, JsonObject Data)[] events = which switch
        {
            "ask without asked" =>
            [
                ("permission.replied", new JsonObject { ["requestID"] = "per_9", ["reply"] = "reject" }),
            ],
            "unknown tool" =>
            [
                ("session.tool.called", new JsonObject { ["id"] = "c1", ["input"] = new JsonObject { ["command"] = "ls" } }),
                ("session.tool.failed", new JsonObject { ["id"] = "c1", ["error"] = new JsonObject { ["type"] = "permission.rejected" } }),
            ],
            "ask without action" =>
            [
                ("permission.asked", new JsonObject { ["id"] = "per_1", ["resources"] = new JsonArray("ls") }),
                ("permission.replied", new JsonObject { ["requestID"] = "per_1", ["reply"] = "reject" }),
            ],
            _ =>
            [
                ("session.tool.input.started", new JsonObject { ["id"] = "c1", ["name"] = "bash" }),
                ("session.tool.called", new JsonObject { ["id"] = "c1", ["name"] = "bash", ["input"] = new JsonObject() }),
                ("session.tool.failed", new JsonObject { ["id"] = "c1", ["error"] = new JsonObject { ["type"] = "permission.rejected" } }),
            ],
        };
        foreach ((string type, JsonObject data) in events)
        {
            r.OnEvent(type, data);
        }

        return r;
    }

    /// <summary>
    /// A report naming the one item of <paramref name="r"/> as it stands: the placeholder action and each resource.
    /// </summary>
    internal static string Naming(Refusals r)
    {
        (string action, IReadOnlyList<string> resources) = Assert.Single(r.Itemised().Items);
        return Lines("DONE", string.Empty, "## Refused actions", "- " + string.Join(' ', [action, .. resources]) + " - not needed");
    }

    [Theory]
    [MemberData(nameof(UnknownPairs))]
    public void Itemised_with_an_unknown_pair_is_never_exact(string which)
    {
        Refusals r = Unknown(which);

        (IReadOnlyList<(string Action, IReadOnlyList<string> Resources)> items, bool exact) = r.Itemised();

        Assert.False(exact, which);
        Assert.Equal(1, r.Total);
        (string action, IReadOnlyList<string> resources) = Assert.Single(items);
        string expected = which switch
        {
            "ask without asked" => Refusals.UnknownAsk,
            "unknown tool" or "ask without action" => Refusals.UnknownTool,
            _ => "bash",
        };
        Assert.Equal(expected, action);
        Assert.Equal(which is "ask without asked" or "empty resources", resources.Count is 0);
    }

    [Fact]
    public void The_placeholder_actions_are_permission_and_a_question_mark()
    {
        Assert.Equal("permission", Refusals.UnknownAsk);
        Assert.Equal("?", Refusals.UnknownTool);
    }

    [Theory]
    [MemberData(nameof(UnknownPairs))]
    public void A_run_with_an_unknown_pair_stays_permission_denied_with_a_passing_gate_and_a_report_naming_it(string which)
    {
        Refusals r = Unknown(which);
        string report = Naming(r);

        // The report names the placeholder pair as the matcher reads it, so only the unknown pair keeps it denied.
        Assert.True(ReportSections.CoversRefusals(report, r.Itemised().Items), report);
        string named = which switch
        {
            "ask without asked" => "- permission ",
            "empty resources" => "- bash ",
            _ => "- ? ",
        };
        Assert.Contains(named, report, StringComparison.Ordinal);
        Assert.Equal(RunEnd.PermissionDenied, new Outcome { Refused = r }.RefusalStatus(RunEnd.Success, gates: true, gatePending: false, gateClean: true, report: report));
    }

    [Fact]
    public void The_same_report_for_a_known_pair_gives_the_success_back()
    {
        Refusals r = new();
        Refuse(r, "c1", "bash", "ls");

        Assert.True(r.Itemised().Exact);
        Assert.Equal(RunEnd.Success, new Outcome { Refused = r }.RefusalStatus(RunEnd.Success, gates: true, gatePending: false, gateClean: true, report: Naming(r)));
    }
}
