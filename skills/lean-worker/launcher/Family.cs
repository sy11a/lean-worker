namespace LeanWorker;

/// <summary>
/// One family (a stack): its presets and the ones its stack requires.
/// </summary>
internal sealed record Family(string Name, IReadOnlyList<string> Required, IReadOnlyList<string> Presets);
