namespace LeanWorker;

internal sealed record RoleSetting(List<ChainEntry>? Chain, string? Effort, List<string>? Tools, decimal? MaxBudgetUsd, string? PermissionMode,
    string? Family, List<string>? Paths, List<string>? Commands);
