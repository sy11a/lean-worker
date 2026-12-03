using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// P3-09 (spec K3, K4, K5, plan A9): one wake's delivery through fake sessions (<see cref="IWakeSessions"/>), a fake
/// msg-relay runner (<see cref="IWakeRelay"/>) and a clock whose waits take no real time (<see cref="TimerClock"/>). A
/// pending undelivered line is on disk before the first send (review P3-09 m1); a send that lands appends the delivered
/// line; a failed one writes its undelivered line (with why) before the wait for the first retry, then 3 retries 20 s
/// apart, a later delivery appending the delivered line for the same id. An archived owner (as read right before the
/// post) is never posted to and re-resolves to its successor; a 409 is a delivery accepted earlier, sent nothing again
/// (M1); a session list that cannot be read is a failed send, nothing guessed. The route follows what is found
/// (opencode, else msg-relay to the recorded name, else none), and once a send saw an orchestrator no later send uses
/// msg-relay (M2); a caller that found no msg-relay leaves no relay route (M4). msg-relay is run with exactly
/// <c>send &lt;name&gt; --text &lt;text&gt;</c>, a name starting with '-' is refused, any end but exit 0 fails; the real
/// runner starts only an absolute path. A cancelled delivery writes its undelivered line and stops.
/// </summary>
[UnsupportedOSPlatform("windows")]
public sealed partial class WakeSenderTests : IDisposable
{
    private const string Track = "repo/oc2";
    private const string Handoff = "/work/repo/.lean-worker/handoff.md";
    private const string RelayName = "track-1a";

    private readonly TempDirs _dirs = new();

    public void Dispose() => _dirs.Dispose();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static Wake Sample() => Wake.For(Track, "/work/repo/.lean-worker/runs/20261202-101936-p3-09t", "success", 0, ["shell / bash: `rm`"]);

    private static SessionInfo Orchestrator(string id, int generation, bool archived = false)
    {
        string run = "20261201-000000-orch" + generation.ToString(System.Globalization.CultureInfo.InvariantCulture);
        JsonObject metadata = SessionMeta.ForOrchestrator(Track, run, generation, Handoff, generation > 1 ? "ses_prev" : null).ToJson();
        return SessionInfo.Read(FakeV2Server.Session(id, "/work/repo", metadata, archived), "test");
    }

    private UndeliveredLog NewLog() => new(UndeliveredLog.PathIn(_dirs.Create("lw-wake-state")));

    private static string[] LogLines(UndeliveredLog log) =>
        File.Exists(log.LogPath) ? [.. File.ReadAllLines(log.LogPath).Where(l => l.Length > 0)] : [];

    /// <summary>
    /// The opencode 2 server's sessions: the list answers <see cref="Sessions"/> (one page; it throws when
    /// <see cref="ListFails"/>), the get answers the session by id (null when gone) after <see cref="OnGet"/>, the post
    /// is answered by <see cref="OnSteer"/> (null: 200). Every call is recorded in order.
    /// </summary>
    private sealed class FakeSessions : IWakeSessions
    {
        public List<SessionInfo> Sessions { get; } = [];

        public List<string> Calls { get; } = [];

        public List<(string Session, string InputId, string Text)> Posts { get; } = [];

        public bool ListFails { get; set; }

        public Action<string>? OnGet { get; set; }

        public Func<string, Exception?>? OnSteer { get; set; }

        public Task<SessionPage> ListSessionsAsync(string? cursor, CancellationToken cancellationToken)
        {
            Calls.Add("list");
            if (ListFails)
            {
                throw new LaunchException("GET /api/session answered 500") { HttpStatus = 500 };
            }

            return Task.FromResult(new SessionPage([.. Sessions], Next: null));
        }

        public Task<SessionInfo?> GetSessionAsync(string id, CancellationToken cancellationToken)
        {
            Calls.Add("get " + id);
            OnGet?.Invoke(id);
            return Task.FromResult(Sessions.Find(s => s.Id == id));
        }

        public Task SteerAsync(string id, string inputId, string text, CancellationToken cancellationToken)
        {
            Calls.Add("post " + id);
            if (OnSteer?.Invoke(id) is { } failure)
            {
                throw failure;
            }

            Posts.Add((id, inputId, text));
            return Task.CompletedTask;
        }

        /// <summary>
        /// The archived listing (#260): answered by <see cref="Archived"/> for the cursor (null: one empty last page).
        /// </summary>
        public Func<string?, SessionPage>? Archived { get; set; }

        public Task<SessionPage> ListArchivedSessionsAsync(string? cursor, CancellationToken cancellationToken)
        {
            Calls.Add("archived");
            return Task.FromResult(Archived is { } answer ? answer(cursor) : new SessionPage([], Next: null));
        }

        /// <summary>
        /// Session <paramref name="id"/> made archived (as the handoff does).
        /// </summary>
        public void Archive(string id)
        {
            int at = Sessions.FindIndex(s => s.Id == id);
            Sessions[at] = Sessions[at] with { Archived = true };
        }
    }

    /// <summary>
    /// msg-relay: each call recorded with the time on the clock and the log's lines at that moment; answered by its
    /// answers in turn (the last one repeats; none: exit 0). Exit codes stand for <see cref="RelayRun.Exited"/>.
    /// </summary>
    private sealed class FakeRelay : IWakeRelay
    {
        private readonly TimerClock _clock;
        private readonly Func<int> _logLines;
        private readonly RelayRun[] _answers;

        public FakeRelay(TimerClock clock, Func<int> logLines, params int[] exits)
            : this(clock, logLines, [.. exits.Select(code => RelayRun.Exited(code))])
        {
        }

        public FakeRelay(TimerClock clock, Func<int> logLines, RelayRun[] answers)
        {
            _clock = clock;
            _logLines = logLines;
            _answers = answers;
        }

        public List<(string Command, string[] Arguments, TimeSpan Timeout, TimeSpan At, int LogLines)> Calls { get; } = [];

        public Func<CancellationToken, Task>? During { get; set; }

        public async Task<RelayRun> RunAsync(string command, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken)
        {
            Calls.Add((command, [.. arguments], timeout, _clock.Now, _logLines()));
            if (During is { } during)
            {
                await during(cancellationToken);
            }

            return _answers.Length is 0 ? RelayRun.Exited(0) : _answers[Math.Min(Calls.Count - 1, _answers.Length - 1)];
        }
    }

    /// <summary>
    /// <paramref name="inner"/>, with every timer made (a wait of the sender) reported to <paramref name="made"/> first.
    /// </summary>
    private sealed class WatchedClock(TimerClock inner, Action<TimeSpan> made) : TimeProvider
    {
        public override long TimestampFrequency => inner.TimestampFrequency;

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

        public override long GetTimestamp() => inner.GetTimestamp();

        public override DateTimeOffset GetUtcNow() => inner.GetUtcNow();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            made(dueTime);
            return inner.CreateTimer(callback, state, dueTime, period);
        }
    }

    private static WakeSender Sender(FakeSessions? sessions, IWakeRelay relay, UndeliveredLog? log, TimeProvider clock, string? relayName = null,
        int retries = WakeSender.DefaultRetries, string? relayCommand = null, List<string>? notes = null, string? relayMissing = null)
    {
        Action<string>? note = notes is null ? null : line => notes.Add(line);
        return new(sessions, relay, relayCommand, relayName, log, clock, retries, retryWait: null, relayTimeout: null, note, relayMissing);
    }

    private static JsonObject[] Parsed(UndeliveredLog log) => [.. LogLines(log).Select(l => JsonNode.Parse(l)!.AsObject())];

    private static string? Str(JsonObject line, string key) => line[key]?.GetValue<string>();

    /// <summary>
    /// The write-ahead line of <paramref name="wake"/> (review P3-09 m1): undelivered, route and error
    /// <see cref="WakeSender.Pending"/>, no target, the wake's id, run, status and exit.
    /// </summary>
    private static void AssertPendingLine(JsonObject line, Wake wake)
    {
        Assert.Equal(
            (wake.Id, UndeliveredLog.Undelivered, WakeSender.Pending, WakeSender.Pending, wake.Run, wake.Status),
            (Str(line, "id"), Str(line, "state"), Str(line, "route"), Str(line, "error"), Str(line, "run"), Str(line, "status")));
        Assert.Null(line["target"]);
        Assert.Equal(wake.ExitCode, line["exit"]!.GetValue<int>());
    }

    /// <summary>
    /// The delivered line of <paramref name="wake"/>: route, target and the send it landed on.
    /// </summary>
    private static void AssertDeliveredLine(JsonObject line, Wake wake, string route, string target, int attempt)
    {
        Assert.Equal((wake.Id, UndeliveredLog.Delivered, route, target), (Str(line, "id"), Str(line, "state"), Str(line, "route"), Str(line, "target")));
        Assert.Equal(attempt, line["attempt"]!.GetValue<int>());
    }

    [Fact]
    public async Task K3_a_wake_delivered_on_the_first_send_logs_its_pending_line_then_the_delivered_line_and_waits_for_nothingAsync()
    {
        TimerClock clock = new();
        UndeliveredLog log = NewLog();
        FakeSessions sessions = new();
        sessions.Sessions.Add(Orchestrator("ses_o", 1));
        FakeRelay relay = new(clock, () => 0);
        Wake wake = Sample();
        WakeSender sender = Sender(sessions, relay, log, clock, RelayName);
        string state = string.Empty;

        await clock.RunAsync(async () => state = await sender.DeliverAsync(wake, Token));

        Assert.Equal(UndeliveredLog.Delivered, state);
        // #255: read again after the 200.
        Assert.Equal(["list", "get ses_o", "post ses_o", "get ses_o"], sessions.Calls);
        (string session, string inputId, string text) = Assert.Single(sessions.Posts);
        Assert.Equal(("ses_o", wake.Id, wake.Text()), (session, inputId, text));
        Assert.Equal(new WakeAttempt(Delivered: true, WakeSender.Opencode, "ses_o", Error: null, Posted: true), Assert.Single(sender.Attempts));
        Assert.Empty(relay.Calls);
        JsonObject[] lines = Parsed(log);
        Assert.Equal(2, lines.Length);
        AssertPendingLine(lines[0], wake);
        AssertDeliveredLine(lines[1], wake, WakeSender.Opencode, "ses_o", attempt: 1);
        Assert.Equal(TimeSpan.Zero, clock.Now);
    }

    [Fact]
    public async Task Review_m1_the_pending_line_is_on_disk_before_the_first_post_is_madeAsync()
    {
        TimerClock clock = new();
        UndeliveredLog log = NewLog();
        FakeSessions sessions = new();
        sessions.Sessions.Add(Orchestrator("ses_o", 1));
        Wake wake = Sample();
        List<(string Call, string[] Lines)> seen = [];
        sessions.OnGet = id => seen.Add(("get " + id, LogLines(log)));
        sessions.OnSteer = id =>
        {
            seen.Add(("post " + id, LogLines(log)));
            return null;
        };
        WakeSender sender = Sender(sessions, new FakeRelay(clock, () => 0), log, clock, RelayName);

        string state = await sender.DeliverAsync(wake, Token);

        Assert.Equal(UndeliveredLog.Delivered, state);
        // #255: the re-read after the 200 comes before the delivered line too.
        Assert.Equal(["get ses_o", "post ses_o", "get ses_o"], seen.Select(s => s.Call), StringComparer.Ordinal);
        Assert.All(seen, s => AssertPendingLine(JsonNode.Parse(Assert.Single(s.Lines))!.AsObject(), wake));
    }

    [Fact]
    public async Task Review_m1_the_pending_line_is_on_disk_before_msg_relay_runsAsync()
    {
        TimerClock clock = new();
        UndeliveredLog log = NewLog();
        string[]? atRelay = null;
        FakeRelay relay = new(clock, () =>
        {
            atRelay = LogLines(log);
            return atRelay.Length;
        }, 0);
        Wake wake = Sample();
        WakeSender sender = Sender(sessions: null, relay, log, clock, RelayName);

        string state = await sender.DeliverAsync(wake, Token);

        Assert.Equal(UndeliveredLog.Delivered, state);
        _ = Assert.Single(relay.Calls);
        AssertPendingLine(JsonNode.Parse(Assert.Single(atRelay!))!.AsObject(), wake);
        JsonObject[] lines = Parsed(log);
        Assert.Equal(2, lines.Length);
        AssertDeliveredLine(lines[1], wake, WakeSender.Relay, RelayName, attempt: 1);
    }

    [Fact]
    public async Task K4_a_failed_send_has_its_undelivered_line_on_disk_before_the_wait_then_retries_20_s_apart_and_logs_the_later_deliveryAsync()
    {
        TimerClock inner = new();
        UndeliveredLog log = NewLog();
        List<(TimeSpan Due, int LogLines)> waits = [];
        WatchedClock clock = new(inner, due => waits.Add((due, LogLines(log).Length)));
        // #311: exits 3 (no live session) and 2 (usage) prove nothing was delivered, so they are retried.
        FakeRelay relay = new(inner, () => LogLines(log).Length, 3, 2, 0);
        Wake wake = Sample();
        WakeSender sender = Sender(sessions: null, relay, log, clock, RelayName);
        string state = string.Empty;

        await inner.RunAsync(async () => state = await sender.DeliverAsync(wake, Token));

        Assert.Equal(UndeliveredLog.Delivered, state);
        // Send 1 at 0 s (only the pending line yet); the failure's line is on disk when the first wait starts; sends 2
        // and 3 at 20 s and 40 s.
        Assert.Equal([(TimeSpan.Zero, 1), (TimeSpan.FromSeconds(20), 2), (TimeSpan.FromSeconds(40), 2)], relay.Calls.Select(c => (c.At, c.LogLines)));
        Assert.Equal([(TimeSpan.FromSeconds(20), 2), (TimeSpan.FromSeconds(20), 2)], waits);
        JsonObject[] lines = Parsed(log);
        Assert.Equal(3, lines.Length);
        AssertPendingLine(lines[0], wake);
        JsonObject failed = lines[1];
        Assert.Equal((wake.Id, UndeliveredLog.Undelivered, WakeSender.Relay, RelayName, "msg-relay exited with 3"),
            (Str(failed, "id"), Str(failed, "state"), Str(failed, "route"), Str(failed, "target"), Str(failed, "error")));
        AssertDeliveredLine(lines[2], wake, WakeSender.Relay, RelayName, attempt: 3);
        Assert.Equal([false, false, true], sender.Attempts.Select(a => a.Delivered));
        Assert.All(relay.Calls, c => Assert.Equal(wake.Text(), c.Arguments[^1]));
    }

    [Fact]
    public async Task K4_a_wake_that_never_lands_is_sent_4_times_20_s_apart_and_logged_onceAsync()
    {
        TimerClock clock = new();
        UndeliveredLog log = NewLog();
        FakeRelay relay = new(clock, () => LogLines(log).Length, WakeSender.RelayExitNoLiveSession);
        List<string> notes = [];
        WakeSender sender = Sender(sessions: null, relay, log, clock, RelayName, notes: notes);
        Wake wake = Sample();
        string state = string.Empty;

        await clock.RunAsync(async () => state = await sender.DeliverAsync(wake, Token));

        Assert.Equal(UndeliveredLog.Undelivered, state);
        Assert.Equal(3, WakeSender.DefaultRetries);
        Assert.Equal(TimeSpan.FromSeconds(20), WakeSender.DefaultRetryWait);
        Assert.Equal([0, 20, 40, 60], relay.Calls.Select(c => (int)c.At.TotalSeconds));
        Assert.Equal(TimeSpan.FromSeconds(60), clock.Now);
        // The pending line, then the failure logged once (not once per send).
        JsonObject[] lines = Parsed(log);
        Assert.Equal(2, lines.Length);
        AssertPendingLine(lines[0], wake);
        Assert.Equal((UndeliveredLog.Undelivered, WakeSender.Relay, "msg-relay exited with 3"), (Str(lines[1], "state"), Str(lines[1], "route"), Str(lines[1], "error")));
        Assert.Equal(4, notes.Count(n => n.Contains(" failed (msg-relay " + RelayName + ")", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task K3_an_owner_archived_by_the_time_of_the_post_is_never_posted_toAsync()
    {
        TimerClock clock = new();
        UndeliveredLog log = NewLog();
        FakeSessions sessions = new();
        sessions.Sessions.Add(Orchestrator("ses_o", 1));
        // Listed live, archived when read again right before the post.
        sessions.OnGet = id => sessions.Archive(id);
        FakeRelay relay = new(clock, () => 0);
        WakeSender sender = Sender(sessions, relay, log, clock, RelayName, retries: 0);
        string state = string.Empty;

        await clock.RunAsync(async () => state = await sender.DeliverAsync(Sample(), Token));

        Assert.Equal(UndeliveredLog.Undelivered, state);
        Assert.Empty(sessions.Posts);
        Assert.DoesNotContain("post ses_o", sessions.Calls, StringComparer.Ordinal);
        Assert.Equal(["list", "get ses_o", "list"], sessions.Calls);
        Assert.Empty(relay.Calls);
        WakeAttempt attempt = Assert.Single(sender.Attempts);
        Assert.Equal((false, WakeSender.Opencode, "ses_o"), (attempt.Delivered, attempt.Route, attempt.Target));
        Assert.Contains("archived", attempt.Error, StringComparison.Ordinal);
        Assert.Contains("left for the handoff", attempt.Error, StringComparison.Ordinal);
        JsonObject[] lines = Parsed(log);
        Assert.Equal(2, lines.Length);
        AssertPendingLine(lines[0], Sample());
        Assert.Equal((UndeliveredLog.Undelivered, WakeSender.Opencode, "ses_o"), (Str(lines[1], "state"), Str(lines[1], "route"), Str(lines[1], "target")));
    }

    [Fact]
    public async Task M1_a_409_is_a_delivery_accepted_earlier_with_one_post_no_re_resolve_and_one_delivered_lineAsync()
    {
        TimerClock clock = new();
        UndeliveredLog log = NewLog();
        FakeSessions sessions = new();
        sessions.Sessions.Add(Orchestrator("ses_a", 1));
        // The handoff ran between the listing and the post and the id is already on another session's record (409): a
        // successor is listed by now, and it is not sent the wake again.
        sessions.OnSteer = id =>
        {
            sessions.Archive("ses_a");
            sessions.Sessions.Add(Orchestrator("ses_b", 2));
            return new LaunchException("POST /api/session/" + id + "/synthetic answered 409") { HttpStatus = 409, Tag = WakeSender.ConflictTag };
        };
        FakeRelay relay = new(clock, () => 0);
        Wake wake = Sample();
        List<string> notes = [];
        WakeSender sender = Sender(sessions, relay, log, clock, RelayName, retries: 3, notes: notes);
        string state = string.Empty;

        await clock.RunAsync(async () => state = await sender.DeliverAsync(wake, Token));

        Assert.Equal(UndeliveredLog.Delivered, state);
        Assert.Equal(["list", "get ses_a", "post ses_a"], sessions.Calls);
        Assert.Empty(sessions.Posts);
        // #310: no earlier send of this wake, so no session is read again; the launcher log says the holder is not known.
        Assert.Equal(new WakeAttempt(Delivered: true, WakeSender.Opencode, WakeSender.AcceptedEarlier, Error: null, Detail: FirstPostNote("ses_a"), Posted: true), Assert.Single(sender.Attempts));
        Assert.Contains(notes, n => n.EndsWith("send 1: delivered (opencode accepted earlier (409)); " + FirstPostNote("ses_a"), StringComparison.Ordinal));
        Assert.Equal("accepted earlier (409)", WakeSender.AcceptedEarlier);
        Assert.Empty(relay.Calls);
        Assert.Equal(TimeSpan.Zero, clock.Now);
        JsonObject[] lines = Parsed(log);
        Assert.Equal(2, lines.Length);
        AssertPendingLine(lines[0], wake);
        AssertDeliveredLine(lines[1], wake, WakeSender.Opencode, WakeSender.AcceptedEarlier, attempt: 1);
        _ = Assert.Single(lines, l => Str(l, "state") is UndeliveredLog.Delivered);
    }

    [Fact]
    public async Task M1_a_409_with_no_successor_is_still_a_delivery_and_nothing_is_sent_againAsync()
    {
        TimerClock clock = new();
        UndeliveredLog log = NewLog();
        FakeSessions sessions = new();
        sessions.Sessions.Add(Orchestrator("ses_a", 1));
        sessions.OnSteer = _ => new LaunchException("answered 409") { HttpStatus = 409, Tag = WakeSender.ConflictTag };
        FakeRelay relay = new(clock, () => 0);
        Wake wake = Sample();
        WakeSender sender = Sender(sessions, relay, log, clock, RelayName, retries: 1);
        string state = string.Empty;

        await clock.RunAsync(async () => state = await sender.DeliverAsync(wake, Token));

        Assert.Equal(UndeliveredLog.Delivered, state);
        Assert.Equal(1, sessions.Calls.Count(c => c.StartsWith("post ", StringComparison.Ordinal)));
        Assert.Equal(1, sessions.Calls.Count(c => c is "list"));
        Assert.Equal(new WakeAttempt(Delivered: true, WakeSender.Opencode, WakeSender.AcceptedEarlier, Error: null, Detail: FirstPostNote("ses_a"), Posted: true), Assert.Single(sender.Attempts));
        Assert.Empty(relay.Calls);
        JsonObject[] lines = Parsed(log);
        Assert.Equal([UndeliveredLog.Undelivered, UndeliveredLog.Delivered], lines.Select(l => Str(l, "state")), StringComparer.Ordinal);
        Assert.All(lines, l => Assert.Equal(wake.Id, Str(l, "id")));
    }

    [Fact]
    public async Task M1_a_409_from_the_successor_after_an_archived_target_is_a_delivery_accepted_earlierAsync()
    {
        TimerClock clock = new();
        FakeSessions sessions = new();
        sessions.Sessions.Add(Orchestrator("ses_a", 1));
        // ses_a is archived by the time of the post (K5: re-resolved), and its successor answers 409.
        sessions.OnGet = id =>
        {
            if (id is not "ses_a")
            {
                return;
            }

            sessions.Archive("ses_a");
            sessions.Sessions.Add(Orchestrator("ses_b", 2));
        };
        sessions.OnSteer = _ => new LaunchException("answered 409") { HttpStatus = 409, Tag = WakeSender.ConflictTag };
        WakeSender sender = Sender(sessions, new FakeRelay(clock, () => 0), NewLog(), clock, RelayName, retries: 0);

        WakeAttempt attempt = await sender.SendOnceAsync(Sample(), Token);

        // #310: ses_a was not posted to by an earlier send, so it is not read again: the first-post note.
        Assert.Equal(new WakeAttempt(Delivered: true, WakeSender.Opencode, WakeSender.AcceptedEarlier, Error: null, Detail: FirstPostNote("ses_b"), Posted: true), attempt);
        Assert.Equal(["list", "get ses_a", "list", "get ses_b", "post ses_b"], sessions.Calls);
    }

    [Fact]
    public async Task M2_once_a_send_saw_an_orchestrator_a_later_send_with_none_never_runs_msg_relay_and_the_wake_ends_undeliveredAsync()
    {
        TimerClock clock = new();
        UndeliveredLog log = NewLog();
        FakeSessions sessions = new();
        sessions.Sessions.Add(Orchestrator("ses_a", 1));
        // Send 1 finds ses_a and fails on the post; ses_a is archived with no successor before send 2.
        sessions.OnSteer = id =>
        {
            sessions.Archive(id);
            return new LaunchException("POST /api/session/" + id + "/synthetic answered 500") { HttpStatus = 500 };
        };
        FakeRelay relay = new(clock, () => 0, 0);
        Wake wake = Sample();
        WakeSender sender = Sender(sessions, relay, log, clock, RelayName, retries: 2);
        string state = string.Empty;

        await clock.RunAsync(async () => state = await sender.DeliverAsync(wake, Token));

        Assert.Equal(UndeliveredLog.Undelivered, state);
        Assert.Empty(relay.Calls);
        Assert.Equal(3, sender.Attempts.Count);
        Assert.Equal((false, WakeSender.Opencode, "ses_a"), (sender.Attempts[0].Delivered, sender.Attempts[0].Route, sender.Attempts[0].Target));
        Assert.All(sender.Attempts.Skip(1), a =>
        {
            Assert.Equal((false, WakeSender.Opencode, null), (a.Delivered, a.Route, a.Target));
            Assert.Contains("msg-relay is not used", a.Error, StringComparison.Ordinal);
            Assert.Contains("left for the handoff", a.Error, StringComparison.Ordinal);
        });
        Assert.DoesNotContain(Parsed(log), l => Str(l, "route") is WakeSender.Relay);
    }

    [Fact]
    public async Task M2_with_no_orchestrator_ever_seen_every_send_goes_through_msg_relay_to_the_recorded_nameAsync()
    {
        TimerClock clock = new();
        UndeliveredLog log = NewLog();
        FakeSessions sessions = new();
        FakeRelay relay = new(clock, () => 0, WakeSender.RelayExitNoLiveSession, 0);
        Wake wake = Sample();
        WakeSender sender = Sender(sessions, relay, log, clock, RelayName, retries: 2);
        string state = string.Empty;

        await clock.RunAsync(async () => state = await sender.DeliverAsync(wake, Token));

        Assert.Equal(UndeliveredLog.Delivered, state);
        Assert.Equal(2, relay.Calls.Count);
        Assert.All(relay.Calls, c => Assert.Equal(["send", RelayName, "--text", wake.Text()], c.Arguments));
        Assert.Equal([WakeSender.Relay, WakeSender.Relay], sender.Attempts.Select(a => a.Route), StringComparer.Ordinal);
        // #260: each send with no orchestrator seen also lists the archived sessions (none here).
        Assert.Equal(["list", "archived", "list", "archived"], sessions.Calls);
        AssertDeliveredLine(Parsed(log)[^1], wake, WakeSender.Relay, RelayName, attempt: 2);
    }

    [Fact]
    public async Task M4_a_caller_that_found_no_msg_relay_leaves_no_relay_route_and_the_runner_is_never_calledAsync()
    {
        TimerClock clock = new();
        UndeliveredLog log = NewLog();
        FakeRelay relay = new(clock, () => 0, 0);
        WakeSender sender = Sender(sessions: null, relay, log, clock, RelayName, retries: 0, relayMissing: "no PATH entry has one");

        string state = await sender.DeliverAsync(Sample(), Token);

        Assert.Equal(UndeliveredLog.Undelivered, state);
        Assert.Empty(relay.Calls);
        WakeAttempt attempt = Assert.Single(sender.Attempts);
        Assert.Equal((false, WakeSender.NoRoute, RelayName), (attempt.Delivered, attempt.Route, attempt.Target));
        Assert.Contains("no msg-relay may be run: no PATH entry has one", attempt.Error, StringComparison.Ordinal);
        Assert.Equal(WakeSender.NoRoute, Str(Parsed(log)[^1], "route"));
    }

    [Fact]
    public async Task K5_a_session_list_that_cannot_be_read_fails_the_send_and_nothing_is_guessedAsync()
    {
        TimerClock clock = new();
        UndeliveredLog log = NewLog();
        FakeSessions sessions = new() { ListFails = true };
        sessions.Sessions.Add(Orchestrator("ses_o", 1));
        FakeRelay relay = new(clock, () => 0);
        WakeSender sender = Sender(sessions, relay, log, clock, RelayName, retries: 0);
        string state = string.Empty;

        await clock.RunAsync(async () => state = await sender.DeliverAsync(Sample(), Token));

        Assert.Equal(UndeliveredLog.Undelivered, state);
        Assert.Equal(["list"], sessions.Calls);
        Assert.Empty(relay.Calls);
        WakeAttempt attempt = Assert.Single(sender.Attempts);
        Assert.Equal((false, WakeSender.Opencode, null), (attempt.Delivered, attempt.Route, attempt.Target));
        Assert.Contains("could not be resolved", attempt.Error, StringComparison.Ordinal);
        JsonObject[] lines = Parsed(log);
        Assert.Equal(2, lines.Length);
        AssertPendingLine(lines[0], Sample());
        Assert.Equal(WakeSender.Opencode, Str(lines[1], "route"));
        Assert.Contains("could not be resolved", Str(lines[1], "error"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task K5_two_orchestrators_of_one_generation_fail_the_send_and_neither_is_posted_toAsync()
    {
        TimerClock clock = new();
        FakeSessions sessions = new();
        sessions.Sessions.Add(Orchestrator("ses_a", 2));
        sessions.Sessions.Add(Orchestrator("ses_b", 2));
        FakeRelay relay = new(clock, () => 0);
        WakeSender sender = Sender(sessions, relay, NewLog(), clock, RelayName, retries: 0);

        WakeAttempt attempt = await sender.SendOnceAsync(Sample(), Token);

        Assert.False(attempt.Delivered);
        Assert.Equal(WakeSender.Opencode, attempt.Route);
        Assert.Empty(sessions.Posts);
        Assert.Empty(relay.Calls);
    }

    [Fact]
    public async Task K3_an_archived_orchestrator_is_not_the_owner_and_its_live_successor_gets_the_wakeAsync()
    {
        TimerClock clock = new();
        FakeSessions sessions = new();
        sessions.Sessions.Add(Orchestrator("ses_a", 1, archived: true));
        sessions.Sessions.Add(Orchestrator("ses_b", 2));
        FakeRelay relay = new(clock, () => 0);
        WakeSender sender = Sender(sessions, relay, NewLog(), clock, RelayName, retries: 0);

        WakeAttempt attempt = await sender.SendOnceAsync(Sample(), Token);

        Assert.Equal(new WakeAttempt(Delivered: true, WakeSender.Opencode, "ses_b", Error: null, Posted: true), attempt);
        Assert.DoesNotContain(sessions.Calls, c => c.EndsWith("ses_a", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true, true, true, WakeSender.Opencode, "ses_o")]
    [InlineData(true, false, true, WakeSender.Relay, RelayName)]
    [InlineData(false, false, true, WakeSender.Relay, RelayName)]
    [InlineData(true, false, false, WakeSender.NoRoute, null)]
    [InlineData(false, false, false, WakeSender.NoRoute, null)]
    public async Task K3_the_route_is_opencode_when_an_orchestrator_holds_the_track_else_msg_relay_to_the_recorded_name_else_noneAsync(
        bool server, bool orchestrator, bool relayName, string route, string? target)
    {
        TimerClock clock = new();
        FakeSessions? sessions = server ? new FakeSessions() : null;
        if (orchestrator)
        {
            sessions!.Sessions.Add(Orchestrator("ses_o", 1));
        }

        FakeRelay relay = new(clock, () => 0, 0);
        WakeSender sender = Sender(sessions, relay, NewLog(), clock, relayName ? RelayName : null, retries: 0);

        WakeAttempt attempt = await sender.SendOnceAsync(Sample(), Token);

        Assert.Equal((route, target), (attempt.Route, attempt.Target));
        Assert.Equal(route is not WakeSender.NoRoute, attempt.Delivered);
        Assert.Equal(route is WakeSender.Relay ? 1 : 0, relay.Calls.Count);
        Assert.Equal(route is WakeSender.NoRoute, attempt.Error?.Contains("no owner to wake", StringComparison.Ordinal) is true);
    }

    [Theory]
    [InlineData(null, WakeSender.RelayCommand)]
    [InlineData("/opt/relay/bin/msg-relay", "/opt/relay/bin/msg-relay")]
    public async Task A9_msg_relay_is_run_with_exactly_send_name_text_and_its_time_limitAsync(string? configured, string command)
    {
        TimerClock clock = new();
        FakeRelay relay = new(clock, () => 0, 0);
        Wake wake = Sample();
        WakeSender sender = Sender(sessions: null, relay, NewLog(), clock, RelayName, retries: 0, relayCommand: configured);

        WakeAttempt attempt = await sender.SendOnceAsync(wake, Token);

        Assert.True(attempt.Delivered);
        (string ran, string[] arguments, TimeSpan timeout, _, _) = Assert.Single(relay.Calls);
        Assert.Equal(command, ran);
        Assert.Equal(["send", RelayName, "--text", wake.Text()], arguments);
        Assert.Equal(WakeSender.DefaultRelayTimeout, timeout);
    }

    [Theory]
    [InlineData("-x")]
    [InlineData("--help")]
    public async Task A9_a_relay_name_starting_with_a_dash_is_refused_and_msg_relay_never_runsAsync(string name)
    {
        TimerClock clock = new();
        FakeRelay relay = new(clock, () => 0, 0);
        WakeSender sender = Sender(sessions: null, relay, NewLog(), clock, name, retries: 0);

        WakeAttempt attempt = await sender.SendOnceAsync(Sample(), Token);

        Assert.Equal((false, WakeSender.Relay, name), (attempt.Delivered, attempt.Route, attempt.Target));
        Assert.Contains("starts with '-'", attempt.Error, StringComparison.Ordinal);
        Assert.Empty(relay.Calls);
    }

    /// <summary>
    /// A msg-relay that exits 2 (usage) or 3 (no live session), or could not be started, is a failed send that is sent
    /// again (#256: a timeout is no longer one of these; #311: nor any other non-zero exit; see the unknown tests).
    /// </summary>
    [Theory]
    [InlineData(WakeSender.RelayExitUsage, "msg-relay exited with 2")]
    [InlineData(WakeSender.RelayExitNoLiveSession, "msg-relay exited with 3")]
    [InlineData(null, "could not be started")]
    public async Task A9_a_msg_relay_that_exits_non_zero_or_cannot_start_is_a_failed_send_that_is_sent_againAsync(int? exit, string error)
    {
        TimerClock clock = new();
        FakeRelay relay = new(clock, () => 0, [exit is { } code ? RelayRun.Exited(code) : RelayRun.NotStarted]);
        WakeSender sender = Sender(sessions: null, relay, NewLog(), clock, RelayName, retries: 0);

        WakeAttempt attempt = await sender.SendOnceAsync(Sample(), Token);

        Assert.False(attempt.Delivered);
        Assert.False(attempt.Final);
        Assert.False(attempt.Unknown);
        Assert.Equal(WakeSender.Relay, attempt.Route);
        Assert.Contains(error, attempt.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A9_the_real_runner_passes_the_arguments_as_argv_and_returns_the_exit_codeAsync()
    {
        string dir = _dirs.Create("lw-wake-relay");
        string seen = Path.Combine(dir, "argv");
        string script = Path.Combine(dir, "msg-relay");
        await File.WriteAllTextAsync(script, "#!/bin/sh\nfor a in \"$@\"; do printf '%s\\0' \"$a\"; done > '" + seen + "'\nexit 3\n", Token);
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        string text = "line one\n$(touch " + Path.Combine(dir, "injected") + ") `id` ; rm -rf /nothing '\" *";

        RelayRun code = await new WakeRelay().RunAsync(script, ["send", "-name-", "--text", text], TimeSpan.FromSeconds(20), Token);

        Assert.Equal(RelayRun.Exited(3), code);
        Assert.Equal(["send", "-name-", "--text", text, string.Empty], (await File.ReadAllTextAsync(seen, Token)).Split('\0'));
        Assert.False(File.Exists(Path.Combine(dir, "injected")), "the text went through a shell");
    }

    [Fact]
    public async Task A9_the_real_runner_kills_a_relay_past_its_limit_as_killed_on_the_time_limit_and_a_missing_command_is_not_startedAsync()
    {
        string dir = _dirs.Create("lw-wake-relay");
        string script = Path.Combine(dir, "msg-relay");
        await File.WriteAllTextAsync(script, "#!/bin/sh\nsleep 30\n", Token);
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        DateTimeOffset start = DateTimeOffset.UtcNow;

        RelayRun slow = await new WakeRelay().RunAsync(script, ["send", "n", "--text", "t"], TimeSpan.FromMilliseconds(300), Token);
        RelayRun missing = await new WakeRelay().RunAsync(Path.Combine(dir, "absent"), ["send"], TimeSpan.FromSeconds(5), Token);

        Assert.Equal(RelayRun.KilledOnTimeLimit, slow);
        Assert.True(DateTimeOffset.UtcNow - start < TimeSpan.FromSeconds(20), "the runner waited for the slow relay");
        // With setsid (#256) the missing command is setsid's to start: it exits non-zero then, never delivered.
        Assert.True(missing == RelayRun.NotStarted || missing is { End: RelayRun.Ending.Exited, ExitCode: not 0 }, missing.ToString());
    }

    [Fact]
    public async Task M4_the_real_runner_never_starts_a_bare_or_relative_commandAsync()
    {
        string dir = _dirs.Create("lw-wake-relay");
        string ran = Path.Combine(dir, "ran");
        string script = Path.Combine(dir, "msg-relay");
        await File.WriteAllTextAsync(script, "#!/bin/sh\ntouch '" + ran + "'\nexit 0\n", Token);
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        string relative = Path.GetRelativePath(Directory.GetCurrentDirectory(), script);

        // "sh" is on PATH and "true" would exit 0: neither is started from a bare name; nor is the script by a relative path.
        RelayRun bare = await new WakeRelay().RunAsync("sh", ["-c", "touch '" + ran + "'"], TimeSpan.FromSeconds(10), Token);
        RelayRun named = await new WakeRelay().RunAsync("true", [], TimeSpan.FromSeconds(10), Token);
        RelayRun rel = await new WakeRelay().RunAsync(relative, ["send", "n", "--text", "t"], TimeSpan.FromSeconds(10), Token);
        RelayRun absolute = await new WakeRelay().RunAsync(script, ["send", "n", "--text", "t"], TimeSpan.FromSeconds(10), Token);

        Assert.False(Path.IsPathFullyQualified(relative), relative);
        Assert.Equal((RelayRun.NotStarted, RelayRun.NotStarted, RelayRun.NotStarted), (bare, named, rel));
        Assert.Equal(RelayRun.Exited(0), absolute);
        Assert.True(File.Exists(ran), "the absolute path did not run");
    }

    [Fact]
    public async Task K4_a_delivery_cancelled_during_the_wait_writes_its_line_once_and_sends_no_moreAsync()
    {
        TimerClock inner = new();
        UndeliveredLog log = NewLog();
        using CancellationTokenSource stop = new();
        TaskCompletionSource waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        WatchedClock clock = new(inner, _ => waiting.TrySetResult());
        FakeRelay relay = new(inner, () => LogLines(log).Length, WakeSender.RelayExitNoLiveSession);
        Wake wake = Sample();
        List<string> notes = [];
        WakeSender sender = Sender(sessions: null, relay, log, clock, RelayName, notes: notes);

        Task<string> delivery = sender.DeliverAsync(wake, stop.Token);
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(30), TimeProvider.System, Token);
        await stop.CancelAsync();
        string state = await delivery.WaitAsync(TimeSpan.FromSeconds(30), TimeProvider.System, Token);

        Assert.Equal(UndeliveredLog.Undelivered, state);
        _ = Assert.Single(relay.Calls);
        // The pending line, then the failure's line once (the stop adds none after it).
        JsonObject[] lines = Parsed(log);
        Assert.Equal(2, lines.Length);
        AssertPendingLine(lines[0], wake);
        Assert.Equal((wake.Id, "msg-relay exited with 3"), (Str(lines[1], "id"), Str(lines[1], "error")));
        Assert.Contains(notes, n => n.Contains("cancelled", StringComparison.Ordinal));
        Assert.Equal(TimeSpan.Zero, inner.Now);
    }

    [Fact]
    public async Task K4_a_delivery_cancelled_during_its_first_send_writes_the_undelivered_line_itselfAsync()
    {
        TimerClock clock = new();
        UndeliveredLog log = NewLog();
        using CancellationTokenSource stop = new();
        TaskCompletionSource sending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        FakeRelay relay = new(clock, () => LogLines(log).Length, 0)
        {
            During = async token =>
            {
                _ = sending.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, TimeProvider.System, token);
            },
        };
        Wake wake = Sample();
        WakeSender sender = Sender(sessions: null, relay, log, clock, RelayName);

        Task<string> delivery = sender.DeliverAsync(wake, stop.Token);
        await sending.Task.WaitAsync(TimeSpan.FromSeconds(30), TimeProvider.System, Token);
        await stop.CancelAsync();
        string state = await delivery.WaitAsync(TimeSpan.FromSeconds(30), TimeProvider.System, Token);

        Assert.Equal(UndeliveredLog.Undelivered, state);
        _ = Assert.Single(relay.Calls);
        Assert.Empty(sender.Attempts);
        // The pending line was on disk during the send; the stop adds its own line, with why.
        Assert.Equal(1, relay.Calls[0].LogLines);
        JsonObject[] lines = Parsed(log);
        Assert.Equal(2, lines.Length);
        AssertPendingLine(lines[0], wake);
        Assert.Equal(wake.Id, Str(lines[1], "id"));
        Assert.Equal(WakeSender.NoRoute, Str(lines[1], "route"));
        Assert.Contains("stopped before the wake was delivered", Str(lines[1], "error"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Review_m1_a_delivery_whose_stop_came_before_it_started_sends_nothing_and_ends_undeliveredAsync()
    {
        TimerClock clock = new();
        UndeliveredLog log = NewLog();
        FakeSessions sessions = new();
        sessions.Sessions.Add(Orchestrator("ses_o", 1));
        FakeRelay relay = new(clock, () => 0, 0);
        Wake wake = Sample();
        WakeSender sender = Sender(sessions, relay, log, clock, RelayName);
        using CancellationTokenSource stop = new();
        await stop.CancelAsync();

        string state = await sender.DeliverAsync(wake, stop.Token);

        Assert.Equal(UndeliveredLog.Undelivered, state);
        Assert.Empty(sessions.Calls);
        Assert.Empty(relay.Calls);
        JsonObject[] lines = Parsed(log);
        Assert.Equal(2, lines.Length);
        AssertPendingLine(lines[0], wake);
        Assert.Contains("stopped before the wake was delivered", Str(lines[1], "error"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task K4_without_a_state_directory_the_sends_go_on_and_the_missing_log_is_notedAsync()
    {
        TimerClock clock = new();
        FakeRelay relay = new(clock, () => 0, WakeSender.RelayExitUsage, 0);
        List<string> notes = [];
        WakeSender sender = Sender(sessions: null, relay, log: null, clock, RelayName, notes: notes);
        string state = string.Empty;

        await clock.RunAsync(async () => state = await sender.DeliverAsync(Sample(), Token));

        Assert.Equal(UndeliveredLog.Delivered, state);
        Assert.Equal(2, relay.Calls.Count);
        Assert.Contains(notes, n => n.Contains("no state directory is known", StringComparison.Ordinal));
    }
}
