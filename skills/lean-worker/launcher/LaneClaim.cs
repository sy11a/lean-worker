// One handoff claim of `status --lanes` (issue #344): the newest docs/handoff/*.md of the
// checkout, with its write time, title line and the words the view parsed from it.

namespace LeanWorker;

/// <summary>
/// One handoff claim: the file, when it was last written, its title line and what its
/// next-step/queue headings say (title null or steps empty when the file gave none).
/// </summary>
internal sealed record LaneClaim(string Path, DateTimeOffset Mtime, string? Title, IReadOnlyList<string> Steps);
