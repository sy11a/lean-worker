using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// P3-09 (spec K3, K4, K5, plan A9): one wake's delivery through fake sessions (<see cref="IWakeSessions"/>), a fake
/// msg-relay runner (<see cref="IWakeRelay"/>) and a clock whose waits take no real time (<see cref="TimerClock"/>). A
/// first send that lands writes no log line; a failed one writes the undelivered line before the wait for the first
/// retry, then 3 retries 20 s apart, a later delivery appending the delivered line for the same id. An archived owner
/// (as read right before the post) is never posted to; a 409 re-resolves the owner to its successor with the same id,
/// and with no successor the wake stays undelivered; a session list that cannot be read is a failed send, nothing
/// guessed. The route follows what is found (opencode, else msg-relay to the recorded name, else none); msg-relay is
/// run with exactly <c>send &lt;name&gt; --text &lt;text&gt;</c>, a name starting with '-' is refused, any end but exit
/// 0 fails. A cancelled delivery writes its undelivered line and stops.
/// </summary>
[UnsupportedOSPlatform("windows")]
public sealed class WakeSenderTests : IDisposable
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
        /// Session <paramref name="id"/> made archived (as the handoff does).
        /// </summary>
        public void Archive(string id)
        {
            int at = Sessions.FindIndex(s => s.Id == id);
            Sessions[at] = Sessions[at] with { Archived = true };
        }
    }

    /// <summary>
    /// msg-relay: each call recorded with the time on <paramref name="clock"/> and the log's lines at that moment
    /// (<paramref name="logLines"/>); answered by <paramref name="answers"/> in turn (the last one repeats; none: 0).
    /// </summary>
    private sealed class FakeRelay(TimerClock clock, Func<int> logLines, params int?[] answers) : IWakeRelay
    {
        public List<(string Command, string[] Arguments, TimeSpan Timeout, TimeSpan At, int LogLines)> Calls { get; } = [];

        public Func<CancellationToken, Task>? During { get; set; }

        public async Task<int?> RunAsync(string command, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken)
        {
            Calls.Add((command, [.. arguments], timeout, clock.Now, logLines()));
            if (During is { } during)
            {
                await during(cancellationToken);
            }

            return answers.Length is 0 ? 0 : answers[Math.Min(Calls.Count - 1, answers.Length - 1)];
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
        int retries = WakeSender.DefaultRetries, string? relayCommand = null, List<string>? notes = null) =>
        new(sessions, relay, relayCommand, relayName, log, clock, retries, retryWait: null, relayTimeout: null, note: notes is null ? null : line => notes.Add(line));

    [Fact]
    public async Task K3_a_wake_delivered_on_the_first_send_writes_no_log_line_and_waits_for_nothingAsync()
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
        Assert.Equal(["list", "get ses_o", "post ses_o"], sessions.Calls);
        (string session, string inputId, string text) = Assert.Single(sessions.Posts);
        Assert.Equal(("ses_o", wake.Id, wake.Text()), (session, inputId, text));
        Assert.Equal(new WakeAttempt(Delivered: true, WakeSender.Opencode, "ses_o", Error: null), Assert.Single(sender.Attempts));
        Assert.Empty(relay.Calls);
        Assert.False(File.Exists(log.LogPath), "a log line was written for a wake delivered at once");
        Assert.Equal(TimeSpan.Zero, clock.Now);
    }

    [Fact]
    public async Task K4_a_failed_send_has_its_undelivered_line_on_disk_before_the_wait_then_retries_20_s_apart_and_logs_the_later_deliveryAsync()
    {
        TimerClock inner = new();
        UndeliveredLog log = NewLog();
        List<(TimeSpan Due, int LogLines)> waits = [];
        WatchedClock clock = new(inner, due => waits.Add((due, LogLines(log).Length)));
        FakeRelay relay = new(inner, () => LogLines(log).Length, 1, 1, 0);
        Wake wake = Sample();
        WakeSender sender = Sender(sessions: null, relay, log, clock, RelayName);
        string state = string.Empty;

        await inner.RunAsync(async () => state = await sender.DeliverAsync(wake, Token));

        Assert.Equal(UndeliveredLog.Delivered, state);
        // Send 1 at 0 s (no line yet); the line is on disk when the first wait starts; sends 2 and 3 at 20 s and 40 s.
        Assert.Equal([(TimeSpan.Zero, 0), (TimeSpan.FromSeconds(20), 1), (TimeSpan.FromSeconds(40), 1)], relay.Calls.Select(c => (c.At, c.LogLines)));
        Assert.Equal([(TimeSpan.FromSeconds(20), 1), (TimeSpan.FromSeconds(20), 1)], waits);
        string[] lines = LogLines(log);
        Assert.Equal(2, lines.Length);
        JsonObject failed = JsonNode.Parse(lines[0])!.AsObject();
        JsonObject delivered = JsonNode.Parse(lines[1])!.AsObject();
        Assert.Equal((wake.Id, UndeliveredLog.Undelivered, WakeSender.Relay, RelayName, "msg-relay exited with 1"),
            (failed["id"]!.GetValue<string>(), failed["state"]!.GetValue<string>(), failed["route"]!.GetValue<string>(), failed["target"]!.GetValue<string>(), failed["error"]!.GetValue<string>()));
        Assert.Equal((wake.Id, UndeliveredLog.Delivered, 3), (delivered["id"]!.GetValue<string>(), delivered["state"]!.GetValue<string>(), delivered["attempt"]!.GetValue<int>()));
        Assert.Equal([false, false, true], sender.Attempts.Select(a => a.Delivered));
        Assert.All(relay.Calls, c => Assert.Equal(wake.Text(), c.Arguments[^1]));
    }

    [Fact]
    public async Task K4_a_wake_that_never_lands_is_sent_4_times_20_s_apart_and_logged_onceAsync()
    {
        TimerClock clock = new();
        UndeliveredLog log = NewLog();
        FakeRelay relay = new(clock, () => LogLines(log).Length, 1);
        List<string> notes = [];
        WakeSender sender = Sender(sessions: null, relay, log, clock, RelayName, notes: notes);
        string state = string.Empty;

        await clock.RunAsync(async () => state = await sender.DeliverAsync(Sample(), Token));

        Assert.Equal(UndeliveredLog.Undelivered, state);
        Assert.Equal(3, WakeSender.DefaultRetries);
        Assert.Equal(TimeSpan.FromSeconds(20), WakeSender.DefaultRetryWait);
        Assert.Equal([0, 20, 40, 60], relay.Calls.Select(c => (int)c.At.TotalSeconds));
        Assert.Equal(TimeSpan.FromSeconds(60), clock.Now);
        string line = Assert.Single(LogLines(log));
        Assert.Equal(UndeliveredLog.Undelivered, JsonNode.Parse(line)!["state"]!.GetValue<string>());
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
        _ = Assert.Single(LogLines(log));
    }

    [Fact]
    public async Task K5_a_409_re_resolves_the_owner_and_the_successor_gets_the_same_idAsync()
    {
        TimerClock clock = new();
        UndeliveredLog log = NewLog();
        FakeSessions sessions = new();
        sessions.Sessions.Add(Orchestrator("ses_a", 1));
        // The handoff ran between the listing and the post: the id is already on ses_a's successor's record (409).
        sessions.OnSteer = id =>
        {
            if (id is not "ses_a")
            {
                return null;
            }

            sessions.Archive("ses_a");
            sessions.Sessions.Add(Orchestrator("ses_b", 2));
            return new LaunchException("POST /api/session/ses_a/synthetic answered 409") { HttpStatus = 409 };
        };
        FakeRelay relay = new(clock, () => 0);
        Wake wake = Sample();
        WakeSender sender = Sender(sessions, relay, log, clock, RelayName, retries: 0);
        string state = string.Empty;

        await clock.RunAsync(async () => state = await sender.DeliverAsync(wake, Token));

        Assert.Equal(UndeliveredLog.Delivered, state);
        Assert.Equal(["list", "get ses_a", "post ses_a", "list", "get ses_b", "post ses_b"], sessions.Calls);
        (string session, string inputId, _) = Assert.Single(sessions.Posts);
        Assert.Equal(("ses_b", wake.Id), (session, inputId));
        Assert.Equal(new WakeAttempt(Delivered: true, WakeSender.Opencode, "ses_b", Error: null), Assert.Single(sender.Attempts));
        Assert.Empty(relay.Calls);
        Assert.False(File.Exists(log.LogPath), "a wake delivered in its first send was logged");
    }

    [Fact]
    public async Task K5_a_409_with_no_successor_leaves_the_wake_undelivered_for_the_handoffAsync()
    {
        TimerClock clock = new();
        UndeliveredLog log = NewLog();
        FakeSessions sessions = new();
        sessions.Sessions.Add(Orchestrator("ses_a", 1));
        sessions.OnSteer = _ => new LaunchException("answered 409") { HttpStatus = 409 };
        FakeRelay relay = new(clock, () => 0);
        Wake wake = Sample();
        WakeSender sender = Sender(sessions, relay, log, clock, RelayName, retries: 1);
        string state = string.Empty;

        await clock.RunAsync(async () => state = await sender.DeliverAsync(wake, Token));

        Assert.Equal(UndeliveredLog.Undelivered, state);
        Assert.Empty(sessions.Posts);
        Assert.Equal(2, sender.Attempts.Count);
        Assert.All(sender.Attempts, a => Assert.Equal((false, WakeSender.Opencode, "ses_a"), (a.Delivered, a.Route, a.Target)));
        Assert.Contains("409", sender.Attempts[0].Error, StringComparison.Ordinal);
        Assert.Contains("no other orchestrator session holds track " + Track, sender.Attempts[0].Error, StringComparison.Ordinal);
        Assert.Empty(relay.Calls);
        JsonObject line = JsonNode.Parse(Assert.Single(LogLines(log)))!.AsObject();
        Assert.Equal((wake.Id, WakeSender.Opencode, "ses_a"), (line["id"]!.GetValue<string>(), line["route"]!.GetValue<string>(), line["target"]!.GetValue<string>()));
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
        _ = Assert.Single(LogLines(log));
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

        Assert.Equal(new WakeAttempt(Delivered: true, WakeSender.Opencode, "ses_b", Error: null), attempt);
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

    [Theory]
    [InlineData(1, "msg-relay exited with 1")]
    [InlineData(127, "msg-relay exited with 127")]
    [InlineData(null, "could not be started or did not end within 30 s")]
    public async Task A9_a_msg_relay_that_exits_non_zero_or_times_out_is_a_failed_sendAsync(int? exit, string error)
    {
        TimerClock clock = new();
        FakeRelay relay = new(clock, () => 0, exit);
        WakeSender sender = Sender(sessions: null, relay, NewLog(), clock, RelayName, retries: 0);

        WakeAttempt attempt = await sender.SendOnceAsync(Sample(), Token);

        Assert.False(attempt.Delivered);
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

        int? code = await new WakeRelay().RunAsync(script, ["send", "-name-", "--text", text], TimeSpan.FromSeconds(20), Token);

        Assert.Equal(3, code);
        Assert.Equal(["send", "-name-", "--text", text, string.Empty], (await File.ReadAllTextAsync(seen, Token)).Split('\0'));
        Assert.False(File.Exists(Path.Combine(dir, "injected")), "the text went through a shell");
    }

    [Fact]
    public async Task A9_the_real_runner_kills_a_relay_past_its_limit_and_answers_null_and_a_missing_command_is_nullAsync()
    {
        string dir = _dirs.Create("lw-wake-relay");
        string script = Path.Combine(dir, "msg-relay");
        await File.WriteAllTextAsync(script, "#!/bin/sh\nsleep 30\n", Token);
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        DateTimeOffset start = DateTimeOffset.UtcNow;

        int? slow = await new WakeRelay().RunAsync(script, ["send", "n", "--text", "t"], TimeSpan.FromMilliseconds(300), Token);
        int? missing = await new WakeRelay().RunAsync(Path.Combine(dir, "absent"), ["send"], TimeSpan.FromSeconds(5), Token);

        Assert.Null(slow);
        Assert.True(DateTimeOffset.UtcNow - start < TimeSpan.FromSeconds(20), "the runner waited for the slow relay");
        Assert.Null(missing);
    }

    [Fact]
    public async Task K4_a_delivery_cancelled_during_the_wait_writes_its_line_once_and_sends_no_moreAsync()
    {
        TimerClock inner = new();
        UndeliveredLog log = NewLog();
        using CancellationTokenSource stop = new();
        TaskCompletionSource waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        WatchedClock clock = new(inner, _ => waiting.TrySetResult());
        FakeRelay relay = new(inner, () => LogLines(log).Length, 1);
        Wake wake = Sample();
        List<string> notes = [];
        WakeSender sender = Sender(sessions: null, relay, log, clock, RelayName, notes: notes);

        Task<string> delivery = sender.DeliverAsync(wake, stop.Token);
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(30), TimeProvider.System, Token);
        await stop.CancelAsync();
        string state = await delivery.WaitAsync(TimeSpan.FromSeconds(30), TimeProvider.System, Token);

        Assert.Equal(UndeliveredLog.Undelivered, state);
        _ = Assert.Single(relay.Calls);
        JsonObject line = JsonNode.Parse(Assert.Single(LogLines(log)))!.AsObject();
        Assert.Equal((wake.Id, "msg-relay exited with 1"), (line["id"]!.GetValue<string>(), line["error"]!.GetValue<string>()));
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
        JsonObject line = JsonNode.Parse(Assert.Single(LogLines(log)))!.AsObject();
        Assert.Equal(wake.Id, line["id"]!.GetValue<string>());
        Assert.Equal(WakeSender.NoRoute, line["route"]!.GetValue<string>());
        Assert.Contains("stopped before the wake was delivered", line["error"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task K4_without_a_state_directory_the_sends_go_on_and_the_missing_log_is_notedAsync()
    {
        TimerClock clock = new();
        FakeRelay relay = new(clock, () => 0, 1, 0);
        List<string> notes = [];
        WakeSender sender = Sender(sessions: null, relay, log: null, clock, RelayName, notes: notes);
        string state = string.Empty;

        await clock.RunAsync(async () => state = await sender.DeliverAsync(Sample(), Token));

        Assert.Equal(UndeliveredLog.Delivered, state);
        Assert.Equal(2, relay.Calls.Count);
        Assert.Contains(notes, n => n.Contains("no state directory is known", StringComparison.Ordinal));
    }
}
