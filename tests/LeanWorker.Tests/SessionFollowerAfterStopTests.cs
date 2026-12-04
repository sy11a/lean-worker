using System.Text.Json.Nodes;
using Xunit;
using static LeanWorker.Tests.V2Events;

namespace LeanWorker.Tests;

/// <summary>
/// #249 (spec W2): <see cref="SessionFollower.MeterAfterStopAsync"/>, the one re-read of the root session's messages after
/// the stop of a run whose final turn steered. An assistant message the follower never saw is metered once; one it
/// metered (same id) is not counted again; a message without valid tokens, a failed read and a read past the bound each
/// become a note and never throw. One input token costs $1, so <see cref="Meter.Spent"/> is the sum of the input tokens.
/// </summary>
public sealed class SessionFollowerAfterStopTests : IDisposable
{
    private const string BookJson = """{ "rates": {"USD": 1}, "models": { "anthropic/m": { "input": 1000000, "output": 0 } } }""";

    private static readonly TimeSpan _bound = TimeSpan.FromSeconds(15);

    private readonly TimerClock _clock = new();
    private readonly FakeSessionApi _api;
    private readonly string _dir = Directory.CreateTempSubdirectory("lw-after-stop").FullName;
    private readonly Meter _meter;
    private readonly List<WorkerStop> _stops = [];
    private readonly List<string> _log = [];
    private readonly SessionFollower _follower;

    public SessionFollowerAfterStopTests()
    {
        _api = new FakeSessionApi(_clock);
        _meter = new Meter(PriceBook.FromJson(JsonNode.Parse(BookJson)!.AsObject()), "anthropic", _dir, budget: 1_000_000_000_000m, wrapUp: false, string.Empty);
        _follower = new SessionFollower(_api, Root, _meter, new Outcome(), live: null, Model, r =>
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
    /// The re-read after the stop, the fake clock moved until it returns; it never throws.
    /// </summary>
    private async Task MeterAfterStopAsync()
    {
        int notes = _follower.Notes.Count;
        await _clock.RunAsync(async () => await _follower.MeterAfterStopAsync(_bound));
        Assert.True(_follower.Notes.Count - notes <= 1, "more than one note from one re-read");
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
        _api.Messages[Root] = [Message("a1", 100), Message("a2", 1000)];

        await MeterAfterStopAsync();
        await MeterAfterStopAsync();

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
        _api.Messages[Root] = [Message("a1", 100)];

        await MeterAfterStopAsync();

        Assert.Equal(100m, _meter.Spent);
        _ = Assert.Single(_meter.Calls());
        Assert.Empty(_follower.Notes);
    }

    [Fact]
    public async Task A_message_without_valid_tokens_becomes_a_note_never_a_free_step_or_a_throwAsync()
    {
        await FollowAsync();
        _api.Messages[Root] = [Message("a1", 100), Message("a2", input: null)];

        await MeterAfterStopAsync();

        Assert.Equal(100m, _meter.Spent);
        _ = Assert.Single(_meter.Calls());
        string note = Assert.Single(_follower.Notes);
        Assert.Contains("1 model call(s) after the follower's end have no valid tokens; their spend is not metered", note, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_failed_read_becomes_a_note_and_never_throwsAsync()
    {
        await FollowAsync();
        _api.ReadMessages = (_, _) => throw new IOException("reset by peer");

        await MeterAfterStopAsync();

        Assert.Equal(100m, _meter.Spent);
        string note = Assert.Single(_follower.Notes);
        Assert.StartsWith("the budget cap's final turn: the session's messages could not be re-read after the stop", note, StringComparison.Ordinal);
        Assert.Contains("reset by peer", note, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_read_that_never_answers_is_cut_at_the_bound_and_becomes_a_noteAsync()
    {
        await FollowAsync();
        TimeSpan started = _clock.Now;
        _api.ReadMessages = async (_, token) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, TimeProvider.System, token);
            return [];
        };

        await MeterAfterStopAsync();

        Assert.Equal(_bound, _clock.Now - started);
        Assert.Equal(100m, _meter.Spent);
        string note = Assert.Single(_follower.Notes);
        Assert.StartsWith("the budget cap's final turn: the session's messages could not be re-read after the stop", note, StringComparison.Ordinal);
    }

    [Fact]
    public void The_late_turn_read_is_bounded_at_15_seconds() =>
        Assert.Equal(TimeSpan.FromSeconds(15), V2Client.LateTurnReadTimeout);
}
