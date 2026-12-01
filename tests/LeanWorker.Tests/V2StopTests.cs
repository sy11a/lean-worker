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
    private Func<Task> Stopping(IStopTarget? client, Func<CancellationToken, Task>? waitEnded = null) =>
        async () => await _stop.StopAsync(client, waitEnded ?? (async token => await _ended.Task.WaitAsync(token)), "timeout", TestContext.Current.CancellationToken);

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

        await _clock.RunAsync(async () => await stop.StopAsync(client, async token => await _ended.Task.WaitAsync(token), "metering failure", TestContext.Current.CancellationToken));

        Assert.Equal(["TERM@30", "KILL@40"], client.Signals);
        Assert.NotNull(stop.StillRunning);
    }
}
