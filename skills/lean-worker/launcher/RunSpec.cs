namespace LeanWorker;

/// <summary>
/// Everything a runtime needs to start one worker, resolved from options, profile and defaults. WrapUp: the run
/// wraps up at the line (W1; off only in bare mode). Generation: the run's generation (W4; a v2 worker session's
/// metadata carries it). StageV2Home: the v2 home the launch verified (v2 runs only; null otherwise), where the run's
/// agent file is staged.
/// </summary>
internal sealed record RunSpec(
    string RunDir, string Provider, string Model, string Effort, string? Variant,
    List<string> Tools, List<string> Allowed, List<string> Denied, decimal Budget, bool WrapUp, string PermissionMode,
    string? McpConfig, string? SystemFile, bool ReplaceSystemPrompt, string Mode, string CacheTtl,
    bool KeepClaudeMd, bool KeepMemory, bool KeepHooks, bool KeepUserEnv, string? ClaudeSettings, Provider ProviderInfo,
    string? WorkspaceRoot = null, int Generation = ContinueFrom.FirstGeneration)
{
    /// <summary>
    /// The verified v2 home the run's agent file is staged in (set with <c>with</c>, not by the constructor).
    /// </summary>
    public V2Home? StageV2Home { get; init; }
}