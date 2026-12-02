using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// What `status --watch` on v2 draws from (spec T4; plan P3-10): EventOverlay (each event kind, a new session asks for a
/// snapshot, the state on top of the last snapshot, the changes a snapshot already holds dropped by Mark and Settle,
/// the session bound) and WatchFeed over a fake server with a sleep the test controls (the event stream reopened after
/// 1 s growing to 30 s, back to 1 s after a stream that lived longer than 30 s; a fresh snapshot after each drop; a
/// source that hangs never holds up a read of the feed, and its end waits at most 2 s for a loop; the end while the
/// event stream is open throws nothing).
/// </summary>
public sealed class StatusWatchFeedTests
{
    // The feed's interval: the sleeps of the index, files and server loops (each test's sleep tells them from the
    // event stream's pauses by it).
    private static readonly TimeSpan _interval = TimeSpan.FromSeconds(7);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static JsonObject Event(string type, string session, JsonObject? more = null)
    {
        JsonObject data = more ?? [];
        data["sessionID"] = session;
        return new JsonObject { ["type"] = type, ["data"] = data };
    }

    /// <summary>
    /// An event stream that stays open until its token is cancelled.
    /// </summary>
    internal static async IAsyncEnumerable<JsonObject> HangingEventsAsync([EnumeratorCancellation] CancellationToken token)
    {
        await Task.Delay(Timeout.InfiniteTimeSpan, TimeProvider.System, token);
        yield break;
    }

    [Fact]
    public void The_overlay_follows_each_event_kind_and_a_new_session_asks_for_a_snapshot()
    {
        FakeClock clock = new(StatusDocs.Now);
        EventOverlay overlay = new(clock);

        bool startedAsks = overlay.Apply(Event("session.execution.started", "ses_e"));
        EventOverlay.SessionEvents started = overlay.View()["ses_e"];
        clock.Advance(TimeSpan.FromSeconds(5));
        _ = overlay.Apply(Event("session.tool.input.started", "ses_e", new JsonObject { ["name"] = "bash" }));
        EventOverlay.SessionEvents tool = overlay.View()["ses_e"];
        _ = overlay.Apply(Event("session.tool.success", "ses_e"));
        string? backToStep = overlay.View()["ses_e"].Step;
        _ = overlay.Apply(Event("permission.asked", "ses_e", new JsonObject { ["id"] = "per_1" }));
        _ = overlay.Apply(Event("session.inbox.enqueued", "ses_e"));
        _ = overlay.Apply(Event("session.inbox.enqueued", "ses_e"));
        _ = overlay.Apply(Event("session.inbox.delivered", "ses_e"));
        _ = overlay.Apply(Event("session.usage.updated", "ses_e", new JsonObject { ["cost"] = 1.5 }));
        EventOverlay.SessionEvents waiting = overlay.View()["ses_e"];
        _ = overlay.Apply(Event("permission.replied", "ses_e", new JsonObject { ["requestID"] = "per_1" }));
        _ = overlay.Apply(Event("session.execution.interrupted", "ses_e"));
        EventOverlay.SessionEvents ended = overlay.View()["ses_e"];

        Assert.False(startedAsks);
        Assert.True(started.Active);
        Assert.Equal(string.Empty, started.Outcome);
        Assert.Equal(EventOverlay.StepText, started.Step);
        Assert.Equal(StatusDocs.Now, started.Since);
        Assert.Equal("bash", tool.Step);
        Assert.Equal(StatusDocs.Now + TimeSpan.FromSeconds(5), tool.Since);
        Assert.Equal(EventOverlay.StepText, backToStep);
        Assert.Equal(["per_1"], waiting.Asked, StringComparer.Ordinal);
        Assert.Equal(1, waiting.InboxDelta);
        Assert.Equal(1.5m, waiting.Cost);
        Assert.False(ended.Active);
        Assert.Equal("interrupted", ended.Outcome);
        Assert.Null(ended.Step);
        Assert.Equal(["per_1"], ended.Replied, StringComparer.Ordinal);
        Assert.Equal(10, overlay.Version);
        Assert.True(overlay.Apply(new JsonObject { ["type"] = "session.created", ["data"] = new JsonObject { ["id"] = "ses_new" } }));
    }

    [Fact]
    public async Task The_overlay_gives_the_state_on_top_of_the_last_snapshotAsync()
    {
        using FakeStatusServer server = new();
        server.Sessions.Add(FakeStatusServer.Session("ses_e", outcome: "failed"));
        ServerSnapshot snapshot = await StatusMergeTests.SnapshotAsync(server);
        EventOverlay overlay = new(new FakeClock(StatusDocs.Now));
        List<string> states = [StateOf(snapshot, overlay)];

        foreach (JsonObject ev in new[]
                 {
                     Event("session.execution.started", "ses_e"),
                     Event("permission.asked", "ses_e", new JsonObject { ["id"] = "per_9" }),
                     Event("permission.replied", "ses_e", new JsonObject { ["requestID"] = "per_9" }),
                     Event("session.execution.succeeded", "ses_e"),
                     Event("session.inbox.enqueued", "ses_e"),
                 })
        {
            _ = overlay.Apply(ev);
            states.Add(StateOf(snapshot, overlay));
        }

        Assert.Equal(["failed", "running", "waiting", "running", "idle", "waiting"], states, StringComparer.Ordinal);
    }

    private static string StateOf(ServerSnapshot snapshot, EventOverlay overlay) =>
        StatusMerge.SessionState("ses_e", snapshot, overlay.View().GetValueOrDefault("ses_e"));

    [Fact]
    public void A_snapshot_drops_the_changes_it_already_holds_and_keeps_the_later_ones_and_the_step()
    {
        EventOverlay overlay = new(new FakeClock(StatusDocs.Now));
        _ = overlay.Apply(Event("session.execution.started", "ses_e"));
        _ = overlay.Apply(Event("session.inbox.enqueued", "ses_e"));
        long mark = overlay.Mark();
        _ = overlay.Apply(Event("permission.asked", "ses_e", new JsonObject { ["id"] = "per_1" }));
        _ = overlay.Apply(Event("session.usage.updated", "ses_e", new JsonObject { ["cost"] = JsonNode.Parse("2") }));

        overlay.Settle(mark);

        EventOverlay.SessionEvents ev = overlay.View()["ses_e"];
        Assert.Null(ev.Active);
        Assert.Null(ev.Outcome);
        Assert.Equal(0, ev.InboxDelta);
        Assert.Equal(["per_1"], ev.Asked, StringComparer.Ordinal);
        Assert.Equal(2m, ev.Cost);
        Assert.Equal(EventOverlay.StepText, ev.Step);
    }

    [Fact]
    public void The_overlay_tracks_at_most_its_bound_of_sessions_and_asks_for_a_snapshot_beyond()
    {
        EventOverlay overlay = new(new FakeClock(StatusDocs.Now));
        for (int i = 0; i < EventOverlay.MaxSessions; i++)
        {
            Assert.False(overlay.Apply(Event("session.step.started", "ses_" + i.ToString(CultureInfo.InvariantCulture))));
        }

        Assert.True(overlay.Apply(Event("session.step.started", "ses_one_more")));
        Assert.False(overlay.Apply(Event("session.step.started", "ses_0")));
        Assert.Equal(EventOverlay.MaxSessions, overlay.View().Count);
    }

    /// <summary>
    /// A feed over <paramref name="server"/> (every open gives it) whose loops sleep through <paramref name="sleep"/>;
    /// the index is <paramref name="readIndex"/> (default: the empty first listing again).
    /// </summary>
    private static WatchFeed Feed(FakeStatusServer server, Func<TimeSpan, CancellationToken, Task> sleep, FakeClock clock, FakeProcRoot proc,
        Func<Task<StatusScope.Listing?>>? readIndex = null)
    {
        StatusSources sources = new(_ => Task.FromResult<IStatusServer>(server), stateRoot: null, configProblem: null);
        StatusReader reader = new(proc.Fs, clock, FakeProcRoot.DefaultBoot);
        StatusScope.Listing first = StatusMergeTests.Listing(since: null);
        return new WatchFeed(sources, reader, first, readIndex ?? (() => Task.FromResult<StatusScope.Listing?>(first)), _interval, sleep);
    }

    private static int ActiveReads(FakeStatusServer server) => server.Asked.Count(a => a is "/api/session/active");

    /// <summary>
    /// A sleep that records the event stream's pauses (any but the interval) and returns at once for the first
    /// <paramref name="free"/> of them; the interval's sleeps and every later pause last until the feed ends.
    /// </summary>
    private static Func<TimeSpan, CancellationToken, Task> Pauses(ConcurrentQueue<TimeSpan> pauses, int free)
    {
        return async (d, t) =>
        {
            if (d != _interval)
            {
                pauses.Enqueue(d);
                if (pauses.Count <= free)
                {
                    return;
                }
            }

            await Task.Delay(Timeout.InfiniteTimeSpan, TimeProvider.System, t);
        };
    }

    [Fact]
    public async Task A_dropped_event_stream_is_reopened_after_1_s_growing_to_30_sAsync()
    {
        using FakeStatusServer server = new();
        ConcurrentQueue<TimeSpan> pauses = new();
        using FakeProcRoot proc = new();
        WatchFeed feed = Feed(server, Pauses(pauses, free: 6), new FakeClock(StatusDocs.Now), proc);
        string? problem;
        await using (feed)
        {
            feed.Start(Token);
            await RealTime.UntilAsync(() => pauses.Count >= 7, "seven reopenings");
            problem = feed.EventsProblem;
        }

        double[] expected = [1, 2, 4, 8, 16, 30, 30];
        Assert.Equal("events: the stream ended", problem);
        Assert.Equal(expected, pauses.Take(7).Select(p => p.TotalSeconds));
    }

    [Fact]
    public async Task A_stream_that_lived_longer_than_30_s_is_reopened_after_1_s_againAsync()
    {
        FakeClock clock = new(StatusDocs.Now);
        int opens = 0;
        using FakeStatusServer server = new();
        server.Events = token => LivesAsync(clock, Interlocked.Increment(ref opens), token);
        ConcurrentQueue<TimeSpan> pauses = new();
        using FakeProcRoot proc = new();
        WatchFeed feed = Feed(server, Pauses(pauses, free: 3), clock, proc);
        await using (feed)
        {
            feed.Start(Token);
            await RealTime.UntilAsync(() => pauses.Count >= 4, "four reopenings");
        }

        // The streams: short, short, long (31 s), short.
        TimeSpan[] seen = [.. pauses.Take(4)];
        Assert.Equal(TimeSpan.FromSeconds(1), seen[2]);
        Assert.Equal(seen[2] * 2, seen[3]);
        Assert.True(seen[1] > seen[0]);
    }

    private static async IAsyncEnumerable<JsonObject> LivesAsync(FakeClock clock, int open, [EnumeratorCancellation] CancellationToken token)
    {
        await Task.Yield();
        token.ThrowIfCancellationRequested();
        if (open is 3)
        {
            clock.Advance(TimeSpan.FromSeconds(31));
        }

        yield break;
    }

    [Fact]
    public async Task A_dropped_stream_asks_for_a_fresh_snapshotAsync()
    {
        using FakeStatusServer server = new();
        int activeAtDrop = -1;
        server.Events = token => DropAfterFirstSnapshotAsync(server, n => activeAtDrop = n, token);
        ConcurrentQueue<TimeSpan> pauses = new();
        using FakeProcRoot proc = new();
        WatchFeed feed = Feed(server, Pauses(pauses, free: 0), new FakeClock(StatusDocs.Now), proc);
        bool answered;
        await using (feed)
        {
            feed.Start(Token);
            await RealTime.UntilAsync(() => ActiveReads(server) >= 2, "a snapshot after the drop");
            answered = feed.Inputs().Server is { Answered: true };
        }

        Assert.True(answered);
        Assert.Equal(1, activeAtDrop);
        _ = Assert.Single(pauses);
    }

    private static async IAsyncEnumerable<JsonObject> DropAfterFirstSnapshotAsync(FakeStatusServer server, Action<int> atDrop, [EnumeratorCancellation] CancellationToken token)
    {
        await RealTime.UntilAsync(() => ActiveReads(server) >= 1, "the first snapshot");
        await Task.Delay(TimeSpan.FromMilliseconds(100), TimeProvider.System, token);
        atDrop(ActiveReads(server));
        yield break;
    }

    [Fact]
    public async Task A_source_that_hangs_never_holds_up_a_read_of_the_feed_and_the_end_waits_at_most_2_sAsync()
    {
        using FakeStatusServer server = new();
        server.Hang("/api/session?", TimeProvider.System);
        server.Events = token => HangingEventsAsync(token);
        using FakeProcRoot proc = new();
        WatchFeed feed = Feed(server, async (_, t) => await Task.Delay(TimeSpan.FromMilliseconds(5), TimeProvider.System, t), new FakeClock(StatusDocs.Now), proc,
            async () =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, TimeProvider.System, CancellationToken.None);
                return null;
            });
        Stopwatch reads = new();
        Stopwatch end = new();
        StatusMerge.Inputs inputs = default!;
        StatusScope.Listing index = default!;
        try
        {
            await using (feed)
            {
                feed.Start(Token);
                await RealTime.UntilAsync(() => feed.Version > 0 && server.Asked.Length > 0, "the first file read and the hung list call");
                reads.Start();
                inputs = feed.Inputs();
                index = feed.Index;
                reads.Stop();
                end.Start();
            }
        }
        catch (OperationCanceledException)
        {
            // The end's throw with the stream open is its own test (The_end_of_the_feed_while_the_event_stream_is_open_throws_nothing);
            // this one is about the time it takes.
        }

        end.Stop();
        Assert.Null(inputs.Server);
        Assert.Empty(index.Rows);
        Assert.True(reads.Elapsed < TimeSpan.FromSeconds(1), "a read of the feed waited " + reads.Elapsed.TotalSeconds.ToString("F1", CultureInfo.InvariantCulture) + " s");
        Assert.InRange(end.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(6));
    }

    [Fact]
    public async Task The_end_of_the_feed_while_the_event_stream_is_open_throws_nothingAsync()
    {
        using FakeStatusServer server = new();
        int opened = 0;
        server.Events = token =>
        {
            _ = Interlocked.Increment(ref opened);
            return HangingEventsAsync(token);
        };
        using FakeProcRoot proc = new();
        WatchFeed feed = Feed(server, Pauses(new ConcurrentQueue<TimeSpan>(), free: 0), new FakeClock(StatusDocs.Now), proc);
        Stopwatch end = new();
        OperationCanceledException? thrown = null;
        try
        {
            await using (feed)
            {
                feed.Start(Token);
                await RealTime.UntilAsync(() => Volatile.Read(ref opened) is 1 && ActiveReads(server) is 1, "the open stream and the first snapshot");
                end.Start();
            }
        }
        catch (OperationCanceledException ex)
        {
            thrown = ex;
        }

        Assert.Null(thrown);
        Assert.True(end.Elapsed < TimeSpan.FromSeconds(3), "the end took " + end.Elapsed.TotalSeconds.ToString("F1", CultureInfo.InvariantCulture) + " s");
    }
}
