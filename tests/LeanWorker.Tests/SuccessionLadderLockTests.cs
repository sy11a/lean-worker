using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The succession lock spanning the whole spawn ladder (design §3.3), on the <see cref="SuccessionLadderFixture"/> rig.
/// </summary>
[UnsupportedOSPlatform("windows")]
public sealed class SuccessionLadderLockTests : SuccessionLadderFixture
{
    // ---- the lock spans the ladder --------------------------------------------------------------------------------

    private static async Task<FileStream> HoldAsync(string path)
    {
        FileStream stream = await HeldFile.OpenAsync(path, TimeProvider.System, TimeSpan.FromSeconds(1), "the lock", " (test)", CancellationToken.None);
        return stream;
    }

    [Fact]
    public async Task A_held_succession_lock_refuses_the_whole_ladder_before_any_writeAsync()
    {
        _ = Directory.CreateDirectory(Path.GetDirectoryName(LockPath)!);
        await using FileStream held = await HoldAsync(LockPath);

        (int exit, _, string error) = await RunAsync();

        Assert.Equal(2, exit);
        Assert.Contains("the succession lock of track repo/main", error, StringComparison.Ordinal);
        Assert.Empty(_server.Creates);
        Assert.Empty(Steers);
        Assert.Empty(Patches);
        Assert.False(File.Exists(RowPath));
        Assert.False(File.Exists(AgentPath));
    }

    [Fact]
    public async Task A_second_verb_during_the_ladder_is_refused_for_the_lock_and_does_no_writeAsync()
    {
        TaskCompletionSource reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _steerScript = async _ =>
        {
            Assert.True(reached.TrySetResult());
            await release.Task.WaitAsync(TimeSpan.FromSeconds(30), TimeProvider.System, CancellationToken.None);
            return null;
        };
        Task<(int Exit, string Output, string Error)> first = RunAsync();
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(30), TimeProvider.System, TestContext.Current.CancellationToken);

        // The first verb is mid-ladder (the create is done, the steer is held): the lock is still its own.
        (int exit, string output, string error) = await RunWithAsync(new ScaledClock());

        Assert.Equal(2, exit);
        Assert.Equal(string.Empty, output);
        Assert.Contains("the succession lock of track repo/main", error, StringComparison.Ordinal);
        Assert.Contains("another tick or verb holds it", error, StringComparison.Ordinal);
        _ = Assert.Single(_server.Creates);
        _ = Assert.Single(Steers);
        Assert.Empty(Patches);

        release.SetResult();
        (int firstExit, _, string firstError) = await first;
        Assert.Equal(0, firstExit);
        Assert.Equal(string.Empty, firstError);
        _ = Assert.Single(_server.Creates);
        _ = Assert.Single(Patches);
    }

    [Fact]
    public async Task A_second_verb_that_waits_for_the_lock_runs_after_the_ladder_and_acts_on_nothing_newAsync()
    {
        TaskCompletionSource reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _steerScript = async _ =>
        {
            Assert.True(reached.TrySetResult());
            await release.Task.WaitAsync(TimeSpan.FromSeconds(30), TimeProvider.System, CancellationToken.None);
            return null;
        };
        Task<(int Exit, string Output, string Error)> first = RunAsync();
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(30), TimeProvider.System, TestContext.Current.CancellationToken);

        // The real clock: the lock wait is the design's 5 s, and the first verb finishes within it.
        Task<(int Exit, string Output, string Error)> second = RunWithAsync(TimeProvider.System, "--json");
        await Task.Delay(TimeSpan.FromMilliseconds(300), TimeProvider.System, TestContext.Current.CancellationToken);
        Assert.False(second.IsCompleted, "the second verb ran while the ladder held the lock");
        release.SetResult();

        Assert.Equal(0, (await first).Exit);
        (int exit, string output, string error) = await second;
        Assert.Equal(string.Empty, error);
        Assert.NotEqual("spawn", JsonNode.Parse(output)!["decision"]!.GetValue<string>(), StringComparer.Ordinal);
        Assert.Equal(0, exit);
        _ = Assert.Single(_server.Creates);
        _ = Assert.Single(Steers);
        _ = Assert.Single(Patches);
    }

    [Fact]
    public async Task The_lock_is_free_after_a_done_ladder_and_after_a_failed_oneAsync()
    {
        (int done, _, _) = await RunAsync();
        Assert.Equal(0, done);
        await using (FileStream again = await HoldAsync(LockPath))
        {
            Assert.NotNull(again);
        }

        _server.AnswersPatch = false;
        _server.Sessions.Clear();
        _messages.Clear();
        SeedPredecessor();
        (int failed, _, _) = await RunAsync();
        Assert.Equal(2, failed);
        await using FileStream afterFailure = await HoldAsync(LockPath);
        Assert.NotNull(afterFailure);
    }

    [Fact]
    public async Task The_lock_is_free_after_a_ladder_that_ended_in_an_exceptionAsync()
    {
        // An exception out of a ladder step (here the server seam throwing): the lock is released all the same.
        _createScript = (_, _) => throw new InvalidOperationException("the server seam threw");

        (int exit, _, _) = await RunAsync();

        Assert.NotEqual(0, exit);
        await using FileStream held = await HoldAsync(LockPath);
        Assert.NotNull(held);
    }
}
