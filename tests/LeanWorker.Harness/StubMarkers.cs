using System.Globalization;
using System.Text;
using System.Text.Json;

namespace LeanWorker.Harness;

/// <summary>
/// The behaviour markers of one stub request, read from its last user message (spec H1): <c>PROMPT_TOKENS=&lt;n&gt;</c>,
/// <c>CACHED=&lt;n&gt;</c>, <c>SLOW=&lt;s&gt;</c>, <c>USE_TOOL=&lt;name&gt;:&lt;json&gt;</c>, <c>NO_USAGE</c>, <c>HANG</c>.
/// </summary>
internal sealed record StubMarkers(int PromptTokens, int CachedTokens, double SlowSeconds, string? ToolName, string? ToolArguments, bool NoUsage, bool Hang)
{
    /// <summary>
    /// The prompt tokens reported when the message has no PROMPT_TOKENS marker.
    /// </summary>
    public const int DefaultPromptTokens = 10;

    /// <summary>
    /// Parses the markers out of <paramref name="text"/>; absent markers keep their defaults.
    /// </summary>
    public static StubMarkers Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        int prompt = IntAfter(text, "PROMPT_TOKENS=") ?? DefaultPromptTokens;
        int cached = IntAfter(text, "CACHED=") ?? 0;
        double slow = DoubleAfter(text, "SLOW=") ?? 0;
        (string? tool, string? arguments) = ToolAfter(text);
        string[] words = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return new StubMarkers(
            prompt,
            cached,
            slow,
            tool,
            arguments,
            NoUsage: words.Contains("NO_USAGE", StringComparer.Ordinal),
            Hang: words.Contains("HANG", StringComparer.Ordinal));
    }

    private static string? TokenAfter(string text, string marker)
    {
        int at = text.IndexOf(marker, StringComparison.Ordinal);
        if (at < 0)
        {
            return null;
        }

        int start = at + marker.Length;
        int end = start;
        while (end < text.Length && !char.IsWhiteSpace(text[end]))
        {
            end++;
        }

        return text[start..end];
    }

    private static int? IntAfter(string text, string marker) => int.TryParse(TokenAfter(text, marker), NumberStyles.None, CultureInfo.InvariantCulture, out int value) ? value : null;

    private static double? DoubleAfter(string text, string marker) => double.TryParse(TokenAfter(text, marker), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double value) ? value : null;

    private static (string? Name, string? Arguments) ToolAfter(string text)
    {
        const string Marker = "USE_TOOL=";
        int at = text.IndexOf(Marker, StringComparison.Ordinal);
        if (at < 0)
        {
            return (null, null);
        }

        int nameStart = at + Marker.Length;
        int colon = text.IndexOf(':', nameStart);
        if (colon <= nameStart)
        {
            return (null, null);
        }

        string name = text[nameStart..colon];
        byte[] rest = Encoding.UTF8.GetBytes(text[(colon + 1)..]);
        return (name, FirstJsonValue(rest) ?? "{}");
    }

    private static string? FirstJsonValue(byte[] utf8)
    {
        Utf8JsonReader reader = new(utf8);
        try
        {
            return reader.Read() && reader.TrySkip() ? Encoding.UTF8.GetString(utf8, 0, (int)reader.BytesConsumed) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
