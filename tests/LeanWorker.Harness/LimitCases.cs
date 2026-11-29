using System.Globalization;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Harness;

/// <summary>
/// Open item 6 (issue #186), the limits: what opencode 2.4.2's <c>GET /api/model</c> reports as <c>limit</c> for the
/// proxied models (spec C1, C5) when their provider blocks have the machine's shape, with every base URL at the stub
/// and the models fetch disabled. Each configuration asserts the values it saw; MEASURED.md says it in words.
/// </summary>
public sealed class LimitCases
{
    /// <summary>
    /// The body of z.ai's usage-limit 429 (code 1308), with a fixed reset time.
    /// </summary>
    internal const string ZaiUsageLimitBody = "{\"error\":{\"code\":\"1308\",\"message\":\"Usage limit reached for 5 hour. Your limit will reset at 2026-11-29 18:00:00\"}}";

    private const string Bundled = "{\"context\":1000000,\"output\":131072}";

    private const string CustomDefault = "{\"context\":200000,\"output\":32000}";

    private static readonly string[] _models =
    [
        "zai-coding-plan/glm-5.3",
        "zai-coding-plan/glm-5.3-flash",
        "minimax-coding-plan/MiniMax-M3",
        "bailian-cli/glm-5.2",
        "bailian-cli/deepseek-v4-pro",
        HarnessHome.StubProvider + "/" + HarnessHome.StubModelId,
    ];

    /// <summary>
    /// GET /api/model for the proxied models in one configuration: (a) as configured (built-in providers, no limit), the
    /// same with a placeholder <c>apiKey</c>, (b) with a <c>limit</c> block per model, (d) with a seeded models cache
    /// file, and the harness's own stub config as a control. (c), the custom provider, is in every one but the control.
    /// </summary>
    [Theory]
    [InlineData("a-as-configured")]
    [InlineData("a-with-key")]
    [InlineData("b-with-limit")]
    [InlineData("d-seeded-cache")]
    [InlineData("control-stub")]
    public async Task HX_M6_model_limitsAsync(string configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        CancellationToken cancel = TestContext.Current.CancellationToken;
        await using MeasureRig rig = new("HX_M6_model_limits_" + configuration);
        if (configuration is not "control-stub")
        {
            rig.Home.WriteConfig(Configured(rig.Stub.BaseUrl.ToString().TrimEnd('/'), limits: configuration is "b-with-limit", apiKey: configuration is "a-with-key"));
        }

        string cacheFile = Path.Combine(rig.Home.Environment["XDG_CACHE_HOME"], "opencode", "models.json");
        string seeded = SeededModels().ToJsonString();
        if (configuration is "d-seeded-cache")
        {
            _ = Directory.CreateDirectory(Path.GetDirectoryName(cacheFile)!);
            await File.WriteAllTextAsync(cacheFile, seeded, cancel);
        }

        rig.Note("cache before: " + CacheListing(rig));
        OpencodeServer server = await rig.StartAsync(LoopbackPort.Free(), service: false, cancel);
        using OpencodeApi api = server.Api(rig.Home.Work);
        JsonArray data = await ModelsAsync(rig, api, configuration is "control-stub" ? HarnessHome.StubProvider : "bailian-cli", cancel);
        NoteEntries(rig, data);
        if (configuration.StartsWith("a-", StringComparison.Ordinal))
        {
            await RunBuiltInAsync(rig, server, api, withKey: configuration is "a-with-key", cancel);
        }

        await rig.FinishAsync(cancel);
        string cacheAfter = CacheListing(rig);
        rig.Note("cache after: " + cacheAfter);
        AssertLimits(rig, data, configuration);

        // Nothing is read from or written to a models cache: a seeded file stays as it was and none of its values shows.
        Assert.DoesNotContain(data, m => (MeasureRig.Text(m?["name"]) ?? string.Empty).Contains("(seeded)", StringComparison.Ordinal));
        string? cached = File.Exists(cacheFile) ? await File.ReadAllTextAsync(cacheFile, cancel) : null;
        Assert.Equal(configuration is "d-seeded-cache" ? seeded : null, cached);
    }

    private static string Num(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static void AssertLimits(MeasureRig rig, JsonArray data, string configuration)
    {
        foreach (string model in _models)
        {
            JsonNode? entry = Entry(data, model);
            string? limit = ExpectedLimit(configuration, model);
            Assert.True(limit is null ? entry is null : JsonNode.DeepEquals(JsonNode.Parse(limit), entry?["limit"]), model + ": expected limit " + (limit ?? "(not listed)") + "\n" + rig.Seen);
        }
    }

    /// <summary>
    /// The <c>limit</c> 2.4.2 reports for <paramref name="model"/> in <paramref name="configuration"/> (measured
    /// 2026-11-29); null when the model is not listed.
    /// </summary>
    private static string? ExpectedLimit(string configuration, string model)
    {
        return (configuration, model) switch
        {
            ("control-stub", "stub/stub-model") => "{\"context\":200000,\"output\":8192}",
            ("control-stub", _) or (_, "stub/stub-model") => null,
            ("b-with-limit", "zai-coding-plan/glm-5.3") => "{\"context\":222222,\"input\":200000,\"output\":22222}",
            ("b-with-limit", "zai-coding-plan/glm-5.3-flash") => "{\"context\":233333,\"output\":23333}",
            ("b-with-limit", "minimax-coding-plan/MiniMax-M3") => "{\"context\":111111,\"output\":11111}",
            (_, "minimax-coding-plan/MiniMax-M3") => null,
            (_, "bailian-cli/glm-5.2" or "bailian-cli/deepseek-v4-pro") => CustomDefault,
            _ => Bundled,
        };
    }

    /// <summary>
    /// GET /api/model with the work folder as <c>location[directory]</c>, read every 500 ms until it lists a model of
    /// <paramref name="provider"/> and the same number of entries twice in a row, or 30 s pass (the catalog fills in
    /// stages after a start: the first answers list nothing, then the <c>opencode</c> models alone).
    /// </summary>
    private static async Task<JsonArray> ModelsAsync(MeasureRig rig, OpencodeApi api, string provider, CancellationToken cancel)
    {
        string path = "/api/model?location%5Bdirectory%5D=" + Uri.EscapeDataString(rig.Home.Work);
        long start = TimeProvider.System.GetTimestamp();
        int reads = 0;
        int previous = -1;
        OpencodeApi.Answer answer;
        JsonArray data;
        do
        {
            reads++;
            answer = await api.SendAsync(HttpMethod.Get, path, body: null, cancel);
            data = answer.Json?["data"] as JsonArray ?? [];
            if (data.Count == previous && data.Any(m => MeasureRig.Text(m?["providerID"]) == provider))
            {
                break;
            }

            previous = data.Count;
            await Task.Delay(TimeSpan.FromMilliseconds(500), TimeProvider.System, cancel);
        }
        while (TimeProvider.System.GetElapsedTime(start) < TimeSpan.FromSeconds(30));

        rig.Note("GET /api/model " + Num(answer.Status) + " after " + Num(reads) + " read(s), " + Num(data.Count) + " entries");
        Assert.True(answer.Status is 200 && data.Any(m => MeasureRig.Text(m?["providerID"]) == provider), "GET /api/model did not list " + provider + " within 30 s\n" + rig.Seen);
        return data;
    }

    private static void NoteEntries(MeasureRig rig, JsonArray data)
    {
        foreach (IGrouping<string, JsonNode?> provider in data.GroupBy(m => MeasureRig.Text(m?["providerID"]) ?? "?", StringComparer.Ordinal))
        {
            rig.Note("provider " + provider.Key + ": " + string.Join(", ", provider.Select(m => MeasureRig.Text(m?["modelID"]) + " " + m?["limit"]?.ToJsonString())));
        }

        foreach (string model in _models)
        {
            JsonObject? shown = Entry(data, model)?.DeepClone() as JsonObject;
            _ = shown?["settings"]?.AsObject().Remove("apiKey");
            rig.Note(model + " = " + (shown?.ToJsonString() ?? "(absent)"));
        }
    }

    private static JsonNode? Entry(JsonArray data, string model)
        => data.FirstOrDefault(m => MeasureRig.Text(m?["providerID"]) + "/" + MeasureRig.Text(m?["modelID"]) == model);

    /// <summary>
    /// One run on the default model, the built-in <c>zai-coding-plan/glm-5.3</c>: without a key it fails before any
    /// model call (<c>provider.auth</c>); with a placeholder <c>options.apiKey</c> it reaches the stub as <c>glm-5.3</c>.
    /// </summary>
    private static async Task RunBuiltInAsync(MeasureRig rig, OpencodeServer server, OpencodeApi api, bool withKey, CancellationToken cancel)
    {
        string id = MeasureRig.NewId("ses_");
        _ = await rig.CreateSessionAsync(api, id, metadata: null, cancel);
        RunningClient client = rig.Run(server, id, "hi built-in provider");
        bool ended = await client.WaitAsync(TimeSpan.FromSeconds(30), cancel);
        rig.Note("run on zai-coding-plan/glm-5.3: " + client.Describe());
        await rig.NoteSessionAsync(api, id, "built-in provider run", cancel);
        string? outcome = await MeasureRig.OutcomeAsync(api, id, cancel);
        Assert.True(ended, "the run on the built-in provider did not end within 30 s\n" + rig.Seen);
        if (withKey)
        {
            Assert.Equal(0, client.ExitCode);
            Assert.Equal("succeeded", outcome);
            Assert.All(rig.Stub.AgentBodies, body => Assert.Equal("glm-5.3", MeasureRig.Text(JsonNode.Parse(body)?["model"])));
            Assert.NotEmpty(rig.Stub.AgentBodies);
        }
        else
        {
            Assert.Equal(1, client.ExitCode);
            Assert.Equal("failed", outcome);
            Assert.Contains("\"error\":{\"type\":\"provider.auth\",\"message\":\"ZAI_API_KEY is not set\"}", client.Stdout, StringComparison.Ordinal);
            Assert.Equal(0, rig.Stub.Calls);
        }
    }

    private static string CacheListing(MeasureRig rig)
    {
        string dir = Path.Combine(rig.Home.Environment["XDG_CACHE_HOME"], "opencode");
        if (!Directory.Exists(dir))
        {
            return "(no opencode cache folder)";
        }

        return string.Join(", ", Directory.EnumerateFileSystemEntries(dir)
            .Select(p => Path.GetFileName(p) + (File.Exists(p) ? " (" + new FileInfo(p).Length.ToString(CultureInfo.InvariantCulture) + " B)" : "/"))
            .Order(StringComparer.Ordinal));
    }

    /// <summary>
    /// The shape of the machine's v1 provider blocks (no key): the built-in <c>zai-coding-plan</c> and
    /// <c>minimax-coding-plan</c> with <c>options.baseURL</c> only (zai with per-model <c>name</c> and <c>headers</c>), and
    /// the custom <c>bailian-cli</c> (<c>@ai-sdk/openai-compatible</c>, models with <c>name</c> only); every base URL is the
    /// stub. With <paramref name="limits"/> each built-in model gets a <c>limit</c> block of its own (minimax a models
    /// block for it); with <paramref name="apiKey"/> every provider a placeholder <c>options.apiKey</c>.
    /// </summary>
    private static JsonObject Configured(string stub, bool limits, bool apiKey)
    {
        JsonObject minimax = new() { ["options"] = Options(stub, apiKey) };
        if (limits)
        {
            minimax["models"] = new JsonObject { ["MiniMax-M3"] = Model("MiniMax-M3", Limit(limits, 111111, input: null, 11111), headers: false) };
        }

        return new JsonObject
        {
            ["model"] = "zai-coding-plan/glm-5.3",
            ["provider"] = new JsonObject
            {
                ["zai-coding-plan"] = new JsonObject
                {
                    ["options"] = Options(stub, apiKey),
                    ["models"] = new JsonObject
                    {
                        ["glm-5.3"] = Model("GLM-5.3", Limit(limits, 222222, input: 200000, 22222), headers: true),
                        ["glm-5.3-flash"] = Model("GLM-5.3-Flash", Limit(limits, 233333, input: null, 23333), headers: true),
                    },
                },
                ["minimax-coding-plan"] = minimax,
                ["bailian-cli"] = new JsonObject
                {
                    ["npm"] = "@ai-sdk/openai-compatible",
                    ["options"] = Options(stub, apiKey),
                    ["models"] = new JsonObject
                    {
                        ["glm-5.2"] = Model("GLM-5.2", limit: null, headers: false),
                        ["deepseek-v4-pro"] = Model("DeepSeek-V4-Pro", limit: null, headers: false),
                    },
                },
            },
        };
    }

    private static JsonObject Options(string stub, bool apiKey)
    {
        JsonObject options = new() { ["baseURL"] = stub };
        if (apiKey)
        {
            options["apiKey"] = "harness-stub";
        }

        return options;
    }

    private static JsonObject? Limit(bool limits, int context, int? input, int output)
    {
        if (!limits)
        {
            return null;
        }

        JsonObject limit = new() { ["context"] = context, ["output"] = output };
        if (input is int value)
        {
            limit["input"] = value;
        }

        return limit;
    }

    private static JsonObject Model(string name, JsonObject? limit, bool headers)
    {
        JsonObject model = new() { ["name"] = name };
        if (headers)
        {
            model["headers"] = new JsonObject { ["X-Harness-Proxy"] = "zai" };
        }

        if (limit is not null)
        {
            model["limit"] = limit;
        }

        return model;
    }

    /// <summary>
    /// A models.dev-shaped cache file with the two built-in providers and distinct limits and names.
    /// </summary>
    private static JsonObject SeededModels()
    {
        return new JsonObject
        {
            ["zai-coding-plan"] = SeededProvider("zai-coding-plan", "@ai-sdk/openai-compatible", "ZHIPU_API_KEY", new JsonObject
            {
                ["glm-5.3"] = SeededModel("glm-5.3", 333333, 33333),
                ["glm-5.3-flash"] = SeededModel("glm-5.3-flash", 344444, 34444),
            }),
            ["minimax-coding-plan"] = SeededProvider("minimax-coding-plan", "@ai-sdk/anthropic", "MINIMAX_API_KEY", new JsonObject
            {
                ["MiniMax-M3"] = SeededModel("MiniMax-M3", 355555, 35555),
            }),
        };
    }

    private static JsonObject SeededProvider(string id, string package, string env, JsonObject models)
    {
        return new JsonObject
        {
            ["id"] = id,
            ["name"] = id + " (seeded)",
            ["env"] = new JsonArray(env),
            ["npm"] = package,
            ["api"] = "http://127.0.0.1:9/v1",
            ["models"] = models,
        };
    }

    private static JsonObject SeededModel(string id, int context, int output)
    {
        return new JsonObject
        {
            ["id"] = id,
            ["name"] = id + " (seeded)",
            ["attachment"] = false,
            ["reasoning"] = true,
            ["temperature"] = true,
            ["tool_call"] = true,
            ["release_date"] = "2026-01-01",
            ["last_updated"] = "2026-01-01",
            ["modalities"] = new JsonObject { ["input"] = new JsonArray("text"), ["output"] = new JsonArray("text") },
            ["open_weights"] = true,
            ["cost"] = new JsonObject { ["input"] = 0, ["output"] = 0 },
            ["limit"] = new JsonObject { ["context"] = context, ["output"] = output },
        };
    }
}
