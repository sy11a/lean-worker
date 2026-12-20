using System.Net;
using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The succeed verb's spawn ladder (spec R7 slice 3, design §3.3-3.4): the happy ladder with its exact bodies and the
/// state row's walk, then the stage / create / steer failure rows with their exit codes, notices and state rows, the
/// landed-successor recovery (m4) and the skip when the predecessor is archived between the decision and the create.
/// The first-step, archive / interrupt and lock rows are in the sibling classes on the same
/// <see cref="SuccessionLadderFixture"/> rig.
///
/// The row is written at the ladder's start, before the stage and the spawn, so a verb killed between the lock and
/// the spawn leaves the stage row for the next tick (SuccessionLadder's header; the walk row below pins it).
/// </summary>
[UnsupportedOSPlatform("windows")]
public sealed class SuccessionLadderTests : SuccessionLadderFixture
{
    // ---- the happy ladder -----------------------------------------------------------------------------------------

    [Fact]
    public async Task The_happy_ladder_exits_0_with_the_done_line_and_the_exact_bodiesAsync()
    {
        (int exit, string output, string error) = await RunAsync();

        Assert.Equal(0, exit);
        Assert.Equal(string.Empty, error);
        Assert.Equal($"opencode2 succeed: track repo/main: succession done: successor {_successor} (generation 2) took its first step; predecessor ses_pred archived\n", output.Replace("\r\n", "\n", StringComparison.Ordinal));

        // The create body: exactly {id, metadata, location, agent, model}, the ids and the predecessor's model.
        FakeV2Server.Seen create = Assert.Single(_server.Creates);
        JsonObject created = (JsonObject)JsonNode.Parse(create.Body!)!;
        Assert.Equal(["id", "metadata", "location", "agent", "model"], [.. created.Select(p => p.Key)]);
        Assert.Equal(_successor, created["id"]!.GetValue<string>());
        Assert.Equal(_work, created["location"]!["directory"]!.GetValue<string>());
        Assert.Equal("lean-worker", created["agent"]!.GetValue<string>());
        Assert.Equal("m", created["model"]!["id"]!.GetValue<string>());
        Assert.Equal("anthropic", created["model"]!["providerID"]!.GetValue<string>());
        JsonObject meta = (JsonObject)created["metadata"]!;
        Assert.Equal(Track, meta["track"]!.GetValue<string>());
        Assert.Equal("orchestrator", meta["role"]!.GetValue<string>());
        Assert.Equal("r1", meta["run"]!.GetValue<string>());
        Assert.Equal(2, meta["generation"]!.GetValue<int>());
        Assert.Equal(Predecessor, meta["predecessor"]!.GetValue<string>());
        Assert.Equal(Handoff, meta["handoff"]!.GetValue<string>());

        // The steer: the flat synthetic body {id, text, delivery: "steer"} with R3's deterministic id.
        FakeV2Server.Seen steer = Assert.Single(Steers);
        Assert.Equal($"/api/session/{_successor}/synthetic", steer.PathAndQuery);
        JsonObject steered = (JsonObject)JsonNode.Parse(steer.Body!)!;
        Assert.Equal(["id", "text", "delivery"], [.. steered.Select(p => p.Key)]);
        Assert.Equal(_prompt, steered["id"]!.GetValue<string>());
        Assert.Equal("steer", steered["delivery"]!.GetValue<string>());
        string text = steered["text"]!.GetValue<string>();
        Assert.Contains(PromptText, text, StringComparison.Ordinal);
        Assert.Contains("(track repo/main, generation 2)", text, StringComparison.Ordinal);
        Assert.Contains(Handoff, text, StringComparison.Ordinal);
        Assert.Contains("The next round: ", text, StringComparison.Ordinal);

        // The archive: PATCH {archived: true} of the predecessor only; the successor stays live.
        FakeV2Server.Seen patch = Assert.Single(Patches);
        Assert.Equal($"/api/session/{Predecessor}", patch.PathAndQuery);
        Assert.Equal("{\"archived\":true}", patch.Body);
        Assert.True(IsArchived(PredecessorSession));
        Assert.False(IsArchived(SuccessorSession));
        Assert.Empty(Interrupts);
    }

    [Fact]
    public async Task The_ladder_stages_creates_steers_then_archives_in_that_orderAsync()
    {
        (int exit, _, _) = await RunAsync();

        Assert.Equal(0, exit);
        int create = IndexOf(r => r.Method is "POST" && r.PathAndQuery is "/api/session");
        int steer = IndexOf(r => r.Method is "POST" && r.PathAndQuery.EndsWith("/synthetic", StringComparison.Ordinal));
        int patch = IndexOf(r => r.Method is "PATCH");
        Assert.InRange(create, 0, int.MaxValue);
        Assert.True(create < steer && steer < patch, $"create {I(create)}, steer {I(steer)}, patch {I(patch)}");
        string agent = await File.ReadAllTextAsync(AgentPath, TestContext.Current.CancellationToken);
        Assert.Contains("anthropic/m", agent, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_state_row_walks_stage_steer_liveness_archive_then_doneAsync()
    {
        (int exit, _, _) = await RunAsync();

        Assert.Equal(0, exit);
        SnapshotRow();
        // What the row says at each server call, in order (the row exists from the ladder's start, before the spawn;
        // the stage row is replaced by the steer's without a failure on the way).
        Assert.Equal(["stage", "steer", "liveness", "archive", "done"], _steps);
        JsonObject row = Row();
        Assert.Equal("lean-worker.succession/1", row["schema"]!.GetValue<string>());
        Assert.Equal(Track, row["track"]!.GetValue<string>());
        Assert.Equal(Predecessor, row["predecessor"]!.GetValue<string>());
        Assert.Equal(_successor, row["successor"]!.GetValue<string>());
        Assert.Equal("done", row["step"]!.GetValue<string>());
        Assert.Equal(0, row["attempts"]!.GetValue<int>());
        Assert.Matches(@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\dZ$", row["at"]!.GetValue<string>());
        Assert.Null(row["notice"]);
        Assert.Null(row["reason"]);
        Assert.Null(row["needsAttention"]);
    }

    [Fact]
    public async Task The_state_row_is_private_mode_0600_in_a_0700_folderAsync()
    {
        (int exit, _, _) = await RunAsync();

        Assert.Equal(0, exit);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(RowPath));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(Path.GetDirectoryName(RowPath)!));
    }

    [Fact]
    public async Task With_json_the_ladder_runs_and_stdout_is_the_decision_object_aloneAsync()
    {
        (int exit, string output, string error) = await RunAsync("--json");

        Assert.Equal(0, exit);
        Assert.Equal(string.Empty, error);
        JsonObject json = (JsonObject)JsonNode.Parse(output)!;
        Assert.Equal("spawn", json["decision"]!.GetValue<string>());
        Assert.Equal(_successor, json["successor"]!.GetValue<string>());
        Assert.False(json["dryRun"]!.GetValue<bool>());
        _ = Assert.Single(output.TrimEnd().Split('\n'));
        Assert.True(IsArchived(PredecessorSession));
        Assert.Equal("done", Row()["step"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_dry_run_drives_nothing_stages_nothing_and_writes_no_rowAsync()
    {
        (int exit, string output, _) = await RunAsync("--dry-run");

        Assert.Equal(0, exit);
        Assert.Contains("would spawn successor " + _successor, output, StringComparison.Ordinal);
        Assert.All(_server.Requests, r => Assert.Equal("GET", r.Method));
        Assert.False(File.Exists(AgentPath));
        Assert.False(File.Exists(RowPath));
    }

    [Fact]
    public async Task A_skip_and_a_refusal_write_no_state_rowAsync()
    {
        _server.Sessions.Add(FakeV2Server.Session("ses_twin", _work, SessionMeta.ForOrchestrator(Track, "r1", 1, Handoff).ToJson()));

        (int exit, _, string error) = await RunAsync();

        Assert.Equal(2, exit);
        Assert.Contains("two live orchestrators", error, StringComparison.Ordinal);
        Assert.False(File.Exists(RowPath));
        Assert.False(File.Exists(AgentPath));
        Assert.Empty(_server.Creates);
    }

    // ---- stage ----------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_stage_failure_exits_2_with_the_stage_notice_and_nothing_spawnedAsync()
    {
        Directory.Delete(_work);

        (int exit, string output, string error) = await RunAsync();

        Assert.Equal(2, exit);
        Assert.Equal(string.Empty, output);
        Assert.Contains("lean-worker opencode2 succeed: failed: stage (succession-stage): ", error, StringComparison.Ordinal);
        Assert.Contains("nothing was spawned", error, StringComparison.Ordinal);
        Assert.Empty(_server.Creates);
        Assert.Empty(Steers);
        Assert.Empty(Patches);
        JsonObject row = Row();
        Assert.Equal("stage", row["step"]!.GetValue<string>());
        Assert.Equal("succession-stage", row["notice"]!.GetValue<string>());
        Assert.Equal(1, row["attempts"]!.GetValue<int>());
        Assert.Contains("nothing was spawned", row["reason"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Null(row["needsAttention"]);
        Assert.False(IsArchived(PredecessorSession));
    }

    [Fact]
    public async Task A_ladder_failure_with_json_keeps_the_decision_object_on_stdout_and_the_reason_on_stderrAsync()
    {
        Directory.Delete(_work);

        (int exit, string output, string error) = await RunAsync("--json");

        Assert.Equal(2, exit);
        Assert.Equal("spawn", JsonNode.Parse(output)!["decision"]!.GetValue<string>());
        _ = Assert.Single(output.TrimEnd().Split('\n'));
        Assert.Contains("failed: stage (succession-stage)", error, StringComparison.Ordinal);
    }

    // ---- create ---------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_create_refused_three_times_exits_2_with_the_create_notice_and_leaves_both_sessionsAsync()
    {
        _createScript = (_, _) => Down();

        (int exit, _, string error) = await RunAsync();

        Assert.Equal(2, exit);
        Assert.Equal(3, _server.Creates.Count);
        Assert.Contains("failed: spawn (succession-create): ", error, StringComparison.Ordinal);
        Assert.Contains("could not be created in 3 attempts", error, StringComparison.Ordinal);
        Assert.Empty(Steers);
        Assert.Empty(Patches);
        JsonObject row = Row();
        Assert.Equal("spawn", row["step"]!.GetValue<string>());
        Assert.Equal("succession-create", row["notice"]!.GetValue<string>());
        Assert.Equal(3, row["attempts"]!.GetValue<int>());
        Assert.Null(SuccessorSession);
        Assert.False(IsArchived(PredecessorSession));
    }

    [Fact]
    public async Task A_create_refused_once_is_retried_and_the_ladder_goes_onAsync()
    {
        _createScript = (attempt, _) => attempt is 1 ? Down() : null;

        (int exit, _, string error) = await RunAsync();

        Assert.Equal(0, exit);
        Assert.Equal(string.Empty, error);
        Assert.Equal(2, _server.Creates.Count);
        Assert.All(_server.Creates, c => Assert.Equal(_successor, JsonNode.Parse(c.Body!)!["id"]!.GetValue<string>()));
        Assert.True(IsArchived(PredecessorSession));
        Assert.Equal("done", Row()["step"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_successor_that_landed_behind_a_refused_answer_is_recovered_not_failed_m4Async()
    {
        // Attempts 1 and 2 land nothing; the third lands the session and answers 500: the last re-read finds it.
        _createScript = (attempt, body) => attempt < 3 ? Down() : LandedButRefused(body);

        (int exit, _, string error) = await RunAsync();

        Assert.Equal(0, exit);
        Assert.Equal(string.Empty, error);
        Assert.Equal(3, _server.Creates.Count);
        _ = Assert.Single(Steers);
        Assert.True(IsArchived(PredecessorSession));
        Assert.Equal("done", Row()["step"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_create_answer_naming_another_session_is_refused_at_once_without_a_retryAsync()
    {
        _createScript = (_, _) => FakeV2Server.Answer(HttpStatusCode.OK,
            new JsonObject { ["data"] = FakeV2Server.Session("ses_other", _work, metadata: null) }.ToJsonString());

        (int exit, _, string error) = await RunAsync();

        Assert.Equal(2, exit);
        _ = Assert.Single(_server.Creates);
        Assert.Contains("failed: spawn (succession-create): ", error, StringComparison.Ordinal);
        Assert.Contains("instead of " + _successor, error, StringComparison.Ordinal);
        Assert.Empty(Steers);
        Assert.Equal("succession-create", Row()["notice"]!.GetValue<string>());
        Assert.False(IsArchived(PredecessorSession));
    }

    [Fact]
    public async Task An_existing_successor_is_the_resume_no_create_is_postedAsync()
    {
        _ = SeedSuccessor();

        (int exit, string output, _) = await RunAsync();

        Assert.Equal(0, exit);
        Assert.Contains("succession done: successor " + _successor, output, StringComparison.Ordinal);
        Assert.Empty(_server.Creates);
        _ = Assert.Single(Steers);
        Assert.True(IsArchived(PredecessorSession));
    }

    [Fact]
    public async Task An_existing_session_of_the_successors_id_that_is_not_this_spawn_is_refusedAsync()
    {
        // Another predecessor in the metadata: "an existing id is answered unchanged" (I4) is not this succession's.
        _ = SeedSuccessor(SessionMeta.ForOrchestrator(Track, "r1", 2, Handoff, predecessor: "ses_someone_else").ToJson());

        (int exit, _, string error) = await RunAsync();

        Assert.Equal(2, exit);
        Assert.Contains("failed: spawn (succession-create): ", error, StringComparison.Ordinal);
        Assert.Contains("is not the one the launcher asked for", error, StringComparison.Ordinal);
        Assert.Empty(_server.Creates);
        Assert.Empty(Steers);
        Assert.False(IsArchived(PredecessorSession));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_predecessor_archived_or_gone_between_the_decision_and_the_create_is_a_skip_exit_0Async(bool gone)
    {
        _onCreate = () =>
        {
            if (gone)
            {
                _ = _server.Sessions.RemoveAll(s => s["id"]!.GetValue<string>() == Predecessor);
            }
            else
            {
                PredecessorSession["time"]!["archived"] = FakeV2Server.ArchivedAt;
            }
        };

        (int exit, string output, string error) = await RunAsync();

        Assert.Equal(0, exit);
        Assert.Equal(string.Empty, error);
        Assert.Contains("opencode2 succeed: track repo/main: skip: the predecessor is archived or gone", output, StringComparison.Ordinal);
        Assert.Empty(Steers);
        Assert.Empty(Patches);
        Assert.DoesNotContain(_steps, s => s is "done");
    }

    [Fact]
    public async Task The_skip_between_decision_and_create_with_json_notes_on_stderr_and_keeps_stdout_to_the_objectAsync()
    {
        _onCreate = () => PredecessorSession["time"]!["archived"] = FakeV2Server.ArchivedAt;

        (int exit, string output, string error) = await RunAsync("--json");

        Assert.Equal(0, exit);
        Assert.Equal("spawn", JsonNode.Parse(output)!["decision"]!.GetValue<string>());
        _ = Assert.Single(output.TrimEnd().Split('\n'));
        Assert.Contains("lean-worker opencode2 succeed: skipped: the predecessor is archived or gone", error, StringComparison.Ordinal);
    }

    // ---- steer ----------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_steer_refused_once_is_posted_again_with_the_same_idAsync()
    {
        _steerScript = attempt => Task.FromResult<HttpResponseMessage?>(attempt is 1 ? Down() : null);

        (int exit, _, _) = await RunAsync();

        Assert.Equal(0, exit);
        Assert.Equal(2, Steers.Count);
        Assert.All(Steers, s => Assert.Equal(_prompt, JsonNode.Parse(s.Body!)!["id"]!.GetValue<string>()));
        Assert.True(IsArchived(PredecessorSession));
    }

    [Fact]
    public async Task A_steer_refused_three_times_with_the_prompt_unlisted_exits_2_and_leaves_the_successor_emptyAsync()
    {
        _steerScript = _ => Task.FromResult<HttpResponseMessage?>(Down());

        (int exit, _, string error) = await RunAsync();

        Assert.Equal(2, exit);
        Assert.Equal(3, Steers.Count);
        Assert.All(Steers, s => Assert.Equal(_prompt, JsonNode.Parse(s.Body!)!["id"]!.GetValue<string>()));
        Assert.Contains("failed: steer (succession-steer): ", error, StringComparison.Ordinal);
        Assert.Contains("was not prompted", error, StringComparison.Ordinal);
        Assert.Empty(Patches);
        JsonObject row = Row();
        Assert.Equal("steer", row["step"]!.GetValue<string>());
        Assert.Equal("succession-steer", row["notice"]!.GetValue<string>());
        Assert.Equal(3, row["attempts"]!.GetValue<int>());
        Assert.NotNull(SuccessorSession);
        Assert.False(IsArchived(SuccessorSession));
        Assert.False(IsArchived(PredecessorSession));
    }

    [Fact]
    public async Task A_steer_whose_answer_was_lost_but_whose_prompt_is_listed_goes_onAsync()
    {
        // The third post lands the prompt and the first step, and answers 500: the design's re-read gives it its chance.
        _steerScript = attempt =>
        {
            if (attempt < 3)
            {
                return Task.FromResult<HttpResponseMessage?>(Down());
            }

            ListPrompt();
            _messages[_successor].AddRange(_firstStep);
            return Task.FromResult<HttpResponseMessage?>(Down());
        };

        (int exit, _, string error) = await RunAsync();

        Assert.Equal(0, exit);
        Assert.Equal(string.Empty, error);
        Assert.Equal(3, Steers.Count);
        Assert.True(IsArchived(PredecessorSession));
    }

    [Fact]
    public async Task A_prompt_already_listed_is_not_posted_againAsync()
    {
        _ = SeedSuccessor();
        ListPrompt();
        _messages[_successor].AddRange(_firstStep);

        (int exit, _, _) = await RunAsync();

        Assert.Equal(0, exit);
        Assert.Empty(Steers);
        Assert.Empty(_server.Creates);
        Assert.True(IsArchived(PredecessorSession));
        Assert.Equal("done", Row()["step"]!.GetValue<string>());
    }
}
