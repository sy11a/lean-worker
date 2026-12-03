using System.Globalization;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The wakes pack (#255, #256, #258, #260) through the sender's seams: a post answered 200 on a session found archived
/// when read again is undelivered and never sent again, a re-read that fails keeps the delivery with a note (#255); a
/// msg-relay killed on its time limit is final and unknown, and the real runner kills its whole process group (#256);
/// the delivered line is tried again for up to 30 s, else noted, and the reader reconciles a wake whose status.json says
/// delivered (#258); a track whose orchestrator is archived only takes the opencode route, and a listing cut short falls
/// back to msg-relay with one note and is not listed again (#260).
/// </summary>
public sealed partial class WakeSenderTests
{
    [Fact]
    public async Task Issue_255_a_200_on_a_session_archived_when_read_again_is_undelivered_with_its_reason_and_not_sent_againAsync()
    {
        TimerClock clock = new();
        UndeliveredLog log = NewLog();
        FakeSessions sessions = new();
        sessions.Sessions.Add(Orchestrator("ses_a", 1));
        // The succession archives ses_a (and lists ses_b) between the read before the post and the read after it.
        sessions.OnSteer = id =>
        {
            sessions.Archive(id);
            sessions.Sessions.Add(Orchestrator("ses_b", 2));
            return null;
        };
        FakeRelay relay = new(clock, () => 0);
        List<string> notes = [];
        Wake wake = Sample();
        WakeSender sender = Sender(sessions, relay, log, clock, RelayName, retries: 3, notes: notes);
        string state = string.Empty;

        await clock.RunAsync(async () => state = await sender.DeliverAsync(wake, Token));

        Assert.Equal(UndeliveredLog.Undelivered, state);
        _ = Assert.Single(sessions.Posts);
        Assert.Equal(["list", "get ses_a", "post ses_a", "get ses_a"], sessions.Calls);
        Assert.Empty(relay.Calls);
        Assert.Equal(TimeSpan.Zero, clock.Now);
        WakeAttempt attempt = Assert.Single(sender.Attempts);
        Assert.Equal((false, WakeSender.Opencode, "ses_a", true, false), (attempt.Delivered, attempt.Route, attempt.Target, attempt.Final, attempt.Unknown));
        Assert.StartsWith(WakeSender.ArchivedAfterReason, attempt.Error, StringComparison.Ordinal);
        JsonObject[] lines = Parsed(log);
        Assert.Equal(2, lines.Length);
        AssertPendingLine(lines[0], wake);
        Assert.Equal((UndeliveredLog.Undelivered, WakeSender.Opencode, "ses_a"), (Str(lines[1], "state"), Str(lines[1], "route"), Str(lines[1], "target")));
        Assert.StartsWith("archived after the post", Str(lines[1], "error"), StringComparison.Ordinal);
        Assert.Contains(notes, n => n.Contains("send 1: failed (opencode ses_a): archived after the post", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Issue_255_a_re_read_that_fails_after_the_200_keeps_the_delivery_and_notes_archived_after_unknownAsync()
    {
        TimerClock clock = new();
        UndeliveredLog log = NewLog();
        FakeSessions sessions = new();
        sessions.Sessions.Add(Orchestrator("ses_o", 1));
        int gets = 0;
        sessions.OnGet = _ =>
        {
            if (++gets is not 2)
            {
                return;
            }

            throw new LaunchException("GET /api/session/ses_o answered 500") { HttpStatus = 500 };
        };
        List<string> notes = [];
        Wake wake = Sample();
        WakeSender sender = Sender(sessions, new FakeRelay(clock, () => 0), log, clock, RelayName, notes: notes);
        string state = string.Empty;

        await clock.RunAsync(async () => state = await sender.DeliverAsync(wake, Token));

        Assert.Equal(UndeliveredLog.Delivered, state);
        _ = Assert.Single(sessions.Posts);
        Assert.Equal(2, gets);
        WakeAttempt attempt = Assert.Single(sender.Attempts);
        Assert.True(attempt.Delivered);
        Assert.StartsWith("archived_after: unknown", attempt.Detail, StringComparison.Ordinal);
        Assert.Contains(notes, n => n.Contains("send 1: delivered (opencode ses_o); archived_after: unknown", StringComparison.Ordinal));
        AssertDeliveredLine(Parsed(log)[^1], wake, WakeSender.Opencode, "ses_o", attempt: 1);
    }

    [Fact]
    public async Task Issue_256_a_msg_relay_killed_on_its_time_limit_is_undelivered_unknown_and_not_run_againAsync()
    {
        TimerClock clock = new();
        UndeliveredLog log = NewLog();
        FakeRelay relay = new(clock, () => 0, [RelayRun.KilledOnTimeLimit, RelayRun.Exited(0)]);
        List<string> notes = [];
        Wake wake = Sample();
        WakeSender sender = Sender(sessions: null, relay, log, clock, RelayName, retries: 3, notes: notes);
        string state = string.Empty;

        await clock.RunAsync(async () => state = await sender.DeliverAsync(wake, Token));

        Assert.Equal(UndeliveredLog.Undelivered, state);
        _ = Assert.Single(relay.Calls);
        Assert.Equal(TimeSpan.Zero, clock.Now);
        WakeAttempt attempt = Assert.Single(sender.Attempts);
        Assert.Equal((false, true, true), (attempt.Delivered, attempt.Final, attempt.Unknown));
        JsonObject[] lines = Parsed(log);
        Assert.Equal(2, lines.Length);
        AssertPendingLine(lines[0], wake);
        Assert.Null(lines[0]["unknown"]);
        Assert.Equal((UndeliveredLog.Undelivered, WakeSender.Relay, RelayName), (Str(lines[1], "state"), Str(lines[1], "route"), Str(lines[1], "target")));
        Assert.True(lines[1]["unknown"]!.GetValue<bool>());
        Assert.StartsWith("unknown: msg-relay", Str(lines[1], "error"), StringComparison.Ordinal);
        Assert.Contains(notes, n => n.Contains("send 1: unknown (msg-relay " + RelayName + ")", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Issue_256_a_msg_relay_that_exits_non_zero_is_still_run_again_and_its_line_is_not_unknownAsync()
    {
        TimerClock clock = new();
        UndeliveredLog log = NewLog();
        FakeRelay relay = new(clock, () => 0, 2, 0);
        Wake wake = Sample();
        WakeSender sender = Sender(sessions: null, relay, log, clock, RelayName, retries: 3);
        string state = string.Empty;

        await clock.RunAsync(async () => state = await sender.DeliverAsync(wake, Token));

        Assert.Equal(UndeliveredLog.Delivered, state);
        Assert.Equal(2, relay.Calls.Count);
        Assert.All(sender.Attempts, a => Assert.False(a.Unknown));
        Assert.All(Parsed(log), l => Assert.Null(l["unknown"]));
    }

    /// <summary>
    /// #256, the real runner: the relay leaves a grandchild in its process group whose parent already exited (so it is
    /// not in the relay's process tree); the kill at the time limit ends it with the group. Linux only, bounded.
    /// </summary>
    [Fact]
    public async Task Issue_256_the_real_runner_kills_the_relays_whole_process_group_on_its_time_limitAsync()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux() && ProcessGroup.Available, "needs Linux with setsid and /proc");
        string dir = _dirs.Create("lw-wake-relay");
        string pidFile = Path.Combine(dir, "grandchild");
        string script = Path.Combine(dir, "msg-relay");
        await File.WriteAllTextAsync(script, "#!/bin/sh\n( sleep 300 & echo $! > '" + pidFile + ".tmp'; mv '" + pidFile + ".tmp' '" + pidFile + "' )\nsleep 30\n", Token);
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        int grandchild = 0;
        try
        {
            RelayRun run = await new WakeRelay().RunAsync(script, ["send", "n", "--text", "t"], TimeSpan.FromSeconds(2), Token);

            Assert.Equal(RelayRun.KilledOnTimeLimit, run);
            Assert.True(File.Exists(pidFile), "the relay did not start its grandchild in time");
            grandchild = int.Parse((await File.ReadAllTextAsync(pidFile, Token)).Trim(), CultureInfo.InvariantCulture);
            bool gone = false;
            for (int i = 0; i < 100 && !gone; i++)
            {
                gone = !Alive(grandchild);
                if (!gone)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(50), TimeProvider.System, Token);
                }
            }

            Assert.True(gone, "the relay's grandchild outlived the kill of its group");
        }
        finally
        {
            if (grandchild > 0 && Alive(grandchild))
            {
                try
                {
                    using System.Diagnostics.Process left = System.Diagnostics.Process.GetProcessById(grandchild);
                    left.Kill();
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    // Gone already.
                }
            }
        }
    }

    /// <summary>
    /// Whether <paramref name="pid"/> is still a running process (a zombie waiting to be reaped is not).
    /// </summary>
    private static bool Alive(int pid)
    {
        try
        {
            string stat = File.ReadAllText("/proc/" + pid.ToString(CultureInfo.InvariantCulture) + "/stat");
            int close = stat.LastIndexOf(')');
            return close > 0 && close + 2 < stat.Length && stat[close + 2] is not ('Z' or 'X');
        }
        catch (IOException)
        {
            return false;
        }
    }

    [Fact]
    public async Task Issue_258_a_delivered_line_that_fails_then_succeeds_within_the_window_is_written_onceAsync()
    {
        Assert.SkipWhen(Environment.UserName is "root", "root writes through a read-only mode");
        TimerClock inner = new();
        UndeliveredLog log = NewLog();
        List<TimeSpan> waits = [];
        WatchedClock clock = new(inner, due =>
        {
            waits.Add(due);
            // The first pause: the file is writable again for the next try.
            File.SetUnixFileMode(log.LogPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        });
        FakeSessions sessions = new();
        sessions.Sessions.Add(Orchestrator("ses_o", 1));
        // The pending line is on disk; the delivered append fails until the first pause.
        sessions.OnSteer = _ =>
        {
            File.SetUnixFileMode(log.LogPath, UnixFileMode.UserRead);
            return null;
        };
        List<string> notes = [];
        Wake wake = Sample();
        WakeSender sender = Sender(sessions, new FakeRelay(inner, () => 0), log, clock, RelayName, notes: notes);
        string state = string.Empty;

        await inner.RunAsync(async () => state = await sender.DeliverAsync(wake, Token));

        Assert.Equal(UndeliveredLog.Delivered, state);
        Assert.Equal([WakeSender.DeliveredRetryPause], waits);
        JsonObject[] lines = Parsed(log);
        Assert.Equal(2, lines.Length);
        AssertPendingLine(lines[0], wake);
        AssertDeliveredLine(lines[1], wake, WakeSender.Opencode, "ses_o", attempt: 1);
        Assert.DoesNotContain(notes, n => n.Contains("(#258)", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Issue_258_a_delivered_line_that_fails_throughout_is_tried_for_30_s_noted_once_and_the_wake_stays_deliveredAsync()
    {
        Assert.SkipWhen(Environment.UserName is "root", "root writes through a read-only mode");
        TimerClock clock = new();
        UndeliveredLog log = NewLog();
        FakeSessions sessions = new();
        sessions.Sessions.Add(Orchestrator("ses_o", 1));
        sessions.OnSteer = _ =>
        {
            File.SetUnixFileMode(log.LogPath, UnixFileMode.UserRead);
            return null;
        };
        List<string> notes = [];
        Wake wake = Sample();
        WakeSender sender = Sender(sessions, new FakeRelay(clock, () => 0), log, clock, RelayName, notes: notes);
        string state = string.Empty;

        try
        {
            await clock.RunAsync(async () => state = await sender.DeliverAsync(wake, Token));
        }
        finally
        {
            File.SetUnixFileMode(log.LogPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        Assert.Equal(UndeliveredLog.Delivered, state);
        Assert.Equal(TimeSpan.FromSeconds(30), WakeSender.DeliveredLogWindow);
        Assert.True(clock.Now < WakeSender.DeliveredLogWindow && clock.Now >= WakeSender.DeliveredLogWindow - TimeSpan.FromSeconds(1), clock.Now.ToString());
        _ = Assert.Single(notes, n => n.Contains("(#258)", StringComparison.Ordinal));
        // Only the pending line is on disk: the reader reconciles it with status.json's wake.
        AssertPendingLine(Assert.Single(Parsed(log)), wake);
    }

    [Fact]
    public async Task Issue_258_the_reader_drops_a_wake_whose_runs_status_json_says_delivered_and_keeps_one_whose_run_dir_is_missingAsync()
    {
        string runs = _dirs.Create("lw-wake-runs");
        string delivered = Path.Combine(runs, "20261203-090000-done");
        string open = Path.Combine(runs, "20261203-090100-open");
        string missing = Path.Combine(runs, "20261203-090200-gone");
        _ = Directory.CreateDirectory(delivered);
        _ = Directory.CreateDirectory(open);
        await File.WriteAllTextAsync(Path.Combine(delivered, "status.json"), "{\"wake\":\"delivered\"}", Token);
        await File.WriteAllTextAsync(Path.Combine(open, "status.json"), "{\"wake\":\"undelivered\"}", Token);
        UndeliveredLog log = NewLog();
        Wake[] wakes = [.. new[] { delivered, open, missing }.Select(d => Wake.For(Track, d, "success", 0, []))];
        foreach (Wake w in wakes)
        {
            _ = await log.FailedAsync(w, WakeSender.Pending, target: null, WakeSender.Pending, Token);
        }

        List<UndeliveredWakes.Wake> all = UndeliveredWakes.OpenIn(LogLines(log));
        List<UndeliveredWakes.Wake> kept = UndeliveredWakes.Reconciled(all);

        Assert.Equal(3, all.Count);
        UndeliveredWakes.Wake first = all.Single(w => w.Id == wakes[0].Id);
        StatusFile.Content read = StatusFile.ReadHere(Path.Combine(delivered, "status.json"));
        string why = $"report {first.Report}, run {first.Run}, status.json: {read.Problem ?? "read"}; kept {string.Join(", ", kept.Select(w => w.Run))}";
        Assert.True(Path.Combine(Path.GetFullPath(delivered), "report.md") == first.Report, why);
        Assert.True(kept.Count is 2 && kept.TrueForAll(w => w.Id != wakes[0].Id), why);
    }

    [Fact]
    public async Task Issue_260_an_archived_only_orchestrator_takes_the_opencode_route_never_msg_relay_and_is_listed_onceAsync()
    {
        TimerClock clock = new();
        UndeliveredLog log = NewLog();
        FakeSessions sessions = new()
        {
            Archived = _ => new SessionPage([Orchestrator("ses_a", 1, archived: true)], Next: null),
        };
        FakeRelay relay = new(clock, () => 0, 0);
        WakeSender sender = Sender(sessions, relay, log, clock, RelayName, retries: 2);
        string state = string.Empty;

        await clock.RunAsync(async () => state = await sender.DeliverAsync(Sample(), Token));

        Assert.Equal(UndeliveredLog.Undelivered, state);
        Assert.Empty(relay.Calls);
        Assert.Equal(3, sender.Attempts.Count);
        Assert.All(sender.Attempts, a =>
        {
            Assert.Equal((false, WakeSender.Opencode, null), (a.Delivered, a.Route, a.Target));
            Assert.Contains("msg-relay is not used", a.Error, StringComparison.Ordinal);
        });
        Assert.Equal(1, sessions.Calls.Count(c => c is "archived"));
        Assert.DoesNotContain(Parsed(log), l => Str(l, "route") is WakeSender.Relay);
    }

    /// <summary>
    /// #260: a listing that reaches its bound, repeats a cursor or fails tells nothing: msg-relay runs as before, one
    /// launcher-log note, and the listing is not tried again on the later sends.
    /// </summary>
    [Theory]
    [InlineData("bound", 100)]
    [InlineData("repeat", 2)]
    [InlineData("fail", 1)]
    public async Task Issue_260_an_archived_listing_cut_short_falls_back_to_msg_relay_with_one_note_and_is_not_listed_againAsync(string how, int pages)
    {
        TimerClock clock = new();
        UndeliveredLog log = NewLog();
        int page = 0;
        FakeSessions sessions = new()
        {
            Archived = _ => how switch
            {
                "bound" => new SessionPage([], Next: "c" + (++page).ToString(CultureInfo.InvariantCulture)),
                "repeat" => new SessionPage([], Next: "c1"),
                _ => throw new LaunchException("GET /api/session (archived root sessions) answered 500") { HttpStatus = 500 },
            },
        };
        FakeRelay relay = new(clock, () => 0, WakeSender.RelayExitNoLiveSession, WakeSender.RelayExitNoLiveSession, 0);
        List<string> notes = [];
        Wake wake = Sample();
        WakeSender sender = Sender(sessions, relay, log, clock, RelayName, retries: 3, notes: notes);
        string state = string.Empty;

        await clock.RunAsync(async () => state = await sender.DeliverAsync(wake, Token));

        Assert.Equal(UndeliveredLog.Delivered, state);
        Assert.Equal(3, relay.Calls.Count);
        Assert.Equal(pages, sessions.Calls.Count(c => c is "archived"));
        _ = Assert.Single(notes, n => n.Contains("(#260)", StringComparison.Ordinal));
        AssertDeliveredLine(Parsed(log)[^1], wake, WakeSender.Relay, RelayName, attempt: 3);
    }
}
