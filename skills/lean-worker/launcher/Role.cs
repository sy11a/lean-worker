namespace LeanWorker;

/// <summary>
/// One role of the table: the tools and command patterns it may have, its permission mode and its budget ceiling.
/// </summary>
internal sealed record Role(string Name, IReadOnlyList<string> Tools, IReadOnlyList<string> Commands, string PermissionMode, decimal MaxBudgetUsd);
