namespace LeanWorker;

/// <summary>
/// The sandbox a preset's step needs: the network it reaches (none, registry) and the paths it writes.
/// </summary>
internal sealed record PresetSandbox(string Network, IReadOnlyList<string> Writes);
