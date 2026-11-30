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
    /// True when every field is 0: a step without token numbers (C6).
    /// </summary>
    public bool IsEmpty => Input is 0 && Output is 0 && Reasoning is 0 && CacheRead is 0 && CacheWrite is 0;

    /// <summary>
    /// opencode 1.x <c>step_finish</c> line: <c>part.tokens.{input,output,reasoning,cache.read,cache.write}</c>.
    /// Null when <c>part.tokens</c> is missing or any value present is not a non-negative integer.
    /// </summary>
    public static StepTokens? FromV1StepFinish(JsonObject line) =>
        line["part"] is JsonObject part ? FromOpencodeTokens(part) : null;

    /// <summary>
    /// opencode 2.x <c>session.step.ended</c> event: <c>data.tokens.{input,output,reasoning,cache.read,cache.write}</c>.
    /// Null when <c>data.tokens</c> is missing or any value present is not a non-negative integer.
    /// </summary>
    public static StepTokens? FromV2StepEnded(JsonObject evt) =>
        evt["data"] is JsonObject data ? FromOpencodeTokens(data) : null;

    /// <summary>
    /// A Claude API <c>usage</c> object: input_tokens, output_tokens, cache_read_input_tokens and
    /// cache_creation_input_tokens; reasoning is 0 (Claude counts thinking in output_tokens). Null when any value
    /// present is not a non-negative integer.
    /// </summary>
    public static StepTokens? FromClaudeUsage(JsonObject usage)
    {
        if (Field(usage, "input_tokens") is not { } input
            || Field(usage, "output_tokens") is not { } output
            || Field(usage, "cache_read_input_tokens") is not { } read
            || Field(usage, "cache_creation_input_tokens") is not { } write)
        {
            return null;
        }

        return new StepTokens(input, output, 0, read, write);
    }

    /// <summary>
    /// The <c>tokens</c> object of <paramref name="holder"/> (a v1 part or a v2 event's data).
    /// </summary>
    private static StepTokens? FromOpencodeTokens(JsonObject holder)
    {
        if (holder["tokens"] is not JsonObject tokens)
        {
            return null;
        }

        long read = 0;
        long write = 0;
        if (tokens.ContainsKey("cache"))
        {
            if (tokens["cache"] is not JsonObject cache || Field(cache, "read") is not { } r || Field(cache, "write") is not { } w)
            {
                return null;
            }

            (read, write) = (r, w);
        }

        if (Field(tokens, "input") is not { } input
            || Field(tokens, "output") is not { } output
            || Field(tokens, "reasoning") is not { } reasoning)
        {
            return null;
        }

        return new StepTokens(input, output, reasoning, read, write);
    }

    /// <summary>
    /// The field as a token count: 0 when the key is missing, null (no numbers) when the value is not a JSON
    /// number holding a non-negative integer (null, a string, a fraction, a negative number).
    /// </summary>
    private static long? Field(JsonObject o, string key)
    {
        if (!o.ContainsKey(key))
        {
            return 0;
        }

        return o[key] is JsonValue v && v.GetValueKind() is JsonValueKind.Number && v.TryGetValue(out long n) && n >= 0 ? n : null;
    }
}
