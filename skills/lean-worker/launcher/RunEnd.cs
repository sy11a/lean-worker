// Spec W6 (plan P3-07): the end states of a worker run, the order LaunchRun.Status() decides them in, and the
// launcher's exit code for each (SKILL.md section 5 carries the same table). permission-denied (W3) comes last.

namespace LeanWorker;

internal static class RunEnd
{
    public const string Success = "success";
    public const string WrappedUp = "wrapped-up";
    public const string BudgetExceeded = "budget-exceeded";
    public const string NoUsage = "no-usage";
    public const string Truncated = "truncated";
    public const string TimedOut = "timed-out";
    public const string Crashed = "crashed";
    public const string NoResult = "no-result";
    public const string Error = "error";
    public const string OutOfScope = "out-of-scope";

    /// <summary>
    /// W3: a run with a refused permission request (a v2 run's <c>refused</c> list is not empty), unless a clean gate
    /// and a report naming every refusal excuse it.
    /// </summary>
    public const string PermissionDenied = "permission-denied";

    /// <summary>
    /// The exit code of a finished run that ended <see cref="Success"/>.
    /// </summary>
    public const int SuccessCode = 0;

    /// <summary>
    /// The exit code of every failed end.
    /// </summary>
    public const int FailedCode = 1;

    /// <summary>
    /// The exit code of <see cref="WrappedUp"/>: the fill reached the line (W1), a continuation is offered.
    /// </summary>
    public const int WrappedUpCode = 3;

    /// <summary>
    /// The order <c>LaunchRun.Status()</c> decides the end in (W6): the first that applies wins. The new ones come
    /// before the existing ones (<see cref="BudgetExceeded"/>, <see cref="NoUsage"/>; a v2 session's own
    /// <see cref="Crashed"/> or <see cref="Error"/> is decided right after them, before <see cref="Truncated"/>); then
    /// the existing ones; then <see cref="WrappedUp"/>,
    /// which replaces <see cref="Success"/> or <see cref="Error"/> once the fill reached the line; then
    /// <see cref="OutOfScope"/>, which replaces <see cref="Success"/> and <see cref="WrappedUp"/>; last
    /// <see cref="PermissionDenied"/>, which replaces them too.
    /// </summary>
    public static IReadOnlyList<string> Order { get; } =
    [
        BudgetExceeded, NoUsage, Truncated, TimedOut, Crashed, NoResult, Error, Success, WrappedUp, OutOfScope, PermissionDenied,
    ];

    /// <summary>
    /// The launcher's exit code for a run that ended <paramref name="status"/> (W6): 0 for <see cref="Success"/>, 3 for
    /// <see cref="WrappedUp"/>, 1 for every other end (the new ones included). A gate chain maps its own codes on top.
    /// </summary>
    public static int ExitCode(string status)
    {
        return status switch
        {
            Success => SuccessCode,
            WrappedUp => WrappedUpCode,
            _ => FailedCode,
        };
    }
}
