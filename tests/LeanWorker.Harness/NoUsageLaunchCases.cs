using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Harness;

/// <summary>
/// The no-usage end (spec C6; issues #185, #215) through the real launcher (<see cref="V1LaunchRig"/>): a v1 run of the
/// pinned 1.19.6 binary whose stub model omits the usage (<c>NO_USAGE</c>) for a turn of three tool steps
/// (<c>TOOL_STEPS=3</c>, the <c>read</c> tool, which the launcher's deny-by-default permissions allow for the
/// <c>Read</c> tool) and an answer. 1.19.6 sends all-zero tokens for each step (MEASURED.md, HX-C6-no-usage), so after
/// the third <c>step_finish</c> the launcher's own stream handler stops the worker: status <c>no-usage</c>, the worker's
/// exit 137 (its kill), the launcher's exit 1, a streak of 3. Every model call waits 2 s (<c>SLOW=2</c>), so the answer
/// step is still at the stub when the stop comes and the worker cannot end on its own first (exit 0 by timing,
/// NoUsageLaunchTests' last row). The rule-level counting on both versions stays in <see cref="NoUsageCases"/>.
/// </summary>
[Collection(LauncherInProcessDefinition.Name)]
[UnsupportedOSPlatform("windows")]
public sealed class NoUsageLaunchCases
{
    /// <summary>
    /// The evidence line of a no-usage run (LaunchRun).
    /// </summary>
    private const string Evidence = "- no-usage: 3 steps in a row without token numbers";

    /// <summary>
    /// HX-C6-no-usage-launch: the run ends no-usage, exit 137, streak 3, after three step_finish lines with all-zero
    /// tokens and at least two completed <c>read</c> calls (the third may be cut by the stop); no tool call failed.
    /// </summary>
    [Fact]
    public async Task HX_C6_no_usage_launchAsync()
    {
        CancellationToken cancel = TestContext.Current.CancellationToken;
        await using V1LaunchRig rig = new();
        string notes = Path.Combine(rig.Home.Work, "notes.txt");
        await File.WriteAllTextAsync(notes, "hi", cancel);
        string tool = "USE_TOOL=read:" + new JsonObject { ["filePath"] = notes }.ToJsonString();

        (int code, string runDir) = await rig.RunAsync("NO_USAGE TOOL_STEPS=3 SLOW=2 " + tool, "--tools", "Read");
        rig.Finish();
        string seen = rig.Describe(code, runDir);

        JsonObject s = V2LaunchRig.Summary(runDir);
        Assert.True(s["status"]?.GetValue<string>() is "no-usage", "the run did not end no-usage\n" + seen);
        Assert.True(s["exit_code"]?.GetValue<int>() is 137, "the worker's exit is not 137 (its kill)\n" + seen);
        Assert.True(s["no_usage_steps_max"]?.GetValue<int>() is 3, "the streak is not 3\n" + seen);
        Assert.True(code is 1, "the launcher's exit is not 1\n" + seen);
        Assert.True(s["evidence_lines"] is JsonArray lines && lines.Any(l => l?.GetValue<string>() == Evidence), "no no-usage evidence line\n" + seen);

        List<JsonObject> stream = V1LaunchRig.Stream(runDir);
        List<JsonObject> steps = [.. stream.Where(l => MeasureRig.Text(l["type"]) is "step_finish")];
        StepTokens zero = new(Input: 0, Output: 0, Reasoning: 0, CacheRead: 0, CacheWrite: 0);
        Assert.True(steps.Count is 3 && steps.TrueForAll(l => StepTokens.FromV1StepFinish(l) == zero),
            "not three step_finish lines with all-zero tokens: " + string.Join('\n', steps.Select(l => l.ToJsonString())) + "\n" + seen);
        List<JsonObject> reads = [.. stream.Where(l => MeasureRig.Text(l["type"]) is "tool_use" && MeasureRig.Text(l["part"]?["tool"]) is "read")];
        Assert.True(reads.Where(l => MeasureRig.Text(l["part"]?["state"]?["status"]) is "completed").Skip(1).Any()
            && reads.TrueForAll(l => MeasureRig.Text(l["part"]?["state"]?["status"]) is not "error"),
            "the read tool steps did not run: " + string.Join('\n', reads.Select(l => l.ToJsonString())) + "\n" + seen);
        Assert.True(rig.Stub.AgentBodies.Count >= 3, "the stub saw fewer than three agent calls\n" + seen);

        // #347: the rig's npm is offline, and the launcher's plugin loaded all the same: its tool hook wrote hook.log.
        string log = Path.Combine(runDir, "hook.log");
        string[] hooks = File.Exists(log) ? await File.ReadAllLinesAsync(log, cancel) : [];
        GuardRun.Note(nameof(HX_C6_no_usage_launchAsync), "hook.log:\n" + string.Join('\n', hooks));
        Assert.True(hooks.Where(l => l.EndsWith(" read", StringComparison.Ordinal)).Skip(1).Any(), "the plugin's tool hook did not fire for the reads\n" + seen);
    }
}
