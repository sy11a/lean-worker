using System.Globalization;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Harness;

/// <summary>
/// The no-usage rule (spec C6; issue #185), measured shapes + counting: the stub model omits the usage
/// (<c>NO_USAGE</c>) for one turn of three steps (<c>TOOL_STEPS=2</c>: two tool steps and the answer), then reports
/// usage for one prompt, then omits it again for one more. The case measures what opencode 2.4.2 and 1.19.6 emit for
/// those steps (both send all-zero <c>tokens</c>, never none, so on these versions the launcher's stop comes from its
/// all-zero usage-line branch) and counts them with the launcher's own parsers (<see cref="StepTokens"/>,
/// <see cref="FillGauge"/>, <see cref="OpencodeRuntime"/>) and the meter's stop decision
/// (<see cref="Meter.StopForNoUsage"/>): the streak reaches 3 and the stop decision fires there once, and the step
/// with numbers resets it. It does not run the launcher: the stream handler's loop is re-implemented by
/// <see cref="Rule"/>. The launcher's own loop (HandleUsageLine, WorkerProcess's kill, the run's status and exit 137) runs
/// against 1.19.6 in <see cref="NoUsageLaunchCases"/> (#215), and against a stub worker in NoUsageLaunchTests; this case
/// keeps what that one does not cover: 2.4.2's shape, the reset by a step with numbers, and the 1.19.6 <c>total</c> key.
/// </summary>
public sealed class NoUsageCases
{
    private const string StubKey = HarnessHome.StubProvider + "/" + HarnessHome.StubModelId;

    /// <summary>
    /// The v1 <c>bash</c> tool needs a <c>description</c>, and a v1 <c>run</c> message argument must hold no space
    /// (see <c>ContractCases.V1ToolPrompt</c>): the spaces are JSON escapes and every marker is an argument of its own.
    /// </summary>
    private const string V1Tool = "USE_TOOL=bash:{\"command\":\"echo\\u0020hi\",\"description\":\"Print\\u0020a\\u0020word\"}";

    private const string V2Tool = "USE_TOOL=shell:{\"command\":\"echo hi\"}";

    private static readonly TimeSpan _limit = TimeSpan.FromSeconds(60);

    private static PriceBook Book() =>
        PriceBook.FromJson(JsonNode.Parse("""{"rates": {"USD": 1}, "models": {"harness/stub": {"input": 1, "output": 1}}}""")!.AsObject());

    /// <summary>
    /// HX-C6-no-usage: five steps, three without usage, one with, one without. The streak after each step is
    /// 1, 2, 3, 0, 1; the stop fires at the third step and at no other; the longest streak is 3.
    /// </summary>
    [Theory]
    [InlineData("2.4.2")]
    [InlineData("1.19.6")]
    public async Task HX_C6_no_usageAsync(string version)
    {
        ArgumentNullException.ThrowIfNull(version);
        CancellationToken cancel = TestContext.Current.CancellationToken;
        await using MeasureRig rig = new("HX_C6_no_usage_" + version);
        bool v1 = version.StartsWith("1.", StringComparison.Ordinal);
        List<JsonObject> raw = v1 ? await V1Async(rig, OpencodeBinary.Require(version), cancel) : await V2Async(rig, cancel);
        await rig.FinishAsync(cancel);

        List<StepTokens?> steps = [.. raw.Select(r => v1 ? StepTokens.FromV1StepFinish(r) : StepTokens.FromV2StepEnded(FillCases.Payload(r)))];
        rig.Note("steps: " + string.Join(", ", steps.Select(s => s?.ToString() ?? "(no tokens)")));
        Assert.True(steps.Count is 5, "not five steps\n" + rig.Seen);

        // Measured (MEASURED.md, HX-C6-no-usage): a step the provider sent no usage for has its tokens, all zero; the
        // field is never left out. 1.19.6 also drops part.tokens.total then.
        StepTokens zero = new(Input: 0, Output: 0, Reasoning: 0, CacheRead: 0, CacheWrite: 0);
        Assert.Equal([zero, zero, zero, new StepTokens(Input: 300, Output: StubModel.CompletionTokens, Reasoning: 0, CacheRead: 0, CacheWrite: 0), zero], steps);
        Assert.All(raw, r => Assert.True(Tokens(r, v1) is not null, "a step without tokens: " + r.ToJsonString()));
        Assert.True(!v1 || raw.Select(r => Tokens(r, v1)!.ContainsKey("total")).SequenceEqual([false, false, false, true, false]), "part.tokens.total differs\n" + rig.Seen);

        (List<int> streak, List<bool> stops, int max) = Rule(steps);
        rig.Note("streak " + string.Join(' ', streak) + "; stops " + string.Join(' ', stops));
        Assert.Equal([1, 2, 3, 0, 1], streak);
        Assert.Equal([false, false, true, false, false], stops);
        Assert.Equal(NoUsageRule.Steps, max);
        Assert.True(NoUsageRule.EndRun);

        // On 1.19.6 the launcher's own line parser feeds the gauge from the same lines (OpencodeRuntime.FeedFill).
        Assert.True(!v1 || StreakThroughTheRuntime(raw).SequenceEqual([1, 2, 3, 0, 1]), "the runtime's streak differs\n" + rig.Seen);
    }

    // A step's tokens object: part.tokens of a 1.x step_finish line, data.tokens of a 2.x session.step.ended event.
    private static JsonObject? Tokens(JsonObject step, bool v1) =>
        (v1 ? step["part"]?["tokens"] : FillCases.Payload(step)["data"]?["tokens"]) as JsonObject;

    /// <summary>
    /// The streak after each step, whether the meter's stop fired after it (as the launcher asks after every line),
    /// and the longest streak.
    /// </summary>
    private static (List<int> Streak, List<bool> Stops, int Max) Rule(List<StepTokens?> steps)
    {
        FillGauge gauge = new(new ModelLimit(Input: null, 200000, ModelLimits.Server), StubKey, 0.4);
        Meter meter = new(Book(), "harness", Path.GetTempPath(), budget: 10m, wrapUp: false, string.Empty, gauge);
        List<int> streak = [];
        List<bool> stops = [];
        foreach (StepTokens? step in steps)
        {
            streak.Add(gauge.Step(step).NoUsageSteps);
            stops.Add(meter.StopForNoUsage());
        }

        return (streak, stops, gauge.Reading.NoUsageStepsMax);
    }

    private static List<int> StreakThroughTheRuntime(List<JsonObject> lines)
    {
        FillGauge gauge = new(new ModelLimit(Input: null, 200000, ModelLimits.Server), StubKey, 0.4);
        Outcome outcome = new() { Fill = gauge };
        OpencodeRuntime runtime = new();
        List<int> streak = [];
        foreach (JsonObject line in lines)
        {
            _ = runtime.Parse(line, outcome);
            streak.Add(gauge.NoUsageSteps);
        }

        return streak;
    }

    /// <summary>
    /// 1.19.6: three <c>run --format json</c> runs in one session (<c>--continue</c>); the steps are their
    /// <c>step_finish</c> lines.
    /// </summary>
    private static async Task<List<JsonObject>> V1Async(MeasureRig rig, string binary, CancellationToken cancel)
    {
        rig.Home.WriteV1Config(rig.Stub.BaseUrl, new JsonObject { ["bash"] = new JsonObject { ["*"] = "allow" } });
        string[][] runs =
        [
            ["run", "--format", "json", "NO_USAGE", "TOOL_STEPS=2", V1Tool],
            ["run", "--continue", "--format", "json", "PROMPT_TOKENS=300", "numbers"],
            ["run", "--continue", "--format", "json", "NO_USAGE", "again"],
        ];
        List<JsonObject> steps = [];
        foreach (string[] args in runs)
        {
            using RunningClient client = RunningClient.Start(rig.Home, binary, args);
            bool ended = await client.WaitAsync(_limit, cancel);
            rig.Note(client.Describe());
            Assert.True(ended && client.ExitCode is 0, "the v1 run failed\n" + rig.Seen);
            steps.AddRange(client.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(l => JsonNode.Parse(l) as JsonObject)
                .Where(l => MeasureRig.Text(l?["type"]) is "step_finish")
                .Select(l => l!));
        }

        foreach (JsonObject step in steps)
        {
            rig.Note("step_finish " + step.ToJsonString());
        }

        return steps;
    }

    /// <summary>
    /// 2.4.2: one server session prompted three times through the API (the shell tool allowed); the steps are its
    /// <c>session.step.ended</c> events.
    /// </summary>
    private static async Task<List<JsonObject>> V2Async(MeasureRig rig, CancellationToken cancel)
    {
        rig.Home.WriteConfig(rig.Stub.BaseUrl, [new JsonObject { ["action"] = "shell", ["resource"] = "*", ["effect"] = "allow" }]);
        OpencodeServer server = await rig.StartAsync(LoopbackPort.Free(), service: false, cancel);
        using OpencodeApi api = server.Api(rig.Home.Work);
        await using EventStream events = await EventStream.OpenAsync(server, cancel);
        string id = MeasureRig.NewId("ses_");
        _ = await rig.CreateSessionAsync(api, id, metadata: null, cancel);
        (string Text, int Steps)[] prompts = [("NO_USAGE TOOL_STEPS=2 " + V2Tool, 3), ("PROMPT_TOKENS=300 numbers", 4), ("NO_USAGE again", 5)];
        foreach ((string text, int count) in prompts)
        {
            await rig.PromptAsync(api, id, text, cancel);
            await FillCases.WaitStepsAsync(rig, events, id, count, cancel);
            await WaitIdleAsync(rig, api, id, cancel);
            await rig.NoteSessionAsync(api, id, "after " + count.ToString(CultureInfo.InvariantCulture) + " steps", cancel);
        }

        List<JsonObject> ended = FillCases.Ended(events, id);
        foreach (JsonObject e in ended)
        {
            rig.Note("session.step.ended " + e.ToJsonString());
        }

        return ended;
    }

    private static async Task WaitIdleAsync(MeasureRig rig, OpencodeApi api, string id, CancellationToken cancel)
    {
        long start = TimeProvider.System.GetTimestamp();
        while (await MeasureRig.ActiveAsync(api, id, cancel) is not null)
        {
            Assert.True(TimeProvider.System.GetElapsedTime(start) <= _limit, "the session stayed active for 60 s\n" + rig.Seen);
            await Task.Delay(TimeSpan.FromMilliseconds(250), TimeProvider.System, cancel);
        }
    }
}
