using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The spawn ladder's archive and interrupt (Q5) rows, on the <see cref="SuccessionLadderFixture"/> rig.
/// </summary>
[UnsupportedOSPlatform("windows")]
public sealed class SuccessionLadderArchiveTests : SuccessionLadderFixture
{
    // ---- archive and the interrupt (Q5) ---------------------------------------------------------------------------

    [Fact]
    public async Task An_archive_the_server_refuses_exits_2_with_no_notice_and_the_successor_keeps_workingAsync()
    {
        _server.AnswersPatch = false;

        (int exit, _, string error) = await RunAsync();

        Assert.Equal(2, exit);
        Assert.Contains("failed: archive: ", error, StringComparison.Ordinal);
        Assert.DoesNotContain("(succession-", error, StringComparison.Ordinal);
        Assert.Contains("the archive of the predecessor ses_pred was refused", error, StringComparison.Ordinal);
        Assert.Contains("the next tick retries the archive", error, StringComparison.Ordinal);
        JsonObject row = Row();
        Assert.Equal("archive", row["step"]!.GetValue<string>());
        Assert.Null(row["notice"]);
        Assert.NotNull(row["reason"]);
        Assert.False(IsArchived(PredecessorSession));
        Assert.False(IsArchived(SuccessorSession));
    }

    [Theory]
    [InlineData("KeepsUnarchived", "was not confirmed")]
    [InlineData("ReadBackFindsNothing", "was not confirmed")]
    [InlineData("ReadBackFails", "was refused")]
    public async Task An_archive_that_is_not_confirmed_by_the_read_back_exits_2Async(string effect, string reason)
    {
        _server.PatchArchive = Enum.Parse<FakeV2Server.ArchiveEffect>(effect);

        (int exit, _, string error) = await RunAsync();

        Assert.Equal(2, exit);
        Assert.Contains("failed: archive: ", error, StringComparison.Ordinal);
        Assert.Contains(reason, error, StringComparison.Ordinal);
        Assert.Equal("archive", Row()["step"]!.GetValue<string>());
        Assert.False(IsArchived(SuccessorSession));
    }

    [Fact]
    public async Task The_next_run_retries_a_failed_archive_and_finishes_the_ladderAsync()
    {
        _server.AnswersPatch = false;
        (int first, _, _) = await RunAsync();
        Assert.Equal(2, first);
        _server.AnswersPatch = true;

        (int second, string output, string error) = await RunAsync();

        Assert.Equal(0, second);
        Assert.Equal(string.Empty, error);
        Assert.Contains("succession done", output, StringComparison.Ordinal);
        Assert.True(IsArchived(PredecessorSession));
        _ = Assert.Single(_server.Creates);
        _ = Assert.Single(Steers);
        Assert.Equal("done", Row()["step"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_predecessor_already_archived_at_the_archive_step_is_done_without_a_patchAsync()
    {
        // The plugin path archived it after the steer: the ladder's end is the same, no second PATCH.
        _afterSteer = () => PredecessorSession["time"]!["archived"] = FakeV2Server.ArchivedAt;

        (int exit, string output, _) = await RunAsync();

        // The pre-post re-read ran before the steer, so the ladder is past the skip point: done, not skip.
        Assert.Equal(0, exit);
        Assert.Contains("succession done", output, StringComparison.Ordinal);
        Assert.Empty(Patches);
        Assert.Equal("done", Row()["step"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_demonstrably_running_turn_is_interrupted_after_the_confirmed_archive_Q5Async()
    {
        // The predecessor started a turn after the decision: it is active when the archive is done.
        _afterSteer = () => _active.Add(Predecessor);

        (int exit, _, string error) = await RunAsync();

        Assert.Equal(0, exit);
        Assert.Equal(string.Empty, error);
        FakeV2Server.Seen interrupt = Assert.Single(Interrupts);
        Assert.Equal($"/api/session/{Predecessor}/interrupt", interrupt.PathAndQuery);
        int patch = IndexOf(r => r.Method is "PATCH");
        int stop = IndexOf(r => r.PathAndQuery.EndsWith("/interrupt", StringComparison.Ordinal));
        Assert.True(patch >= 0 && patch < stop, $"patch {I(patch)}, interrupt {I(stop)}");
        Assert.True(IsArchived(PredecessorSession));
    }

    [Fact]
    public async Task A_failed_interrupt_is_noted_on_stderr_and_the_ladder_is_still_doneAsync()
    {
        _afterSteer = () => _active.Add(Predecessor);
        _interruptAnswer = () => Down();

        (int exit, string output, string error) = await RunAsync();

        Assert.Equal(0, exit);
        Assert.Contains("succession done", output, StringComparison.Ordinal);
        Assert.Contains("is archived and still runs a turn; the interrupt failed", error, StringComparison.Ordinal);
        Assert.Equal("done", Row()["step"]!.GetValue<string>());
    }

    [Fact]
    public async Task An_active_list_that_cannot_be_read_is_no_interrupt_and_not_a_failureAsync()
    {
        _afterSteer = () => _activeFails = true;

        (int exit, _, string error) = await RunAsync();

        Assert.Equal(0, exit);
        Assert.Equal(string.Empty, error);
        Assert.Empty(Interrupts);
        Assert.True(IsArchived(PredecessorSession));
    }

    [Fact]
    public async Task An_idle_predecessor_is_not_interruptedAsync()
    {
        (int exit, _, _) = await RunAsync();

        Assert.Equal(0, exit);
        Assert.Empty(Interrupts);
    }
}
