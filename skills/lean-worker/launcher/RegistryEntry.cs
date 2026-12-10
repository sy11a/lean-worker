namespace LeanWorker;

/// <summary>
/// One registered repository.
/// </summary>
internal sealed record RegistryEntry(string Name, string GitCommonDir, string? Backlog, string? CodeDigest, TierConfig? Override);
