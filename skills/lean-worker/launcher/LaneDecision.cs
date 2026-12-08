// The decisions queue of one repository (status --lanes --decisions, issue #344): the issues gh
// listed, or the note that gh could not be asked.

namespace LeanWorker;

/// <summary>
/// The decisions queue of one repository: its issues, or the note that gh could not be asked.
/// </summary>
internal sealed record LaneDecision(string Repo, List<LaneIssue>? Issues, string? Note);
