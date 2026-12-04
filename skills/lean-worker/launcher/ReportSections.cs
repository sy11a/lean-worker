// Spec W3 (D17, plan P3-08): whether a worker's report names every refused action in its "## Refused actions" section,
// the one condition besides a clean gate under which a run with refusals may still end success. The check is exact and
// closed; on any doubt the answer is "not covered":
// - the heading is the line "## Refused actions", exactly (no indentation, nothing after it), outside fenced code;
//   one at another level, indented, with trailing text, or inside a fence does not count, and the heading appearing
//   twice counts as none;
// - a fence opens at a line that starts (after up to three spaces) with three or more backticks or tildes and closes at
//   a line of the same character, at least as long, and nothing else; an unclosed fence runs to the end;
// - the section runs from the heading to the next level-1 or level-2 heading (ATX, up to three spaces of indentation,
//   or a setext underline, which also takes the line above it out of the section), or the end;
// - a line outside fences that starts with '<' (after up to three spaces) may open an HTML block, which hides what
//   follows from a reader: the report is then not covered at all;
// - #250: a line of the section (fenced or not) that a rendered reader may not see as written leaves the report not
//   covered at all: '<' followed by a letter, '!', '?' or '/' anywhere in it (inline HTML, a comment opened on a list
//   item), a link reference definition ("[label]: x", also after list or block quote markers), or U+2028, U+2029,
//   U+0085, a vertical tab or a form feed in it; "](", "][", "![" or "[^" in it (link targets and titles, image alt
//   text, reference labels, footnote references); a C0 control but tab, or U+200E, U+200F, U+202A-U+202E,
//   U+2066-U+2069, U+061C in it; lines are split on "\n", "\r\n" and "\r" only;
// - #250: U+2028, U+2029, U+0085, VT or FF in any line, before the section too, leaves the report not covered (a
//   reader breaking there may see a fragment open an HTML comment or a fence that hides the heading);
// - each refused {action, resources} must be named on one list item line of the section (a line starting with "-",
//   "*" or "+" and a space, or a number with "." or ")" and a space, after any indentation): the action and each
//   resource literally present (ordinal) on token boundaries (the line's start or end, whitespace, a backtick, a single
//   or a double quote on each side; review P3-08 m5: "edit" inside "credit" names nothing, and neither does "bash:"),
//   the action outside the span of the resource it is paired with; an item without resources needs its action on a
//   list item line. Continuation lines of an item do not count.

namespace LeanWorker;

internal static class ReportSections
{
    /// <summary>
    /// The heading of W3's section, exactly.
    /// </summary>
    public const string RefusedHeading = "## Refused actions";

    /// <summary>
    /// Whether <paramref name="report"/>'s <see cref="RefusedHeading"/> section names every pair of
    /// <paramref name="refused"/> (see the file's header). An empty list is covered only by a report with the section.
    /// </summary>
    public static bool CoversRefusals(string? report, IReadOnlyList<(string Action, IReadOnlyList<string> Resources)> refused)
    {
        ArgumentNullException.ThrowIfNull(refused);
        if (report is null || Section(report) is not { } items)
        {
            return false;
        }

        foreach ((string action, IReadOnlyList<string> resources) in refused)
        {
            if (string.IsNullOrEmpty(action) || resources.Any(r => string.IsNullOrEmpty(r)))
            {
                return false;
            }

            if (!items.Any(line => Names(line, action, resources)))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// The list item lines of the report's one <see cref="RefusedHeading"/> section, or null when there is no such
    /// section, more than one, or the report holds a possible HTML block.
    /// </summary>
    internal static IReadOnlyList<string>? Section(string report)
    {
        ArgumentNullException.ThrowIfNull(report);
        SectionScan scan = new();
        foreach (string line in Lines(report.TrimStart((char)0xFEFF)))
        {
            if (!scan.Feed(line))
            {
                return null;
            }
        }

        return scan.Headings is 1 ? scan.Items : null;
    }

    /// <summary>
    /// #250: the report's lines, split as CommonMark splits them: on <c>\r\n</c>, <c>\r</c> and <c>\n</c> only (not on
    /// U+2028, U+2029, U+0085 or a form feed, which <see cref="string.ReplaceLineEndings()"/> also takes).
    /// </summary>
    internal static IEnumerable<string> Lines(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return LinesOf(text);
    }

    private static IEnumerable<string> LinesOf(string text)
    {
        int start = 0;
        for (int at = 0; at < text.Length; at++)
        {
            if (text[at] is not ('\r' or '\n'))
            {
                continue;
            }

            yield return text[start..at];
            if (text[at] is '\r' && at + 1 < text.Length && text[at + 1] is '\n')
            {
                at++;
            }

            start = at + 1;
        }

        yield return text[start..];
    }

    /// <summary>
    /// #250, fail closed: a section line a rendered reader may not see as written, so the section names nothing. A line
    /// that holds <c>&lt;</c> followed by a letter, <c>!</c>, <c>?</c> or <c>/</c> anywhere (an HTML tag, comment,
    /// processing instruction or declaration may hide it and the lines after it); a link reference definition
    /// (<c>[label]: x</c>, also after list or block quote markers: it renders as nothing, and its title may run on
    /// over the next lines); a line holding U+2028, U+2029, U+0085, a vertical tab or a form feed (line breaks to some
    /// readers, not to CommonMark); a line holding <c>](</c>, <c>][</c>, <c>![</c> or <c>[^</c> (a link's target or
    /// title, an image's alt text, a full reference link's label or a footnote reference hide text: M1); a line holding
    /// a C0 control character other than tab (ESC hides text on a terminal) or a bidi/format character (U+200E, U+200F,
    /// U+202A-U+202E, U+2066-U+2069, U+061C: they reorder it on screen).
    /// </summary>
    internal static bool Hidden(string line)
    {
        ArgumentNullException.ThrowIfNull(line);
        if (line.AsSpan().IndexOfAny(_oddBreaks) >= 0 || line.AsSpan().IndexOfAny(_controls) >= 0)
        {
            return true;
        }

        foreach (string hiding in (ReadOnlySpan<string>)["](", "][", "![", "[^"])
        {
            if (line.Contains(hiding, StringComparison.Ordinal))
            {
                return true;
            }
        }

        for (int at = line.IndexOf('<', StringComparison.Ordinal); at >= 0 && at + 1 < line.Length; at = line.IndexOf('<', at + 1))
        {
            char next = line[at + 1];
            if (char.IsLetter(next) || next is '!' or '?' or '/')
            {
                return true;
            }
        }

        return IsLinkReferenceDefinition(line);
    }

    // #250: the characters some readers break a line at and CommonMark does not.
    // Built from code points: U+2028 and U+2029 written in a literal end the C# line.
    private static readonly System.Buffers.SearchValues<char> _oddBreaks = System.Buffers.SearchValues.Create([(char)0x2028, (char)0x2029, (char)0x0085, (char)0x000B, (char)0x000C]);

    // #250 (minor 6): C0 controls but tab (VT and FF are odd breaks too), and the bidi/format characters.
    private static readonly System.Buffers.SearchValues<char> _controls = System.Buffers.SearchValues.Create(
        [.. Enumerable.Range(0, 0x20).Where(c => c is not '\t').Select(c => (char)c),
            (char)0x200E, (char)0x200F, (char)0x202A, (char)0x202B, (char)0x202C, (char)0x202D, (char)0x202E,
            (char)0x2066, (char)0x2067, (char)0x2068, (char)0x2069, (char)0x061C,]);

    /// <summary>
    /// #250 (minor 5): a line outside the section holding an odd line break: a reader that breaks there may see a
    /// fragment open an HTML comment, a fence or a link definition that hides the heading. Fail closed.
    /// </summary>
    private static bool OddBreak(string line) => line.AsSpan().IndexOfAny(_oddBreaks) >= 0;

    /// <summary>
    /// Whether the line, past its indentation and any list item or block quote markers, starts with <c>[</c> and has
    /// <c>]:</c> after it (broader than CommonMark's link reference definition: on doubt, it is one).
    /// </summary>
    private static bool IsLinkReferenceDefinition(string line)
    {
        int at = 0;
        for (int next = PastMarker(line, 0); next > at; next = PastMarker(line, at))
        {
            at = next;
        }

        while (at < line.Length && line[at] is ' ' or '\t')
        {
            at++;
        }

        return at < line.Length && line[at] is '[' && line.IndexOf("]:", at + 1, StringComparison.Ordinal) >= 0;
    }

    /// <summary>
    /// The index past the whitespace and one block quote or list item marker (<c>&gt;</c>, <c>-</c>, <c>*</c>,
    /// <c>+</c> or a number with <c>.</c> or <c>)</c>, then a space or tab) at <paramref name="from"/>; else
    /// <paramref name="from"/>.
    /// </summary>
    private static int PastMarker(string line, int from)
    {
        int at = from;
        while (at < line.Length && line[at] is ' ' or '\t')
        {
            at++;
        }

        if (at < line.Length && line[at] is '>')
        {
            return at + 1;
        }

        int marker = ListMarkerEnd(line, at);
        return marker > 0 && marker < line.Length && line[marker] is ' ' or '\t' ? marker + 1 : from;
    }

    /// <summary>
    /// The index just past a list item marker at <paramref name="at"/> (<c>-</c>, <c>*</c>, <c>+</c>, or up to nine
    /// digits then <c>.</c> or <c>)</c>), or -1.
    /// </summary>
    private static int ListMarkerEnd(string line, int at)
    {
        if (at < line.Length && line[at] is '-' or '*' or '+')
        {
            return at + 1;
        }

        int end = at;
        while (end < line.Length && end - at < 9 && char.IsAsciiDigit(line[end]))
        {
            end++;
        }

        return end > at && end < line.Length && line[end] is '.' or ')' ? end + 1 : -1;
    }

    /// <summary>
    /// The scan of one report, line by line (see the file's header).
    /// </summary>
    private sealed class SectionScan
    {
        private char _fence;
        private int _fenceLength;
        private bool _inSection;
        private string? _previous;

        public int Headings { get; private set; }

        public List<string> Items { get; } = [];

        /// <summary>
        /// One line; false when it may open an HTML block (the report is then not covered).
        /// </summary>
        public bool Feed(string line)
        {
            // #250 (minor 5): an odd line break anywhere (before the section too, fenced or not) leaves the report
            // uncovered: a fragment after it may start with < (an HTML comment) or open a fence that hides the heading.
            if (OddBreak(line))
            {
                return false;
            }

            if (_fence is not '\0' || OpensFence(line, out _fence, out _fenceLength))
            {
                // #250: a fenced line of the section is checked as well (fail closed: it never names a pair anyway).
                if (_inSection && Hidden(line))
                {
                    return false;
                }

                CloseFenceAt(line);
                _previous = null;
                return true;
            }

            string body = Unindented(line);
            if (body.StartsWith('<'))
            {
                return false;
            }

            if (string.Equals(line, RefusedHeading, StringComparison.Ordinal))
            {
                Headings++;
                _inSection = true;
                _previous = null;
                return true;
            }

            if (_inSection && EndsSection(body, _previous))
            {
                DropSetextText(body);
                _inSection = false;
            }

            // #250: a section line a rendered reader may not see as written (Hidden) leaves the report uncovered.
            if (_inSection && Hidden(line))
            {
                return false;
            }

            if (_inSection && IsListItem(line))
            {
                Items.Add(line);
            }

            _previous = body.Trim().Length is 0 ? null : line;
            return true;
        }

        // The fence's own opening line is never its close; any later line of the fence may close it.
        private void CloseFenceAt(string line)
        {
            if (_openingSeen && ClosesFence(line, _fence, _fenceLength))
            {
                _fence = '\0';
                _openingSeen = false;
                return;
            }

            _openingSeen = _fence is not '\0';
        }

        private bool _openingSeen;

        // A setext underline makes the line above it a heading: that line is no item of the section.
        private void DropSetextText(string body)
        {
            if (!IsSetextUnderline(body) || _previous is null || Items.Count is 0 || !ReferenceEquals(Items[^1], _previous))
            {
                return;
            }

            Items.RemoveAt(Items.Count - 1);
        }
    }

    private static bool Names(string line, string action, IReadOnlyList<string> resources)
    {
        if (resources.Count is 0)
        {
            return HasToken(line, action);
        }

        foreach (string resource in resources)
        {
            if (!NamesPair(line, action, resource))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// The resource is on the line as a token, and the action is too, outside that occurrence of the resource (review
    /// P3-08 m5: <c>edit</c> inside "credit" or <c>/etc/x</c> inside <c>/etc/xyz</c> names nothing).
    /// </summary>
    private static bool NamesPair(string line, string action, string resource)
    {
        for (int at = TokenAt(line, resource, 0); at >= 0; at = TokenAt(line, resource, at + 1))
        {
            // The occurrence becomes one space: both its neighbours are already boundaries, so no new token appears.
            string rest = $"{line[..at]} {line[(at + resource.Length)..]}";
            if (HasToken(rest, action))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasToken(string line, string token) => TokenAt(line, token, 0) >= 0;

    /// <summary>
    /// The first index at or after <paramref name="from"/> where <paramref name="token"/> stands on token boundaries:
    /// the line's start or end, whitespace, a backtick, a single or a double quote on each side; -1 when none. An
    /// empty token is never found.
    /// </summary>
    private static int TokenAt(string line, string token, int from)
    {
        if (token.Length is 0)
        {
            return -1;
        }

        for (int at = from > line.Length ? -1 : line.IndexOf(token, from, StringComparison.Ordinal); at >= 0;
             at = at + 1 > line.Length ? -1 : line.IndexOf(token, at + 1, StringComparison.Ordinal))
        {
            int end = at + token.Length;
            if ((at is 0 || IsBoundary(line[at - 1])) && (end == line.Length || IsBoundary(line[end])))
            {
                return at;
            }
        }

        return -1;
    }

    private static bool IsBoundary(char c) => char.IsWhiteSpace(c) || c is '`' or '\'' or '"';

    /// <summary>
    /// The line with up to three leading spaces removed (a tab or a fourth space stays: an indented code line).
    /// </summary>
    private static string Unindented(string line)
    {
        int spaces = 0;
        while (spaces < 3 && spaces < line.Length && line[spaces] == ' ')
        {
            spaces++;
        }

        return line[spaces..];
    }

    private static bool OpensFence(string line, out char fence, out int length)
    {
        string body = Unindented(line);
        fence = '\0';
        length = 0;
        if (body.Length < 3 || body[0] is not ('`' or '~'))
        {
            return false;
        }

        char c = body[0];
        int run = 0;
        while (run < body.Length && body[run] == c)
        {
            run++;
        }

        if (run < 3)
        {
            return false;
        }

        // Fail closed: a backtick in a backtick fence's info string makes it no fence in CommonMark, but the line is
        // still taken as one here, so whatever follows is hidden (fewer headings and items seen, never more).
        fence = c;
        length = run;
        return true;
    }

    private static bool ClosesFence(string line, char fence, int length)
    {
        string body = Unindented(line).TrimEnd(' ', '\t');
        return body.Length >= length && body.All(ch => ch == fence);
    }

    /// <summary>
    /// A level-1 or level-2 ATX heading, or a setext underline under a text line, ends the section.
    /// </summary>
    private static bool EndsSection(string body, string? previous)
    {
        if (body.StartsWith('#'))
        {
            int level = 0;
            while (level < body.Length && body[level] == '#')
            {
                level++;
            }

            if (level <= 2 && (level == body.Length || body[level] is ' ' or '\t'))
            {
                return true;
            }
        }

        return previous is not null && IsSetextUnderline(body);
    }

    private static bool IsSetextUnderline(string body)
    {
        string trimmed = body.TrimEnd(' ', '\t');
        return trimmed.Length > 0 && (trimmed.All(ch => ch == '=') || trimmed.All(ch => ch == '-'));
    }

    private static bool IsListItem(string line)
    {
        string body = line.TrimStart(' ', '\t');
        if (body.Length >= 2 && body[0] is '-' or '*' or '+' && body[1] is ' ' or '\t')
        {
            return true;
        }

        int digits = 0;
        while (digits < body.Length && digits < 9 && char.IsAsciiDigit(body[digits]))
        {
            digits++;
        }

        return digits > 0 && body.Length >= digits + 2 && body[digits] is '.' or ')' && body[digits + 1] is ' ' or '\t';
    }
}
