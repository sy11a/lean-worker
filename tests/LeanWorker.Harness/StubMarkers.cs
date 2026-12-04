using System.Globalization;
using System.Text;
using System.Text.Json;

namespace LeanWorker.Harness;

/// <summary>
/// The behaviour markers of one stub request, read from its last user message (spec H1): <c>PROMPT_TOKENS=&lt;n&gt;</c>,
/// <c>CACHED=&lt;n&gt;</c>, <c>SLOW=&lt;s&gt;</c> (without it, <c>SLOW-&lt;n&gt;</c> as a whole track part, see
/// <see cref="SlowPart"/>), <c>USE_TOOL=&lt;name&gt;:&lt;json&gt;</c>, <c>NO_USAGE</c>, <c>HANG</c>, and
/// a provider failure (issue #186): <c>FAIL_STATUS=&lt;code&gt;</c> (100-599) with an optional
/// <c>FAIL_BODY=&lt;json&gt;</c>, <c>FAIL_TIMES=&lt;n&gt;</c> (fail the first n requests of the same message and kind,
/// then answer; absent: fail every one) and <c>RETRY_AFTER=&lt;s&gt;</c> (the <c>Retry-After</c> header).
/// <c>TOOL_STEPS=&lt;n&gt;</c> (n &gt; 0, with <c>USE_TOOL</c>) makes one turn n tool steps: the stub calls the tool until
/// n tool results follow the last user message, then answers with text (issue #185, so <c>NO_USAGE</c> can cover
/// three steps); without it the tool is called once. <c>TOOL_SEQ=&lt;json array&gt;</c> (P3-05) scripts the turn's tool
/// steps: step i (counted by the assistant messages with tool calls after the last user message) calls element i, one
/// call <c>{"name": …, "arguments": {…}}</c> or an array of them (parallel calls in one step), then text once the
/// array is used up; it outranks <c>USE_TOOL</c>. P3-08: <c>ANSWER=&lt;json string&gt;</c> is the text answer instead of
/// <see cref="StubModel.AnswerText"/>; <c>NEXT_SEQ=&lt;json array&gt;</c> is the <c>TOOL_SEQ</c> of the turn a later user
/// message without markers starts (the launcher's steer), see <see cref="StubRequest"/>.
/// </summary>
internal sealed record StubMarkers(
    int PromptTokens,
    int CachedTokens,
    double SlowSeconds,
    string? ToolName,
    string? ToolArguments,
    bool NoUsage,
    bool Hang,
    int? FailStatus = null,
    string? FailBody = null,
    int? FailTimes = null,
    int? RetryAfterSeconds = null,
    int? ToolSteps = null,
    string? ToolSequence = null,
    string? Answer = null)
{
    /// <summary>
    /// The <c>NEXT_SEQ</c> array of <paramref name="text"/> (its JSON text), or null.
    /// </summary>
    public static string? NextSequence(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return JsonAfter(text, "NEXT_SEQ=");
    }

    /// <summary>
    /// The <c>ANSWER</c> string of <paramref name="text"/>, or null (absent, or not a JSON string).
    /// </summary>
    private static string? AnswerAfter(string text)
    {
        string? json = JsonAfter(text, "ANSWER=");
        if (json is null)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<string>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// The prompt tokens reported when the message has no PROMPT_TOKENS marker.
    /// </summary>
    public const int DefaultPromptTokens = 10;

    /// <summary>
    /// The body of a failure when the message has no FAIL_BODY marker (or one that is not JSON).
    /// </summary>
    public const string DefaultFailBody = "{\"error\":{\"message\":\"stub failure\",\"type\":\"stub_error\"}}";

    /// <summary>
    /// Parses the markers out of <paramref name="text"/>; absent markers keep their defaults.
    /// </summary>
    public static StubMarkers Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        int prompt = IntAfter(text, "PROMPT_TOKENS=") ?? DefaultPromptTokens;
        int cached = IntAfter(text, "CACHED=") ?? 0;
        double slow = DoubleAfter(text, "SLOW=") ?? SlowPart(text) ?? 0;
        (string? tool, string? arguments) = ToolAfter(text);
        string[] words = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return new StubMarkers(
            prompt,
            cached,
            slow,
            tool,
            arguments,
            NoUsage: words.Contains("NO_USAGE", StringComparer.Ordinal),
            Hang: words.Contains("HANG", StringComparer.Ordinal),
            FailStatus: IntAfter(text, "FAIL_STATUS=") is int status and >= 100 and <= 599 ? status : null,
            FailBody: JsonAfter(text, "FAIL_BODY="),
            FailTimes: IntAfter(text, "FAIL_TIMES="),
            RetryAfterSeconds: IntAfter(text, "RETRY_AFTER="),
            ToolSteps: IntAfter(text, "TOOL_STEPS=") is int steps and > 0 ? steps : null,
            ToolSequence: JsonAfter(text, "TOOL_SEQ="),
            Answer: AnswerAfter(text));
    }

    /// <summary>
    /// Whether a request with these markers fails, given how many requests of the same message and kind failed before.
    /// </summary>
    public bool FailsAfter(int failedBefore) => FailStatus is not null && (FailTimes is not int times || failedBefore < times);

    private static string? JsonAfter(string text, string marker)
    {
        int at = text.IndexOf(marker, StringComparison.Ordinal);
        return at < 0 ? null : FirstJsonValue(Encoding.UTF8.GetBytes(text[(at + marker.Length)..]));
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

    /// <summary>
    /// The seconds of a <c>SLOW-&lt;n&gt;</c> (1 to 4 digits) that is a whole track part (#293): neither the character
    /// before it nor the one after it is a letter, digit, <c>.</c>, <c>_</c> or <c>-</c>; the first such, or null. A track
    /// such as <c>hx-succession/SLOW-60</c> is valid as the launcher checks it (<c>OwnerKeys.ValidTrack</c>), where
    /// <c>SLOW=60</c> is not, so the reload plugin's succession prompt (which names the track) can carry it.
    /// </summary>
    private static int? SlowPart(string text)
    {
        const string Marker = "SLOW-";
        for (int at = text.IndexOf(Marker, StringComparison.Ordinal); at >= 0; at = text.IndexOf(Marker, at + 1, StringComparison.Ordinal))
        {
            int start = at + Marker.Length;
            int end = start;
            while (end < text.Length && char.IsAsciiDigit(text[end]))
            {
                end++;
            }

            bool whole = (at is 0 || !TrackCharacter(text[at - 1])) && (end == text.Length || !TrackCharacter(text[end]));
            if (whole && end - start is >= 1 and <= 4)
            {
                return int.Parse(text[start..end], NumberStyles.None, CultureInfo.InvariantCulture);
            }
        }

        return null;
    }

    private static bool TrackCharacter(char c) => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-';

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
