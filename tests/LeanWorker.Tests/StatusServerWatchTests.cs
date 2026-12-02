using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// `status --watch` on a terminal with an opencode 2 server configured (spec T4; plan P3-10), through the command with a
/// fake server and a fake terminal, its sleeps taking a few real milliseconds: an interrupt chosen with i and confirmed
/// with y reaches the session the run recorded (its metadata.run the run's id) and q ends the watch; q while an action
/// is in flight (the server's list hanging) waits for its answer, says so in the footer, and prints the answer, or
/// "outcome unknown" when a second q or the end of the wait (CallWait on the watch's clock) abandons it, after the
/// terminal is restored (M3); the end of the watch with the event stream open (as it is whenever the server answers)
/// exits 0; and an open wake without a server draws the one table with its mark (M4).
/// </summary>
[Collection("launcher-process-state")]
public sealed class StatusServerWatchTests : IAsyncDisposable
{
    private readonly StatusServerRig _rig = new();

    public async ValueTask DisposeAsync() => await _rig.DisposeAsync();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task An_interrupt_chosen_and_confirmed_in_the_table_reaches_the_runs_session_and_q_endsAsync()
    {
        using FakeStatusServer server = StatusServerRig.JoinedOnly(_rig.AddJoined());
        FakeStatusTerminal terminal = new() { Width = 160, Height = 30 };
        Task<StatusServerRig.Call> watch = _rig.CallAsync(_rig.SourcesOf(server), terminal, "--watch");

        // The one row is the run "joined": its recorded session is the target.
        await RealTime.UntilAsync(() => server.Asked.Contains("/api/session/active", StringComparer.Ordinal), "the first snapshot");
        terminal.Press('i');
        terminal.Press('y');
        await RealTime.UntilAsync(() => server.Interrupted.Length > 0, "the interrupt");
        terminal.Press('q');
        StatusServerRig.Call call = await watch;

        Assert.Equal(0, call.Code);
        Assert.Equal(["ses_w"], server.Interrupted, StringComparer.Ordinal);
        // M2: the target was read again right before the call.
        Assert.Contains("/api/session/ses_w", server.Asked, StringComparer.Ordinal);
        Assert.Equal(1, terminal.Unregistered);
        Assert.Contains("interrupt joined", call.Output, StringComparison.Ordinal);
        Assert.Empty(server.Steered);
    }

    [Theory]
    [InlineData("the answer")]
    [InlineData("q again")]
    [InlineData("the wait is over")]
    public async Task Quit_with_an_action_in_flight_waits_for_its_answer_and_prints_it_after_the_terminal_is_restoredAsync(string end)
    {
        using FakeStatusServer server = StatusServerRig.JoinedOnly(_rig.AddJoined());
        server.Hang("/api/session?", TimeProvider.System);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<CancellationToken> seen = new(TaskCreationOptions.RunContinuationsAsynchronously);
        server.OnInterrupt = async (session, token) =>
        {
            _ = seen.TrySetResult(token);
            await release.Task.WaitAsync(token);
            return session.Length > 0;
        };
        FakeStatusTerminal terminal = new() { Width = 160, Height = 30 };
        Task<StatusServerRig.Call> watch = _rig.CallAsync(_rig.SourcesOf(server), terminal, "--watch");

        await RealTime.UntilAsync(() => server.Asked.Any(a => a.StartsWith("/api/session?", StringComparison.Ordinal)), "the hung list call");
        terminal.Press('i');
        terminal.Press('y');
        _ = await seen.Task.WaitAsync(TimeSpan.FromSeconds(15), TimeProvider.System, Token);
        terminal.Press('q');
        await RealTime.UntilAsync(() => terminal.KeysRead is 3, "the q read");
        // The watch waits for the action's answer: a few draws later it is still on.
        await Task.Delay(TimeSpan.FromMilliseconds(300), TimeProvider.System, Token);
        bool endedAtQ = watch.IsCompleted;
        if (end is "the answer")
        {
            release.SetResult();
        }
        else if (end is "q again")
        {
            terminal.Press('q');
        }
        else
        {
            _rig.Idx.Clock.Advance(WatchActions.CallWait);
        }

        StatusServerRig.Call result = await watch;

        Assert.False(endedAtQ, "q ended the watch with the action in flight");
        Assert.Equal(0, result.Code);
        Assert.Contains("quitting: waiting up to 20 s for the answer of the action in flight; q again to abandon it", result.Output, StringComparison.Ordinal);
        int restored = result.Output.LastIndexOf(StatusWatch.Leave, StringComparison.Ordinal);
        Assert.True(restored >= 0, "the terminal was not restored");
        string after = result.Output[(restored + StatusWatch.Leave.Length)..];
        string expected = end is "the answer" ? "lean-worker status: interrupted joined" : "lean-worker status: outcome unknown";
        Assert.StartsWith(expected, after, StringComparison.Ordinal);
        Assert.DoesNotContain("\u001b", after, StringComparison.Ordinal);
        Assert.Equal(["ses_w"], server.Interrupted, StringComparer.Ordinal);
    }

    [Fact]
    public async Task Quitting_with_the_event_stream_open_exits_0Async()
    {
        using FakeStatusServer server = StatusServerRig.JoinedOnly(_rig.AddJoined());
        int opened = 0;
        server.Events = token =>
        {
            _ = Interlocked.Increment(ref opened);
            return StatusWatchFeedTests.HangingEventsAsync(token);
        };
        FakeStatusTerminal terminal = new() { Width = 160, Height = 30 };
        Task<StatusServerRig.Call> watch = _rig.CallAsync(_rig.SourcesOf(server), terminal, "--watch");

        await RealTime.UntilAsync(() => Volatile.Read(ref opened) > 0 && server.Asked.Contains("/api/session/active", StringComparer.Ordinal), "the open stream and a snapshot");
        terminal.Press('q');
        int code = -1;
        OperationCanceledException? thrown = null;
        try
        {
            code = (await watch).Code;
        }
        catch (OperationCanceledException ex)
        {
            thrown = ex;
        }

        Assert.Null(thrown);
        Assert.Equal(0, code);
    }

    [Fact]
    public async Task An_open_wake_without_a_server_draws_the_one_table_with_its_markAsync()
    {
        string joined = _rig.AddJoined();
        string log = UndeliveredLog.PathIn(_rig.Idx.State);
        _ = Directory.CreateDirectory(Path.GetDirectoryName(log)!);
        await File.WriteAllTextAsync(log, StatusMergeTests.WakeLine(joined, "undelivered") + "\n", Token);
        FakeStatusTerminal terminal = new() { Width = 200, Height = 30 };

        Task<StatusServerRig.Call> watch = _rig.CallAsync(new StatusSources(connect: null, _rig.Idx.State, configProblem: null), terminal, "--watch", "--all");
        // The first frame may come before the feed's file loop read the wake log; its next frames carry the mark (the
        // loop reads at once, the watch's interval is 50 ms here).
        await Task.Delay(TimeSpan.FromSeconds(1), TimeProvider.System, Token);
        terminal.Press('q');
        StatusServerRig.Call call = await watch;

        Assert.Equal(0, call.Code);
        Assert.Contains("TRACK", call.Output, StringComparison.Ordinal);
        Assert.Contains(StatusMerge.WakeMark, call.Output, StringComparison.Ordinal);
    }
}
