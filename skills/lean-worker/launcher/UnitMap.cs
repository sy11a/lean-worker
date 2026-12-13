namespace LeanWorker;

/// <summary>
/// The repository's path-to-unit map for one preset (Z64): where the stack has no affected-test tool (the preset has
/// no affected-only form), the map narrows the preset's fast tier — the changed paths are matched against the map's
/// globs and the matched units' argv pieces are appended to the preset's argv. A repository may give it; the full
/// tier and <c>pr-check</c> run everything and never read it.
/// </summary>
internal sealed record UnitMap(string Preset, IReadOnlyList<UnitEntry> Entries)
{
    /// <summary>
    /// The argv pieces of the units the <paramref name="changed"/> paths match, in the map's order; two entries
    /// carrying identical pieces contribute once; empty when nothing matches.
    /// </summary>
    public IReadOnlyList<string> PiecesFor(IReadOnlyList<string> changed, Func<string, string, bool> matches)
    {
        List<string> pieces = [];
        HashSet<string> seen = new(StringComparer.Ordinal);
        foreach (UnitEntry entry in Entries)
        {
            if (changed.Any(path => matches(path, entry.Glob)) && seen.Add(string.Join('\0', entry.Pieces)))
            {
                pieces.AddRange(entry.Pieces);
            }
        }

        return pieces;
    }
}
