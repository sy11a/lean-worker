namespace LeanWorker;

/// <summary>
/// A model's context limit (spec C1, C5) and where it came from. A value of 0, a negative value or none is unknown.
/// </summary>
internal sealed record ModelLimit(long? Input, long? Context, string Source)
{
    /// <summary>
    /// The fill's divisor: min(input, context) when both are known, else context (opencode's own window when
    /// <c>limit.input</c> is absent); null when the context is unknown.
    /// </summary>
    public long? Divisor
    {
        get
        {
            if (Context is not (> 0 and var context))
            {
                return null;
            }

            return Input is > 0 and var input ? Math.Min(input, context) : context;
        }
    }

    /// <summary>
    /// True when <see cref="Divisor"/> is known.
    /// </summary>
    public bool IsKnown => Divisor is not null;

    /// <summary>
    /// No limit, with <paramref name="source"/> saying why.
    /// </summary>
    public static ModelLimit Unknown(string source) => new(Input: null, Context: null, source);
}
