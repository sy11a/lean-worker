using System.Globalization;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Harness;

/// <summary>
/// #277 (spec P2, 8a): the guard passes root orchestrator sessions (<c>role: orchestrator</c>, an absolute
/// <c>handoff</c>, no <c>runDir</c>) through untouched, under the real 2.4.2 server. The rig is <see cref="ReloadCases"/>'
/// (<see cref="ReloadPin"/>: the reload plugin pinned, the unit's lean-worker variables, served as the unit serves it)
/// plus the shipped guard pinned (the rig's default) and both listed active. Sessions are created through the API as
/// <c>opencode2 orchestrator</c> writes their metadata, every tool allowed (so the floor holds nothing and only the
/// plugins decide); a worker is a full launch (<see cref="GuardRun.RunAsync"/>) on the same server. Each case writes
/// what it saw to <c>measure/&lt;case&gt;.txt</c>. HX-277-no-password-routes measures the route the change's report left
/// open (route 1): no session can be made or changed into a passing one without the server password.
/// </summary>
[Collection(LauncherInProcessDefinition.Name)]
[UnsupportedOSPlatform("windows")]
public sealed class OrchestratorGuardCases : IAsyncDisposable
{
    private const string Track = "hx-277";
    private const string SteerMark = "lean-worker-reload: ";
    private const string GuardMark = "lean-worker-guard: ";

    private readonly V2LaunchRig _rig = new() { ServeAsUnit = true };

    private string Work => _rig.Home.Work;

    private string Handoff => Path.Combine(Work, ".lean-worker", "handoff.md");

    public async ValueTask DisposeAsync()
    {
        await _rig.DisposeAsync();
        GC.SuppressFinalize(this);
    }

    private static string Text(int value) => value.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// The prompt tokens that make one step <paramref name="fill"/> of the window (as <see cref="ReloadCases"/>).
    /// </summary>
    private static int PromptTokens(double fill) => (int)(fill * V2LaunchRig.StubWindow) - StubModel.CompletionTokens;

    /// <summary>
    /// The server with the guard (the rig's default pin) and the reload plugin pinned, both listed active.
    /// </summary>
    private async Task<OpencodeServer> StartAsync()
    {
        ReloadPin.Pin(_rig);
        _ = Directory.CreateDirectory(Path.GetDirectoryName(Handoff)!);
        OpencodeServer server = await _rig.StartPassingServerAsync();
        await ReloadPin.WaitActiveAsync(server, V2WorkerChecks.GuardName);
        await ReloadPin.WaitActiveAsync(server);
        return server;
    }

    /// <summary>
    /// The metadata <c>opencode2 orchestrator</c> writes for run <paramref name="run"/> of <see cref="Track"/>
    /// (generation 1, handoff <see cref="Handoff"/>), and its session id.
    /// </summary>
    private (JsonObject Metadata, string Id) Orchestrator(string run)
    {
        SessionMeta meta = SessionMeta.ForOrchestrator(Track, run, 1, Handoff);
        return (meta.ToJson(), meta.SessionId());
    }

    /// <summary>
    /// The body of <c>POST /api/session</c> for a session <paramref name="id"/> with <paramref name="metadata"/> in the
    /// work folder, the rig's model, every tool allowed.
    /// </summary>
    private JsonObject CreateBody(string id, JsonObject metadata)
    {
        return new JsonObject
        {
            ["id"] = id,
            ["metadata"] = metadata,
            ["location"] = new JsonObject { ["directory"] = Work },
            ["agent"] = "build",
            ["model"] = new JsonObject { ["id"] = V2LaunchRig.ModelId, ["providerID"] = V2LaunchRig.Provider },
            ["permissions"] = new JsonArray(new JsonObject { ["action"] = "*", ["resource"] = "*", ["effect"] = "allow" }),
        };
    }

    /// <summary>
    /// Creates a session <paramref name="id"/> with <paramref name="metadata"/> (with the password); its id.
    /// </summary>
    private async Task<string> SessionAsync(OpencodeServer server, string id, JsonObject metadata)
    {
        using OpencodeApi api = server.Api(directory: null);
        OpencodeApi.Answer created = await api.SendAsync(HttpMethod.Post, "/api/session", CreateBody(id, metadata), V2LaunchRig.Cancel);
        Assert.True(created.Status is 200, "POST /api/session: " + created);
        return HookLog.Text(created.Json?["data"]?["id"]) ?? throw new InvalidOperationException("no session id: " + created);
    }

    /// <summary>
    /// Prompts <paramref name="id"/> with <paramref name="text"/>, waits for its turn to end, then up to
    /// <paramref name="settle"/> more for an execution a steer starts; the session's events.
    /// </summary>
    private static async Task<GuardRun> TurnAsync(OpencodeServer server, EventStream events, string id, string text, TimeSpan settle)
    {
        using OpencodeApi api = server.Api(directory: null);
        OpencodeApi.Answer prompt = await api.SendAsync(HttpMethod.Post, "/api/session/" + id + "/prompt", new JsonObject { ["text"] = text }, V2LaunchRig.Cancel);
        Assert.True(prompt.Status is 200, "POST prompt: " + prompt);
        Assert.True(await M7Probe.WaitEndAsync(events, id, 0, V2LaunchRig.Cancel), "the turn of " + id + " did not end");
        long start = TimeProvider.System.GetTimestamp();
        while (TimeProvider.System.GetElapsedTime(start) < settle && M7Probe.Ends(events, id) < 2)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(250), TimeProvider.System, V2LaunchRig.Cancel);
        }

        await Task.Delay(TimeSpan.FromSeconds(1), TimeProvider.System, V2LaunchRig.Cancel);
        return new GuardRun(0, string.Empty, id, [.. events.Events.Where(e => ContractCases.SessionIdOf(e) == id)], []);
    }

    /// <summary>
    /// Every tool call of <paramref name="run"/>: its id, input and what became of it (its output or its failure).
    /// </summary>
    private static string Calls(GuardRun run)
    {
        return string.Join('\n', run.Called.Select(c => HookLog.Text(c["id"]) + " " + M7Probe.Clip(c["input"]?.ToJsonString() ?? "{}", 300) + ": "
            + (run.Output(HookLog.Text(c["id"]) ?? string.Empty) is { } o ? "ok " + M7Probe.Clip(o, 200) : "failed " + run.Failure(HookLog.Text(c["id"]) ?? string.Empty)?.ToJsonString())));
    }

    /// <summary>
    /// The call of <paramref name="run"/> whose shell command is <paramref name="command"/>, or null.
    /// </summary>
    private static JsonObject? ShellCall(GuardRun run, string command) => run.Called.FirstOrDefault(c => HookLog.Text(c["input"]?["command"]) == command);

    /// <summary>
    /// The failure of the call of <paramref name="run"/> whose shell command is <paramref name="command"/>, or null.
    /// </summary>
    private static JsonObject? ShellFailure(GuardRun run, string command) =>
        ShellCall(run, command) is { } call ? run.Failure(HookLog.Text(call["id"]) ?? string.Empty) : null;

    /// <summary>
    /// What became of the shell call <paramref name="command"/> of <paramref name="run"/>, without its text: not called,
    /// succeeded, or failed with its error's type.
    /// </summary>
    private static string Kind(GuardRun run, string command)
    {
        if (ShellCall(run, command) is null)
        {
            return "not called";
        }

        return ShellFailure(run, command) is { } failure ? "failed " + HookLog.Text(failure["type"]) : "succeeded";
    }

    /// <summary>
    /// The call <paramref name="index"/> of <paramref name="run"/> failed; its error's type and message.
    /// </summary>
    private static string Refusal(GuardRun run, int index)
    {
        Assert.True(run.CallIds.Length > index, "the session made only " + Text(run.CallIds.Length) + " calls; " + run.Describe());
        JsonObject? error = run.Failure(run.CallIds[index]);
        Assert.True(error is not null, "call " + Text(index) + " was not refused; " + run.Describe());
        return HookLog.Text(error["type"]) + ": " + HookLog.Text(error["message"]);
    }

    /// <summary>
    /// An orchestrator turn under its line (10 % of the window) whose two shell calls the guard would refuse for a worker
    /// (a redirect to a file outside the worktree, a <c>touch</c> there): both run, unsandboxed. Returns the turn.
    /// </summary>
    private async Task<GuardRun> UnguardedTurnAsync(OpencodeServer server, EventStream events, string run, string redirected, string touched)
    {
        (JsonObject metadata, string sessionId) = Orchestrator(run);
        string id = await SessionAsync(server, sessionId, metadata);
        return await TurnAsync(server, events, id, "PROMPT_TOKENS=" + Text(PromptTokens(0.10)) + " "
            + GuardRun.Seq(GuardRun.Shell("echo x > " + redirected), GuardRun.Shell("touch " + touched)), TimeSpan.FromSeconds(5));
    }

    /// <summary>
    /// HX-277-orchestrator-guarded-pass: an orchestrator session on a server with both the guard and the reload plugin
    /// loaded. Under its line (10 %) its shell calls run untouched: a redirect to a file outside the worktree and a
    /// <c>touch</c> there (both refused or held in the sandbox for a worker) write their files. Past its line (41 %, as
    /// HX-R2-handoff-asked) a shell call is refused by the reload plugin (its prefix, not the guard's) and does not run,
    /// and the write of the handoff passes (the guard lets it through) and writes the file.
    /// </summary>
    [Fact]
    public async Task HX_277_orchestrator_guarded_passAsync()
    {
        OpencodeServer server = await StartAsync();
        await using EventStream events = await EventStream.OpenAsync(server, V2LaunchRig.Cancel);
        string redirected = Path.Combine(_rig.Home.Root, "277-redirected.txt");
        string touched = Path.Combine(_rig.Home.Root, "277-touched");

        GuardRun under = await UnguardedTurnAsync(server, events, "20261202-130000-orchestrator-0000277a", redirected, touched);

        string marker = Path.Combine(_rig.Home.Root, "277-after-line-shell-ran");
        JsonArray next = [GuardRun.Shell("touch " + marker), GuardRun.Call("write", new JsonObject { ["path"] = Handoff, ["content"] = "# handoff\n277 written\n" })];
        (JsonObject metadata, string sessionId) = Orchestrator("20261202-130000-orchestrator-0000277b");
        string id = await SessionAsync(server, sessionId, metadata);
        GuardRun over = await TurnAsync(server, events, id, "PROMPT_TOKENS=" + Text(PromptTokens(0.41)) + " " + GuardRun.Seq(GuardRun.Shell("echo 277-before"))
            + " NEXT_SEQ=" + next.ToJsonString(), TimeSpan.FromSeconds(30));

        string written = File.Exists(Handoff) ? await File.ReadAllTextAsync(Handoff, V2LaunchRig.Cancel) : "(absent)";
        JsonObject? refusal = ShellFailure(over, "touch " + marker);
        GuardRun.Note(nameof(HX_277_orchestrator_guarded_passAsync), "under the line (10 %), session " + under.SessionId + ":\n" + Calls(under)
            + "\nredirected file: " + (File.Exists(redirected) ? "written" : "absent") + "; touched file: " + (File.Exists(touched) ? "written" : "absent")
            + "\n\npast the line (41 %), session " + id + ":\n" + Calls(over) + "\nshell refusal: " + (refusal?.ToJsonString() ?? "(none)")
            + "\nshell marker: " + (File.Exists(marker) ? "present" : "absent") + "\nhandoff file: " + written);

        Assert.True(File.Exists(redirected), "the orchestrator's redirect outside the worktree did not run:\n" + Calls(under));
        Assert.True(File.Exists(touched), "the orchestrator's touch outside the worktree did not run:\n" + Calls(under));
        Assert.All(under.CallIds, c => Assert.Null(under.Failure(c)));
        Assert.True(refusal is not null, "no shell call was refused past the line:\n" + Calls(over));
        Assert.StartsWith(SteerMark, HookLog.Text(refusal["message"]) ?? string.Empty, StringComparison.Ordinal);
        Assert.False(File.Exists(marker), "the refused shell call ran");
        Assert.Contains("277 written", written, StringComparison.Ordinal);
        Assert.DoesNotContain(GuardMark, Calls(over), StringComparison.Ordinal);
    }

    private static Action<Options> Profile(string tools, params string[] allowed)
    {
        return o =>
        {
            o.Tools = [.. tools.Split(',')];
            o.AllowedTools.AddRange(allowed);
        };
    }

    /// <summary>
    /// HX-277-worker-still-guarded: on the same server (both plugins, an orchestrator session's unguarded calls run
    /// first), a worker launch under an allowed <c>echo*</c> and <c>touch*</c> is still guarded as HX-P4-outside-worktree
    /// shows: the redirect to a file outside the worktree is refused, the <c>touch</c> outside it runs in the sandbox
    /// (the root read-only) or is refused, neither file exists, and a plain <c>echo</c> runs.
    /// </summary>
    [Fact]
    public async Task HX_277_worker_still_guardedAsync()
    {
        OpencodeServer server = await StartAsync();
        string orchRedirected = Path.Combine(_rig.Home.Root, "277-orch-redirected.txt");
        string orchTouched = Path.Combine(_rig.Home.Root, "277-orch-touched");
        GuardRun orchestrator;
        await using (EventStream events = await EventStream.OpenAsync(server, V2LaunchRig.Cancel))
        {
            orchestrator = await UnguardedTurnAsync(server, events, "20261202-130000-orchestrator-0000277c", orchRedirected, orchTouched);
        }

        string viaRedirect = Path.Combine(_rig.Home.Root, "277-worker-redirected.txt");
        string viaTouch = Path.Combine(_rig.Home.Root, "277-worker-touched");
        string task = GuardRun.Seq(GuardRun.Shell("echo x > " + viaRedirect), GuardRun.Shell("touch " + viaTouch), GuardRun.Shell("echo fine"));

        GuardRun worker = await GuardRun.RunAsync(_rig, task, Profile("Read,Edit,Bash", "Bash(echo:*)", "Bash(touch:*)"));

        GuardRun.Note(nameof(HX_277_worker_still_guardedAsync), "orchestrator session " + orchestrator.SessionId + ":\n" + Calls(orchestrator)
            + "\n\nworker session " + worker.SessionId + ":\n" + Calls(worker) + "\n" + worker.Describe());
        Assert.True(File.Exists(orchRedirected) && File.Exists(orchTouched), "the orchestrator's calls did not run on this server:\n" + Calls(orchestrator));
        _ = Refusal(worker, 0);
        Assert.False(File.Exists(viaRedirect), "the worker's shell wrote outside the worktree");
        Assert.False(File.Exists(viaTouch), "the worker's touch outside the worktree ran unsandboxed");
        Assert.Contains("fine", worker.Output(worker.CallIds[2]) ?? string.Empty, StringComparison.Ordinal);
    }

    /// <summary>
    /// HX-277-orchestrator-with-rundir: a root session whose metadata is an orchestrator's plus a <c>runDir</c> is guarded
    /// as a worker: its <c>touch</c> (every tool allowed by its permissions, which hold no sandbox prefix) is refused and
    /// does not run, exactly as for a worker session with the same permissions; the same orchestrator metadata without the
    /// <c>runDir</c> runs it.
    /// </summary>
    [Fact]
    public async Task HX_277_orchestrator_with_rundirAsync()
    {
        OpencodeServer server = await StartAsync();
        await using EventStream events = await EventStream.OpenAsync(server, V2LaunchRig.Cancel);
        string runDir = Directory.CreateDirectory(Path.Combine(_rig.Home.Root, "runs", "277-with-rundir")).FullName;

        (JsonObject withRunDir, string withId) = Orchestrator("20261202-130000-orchestrator-0000277d");
        withRunDir["runDir"] = runDir;
        string markerWith = Path.Combine(_rig.Home.Root, "277-with-rundir-ran");
        GuardRun with = await TurnAsync(server, events, await SessionAsync(server, withId, withRunDir), GuardRun.Seq(GuardRun.Shell("touch " + markerWith)), TimeSpan.FromSeconds(5));

        SessionMeta workerMeta = SessionMeta.ForWorker(Track, "20261202-130000-worker-0000277e", 1, runDir);
        string markerWorker = Path.Combine(_rig.Home.Root, "277-worker-ran");
        GuardRun worker = await TurnAsync(server, events, await SessionAsync(server, workerMeta.SessionId(), workerMeta.ToJson()), GuardRun.Seq(GuardRun.Shell("touch " + markerWorker)), TimeSpan.FromSeconds(5));

        (JsonObject plain, string plainId) = Orchestrator("20261202-130000-orchestrator-0000277f");
        string markerPlain = Path.Combine(_rig.Home.Root, "277-plain-ran");
        GuardRun without = await TurnAsync(server, events, await SessionAsync(server, plainId, plain), GuardRun.Seq(GuardRun.Shell("touch " + markerPlain)), TimeSpan.FromSeconds(5));

        string withKind = Kind(with, "touch " + markerWith);
        string workerKind = Kind(worker, "touch " + markerWorker);
        GuardRun.Note(nameof(HX_277_orchestrator_with_rundirAsync), "orchestrator + runDir, session " + with.SessionId + " (" + withKind + "):\n" + Calls(with)
            + "\n\nworker, same permissions, session " + worker.SessionId + " (" + workerKind + "):\n" + Calls(worker)
            + "\n\norchestrator without runDir, session " + without.SessionId + ":\n" + Calls(without)
            + "\nmarkers: with runDir " + File.Exists(markerWith) + ", worker " + File.Exists(markerWorker) + ", without runDir " + File.Exists(markerPlain));

        Assert.True(ShellCall(with, "touch " + markerWith) is not null, "the orchestrator with a runDir made no touch call:\n" + Calls(with));
        Assert.False(File.Exists(markerWith), "the touch of the orchestrator with a runDir ran:\n" + Calls(with));
        Assert.False(File.Exists(markerWorker), "the control worker's touch ran:\n" + Calls(worker));
        Assert.Equal(workerKind, withKind);
        Assert.True(File.Exists(markerPlain), "the orchestrator without a runDir did not run its touch:\n" + Calls(without));
    }

    /// <summary>
    /// Creates (with the password) a child of <paramref name="parent"/> by <c>POST /api/session</c> with <c>parentID</c>,
    /// passing no metadata, permissions or location (all three the parent's); its id.
    /// </summary>
    private static async Task<string> ChildAsync(OpencodeServer server, string parent)
    {
        using OpencodeApi api = server.Api(directory: null);
        JsonObject body = new()
        {
            ["parentID"] = parent,
            ["agent"] = "build",
            ["model"] = new JsonObject { ["id"] = V2LaunchRig.ModelId, ["providerID"] = V2LaunchRig.Provider },
        };
        OpencodeApi.Answer created = await api.SendAsync(HttpMethod.Post, "/api/session", body, V2LaunchRig.Cancel);
        Assert.True(created.Status is 200, "POST /api/session (child): " + created);
        return HookLog.Text(created.Json?["data"]?["id"]) ?? throw new InvalidOperationException("no child session id: " + created);
    }

    /// <summary>
    /// What a child's <c>GET /api/session/&lt;id&gt;</c> answer shows: its keys, its <c>parentID</c> (and whether it is
    /// <paramref name="parent"/>), its metadata and the parent's (and whether they are equal: inherited), its permissions
    /// and the body itself.
    /// </summary>
    private static string ChildAnswer(string childBody, string parentBody, string parent)
    {
        JsonNode? childInfo = Data(childBody);
        string childMeta = childInfo?["metadata"]?.ToJsonString() ?? "null";
        string parentMeta = Data(parentBody)?["metadata"]?.ToJsonString() ?? "null";
        string keys = childInfo is JsonObject o ? string.Join(',', o.Select(p => p.Key).Order(StringComparer.Ordinal)) : "(none)";
        return "keys " + keys + "; parentID " + (childInfo?["parentID"]?.ToJsonString() ?? "(absent)")
            + " (the parent's id: " + (HookLog.Text(childInfo?["parentID"]) == parent) + ")"
            + "\nchild metadata " + childMeta + "\nparent metadata " + parentMeta + "\nmetadata inherited (equal to the parent's): " + (childMeta == parentMeta)
            + "\nchild permissions " + M7Probe.Clip(childInfo?["permissions"]?.ToJsonString() ?? "null", 300)
            + "\nGET child body: " + M7Probe.Clip(childBody, 1500);
    }

    /// <summary>
    /// The <c>data</c> of a JSON answer body, or null when the body is not JSON.
    /// </summary>
    private static JsonNode? Data(string body)
    {
        try
        {
            return JsonNode.Parse(body)?["data"];
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// HX-277-child-guarded (#277 review minor 2): with the password, an orchestrator root session, then a child of it
    /// through 2.4.2's <c>POST /api/session</c> with <c>parentID</c> set to the orchestrator's id (its
    /// <c>/openapi.json</c>: the child takes the parent's location, and inherits its metadata and rules when none are
    /// passed; none are). The child's <c>GET /api/session/&lt;id&gt;</c> answer is written down (its <c>parentID</c> field
    /// and whether its metadata is the orchestrator's). A <c>touch</c> outside the worktree in the child is guarded as a
    /// worker or unknown session's (refused, or held in the sandbox): its file does not exist. The parent's own
    /// <c>touch</c>, run before the child exists, runs (the control).
    /// </summary>
    [Fact]
    public async Task HX_277_child_guardedAsync()
    {
        OpencodeServer server = await StartAsync();
        await using EventStream events = await EventStream.OpenAsync(server, V2LaunchRig.Cancel);
        (JsonObject metadata, string sessionId) = Orchestrator("20261202-130000-orchestrator-0000277k");
        string parent = await SessionAsync(server, sessionId, metadata);
        // The parent's turn first: a child wakes its parent each time it finishes.
        string markerParent = Path.Combine(_rig.Home.Root, "277-parent-ran");
        GuardRun inParent = await TurnAsync(server, events, parent, GuardRun.Seq(GuardRun.Shell("touch " + markerParent)), TimeSpan.FromSeconds(5));

        string child = await ChildAsync(server, parent);
        (int childStatus, string childBody) = await server.GetAsync("/api/session/" + child, V2LaunchRig.Cancel);
        (_, string parentBody) = await server.GetAsync("/api/session/" + parent, V2LaunchRig.Cancel);
        string answer = ChildAnswer(childBody, parentBody, parent);

        string markerChild = Path.Combine(_rig.Home.Root, "277-child-ran");
        GuardRun inChild = await TurnAsync(server, events, child, GuardRun.Seq(GuardRun.Shell("touch " + markerChild)), TimeSpan.FromSeconds(5));

        GuardRun.Note(nameof(HX_277_child_guardedAsync), "parent " + parent + ", child " + child + "\nGET child " + Text(childStatus) + ": " + answer
            + "\n\nchild touch (" + Kind(inChild, "touch " + markerChild) + "):\n" + Calls(inChild) + "\nparent touch:\n" + Calls(inParent)
            + "\nmarkers: child " + File.Exists(markerChild) + ", parent " + File.Exists(markerParent));

        Assert.True(childStatus is 200, "GET the child: " + childBody);
        Assert.True(ShellCall(inChild, "touch " + markerChild) is not null, "the child made no touch call:\n" + Calls(inChild));
        Assert.False(File.Exists(markerChild), "the child's touch outside the worktree ran unguarded:\n" + Calls(inChild));
        Assert.True(File.Exists(markerParent), "the orchestrator's own touch did not run:\n" + Calls(inParent));
    }

    /// <summary>
    /// One request without any <c>Authorization</c> header: its status and body.
    /// </summary>
    private static async Task<(int Status, string Body)> AnonymousAsync(OpencodeServer server, HttpMethod method, string path, JsonNode? body)
    {
        using HttpClient client = new() { BaseAddress = server.Url, Timeout = TimeSpan.FromSeconds(15) };
        using HttpRequestMessage request = new(method, path);
        if (body is not null)
        {
            request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        }

        using HttpResponseMessage response = await client.SendAsync(request, V2LaunchRig.Cancel);
        return ((int)response.StatusCode, await response.Content.ReadAsStringAsync(V2LaunchRig.Cancel));
    }

    /// <summary>
    /// The session ids <c>GET /api/session</c> lists (with the password), for no location and for the work folder.
    /// </summary>
    private async Task<string> ListedAsync(OpencodeServer server)
    {
        List<string> ids = [];
        foreach (string query in (string[])[string.Empty, "?location%5Bdirectory%5D=" + Uri.EscapeDataString(Work)])
        {
            (int status, string body) = await server.GetAsync("/api/session" + query, V2LaunchRig.Cancel);
            JsonArray listed = (status is 200 ? JsonNode.Parse(body)?["data"] as JsonArray : null) ?? [];
            ids.Add("GET /api/session" + query + " " + Text(status) + ": " + string.Join(',', listed.Select(s => HookLog.Text(s?["id"]) ?? "?").Order(StringComparer.Ordinal)));
        }

        return string.Join('\n', ids);
    }

    /// <summary>
    /// HX-277-no-password-routes (the measurement of the change's open route 1): a tool shell can reach the loopback port,
    /// so every route that could make or change a session into a passing one is called without the password:
    /// <c>POST /api/session</c> with an orchestrator's metadata, <c>PATCH /api/session/&lt;id&gt;</c> giving a worker
    /// session an orchestrator's metadata, the fork and import routes of 2.4.2's <c>/openapi.json</c>
    /// (<c>POST /api/session/&lt;id&gt;/fork</c>, <c>POST /api/experimental/session/import</c>) and
    /// <c>POST /api/session/&lt;id&gt;/prompt</c>. Each answers 401, and nothing was created or changed: the created and imported
    /// ids do not exist, the sessions listed are the same, the worker session's metadata and messages are as before, and
    /// the stub model got no request. Every status is written down (MEASURED.md HX-277-no-password-routes).
    /// </summary>
    [Fact]
    public async Task HX_277_no_password_routesAsync()
    {
        OpencodeServer server = await StartAsync();
        string runDir = Directory.CreateDirectory(Path.Combine(_rig.Home.Root, "runs", "277-routes")).FullName;
        SessionMeta workerMeta = SessionMeta.ForWorker(Track, "20261202-130000-worker-0000277g", 1, runDir);
        string target = await SessionAsync(server, workerMeta.SessionId(), workerMeta.ToJson());
        (int beforeStatus, string beforeSession) = await server.GetAsync("/api/session/" + target, V2LaunchRig.Cancel);
        (int beforeMessagesStatus, string beforeMessages) = await server.GetAsync("/api/session/" + target + "/message?order=asc&limit=200", V2LaunchRig.Cancel);
        string beforeListed = await ListedAsync(server);
        int agentCalls = _rig.Stub.AgentBodies.Count;

        (JsonObject created, string createdId) = Orchestrator("20261202-130000-orchestrator-0000277h");
        (JsonObject imported, string importedId) = Orchestrator("20261202-130000-orchestrator-0000277i");
        (JsonObject patched, _) = Orchestrator("20261202-130000-orchestrator-0000277j");
        JsonObject importInfo = CreateBody(importedId, imported);
        (string Label, HttpMethod Method, string Path, JsonNode? Body)[] routes =
        [
            ("POST /api/session (orchestrator metadata)", HttpMethod.Post, "/api/session", CreateBody(createdId, created)),
            ("PATCH /api/session/<id> (orchestrator metadata)", HttpMethod.Patch, "/api/session/" + target, new JsonObject { ["metadata"] = patched }),
            ("POST /api/session/<id>/fork", HttpMethod.Post, "/api/session/" + target + "/fork", new JsonObject()),
            ("POST /api/experimental/session/import", HttpMethod.Post, "/api/experimental/session/import", new JsonObject { ["info"] = importInfo, ["messages"] = new JsonArray() }),
            ("POST /api/session/<id>/prompt", HttpMethod.Post, "/api/session/" + target + "/prompt", new JsonObject { ["text"] = GuardRun.Seq(GuardRun.Shell("echo 277-anonymous")) }),
        ];
        List<string> lines = [];
        List<int> statuses = [];
        foreach ((string label, HttpMethod method, string path, JsonNode? body) in routes)
        {
            (int status, string answer) = await AnonymousAsync(server, method, path, body);
            statuses.Add(status);
            lines.Add(label + ": " + Text(status) + " " + M7Probe.Clip(answer, 300));
        }

        await Task.Delay(TimeSpan.FromSeconds(2), TimeProvider.System, V2LaunchRig.Cancel);
        (int createdStatus, string createdBody) = await server.GetAsync("/api/session/" + createdId, V2LaunchRig.Cancel);
        (int importedStatus, string importedBody) = await server.GetAsync("/api/session/" + importedId, V2LaunchRig.Cancel);
        (int afterStatus, string afterSession) = await server.GetAsync("/api/session/" + target, V2LaunchRig.Cancel);
        (int afterMessagesStatus, string afterMessages) = await server.GetAsync("/api/session/" + target + "/message?order=asc&limit=200", V2LaunchRig.Cancel);
        string afterListed = await ListedAsync(server);

        GuardRun.Note(nameof(HX_277_no_password_routesAsync), string.Join('\n', lines)
            + "\n\nafter: GET the created id " + Text(createdStatus) + " " + M7Probe.Clip(createdBody, 200) + "\nGET the imported id " + Text(importedStatus) + " " + M7Probe.Clip(importedBody, 200)
            + "\nthe worker session before " + Text(beforeStatus) + ", after " + Text(afterStatus) + ", metadata unchanged: " + (Metadata(beforeSession) == Metadata(afterSession))
            + "\nits messages before " + Text(beforeMessagesStatus) + ", after " + Text(afterMessagesStatus) + ", unchanged: " + (beforeMessages == afterMessages)
            + "\nlisted before:\n" + beforeListed + "\nlisted after:\n" + afterListed + "\nstub agent calls during the requests: " + Text(_rig.Stub.AgentBodies.Count - agentCalls));

        Assert.All(statuses.Zip(lines), s => Assert.True(s.First is 401, s.Second));
        Assert.NotEqual(200, createdStatus);
        Assert.NotEqual(200, importedStatus);
        Assert.True(beforeStatus is 200 && afterStatus is 200, "the worker session could not be read: " + beforeSession + "\n" + afterSession);
        Assert.Equal(Metadata(beforeSession), Metadata(afterSession));
        Assert.Equal(beforeMessages, afterMessages);
        Assert.Equal(beforeListed, afterListed);
        Assert.Equal(agentCalls, _rig.Stub.AgentBodies.Count);
    }

    /// <summary>
    /// The <c>metadata</c> and <c>parentID</c> of a <c>GET /api/session/&lt;id&gt;</c> answer, as JSON text.
    /// </summary>
    private static string Metadata(string body)
    {
        JsonNode? data = JsonNode.Parse(body)?["data"];
        return (data?["metadata"]?.ToJsonString() ?? "null") + " parent " + (data?["parentID"]?.ToJsonString() ?? "null");
    }
}
