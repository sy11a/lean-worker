using System.Text.Json.Nodes;
using Xunit;
using static LeanWorker.Tests.V2Events;

namespace LeanWorker.Tests;

/// <summary>
/// #249 (spec W2): <see cref="SessionFollower.MeterAfterStopAsync"/>, the one re-read of the root session's messages after
/// the stop of a run whose final turn steered. An assistant message the follower never saw is metered once; one it
/// metered (same id) is not counted again; a message without valid tokens, a failed read and a read past the bound each
/// become a note and never throw. M2: it reads only once the session is idle (interrupted once more if still active),
/// a session active through the bound or unreadable is a still-running line and nothing is read, an unfinished message
/// is noted and not metered, and only the meter moves. One input token costs $1, so <see cref="Meter.Spent"/> is the
/// sum of the input tokens.
/// </summary>
public sealed class SessionFollowerAfterStopTests : IDisposable
{
    private const string BookJson = """{ "rates": {"USD": 1}, "models": { "anthropic/m": { "input": 1000000, "output": 0 } } }""";

    private static readonly TimeSpan _bound = TimeSpan.FromSeconds(15);

    private readonly TimerClock _clock = new();
    private readonly FakeSessionApi _api;
    private readonly string _dir = Directory.CreateTempSubdirectory("lw-after-stop").FullName;
    private readonly Meter _meter;
    private readonly Outcome _outcome = new();
    private readonly List<WorkerStop> _stops = [];
    private readonly List<string> _log = [];
    private readonly SessionFollower _follower;

    public SessionFollowerAfterStopTests()
    {
        _api = new FakeSessionApi(_clock);
        _meter = new Meter(PriceBook.FromJson(JsonNode.Parse(BookJson)!.AsObject()), "anthropic", _dir, budget: 1_000_000_000_000m, wrapUp: false, string.Empty);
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

    /// <summary>
    /// Follows a session whose one root step a1 (100 tokens) the follower meters, to its end.
    /// </summary>
    private async Task FollowAsync()
    {
        _ = _api.Hangs(Connected(), Started(), StepStarted(Root, "a1"), StepEnded(Root, "a1", 100), Succeeded());
        await _clock.RunAsync(async () => await _follower.RunAsync(TestContext.Current.CancellationToken));
        Assert.Equal(100m, _meter.Spent);
    }

    /// <summary>
    /// The re-read after the stop, the fake clock moved until it returns; it never throws. Its still-running line, or
    /// null once the session was idle.
    /// </summary>
    private async Task<string?> MeterAfterStopAsync()
    {
        int notes = _follower.Notes.Count;
        string? running = null;
        await _clock.RunAsync(async () => running = await _follower.MeterAfterStopAsync(_bound));
        Assert.True(_follower.Notes.Count - notes <= 1, "more than one note from one re-read");
        return running;
    }

    /// <summary>
    /// M2: the session is idle at the re-read (not in the active list), so it reads at once.
    /// </summary>
    private void Idle() => _api.Active = _ => false;

    private static string StillRunning(string why) =>
        $"the opencode 2 session {Root} was still running after the stop (the budget cap's final turn, before the re-read): {why}; a turn the steer started is not metered";

    /// <summary>
    /// A message list that yields <paramref name="items"/> and then throws <paramref name="failure"/> (a read failing
    /// part way through the re-read's loop).
    /// </summary>
    private sealed class FailsAfter(IReadOnlyList<JsonObject> items, Exception failure) : IReadOnlyList<JsonObject>
    {
        public int Count => items.Count + 1;

        public JsonObject this[int index] => index < items.Count ? items[index] : throw failure;

        public IEnumerator<JsonObject> GetEnumerator()
        {
            foreach (JsonObject item in items)
            {
                yield return item;
            }

            throw failure;
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private static JsonObject Unfinished(string id, long input)
    {
        JsonObject message = Message(id, input);
        _ = message.Remove("finish");
        return message;
    }

    private string[] Logged()
    {
        lock (_log)
        {
            return [.. _log];
        }
    }

    [Fact]
    public async Task An_assistant_message_the_follower_never_saw_is_metered_once_and_one_it_metered_is_not_counted_againAsync()
    {
        await FollowAsync();
        Idle();
        _api.Messages[Root] = [Message("a1", 100), Message("a2", 1000)];

        Assert.Null(await MeterAfterStopAsync());
        Assert.Null(await MeterAfterStopAsync());

        Assert.Equal(1100m, _meter.Spent);
        Assert.Equal(2, _meter.Calls().Count);
        Assert.Empty(_follower.Notes);
        Assert.False(_follower.MeteringFailed);
        Assert.Empty(_stops);
        _ = Assert.Single(Logged(), l => l.Contains("1 model call(s) the follower did not see metered after the stop", StringComparison.Ordinal));
        Assert.Equal(2, _api.CallsNamed("messages").Count);
    }

    [Fact]
    public async Task A_re_read_with_nothing_new_meters_nothing_and_notes_nothingAsync()
    {
        await FollowAsync();
        Idle();
        _api.Messages[Root] = [Message("a1", 100)];

        Assert.Null(await MeterAfterStopAsync());

        Assert.Equal(100m, _meter.Spent);
        _ = Assert.Single(_meter.Calls());
        Assert.Empty(_follower.Notes);
    }

    [Fact]
    public async Task A_message_without_valid_tokens_becomes_a_note_never_a_free_step_or_a_throwAsync()
    {
        await FollowAsync();
        Idle();
        _api.Messages[Root] = [Message("a1", 100), Message("a2", input: null)];

        Assert.Null(await MeterAfterStopAsync());

        Assert.Equal(100m, _meter.Spent);
        _ = Assert.Single(_meter.Calls());
        string note = Assert.Single(_follower.Notes);
        Assert.Contains("1 model call(s) after the follower's end have no valid tokens; their spend is not metered", note, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_failed_read_becomes_a_note_and_never_throwsAsync()
    {
        await FollowAsync();
        Idle();
        _api.ReadMessages = (_, _) => throw new IOException("reset by peer");

        Assert.Null(await MeterAfterStopAsync());

        Assert.Equal(100m, _meter.Spent);
        string note = Assert.Single(_follower.Notes);
        Assert.StartsWith("the budget cap's final turn: the session's messages could not be re-read after the stop (0 model call(s) metered before the failure)", note, StringComparison.Ordinal);
        Assert.Contains("reset by peer", note, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_read_that_never_answers_is_cut_at_the_bound_and_becomes_a_noteAsync()
    {
        await FollowAsync();
        Idle();
        TimeSpan started = _clock.Now;
        _api.ReadMessages = async (_, token) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, TimeProvider.System, token);
            return [];
        };

        Assert.Null(await MeterAfterStopAsync());

        Assert.Equal(_bound, _clock.Now - started);
        Assert.Equal(100m, _meter.Spent);
        string note = Assert.Single(_follower.Notes);
        Assert.StartsWith("the budget cap's final turn: the session's messages could not be re-read after the stop", note, StringComparison.Ordinal);
    }

    // ---- M2 (#249): idle first, finished messages only, the meter only ----

    [Fact]
    public async Task A_session_still_active_is_interrupted_exactly_once_more_and_read_once_it_is_idleAsync()
    {
        await FollowAsync();
        int polls = 0;
        _api.Active = _ => Interlocked.Increment(ref polls) <= 3;
        _api.Messages[Root] = [Message("a1", 100), Message("a2", 1000)];
        int interrupts = _api.CallsNamed("interrupt").Count;
        int actives = _api.CallsNamed("active").Count;
        TimeSpan started = _clock.Now;

        Assert.Null(await MeterAfterStopAsync());

        Assert.Equal(interrupts + 1, _api.CallsNamed("interrupt").Count);
        Assert.Equal(actives + 4, _api.CallsNamed("active").Count);
        Assert.Equal(TimeSpan.FromSeconds(3), _clock.Now - started);
        _ = Assert.Single(_api.CallsNamed("messages"));
        Assert.Equal(1100m, _meter.Spent);
        _ = Assert.Single(Logged(), l => l.Equals("the budget cap's final turn: the session is still active after the stop; interrupting it again before the re-read", StringComparison.Ordinal));
        Assert.Empty(_follower.Notes);
    }

    [Fact]
    public async Task An_idle_session_is_read_at_once_without_another_interruptAsync()
    {
        await FollowAsync();
        Idle();
        int interrupts = _api.CallsNamed("interrupt").Count;
        TimeSpan started = _clock.Now;

        Assert.Null(await MeterAfterStopAsync());

        Assert.Equal(interrupts, _api.CallsNamed("interrupt").Count);
        Assert.Equal(TimeSpan.Zero, _clock.Now - started);
        _ = Assert.Single(_api.CallsNamed("messages"));
    }

    [Fact]
    public async Task A_session_active_through_the_bound_is_a_still_running_line_and_nothing_is_readAsync()
    {
        await FollowAsync();
        _api.Active = _ => true;
        _api.Messages[Root] = [Message("a1", 100), Message("a2", 1000)];
        int interrupts = _api.CallsNamed("interrupt").Count;
        TimeSpan started = _clock.Now;

        string? running = await MeterAfterStopAsync();

        Assert.Equal(StillRunning("it was still active after 15 s"), running);
        Assert.Equal(_bound, _clock.Now - started);
        Assert.Equal(interrupts + 1, _api.CallsNamed("interrupt").Count);
        Assert.Empty(_api.CallsNamed("messages"));
        Assert.Equal(100m, _meter.Spent);
        Assert.Empty(_follower.Notes);
        Assert.Contains(running, Logged(), StringComparer.Ordinal);
    }

    [Fact]
    public async Task A_state_read_that_throws_is_a_still_running_line_and_nothing_is_readAsync()
    {
        await FollowAsync();
        _api.Active = _ => throw new IOException("reset\nby peer");
        _api.Messages[Root] = [Message("a1", 100), Message("a2", 1000)];

        string? running = await MeterAfterStopAsync();

        Assert.Equal(StillRunning("its state could not be read: reset\\u000Aby peer"), running);
        Assert.Empty(_api.CallsNamed("messages"));
        Assert.Equal(100m, _meter.Spent);
        Assert.Empty(_follower.Notes);
    }

    [Fact]
    public async Task An_unfinished_message_is_noted_and_not_metered_and_a_later_re_read_meters_it_once_finishedAsync()
    {
        await FollowAsync();
        Idle();
        _api.Messages[Root] = [Message("a1", 100), Unfinished("a2", 1000), Message("a3", 10)];

        Assert.Null(await MeterAfterStopAsync());

        Assert.Equal(110m, _meter.Spent);
        Assert.Equal(2, _meter.Calls().Count);
        string note = Assert.Single(_follower.Notes);
        Assert.Equal("the budget cap's final turn: 1 model call(s) after the follower's end were not finished when re-read; their spend is not metered", note);

        // Not marked as counted: once finished, it is metered.
        _api.Messages[Root] = [Message("a1", 100), Message("a2", 1000), Message("a3", 10)];
        Assert.Null(await MeterAfterStopAsync());
        Assert.Equal(1110m, _meter.Spent);
    }

    [Fact]
    public async Task The_re_read_updates_the_meter_only_not_the_turns_or_the_last_stepAsync()
    {
        await FollowAsync();
        Idle();
        long turns = _outcome.Turns;
        string? reason = _outcome.LastStepReason;
        long output = _outcome.LastStepOutput;
        JsonObject late = Message("a2", 1000);
        late["finish"] = "length";
        Assert.NotEqual("length", reason, StringComparer.Ordinal);
        _api.Messages[Root] = [Message("a1", 100), late];

        Assert.Null(await MeterAfterStopAsync());

        Assert.Equal(1100m, _meter.Spent);
        Assert.Equal(turns, _outcome.Turns);
        Assert.Equal(reason, _outcome.LastStepReason);
        Assert.Equal(output, _outcome.LastStepOutput);
        Assert.Empty(_stops);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task A_read_failing_after_n_metered_names_nAsync(int metered)
    {
        await FollowAsync();
        Idle();
        List<JsonObject> before = [Message("a1", 100), .. Enumerable.Range(2, metered).Select(i => Message("a" + i.ToString(System.Globalization.CultureInfo.InvariantCulture), 1000))];
        _api.ReadMessages = (_, _) => Task.FromResult<IReadOnlyList<JsonObject>>(new FailsAfter(before, new InvalidOperationException("cut")));

        Assert.Null(await MeterAfterStopAsync());

        Assert.Equal(100m + (1000m * metered), _meter.Spent);
        string note = Assert.Single(_follower.Notes);
        Assert.Equal(
            $"the budget cap's final turn: the session's messages could not be re-read after the stop ({metered.ToString(System.Globalization.CultureInfo.InvariantCulture)} model call(s) metered before the failure), so a turn the steer started may not be metered: cut",
            note);
    }

    [Fact]
    public void The_late_turn_read_is_bounded_at_15_seconds() =>
        Assert.Equal(TimeSpan.FromSeconds(15), V2Client.LateTurnReadTimeout);
}
