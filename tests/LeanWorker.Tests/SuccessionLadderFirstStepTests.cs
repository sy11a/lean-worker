using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The spawn ladder's liveness rows (design §3.4): the first step's wait, miss, failure and the second consecutive
/// miss's needs-attention, on the <see cref="SuccessionLadderFixture"/> rig.
/// </summary>
[UnsupportedOSPlatform("windows")]
public sealed class SuccessionLadderFirstStepTests : SuccessionLadderFixture
{
    // ---- liveness (the first step) --------------------------------------------------------------------------------

    [Fact]
    public async Task No_finished_step_within_the_bound_exits_2_with_the_first_step_notice_and_archives_nothingAsync()
    {
        _firstStep = [];

        (int exit, _, string error) = await RunAsync();

        Assert.Equal(2, exit);
        Assert.Contains("failed: liveness (succession-first-step): ", error, StringComparison.Ordinal);
        Assert.Contains("took no finished step within 10 minutes", error, StringComparison.Ordinal);
        Assert.DoesNotContain("needs-attention", error, StringComparison.Ordinal);
        Assert.Empty(Patches);
        Assert.False(IsArchived(PredecessorSession));
        Assert.False(IsArchived(SuccessorSession));
        JsonObject row = Row();
        Assert.Equal("liveness", row["step"]!.GetValue<string>());
        Assert.Equal("succession-first-step", row["notice"]!.GetValue<string>());
        Assert.Null(row["needsAttention"]);
    }

    [Fact]
    public async Task A_second_consecutive_first_step_miss_raises_needs_attentionAsync()
    {
        _firstStep = [];
        (int first, _, string firstError) = await RunAsync();
        Assert.Equal(2, first);
        Assert.Null(Row()["needsAttention"]);
        Assert.DoesNotContain("needs-attention", firstError, StringComparison.Ordinal);

        (int second, _, string secondError) = await RunAsync();

        Assert.Equal(2, second);
        Assert.Contains("needs-attention", secondError, StringComparison.Ordinal);
        JsonObject row = Row();
        Assert.True(row["needsAttention"]!.GetValue<bool>());
        Assert.Equal("succession-first-step", row["notice"]!.GetValue<string>());
        Assert.Equal(_successor, row["successor"]!.GetValue<string>());
        // The resume re-posted nothing: the prompt of the first run is listed.
        _ = Assert.Single(Steers);
        _ = Assert.Single(_server.Creates);
        Assert.False(IsArchived(PredecessorSession));
    }

    [Fact]
    public async Task A_first_step_that_arrives_after_a_miss_finishes_the_ladder_without_needs_attentionAsync()
    {
        _firstStep = [];
        (int first, _, _) = await RunAsync();
        Assert.Equal(2, first);
        _messages[_successor].Add(FinishedStep("msg_late"));

        (int second, string output, string error) = await RunAsync();

        Assert.Equal(0, second);
        Assert.Equal(string.Empty, error);
        Assert.Contains("succession done", output, StringComparison.Ordinal);
        JsonObject row = Row();
        Assert.Equal("done", row["step"]!.GetValue<string>());
        Assert.Null(row["needsAttention"]);
        Assert.Null(row["notice"]);
        Assert.True(IsArchived(PredecessorSession));
    }

    [Theory]
    [InlineData("error-finish")]
    [InlineData("error-key")]
    public async Task A_finished_step_that_failed_is_decided_at_once_without_waiting_the_bound_outAsync(string shape)
    {
        _firstStep = [shape is "error-finish" ? FailedStep("msg_bad") : Obj("""{"type":"assistant","id":"msg_bad","finish":"stop","error":{"name":"boom"}}""")];

        (int exit, _, string error) = await RunAsync();

        Assert.Equal(2, exit);
        Assert.Contains("failed: liveness (succession-first-step): ", error, StringComparison.Ordinal);
        Assert.Contains("first step failed", error, StringComparison.Ordinal);
        Assert.Empty(Patches);
        // One read of the successor's messages for the steer step, one poll: it did not wait the bound out.
        Assert.False(_server.Requests.Where(r => r.PathAndQuery.StartsWith($"/api/session/{_successor}/message", StringComparison.Ordinal)).Skip(3).Any());
    }

    [Fact]
    public async Task A_failed_idle_before_any_finished_step_is_decided_at_onceAsync()
    {
        _firstStep = [FailedIdle()];

        (int exit, _, string error) = await RunAsync();

        Assert.Equal(2, exit);
        Assert.Contains("first execution failed before a finished step", error, StringComparison.Ordinal);
        Assert.Equal("succession-first-step", Row()["notice"]!.GetValue<string>());
        Assert.Empty(Patches);
    }

    [Fact]
    public async Task A_failed_idle_after_a_finished_step_does_not_undo_the_first_stepAsync()
    {
        _firstStep = [FinishedStep("msg_first"), FailedIdle()];

        (int exit, _, _) = await RunAsync();

        Assert.Equal(0, exit);
        Assert.True(IsArchived(PredecessorSession));
    }

    [Fact]
    public async Task A_step_before_the_prompt_is_not_the_first_stepAsync()
    {
        // A finished step listed ahead of the prompt (the create's own) does not count: only one after the prompt does.
        _messages[_successor] = [FinishedStep("msg_before")];
        _firstStep = [];

        (int exit, _, string error) = await RunAsync();

        Assert.Equal(2, exit);
        Assert.Contains("took no finished step", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Messages_that_cannot_be_re_read_fail_with_the_bound_not_at_onceAsync()
    {
        _messagesFail = id => _steerAccepted && id == _successor;

        (int exit, _, string error) = await RunAsync();

        Assert.Equal(2, exit);
        Assert.Contains("failed: liveness (succession-first-step): ", error, StringComparison.Ordinal);
        Assert.Contains("messages could not be re-read", error, StringComparison.Ordinal);
        Assert.True(_server.Requests.Where(r => r.PathAndQuery.StartsWith($"/api/session/{_successor}/message", StringComparison.Ordinal)).Skip(3).Any());
        Assert.Empty(Patches);
    }
}
