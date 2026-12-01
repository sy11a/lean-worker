using System.Text.Json;
using System.Text.Json.Nodes;

namespace LeanWorker;

/// <summary>
/// The tokens of one finished step (spec C1): <c>input</c> is the non-cached part, so the context the step used is
/// the sum of all five fields. Parsed from the step's own numbers only, never from a session's cumulative
/// <c>tokens</c> field (lab L5).
/// </summary>
internal sealed record StepTokens(long Input, long Output, long Reasoning, long CacheRead, long CacheWrite)
{
    /// <summary>
    /// Input + output + reasoning + cache read + cache write, saturating at <see cref="long.MaxValue"/>.
    /// </summary>
    public long Sum
    {
        get
        {
            decimal total = (decimal)Input + Output + Reasoning + CacheRead + CacheWrite;
            return total >= long.MaxValue ? long.MaxValue : (long)total;
        }
    }

    /// <summary>
    /// True when every field is 0: a step without token numbers (C6). The parsers read a field that is not a
    /// number (null, a string) as 0, the way <see cref="Json.Num"/> reads it for the meter, and a positive number
    /// as at least 1, so a step is empty exactly when no field is a positive number.
    /// </summary>
    public bool IsEmpty => Input is 0 && Output is 0 && Reasoning is 0 && CacheRead is 0 && CacheWrite is 0;

    /// <summary>
    /// opencode 1.x <c>step_finish</c> line: <c>part.tokens.{input,output,reasoning,cache.read,cache.write}</c>.
    /// Null only when <c>part.tokens</c> is missing (not an object); a field that is not a number reads as 0.
    /// </summary>
    public static StepTokens? FromV1StepFinish(JsonObject line) =>
        line["part"] is JsonObject part ? FromOpencodeTokens(part) : null;

    /// <summary>
    /// opencode 2.x <c>session.step.ended</c> event: <c>data.tokens.{input,output,reasoning,cache.read,cache.write}</c>.
    /// Null only when <c>data.tokens</c> is missing (not an object); a field that is not a number reads as 0.
    /// </summary>
    public static StepTokens? FromV2StepEnded(JsonObject evt) =>
        evt["data"] is JsonObject data ? FromOpencodeTokens(data) : null;

    /// <summary>
    /// opencode 2.x assistant message of <c>GET /api/session/&lt;id&gt;/message</c> (the L3 re-read): its own
    /// <c>tokens</c>, the same shape as a <c>session.step.ended</c> event's data. Null when <c>tokens</c> is missing.
    /// </summary>
    public static StepTokens? FromV2Message(JsonObject message) => FromOpencodeTokens(message);

    /// <summary>
    /// A Claude API <c>usage</c> object: input_tokens, output_tokens, cache_read_input_tokens and
    /// cache_creation_input_tokens; reasoning is 0 (Claude counts thinking in output_tokens). A field that is
    /// missing or not a number reads as 0, so a usage object always gives a step (never null).
    /// </summary>
    public static StepTokens? FromClaudeUsage(JsonObject usage)
    {
        return new StepTokens(Field(usage, "input_tokens"), Field(usage, "output_tokens"), 0,
            Field(usage, "cache_read_input_tokens"), Field(usage, "cache_creation_input_tokens"));
    }

    /// <summary>
    /// <see cref="FromClaudeUsage"/> for a read that skips a hostile line (the transcript fill, spec C1; it never
    /// feeds the C6 streak): null when any of the four fields present is not a non-negative integer (null, a
    /// string, a fraction, a negative or too large number), a missing field still 0.
    /// </summary>
    public static StepTokens? FromClaudeUsageStrict(JsonObject usage)
    {
        string[] keys = ["input_tokens", "output_tokens", "cache_read_input_tokens", "cache_creation_input_tokens"];
        foreach (string key in keys)
        {
            if (usage.ContainsKey(key) && !(usage[key] is JsonValue v && v.GetValueKind() is JsonValueKind.Number && v.TryGetValue(out long n) && n >= 0))
            {
                return null;
            }
        }

        return FromClaudeUsage(usage);
    }

    /// <summary>
    /// The <c>tokens</c> object of <paramref name="holder"/> (a v1 part or a v2 event's data). A <c>cache</c>
    /// that is not an object reads as no cache.
    /// </summary>
    private static StepTokens? FromOpencodeTokens(JsonObject holder)
    {
        if (holder["tokens"] is not JsonObject tokens)
        {
            return null;
        }

        JsonObject? cache = tokens["cache"] as JsonObject;
        return new StepTokens(Field(tokens, "input"), Field(tokens, "output"), Field(tokens, "reasoning"),
            cache is null ? 0 : Field(cache, "read"), cache is null ? 0 : Field(cache, "write"));
    }

    /// <summary>
    /// The field as a token count, read the way <see cref="Json.Num"/> reads it for the meter: an integer as is,
    /// a fraction truncated, and 0 when the key is missing or the value is not a JSON number (null, a string,
    /// a bool, an array, an object). Two departures keep the C6 rule on what the field says: a negative number
    /// reads as 0 (a fill cannot shrink by it), and a positive fraction below 1 as 1 (it is a positive number,
    /// so the step has numbers; the fill is one token above the meter's reading).
    /// </summary>
    private static long Field(JsonObject o, string key)
    {
        if (o[key] is not JsonValue v || v.GetValueKind() is not JsonValueKind.Number)
        {
            return 0;
        }

        if (v.TryGetValue(out long n))
        {
            return Math.Max(0, n);
        }

        // A value built in memory keeps its own type: an int-backed one does not answer a long request.
        if (v.TryGetValue(out int i))
        {
            return Math.Max(0, i);
        }

        if (!v.TryGetValue(out double d) || double.IsNaN(d) || d <= 0)
        {
            return 0;
        }

        return d >= long.MaxValue ? long.MaxValue : Math.Max(1, (long)d);
    }
}
