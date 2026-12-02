using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

public class StatsTests
{
    private static JsonObject R(string json) => JsonNode.Parse(json)!.AsObject();

    [Fact]
    public void Rows_group_by_profile_and_model_and_count_success_wrap_ups_escalations_and_quota()
    {
        List<StatsRow> rows = Commands.StatsRows([
            R(/*lang=json,strict*/ """{"profile":"code","provider":"minimax-coding-plan","model":"MiniMax-M3","status":"success","total_cost_usd":1.0,"quota_used_pct":{"5h":4,"weekly":1}}"""),
            R(/*lang=json,strict*/ """{"profile":"code","provider":"minimax-coding-plan","model":"MiniMax-M3","status":"no-result","total_cost_usd":0.5,"escalate_to":"claude-sonnet-5","quota_used_pct":{"5h":2}}"""),
            R(/*lang=json,strict*/ """{"profile":"code","provider":"minimax-coding-plan","model":"MiniMax-M3","status":"wrapped-up","total_cost_usd":0.5}"""),
            R(/*lang=json,strict*/ """{"profile":"code","model":"claude-sonnet-5","status":"success","total_cost_usd":2.0}"""),
        ]);
        Assert.Equal(2, rows.Count);
        Assert.Equal(new StatsRow("code", "anthropic/claude-sonnet-5", 1, 1, 0, 0, 2.0m, 2.0m, QuotaPctPerRun: null), rows[0]);
        Assert.Equal(new StatsRow("code", "minimax-coding-plan/MiniMax-M3", 3, 1, 1, 1, 2.0m, 2.0m, 3m), rows[1]);
    }

    /// <summary>
    /// Review P3-08r2 finding 1: a clean gate counts as a success only when the round's status is <c>success</c> (the
    /// <c>LaunchRun.ContinuesChain</c> rule), not whenever the status is anything but <c>permission-denied</c>: any
    /// after-gate status change (W3's permission-denied, a later out-of-scope, an error) is not a success.
    /// </summary>
    [Theory]
    [InlineData("success", 1)]
    [InlineData("error", 0)]
    [InlineData("out-of-scope", 0)]
    [InlineData("permission-denied", 0)]
    public void A_clean_gate_decision_counts_as_success_only_when_the_worker_status_is_success(string status, int success)
    {
        List<StatsRow> rows = Commands.StatsRows([
            R($$$"""{"profile":"code","model":"claude-sonnet-5","status":"{{{status}}}","total_cost_usd":1.0,"gate":{"decision":"clean"}}"""),
        ]);
        StatsRow row = Assert.Single(rows);
        Assert.Equal(1, row.Runs);
        Assert.Equal(success, row.Success);
    }

    [Fact]
    public void Stuck_and_error_gate_decisions_are_not_successes_even_when_the_worker_status_is_success()
    {
        List<StatsRow> rows = Commands.StatsRows([
            R(/*lang=json,strict*/ """{"profile":"code","model":"claude-sonnet-5","status":"success","total_cost_usd":1.0,"gate":{"decision":"stuck"}}"""),
            R(/*lang=json,strict*/ """{"profile":"code","model":"claude-sonnet-5","status":"success","total_cost_usd":1.0,"gate":{"decision":"error"}}"""),
            R(/*lang=json,strict*/ """{"profile":"code","model":"claude-sonnet-5","status":"success","total_cost_usd":1.0,"gate":{"decision":"clean"}}"""),
        ]);
        StatsRow row = Assert.Single(rows);
        Assert.Equal(3, row.Runs);
        Assert.Equal(1, row.Success);
    }

    /// <summary>
    /// P3-08 review M1: a clean gate on a round W3 made <c>permission-denied</c> (its report did not name each refusal)
    /// is not a success; the same clean gate on a success still is.
    /// </summary>
    [Fact]
    public void A_clean_gate_on_a_permission_denied_round_is_not_a_success()
    {
        List<StatsRow> denied = Commands.StatsRows([
            R(/*lang=json,strict*/ """{"profile":"code","model":"claude-sonnet-5","status":"permission-denied","total_cost_usd":1.0,"gate":{"decision":"clean"}}"""),
        ]);
        StatsRow row = Assert.Single(denied);
        Assert.Equal(1, row.Runs);
        Assert.Equal(0, row.Success);

        List<StatsRow> both = Commands.StatsRows([
            R(/*lang=json,strict*/ """{"profile":"code","model":"claude-sonnet-5","status":"permission-denied","total_cost_usd":1.0,"gate":{"decision":"clean"}}"""),
            R(/*lang=json,strict*/ """{"profile":"code","model":"claude-sonnet-5","status":"success","total_cost_usd":1.0,"gate":{"decision":"clean"}}"""),
        ]);
        Assert.Equal(1, Assert.Single(both).Success);
    }

    [Fact]
    public void A_continue_gate_decision_is_not_a_success_even_when_the_worker_status_is_success()
    {
        List<StatsRow> rows = Commands.StatsRows([
            R(/*lang=json,strict*/ """{"profile":"code","model":"claude-sonnet-5","status":"success","total_cost_usd":1.0,"gate":{"decision":"continue"}}"""),
        ]);
        StatsRow row = Assert.Single(rows);
        Assert.Equal(0, row.Success);
    }

    [Fact]
    public void A_null_gate_with_success_status_is_a_success()
    {
        List<StatsRow> rows = Commands.StatsRows([
            R(/*lang=json,strict*/ """{"profile":"code","model":"claude-sonnet-5","status":"success","total_cost_usd":1.0,"gate":null}"""),
        ]);
        StatsRow row = Assert.Single(rows);
        Assert.Equal(1, row.Success);
    }

    [Fact]
    public void A_commands_gate_row_counts_by_its_chain_decision_and_a_success_status_not_by_its_commands()
    {
        // The commands' own outcome ("findings") never decides; only a clean decision on a success counts.
        const string CommandsJson = /*lang=json,strict*/ """[{"name":"lint","outcome":"findings","exit_code":1,"count":2,"report_path":null,"error":null,"duration_ms":5}]""";
        List<StatsRow> rows = Commands.StatsRows([
            R("""{"profile":"code","model":"claude-sonnet-5","status":"success","total_cost_usd":1.0,"gate":{"decision":"clean","commands":""" + CommandsJson + "}}"),
            R("""{"profile":"code","model":"claude-sonnet-5","status":"error","total_cost_usd":1.0,"gate":{"decision":"clean","commands":""" + CommandsJson + "}}"),
            R("""{"profile":"code","model":"claude-sonnet-5","status":"success","total_cost_usd":1.0,"gate":{"decision":"error","commands":""" + CommandsJson + "}}"),
            R("""{"profile":"code","model":"claude-sonnet-5","status":"success","total_cost_usd":1.0,"gate":{"decision":"stuck","commands":""" + CommandsJson + "}}"),
        ]);
        StatsRow row = Assert.Single(rows);
        Assert.Equal(4, row.Runs);
        Assert.Equal(1, row.Success);
    }
}
