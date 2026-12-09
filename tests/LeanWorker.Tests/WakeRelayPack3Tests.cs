using System.Diagnostics;
using System.Runtime.Versioning;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// #318, #319 (wakes pack 3): the real runner (<see cref="WakeRelay"/>) through its test seams: a fake process table
/// (<see cref="FakeGroupTable"/>: no real group is read or signalled), the group read after the start and the wait for
/// the exit replaced. The relay itself is a real short process (<c>/bin/true</c>, or <c>/bin/sleep</c> that the runner
/// kills); every wait is bounded. m5: a fast exit first seen at the time limit or on a stop still finishes the group the
/// relay left (also when the wait saw it). m-c: a relay whose group forks on the SIGTERM still gets the SIGKILL. m4/m-d:
/// a failure after the start ends <see cref="RelayRun.Faulted"/> (on a stop <see cref="RelayRun.KilledOnStop"/>), never
/// a throw; a known group is finished under the SIGKILL rule, an unknown one is not signalled, a signal that throws
/// does not escape; the relay is killed.
/// </summary>
[UnsupportedOSPlatform("windows")]
public sealed class WakeRelayPack3Tests : IDisposable
{
    private readonly TempDirs _dirs = new();

    public void Dispose() => _dirs.Dispose();

    private const long Moment = 1000;

    private const long Early = 900;

    private const long Late = 1100;

    /// <summary>
    /// A fake group id the relay's group read answers (never a real process's: every signal goes to the fake table).
    /// </summary>
    private const int FakeGroup = 3_999_500;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static string Signal(string signal, int pgid) => signal + " " + pgid.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// Runs <paramref name="relay"/> on <paramref name="command"/> with the waits of the group's finish moved by
    /// <paramref name="clock"/> (bounded: one minute of fake time, 60 s of real time).
    /// </summary>
    private static async Task<RelayRun> RunAsync(WakeRelay relay, TimerClock clock, string command, string[] arguments, CancellationToken cancellationToken)
    {
        RelayRun run = default;
        await clock.RunAsync(async () => run = await relay.RunAsync(command, arguments, TimeSpan.FromMinutes(5), cancellationToken), TimeSpan.FromMinutes(1));
        return run;
    }

    /// <summary>
    /// #318 m5: a relay that left a member in its group (its own pid, setsid in place) and exited before its group was
    /// read (the read answers 0) has that group finished whether its exit was seen by the wait or first seen at the time
    /// limit or on a stop (the wait throws after the exit): SIGTERM to the relay's pid; the member goes on it, and the
    /// SIGKILL still follows the empty scan (#368 n1). A member started after the exit, or the moment of the exit
    /// unreadable, finishes nothing.
    /// </summary>
    [Theory]
    [InlineData("seen by the wait", Early, true)]
    [InlineData("first seen at the time limit", Early, true)]
    [InlineData("first seen at the time limit", Moment, true)]
    [InlineData("first seen on a stop", Early, true)]
    [InlineData("first seen at the time limit", Late, false)]
    [InlineData("first seen at the time limit, the moment unreadable", Early, false)]
    public async Task Issue_318_m5_a_fast_exit_finishes_the_group_the_relay_left_also_when_first_seen_at_the_time_limit_or_a_stopAsync(string how, long memberStart, bool finished)
    {
        Assert.SkipUnless(OperatingSystem.IsLinux() && ProcessGroup.Available, "needs Linux with setsid and /proc");
        TimerClock clock = new();
        FakeGroupTable table = new() { Uptime = how.EndsWith("unreadable", StringComparison.Ordinal) ? null : Moment };
        // The member goes on the SIGTERM.
        table.OnSignal = _ => table.Entries.Clear();
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        bool onStop = how.StartsWith("first seen on a stop", StringComparison.Ordinal);
        bool atLimit = how.StartsWith("first seen at the time limit", StringComparison.Ordinal);
        int relay = 0;
        WakeRelay runner = new(
            table.Host(clock),
            group: process =>
            {
                relay = process.Id;
                // What the relay left in its group (its own pid): one member, listed from now on.
                table.Entries[relay + 1] = FakeGroupTable.Proc(relay, relay, memberStart);
                return Task.FromResult(0);
            },
            wait: async (process, token) =>
            {
                // The real exit, bounded at ten seconds.
                await process.WaitForExitAsync(Token).WaitAsync(TimeSpan.FromSeconds(10), TimeProvider.System, Token);
                if (onStop)
                {
                    await stop.CancelAsync();
                }

                if (!onStop && !atLimit)
                {
                    return;
                }

                throw new OperationCanceledException(onStop ? stop.Token : token);
            });

        RelayRun run = await RunAsync(runner, clock, "/bin/true", [], stop.Token);

        Assert.Equal(RelayRun.Exited(0), run);
        string[] signals = finished ? [Signal("TERM", relay), Signal("KILL", relay)] : [];
        Assert.Equal(signals, table.Signals);
    }

    /// <summary>
    /// #318 m-c: a relay still running at its time limit, whose group (told at the start) forks on the SIGTERM (its early
    /// member exits, a member started after the SIGTERM in the group's session is left), gets the SIGKILL, then the tree
    /// kill; the run ends <see cref="RelayRun.KilledOnTimeLimit"/>.
    /// </summary>
    [Fact]
    public async Task Issue_318_m_c_a_relay_whose_group_forks_on_the_sigterm_is_killed_at_its_time_limitAsync()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux() && ProcessGroup.Available, "needs Linux with setsid and /proc");
        TimerClock clock = new();
        FakeGroupTable table = new() { Uptime = Moment };
        table.Entries[FakeGroup + 1] = FakeGroupTable.Proc(FakeGroup, FakeGroup, Early);
        table.OnSignal = signal =>
        {
            table.Entries.Clear();
            if (signal is not "TERM")
            {
                return;
            }

            table.Entries[FakeGroup + 2] = FakeGroupTable.Proc(FakeGroup, FakeGroup, Late);
        };
        int relay = 0;
        WakeRelay runner = new(
            table.Host(clock),
            group: process =>
            {
                relay = process.Id;
                return Task.FromResult(FakeGroup);
            },
            wait: (_, _) => Task.FromException(new OperationCanceledException()));
        try
        {
            RelayRun run = await RunAsync(runner, clock, "/bin/sleep", ["30"], Token);

            Assert.Equal(RelayRun.KilledOnTimeLimit, run);
            Assert.Equal([Signal("TERM", FakeGroup), Signal("KILL", FakeGroup)], table.Signals);
            Assert.True(await GoneAsync(relay), "the relay outlived its kill");
        }
        finally
        {
            KillLeft(relay);
        }
    }

    /// <summary>
    /// #319 m4, m-d: the end fails after the start (the wait throws, not a cancellation): the run ends
    /// <see cref="RelayRun.Faulted"/> (<see cref="RelayRun.KilledOnStop"/> when a stop was asked), never a throw. A group
    /// told at the start is finished under the SIGKILL rule (its early member outlives the SIGTERM: SIGTERM, SIGKILL);
    /// an unknown group (the read answered 0) is not signalled; a signal that throws does not escape. The relay is killed.
    /// </summary>
    [Theory]
    [InlineData("a known group")]
    [InlineData("an unknown group")]
    [InlineData("a signal that throws")]
    [InlineData("a stop")]
    public async Task Issue_319_m_d_a_failure_after_the_start_finishes_a_known_group_kills_the_relay_and_ends_faultedAsync(string how)
    {
        Assert.SkipUnless(OperatingSystem.IsLinux() && ProcessGroup.Available, "needs Linux with setsid and /proc");
        TimerClock clock = new();
        FakeGroupTable table = new() { Uptime = Moment };
        table.Entries[FakeGroup + 1] = FakeGroupTable.Proc(FakeGroup, FakeGroup, Early);
        // The member outlives the SIGTERM and dies on the SIGKILL.
        table.OnSignal = signal =>
        {
            if (signal is not "KILL")
            {
                return;
            }

            table.Entries.Clear();
        };
        if (how is "a signal that throws")
        {
            table.SignalFails = _ => new InvalidOperationException("the kill program failed");
        }

        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        int relay = 0;
        WakeRelay runner = new(
            table.Host(clock),
            group: process =>
            {
                relay = process.Id;
                return Task.FromResult(how is "an unknown group" ? 0 : FakeGroup);
            },
            wait: async (_, _) =>
            {
                if (how is "a stop")
                {
                    await stop.CancelAsync();
                }

                throw new InvalidOperationException("the wait failed");
            });
        try
        {
            RelayRun run = await RunAsync(runner, clock, "/bin/sleep", ["30"], stop.Token);

            Assert.Equal(how is "a stop" ? RelayRun.KilledOnStop : RelayRun.Faulted, run);
            string[] signals = how switch
            {
                "an unknown group" => [],
                "a signal that throws" => [Signal("TERM", FakeGroup)],
                _ => [Signal("TERM", FakeGroup), Signal("KILL", FakeGroup)],
            };
            Assert.Equal(signals, table.Signals);
            Assert.True(await GoneAsync(relay), "the relay outlived its kill");
        }
        finally
        {
            KillLeft(relay);
        }
    }

    /// <summary>
    /// #368 n3: a failure after the end started its own finish of the group does not finish it a second time. The member
    /// outlives every signal, so a second finish would signal again. Cases: the finish after an exit seen by the wait
    /// fails after its SIGTERM (the SIGKILL throws); the exit code cannot be read after that finish (the wait returns
    /// while the relay still runs); the kill's finish at the time limit or on a stop fails (the SIGTERM or the SIGKILL
    /// throws). The relay is killed.
    /// </summary>
    [Theory]
    [InlineData("after the exit, the sigkill throws", "/bin/true", "TERM,KILL")]
    [InlineData("after the exit, the exit code throws", "/bin/sleep", "TERM,KILL")]
    [InlineData("at the time limit, the sigterm throws", "/bin/sleep", "TERM")]
    [InlineData("at the time limit, the sigkill throws", "/bin/sleep", "TERM,KILL")]
    [InlineData("on a stop, the sigterm throws", "/bin/sleep", "TERM")]
    public async Task Issue_368_n3_a_failure_after_the_ends_own_finish_started_does_not_finish_the_group_againAsync(string how, string command, string sent)
    {
        Assert.SkipUnless(OperatingSystem.IsLinux() && ProcessGroup.Available, "needs Linux with setsid and /proc");
        TimerClock clock = new();
        FakeGroupTable table = new() { Uptime = Moment };
        table.Entries[FakeGroup + 1] = FakeGroupTable.Proc(FakeGroup, FakeGroup, Early);
        table.SignalFails = signal => how.Contains("the sig" + signal.ToLowerInvariant() + " throws", StringComparison.OrdinalIgnoreCase)
            ? new InvalidOperationException("the kill program failed")
            : null;
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        bool onStop = how.StartsWith("on a stop", StringComparison.Ordinal);
        int relay = 0;
        WakeRelay runner = new(
            table.Host(clock),
            group: process =>
            {
                relay = process.Id;
                return Task.FromResult(FakeGroup);
            },
            wait: async (process, token) =>
            {
                if (how.EndsWith("the exit code throws", StringComparison.Ordinal))
                {
                    return;
                }

                if (how.StartsWith("after the exit", StringComparison.Ordinal))
                {
                    await process.WaitForExitAsync(Token).WaitAsync(TimeSpan.FromSeconds(10), TimeProvider.System, Token);
                    return;
                }

                if (onStop)
                {
                    await stop.CancelAsync();
                }

                throw new OperationCanceledException(token);
            });
        try
        {
            RelayRun run = await RunAsync(runner, clock, command, command is "/bin/sleep" ? ["30"] : [], stop.Token);

            Assert.Equal(onStop ? RelayRun.KilledOnStop : RelayRun.Faulted, run);
            string[] signals = [.. sent.Split(',').Select(signal => Signal(signal, FakeGroup))];
            Assert.Equal(signals, table.Signals);
            Assert.True(await GoneAsync(relay), "the relay outlived its kill");
        }
        finally
        {
            KillLeft(relay);
        }
    }

    /// <summary>
    /// #368 n3, the positive: with no failure, the end's own finish of the told group runs in full, once.
    /// </summary>
    [Fact]
    public async Task Issue_368_n3_an_exit_with_no_failure_finishes_the_told_group_onceAsync()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux() && ProcessGroup.Available, "needs Linux with setsid and /proc");
        TimerClock clock = new();
        FakeGroupTable table = new() { Uptime = Moment };
        table.Entries[FakeGroup + 1] = FakeGroupTable.Proc(FakeGroup, FakeGroup, Early);
        WakeRelay runner = new(table.Host(clock), group: _ => Task.FromResult(FakeGroup), wait: null);

        RelayRun run = await RunAsync(runner, clock, "/bin/true", [], Token);

        Assert.Equal(RelayRun.Exited(0), run);
        Assert.Equal([Signal("TERM", FakeGroup), Signal("KILL", FakeGroup)], table.Signals);
    }

    /// <summary>
    /// #319 m4: the group read after the start throws: the run ends <see cref="RelayRun.Faulted"/> (no throw), no group
    /// is signalled (none was told), and the relay is killed.
    /// </summary>
    [Fact]
    public async Task Issue_319_m4_a_group_read_that_throws_after_the_start_ends_faulted_and_kills_the_relayAsync()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux() && ProcessGroup.Available, "needs Linux with setsid and /proc");
        TimerClock clock = new();
        FakeGroupTable table = new() { Uptime = Moment };
        int relay = 0;
        bool waited = false;
        WakeRelay runner = new(
            table.Host(clock),
            group: process =>
            {
                relay = process.Id;
                throw new InvalidOperationException("the group read failed");
            },
            wait: (_, _) =>
            {
                waited = true;
                return Task.CompletedTask;
            });
        try
        {
            RelayRun run = await RunAsync(runner, clock, "/bin/sleep", ["30"], Token);

            Assert.Equal(RelayRun.Faulted, run);
            Assert.False(waited);
            Assert.Empty(table.Signals);
            Assert.True(await GoneAsync(relay), "the relay outlived its kill");
        }
        finally
        {
            KillLeft(relay);
        }
    }

    /// <summary>
    /// #319 m4 end to end: the real runner whose group read fails after the start ends <see cref="RelayRun.Faulted"/>,
    /// and the sender records one final unknown attempt, runs the relay no second time (no double post) and waits for no
    /// retry. The relay is a real short process (<c>/bin/sleep</c>, killed by the runner); no group is signalled.
    /// </summary>
    [Fact]
    public async Task Issue_319_m4_the_real_runner_failing_after_the_start_is_run_once_and_recorded_unknown_by_the_senderAsync()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux() && ProcessGroup.Available, "needs Linux with setsid and /proc");
        TimerClock clock = new();
        UndeliveredLog log = new(UndeliveredLog.PathIn(_dirs.Create("lw-wake-state")));
        FakeGroupTable table = new() { Uptime = Moment };
        int runs = 0;
        WakeRelay runner = new(
            table.Host(clock),
            group: _ =>
            {
                runs++;
                throw new InvalidOperationException("the group read failed");
            },
            wait: null);
        Wake wake = Wake.For("repo/oc2", "/work/repo/.lean-worker/runs/20261206-000000-pack3", "success", 0, []);
        WakeSender sender = new(sessions: null, runner, "/bin/sleep", "track-1a", log, clock, retries: 3);
        string state = string.Empty;

        await clock.RunAsync(async () => state = await sender.DeliverAsync(wake, Token), TimeSpan.FromMinutes(5));

        Assert.Equal(UndeliveredLog.Undelivered, state);
        Assert.Equal(1, runs);
        Assert.Equal(TimeSpan.Zero, clock.Now);
        Assert.Empty(table.Signals);
        WakeAttempt attempt = Assert.Single(sender.Attempts);
        Assert.Equal((false, WakeSender.Relay, "track-1a", true, true), (attempt.Delivered, attempt.Route, attempt.Target, attempt.Final, attempt.Unknown));
        Assert.Contains("started and its end could not be followed (the runner failed)", attempt.Error, StringComparison.Ordinal);
    }

    /// <summary>
    /// Whether <paramref name="pid"/> is a running process (a zombie is not).
    /// </summary>
    private static bool Alive(int pid) =>
        pid > 0 && ProcFs.Host.Stat(pid) is { Kind: ProbeKind.Present } probe && probe.Stat.State is not ('Z' or 'X');

    /// <summary>
    /// Whether <paramref name="pid"/> stops running within five seconds (it was killed already: this only waits for the
    /// kernel to take it).
    /// </summary>
    private static async Task<bool> GoneAsync(int pid)
    {
        for (int i = 0; i < 100 && Alive(pid); i++)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(50), TimeProvider.System, Token);
        }

        return pid > 0 && !Alive(pid);
    }

    /// <summary>
    /// Kills <paramref name="pid"/> when a test left it running (0: none).
    /// </summary>
    private static void KillLeft(int pid)
    {
        if (!Alive(pid))
        {
            return;
        }

        try
        {
            using Process left = Process.GetProcessById(pid);
            left.Kill();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Gone already.
        }
    }
}
