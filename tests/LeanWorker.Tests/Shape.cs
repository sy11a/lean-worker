namespace LeanWorker.Tests;

/// <summary>
/// A text's shape without a regular expression: <c>#</c> stands for an ASCII digit, <c>~</c> for a lower-case hex digit,
/// every other pattern character for itself (so run ids, wait ids and wake ids are pinned down to their characters).
/// </summary>
internal static class Shape
{
    public static bool Is(string pattern, string text) =>
        pattern.Length == text.Length && Enumerable.Range(0, pattern.Length).All(i => Matches(pattern[i], text[i]));

    private static bool Matches(char p, char c)
    {
        return p switch
        {
            '#' => char.IsAsciiDigit(c),
            '~' => char.IsAsciiHexDigitLower(c),
            _ => p == c,
        };
    }
}
