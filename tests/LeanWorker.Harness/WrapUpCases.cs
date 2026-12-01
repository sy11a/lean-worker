using System.Globalization;
using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Harness;

/// <summary>
/// P3-07 (spec W1): a v2 run against the real opencode 2.4.2 server and the stub model, through <see cref="V2LaunchRig"/>,
/// whose finished root step crosses the context line. The stated gap: a v2 worker gets no tool block at the line yet (the
/// guard plugin does not read <c>wrapup.json</c>; P3-08 adds it), so the case asserts the end state only: the session
/// ends on its own after the line and the run is <c>wrapped-up</c>, exit 3, with the budget untouched.
/// </summary>
[Collection(LauncherInProcessDefinition.Name)]
[UnsupportedOSPlatform("windows")]
public sealed class WrapUpCases : IAsyncDisposable
{
    /// <summary>
    /// The stub reports this many prompt tokens for the step: with its 5 completion tokens, 90,005 of the stub model's
    /// 200,000-token window, over the 40 % line (80,000).
    /// </summary>
    private const int PromptTokens = 90000;

    private readonly V2LaunchRig _rig = new();

    public async ValueTask DisposeAsync()
    {
        await _rig.DisposeAsync();
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Spec W1: the root step's fill crosses 40 % of the stub's window; the run ends <c>wrapped-up</c> (exit 3), its
    /// <c>wrapup.json</c> records the fill over the line, and the spend is far below the budget (no cap stop).
    /// </summary>
    [Fact]
    public async Task HX_W1_wrapup_lineAsync()
    {
        _ = await _rig.StartPassingServerAsync();

        (int code, string runDir) = await _rig.RunAsync("PROMPT_TOKENS=" + PromptTokens.ToString(CultureInfo.InvariantCulture) + " say hi");

        JsonObject summary = V2LaunchRig.Summary(runDir);
        string status = summary["status"]!.GetValue<string>();
        string why = "status " + status + " (exit " + code.ToString(CultureInfo.InvariantCulture) + "), fill " + (summary["fill"]?.ToJsonString() ?? "null")
                     + ", notes " + (summary["notes"]?.ToJsonString() ?? "null") + "\nlauncher log:\n" + V2LaunchRig.LauncherLog(runDir);
        TestContext.Current.TestOutputHelper?.WriteLine("HX-W1-wrapup-line: " + why);
        Assert.True(status is "wrapped-up", why);
        Assert.True(code is 3, why);
        Assert.True(summary["wrapped_up"]!.GetValue<bool>(), why);

        JsonObject fill = summary["fill"]!.AsObject();
        Assert.Equal(V2LaunchRig.StubWindow, fill["divisor"]!.GetValue<long>());
        Assert.True(fill["share"]!.GetValue<double>() >= fill["line"]!.GetValue<double>(), why);
        Assert.Equal(0.4, fill["line"]!.GetValue<double>());

        string wrapup = Path.Combine(runDir, "wrapup.json");
        Assert.True(File.Exists(wrapup), "no wrapup.json; " + why);
        JsonObject marker = JsonNode.Parse(await File.ReadAllTextAsync(wrapup, V2LaunchRig.Cancel))!.AsObject();
        Assert.True(marker["fill"]!["share"]!.GetValue<double>() >= 0.4, marker.ToJsonString());

        // The budget is untouched: the spend is a small part of it and no cap stop happened.
        decimal spent = summary["total_cost_usd"]!.GetValue<decimal>();
        decimal budget = summary["budget_usd"]!.GetValue<decimal>();
        Assert.True(spent > 0 && spent < budget / 10, "spent " + spent.ToString(CultureInfo.InvariantCulture) + " of " + budget.ToString(CultureInfo.InvariantCulture));
        Assert.Null(summary["wrap_up_usd"]);
        Assert.DoesNotContain("stop (budget", V2LaunchRig.LauncherLog(runDir), StringComparison.Ordinal);
        await _rig.FinishAsync();
    }
}
