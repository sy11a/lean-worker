// Spec Z20 (D31): the backlog seam — one adapter of three operations, `github` and `files` first. Slice 6's
// `backlog next|show|file|link` verbs are its only door; nothing else reads or writes a backlog.

namespace LeanWorker;

/// <summary>
/// The backlog seam (Z20): one adapter of three operations. <see cref="Backlog.For"/> picks it from the
/// repository's <c>backlog.provider</c>; the <c>files</c> implementation is <see cref="FilesBacklog"/>.
/// </summary>
internal interface IBacklog
{
    /// <summary>
    /// Read: the task <paramref name="id"/> to its text, class, labels and the scope it declares.
    /// </summary>
    Task<BacklogTask> ReadAsync(string id);

    /// <summary>
    /// File: the <paramref name="finding"/> to a task with its triage class; returns the new task's id.
    /// </summary>
    Task<string> FileAsync(BacklogFinding finding);

    /// <summary>
    /// Link: the <paramref name="link"/> (a comment, the closing on merge) to the task <paramref name="id"/>.
    /// </summary>
    Task LinkAsync(string id, BacklogLink link);
}
