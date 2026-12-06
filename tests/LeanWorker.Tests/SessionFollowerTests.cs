using System.Text.Json.Nodes;
using Xunit;
using static LeanWorker.Tests.V2Events;

namespace LeanWorker.Tests;

/// <summary>
/// P3-04 (spec L1-L3, S6; reviews M1-M4, M6, N1): <see cref="SessionFollower"/> on a fake <see cref="ISessionApi"/>
/// (<see cref="FakeSessionApi"/>), events built from the 2.4.2 fixture shapes (<see cref="V2Events"/>) and a fake clock
/// (<see cref="TimerClock"/>). One input token costs $1 (the price book), so <see cref="Meter.Spent"/> is the sum of the
/// input tokens counted.
/// </summary>
public sealed class SessionFollowerTests : IDisposable
{
    private const string BookJson = """{ "rates": {"USD": 1}, "models": { "anthropic/m": { "input": 1000000, "output": 0 } } }""";

    private readonly TimerClock _clock = new();
    private readonly FakeSessionApi _api;
    private readonly string _dir = Directory.CreateTempSubdirectory("lw-follower").FullName;
    private readonly FillGauge _gauge = new(new ModelLimit(Input: null, Context: 1_000_000_000, "test"), Model, 0.8);
    private readonly Meter _meter;
    private readonly Outcome _outcome = new();
    private readonly List<WorkerStop> _stops = [];
    private readonly List<string> _log = [];
    private readonly SessionFollower _follower;

    public SessionFollowerTests()
    {
        _api = new FakeSessionApi(_clock);
        _meter = new Meter(PriceBook.FromJson(JsonNode.Parse(BookJson)!.AsObject()), "anthropic", _dir, budget: 1_000_000_000_000m, wrapUp: false, string.Empty, _gauge);
        _follower = new SessionFollower(_api, Root, _meter, _outcome, live: null, Model, r =>
        {
            lock (_stops)
            {
                _stops.Add(r);
            }
        }, line =>
        {
            lock (_log)
            {
                _log.Add(line);
            }
        }, _clock);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
            // A leftover temp folder must not fail the test.
        }
    }

    private async Task<SessionEnd?> FollowAsync(TimeSpan? limit = null)
    {
        await _clock.RunAsync(async () => await _follower.RunAsync(TestContext.Current.CancellationToken), limit);
        return _follower.End;
    }

    private static Func<ServerIdentity> Is(long pid, long? start) => () => new ServerIdentity(pid, start);

    private static readonly Func<ServerIdentity> _first = () => FakeSessionApi.First;

    private static readonly Func<ServerIdentity> _other = () => new ServerIdentity(101, 7000);

    private static void AssertPlain(string text) => Assert.DoesNotContain(text, c => char.IsControl(c));

    private static string Child(int i) => "ses_k" + i.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static string Seconds(TimeSpan t) => t.TotalSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture) + " s";

    // ---- gauge and meter from events ----

    [Fact]
    public async Task Steps_of_the_root_and_its_child_feed_the_meter_only_the_root_feeds_the_gauge_and_another_session_is_ignoredAsync()
    {
        _ = _api.Hangs(Connected(), Started(), StepStarted(Root, "a1"), StepEnded(Root, "a1", 100), TextEnded(Root, "a1", "DONE"),
            Created("ses_child", Root), StepEnded("ses_child", "c1", 10), StepEnded("ses_other", "o1", 1000), Succeeded());

        SessionEnd? end = await FollowAsync();

        Assert.Equal(new SessionEnd("succeeded", Note: null), end);
        Assert.Equal(110m, _meter.Spent);
        Assert.Equal(2, _meter.Calls().Count);
        Assert.Equal(1, _gauge.Steps);
        Assert.Equal(1, _outcome.Turns);
        Assert.Equal(["DONE"], _outcome.Texts);
        Assert.Equal("stop", _outcome.LastStepReason);
        Assert.False(_follower.MeteringFailed);
        Assert.Empty(_follower.Notes);
        Assert.Empty(_stops);
        Assert.Equal(Root, _outcome.SessionId);
    }

    [Fact]
    public async Task A_step_the_cap_is_reached_on_asks_for_the_meter_stopAsync()
    {
        Meter capped = new(PriceBook.FromJson(JsonNode.Parse(BookJson)!.AsObject()), "anthropic", _dir, budget: 50m, wrapUp: false, string.Empty);
        List<WorkerStop> stops = [];
        FakeSessionApi api = new FakeSessionApi(_clock).Hangs(Connected(), Started(), StepEnded(Root, "a1", 100), Succeeded());
        SessionFollower follower = new(api, Root, capped, new Outcome(), live: null, Model, r => stops.Add(r), _ => { }, _clock);

        await _clock.RunAsync(async () => await follower.RunAsync(TestContext.Current.CancellationToken));

        Assert.Equal([WorkerStop.Meter], stops);
    }

    // ---- each step once, across a reconnect and a re-read ----

    [Fact]
    public async Task Every_step_counts_once_across_a_drop_and_the_re_read_of_children_at_any_depth_forks_and_a_child_born_in_the_dropAsync()
    {
        _ = _api.Drops(then: null, Connected(), Started(), Created("ses_c1", Root), Forked("ses_f1", Root), StepEnded("ses_c1", "c1", 10),
            StepEnded(Root, "r1", 100), StepEnded("ses_f1", "f1", 1_000_000));
        _ = _api.Hangs(Connected(),
            StepEnded(Root, "r2", 1000), StepEnded("ses_g1", "g1", 10_000), StepEnded("ses_c2", "c2", 100_000), StepEnded("ses_c1", "c1", 10),
            StepEnded("ses_c2", "c2b", 5), Created("ses_gg", "ses_g1"), StepEnded("ses_gg", "gg", 7), Succeeded());
        _api.Messages[Root] = [Message("r1", 100), Message("r2", 1000, "the report")];
        _api.Messages["ses_c1"] = [Message("c1", 10)];
        _api.Messages["ses_f1"] = [Message("f1", 1_000_000)];
        _api.Messages["ses_g1"] = [Message("g1", 10_000)];
        _api.Messages["ses_c2"] = [Message("c2", 100_000)];
        _api.Children[Root] = ["ses_c1", "ses_f1", "ses_c2"];
        _api.Children["ses_c1"] = ["ses_g1"];

        SessionEnd? end = await FollowAsync();

        Assert.Equal("succeeded", end?.Outcome);
        Assert.Equal(1_111_122m, _meter.Spent);
        Assert.Equal(8, _meter.Calls().Count);
        Assert.Equal(2, _gauge.Steps);
        Assert.Equal(2, _outcome.Turns);
        Assert.Equal(["the report"], _outcome.Texts);
        Assert.Null(_follower.ResumedAfterRestart);
        Assert.False(_follower.MeteringFailed);
        Assert.Empty(_follower.Notes);
    }

    [Fact]
    public async Task A_re_read_step_without_tokens_is_a_metering_failure_never_a_free_stepAsync()
    {
        _ = _api.Drops(then: null, Connected(), Started());
        _ = _api.Hangs(Connected(), Succeeded());
        _api.Messages[Root] = [Message("r1", input: null)];

        _ = await FollowAsync();

        Assert.True(_follower.MeteringFailed);
        Assert.Contains(WorkerStop.MeteringFailure, _stops);
        Assert.Contains(_follower.Notes, n => n.Contains("r1", StringComparison.Ordinal) && n.Contains("no valid tokens", StringComparison.Ordinal));
        Assert.Equal(0m, _meter.Spent);
    }

    // ---- the 500-session bound ----

    [Theory]
    [InlineData(499, false)]
    [InlineData(500, true)]
    public async Task Following_more_than_500_sessions_live_is_a_metering_failureAsync(int children, bool fails)
    {
        List<JsonObject> events = [Connected(), Started()];
        events.AddRange(Enumerable.Range(1, children).Select(i => Created(Child(i), Root)));
        events.Add(Succeeded());
        _ = _api.Hangs([.. events]);

        _ = await FollowAsync();

        Assert.Equal(fails, _follower.MeteringFailed);
        Assert.Equal(fails, _follower.Notes.Exists(n => n.Contains("more than 500 child sessions", StringComparison.Ordinal)));
        Assert.Equal(fails, _stops.Contains(WorkerStop.MeteringFailure));
    }

    [Theory]
    [InlineData(499, false)]
    [InlineData(500, true)]
    public async Task Re_reading_more_than_500_sessions_is_a_metering_failureAsync(int children, bool fails)
    {
        _ = _api.Drops(then: null, Connected(), Started());
        _ = _api.Hangs(Connected(), Succeeded());
        _api.Children[Root] = [.. Enumerable.Range(1, children).Select(i => Child(i))];

        _ = await FollowAsync();

        Assert.Equal(fails, _follower.MeteringFailed);
        Assert.Equal(fails, _follower.Notes.Exists(n => n.Contains("more than 500 child sessions", StringComparison.Ordinal)));
    }

    // ---- L2: unknown types and missing fields ----

    [Theory]
    [InlineData("""{"type":"session.bogus","data":{"sessionID":"ses_root"}}""", true)]
    [InlineData("""{"type":"session.bogus"}""", true)]
    [InlineData("""{"type":"session.bogus","data":{}}""", true)]
    [InlineData("""{"type":"permission.bogus","data":{"sessionID":"ses_root"}}""", true)]
    [InlineData("""{"type":"permission.bogus"}""", true)]
    [InlineData("""{"type":"session.bogus","data":{"sessionID":"ses_other"}}""", false)]
    [InlineData("""{"type":"permission.bogus","data":{"sessionID":"ses_other"}}""", false)]
    [InlineData("""{"type":"session.execution.started","data":{}}""", true)]
    [InlineData("""{"type":"session.execution.started"}""", true)]
    [InlineData("""{"type":"permission.asked","data":{"id":"p"}}""", true)]
    [InlineData("""{"type":"session.step.ended","data":{"sessionID":"ses_root","assistantMessageID":"a"}}""", true)]
    [InlineData("""{"type":"session.step.ended","data":{"sessionID":"ses_root","tokens":{"input":1,"output":1,"reasoning":0,"cache":{"read":0,"write":0}}}}""", true)]
    [InlineData("""{"type":"session.step.ended","data":{"sessionID":"ses_root","assistantMessageID":"a","tokens":{"input":-1,"output":1,"reasoning":0,"cache":{"read":0,"write":0}}}}""", true)]
    [InlineData("""{"type":"session.step.ended","data":{"sessionID":"ses_root","assistantMessageID":"a","tokens":{"input":"1","output":1,"reasoning":0,"cache":{"read":0,"write":0}}}}""", true)]
    [InlineData("""{"type":"session.step.ended","data":{"sessionID":"ses_root","assistantMessageID":"a","tokens":{"input":1,"output":1,"reasoning":0}}}""", true)]
    [InlineData("""{"type":"session.step.started","data":{"sessionID":"ses_root","assistantMessageID":"a"}}""", true)]
    [InlineData("""{"type":"session.text.ended","data":{"sessionID":"ses_root","assistantMessageID":"a"}}""", true)]
    [InlineData("""{"type":"session.tool.input.started","data":{"sessionID":"ses_root","id":"c"}}""", true)]
    [InlineData("""{"type":"session.tool.success","data":{"sessionID":"ses_root"}}""", true)]
    [InlineData("""{"type":"session.tool.failed","data":{"sessionID":"ses_root"}}""", true)]
    [InlineData("""{"type":"session.forked","data":{"sessionID":"ses_root"}}""", true)]
    [InlineData("""{"type":"session.step.ended","data":{"sessionID":"ses_other","assistantMessageID":"a"}}""", false)]
    [InlineData("""{"type":"session.step.ended","data":{"sessionID":"ses_root","assistantMessageID":"a","tokens":{"input":1,"output":1,"reasoning":0,"cache":{"read":0,"write":0}}}}""", false)]
    [InlineData("""{"type":"server.heartbeat"}""", false)]
    [InlineData("""{"type":"message.part.updated","data":{"sessionID":"ses_root"}}""", false)]
    public void An_unknown_type_or_a_known_one_without_its_required_fields_is_a_metering_failure(string json, bool fails)
    {
        _follower.Handle(JsonNode.Parse(json)!.AsObject());

        WorkerStop[] expected = fails ? [WorkerStop.MeteringFailure] : [];
        Assert.Equal(fails, _follower.MeteringFailed);
        Assert.Equal(expected, _stops);
        Assert.Equal(fails ? 1 : 0, _follower.Notes.Count);
    }

    [Fact]
    public void Every_fixture_type_of_the_session_and_permission_families_is_known()
    {
        JsonObject shapes = JsonNode.Parse(File.ReadAllText(FixturePath()))!.AsObject();

        Assert.All(shapes.Select(kv => kv.Key).Where(t => t.StartsWith("session.", StringComparison.Ordinal) || t.StartsWith("permission.", StringComparison.Ordinal)),
            t => Assert.True(SessionFollower.KnownTypes.Contains(t), t));
    }

    [Fact]
    public void Notes_from_server_text_are_escaped()
    {
        _follower.Handle(new JsonObject { ["type"] = "session.bad\n\u001b[31mred", ["data"] = new JsonObject { ["sessionID"] = Root } });

        string note = Assert.Single(_follower.Notes);
        AssertPlain(note);
        Assert.Contains("session.bad", note, StringComparison.Ordinal);
    }

    // ---- S6: a restart is a changed identity; a plain drop is not ----

    [Fact]
    public async Task A_plain_drop_with_the_same_server_process_gives_no_note_and_can_end_cleanlyAsync()
    {
        _ = _api.Drops(then: null, Connected(), Started(), StepStarted(Root, "a1"));
        _ = _api.Hangs(Connected(), StepEnded(Root, "a1", 5), TextEnded(Root, "a1", "DONE"), Succeeded());

        SessionEnd? end = await FollowAsync();

        Assert.Equal(new SessionEnd("succeeded", Note: null), end);
        Assert.Null(_follower.ResumedAfterRestart);
        Assert.Empty(_follower.Notes);
        V2Client.Finish(_outcome, end, _follower.MeteringFailed, resumed: false);
        Assert.False(_outcome.IsError);
        Assert.Equal("success", _outcome.Subtype);
        Assert.Equal(5m, _meter.Spent);
    }

    [Theory]
    [InlineData(101L, 5000L)]
    [InlineData(100L, 5001L)]
    public async Task Another_pid_or_the_same_pid_with_another_start_time_is_a_restart_and_the_resumed_run_is_never_cleanAsync(long pid, long start)
    {
        _ = _api.Identities(_first, Is(pid, start));
        _ = _api.Drops(then: null, Connected(), Started(), StepStarted(Root, "a1"));
        _ = _api.Hangs(Connected(), StepEnded(Root, "a1", 5), TextEnded(Root, "a1", "DONE"), Succeeded());
        _api.Active = _ => true;

        SessionEnd? end = await FollowAsync();

        Assert.Equal("succeeded", end?.Outcome);
        string resumed = Assert.IsType<string>(_follower.ResumedAfterRestart);
        Assert.StartsWith(SessionFollower.ResumedNote, resumed, StringComparison.Ordinal);
        Assert.Contains("a1", resumed, StringComparison.Ordinal);
        Assert.Contains(resumed, _follower.Notes, StringComparer.Ordinal);
        V2Client.Finish(_outcome, end, _follower.MeteringFailed, resumed: true);
        Assert.True(_outcome.IsError);
    }

    [Fact]
    public async Task An_unreadable_start_time_after_a_drop_is_a_restart_and_the_run_never_ends_cleanlyAsync()
    {
        _ = _api.Identities(_first, Is(100, start: null));
        _ = _api.Drops(then: null, Connected(), Started(), StepStarted(Root, "a1"));
        _ = _api.Hangs(Connected(), Succeeded());
        _api.Active = _ => true;

        SessionEnd? end = await FollowAsync();

        Assert.NotEqual("succeeded", end?.Outcome, StringComparer.Ordinal);
        Assert.Contains(_log, l => l.Contains("server restarted", StringComparison.Ordinal) && l.Contains("start time unreadable", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_restart_under_plain_serve_that_cut_the_session_ends_crashed_server_restartedAsync()
    {
        _ = _api.Identities(_first, _other);
        _ = _api.Drops(then: null, Connected(), Started(), StepStarted(Root, "a1"));
        _ = _api.Hangs(Connected(), Succeeded());

        SessionEnd? end = await FollowAsync();

        Assert.Equal(new SessionEnd(SessionEnd.Crashed, SessionFollower.RestartedNote), end);
        Assert.True(_clock.Now >= SessionFollower.ResumeWindow, "crashed after " + Seconds(_clock.Now));
        Assert.Contains(SessionFollower.RestartedNote, _follower.Notes, StringComparer.Ordinal);
    }

    [Fact]
    public async Task A_session_that_ended_during_a_restart_with_a_call_open_carries_the_resumed_noteAsync()
    {
        _ = _api.Identities(_first, _other);
        _ = _api.Drops(then: null, Connected(), Started(), StepStarted(Root, "a1"));
        _ = _api.Hangs(Connected());
        _api.State = id => FakeSessionApi.Ended(id);

        SessionEnd? end = await FollowAsync();

        Assert.Equal("succeeded", end?.Outcome);
        Assert.NotNull(_follower.ResumedAfterRestart);
    }

    [Fact]
    public async Task A_root_call_counts_as_open_while_no_root_execution_event_was_seenAsync()
    {
        _ = _api.Identities(_first, _other);
        _ = _api.Drops(then: null, Connected());
        _ = _api.Hangs(Connected(), Succeeded());
        _api.Active = _ => true;

        SessionEnd? end = await FollowAsync();

        Assert.Equal("succeeded", end?.Outcome);
        Assert.NotNull(_follower.ResumedAfterRestart);
    }

    [Fact]
    public async Task A_restart_stays_pending_across_a_reconnect_that_fails_before_the_re_readAsync()
    {
        _ = _api.Identities(_first, _other);
        _ = _api.Drops(then: null, Connected(), Started(), StepStarted(Root, "a1"));
        _ = _api.Fails(new IOException("refused while restarting"));
        _ = _api.Hangs(Connected(), Succeeded());

        SessionEnd? end = await FollowAsync();

        Assert.Equal(new SessionEnd(SessionEnd.Crashed, SessionFollower.RestartedNote), end);
    }

    [Fact]
    public async Task A_restart_then_a_failed_reconnect_then_the_session_ended_still_carries_the_resumed_noteAsync()
    {
        _ = _api.Identities(_first, _other);
        _ = _api.Drops(then: null, Connected(), Started(), StepStarted(Root, "a1"));
        _ = _api.Fails(new V2StatusException("the opencode 2 server answered GET /api/event with HTTP 503", 503));
        _ = _api.Hangs(Connected());
        _api.State = id => FakeSessionApi.Ended(id);

        SessionEnd? end = await FollowAsync();

        Assert.Equal("succeeded", end?.Outcome);
        Assert.NotNull(_follower.ResumedAfterRestart);
    }

    [Fact]
    public async Task The_identity_is_read_again_after_the_catch_up_and_a_restart_found_there_is_handledAsync()
    {
        _ = _api.Identities(_first, _first, _other);
        _ = _api.Drops(then: null, Connected(), Started(), StepStarted(Root, "a1"));
        _ = _api.Hangs(Connected(), Succeeded());
        _ = _api.Hangs(Connected(), Succeeded());
        _api.Active = _ => true;

        SessionEnd? end = await FollowAsync();

        Assert.Equal("succeeded", end?.Outcome);
        Assert.NotNull(_follower.ResumedAfterRestart);
        Assert.True(_api.IdentityTimes().Count >= 4, string.Join(", ", _api.Calls));
    }

    [Fact]
    public async Task The_resumed_note_names_the_cut_call_escapedAsync()
    {
        _ = _api.Identities(_first, _other);
        _ = _api.Drops(then: null, Connected(), Started(), StepStarted(Root, "a\n1"), ToolStarted(Root, "call\u00071", "ba\nsh"));
        _ = _api.Hangs(Connected(), Succeeded());
        _api.Active = _ => true;

        _ = await FollowAsync();

        string resumed = Assert.IsType<string>(_follower.ResumedAfterRestart);
        AssertPlain(resumed);
        Assert.All(_follower.Notes, n => AssertPlain(n));
    }

    // ---- the liveness check ----

    [Fact]
    public async Task A_silent_stream_has_the_server_identity_read_every_30_s_and_another_process_is_a_restartAsync()
    {
        _ = _api.Identities(_first, _first, _first, _other);
        _ = _api.Hangs(Connected(), Started());
        _ = _api.Hangs(Connected());
        _api.State = id => FakeSessionApi.Ended(id);

        SessionEnd? end = await FollowAsync();

        Assert.Equal([0d, 30d, 60d, 90d], _api.IdentityTimes().Take(4));
        Assert.Equal("succeeded", end?.Outcome);
        Assert.NotNull(_follower.ResumedAfterRestart);
    }

    [Fact]
    public async Task A_silent_stream_with_the_same_server_is_followed_on_without_a_reconnectAsync()
    {
        _ = _api.Hangs(Connected(), Started());

        using CancellationTokenSource stop = new();
        Task following = _follower.RunAsync(stop.Token);
        System.Diagnostics.Stopwatch real = System.Diagnostics.Stopwatch.StartNew();
        int target = 1;
        while (_api.IdentityTimes().Count < 4 && real.Elapsed < TimeSpan.FromSeconds(30))
        {
            await Task.Delay(TimeSpan.FromMilliseconds(5), TimeProvider.System, TestContext.Current.CancellationToken);
            int reads = _api.IdentityTimes().Count;
            if (reads >= target && reads < 4 && _clock.AdvanceToNext())
            {
                // The next liveness tick only once the last one's read happened.
                target = reads + 1;
            }
        }

        await stop.CancelAsync();
        await following;

        _ = Assert.Single(_api.CallsNamed("events"));
        Assert.Equal([0d, 30d, 60d, 90d], _api.IdentityTimes());
        Assert.Null(_follower.End);
    }

    // ---- drops, statuses and the reconnect window ----

    [Fact]
    public async Task A_5xx_or_429_is_a_drop_retried_within_the_windowAsync()
    {
        _ = _api.Drops(then: null, Connected(), Started());
        _ = _api.Fails(new V2StatusException("the opencode 2 server answered GET /api/event with HTTP 503", 503));
        _ = _api.Fails(new LaunchException("the opencode 2 server answered GET /api/event with HTTP 429") { HttpStatus = 429 });
        _ = _api.Fails(new LaunchRefusedException(LaunchRefused.ServerDown, "down", "the server refused the password (HTTP 401)"));
        _ = _api.Hangs(Connected(), Succeeded());

        SessionEnd? end = await FollowAsync();

        Assert.Equal("succeeded", end?.Outcome);
        Assert.False(_follower.MeteringFailed);
        Assert.Empty(_stops);
    }

    [Fact]
    public async Task A_server_that_answers_5xx_for_the_whole_window_ends_the_run_crashedAsync()
    {
        _ = _api.Drops(then: null, Connected(), Started());
        _api.Exhausted = () => new V2StatusException("the opencode 2 server answered GET /api/event with HTTP 503", 503);

        SessionEnd? end = await FollowAsync();

        Assert.Equal(SessionEnd.Crashed, end?.Outcome);
        Assert.Contains("could not be followed again for 2 min", end?.Note, StringComparison.Ordinal);
        Assert.Contains("HTTP 503", end?.Note, StringComparison.Ordinal);
        Assert.True(_clock.Now >= SessionFollower.ReconnectWindow, "crashed after " + Seconds(_clock.Now));
        Assert.False(_follower.MeteringFailed);
    }

    [Theory]
    [InlineData(404)]
    [InlineData(400)]
    [InlineData(410)]
    public async Task Another_4xx_on_the_stream_is_a_metering_failureAsync(int status)
    {
        _ = _api.Drops(then: null, Connected(), Started());
        _ = _api.Fails(new V2StatusException("the opencode 2 server answered GET /api/event with HTTP " + status.ToString(System.Globalization.CultureInfo.InvariantCulture), status));
        _ = _api.Hangs(Connected(), Succeeded());

        _ = await FollowAsync();

        Assert.True(_follower.MeteringFailed);
        Assert.Contains(WorkerStop.MeteringFailure, _stops);
    }

    [Fact]
    public async Task A_4xx_on_the_reconnect_identity_read_is_a_metering_failure_and_a_5xx_there_is_a_dropAsync()
    {
        _ = _api.Identities(_first, () => throw new LaunchException("the opencode 2 server answered GET /api/info with HTTP 503") { HttpStatus = 503 },
            () => throw new LaunchException("the opencode 2 server answered GET /api/info with HTTP 404") { HttpStatus = 404 }, _first);
        _ = _api.Drops(then: null, Connected(), Started());
        _ = _api.Hangs(Connected(), Succeeded());

        SessionEnd? end = await FollowAsync();

        Assert.True(_follower.MeteringFailed);
        Assert.Contains(_follower.Notes, n => n.Contains("GET /api/info", StringComparison.Ordinal) && n.Contains("404", StringComparison.Ordinal));
        Assert.DoesNotContain(_follower.Notes, n => n.Contains("503", StringComparison.Ordinal));
        Assert.Equal("succeeded", end?.Outcome);
    }

    // ---- #332: a refusal's reason in the notes, once ----

    private const string NoListener = "no listening socket for port 4096 is in /proc/net/tcp or /proc/net/tcp6";

    private static int Count(string? text, string part)
    {
        int count = 0;
        for (int at = text?.IndexOf(part, StringComparison.Ordinal) ?? -1; at >= 0; at = text!.IndexOf(part, at + part.Length, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
    }

    private const string CrashedAfter = "the opencode 2 session could not be followed again for 2 min after the event stream dropped: GET /api/info: ";

    [Fact]
    public async Task A_listener_refusal_of_every_reconnect_identity_read_names_its_reason_once_in_the_crashed_noteAsync()
    {
        LaunchRefusedException refused = LaunchRefusedException.Unverified(new Uri("http://127.0.0.1:4096"), NoListener, transient: true);
        _ = _api.Identities(_first, () => throw refused);
        _ = _api.Drops(then: null, Connected(), Started());

        SessionEnd? end = await FollowAsync();

        Assert.Equal(SessionEnd.Crashed, end?.Outcome);
        Assert.Equal(CrashedAfter + "cannot verify the process listening on http://127.0.0.1:4096: " + NoListener, end?.Note);
        Assert.Equal(1, Count(end?.Note, NoListener));
    }

    [Fact]
    public async Task A_refusal_whose_reason_is_only_its_detail_shows_the_detail_in_the_crashed_noteAsync()
    {
        _ = _api.Identities(_first, () => throw new LaunchRefusedException(LaunchRefused.ServerDown, "down", "no answer within 10 s"));
        _ = _api.Drops(then: null, Connected(), Started());

        SessionEnd? end = await FollowAsync();

        Assert.Equal(SessionEnd.Crashed, end?.Outcome);
        Assert.Equal(CrashedAfter + "down (no answer within 10 s)", end?.Note);
    }

    [Fact]
    public async Task A_listener_refusal_of_a_new_stream_is_logged_as_a_drop_with_its_reason_onceAsync()
    {
        LaunchRefusedException refused = LaunchRefusedException.Unverified(new Uri("http://127.0.0.1:4096"), NoListener, transient: true);
        _ = _api.Drops(then: null, Connected(), Started());
        _ = _api.Fails(refused);
        _ = _api.Hangs(Connected(), Succeeded());

        SessionEnd? end = await FollowAsync();

        Assert.Equal("succeeded", end?.Outcome);
        string dropped;
        lock (_log)
        {
            dropped = Assert.Single(_log, l => l.Contains(NoListener, StringComparison.Ordinal));
        }

        Assert.Equal("event stream dropped: cannot verify the process listening on http://127.0.0.1:4096: " + NoListener, dropped);
        Assert.Equal(1, Count(dropped, NoListener));
    }

    [Fact]
    public async Task An_answer_of_another_shape_on_the_stream_is_a_metering_failureAsync()
    {
        _ = _api.Drops(SessionInfo.Bad("GET /api/event", "an event is not JSON (or has a duplicate key)"), Connected(), Started());
        _ = _api.Hangs(Connected(), Succeeded());

        _ = await FollowAsync();

        Assert.True(_follower.MeteringFailed);
    }

    [Fact]
    public async Task A_refused_first_connection_is_thrown_exit_8_and_faults_the_connected_waitAsync()
    {
        _ = _api.Fails(new LaunchRefusedException(LaunchRefused.ServerDown, "down", "the server refused the password (HTTP 401)"));

        LaunchRefusedException ex = await Assert.ThrowsAsync<LaunchRefusedException>(async () => await FollowAsync());

        Assert.Equal(LaunchRefused.ServerDown, ex.ExitCode);
        _ = await Assert.ThrowsAsync<LaunchRefusedException>(async () => await _follower.WaitConnectedAsync(TestContext.Current.CancellationToken));
        Assert.True(_follower.HasStopped);
    }

    [Fact]
    public async Task An_unreadable_start_time_when_following_begins_refuses_the_launch_exit_8_before_any_eventAsync()
    {
        _ = _api.Identities(Is(100, start: null));
        _ = _api.Hangs(Connected(), Succeeded());

        LaunchRefusedException ex = await Assert.ThrowsAsync<LaunchRefusedException>(async () => await FollowAsync());

        Assert.Equal(LaunchRefused.ServerDown, ex.ExitCode);
        Assert.Empty(_api.CallsNamed("events"));
        _ = await Assert.ThrowsAsync<LaunchRefusedException>(async () => await _follower.WaitConnectedAsync(TestContext.Current.CancellationToken));
    }

    // ---- M3: a follower that dies ----

    [Fact]
    public async Task An_unexpected_exception_ends_the_follower_as_a_metering_failure_that_asks_for_the_stopAsync()
    {
        _ = _api.Drops(new InvalidOperationException("boom"), Connected(), Started());

        SessionEnd? end = await FollowAsync();

        Assert.Null(end);
        Assert.True(_follower.MeteringFailed);
        Assert.Equal([WorkerStop.MeteringFailure], _stops);
        Assert.Contains(_follower.Notes, n => n.Contains("InvalidOperationException", StringComparison.Ordinal) && n.Contains("boom", StringComparison.Ordinal));
        Assert.True(_follower.HasStopped);
        Assert.True(await _follower.WaitStoppedAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_log_that_cannot_be_written_does_not_end_the_followerAsync()
    {
        FakeSessionApi api = new FakeSessionApi(_clock).Drops(then: null, Connected(), Started()).Hangs(Connected(), Succeeded());
        SessionFollower follower = new(api, Root, _meter, new Outcome(), live: null, Model, _ => { }, _ => throw new IOException("disk full"), _clock);

        await _clock.RunAsync(async () => await follower.RunAsync(TestContext.Current.CancellationToken));

        Assert.Equal("succeeded", follower.End?.Outcome);
        Assert.False(follower.MeteringFailed);
    }

    // ---- M6: the client exits first ----

    [Theory]
    [InlineData("not running", false)]
    [InlineData("gone", false)]
    [InlineData("busy", true)]
    [InlineData("active", true)]
    [InlineData("ended", true)]
    [InlineData("unreadable", true)]
    public async Task A_client_that_exits_first_ends_the_run_crashed_only_when_its_session_is_not_runningAsync(string session, bool goesOn)
    {
        _api.State = session switch
        {
            "not running" or "active" => id => FakeSessionApi.NotRunning(id),
            "gone" => _ => null,
            "busy" => id => FakeSessionApi.Busy(id),
            "ended" => id => FakeSessionApi.Ended(id),
            _ => _ => throw new LaunchException("the opencode 2 server answered GET /api/session/ses_root with HTTP 503") { HttpStatus = 503 },
        };
        _api.Active = _ => session is "active";

        bool result = await _follower.ClientExitedAsync(3, TestContext.Current.CancellationToken);

        Assert.Equal(goesOn, result);
        if (goesOn)
        {
            Assert.Null(_follower.End);
            Assert.Empty(_api.CallsNamed("interrupt"));
        }
        else
        {
            Assert.Equal(new SessionEnd(SessionEnd.Crashed, "the run client exited with code 3 and the session is not running"), _follower.End);
            _ = Assert.Single(_api.CallsNamed("interrupt"));
        }
    }
}
