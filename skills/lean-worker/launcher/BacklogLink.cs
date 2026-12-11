namespace LeanWorker;

/// <summary>
/// A change to link to a task: a comment, and whether the merge closes it.
/// </summary>
internal sealed record BacklogLink(string? Comment, bool? CloseOnMerge);
