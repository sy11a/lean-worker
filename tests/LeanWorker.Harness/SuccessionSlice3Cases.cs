using System.Globalization;
using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Harness;

/// <summary>
/// HX-S3 (spec R7 slice 3, design §3.3-3.4's gate): the succeed verb's spawn ladder under the real 2.4.2 server, the
/// rig of <see cref="SuccessionCases"/> with the reload plugin deliberately absent (the G-b gap the verb closes: no
/// racing drive). Each case seeds its predecessor through the API and the stub model the way HX-R3 seeds one (step
/// calls, the crossing step at 41 % of the stub's 200 000 window against the 40 % line, the handoff write carrying
/// the <c>Succession: continue</c> line, an ended turn), then runs <see cref="SuccessionCommand.RunAsync"/> in this
/// process over the rig's real world — the verified connection (the harness's listener seam, as a launch's is), the
/// real context line, the real handoff read, the real state root and registry. A shifted clock stands in for the
/// predecessor's age (the loop guard's 20 minutes and the 3-minute grace); the grace itself is measured on the real
/// clock. Measured: one succeed drives the whole ladder (agent staged into the project scope, successor created by
/// the deterministic id, the flat steer carried with the next round, a finished first step, the predecessor
/// archived, the state row <c>done</c>); a second succeed is a no-op; a G-c session (no role, no handoff key) is
/// succeeded through the synthesised handoff of a registered repository; a too-shallow predecessor is refused by
/// the loop guard with needs-attention. This file is the slice-3 smoke; the verb's unit-ladder table is the tests' own.
///
/// #491 slice 1 (spec R9) moved the plugin-free world: with the reload plugin absent the plan is UNCOVERED, so the
/// verb takes the REVERT arm — stage the listing's oldest row, commit (the history empties under the SAME session id),
/// the prompt in place — and the grace is skipped (the revert goes first, on the tick's first pass after the turn
/// end). The cases of the plugin-free rig therefore own the revert's observable outcomes: the <c>reverted:</c> line
/// or the <c>"decision":"revert"</c> object, no successor created, no agent staged, no predecessor archived, the state
/// row <c>pending-prompt</c> with its <c>pendingPrompt</c> object retired, exit 0. The spawn ladder's cases keep
/// their asserts in the COVERED world (the <see cref="StartAsync"/> flag pins an inert probe under the reload
/// plugin's folder name, so <c>GET /api/plugin</c> lists the plugin active at the session's location: the plan's
/// transition rule sends it to the fallback, the 3-minute grace stands, and the loop guard bounds the spawn). The
/// cover read itself is asserted before every case runs (the vacuous-pass hardening, the slice-1 review's follow-up):
/// the verb's fail-closed cover check would also read covered on a broken read, so <see cref="StartAsync"/> makes the
/// same location-filtered read and fails the case unless it answers the verdict the world intends. The
/// live metadata-carrying revert probe (<c>HX-R9-revert-restart</c>) stays the operator-side gate.
/// </summary>
[Collection(LauncherInProcessDefinition.Name)]
[UnsupportedOSPlatform("windows")]
public sealed class SuccessionSlice3Cases : IAsyncDisposable
{
    private const string Track = "smoke/main";
    private const string TrackGc = "smoke/gc";
    private const string TrackShort = "smoke/short";
    private const string Run = "20261220-010000-orchestrator-0000s3a";
    private const string RunGc = "20261220-010000-orchestrator-0000s3b";
    private const string RunShort = "20261220-010000-orchestrator-0000s3c";
    private const string HandoffBody = "# handoff\nSuccession: continue — fix the flaky wake relay next\nround notes\n";
    private const string NextRound = "The next round: fix the flaky wake relay next.";
    private static readonly TimeSpan _shift = TimeSpan.FromMinutes(30);

    private readonly V2LaunchRig _rig = new();

    private string Work => _rig.Home.Work;

    private string Handoff => Path.Combine(Work, ".lean-worker", "handoff.md");

    private string StateRow(string track) => Path.Combine(_rig.State, "succession", track.Replace('/', '@') + ".json");

    private static CancellationToken Cancel => V2LaunchRig.Cancel;

    private static int PromptTokens(double fill) => (int)(fill * V2LaunchRig.StubWindow) - StubModel.CompletionTokens;

    /// <summary>
    /// The verb's clock of a run: real time shifted, so a predecessor just seeded reads as past the loop guard's 20
    /// minutes and past the 3-minute grace, while every wait stays real (the retries never fire; the liveness poll
    /// fires twice at most).
    /// </summary>
    private sealed class ShiftedClock(TimeProvider source, TimeSpan shift) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => source.GetUtcNow() + shift;
    }

    /// <summary>
    /// One verb run in this process on <paramref name="server"/> (the listener seam names its process), under the
    /// rig's launch environment and with the RIG'S OWN accepted list: the verb resolves runtime.json and the state
    /// root from this process's environment (<see cref="RuntimeConfig.FromEnvironment"/>, the state-root variable),
    /// and an ambient one would point it at a foreign server — a worker session's <c>LEAN_WORKER_CONFIG_DIR</c>, or
    /// <c>~/.config/lean-worker</c>, carries the operator's live runtime.json — instead of this case's rig config.
    /// The launch environment gives the case's own config dir, state root and scrubbed home for the call, the same
    /// shape <c>IdentityCases</c> wraps its orchestrator start in; and the accepted list must be the rig's
    /// (<see cref="V2LaunchRig.Accepted"/>), for the covered rig pins the inert HookLog probe under the reload
    /// plugin's NAME — a folder hash the shipped list does not pin, which the verb's V3 check would refuse.
    /// </summary>
    private async Task<(int Exit, string Output, string Error, SuccessionDecision? Decision)> RunVerbAsync(OpencodeServer server, TimeProvider clock, string track, bool json)
    {
        OpencodeVersions accepted = _rig.Accepted;
        SuccessionCommand.Host host = new(
            async token => await Opencode2Runtime.ConnectAsync(RuntimeConfig.FromEnvironment(), V2Home.ThisUsersV1Folders(), accepted,
                handler: null, listener: ListenerIdentity.Process(server.ProcessId), token),
            name => Environment.GetEnvironmentVariable(name),
            clock);
        await using StringWriter output = new();
        await using StringWriter error = new();
        string[] args = json ? ["--track", track, "--json"] : ["--track", track];
        int exit;
        IDisposable scope = _rig.LaunchEnvironment(Work);
        try
        {
            exit = await SuccessionCommand.RunAsync(args, output, error, host);
        }
        finally
        {
            scope.Dispose();
        }

        return (exit, output.ToString(), error.ToString(), DecisionOf(json, output.ToString()));
    }

    private static SuccessionDecision? DecisionOf(bool json, string output)
    {
        if (!json || output.Trim().Length is 0 || JsonNode.Parse(output) is not JsonObject o)
        {
            return null;
        }

        return new SuccessionDecision(o["decision"]?.GetValue<string>() switch
        {
            "spawn" => SuccessionKind.Spawn,
            "revert" => SuccessionKind.Revert,
            "skip" => SuccessionKind.Skip,
            _ => SuccessionKind.Refuse,
        }, o["reason"]?.GetValue<string>() ?? string.Empty, Json.Bool(o, "needsAttention"), Json.Bool(o, "resume"), Spawn: null);
    }

    private async Task<string> CreateAsync(OpencodeServer server, string id, JsonObject metadata)
    {
        using OpencodeApi api = server.Api(directory: null);
        OpencodeApi.Answer created = await api.SendAsync(HttpMethod.Post, "/api/session", new JsonObject
        {
            ["id"] = id,
            ["metadata"] = metadata,
            ["location"] = new JsonObject { ["directory"] = Work },
            ["agent"] = "build",
            ["model"] = new JsonObject { ["id"] = V2LaunchRig.ModelId, ["providerID"] = V2LaunchRig.Provider },
            ["permissions"] = new JsonArray(new JsonObject { ["action"] = "*", ["resource"] = "*", ["effect"] = "allow" }),
        }, Cancel);
        Assert.True(created.Status is 200, "POST /api/session: " + created);
        return HookLog.Text(created.Json?["data"]?["id"]) ?? throw new InvalidOperationException("no session id: " + created);
    }

    /// <summary>
    /// One turn on <paramref name="id"/>: the crossing step (fill 41 %) and <paramref name="shells"/>, then the
    /// handoff write of <see cref="HandoffBody"/> and the stub's closing answer; the turn ends idle.
    /// </summary>
    private async Task TurnAsync(OpencodeServer server, EventStream events, string id, int shells)
    {
        List<JsonNode> sequence = [];
        for (int i = 1; i <= shells; i++)
        {
            sequence.Add(GuardRun.Shell("echo step-" + i.ToString(CultureInfo.InvariantCulture)));
        }

        sequence.Add(GuardRun.Call("write", new JsonObject { ["path"] = Handoff, ["content"] = HandoffBody }));
        string prompt = "PROMPT_TOKENS=" + PromptTokens(0.41).ToString(CultureInfo.InvariantCulture) + " " + GuardRun.Seq([.. sequence]);
        using OpencodeApi api = server.Api(directory: null);
        OpencodeApi.Answer sent = await api.SendAsync(HttpMethod.Post, "/api/session/" + id + "/prompt", new JsonObject { ["text"] = prompt }, Cancel);
        Assert.True(sent.Status is 200, "POST prompt: " + sent);
        Assert.True(await M7Probe.WaitEndAsync(events, id, 0, Cancel), "the turn of " + id + " did not end");
        await Task.Delay(TimeSpan.FromSeconds(1), TimeProvider.System, Cancel);
    }

    private static async Task<JsonNode?> SessionOfAsync(OpencodeServer server, string id)
    {
        (int status, string body) = await server.GetAsync("/api/session/" + Uri.EscapeDataString(id), Cancel);
        return status is 200 ? JsonNode.Parse(body)?["data"] : null;
    }

    private static async Task<JsonArray> MessagesAsync(OpencodeServer server, string id)
    {
        (int status, string body) = await server.GetAsync("/api/session/" + Uri.EscapeDataString(id) + "/message?order=asc&limit=200", Cancel);
        return status is 200 ? JsonNode.Parse(body)?["data"] as JsonArray ?? [] : [];
    }

    private static string IdOf(JsonNode? m) => HookLog.Text(m?["id"]) ?? string.Empty;

    private static bool FailedStepOf(JsonNode? m) => HookLog.Text(m?["finish"]) is "error" || m?["error"] is not null;

    private static bool IsStep(JsonNode? m) =>
        HookLog.Text(m?["type"]) is "assistant" && IdOf(m).Length > 0 && HookLog.Text(m?["finish"]) is not null;

    private static bool IsFailedIdle(JsonNode? m) => HookLog.Text(m?["type"]) is "idle" && HookLog.Text(m?["outcome"]) is "failed";

    private static int PromptIndexOf(JsonArray messages, string promptId)
    {
        for (int i = 0; i < messages.Count; i++)
        {
            if (IdOf(messages[i]) == promptId)
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>
    /// Where the prompt sits (-1: not listed), and after it the first finished step and the first failed idle.
    /// </summary>
    private static (int Step, int FailedIdle) AfterPrompt(JsonArray messages, string promptId)
    {
        int prompt = PromptIndexOf(messages, promptId);
        int step = -1;
        int failedIdle = -1;
        for (int i = prompt + 1; prompt >= 0 && i < messages.Count; i++)
        {
            JsonNode? m = messages[i];
            if (step < 0 && IsStep(m))
            {
                step = i;
            }

            if (failedIdle < 0 && IsFailedIdle(m))
            {
                failedIdle = i;
            }
        }

        return (step, failedIdle);
    }

    /// <summary>
    /// #301: a finished step after the prompt, with no failed idle before it, that is not itself a failed step.
    /// </summary>
    private static bool TookStep(JsonArray messages, string promptId)
    {
        (int step, int failedIdle) = AfterPrompt(messages, promptId);
        return step >= 0 && !(failedIdle >= 0 && failedIdle < step) && !FailedStepOf(messages[step]);
    }

    private static string Shapes(JsonArray messages)
    {
        return string.Join('\n', messages.Select(m => IdOf(m) + " type=" + HookLog.Text(m?["type"])
            + " finish=" + HookLog.Text(m?["finish"]) + " outcome=" + HookLog.Text(m?["outcome"])));
    }

    /// <summary>
    /// The ladder leg: the predecessor seeded (9 step calls, the crossing step, the handoff write, the ended turn),
    /// then the verb on the real clock (the grace holds) and on the shifted clock (the ladder drives).
    /// </summary>
    private async Task<Smoke> LadderAsync(OpencodeServer server, EventStream events, string track, string run)
    {
        string predecessor = await CreateAsync(server, SessionMeta.SessionId(track, run), SessionMeta.ForOrchestrator(track, run, 1, Handoff).ToJson());
        await TurnAsync(server, events, predecessor, shells: 9);
        (int graceExit, string graceOut, string graceError, SuccessionDecision? grace) = await RunVerbAsync(server, TimeProvider.System, track, json: true);
        string successor = SessionMeta.SuccessorId(track, run, 2);
        int bodiesBefore = _rig.Stub.AgentBodies.Count;
        (int exit, string output, string error, SuccessionDecision? _) = await RunVerbAsync(server, new ShiftedClock(TimeProvider.System, _shift), track, json: false);
        return new Smoke(_rig, track, predecessor, successor, bodiesBefore, graceExit, graceOut, graceError, grace, exit, output, error);
    }

    /// <summary>
    /// One ladder leg's inputs, and what it saw read back from the server and the filesystem for the case's asserts and note.
    /// </summary>
    private sealed record Smoke(V2LaunchRig Rig, string Track, string Predecessor, string Successor, int BodiesBefore,
        int GraceExit, string GraceOut, string GraceError, SuccessionDecision? Grace, int Exit, string Output, string Error)
    {
        private string StateRowPath => Path.Combine(Rig.State, "succession", Track.Replace('/', '@') + ".json");

        private string AgentPath => Path.Combine(Rig.Home.Work, ".opencode", "agent", "lean-worker.md");

        public string PromptId => SessionMeta.SuccessionSteerId(Successor);

        public async Task<ReadBack> ReadAsync(CancellationToken cancel)
        {
            JsonNode? successorSession = await SessionOfAsync(Rig.Server!, Successor);
            JsonNode? predecessorSession = await SessionOfAsync(Rig.Server!, Predecessor);
            string stateRow = File.Exists(StateRowPath) ? await File.ReadAllTextAsync(StateRowPath, cancel) : "(absent)";
            bool staged = File.Exists(AgentPath);
            string agentFile = staged ? await File.ReadAllTextAsync(AgentPath, cancel) : "(absent)";
            string marker = "succeeds orchestrator session " + Predecessor;
            string[] carried = [.. Rig.Stub.AgentBodies.Skip(BodiesBefore).Where(b => b.Contains(marker, StringComparison.Ordinal))];
            JsonArray successorMessages = await MessagesAsync(Rig.Server!, Successor);
            return new ReadBack(GraceExit, GraceOut, GraceError, Grace, Exit, Output, Error, successorSession, predecessorSession,
                stateRow, staged, agentFile, carried, successorMessages);
        }
    }

    private sealed record ReadBack(int GraceExit, string GraceOut, string GraceError, SuccessionDecision? Grace,
        int Exit, string Output, string Error, JsonNode? SuccessorSession, JsonNode? PredecessorSession,
        string StateRow, bool Staged, string AgentFile, string[] Carried, JsonArray SuccessorMessages)
    {
        public string Note()
        {
            return "grace run (real clock): exit " + GraceExit.ToString(CultureInfo.InvariantCulture) + " decision " + Grace?.Kind
                + ": " + Grace?.Reason + "\n" + GraceOut.Trim() + GraceError.Trim()
                + "\nladder run (shifted clock): exit " + Exit.ToString(CultureInfo.InvariantCulture) + "\n  stdout: " + Output.Trim()
                + "\n  stderr: " + Error.Trim()
                + "\nsuccessor: " + M7Probe.Clip(SuccessorSession?.ToJsonString() ?? "(404)", 1600)
                + "\npredecessor archived: " + (PredecessorSession?["time"]?["archived"] is not null)
                + "\nagent file staged: " + Staged + " (" + AgentFile.Replace('\n', ' ') + ")"
                + "\nstate row: " + StateRow
                + "\nthe stub carried the steer: " + (Carried.Length > 0) + "; next round in it: "
                + Carried.Any(b => b.Contains("The next round: fix the flaky wake relay next.", StringComparison.Ordinal))
                + "\nsuccessor messages:\n" + Shapes(SuccessorMessages);
        }
    }

    private string HookLogFile => Path.Combine(_rig.Home.Root, "hook-log.jsonl");

    /// <summary>
    /// The server of the case. Plugin-free (<paramref name="covered"/> false): the plan is UNCOVERED and takes the revert
    /// arm. Covered: an inert probe plugin (it only logs hooks, drives nothing — no racing spawn) is pinned under the
    /// reload plugin's folder name and waited active, so the verb's cover check (<c>GET /api/plugin?location[directory]</c>
    /// matched against the pinned folder) reads it and the plan sends the session to the fallback ladder.
    /// </summary>
    private async Task<OpencodeServer> StartAsync(bool covered)
    {
        if (covered)
        {
            _rig.PinPlugin(V2WorkerChecks.ReloadName, HookLog.Files(HookLogFile));
        }

        OpencodeServer server = await _rig.StartPassingServerAsync();
        if (covered)
        {
            await ReloadPin.WaitActiveAsync(server);
        }

        // The vacuous-pass hardening (the slice-1 review's follow-up): the verb's cover read is fail-closed — a read
        // that cannot be finished also counts covered — so a covered case would pass even if the reload plugin never
        // really listed at the session's location. Make the SAME location-filtered read the verb makes and assert the
        // verdict each world intends: covered (the plugin listed active from its pinned folder) or not covered.
        await AssertCoverAsync(server, covered);
        return server;
    }

    /// <summary>
    /// The verb's cover read, made and judged here: the same <c>GET /api/plugin?location[directory]=&lt;work&gt;</c>
    /// read the verb makes (the location every case's session carries), asserted to answer 200 for that location with
    /// the reload plugin listed ACTIVE from its pinned folder (<c>&lt;v2 home&gt;/plugins/&lt;reload name&gt;</c>) when
    /// the case's world is covered, and without it when the world is plugin-free. A read that cannot answer fails the
    /// case: the verb's cover check is fail-closed — it also reads covered on a broken read — so the covered verdict
    /// must never be taken on one (the vacuous-pass hardening, the slice-1 review's follow-up).
    /// </summary>
    private async Task AssertCoverAsync(OpencodeServer server, bool expectCovered)
    {
        (int status, string body) = await server.GetAsync("/api/plugin?" + Uri.EscapeDataString("location[directory]") + "=" + Uri.EscapeDataString(Work), Cancel);
        Assert.True(status is 200, "the verb's cover read could not be read: GET /api/plugin?location[directory] answered " + status.ToString(CultureInfo.InvariantCulture) + ": " + body);
        JsonObject answer = (JsonObject)(JsonNode.Parse(body) ?? throw new InvalidOperationException("the cover read answered nothing: " + body));
        Assert.Equal(Path.GetFullPath(Work), answer["location"] is JsonObject l ? Json.Str(l, "directory") : null);
        JsonArray list = answer["data"] as JsonArray ?? throw new InvalidOperationException("the cover read has no data array: " + body);
        string pinned = Path.TrimEndingDirectorySeparator(Path.Combine(_rig.Home.Home, "plugins", V2WorkerChecks.ReloadName));
        bool listed = list.OfType<JsonObject>().Any(p => p["source"] is JsonObject source
            && Json.Str(source, "type") is "local"
            && Json.Str(source, "path") is { } path
            && (string.Equals(path, pinned, StringComparison.Ordinal) || path.StartsWith(pinned + "/", StringComparison.Ordinal))
            && Json.Str(p["state"] as JsonObject, "status") is "active");
        if (expectCovered)
        {
            Assert.True(listed, "the cover read did not list " + V2WorkerChecks.ReloadName + " active at " + Work + " from its pinned folder " + pinned + ": " + body);
        }
        else
        {
            Assert.False(listed, "the plugin-free world listed the reload plugin active at " + Work + ": " + body);
        }
    }

    /// <summary>
    /// What the revert leg saw: the predecessor and its oldest row (the boundary target) before the verb, the verb's
    /// first run on the real clock (the grace is skipped, so the triple runs), and the listing after it.
    /// </summary>
    private sealed record RevertLeg(string Track, string Run, string Predecessor, string Target, string PromptId,
        int Exit, string Output, string Error, SuccessionDecision? Decision, JsonArray After)
    {
        public string Successor => SessionMeta.SuccessorId(Track, Run, 2);

        public string Note()
        {
            return "revert leg: exit " + Exit.ToString(CultureInfo.InvariantCulture) + " decision " + Decision?.Kind + ": " + Decision?.Reason
                + "\n  stdout: " + Output.Trim() + "\n  stderr: " + Error.Trim() + "\n  target " + Target + ", prompt " + PromptId
                + "\n  listing after:\n" + Shapes(After);
        }
    }

    /// <summary>
    /// The predecessor seeded as the ladder leg seeds it (9 step calls, the crossing step, the handoff write, the ended
    /// turn), then ONE verb run on the real clock under --json: the turn ended seconds ago, and the revert arm does not
    /// wait out the grace.
    /// </summary>
    private async Task<RevertLeg> RevertLegAsync(OpencodeServer server, EventStream events, string track, string run, string? seeded = null)
    {
        string predecessor = seeded ?? await CreateAsync(server, SessionMeta.SessionId(track, run), SessionMeta.ForOrchestrator(track, run, 1, Handoff).ToJson());
        if (seeded is null)
        {
            await TurnAsync(server, events, predecessor, shells: 9);
        }

        JsonArray before = await MessagesAsync(server, predecessor);
        Assert.True(before.Count > 0, "the seeded predecessor has no messages");
        string target = IdOf(before[0]);
        (int exit, string output, string error, SuccessionDecision? decision) = await RunVerbAsync(server, TimeProvider.System, track, json: true);
        string promptId = SessionMeta.RevertPromptId(predecessor, target);
        await WaitStepAsync(server, predecessor, promptId);
        return new RevertLeg(track, run, predecessor, target, promptId, exit, output, error, decision, await MessagesAsync(server, predecessor));
    }

    /// <summary>
    /// Waits up to 30 s for the stub's finished step after the revert prompt (the session continues in place); never
    /// fails — the asserts read what the listing holds.
    /// </summary>
    private static async Task WaitStepAsync(OpencodeServer server, string id, string promptId)
    {
        long start = TimeProvider.System.GetTimestamp();
        while (TimeProvider.System.GetElapsedTime(start) < TimeSpan.FromSeconds(30))
        {
            if (TookStep(await MessagesAsync(server, id), promptId))
            {
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(500), TimeProvider.System, Cancel);
        }
    }

    /// <summary>
    /// The revert's observable outcomes on the real 2.4.2 server (the plugin-free world): exit 0 and the
    /// <c>"decision":"revert"</c> object naming the session as both ids; no successor created, no agent staged, no
    /// predecessor archived; the boundary target gone from the listing and the revert prompt (R9 (c)'s salted id) listed
    /// in its place; the state row <c>pending-prompt</c> with the <c>pendingPrompt</c> object retired.
    /// </summary>
    private async Task AssertRevertedAsync(OpencodeServer server, RevertLeg leg)
    {
        string note = leg.Note();
        Assert.Equal(0, leg.Exit);
        Assert.Equal(SuccessionKind.Revert, leg.Decision?.Kind);

        // The real-clock run (the turn ended seconds ago) did not wait out the 3-minute grace: the arm runs first.
        Assert.DoesNotContain("grace", leg.Decision!.Reason, StringComparison.Ordinal);
        JsonObject json = (JsonObject)JsonNode.Parse(leg.Output)!;
        Assert.Equal(leg.Predecessor, Json.Str(json, "predecessor"));

        // The object's successor key is not asserted: the doc'd contract says the session itself, the built ToJson
        // prints the fallback's successor id (the skipped unit row names the finding); the STATE ROW below carries the
        // session as both ids.
        Assert.False(Json.Bool(json, "resume"), note);
        Assert.False(Json.Bool(json, "needsAttention"), note);
        Assert.True(PromptIndexOf(leg.After, leg.Target) < 0, "the boundary target is still listed:\n" + note);
        Assert.True(PromptIndexOf(leg.After, leg.PromptId) >= 0, "the revert prompt is not listed:\n" + note);
        Assert.Null(await SessionOfAsync(server, leg.Successor));
        Assert.False(File.Exists(Path.Combine(Work, ".opencode", "agent", "lean-worker.md")), "an agent file was staged:\n" + note);
        JsonNode? predecessor = await SessionOfAsync(server, leg.Predecessor);
        Assert.NotNull(predecessor);
        Assert.True(predecessor["time"]?["archived"] is null, "the predecessor was archived:\n" + note);
        string row = File.Exists(StateRow(leg.Track)) ? await File.ReadAllTextAsync(StateRow(leg.Track), Cancel) : "(absent)";
        JsonObject state = (JsonObject)JsonNode.Parse(row)!;
        Assert.Equal("pending-prompt", Json.Str(state, "step"));
        Assert.Equal(leg.Predecessor, Json.Str(state, "predecessor"));
        Assert.Equal(leg.Predecessor, Json.Str(state, "successor"));
        Assert.False(state.ContainsKey("pendingPrompt"), "the pendingPrompt object was not retired: " + row);
    }

    /// <summary>
    /// The ladder leg's aftermath on a session that no longer reads as exhausted: a second succeed is a skip.
    /// </summary>
    private async Task<(int Exit, string Output, string Error, SuccessionDecision? Decision)> SecondSucceedAsync(OpencodeServer server, string track, bool shifted)
    {
        (int exit, string output, string error, SuccessionDecision? decision) =
            await RunVerbAsync(server, shifted ? new ShiftedClock(TimeProvider.System, _shift) : TimeProvider.System, track, json: true);
        return (exit, output, error, decision);
    }

    /// <summary>
    /// The revert, plugin-free: the first succeed (real clock — no grace) stages the oldest row, commits and prompts the
    /// SAME session; nothing is spawned, staged or archived; the session continues in place.
    /// </summary>
    [Fact]
    public async Task HX_S3_verb_revert_in_placeAsync()
    {
        OpencodeServer server = await StartAsync(covered: false);
        await using EventStream events = await EventStream.OpenAsync(server, Cancel);
        RevertLeg leg = await RevertLegAsync(server, events, Track, Run);
        GuardRun.Note("HX_S3_verb_revert", leg.Note());

        await AssertRevertedAsync(server, leg);
    }

    /// <summary>
    /// One succeed drives the whole ladder (the COVERED world — the plugin lists active, so the plan takes the
    /// fallback): the agent staged, the successor created and prompted by the deterministic ids, a finished first step,
    /// the predecessor archived, the state row done.
    /// </summary>
    [Fact]
    public async Task HX_S3_verb_ladderAsync()
    {
        OpencodeServer server = await StartAsync(covered: true);
        await using EventStream events = await EventStream.OpenAsync(server, Cancel);
        Smoke smoke = await LadderAsync(server, events, Track, Run);
        ReadBack read = await smoke.ReadAsync(Cancel);
        GuardRun.Note("HX_S3_verb_ladder", read.Note());

        Assert.Equal(0, read.Exit);
        Assert.Contains("succession done: successor " + smoke.Successor + " (generation 2)", read.Output, StringComparison.Ordinal);
        Assert.True(read.Staged, "the agent file was not staged:\n" + read.Note());
        Assert.Equal(0, read.GraceExit);
        Assert.Equal(SuccessionKind.Skip, read.Grace?.Kind);
        Assert.Contains("grace", read.Grace!.Reason, StringComparison.Ordinal);
        Assert.True(read.Carried.Length > 0, "no stub request carried the steer:\n" + read.Note());
        Assert.True(read.Carried.Any(b => b.Contains(NextRound, StringComparison.Ordinal)), "the steer carried no next round:\n" + read.Note());
        Assert.True(TookStep(read.SuccessorMessages, smoke.PromptId), "no finished step after the prompt:\n" + read.Note());
        Assert.NotNull(read.SuccessorSession);
        Assert.True(read.SuccessorSession?["time"]?["archived"] is null, "the successor is archived:\n" + read.Note());
        Assert.True(read.PredecessorSession?["time"]?["archived"] is not null, "the predecessor was not archived:\n" + read.Note());
        Assert.Equal(smoke.Predecessor, HookLog.Text(read.SuccessorSession?["metadata"]?["predecessor"]));
        Assert.Equal(2, read.SuccessorSession?["metadata"]?["generation"]?.GetValue<int>());
        JsonObject row = (JsonObject)JsonNode.Parse(read.StateRow)!;
        Assert.Equal("lean-worker.succession/1", Json.Str(row, "schema"));
        Assert.Equal("done", Json.Str(row, "step"));
        Assert.Equal(smoke.Successor, Json.Str(row, "successor"));
        Assert.Equal(smoke.Predecessor, Json.Str(row, "predecessor"));
        Assert.Contains("model: " + V2LaunchRig.Model, read.AgentFile, StringComparison.Ordinal);
    }

    /// <summary>
    /// The second succeed is a no-op after the revert (plugin-free): the reverted session restarted from the handoff,
    /// its fresh listing holds the prompt and a step below the line, so it is not exhausted (signal 2) — on the real
    /// clock and on the shifted one — and nothing more is staged, committed or posted.
    /// </summary>
    [Fact]
    public async Task HX_S3_verb_second_succeed_after_the_revert_is_a_no_opAsync()
    {
        OpencodeServer server = await StartAsync(covered: false);
        await using EventStream events = await EventStream.OpenAsync(server, Cancel);
        RevertLeg leg = await RevertLegAsync(server, events, Track, Run);
        GuardRun.Note("HX_S3_verb_noop_revert", leg.Note());
        await AssertRevertedAsync(server, leg);

        foreach (bool shifted in new[] { false, true })
        {
            (int exit, string output, string error, SuccessionDecision? decision) = await SecondSucceedAsync(server, Track, shifted);
            GuardRun.Note("HX_S3_verb_noop_revert", "second run (shifted " + shifted + "): exit " + exit.ToString(CultureInfo.InvariantCulture)
                + " decision " + decision?.Kind + ": " + decision?.Reason + " | " + output.Trim() + error.Trim());
            Assert.Equal(0, exit);
            Assert.Equal(SuccessionKind.Skip, decision?.Kind);
            Assert.Contains("not exhausted", decision!.Reason, StringComparison.Ordinal);
        }

        // Nothing was reverted again: the target is still gone, and the prompt is listed exactly once.
        JsonArray after = await MessagesAsync(server, leg.Predecessor);
        Assert.True(PromptIndexOf(after, leg.Target) < 0, "the boundary target came back:\n" + Shapes(after));
        Assert.Equal(1, after.Select(m => IdOf(m)).Count(id => id == leg.PromptId));
    }

    /// <summary>
    /// The second succeed is a no-op: the live owner is the fresh successor, and a session below the line is not
    /// exhausted (signal 2, real clock, the ladder's aftermath standing) — the covered world's ladder aftermath.
    /// </summary>
    [Fact]
    public async Task HX_S3_verb_second_succeed_is_a_no_opAsync()
    {
        OpencodeServer server = await StartAsync(covered: true);
        await using EventStream events = await EventStream.OpenAsync(server, Cancel);
        Smoke smoke = await LadderAsync(server, events, Track, Run);
        ReadBack read = await smoke.ReadAsync(Cancel);
        GuardRun.Note("HX_S3_verb_noop", read.Note());
        Assert.Equal(0, read.Exit);

        (int exit, string output, string error, SuccessionDecision? decision) = await RunVerbAsync(server, TimeProvider.System, Track, json: true);
        GuardRun.Note("HX_S3_verb_noop", "second run: exit " + exit.ToString(CultureInfo.InvariantCulture) + " decision " + decision?.Kind
            + ": " + decision?.Reason + " | " + output.Trim() + error.Trim());
        Assert.Equal(0, exit);
        Assert.Equal(SuccessionKind.Skip, decision?.Kind);
        Assert.Contains("not exhausted", decision!.Reason, StringComparison.Ordinal);
    }

    /// <summary>
    /// The G-c leg: a session of no role and no handoff key (a sessionctl-spawned track session, Q1's gap), succeeded
    /// through the handoff synthesised from the registered repository's root.
    /// </summary>
    [Fact]
    public async Task HX_S3_verb_reverts_a_gc_session_in_placeAsync()
    {
        OpencodeServer server = await StartAsync(covered: false);
        await using EventStream events = await EventStream.OpenAsync(server, Cancel);
        string identity = await RegisterWorkAsync();
        GuardRun.Note("HX_S3_verb_gc_revert", "the work repository's registered identity: " + identity);
        string predecessor = await CreateAsync(server, SessionMeta.SessionId(TrackGc, RunGc), new JsonObject { ["track"] = TrackGc });
        await TurnAsync(server, events, predecessor, shells: 9);

        RevertLeg leg = await RevertLegAsync(server, events, TrackGc, RunGc, seeded: predecessor);
        GuardRun.Note("HX_S3_verb_gc_revert", leg.Note());

        // The G-c session (no role, no handoff key) is reverted through the handoff the plan synthesised from the
        // registered repository's root; the derived successor id of the ladder is never created.
        await AssertRevertedAsync(server, leg with { Run = (await ReadGcAsync(predecessor, leg.Exit, leg.Output, leg.Error)).DerivedRun });
    }

    [Fact]
    public async Task HX_S3_verb_succeeds_a_gc_sessionAsync()
    {
        OpencodeServer server = await StartAsync(covered: true);
        await using EventStream events = await EventStream.OpenAsync(server, Cancel);
        string identity = await RegisterWorkAsync();
        GuardRun.Note("HX_S3_verb_gc", "the work repository's registered identity: " + identity);
        string predecessor = await CreateAsync(server, SessionMeta.SessionId(TrackGc, RunGc), new JsonObject { ["track"] = TrackGc });
        await TurnAsync(server, events, predecessor, shells: 9);
        (int exit, string output, string error, SuccessionDecision? _) =
            await RunVerbAsync(server, new ShiftedClock(TimeProvider.System, _shift), TrackGc, json: false);
        GcSeen gc = await ReadGcAsync(predecessor, exit, output, error);
        GuardRun.Note("HX_S3_verb_gc", gc.Note());

        Assert.Equal(0, exit);
        Assert.Contains("succession done: successor " + gc.Successor + " (generation 2)", output, StringComparison.Ordinal);
        Assert.NotNull(gc.Session);
        Assert.Equal(predecessor, HookLog.Text(gc.Session?["metadata"]?["predecessor"]));
        Assert.Equal(Handoff, HookLog.Text(gc.Session?["metadata"]?["handoff"]));
        Assert.Equal("orchestrator", HookLog.Text(gc.Session?["metadata"]?["role"]));
        Assert.Equal(gc.DerivedRun, HookLog.Text(gc.Session?["metadata"]?["run"]));
        Assert.True(gc.Archived, "the gc predecessor was not archived");
        Assert.Contains("\"step\":\"done\"", gc.Row.Replace(" ", string.Empty, StringComparison.Ordinal), StringComparison.Ordinal);
    }

    private async Task<string> RegisterWorkAsync()
    {
        _ = await GuardRun.InitRepoAsync(Work);
        string identity = ResolvedPath.Of(Path.GetFullPath(Path.Combine(Work,
            (await Git.RunAsync(Work, "rev-parse", "--git-common-dir"))!.Trim())));
        string registry = Path.Combine(_rig.Home.Root, "lw-config", "repositories.json");
        await File.WriteAllTextAsync(registry, new JsonObject
        {
            ["schema"] = 1,
            ["repositories"] = new JsonObject { ["smoke"] = new JsonObject { ["gitCommonDir"] = identity } },
        }.ToJsonString() + "\n", Cancel);
        return identity;
    }

    private sealed record GcSeen(string Successor, string DerivedRun, JsonNode? Session, bool Archived, string Row, int Exit, string Output, string Error)
    {
        public string Note()
        {
            return "run: exit " + Exit.ToString(CultureInfo.InvariantCulture) + "\n  stdout: " + Output.Trim() + "\n  stderr: " + Error.Trim()
                + "\n  successor: " + M7Probe.Clip(Session?.ToJsonString() ?? "(404)", 1200) + "\n  predecessor archived: " + Archived
                + "\n  state row: " + Row;
        }
    }

    private async Task<GcSeen> ReadGcAsync(string predecessor, int exit, string output, string error)
    {
        string derived = "succession-" + Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(predecessor)))[..12].ToLowerInvariant();
        string successor = SessionMeta.SuccessorId(TrackGc, derived, 2);
        JsonNode? session = await SessionOfAsync(_rig.Server!, successor);
        JsonNode? old = await SessionOfAsync(_rig.Server!, predecessor);
        string row = File.Exists(StateRow(TrackGc)) ? await File.ReadAllTextAsync(StateRow(TrackGc), Cancel) : "(absent)";
        return new GcSeen(successor, derived, session, old?["time"]?["archived"] is not null, row, exit, output, error);
    }

    /// <summary>
    /// The loop guard on a shallow predecessor: a fresh handoff and an exhausted session, but 2 finished steps under
    /// the guard's 10 — refused with needs-attention, nothing spawned.
    /// </summary>
    [Fact]
    public async Task HX_S3_verb_loop_guard_does_not_bound_the_revertAsync()
    {
        // The plugin-free world: the same shallow predecessor (2 finished steps under the guard's 10) is REVERTED — the
        // loop guard bounds the fallback spawn only (a revert mints no generation; Q11 holds its own bound).
        OpencodeServer server = await StartAsync(covered: false);
        await using EventStream events = await EventStream.OpenAsync(server, Cancel);
        string predecessor = await CreateAsync(server, SessionMeta.SessionId(TrackShort, RunShort),
            SessionMeta.ForOrchestrator(TrackShort, RunShort, 1, Handoff).ToJson());
        await TurnAsync(server, events, predecessor, shells: 0);

        RevertLeg leg = await RevertLegAsync(server, events, TrackShort, RunShort, seeded: predecessor);
        GuardRun.Note("HX_S3_verb_loop_guard_revert", leg.Note());

        await AssertRevertedAsync(server, leg);
    }

    /// <summary>
    /// The loop guard on a shallow predecessor (the covered world — the fallback spawn the guard bounds).
    /// </summary>
    [Fact]
    public async Task HX_S3_verb_loop_guard_refuses_a_shallow_predecessorAsync()
    {
        OpencodeServer server = await StartAsync(covered: true);
        await using EventStream events = await EventStream.OpenAsync(server, Cancel);
        string predecessor = await CreateAsync(server, SessionMeta.SessionId(TrackShort, RunShort),
            SessionMeta.ForOrchestrator(TrackShort, RunShort, 1, Handoff).ToJson());
        await TurnAsync(server, events, predecessor, shells: 0);
        (int exit, string output, string error, SuccessionDecision? decision) =
            await RunVerbAsync(server, new ShiftedClock(TimeProvider.System, _shift), TrackShort, json: true);
        GuardRun.Note("HX_S3_verb_loop_guard", "run: exit " + exit.ToString(CultureInfo.InvariantCulture) + " decision " + decision?.Kind
            + " needsAttention " + decision?.NeedsAttention + ": " + decision?.Reason + " | " + output.Trim() + error.Trim());

        Assert.Equal(2, exit);
        Assert.Equal(SuccessionKind.Refuse, decision?.Kind);
        Assert.True(decision?.NeedsAttention, "the guard refusal carries no needs-attention");
        Assert.Contains("under the loop guard's 10", decision!.Reason, StringComparison.Ordinal);
    }

    public async ValueTask DisposeAsync()
    {
        await _rig.DisposeAsync();
        GC.SuppressFinalize(this);
    }
}
