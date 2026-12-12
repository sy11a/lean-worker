using System.Globalization;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// P3-04 (spec W5, L4; review M5): <see cref="V2Stop"/> with a fake clock (<see cref="TimerClock"/>), a fake API
/// (<see cref="FakeSessionApi"/>) and a fake run client (<see cref="FakeClient"/>): the interrupt, 30 s, SIGTERM,
/// 10 s, SIGKILL, never a SIGKILL before both; an interrupt that finds nothing running goes straight to waiting; a stop
/// that did not see the end interrupts again and records a session still busy, active or unreadable.
/// </summary>
public sealed class V2StopTests
{
    private const string Id = V2Events.Root;

    private readonly TimerClock _clock = new();
    private readonly FakeSessionApi _api;
    private readonly List<string> _log = [];
    private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly V2Stop _stop;

    public V2StopTests()
    {
        _api = new FakeSessionApi(_clock);
        _stop = new V2Stop(_api, Id, line =>
        {
            lock (_log)
            {
                _log.Add(line);
            }
        }, _clock);
    }

    /// <summary>
    /// The run client: what was sent to it and when (seconds of the fake clock); it exits on the signals named.
    /// </summary>
    private sealed class FakeClient(TimerClock clock, bool exitsOnTerm = false, bool exited = false) : IStopTarget
    {
        private readonly TaskCompletionSource _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public List<string> Signals { get; } = [];

        public Action? OnTerm { get; init; }

        public bool HasExited => exited || _exit.Task.IsCompleted;

        public void Terminate()
        {
            Signals.Add("TERM@" + clock.Now.TotalSeconds.ToString(CultureInfo.InvariantCulture));
            OnTerm?.Invoke();
            _ = exitsOnTerm && _exit.TrySetResult();
        }

        public void Kill()
        {
            Signals.Add("KILL@" + clock.Now.TotalSeconds.ToString(CultureInfo.InvariantCulture));
            _ = _exit.TrySetResult();
        }

        public async Task<int> ExitedAsync(CancellationToken cancellationToken)
        {
            await _exit.Task.WaitAsync(cancellationToken);
            return Signals.Count > 0 && Signals[^1].StartsWith("KILL", StringComparison.Ordinal) ? 137 : 143;
        }
    }

    /// <summary>
    /// The stop as the clock runs it, waiting on <paramref name="waitEnded"/> (null: the test's end).
    /// </summary>
    private Func<Task> Stopping(IStopTarget? client, Func<CancellationToken, Task>? waitEnded = null, Func<bool>? endSeenBeforeStop = null) =>
        async () => await _stop.StopAsync(client, waitEnded ?? (async token => await _ended.Task.WaitAsync(token)), "timeout", endSeenBeforeStop, TestContext.Current.CancellationToken);

    private const string InterruptLine = "stop (timeout): POST /api/session/ses_root/interrupt";
    private const string NothingRunningLine = "interrupt: nothing was running (interrupted: false); waiting for the end";
    private const string StaleLine = "the session's end was already recorded before the stop began; the stop confirms instead of trusting it";

    /// <summary>
    /// A wait that completes at once, as the follower's already-set end does (V2Client.WaitOwnEndAsync): the stale end
    /// of #339. <paramref name="waits"/> counts how often the stop asked it.
    /// </summary>
    private static Func<CancellationToken, Task> AlreadyEnded(int[] waits)
    {
        return _ =>
        {
            waits[0]++;
            return Task.CompletedTask;
        };
    }

    private string[] LogLines()
    {
        lock (_log)
        {
            return [.. _log];
        }
    }

    /// <summary>
    /// An end <paramref name="seconds"/> after the stop began.
    /// </summary>
    private Func<CancellationToken, Task> EndsAfter(int seconds) => async token => await Task.Delay(TimeSpan.FromSeconds(seconds), _clock, token);

    [Fact]
    public async Task A_session_that_never_ends_gets_the_interrupt_then_30_s_then_term_then_10_s_then_kill_then_the_confirmAsync()
    {
        FakeClient client = new(_clock);

        await _clock.RunAsync(Stopping(client));

        Assert.Equal(["interrupt ses_root@0", "interrupt ses_root@40"], _api.CallsNamed("interrupt"));
        Assert.Equal(["TERM@30", "KILL@40"], client.Signals);
        Assert.Equal("kill", _stop.Reached);
        Assert.Contains("still running", _stop.StillRunning, StringComparison.Ordinal);
        Assert.Contains("busy without idle", _stop.StillRunning, StringComparison.Ordinal);
        Assert.Contains("timeout", _stop.StillRunning, StringComparison.Ordinal);
        Assert.Equal(TimeSpan.FromSeconds(50), _clock.Now);
        Assert.Contains(_log, l => l.Contains("SIGKILL", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_session_that_ends_within_30_s_of_the_interrupt_gets_no_signalAsync()
    {
        FakeClient client = new(_clock);

        await _clock.RunAsync(Stopping(client, EndsAfter(12)));

        Assert.Empty(client.Signals);
        Assert.Equal("interrupt", _stop.Reached);
        Assert.Null(_stop.StillRunning);
        _ = Assert.Single(_api.CallsNamed("interrupt"));
        Assert.Equal(TimeSpan.FromSeconds(12), _clock.Now);
        Assert.DoesNotContain(_log, l => l.Contains("SIGKILL", StringComparison.Ordinal) || l.Contains("SIGTERM", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("false")]
    [InlineData("throws")]
    public async Task An_interrupt_that_finds_nothing_running_or_fails_goes_straight_to_waiting_for_the_endAsync(string interrupt)
    {
        _api.Interrupted = _ => interrupt is "false" ? false : throw new LaunchException("the opencode 2 server answered POST /api/session/ses_root/interrupt with HTTP 500");
        FakeClient client = new(_clock);

        await _clock.RunAsync(Stopping(client, EndsAfter(5)));

        Assert.Empty(client.Signals);
        Assert.Equal("interrupt", _stop.Reached);
        Assert.Equal(TimeSpan.FromSeconds(5), _clock.Now);
        Assert.Contains(_log, l => l.Contains(interrupt is "false" ? "nothing was running (interrupted: false); waiting for the end" : "interrupt failed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_session_that_ends_after_the_term_gets_no_killAsync()
    {
        FakeClient client = new(_clock) { OnTerm = () => _ = _ended.TrySetResult() };

        await _clock.RunAsync(Stopping(client));

        Assert.Equal(["TERM@30"], client.Signals);
        Assert.Equal("term", _stop.Reached);
        Assert.Null(_stop.StillRunning);
        _ = Assert.Single(_api.CallsNamed("interrupt"));
    }

    [Theory]
    [InlineData("busy", "it is busy without idle")]
    [InlineData("active", "it is active")]
    [InlineData("unreadable", "its state could not be read")]
    [InlineData("not running", null)]
    public async Task A_client_that_exits_on_the_term_without_the_end_gets_the_confirm_interrupt_and_a_running_session_is_recordedAsync(string session, string? running)
    {
        _api.State = session switch
        {
            "busy" => id => FakeSessionApi.Busy(id),
            "unreadable" => _ => throw new LaunchException("the opencode 2 server answered GET /api/session/ses_root with HTTP 500"),
            _ => id => FakeSessionApi.NotRunning(id),
        };
        _api.Active = _ => session is "active";
        FakeClient client = new(_clock, exitsOnTerm: true);

        await _clock.RunAsync(Stopping(client));

        Assert.Equal(["TERM@30"], client.Signals);
        Assert.Equal("term", _stop.Reached);
        Assert.Equal(["interrupt ses_root@0", "interrupt ses_root@30"], _api.CallsNamed("interrupt"));
        Assert.Equal(TimeSpan.FromSeconds(40), _clock.Now);
        if (running is null)
        {
            Assert.Null(_stop.StillRunning);
            return;
        }

        Assert.Contains(running, _stop.StillRunning, StringComparison.Ordinal);
        Assert.StartsWith("the opencode 2 session ses_root was still running after the stop (timeout; term)", _stop.StillRunning, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_confirm_records_nothing_when_the_session_ends_after_the_second_interruptAsync()
    {
        FakeClient client = new(_clock, exitsOnTerm: true);
        _api.Interrupted = id =>
        {
            _ = _api.CallsNamed("interrupt").Count > 1 && _ended.TrySetResult();
            return id is Id;
        };

        await _clock.RunAsync(Stopping(client));

        Assert.Null(_stop.StillRunning);
        Assert.Contains(_log, l => l.Contains("session ended after the second interrupt", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Without_a_client_to_signal_the_stop_interrupts_waits_and_confirms_with_no_signalAsync(bool exitedClient)
    {
        FakeClient? client = exitedClient ? new FakeClient(_clock, exited: true) : null;

        await _clock.RunAsync(Stopping(client));

        Assert.Equal(["interrupt ses_root@0", "interrupt ses_root@30"], _api.CallsNamed("interrupt"));
        Assert.Empty(client?.Signals ?? []);
        Assert.Equal("interrupt", _stop.Reached);
        Assert.Contains("busy without idle", _stop.StillRunning, StringComparison.Ordinal);
        Assert.Contains(_log, l => l.Contains("no client to signal", StringComparison.Ordinal));
        Assert.Equal(TimeSpan.FromSeconds(40), _clock.Now);
    }

    [Fact]
    public async Task A_log_that_throws_does_not_abort_the_stopAsync()
    {
        V2Stop stop = new(_api, Id, _ => throw new IOException("disk full"), _clock);
        FakeClient client = new(_clock);

        await _clock.RunAsync(async () => await stop.StopAsync(client, async token => await _ended.Task.WaitAsync(token), "metering failure", cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(["TERM@30", "KILL@40"], client.Signals);
        Assert.NotNull(stop.StillRunning);
    }

    // ---- #339: the stop reports the session ended only for an end observed after the stop began ----

    private static string StillRunningLine(string running) =>
        $"the opencode 2 session ses_root was still running after the stop (timeout; interrupt): {running}";

    [Fact]
    public async Task A_session_end_recorded_before_the_stop_is_not_trusted_a_turn_that_starts_after_it_is_still_runningAsync()
    {
        // The #339 regression: the follower's end is already in hand (the wait would complete at once), the interrupt finds
        // nothing running (the steered turn has not started), and the turn starts a moment after and runs on.
        _api.Interrupted = _ => false;
        _api.State = id => _clock.Now < TimeSpan.FromSeconds(3) ? FakeSessionApi.NotRunning(id) : FakeSessionApi.Busy(id);
        int[] waits = [0];
        FakeClient client = new(_clock);

        await _clock.RunAsync(Stopping(client, AlreadyEnded(waits), endSeenBeforeStop: () => true));

        Assert.Equal(0, waits[0]);
        Assert.Empty(client.Signals);
        Assert.Equal("interrupt", _stop.Reached);
        Assert.Equal(StillRunningLine("it is busy without idle"), _stop.StillRunning);
        Assert.Equal(["interrupt ses_root@0", "interrupt ses_root@0"], _api.CallsNamed("interrupt"));
        Assert.Equal(TimeSpan.FromSeconds(10), _clock.Now);
        Assert.Equal(
            [InterruptLine, NothingRunningLine, StaleLine, "POST /api/session/ses_root/interrupt again", NothingRunningLine, StillRunningLine("it is busy without idle")],
            LogLines());
    }

    [Theory]
    [InlineData("busy", "it is busy without idle", 10)]
    [InlineData("active", "it is active", 10)]
    [InlineData("unreadable", "its state could not be read: the opencode 2 server answered GET /api/session/ses_root with HTTP 500", 0)]
    public async Task A_stale_end_with_the_session_busy_active_or_unreadable_is_still_running_and_never_endedAsync(string session, string running, int seconds)
    {
        _api.State = session switch
        {
            "busy" => id => FakeSessionApi.Busy(id),
            "unreadable" => _ => throw new LaunchException("the opencode 2 server answered GET /api/session/ses_root with HTTP 500"),
            _ => id => FakeSessionApi.NotRunning(id),
        };
        _api.Active = _ => session is "active";
        int[] waits = [0];

        await _clock.RunAsync(Stopping(new FakeClient(_clock), AlreadyEnded(waits), endSeenBeforeStop: () => true));

        Assert.Equal(0, waits[0]);
        Assert.Equal(StillRunningLine(running), _stop.StillRunning);
        Assert.Equal(TimeSpan.FromSeconds(seconds), _clock.Now);
        Assert.DoesNotContain(LogLines(), l => l.StartsWith("session ended", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_stale_end_is_ended_only_by_a_turn_seen_running_after_the_stop_and_quiet_againAsync()
    {
        // The only end such a stop can prove came after it began: a turn seen running, then idle (here 1 s to 3 s).
        _api.State = id => _clock.Now >= TimeSpan.FromSeconds(1) && _clock.Now < TimeSpan.FromSeconds(3) ? FakeSessionApi.Busy(id) : FakeSessionApi.NotRunning(id);
        int[] waits = [0];

        await _clock.RunAsync(Stopping(new FakeClient(_clock), AlreadyEnded(waits), endSeenBeforeStop: () => true));

        Assert.Equal(0, waits[0]);
        Assert.Null(_stop.StillRunning);
        Assert.Equal("interrupt", _stop.Reached);
        Assert.Equal(TimeSpan.FromSeconds(3), _clock.Now);
        Assert.Equal(["interrupt ses_root@0", "interrupt ses_root@0"], _api.CallsNamed("interrupt"));
        Assert.Contains(_log, l => l == StaleLine);
        Assert.Equal("session ended after the second interrupt", LogLines()[^1]);
    }

    [Fact]
    public async Task A_stale_end_with_the_session_quiet_the_whole_confirm_is_not_called_ended_the_read_decidesAsync()
    {
        _api.State = id => FakeSessionApi.NotRunning(id);
        int[] waits = [0];

        await _clock.RunAsync(Stopping(new FakeClient(_clock), AlreadyEnded(waits), endSeenBeforeStop: () => true));

        Assert.Equal(0, waits[0]);
        Assert.Null(_stop.StillRunning);
        Assert.Equal(TimeSpan.FromSeconds(10), _clock.Now);
        Assert.DoesNotContain(LogLines(), l => l.StartsWith("session ended", StringComparison.Ordinal));
        Assert.Equal("the session is not running any more", LogLines()[^1]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_end_that_comes_after_the_stop_began_ends_the_stop_as_before_and_the_mark_is_read_only_onceAsync(bool withMark)
    {
        // A turn is running when the stop begins and the interrupt ends it: no state read, the one wait, the same log.
        int marks = 0;
        Func<bool>? mark = withMark ? () => ++marks > 1 : null;
        FakeClient client = new(_clock);

        await _clock.RunAsync(Stopping(client, EndsAfter(5), mark));

        Assert.Equal(withMark ? 1 : 0, marks);
        Assert.Empty(client.Signals);
        Assert.Equal("interrupt", _stop.Reached);
        Assert.Null(_stop.StillRunning);
        Assert.Equal(TimeSpan.FromSeconds(5), _clock.Now);
        Assert.Equal(["interrupt ses_root@0"], _api.CallsNamed("interrupt"));
        Assert.Empty(_api.CallsNamed("state"));
        Assert.Empty(_api.CallsNamed("active"));
        Assert.Equal([InterruptLine, "interrupt: interrupted", "session ended after the interrupt"], LogLines());
    }

    [Theory]
    [InlineData("no client")]
    [InlineData("term then end")]
    [InlineData("kill")]
    public async Task The_confirm_paths_are_unchanged_when_no_end_was_seen_before_the_stopAsync(string path)
    {
        // The three paths of the confirm, each with the mark saying no end was recorded: the existing rows' behaviour.
        FakeClient? client = path is "no client" ? null : new FakeClient(_clock) { OnTerm = path is "term then end" ? () => _ = _ended.TrySetResult() : null };

        await _clock.RunAsync(Stopping(client, endSeenBeforeStop: () => false));

        switch (path)
        {
            case "no client":
                {
                    Assert.Equal(["interrupt ses_root@0", "interrupt ses_root@30"], _api.CallsNamed("interrupt"));
                    Assert.Equal("interrupt", _stop.Reached);
                    Assert.Equal(StillRunningLine("it is busy without idle"), _stop.StillRunning);
                    Assert.Contains(_log, l => l.Contains("no client to signal", StringComparison.Ordinal));
                    Assert.Equal(TimeSpan.FromSeconds(40), _clock.Now);
                    break;
                }

            case "term then end":
                {
                    Assert.Equal(["interrupt ses_root@0"], _api.CallsNamed("interrupt"));
                    Assert.Equal("term", _stop.Reached);
                    Assert.Null(_stop.StillRunning);
                    Assert.Contains(_log, l => l is "session ended after the SIGTERM");
                    Assert.Equal(TimeSpan.FromSeconds(30), _clock.Now);
                    break;
                }

            default:
                {
                    Assert.Equal(["interrupt ses_root@0", "interrupt ses_root@40"], _api.CallsNamed("interrupt"));
                    Assert.Equal("kill", _stop.Reached);
                    Assert.Equal(StillRunningLine("it is busy without idle").Replace("; interrupt)", "; kill)", StringComparison.Ordinal), _stop.StillRunning);
                    Assert.Contains(_log, l => l.Contains("SIGKILL", StringComparison.Ordinal));
                    Assert.Equal(TimeSpan.FromSeconds(50), _clock.Now);
                    break;
                }
        }

        Assert.DoesNotContain(LogLines(), l => l == StaleLine);
    }
}
