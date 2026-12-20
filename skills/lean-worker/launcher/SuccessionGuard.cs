namespace LeanWorker;

/// <summary>
/// The loop guard (Q4): config values, not spec constants — a predecessor at least 20 minutes old and at least 10
/// finished steps, at most 6 generations per track per 24 h. Tripped, nothing spawns and the track needs attention.
/// </summary>
internal sealed record SuccessionGuard(TimeSpan MinAge, int MinSteps, int MaxGenerationsPerDay)
{
    public static readonly SuccessionGuard Default = new(TimeSpan.FromMinutes(20), 10, 6);

    /// <summary>
    /// The grace after the turn ended while reloadFailed is absent (R7: the plugin may still be driving).
    /// </summary>
    public static readonly TimeSpan TurnEndedGrace = TimeSpan.FromMinutes(3);
}
