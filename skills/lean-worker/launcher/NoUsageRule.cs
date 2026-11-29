namespace LeanWorker;

/// <summary>
/// The C6 rule: a run whose last <see cref="Steps"/> finished steps in a row carried no token numbers ends as
/// <c>no-usage</c>. Counting is always on; <see cref="EndRun"/> switches the ending (open item 4 is counted, #185).
/// Nothing ends a run yet: that is slice P6.
/// </summary>
internal static class NoUsageRule
{
    public const bool EndRun = false;

    public const int Steps = 3;
}
