using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The one table's merge (spec T1-T3, T8; plan P3-10) over hand-made run rows, a fake server's snapshot, open wakes and
/// Claude records: one row per run or session (a run joins its session by the session id its status.json recorded, and
/// the session is not listed again); the sessions no run joins (the launcher's, or any running or waiting; an idle one
/// of another tool only counted); the state a joined session gives a run; the scopes; the T8 marks (an undelivered wake
/// by undelivered.jsonl, by status.json's undelivered, by a pending wake whose launcher is dead, never while a pending
/// send is in flight; a budget-exceeded, no-usage or permission-denied run; reloadFailed); and a marked row is never cut
/// by the listing's window.
/// </summary>
public sealed class StatusMergeTests
{
    private const string Track = "repo";

    private static readonly DateTimeOffset _now = StatusDocs.Now;

    private static readonly StatusMerge.Scope _all = new(ExtraRows: true, Track: null);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>
    /// A run of the index: live (its launcher alive) in its worker phase, or ended <paramref name="endedAgo"/> ago in
    /// <paramref name="state"/>; owner track <see cref="Track"/>, the session id when given.
    /// </summary>
    internal static StatusRow Run(string id, string? session = null, string state = "running", TimeSpan? endedAgo = null, Action<JsonObject>? tweak = null)
    {
        bool live = endedAgo is null;
        DateTimeOffset? ended = live ? null : _now - endedAgo!.Value;
        JsonObject doc = StatusDocs.Make(id, phase: live ? "worker" : "done", worker: StatusDocs.Worker(), end: live ? null : StatusDocs.End(state, ended),
            startedAt: (ended ?? _now) - TimeSpan.FromMinutes(5));
        doc["run"]!["id"] = id;
        doc["run"]!["dir"] = "/runs/" + id;
        doc["run"]!["chain_id"] = id;
        doc["owner_track"] = Track;
        if (session is not null)
        {
            doc["session_id"] = session;
        }

        tweak?.Invoke(doc);
        return new StatusRow("/runs/" + id, id, state, live ? Liveness.Alive : Liveness.Gone, doc, "/runs/" + id, (ended ?? _now) - TimeSpan.FromMinutes(5), ended,
            Attention: false, Quiet: null);
    }

    internal static StatusScope.Listing Listing(TimeSpan? since, params StatusRow[] rows) =>
        new("test scope", [.. rows], since, OwnerColumn: false, Caller: null, "test", Note: null);

    internal static async Task<ServerSnapshot> SnapshotAsync(FakeStatusServer server, params string[] wanted)
    {
        ServerSnapshot snapshot = await new ServerSource(server, new FakeClock(_now)).ReadAsync(wanted, Token);
        return snapshot;
    }

    internal static StatusMerge.Inputs Inputs(ServerSnapshot? server, UndeliveredWakes? wakes = null, params ClaudeRecordSource.Record[] records) =>
        new(server, wakes ?? UndeliveredWakes.None, records);

    /// <summary>
    /// A line of undelivered.jsonl for the wake of <paramref name="run"/>.
    /// </summary>
    internal static string WakeLine(string run, string state, string id = "msg_lw0001") =>
        new JsonObject { ["id"] = id, ["state"] = state, ["track"] = Track, ["run"] = run, ["status"] = "success", ["at"] = StatusDocs.Stamp(_now) }.ToJsonString();

    private static UndeliveredWakes Wakes(params string[] lines) => new(UndeliveredWakes.OpenIn(lines), Problem: null);

    private static StatusRow Only(IEnumerable<StatusRow> rows, string name) => Assert.Single(rows, r => r.Name == name);

    private static StatusMerge.Cells CellsOf(StatusScope.Listing merged, StatusMerge.Inputs inputs, string name) =>
        Only(StatusMerge.Fill(merged.Rows, inputs), name).Unified!;

    [Fact]
    public async Task One_row_per_run_or_session_with_a_joined_session_not_listed_againAsync()
    {
        using FakeStatusServer server = new();
        server.Sessions.AddRange([
            FakeStatusServer.Session("ses_joined", FakeStatusServer.Meta(Track)),
            FakeStatusServer.Session("ses_orch", FakeStatusServer.Meta(Track, SessionMeta.Orchestrator, run: "20261202-000000-orch")),
            FakeStatusServer.Session("ses_tool_idle"),
            FakeStatusServer.Session("ses_tool_running"),
            FakeStatusServer.Session("ses_tool_waiting"),
        ]);
        _ = server.Active.Add("ses_joined");
        _ = server.Active.Add("ses_tool_running");
        server.Inbox["ses_tool_waiting"] = 1;
        StatusMerge.Inputs inputs = Inputs(await SnapshotAsync(server, "ses_joined"));

        StatusScope.Listing merged = StatusMerge.Merge(Listing(since: null, Run("run-a", "ses_joined"), Run("run-b")), inputs, _all);

        Assert.Equal(["run-a", "run-b", "20261202-000000-orch", "ses_tool_running", "ses_tool_waiting"], merged.Rows.Select(r => r.Name), StringComparer.Ordinal);
        Assert.DoesNotContain(merged.Rows, r => r.Session?.Id is "ses_joined" or "ses_tool_idle");
        Assert.Contains("1 idle opencode 2 sessions of other tools not shown", merged.Note, StringComparison.Ordinal);
        Assert.Same(inputs, merged.Unified);
        StatusMerge.Cells joined = CellsOf(merged, inputs, "run-a");
        Assert.Equal((Track, SessionMeta.Worker, "running"), (joined.Track, joined.Role, joined.State));
        StatusMerge.Cells orch = CellsOf(merged, inputs, "20261202-000000-orch");
        Assert.Equal((Track, SessionMeta.Orchestrator, "idle"), (orch.Track, orch.Role, orch.State));
        Assert.Equal("waiting", CellsOf(merged, inputs, "ses_tool_waiting").State);
    }

    public static TheoryData<string, string> JoinedStates
    {
        get
        {
            return new TheoryData<string, string>
            {
                { "active", "running" },
                { "interrupted", "interrupted" },
                { "failed", "failed" },
                { "succeeded", "idle" },
                { "unknown", "lost" },
                { "stale", "stale" },
            };
        }
    }

    [Theory]
    [MemberData(nameof(JoinedStates))]
    public async Task A_run_joined_to_its_session_shows_the_sessions_state_whatever_its_own_file_saysAsync(string session, string state)
    {
        using FakeStatusServer server = new();
        server.Sessions.Add(FakeStatusServer.Session("ses_x", FakeStatusServer.Meta(Track), outcome: session is "active" or "unknown" ? "succeeded" : session));
        if (session is "active")
        {
            _ = server.Active.Add("ses_x");
        }

        if (session is "unknown")
        {
            server.Sessions.Clear();
        }

        if (session is "stale")
        {
            server.Fail("/api/session/active");
        }

        StatusMerge.Inputs inputs = Inputs(await SnapshotAsync(server, "ses_x"));
        // The run's own file is a year old and says it ended in success: neither changes the state the session gives.
        StatusRow run = Run("run-x", "ses_x", "success", endedAgo: TimeSpan.FromDays(365), tweak: d => d["updated_at"] = StatusDocs.Stamp(_now - TimeSpan.FromDays(365)));

        StatusScope.Listing merged = StatusMerge.Merge(Listing(since: null, run), inputs, _all);

        StatusMerge.Cells cells = CellsOf(merged, inputs, "run-x");
        Assert.Equal(state, cells.State);
        Assert.Equal("success", cells.Verdict);
        Assert.Equal(Track, cells.Track);
    }

    [Theory]
    [InlineData("success", "idle")]
    [InlineData("error", "failed")]
    [InlineData(RunEnd.BudgetExceeded, "failed")]
    [InlineData(StatusStates.Lost, StatusStates.Lost)]
    [InlineData(StatusStates.Orphaned, StatusStates.Orphaned)]
    public async Task A_run_without_a_session_keeps_the_readers_state_and_an_ended_one_is_idle_or_failedAsync(string ended, string state)
    {
        using FakeStatusServer server = new();
        StatusMerge.Inputs inputs = Inputs(await SnapshotAsync(server));

        StatusScope.Listing merged = StatusMerge.Merge(Listing(since: null, Run("run-live"), Run("run-ended", state: ended, endedAgo: TimeSpan.FromMinutes(2))), inputs, _all);

        Assert.Equal("running", CellsOf(merged, inputs, "run-live").State);
        Assert.Equal(state, CellsOf(merged, inputs, "run-ended").State);
    }

    [Fact]
    public async Task A_stale_server_says_so_in_the_note_and_lists_no_session_rowAsync()
    {
        using FakeStatusServer server = new();
        server.Sessions.Add(FakeStatusServer.Session("ses_t", FakeStatusServer.Meta(Track)));
        server.Fail("/api/session?", "harness: no answer");
        StatusMerge.Inputs inputs = Inputs(await SnapshotAsync(server));

        StatusScope.Listing merged = StatusMerge.Merge(Listing(since: null, Run("run-a", "ses_t")), inputs, _all);

        Assert.Equal(["run-a"], merged.Rows.Select(r => r.Name), StringComparer.Ordinal);
        Assert.Contains("opencode 2 server stale: harness: no answer", merged.Note, StringComparison.Ordinal);
        Assert.Equal("stale", CellsOf(merged, inputs, "run-a").State);
    }

    [Fact]
    public async Task The_scope_decides_which_rows_of_the_other_sources_are_addedAsync()
    {
        using FakeStatusServer server = new();
        server.Sessions.AddRange([FakeStatusServer.Session("ses_mine", FakeStatusServer.Meta(Track)), FakeStatusServer.Session("ses_other", FakeStatusServer.Meta("other"))]);
        StatusMerge.Inputs inputs = Inputs(await SnapshotAsync(server));
        StatusScope.Listing listing = Listing(since: null, Run("run-a"));

        string[] Names(StatusMerge.Scope scope) => [.. StatusMerge.Merge(listing, inputs, scope).Rows.Select(r => r.Session?.Id ?? r.Name)];

        Assert.Equal(["run-a", "ses_mine", "ses_other"], Names(_all), StringComparer.Ordinal);
        Assert.Equal(["run-a", "ses_other"], Names(new StatusMerge.Scope(ExtraRows: true, "other")), StringComparer.Ordinal);
        Assert.Equal(["run-a"], Names(new StatusMerge.Scope(ExtraRows: false, Track: null)), StringComparer.Ordinal);
    }

    [Theory]
    [InlineData(new string[0], true, null)]
    [InlineData(new[] { "--all" }, true, null)]
    [InlineData(new[] { "--here" }, false, null)]
    [InlineData(new[] { "--run", "/x" }, false, null)]
    [InlineData(new[] { "--owner", "track:repo" }, true, "repo")]
    [InlineData(new[] { "--owner", "k:1" }, false, null)]
    public void ScopeOf_adds_all_rows_one_tracks_or_none(IReadOnlyList<string> args, bool extra, string? track)
    {
        StatusCommand.StatusArgs a = StatusCommand.Parse([.. args]);

        Assert.Equal(new StatusMerge.Scope(extra, track), StatusMerge.ScopeOf(a));
    }

    public static TheoryData<string, string?, bool, string[], bool> WakeCases
    {
        get
        {
            return new TheoryData<string, string?, bool, string[], bool>
            {
                // why, status.json wake, launcher alive, undelivered.jsonl lines, marked
                { "log: undelivered, no delivered line", null, false, [WakeLine("run-w", "undelivered")], true },
                { "log: undelivered then delivered", null, false, [WakeLine("run-w", "undelivered"), WakeLine("run-w", "delivered")], false },
                { "log: another run's wake", null, false, [WakeLine("run-other", "undelivered")], false },
                { "status.json undelivered", "undelivered", false, [], true },
                { "status.json undelivered, launcher alive", "undelivered", true, [], true },
                { "status.json pending, launcher dead", "pending", false, [], true },
                { "status.json pending, launcher alive, logged", "pending", true, [WakeLine("run-w", "undelivered")], false },
                { "status.json delivered, logged", "delivered", false, [WakeLine("run-w", "undelivered")], false },
                { "nothing", null, false, [], false },
            };
        }
    }

    [Theory]
    [MemberData(nameof(WakeCases))]
    public void An_undelivered_wake_marks_the_run_and_a_pending_send_in_flight_does_not(string why, string? wake, bool alive, IReadOnlyList<string> lines, bool marked)
    {
        StatusRow run = Run("run-w", state: alive ? "running" : "success", endedAgo: alive ? null : TimeSpan.FromMinutes(1), tweak: d => d["wake"] = wake);
        StatusMerge.Inputs inputs = Inputs(server: null, Wakes([.. lines]));

        StatusScope.Listing merged = StatusMerge.Merge(Listing(since: null, run), inputs, new StatusMerge.Scope(ExtraRows: false, Track: null));

        StatusRow row = Only(merged.Rows, "run-w");
        Assert.True(marked == row.Marks.Contains(StatusMerge.WakeMark, StringComparer.Ordinal), why);
        Assert.Equal(marked, row.Attention);
    }

    [Theory]
    [InlineData(RunEnd.BudgetExceeded, true)]
    [InlineData(RunEnd.NoUsage, true)]
    [InlineData(RunEnd.PermissionDenied, true)]
    [InlineData("success", false)]
    [InlineData("error", false)]
    [InlineData("timeout", false)]
    public void A_budget_exceeded_no_usage_or_permission_denied_run_is_marked(string state, bool marked)
    {
        StatusMerge.Inputs inputs = Inputs(server: null);

        StatusScope.Listing merged = StatusMerge.Merge(Listing(since: null, Run("run-e", state: state, endedAgo: TimeSpan.FromMinutes(1))), inputs, _all);

        StatusRow row = Only(merged.Rows, "run-e");
        string[] expected = marked ? [state] : [];
        Assert.Equal(expected, row.Marks, StringComparer.Ordinal);
        StatusMerge.Cells cells = CellsOf(merged, inputs, "run-e");
        Assert.Equal(marked, cells.Note.StartsWith("! " + state + "; ", StringComparison.Ordinal));
        Assert.Equal(marked, UnifiedTable.Cells(Only(StatusMerge.Fill(merged.Rows, inputs), "run-e"), _now)[8].EndsWith(" !", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ReloadFailed_marks_a_joined_run_and_a_session_row_and_a_null_one_does_notAsync()
    {
        using FakeStatusServer server = new();
        JsonObject failed = FakeStatusServer.Meta(Track);
        failed["reloadFailed"] = "the handoff could not be read";
        JsonObject failedOrch = FakeStatusServer.Meta(Track, SessionMeta.Orchestrator, run: "20261202-000000-orch");
        failedOrch["reloadFailed"] = true;
        JsonObject cleared = FakeStatusServer.Meta("other", SessionMeta.Orchestrator, run: "20261202-000000-clear");
        cleared["reloadFailed"] = null;
        server.Sessions.AddRange([FakeStatusServer.Session("ses_r", failed), FakeStatusServer.Session("ses_o", failedOrch), FakeStatusServer.Session("ses_c", cleared)]);
        StatusMerge.Inputs inputs = Inputs(await SnapshotAsync(server, "ses_r"));

        StatusScope.Listing merged = StatusMerge.Merge(Listing(since: null, Run("run-r", "ses_r")), inputs, _all);

        Assert.Equal([StatusMerge.ReloadMark], Only(merged.Rows, "run-r").Marks, StringComparer.Ordinal);
        StatusRow orch = Only(merged.Rows, "20261202-000000-orch");
        Assert.Equal([StatusMerge.ReloadMark], orch.Marks, StringComparer.Ordinal);
        Assert.True(orch.Attention);
        Assert.Empty(Only(merged.Rows, "20261202-000000-clear").Marks);
    }

    [Fact]
    public void An_open_wake_whose_run_the_index_no_longer_lists_is_a_row_of_its_own()
    {
        StatusMerge.Inputs inputs = Inputs(server: null, Wakes(WakeLine("run-listed", "undelivered", "msg_lw01"), WakeLine("run-gone", "undelivered", "msg_lw02")));

        StatusScope.Listing merged = StatusMerge.Merge(Listing(since: null, Run("run-listed")), inputs, _all);

        Assert.Equal(["run-listed", "run-gone"], merged.Rows.Select(r => r.Name), StringComparer.Ordinal);
        StatusRow wake = Only(merged.Rows, "run-gone");
        Assert.Equal("w:msg_lw02", wake.SourceKey);
        Assert.Equal([StatusMerge.WakeMark], wake.Marks, StringComparer.Ordinal);
        Assert.True(wake.Attention);
        Assert.Equal([StatusMerge.WakeMark], Only(merged.Rows, "run-listed").Marks, StringComparer.Ordinal);
    }

    [Fact]
    public void A_claude_record_is_a_row_and_makes_the_listing_the_one_table()
    {
        ClaudeRecordSource.Record record = new("/state/orchestrators/repo@.json", Track, "c0ffee", 4242, _now - TimeSpan.FromHours(1), StatusStates.Running, Problem: null);
        StatusMerge.Inputs inputs = Inputs(server: null, wakes: null, record);

        StatusScope.Listing merged = StatusMerge.Merge(Listing(since: null), inputs, _all);

        Assert.True(inputs.Unified);
        Assert.False(Inputs(server: null).Unified);
        StatusRow row = Assert.Single(merged.Rows);
        Assert.Equal("claude c0ffee", row.Name);
        StatusMerge.Cells cells = Only(StatusMerge.Fill(merged.Rows, inputs), "claude c0ffee").Unified!;
        Assert.Equal((Track, "claude", StatusStates.Running), (cells.Track, cells.Role, cells.State));
    }

    // Each mark on a run that ended three days ago, under a one-hour window: kept, while an unmarked run as old is hidden.
    public static TheoryData<string> Marks => [StatusMerge.WakeMark, RunEnd.BudgetExceeded, RunEnd.NoUsage, RunEnd.PermissionDenied];

    [Theory]
    [MemberData(nameof(Marks))]
    public void A_marked_row_is_never_cut_by_the_listings_window(string mark)
    {
        using FakeProcRoot proc = new();
        StatusReader reader = new(proc.Fs, new FakeClock(_now), FakeProcRoot.DefaultBoot);
        TimeSpan old = TimeSpan.FromDays(3);
        StatusRow marked = mark is StatusMerge.WakeMark
            ? Run("run-marked", state: "success", endedAgo: old, tweak: d => d["wake"] = UndeliveredLog.Undelivered)
            : Run("run-marked", state: mark, endedAgo: old);
        StatusRow plain = Run("run-plain", state: "success", endedAgo: old);
        StatusMerge.Inputs inputs = Inputs(server: null);

        StatusScope.Listing merged = StatusMerge.Merge(Listing(TimeSpan.FromHours(1), marked, plain), inputs, _all);
        StatusListing.Shown shown = StatusListing.Select(merged, reader, _now, startedAfter: null);

        Assert.Equal(["run-marked"], shown.Rows.Select(r => r.Name), StringComparer.Ordinal);
        Assert.Equal(1, shown.Hidden);
    }
}
