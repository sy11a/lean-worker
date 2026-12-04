using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// #265 m2: a session left busy without idle and not in the active set (a restart cut, S6) is called failed only when a
/// second look agrees: it is looked up again and the active set read once more. One that the lookup shows ended since
/// is idle, one the second active read shows running is running, and one the second look cannot settle (its lookup a
/// 404) reads stale with a header count, never failed.
/// </summary>
public sealed class ServerSourceCutTests
{
    private const double Busy = 1_700_000_002_000;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static async Task<ServerSnapshot> ReadAsync(FakeStatusServer server)
    {
        ServerSnapshot snapshot = await new ServerSource(server, new FakeClock(StatusDocs.Now)).ReadAsync([], Token);
        return snapshot;
    }

    private static string State(ServerSnapshot snapshot) => StatusMerge.SessionState("ses_cut", snapshot, ev: null);

    // The root listing answers this session alone; the lookups keep answering from server.Sessions.
    private static void ListedAs(FakeStatusServer server, JsonObject session) =>
        server.Answer("/api/session?", new JsonObject { ["data"] = new JsonArray(session), ["cursor"] = null });

    private static FakeStatusServer CutServer()
    {
        FakeStatusServer server = new();
        server.Sessions.Add(FakeStatusServer.Session("ses_cut", busy: Busy, idle: Busy - 1000));
        return server;
    }

    [Fact]
    public async Task A_cut_the_second_look_agrees_with_is_failed_after_one_lookup_and_a_second_active_readAsync()
    {
        using FakeStatusServer server = CutServer();

        ServerSnapshot snapshot = await ReadAsync(server);

        Assert.Equal(StatusStates.Failed, State(snapshot));
        Assert.Equal(1, server.Asked.Count(a => a is "/api/session/ses_cut"));
        Assert.Equal(2, server.Asked.Count(a => a is "/api/session/active"));
        Assert.Empty(snapshot.CutUnchecked);
        Assert.Null(snapshot.Note);
    }

    [Fact]
    public async Task A_turn_that_ended_between_the_reads_is_idle_not_failedAsync()
    {
        using FakeStatusServer server = CutServer();
        // The listing shows the cut; the lookup after the active read finds the turn ended (idle after busy).
        ListedAs(server, FakeStatusServer.Session("ses_cut", busy: Busy, idle: Busy - 1000));
        server.Sessions[0] = FakeStatusServer.Session("ses_cut", busy: Busy, idle: Busy + 1000);

        ServerSnapshot snapshot = await ReadAsync(server);

        Assert.Equal(StatusStates.Idle, State(snapshot));
        Assert.False(snapshot.Sessions["ses_cut"].BusyWithoutIdle);
        Assert.Empty(snapshot.CutUnchecked);
    }

    [Fact]
    public async Task A_session_the_second_active_read_shows_running_is_runningAsync()
    {
        using FakeStatusServer server = CutServer();
        int reads = 0;
        server.Route("/api/session/active", _ =>
        {
            JsonObject data = Interlocked.Increment(ref reads) is 1 ? [] : new JsonObject { ["ses_cut"] = new JsonObject { ["since"] = 1 } };
            return Task.FromResult<JsonNode?>(new JsonObject { ["data"] = data });
        });

        ServerSnapshot snapshot = await ReadAsync(server);

        Assert.Equal(2, reads);
        Assert.Equal(StatusStates.Running, State(snapshot));
        Assert.Contains("ses_cut", snapshot.Active);
    }

    [Fact]
    public async Task A_cut_whose_second_look_cannot_settle_it_reads_stale_with_a_header_countAsync()
    {
        using FakeStatusServer server = CutServer();
        // The listing shows the cut; its lookup is a 404 (gone since).
        ListedAs(server, FakeStatusServer.Session("ses_cut", busy: Busy, idle: Busy - 1000));
        server.Sessions.Clear();

        ServerSnapshot snapshot = await ReadAsync(server);

        Assert.Equal(StatusStates.Stale, State(snapshot));
        Assert.Equal(["ses_cut"], snapshot.CutUnchecked, StringComparer.Ordinal);
        Assert.Equal("1 sessions left busy could not be checked again (shown stale)", snapshot.Note);
    }

    [Fact]
    public async Task Past_the_lookup_bound_a_cut_is_not_looked_up_again_and_reads_staleAsync()
    {
        using FakeStatusServer server = CutServer();
        server.Sessions.Add(FakeStatusServer.Session("ses_cut2", busy: Busy, idle: Busy - 1000));
        ServerSource.Limits limits = new(TimeSpan.FromSeconds(10), MaxPages: 100, MaxProbes: 1, MaxLocations: 16, Parallel: 4);

        ServerSnapshot snapshot = await new ServerSource(server, new FakeClock(StatusDocs.Now), limits).ReadAsync([], Token);

        // By id: ses_cut gets the one second look (and agrees: failed); ses_cut2 is past the bound.
        Assert.Equal(StatusStates.Failed, State(snapshot));
        Assert.Equal(StatusStates.Stale, StatusMerge.SessionState("ses_cut2", snapshot, ev: null));
        Assert.Equal(["ses_cut2"], snapshot.CutUnchecked, StringComparer.Ordinal);
        Assert.DoesNotContain("/api/session/ses_cut2", server.Asked, StringComparer.Ordinal);
    }
}
