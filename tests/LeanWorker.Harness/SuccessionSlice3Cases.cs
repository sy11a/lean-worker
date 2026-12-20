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

    private static async Task<(int Exit, string Output, string Error, SuccessionDecision? Decision)> RunVerbAsync(OpencodeServer server, TimeProvider clock, string track, bool json)
    {
        SuccessionCommand.Host host = new(
            async token => await Opencode2Runtime.ConnectAsync(RuntimeConfig.FromEnvironment(), V2Home.ThisUsersV1Folders(), OpencodeVersions.Shipped(),
                handler: null, listener: ListenerIdentity.Process(server.ProcessId), token),
            name => Environment.GetEnvironmentVariable(name),
            clock);
        await using StringWriter output = new();
        await using StringWriter error = new();
        string[] args = json ? ["--track", track, "--json"] : ["--track", track];
        int exit = await SuccessionCommand.RunAsync(args, output, error, host);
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

    /// <summary>
    /// One succeed drives the whole ladder: the agent staged, the successor created and prompted by the
    /// deterministic ids, a finished first step, the predecessor archived, the state row done.
    /// </summary>
    [Fact]
    public async Task HX_S3_verb_ladderAsync()
    {
        OpencodeServer server = await _rig.StartPassingServerAsync();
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
    /// The second succeed is a no-op: the live owner is the fresh successor, and a session below the line is not
    /// exhausted (signal 2, real clock, the ladder's aftermath standing).
    /// </summary>
    [Fact]
    public async Task HX_S3_verb_second_succeed_is_a_no_opAsync()
    {
        OpencodeServer server = await _rig.StartPassingServerAsync();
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
    public async Task HX_S3_verb_succeeds_a_gc_sessionAsync()
    {
        OpencodeServer server = await _rig.StartPassingServerAsync();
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
    public async Task HX_S3_verb_loop_guard_refuses_a_shallow_predecessorAsync()
    {
        OpencodeServer server = await _rig.StartPassingServerAsync();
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
