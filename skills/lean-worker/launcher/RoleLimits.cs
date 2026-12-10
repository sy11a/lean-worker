namespace LeanWorker;

/// <summary>
/// What the tiers above a role setting leave of it while <see cref="RepoConfig"/> checks the authority rule (Z11).
/// </summary>
internal sealed class RoleLimits(List<string> tools, decimal budget, string mode, List<ChainEntry>? chain)
{
    public List<string> Tools { get; set; } = tools;

    public decimal Budget { get; set; } = budget;

    public string Mode { get; set; } = mode;

    public List<ChainEntry>? Chain { get; set; } = chain;
}
