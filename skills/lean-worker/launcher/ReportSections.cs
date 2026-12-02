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
        foreach (string line in report.TrimStart((char)0xFEFF).ReplaceLineEndings("\n").Split('\n'))
        {
            if (!scan.Feed(line))
            {
                return null;
            }
        }

        return scan.Headings is 1 ? scan.Items : null;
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
            if (_fence is not '\0' || OpensFence(line, out _fence, out _fenceLength))
            {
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
