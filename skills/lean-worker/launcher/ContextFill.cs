namespace LeanWorker;

/// <summary>
/// The fill math (spec C1, C5): the last step's five token fields over the model's limit.
/// </summary>
internal static class ContextFill
{
    public const string UnknownLimitRule = "C5";

    /// <summary>
    /// The message of a C5 refusal for <paramref name="model"/>.
    /// </summary>
    public static string UnknownLimitMessage(string model) => $"no context limit for {ContextLine.Escape(model)}";

    /// <summary>
    /// <paramref name="step"/>'s sum over <paramref name="limit"/>'s divisor, or a C5 error naming
    /// <paramref name="model"/> when the limit is unknown.
    /// </summary>
    public static FillResult Compute(StepTokens step, ModelLimit limit, string model)
    {
        if (limit.Divisor is not { } divisor)
        {
            return FillResult.Failed(UnknownLimitRule, UnknownLimitMessage(model));
        }

        long tokens = step.Sum;
        return FillResult.Ok(new Fill((double)tokens / divisor, tokens, divisor, limit.Source));
    }
}
