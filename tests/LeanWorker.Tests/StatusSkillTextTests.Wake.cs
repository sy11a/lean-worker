using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The skill text of P3-09 (spec K6): SKILL.md's "Runs in flight" tells an orchestrator on opencode 2 to launch, end
/// its turn and be woken, names what the wake carries and where it goes, keeps <c>status --wait</c> for scripts, and
/// names where an undelivered wake is kept and how status.json shows it.
/// </summary>
public sealed partial class StatusSkillTextTests
{
    [Fact]
    public void K6_runs_in_flight_says_launch_end_the_turn_and_be_woken_on_opencode_2()
    {
        string section = OneLine(RunsInFlight(Skill()));

        Assert.Contains("**opencode 2 runs: launch, end the turn, be woken.**", section, StringComparison.Ordinal);
        Assert.Contains("one message with the verdict, the exit code, the report path and the refused actions", section, StringComparison.Ordinal);
        Assert.Contains("The track's opencode 2 orchestrator session gets it as a turn of its own (its successor, after a reload)", section, StringComparison.Ordinal);
        Assert.Contains("with no such session it goes through msg-relay to the relay name the launch recorded", section, StringComparison.Ordinal);
        Assert.Contains("So launch the run with its owner track, end your turn, and act when the wake comes.", section, StringComparison.Ordinal);
    }

    [Fact]
    public void K6_the_waiter_is_for_scripts_and_an_undelivered_wake_is_named_with_its_file_and_status_value()
    {
        string section = OneLine(RunsInFlight(Skill()));

        Assert.Contains("Do not wait inside a turn for an opencode 2 run: the waiter below is for scripts.", section, StringComparison.Ordinal);
        int wake = section.IndexOf("launch, end the turn, be woken", StringComparison.Ordinal);
        int waiter = section.IndexOf("status --wait", StringComparison.Ordinal);
        Assert.True(wake >= 0 && waiter > wake, "the waiter is not described below the wake bullet");
        Assert.Contains("`<state>/" + UndeliveredLog.FolderName + "/" + UndeliveredLog.FileName + "`", section, StringComparison.Ordinal);
        Assert.Contains("`wake: " + UndeliveredLog.Undelivered + "`", section, StringComparison.Ordinal);
    }
}
