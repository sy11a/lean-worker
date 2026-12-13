namespace LeanWorker;

/// <summary>
/// One path-to-unit entry of the repository's <c>verify.units</c> map (Z64): the changed paths that match
/// <see cref="Glob"/> narrow the fast tier of the step to <see cref="Pieces"/> — the argv tail that selects the
/// unit, appended after the preset's own argv. The full tier ignores the map and runs everything.
/// </summary>
internal sealed record UnitEntry(string Glob, IReadOnlyList<string> Pieces);
