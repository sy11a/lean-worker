using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The waiting reads a session may lack (P3-10 follow-up review m-a, m-b). m-a: a session running at the snapshot has
/// its inbox unread; an event that ends its execution asks the feed for a snapshot, and until it lands the session (a
/// run joined to it) reads stale, "waiting not checked", never idle. m-b: a permission list longer than MaxItems is cut,
/// and its location's sessions are recorded unchecked (stale), not read; a list of exactly MaxItems is read whole.
/// </summary>
public sealed class ServerSourceUncheckedTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static JsonObject Event(string type, string session) =>
        new() { ["type"] = type, ["data"] = new JsonObject { ["sessionID"] = session } };

    [Theory]
    [InlineData("session.execution.succeeded")]
    [InlineData("session.execution.failed")]
    [InlineData("session.execution.interrupted")]
    public void An_ended_execution_asks_for_a_snapshot(string type)
    {
        EventOverlay overlay = new(new FakeClock(StatusDocs.Now));
        bool startedAsks = overlay.Apply(Event("session.execution.started", "ses_e"));

        bool endedAsks = overlay.Apply(Event(type, "ses_e"));

        Assert.False(startedAsks);
        Assert.True(endedAsks);
        Assert.False(overlay.View()["ses_e"].Active);
    }

    [Fact]
    public async Task A_run_whose_session_ran_at_the_snapshot_reads_stale_once_an_event_ends_its_executionAsync()
    {
        using FakeStatusServer server = new();
        server.Sessions.Add(FakeStatusServer.Session("ses_w", FakeStatusServer.Meta("repo", run: "run-a")));
        _ = server.Active.Add("ses_w");
        // An item queued while it ran: its inbox is not read while it runs.
        server.Inbox["ses_w"] = 1;
        ServerSnapshot snapshot = await StatusMergeTests.SnapshotAsync(server, "ses_w");
        EventOverlay overlay = new(new FakeClock(StatusDocs.Now));
        bool asks = overlay.Apply(Event("session.execution.succeeded", "ses_w"));
        StatusMerge.Inputs inputs = StatusMergeTests.Inputs(snapshot) with { Events = overlay.View() };

        StatusScope.Listing merged = StatusMerge.Merge(StatusMergeTests.Listing(since: null, StatusMergeTests.Run("run-a", "ses_w")), inputs, new StatusMerge.Scope(ExtraRows: true, Track: null));
        StatusMerge.Cells run = Assert.Single(StatusMerge.Fill(merged.Rows, inputs), r => r.Name is "run-a").Unified!;

        Assert.True(asks);
        Assert.DoesNotContain("/api/session/ses_w/inbox", server.Asked, StringComparer.Ordinal);
        Assert.Contains("ses_w", snapshot.InboxUnchecked);
        Assert.Equal(StatusStates.Running, StatusMerge.SessionState("ses_w", snapshot, ev: null));
        Assert.Equal(StatusStates.Stale, StatusMerge.SessionState("ses_w", snapshot, overlay.View()["ses_w"]));
        Assert.Equal(StatusStates.Stale, run.State);
        Assert.StartsWith(StatusMerge.UncheckedNote, run.Note, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_feed_reads_a_snapshot_when_an_event_ends_an_executionAsync()
    {
        using FakeStatusServer server = new();
        server.Sessions.Add(FakeStatusServer.Session("ses_e"));
        _ = server.Active.Add("ses_e");
        server.Events = token => EndsAfterFirstSnapshotAsync(server, token);
        using FakeProcRoot proc = new();
        WatchFeed feed = NewFeed(server, proc);
        string? problem = "(not read)";
        try
        {
            await using (feed)
            {
                feed.Start(Token);
                await RealTime.UntilAsync(() => ActiveReads(server) >= 2, "a snapshot after the execution ended");
                problem = feed.EventsProblem;
            }
        }
        catch (OperationCanceledException)
        {
            // The end of the feed with the stream open is StatusWatchFeedTests' own test; this one is about the ask.
        }

        // The stream was still open: the snapshot came from the event, not from a drop.
        Assert.Null(problem);
    }

    /// <summary>
    /// A feed over <paramref name="server"/> with an empty index whose every sleep (the interval's, a reopening's)
    /// lasts until its end: only an ask reads the server again.
    /// </summary>
    private static WatchFeed NewFeed(FakeStatusServer server, FakeProcRoot proc)
    {
        StatusSources sources = new(_ => Task.FromResult<IStatusServer>(server), stateRoot: null, configProblem: null);
        StatusReader reader = new(proc.Fs, new FakeClock(StatusDocs.Now), FakeProcRoot.DefaultBoot);
        StatusScope.Listing first = StatusMergeTests.Listing(since: null);
        return new WatchFeed(sources, reader, first, () => Task.FromResult<StatusScope.Listing?>(first), TimeSpan.FromSeconds(7),
            async (_, t) => await Task.Delay(Timeout.InfiniteTimeSpan, TimeProvider.System, t));
    }

    private static int ActiveReads(FakeStatusServer server) => server.Asked.Count(a => a is "/api/session/active");

    private static async IAsyncEnumerable<JsonObject> EndsAfterFirstSnapshotAsync(FakeStatusServer server, [EnumeratorCancellation] CancellationToken token)
    {
        await RealTime.UntilAsync(() => ActiveReads(server) >= 1, "the first snapshot");
        yield return Event("session.execution.succeeded", "ses_e");
        await Task.Delay(Timeout.InfiniteTimeSpan, TimeProvider.System, token);
    }

    [Theory]
    [InlineData(ServerSource.MaxItems, false)]
    [InlineData(ServerSource.MaxItems + 1, true)]
    public async Task A_permission_list_cut_at_its_bound_leaves_its_locations_sessions_uncheckedAsync(int count, bool cut)
    {
        ServerSnapshot snapshot = await WithPermissionsAtAAsync(count);

        string[] expected = cut ? ["ses_a"] : [];
        Assert.True(snapshot.Answered);
        Assert.Equal(expected, snapshot.PermissionsUnchecked.Order(StringComparer.Ordinal), StringComparer.Ordinal);
        Assert.Equal(cut ? StatusStates.Stale : StatusStates.Idle, StatusMerge.SessionState("ses_a", snapshot, ev: null));
        Assert.Equal(StatusStates.Idle, StatusMerge.SessionState("ses_b", snapshot, ev: null));
        Assert.Equal(cut ? 1 : 0, snapshot.UncheckedCount);
        // The requests before the cut are still recorded.
        Assert.Equal(Math.Min(count, ServerSource.MaxItems), snapshot.PermissionsOf("ses_other").Count);
    }

    /// <summary>
    /// A snapshot of the sessions ses_a (in /work/a) and ses_b (in /work/b) where /work/a's permission list holds
    /// <paramref name="count"/> requests of another session (ses_a's could be past a cut).
    /// </summary>
    private static async Task<ServerSnapshot> WithPermissionsAtAAsync(int count)
    {
        using FakeStatusServer server = new();
        server.Sessions.AddRange([FakeStatusServer.Session("ses_a", directory: "/work/a"), FakeStatusServer.Session("ses_b", directory: "/work/b")]);
        JsonArray data = [];
        for (int i = 0; i < count; i++)
        {
            data.Add(new JsonObject { ["id"] = "per_" + i.ToString(CultureInfo.InvariantCulture), ["sessionID"] = "ses_other" });
        }

        server.Answer("/api/permission/request?location%5Bdirectory%5D=%2Fwork%2Fa", new JsonObject { ["data"] = data });
        ServerSnapshot snapshot = await new ServerSource(server, new FakeClock(StatusDocs.Now)).ReadAsync(Array.Empty<string>(), Token);
        return snapshot;
    }
}
