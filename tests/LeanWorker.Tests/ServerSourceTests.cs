using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The opencode 2 server as a `status` source (spec T1, T3; plan P3-10) through a fake server (the IStatusServer seam):
/// the I7 paging of the root sessions (later pages send only their cursor, a repeated cursor and the page bound end it
/// with a note); each T3 state (running from the active set, waiting from an inbox item or an open permission request,
/// idle, interrupted, failed by outcome or by a busy left without idle, lost on a 404 lookup); a failed or misshapen
/// list or active read makes the whole snapshot stale (never lost, nothing looked up); one deadline of 10 s per
/// snapshot (TimerClock, exact); a failed sub-read drops only its item and is counted in the note; and no state comes
/// from a time or a file's age.
/// </summary>
public sealed class ServerSourceTests
{
    private const string FirstPage = "/api/session?parentID=null&archived=false&limit=50";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static FakeClock NewClock() => new(StatusDocs.Now);

    private static async Task<ServerSnapshot> ReadAsync(FakeStatusServer server, ServerSource.Limits? limits = null, params string[] wanted)
    {
        ServerSnapshot snapshot = await new ServerSource(server, NewClock(), limits).ReadAsync(wanted, Token);
        return snapshot;
    }

    private static string State(ServerSnapshot snapshot, string id) => StatusMerge.SessionState(id, snapshot, ev: null);

    private static JsonObject Page(string? next, params JsonObject[] sessions)
    {
        return new JsonObject
        {
            ["data"] = new JsonArray([.. sessions.Cast<JsonNode?>()]),
            ["cursor"] = next is null ? null : new JsonObject { ["next"] = next },
        };
    }

    private static ServerSource.Limits LimitsWith(int maxPages = 100, int maxProbes = 64, int parallel = 4) =>
        new(TimeSpan.FromSeconds(10), maxPages, maxProbes, MaxLocations: 16, parallel);

    private static string[] ListCalls(FakeStatusServer server) => [.. server.Asked.Where(a => a.StartsWith("/api/session?", StringComparison.Ordinal))];

    [Fact]
    public async Task The_root_sessions_are_read_page_by_page_and_a_later_page_sends_only_its_cursorAsync()
    {
        using FakeStatusServer server = new();
        server.Answer(FirstPage, Page("c 1", FakeStatusServer.Session("ses_1")));
        server.Answer("/api/session?cursor=c%201&limit=50", Page("c2", FakeStatusServer.Session("ses_2")));
        server.Answer("/api/session?cursor=c2&limit=50", Page(next: null, FakeStatusServer.Session("ses_3")));

        ServerSnapshot snapshot = await ReadAsync(server);

        Assert.True(snapshot.Answered);
        Assert.Equal([FirstPage, "/api/session?cursor=c%201&limit=50", "/api/session?cursor=c2&limit=50"], ListCalls(server), StringComparer.Ordinal);
        Assert.Equal(["ses_1", "ses_2", "ses_3"], snapshot.Sessions.Keys.Order(StringComparer.Ordinal), StringComparer.Ordinal);
        Assert.Null(snapshot.Note);
    }

    [Fact]
    public async Task An_empty_page_ends_the_listing_even_with_a_cursorAsync()
    {
        using FakeStatusServer server = new();
        server.Answer(FirstPage, Page("c1", FakeStatusServer.Session("ses_1")));
        server.Answer("/api/session?cursor=c1&limit=50", Page("c2"));

        ServerSnapshot snapshot = await ReadAsync(server);

        Assert.Equal(2, ListCalls(server).Length);
        Assert.Equal(["ses_1"], snapshot.Sessions.Keys, StringComparer.Ordinal);
    }

    [Fact]
    public async Task A_repeated_cursor_ends_the_listing_with_a_noteAsync()
    {
        using FakeStatusServer server = new();
        server.Answer(FirstPage, Page("c1", FakeStatusServer.Session("ses_1")));
        server.Answer("/api/session?cursor=c1&limit=50", Page("c1", FakeStatusServer.Session("ses_2")));

        ServerSnapshot snapshot = await ReadAsync(server);

        Assert.True(snapshot.Answered);
        Assert.Equal(2, ListCalls(server).Length);
        Assert.Equal(["ses_1", "ses_2"], snapshot.Sessions.Keys.Order(StringComparer.Ordinal), StringComparer.Ordinal);
        Assert.Contains("the same session cursor twice", snapshot.Note, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_listing_stops_at_the_page_bound_with_a_note_and_the_pages_read_keptAsync()
    {
        using FakeStatusServer server = new();
        int page = 0;
        server.Route("/api/session?", _ =>
        {
            string n = Interlocked.Increment(ref page).ToString(System.Globalization.CultureInfo.InvariantCulture);
            return Task.FromResult<JsonNode?>(Page("c" + n, FakeStatusServer.Session("ses_p" + n)));
        });

        ServerSnapshot snapshot = await ReadAsync(server, LimitsWith(maxPages: 3));

        Assert.True(snapshot.Answered);
        Assert.Equal(3, ListCalls(server).Length);
        Assert.Equal(["ses_p1", "ses_p2", "ses_p3"], snapshot.Sessions.Keys.Order(StringComparer.Ordinal), StringComparer.Ordinal);
        Assert.Contains("more than 150 root sessions; the first 3 pages shown", snapshot.Note, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Listed_items_without_a_usable_id_and_archived_ones_are_left_out_and_countedAsync()
    {
        using FakeStatusServer server = new();
        JsonObject archived = FakeStatusServer.Session("ses_arch");
        // Parsed as the wire gives it (a JsonValue built from a long is not read as a double).
        archived["time"]!["archived"] = JsonNode.Parse("1700000001000");
        server.Answer(FirstPage, new JsonObject
        {
            ["data"] = new JsonArray(FakeStatusServer.Session("ses_ok"), archived, new JsonObject { ["id"] = 5 }, new JsonObject { ["id"] = "not-a-session" }, "text", null),
        });

        ServerSnapshot snapshot = await ReadAsync(server);

        Assert.Equal(["ses_ok"], snapshot.Sessions.Keys, StringComparer.Ordinal);
        Assert.Contains("5 listed sessions not usable", snapshot.Note, StringComparison.Ordinal);
    }

    /// <summary>
    /// One server holding a session in each T3 state: running, waiting (inbox), waiting (permission, even while
    /// running), idle, interrupted, failed (outcome), failed (busy without idle, not active: cut by a restart), idle
    /// again (busy then idle), a session the run index names that the server does not know (404: lost) and one it
    /// finds archived (shown by its lookup, not lost).
    /// </summary>
    private static FakeStatusServer StatesServer()
    {
        FakeStatusServer server = new();
        server.Sessions.AddRange([
            FakeStatusServer.Session("ses_running"),
            FakeStatusServer.Session("ses_inbox"),
            FakeStatusServer.Session("ses_permission"),
            FakeStatusServer.Session("ses_idle"),
            FakeStatusServer.Session("ses_interrupted", outcome: "interrupted"),
            FakeStatusServer.Session("ses_failed", outcome: "failed"),
            FakeStatusServer.Session("ses_cut", busy: 1_700_000_002_000, idle: 1_700_000_001_000),
            FakeStatusServer.Session("ses_done", busy: 1_700_000_001_000, idle: 1_700_000_002_000),
            FakeStatusServer.Session("ses_odd_outcome", outcome: "exploded"),
        ]);
        _ = server.Active.Add("ses_running");
        _ = server.Active.Add("ses_permission");
        server.Inbox["ses_inbox"] = 2;
        server.Permissions.Add(("per_1", "ses_permission"));
        server.Lookup["ses_archived"] = FakeStatusServer.Session("ses_archived");
        return server;
    }

    [Theory]
    [InlineData("ses_running", "running")]
    [InlineData("ses_inbox", "waiting")]
    [InlineData("ses_permission", "waiting")]
    [InlineData("ses_idle", "idle")]
    [InlineData("ses_interrupted", "interrupted")]
    [InlineData("ses_failed", "failed")]
    [InlineData("ses_cut", "failed")]
    [InlineData("ses_done", "idle")]
    [InlineData("ses_odd_outcome", "idle")]
    [InlineData("ses_gone", "lost")]
    [InlineData("ses_archived", "idle")]
    [InlineData("ses_never_asked", "stale")]
    public async Task Each_session_gets_its_T3_stateAsync(string id, string state)
    {
        using FakeStatusServer server = StatesServer();

        ServerSnapshot snapshot = await ReadAsync(server, limits: null, "ses_gone", "ses_archived", "ses_running");

        Assert.True(snapshot.Answered);
        Assert.Equal(state, State(snapshot, id));
    }

    [Fact]
    public async Task Only_the_ids_the_listing_lacks_are_looked_up_and_a_404_is_the_one_unknownAsync()
    {
        using FakeStatusServer server = StatesServer();

        // ses_cut is wanted (a row shows it), so its restart cut gets the second look.
        ServerSnapshot snapshot = await ReadAsync(server, limits: null, "ses_gone", "ses_archived", "ses_running", "ses_gone", "ses_cut");

        string[] lookups = [.. server.Asked.Where(a => a.StartsWith("/api/session/ses_", StringComparison.Ordinal) && !a.EndsWith("/inbox", StringComparison.Ordinal))];
        // #265 m2: besides the ids the listing lacks, only the restart cut (ses_cut) is looked up, once, as its second look.
        Assert.Equal(["/api/session/ses_archived", "/api/session/ses_cut", "/api/session/ses_gone"], lookups.Order(StringComparer.Ordinal), StringComparer.Ordinal);
        Assert.Equal(["ses_gone"], snapshot.Unknown, StringComparer.Ordinal);
        Assert.True(snapshot.Sessions.ContainsKey("ses_archived"));
    }

    [Fact]
    public async Task The_inbox_is_read_only_for_sessions_not_running_and_orchestrators_firstAsync()
    {
        using FakeStatusServer server = new();
        server.Sessions.AddRange([
            FakeStatusServer.Session("ses_w", FakeStatusServer.Meta("repo")),
            FakeStatusServer.Session("ses_o", FakeStatusServer.Meta("repo", SessionMeta.Orchestrator)),
            FakeStatusServer.Session("ses_active"),
        ]);
        _ = server.Active.Add("ses_active");

        _ = await ReadAsync(server, LimitsWith(maxProbes: 1));

        Assert.Equal(["/api/session/ses_o/inbox"], server.Asked.Where(a => a.EndsWith("/inbox", StringComparison.Ordinal)), StringComparer.Ordinal);
    }

    [Fact]
    public async Task The_inbox_slots_go_to_the_launchers_and_the_joined_sessions_before_other_tools_and_the_rest_read_staleAsync()
    {
        // M1: two inbox reads. Other tools' sessions come first in the listing and by id, yet the slots go to the
        // launcher's session (a track) and the joined run's; the running one needs none. The skipped ones may be
        // waiting unseen (ses_0tool is): stale, never idle.
        using FakeStatusServer server = new();
        server.Sessions.AddRange([
            FakeStatusServer.Session("ses_0tool"),
            FakeStatusServer.Session("ses_1tool"),
            FakeStatusServer.Session("ses_tracked", FakeStatusServer.Meta("repo")),
            FakeStatusServer.Session("ses_joined"),
            FakeStatusServer.Session("ses_active"),
        ]);
        _ = server.Active.Add("ses_active");
        server.Inbox["ses_0tool"] = 1;

        ServerSnapshot snapshot = await ReadAsync(server, LimitsWith(maxProbes: 2), "ses_joined");

        string[] inboxes = [.. server.Asked.Where(a => a.EndsWith("/inbox", StringComparison.Ordinal)).Order(StringComparer.Ordinal)];
        Assert.Equal(["/api/session/ses_joined/inbox", "/api/session/ses_tracked/inbox"], inboxes, StringComparer.Ordinal);
        // m-a: the running session's inbox is not read either: it is recorded unchecked, not counted while it runs.
        Assert.Equal(["ses_0tool", "ses_1tool", "ses_active"], snapshot.InboxUnchecked.Order(StringComparer.Ordinal), StringComparer.Ordinal);
        Assert.Empty(snapshot.PermissionsUnchecked);
        Assert.Equal(2, snapshot.UncheckedCount);
        Assert.False(snapshot.WaitingUnchecked("ses_active", active: true));
        Assert.True(snapshot.WaitingUnchecked("ses_active", active: false));
        Assert.Equal(("stale", "stale"), (State(snapshot, "ses_0tool"), State(snapshot, "ses_1tool")));
        Assert.Equal(("idle", "idle", "running"), (State(snapshot, "ses_tracked"), State(snapshot, "ses_joined"), State(snapshot, "ses_active")));
    }

    [Fact]
    public async Task The_permission_locations_go_to_the_running_sessions_first_and_a_session_past_the_bound_reads_staleAsync()
    {
        // M1: one location besides the default. ses_0tool's directory comes first in the listing and by id; the running
        // sessions' come first by rank, the first of them by id takes the slot. Running or idle, a session whose location
        // was not read may be waiting on a permission: stale.
        using FakeStatusServer server = new();
        server.Sessions.AddRange([
            FakeStatusServer.Session("ses_0tool", directory: "/work/tool"),
            FakeStatusServer.Session("ses_act_a", directory: "/work/a"),
            FakeStatusServer.Session("ses_act_b", directory: "/work/b"),
        ]);
        _ = server.Active.Add("ses_act_a");
        _ = server.Active.Add("ses_act_b");

        ServerSnapshot snapshot = await ReadAsync(server, new ServerSource.Limits(TimeSpan.FromSeconds(10), MaxPages: 100, MaxProbes: 64, MaxLocations: 1, Parallel: 4));

        string[] permissionReads = [.. server.Asked.Where(a => a.StartsWith("/api/permission/request", StringComparison.Ordinal)).Order(StringComparer.Ordinal)];
        Assert.Equal(["/api/permission/request", "/api/permission/request?location%5Bdirectory%5D=%2Fwork%2Fa"], permissionReads, StringComparer.Ordinal);
        Assert.Equal(["ses_0tool", "ses_act_b"], snapshot.PermissionsUnchecked.Order(StringComparer.Ordinal), StringComparer.Ordinal);
        Assert.Equal("running", State(snapshot, "ses_act_a"));
        Assert.Equal("stale", State(snapshot, "ses_act_b"));
        Assert.Equal("stale", State(snapshot, "ses_0tool"));
        Assert.Equal(2, snapshot.UncheckedCount);
    }

    [Fact]
    public async Task A_joined_runs_archived_session_found_by_its_lookup_gets_its_waiting_readsAsync()
    {
        // M1: the lookups come first, so an archived session a run joins is covered by the inbox read too.
        using FakeStatusServer server = new();
        server.Lookup["ses_archived"] = FakeStatusServer.Archived(FakeStatusServer.Session("ses_archived"));
        server.Inbox["ses_archived"] = 1;

        ServerSnapshot snapshot = await ReadAsync(server, limits: null, "ses_archived");

        Assert.Contains("/api/session/ses_archived/inbox", server.Asked, StringComparer.Ordinal);
        Assert.Empty(snapshot.InboxUnchecked);
        Assert.Equal("waiting", State(snapshot, "ses_archived"));
    }

    [Fact]
    public async Task Permissions_are_read_for_the_default_location_and_each_directory_and_counted_once_per_requestAsync()
    {
        using FakeStatusServer server = new();
        server.Sessions.AddRange([
            FakeStatusServer.Session("ses_a", directory: "/work/a"),
            FakeStatusServer.Session("ses_b", directory: "/work/b b"),
            FakeStatusServer.Session("ses_c", directory: "/work/a"),
        ]);
        server.Permissions.Add(("per_1", "ses_a"));

        ServerSnapshot snapshot = await ReadAsync(server);

        string[] permissionReads = [.. server.Asked.Where(a => a.StartsWith("/api/permission/request", StringComparison.Ordinal))];
        Assert.Equal(["/api/permission/request", "/api/permission/request?location%5Bdirectory%5D=%2Fwork%2Fa", "/api/permission/request?location%5Bdirectory%5D=%2Fwork%2Fb%20b"],
            permissionReads.Order(StringComparer.Ordinal), StringComparer.Ordinal);
        Assert.Equal(["per_1"], snapshot.PermissionsOf("ses_a"), StringComparer.Ordinal);
        Assert.Equal("waiting", State(snapshot, "ses_a"));
    }

    // Each way the list or the active read can fail: a refusal, a wrong shape, a 404, another exception.
    private static readonly Dictionary<string, Action<FakeStatusServer>> _mainFailures = new(StringComparer.Ordinal)
    {
        ["list throws"] = s => s.Fail("/api/session?", "harness: the list is refused"),
        ["list not an object"] = s => s.Answer("/api/session?", new JsonArray(1)),
        ["list data not an array"] = s => s.Answer("/api/session?", new JsonObject { ["data"] = "x" }),
        ["list 404"] = s => s.Answer("/api/session?", node: null),
        ["list other exception"] = s => s.Route("/api/session?", _ => throw new HttpRequestException("harness: reset")),
        ["active throws"] = s => s.Fail("/api/session/active", "harness: the active set is refused"),
        ["active data an array"] = s => s.Answer("/api/session/active", new JsonObject { ["data"] = new JsonArray() }),
        ["active 404"] = s => s.Answer("/api/session/active", node: null),
    };

    public static TheoryData<string> FailedMainReads => [.. _mainFailures.Keys];

    [Theory]
    [MemberData(nameof(FailedMainReads))]
    public async Task A_failed_list_or_active_read_makes_every_row_stale_never_lost_and_looks_nothing_upAsync(string how)
    {
        using FakeStatusServer server = StatesServer();
        _mainFailures[how](server);

        ServerSnapshot snapshot = await ReadAsync(server, limits: null, "ses_gone", "ses_running");

        Assert.False(snapshot.Answered, how);
        Assert.NotNull(snapshot.Problem);
        Assert.Empty(snapshot.Unknown);
        Assert.Empty(snapshot.Sessions);
        Assert.Equal("stale", State(snapshot, "ses_gone"));
        Assert.Equal("stale", State(snapshot, "ses_running"));
        Assert.DoesNotContain(server.Asked, a => a.StartsWith("/api/session/ses_", StringComparison.Ordinal) || a.StartsWith("/api/permission", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_problem_of_a_failed_read_is_the_launchers_own_message_or_a_fixed_textAsync()
    {
        using FakeStatusServer refused = new();
        refused.Fail("/api/session?", "GET /api/session answered 401\u001b[31m");
        using FakeStatusServer reset = new();
        reset.Route("/api/session?", _ => throw new InvalidOperationException("secret-detail"));

        ServerSnapshot first = await ReadAsync(refused);
        ServerSnapshot second = await ReadAsync(reset);

        Assert.StartsWith("GET /api/session answered 401", first.Problem, StringComparison.Ordinal);
        Assert.DoesNotContain("\u001b", first.Problem, StringComparison.Ordinal);
        Assert.Equal("the opencode 2 server's answer could not be used", second.Problem);
    }

    [Fact]
    public async Task A_list_that_never_answers_ends_the_snapshot_stale_at_exactly_10_secondsAsync()
    {
        TimerClock clock = new();
        using FakeStatusServer server = StatesServer();
        server.Hang("/api/session?", clock);
        ServerSnapshot? snapshot = null;

        await clock.RunAsync(async () => snapshot = await new ServerSource(server, clock).ReadAsync(["ses_gone"], Token));

        Assert.Equal(TimeSpan.FromSeconds(10), clock.Now);
        Assert.False(snapshot!.Answered);
        Assert.Equal("the opencode 2 server did not answer in time", snapshot.Problem);
        Assert.Equal("stale", State(snapshot, "ses_gone"));
    }

    [Fact]
    public async Task A_sub_read_that_never_answers_costs_the_snapshot_10_seconds_and_drops_only_its_itemAsync()
    {
        TimerClock clock = new();
        using FakeStatusServer server = StatesServer();
        server.Hang("/api/session/ses_idle/inbox", clock);
        ServerSnapshot? snapshot = null;

        // ses_cut is wanted (a row shows it), so its restart cut gets the second look.
        await clock.RunAsync(async () => snapshot = await new ServerSource(server, clock).ReadAsync(["ses_gone", "ses_cut"], Token));

        Assert.Equal(TimeSpan.FromSeconds(10), clock.Now);
        Assert.True(snapshot!.Answered);
        // #265 m2: the deadline is spent, so the restart cut's second look (its lookup and the active set's re-read)
        // fails too: both counted, and ses_cut reads stale, never failed.
        Assert.Equal("3 server reads failed or did not answer in time; 1 sessions left busy could not be checked again (shown stale)", snapshot.Note);
        Assert.Equal(["ses_cut"], snapshot.CutUnchecked, StringComparer.Ordinal);
        Assert.Equal("stale", State(snapshot, "ses_cut"));
        Assert.Equal("waiting", State(snapshot, "ses_inbox"));
        // M1: the inbox never read may hold an item: never idle with confidence.
        Assert.Equal("stale", State(snapshot, "ses_idle"));
        // m-a: the running sessions' inboxes (not read) are recorded too; only ses_idle counts while they run.
        Assert.Equal(["ses_idle", "ses_permission", "ses_running"], snapshot.InboxUnchecked.Order(StringComparer.Ordinal), StringComparer.Ordinal);
        Assert.Equal(1, snapshot.UncheckedCount);
        Assert.Equal("running", State(snapshot, "ses_running"));
        Assert.Equal("lost", State(snapshot, "ses_gone"));
    }

    [Fact]
    public async Task The_callers_cancellation_is_thrown_not_turned_into_a_stale_snapshotAsync()
    {
        using FakeStatusServer server = StatesServer();
        using CancellationTokenSource cancel = new();
        server.Route("/api/session?", async token =>
        {
            await cancel.CancelAsync();
            token.ThrowIfCancellationRequested();
            return null;
        });

        _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await new ServerSource(server, NewClock()).ReadAsync([], cancel.Token));
    }

    public static TheoryData<string> FailedSubReads => ["/api/session/ses_inbox/inbox", "/api/permission/request?location", "/api/session/ses_gone"];

    [Theory]
    [MemberData(nameof(FailedSubReads))]
    public async Task A_failed_sub_read_drops_only_its_item_and_is_counted_in_the_noteAsync(string path)
    {
        using FakeStatusServer server = StatesServer();
        server.Inbox["ses_idle"] = 1;
        server.Fail(path);

        ServerSnapshot snapshot = await ReadAsync(server, limits: null, "ses_gone");

        Assert.True(snapshot.Answered);
        Assert.Equal("1 server reads failed or did not answer in time", snapshot.Note);
        Assert.Equal(9, snapshot.Sessions.Count);
        // M1: the session whose inbox read failed is not called idle: stale.
        Assert.Equal(path.EndsWith("ses_inbox/inbox", StringComparison.Ordinal) ? "stale" : "waiting", State(snapshot, "ses_inbox"));
        Assert.Equal("waiting", State(snapshot, "ses_idle"));
        Assert.Equal("waiting", State(snapshot, "ses_permission"));
        Assert.Equal(path.EndsWith("ses_gone", StringComparison.Ordinal) ? "stale" : "lost", State(snapshot, "ses_gone"));
    }

    [Fact]
    public async Task A_lookup_answering_another_session_or_no_session_is_counted_never_shown_or_lostAsync()
    {
        using FakeStatusServer server = new();
        server.Lookup["ses_asked"] = FakeStatusServer.Session("ses_other");
        server.Answer("/api/session/ses_junk", new JsonObject { ["data"] = "junk" });

        ServerSnapshot snapshot = await ReadAsync(server, limits: null, "ses_asked", "ses_junk");

        Assert.Equal("2 server reads failed or did not answer in time", snapshot.Note);
        Assert.Empty(snapshot.Sessions);
        Assert.Equal("stale", State(snapshot, "ses_asked"));
        Assert.Equal("stale", State(snapshot, "ses_junk"));
    }

    [Fact]
    public async Task No_state_comes_from_a_time_or_the_clockAsync()
    {
        FakeClock clock = NewClock();
        using FakeStatusServer server = new();
        // Times from 1970 and from far ahead: neither makes a session stale, lost or idle.
        JsonObject ancient = FakeStatusServer.Session("ses_ancient", busy: 1, idle: 0);
        ancient["time"]!["updated"] = 0;
        JsonObject future = FakeStatusServer.Session("ses_future");
        future["time"]!["updated"] = 253_402_300_799_999d;
        server.Sessions.AddRange([ancient, future]);
        _ = server.Active.Add("ses_ancient");

        ServerSnapshot snapshot = await new ServerSource(server, clock).ReadAsync([], Token);
        string[] before = [State(snapshot, "ses_ancient"), State(snapshot, "ses_future")];
        clock.Advance(TimeSpan.FromDays(400));
        string[] after = [State(snapshot, "ses_ancient"), State(snapshot, "ses_future")];

        Assert.Equal(["running", "idle"], before, StringComparer.Ordinal);
        Assert.Equal(before, after, StringComparer.Ordinal);
    }
}
