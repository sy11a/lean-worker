using System.Globalization;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The plan side of the revert seam (#491 slice 1, spec R9): the arm selection over the six-part signal — an uncovered
/// un-parked session takes the REVERT and skips the 3-minute turn-end grace (the verb goes first, unconditionally), a
/// covered one keeps the grace and the fallback exactly as before, a parked one keeps its early-out; the loop guard
/// bounds the fallback only; the line steer is read under BOTH key shapes (the unsalted one and the oldest-row-salted
/// one) and the launcher generates no salted key; the decision's --json shape for a revert. The fake answers
/// <c>ReloadCoversAsync</c> by the <see cref="Api.Covers"/> flag (the landed plan fakes keep the interface's covered
/// default), and counts the asks so the parked path's call pattern is pinned too.
/// </summary>
public sealed class SuccessionRevertPlanTests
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

    private static JsonObject Step(string id, long sum, long at) =>
        Obj($$$"""{"type":"assistant","id":"{{{id}}}","finish":"stop","model":"anthropic/m","tokens":{"input":{{{I(sum)}}},"output":0,"reasoning":0,"cache":{"read":0,"write":0}},"time":{"created":{{{I(at)}}}}}""");

    private static JsonObject Idle(long at) => Obj($$$"""{"type":"idle","id":"msg_idle","time":{"created":{{{I(at)}}}}}""");

    private static JsonObject Write()
    {
        string input = new JsonObject { ["filePath"] = Handoff }.ToJsonString();
        return Obj($$$"""{"type":"assistant","id":"msg_write","finish":"tool-calls","model":"anthropic/m","tokens":{"input":650,"output":0,"reasoning":0,"cache":{"read":0,"write":0}},"time":{"created":{{{I(Ago(TimeSpan.FromMinutes(20)))}}}},"content":[{"type":"tool","name":"write","state":{"status":"completed","input":{{{input}}}}}]}""");
    }

    private static JsonObject UserRow(string id) => Obj($$"""{"type":"user","id":"{{id}}"}""");

    private sealed class Api : ISuccessionApi
    {
        public List<SessionInfo> Live { get; } = [];

        public List<JsonObject> Messages { get; set; } = [];

        public bool Covers { get; set; }

        public int CoverAsks { get; private set; }

        public ContextLineResolution? Resolution { get; set; } = new("anthropic/m", 0.5, 1000, "test", "test");

        public Task<SessionPage> ListSessionsAsync(string? cursor, CancellationToken cancellationToken) => Task.FromResult(new SessionPage(Live, Next: null));

        public Task<SessionInfo?> GetSessionAsync(string id, CancellationToken cancellationToken) => Task.FromResult<SessionInfo?>(null);

        public Task<IReadOnlyList<JsonObject>> MessagesAsync(string id, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<JsonObject>>(Messages);

        public Task<bool> IsActiveAsync(string id, CancellationToken cancellationToken) => Task.FromResult(false);

        public Task<JsonNode?> ModelsAsync(string directory, CancellationToken cancellationToken) =>
            Task.FromResult(JsonNode.Parse("""{"data":[{"providerID":"anthropic","modelID":"m","limit":{"context":1000}}]}"""));

        public ContextLineResolution? LineFor(string model) => Resolution;

        public SuccessionHandoffRead ReadHandoff(string path) => new SuccessionHandoffRead(Handoff, Problem: null, "Succession: continue — the next round\n") with { Path = path };

        public Task<string?> RegisteredRootAsync(string repo, string directory) => Task.FromResult<string?>(null);

        public Task<bool> ReloadCoversAsync(string directory, CancellationToken cancellationToken)
        {
            CoverAsks++;
            return Task.FromResult(Covers);
        }
    }

    private static string Meta(string extra = "") =>
        $$"""{"track":"{{Track}}","role":"orchestrator","generation":1,"run":"r1","handoff":"{{Handoff}}"{{extra}}}""";

    /// <summary>
    /// Every signal holds, the turn ended <paramref name="idleAgo"/> ago, and the plugin does (covered) or does not
    /// cover the session.
    /// </summary>
    private static Api Ready(bool covered, TimeSpan idleAgo, string? metadata = null)
    {
        Api api = new() { Covers = covered };
        api.Live.Add(new SessionInfo(Predecessor, Directory, Archived: false, Obj(metadata ?? Meta())) { Created = Ago(TimeSpan.FromHours(2)) });
        List<JsonObject> messages = [];
        for (int i = 0; i < 10; i++)
        {
            messages.Add(Step("msg_s" + I(i), 100, Ago(TimeSpan.FromMinutes(100 - i))));
        }

        messages.Add(Step("msg_cross", 600, Ago(TimeSpan.FromMinutes(40))));
        messages.Add(Write());
        messages.Add(Idle(Ago(idleAgo)));
        api.Messages = messages;
        return api;
    }

    private static async Task<SuccessionDecision> DecideAsync(Api api, SuccessionGuard? guard = null)
    {
        SuccessionDecision decision = await SuccessionPlan.DecideAsync(api, Track, guard ?? SuccessionGuard.Default, new FakeClock(_start), CancellationToken.None);
        return decision;
    }

    private static string ParkOf(string cause) => $",\"reloadFailed\":{{\"cause\":\"{cause}\",\"at\":\"2026-12-19T11:00:00Z\"}}";

    // ---- the grace-skip routing ---------------------------------------------------------------------------------

    [Fact]
    public async Task An_uncovered_unparked_session_takes_the_revert_and_skips_the_grace_a_minute_after_the_turn_endedAsync()
    {
        Api api = Ready(covered: false, TimeSpan.FromMinutes(1));

        SuccessionDecision d = await DecideAsync(api);

        Assert.Equal(SuccessionKind.Revert, d.Kind);
        Assert.Contains("the revert-restart runs", d.Reason, StringComparison.Ordinal);
        Assert.False(d.NeedsAttention);
        Assert.False(d.Resume);
        Assert.Equal(Predecessor, d.Spawn!.PredecessorId);
        Assert.True(api.CoverAsks >= 1);
    }

    [Fact]
    public async Task A_covered_session_keeps_the_three_minute_grace_exactly_as_beforeAsync()
    {
        Api api = Ready(covered: true, TimeSpan.FromMinutes(1));

        SuccessionDecision d = await DecideAsync(api);

        Assert.Equal(SuccessionKind.Skip, d.Kind);
        Assert.Contains("3-minute grace", d.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_covered_session_past_the_grace_takes_the_fallback_spawn_naming_the_transition_ruleAsync()
    {
        Api api = Ready(covered: true, TimeSpan.FromMinutes(4));

        SuccessionDecision d = await DecideAsync(api);

        Assert.Equal(SuccessionKind.Spawn, d.Kind);
        Assert.Contains("the reload plugin covers the session, so the revert arm refuses", d.Reason, StringComparison.Ordinal);
        Assert.NotNull(d.Spawn);
    }

    [Fact]
    public async Task A_parked_session_keeps_its_early_out_and_never_asks_the_coverage_before_the_armAsync()
    {
        // A park of a cause that names no revert rung: the grace is skipped by the park (R4 has fired) and the
        // coverage is asked ONCE (the arm selection's), not by the grace's route: the parked call pattern is unchanged.
        Api api = Ready(covered: true, TimeSpan.FromSeconds(5), Meta(ParkOf("no-handoff")));
        api.Resolution = null;
        api.Messages.Insert(2, UserRow(SessionMeta.LineSteerId(Predecessor)));

        SuccessionDecision d = await DecideAsync(api);

        Assert.Equal(SuccessionKind.Spawn, d.Kind);
        Assert.Equal(1, api.CoverAsks);
    }

    [Fact]
    public async Task A_parked_uncovered_session_with_an_older_cause_still_takes_the_revertAsync()
    {
        // The narrowed park-wins rule: an older park (no revert-named cause) does not decide the arm.
        Api api = Ready(covered: false, TimeSpan.FromSeconds(5), Meta(ParkOf("no-handoff")));
        api.Resolution = null;
        api.Messages.Insert(2, UserRow(SessionMeta.LineSteerId(Predecessor)));

        SuccessionDecision d = await DecideAsync(api);

        Assert.Equal(SuccessionKind.Revert, d.Kind);
    }

    [Theory]
    [InlineData("revert-stage")]
    [InlineData("revert-commit")]
    [InlineData("revert-prompt")]
    public async Task A_revert_named_park_wins_the_fallback_spawn_and_never_asks_the_coverageAsync(string cause)
    {
        Api api = Ready(covered: false, TimeSpan.FromSeconds(5), Meta(ParkOf(cause)));
        api.Resolution = null;
        api.Messages.Insert(2, UserRow(SessionMeta.LineSteerId(Predecessor)));

        SuccessionDecision d = await DecideAsync(api);

        Assert.Equal(SuccessionKind.Spawn, d.Kind);
        Assert.Contains("names the revert rung \"" + cause + "\"", d.Reason, StringComparison.Ordinal);
        Assert.Equal(0, api.CoverAsks);
    }

    [Fact]
    public void The_park_vocabulary_is_exactly_the_three_revert_rungs()
    {
        Assert.True(SuccessionRevert.NamesRevertRung("revert-stage"));
        Assert.True(SuccessionRevert.NamesRevertRung("revert-commit"));
        Assert.True(SuccessionRevert.NamesRevertRung("revert-prompt"));
        Assert.False(SuccessionRevert.NamesRevertRung("no-handoff"));
        Assert.False(SuccessionRevert.NamesRevertRung("Revert-Stage"));
        Assert.False(SuccessionRevert.NamesRevertRung(cause: null));
    }

    // ---- the loop guard bounds the fallback only ----------------------------------------------------------------

    [Fact]
    public async Task The_loop_guard_does_not_bound_the_revert_but_bounds_the_covered_fallbackAsync()
    {
        SuccessionGuard strict = new(MinAge: TimeSpan.FromMinutes(30), MinSteps: 100, MaxGenerationsPerDay: 6);

        SuccessionDecision uncovered = await DecideAsync(Ready(covered: false, TimeSpan.FromMinutes(10)), strict);
        SuccessionDecision covered = await DecideAsync(Ready(covered: true, TimeSpan.FromMinutes(10)), strict);

        Assert.Equal(SuccessionKind.Revert, uncovered.Kind);
        Assert.Equal(SuccessionKind.Refuse, covered.Kind);
        Assert.True(covered.NeedsAttention);
        Assert.Contains("under the loop guard's 100", covered.Reason, StringComparison.Ordinal);
    }

    // ---- the --json contract of a revert decision ---------------------------------------------------------------

    [Fact]
    public async Task The_json_of_a_revert_names_the_session_as_both_ids_under_the_landed_eight_keysAsync()
    {
        SuccessionDecision d = await DecideAsync(Ready(covered: false, TimeSpan.FromMinutes(10)));

        JsonObject json = d.ToJson(Track, dryRun: true);

        Assert.Equal(["track", "decision", "reason", "predecessor", "successor", "resume", "needsAttention", "dryRun"], [.. json.Select(p => p.Key)]);
        Assert.Equal("revert", json["decision"]!.GetValue<string>());
        Assert.Equal(Predecessor, json["predecessor"]!.GetValue<string>());
        Assert.False(json["resume"]!.GetValue<bool>());
        Assert.False(json["needsAttention"]!.GetValue<bool>());
        Assert.True(json["dryRun"]!.GetValue<bool>());
    }

    [Fact]
    public async Task The_json_of_a_revert_names_the_session_as_its_own_successorAsync()
    {
        SuccessionDecision d = await DecideAsync(Ready(covered: false, TimeSpan.FromMinutes(10)));

        JsonObject json = d.ToJson(Track, dryRun: false);

        Assert.Equal(Predecessor, json["successor"]?.GetValue<string>());
    }

    // ---- the dual-shape line-steer read -------------------------------------------------------------------------

    /// <summary>
    /// The line steer's blocked-at-the-line exhaustion: the fill reads BELOW the line, so only a listed line steer
    /// (either shape) makes the session exhausted.
    /// </summary>
    private static Api BlockedAtLine(string steerId)
    {
        Api api = Ready(covered: false, TimeSpan.FromMinutes(10));
        api.Resolution = new ContextLineResolution("anthropic/m", 0.9, 1000, "test", "test");
        api.Messages.Insert(11, UserRow(steerId));
        return api;
    }

    [Fact]
    public async Task The_unsalted_line_steer_is_foundAsync()
    {
        SuccessionDecision d = await DecideAsync(BlockedAtLine(SessionMeta.LineSteerId(Predecessor)));

        Assert.Equal(SuccessionKind.Revert, d.Kind);
        Assert.Contains("blocked at its line", d.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_salted_line_steer_is_found_against_the_listings_oldest_rowAsync()
    {
        // The oldest row of the rig's listing is msg_s0.
        SuccessionDecision d = await DecideAsync(BlockedAtLine(SessionMeta.SaltedLineSteerId(Predecessor, "msg_s0")));

        Assert.Equal(SuccessionKind.Revert, d.Kind);
        Assert.Contains("blocked at its line", d.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_steer_salted_by_another_life_or_another_row_is_not_foundAsync()
    {
        SuccessionDecision otherLife = await DecideAsync(BlockedAtLine(SessionMeta.SaltedLineSteerId(Predecessor, "msg_some_earlier_life")));
        SuccessionDecision notOldest = await DecideAsync(BlockedAtLine(SessionMeta.SaltedLineSteerId(Predecessor, "msg_s1")));

        Assert.Equal(SuccessionKind.Skip, otherLife.Kind);
        Assert.Contains("not exhausted", otherLife.Reason, StringComparison.Ordinal);
        Assert.Equal(SuccessionKind.Skip, notOldest.Kind);
    }

    [Fact]
    public async Task No_line_steer_at_all_is_not_foundAsync()
    {
        Api api = Ready(covered: false, TimeSpan.FromMinutes(10));
        api.Resolution = new ContextLineResolution("anthropic/m", 0.9, 1000, "test", "test");

        SuccessionDecision d = await DecideAsync(api);

        Assert.Equal(SuccessionKind.Skip, d.Kind);
    }

    [Fact]
    public void The_three_key_shapes_are_distinct_message_ids_of_the_same_prefix()
    {
        string plain = SessionMeta.LineSteerId(Predecessor);
        string salted = SessionMeta.SaltedLineSteerId(Predecessor, "msg_s0");
        string prompt = SessionMeta.RevertPromptId(Predecessor, "msg_s0");

        Assert.Equal(3, new[] { plain, salted, prompt }.Distinct(StringComparer.Ordinal).Count());
        Assert.All(new[] { plain, salted, prompt }, id => Assert.StartsWith(SessionMeta.MessageIdPrefix, id, StringComparison.Ordinal));
        Assert.NotEqual(SessionMeta.SaltedLineSteerId(Predecessor, "msg_s1"), salted, StringComparer.Ordinal);
        Assert.NotEqual(SessionMeta.RevertPromptId(Predecessor, "msg_s1"), prompt, StringComparer.Ordinal);
        Assert.Equal(prompt, SessionMeta.RevertPromptId(Predecessor, "msg_s0"), StringComparer.Ordinal);
    }
}
