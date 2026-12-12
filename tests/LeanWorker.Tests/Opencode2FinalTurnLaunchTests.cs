using System.Net;
using System.Runtime.CompilerServices;
using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// P3-08 through a whole v2 launch (RunAsyncGolden's in-process run, <see cref="FakeV2Server"/> as the server; spec W2,
/// W3, W6): a run that reaches the budget is locked (metadata, then permissions), steered once, ends
/// <c>budget-exceeded</c> (exit 1) and its report is the worker's own <c>report.md</c>; a refused permission request
/// makes a <c>success</c> <c>permission-denied</c> (exit 1), and the cap wins over it (W6 order); a clean gate and a
/// report naming the refusal give the success back, one that misses it does not; a worker's <c>report.md</c> the
/// bounded no-link read refuses (a link, a file over 1 MiB) is noted and not used, and the launcher's own report.md
/// does not write through the link.
/// </summary>
[Collection("launcher-process-state")]
[UnsupportedOSPlatform("windows")]
public sealed class Opencode2FinalTurnLaunchTests : IDisposable
{
    private const string Track = "repo/oc2";
    private const string ModelId = "claude-haiku-4-5";
    private const string WorkerReport = "HANDOFF\n\nThe budget ran out; the report is all that was left to do.";

    private readonly TempDirs _dirs = new();

    public void Dispose() => _dirs.Dispose();

    /// <summary>
    /// What one session does after the client ran: its events, given the session id and its run dir.
    /// </summary>
    private delegate IAsyncEnumerable<JsonObject> Script(FakeV2Server server, string id, string runDir, CancellationToken cancellationToken);

    private sealed record Launched(string RunDir, string Id, int Code, string Stdout, JsonObject Summary, string Report, string Root);

    /// <summary>
    /// The run client: reads its prompt, touches <paramref name="marker"/> and exits.
    /// </summary>
    private void WriteClient(string home, string marker)
    {
        string script = Path.Combine(_dirs.Create("lw-oc2-client"), "opencode");
        File.WriteAllText(script, "#!/bin/sh\ncat >/dev/null\ntouch '" + marker + "'\n");
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        _ = Directory.CreateDirectory(Path.Combine(home, "bin"));
        _ = File.CreateSymbolicLink(Path.Combine(home, "bin", "opencode"), script);
    }

    /// <summary>
    /// The server answers the cap's PATCHes 204 and its steer 200, as 2.4.2 does (HX-M7-session-config).
    /// </summary>
    private static void AnswerTheLock(FakeV2Server server) =>
        server.Before = (request, _) => Task.FromResult(LockAnswer(request));

    private static HttpResponseMessage? LockAnswer(HttpRequestMessage request)
    {
        string path = request.RequestUri!.AbsolutePath;
        if (request.Method == HttpMethod.Patch && path.StartsWith("/api/session/", StringComparison.Ordinal))
        {
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }

        return request.Method == HttpMethod.Post && path.EndsWith("/synthetic", StringComparison.Ordinal)
            ? FakeV2Server.Answer(HttpStatusCode.OK, /*lang=json,strict*/ "{\"data\":{}}")
            : null;
    }

    /// <summary>
    /// The session's events: connected, then once the client ran, <paramref name="script"/>'s (the session shows busy
    /// until its script ends, then idle).
    /// </summary>
    private static async IAsyncEnumerable<JsonObject> EventsAsync(FakeV2Server server, string marker, Script script,
                                                                  [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        JsonObject session = server.Sessions[0];
        string id = session["id"]!.GetValue<string>();
        string runDir = session["metadata"]!["runDir"]!.GetValue<string>();
        session["time"]!["busy"] = 1;
        yield return V2Events.Connected();
        for (int i = 0; i < 1500 && !File.Exists(marker); i++)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(20), TimeProvider.System, cancellationToken);
        }

        await foreach (JsonObject e in script(server, id, runDir, cancellationToken))
        {
            if (e["type"]?.GetValue<string>() is "session.execution.succeeded")
            {
                session["time"]!["idle"] = 2;
            }

            yield return e;
        }

        await Task.Delay(TimeSpan.FromMinutes(2), TimeProvider.System, cancellationToken);
    }

    /// <summary>
    /// One v2 launch of <see cref="Track"/> in a worktree, with <paramref name="script"/>'s session.
    /// </summary>
    private async Task<Launched> LaunchAsync(Script script, Action<Options>? configure = null, JsonObject? profile = null,
                                             (string Name, string? Value)[]? environment = null)
    {
        (string repo, string root) = await RunHardeningOpencode2Tests.NewRepoAsync(_dirs);
        (string config, string state, string home) = RunHardeningOpencode2Tests.Opencode2Files(_dirs, RunHardeningOpencode2Tests.RuntimeJson());
        Opencode2WorkerSessionTests.WriteValidGlobalConfig(home);
        _dirs.Track(Path.Combine(Path.GetDirectoryName(repo)!, ".worktrees", Path.GetFileName(repo)));
        string marker = Path.Combine(_dirs.Create("lw-oc2-mark"), "client-ran");
        WriteClient(home, marker);
        await File.WriteAllTextAsync(Path.Combine(config, ContextLine.FileName), RunAsyncGolden.TestWindows, TestContext.Current.CancellationToken);
        if (profile is not null)
        {
            RunAsyncGolden.WriteProfile(root, "test", profile);
        }

        using FakeV2Server server = new() { Pid = Environment.ProcessId, Instructions = new(StringComparer.Ordinal) };
        AnswerTheLock(server);
        server.Events = token => EventsAsync(server, marker, script, token);
        (int code, string stdout) = await RunHardeningOpencode2Tests.LaunchAsync(root, RunHardeningOpencode2Tests.OpencodeSuccess, (config, state), o =>
        {
            o.Name = "job";
            o.Worktree = "oc2-wt";
            o.WorktreeBase = "HEAD";
            o.Opencode = "v2";
            o.OwnerTrack = Track;
            V2Fixture.Launch(o, server, home);
            configure?.Invoke(o);
        }, environment: environment ?? []);
        string runDir = RunAsyncGolden.RunDirFrom(stdout);
        _seen = [.. server.Requests];
        return new Launched(runDir, SessionMeta.SessionId(Track, Path.GetFileName(runDir)), code, stdout,
            RunAsyncGolden.Summary(runDir), await File.ReadAllTextAsync(Path.Combine(runDir, "report.md"), TestContext.Current.CancellationToken), root);
    }

    // The requests of the last launch.
    private FakeV2Server.Seen[] _seen = [];

    private static string Why(Launched run) =>
        "exit " + run.Code.ToString(System.Globalization.CultureInfo.InvariantCulture) + ", summary " + run.Summary.ToJsonString() + "\n" + run.Stdout;

    private static string[] Notes(Launched run) => RunAsyncGolden.Notes_(run.Summary);

    // ---- the scripts ----

    private static IEnumerable<JsonObject> Step(string id, string message, long input, string? text = null, string finish = "stop")
    {
        yield return V2Events.StepStarted(id, message, ModelId);
        yield return V2Events.StepEnded(id, message, input, finish);
        if (text is null)
        {
            yield break;
        }

        yield return V2Events.TextEnded(id, message, text);
    }

    private static IEnumerable<JsonObject> Refusal(string id, string call, string command)
    {
        yield return V2Events.ToolStarted(id, call, "bash");
        yield return V2Events.Of("session.tool.called", id, new JsonObject { ["id"] = call, ["name"] = "bash", ["assistantMessageID"] = "a", ["input"] = new JsonObject { ["command"] = command } });
        yield return V2Events.ToolFailed(id, call, "permission.rejected");
    }

    /// <summary>
    /// Waits (up to 30 s) until a request <paramref name="seen"/> reached the server.
    /// </summary>
    private static async Task UntilSeenAsync(FakeV2Server server, Predicate<FakeV2Server.Seen> seen, CancellationToken cancellationToken)
    {
        for (int i = 0; i < 1500; i++)
        {
            lock (server.Requests)
            {
                if (server.Requests.Exists(seen))
                {
                    return;
                }
            }

            await Task.Delay(TimeSpan.FromMilliseconds(20), TimeProvider.System, cancellationToken);
        }
    }

    private static bool IsSteer(FakeV2Server.Seen r) => r.Method is "POST" && r.PathAndQuery.EndsWith("/synthetic", StringComparison.Ordinal);

    /// <summary>
    /// The budget is reached on the first step (30 000 input tokens against $0.01); once <paramref name="until"/> was
    /// seen (the steer) the worker writes its report.md (the one write the lock allows), then a closing step and the
    /// session's success.
    /// </summary>
    private static async IAsyncEnumerable<JsonObject> CapAsync(FakeV2Server server, string id, string runDir, bool refusal, Predicate<FakeV2Server.Seen> until,
                                                               [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        yield return V2Events.Started(id);
        if (refusal)
        {
            foreach (JsonObject e in Refusal(id, "c1", "rm -rf x"))
            {
                yield return e;
            }
        }

        foreach (JsonObject e in Step(id, "msg_1", 30_000, finish: "tool-calls"))
        {
            yield return e;
        }

        await UntilSeenAsync(server, until, cancellationToken);
        await File.WriteAllTextAsync(Path.Combine(runDir, "report.md"), WorkerReport + "\n", cancellationToken);
        foreach (JsonObject e in Step(id, "msg_2", 100, "I wrote the report."))
        {
            yield return e;
        }

        yield return V2Events.Succeeded(id);
    }

    /// <summary>
    /// One refused shell call, then a step with <paramref name="text"/> and the session's success; the worker leaves
    /// <paramref name="leave"/> in its run dir first when given.
    /// </summary>
    private static async IAsyncEnumerable<JsonObject> RefusedAsync(string id, string runDir, string text, bool refusal, Action<string>? leave,
                                                                   [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await Task.Delay(TimeSpan.Zero, TimeProvider.System, cancellationToken);
        yield return V2Events.Started(id);
        if (refusal)
        {
            foreach (JsonObject e in Refusal(id, "c1", "rm -rf x"))
            {
                yield return e;
            }
        }

        leave?.Invoke(runDir);
        foreach (JsonObject e in Step(id, "msg_1", 1000, text))
        {
            yield return e;
        }

        yield return V2Events.Succeeded(id);
    }

    // ---- W2: the cap ----

    [Fact]
    public async Task W2_a_v2_run_at_the_cap_is_locked_steered_once_stopped_and_ends_budget_exceeded_with_the_workers_own_reportAsync()
    {
        Launched run = await LaunchAsync((server, id, runDir, token) => CapAsync(server, id, runDir, refusal: false, r => IsSteer(r), token), o => o.MaxBudgetUsd = 0.01m);

        Assert.True(run.Code is 1, Why(run));
        Assert.Equal(RunEnd.BudgetExceeded, run.Summary["status"]!.GetValue<string>());

        // The lock in order (metadata, permissions), one steer, then nothing more to the session but the stop.
        string session = "/api/session/" + run.Id;
        string[] calls = [.. _seen.Select(r => r.Method + " " + r.PathAndQuery)];
        int metadata = Array.FindIndex(_seen, r => r.Method is "PATCH" && r.Body!.Contains("\"metadata\"", StringComparison.Ordinal));
        int permissions = Array.FindIndex(_seen, r => r.Method is "PATCH" && r.Body!.Contains("\"permissions\"", StringComparison.Ordinal));
        int steer = Array.FindIndex(_seen, r => r.Method is "POST" && r.PathAndQuery == session + "/synthetic");
        Assert.True(metadata >= 0 && metadata < permissions && permissions < steer, string.Join('\n', calls));
        Assert.Equal(2, _seen.Count(r => r.Method is "PATCH"));
        _ = Assert.Single(_seen, r => r.PathAndQuery.EndsWith("/synthetic", StringComparison.Ordinal));
        Assert.Equal(session, _seen[metadata].PathAndQuery);
        Assert.Equal("budget", JsonNode.Parse(_seen[metadata].Body!)!["metadata"]!["blocked"]!.GetValue<string>());
        JsonObject steerBody = JsonNode.Parse(_seen[steer].Body!)!.AsObject();
        Assert.Equal(SessionMeta.BudgetSteerId(Track, Path.GetFileName(run.RunDir)), steerBody["id"]!.GetValue<string>());
        Assert.Equal("steer", steerBody["delivery"]!.GetValue<string>());

        // The report is the worker's own report.md, with the launcher's evidence block after it.
        Assert.Equal(RunAsyncGolden.ReportWithEvidence(WorkerReport, run.Summary), run.Report);
        Assert.Contains("the report is the worker's own report.md (W2)", Notes(run), StringComparer.Ordinal);
        Assert.DoesNotContain(Notes(run), n => n.Contains("final turn", StringComparison.Ordinal) && n.Contains("failed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task W2_a_lock_the_server_refuses_stops_the_run_at_once_and_names_the_failed_stepAsync()
    {
        Launched run = await LaunchAsync((server, id, runDir, token) =>
        {
            server.Before = null; // every PATCH answers 404
            return CapAsync(server, id, runDir, refusal: false, r => r.Method is "PATCH", token);
        }, o => o.MaxBudgetUsd = 0.01m);

        Assert.True(run.Code is 1, Why(run));
        Assert.Equal(RunEnd.BudgetExceeded, run.Summary["status"]!.GetValue<string>());
        Assert.Contains(Notes(run), n => n.StartsWith("the budget cap's final turn: the metadata PATCH (blocked: budget) failed, so the session was stopped at once (W2, fail closed): ", StringComparison.Ordinal));
        Assert.DoesNotContain(_seen, r => r.PathAndQuery.EndsWith("/synthetic", StringComparison.Ordinal));

        // Both PATCHes are attempted (review P3-08 m1), metadata first; the note names each failure, the first leading.
        FakeV2Server.Seen[] patches = [.. _seen.Where(r => r.Method is "PATCH")];
        Assert.Equal(2, patches.Length);
        Assert.Contains("\"metadata\"", patches[0].Body, StringComparison.Ordinal);
        Assert.Contains("\"permissions\"", patches[1].Body, StringComparison.Ordinal);
        Assert.Contains(Notes(run), n => n.StartsWith("the budget cap's final turn: the metadata PATCH (blocked: budget) failed", StringComparison.Ordinal)
                                         && n.Contains("; the budget cap's final turn: the permissions PATCH (deny all but the report write) failed, so the session was stopped at once (W2, fail closed): ", StringComparison.Ordinal));
    }

    // ---- #401: an end the launcher's own v2 status decided is never a cap death ----

    [Fact]
    public async Task A_v2_end_the_launcher_decided_is_not_classified_on_a_capped_poolAsync()
    {
        const string keyEnv = "LW_TEST_CAP_V2_KEY";
        await using QuotaServer quota = new(QuotaServer.MinimaxUsed(99, 99));
        string xdg = _dirs.Create("lw-oc2-cap-xdg");
        _ = Directory.CreateDirectory(Path.Combine(xdg, "lean-worker"));
        await File.WriteAllTextAsync(Path.Combine(xdg, "lean-worker", "prices.json"), /*lang=json,strict*/ """
            {"rates":{"USD":1},
             "providers":{"mmx":{"billing":"subscription","keyEnv":"@KEY@","quota":{"adapter":"minimax","url":"@URL@"}}},
             "models":{"mmx/m1":{"input":1,"output":1}}}
            """.Replace("@KEY@", keyEnv, StringComparison.Ordinal).Replace("@URL@", quota.Url, StringComparison.Ordinal), TestContext.Current.CancellationToken);

        // The session succeeds with text, then the plugin check after the run fails: a harness-error end shape
        // (a result that is an error) whose status the launcher itself decided.
        Launched run = await LaunchAsync((server, id, runDir, token) =>
        {
            server.Plugins = _ => [];
            return RefusedAsync(id, runDir, "DONE", refusal: false, leave: null, token);
        }, o => o.Model = "mmx/m1", environment: [("XDG_CONFIG_HOME", xdg), ("XDG_CACHE_HOME", _dirs.Create("lw-oc2-cap-cache")), (keyEnv, "k")]);

        Assert.True(run.Summary["status"]!.GetValue<string>() is "error", Why(run));
        Assert.Contains(Notes(run), n => n.StartsWith("the plugin check after the run failed", StringComparison.Ordinal));
        Assert.True(run.Summary["quota_after"] is not null, Why(run));
        Assert.False(run.Summary.ContainsKey("quota_cap"), Why(run));
        Assert.DoesNotContain("resume after reset:", run.Stdout, StringComparison.Ordinal);
    }

    // ---- W3 and the W6 order ----

    [Fact]
    public async Task W3_a_refused_permission_request_makes_a_success_permission_denied_exit_1Async()
    {
        Launched run = await LaunchAsync((_, id, runDir, token) => RefusedAsync(id, runDir, "DONE\n\n## Refused actions\n- bash rm -rf x", refusal: true, leave: null, token));

        Assert.True(run.Code is 1, Why(run));
        Assert.Equal(RunEnd.PermissionDenied, run.Summary["status"]!.GetValue<string>());
        JsonObject item = Assert.Single(run.Summary["refused"]!.AsArray())!.AsObject();
        Assert.Equal("bash", item["action"]!.GetValue<string>());
        Assert.Equal(["rm -rf x"], item["resources"]!.AsArray().Select(n => n!.GetValue<string>()), StringComparer.Ordinal);
        Assert.Contains("permission-denied", run.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain(_seen, r => r.Method is "PATCH");
    }

    [Fact]
    public async Task W6_the_cap_wins_over_a_refusal_budget_exceeded_firstAsync()
    {
        Launched run = await LaunchAsync((server, id, runDir, token) => CapAsync(server, id, runDir, refusal: true, r => IsSteer(r), token), o => o.MaxBudgetUsd = 0.01m);

        Assert.True(run.Code is 1, Why(run));
        Assert.Equal(RunEnd.BudgetExceeded, run.Summary["status"]!.GetValue<string>());
        _ = Assert.Single(run.Summary["refused"]!.AsArray());
    }

    [Fact]
    public async Task W3_without_a_refusal_the_same_run_is_a_successAsync()
    {
        Launched run = await LaunchAsync((_, id, runDir, token) => RefusedAsync(id, runDir, "DONE", refusal: false, leave: null, token));

        Assert.True(run.Code is 0, Why(run));
        Assert.Equal(RunEnd.Success, run.Summary["status"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("DONE\n\n## Refused actions\n- bash `rm -rf x`: not needed", 0, RunEnd.Success)]
    [InlineData("DONE\n\n## Refused actions\n- bash", 1, RunEnd.PermissionDenied)]
    [InlineData("DONE", 1, RunEnd.PermissionDenied)]
    public async Task W3_a_clean_gate_and_a_report_naming_the_refusal_give_the_success_back_a_report_missing_it_does_notAsync(string text, int exit, string status)
    {
        string scratch = _dirs.Create("lw-oc2-gate");
        string gate = await GateLoopTests.WriteSequenceScriptAsync(scratch, (0, 0));

        Launched run = await LaunchAsync((_, id, runDir, token) => RefusedAsync(id, runDir, text, refusal: true, leave: null, token), profile: GateLoopTests.GateProfile(gate));

        Assert.True(run.Code == exit, Why(run));
        Assert.Equal(status, run.Summary["status"]!.GetValue<string>());
        Assert.Equal(GateChain.Clean, run.Summary["gate"]?["decision"]?.GetValue<string>());

        // A clean final round does not continue the chain (review P3-08r2 finding 2), whatever its status.
        Assert.False(run.Summary["gate"]!["continues"]!.GetValue<bool>());

        // The clean line names a round that did not end success, so it does not read as an all-clear (finding 3);
        // the success's line is the plain clean one.
        const string Clean = "gate:     clean after 1 round(s), findings 0";
        Assert.Equal([status is RunEnd.Success ? Clean : Clean + "; round permission-denied"], GateLegacyGoldenTests.GateLines(run.Stdout));
    }

    /// <summary>
    /// Review P3-08 M1: round 1 refused a permission request and its gate found something (continue). The round ends
    /// permission-denied, so the chain ends there: no round 2 (whose clean gate could hide the refusal), exit 1, the live
    /// status's end without <c>continue</c> and the gate line saying why.
    /// </summary>
    [Fact]
    public async Task M1_a_permission_denied_round_with_a_continue_gate_ends_the_chainAsync()
    {
        string scratch = _dirs.Create("lw-oc2-gate");
        string gate = await GateLoopTests.WriteSequenceScriptAsync(scratch, (1, 3), (0, 0));

        Launched run = await LaunchAsync((_, id, runDir, token) => RefusedAsync(id, runDir, "DONE", refusal: true, leave: null, token), profile: GateLoopTests.GateProfile(gate));

        Assert.True(run.Code is 1, Why(run));
        Assert.Equal(RunEnd.PermissionDenied, run.Summary["status"]!.GetValue<string>());
        Assert.Equal(GateChain.Continue, run.Summary["gate"]?["decision"]?.GetValue<string>());

        // The decision stays "continue", but the chain does not go on (review P3-08r2 finding 2): continues is false in
        // summary.json and in the ledger's last row.
        Assert.False(run.Summary["gate"]!["continues"]!.GetValue<bool>());
        JsonObject row = JsonNode.Parse((await File.ReadAllLinesAsync(Path.Combine(run.Root, "runs.jsonl"), TestContext.Current.CancellationToken))[^1])!.AsObject();
        Assert.Equal(GateChain.Continue, row["gate"]?["decision"]?.GetValue<string>());
        Assert.False(row["gate"]!["continues"]!.GetValue<bool>());

        _ = Assert.Single(Directory.GetDirectories(Path.GetDirectoryName(run.RunDir)!));
        Assert.Equal("1", (await File.ReadAllTextAsync(Path.Combine(scratch, "n"), TestContext.Current.CancellationToken)).Trim());
        Assert.Contains("gate:     round 1, 3 finding(s); chain ended: round permission-denied", run.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain("starting round 2", run.Stdout, StringComparison.Ordinal);

        JsonObject status = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(run.RunDir, RunStatus.FileName), TestContext.Current.CancellationToken))!.AsObject();
        JsonObject end = status["end"]!.AsObject();
        Assert.Equal(RunEnd.PermissionDenied, end["status"]?.GetValue<string>());
        Assert.Equal(1, end["exit_code"]?.GetValue<int>());
        Assert.False(end.ContainsKey("gate"), status.ToJsonString());
    }

    /// <summary>
    /// Review P3-08r2 coverage note: the M1 round in its worktree (named explicitly here, not only through
    /// <see cref="LaunchAsync"/>'s default). The chain ends, so the worktree is not kept for it (<c>KeepForChain</c>,
    /// action kept, reason chain): it goes through the normal finish, and a worker that changed nothing leaves an
    /// empty worktree that is removed.
    /// </summary>
    [Fact]
    public async Task M1_a_permission_denied_round_with_a_continue_gate_does_not_keep_its_worktree_for_the_chainAsync()
    {
        string scratch = _dirs.Create("lw-oc2-gate");
        string gate = await GateLoopTests.WriteSequenceScriptAsync(scratch, (1, 3), (0, 0));

        Launched run = await LaunchAsync((_, id, runDir, token) => RefusedAsync(id, runDir, "DONE", refusal: true, leave: null, token),
            o => o.Worktree = "oc2-m1-wt", profile: GateLoopTests.GateProfile(gate));

        Assert.True(run.Code is 1, Why(run));
        Assert.Equal(RunEnd.PermissionDenied, run.Summary["status"]!.GetValue<string>());
        Assert.Equal(GateChain.Continue, run.Summary["gate"]?["decision"]?.GetValue<string>());
        Assert.False(run.Summary["gate"]!["continues"]!.GetValue<bool>());

        JsonObject worktree = run.Summary["worktree"]!.AsObject();
        Assert.Equal("removed", worktree["action"]?.GetValue<string>());
        Assert.Equal("empty", worktree["reason"]?.GetValue<string>());
        Assert.False(Directory.Exists(worktree["path"]!.GetValue<string>()), worktree.ToJsonString());
        _ = Assert.Single(Directory.GetDirectories(Path.GetDirectoryName(run.RunDir)!));
    }

    // ---- #248, #249, #251 through a launch ----

    private static string StatusLine(Launched run) =>
        Assert.Single(run.Stdout.Split('\n'), l => l.StartsWith("status:   ", StringComparison.Ordinal));

    private static bool IsMessageRead(FakeV2Server.Seen r) =>
        r.Method is "GET" && r.PathAndQuery.Contains("/message", StringComparison.Ordinal);

    private static bool IsActiveRead(HttpRequestMessage request) =>
        request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath is "/api/session/active";

    /// <summary>
    /// M2 (#249): <c>GET /api/session/active</c> answers no session active (idle at the re-read), set explicitly.
    /// </summary>
    private static HttpResponseMessage? IdleAnswer(HttpRequestMessage request) =>
        IsActiveRead(request) ? FakeV2Server.Answer(HttpStatusCode.OK, /*lang=json,strict*/ "{\"data\":{}}") : null;

    /// <summary>
    /// A finished root assistant message of the re-read, priced as <see cref="ModelId"/>.
    /// </summary>
    private static JsonObject Message(string id, long input)
    {
        JsonObject message = V2Events.Message(id, input);
        message["model"] = new JsonObject { ["id"] = ModelId, ["providerID"] = "anthropic" };
        return message;
    }

    /// <summary>
    /// As <see cref="CapAsync"/>, with <paramref name="beforeCap"/>'s events before the capping step and
    /// <paramref name="afterSteer"/>'s once the steer was seen.
    /// </summary>
    private static async IAsyncEnumerable<JsonObject> CapWithAsync(FakeV2Server server, string id, string runDir, Func<string, IEnumerable<JsonObject>> beforeCap,
                                                                   Func<string, IEnumerable<JsonObject>> afterSteer, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        yield return V2Events.Started(id);
        foreach (JsonObject e in beforeCap(id))
        {
            yield return e;
        }

        foreach (JsonObject e in Step(id, "msg_1", 30_000, finish: "tool-calls"))
        {
            yield return e;
        }

        await UntilSeenAsync(server, r => IsSteer(r), cancellationToken);
        foreach (JsonObject e in afterSteer(id))
        {
            yield return e;
        }

        await File.WriteAllTextAsync(Path.Combine(runDir, "report.md"), WorkerReport + "\n", cancellationToken);
        foreach (JsonObject e in Step(id, "msg_2", 100, "I wrote the report."))
        {
            yield return e;
        }

        yield return V2Events.Succeeded(id);
    }

    /// <summary>
    /// A call to <paramref name="tool"/> with <paramref name="command"/> failing "No tool named" (HX-M7 a/b).
    /// </summary>
    private static IEnumerable<JsonObject> NoTool(string id, string call, string tool, string command)
    {
        yield return V2Events.ToolStarted(id, call, tool);
        yield return V2Events.Of("session.tool.called", id, new JsonObject { ["id"] = call, ["name"] = tool, ["assistantMessageID"] = "a", ["input"] = new JsonObject { ["command"] = command } });
        yield return V2Events.Of("session.tool.failed", id, new JsonObject
        {
            ["id"] = call,
            ["assistantMessageID"] = "a",
            ["error"] = new JsonObject { ["type"] = "tool.execution", ["message"] = "No tool named \"" + tool + "\" is currently available. Available tools: write." },
        });
    }

    [Fact]
    public async Task W3_the_status_line_of_a_permission_denied_run_shows_the_launchers_exit_1_not_the_workersAsync()
    {
        // #248 (2): the worker exits 0; W3 makes the round permission-denied and the launcher exits 1.
        Launched run = await LaunchAsync((_, id, runDir, token) => RefusedAsync(id, runDir, "DONE", refusal: true, leave: null, token));

        Assert.True(run.Code is 1, Why(run));
        Assert.Equal(RunEnd.PermissionDenied, run.Summary["status"]!.GetValue<string>());
        string line = StatusLine(run);
        Assert.StartsWith("status:   permission-denied  (subtype=", line, StringComparison.Ordinal);
        Assert.EndsWith(", exit=1)", line, StringComparison.Ordinal);
    }

    [Fact]
    public async Task W2_a_turn_the_steer_started_that_the_follower_never_saw_is_metered_once_after_the_stopAsync()
    {
        // #249: the session's messages hold msg_1 and msg_2 (metered from the events) and msg_3, which no event carried.
        JsonObject answer = new() { ["data"] = new JsonArray(Message("msg_1", 30_000), Message("msg_2", 100), Message("msg_3", 50_000)) };
        Launched run = await LaunchAsync((server, id, runDir, token) =>
        {
            server.Before = (request, _) => Task.FromResult(LockAnswer(request) ?? IdleAnswer(request)
                ?? (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.EndsWith("/message", StringComparison.Ordinal)
                    ? FakeV2Server.Answer(HttpStatusCode.OK, answer.ToJsonString())
                    : null));
            return CapAsync(server, id, runDir, refusal: false, r => IsSteer(r), token);
        }, o => o.MaxBudgetUsd = 0.01m);

        Assert.True(run.Code is 1, Why(run));
        Assert.Equal(RunEnd.BudgetExceeded, run.Summary["status"]!.GetValue<string>());
        _ = Assert.Single(_seen, r => IsMessageRead(r));
        Assert.True(Array.FindIndex(_seen, r => IsMessageRead(r)) > Array.FindIndex(_seen, r => IsSteer(r)), "the re-read came before the steer");
        Assert.Equal(3, run.Summary["api_calls"]!.GetValue<int>());
        Assert.DoesNotContain(Notes(run), n => n.Contains("could not be re-read", StringComparison.Ordinal) || n.Contains("no valid tokens", StringComparison.Ordinal));
    }

    [Fact]
    public async Task W2_a_failed_re_read_after_the_stop_is_a_note_and_the_run_still_endsAsync()
    {
        // #249: the server answers the re-read 404 (no Before route for it); the session is idle at the re-read.
        Launched run = await LaunchAsync((server, id, runDir, token) =>
        {
            server.Before = (request, _) => Task.FromResult(LockAnswer(request) ?? IdleAnswer(request));
            return CapAsync(server, id, runDir, refusal: false, r => IsSteer(r), token);
        }, o => o.MaxBudgetUsd = 0.01m);

        Assert.True(run.Code is 1, Why(run));
        Assert.Equal(RunEnd.BudgetExceeded, run.Summary["status"]!.GetValue<string>());
        _ = Assert.Single(_seen, r => IsMessageRead(r));
        Assert.Equal(2, run.Summary["api_calls"]!.GetValue<int>());
        Assert.Contains(Notes(run), n => n.StartsWith("the budget cap's final turn: the session's messages could not be re-read after the stop", StringComparison.Ordinal));
    }

    [Fact]
    public async Task W2_a_state_read_that_fails_after_the_stop_is_still_running_in_the_notes_and_nothing_is_readAsync()
    {
        // M2 (#249) with #339: the stop began with the session's end already in hand, so it does not trust it; it
        // confirms, its own state read fails (the 500), and the run's StillRunning is the stop's line — the re-read
        // (still running too) adds none of its own, and no message is read.
        Launched run = await LaunchAsync((server, id, runDir, token) =>
        {
            server.Before = (request, _) => Task.FromResult(LockAnswer(request)
                ?? (IsActiveRead(request) ? FakeV2Server.Answer(HttpStatusCode.InternalServerError, "{}") : null));
            return CapAsync(server, id, runDir, refusal: false, r => IsSteer(r), token);
        }, o => o.MaxBudgetUsd = 0.01m);

        Assert.True(run.Code is not 0, Why(run));
        Assert.NotEqual(RunEnd.Success, run.Summary["status"]!.GetValue<string>(), StringComparer.Ordinal);
        Assert.Contains(_seen, r => r.Method is "GET" && r.PathAndQuery.StartsWith("/api/session/active", StringComparison.Ordinal));
        Assert.DoesNotContain(_seen, r => IsMessageRead(r));
        string note = Assert.Single(Notes(run), n => n.Contains("was still running after the stop", StringComparison.Ordinal));
        // The line's author is the scheduling of the stop's start against the session's end and the cap's stop
        // request: a stop that began with the end already recorded confirms and reads the 500 itself (#339, fail
        // closed — either as the meter stop or as the end-driven stop of the final turn); a stop that saw the end
        // arrive fresh leaves the 500 to the re-read (#249, M2). Either way one line, and no message is read.
        string[] starts =
        [
            $"the opencode 2 session {run.Id} was still running after the stop (budget or no-usage; interrupt): its state could not be read: ",
            $"the opencode 2 session {run.Id} was still running after the stop (the budget cap's final turn ended; interrupt): its state could not be read: ",
            $"the opencode 2 session {run.Id} was still running after the stop (the budget cap's final turn, before the re-read): its state could not be read: ",
        ];
        Assert.Contains(starts, s => note.StartsWith(s, StringComparison.Ordinal));
        Assert.Contains("the opencode 2 server answered GET /api/session/active with HTTP 500", note, StringComparison.Ordinal);
    }

    // ---- #339 through a launch: V2Client hands the stop the follower's end as its mark ----

    private const string StaleEndLine = "the session's end was already recorded before the stop began; the stop confirms instead of trusting it";

    private static bool IsInterruptRequest(HttpRequestMessage request) =>
        request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith("/interrupt", StringComparison.Ordinal);

    private static string LauncherLog(Launched run) =>
        File.ReadAllText(Path.Combine(run.RunDir, "stderr.txt.launcher"));

    [Fact]
    public async Task N339_a_capped_run_whose_session_ended_before_its_stop_confirms_and_a_turn_still_running_is_still_running_not_endedAsync()
    {
        // The steered turn starts after the end the follower recorded: the session reads active at the stop's confirm.
        // It goes idle only once the after-stop re-read interrupted it (the third interrupt).
        int interrupts = 0;
        string? id = null;
        ScaledClock clock = new();
        Launched run = await LaunchAsync((server, sessionId, runDir, token) =>
        {
            id = sessionId;
            server.Before = (request, _) =>
            {
                if (IsInterruptRequest(request))
                {
                    interrupts = Interlocked.Increment(ref interrupts);
                }

                return Task.FromResult(LockAnswer(request)
                    ?? (IsActiveRead(request) && Volatile.Read(ref interrupts) < 3
                        ? FakeV2Server.Answer(HttpStatusCode.OK, "{\"data\":{\"" + sessionId + "\":{}}}")
                        : null));
            };
            return CapAsync(server, sessionId, runDir, refusal: false, r => IsSteer(r), token);
        }, o =>
        {
            o.MaxBudgetUsd = 0.01m;
            o.StopClock = clock;
        });

        string log = LauncherLog(run);
        Assert.True(run.Code is not 0, Why(run));
        Assert.NotEqual(RunEnd.Success, run.Summary["status"]!.GetValue<string>(), StringComparer.Ordinal);

        // The stop did not take the end it began with: it logged so, interrupted again, and never said the session ended.
        // (The stop's reason is the end-driven one or the meter's, whichever asked first: the writer's own hedge, see W2_a_state_read_that_fails.)
        Assert.Matches("stop \\((the budget cap's final turn ended|budget or no-usage)\\): POST /api/session/" + id + "/interrupt", log);
        Assert.Contains(StaleEndLine, log, StringComparison.Ordinal);
        Assert.Contains("POST /api/session/" + id + "/interrupt again", log, StringComparison.Ordinal);
        Assert.DoesNotContain("session ended after the interrupt", log, StringComparison.Ordinal);
        Assert.DoesNotContain("session ended after the second interrupt", log, StringComparison.Ordinal);
        Assert.DoesNotContain("no end within", log, StringComparison.Ordinal);

        // V2Client.cs's StillRunning branch: the stop's line is the run's one note and the status shows it.
        string note = Assert.Single(Notes(run), n => n.Contains("was still running after the stop", StringComparison.Ordinal));
        Assert.Matches($"^the opencode 2 session {id} was still running after the stop \\((the budget cap's final turn ended|budget or no-usage); interrupt\\): it is active$", note);
        Assert.Contains(note, log, StringComparison.Ordinal);

        // The late-running meter path adds no second line (the stop's wins) and, the session going idle, still re-reads.
        Assert.DoesNotContain("was still running after the stop (the budget cap's final turn, before the re-read)", log, StringComparison.Ordinal);
        Assert.Contains("the session is still active after the stop; interrupting it again before the re-read", log, StringComparison.Ordinal);
        Assert.True(Volatile.Read(ref interrupts) >= 3, "interrupts: " + Volatile.Read(ref interrupts).ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task N339_a_capped_run_whose_session_ended_before_its_stop_and_stays_idle_confirms_and_is_not_still_runningAsync()
    {
        // The honest case of the same path (the common capped completion): the stop confirms, the session is idle all the
        // way, so nothing is still running; the verdict is the cap's, as before the fix.
        int interrupts = 0;
        ScaledClock clock = new();
        Launched run = await LaunchAsync((server, id, runDir, token) =>
        {
            server.Before = (request, _) =>
            {
                if (IsInterruptRequest(request))
                {
                    interrupts = Interlocked.Increment(ref interrupts);
                }

                return Task.FromResult(LockAnswer(request) ?? IdleAnswer(request));
            };
            return CapAsync(server, id, runDir, refusal: false, r => IsSteer(r), token);
        }, o =>
        {
            o.MaxBudgetUsd = 0.01m;
            o.StopClock = clock;
        });

        string log = LauncherLog(run);
        Assert.True(run.Code is 1, Why(run));
        Assert.Equal(RunEnd.BudgetExceeded, run.Summary["status"]!.GetValue<string>());
        Assert.Contains(StaleEndLine, log, StringComparison.Ordinal);
        Assert.Contains("the session is not running any more", log, StringComparison.Ordinal);
        Assert.DoesNotContain("was still running after the stop", log, StringComparison.Ordinal);
        Assert.DoesNotContain(Notes(run), n => n.Contains("was still running after the stop", StringComparison.Ordinal));

        // The stop's two interrupts (the first, then the confirm's); the re-read found the session idle at once.
        Assert.True(Volatile.Read(ref interrupts) >= 2, "interrupts: " + Volatile.Read(ref interrupts).ToString(System.Globalization.CultureInfo.InvariantCulture));
        _ = Assert.Single(_seen, r => IsMessageRead(r));
    }

    [Fact]
    public async Task Without_a_steer_the_session_is_not_re_read_after_the_stopAsync()
    {
        // #249: no cap, no steer, no re-read.
        Launched run = await LaunchAsync((_, id, runDir, token) => RefusedAsync(id, runDir, "DONE", refusal: false, leave: null, token));

        Assert.True(run.Code is 0, Why(run));
        Assert.DoesNotContain(_seen, r => IsSteer(r));
        Assert.DoesNotContain(_seen, r => IsMessageRead(r));
    }

    [Fact]
    public async Task W2_a_no_tool_named_failure_after_the_lock_is_a_refusal_in_the_result_block_and_summary_one_before_it_is_notAsync()
    {
        // #251: webfetch fails "No tool named" before the cap (the floor's: not counted); bash fails so after the lock.
        Launched run = await LaunchAsync((server, id, runDir, token) => CapWithAsync(server, id, runDir,
            sid => NoTool(sid, "c0", "webfetch", "https://example.com"),
            sid => NoTool(sid, "c9", "bash", "ls -la"), token), o => o.MaxBudgetUsd = 0.01m);

        Assert.True(run.Code is 1, Why(run));
        Assert.Equal(RunEnd.BudgetExceeded, run.Summary["status"]!.GetValue<string>());
        JsonObject item = Assert.Single(run.Summary["refused"]!.AsArray())!.AsObject();
        Assert.Equal("bash", item["action"]!.GetValue<string>());
        Assert.Equal(["ls -la"], item["resources"]!.AsArray().Select(n => n!.GetValue<string>()), StringComparer.Ordinal);
        Assert.Equal(1, item["count"]!.GetValue<int>());
        Assert.Contains("\nrefused:  bash ls -la\n", run.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain("webfetch", run.Stdout, StringComparison.Ordinal);
    }

    // ---- the worker's own report.md, read bounded and without a link ----

    [Fact]
    public async Task A_worker_report_md_that_is_a_link_is_noted_not_used_and_not_written_throughAsync()
    {
        string outside = Path.Combine(_dirs.Create("lw-oc2-outside"), "target.md");
        await File.WriteAllTextAsync(outside, "SECRET TARGET\n", TestContext.Current.CancellationToken);

        Launched run = await LaunchAsync((_, id, runDir, token) => RefusedAsync(id, runDir, "DONE", refusal: false,
            leave: dir => File.CreateSymbolicLink(Path.Combine(dir, "report.md"), outside), token));

        Assert.Equal("SECRET TARGET\n", await File.ReadAllTextAsync(outside, TestContext.Current.CancellationToken));
        Assert.Contains(Notes(run), n => n.StartsWith("the worker's report.md ", StringComparison.Ordinal) && n.EndsWith("; it is not used (W2)", StringComparison.Ordinal));
        Assert.Equal(RunAsyncGolden.ReportWithEvidence("DONE", run.Summary), run.Report);
        Assert.False(new FileInfo(Path.Combine(run.RunDir, "report.md")).Attributes.HasFlag(FileAttributes.ReparsePoint), "report.md is still a link");
    }

    [Fact]
    public async Task A_worker_report_md_over_the_size_limit_is_noted_and_not_usedAsync()
    {
        Launched run = await LaunchAsync((_, id, runDir, token) => RefusedAsync(id, runDir, "DONE", refusal: false,
            leave: dir => File.WriteAllText(Path.Combine(dir, "report.md"), new string('x', (1024 * 1024) + 1)), token));

        Assert.Contains(Notes(run), n => n.StartsWith("the worker's report.md ", StringComparison.Ordinal) && n.EndsWith("; it is not used (W2)", StringComparison.Ordinal));
        Assert.Equal(RunAsyncGolden.ReportWithEvidence("DONE", run.Summary), run.Report);
    }

    [Fact]
    public async Task A_worker_report_md_in_bounds_is_the_reportAsync()
    {
        Launched run = await LaunchAsync((_, id, runDir, token) => RefusedAsync(id, runDir, "DONE", refusal: false,
            leave: dir => File.WriteAllText(Path.Combine(dir, "report.md"), (char)0xFEFF + "  " + WorkerReport + "\n\n"), token));

        Assert.True(run.Code is 0, Why(run));
        Assert.Contains("the report is the worker's own report.md (W2)", Notes(run), StringComparer.Ordinal);
        Assert.Equal(RunAsyncGolden.ReportWithEvidence(WorkerReport, run.Summary), run.Report);
    }
}
