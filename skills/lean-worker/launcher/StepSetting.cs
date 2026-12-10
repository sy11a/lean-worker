namespace LeanWorker;

/// <summary>
/// A verify step: a preset's (<see cref="Preset"/>, with <see cref="Affected"/>) or an explicit one (<see cref="Command"/>, pinned).
/// </summary>
internal sealed record StepSetting(string? Preset, bool Affected, string? Name, List<string>? Command, List<string>? Tiers, string? Failure, string? Network, string? Host)
{
    public string Id => Preset ?? Name!;
}
