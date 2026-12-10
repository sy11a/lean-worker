namespace LeanWorker;

/// <summary>
/// A chain entry: <c>provider/model</c> (runtime by today's policy) or <c>{runtime, model}</c>.
/// </summary>
internal sealed record ChainEntry(string? Runtime, string Model)
{
    public override string ToString() => Runtime is null ? Model : $"{Runtime}:{Model}";
}
