using System.Diagnostics;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// `status --watch` on a terminal with an opencode 2 server configured (spec T4; plan P3-10), through the command with a
/// fake server and a fake terminal, its sleeps taking a few real milliseconds: an interrupt chosen with i and confirmed
/// with y reaches the session the run recorded and q ends the watch; quitting while an action is in flight and the
/// server's list hangs returns at once and cancels the call; and the end of the watch with the event stream open (as
/// it is whenever the server answers) exits 0.
/// </summary>
[Collection("launcher-process-state")]
public sealed class StatusServerWatchTests : IDisposable
{
    private readonly StatusServerRig _rig = new();

    public void Dispose() => _rig.Dispose();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task An_interrupt_chosen_and_confirmed_in_the_table_reaches_the_runs_session_and_q_endsAsync()
    {
        _rig.AddJoined();
        using FakeStatusServer server = StatusServerRig.JoinedOnly();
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
        Assert.Equal(1, terminal.Unregistered);
        Assert.Contains("interrupt joined", call.Output, StringComparison.Ordinal);
        Assert.Empty(server.Steered);
    }

    [Fact]
    public async Task Quitting_while_an_action_is_in_flight_and_the_list_hangs_returns_at_once_and_cancels_the_callAsync()
    {
        _rig.AddJoined();
        using FakeStatusServer server = StatusServerRig.JoinedOnly();
        server.Hang("/api/session?", TimeProvider.System);
        TaskCompletionSource<CancellationToken> seen = new(TaskCreationOptions.RunContinuationsAsynchronously);
        server.OnInterrupt = async (session, token) =>
        {
            _ = seen.TrySetResult(token);
            await Task.Delay(Timeout.InfiniteTimeSpan, TimeProvider.System, token);
            return session.Length > 0;
        };
        FakeStatusTerminal terminal = new() { Width = 160, Height = 30 };
        Task<StatusServerRig.Call> watch = _rig.CallAsync(_rig.SourcesOf(server), terminal, "--watch");

        await RealTime.UntilAsync(() => server.Asked.Any(a => a.StartsWith("/api/session?", StringComparison.Ordinal)), "the hung list call");
        terminal.Press('i');
        terminal.Press('y');
        CancellationToken call = await seen.Task.WaitAsync(TimeSpan.FromSeconds(15), TimeProvider.System, Token);
        Stopwatch quit = Stopwatch.StartNew();
        terminal.Press('q');
        StatusServerRig.Call result = await watch;
        quit.Stop();

        Assert.Equal(0, result.Code);
        Assert.True(quit.Elapsed < TimeSpan.FromSeconds(8), "the watch took " + quit.Elapsed.TotalSeconds.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) + " s to end");
        await RealTime.UntilAsync(() => call.IsCancellationRequested, "the action's cancellation");
    }

    [Fact]
    public async Task Quitting_with_the_event_stream_open_exits_0Async()
    {
        _rig.AddJoined();
        using FakeStatusServer server = StatusServerRig.JoinedOnly();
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
}
