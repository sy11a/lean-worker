namespace LeanWorker;

/// <summary>
/// One preset: <see cref="Argv"/> is the template, <see cref="AffectedArgv"/> its affected-only form (null: none).
/// </summary>
internal sealed record Preset(string Id, string Family, IReadOnlyList<string> Argv, IReadOnlyList<string> Tiers, IReadOnlyList<string>? AffectedArgv,
    string Failure, string Report, IReadOnlyList<string> Commands, string? Lock, PresetSandbox Sandbox);
