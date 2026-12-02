using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// Spec W6 (P3-07): the end states of a worker run in the order <c>LaunchRun.Status()</c> decides them, with the
/// <c>permission-denied</c> slot (W3) reserved last, and the launcher's exit code for each: 0 for success, 3 for
/// wrapped-up, 1 for every other end.
/// </summary>
public sealed class RunEndTests
{
    [Fact]
    public void The_order_is_the_new_ends_then_the_existing_ones_then_the_ones_that_replace_an_end()
    {
        Assert.Equal(
            ["budget-exceeded", "no-usage", "truncated", "timed-out", "crashed", "no-result", "error", "success", "wrapped-up", "out-of-scope", "permission-denied"],
            RunEnd.Order);
        Assert.Equal(RunEnd.Order.Count, RunEnd.Order.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void Permission_denied_has_its_slot_last_and_fails_with_exit_1()
    {
        Assert.Equal("permission-denied", RunEnd.PermissionDenied);
        Assert.Equal(RunEnd.PermissionDenied, RunEnd.Order[^1]);
        Assert.Equal(1, RunEnd.ExitCode(RunEnd.PermissionDenied));
    }

    [Fact]
    public void Budget_exceeded_and_no_usage_come_before_every_existing_end()
    {
        int noUsage = IndexOf(RunEnd.NoUsage);
        Assert.Equal(0, IndexOf(RunEnd.BudgetExceeded));
        Assert.Equal(1, noUsage);
        Assert.All(new[] { RunEnd.Truncated, RunEnd.TimedOut, RunEnd.Crashed, RunEnd.NoResult, RunEnd.Error, RunEnd.Success },
            s => Assert.True(IndexOf(s) > noUsage, s));
    }

    [Fact]
    public void Wrapped_up_replaces_success_and_out_of_scope_replaces_wrapped_up()
    {
        Assert.True(IndexOf(RunEnd.WrappedUp) > IndexOf(RunEnd.Success));
        Assert.True(IndexOf(RunEnd.WrappedUp) > IndexOf(RunEnd.Error));
        Assert.True(IndexOf(RunEnd.OutOfScope) > IndexOf(RunEnd.WrappedUp));
        Assert.True(IndexOf(RunEnd.PermissionDenied) > IndexOf(RunEnd.OutOfScope));
    }

    [Theory]
    [InlineData("success", 0)]
    [InlineData("wrapped-up", 3)]
    [InlineData("budget-exceeded", 1)]
    [InlineData("no-usage", 1)]
    [InlineData("truncated", 1)]
    [InlineData("timed-out", 1)]
    [InlineData("crashed", 1)]
    [InlineData("no-result", 1)]
    [InlineData("error", 1)]
    [InlineData("out-of-scope", 1)]
    [InlineData("permission-denied", 1)]
    [InlineData("anything-else", 1)]
    public void The_exit_code_of_each_end(string status, int code) => Assert.Equal(code, RunEnd.ExitCode(status));

    [Fact]
    public void The_code_constants_are_0_1_and_3()
    {
        Assert.Equal(0, RunEnd.SuccessCode);
        Assert.Equal(1, RunEnd.FailedCode);
        Assert.Equal(3, RunEnd.WrappedUpCode);
    }

    private static int IndexOf(string status)
    {
        int index = RunEnd.Order.ToList().IndexOf(status);
        Assert.True(index >= 0, status + " is not in the order");
        return index;
    }
}
