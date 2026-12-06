// The rules the status tables share (StatusTable and StatusText for v1, UnifiedTable for the one table of P3-10,
// WaitsView for the waits section): the optional columns are dropped in their drop order until the rest fits, NAME
// takes what is left up to NameMax, the spare beyond that goes to the table's last, wide column (the caller's
// choice), and the plain lines pad every column to its widest value, the last one unpadded.

namespace LeanWorker;

internal static class TableLayout
{
    /// <summary>
    /// The narrowest NAME.
    /// </summary>
    public const int NameMin = 16;

    /// <summary>
    /// The widest NAME.
    /// </summary>
    public const int NameMax = 28;

    /// <summary>
    /// The spaces between two columns.
    /// </summary>
    public const int Gap = 2;

    /// <summary>
    /// The columns kept in display order (<paramref name="ordered"/> gives the fixed ones and those kept), each passed
    /// through <paramref name="withSpare"/> with the spare width left after NAME (the last, wide column takes it), and
    /// the width of NAME.
    /// </summary>
    public static (List<T> Columns, int NameWidth) Fit<T>(int width, IReadOnlyList<T> dropOrder, Func<HashSet<T>, List<T>> ordered,
        Func<T, int> widthOf, Func<T, int, T> withSpare)
    {
        ArgumentNullException.ThrowIfNull(ordered);
        ArgumentNullException.ThrowIfNull(withSpare);
        HashSet<T> kept = [.. dropOrder];
        int Needed()
        {
            List<T> shown = ordered(kept);
            return shown.Sum(widthOf) + (Gap * (shown.Count - 1));
        }

        foreach (T c in dropOrder.Where(_ => Needed() > width))
        {
            _ = kept.Remove(c);
        }

        int spare = width - Needed();
        int nameWidth = Math.Min(NameMax, NameMin + spare);
        spare -= nameWidth - NameMin;
        return ([.. ordered(kept).Select(c => withSpare(c, spare))], nameWidth);
    }

    /// <summary>
    /// The plain lines of a table: one line per cell row of <paramref name="rows"/> (a titles row
    /// when the caller puts it first), every one of the first <paramref name="columns"/> columns
    /// padded to the widest value in it by <paramref name="pad"/>, two spaces between the columns,
    /// each line's trailing spaces cut.
    /// </summary>
    public static List<string> PlainLines(int columns, IEnumerable<string[]> rows, Func<string, int, int, string> pad)
    {
        List<string[]> cells = [.. rows];
        int[] widths = [.. Enumerable.Range(0, columns).Select(c => cells.Max(row => row[c].Length))];
        return [.. cells.Select(row => string.Join("  ", row.Select((cell, c) => pad(cell, widths[c], c))).TrimEnd())];
    }
}
