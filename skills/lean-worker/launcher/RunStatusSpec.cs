namespace LeanWorker;

/// <summary>
/// What the status file records about the run itself, fixed at its start.
/// </summary>
internal sealed record RunStatusSpec(
    string RunDir,
    string Name,
    string ChainId,
    int Round,
    string? Profile,
    string Runtime,
    string Provider,
    string Model,
    decimal BudgetUsd,
    decimal? WrapUpUsd,
    int TimeoutMinutes,
    DateTimeOffset StartedAt,
    string? Worktree)
{
    /// <summary>
    /// The run id this run continues (W4), or null.
    /// </summary>
    public string? ContinuesFrom { get; init; }

    /// <summary>
    /// The run's generation (W4): the continued run's + 1, else 1.
    /// </summary>
    public int Generation { get; init; } = ContinueFrom.FirstGeneration;

    /// <summary>
    /// Z2: the SHA-256 of the repository's config.json the run read (null: the repository has none) and the digest of its
    /// code-class values (null: none).
    /// </summary>
    public string? ConfigSha256 { get; init; }

    public string? ConfigDigest { get; init; }
}
