using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The metadata of a launcher-made opencode 2 session (spec I4, I6, plan G6): written with its keys in order, read
/// strictly (unknown keys, missing keys and wrong types refused), the role rules (a worker's absolute runDir, an
/// orchestrator's absolute handoff) and the session id <c>ses_lw</c> + 24 hex of SHA-256(<c>&lt;track&gt;/&lt;run&gt;</c>).
/// </summary>
public sealed class SessionMetaTests
{
    private const string Run = "20261130-120000-job";
    private const string RunDir = "/work/repo/.lean-worker/runs/20261130-120000-job";
    private const string Handoff = "/work/repo/.lean-worker/handoff.md";

    private static JsonObject WorkerJson()
    {
        return new()
        {
            ["track"] = "repo/name",
            ["role"] = "worker",
            ["run"] = Run,
            ["owner"] = "repo/name",
            ["generation"] = 1,
            ["runDir"] = RunDir,
        };
    }

    private static JsonObject OrchestratorJson()
    {
        return new()
        {
            ["track"] = "repo",
            ["role"] = "orchestrator",
            ["run"] = Run,
            ["owner"] = "repo",
            ["generation"] = 1,
            ["handoff"] = Handoff,
        };
    }

    /// <summary>
    /// The id by the definition of I4/K2, computed here without the launcher's helper.
    /// </summary>
    private static string ExpectedId(string prefix, string track, string run)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(track + "/" + run));
        StringBuilder hex = new();
        foreach (byte b in hash.AsSpan(0, 12))
        {
            _ = hex.Append(b.ToString("x2", CultureInfo.InvariantCulture));
        }

        return prefix + hex;
    }

    // ---- the ids

    [Fact]
    public void The_session_id_is_ses_lw_and_24_lowercase_hex_of_the_sha256_of_track_slash_run()
    {
        string id = SessionMeta.SessionId("repo/name", Run);

        Assert.Equal(ExpectedId("ses_lw", "repo/name", Run), id);
        Assert.Matches("^ses_lw[0-9a-f]{24}$", id);
        Assert.Equal(id, SessionMeta.ForWorker("repo/name", Run, 1, RunDir).SessionId());
    }

    [Fact]
    public void The_message_id_has_the_same_digits_after_msg_lw()
    {
        string message = SessionMeta.MessageId("repo/name", Run);

        Assert.Equal(ExpectedId("msg_lw", "repo/name", Run), message);
        Assert.Equal(SessionMeta.SessionId("repo/name", Run)["ses_lw".Length..], message["msg_lw".Length..]);
    }

    [Fact]
    public void Another_track_or_run_gives_another_id()
    {
        string id = SessionMeta.SessionId("repo", Run);

        Assert.NotEqual(id, SessionMeta.SessionId("repo/other", Run), StringComparer.Ordinal);
        Assert.NotEqual(id, SessionMeta.SessionId("repo", Run + "x"), StringComparer.Ordinal);
    }

    // ---- the factories and the json

    [Fact]
    public void A_worker_has_the_owner_track_as_track_and_owner_and_writes_its_keys_in_order()
    {
        SessionMeta meta = SessionMeta.ForWorker("repo/name", Run, 1, RunDir);

        Assert.Equal(new SessionMeta("repo/name", "worker", Run, "repo/name", 1, RunDir, Handoff: null, Predecessor: null), meta);
        JsonObject json = meta.ToJson();
        Assert.Equal(["track", "role", "run", "owner", "generation", "runDir"], json.Select(kv => kv.Key), StringComparer.Ordinal);
        Assert.True(JsonNode.DeepEquals(WorkerJson(), json), json.ToJsonString());
    }

    [Fact]
    public void An_orchestrator_owns_its_own_track_and_carries_the_handoff()
    {
        SessionMeta meta = SessionMeta.ForOrchestrator("repo", Run, 1, Handoff);

        Assert.Equal("repo", meta.Owner);
        Assert.Equal("orchestrator", meta.Role);
        Assert.Null(meta.RunDir);
        Assert.True(JsonNode.DeepEquals(OrchestratorJson(), meta.ToJson()), meta.ToJson().ToJsonString());
    }

    [Fact]
    public void A_successor_writes_its_predecessor_last()
    {
        SessionMeta meta = SessionMeta.ForOrchestrator("repo", Run, 2, Handoff, "ses_lw000000000000000000000000");

        Assert.Equal(["track", "role", "run", "owner", "generation", "handoff", "predecessor"], meta.ToJson().Select(kv => kv.Key), StringComparer.Ordinal);
    }

    [Fact]
    public void What_is_written_reads_back_equal()
    {
        SessionMeta worker = SessionMeta.ForWorker("repo/name", Run, 3, RunDir);
        SessionMeta successor = SessionMeta.ForOrchestrator("repo", Run, 2, Handoff, "ses_lwabc");

        Assert.Equal(worker, SessionMeta.Read(worker.ToJson(), "ses_x"));
        Assert.Equal(successor, SessionMeta.Read(successor.ToJson(), "ses_x"));
    }

    // ---- the strict read

    [Fact]
    public void Read_refuses_an_unknown_key_and_names_it_and_the_session()
    {
        // P3-13 accepts reloadFailed (R4), so another key stands for an unknown one.
        JsonObject json = WorkerJson();
        json["reloadFailedAt"] = true;

        LaunchException ex = Assert.Throws<LaunchException>(() => SessionMeta.Read(json, "ses_one"));

        Assert.Equal("the metadata of session ses_one has the unknown key \"reloadFailedAt\"", ex.Message);
    }

    // ---- R4: reloadFailed (P3-13), written by the reload plugin, read so that the track stays findable

    [Fact]
    public void R4_reloadFailed_as_the_plugin_writes_it_is_accepted_and_kept_last_on_a_write_back()
    {
        JsonObject json = OrchestratorJson();
        json["reloadFailed"] = new JsonObject { ["at"] = "2026-12-03T00:10:00.000Z", ["cause"] = "no-handoff" };

        SessionMeta meta = SessionMeta.Read(json, "ses_one");

        Assert.Equal("no-handoff", meta.ReloadFailedCause);
        Assert.Equal("2026-12-03T00:10:00.000Z", meta.ReloadFailedAt);
        JsonObject back = meta.ToJson();
        Assert.Equal(["track", "role", "run", "owner", "generation", "handoff", "reloadFailed"], back.Select(kv => kv.Key), StringComparer.Ordinal);
        Assert.Equal("{\"at\":\"2026-12-03T00:10:00.000Z\",\"cause\":\"no-handoff\"}", back["reloadFailed"]!.ToJsonString());
        Assert.Equal(meta, SessionMeta.Read(back, "ses_one"));
    }

    [Theory]
    [InlineData("{\"at\":\"t\",\"cause\":\"successor-create\"}", "t", "successor-create")]
    [InlineData("{\"cause\":\"successor-first-step\"}", null, "successor-first-step")]
    [InlineData("{\"at\":\"t\",\"cause\":7}", "t", "unknown")]
    [InlineData("{}", null, "unknown")]
    [InlineData("\"the handoff could not be read\"", null, "the handoff could not be read")]
    [InlineData("true", null, "unknown")]
    [InlineData("3", null, "unknown")]
    [InlineData("[]", null, "unknown")]
    [InlineData("null", null, null)]
    public void R4_any_reloadFailed_value_is_read_never_refused_and_a_null_one_is_none(string value, string? at, string? cause)
    {
        JsonObject json = OrchestratorJson();
        json["reloadFailed"] = JsonNode.Parse(value);

        SessionMeta meta = SessionMeta.Read(json, "ses_one");

        Assert.Equal(at, meta.ReloadFailedAt);
        Assert.Equal(cause, meta.ReloadFailedCause);
        Assert.Equal(cause is not null, meta.ToJson().ContainsKey("reloadFailed"));
    }

    [Fact]
    public void R4_a_long_or_control_character_cause_is_cut_and_cleaned()
    {
        JsonObject json = OrchestratorJson();
        json["reloadFailed"] = new JsonObject { ["cause"] = "a\u001bb" + new string('x', 300) };

        SessionMeta meta = SessionMeta.Read(json, "ses_one");

        Assert.NotNull(meta.ReloadFailedCause);
        Assert.Equal(SessionMeta.MaxReloadText, meta.ReloadFailedCause.Length);
        Assert.EndsWith(TerminalText.CutMark.ToString(), meta.ReloadFailedCause, StringComparison.Ordinal);
        Assert.DoesNotContain('\u001b', meta.ReloadFailedCause);
        Assert.StartsWith("a", meta.ReloadFailedCause, StringComparison.Ordinal);
    }

    // ---- W2: blocked

    [Fact]
    public void W2_a_worker_blocked_by_the_budget_reads_back_and_writes_blocked_last()
    {
        JsonObject json = WorkerJson();
        json["blocked"] = "budget";

        SessionMeta meta = SessionMeta.Read(json, "ses_one");

        Assert.Equal(SessionMeta.BlockedBudget, meta.Blocked);
        Assert.Equal(["track", "role", "run", "owner", "generation", "runDir", "blocked"], meta.ToJson().Select(kv => kv.Key), StringComparer.Ordinal);
        Assert.True(JsonNode.DeepEquals(json, meta.ToJson()), meta.ToJson().ToJsonString());
    }

    [Fact]
    public void W2_WithBudgetBlock_sets_budget_on_a_worker_and_keeps_every_other_key()
    {
        SessionMeta worker = SessionMeta.ForWorker("repo/name", Run, 2, RunDir);

        SessionMeta blocked = worker.WithBudgetBlock();

        Assert.Null(worker.Blocked);
        Assert.Equal("budget", blocked.Blocked);
        Assert.Equal(worker with { Blocked = "budget" }, blocked);
        Assert.Equal(blocked, SessionMeta.Read(blocked.ToJson(), "ses_x"));
    }

    [Theory]
    [InlineData("\"wrapup\"")]
    [InlineData("\"Budget\"")]
    [InlineData("\"\"")]
    public void W2_blocked_is_refused_with_any_value_but_budget(string value)
    {
        JsonObject json = WorkerJson();
        json["blocked"] = JsonNode.Parse(value);

        LaunchException ex = Assert.Throws<LaunchException>(() => SessionMeta.Read(json, "ses_one"));

        Assert.Contains("blocked is \"budget\" on a worker session only (W2)", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("true")]
    [InlineData("null")]
    public void W2_blocked_that_is_not_a_string_is_refused(string value)
    {
        JsonObject json = WorkerJson();
        json["blocked"] = JsonNode.Parse(value);

        LaunchException ex = Assert.Throws<LaunchException>(() => SessionMeta.Read(json, "ses_one"));

        Assert.Contains("its \"blocked\" is not a string", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void W2_blocked_on_an_orchestrator_is_refused()
    {
        JsonObject json = OrchestratorJson();
        json["blocked"] = "budget";

        LaunchException ex = Assert.Throws<LaunchException>(() => SessionMeta.Read(json, "ses_one"));

        Assert.Contains("blocked is \"budget\" on a worker session only (W2)", ex.Message, StringComparison.Ordinal);
        _ = Assert.Throws<LaunchException>(() => SessionMeta.ForOrchestrator("repo", Run, 1, Handoff).WithBudgetBlock());
    }

    [Fact]
    public void W2_the_budget_steer_id_is_msg_lw_and_24_hex_of_track_slash_run_slash_budget()
    {
        string id = SessionMeta.BudgetSteerId("repo/name", Run);

        Assert.Equal(ExpectedId("msg_lw", "repo/name", Run + "/budget"), id);
        Assert.Matches("^msg_lw[0-9a-f]{24}$", id);
        Assert.Equal(id, SessionMeta.BudgetSteerId("repo/name", Run));
        Assert.NotEqual(SessionMeta.MessageId("repo/name", Run), id, StringComparer.Ordinal);
        Assert.NotEqual(SessionMeta.BudgetSteerId("repo/name", Run + "x"), id, StringComparer.Ordinal);
        Assert.NotEqual(SessionMeta.BudgetSteerId("repo/other", Run), id, StringComparer.Ordinal);
    }

    [Theory]
    [InlineData("track")]
    [InlineData("role")]
    [InlineData("run")]
    [InlineData("owner")]
    public void Read_refuses_a_missing_required_string(string key)
    {
        JsonObject json = WorkerJson();
        _ = json.Remove(key);

        LaunchException ex = Assert.Throws<LaunchException>(() => SessionMeta.Read(json, "ses_one"));

        Assert.Equal($"the metadata of session ses_one is not the launcher's: it has no string \"{key}\"", ex.Message);
    }

    [Theory]
    [InlineData("track")]
    [InlineData("runDir")]
    public void Read_refuses_a_string_key_of_another_type(string key)
    {
        JsonObject json = WorkerJson();
        json[key] = 5;

        LaunchException ex = Assert.Throws<LaunchException>(() => SessionMeta.Read(json, "ses_one"));

        Assert.Contains($"its \"{key}\" is not a string", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("\"1\"")]
    [InlineData("1.5")]
    public void Read_refuses_a_generation_that_is_not_an_integer(string? generation)
    {
        JsonObject json = WorkerJson();
        if (generation is null)
        {
            _ = json.Remove("generation");
        }
        else
        {
            json["generation"] = JsonNode.Parse(generation);
        }

        LaunchException ex = Assert.Throws<LaunchException>(() => SessionMeta.Read(json, "ses_one"));

        Assert.Equal("the metadata of session ses_one has no integer \"generation\"", ex.Message);
    }

    [Fact]
    public void Read_refuses_a_null_value_for_an_optional_key()
    {
        JsonObject json = OrchestratorJson();
        json["predecessor"] = null;

        LaunchException ex = Assert.Throws<LaunchException>(() => SessionMeta.Read(json, "ses_one"));

        Assert.Contains("its \"predecessor\" is not a string", ex.Message, StringComparison.Ordinal);
    }

    // ---- the rules (Checked)

    [Fact]
    public void A_worker_needs_an_absolute_runDir()
    {
        JsonObject relative = WorkerJson();
        relative["runDir"] = "runs/20261130-120000-job";
        JsonObject missing = WorkerJson();
        _ = missing.Remove("runDir");

        Assert.Contains("a worker session carries an absolute runDir and no handoff", Assert.Throws<LaunchException>(() => SessionMeta.Read(relative, "s")).Message, StringComparison.Ordinal);
        Assert.Contains("a worker session carries an absolute runDir and no handoff", Assert.Throws<LaunchException>(() => SessionMeta.Read(missing, "s")).Message, StringComparison.Ordinal);
        _ = Assert.Throws<LaunchException>(() => SessionMeta.ForWorker("repo", Run, 1, "relative/dir"));
    }

    [Fact]
    public void A_worker_with_a_handoff_is_refused()
    {
        JsonObject json = WorkerJson();
        json["handoff"] = Handoff;

        Assert.Contains("a worker session carries an absolute runDir and no handoff", Assert.Throws<LaunchException>(() => SessionMeta.Read(json, "s")).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void An_orchestrator_needs_an_absolute_handoff_and_no_runDir()
    {
        JsonObject relative = OrchestratorJson();
        relative["handoff"] = ".lean-worker/handoff.md";
        JsonObject withRunDir = OrchestratorJson();
        withRunDir["runDir"] = RunDir;

        Assert.Contains("an orchestrator session carries an absolute handoff and no runDir", Assert.Throws<LaunchException>(() => SessionMeta.Read(relative, "s")).Message, StringComparison.Ordinal);
        Assert.Contains("an orchestrator session carries an absolute handoff and no runDir", Assert.Throws<LaunchException>(() => SessionMeta.Read(withRunDir, "s")).Message, StringComparison.Ordinal);
        _ = Assert.Throws<LaunchException>(() => SessionMeta.ForOrchestrator("repo", Run, 1, "handoff.md"));
    }

    [Fact]
    public void Another_role_is_refused()
    {
        JsonObject json = WorkerJson();
        json["role"] = "reviewer";

        Assert.Contains("the role \"reviewer\" is not worker or orchestrator", Assert.Throws<LaunchException>(() => SessionMeta.Read(json, "s")).Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("track", "a/b/c")]
    [InlineData("owner", "a b")]
    public void A_track_or_owner_that_is_not_a_track_name_is_refused(string key, string value)
    {
        JsonObject json = WorkerJson();
        json[key] = value;

        Assert.Contains("track and owner must be track names", Assert.Throws<LaunchException>(() => SessionMeta.Read(json, "s")).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_run_that_is_not_a_run_id_is_refused()
    {
        JsonObject json = WorkerJson();
        json["run"] = "../x";

        Assert.Contains("is not a run id", Assert.Throws<LaunchException>(() => SessionMeta.Read(json, "s")).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_generation_below_1_is_refused()
    {
        JsonObject json = WorkerJson();
        json["generation"] = 0;

        Assert.Contains("the generation must be 1 or more", Assert.Throws<LaunchException>(() => SessionMeta.Read(json, "s")).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_predecessor_needs_a_session_id_and_a_generation_above_1()
    {
        _ = Assert.Throws<LaunchException>(() => SessionMeta.ForOrchestrator("repo", Run, 1, Handoff, "ses_lwabc"));
        _ = Assert.Throws<LaunchException>(() => SessionMeta.ForOrchestrator("repo", Run, 2, Handoff, "msg_lwabc"));
        Assert.Equal("ses_lwabc", SessionMeta.ForOrchestrator("repo", Run, 2, Handoff, "ses_lwabc").Predecessor);
    }
}
