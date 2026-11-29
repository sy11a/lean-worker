namespace LeanWorker;

/// <summary>
/// The outcome of <see cref="ContextFill.Compute"/>: a <see cref="Fill"/>, or an error with its rule
/// (<c>C5</c>) and message when the model's limit is unknown.
/// </summary>
internal sealed record FillResult(Fill? Fill, string? Rule, string? Error)
{
    public bool IsError => Fill is null;

    public static FillResult Ok(Fill fill) => new(fill, Rule: null, Error: null);

    public static FillResult Failed(string rule, string error) => new(Fill: null, rule, error);
}
