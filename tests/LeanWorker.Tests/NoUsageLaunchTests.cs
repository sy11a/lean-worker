using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The no-usage end through a whole launch (spec C6, W6; issue #185): three finished steps in a row without token
/// numbers (no <c>tokens</c>, or all of them zero) stop the worker through the cap path's one kill and end the run as
/// <c>no-usage</c> (exit 1), with the streak in summary.json and the ledger, an evidence line and the result block's
/// stop note. A step with numbers resets the streak; a Claude <c>&lt;synthetic&gt;</c> message is no step; the cap is
/// checked first. The worker's lines are written in one <c>cat</c> (one pipe write, under PIPE_BUF), so the lines after
/// the stop are already in the pipe and are metered whatever the kill's timing.
/// </summary>
[Collection("launcher-process-state")]
public sealed class NoUsageLaunchTests : IDisposable
{
    private const string Evidence = "- no-usage: 3 steps in a row without token numbers";

    private const string Result = """{"type":"result","subtype":"success","terminal_reason":"completed","is_error":false,"result":"DONE","session_id":"s1","total_cost_usd":0.01,"num_turns":2,"permission_denials":[]}""";

    private readonly TempDirs _dirs = new();

    public void Dispose() => _dirs.Dispose();

    // The worker writes the lines in one go, then (when it is to be stopped) waits for the kill.
    private static string Emit(bool thenWait, params string[] lines) =>
        "cat <<'EOF'\n" + string.Join('\n', lines) + "\nEOF\n" + (thenWait ? "sleep 30\n" : string.Empty);

    // ---- opencode lines

    private static JsonObject Tokens(long input, long output = 0, JsonNode? reasoning = null) =>
        new() { ["input"] = input, ["output"] = output, ["reasoning"] = reasoning ?? 0, ["cache"] = new JsonObject { ["write"] = 0, ["read"] = 0 } };

    private static string Step(string id, JsonObject? tokens, string reason = "tool-calls")
    {
        JsonObject part = new() { ["id"] = id, ["type"] = "step-finish", ["reason"] = reason, ["cost"] = 0 };
        if (tokens is not null)
        {
            part["tokens"] = tokens;
        }

        return new JsonObject { ["type"] = "step_finish", ["sessionID"] = "ses_1", ["part"] = part }.ToJsonString();
    }

    // A step without token numbers: no tokens field ("absent"), or every field zero ("zero").
    private static string Bare(string id, string kind) => Step(id, kind is "absent" ? null : Tokens(0));

    private const string Text = """{"type":"text","sessionID":"ses_1","part":{"messageID":"a","text":"DONE"}}""";

    private static Action<Options> Opencode(decimal? budget = null)
    {
        return o =>
        {
            o.Runtime = "opencode";
            o.Mode = "auto";
            o.MaxBudgetUsd = budget ?? o.MaxBudgetUsd;
        };
    }

    private string State() => _dirs.Create("lw-nousage-state");

    // ---- claude lines

    private static JsonObject Counts(long input, long output = 0) =>
        new() { ["input_tokens"] = input, ["output_tokens"] = output, ["cache_read_input_tokens"] = 0, ["cache_creation_input_tokens"] = 0 };

    private static string Start(string id, JsonObject usage)
    {
        JsonObject message = new() { ["id"] = id, ["model"] = "claude-haiku-4-5", ["usage"] = usage };
        return new JsonObject { ["type"] = "stream_event", ["parent_tool_use_id"] = null, ["event"] = new JsonObject { ["type"] = "message_start", ["message"] = message } }.ToJsonString();
    }

    private static string Delta(JsonObject usage) =>
        new JsonObject { ["type"] = "stream_event", ["parent_tool_use_id"] = null, ["event"] = new JsonObject { ["type"] = "message_delta", ["usage"] = usage } }.ToJsonString();

    private static string Assistant(string id, string model, JsonObject usage)
    {
        JsonObject message = new() { ["id"] = id, ["model"] = model, ["usage"] = usage };
        return new JsonObject { ["type"] = "assistant", ["parent_tool_use_id"] = null, ["message"] = message }.ToJsonString();
    }

    // One main-chain call streamed with all-zero usage: a finished step without token numbers.
    private static string[] ZeroCall(string id) => [Start(id, Counts(0)), Delta(Counts(0))];

    private static string[] ThreeZeroCalls() => [Start("m1", Counts(2000)), Delta(Counts(2000, 50)), .. ZeroCall("z1"), .. ZeroCall("z2"), .. ZeroCall("z3")];

    // ---- what a no-usage run records

    private static string BudgetLine(string stdout) => stdout.Split('\n').Single(l => l.StartsWith("budget:", StringComparison.Ordinal));

    private static string[] EvidenceOf(JsonObject summary) => [.. summary["evidence_lines"]!.AsArray().Select(n => n!.GetValue<string>())];

    private static JsonObject AssertNoUsageRun(string root, int code, string stdout)
    {
        Assert.Equal(1, code);
        string runDir = RunAsyncGolden.RunDirFrom(stdout);
        JsonObject s = RunAsyncGolden.Summary(runDir);
        RunAsyncGolden.AssertSummaryKeys(s);
        Assert.Equal("no-usage", s["status"]!.GetValue<string>());
        Assert.Equal(3, s["no_usage_steps_max"]!.GetValue<int>());
        RunAsyncGolden.AssertLedgerHasOneRowEqualTo(root, s);
        StatusFileAssert.Done(runDir, s);
        Assert.Contains(Evidence, EvidenceOf(s), StringComparer.Ordinal);
        Assert.Contains("- status: no-usage", EvidenceOf(s), StringComparer.Ordinal);
        Assert.Contains("status:   no-usage  (", stdout, StringComparison.Ordinal);
        Assert.EndsWith(", STOPPED: no token numbers", BudgetLine(stdout), StringComparison.Ordinal);
        Assert.DoesNotContain("STOPPED at the budget", stdout, StringComparison.Ordinal);
        Assert.Contains(Evidence, stdout, StringComparison.Ordinal);
        return s;
    }

    private static TimeSpan Since(long start) => TimeProvider.System.GetElapsedTime(start);

    private static void AssertStoppedEarly(long start)
    {
        TimeSpan took = Since(start);
        Assert.True(took < TimeSpan.FromSeconds(25), "the worker was not stopped: " + took.TotalSeconds.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " s");
    }

    [Theory]
    [InlineData("absent")]
    [InlineData("zero")]
    public async Task Opencode_three_steps_in_a_row_without_token_numbers_stop_the_worker_and_end_the_run_as_no_usageAsync(string kind)
    {
        string root = _dirs.NewRoot();
        string script = Emit(thenWait: true, Step("p0", Tokens(1000, 50)), Bare("p1", kind), Bare("p2", kind), Bare("p3", kind));
        long start = TimeProvider.System.GetTimestamp();

        (int code, string stdout) = await RunAsyncGolden.RunAsync(root, script, Opencode(), stateDir: State(), stubName: "opencode");

        AssertStoppedEarly(start);
        JsonObject s = AssertNoUsageRun(root, code, stdout);
        Assert.Equal(137, s["exit_code"]!.GetValue<int>());
        Assert.Equal(3, StatusFileAssert.Read(RunAsyncGolden.RunDirFrom(stdout))["live"]!["no_usage_steps"]!.GetValue<int>());
    }

    [Fact]
    public async Task Opencode_two_steps_without_numbers_then_one_with_then_two_more_do_not_stop_the_runAsync()
    {
        string root = _dirs.NewRoot();
        string script = Emit(thenWait: false,
            Bare("p1", "absent"), Bare("p2", "zero"), Step("p3", Tokens(1000, 50)), Bare("p4", "zero"), Bare("p5", "absent"), Text, Step("p6", Tokens(1200, 40), "stop"));

        (int code, string stdout) = await RunAsyncGolden.RunAsync(root, script, Opencode(), stateDir: State(), stubName: "opencode");

        Assert.Equal(0, code);
        JsonObject s = RunAsyncGolden.Summary(RunAsyncGolden.RunDirFrom(stdout));
        Assert.Equal("success", s["status"]!.GetValue<string>());
        Assert.Equal(2, s["no_usage_steps_max"]!.GetValue<int>());
        Assert.DoesNotContain("STOPPED", stdout, StringComparison.Ordinal);
        Assert.DoesNotContain(EvidenceOf(s), l => l.StartsWith("- no-usage:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Claude_three_calls_with_all_zero_usage_stop_the_worker_and_end_the_run_as_no_usageAsync()
    {
        string root = _dirs.NewRoot();
        long start = TimeProvider.System.GetTimestamp();

        (int code, string stdout) = await RunAsyncGolden.RunAsync(root, Emit(thenWait: true, ThreeZeroCalls()));

        AssertStoppedEarly(start);
        JsonObject s = AssertNoUsageRun(root, code, stdout);
        Assert.Equal(137, s["exit_code"]!.GetValue<int>());
    }

    [Fact]
    public async Task Claude_two_zero_calls_then_one_with_numbers_then_two_more_do_not_stop_the_runAsync()
    {
        string root = _dirs.NewRoot();
        string script = Emit(thenWait: false,
            [.. ZeroCall("z1"), .. ZeroCall("z2"), Start("m1", Counts(2000)), Delta(Counts(2000, 50)), .. ZeroCall("z3"), .. ZeroCall("z4"), Result]);

        (int code, string stdout) = await RunAsyncGolden.RunAsync(root, script);

        Assert.Equal(0, code);
        JsonObject s = RunAsyncGolden.Summary(RunAsyncGolden.RunDirFrom(stdout));
        Assert.Equal("success", s["status"]!.GetValue<string>());
        Assert.Equal(2, s["no_usage_steps_max"]!.GetValue<int>());
        Assert.DoesNotContain("STOPPED", stdout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Claude_synthetic_messages_are_no_steps_and_do_not_stop_the_runAsync()
    {
        string root = _dirs.NewRoot();
        string script = Emit(thenWait: false,
            Start("m1", Counts(2000)), Delta(Counts(2000, 50)),
            Assistant("syn1", ClaudeRuntime.SyntheticModel, Counts(0)), Assistant("syn2", ClaudeRuntime.SyntheticModel, Counts(0)),
            Assistant("syn3", ClaudeRuntime.SyntheticModel, Counts(0)), Assistant("syn4", ClaudeRuntime.SyntheticModel, Counts(0)), Result);

        (int code, string stdout) = await RunAsyncGolden.RunAsync(root, script);

        Assert.Equal(0, code);
        JsonObject s = RunAsyncGolden.Summary(RunAsyncGolden.RunDirFrom(stdout));
        Assert.Equal("success", s["status"]!.GetValue<string>());
        Assert.Equal(0, s["no_usage_steps_max"]!.GetValue<int>());
    }

    /// <summary>
    /// W6: a step whose tokens are not numbers (a string where a count belongs: no token numbers for the gauge) but
    /// whose input the meter still prices reaches the cap and completes the streak on the same line: the cap is checked
    /// first, so the run is budget-exceeded, not no-usage.
    /// </summary>
    [Fact]
    public async Task W6_a_line_that_reaches_the_cap_and_completes_the_streak_ends_as_budget_exceededAsync()
    {
        string root = _dirs.NewRoot();
        string script = Emit(thenWait: true, Bare("p1", "absent"), Bare("p2", "zero"), Step("p3", Tokens(1000000, reasoning: "n/a")));

        (int code, string stdout) = await RunAsyncGolden.RunAsync(root, script, Opencode(budget: 0.01m), stateDir: State(), stubName: "opencode");

        Assert.Equal(1, code);
        JsonObject s = RunAsyncGolden.Summary(RunAsyncGolden.RunDirFrom(stdout));
        Assert.Equal("budget-exceeded", s["status"]!.GetValue<string>());
        Assert.Equal(3, s["no_usage_steps_max"]!.GetValue<int>());
        Assert.EndsWith(", STOPPED at the budget", BudgetLine(stdout), StringComparison.Ordinal);
        Assert.DoesNotContain(EvidenceOf(s), l => l.StartsWith("- no-usage:", StringComparison.Ordinal));
    }

    /// <summary>
    /// Pins today's order after a no-usage stop: the lines already in the pipe are still metered, and one of them that
    /// reaches the cap turns the run into budget-exceeded (RecordKill: no-usage only when the cap was never reached).
    /// </summary>
    [Fact]
    public async Task A_line_at_the_cap_metered_after_the_no_usage_stop_makes_the_run_budget_exceededAsync()
    {
        string root = _dirs.NewRoot();
        string script = Emit(thenWait: true, Bare("p1", "zero"), Bare("p2", "zero"), Bare("p3", "zero"), Step("p4", Tokens(1000000)));

        (int code, string stdout) = await RunAsyncGolden.RunAsync(root, script, Opencode(budget: 0.01m), stateDir: State(), stubName: "opencode");

        Assert.Equal(1, code);
        JsonObject s = RunAsyncGolden.Summary(RunAsyncGolden.RunDirFrom(stdout));
        Assert.Equal("budget-exceeded", s["status"]!.GetValue<string>());
        Assert.Equal(3, s["no_usage_steps_max"]!.GetValue<int>());
    }

    /// <summary>
    /// Pins today's behaviour for a worker that ends on its own right after its third step without numbers: the stop
    /// is still asked for when the launcher reads that line, and WorkerProcess.StopOnce records the kill whether or
    /// not the process is still there, so the run is no-usage (the worker's own exit code is 0 or 137, by timing).
    /// A run keeps its old status only when the streak line is read after the launcher closed the stream (the 30 s
    /// drain after the exit), which a test cannot reach without that wait.
    /// </summary>
    [Fact]
    public async Task A_worker_that_exits_on_its_own_after_three_steps_without_numbers_is_still_no_usageAsync()
    {
        string root = _dirs.NewRoot();
        string script = Emit(thenWait: false, Step("p0", Tokens(1000, 50)), Text, Bare("p1", "zero"), Bare("p2", "zero"), Step("p3", Tokens(0), "stop"));

        (int code, string stdout) = await RunAsyncGolden.RunAsync(root, script, Opencode(), stateDir: State(), stubName: "opencode");

        _ = AssertNoUsageRun(root, code, stdout);
    }

    /// <summary>
    /// The writer's edge case (issue #185 report), pinned: a metering failure (the wrap-up file cannot be written, its
    /// path is a directory) kills the worker first; a later line in the pipe completes the streak. The run reads
    /// no-usage, not budget-exceeded as a metering failure's kill reads otherwise: StopOnce records no reason.
    /// </summary>
    [Fact]
    public async Task A_metering_failure_kill_followed_by_a_completed_streak_reads_no_usageAsync()
    {
        string root = _dirs.NewRoot();
        string script = "mkdir \"$LEAN_WORKER_RUN_DIR/wrapup.json\"\n" +
            Emit(thenWait: true, [Start("m1", Counts(1000000)), .. ZeroCall("z1"), .. ZeroCall("z2"), .. ZeroCall("z3")]);

        (int code, string stdout) = await RunAsyncGolden.RunAsync(root, script, o =>
        {
            o.Mode = "auto";
            o.MaxBudgetUsd = 2m;
            o.WrapUpAt = 0.5m;
        });

        string runDir = RunAsyncGolden.RunDirFrom(stdout);
        Assert.Contains("metering failed, worker stopped", await File.ReadAllTextAsync(Path.Combine(runDir, "stderr.txt.launcher"), TestContext.Current.CancellationToken), StringComparison.Ordinal);
        _ = AssertNoUsageRun(root, code, stdout);
    }

    /// <summary>
    /// The control of the row above: the same metering failure without the streak reads budget-exceeded.
    /// </summary>
    [Fact]
    public async Task A_metering_failure_kill_alone_reads_budget_exceededAsync()
    {
        string root = _dirs.NewRoot();
        string script = "mkdir \"$LEAN_WORKER_RUN_DIR/wrapup.json\"\n" + Emit(thenWait: true, [Start("m1", Counts(1000000)), .. ZeroCall("z1"), .. ZeroCall("z2")]);

        (int code, string stdout) = await RunAsyncGolden.RunAsync(root, script, o =>
        {
            o.Mode = "auto";
            o.MaxBudgetUsd = 2m;
            o.WrapUpAt = 0.5m;
        });

        Assert.Equal(1, code);
        JsonObject s = RunAsyncGolden.Summary(RunAsyncGolden.RunDirFrom(stdout));
        Assert.Equal("budget-exceeded", s["status"]!.GetValue<string>());
        Assert.Equal(2, s["no_usage_steps_max"]!.GetValue<int>());
    }

    [Fact]
    public async Task A_no_usage_round_of_a_gate_chain_starts_no_next_round_and_runs_no_gateAsync()
    {
        string root = _dirs.NewRoot();
        string scratch = _dirs.Create("lw-nousage-gate");
        string marker = Path.Combine(scratch, "gate-ran");
        string gate = Path.Combine(scratch, "gate.sh");
        // A gate that would ask for another round (findings) if it ran.
        await GateLoopTests.WriteExecutableAsync(gate, "#!/bin/sh\ntouch '" + marker + "'\nexit 1\n");
        RunAsyncGolden.WriteProfile(root, "test", GateLoopTests.GateProfile(gate));

        (int code, string stdout) = await RunAsyncGolden.RunAsync(root, Emit(thenWait: true, ThreeZeroCalls()));

        _ = AssertNoUsageRun(root, code, stdout);
        Assert.False(File.Exists(marker), "the gate ran after a no-usage round");
        _ = Assert.Single(GateLoopTests.RunDirNames(root));
    }
}
