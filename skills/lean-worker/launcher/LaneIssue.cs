// One open needs-decision issue of the decisions queue (status --lanes --decisions, issue #344):
// its number, title, creation time and triage label.

namespace LeanWorker;

/// <summary>
/// One open needs-decision issue: its number, title, creation time and triage label (null when no
/// triage: label is on it).
/// </summary>
internal sealed record LaneIssue(long Number, string Title, DateTimeOffset? CreatedAt, string? Triage);
