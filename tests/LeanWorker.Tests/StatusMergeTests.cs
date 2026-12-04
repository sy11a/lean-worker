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
        ServerSnapshot snapshot = await new ServerSource(server, new FakeClock(_now), limits: null, ServerSourceFillTests.Home).ReadAsync(wanted, Token);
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
            FakeStatusServer.Session("ses_joined", FakeStatusServer.Meta(Track, run: "run-a")),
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
        server.Sessions.Add(FakeStatusServer.Session("ses_x", FakeStatusServer.Meta(Track, run: "run-x"), outcome: session is "active" or "unknown" ? "succeeded" : session));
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
        JsonObject failed = FakeStatusServer.Meta(Track, run: "run-r");
        failed["reloadFailed"] = "the handoff could not be read";
        JsonObject failedOrch = FakeStatusServer.Meta(Track, SessionMeta.Orchestrator, run: "20261202-000000-orch");
        failedOrch["reloadFailed"] = true;
        JsonObject cleared = FakeStatusServer.Meta("other", SessionMeta.Orchestrator, run: "20261202-000000-clear");
        cleared["reloadFailed"] = null;
        server.Sessions.AddRange([FakeStatusServer.Session("ses_r", failed), FakeStatusServer.Session("ses_o", failedOrch), FakeStatusServer.Session("ses_c", cleared)]);
        StatusMerge.Inputs inputs = Inputs(await SnapshotAsync(server, "ses_r"));

        StatusScope.Listing merged = StatusMerge.Merge(Listing(since: null, Run("run-r", "ses_r")), inputs, _all);

        // P3-13: the mark names the cause when the metadata gives one (a string reloadFailed is the cause itself).
        Assert.Equal([StatusMerge.ReloadMark + " (the handoff could not be read)"], Only(merged.Rows, "run-r").Marks, StringComparer.Ordinal);
        StatusRow orch = Only(merged.Rows, "20261202-000000-orch");
        // `true` names no cause; the fake server answers no plugin list, so the live orchestrators get the location mark.
        Assert.Equal([StatusMerge.ReloadMark, OrchestratorReads.ReloadInactiveMark], orch.Marks, StringComparer.Ordinal);
        Assert.True(orch.Attention);
        Assert.Equal([OrchestratorReads.ReloadInactiveMark], Only(merged.Rows, "20261202-000000-clear").Marks, StringComparer.Ordinal);
    }

    // ---- P3-13: an orchestrator row's fill, the reloadFailed cause, the location plugin mark

    private const string Work = "/work/repo";

    /// <summary>
    /// A live orchestrator session <paramref name="id"/> of <see cref="Track"/>, its run <paramref name="run"/>, with
    /// <paramref name="reloadFailed"/> in its metadata when given.
    /// </summary>
    private static JsonObject Orchestrator(string id, string run, JsonNode? reloadFailed = null)
    {
        JsonObject meta = FakeStatusServer.Meta(Track, SessionMeta.Orchestrator, run: run);
        _ = meta.Remove("runDir");
        meta["handoff"] = Work + "/.lean-worker/handoff.md";
        if (reloadFailed is not null)
        {
            meta["reloadFailed"] = reloadFailed;
        }

        return FakeStatusServer.Session(id, meta, directory: Work);
    }

    /// <summary>
    /// The location's plugin list showing lean-worker-reload active (P3-12's fixture shape).
    /// </summary>
    internal static JsonObject ReloadActive(string directory, string status = "active")
    {
        return new()
        {
            ["location"] = new JsonObject { ["directory"] = directory },
            ["data"] = new JsonArray(new JsonObject
            {
                ["source"] = new JsonObject { ["type"] = "local", ["path"] = "/v2/plugins/" + V2WorkerChecks.ReloadName },
                ["state"] = new JsonObject { ["status"] = status },
            }),
        };
    }

    [Theory]
    [InlineData("{\"at\":\"2026-12-03T00:10:00.000Z\",\"cause\":\"no-handoff\"}", "reload failed (no-handoff)")]
    [InlineData("{\"at\":\"t\",\"cause\":\"successor-create\"}", "reload failed (successor-create)")]
    [InlineData("{\"cause\":\"successor-first-step\"}", "reload failed (successor-first-step)")]
    [InlineData("{\"at\":\"t\"}", "reload failed")]
    [InlineData("true", "reload failed")]
    public async Task R4_an_orchestrator_rows_reloadFailed_mark_names_its_cause_in_the_marks_and_the_noteAsync(string value, string mark)
    {
        using FakeStatusServer server = new();
        server.Sessions.Add(Orchestrator("ses_o", "20261203-000000-orch", JsonNode.Parse(value)));
        server.Answer(OrchestratorReads.PluginsPath(Work), ReloadActive(Work));
        StatusMerge.Inputs inputs = Inputs(await SnapshotAsync(server));

        StatusScope.Listing merged = StatusMerge.Merge(Listing(since: null), inputs, _all);

        StatusRow row = Only(merged.Rows, "20261203-000000-orch");
        Assert.Equal([mark], row.Marks, StringComparer.Ordinal);
        Assert.True(row.Attention);
        Assert.Contains(mark, CellsOf(merged, inputs, "20261203-000000-orch").Note, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_orchestrator_rows_fill_is_its_newest_finished_step_over_its_models_divisor_and_dash_when_unknownAsync()
    {
        using FakeStatusServer server = new();
        server.Sessions.AddRange([
            Orchestrator("ses_f", "20261203-000000-fill"),
            Orchestrator("ses_n", "20261203-000000-none"),
            FakeStatusServer.Session("ses_w", FakeStatusServer.Meta(Track, run: "20261203-000000-work"), directory: Work),
        ]);
        server.Answer(OrchestratorReads.PluginsPath(Work), ReloadActive(Work));
        // Newest first: the newest finished step (82000 of min(200000, 400000)) counts, not the older one.
        server.Answer(OrchestratorReads.MessagesPath("ses_f"), ServerSourceFillTests.Messages(
            ServerSourceFillTests.Step("msg_2", 82000), ServerSourceFillTests.Step("msg_1", 10000)));
        server.Answer(OrchestratorReads.MessagesPath("ses_n"), ServerSourceFillTests.Messages());
        server.Answer(OrchestratorReads.MessagesPath("ses_w"), ServerSourceFillTests.Messages(ServerSourceFillTests.Step("msg_w", 82000)));
        server.Answer(OrchestratorReads.ModelsPath(Work), ServerSourceFillTests.Models(context: 400000, input: 200000));
        StatusMerge.Inputs inputs = Inputs(await SnapshotAsync(server));

        StatusScope.Listing merged = StatusMerge.Merge(Listing(since: null), inputs, _all);

        Assert.Equal("41%", CellsOf(merged, inputs, "20261203-000000-fill").Fill);
        Assert.Equal("-", CellsOf(merged, inputs, "20261203-000000-none").Fill);
        // A worker's row never shows an orchestrator fill (and its messages are not read for one).
        Assert.Equal("-", CellsOf(merged, inputs, "20261203-000000-work").Fill);
        Assert.DoesNotContain(OrchestratorReads.MessagesPath("ses_w"), server.Asked, StringComparer.Ordinal);
        Assert.Empty(Only(merged.Rows, "20261203-000000-fill").Marks);
    }

    [Fact]
    public async Task An_orchestrator_rows_fill_is_a_dash_when_its_page_is_oldest_first_or_undatedAsync()
    {
        // #296: a server that ignored order=desc: the first finished step is the oldest; never shown as the fill.
        using FakeStatusServer server = new();
        server.Sessions.AddRange([Orchestrator("ses_o", "20261203-000000-old"), Orchestrator("ses_u", "20261203-000000-undated")]);
        server.Answer(OrchestratorReads.PluginsPath(Work), ReloadActive(Work));
        server.Answer(OrchestratorReads.MessagesPath("ses_o"), ServerSourceFillTests.RawMessages(
            ServerSourceFillTests.Created(ServerSourceFillTests.Step("msg_1", 10000), 1000),
            ServerSourceFillTests.Created(ServerSourceFillTests.Step("msg_2", 82000), 2000)));
        server.Answer(OrchestratorReads.MessagesPath("ses_u"), ServerSourceFillTests.RawMessages(ServerSourceFillTests.Step("msg_u", 82000)));
        server.Answer(OrchestratorReads.ModelsPath(Work), ServerSourceFillTests.Models(context: 400000, input: 200000));
        StatusMerge.Inputs inputs = Inputs(await SnapshotAsync(server));

        StatusScope.Listing merged = StatusMerge.Merge(Listing(since: null), inputs, _all);

        Assert.Equal("-", CellsOf(merged, inputs, "20261203-000000-old").Fill);
        Assert.Equal("-", CellsOf(merged, inputs, "20261203-000000-undated").Fill);
    }

    [Fact]
    public async Task A_live_orchestrator_whose_location_does_not_show_the_reload_plugin_active_is_marked_for_attentionAsync()
    {
        using FakeStatusServer server = new();
        server.Sessions.Add(Orchestrator("ses_o", "20261203-000000-orch"));
        server.Answer(OrchestratorReads.PluginsPath(Work), ReloadActive(Work, status: "failed"));
        StatusMerge.Inputs inputs = Inputs(await SnapshotAsync(server));

        StatusScope.Listing merged = StatusMerge.Merge(Listing(since: null), inputs, _all);

        StatusRow row = Only(merged.Rows, "20261203-000000-orch");
        Assert.Equal([OrchestratorReads.ReloadInactiveMark], row.Marks, StringComparer.Ordinal);
        Assert.True(row.Attention);
        Assert.Contains(OrchestratorReads.ReloadInactiveMark, CellsOf(merged, inputs, "20261203-000000-orch").Note, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_live_orchestrator_whose_location_check_did_not_run_is_marked_not_checked_for_attentionAsync()
    {
        // #295: no v2 home, so no check runs (ServerSource leaves the orchestrator in ReloadUnchecked).
        using FakeStatusServer server = new();
        server.Sessions.Add(Orchestrator("ses_o", "20261203-000000-orch"));
        server.Answer(OrchestratorReads.PluginsPath(Work), ReloadActive(Work));
        ServerSnapshot snapshot = await new ServerSource(server, new FakeClock(_now), limits: null, v2Home: null).ReadAsync([], Token);
        StatusMerge.Inputs inputs = Inputs(snapshot);

        StatusScope.Listing merged = StatusMerge.Merge(Listing(since: null), inputs, _all);

        StatusRow row = Only(merged.Rows, "20261203-000000-orch");
        Assert.Equal("reload plugin not checked", OrchestratorReads.ReloadUncheckedMark);
        Assert.Equal([OrchestratorReads.ReloadUncheckedMark], row.Marks, StringComparer.Ordinal);
        Assert.True(row.Attention);
        Assert.Contains(OrchestratorReads.ReloadUncheckedMark, CellsOf(merged, inputs, "20261203-000000-orch").Note, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_orchestrator_in_both_reload_sets_shows_only_the_not_active_markAsync()
    {
        using FakeStatusServer server = new();
        server.Sessions.Add(Orchestrator("ses_o", "20261203-000000-orch"));
        server.Answer(OrchestratorReads.PluginsPath(Work), ReloadActive(Work, status: "failed"));
        ServerSnapshot read = await SnapshotAsync(server);
        StatusMerge.Inputs inputs = Inputs(read with { ReloadUnchecked = new HashSet<string>(StringComparer.Ordinal) { "ses_o" } });

        StatusScope.Listing merged = StatusMerge.Merge(Listing(since: null), inputs, _all);

        StatusRow row = Only(merged.Rows, "20261203-000000-orch");
        Assert.Equal([OrchestratorReads.ReloadInactiveMark], row.Marks, StringComparer.Ordinal);
        Assert.True(row.Attention);
    }

    [Fact]
    public async Task An_orchestrator_past_MaxProbes_gets_no_fill_read_and_shows_a_dashAsync()
    {
        using FakeStatusServer server = new();
        server.Sessions.AddRange([Orchestrator("ses_a", "20261203-000000-first"), Orchestrator("ses_b", "20261203-000000-second")]);
        server.Answer(OrchestratorReads.PluginsPath(Work), ReloadActive(Work));
        server.Answer(OrchestratorReads.MessagesPath("ses_a"), ServerSourceFillTests.Messages(ServerSourceFillTests.Step("msg_a", 82000)));
        server.Answer(OrchestratorReads.MessagesPath("ses_b"), ServerSourceFillTests.Messages(ServerSourceFillTests.Step("msg_b", 82000)));
        server.Answer(OrchestratorReads.ModelsPath(Work), ServerSourceFillTests.Models(context: 400000, input: 200000));
        ServerSource.Limits limits = new(TimeSpan.FromSeconds(10), MaxPages: 100, MaxProbes: 1, MaxLocations: 16, Parallel: 4);
        ServerSnapshot snapshot = await new ServerSource(server, new FakeClock(_now), limits, ServerSourceFillTests.Home).ReadAsync([], Token);
        StatusMerge.Inputs inputs = Inputs(snapshot);

        StatusScope.Listing merged = StatusMerge.Merge(Listing(since: null), inputs, _all);

        // Same rank, so by id: ses_a gets the one fill read.
        Assert.Equal("41%", CellsOf(merged, inputs, "20261203-000000-first").Fill);
        Assert.Equal("-", CellsOf(merged, inputs, "20261203-000000-second").Fill);
        Assert.DoesNotContain(OrchestratorReads.MessagesPath("ses_b"), server.Asked, StringComparer.Ordinal);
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

    [Theory]
    [InlineData("another run")]
    [InlineData("no run")]
    public async Task A_run_whose_session_belongs_to_another_run_is_not_joined_and_says_session_mismatchAsync(string meta)
    {
        // m9: run-m recorded ses_m, which the server shows as another run's (or as no run's): not joined.
        using FakeStatusServer server = new();
        JsonObject metadata = FakeStatusServer.Meta(Track, run: "run-other");
        if (meta is "no run")
        {
            _ = metadata.Remove("run");
        }

        server.Sessions.Add(FakeStatusServer.Session("ses_m", metadata, outcome: "failed"));
        StatusMerge.Inputs inputs = Inputs(await SnapshotAsync(server, "ses_m"));

        StatusScope.Listing merged = StatusMerge.Merge(Listing(since: null, Run("run-m", "ses_m")), inputs, _all);

        // The session is a row of its own; the run keeps its own (live: running) state, not the session's failed.
        Assert.Equal(["run-m", "ses_m"], merged.Rows.Select(r => r.Session?.Id ?? r.Name), StringComparer.Ordinal);
        StatusRow run = Only(StatusMerge.Fill(merged.Rows, inputs), "run-m");
        Assert.True(run.SessionMismatch);
        Assert.Null(run.JoinedSession);
        Assert.Equal(StatusStates.Running, run.Unified!.State);
        Assert.StartsWith(StatusMerge.MismatchNote + "; ", run.Unified.Note, StringComparison.Ordinal);
        Assert.Null(StatusMerge.JoinedId(run, inputs.Server));
    }

    [Fact]
    public async Task A_run_joined_to_its_own_session_carries_it_and_no_mismatchAsync()
    {
        using FakeStatusServer server = new();
        server.Sessions.Add(FakeStatusServer.Session("ses_j", FakeStatusServer.Meta(Track, run: "run-j")));
        StatusMerge.Inputs inputs = Inputs(await SnapshotAsync(server, "ses_j"));

        StatusRow run = Only(StatusMerge.Fill(StatusMerge.Merge(Listing(since: null, Run("run-j", "ses_j")), inputs, _all).Rows, inputs), "run-j");

        Assert.False(run.SessionMismatch);
        Assert.Equal("ses_j", run.JoinedSession?.Id);
        Assert.Equal("idle", run.Unified!.State);
        Assert.DoesNotContain(StatusMerge.MismatchNote, run.Unified.Note, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_session_past_the_inbox_bound_reads_stale_with_waiting_not_checked_and_a_header_countAsync()
    {
        // M1: one inbox read: the orchestrator's (tracked, orchestrators first); the joined run's worker session is past
        // the bound and may be waiting unseen.
        using FakeStatusServer server = new();
        server.Sessions.AddRange([
            FakeStatusServer.Session("ses_w", FakeStatusServer.Meta(Track, run: "run-a")),
            FakeStatusServer.Session("ses_o", FakeStatusServer.Meta(Track, SessionMeta.Orchestrator, run: "20261202-000000-orch")),
        ]);
        server.Inbox["ses_w"] = 1;
        ServerSource.Limits limits = new(TimeSpan.FromSeconds(10), MaxPages: 100, MaxProbes: 1, MaxLocations: 16, Parallel: 4);
        ServerSnapshot snapshot = await new ServerSource(server, new FakeClock(_now), limits).ReadAsync(["ses_w"], Token);
        StatusMerge.Inputs inputs = Inputs(snapshot);

        StatusScope.Listing merged = StatusMerge.Merge(Listing(since: null, Run("run-a", "ses_w")), inputs, _all);

        StatusMerge.Cells run = CellsOf(merged, inputs, "run-a");
        Assert.Equal(StatusStates.Stale, run.State);
        Assert.StartsWith(StatusMerge.UncheckedNote + "; ", run.Note, StringComparison.Ordinal);
        StatusMerge.Cells orch = CellsOf(merged, inputs, "20261202-000000-orch");
        Assert.Equal("idle", orch.State);
        Assert.DoesNotContain(StatusMerge.UncheckedNote, orch.Note, StringComparison.Ordinal);
        Assert.Contains("1 opencode 2 sessions not checked for waiting (read limit or failed read: shown stale)", merged.Note, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_running_session_whose_permission_read_failed_reads_stale_and_is_still_shownAsync()
    {
        // M1: a running session of another tool whose location's permission read failed may be waiting on a permission.
        using FakeStatusServer server = new();
        server.Sessions.AddRange([FakeStatusServer.Session("ses_busy", directory: "/work/busy"), FakeStatusServer.Session("ses_ok", directory: "/work/ok")]);
        _ = server.Active.Add("ses_busy");
        _ = server.Active.Add("ses_ok");
        server.Fail("/api/permission/request?location%5Bdirectory%5D=%2Fwork%2Fbusy");
        StatusMerge.Inputs inputs = Inputs(await SnapshotAsync(server));

        StatusScope.Listing merged = StatusMerge.Merge(Listing(since: null), inputs, _all);

        Assert.Equal(["ses_busy", "ses_ok"], merged.Rows.Select(r => r.Name).Order(StringComparer.Ordinal), StringComparer.Ordinal);
        StatusMerge.Cells busy = CellsOf(merged, inputs, "ses_busy");
        Assert.Equal(StatusStates.Stale, busy.State);
        Assert.StartsWith(StatusMerge.UncheckedNote, busy.Note, StringComparison.Ordinal);
        Assert.Equal(StatusStates.Running, CellsOf(merged, inputs, "ses_ok").State);
        Assert.Contains("1 opencode 2 sessions not checked for waiting", merged.Note, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_failed_index_read_turns_the_live_runs_stale_and_says_so_and_ended_runs_keep_their_stateAsync()
    {
        // M6: the watch's last index read failed: its rows are as last read; a run not known to have ended may have.
        using FakeStatusServer server = new();
        server.Sessions.Add(FakeStatusServer.Session("ses_j", FakeStatusServer.Meta(Track, run: "run-j")));
        _ = server.Active.Add("ses_j");
        ServerSnapshot snapshot = await SnapshotAsync(server, "ses_j");
        const string Problem = "run index reads failing since 12:00:00Z (harness); its runs are shown as last read, live ones stale";
        StatusMerge.Inputs failing = Inputs(snapshot) with { IndexProblem = Problem };
        StatusMerge.Inputs fine = Inputs(snapshot);
        StatusScope.Listing listing = Listing(since: null, Run("run-live"), Run("run-j", "ses_j"), Run("run-ended", state: "error", endedAgo: TimeSpan.FromMinutes(2)));

        StatusScope.Listing merged = StatusMerge.Merge(listing, failing, _all);

        Assert.Contains(Problem, merged.Note, StringComparison.Ordinal);
        Assert.Equal(StatusStates.Stale, CellsOf(merged, failing, "run-live").State);
        Assert.Equal(StatusStates.Stale, CellsOf(merged, failing, "run-j").State);
        Assert.Equal("failed", CellsOf(merged, failing, "run-ended").State);
        StatusScope.Listing again = StatusMerge.Merge(listing, fine, _all);
        Assert.DoesNotContain("run index", again.Note ?? string.Empty, StringComparison.Ordinal);
        Assert.Equal(StatusStates.Running, CellsOf(again, fine, "run-live").State);
        Assert.Equal(StatusStates.Running, CellsOf(again, fine, "run-j").State);
    }

    [Fact]
    public void An_open_wake_alone_makes_the_listing_the_one_table_and_a_closed_one_does_not()
    {
        // M4: no server, no record: an open wake still draws the one table, so its mark is shown.
        Assert.True(Inputs(server: null, Wakes(WakeLine("run-w", "undelivered"))).Unified);
        Assert.False(Inputs(server: null, Wakes(WakeLine("run-w", "undelivered"), WakeLine("run-w", "delivered"))).Unified);
        Assert.False(Inputs(server: null).Unified);
    }
}
