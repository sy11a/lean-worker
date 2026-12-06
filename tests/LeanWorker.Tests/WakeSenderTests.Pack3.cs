using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// #319 (wakes pack 3) through the sender's seams. m4: a relay that started and whose runner failed
/// (<see cref="RelayRun.Faulted"/>) is one final unknown attempt, never run again (the real runner too, its group read
/// failing after the start); a runner that throws (before the start, by the contract) is a plain failure, retried. m6:
/// on a 409 that ends archived after the post, <see cref="WakeAttempt.Posted"/> is about the session that answered the
/// 409 and <see cref="WakeAttempt.Target"/> names the archived earlier holder. m7: a failed post (posted) is read again on
/// a later 409, a session only tried is not; a stop's unknown attempt of one wake never carries into the next.
/// </summary>
public sealed partial class WakeSenderTests
{
    private static void AssertFaultedAttempt(WakeSender sender, UndeliveredLog log, Wake wake, TimerClock clock)
    {
        WakeAttempt attempt = Assert.Single(sender.Attempts);
        Assert.Equal((false, WakeSender.Relay, RelayName, true, true), (attempt.Delivered, attempt.Route, attempt.Target, attempt.Final, attempt.Unknown));
        Assert.StartsWith("unknown: msg-relay", attempt.Error, StringComparison.Ordinal);
        Assert.Contains("started and its end could not be followed (the runner failed)", attempt.Error, StringComparison.Ordinal);
        // Never run again: no wait for a retry.
        Assert.Equal(TimeSpan.Zero, clock.Now);
        JsonObject[] lines = Parsed(log);
        Assert.Equal(2, lines.Length);
        AssertPendingLine(lines[0], wake);
        Assert.Equal((wake.Id, UndeliveredLog.Undelivered, WakeSender.Relay, RelayName), (Str(lines[1], "id"), Str(lines[1], "state"), Str(lines[1], "route"), Str(lines[1], "target")));
        Assert.True(lines[1]["unknown"]?.GetValue<bool>(), lines[1].ToJsonString());
    }

    [Fact]
    public async Task Issue_319_m4_a_relay_whose_runner_failed_after_the_start_is_one_final_unknown_attempt_never_run_againAsync()
    {
        TimerClock clock = new();
        UndeliveredLog log = NewLog();
        FakeRelay relay = new(clock, () => 0, [RelayRun.Faulted, RelayRun.Exited(0)]);
        Wake wake = Sample();
        WakeSender sender = Sender(sessions: null, relay, log, clock, RelayName, retries: 3);
        string state = string.Empty;

        await clock.RunAsync(async () => state = await sender.DeliverAsync(wake, Token));

        Assert.Equal(UndeliveredLog.Undelivered, state);
        _ = Assert.Single(relay.Calls);
        AssertFaultedAttempt(sender, log, wake, clock);
    }

    [Fact]
    public async Task Issue_319_m4_a_runner_that_throws_before_the_start_is_a_plain_failure_and_is_retriedAsync()
    {
        TimerClock clock = new();
        UndeliveredLog log = NewLog();
        FakeRelay relay = new(clock, () => 0, [RelayRun.Exited(0)])
        {
            During = _ => throw new LaunchException("the relay could not be spawned"),
        };
        Wake wake = Sample();
        WakeSender sender = Sender(sessions: null, relay, log, clock, RelayName, retries: 3);
        string state = string.Empty;

        await clock.RunAsync(async () => state = await sender.DeliverAsync(wake, Token));

        Assert.Equal(UndeliveredLog.Undelivered, state);
        Assert.Equal(4, relay.Calls.Count);
        Assert.Equal(TimeSpan.FromSeconds(60), clock.Now);
        Assert.Equal(4, sender.Attempts.Count);
        for (int i = 0; i < sender.Attempts.Count; i++)
        {
            WakeAttempt a = sender.Attempts[i];
            Assert.Equal((false, WakeSender.Relay, RelayName, false, false), (a.Delivered, a.Route, a.Target, a.Final, a.Unknown));
            Assert.Equal("msg-relay failed: the relay could not be spawned", a.Error);
        }

        Assert.DoesNotContain(Parsed(log), l => l["unknown"] is not null);
    }

    /// <summary>
    /// #319 m6: send 1 posts to ses_a (its answer lost), the succession archives ses_a; send 2 posts to ses_b, which
    /// answers 409. The final attempt names ses_a (the archived holder) as its target, while its
    /// <see cref="WakeAttempt.Posted"/> is about ses_b, the session the post went to: no second post to ses_a.
    /// </summary>
    [Fact]
    public async Task Issue_319_m6_an_archived_after_attempt_targets_the_archived_holder_while_posted_is_about_the_409_sessionAsync()
    {
        TimerClock clock = new();
        UndeliveredLog log = NewLog();
        FakeSessions sessions = new();
        sessions.Sessions.Add(Orchestrator("ses_a", 1));
        sessions.OnSteer = id =>
        {
            if (id is "ses_a")
            {
                sessions.Archive("ses_a");
                sessions.Sessions.Add(Orchestrator("ses_b", 2));
                return Lost(id);
            }

            return Conflict(id);
        };
        Wake wake = Sample();
        WakeSender sender = Sender(sessions, new FakeRelay(clock, () => 0), log, clock, RelayName, retries: 3);
        string state = string.Empty;

        await clock.RunAsync(async () => state = await sender.DeliverAsync(wake, Token));

        Assert.Equal(UndeliveredLog.Undelivered, state);
        Assert.Equal(["post ses_a", "post ses_b"], sessions.Calls.Where(c => c.StartsWith("post ", StringComparison.Ordinal)), StringComparer.Ordinal);
        WakeAttempt attempt = sender.Attempts[^1];
        Assert.Equal((false, WakeSender.Opencode, "ses_a", true, true), (attempt.Delivered, attempt.Route, attempt.Target, attempt.Posted, attempt.Final));
        Assert.Contains("the 409 ConflictError came from session ses_b", attempt.Error, StringComparison.Ordinal);
    }

    /// <summary>
    /// #319 m7 (#316 m1): a send whose post failed (its answer a 500: the request may have landed) is
    /// <see cref="WakeAttempt.Posted"/> and is read again on a later 409 (here archived now: undelivered, final on it); a
    /// send whose read of the session failed before any post is not posted, and that session is not read on the 409
    /// (the first-post note, delivered).
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Issue_319_m7_a_failed_post_is_read_again_on_a_later_409_and_a_session_only_tried_is_notAsync(bool posted)
    {
        TimerClock clock = new();
        UndeliveredLog log = NewLog();
        FakeSessions sessions = new();
        sessions.Sessions.Add(Orchestrator("ses_a", 1));
        if (!posted)
        {
            sessions.OnGet = id =>
            {
                if (id is not "ses_a" || sessions.Sessions.Exists(s => s.Id is "ses_b"))
                {
                    return;
                }

                // The read before the post fails; the succession archives ses_a and lists ses_b meanwhile.
                sessions.Archive("ses_a");
                sessions.Sessions.Add(Orchestrator("ses_b", 2));
                throw new LaunchException("GET /api/session/ses_a answered 500") { HttpStatus = 500 };
            };
        }

        sessions.OnSteer = id =>
        {
            if (id is "ses_a")
            {
                sessions.Archive("ses_a");
                sessions.Sessions.Add(Orchestrator("ses_b", 2));
                return new LaunchException("POST /api/session/ses_a/synthetic answered 500") { HttpStatus = 500 };
            }

            return Conflict(id);
        };
        Wake wake = Sample();
        WakeSender sender = Sender(sessions, new FakeRelay(clock, () => 0), log, clock, RelayName, retries: 3);
        string state = string.Empty;

        await clock.RunAsync(async () => state = await sender.DeliverAsync(wake, Token));

        Assert.Equal(2, sender.Attempts.Count);
        Assert.Equal((false, WakeSender.Opencode, "ses_a", posted), (sender.Attempts[0].Delivered, sender.Attempts[0].Route, sender.Attempts[0].Target, sender.Attempts[0].Posted));
        if (posted)
        {
            Assert.Equal(UndeliveredLog.Undelivered, state);
            Assert.Equal(["list", "get ses_a", "post ses_a", "list", "get ses_b", "post ses_b", "get ses_a"], sessions.Calls);
            WakeAttempt last = sender.Attempts[1];
            Assert.Equal((false, WakeSender.Opencode, "ses_a", true, true), (last.Delivered, last.Route, last.Target, last.Posted, last.Final));
            Assert.StartsWith(WakeSender.ArchivedAfterReason, sender.Attempts[1].Error, StringComparison.Ordinal);
        }
        else
        {
            Assert.Equal(UndeliveredLog.Delivered, state);
            Assert.Equal(["list", "get ses_a", "list", "get ses_b", "post ses_b"], sessions.Calls);
            Assert.Equal(
                new WakeAttempt(Delivered: true, WakeSender.Opencode, WakeSender.AcceptedEarlier, Error: null, Detail: FirstPostNote("ses_b"), Posted: true),
                sender.Attempts[1]);
        }
    }

    /// <summary>
    /// #319 m7 (#316 m3): one sender, two wakes. Wake 1's relay is killed on a stop (its unknown attempt kept for the stop
    /// line); wake 2, stopped during its retry wait after a plain failure, ends with no unknown attempt and no unknown
    /// line: wake 1's stopped attempt is not carried over.
    /// </summary>
    [Fact]
    public async Task Issue_319_m7_a_stopped_relay_of_one_wake_never_carries_into_the_next_wakeAsync()
    {
        TimerClock clock = new();
        UndeliveredLog log = NewLog();
        using CancellationTokenSource first = new();
        using CancellationTokenSource second = new();
        int runs = 0;
        FakeRelay relay = new(clock, () => 0, [RelayRun.KilledOnStop, RelayRun.Exited(2)])
        {
            During = async _ =>
            {
                // Wake 1's run is stopped; wake 2's run fails plainly and the stop comes during the wait for its retry.
                if (++runs is 1)
                {
                    await first.CancelAsync();
                }
                else
                {
                    await second.CancelAsync();
                }
            },
        };
        Wake one = Sample();
        Wake two = Wake.For(Track, "/work/repo/.lean-worker/runs/20261202-101937-p3-09u", "success", 0, ["shell / bash: `rm`"]);
        List<string> notes = [];
        WakeSender sender = Sender(sessions: null, relay, log, clock, RelayName, retries: 3, notes: notes);
        string state1 = string.Empty;
        string state2 = string.Empty;

        await clock.RunAsync(async () => state1 = await sender.DeliverAsync(one, first.Token));
        Assert.True(Assert.Single(sender.Attempts).Unknown);
        await clock.RunAsync(async () => state2 = await sender.DeliverAsync(two, second.Token));

        Assert.Equal(UndeliveredLog.Undelivered, state1);
        Assert.Equal(UndeliveredLog.Undelivered, state2);
        Assert.Equal(2, relay.Calls.Count);
        WakeAttempt attempt = Assert.Single(sender.Attempts);
        Assert.Equal((false, WakeSender.Relay, RelayName, false, false), (attempt.Delivered, attempt.Route, attempt.Target, attempt.Final, attempt.Unknown));
        Assert.Equal("msg-relay exited with 2", attempt.Error);
        // Wake 1: its pending line and its unknown stop line; wake 2: its pending line and its plain failure, no more.
        JsonObject[] lines = Parsed(log);
        Assert.Equal(4, lines.Length);
        AssertPendingLine(lines[0], one);
        AssertUnknownStopLine(lines[1], one);
        AssertPendingLine(lines[2], two);
        Assert.Equal((two.Id, UndeliveredLog.Undelivered, WakeSender.Relay, RelayName), (Str(lines[3], "id"), Str(lines[3], "state"), Str(lines[3], "route"), Str(lines[3], "target")));
        Assert.Null(lines[3]["unknown"]);
        Assert.Contains(notes, n => n.Contains("wake " + two.Id + ": cancelled", StringComparison.Ordinal));
    }
}
