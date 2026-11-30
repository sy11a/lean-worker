using System.Globalization;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Harness;

/// <summary>
/// Context fill (spec C1, C5; issue #183) against the real binaries: the launcher's own parsers (<see cref="StepTokens"/>,
/// <see cref="ModelLimits"/>, <see cref="ContextFill"/>) are fed what opencode 2.4.2 and 1.19.6 print, with the stub
/// model reporting the usage. A case that does not compile on a tree without those types is red there by construction.
/// </summary>
public sealed class FillCases
{
    private const string Prompt = "PROMPT_TOKENS=30000 CACHED=20000 ";

    private const string StubKey = HarnessHome.StubProvider + "/" + HarnessHome.StubModelId;

    private static readonly TimeSpan _limit = TimeSpan.FromSeconds(60);

    /// <summary>
    /// HX-C1-fill-cached: two prompts that report 30000 prompt tokens of which 20000 are cached. The fill of the last
    /// step is its five fields (input is the non-cached part, so 10000 + 20000 cache read + the completion) over the
    /// model's limit (the config's 200000), and it differs from the cumulative tokens of the session or of the
    /// lines of the runs (lab L5: the cumulative figure is not the context).
    /// </summary>
    [Theory]
    [InlineData("2.4.2")]
    [InlineData("1.19.6")]
    public async Task HX_C1_fill_cachedAsync(string version)
    {
        ArgumentNullException.ThrowIfNull(version);
        CancellationToken cancel = TestContext.Current.CancellationToken;
        await using MeasureRig rig = new("HX_C1_fill_cached_" + version);
        (IReadOnlyList<StepTokens> steps, ModelLimit limit, long cumulative) = version.StartsWith("1.", StringComparison.Ordinal)
            ? await V1Async(rig, OpencodeBinary.Require(version), cancel)
            : await V2Async(rig, cancel);
        await rig.FinishAsync(cancel);

        Assert.Equal(2, steps.Count);
        StepTokens last = steps[^1];
        rig.Note("last step " + last + " sum " + last.Sum.ToString(CultureInfo.InvariantCulture) + "; cumulative " + cumulative.ToString(CultureInfo.InvariantCulture) + "; limit " + limit);
        Assert.Equal(new StepTokens(Input: 10000, Output: StubModel.CompletionTokens, Reasoning: 0, CacheRead: 20000, CacheWrite: 0), last);
        Assert.Equal(30000 + StubModel.CompletionTokens, last.Sum);
        Assert.Equal(200000, limit.Divisor);

        FillResult result = ContextFill.Compute(last, limit, StubKey);
        Assert.False(result.IsError, result.Error);
        Assert.Equal(last.Sum, result.Fill!.Tokens);
        Assert.Equal(200000, result.Fill.Divisor);
        Assert.Equal(last.Sum / 200000d, result.Fill.Share);
        Assert.NotEqual(cumulative, result.Fill.Tokens);
        Assert.True(cumulative > result.Fill.Tokens, "the cumulative tokens " + cumulative.ToString(CultureInfo.InvariantCulture) + " are not above the last step's\n" + rig.Seen);
    }

    /// <summary>
    /// HX-C5-unknown-limit: a model the 2.4.2 server does not list (a minimax built-in with a model the bundled
    /// snapshot lacks, <c>MiniMax-M3</c>, as #186 measured) has an unknown limit, so the fill is the C5 error; a
    /// config <c>limit</c> for it, or a context-line window, makes it known.
    /// </summary>
    [Fact]
    public async Task HX_C5_unknown_limitAsync()
    {
        CancellationToken cancel = TestContext.Current.CancellationToken;
        const string Model = "minimax-coding-plan/MiniMax-M3";
        StepTokens step = new(Input: 10000, Output: 5, Reasoning: 0, CacheRead: 20000, CacheWrite: 0);
        await using MeasureRig rig = new("HX_C5_unknown_limit");
        string stub = rig.Stub.BaseUrl.ToString().TrimEnd('/');

        // The provider is configured with no models: its bundled models are listed, MiniMax-M3 is not.
        rig.Home.WriteConfig(Config(stub, limit: null));
        OpencodeServer first = await rig.StartAsync(LoopbackPort.Free(), service: false, cancel);
        using (OpencodeApi api = first.Api(rig.Home.Work))
        {
            JsonNode? answer = await ModelsAsync(rig, api, "minimax-coding-plan", cancel);
            ModelLimit unknown = ModelLimits.FromApiModel(answer, Model);
            rig.Note("unlisted: " + unknown);
            Assert.False(unknown.IsKnown, "MiniMax-M3 is listed now: " + rig.Seen);
            Assert.Equal("server: " + Model + " not listed", unknown.Source);

            FillResult refused = ContextFill.Compute(step, unknown, Model);
            Assert.True(refused.IsError);
            Assert.Equal("C5", refused.Rule);
            Assert.Equal("no context limit for " + Model, refused.Error);

            // The server's answer is unknown, so the context-line window is what is left (a model with none stays unknown).
            ContextLineResolution window = new(Model, 0.4, 200000, "default (built-in)", ContextLine.User);
            Assert.Equal(200000, ModelLimits.Resolve(unknown, window).Divisor);
            Assert.False(ModelLimits.Resolve(unknown, new ContextLineResolution(Model, 0.4, Window: null, "default (built-in)", WindowSource: null)).IsKnown);
        }

        await first.StopAsync(cancel);

        // The same model with a config limit is listed with it (#186 (b)): known, and the fill is computed.
        rig.Home.WriteConfig(Config(stub, limit: new JsonObject { ["context"] = 111111, ["output"] = 11111 }));
        OpencodeServer second = await rig.StartAsync(LoopbackPort.Free(), service: false, cancel);
        using OpencodeApi secondApi = second.Api(rig.Home.Work);
        JsonNode? listed = await ModelsAsync(rig, secondApi, "minimax-coding-plan", cancel);
        await rig.FinishAsync(cancel);

        ModelLimit known = ModelLimits.FromApiModel(listed, Model);
        rig.Note("configured: " + known);
        Assert.True(known.IsKnown, "MiniMax-M3 is not listed with its config limit\n" + rig.Seen);
        Assert.Equal(111111, known.Divisor);
        Assert.Equal(ModelLimits.Server, known.Source);
        FillResult fill = ContextFill.Compute(step, known, Model);
        Assert.False(fill.IsError, fill.Error);
        Assert.Equal(30005, fill.Fill!.Tokens);
        Assert.Equal(30005 / 111111d, fill.Fill.Share);
    }

    /// <summary>
    /// 2.4.2: the server runs two prompts in one session; the steps come from its <c>session.step.ended</c> events, the
    /// limit from <c>GET /api/model</c>, the cumulative figure from the session's own <c>tokens</c>.
    /// </summary>
    private static async Task<(IReadOnlyList<StepTokens> Steps, ModelLimit Limit, long Cumulative)> V2Async(MeasureRig rig, CancellationToken cancel)
    {
        OpencodeServer server = await rig.StartAsync(LoopbackPort.Free(), service: false, cancel);
        using OpencodeApi api = server.Api(rig.Home.Work);
        await using EventStream events = await EventStream.OpenAsync(server, cancel);
        string id = MeasureRig.NewId("ses_");
        _ = await rig.CreateSessionAsync(api, id, metadata: null, cancel);
        await rig.PromptAsync(api, id, Prompt + "first", cancel);
        await WaitStepsAsync(rig, events, id, 1, cancel);
        await rig.PromptAsync(api, id, Prompt + "second", cancel);
        await WaitStepsAsync(rig, events, id, 2, cancel);
        Assert.True(await MeasureRig.WaitOutcomeAsync(api, id, "succeeded", _limit, cancel), "the session did not succeed\n" + rig.Seen);

        List<JsonObject> ended = Ended(events, id);
        foreach (JsonObject e in ended)
        {
            rig.Note("session.step.ended " + e.ToJsonString());
        }

        List<StepTokens> steps = [.. ended.Select(e => StepTokens.FromV2StepEnded(Payload(e)) ?? throw new InvalidOperationException("no tokens in " + e.ToJsonString()))];
        ModelLimit limit = ModelLimits.FromApiModel(await ModelsAsync(rig, api, HarnessHome.StubProvider, cancel), StubKey);
        (_, JsonNode? session) = await MeasureRig.SessionAsync(api, id, cancel);
        rig.Note("session " + session?.ToJsonString());
        JsonObject tokens = session?["tokens"] as JsonObject ?? throw new InvalidOperationException("the session has no tokens: " + session?.ToJsonString());
        long cumulative = StepTokens.FromV2StepEnded(new JsonObject { ["data"] = new JsonObject { ["tokens"] = tokens.DeepClone() } })?.Sum ?? throw new InvalidOperationException("session tokens are not numbers: " + tokens.ToJsonString());
        return (steps, limit, cumulative);
    }

    /// <summary>
    /// 1.19.6: two <c>run --format json</c> runs (the second continues the first's session); the steps are the
    /// <c>step_finish</c> lines, the limit the config's, the cumulative figure their sum.
    /// </summary>
    private static async Task<(IReadOnlyList<StepTokens> Steps, ModelLimit Limit, long Cumulative)> V1Async(MeasureRig rig, string binary, CancellationToken cancel)
    {
        rig.Home.WriteV1Config(rig.Stub.BaseUrl, new JsonObject { ["bash"] = new JsonObject { ["*"] = "allow" } });
        List<StepTokens> steps = [];
        string[][] runs = [["run", "--format", "json", Prompt + "first"], ["run", "--continue", "--format", "json", Prompt + "second"]];
        foreach (string[] args in runs)
        {
            using RunningClient client = RunningClient.Start(rig.Home, binary, args);
            bool ended = await client.WaitAsync(_limit, cancel);
            rig.Note(client.Describe());
            Assert.True(ended && client.ExitCode is 0, "the v1 run failed\n" + rig.Seen);
            steps.AddRange(client.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(l => JsonNode.Parse(l) as JsonObject)
                .Where(l => MeasureRig.Text(l?["type"]) is "step_finish")
                .Select(l => StepTokens.FromV1StepFinish(l!) ?? throw new InvalidOperationException("no tokens in " + l!.ToJsonString())));
        }

        JsonObject config = JsonNode.Parse(await File.ReadAllTextAsync(rig.Home.ConfigFile, cancel))!.AsObject();
        JsonObject? entry = config["provider"]?[HarnessHome.StubProvider]?["models"]?[HarnessHome.StubModelId] as JsonObject;
        return (steps, ModelLimits.FromV1ProviderBlock(entry), steps.Sum(s => s.Sum));
    }

    internal static JsonObject Payload(JsonObject e) => e["payload"] as JsonObject ?? e;

    internal static List<JsonObject> Ended(EventStream events, string id) =>
        [.. events.Events.Where(e => ContractCases.SessionIdOf(e) == id && EventStream.TypeOf(e) is "session.step.ended")];

    internal static async Task WaitStepsAsync(MeasureRig rig, EventStream events, string id, int count, CancellationToken cancel)
    {
        long start = TimeProvider.System.GetTimestamp();
        while (Ended(events, id).Count < count)
        {
            Assert.True(TimeProvider.System.GetElapsedTime(start) <= _limit, "fewer than " + count.ToString(CultureInfo.InvariantCulture) + " session.step.ended events within 60 s\n" + rig.Seen);
            await Task.Delay(TimeSpan.FromMilliseconds(250), TimeProvider.System, cancel);
        }
    }

    /// <summary>
    /// <c>GET /api/model</c> for the work folder, read every 500 ms until it lists a model of <paramref name="provider"/>
    /// and the same number of entries twice in a row, or 30 s pass (the catalog fills in stages after a start).
    /// </summary>
    private static async Task<JsonNode?> ModelsAsync(MeasureRig rig, OpencodeApi api, string provider, CancellationToken cancel)
    {
        string path = "/api/model?location%5Bdirectory%5D=" + Uri.EscapeDataString(rig.Home.Work);
        long start = TimeProvider.System.GetTimestamp();
        int previous = -1;
        OpencodeApi.Answer answer;
        do
        {
            answer = await api.SendAsync(HttpMethod.Get, path, body: null, cancel);
            JsonArray data = answer.Json?["data"] as JsonArray ?? [];
            if (data.Count == previous && data.Any(m => MeasureRig.Text(m?["providerID"]) == provider))
            {
                break;
            }

            previous = data.Count;
            await Task.Delay(TimeSpan.FromMilliseconds(500), TimeProvider.System, cancel);
        }
        while (TimeProvider.System.GetElapsedTime(start) < TimeSpan.FromSeconds(30));

        Assert.True(answer.Status is 200, "GET /api/model: " + answer + "\n" + rig.Seen);
        Assert.Contains(answer.Json?["data"] as JsonArray ?? [], m => MeasureRig.Text(m?["providerID"]) == provider);
        return answer.Json;
    }

    /// <summary>
    /// The machine's shape of a built-in minimax provider (only <c>options.baseURL</c>, at the stub), with the stub as
    /// the default model; <paramref name="limit"/> names <c>MiniMax-M3</c> with that <c>limit</c>.
    /// </summary>
    private static JsonObject Config(string stub, JsonObject? limit)
    {
        JsonObject minimax = new() { ["options"] = new JsonObject { ["baseURL"] = stub } };
        if (limit is not null)
        {
            minimax["models"] = new JsonObject { ["MiniMax-M3"] = new JsonObject { ["name"] = "MiniMax-M3", ["limit"] = limit.DeepClone() } };
        }

        return new JsonObject
        {
            ["model"] = StubKey,
            ["provider"] = new JsonObject
            {
                [HarnessHome.StubProvider] = new JsonObject
                {
                    ["npm"] = "@ai-sdk/openai-compatible",
                    ["name"] = "Harness stub",
                    ["options"] = new JsonObject { ["baseURL"] = stub, ["apiKey"] = "harness-stub" },
                    ["models"] = new JsonObject { [HarnessHome.StubModelId] = new JsonObject { ["name"] = HarnessHome.StubModelId, ["limit"] = new JsonObject { ["context"] = 200000, ["output"] = 8192 } } },
                },
                ["minimax-coding-plan"] = minimax,
            },
        };
    }
}
