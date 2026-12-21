using System.Net;
using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The revert arm's rung table (#491 slice 1, spec R9 (a)-(e)) driven through <see cref="SuccessionCommand.RunAsync"/>
/// on the ladder fixture's rig: the fake server answers the three revert routes (the stage sets the session row's
/// <c>revert</c>, the commit clears it and EMPTIES the history under the same id, the clear nulls it and appends the
/// synthetic idle) and the prompt on the predecessor's own synthetic route; the decision runs over a read model that
/// answers <c>ReloadCoversAsync</c> false (the plugin-free world — the arm's world) or true (the covered fallback).
/// Every rung has a script seam to refuse, busy-answer or fail it. The state row is read straight off the disk at the
/// stage and the commit (the persist-verified-then-commit order), and after.
/// </summary>
[UnsupportedOSPlatform("windows")]
public sealed class SuccessionRevertArmTests : SuccessionLadderFixture
{
    private const string Target = "msg_s0";

    // One tick's worth of numbers on the scaled clock: a 20 s ride-out polled every 2 s, three prompt posts 1 s apart.
    private static readonly SuccessionRevert.Timing _timing = new(TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(2), PromptAttempts: 3, PromptWait: TimeSpan.FromSeconds(1));

    private readonly string _promptId = SessionMeta.RevertPromptId(Predecessor, Target);

    // The scripts: a non-null answer replaces the route's default behaviour; the call number counts from 1.
    private Func<int, HttpResponseMessage?> _stageScript = _ => null;
    private Func<int, HttpResponseMessage?> _commitScript = _ => null;
    private Func<int, HttpResponseMessage?> _clearScript = _ => null;
    private Func<int, HttpResponseMessage?> _promptScript = _ => null;
    private bool _commitEmpties = true;
    private bool _committed;
    private bool _sessionReadFails;
    private int? _idleAfterPolls;
    private int _stageCalls;
    private int _commitCalls;
    private int _clearCalls;
    private int _promptCalls;
    private int _activePolls;
    private SuccessionState? _rowAtStage;
    private SuccessionState? _rowAtCommit;
    private readonly List<string> _promptIds = [];

    public SuccessionRevertArmTests() => _server.Before = async (request, token) => await BeforeRevertAsync(request, token);

    // ---- the rig's revert routes --------------------------------------------------------------------------------

    private static HttpResponseMessage Busy() => FakeV2Server.Answer(HttpStatusCode.Conflict, """{"_tag":"SessionBusyError"}""");

    private static HttpResponseMessage Refuse() => FakeV2Server.Answer(HttpStatusCode.BadRequest, """{"_tag":"RevertRefused"}""");

    private static HttpResponseMessage NoContent() => new(HttpStatusCode.NoContent);

    private SuccessionState? ReadRow() => File.Exists(RowPath) ? SuccessionState.ReadFile(RowPath) : null;

    private const string SessionRoute = "/api/session/" + Predecessor;
    private const string StageRoute = "POST " + SessionRoute + "/revert/stage";
    private const string CommitRoute = "POST " + SessionRoute + "/revert/commit";
    private const string ClearRoute = "DELETE " + SessionRoute + "/revert";
    private const string PromptRoute = "POST " + SessionRoute + "/synthetic";
    private const string ActiveRoute = "GET /api/session/active";
    private const string SessionGet = "GET " + SessionRoute;

    private async Task<HttpResponseMessage?> BeforeRevertAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        string body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
        switch (request.Method.Method + " " + request.RequestUri!.AbsolutePath)
        {
            case StageRoute:
                return Stage(body);
            case CommitRoute:
                return Commit();
            case ClearRoute:
                return Clear();
            case PromptRoute:
                return Prompt(body);
            case ActiveRoute:
                {
                    PollActive();
                    break;
                }

            case SessionGet when _sessionReadFails:
                return Down();
        }

        return await BeforeAsync(request, cancellationToken);
    }

    private HttpResponseMessage? Stage(string body)
    {
        _stageCalls++;
        _rowAtStage = ReadRow();
        if (_stageScript(_stageCalls) is { } scripted)
        {
            return scripted;
        }

        string asked = JsonNode.Parse(body)!["messageID"]!.GetValue<string>();
        PredecessorSession["revert"] = new JsonObject { ["messageID"] = asked, ["files"] = new JsonArray() };
        return FakeV2Server.Answer(HttpStatusCode.OK, new JsonObject { ["data"] = new JsonObject { ["messageID"] = asked, ["files"] = new JsonArray() } }.ToJsonString());
    }

    private HttpResponseMessage? Commit()
    {
        _commitCalls++;
        _rowAtCommit = ReadRow();
        if (_commitScript(_commitCalls) is { } scripted)
        {
            return scripted;
        }

        if (_commitEmpties)
        {
            PredecessorSession["revert"] = null;
            _messages[Predecessor].Clear();
            _committed = true;
        }

        return NoContent();
    }

    private HttpResponseMessage? Clear()
    {
        _clearCalls++;
        if (_clearScript(_clearCalls) is { } scripted)
        {
            return scripted;
        }

        PredecessorSession["revert"] = null;
        _messages[Predecessor].Add(Idle(_now));
        return NoContent();
    }

    private HttpResponseMessage? Prompt(string body)
    {
        _promptCalls++;
        string id = JsonNode.Parse(body)!["id"]!.GetValue<string>();
        _promptIds.Add(id);
        if (_promptScript(_promptCalls) is { } scripted)
        {
            return scripted;
        }

        _messages[Predecessor].Add(Obj($$$"""{"type":"user","id":"{{{id}}}","time":{"created":1700000040000}}"""));
        return FakeV2Server.Answer(HttpStatusCode.OK, "{\"data\":{}}");
    }

    /// <summary>
    /// The active-state poll of the ride-out: counted, and after <see cref="_idleAfterPolls"/> polls the session is idle.
    /// The base rig answers the read.
    /// </summary>
    private void PollActive()
    {
        _activePolls++;
        if (_idleAfterPolls is not { } after || _activePolls <= after)
        {
            return;
        }

        _ = _active.Remove(Predecessor);
    }

    /// <summary>
    /// The predecessor's read model with the plugin's coverage answered by <c>covers</c>.
    /// </summary>
    private sealed class Gated(ISuccessionApi inner, bool covers) : ISuccessionApi
    {
        public async Task<SessionPage> ListSessionsAsync(string? cursor, CancellationToken cancellationToken) => await inner.ListSessionsAsync(cursor, cancellationToken);

        public async Task<SessionPage> ListArchivedSessionsAsync(string? cursor, CancellationToken cancellationToken) => await inner.ListArchivedSessionsAsync(cursor, cancellationToken);

        public async Task<SessionInfo?> GetSessionAsync(string id, CancellationToken cancellationToken) => await inner.GetSessionAsync(id, cancellationToken);

        public async Task<IReadOnlyList<JsonObject>> MessagesAsync(string id, CancellationToken cancellationToken) => await inner.MessagesAsync(id, cancellationToken);

        public async Task<bool> IsActiveAsync(string id, CancellationToken cancellationToken) => await inner.IsActiveAsync(id, cancellationToken);

        public async Task<JsonNode?> ModelsAsync(string directory, CancellationToken cancellationToken) => await inner.ModelsAsync(directory, cancellationToken);

        public ContextLineResolution? LineFor(string model) => inner.LineFor(model);

        public SuccessionHandoffRead ReadHandoff(string path) => inner.ReadHandoff(path);

        public async Task<string?> RegisteredRootAsync(string repo, string directory) => await inner.RegisteredRootAsync(repo, directory);

        public Task<bool> ReloadCoversAsync(string directory, CancellationToken cancellationToken) => Task.FromResult(covers);
    }

    private async Task<(int Exit, string Output, string Error)> RunArmAsync(bool covered = false, bool stateRoot = true, params string[] extra)
    {
        SuccessionCommand.Host host = new(
            _ => Task.FromResult((Connection(), V2Home.Create(Path.Combine(_base, "v2"), Path.Combine(_base, "realhome")))),
            name => stateRoot && name is StatusIndex.StateDirVariable ? _state : null,
            _clock)
        {
            Read = new Gated(_read, covered),
            RevertTiming = _timing,
        };
        await using StringWriter output = new();
        await using StringWriter error = new();
        int exit = await SuccessionCommand.RunAsync(["--track", Track, .. extra], output, error, host);
        return (exit, output.ToString(), error.ToString());
    }

    private int StageCount => Posts("/revert/stage").Count;

    private int CommitCount => Posts("/revert/commit").Count;

    private int DeleteCount => _server.Requests.Count(r => r.Method is "DELETE");

    private int PromptPosts => _server.Requests.Count(r => r.Method is "POST" && r.PathAndQuery == "/api/session/" + Predecessor + "/synthetic");

    private int PathIndex(string method, string suffix) =>
        IndexOf(r => r.Method == method && r.PathAndQuery.EndsWith(suffix, StringComparison.Ordinal));

    private void WritePendingRow(string? target = null)
    {
        SuccessionState.WriteFile(RowPath, new SuccessionState(SuccessionState.SchemaName, Track, Predecessor, Predecessor,
            SuccessionRevert.StepPendingPrompt, Attempts: 0, Notice: null, Reason: null, NeedsAttention: false, "2026-12-01T00:00:00Z",
            new PendingPrompt(Predecessor, target ?? Target, _promptId, Handoff, "2026-12-01T00:00:00Z")));
    }

    /// <summary>
    /// The plugin's park (R4): reloadFailed with <paramref name="cause"/>, and the line steer that anchors the handoff's
    /// write when the fill is not read (the parked path reads no fill).
    /// </summary>
    private void ParkWithLineSteer(string cause)
    {
        PredecessorSession["metadata"]!["reloadFailed"] = Obj($$"""{"cause":"{{cause}}","at":"2026-12-01T00:00:00Z"}""");
        _messages[Predecessor].Insert(2, Obj($$"""{"type":"user","id":"{{SessionMeta.LineSteerId(Predecessor)}}"}"""));
    }

    private void SimulateCommitted()
    {
        _messages[Predecessor].Clear();
        _committed = true;
    }

    private void StageBoundaryOnTarget() =>
        PredecessorSession["revert"] = new JsonObject { ["messageID"] = Target, ["files"] = new JsonArray() };

    private static JsonObject Only(string output) => (JsonObject)JsonNode.Parse(Assert.Single(output.TrimEnd().Split('\n')))!;

    private static void AssertEightKeys(JsonObject json)
    {
        string[] keys = [.. json.Select(p => p.Key)];
        Assert.Equal(_eightKeys, keys);
    }

    private static readonly string[] _eightKeys = ["track", "decision", "reason", "predecessor", "successor", "resume", "needsAttention", "dryRun"];

    // ---- the happy triple: persist-verified, stage, commit, prompt in place ---------------------------------------

    [Fact]
    public async Task The_triple_persists_the_verified_row_then_stages_commits_and_prompts_the_same_sessionAsync()
    {
        (int exit, string output, string error) = await RunArmAsync();

        Assert.Equal(0, exit);
        Assert.Equal(string.Empty, error);
        Assert.Contains($"opencode2 succeed: track {Track}: reverted: ", output, StringComparison.Ordinal);

        // No successor, no archive, no cleanup.
        Assert.Empty(_server.Creates);
        Assert.Empty(Patches);
        Assert.Equal(0, DeleteCount);
        Assert.False(IsArchived(PredecessorSession));
        Assert.Null(SuccessorSession);

        // The stage names the listing's OLDEST row.
        FakeV2Server.Seen stage = Assert.Single(Posts("/revert/stage"));
        Assert.Equal("/api/session/" + Predecessor + "/revert/stage", stage.PathAndQuery);
        Assert.Equal("""{"messageID":"msg_s0"}""", stage.Body);

        // The authoritative row was on disk, verified against THIS attempt's triple, BEFORE the stage and the commit.
        foreach (SuccessionState? row in new[] { _rowAtStage, _rowAtCommit })
        {
            Assert.NotNull(row);
            Assert.Equal(SuccessionRevert.StepPendingPrompt, row.Step);
            Assert.Equal(Predecessor, row.Predecessor);
            Assert.Equal(Predecessor, row.Successor);
            Assert.True(row.PendingPrompt!.Verifies(Predecessor, Target, _promptId));
            Assert.Equal(Handoff, row.PendingPrompt.Handoff);
        }

        // The order: stage, commit, prompt — the prompt on the SAME session's synthetic route.
        int commit = PathIndex("POST", "/revert/commit");
        int prompt = PathIndex("POST", "/api/session/" + Predecessor + "/synthetic");
        Assert.True(PathIndex("POST", "/revert/stage") < commit && commit < prompt, $"stage {I(PathIndex("POST", "/revert/stage"))}, commit {I(commit)}, prompt {I(prompt)}");
        FakeV2Server.Seen prompted = Assert.Single(Steers);
        JsonObject body = (JsonObject)JsonNode.Parse(prompted.Body!)!;
        Assert.Equal(["id", "text", "delivery"], [.. body.Select(p => p.Key)]);
        Assert.Equal(_promptId, body["id"]!.GetValue<string>());
        Assert.Equal("steer", body["delivery"]!.GetValue<string>());
        Assert.Contains(Handoff, body["text"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Contains("reverted to its start", body["text"]!.GetValue<string>(), StringComparison.Ordinal);

        // The row retires with the delivered prompt: the pendingPrompt object leaves, the row object stays.
        SuccessionState? after = ReadRow();
        Assert.NotNull(after);
        Assert.Null(after.PendingPrompt);
    }

    [Fact]
    public async Task The_launcher_generates_no_salted_line_key_the_only_synthetic_post_is_the_revert_promptAsync()
    {
        _ = await RunArmAsync();

        string salted = SessionMeta.SaltedLineSteerId(Predecessor, Target);
        string plain = SessionMeta.LineSteerId(Predecessor);
        Assert.Equal([_promptId], _promptIds);
        Assert.DoesNotContain(salted, _promptIds, StringComparer.Ordinal);
        Assert.DoesNotContain(plain, _promptIds, StringComparer.Ordinal);
        Assert.DoesNotContain(_server.Requests, r => r.Body is { } b && (b.Contains(salted, StringComparison.Ordinal) || b.Contains(plain, StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Under_json_the_decision_object_is_the_only_stdout_and_names_the_session_as_both_idsAsync()
    {
        (int exit, string output, string error) = await RunArmAsync(extra: "--json");

        Assert.Equal(0, exit);
        Assert.Equal(string.Empty, error);
        JsonObject json = Only(output);
        AssertEightKeys(json);
        Assert.Equal("revert", json["decision"]!.GetValue<string>());
        Assert.Equal(Predecessor, json["predecessor"]!.GetValue<string>());

        // The doc'd contract names the session as its own successor too; the plan's object prints the fallback's
        // successor id (src finding, pinned by the skipped row in SuccessionRevertPlanTests).
        Assert.False(json["resume"]!.GetValue<bool>());
        Assert.False(json["needsAttention"]!.GetValue<bool>());
        Assert.False(json["dryRun"]!.GetValue<bool>());
        Assert.Equal(1, StageCount);
        Assert.Empty(_server.Creates);
    }

    [Fact]
    public async Task A_dry_run_prints_the_revert_line_and_touches_nothingAsync()
    {
        (int exit, string output, _) = await RunArmAsync(extra: "--dry-run");

        Assert.Equal(0, exit);
        Assert.Contains($"opencode2 succeed (dry run): track {Track}: would revert session {Predecessor} in place", output, StringComparison.Ordinal);
        Assert.Equal(0, StageCount);
        Assert.Equal(0, CommitCount);
        Assert.Equal(0, PromptPosts);
        Assert.False(File.Exists(RowPath));
    }

    // ---- the covered world keeps the fallback --------------------------------------------------------------------

    [Fact]
    public async Task A_covered_session_runs_the_fallback_spawn_and_never_touches_the_revert_routesAsync()
    {
        (int exit, string output, _) = await RunArmAsync(covered: true);

        Assert.Equal(0, exit);
        Assert.Contains($"succession done: successor {_successor} (generation 2)", output, StringComparison.Ordinal);
        Assert.Equal(0, StageCount);
        Assert.Equal(0, CommitCount);
        Assert.Equal(0, DeleteCount);
        _ = Assert.Single(_server.Creates);
        Assert.True(IsArchived(PredecessorSession));
        Assert.NotNull(SuccessorSession);
    }

    [Fact]
    public async Task A_covered_session_under_json_prints_one_spawn_objectAsync()
    {
        (int exit, string output, _) = await RunArmAsync(covered: true, extra: "--json");

        Assert.Equal(0, exit);
        JsonObject json = Only(output);
        Assert.Equal("spawn", json["decision"]!.GetValue<string>());
        Assert.Equal(Predecessor, json["predecessor"]!.GetValue<string>());
        Assert.Equal(_successor, json["successor"]!.GetValue<string>());
    }

    // ---- the persist rung ---------------------------------------------------------------------------------------

    [Fact]
    public async Task With_no_state_root_the_row_cannot_be_verified_so_no_commit_happens_and_the_fallback_runsAsync()
    {
        (int exit, _, string error) = await RunArmAsync(stateRoot: false);

        Assert.Equal(0, exit);
        Assert.Contains("could not be written and verified, so no commit happens without it", error, StringComparison.Ordinal);
        Assert.Equal(0, StageCount);
        Assert.Equal(0, CommitCount);
        Assert.Equal(0, DeleteCount);
        _ = Assert.Single(_server.Creates);
    }

    [Fact]
    public void A_stale_row_of_another_attempt_does_not_verify_the_session_target_and_attempt_all_count()
    {
        PendingPrompt row = new("ses_a", "msg_t", "msg_attempt", "/h.md", "2026-12-01T00:00:00Z");

        Assert.True(row.Verifies("ses_a", "msg_t", "msg_attempt"));
        Assert.False(row.Verifies("ses_b", "msg_t", "msg_attempt"));
        Assert.False(row.Verifies("ses_a", "msg_other_target", "msg_attempt"));
        Assert.False(row.Verifies("ses_a", "msg_t", "msg_other_attempt"));
        Assert.Null(PendingPrompt.Read(Obj("""{"pendingPrompt":{"session":"ses_a","target":"msg_t","attempt":"msg_attempt"}}""")));
        Assert.Null(PendingPrompt.Read(Obj("""{"step":"done"}""")));
    }

    [Fact]
    public void A_ladder_write_drops_the_pending_prompt_object_the_deliberate_retirement_backstop()
    {
        SuccessionState row = new(SuccessionState.SchemaName, Track, Predecessor, Predecessor, SuccessionRevert.StepPendingPrompt, Attempts: 0, Notice: null,
            Reason: null, NeedsAttention: false, "2026-12-01T00:00:00Z", new PendingPrompt(Predecessor, Target, _promptId, Handoff, At: null));

        Assert.NotNull(row.PendingPrompt);
        Assert.Null(row.With(_clock, "stage", attempts: 0).PendingPrompt);
    }

    // ---- the stage rung -----------------------------------------------------------------------------------------

    [Fact]
    public async Task A_refused_stage_retires_the_row_needs_no_cleanup_and_hands_over_to_the_fallbackAsync()
    {
        _stageScript = _ => Refuse();

        (int exit, _, string error) = await RunArmAsync();

        Assert.Equal(0, exit);
        Assert.Contains("the revert arm handed over to the fallback ladder", error, StringComparison.Ordinal);
        Assert.Contains("nothing was staged and nothing needs cleanup", error, StringComparison.Ordinal);
        Assert.Equal(1, StageCount);
        Assert.Equal(0, CommitCount);
        Assert.Equal(0, DeleteCount);
        _ = Assert.Single(_server.Creates);
        Assert.Null(ReadRow()!.PendingPrompt);
        Assert.Equal("done", ReadRow()!.Step);
    }

    [Fact]
    public async Task A_stage_that_answers_a_boundary_on_another_target_clears_before_the_handoverAsync()
    {
        // The wrong-answer stage: the 200 stood the boundary on a FOREIGN message — a boundary DOES stand, so the
        // clear-before-fallback rung must DELETE it (and confirm `revert` null) before the row retires and the
        // fallback spawns (the review's finding 2: the clear used to be skipped).
        _stageScript = _ =>
        {
            PredecessorSession["revert"] = new JsonObject { ["messageID"] = "msg_elsewhere", ["files"] = new JsonArray() };
            return FakeV2Server.Answer(HttpStatusCode.OK, """{"data":{"messageID":"msg_elsewhere","files":[]}}""");
        };

        (int exit, _, string error) = await RunArmAsync();

        Assert.Equal(0, exit);
        Assert.Contains("the revert arm handed over to the fallback ladder", error, StringComparison.Ordinal);
        Assert.Contains("not the target msg_s0 it was asked for", error, StringComparison.Ordinal);
        Assert.Contains("the staged boundary was cleared and confirmed null and the pending-prompt row retired before the handover", error, StringComparison.Ordinal);
        Assert.Equal(0, CommitCount);
        Assert.Equal(1, DeleteCount);
        Assert.Null(PredecessorSession["revert"]);
        _ = Assert.Single(_server.Creates);

        // stage < clear < the session read confirming revert null < the fallback's create.
        int stage = PathIndex("POST", "/revert/stage");
        int clear = IndexOf(r => r.Method is "DELETE");
        int confirm = _server.Requests.ToList().FindIndex(clear + 1, r => r.Method is "GET" && r.PathAndQuery == "/api/session/" + Predecessor);
        int create = IndexOf(r => r.Method is "POST" && r.PathAndQuery is "/api/session");
        Assert.True(stage < clear && clear < confirm && confirm < create,
            $"stage {I(stage)}, clear {I(clear)}, confirm {I(confirm)}, create {I(create)}");
        Assert.Null(ReadRow()!.PendingPrompt);
    }

    // ---- the commit rung and the clear-before-fallback ------------------------------------------------------------

    [Fact]
    public async Task A_refused_commit_clears_the_boundary_confirms_revert_null_then_hands_overAsync()
    {
        _commitScript = _ => Refuse();

        (int exit, _, string error) = await RunArmAsync();

        Assert.Equal(0, exit);
        Assert.Contains("the staged boundary was cleared and confirmed null and the pending-prompt row retired before the handover", error, StringComparison.Ordinal);
        Assert.Equal(1, DeleteCount);
        Assert.Null(PredecessorSession["revert"]);

        // stage < commit < clear < the session read confirming revert null < the fallback's create.
        int stage = PathIndex("POST", "/revert/stage");
        int commit = PathIndex("POST", "/revert/commit");
        int clear = IndexOf(r => r.Method is "DELETE");
        int confirm = _server.Requests.ToList().FindIndex(clear + 1, r => r.Method is "GET" && r.PathAndQuery == "/api/session/" + Predecessor);
        int create = IndexOf(r => r.Method is "POST" && r.PathAndQuery is "/api/session");
        Assert.True(stage < commit && commit < clear && clear < confirm && confirm < create,
            $"stage {I(stage)}, commit {I(commit)}, clear {I(clear)}, confirm {I(confirm)}, create {I(create)}");
        _ = Assert.Single(_server.Creates);
        Assert.Equal(0, PromptPosts);
        Assert.Null(ReadRow()!.PendingPrompt);
    }

    [Fact]
    public async Task A_clear_that_fails_once_is_retried_before_any_fallback_stepAsync()
    {
        _commitScript = _ => Refuse();
        _clearScript = n => n is 1 ? Down() : null;

        (int exit, _, _) = await RunArmAsync();

        Assert.Equal(0, exit);
        Assert.Equal(2, DeleteCount);
        _ = Assert.Single(_server.Creates);
        Assert.Null(PredecessorSession["revert"]);
    }

    [Fact]
    public async Task A_clear_that_still_fails_leaves_the_row_standing_and_refuses_the_fallback_under_the_boundaryAsync()
    {
        _commitScript = _ => Refuse();
        _clearScript = _ => Down();

        (int exit, _, string error) = await RunArmAsync();

        Assert.Equal(2, exit);
        Assert.Equal(SuccessionRevert.ClearAttempts, DeleteCount);
        Assert.Contains("no fallback step runs under a standing boundary", error, StringComparison.Ordinal);
        Assert.Empty(_server.Creates);
        Assert.NotNull(PredecessorSession["revert"]);
        SuccessionState row = ReadRow()!;
        Assert.True(row.PendingPrompt!.Verifies(Predecessor, Target, _promptId));
    }

    [Fact]
    public async Task A_clear_that_answers_204_but_leaves_revert_set_is_not_confirmed_and_refuses_the_fallbackAsync()
    {
        _commitScript = _ => Refuse();
        _clearScript = _ => NoContent();

        (int exit, _, string error) = await RunArmAsync();

        Assert.Equal(2, exit);
        Assert.Contains("the row's revert is not null after the clear", error, StringComparison.Ordinal);
        Assert.Empty(_server.Creates);
        Assert.NotNull(ReadRow()!.PendingPrompt);
    }

    // ---- the busy 409 ride-out ----------------------------------------------------------------------------------

    [Fact]
    public async Task A_busy_stage_is_ridden_out_after_the_session_goes_idle_then_retriedAsync()
    {
        _stageScript = n => n is 1 ? Busy() : null;
        _ = _active.Add(Predecessor);
        _idleAfterPolls = 1;

        (int exit, string output, _) = await RunArmAsync();

        Assert.Equal(0, exit);
        Assert.Contains("reverted:", output, StringComparison.Ordinal);
        Assert.Equal(2, StageCount);
        Assert.True(_activePolls >= 2, "the ride-out polled the session's active state until idle: " + I(_activePolls));
        Assert.Equal(1, CommitCount);
        Assert.Empty(_server.Creates);
    }

    [Fact]
    public async Task A_busy_commit_is_ridden_out_then_retried_and_the_prompt_followsAsync()
    {
        _commitScript = n => n is 1 ? Busy() : null;

        (int exit, _, _) = await RunArmAsync();

        Assert.Equal(0, exit);
        Assert.Equal(1, StageCount);
        Assert.Equal(2, CommitCount);
        Assert.Equal(1, PromptPosts);
        Assert.Equal(0, DeleteCount);
    }

    [Fact]
    public async Task A_session_busy_past_the_ride_out_bound_hands_over_with_nothing_to_cleanAsync()
    {
        _stageScript = _ => Busy();
        _ = _active.Add(Predecessor);
        _onCreate = () => _active.Clear();

        (int exit, _, string error) = await RunArmAsync();

        Assert.Equal(0, exit);
        Assert.Contains("the session stayed busy past the ride-out bound", error, StringComparison.Ordinal);
        Assert.Equal(1, StageCount);
        Assert.Equal(0, CommitCount);
        Assert.Equal(0, DeleteCount);
        _ = Assert.Single(_server.Creates);
    }

    [Fact]
    public async Task A_busy_stage_whose_active_read_says_idle_does_not_hammer_the_routesAsync()
    {
        // The spin case (the re-review's follow-up): the stage answers busy but the active read says idle, so
        // WaitIdleAsync returns true at once — without the pace the loop re-calls in a tight spin until the bound
        // (on the scaled clock the spin would never even reach it: the clock only moves through the delays).
        _stageScript = _ => Busy();

        (int exit, _, string error) = await RunArmAsync();

        Assert.Equal(0, exit);
        Assert.Contains("the session stayed busy past the ride-out bound", error, StringComparison.Ordinal);
        Assert.Equal(0, DeleteCount);
        _ = Assert.Single(_server.Creates);

        // The pace pins the counts: each retry waits one RideOutPoll, so the stage calls and the active polls stay
        // bounded by the ride-out bound divided by the poll (plus the call that lands on the deadline itself).
        int bound = (int)(_timing.RideOut.TotalMilliseconds / _timing.RideOutPoll.TotalMilliseconds) + 1;
        Assert.True(StageCount <= bound, $"the stage route was called {I(StageCount)} times, over the bound {I(bound)}");
        Assert.True(_activePolls <= bound, $"the active state was polled {I(_activePolls)} times, over the bound {I(bound)}");
    }

    // ---- the prompt rung: only if gone, and the retries ---------------------------------------------------------

    [Fact]
    public async Task A_listing_read_that_fails_after_the_commit_is_not_gone_so_no_prompt_goesAsync()
    {
        _messagesFail = _ => _committed;

        (int exit, _, string error) = await RunArmAsync();

        Assert.Equal(2, exit);
        Assert.Contains("failed: revert:", error, StringComparison.Ordinal);
        Assert.Contains("no prompt goes and the pending-prompt row stands", error, StringComparison.Ordinal);
        Assert.Equal(0, PromptPosts);
        Assert.Empty(_server.Creates);
        Assert.NotNull(ReadRow()!.PendingPrompt);
    }

    [Fact]
    public async Task A_commit_that_answers_while_the_target_is_still_listed_sends_no_promptAsync()
    {
        _commitEmpties = false;

        (int exit, _, string error) = await RunArmAsync();

        Assert.Equal(2, exit);
        Assert.Contains("is still listed", error, StringComparison.Ordinal);
        Assert.Equal(0, PromptPosts);
        Assert.Empty(_server.Creates);
        Assert.NotNull(ReadRow()!.PendingPrompt);
    }

    [Fact]
    public async Task A_prompt_not_delivered_in_three_posts_exits_2_and_the_row_stays_authoritativeAsync()
    {
        _promptScript = _ => Down();

        (int exit, _, string error) = await RunArmAsync();

        Assert.Equal(2, exit);
        Assert.Equal(3, PromptPosts);
        Assert.Contains("was not delivered in 3 attempts", error, StringComparison.Ordinal);
        Assert.Empty(_server.Creates);
        Assert.True(ReadRow()!.PendingPrompt!.Verifies(Predecessor, Target, _promptId));
        Assert.Equal(1, CommitCount);
    }

    // ---- the next tick's resume ---------------------------------------------------------------------------------

    [Fact]
    public async Task The_resume_sends_the_pending_prompt_only_because_the_target_is_gone_then_retires_the_rowAsync()
    {
        _promptScript = _ => Down();
        _ = await RunArmAsync();
        _promptScript = _ => null;
        int postsBefore = PromptPosts;

        (int exit, string output, string error) = await RunArmAsync();

        Assert.Equal(0, exit);
        Assert.Equal(string.Empty, error);
        Assert.Contains("reverted (resumed): the pending prompt " + _promptId, output, StringComparison.Ordinal);
        Assert.Equal(postsBefore + 1, PromptPosts);
        Assert.Equal(_promptId, _promptIds[^1]);
        Assert.Equal(1, CommitCount);
        Assert.Equal(1, StageCount);
        Assert.Null(ReadRow()!.PendingPrompt);
        Assert.Empty(_server.Creates);
    }

    [Fact]
    public async Task The_resume_under_json_prints_its_own_object_with_resume_trueAsync()
    {
        _promptScript = _ => Down();
        _ = await RunArmAsync();
        _promptScript = _ => null;

        (int exit, string output, _) = await RunArmAsync(extra: "--json");

        Assert.Equal(0, exit);
        JsonObject json = Only(output);
        AssertEightKeys(json);
        Assert.Equal("revert", json["decision"]!.GetValue<string>());
        Assert.Equal(Predecessor, json["predecessor"]!.GetValue<string>());
        Assert.Equal(Predecessor, json["successor"]!.GetValue<string>());
        Assert.True(json["resume"]!.GetValue<bool>());
        Assert.False(json["needsAttention"]!.GetValue<bool>());
        Assert.False(json["dryRun"]!.GetValue<bool>());
    }

    [Fact]
    public async Task A_prompt_already_listed_is_not_posted_again_and_the_row_retiresAsync()
    {
        WritePendingRow();
        SimulateCommitted();
        _messages[Predecessor].Add(Obj($$$"""{"type":"user","id":"{{{_promptId}}}","time":{"created":1700000040000}}"""));

        (int exit, _, _) = await RunArmAsync();

        Assert.Equal(0, exit);
        Assert.Equal(0, PromptPosts);
        Assert.Null(ReadRow()!.PendingPrompt);
    }

    [Fact]
    public async Task A_resume_whose_listing_cannot_be_read_fails_closed_and_keeps_the_rowAsync()
    {
        WritePendingRow();
        SimulateCommitted();
        _messagesFail = _ => true;

        (int exit, _, string error) = await RunArmAsync();

        Assert.Equal(2, exit);
        Assert.Contains("the listing could not be read", error, StringComparison.Ordinal);
        Assert.Equal(0, PromptPosts);
        Assert.NotNull(ReadRow()!.PendingPrompt);
    }

    [Fact]
    public async Task A_resume_whose_session_cannot_be_read_fails_closed_and_keeps_the_rowAsync()
    {
        WritePendingRow();
        SimulateCommitted();
        _sessionReadFails = true;

        (int exit, _, string error) = await RunArmAsync();

        Assert.Equal(2, exit);
        Assert.Contains("the session could not be read", error, StringComparison.Ordinal);
        Assert.Equal(0, PromptPosts);
        Assert.NotNull(ReadRow()!.PendingPrompt);
    }

    [Fact]
    public async Task A_dry_run_resume_decides_and_prints_and_mutates_nothingAsync()
    {
        WritePendingRow();
        SimulateCommitted();

        (int exit, string output, _) = await RunArmAsync(extra: ["--dry-run", "--json"]);

        Assert.Equal(0, exit);
        JsonObject json = Only(output);
        Assert.True(json["resume"]!.GetValue<bool>());
        Assert.True(json["dryRun"]!.GetValue<bool>());
        Assert.Contains("a real run would send the pending prompt", json["reason"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal(0, PromptPosts);
        Assert.NotNull(ReadRow()!.PendingPrompt);
    }

    // ---- the needs-attention park ------------------------------------------------------------------------------

    [Fact]
    public async Task The_needs_attention_park_under_json_prints_the_symmetric_object_and_drops_the_rowAsync()
    {
        _promptScript = _ => Down();
        (int first, _, _) = await RunArmAsync();
        Assert.Equal(2, first);
        Assert.NotNull(ReadRow()!.PendingPrompt);

        (int exit, string output, string error) = await RunArmAsync(extra: "--json");

        Assert.Equal(2, exit);
        JsonObject json = Only(output);
        AssertEightKeys(json);
        Assert.Equal(Track, json["track"]!.GetValue<string>());
        Assert.Equal("revert", json["decision"]!.GetValue<string>());
        Assert.Equal(Predecessor, json["predecessor"]!.GetValue<string>());
        Assert.Equal(Predecessor, json["successor"]!.GetValue<string>());
        Assert.True(json["resume"]!.GetValue<bool>());
        Assert.True(json["needsAttention"]!.GetValue<bool>());
        Assert.False(json["dryRun"]!.GetValue<bool>());
        string reason = json["reason"]!.GetValue<string>();
        Assert.Contains("was not delivered in 3 attempts after the commit emptied it", reason, StringComparison.Ordinal);
        Assert.Contains($"(the boundary target {Target} is gone from the listing)", reason, StringComparison.Ordinal);
        Assert.Contains("needs-attention: the pending-prompt row was dropped with the park", error, StringComparison.Ordinal);

        // The notice row stands for `status`; the pendingPrompt object does NOT survive the park.
        SuccessionState row = ReadRow()!;
        Assert.Null(row.PendingPrompt);
        Assert.True(row.NeedsAttention);
        Assert.Equal(SuccessionRevert.NoticePendingPrompt, row.Notice);
        Assert.Equal(SuccessionRevert.StepPendingPrompt, row.Step);

        // No later tick prompts off the dropped row.
        int posts = PromptPosts;
        _promptScript = _ => null;
        (int third, _, _) = await RunArmAsync();
        Assert.Equal(0, third);
        Assert.Equal(posts, PromptPosts);
    }

    [Fact]
    public async Task The_needs_attention_park_in_plain_mode_prints_nothing_on_stdout_and_one_failure_lineAsync()
    {
        _promptScript = _ => Down();
        _ = await RunArmAsync();

        (int exit, string output, string error) = await RunArmAsync();

        Assert.Equal(2, exit);
        Assert.Equal(string.Empty, output);
        Assert.Contains("failed: pending-prompt:", error, StringComparison.Ordinal);
        Assert.Null(ReadRow()!.PendingPrompt);
        Assert.True(ReadRow()!.NeedsAttention);
    }

    // ---- the state row's retirement ways, and never while a boundary stands ----------------------------------------

    [Fact]
    public async Task A_commit_that_never_happened_with_no_boundary_drops_the_row_and_the_ordinary_arms_decideAsync()
    {
        WritePendingRow();

        // The ordinary plan then skips (the turn is running), so the resume's drop is all that happens.
        _ = _messages[Predecessor].RemoveAll(m => Json.Str(m, "type") is "idle");
        _ = _active.Add(Predecessor);

        (int exit, _, string error) = await RunArmAsync();

        Assert.Equal(0, exit);
        Assert.Contains("the commit never happened; the row was dropped", error, StringComparison.Ordinal);
        Assert.Null(ReadRow()!.PendingPrompt);
        Assert.Equal(0, StageCount);
        Assert.Equal(0, CommitCount);
        Assert.Equal(0, PromptPosts);
    }

    [Fact]
    public async Task A_boundary_still_staged_on_the_listed_target_finishes_the_commit_and_prompts_in_the_same_tickAsync()
    {
        // The MATCHING-boundary control for the foreign-boundary check (the slice-1 review's follow-up): the boundary
        // IS this attempt's (its messageID is the row's target), so the commit proceeds as before.
        WritePendingRow();
        StageBoundaryOnTarget();

        (int exit, string output, _) = await RunArmAsync();

        Assert.Equal(0, exit);
        Assert.Contains("reverted (resumed)", output, StringComparison.Ordinal);
        Assert.Equal(0, StageCount);
        Assert.Equal(1, CommitCount);
        Assert.Equal(1, PromptPosts);
        Assert.Null(ReadRow()!.PendingPrompt);
        Assert.Empty(_server.Creates);
    }

    [Fact]
    public async Task A_resume_whose_staged_boundary_names_another_message_fails_leaves_it_standing_and_never_commits_or_clears_itAsync()
    {
        // The foreign-boundary branch of the boundary-target check (the slice-1 review's follow-up): a boundary
        // standing on ANOTHER message than the row's target is an operator-staged one. The resume must never commit
        // or clear it: the row retires, the verb fails (exit 2) naming both ids, and the boundary is left standing
        // untouched for the operator.
        WritePendingRow();
        PredecessorSession["revert"] = new JsonObject { ["messageID"] = "msg_operator", ["files"] = new JsonArray() };

        (int exit, string output, string error) = await RunArmAsync();

        Assert.Equal(2, exit);
        Assert.Equal(string.Empty, output);
        Assert.Contains("msg_operator", error, StringComparison.Ordinal);
        Assert.Contains(Target, error, StringComparison.Ordinal);
        Assert.Contains("not the launcher's", error, StringComparison.Ordinal);
        Assert.Contains("LEFT STANDING", error, StringComparison.Ordinal);

        // No stage, no commit, no clear, no prompt, no fallback spawn — and the operator's boundary untouched on the
        // fake (the commit's and the clear's own mutations would have nulled or emptied it).
        Assert.Equal(0, StageCount);
        Assert.Equal(0, CommitCount);
        Assert.Equal(0, DeleteCount);
        Assert.Equal(0, PromptPosts);
        Assert.Empty(_server.Creates);
        Assert.Equal("msg_operator", Json.Str((JsonObject)PredecessorSession["revert"]!, "messageID"));

        // The row retired: a row whose target never leaves the listing would resume into this same refusal forever.
        Assert.Null(ReadRow()!.PendingPrompt);
    }

    [Fact]
    public async Task A_resume_whose_staged_boundary_names_no_readable_message_is_foreign_and_left_standing_tooAsync()
    {
        // The unreadable id is the same check's fail-closed side: a boundary whose messageID cannot be read is not
        // PROVEN this attempt's, so it is not committed either — left standing, the row retired, the verb failed.
        WritePendingRow();
        PredecessorSession["revert"] = new JsonObject { ["files"] = new JsonArray() };

        (int exit, _, string error) = await RunArmAsync();

        Assert.Equal(2, exit);
        Assert.Contains("no readable message id", error, StringComparison.Ordinal);
        Assert.Contains(Target, error, StringComparison.Ordinal);
        Assert.Equal(0, CommitCount);
        Assert.Equal(0, DeleteCount);
        Assert.Null(ReadRow()!.PendingPrompt);
        Assert.NotNull(PredecessorSession["revert"]);
    }

    [Fact]
    public async Task A_dry_run_resume_over_a_foreign_boundary_prints_the_left_standing_branch_and_mutates_nothingAsync()
    {
        // The dry-run mirrors the branch the real run would take: the operator's boundary named, no action on it.
        WritePendingRow();
        PredecessorSession["revert"] = new JsonObject { ["messageID"] = "msg_operator", ["files"] = new JsonArray() };

        (int exit, string output, string error) = await RunArmAsync(extra: ["--dry-run", "--json"]);

        Assert.Equal(0, exit);
        Assert.Equal(string.Empty, error);
        JsonObject json = Only(output);
        AssertEightKeys(json);
        Assert.True(json["resume"]!.GetValue<bool>());
        Assert.True(json["dryRun"]!.GetValue<bool>());
        string reason = json["reason"]!.GetValue<string>();
        Assert.Contains("msg_operator", reason, StringComparison.Ordinal);
        Assert.Contains(Target, reason, StringComparison.Ordinal);
        Assert.Contains("not the launcher's", reason, StringComparison.Ordinal);
        Assert.Contains("LEFT STANDING", reason, StringComparison.Ordinal);
        Assert.Equal(0, CommitCount);
        Assert.Equal(0, DeleteCount);
        Assert.Equal(0, PromptPosts);
        Assert.NotNull(ReadRow()!.PendingPrompt);
        Assert.Equal("msg_operator", Json.Str((JsonObject)PredecessorSession["revert"]!, "messageID"));
    }

    [Fact]
    public async Task A_boundary_that_cannot_be_committed_or_cleared_keeps_the_row_the_row_never_retires_under_a_boundaryAsync()
    {
        WritePendingRow();
        StageBoundaryOnTarget();
        _commitScript = _ => Refuse();
        _clearScript = _ => Down();

        (int exit, _, string error) = await RunArmAsync();

        Assert.Equal(2, exit);
        Assert.Contains("the boundary stands, the row stands for the next tick's resume", error, StringComparison.Ordinal);
        Assert.Equal(SuccessionRevert.ClearAttempts, DeleteCount);
        Assert.Equal(0, PromptPosts);
        Assert.Empty(_server.Creates);
        Assert.NotNull(PredecessorSession["revert"]);
        Assert.True(ReadRow()!.PendingPrompt!.Verifies(Predecessor, Target, _promptId));
    }

    [Fact]
    public async Task A_refused_commit_with_a_clean_clear_drops_the_row_and_the_ordinary_arms_re_deriveAsync()
    {
        WritePendingRow();
        StageBoundaryOnTarget();
        _commitScript = n => n is 1 ? Refuse() : null;

        (int exit, string output, string error) = await RunArmAsync();

        Assert.Equal(0, exit);
        Assert.Contains("the staged boundary was cleared and confirmed null and the row was dropped", error, StringComparison.Ordinal);
        Assert.Equal(1, DeleteCount);

        // The re-derived arm is the fresh revert (the session still reads as exhausted at its line): it commits this time.
        Assert.Equal(1, StageCount);
        Assert.Equal(2, CommitCount);
        Assert.Contains("reverted:", output, StringComparison.Ordinal);
        Assert.Equal(1, PromptPosts);
        Assert.Null(ReadRow()!.PendingPrompt);
    }

    [Fact]
    public async Task A_revert_named_park_wins_over_the_row_drops_it_and_the_fallback_spawn_runsAsync()
    {
        WritePendingRow();
        ParkWithLineSteer("revert-prompt");

        (int exit, _, string error) = await RunArmAsync();

        Assert.Equal(0, exit);
        Assert.Contains("names the revert rung \"revert-prompt\"", error, StringComparison.Ordinal);
        Assert.Equal(0, StageCount);
        Assert.Equal(0, PromptPosts);
        _ = Assert.Single(_server.Creates);
        Assert.Null(ReadRow()!.PendingPrompt);
    }

    [Fact]
    public async Task A_session_that_is_gone_drops_the_row_and_the_plan_skipsAsync()
    {
        WritePendingRow();
        _ = _server.Sessions.RemoveAll(s => s["id"]!.GetValue<string>() == Predecessor);

        (int exit, _, string error) = await RunArmAsync();

        Assert.Equal(0, exit);
        Assert.Contains($"the pending-prompt row's session {Predecessor} is gone; the row was dropped", error, StringComparison.Ordinal);
        Assert.Null(ReadRow()!.PendingPrompt);
        Assert.Equal(0, StageCount);
    }

    // ---- the stale park ----------------------------------------------------------------------------------------

    [Fact]
    public async Task An_older_life_s_park_is_cleared_after_the_commit_before_the_promptAsync()
    {
        _commitScript = _ =>
        {
            PredecessorSession["metadata"]!["reloadFailed"] = Obj("""{"cause":"no-handoff","at":"2026-12-01T00:00:00Z"}""");
            return null;
        };

        (int exit, _, string error) = await RunArmAsync();

        Assert.Equal(0, exit);
        Assert.Contains($"the stale reloadFailed park of {Predecessor} was cleared after the revert", error, StringComparison.Ordinal);
        FakeV2Server.Seen patch = Assert.Single(Patches);
        Assert.Equal("/api/session/" + Predecessor, patch.PathAndQuery);
        JsonObject metadata = (JsonObject)JsonNode.Parse(patch.Body!)!["metadata"]!;
        Assert.False(metadata.ContainsKey("reloadFailed"));
        Assert.Equal(Track, metadata["track"]!.GetValue<string>());
        int commit = PathIndex("POST", "/revert/commit");
        int patched = IndexOf(r => r.Method is "PATCH");
        int prompt = PathIndex("POST", "/api/session/" + Predecessor + "/synthetic");
        Assert.True(commit < patched && patched < prompt, $"commit {I(commit)}, patch {I(patched)}, prompt {I(prompt)}");
        Assert.False(IsArchived(PredecessorSession));
    }

    [Fact]
    public async Task A_revert_named_park_on_a_fresh_tick_takes_the_fallback_spawn_and_never_re_attempts_the_revertAsync()
    {
        ParkWithLineSteer("revert-commit");

        (int exit, string output, _) = await RunArmAsync(extra: "--json");

        Assert.Equal(0, exit);
        JsonObject json = Only(output);
        Assert.Equal("spawn", json["decision"]!.GetValue<string>());
        Assert.Contains("names the revert rung \"revert-commit\"", json["reason"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal(0, StageCount);
        _ = Assert.Single(_server.Creates);
    }

    // ---- the handover's --json -----------------------------------------------------------------------------------

    [Fact]
    public async Task A_handover_under_json_prints_a_second_object_and_the_tick_reads_the_last_oneAsync()
    {
        _stageScript = _ => Refuse();

        (int exit, string output, _) = await RunArmAsync(extra: "--json");

        Assert.Equal(0, exit);
        string[] lines = output.TrimEnd().Split('\n');
        Assert.Equal(2, lines.Length);
        JsonObject first = (JsonObject)JsonNode.Parse(lines[0])!;
        JsonObject last = (JsonObject)JsonNode.Parse(lines[1])!;
        Assert.Equal("revert", first["decision"]!.GetValue<string>());
        Assert.Equal(Predecessor, first["predecessor"]!.GetValue<string>());
        AssertEightKeys(last);
        Assert.Equal("spawn", last["decision"]!.GetValue<string>());
        Assert.Equal(Predecessor, last["predecessor"]!.GetValue<string>());
        Assert.Equal(_successor, last["successor"]!.GetValue<string>());
        Assert.False(last["resume"]!.GetValue<bool>());
        Assert.False(last["needsAttention"]!.GetValue<bool>());
        Assert.False(last["dryRun"]!.GetValue<bool>());
        Assert.Contains("the stage of the boundary on msg_s0 did not hold", last["reason"]!.GetValue<string>(), StringComparison.Ordinal);
        _ = Assert.Single(_server.Creates);
    }
}
