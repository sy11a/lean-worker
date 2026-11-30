namespace LeanWorker;

/// <summary>
/// The C6 rule: a run whose last <see cref="Steps"/> finished steps in a row carried no token numbers ends as
/// <c>no-usage</c> (exit 1). Counting is always on; <see cref="EndRun"/> switches the ending. It is on since the
/// count of open item 4 (#185): over 49,030 opencode steps the longest stretch without numbers was 1.
/// </summary>
internal static class NoUsageRule
{
    public const bool EndRun = true;

    public const int Steps = 3;
}
