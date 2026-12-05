namespace LeanWorker;

/// <summary>
/// Where a workspace stands towards git (#243, #358; <see cref="GitPlaces.Classify"/>).
/// </summary>
internal enum GitPlace
{
    /// <summary>
    /// In a git working tree: git resolved its root.
    /// </summary>
    Inside,

    /// <summary>
    /// Really outside git: no repository to check.
    /// </summary>
    Outside,

    /// <summary>
    /// Git could not tell (not started, a timeout, a refusal, a broken repository): treated as a repository the
    /// launcher could not check.
    /// </summary>
    Unknown,
}
