namespace LeanWorker;

/// <summary>
/// A role as the tiers leave it: ceilings from the table, narrowed by the tiers.
/// </summary>
internal sealed record EffectiveRole(string Name, IReadOnlyList<string> Tools, IReadOnlyList<string> Commands, string PermissionMode, decimal Ceiling,
    decimal? Budget, string? Effort, IReadOnlyList<ChainEntry>? Chain, string? Family, IReadOnlyList<string>? Paths);
