using System.Collections.Concurrent;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The watch's server loop when a round throws (#265, the review's minor 1): the last snapshot reads stale with the
/// failure's problem (never a fresh-looking row after a failed round), the connection the loop kept is disposed, and a
/// connection the failing round opened itself is disposed too.
/// </summary>
public sealed class StatusWatchFeedRoundTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>
    /// A clock whose wall time throws while <see cref="Fail"/> is set (the server round reads it for its wanted sessions).
    /// </summary>
    private sealed class FailingClock(FakeClock inner) : TimeProvider
    {
        private volatile bool _fail;

        public bool Fail
        {
            get => _fail;
            set => _fail = value;
        }

        public override long TimestampFrequency => inner.TimestampFrequency;

        public override TimeZoneInfo LocalTimeZone => inner.LocalTimeZone;

        public override DateTimeOffset GetUtcNow() => _fail ? throw new InvalidOperationException("harness: the round broke") : inner.GetUtcNow();

        public override long GetTimestamp() => inner.GetTimestamp();
    }

    // A new server listing ses_a, its event stream open until the end (so it asks for no round), noted in `opened`.
    private static FakeStatusServer Open(ConcurrentQueue<FakeStatusServer> opened)
    {
        FakeStatusServer server = new() { Events = t => StatusWatchFeedTests.HangingEventsAsync(t) };
        server.Sessions.Add(FakeStatusServer.Session("ses_a"));
        opened.Enqueue(server);
        return server;
    }

    /// <summary>
    /// A feed whose every open gives a new server (<see cref="Open"/>) and whose every sleep lasts until it ends: only a
    /// refresh request starts another round.
    /// </summary>
    private static WatchFeed Feed(ConcurrentQueue<FakeStatusServer> opened, TimeProvider clock, FakeProcRoot proc)
    {
        StatusSources sources = new(_ => Task.FromResult<IStatusServer>(Open(opened)), stateRoot: null, configProblem: null);
        StatusReader reader = new(proc.Fs, clock, FakeProcRoot.DefaultBoot);
        StatusScope.Listing first = StatusMergeTests.Listing(since: null);
        return new WatchFeed(sources, reader, first, () => Task.FromResult<StatusScope.Listing?>(first), TimeSpan.FromSeconds(7),
            async (_, t) => await Task.Delay(Timeout.InfiniteTimeSpan, TimeProvider.System, t));
    }

    private static bool Listed(FakeStatusServer server) => server.Asked.Any(a => a.StartsWith("/api/session?", StringComparison.Ordinal));

    [Fact]
    public async Task A_round_that_throws_marks_the_snapshot_stale_and_disposes_its_connectionsAsync()
    {
        ConcurrentQueue<FakeStatusServer> opened = new();
        FailingClock clock = new(new FakeClock(StatusDocs.Now));
        using FakeProcRoot proc = new();
        WatchFeed feed = Feed(opened, clock, proc);
        ServerSnapshot? fresh;
        ServerSnapshot? stale;
        FakeStatusServer[] servers;
        bool[] disposed;
        try
        {
            feed.Start(Token);
            await RealTime.UntilAsync(() => feed.Inputs().Server is { Answered: true } && opened.Count is 2, "the first snapshot and the event stream");
            fresh = feed.Inputs().Server;

            // Round 2 throws on the connection round 1 kept; round 3 opens one and throws too.
            clock.Fail = true;
            feed.RequestRefresh();
            await RealTime.UntilAsync(() => feed.Inputs().Server is { Answered: false }, "the stale snapshot");
            stale = feed.Inputs().Server;
            feed.RequestRefresh();
            await RealTime.UntilAsync(() => opened.Count is 3 && opened.Count(s => s.Disposed) is 2, "the third round's connection disposed");
            servers = [.. opened];
            disposed = [.. servers.Select(s => s.Disposed)];
        }
        finally
        {
            clock.Fail = false;
            await feed.DisposeAsync();
        }

        Assert.NotNull(fresh);
        Assert.NotNull(stale);
        Assert.Equal("the opencode 2 server's answer could not be used", stale.Problem);
        Assert.True(stale.Sessions.ContainsKey("ses_a"), "the last sessions are kept, stale");
        // The connection the snapshots used (the one asked for the listing) is disposed, and so is the third round's
        // (asked nothing); the one still open is the event stream's.
        int listed = Array.FindIndex(servers, s => Listed(s));
        Assert.True(listed >= 0 && disposed[listed], "the snapshots' connection was not disposed");
        Assert.Equal(1, servers.Count(s => Listed(s)));
        Assert.Equal(1, disposed.Count(d => !d));
    }
}
