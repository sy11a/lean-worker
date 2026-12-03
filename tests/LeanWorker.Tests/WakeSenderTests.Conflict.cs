using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// #310: a 409 ConflictError reads again every opencode session an earlier send of the wake posted to or tried (not the
/// session that answered 409, not a msg-relay target), in order. One archived now: undelivered and final, target the
/// archived session, reason <c>archived after the post</c>, not sent again (also on the Changed path). None archived (a
/// gone one counts as not archived): delivered, no note. A re-read that fails or a stop during it: delivered, with
/// <c>archived_after: unknown</c> in the launcher log. No earlier target: delivered, with the first-post note.
/// </summary>
public sealed partial class WakeSenderTests
{
    /// <summary>
    /// The launcher-log note of a 409 with no earlier opencode target in this wake, the 409 from <paramref name="id"/>.
    /// </summary>
    private static string FirstPostNote(string id) =>
        $"409 on the first post (session {id}): the earlier holder is not known to this process (#310)";

    private static LaunchException Conflict(string id) =>
        new("POST /api/session/" + id + "/synthetic answered 409") { HttpStatus = 409, Tag = WakeSender.ConflictTag };

    private static LaunchException Lost(string id) =>
        new("POST /api/session/" + id + "/synthetic answered 502") { HttpStatus = 502 };

    /// <summary>
    /// The archived-after end of a wake whose answer to send 1 on ses_a was lost, ses_a archived since, and the 409 from
    /// ses_b on send 2.
    /// </summary>
    private static void AssertArchivedAfterOnSesA(WakeSender sender, FakeSessions sessions, UndeliveredLog log, Wake wake, List<string> notes, TimerClock clock)
    {
        Assert.Equal(2, sender.Attempts.Count);
        WakeAttempt attempt = sender.Attempts[^1];
        Assert.Equal((false, WakeSender.Opencode, "ses_a", true, false), (attempt.Delivered, attempt.Route, attempt.Target, attempt.Final, attempt.Unknown));
        Assert.StartsWith(WakeSender.ArchivedAfterReason, attempt.Error, StringComparison.Ordinal);
        Assert.Contains("session ses_a", attempt.Error, StringComparison.Ordinal);
        Assert.Contains("came from session ses_b", attempt.Error, StringComparison.Ordinal);
        // No further send: two posts, one wait.
        Assert.Equal(2, sessions.Calls.Count(c => c.StartsWith("post ", StringComparison.Ordinal)));
        Assert.Equal(TimeSpan.FromSeconds(20), clock.Now);
        Assert.Empty(sessions.Posts);
        JsonObject[] lines = Parsed(log);
        Assert.Equal(3, lines.Length);
        AssertPendingLine(lines[0], wake);
        Assert.DoesNotContain(lines, l => Str(l, "state") is UndeliveredLog.Delivered);
        JsonObject final = Assert.Single(lines, l => Str(l, "error")?.StartsWith(WakeSender.ArchivedAfterReason, StringComparison.Ordinal) is true);
        Assert.Same(lines[^1], final);
        Assert.Equal((wake.Id, UndeliveredLog.Undelivered, WakeSender.Opencode, "ses_a"), (Str(final, "id"), Str(final, "state"), Str(final, "route"), Str(final, "target")));
        Assert.Contains(notes, n => n.Contains("send 2: failed (opencode ses_a): archived after the post", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Issue_310_a_409_from_the_successor_after_a_lost_answer_on_an_archived_predecessor_is_undelivered_final_on_the_predecessorAsync()
    {
        TimerClock clock = new();
        UndeliveredLog log = NewLog();
        FakeSessions sessions = new();
        sessions.Sessions.Add(Orchestrator("ses_a", 1));
        // Send 1 reaches ses_a, its answer is lost, and the succession archives ses_a and lists ses_b, which then holds
        // nothing: the 409 says the id is on ses_a.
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
        List<string> notes = [];
        Wake wake = Sample();
        WakeSender sender = Sender(sessions, new FakeRelay(clock, () => 0), log, clock, RelayName, retries: 3, notes: notes);
        string state = string.Empty;

        await clock.RunAsync(async () => state = await sender.DeliverAsync(wake, Token));

        Assert.Equal(UndeliveredLog.Undelivered, state);
        Assert.Equal(["list", "get ses_a", "post ses_a", "list", "get ses_b", "post ses_b", "get ses_a"], sessions.Calls);
        AssertArchivedAfterOnSesA(sender, sessions, log, wake, notes, clock);
    }

    [Fact]
    public async Task Issue_310_on_the_changed_path_a_409_from_the_successor_with_the_earlier_target_archived_is_undelivered_finalAsync()
    {
        TimerClock clock = new();
        UndeliveredLog log = NewLog();
        FakeSessions sessions = new();
        sessions.Sessions.Add(Orchestrator("ses_a", 1));
        // Send 1's answer is lost; send 2 still lists ses_a, which is archived (and ses_b listed) when read before the post.
        int reads = 0;
        sessions.OnGet = id =>
        {
            if (id is not "ses_a" || ++reads is not 2)
            {
                return;
            }

            sessions.Archive("ses_a");
            sessions.Sessions.Add(Orchestrator("ses_b", 2));
        };
        sessions.OnSteer = id => id is "ses_a" ? Lost(id) : Conflict(id);
        List<string> notes = [];
        Wake wake = Sample();
        WakeSender sender = Sender(sessions, new FakeRelay(clock, () => 0), log, clock, RelayName, retries: 3, notes: notes);
        string state = string.Empty;

        await clock.RunAsync(async () => state = await sender.DeliverAsync(wake, Token));

        Assert.Equal(UndeliveredLog.Undelivered, state);
        Assert.Equal(["list", "get ses_a", "post ses_a", "list", "get ses_a", "list", "get ses_b", "post ses_b", "get ses_a"], sessions.Calls);
        AssertArchivedAfterOnSesA(sender, sessions, log, wake, notes, clock);
    }

    [Theory]
    [InlineData("fails")]
    [InlineData("stop during the read")]
    [InlineData("stop before the read")]
    public async Task Issue_310_a_re_read_after_the_409_that_fails_or_is_stopped_keeps_the_delivery_with_archived_after_unknown_in_the_launcher_logAsync(string how)
    {
        TimerClock clock = new();
        UndeliveredLog log = NewLog();
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        FakeSessions sessions = new();
        sessions.Sessions.Add(Orchestrator("ses_a", 1));
        int reads = 0;
        // ses_a archived after its lost answer: only a read that succeeds would see it.
        sessions.OnGet = id =>
        {
            if (id is not "ses_a" || ++reads is not 2)
            {
                return;
            }

            if (how is "fails")
            {
                throw new LaunchException("GET /api/session/ses_a answered 500") { HttpStatus = 500 };
            }

            stop.Cancel();
            throw new OperationCanceledException(stop.Token);
        };
        sessions.OnSteer = id =>
        {
            if (id is "ses_a")
            {
                sessions.Archive("ses_a");
                sessions.Sessions.Add(Orchestrator("ses_b", 2));
                return Lost(id);
            }

            if (how is "stop before the read")
            {
                stop.Cancel();
            }

            return Conflict(id);
        };
        List<string> notes = [];
        Wake wake = Sample();
        WakeSender sender = Sender(sessions, new FakeRelay(clock, () => 0), log, clock, RelayName, retries: 3, notes: notes);
        string state = string.Empty;

        await clock.RunAsync(async () => state = await sender.DeliverAsync(wake, stop.Token));

        Assert.Equal(UndeliveredLog.Delivered, state);
        string[] calls = ["list", "get ses_a", "post ses_a", "list", "get ses_b", "post ses_b"];
        Assert.Equal(how is "stop before the read" ? calls : [.. calls, "get ses_a"], sessions.Calls, StringComparer.Ordinal);
        WakeAttempt attempt = sender.Attempts[^1];
        Assert.Equal((true, WakeSender.Opencode, WakeSender.AcceptedEarlier, false), (attempt.Delivered, attempt.Route, attempt.Target, attempt.Final));
        Assert.StartsWith("archived_after: unknown (409 from session ses_b; session ses_a ", attempt.Detail, StringComparison.Ordinal);
        Assert.Contains(how is "stop before the read" ? "was not read again (the launcher was stopped)" : "could not be read again", attempt.Detail, StringComparison.Ordinal);
        Assert.Contains(notes, n => n.Contains("send 2: delivered (opencode accepted earlier (409)); archived_after: unknown (409 from session ses_b", StringComparison.Ordinal));
        AssertDeliveredLine(Parsed(log)[^1], wake, WakeSender.Opencode, WakeSender.AcceptedEarlier, attempt: 2);
    }

    [Theory]
    [InlineData("live")]
    [InlineData("gone")]
    public async Task Issue_310_a_409_with_no_earlier_target_archived_is_delivered_accepted_earlier_with_no_note_and_a_gone_one_is_not_archivedAsync(string earlier)
    {
        TimerClock clock = new();
        UndeliveredLog log = NewLog();
        FakeSessions sessions = new();
        sessions.Sessions.Add(Orchestrator("ses_a", 1));
        // ses_b (generation 2) owns the track from send 2 on; ses_a is still live, or deleted (not archived).
        sessions.OnSteer = id =>
        {
            if (id is "ses_a")
            {
                if (earlier is "gone")
                {
                    _ = sessions.Sessions.RemoveAll(s => s.Id is "ses_a");
                }

                sessions.Sessions.Add(Orchestrator("ses_b", 2));
                return Lost(id);
            }

            return Conflict(id);
        };
        List<string> notes = [];
        Wake wake = Sample();
        WakeSender sender = Sender(sessions, new FakeRelay(clock, () => 0), log, clock, RelayName, retries: 3, notes: notes);
        string state = string.Empty;

        await clock.RunAsync(async () => state = await sender.DeliverAsync(wake, Token));

        Assert.Equal(UndeliveredLog.Delivered, state);
        Assert.Equal(["list", "get ses_a", "post ses_a", "list", "get ses_b", "post ses_b", "get ses_a"], sessions.Calls);
        Assert.Equal(new WakeAttempt(Delivered: true, WakeSender.Opencode, WakeSender.AcceptedEarlier, Error: null, Posted: true), sender.Attempts[^1]);
        Assert.Equal(2, sender.Attempts.Count);
        Assert.Contains(notes, n => n.EndsWith("send 2: delivered (opencode accepted earlier (409))", StringComparison.Ordinal));
        AssertDeliveredLine(Parsed(log)[^1], wake, WakeSender.Opencode, WakeSender.AcceptedEarlier, attempt: 2);
    }

    [Fact]
    public async Task Issue_310_the_session_that_answered_409_is_not_read_again_and_the_earlier_ones_are_read_once_each_in_orderAsync()
    {
        TimerClock clock = new();
        UndeliveredLog log = NewLog();
        FakeSessions sessions = new();
        sessions.Sessions.Add(Orchestrator("ses_a", 1));
        // Send 1 to ses_a and send 2 to ses_b lose their answers (ses_a stays live); send 3 to ses_b is a 409. Were ses_b
        // read again it would be archived (the wake would end undelivered).
        int posts = 0;
        sessions.OnSteer = id =>
        {
            if (++posts is 1)
            {
                sessions.Sessions.Add(Orchestrator("ses_b", 2));
            }

            if (posts < 3)
            {
                return Lost(id);
            }

            sessions.OnGet = read =>
            {
                if (read is not "ses_b")
                {
                    return;
                }

                sessions.Archive("ses_b");
            };
            return Conflict(id);
        };
        List<string> notes = [];
        Wake wake = Sample();
        WakeSender sender = Sender(sessions, new FakeRelay(clock, () => 0), log, clock, RelayName, retries: 3, notes: notes);
        string state = string.Empty;

        await clock.RunAsync(async () => state = await sender.DeliverAsync(wake, Token));

        Assert.Equal(UndeliveredLog.Delivered, state);
        Assert.Equal(
            ["list", "get ses_a", "post ses_a", "list", "get ses_b", "post ses_b", "list", "get ses_b", "post ses_b", "get ses_a"],
            sessions.Calls);
        Assert.Equal(["ses_a", "ses_b", WakeSender.AcceptedEarlier], sender.Attempts.Select(a => a.Target), StringComparer.Ordinal);
        Assert.Null(sender.Attempts[^1].Detail);
        AssertDeliveredLine(Parsed(log)[^1], wake, WakeSender.Opencode, WakeSender.AcceptedEarlier, attempt: 3);
    }

    [Fact]
    public async Task Issue_310_a_409_whose_only_earlier_send_was_msg_relay_reads_no_session_and_gets_the_first_post_noteAsync()
    {
        TimerClock clock = new();
        UndeliveredLog log = NewLog();
        FakeSessions sessions = new();
        // Send 1 finds no orchestrator and goes through msg-relay (exit 3, no live session: retried, #311); the
        // orchestrator is listed by send 2.
        FakeRelay relay = new(clock, () => 0, WakeSender.RelayExitNoLiveSession)
        {
            During = _ =>
            {
                sessions.Sessions.Add(Orchestrator("ses_o", 1));
                return Task.CompletedTask;
            },
        };
        sessions.OnSteer = id => Conflict(id);
        List<string> notes = [];
        Wake wake = Sample();
        WakeSender sender = Sender(sessions, relay, log, clock, RelayName, retries: 3, notes: notes);
        string state = string.Empty;

        await clock.RunAsync(async () => state = await sender.DeliverAsync(wake, Token));

        Assert.Equal(UndeliveredLog.Delivered, state);
        _ = Assert.Single(relay.Calls);
        Assert.Equal((WakeSender.Relay, RelayName), (sender.Attempts[0].Route, sender.Attempts[0].Target));
        // The relay name is never read as a session.
        Assert.Equal(["list", "archived", "list", "get ses_o", "post ses_o"], sessions.Calls);
        Assert.Equal(new WakeAttempt(Delivered: true, WakeSender.Opencode, WakeSender.AcceptedEarlier, Error: null, Detail: FirstPostNote("ses_o"), Posted: true), sender.Attempts[^1]);
        Assert.Contains(notes, n => n.EndsWith("send 2: delivered (opencode accepted earlier (409)); " + FirstPostNote("ses_o"), StringComparison.Ordinal));
    }
}
