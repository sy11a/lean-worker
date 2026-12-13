namespace LeanWorker;

/// <summary>
/// One preset: <see cref="Argv"/> is the template, <see cref="AffectedArgv"/> its affected-only form (null: none).
/// <see cref="Sandboxed"/> is Z66's per-preset decision: whether a v2 run of the step goes inside the tool-shell
/// sandbox (true) or runs on the host as v1 does (false, the shipped default). The decision is measured
/// (HX-Q-gate-sandboxed); until the measurement decides a preset, the shipped value stands and a sandboxed run
/// refuses rather than guess.
/// </summary>
internal sealed record Preset(string Id, string Family, IReadOnlyList<string> Argv, IReadOnlyList<string> Tiers, IReadOnlyList<string>? AffectedArgv,
    string Failure, string Report, IReadOnlyList<string> Commands, string? Lock, PresetSandbox Sandbox, bool Sandboxed = false);
