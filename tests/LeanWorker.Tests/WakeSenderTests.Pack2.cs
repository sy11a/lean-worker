using System.Globalization;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// Wakes pack 2 (#311, #316) through the sender's seams: a msg-relay exit other than 0, 2 or 3 is unknown and final, one
/// undelivered line, never run again nor rerouted, while 2 and 3 are retried as before (#311); one sender delivers
/// several wakes, each from no per-wake state, only a posted target is read again on a 409, the 409's own session alone
/// gets its own note, and a stop after a failed re-read carries the stop's reason (#316 m1-m4). #313 is in
/// <see cref="WakeRelayGroupTests"/>.
/// </summary>
public sealed partial class WakeSenderTests
{
    private static Wake SecondSample() => Wake.For(Track, "/work/repo/.lean-worker/runs/20261202-111111-p3-09u", "success", 0, []);

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(137)]
    [InlineData(127)]
    public async Task Issue_311_a_msg_relay_exit_that_may_follow_a_delivery_is_one_unknown_final_line_never_run_again_nor_reroutedAsync(int exit)
    {
        TimerClock clock = new();
        UndeliveredLog log = NewLog();
        FakeSessions sessions = new();
        FakeRelay relay = new(clock, () => 0, exit, 0);
        List<string> notes = [];
        Wake wake = Sample();
        WakeSender sender = Sender(sessions, relay, log, clock, RelayName, retries: 3, notes: notes);
        string state = string.Empty;

        await clock.RunAsync(async () => state = await sender.DeliverAsync(wake, Token));

        Assert.Equal(UndeliveredLog.Undelivered, state);
        _ = Assert.Single(relay.Calls);
        // Resolved once (no orchestrator: msg-relay), never resolved or routed again; no wait.
        Assert.Equal(["list", "archived"], sessions.Calls);
        Assert.Equal(TimeSpan.Zero, clock.Now);
        string error = "unknown: msg-relay (" + WakeSender.RelayCommand + ") exited with " + exit.ToString(CultureInfo.InvariantCulture)
            + " after it started; it may have delivered, so it is not run again";
        Assert.Equal(new WakeAttempt(Delivered: false, WakeSender.Relay, RelayName, error, Final: true, Unknown: true), Assert.Single(sender.Attempts));
        JsonObject[] lines = Parsed(log);
        Assert.Equal(2, lines.Length);
        AssertPendingLine(lines[0], wake);
        Assert.Equal((wake.Id, UndeliveredLog.Undelivered, WakeSender.Relay, RelayName, error),
            (Str(lines[1], "id"), Str(lines[1], "state"), Str(lines[1], "route"), Str(lines[1], "target"), Str(lines[1], "error")));
        Assert.True(lines[1]["unknown"]!.GetValue<bool>());
        _ = Assert.Single(notes, n => n.Contains("send 1: unknown (msg-relay " + RelayName + ")", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(WakeSender.RelayExitDelivered)]
    [InlineData(WakeSender.RelayExitUsage)]
    [InlineData(WakeSender.RelayExitNoLiveSession)]
    public async Task Issue_311_msg_relay_exit_0_is_delivered_and_exits_2_and_3_are_retried_20_s_apart_never_unknownAsync(int exit)
    {
        TimerClock clock = new();
        UndeliveredLog log = NewLog();
        FakeRelay relay = new(clock, () => 0, exit);
        WakeSender sender = Sender(sessions: null, relay, log, clock, RelayName, retries: 3);
        string state = string.Empty;

        await clock.RunAsync(async () => state = await sender.DeliverAsync(Sample(), Token));

        bool delivered = exit is WakeSender.RelayExitDelivered;
        int[] at = delivered ? [0] : [0, 20, 40, 60];
        Assert.Equal(delivered ? UndeliveredLog.Delivered : UndeliveredLog.Undelivered, state);
        Assert.Equal(at, relay.Calls.Select(c => (int)c.At.TotalSeconds));
        Assert.All(sender.Attempts, a => Assert.Equal((delivered, false, false), (a.Delivered, a.Final, a.Unknown)));
        Assert.All(Parsed(log), l => Assert.Null(l["unknown"]));
        string? failure = delivered ? null : "msg-relay exited with " + exit.ToString(CultureInfo.InvariantCulture);
        Assert.All(sender.Attempts, a => Assert.Equal(failure, a.Error));
    }

    [Fact]
    public async Task Issue_316_m3_a_second_wake_on_the_same_sender_takes_msg_relay_when_only_the_first_saw_an_orchestratorAsync()
    {
        TimerClock clock = new();
        UndeliveredLog log = NewLog();
        FakeSessions sessions = new();
        sessions.Sessions.Add(Orchestrator("ses_o", 1));
        FakeRelay relay = new(clock, () => 0, 0);
        WakeSender sender = Sender(sessions, relay, log, clock, RelayName, retries: 0);
        string first = string.Empty;
        string second = string.Empty;

        await clock.RunAsync(async () => first = await sender.DeliverAsync(Sample(), Token));
        sessions.Sessions.Clear();
        sessions.Calls.Clear();
        await clock.RunAsync(async () => second = await sender.DeliverAsync(SecondSample(), Token));

        Assert.Equal((UndeliveredLog.Delivered, UndeliveredLog.Delivered), (first, second));
        Assert.Equal(["list", "archived"], sessions.Calls);
        _ = Assert.Single(relay.Calls);
        Assert.Equal(new WakeAttempt(Delivered: true, WakeSender.Relay, RelayName, Error: null), Assert.Single(sender.Attempts));
        AssertDeliveredLine(Parsed(log)[^1], SecondSample(), WakeSender.Relay, RelayName, attempt: 1);
    }

    [Fact]
    public async Task Issue_316_m3_a_second_wake_on_the_same_sender_does_not_read_the_first_wakes_targets_on_a_409Async()
    {
        TimerClock clock = new();
        UndeliveredLog log = NewLog();
        FakeSessions sessions = new();
        sessions.Sessions.Add(Orchestrator("ses_a", 1));
        WakeSender sender = Sender(sessions, new FakeRelay(clock, () => 0), log, clock, RelayName, retries: 0);
        string first = string.Empty;
        string second = string.Empty;

        await clock.RunAsync(async () => first = await sender.DeliverAsync(Sample(), Token));
        // The first wake was posted to ses_a, archived since; ses_b answers the second wake's post with a 409.
        sessions.Archive("ses_a");
        sessions.Sessions.Add(Orchestrator("ses_b", 2));
        sessions.OnSteer = id => id is "ses_b" ? Conflict(id) : null;
        sessions.Calls.Clear();
        await clock.RunAsync(async () => second = await sender.DeliverAsync(SecondSample(), Token));

        Assert.Equal((UndeliveredLog.Delivered, UndeliveredLog.Delivered), (first, second));
        Assert.Equal(["list", "get ses_b", "post ses_b"], sessions.Calls);
        Assert.Equal(new WakeAttempt(Delivered: true, WakeSender.Opencode, WakeSender.AcceptedEarlier, Error: null, Detail: FirstPostNote("ses_b"), Posted: true),
            Assert.Single(sender.Attempts));
        AssertDeliveredLine(Parsed(log)[^1], SecondSample(), WakeSender.Opencode, WakeSender.AcceptedEarlier, attempt: 1);
    }

    [Fact]
    public async Task Issue_316_m3_a_second_wake_on_the_same_sender_lists_the_archived_sessions_again_after_the_first_could_notAsync()
    {
        TimerClock clock = new();
        UndeliveredLog log = NewLog();
        FakeSessions sessions = new()
        {
            Archived = _ => throw new LaunchException("GET /api/session (archived root sessions) answered 500") { HttpStatus = 500 },
        };
        FakeRelay relay = new(clock, () => 0, WakeSender.RelayExitNoLiveSession, 0, 0);
        List<string> notes = [];
        WakeSender sender = Sender(sessions, relay, log, clock, RelayName, retries: 3, notes: notes);
        string first = string.Empty;
        string second = string.Empty;

        await clock.RunAsync(async () => first = await sender.DeliverAsync(Sample(), Token));
        await clock.RunAsync(async () => second = await sender.DeliverAsync(SecondSample(), Token));

        Assert.Equal((UndeliveredLog.Delivered, UndeliveredLog.Delivered), (first, second));
        // Wake 1 lists the archived sessions once in its two sends (#260); wake 2 lists them again.
        Assert.Equal(["list", "archived", "list", "list", "archived"], sessions.Calls);
        Assert.Equal(2, notes.Count(n => n.Contains("(#260)", StringComparison.Ordinal)));
        _ = Assert.Single(sender.Attempts);
    }

    [Fact]
    public async Task Issue_316_m1_a_target_only_tried_is_not_read_again_and_a_409_from_a_live_holder_is_deliveredAsync()
    {
        TimerClock inner = new();
        UndeliveredLog log = NewLog();
        FakeSessions sessions = new();
        sessions.Sessions.Add(Orchestrator("ses_a", 1));
        // Send 1: ses_a is archived when read before the post, with no successor yet: tried, never posted to.
        sessions.OnGet = id =>
        {
            if (id is not "ses_a")
            {
                return;
            }

            sessions.Archive("ses_a");
        };
        // ses_b is listed during the wait before send 2; it answers 409.
        WatchedClock clock = new(inner, due =>
        {
            if (due != WakeSender.DefaultRetryWait || sessions.Sessions.Exists(s => s.Id is "ses_b"))
            {
                return;
            }

            sessions.Sessions.Add(Orchestrator("ses_b", 2));
        });
        sessions.OnSteer = id => Conflict(id);
        Wake wake = Sample();
        WakeSender sender = Sender(sessions, new FakeRelay(inner, () => 0), log, clock, RelayName, retries: 3);
        string state = string.Empty;

        await inner.RunAsync(async () => state = await sender.DeliverAsync(wake, Token));

        Assert.Equal(UndeliveredLog.Delivered, state);
        Assert.Equal(2, sender.Attempts.Count);
        WakeAttempt tried = sender.Attempts[0];
        Assert.Equal((false, WakeSender.Opencode, "ses_a", false), (tried.Delivered, tried.Route, tried.Target, tried.Posted));
        Assert.Equal(new WakeAttempt(Delivered: true, WakeSender.Opencode, WakeSender.AcceptedEarlier, Error: null, Detail: FirstPostNote("ses_b"), Posted: true),
            sender.Attempts[^1]);
        // ses_a read once, before send 1's post; never again after the 409.
        Assert.Equal(1, sessions.Calls.Count(c => c is "get ses_a"));
        Assert.Equal("post ses_b", sessions.Calls[^1]);
        AssertDeliveredLine(Parsed(log)[^1], wake, WakeSender.Opencode, WakeSender.AcceptedEarlier, attempt: 2);
    }

    [Fact]
    public async Task Issue_316_m2_a_409_whose_only_earlier_target_is_its_own_session_gets_its_own_noteAsync()
    {
        TimerClock clock = new();
        UndeliveredLog log = NewLog();
        FakeSessions sessions = new();
        sessions.Sessions.Add(Orchestrator("ses_a", 1));
        int posts = 0;
        sessions.OnSteer = id => ++posts is 1 ? Lost(id) : Conflict(id);
        List<string> notes = [];
        WakeSender sender = Sender(sessions, new FakeRelay(clock, () => 0), log, clock, RelayName, retries: 3, notes: notes);
        string state = string.Empty;

        await clock.RunAsync(async () => state = await sender.DeliverAsync(Sample(), Token));

        Assert.Equal(UndeliveredLog.Delivered, state);
        Assert.Equal(["list", "get ses_a", "post ses_a", "list", "get ses_a", "post ses_a"], sessions.Calls);
        const string Note = "409 from session ses_a: no earlier session other than ses_a to read (#310)";
        Assert.Equal(new WakeAttempt(Delivered: true, WakeSender.Opencode, WakeSender.AcceptedEarlier, Error: null, Detail: Note, Posted: true), sender.Attempts[^1]);
        Assert.Equal((false, true), (sender.Attempts[0].Delivered, sender.Attempts[0].Posted));
        Assert.Contains(notes, n => n.EndsWith("send 2: delivered (opencode accepted earlier (409)); " + Note, StringComparison.Ordinal));
        Assert.DoesNotContain(notes, n => n.Contains("409 on the first post", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false, "session ses_b was not read again (the launcher was stopped)")]
    [InlineData(true, "session ses_b could not be read again: ")]
    public async Task Issue_316_m4_a_stop_after_a_failed_re_read_carries_the_stops_own_reasonAsync(bool duringRead, string reason)
    {
        TimerClock clock = new();
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        FakeSessions sessions = ThreeSendsTo409();
        // Send 3's re-read of ses_a fails; the stop comes then (before the re-read of ses_b) or during the re-read of ses_b.
        int readsA = 0;
        int readsB = 0;
        sessions.OnGet = id =>
        {
            bool again = id is "ses_a" ? ++readsA is 2 : id is "ses_b" && ++readsB is 2;
            if (!again)
            {
                return;
            }

            if (id is "ses_b" || !duringRead)
            {
                stop.Cancel();
            }

            Exception failure = id is "ses_a"
                ? new LaunchException("GET /api/session/ses_a answered 500") { HttpStatus = 500 }
                : new OperationCanceledException(stop.Token);
            throw failure;
        };
        List<string> notes = [];
        WakeSender sender = Sender(sessions, new FakeRelay(clock, () => 0), NewLog(), clock, RelayName, retries: 3, notes: notes);
        string state = string.Empty;

        await clock.RunAsync(async () => state = await sender.DeliverAsync(Sample(), stop.Token));

        Assert.Equal(UndeliveredLog.Delivered, state);
        string[] calls = ["list", "get ses_a", "post ses_a", "list", "get ses_b", "post ses_b", "list", "get ses_c", "post ses_c", "get ses_a"];
        Assert.Equal(duringRead ? [.. calls, "get ses_b"] : calls, sessions.Calls, StringComparer.Ordinal);
        WakeAttempt attempt = sender.Attempts[^1];
        Assert.Equal((true, WakeSender.AcceptedEarlier), (attempt.Delivered, attempt.Target));
        Assert.StartsWith("archived_after: unknown (409 from session ses_c; " + reason, attempt.Detail, StringComparison.Ordinal);
        Assert.DoesNotContain("ses_a", attempt.Detail, StringComparison.Ordinal);
        Assert.Contains(notes, n => n.Contains("send 3: delivered (opencode accepted earlier (409)); archived_after: unknown (409 from session ses_c; " + reason, StringComparison.Ordinal));
    }

    /// <summary>
    /// ses_a listed; send 1 (ses_a) and send 2 (ses_b, listed by then) lose their answers, send 3 (ses_c, listed by
    /// then) is a 409 whose earlier targets are ses_a and ses_b, both live.
    /// </summary>
    private static FakeSessions ThreeSendsTo409()
    {
        FakeSessions sessions = new();
        sessions.Sessions.Add(Orchestrator("ses_a", 1));
        sessions.OnSteer = id =>
        {
            if (id is "ses_c")
            {
                return Conflict(id);
            }

            sessions.Sessions.Add(Orchestrator(id is "ses_a" ? "ses_b" : "ses_c", id is "ses_a" ? 2 : 3));
            return Lost(id);
        };
        return sessions;
    }
}
