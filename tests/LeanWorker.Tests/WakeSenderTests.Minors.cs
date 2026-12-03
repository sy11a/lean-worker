using System.Globalization;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The wakes pack review minors through the sender's seams: a msg-relay killed on a stop is unknown on the relay route,
/// whether or not an earlier failure was logged, and a runner's <see cref="RelayRun.KilledOnStop"/> without a stop is a
/// final unknown attempt (m3); the real runner finishes what a relay that exited 0 left in its process group (m2).
/// </summary>
public sealed partial class WakeSenderTests
{
    [Fact]
    public async Task Review_m3_a_msg_relay_killed_on_a_stop_ends_with_an_unknown_line_on_the_relay_routeAsync()
    {
        TimerClock clock = new();
        UndeliveredLog log = NewLog();
        using CancellationTokenSource stop = new();
        FakeRelay relay = new(clock, () => 0, [RelayRun.KilledOnStop, RelayRun.Exited(0)])
        {
            During = async _ => await stop.CancelAsync(),
        };
        List<string> notes = [];
        Wake wake = Sample();
        WakeSender sender = Sender(sessions: null, relay, log, clock, RelayName, retries: 3, notes: notes);

        string state = await sender.DeliverAsync(wake, stop.Token);

        Assert.Equal(UndeliveredLog.Undelivered, state);
        _ = Assert.Single(relay.Calls);
        WakeAttempt attempt = Assert.Single(sender.Attempts);
        Assert.Equal((false, WakeSender.Relay, RelayName, true, true), (attempt.Delivered, attempt.Route, attempt.Target, attempt.Final, attempt.Unknown));
        JsonObject[] lines = Parsed(log);
        Assert.Equal(2, lines.Length);
        AssertPendingLine(lines[0], wake);
        AssertUnknownStopLine(lines[1], wake);
        Assert.Contains(notes, n => n.Contains("send 1: unknown (msg-relay " + RelayName + ")", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Review_m3_a_msg_relay_killed_on_a_stop_after_a_logged_exit_2_still_ends_with_the_unknown_lineAsync()
    {
        TimerClock clock = new();
        UndeliveredLog log = NewLog();
        using CancellationTokenSource stop = new();
        int runs = 0;
        FakeRelay relay = new(clock, () => 0, [RelayRun.Exited(2), RelayRun.KilledOnStop, RelayRun.Exited(0)])
        {
            // The stop comes during the second run.
            During = async _ =>
            {
                if (++runs is not 2)
                {
                    return;
                }

                await stop.CancelAsync();
            },
        };
        Wake wake = Sample();
        WakeSender sender = Sender(sessions: null, relay, log, clock, RelayName, retries: 3);
        string state = string.Empty;

        await clock.RunAsync(async () => state = await sender.DeliverAsync(wake, stop.Token));

        Assert.Equal(UndeliveredLog.Undelivered, state);
        Assert.Equal(2, relay.Calls.Count);
        Assert.Equal(2, sender.Attempts.Count);
        Assert.Equal((false, false), (sender.Attempts[0].Final, sender.Attempts[0].Unknown));
        Assert.Equal((true, true), (sender.Attempts[1].Final, sender.Attempts[1].Unknown));
        JsonObject[] lines = Parsed(log);
        Assert.Equal(3, lines.Length);
        AssertPendingLine(lines[0], wake);
        Assert.Equal(("msg-relay exited with 2", WakeSender.Relay), (Str(lines[1], "error"), Str(lines[1], "route")));
        Assert.Null(lines[1]["unknown"]);
        // Readers keep the last line: it is the stop's, unknown.
        AssertUnknownStopLine(lines[^1], wake);
    }

    [Fact]
    public async Task Review_m3_a_killed_on_stop_answer_without_a_cancelled_token_is_a_final_unknown_attempt_not_run_againAsync()
    {
        TimerClock clock = new();
        UndeliveredLog log = NewLog();
        FakeRelay relay = new(clock, () => 0, [RelayRun.KilledOnStop, RelayRun.Exited(0)]);
        Wake wake = Sample();
        WakeSender sender = Sender(sessions: null, relay, log, clock, RelayName, retries: 3);
        string state = string.Empty;

        await clock.RunAsync(async () => state = await sender.DeliverAsync(wake, Token));

        Assert.Equal(UndeliveredLog.Undelivered, state);
        _ = Assert.Single(relay.Calls);
        Assert.Equal(TimeSpan.Zero, clock.Now);
        WakeAttempt attempt = Assert.Single(sender.Attempts);
        Assert.Equal((false, true, true), (attempt.Delivered, attempt.Final, attempt.Unknown));
        JsonObject[] lines = Parsed(log);
        Assert.Equal(2, lines.Length);
        AssertUnknownStopLine(lines[1], wake);
    }

    /// <summary>
    /// The undelivered line of a msg-relay killed on a stop (m3): the relay route and name, <c>unknown: true</c>, why.
    /// </summary>
    private static void AssertUnknownStopLine(JsonObject line, Wake wake)
    {
        Assert.Equal((wake.Id, UndeliveredLog.Undelivered, WakeSender.Relay, RelayName), (Str(line, "id"), Str(line, "state"), Str(line, "route"), Str(line, "target")));
        Assert.True(line["unknown"]?.GetValue<bool>(), line.ToJsonString());
        Assert.StartsWith("unknown: msg-relay", Str(line, "error"), StringComparison.Ordinal);
        Assert.Contains("killed when the launcher was stopped", Str(line, "error"), StringComparison.Ordinal);
    }

    /// <summary>
    /// m2, the real runner: a relay that starts <c>sleep 300 &amp;</c> and exits 0 (two seconds later, so its group was
    /// told at the start) is delivered, and what it left in its process group is finished after its normal exit. Linux
    /// only, bounded.
    /// </summary>
    [Fact]
    public async Task Review_m2_the_real_runner_finishes_the_group_a_relay_left_after_it_exited_0Async()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux() && ProcessGroup.Available, "needs Linux with setsid and /proc");
        string dir = _dirs.Create("lw-wake-relay");
        string pidFile = Path.Combine(dir, "background");
        string script = Path.Combine(dir, "msg-relay");
        // It lives past the group's read at the start (at most half a second): a relay gone before it is never grouped.
        await File.WriteAllTextAsync(script, "#!/bin/sh\nsleep 300 &\necho $! > '" + pidFile + ".tmp'\nmv '" + pidFile + ".tmp' '" + pidFile + "'\nsleep 2\nexit 0\n", Token);
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        int background = 0;
        try
        {
            RelayRun run = await new WakeRelay().RunAsync(script, ["send", "n", "--text", "t"], TimeSpan.FromSeconds(20), Token);

            Assert.Equal(RelayRun.Exited(0), run);
            Assert.True(File.Exists(pidFile), "the relay did not write its background pid");
            background = int.Parse((await File.ReadAllTextAsync(pidFile, Token)).Trim(), CultureInfo.InvariantCulture);
            Assert.True(await GoneAsync(background), "the relay's background sleep outlived its normal exit");
        }
        finally
        {
            KillLeft(background);
        }
    }

    /// <summary>
    /// Whether <paramref name="pid"/> stops running within five seconds.
    /// </summary>
    private static async Task<bool> GoneAsync(int pid)
    {
        for (int i = 0; i < 100; i++)
        {
            if (!Alive(pid))
            {
                return true;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(50), TimeProvider.System, Token);
        }

        return !Alive(pid);
    }

    /// <summary>
    /// Kills <paramref name="pid"/> when a test left it running (0: none).
    /// </summary>
    private static void KillLeft(int pid)
    {
        if (pid <= 0 || !Alive(pid))
        {
            return;
        }

        try
        {
            using System.Diagnostics.Process left = System.Diagnostics.Process.GetProcessById(pid);
            left.Kill();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Gone already.
        }
    }
}
