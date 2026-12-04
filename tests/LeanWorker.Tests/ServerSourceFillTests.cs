using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// P3-13 (spec T2, C1, R1): what <c>status</c> reads of each live opencode orchestrator session besides the listing,
/// through a fake server (<see cref="ServerSource"/>, <see cref="OrchestratorReads"/>): its fill (the newest finished
/// assistant step of a newest-first page over min(limit.input, limit.context) of the step's own model in the session's
/// directory, one model read per directory, nothing found = no fill), and its location's plugin list (lean-worker-reload
/// active there; a failed check or an error answer marks the sessions there, a read cut short is only counted). Both
/// are bounded: at most MaxProbes fills, at most MaxLocations directories, every answer read field by field.
/// </summary>
public sealed class ServerSourceFillTests
{
    private const string Work = "/work/repo";
    private const string Other = "/work/other";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // ---- the answers (shared with StatusMergeTests)

    /// <summary>
    /// A finished assistant message of <paramref name="sum"/> tokens (all in input) of acme/m, as 2.4.2's /message lists it.
    /// </summary>
    internal static JsonObject Step(string id, long sum, string finish = "stop", string provider = "acme", string model = "m")
    {
        return Parsed(new()
        {
            ["id"] = id,
            ["type"] = "assistant",
            ["finish"] = finish,
            ["model"] = new JsonObject { ["providerID"] = provider, ["id"] = model },
            ["tokens"] = new JsonObject { ["input"] = sum, ["output"] = 0, ["reasoning"] = 0, ["cache"] = new JsonObject { ["read"] = 0, ["write"] = 0 } },
        });
    }

    /// <summary>
    /// <paramref name="o"/> as the server's answer is read: parsed JSON (a number built in C# as a long does not read
    /// as a double, a parsed one does).
    /// </summary>
    internal static JsonObject Parsed(JsonObject o) => JsonNode.Parse(o.ToJsonString())!.AsObject();

    /// <summary>
    /// A newest-first page: a message without a <c>time</c> gets a <c>time.created</c> older than the one before it (#296);
    /// one that has a <c>time</c> keeps it.
    /// </summary>
    internal static JsonObject Messages(params JsonObject[] newestFirst)
    {
        JsonArray data = [];
        for (int i = 0; i < newestFirst.Length; i++)
        {
            JsonObject m = newestFirst[i].DeepClone().AsObject();
            if (m["time"] is null)
            {
                m["time"] = new JsonObject { ["created"] = 1_800_000_000_000L - (i * 1000L) };
            }

            data.Add(m);
        }

        return Parsed(new() { ["data"] = data });
    }

    /// <summary>
    /// <paramref name="m"/> with <c>time.created</c> set to <paramref name="created"/>.
    /// </summary>
    internal static JsonObject Created(JsonObject m, long created)
    {
        JsonObject c = m.DeepClone().AsObject();
        c["time"] = new JsonObject { ["created"] = created };
        return c;
    }

    /// <summary>
    /// A page of exactly <paramref name="messages"/> (no time added).
    /// </summary>
    internal static JsonObject RawMessages(params JsonObject[] messages) => Parsed(new() { ["data"] = new JsonArray([.. messages.Select(m => (JsonNode?)m.DeepClone())]) });

    /// <summary>
    /// GET /api/model listing acme/m with its limits (and acme/n with a context of 100000).
    /// </summary>
    internal static JsonObject Models(long context, long? input = null)
    {
        JsonObject limit = new() { ["context"] = context };
        if (input is { } i)
        {
            limit["input"] = i;
        }

        return Parsed(new JsonObject
        {
            ["data"] = new JsonArray(
                new JsonObject { ["providerID"] = "acme", ["modelID"] = "m", ["limit"] = limit },
                new JsonObject { ["providerID"] = "acme", ["modelID"] = "n", ["limit"] = new JsonObject { ["context"] = 100000 } }),
        });
    }

    private static JsonObject Orchestrator(string id, string directory = Work, bool archived = false)
    {
        JsonObject meta = new()
        {
            ["track"] = "repo",
            ["role"] = SessionMeta.Orchestrator,
            ["run"] = "20261203-000000-" + id,
            ["owner"] = "repo",
            ["generation"] = 1,
            ["handoff"] = directory + "/.lean-worker/handoff.md",
        };
        JsonObject s = FakeStatusServer.Session(id, meta, directory: directory);
        return archived ? FakeStatusServer.Archived(s) : s;
    }

    /// <summary>
    /// The v2 home the fixtures' plugin lists name (<c>/v2/plugins/lean-worker-reload</c>, #295).
    /// </summary>
    internal const string Home = "/v2";

    private static async Task<ServerSnapshot> ReadAsync(FakeStatusServer server, ServerSource.Limits? limits = null, string? home = Home)
    {
        ServerSnapshot snapshot = await new ServerSource(server, new FakeClock(StatusDocs.Now), limits, home).ReadAsync([], Token);
        return snapshot;
    }

    /// <summary>
    /// A plugin list for <see cref="Work"/> with one local plugin at <paramref name="path"/> in <paramref name="status"/>.
    /// </summary>
    private static JsonObject PluginAt(string path, string status = "active")
    {
        return new()
        {
            ["location"] = new JsonObject { ["directory"] = Work },
            ["data"] = new JsonArray(new JsonObject
            {
                ["source"] = new JsonObject { ["type"] = "local", ["path"] = path },
                ["state"] = new JsonObject { ["status"] = status },
            }),
        };
    }

    private static void NeverInBoth(ServerSnapshot snapshot) => Assert.Empty(snapshot.ReloadInactive.Intersect(snapshot.ReloadUnchecked, StringComparer.Ordinal));

    private static int Count(FakeStatusServer server, string path) => server.Asked.Count(a => string.Equals(a, path, StringComparison.Ordinal));

    // ---- the fill

    [Fact]
    public async Task The_fill_reads_the_newest_assistant_page_and_the_models_once_per_directoryAsync()
    {
        using FakeStatusServer server = new();
        server.Sessions.AddRange([Orchestrator("ses_a"), Orchestrator("ses_b"), Orchestrator("ses_c", Other)]);
        server.Answer(OrchestratorReads.MessagesPath("ses_a"), Messages(Step("msg_a2", 82000), Step("msg_a1", 190000)));
        server.Answer(OrchestratorReads.MessagesPath("ses_b"), Messages(Step("msg_b1", 50000, model: "n")));
        server.Answer(OrchestratorReads.MessagesPath("ses_c"), Messages(Step("msg_c1", 20000)));
        server.Answer(OrchestratorReads.ModelsPath(Work), Models(context: 400000, input: 200000));
        server.Answer(OrchestratorReads.ModelsPath(Other), Models(context: 100000));

        ServerSnapshot snapshot = await ReadAsync(server);

        Assert.Equal("/api/session/ses_a/message?order=desc&type=assistant&limit=50", OrchestratorReads.MessagesPath("ses_a"));
        Assert.Equal(0.41, snapshot.Fills["ses_a"], 6);
        // The step's own model: acme/n over its 100000.
        Assert.Equal(0.5, snapshot.Fills["ses_b"], 6);
        Assert.Equal(0.2, snapshot.Fills["ses_c"], 6);
        Assert.Equal(1, Count(server, OrchestratorReads.ModelsPath(Work)));
        Assert.Equal(1, Count(server, OrchestratorReads.ModelsPath(Other)));
        Assert.Equal("/api/model?location%5Bdirectory%5D=%2Fwork%2Frepo", OrchestratorReads.ModelsPath(Work));
        Assert.Null(snapshot.Note);
    }

    [Fact]
    public async Task Workers_archived_orchestrators_and_sessions_without_a_directory_get_no_fill_readAsync()
    {
        using FakeStatusServer server = new();
        JsonObject noDir = Orchestrator("ses_nodir");
        _ = noDir.Remove("location");
        server.Sessions.AddRange([
            FakeStatusServer.Session("ses_w", FakeStatusServer.Meta("repo", run: "20261203-000000-w"), directory: Work),
            Orchestrator("ses_arch", archived: true),
            noDir,
        ]);

        ServerSnapshot snapshot = await ReadAsync(server);

        Assert.Empty(snapshot.Fills);
        Assert.DoesNotContain(server.Asked, a => a.Contains("/message", StringComparison.Ordinal) || a.StartsWith("/api/model", StringComparison.Ordinal) || a.StartsWith("/api/plugin", StringComparison.Ordinal));
        Assert.Empty(snapshot.ReloadInactive);
    }

    public static TheoryData<string, string?> NoFills { get; } = new()
    {
        { "no messages", "{\"data\":[]}" },
        { "no data list", "{\"items\":[]}" },
        { "a 404", null },
        { "the newest finished step without valid tokens", "{\"data\":[{\"id\":\"m2\",\"type\":\"assistant\",\"time\":{\"created\":2000},\"finish\":\"stop\",\"model\":{\"providerID\":\"acme\",\"id\":\"m\"},\"tokens\":{\"input\":-1}},"
            + "{\"id\":\"m1\",\"type\":\"assistant\",\"time\":{\"created\":1000},\"finish\":\"stop\",\"model\":{\"providerID\":\"acme\",\"id\":\"m\"},\"tokens\":{\"input\":1000,\"output\":0,\"reasoning\":0,\"cache\":{\"read\":0,\"write\":0}}}]}" },
        { "a step whose model is not named", "{\"data\":[{\"id\":\"m1\",\"type\":\"assistant\",\"time\":{\"created\":1000},\"finish\":\"stop\",\"tokens\":{\"input\":1000,\"output\":0,\"reasoning\":0,\"cache\":{\"read\":0,\"write\":0}}}]}" },
        { "a model not listed", "{\"data\":[{\"id\":\"m1\",\"type\":\"assistant\",\"time\":{\"created\":1000},\"finish\":\"stop\",\"model\":{\"providerID\":\"acme\",\"id\":\"zz\"},\"tokens\":{\"input\":1000,\"output\":0,\"reasoning\":0,\"cache\":{\"read\":0,\"write\":0}}}]}" },
        { "only unfinished messages", "{\"data\":[{\"id\":\"m1\",\"type\":\"assistant\",\"time\":{\"created\":1000},\"model\":{\"providerID\":\"acme\",\"id\":\"m\"},\"tokens\":{\"input\":1000,\"output\":0,\"reasoning\":0,\"cache\":{\"read\":0,\"write\":0}}}]}" },
    };

    /// <summary>
    /// #296: pages whose first finished step would give a fill but that are not newest-first by <c>time.created</c>.
    /// </summary>
    public static TheoryData<string> NotNewestFirst { get; } = ["oldest first", "a message without its time", "a time that is not a number"];

    [Theory]
    [MemberData(nameof(NotNewestFirst))]
    public async Task A_page_not_newest_first_by_its_created_time_gives_no_fill_never_an_older_oneAsync(string page)
    {
        JsonObject older = Created(Step("msg_1", 82000), 1000);
        JsonObject newer = Created(Step("msg_2", 190000), 2000);
        JsonObject undated = Step("msg_2", 190000);
        JsonObject textTime = Step("msg_2", 190000);
        textTime["time"] = new JsonObject { ["created"] = "2000" };
        JsonObject answer = page switch
        {
            "oldest first" => RawMessages(older, newer),
            "a message without its time" => RawMessages(older, undated),
            _ => RawMessages(textTime, older),
        };
        using FakeStatusServer server = new();
        server.Sessions.Add(Orchestrator("ses_a"));
        server.Answer(OrchestratorReads.MessagesPath("ses_a"), answer);
        server.Answer(OrchestratorReads.ModelsPath(Work), Models(context: 400000, input: 200000));
        server.Answer(OrchestratorReads.PluginsPath(Work), StatusMergeTests.ReloadActive(Work));

        ServerSnapshot snapshot = await ReadAsync(server);

        Assert.False(snapshot.Fills.ContainsKey("ses_a"), page);
        Assert.Null(snapshot.Note);
    }

    [Fact]
    public void A_page_newest_first_with_equal_times_still_gives_its_newest_finished_step()
    {
        JsonObject page = RawMessages(Created(Step("msg_2", 82000), 2000), Created(Step("msg_1", 190000), 2000));

        Assert.True(OrchestratorReads.NewestFirst(page["data"]!.AsArray()));
        Assert.Equal(82000, OrchestratorReads.NewestStep(page)!.Value.Tokens.Sum);
    }

    [Theory]
    [MemberData(nameof(NoFills))]
    public async Task Nothing_usable_gives_no_fill_and_never_a_failed_readAsync(string why, string? answer)
    {
        using FakeStatusServer server = new();
        server.Sessions.Add(Orchestrator("ses_a"));
        server.Answer(OrchestratorReads.MessagesPath("ses_a"), answer is null ? null : JsonNode.Parse(answer));
        server.Answer(OrchestratorReads.ModelsPath(Work), Models(context: 200000));
        server.Answer(OrchestratorReads.PluginsPath(Work), StatusMergeTests.ReloadActive(Work));

        ServerSnapshot snapshot = await ReadAsync(server);

        Assert.False(snapshot.Fills.ContainsKey("ses_a"), why);
        Assert.Null(snapshot.Note);
    }

    [Fact]
    public async Task C6_a_newest_step_of_all_zero_fields_is_skipped_for_the_one_before_itAsync()
    {
        using FakeStatusServer server = new();
        server.Sessions.Add(Orchestrator("ses_a"));
        JsonObject zero = Step("msg_z", 0);
        JsonObject unfinished = Step("msg_u", 190000);
        _ = unfinished.Remove("finish");
        server.Answer(OrchestratorReads.MessagesPath("ses_a"), Messages(unfinished, zero, Step("msg_1", 60000)));
        server.Answer(OrchestratorReads.ModelsPath(Work), Models(context: 200000));

        ServerSnapshot snapshot = await ReadAsync(server);

        Assert.Equal(0.3, snapshot.Fills["ses_a"], 6);
    }

    [Fact]
    public async Task At_most_MaxProbes_orchestrators_get_a_fill_readAsync()
    {
        using FakeStatusServer server = new();
        server.Sessions.AddRange([Orchestrator("ses_a"), Orchestrator("ses_b"), Orchestrator("ses_c")]);
        foreach (string id in (string[])["ses_a", "ses_b", "ses_c"])
        {
            server.Answer(OrchestratorReads.MessagesPath(id), Messages(Step("msg_" + id, 20000)));
        }

        server.Answer(OrchestratorReads.ModelsPath(Work), Models(context: 200000));

        ServerSnapshot snapshot = await ReadAsync(server, new ServerSource.Limits(TimeSpan.FromSeconds(10), MaxPages: 100, MaxProbes: 2, MaxLocations: 16, Parallel: 4));

        Assert.Equal(2, server.Asked.Count(a => a.EndsWith("/message?order=desc&type=assistant&limit=50", StringComparison.Ordinal)));
        Assert.Equal(2, snapshot.Fills.Count);
    }

    [Fact]
    public async Task A_failed_fill_read_drops_only_that_fill_and_is_countedAsync()
    {
        using FakeStatusServer server = new();
        server.Sessions.AddRange([Orchestrator("ses_a"), Orchestrator("ses_b")]);
        server.Fail(OrchestratorReads.MessagesPath("ses_a"));
        server.Answer(OrchestratorReads.MessagesPath("ses_b"), Messages(Step("msg_b", 20000)));
        server.Answer(OrchestratorReads.ModelsPath(Work), Models(context: 200000));
        server.Answer(OrchestratorReads.PluginsPath(Work), StatusMergeTests.ReloadActive(Work));

        ServerSnapshot snapshot = await ReadAsync(server);

        Assert.Equal(["ses_b"], snapshot.Fills.Keys, StringComparer.Ordinal);
        Assert.Equal("1 server reads failed or did not answer in time", snapshot.Note);
        Assert.Equal(2, snapshot.Sessions.Count);
    }

    [Theory]
    [InlineData(0.41, "41%")]
    [InlineData(0.125, "13%")]
    [InlineData(0.124, "12%")]
    [InlineData(0.0, "0%")]
    [InlineData(1.5, "150%")]
    public void The_fill_cell_is_the_rounded_percent(double share, string text) => Assert.Equal(text, OrchestratorReads.FillText(share));

    [Fact]
    public void The_share_needs_a_known_divisor_and_stays_within_0_to_9_99()
    {
        StepTokens tokens = StepTokens.FromV2Message(Step("m", 82000))!;

        Assert.Equal(0.41, OrchestratorReads.Share(tokens, ModelLimits.FromApiModel(Models(context: 400000, input: 200000), "acme/m"))!.Value, 6);
        Assert.Null(OrchestratorReads.Share(tokens, ModelLimits.FromApiModel(Models(context: 200000), "acme/zz")));
        Assert.Null(OrchestratorReads.Share(tokens, ModelLimits.FromApiModel(new JsonObject(), "acme/m")));
        Assert.Null(OrchestratorReads.Share(tokens, ModelLimits.FromApiModel(Models(context: 8000), "acme/m")));
    }

    // ---- the location's reload plugin

    [Fact]
    public async Task Each_orchestrator_directory_is_checked_once_and_an_active_reload_plugin_marks_nothingAsync()
    {
        using FakeStatusServer server = new();
        server.Sessions.AddRange([Orchestrator("ses_a"), Orchestrator("ses_b"), Orchestrator("ses_c", Other)]);
        server.Answer(OrchestratorReads.PluginsPath(Work), StatusMergeTests.ReloadActive(Work));
        server.Answer(OrchestratorReads.PluginsPath(Other), StatusMergeTests.ReloadActive(Other));

        ServerSnapshot snapshot = await ReadAsync(server);

        Assert.Equal("/api/plugin?location%5Bdirectory%5D=%2Fwork%2Frepo", OrchestratorReads.PluginsPath(Work));
        Assert.Equal(1, Count(server, OrchestratorReads.PluginsPath(Work)));
        Assert.Equal(1, Count(server, OrchestratorReads.PluginsPath(Other)));
        Assert.Empty(snapshot.ReloadInactive);
        // #295: checked with the plugin active there: in neither set.
        Assert.Empty(snapshot.ReloadUnchecked);
    }

    public static TheoryData<string, string?> Inactive { get; } = new()
    {
        { "failed", "{\"location\":{\"directory\":\"/work/repo\"},\"data\":[{\"source\":{\"type\":\"local\",\"path\":\"/v2/plugins/lean-worker-reload\"},\"state\":{\"status\":\"failed\"}}]}" },
        { "no reload plugin", "{\"location\":{\"directory\":\"/work/repo\"},\"data\":[{\"source\":{\"type\":\"local\",\"path\":\"/v2/plugins/lean-worker-guard\"},\"state\":{\"status\":\"active\"}}]}" },
        { "an npm source", "{\"location\":{\"directory\":\"/work/repo\"},\"data\":[{\"source\":{\"type\":\"npm\",\"path\":\"/v2/plugins/lean-worker-reload\"},\"state\":{\"status\":\"active\"}}]}" },
        { "another location", "{\"location\":{\"directory\":\"/work/other\"},\"data\":[{\"source\":{\"type\":\"local\",\"path\":\"/v2/plugins/lean-worker-reload\"},\"state\":{\"status\":\"active\"}}]}" },
        { "no location", "{\"data\":[{\"source\":{\"type\":\"local\",\"path\":\"/v2/plugins/lean-worker-reload\"},\"state\":{\"status\":\"active\"}}]}" },
        { "no data", "{\"location\":{\"directory\":\"/work/repo\"}}" },
        { "a 404", null },
    };

    [Theory]
    [MemberData(nameof(Inactive))]
    public async Task A_location_that_does_not_show_the_reload_plugin_active_marks_every_orchestrator_there_onlyAsync(string why, string? answer)
    {
        using FakeStatusServer server = new();
        server.Sessions.AddRange([Orchestrator("ses_a"), Orchestrator("ses_b"), Orchestrator("ses_c", Other)]);
        server.Answer(OrchestratorReads.PluginsPath(Work), answer is null ? null : JsonNode.Parse(answer));
        server.Answer(OrchestratorReads.PluginsPath(Other), StatusMergeTests.ReloadActive(Other));

        ServerSnapshot snapshot = await ReadAsync(server);

        Assert.Equal(["ses_a", "ses_b"], snapshot.ReloadInactive.Order(StringComparer.Ordinal), StringComparer.Ordinal);
        // #295: a check that ran and failed is not "not checked"; the other directory's active one is in neither set.
        Assert.Empty(snapshot.ReloadUnchecked);
        Assert.Null(snapshot.Note);
        Assert.NotNull(OrchestratorReads.ReloadProblem(answer is null ? null : JsonNode.Parse(answer), Work, Home));
        Assert.False(string.IsNullOrEmpty(why));
    }

    [Fact]
    public async Task An_error_status_of_the_plugin_list_marks_inactive_and_a_read_without_a_status_is_counted_and_not_checkedAsync()
    {
        using FakeStatusServer server = new();
        server.Sessions.AddRange([Orchestrator("ses_a"), Orchestrator("ses_c", Other)]);
        server.Route(OrchestratorReads.PluginsPath(Work), _ => throw new LaunchException("GET /api/plugin answered 500") { HttpStatus = 500 });
        server.Fail(OrchestratorReads.PluginsPath(Other), "the connection was cut");

        ServerSnapshot snapshot = await ReadAsync(server);

        Assert.Equal(["ses_a"], snapshot.ReloadInactive, StringComparer.Ordinal);
        // #295: the cut read (no HTTP status) leaves its orchestrator not checked, never inactive.
        Assert.Equal(["ses_c"], snapshot.ReloadUnchecked, StringComparer.Ordinal);
        Assert.Equal("1 server reads failed or did not answer in time", snapshot.Note);
    }

    [Fact]
    public async Task A_plugin_read_that_throws_without_a_status_marks_its_orchestrators_not_checked_and_counts_one_failed_readAsync()
    {
        using FakeStatusServer server = new();
        server.Sessions.AddRange([Orchestrator("ses_a"), Orchestrator("ses_b"), Orchestrator("ses_c", Other)]);
        server.Route(OrchestratorReads.PluginsPath(Work), _ => throw new IOException("harness: the connection was reset"));
        server.Answer(OrchestratorReads.PluginsPath(Other), StatusMergeTests.ReloadActive(Other));

        ServerSnapshot snapshot = await ReadAsync(server);

        Assert.Equal(["ses_a", "ses_b"], snapshot.ReloadUnchecked.Order(StringComparer.Ordinal), StringComparer.Ordinal);
        Assert.Empty(snapshot.ReloadInactive);
        Assert.Equal("1 server reads failed or did not answer in time", snapshot.Note);
    }

    [Fact]
    public async Task A_plugin_read_cut_by_the_deadline_marks_its_orchestrator_not_checked_and_counts_one_failed_readAsync()
    {
        TimerClock clock = new();
        using FakeStatusServer server = new();
        server.Sessions.AddRange([Orchestrator("ses_a"), Orchestrator("ses_c", Other)]);
        server.Hang(OrchestratorReads.PluginsPath(Work), clock);
        server.Answer(OrchestratorReads.PluginsPath(Other), StatusMergeTests.ReloadActive(Other));
        ServerSnapshot? snapshot = null;

        await clock.RunAsync(async () => snapshot = await new ServerSource(server, clock, limits: null, Home).ReadAsync([], Token));

        Assert.Equal(TimeSpan.FromSeconds(10), clock.Now);
        Assert.True(snapshot!.Answered);
        Assert.Equal(["ses_a"], snapshot.ReloadUnchecked, StringComparer.Ordinal);
        Assert.Empty(snapshot.ReloadInactive);
        Assert.Equal("1 server reads failed or did not answer in time", snapshot.Note);
    }

    [Fact]
    public async Task At_most_MaxLocations_directories_are_checkedAsync()
    {
        using FakeStatusServer server = new();
        server.Sessions.AddRange([Orchestrator("ses_a"), Orchestrator("ses_c", Other)]);

        ServerSnapshot snapshot = await ReadAsync(server, new ServerSource.Limits(TimeSpan.FromSeconds(10), MaxPages: 100, MaxProbes: 64, MaxLocations: 1, Parallel: 4));

        Assert.Equal(1, server.Asked.Count(a => a.StartsWith("/api/plugin?", StringComparison.Ordinal)));
        // The unchecked directory's session is not marked inactive (a check skipped by the bound is not a failed one).
        _ = Assert.Single(snapshot.ReloadInactive);
        NeverInBoth(snapshot);
    }

    [Fact]
    public async Task An_orchestrator_in_a_directory_past_MaxLocations_is_not_checked_and_the_first_one_isAsync()
    {
        using FakeStatusServer server = new();
        server.Sessions.AddRange([Orchestrator("ses_a"), Orchestrator("ses_c", Other)]);
        server.Answer(OrchestratorReads.PluginsPath(Work), StatusMergeTests.ReloadActive(Work));
        server.Answer(OrchestratorReads.PluginsPath(Other), StatusMergeTests.ReloadActive(Other));

        ServerSnapshot snapshot = await ReadAsync(server, new ServerSource.Limits(TimeSpan.FromSeconds(10), MaxPages: 100, MaxProbes: 64, MaxLocations: 1, Parallel: 4));

        // Same rank, so by id: ses_a's directory is the one checked (active: in neither set), ses_c's is past the bound.
        Assert.Equal(1, Count(server, OrchestratorReads.PluginsPath(Work)));
        Assert.Equal(0, Count(server, OrchestratorReads.PluginsPath(Other)));
        Assert.Equal(["ses_c"], snapshot.ReloadUnchecked, StringComparer.Ordinal);
        Assert.Empty(snapshot.ReloadInactive);
        Assert.Null(snapshot.Note);
    }

    [Fact]
    public async Task Without_the_v2_home_every_live_orchestrator_is_not_checked_and_no_plugin_list_is_readAsync()
    {
        using FakeStatusServer server = new();
        server.Sessions.AddRange([Orchestrator("ses_a"), Orchestrator("ses_c", Other)]);
        server.Answer(OrchestratorReads.PluginsPath(Work), StatusMergeTests.ReloadActive(Work));
        server.Answer(OrchestratorReads.PluginsPath(Other), StatusMergeTests.ReloadActive(Other));

        ServerSnapshot snapshot = await ReadAsync(server, home: null);

        Assert.DoesNotContain(server.Asked, a => a.StartsWith("/api/plugin", StringComparison.Ordinal));
        Assert.Equal(["ses_a", "ses_c"], snapshot.ReloadUnchecked.Order(StringComparer.Ordinal), StringComparer.Ordinal);
        Assert.Empty(snapshot.ReloadInactive);
        Assert.Null(snapshot.Note);
    }

    [Fact]
    public async Task Only_live_orchestrators_whose_check_did_not_run_are_not_checked_one_without_a_directory_includedAsync()
    {
        using FakeStatusServer server = new();
        JsonObject noDir = Orchestrator("ses_nodir");
        _ = noDir.Remove("location");
        server.Sessions.AddRange([
            Orchestrator("ses_a"),
            noDir,
            Orchestrator("ses_arch", Other, archived: true),
            FakeStatusServer.Session("ses_w", FakeStatusServer.Meta("repo", run: "20261203-000000-w"), directory: Other),
        ]);
        server.Answer(OrchestratorReads.PluginsPath(Work), StatusMergeTests.ReloadActive(Work));

        ServerSnapshot snapshot = await ReadAsync(server);

        // ses_a was checked and the plugin is active: in neither set; the archived orchestrator and the worker are never
        // in either; the orchestrator without a directory could not be checked.
        Assert.Equal(["ses_nodir"], snapshot.ReloadUnchecked, StringComparer.Ordinal);
        Assert.Empty(snapshot.ReloadInactive);
        Assert.Equal(1, Count(server, OrchestratorReads.PluginsPath(Work)));
        Assert.Equal(0, Count(server, OrchestratorReads.PluginsPath(Other)));
    }

    public static TheoryData<string, string?> PinnedPaths { get; } = new()
    {
        { "/v2/plugins/lean-worker-reload", null },
        { "/v2/plugins/lean-worker-reload/index.ts", null },
        { "/elsewhere/lean-worker-reload", "lean-worker-reload is not listed active" },
        { "/v2/plugins/x/lean-worker-reload", "lean-worker-reload is not listed active" },
        { "/v2/plugins/lean-worker-reloadX", "lean-worker-reload is not listed active" },
        { "/v2/pluginsX/lean-worker-reload", "lean-worker-reload is not listed active" },
        { "/v1/plugins/lean-worker-reload", "lean-worker-reload is not listed active" },
    };

    [Theory]
    [MemberData(nameof(PinnedPaths))]
    public void The_reload_plugin_check_accepts_only_its_pinned_folder_in_the_v2_home_or_below_it(string path, string? problem)
    {
        Assert.Equal(problem, OrchestratorReads.ReloadProblem(PluginAt(path), Work, Home));
        // The state must be active wherever the folder is.
        Assert.Equal("lean-worker-reload is not listed active", OrchestratorReads.ReloadProblem(PluginAt(path, "loading"), Work, Home));
    }

    [Fact]
    public void The_reload_plugin_check_needs_the_v2_home_an_answer_for_its_location_and_a_data_array()
    {
        Assert.Equal("/v2/plugins/lean-worker-reload", OrchestratorReads.PinnedReloadFolder(Home));
        Assert.Equal("/v2/plugins/lean-worker-reload", OrchestratorReads.PinnedReloadFolder(Home + "/"));
        Assert.Null(OrchestratorReads.ReloadProblem(StatusMergeTests.ReloadActive(Work), Work, Home));
        Assert.Null(OrchestratorReads.ReloadProblem(StatusMergeTests.ReloadActive(Work + "/"), Work, Home));
        Assert.Equal("lean-worker-reload is not listed active", OrchestratorReads.ReloadProblem(StatusMergeTests.ReloadActive(Work, "loading"), Work, Home));
        Assert.Equal("the plugin list did not answer for this location", OrchestratorReads.ReloadProblem(StatusMergeTests.ReloadActive(Other), Work, Home));
        Assert.Equal("the plugin list has no data array", OrchestratorReads.ReloadProblem(new JsonArray(), Work, Home));
        // A null home (not known) matches nothing, not even the fixture's pinned folder.
        Assert.NotNull(OrchestratorReads.ReloadProblem(StatusMergeTests.ReloadActive(Work), Work, home: null));
        Assert.NotNull(OrchestratorReads.ReloadProblem(StatusMergeTests.ReloadActive(Work), Work));
        Assert.NotNull(OrchestratorReads.ReloadProblem(StatusMergeTests.ReloadActive(Work), Work, "/other-home"));
    }
}
