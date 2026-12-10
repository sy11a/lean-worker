namespace LeanWorker;

/// <summary>
/// One line of <c>config check</c>: a key, its effective value, the tier it came from, its trust class and the verdict.
/// </summary>
internal sealed record KeyLine(string Key, string Value, string Tier, string Class, string Verdict);
