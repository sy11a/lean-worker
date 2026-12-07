using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LeanWorker;

internal static class Json
{
    public static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);
    public static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };
    private static readonly JsonDocumentOptions _lenient = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    /// <summary>
    /// Parses JSON that may contain comments and trailing commas (opencode.jsonc, hand-edited prices).
    /// </summary>
    public static JsonNode ParseLenient(string text) =>
        JsonNode.Parse(text, documentOptions: _lenient) ?? throw new JsonException("empty document");

    public static JsonObject? TryParseObject(string line)
    {
        if (line.Length is 0 || line[0] is not '{')
        {
            return null;
        }

        try { return JsonNode.Parse(line) as JsonObject; } catch (JsonException) { return null; }
    }

    /// <summary>
    /// Deep merge: objects merge key by key, everything else (arrays included) is replaced.
    /// </summary>
    public static void MergeInto(JsonObject target, JsonObject source)
    {
        foreach ((string? key, JsonNode? value) in source)
        {
            if (value is JsonObject src && target[key] is JsonObject dst)
            {
                MergeInto(dst, src);
            }
            else
            {
                target[key] = value?.DeepClone();
            }
        }
    }

    public static string? Str(JsonObject? o, string key) => o?[key] is JsonValue v && v.TryGetValue(out string? s) ? s : null;

    public static decimal? Dec(JsonObject? o, string key)
    {
        if (o?[key] is not JsonValue v)
        {
            return null;
        }

        if (v.TryGetValue(out decimal d))
        {
            return d;
        }

        return v.TryGetValue(out string? s) && decimal.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out d) ? d : null;
    }

    public static bool Bool(JsonObject? o, string key) => o?[key] is JsonValue v && v.TryGetValue(out bool b) && b;

    /// <summary>
    /// The highest token count a stream line can name (issue #217): the bound every count the
    /// meter prices is clamped into. It is far above any real call's tokens and small enough that
    /// a whole run's counts — a call's five fields, a run's many calls — sum far below
    /// <see cref="long.MaxValue"/>, so neither <see cref="Usage.Context"/> nor the price's sums
    /// can wrap into a negative, whichever way a hostile or broken line inflates its numbers.
    /// </summary>
    internal const long TokenCeiling = 1_000_000_000_000_000;

    /// <summary>
    /// The node as a count the meter prices (issue #217): the one shared token-count reader behind
    /// <see cref="StepTokens.Field"/> and the runtimes' readers (ClaudeRuntime, OpencodeRuntime,
    /// SessionFollower, CostCommand), so the meter and the step fills read a field the same way.
    /// A JSON number as an integer clamped into [0, <see cref="TokenCeiling"/>]; a fraction
    /// truncated and a positive fraction below 1 as 1 (it is a positive number, so the step has
    /// numbers); a negative number as 0 (a count is never negative, and a meter a hostile or
    /// broken stream line could push down is fail-open); a number at or beyond the ceiling as the
    /// ceiling (an unclamped <see cref="long.MaxValue"/> would sum past a long and wrap negative);
    /// anything that is not a JSON number (null, a string, a bool, an array, an object) as 0.
    /// </summary>
    internal static long Count(JsonNode? n)
    {
        if (n is not JsonValue v || v.GetValueKind() is not JsonValueKind.Number)
        {
            return 0;
        }

        if (v.TryGetValue(out long l))
        {
            return Math.Clamp(l, 0, TokenCeiling);
        }

        // A value built in memory keeps its own type: an int-backed one does not answer a long
        // request (a value parsed from text answers either). An int is never beyond the ceiling.
        if (v.TryGetValue(out int i))
        {
            return Math.Max(0, i);
        }

        if (!v.TryGetValue(out double d) || double.IsNaN(d) || d <= 0)
        {
            return 0;
        }

        return d >= TokenCeiling ? TokenCeiling : Math.Max(1, (long)d);
    }

    /// <summary>
    /// The node as a number, as the JSON says it: an integer as is (negative included — exit
    /// codes, offsets and status codes are read with it), a non-integer number as the double it
    /// parses to, cast to a long (undefined for one beyond a long's range), and anything that is
    /// not a JSON number (null, a string, a bool, an array, an object) as 0. Not for token counts
    /// a stream line names: their readers price with <see cref="Count"/> (issue #217), so a line
    /// cannot push the meter down or past the sums.
    /// </summary>
    public static long Num(JsonNode? n)
    {
        if (n is not JsonValue v)
        {
            return 0;
        }

        if (v.TryGetValue(out long l))
        {
            return l;
        }

        // A value built in memory keeps its own type: an int-backed one does not answer a long
        // request (a value parsed from text answers either).
        if (v.TryGetValue(out int i))
        {
            return i;
        }

        return v.TryGetValue(out double d) ? (long)d : 0;
    }

    public static List<string>? StrList(JsonObject? o, string key) =>
        o?[key] is JsonArray arr ? [.. arr.Select(x => x?.GetValue<string>()).Where(x => !string.IsNullOrEmpty(x)).Select(x => x!)] : null;
}