// Spec R5 (plan G17, P3-13): the v2 home config's compaction.buffer, written by `opencode2 install`, so that the
// server's native compaction starts 5 points above the highest context line in use. Measured (HX-M7-plugin-api): the
// buffer is integer tokens or "N%" of the context window, and "N%" starts compaction at (100 - N) % of the window
// ("50%" compacted at 120000 of 200000 used, "30%" did not). The percent form is written directly, so no window has to
// be known: N = floor(100 - 5 - the highest line in percent).

using System.Globalization;

namespace LeanWorker;

/// <summary>
/// One computed buffer: <paramref name="Value"/> (<c>"N%"</c>), the <paramref name="Highest"/> line it came from, and
/// whether N was <paramref name="Clamped"/> at 1 (a line above 0.94 leaves no room 5 points above it).
/// </summary>
internal sealed record CompactionBuffer(string Value, double Highest, bool Clamped)
{
    /// <summary>
    /// Native compaction starts this many points above the highest line in use.
    /// </summary>
    public const int Margin = 5;

    /// <summary>
    /// The buffer of this host: the operator's <c>context-line.json</c> over the shipped one; an invalid file throws
    /// <see cref="LaunchException"/>.
    /// </summary>
    public static CompactionBuffer ForHost() => For(ContextLine.Load(ConfigDir.FromEnvironment()));

    /// <summary>
    /// The buffer for <paramref name="lines"/>: the highest of its default and every model entry's line (either file),
    /// N = floor(100 - <see cref="Margin"/> - that line in percent), held at 1 at least: 0.40 gives <c>"55%"</c>.
    /// </summary>
    public static CompactionBuffer For(ContextLine lines)
    {
        ArgumentNullException.ThrowIfNull(lines);
        double highest = lines.Models.Values.Select(m => m.Entry.Line).OfType<double>().Append(lines.Default).Max();
        // Rounded to a millionth first: 0.40 * 100 is 40.000000000000007 in binary.
        double percent = Math.Round(highest * 100, 6, MidpointRounding.AwayFromZero);
        int n = (int)Math.Floor(100 - Margin - percent);
        return new CompactionBuffer(Math.Max(1, n).ToString(CultureInfo.InvariantCulture) + "%", highest, n < 1);
    }

    /// <summary>
    /// The N of a <c>"N%"</c> buffer (1 to 99, no sign, no leading zero, nothing else), or null.
    /// </summary>
    public static int? Percent(string? buffer)
    {
        if (buffer is not { Length: >= 2 and <= 3 } || buffer[^1] is not '%' || buffer[0] is '0')
        {
            return null;
        }

        string digits = buffer[..^1];
        return digits.All(c => char.IsAsciiDigit(c)) && int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out int n) && n is >= 1 and <= 99 ? n : null;
    }

    /// <summary>
    /// The install log's line (plan G17: the string and what it was computed from).
    /// </summary>
    public string Describe()
    {
        string start = Percent(Value) is { } n ? (100 - n).ToString(CultureInfo.InvariantCulture) + " %" : "?";
        string line = Math.Round(Highest * 100, 2, MidpointRounding.AwayFromZero).ToString(CultureInfo.InvariantCulture) + " %";
        string held = Clamped ? $"; the highest line leaves no room {Margin} points above it, so it is held at 99 %" : string.Empty;
        return $"compaction.buffer \"{Value}\": native compaction starts at {start} of the context window, {Margin} points above the highest line in use ({line}){held}; reinstall after raising a line in {ContextLine.FileName} (R5)";
    }
}
