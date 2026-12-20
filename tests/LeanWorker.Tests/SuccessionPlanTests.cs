using System.Globalization;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The six-part succession signal (spec R7, design §3.1-3.2) as <see cref="SuccessionPlan.DecideAsync"/> decides it
/// over a fake <see cref="ISuccessionApi"/>: the rig starts at "every signal holds" (a Spawn) and each test spoils
/// exactly one signal, so a row of the decision table is one test. Messages are built from JSON text (a number node
/// made in code gives no double, which the fill reader needs).
///
/// Not pinned (src defect, reported): signal 5's Succession: declaration. The plan parses it
/// (<see cref="SuccessionDeclaration"/>, pinned below at the parser) but never acts on it, so a handoff that
/// declares none, nothing, or a malformed value still spawns where design §3.2/Q3 says skip (and needs-attention
/// for the last two).
/// </summary>
public sealed class SuccessionPlanTests
{
    private const string Track = "repo/main";
    private const string Handoff = "/work/repo/.lean-worker/handoff.md";
    private const string Directory = "/work/repo";
    private const string Predecessor = "ses_pred";
    private static readonly DateTimeOffset _start = new(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);
    private static readonly long _now = _start.ToUnixTimeMilliseconds();

    private static long Ago(TimeSpan by) => _now - (long)by.TotalMilliseconds;

    private static string I(long value) => value.ToString(CultureInfo.InvariantCulture);

    private static JsonObject Obj(string json) => (JsonObject)JsonNode.Parse(json)!;

    private static JsonObject Step(string id, long sum, long at, string model = "anthropic/m") =>
        Obj($$$"""{"type":"assistant","id":"{{{id}}}","finish":"stop","model":"{{{model}}}","tokens":{"input":{{{I(sum)}}},"output":0,"reasoning":0,"cache":{"read":0,"write":0}},"time":{"created":{{{I(at)}}}}}""");

    private static JsonObject Idle(long at) => Obj($$$"""{"type":"idle","id":"msg_idle","time":{"created":{{{I(at)}}}}}""");

    private static JsonObject Write(string id, long sum, string tool, string inputJson, string status = "completed") =>
        Obj($$$"""{"type":"assistant","id":"{{{id}}}","finish":"tool-calls","model":"anthropic/m","tokens":{"input":{{{I(sum)}}},"output":0,"reasoning":0,"cache":{"read":0,"write":0}},"time":{"created":{{{I(Ago(TimeSpan.FromMinutes(20)))}}}},"content":[{"type":"tool","name":"{{{tool}}}","state":{"status":"{{{status}}}","input":{{{inputJson}}}}}]}""");

    private static string Input(string path) => $$"""{"filePath":"{{path}}"}""";

    private static JsonObject LineSteer() => Obj($$"""{"type":"user","id":"{{SessionMeta.LineSteerId(Predecessor)}}"}""");

    private sealed class Api : ISuccessionApi
    {
        public List<SessionInfo> Live { get; } = [];

        public List<SessionInfo> Archived { get; } = [];

        public Dictionary<string, SessionInfo> Existing { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, List<JsonObject>> Messages { get; } = new(StringComparer.Ordinal);

        public Func<string?, SessionPage>? Pages { get; set; }

        public bool Active { get; set; }

        public JsonNode? Models { get; set; } = JsonNode.Parse("""{"data":[{"providerID":"anthropic","modelID":"m","limit":{"context":1000}}]}""");

        public ContextLineResolution? Resolution { get; set; } = new("anthropic/m", 0.5, 1000, "test", "test");

        public SuccessionHandoffRead HandoffRead { get; set; } = new(Handoff, Problem: null, "Succession: continue — the next round\n");

        public string? Root { get; set; }

        public List<string> Handoffs { get; } = [];

        public int Listed { get; private set; }

        public Task<SessionPage> ListSessionsAsync(string? cursor, CancellationToken cancellationToken)
        {
            Listed++;
            return Task.FromResult(Pages?.Invoke(cursor) ?? new SessionPage(Live, Next: null));
        }

        public Task<SessionPage> ListArchivedSessionsAsync(string? cursor, CancellationToken cancellationToken) => Task.FromResult(new SessionPage(Archived, Next: null));

        public Task<SessionInfo?> GetSessionAsync(string id, CancellationToken cancellationToken) => Task.FromResult(Existing.GetValueOrDefault(id));

        public Task<IReadOnlyList<JsonObject>> MessagesAsync(string id, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<JsonObject>>(Messages.GetValueOrDefault(id) ?? []);

        public Task<bool> IsActiveAsync(string id, CancellationToken cancellationToken) => Task.FromResult(Active);

        public Task<JsonNode?> ModelsAsync(string directory, CancellationToken cancellationToken) => Task.FromResult(Models);

        public ContextLineResolution? LineFor(string model) => Resolution;

        public SuccessionHandoffRead ReadHandoff(string path)
        {
            Handoffs.Add(path);
            return HandoffRead with { Path = path };
        }

        public Task<string?> RegisteredRootAsync(string repo, string directory) => Task.FromResult(Root);
    }

    private static SessionInfo Session(string id, string metadataJson, TimeSpan age, bool archived = false) =>
        new(id, Directory, archived, Obj(metadataJson)) { Created = Ago(age) };

    private static string Meta(string role = "orchestrator", int generation = 1, string track = Track, string? run = "r1", string? handoff = Handoff, string extra = "")
    {
        string runPart = run is null ? string.Empty : $",\"run\":\"{run}\"";
        string handoffPart = handoff is null ? string.Empty : $",\"handoff\":\"{handoff}\"";
        return $$"""{"track":"{{track}}","role":"{{role}}","generation":{{I(generation)}}{{runPart}}{{handoffPart}}{{extra}}}""";
    }

    /// <summary>
    /// The rig where all six signals hold: the predecessor is 2 h old, 10 steps of fill 0.1, the crossing step (0.6),
    /// the handoff write after it (0.65), and an idle message 10 minutes old.
    /// </summary>
    private static Api Ready(string? metadata = null)
    {
        Api api = new();
        api.Live.Add(Session(Predecessor, metadata ?? Meta(), TimeSpan.FromHours(2)));
        List<JsonObject> messages = [];
        for (int i = 0; i < 10; i++)
        {
            messages.Add(Step("msg_s" + I(i), 100, Ago(TimeSpan.FromMinutes(100 - i))));
        }

        messages.Add(Step("msg_cross", 600, Ago(TimeSpan.FromMinutes(40))));
        messages.Add(Write("msg_write", 650, "write", Input(Handoff)));
        messages.Add(Idle(Ago(TimeSpan.FromMinutes(10))));
        api.Messages[Predecessor] = messages;
        return api;
    }

    private static async Task<SuccessionDecision> DecideAsync(Api api, SuccessionGuard? guard = null, string track = Track)
    {
        SuccessionDecision decision = await SuccessionPlan.DecideAsync(api, track, guard ?? SuccessionGuard.Default, new FakeClock(_start), CancellationToken.None);
        return decision;
    }

    private static void Is(SuccessionDecision d, SuccessionKind kind, string reason, bool needsAttention = false)
    {
        Assert.Equal(kind, d.Kind);
        Assert.Contains(reason, d.Reason, StringComparison.Ordinal);
        Assert.Equal(needsAttention, d.NeedsAttention);
    }

    // ---- the base row and signal 1: the owner ------------------------------------------------------------------

    [Fact]
    public async Task All_six_signals_holding_spawn_the_deterministic_successor_with_the_inherited_metaAsync()
    {
        Api api = Ready();

        SuccessionDecision d = await DecideAsync(api);

        Is(d, SuccessionKind.Spawn, "all six hold");
        Assert.False(d.Resume);
        SuccessionSpawn spawn = d.Spawn!;
        Assert.Equal(Predecessor, spawn.PredecessorId);
        Assert.Equal(SessionMeta.SuccessorId(Track, "r1", 2), spawn.SuccessorId);
        Assert.Equal(Handoff, spawn.HandoffPath);
        Assert.Equal(Directory, spawn.Directory);
        Assert.Equal("anthropic/m", spawn.Model);
        Assert.Equal(2, spawn.Meta.Generation);
        Assert.Equal(SessionMeta.Orchestrator, spawn.Meta.Role);
        Assert.Equal(Predecessor, spawn.Meta.Predecessor);
        Assert.Equal(Handoff, spawn.Meta.Handoff);
    }

    [Fact]
    public async Task An_invalid_track_name_is_refusedAsync()
    {
        SuccessionDecision d = await DecideAsync(Ready(), track: "a/b/c");

        Is(d, SuccessionKind.Refuse, "is not a track name");
    }

    [Fact]
    public async Task A_track_with_no_session_naming_it_is_skippedAsync()
    {
        Api api = Ready(Meta(track: "other/main"));

        Is(await DecideAsync(api), SuccessionKind.Skip, "no live session it can act for");
    }

    [Fact]
    public async Task A_worker_run_of_the_track_is_never_a_candidateAsync()
    {
        Api api = Ready(Meta(role: "worker"));

        Is(await DecideAsync(api), SuccessionKind.Skip, "only worker sessions do");
    }

    [Fact]
    public async Task A_worker_beside_the_orchestrator_does_not_make_two_ownersAsync()
    {
        Api api = Ready();
        api.Live.Add(Session("ses_worker", Meta(role: "worker", generation: 5), TimeSpan.FromHours(1)));

        Is(await DecideAsync(api), SuccessionKind.Spawn, "all six hold");
    }

    [Fact]
    public async Task Two_live_orchestrators_of_the_highest_generation_are_refusedAsync()
    {
        Api api = Ready();
        api.Live.Add(Session("ses_twin", Meta(), TimeSpan.FromHours(1)));

        SuccessionDecision d = await DecideAsync(api);

        Is(d, SuccessionKind.Refuse, "two live orchestrators");
        Assert.Contains("ses_pred", d.Reason, StringComparison.Ordinal);
        Assert.Contains("ses_twin", d.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_highest_generation_is_the_owner_and_the_successor_is_one_above_itAsync()
    {
        Api api = Ready(Meta(generation: 3));
        api.Live.Add(Session("ses_old", Meta(generation: 2), TimeSpan.FromHours(5)));

        SuccessionDecision d = await DecideAsync(api);

        Is(d, SuccessionKind.Spawn, "all six hold");
        Assert.Equal(Predecessor, d.Spawn!.PredecessorId);
        Assert.Equal(4, d.Spawn.Meta.Generation);
        Assert.Equal(SessionMeta.SuccessorId(Track, "r1", 4), d.Spawn.SuccessorId);
    }

    [Fact]
    public async Task The_owner_is_found_on_a_later_page_of_the_listingAsync()
    {
        Api api = Ready();
        SessionInfo owner = api.Live[0];
        api.Pages = cursor => cursor is null
            ? new SessionPage([Session("ses_other", Meta(track: "other/x"), TimeSpan.FromHours(1))], Next: "c1")
            : new SessionPage([owner], Next: null);

        Is(await DecideAsync(api), SuccessionKind.Spawn, "all six hold");
        Assert.Equal(2, api.Listed);
    }

    [Fact]
    public async Task A_repeated_cursor_is_an_error_not_a_guessAsync()
    {
        Api api = Ready();
        api.Pages = _ => new SessionPage([], Next: "same");

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await DecideAsync(api));

        Assert.Contains("same session cursor twice", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_listing_longer_than_the_page_bound_is_an_errorAsync()
    {
        Api api = Ready();
        int page = 0;
        api.Pages = _ => new SessionPage([], Next: "c" + I(page++));

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await DecideAsync(api));

        Assert.Contains("nothing is decided", ex.Message, StringComparison.Ordinal);
        Assert.Equal(SuccessionPlan.MaxPages, api.Listed);
    }

    // ---- signal 2: exhausted -----------------------------------------------------------------------------------

    [Fact]
    public async Task A_fill_below_the_line_is_not_exhaustedAsync()
    {
        Api api = Ready();
        api.Resolution = new ContextLineResolution("anthropic/m", 0.9, 1000, "test", "test");

        Is(await DecideAsync(api), SuccessionKind.Skip, "is below the line");
    }

    [Fact]
    public async Task A_fill_exactly_at_the_line_is_exhaustedAsync()
    {
        Api api = Ready();
        api.Resolution = new ContextLineResolution("anthropic/m", 0.6, 1000, "test", "test");

        // 0.6 is exactly the crossing step's fill (600/1000): the step at the line crosses it.
        Is(await DecideAsync(api), SuccessionKind.Spawn, "all six hold");
    }

    [Fact]
    public async Task A_session_with_no_finished_step_is_not_exhaustedAsync()
    {
        Api api = Ready();
        api.Messages[Predecessor] = [Idle(Ago(TimeSpan.FromMinutes(10)))];

        Is(await DecideAsync(api), SuccessionKind.Skip, "no finished step yet");
    }

    [Fact]
    public async Task An_unreadable_line_is_not_exhausted_fail_closedAsync()
    {
        Api api = Ready();
        api.Resolution = null;

        Is(await DecideAsync(api), SuccessionKind.Skip, "the line cannot be read");
    }

    [Fact]
    public async Task An_unreadable_model_list_and_no_window_is_not_exhausted_fail_closedAsync()
    {
        Api api = Ready();
        api.Models = null;
        api.Resolution = new ContextLineResolution("anthropic/m", 0.5, Window: null, "test", WindowSource: null);

        Is(await DecideAsync(api), SuccessionKind.Skip, "so the fill is not known");
    }

    [Fact]
    public async Task An_unlisted_model_falls_back_to_the_context_line_window_for_the_divisorAsync()
    {
        Api api = Ready();
        api.Models = JsonNode.Parse("""{"data":[]}""");

        Is(await DecideAsync(api), SuccessionKind.Spawn, "all six hold");
    }

    [Fact]
    public async Task The_newest_finished_step_without_valid_tokens_is_not_exhaustedAsync()
    {
        Api api = Ready();
        api.Messages[Predecessor].Insert(12, Obj("""{"type":"assistant","id":"msg_bad","finish":"stop","model":"anthropic/m","tokens":{"input":"many"}}"""));

        Is(await DecideAsync(api), SuccessionKind.Skip, "has no valid tokens");
    }

    [Fact]
    public async Task A_finished_step_of_all_zero_tokens_keeps_the_fill_of_the_step_before_itAsync()
    {
        Api api = Ready();
        api.Messages[Predecessor].Insert(12, Step("msg_zero", 0, Ago(TimeSpan.FromMinutes(15))));

        Is(await DecideAsync(api), SuccessionKind.Spawn, "all six hold");
    }

    [Fact]
    public async Task Reload_failed_exhausts_without_a_fill_and_skips_the_graceAsync()
    {
        // The plugin parked the session (R4): no fill read, no grace — and the line steer anchors the handoff's write.
        Api api = Ready(Meta(extra: ",\"reloadFailed\":{\"cause\":\"no-handoff\",\"at\":\"2026-12-19T11:00:00Z\"}"));
        api.Resolution = null;
        List<JsonObject> messages = api.Messages[Predecessor];
        messages.Insert(2, LineSteer());
        messages[^1] = Idle(Ago(TimeSpan.FromSeconds(5)));

        SuccessionDecision d = await DecideAsync(api);

        Is(d, SuccessionKind.Spawn, "reloadFailed is set");
    }

    [Fact]
    public async Task Reload_failed_with_no_crossing_and_no_line_steer_cannot_anchor_the_handoff_writeAsync()
    {
        Api api = Ready(Meta(extra: ",\"reloadFailed\":{\"cause\":\"no-handoff\"}"));
        api.Resolution = null;

        Is(await DecideAsync(api), SuccessionKind.Skip, "cannot be anchored");
    }

    [Fact]
    public async Task Blocked_at_the_line_with_an_ended_turn_is_exhausted_though_the_fill_reads_belowAsync()
    {
        Api api = Ready();
        api.Resolution = new ContextLineResolution("anthropic/m", 0.9, 1000, "test", "test");
        api.Messages[Predecessor].Insert(11, LineSteer());

        SuccessionDecision d = await DecideAsync(api);

        Is(d, SuccessionKind.Spawn, "all six hold");
        Assert.Contains("blocked at its line", d.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_line_steer_with_the_turn_still_running_is_not_exhaustedAsync()
    {
        Api api = Ready();
        api.Resolution = new ContextLineResolution("anthropic/m", 0.9, 1000, "test", "test");
        api.Messages[Predecessor].Insert(11, LineSteer());
        api.Messages[Predecessor].RemoveAt(api.Messages[Predecessor].Count - 1);

        Is(await DecideAsync(api), SuccessionKind.Skip, "not exhausted");
    }

    // ---- signal 3: the turn ended ------------------------------------------------------------------------------

    [Fact]
    public async Task A_newest_message_that_is_not_idle_on_an_active_session_is_a_turn_still_runningAsync()
    {
        Api api = Ready();
        api.Messages[Predecessor].RemoveAt(api.Messages[Predecessor].Count - 1);
        api.Active = true;

        Is(await DecideAsync(api), SuccessionKind.Skip, "the turn has not ended");
    }

    [Fact]
    public async Task A_session_that_is_not_active_has_ended_even_without_an_idle_messageAsync()
    {
        Api api = Ready();
        api.Messages[Predecessor].RemoveAt(api.Messages[Predecessor].Count - 1);
        api.Messages[Predecessor].Add(Step("msg_last", 650, Ago(TimeSpan.FromMinutes(10))));
        api.Active = false;

        Is(await DecideAsync(api), SuccessionKind.Spawn, "all six hold");
    }

    [Fact]
    public async Task Within_three_minutes_of_the_end_the_plugin_may_still_driveAsync()
    {
        Api api = Ready();
        api.Messages[Predecessor][^1] = Idle(Ago(TimeSpan.FromMinutes(2)));

        Is(await DecideAsync(api), SuccessionKind.Skip, "3-minute grace");
    }

    [Fact]
    public async Task Past_the_grace_the_turn_end_countsAsync()
    {
        Api api = Ready();
        api.Messages[Predecessor][^1] = Idle(Ago(TimeSpan.FromMinutes(4)));

        Is(await DecideAsync(api), SuccessionKind.Spawn, "all six hold");
    }

    [Fact]
    public async Task A_turn_end_that_cannot_be_timed_skipsAsync()
    {
        Api api = Ready();
        api.Messages[Predecessor][^1] = Obj("""{"type":"idle","id":"msg_idle"}""");

        Is(await DecideAsync(api), SuccessionKind.Skip, "cannot be timed");
    }

    // ---- signal 4: the handoff valid and written after the crossing step ---------------------------------------

    [Fact]
    public async Task A_handoff_that_the_safe_open_refuses_skips_naming_the_ruleAsync()
    {
        Api api = Ready();
        api.HandoffRead = new SuccessionHandoffRead(Handoff, "it is a symbolic link", Text: null);

        Is(await DecideAsync(api), SuccessionKind.Skip, "is refused: it is a symbolic link");
    }

    [Fact]
    public async Task An_absent_or_empty_handoff_skipsAsync()
    {
        Api api = Ready();
        api.HandoffRead = new SuccessionHandoffRead(Handoff, Problem: null, Text: null);

        Is(await DecideAsync(api), SuccessionKind.Skip, "no handoff file at");
    }

    [Fact]
    public async Task A_handoff_never_written_in_the_messages_is_staleAsync()
    {
        Api api = Ready();
        api.Messages[Predecessor].RemoveAt(11);

        Is(await DecideAsync(api), SuccessionKind.Skip, "was not written after the crossing step");
    }

    [Fact]
    public async Task A_handoff_written_before_the_crossing_step_is_staleAsync()
    {
        Api api = Ready();
        List<JsonObject> messages = api.Messages[Predecessor];
        messages.RemoveAt(11);
        messages.Insert(3, Write("msg_early", 100, "write", Input(Handoff)));

        Is(await DecideAsync(api), SuccessionKind.Skip, "was not written after the crossing step");
    }

    [Fact]
    public async Task An_edit_of_the_handoff_counts_as_a_writeAsync()
    {
        Api api = Ready();
        api.Messages[Predecessor][11] = Write("msg_write", 650, "edit", Input(Handoff));

        Is(await DecideAsync(api), SuccessionKind.Spawn, "all six hold");
    }

    [Theory]
    [InlineData("write", "/work/repo/.lean-worker/other.md", "completed")]
    [InlineData("write", Handoff, "running")]
    [InlineData("bash", Handoff, "completed")]
    [InlineData("write", "/work/repo/.lean-worker/../.lean-worker/handoff.md", "completed")]
    public async Task A_write_that_is_not_a_completed_write_or_edit_of_exactly_the_handoff_is_not_evidenceAsync(string tool, string path, string status)
    {
        Api api = Ready();
        api.Messages[Predecessor][11] = Write("msg_write", 650, tool, Input(path), status);

        Is(await DecideAsync(api), SuccessionKind.Skip, "was not written after the crossing step");
    }

    [Fact]
    public async Task A_write_naming_two_different_paths_is_not_evidenceAsync()
    {
        Api api = Ready();
        api.Messages[Predecessor][11] = Write("msg_write", 650, "write", $$"""{"filePath":"{{Handoff}}","path":"/work/other.md"}""");

        Is(await DecideAsync(api), SuccessionKind.Skip, "was not written after the crossing step");
    }

    [Fact]
    public async Task A_relative_path_is_resolved_against_the_sessions_directoryAsync()
    {
        Api api = Ready();
        api.Messages[Predecessor][11] = Write("msg_write", 650, "write", Input(".lean-worker/handoff.md"));

        Is(await DecideAsync(api), SuccessionKind.Spawn, "all six hold");
    }

    // ---- Q1: the registry-synthesised handoff (a G-c track session) ---------------------------------------------

    [Fact]
    public async Task A_track_session_with_no_role_or_handoff_gets_the_handoff_synthesised_from_the_registered_rootAsync()
    {
        Api api = Ready("""{"track":"repo/main"}""");
        api.Root = "/work/repo";

        SuccessionDecision d = await DecideAsync(api);

        Is(d, SuccessionKind.Spawn, "all six hold");
        Assert.Equal([Handoff], api.Handoffs);
        Assert.Equal(Handoff, d.Spawn!.HandoffPath);
        Assert.Equal(Handoff, d.Spawn.Meta.Handoff);
        Assert.Equal(2, d.Spawn.Meta.Generation);
        Assert.Equal(SessionMeta.Orchestrator, d.Spawn.Meta.Role);
        Assert.StartsWith("succession-", d.Spawn.Meta.Run, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_derived_run_of_a_synthesised_successor_is_the_same_on_every_tickAsync()
    {
        Api first = Ready("""{"track":"repo/main"}""");
        first.Root = "/work/repo";
        Api second = Ready("""{"track":"repo/main"}""");
        second.Root = "/work/repo";

        SuccessionDecision a = await DecideAsync(first);
        SuccessionDecision b = await DecideAsync(second);

        Assert.Equal(a.Spawn!.SuccessorId, b.Spawn!.SuccessorId);
    }

    [Fact]
    public async Task An_unregistered_repo_refuses_rather_than_invent_a_handoffAsync()
    {
        Api api = Ready("""{"track":"repo/main"}""");
        api.Root = null;

        SuccessionDecision d = await DecideAsync(api);

        Is(d, SuccessionKind.Refuse, "is not registered in repositories.json");
        Assert.Empty(api.Handoffs);
    }

    [Fact]
    public async Task A_synthesised_handoff_that_does_not_exist_yet_skips_naming_the_synthesised_pathAsync()
    {
        Api api = Ready("""{"track":"repo/main"}""");
        api.Root = "/work/repo";
        api.HandoffRead = new SuccessionHandoffRead(Handoff, Problem: null, Text: null);

        Is(await DecideAsync(api), SuccessionKind.Skip, "synthesised path");
    }

    [Fact]
    public async Task A_named_handoff_never_asks_the_registryAsync()
    {
        Api api = Ready();
        api.Root = null;

        Is(await DecideAsync(api), SuccessionKind.Spawn, "all six hold");
    }

    // ---- signal 5: the Succession: declaration (the parser; see the class note for what the plan does not do) ----

    [Theory]
    [InlineData("Succession: continue", "Continue")]
    [InlineData("Succession: continue — the next round", "Continue")]
    [InlineData("Succession: continue - next", "Continue")]
    [InlineData("Succession: none", "None")]
    [InlineData("Succession: later", "Malformed")]
    [InlineData("Succession: continued", "Malformed")]
    [InlineData("Succession:", "Malformed")]
    [InlineData("# Notes\nno declaration here", "Missing")]
    [InlineData("```\nSuccession: continue\n```", "Missing")]
    [InlineData("~~~\nSuccession: none\n~~~\nSuccession: continue", "Continue")]
    [InlineData("   Succession: none   \n", "None")]
    [InlineData("succession: continue", "Missing")]
    [InlineData("Succession: none\nSuccession: continue", "None")]
    public void The_declaration_parser_reads_the_first_level_one_line_outside_fences(string text, string expected) =>
        Assert.Equal(expected, SuccessionDeclaration.Parse(text).Kind.ToString());

    // ---- signal 6: the successor by the deterministic id --------------------------------------------------------

    [Fact]
    public async Task A_live_successor_resumes_the_ladder_at_its_step_not_a_skipAsync()
    {
        Api api = Ready();
        string successor = SessionMeta.SuccessorId(Track, "r1", 2);
        api.Existing[successor] = Session(successor, Meta(generation: 2), TimeSpan.FromMinutes(1));

        SuccessionDecision d = await DecideAsync(api);

        Is(d, SuccessionKind.Spawn, "already exists: resume the ladder");
        Assert.True(d.Resume);
        Assert.Equal(successor, d.Spawn!.SuccessorId);
    }

    [Fact]
    public async Task A_resume_is_not_held_back_by_the_loop_guardAsync()
    {
        Api api = Ready();
        api.Live[0] = Session(Predecessor, Meta(), TimeSpan.FromMinutes(5));
        string successor = SessionMeta.SuccessorId(Track, "r1", 2);
        api.Existing[successor] = Session(successor, Meta(generation: 2), TimeSpan.FromMinutes(1));

        SuccessionDecision d = await DecideAsync(api);

        Assert.Equal(SuccessionKind.Spawn, d.Kind);
        Assert.True(d.Resume);
    }

    [Fact]
    public async Task An_archived_successor_is_over_and_skipsAsync()
    {
        Api api = Ready();
        string successor = SessionMeta.SuccessorId(Track, "r1", 2);
        api.Existing[successor] = Session(successor, Meta(generation: 2), TimeSpan.FromMinutes(1), archived: true);

        Is(await DecideAsync(api), SuccessionKind.Skip, "is archived");
    }

    [Fact]
    public async Task The_successor_model_is_the_newest_finished_messages_modelAsync()
    {
        Api api = Ready();
        JsonObject write = Write("msg_write", 650, "write", Input(Handoff));
        write["model"] = "openai/other";
        api.Messages[Predecessor][11] = write;

        SuccessionDecision d = await DecideAsync(api);

        Assert.Equal("openai/other", d.Spawn!.Model);
    }

    [Fact]
    public async Task A_predecessor_whose_messages_name_no_model_hands_over_the_sessions_modelAsync()
    {
        Api api = Ready();
        foreach (JsonObject m in api.Messages[Predecessor])
        {
            _ = m.Remove("model");
        }

        // No message model: the fill cannot be read, so the parked (reloadFailed) path with the line steer decides.
        api.Live[0] = new SessionInfo(Predecessor, Directory, Archived: false, Obj(Meta(extra: ",\"reloadFailed\":{\"cause\":\"x\"}"))) { Created = Ago(TimeSpan.FromHours(2)), Model = "anthropic/session" };
        api.Messages[Predecessor].Insert(2, LineSteer());

        SuccessionDecision d = await DecideAsync(api);

        Assert.Equal(SuccessionKind.Spawn, d.Kind);
        Assert.Equal("anthropic/session", d.Spawn!.Model);
    }

    // ---- the loop guard (Q4) ---------------------------------------------------------------------------------

    [Fact]
    public async Task A_predecessor_younger_than_the_minimum_age_is_refused_needing_attentionAsync()
    {
        Api api = Ready();
        api.Live[0] = Session(Predecessor, Meta(), TimeSpan.FromMinutes(19));

        Is(await DecideAsync(api), SuccessionKind.Refuse, "succession-loop", needsAttention: true);
    }

    [Fact]
    public async Task A_predecessor_at_the_minimum_age_passesAsync()
    {
        Api api = Ready();
        api.Live[0] = Session(Predecessor, Meta(), TimeSpan.FromMinutes(20));

        Is(await DecideAsync(api), SuccessionKind.Spawn, "all six hold");
    }

    [Fact]
    public async Task Nine_finished_steps_trip_the_guard_and_ten_do_notAsync()
    {
        Api api = Ready();
        List<JsonObject> messages = api.Messages[Predecessor];
        messages.RemoveAt(0);
        messages.RemoveAt(0);

        // 12 finished steps less two = 10: at the minimum, passes.
        Is(await DecideAsync(api), SuccessionKind.Spawn, "all six hold");

        messages.RemoveAt(0);

        Is(await DecideAsync(api), SuccessionKind.Refuse, "finished 9 steps, under the loop guard's 10", needsAttention: true);
    }

    [Fact]
    public async Task Six_generations_minted_in_24_hours_trip_the_cap_and_five_do_notAsync()
    {
        Api api = Ready();
        for (int i = 0; i < 5; i++)
        {
            api.Archived.Add(Session("ses_gen" + I(i), Meta(generation: 2 + i), TimeSpan.FromHours(3 + i)));
        }

        Is(await DecideAsync(api), SuccessionKind.Spawn, "all six hold");

        api.Archived.Add(Session("ses_gen5", Meta(generation: 7), TimeSpan.FromHours(10)));

        Is(await DecideAsync(api), SuccessionKind.Refuse, "6 generations in the last 24 h", needsAttention: true);
    }

    [Fact]
    public async Task Generations_older_than_a_day_or_of_another_track_or_the_first_do_not_countAsync()
    {
        Api api = Ready();
        for (int i = 0; i < 6; i++)
        {
            api.Archived.Add(Session("ses_old" + I(i), Meta(generation: 2 + i), TimeSpan.FromHours(25 + i)));
        }

        api.Archived.Add(Session("ses_elsewhere", Meta(generation: 3, track: "other/x"), TimeSpan.FromHours(1)));
        api.Archived.Add(Session("ses_first", Meta(generation: 1), TimeSpan.FromHours(1)));

        Is(await DecideAsync(api), SuccessionKind.Spawn, "all six hold");
    }

    [Fact]
    public async Task Live_minted_generations_count_toward_the_cap_tooAsync()
    {
        Api api = Ready();
        api.Live[0] = Session(Predecessor, Meta(generation: 2), TimeSpan.FromHours(2));
        for (int i = 0; i < 5; i++)
        {
            api.Archived.Add(Session("ses_gen" + I(i), Meta(generation: 2 + i), TimeSpan.FromHours(3 + i)));
        }

        Is(await DecideAsync(api), SuccessionKind.Refuse, "succession-loop", needsAttention: true);
    }

    [Fact]
    public async Task The_guard_values_are_config_not_constantsAsync()
    {
        Api api = Ready();
        api.Live[0] = Session(Predecessor, Meta(), TimeSpan.FromMinutes(5));

        SuccessionDecision lenient = await DecideAsync(api, new SuccessionGuard(TimeSpan.FromMinutes(1), 2, 1));
        SuccessionDecision strict = await DecideAsync(api, new SuccessionGuard(TimeSpan.FromMinutes(30), 10, 6));

        Assert.Equal(SuccessionKind.Spawn, lenient.Kind);
        Assert.Equal(SuccessionKind.Refuse, strict.Kind);
        Assert.Equal(TimeSpan.FromMinutes(20), SuccessionGuard.Default.MinAge);
        Assert.Equal(10, SuccessionGuard.Default.MinSteps);
        Assert.Equal(6, SuccessionGuard.Default.MaxGenerationsPerDay);
        Assert.Equal(TimeSpan.FromMinutes(3), SuccessionGuard.TurnEndedGrace);
    }

    // ---- the decision's JSON (slice 4's contract) ---------------------------------------------------------------

    [Fact]
    public async Task The_json_of_a_spawn_names_both_sessions_and_exactly_the_contract_keysAsync()
    {
        SuccessionDecision d = await DecideAsync(Ready());

        JsonObject json = d.ToJson(Track, dryRun: true);

        Assert.Equal(["track", "decision", "reason", "predecessor", "successor", "resume", "needsAttention", "dryRun"], [.. json.Select(p => p.Key)]);
        Assert.Equal(Track, json["track"]!.GetValue<string>());
        Assert.Equal("spawn", json["decision"]!.GetValue<string>());
        Assert.Equal(Predecessor, json["predecessor"]!.GetValue<string>());
        Assert.Equal(SessionMeta.SuccessorId(Track, "r1", 2), json["successor"]!.GetValue<string>());
        Assert.False(json["resume"]!.GetValue<bool>());
        Assert.False(json["needsAttention"]!.GetValue<bool>());
        Assert.True(json["dryRun"]!.GetValue<bool>());
    }

    [Fact]
    public void The_json_of_a_skip_or_refusal_carries_null_sessions()
    {
        JsonObject skip = SuccessionDecision.Skip("why").ToJson(Track, dryRun: false);
        JsonObject refuse = SuccessionDecision.Refuse("no", needsAttention: true).ToJson(Track, dryRun: false);

        Assert.Equal("skip", skip["decision"]!.GetValue<string>());
        Assert.Null(skip["predecessor"]);
        Assert.Null(skip["successor"]);
        Assert.True(skip.ContainsKey("successor"));
        Assert.False(skip["dryRun"]!.GetValue<bool>());
        Assert.Equal("refuse", refuse["decision"]!.GetValue<string>());
        Assert.True(refuse["needsAttention"]!.GetValue<bool>());
    }
}
