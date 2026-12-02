using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// P3-08 (spec W3, W6, D17): <see cref="Outcome.RefusalStatus"/>, the last rule of <c>LaunchRun.Status()</c>. A run with a
/// refused permission request that would end <c>success</c> or <c>wrapped-up</c> ends <c>permission-denied</c>, unless it
/// ended <c>success</c>, a gate is configured, every gate passed and the report names each refusal; it comes after
/// <c>out-of-scope</c> and leaves every other end alone. <see cref="Launcher.ChainExitCode"/>: a clean gate keeps the
/// round's code, so a <c>permission-denied</c> round after a clean gate exits 1.
/// </summary>
public sealed class RefusalStatusTests
{
    // The names stand on token boundaries (review P3-08 m5): "x:" would not count, "`rm -rf x`:" does.
    internal const string Covering = "DONE\n\n## Refused actions\n- bash `rm -rf x`: not needed\n";

    /// <summary>
    /// An outcome with one refused <c>bash rm -rf x</c> (or none).
    /// </summary>
    internal static Outcome Refused(int refusals = 1)
    {
        Refusals r = new();
        for (int i = 0; i < refusals; i++)
        {
            string id = "c" + i.ToString(System.Globalization.CultureInfo.InvariantCulture);
            r.OnEvent("session.tool.input.started", new JsonObject { ["id"] = id, ["name"] = "bash" });
            r.OnEvent("session.tool.called", new JsonObject { ["id"] = id, ["input"] = new JsonObject { ["command"] = "rm -rf x" } });
            r.OnEvent("session.tool.failed", new JsonObject { ["id"] = id, ["error"] = new JsonObject { ["type"] = "permission.rejected" } });
        }

        return new Outcome { Refused = r };
    }

    // ---- no refusal: nothing changes ----

    [Theory]
    [InlineData(RunEnd.Success)]
    [InlineData(RunEnd.WrappedUp)]
    public void A_run_without_refusals_keeps_its_status(string status)
    {
        Assert.Equal(status, new Outcome().RefusalStatus(status, gates: false, gatePending: false, gateClean: false, report: string.Empty));
        Assert.Equal(status, Refused(0).RefusalStatus(status, gates: false, gatePending: false, gateClean: false, report: string.Empty));
    }

    // ---- the order: only success and wrapped-up are replaced, after out-of-scope ----

    [Theory]
    [InlineData(RunEnd.Success)]
    [InlineData(RunEnd.WrappedUp)]
    public void A_refusal_replaces_success_and_wrapped_up(string status) =>
        Assert.Equal(RunEnd.PermissionDenied, Refused().RefusalStatus(status, gates: false, gatePending: false, gateClean: false, report: Covering));

    [Theory]
    [InlineData(RunEnd.OutOfScope)]
    [InlineData(RunEnd.BudgetExceeded)]
    [InlineData(RunEnd.NoUsage)]
    [InlineData("truncated")]
    [InlineData("timed-out")]
    [InlineData("crashed")]
    [InlineData("no-result")]
    [InlineData("error")]
    public void Every_end_decided_before_it_stays(string status)
    {
        Assert.Equal(status, Refused().RefusalStatus(status, gates: true, gatePending: false, gateClean: false, report: string.Empty));
        Assert.Equal(status, Refused().RefusalStatus(status, gates: false, gatePending: true, gateClean: false, report: Covering));
    }

    [Fact]
    public void Permission_denied_is_last_in_the_W6_order()
    {
        Assert.Equal(RunEnd.PermissionDenied, RunEnd.Order[^1]);
        Assert.True(IndexOf(RunEnd.OutOfScope) < IndexOf(RunEnd.PermissionDenied));
        Assert.True(IndexOf(RunEnd.BudgetExceeded) < IndexOf(RunEnd.PermissionDenied));
        Assert.Equal(1, RunEnd.ExitCode(RunEnd.PermissionDenied));

        static int IndexOf(string s) => RunEnd.Order.ToList().IndexOf(s);
    }

    // ---- the excuse: success, a gate, every gate passed, the report covering ----

    [Fact]
    public void No_gate_configured_stays_permission_denied_even_with_a_covering_report()
    {
        Assert.Equal(RunEnd.PermissionDenied, Refused().RefusalStatus(RunEnd.Success, gates: false, gatePending: false, gateClean: true, report: Covering));
        Assert.Equal(RunEnd.PermissionDenied, Refused().RefusalStatus(RunEnd.Success, gates: false, gatePending: true, gateClean: true, report: Covering));
    }

    [Fact]
    public void A_failed_gate_stays_permission_denied() =>
        Assert.Equal(RunEnd.PermissionDenied, Refused().RefusalStatus(RunEnd.Success, gates: true, gatePending: false, gateClean: false, report: Covering));

    [Fact]
    public void A_pending_gate_on_a_success_waits_for_the_gate_and_only_then_decides()
    {
        Outcome outcome = Refused();

        // First pass (before the gate): the success is left alone, so the gate runs.
        Assert.Equal(RunEnd.Success, outcome.RefusalStatus(RunEnd.Success, gates: true, gatePending: true, gateClean: false, report: string.Empty));
        // Second pass (after the gate): decided in full.
        Assert.Equal(RunEnd.PermissionDenied, outcome.RefusalStatus(RunEnd.Success, gates: true, gatePending: false, gateClean: false, report: Covering));
        Assert.Equal(RunEnd.PermissionDenied, outcome.RefusalStatus(RunEnd.Success, gates: true, gatePending: false, gateClean: true, report: "DONE"));
        Assert.Equal(RunEnd.Success, outcome.RefusalStatus(RunEnd.Success, gates: true, gatePending: false, gateClean: true, report: Covering));
    }

    [Fact]
    public void A_pending_gate_does_not_hold_a_wrapped_up_run_which_stays_permission_denied() =>
        Assert.Equal(RunEnd.PermissionDenied, Refused().RefusalStatus(RunEnd.WrappedUp, gates: true, gatePending: true, gateClean: false, report: Covering));

    [Fact]
    public void Every_gate_passed_and_a_covering_report_give_back_the_success()
    {
        Assert.Equal(RunEnd.Success, Refused().RefusalStatus(RunEnd.Success, gates: true, gatePending: false, gateClean: true, report: Covering));
        Assert.Equal(RunEnd.Success, Refused(3).RefusalStatus(RunEnd.Success, gates: true, gatePending: false, gateClean: true, report: Covering));
    }

    [Fact]
    public void A_wrapped_up_run_is_replaced_even_with_every_gate_passed_and_a_covering_report() =>
        Assert.Equal(RunEnd.PermissionDenied, Refused().RefusalStatus(RunEnd.WrappedUp, gates: true, gatePending: false, gateClean: true, report: Covering));

    [Theory]
    [InlineData("DONE\n")]
    [InlineData("DONE\n\n## Refused actions\n- bash\n")]
    [InlineData("DONE\n\n```\n## Refused actions\n- bash rm -rf x\n```\n")]
    [InlineData("DONE\n\n## Refused actions\n- bash rm -rf x\n<!-- -->\n")]
    [InlineData("")]
    public void A_report_that_does_not_cover_every_refusal_stays_permission_denied(string report) =>
        Assert.Equal(RunEnd.PermissionDenied, Refused().RefusalStatus(RunEnd.Success, gates: true, gatePending: false, gateClean: true, report: report));

    [Fact]
    public void Refusals_past_MaxItems_are_never_excused_whatever_the_report_names()
    {
        Refusals r = new();
        System.Text.StringBuilder report = new("## Refused actions\n");
        for (int i = 0; i <= Refusals.MaxItems; i++)
        {
            string id = "c" + i.ToString(System.Globalization.CultureInfo.InvariantCulture);
            r.OnEvent("session.tool.input.started", new JsonObject { ["id"] = id, ["name"] = "bash" });
            r.OnEvent("session.tool.called", new JsonObject { ["id"] = id, ["input"] = new JsonObject { ["command"] = "cmd " + id } });
            r.OnEvent("session.tool.failed", new JsonObject { ["id"] = id, ["error"] = new JsonObject { ["type"] = "permission.rejected" } });
            _ = report.Append("- bash cmd ").Append(id).Append('\n');
        }

        Assert.Equal(RunEnd.PermissionDenied, new Outcome { Refused = r }.RefusalStatus(RunEnd.Success, gates: true, gatePending: false, gateClean: true, report: report.ToString()));
    }

    [Fact]
    public void A_cut_refusal_is_never_excused_even_when_the_report_holds_its_cut_text()
    {
        Refusals r = new();
        r.OnEvent("session.tool.input.started", new JsonObject { ["id"] = "c1", ["name"] = "bash" });
        r.OnEvent("session.tool.called", new JsonObject { ["id"] = "c1", ["input"] = new JsonObject { ["command"] = new string('x', Refusals.MaxText + 10) } });
        r.OnEvent("session.tool.failed", new JsonObject { ["id"] = "c1", ["error"] = new JsonObject { ["type"] = "permission.rejected" } });
        string cut = r.Itemised().Items[0].Resources[0];
        string report = "## Refused actions\n- bash " + cut + "\n- bash " + new string('x', Refusals.MaxText + 10) + "\n";

        Assert.True(ReportSections.CoversRefusals(report, r.Itemised().Items));
        Assert.Equal(RunEnd.PermissionDenied, new Outcome { Refused = r }.RefusalStatus(RunEnd.Success, gates: true, gatePending: false, gateClean: true, report: report));
    }

    // ---- Launcher.ChainExitCode ----

    private static GateOutcome Gate(string decision)
    {
        Gate.GateResult result = new(Outcome: decision, ExitCode: 0, Count: 0, ReportPath: null, Feedback: "feedback", Error: null, Duration: TimeSpan.Zero);
        return new(decision, result, RunDir: "/r", Counts: [0], ChainCostUsd: 0m, StuckReason: null);
    }

    [Fact]
    public void A_permission_denied_round_after_a_clean_gate_exits_1() =>
        Assert.Equal(1, Launcher.ChainExitCode(Gate(GateChain.Clean), RunEnd.ExitCode(RunEnd.PermissionDenied)));

    [Fact]
    public void A_clean_gate_keeps_the_rounds_code_and_stuck_and_error_give_theirs()
    {
        Assert.Equal(0, Launcher.ChainExitCode(Gate(GateChain.Clean), 0));
        Assert.Equal(3, Launcher.ChainExitCode(Gate(GateChain.Clean), 3));
        Assert.Equal(4, Launcher.ChainExitCode(Gate(GateChain.Stuck), 1));
        Assert.Equal(5, Launcher.ChainExitCode(Gate(GateChain.Error), 1));
        Assert.Equal(1, Launcher.ChainExitCode(Gate(GateChain.Continue), 1));
        Assert.Equal(1, Launcher.ChainExitCode(lastGate: null, 1));
    }

    // ---- review P3-08 M1: only a success round goes on with the chain ----

    public static TheoryData<string, string?> StatusesByDecisions()
    {
        TheoryData<string, string?> data = [];
        foreach (string status in RunEnd.Order)
        {
            foreach (string? decision in (string?[])[GateChain.Clean, GateChain.Continue, GateChain.Stuck, GateChain.Error, null])
            {
                data.Add(status, decision);
            }
        }

        return data;
    }

    /// <summary>
    /// A <see cref="LaunchRun"/> whose round ended <paramref name="status"/> with the gate deciding
    /// <paramref name="decision"/> (null: no gate ran); the two are private, set as RunAsync and the gate would.
    /// </summary>
    private static LaunchRun Round(string status, string? decision)
    {
        LaunchRun run = new(new Options());
        typeof(LaunchRun).GetField("_status", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(run, status);
        if (decision is not null)
        {
            typeof(LaunchRun).GetProperty(nameof(LaunchRun.LastGate))!.SetValue(run, Gate(decision));
        }

        return run;
    }

    [Theory]
    [MemberData(nameof(StatusesByDecisions))]
    public void Only_a_continue_gate_on_a_success_round_continues_the_chain(string status, string? decision)
    {
        LaunchRun run = Round(status, decision);

        Assert.Equal(decision, run.LastGate?.Decision);
        Assert.Equal(status is RunEnd.Success && decision is GateChain.Continue, run.ContinuesChain);
    }

    [Theory]
    [MemberData(nameof(StatusesByDecisions))]
    public void The_chain_exit_code_for_each_status_and_gate_decision(string status, string? decision)
    {
        int code = RunEnd.ExitCode(status);
        int expected = decision switch
        {
            GateChain.Stuck => 4,
            GateChain.Error => 5,
            _ => code,
        };

        int exit = Launcher.ChainExitCode(decision is null ? null : Gate(decision), code);

        Assert.Equal(expected, exit);

        // A round the chain ends on never exits 0 unless it is a success with a clean gate or no gate; a continue gate
        // that does not go on (M1) keeps the round's own non-zero code.
        bool continues = Round(status, decision).ContinuesChain;
        if (continues || decision is not GateChain.Continue)
        {
            return;
        }

        Assert.NotEqual(0, exit);
        Assert.Equal(code, exit);
    }

    [Fact]
    public void A_permission_denied_round_after_a_continue_gate_ends_the_chain_with_exit_1()
    {
        LaunchRun run = Round(RunEnd.PermissionDenied, GateChain.Continue);

        Assert.False(run.ContinuesChain);
        Assert.Equal(1, Launcher.ChainExitCode(run.LastGate, RunEnd.ExitCode(RunEnd.PermissionDenied)));
        Assert.True(Round(RunEnd.Success, GateChain.Continue).ContinuesChain);
    }
}
