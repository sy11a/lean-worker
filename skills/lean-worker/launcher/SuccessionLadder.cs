// The spawn ladder (spec R7, design §3.3): what `opencode2 succeed` without --dry-run executes after the decision,
// the design's steps 2-6 under the decision's lock. R3's identities are reused, so the plugin and the verb race
// harmlessly: the same deterministic successor id (an existing id is answered unchanged, I4), the same steer id
// (the server's id dedupe makes a double delivery a no-op, HX-R2-steer-repeat), and every step re-derived from the
// server so a verb killed between steps resumes at its step. The state row (SuccessionState) is written at the
// ladder's start — before the stage and the spawn — and updated per step; it is a cache for status and the notices,
// never a source.
//
// The failure posture (R4 as amended): the verb does not retry the succession — one run drives the ladder once;
// a failed step leaves both sessions as they stand (a successor is never archived empty), the row carries the
// notice and the reason, and the verb exits 2 with the reason. The next tick resumes the ladder at its step
// (successor-create: after 3 attempts 5 s apart; steer: after 3 idempotent posts over 60 s — the prompt may then be
// listed (an answer lost); first-step: after the 10-minute bound, R4's clock; archive: retried every tick; stage:
// nothing spawned). A second consecutive missed first step raises needs-attention (the row of the first miss says so).

using System.Globalization;
using System.Text.Json.Nodes;

namespace LeanWorker;

internal static class SuccessionLadder
{
    /// <summary>
    /// The step names the state row's <c>step</c> carries: the ladder's steps 2-6 and its done state.
    /// </summary>
    public const string StepStage = "stage";
    public const string StepSpawn = "spawn";
    public const string StepSteer = "steer";
    public const string StepLiveness = "liveness";
    public const string StepArchive = "archive";
    public const string StepDone = "done";

    /// <summary>
    /// The notices a failed step's row carries (design §3.3's failure ladder; the archive's failure carries no
    /// notice of its own — the design retries it every tick — and the loop guard's succession-loop is the plan's
    /// refusal, decided before the ladder runs).
    /// </summary>
    public const string NoticeStage = "succession-stage";
    public const string NoticeCreate = "succession-create";
    public const string NoticeSteer = "succession-steer";
    public const string NoticeFirstStep = "succession-first-step";

    /// <summary>
    /// The design's numbers: the create's 3 attempts 5 s apart, the steer's 3 posts over 60 s, the first-step bound
    /// of 10 minutes (R4's clock) polled every 10 s. They are the verb's constants; a rig passes shorter waits
    /// through <see cref="Timing"/>, never through the environment.
    /// </summary>
    public const int CreateAttempts = 3;
    public const int SteerAttempts = 3;
    public static readonly TimeSpan CreateWait = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan SteerWait = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan Poll = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan LivenessWait = TimeSpan.FromMinutes(10);

    /// <summary>
    /// The waits of one ladder run; the verb passes <see cref="Default"/> (a rig passes shorter ones, never through
    /// the environment).
    /// </summary>
    internal sealed record Timing(TimeSpan CreateWait, TimeSpan SteerWait, TimeSpan Poll, TimeSpan LivenessWait)
    {
        internal static readonly Timing Default = new(SuccessionLadder.CreateWait, SuccessionLadder.SteerWait, SuccessionLadder.Poll, SuccessionLadder.LivenessWait);
    }

    /// <summary>
    /// What one ladder run takes: the verified client (the writes), the read model the decision ran over (the
    /// re-reads), the spawn plan, the track, the state root's environment, the clock and the waits, and the two
    /// writers (the plain result line on the output; the failure lines and the --json skip note on the error).
    /// </summary>
    internal sealed record Run(Opencode2Api Client, ISuccessionApi Read, SuccessionSpawn Spawn, string Track,
        Func<string, string?> Env, TimeProvider Clock, Timing Timing, TextWriter Output, TextWriter Error);

    /// <summary>
    /// The run's mutable place in the ladder: the row written so far, whether a previous run of this successor
    /// already missed its first step (needs-attention on the next miss), the model's two parts, and where the last
    /// step left the successor and its messages.
    /// </summary>
    private sealed class Drive
    {
        public Drive(Run run, string? statePath, SuccessionState row, bool secondMiss, string? provider, string? model)
        {
            Run = run;
            StatePath = statePath;
            Row = row;
            SecondMiss = secondMiss;
            Provider = provider;
            Model = model;
        }

        public Run Run { get; }

        public string? StatePath { get; }

        public SuccessionState Row { get; }

        public bool SecondMiss { get; }

        public string? Provider { get; }

        public string? Model { get; }

        public string PromptId { get; set; } = string.Empty;

        public IReadOnlyList<JsonObject> Messages { get; set; } = [];
    }

    /// <summary>
    /// Drives the ladder of <paramref name="run"/>'s spawn: 0 done or skipped (the plugin path got there first —
    /// design §3.3's first failure row), 2 failed (the reason on <see cref="Run.Error"/>; a --json decision object
    /// is already out). Never throws for a step's own failure; a refusal of the connection (exit 8) and a listing
    /// that cannot be finished propagate.
    /// </summary>
    public static async Task<int> RunAsync(Run run, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(run);
        string? statePath = StatusIndex.StateRoot(run.Env) is { } state ? SuccessionState.PathFor(state, run.Track) : null;

        // The second consecutive missed first step raises needs-attention (design §3.3): the row a previous miss
        // wrote for this successor says so; a row of any later step (the ladder went on) does not.
        bool secondMiss = statePath is { } path && SuccessionState.ReadFile(path) is { } previous
            && string.Equals(previous.Successor, run.Spawn.SuccessorId, StringComparison.Ordinal)
            && string.Equals(previous.Notice, NoticeFirstStep, StringComparison.Ordinal);
        SuccessionState row = new(SuccessionState.SchemaName, run.Track, run.Spawn.PredecessorId, run.Spawn.SuccessorId,
            StepStage, Attempts: 0, Notice: null, Reason: null, NeedsAttention: false, At: SuccessionState.IsoTime(run.Clock));
        (string? provider, string? model) = SplitModel(run.Spawn.Model);
        Drive drive = new(run, statePath, row, secondMiss, provider, model);

        // The row exists before the stage and the spawn (the header's contract): a verb killed between the lock and
        // the spawn leaves this row, so the next tick and `status` read where it died. The previous row was already
        // read for the second miss above; the write is the ladder's first act and every step rewrites it.
        SuccessionState.WriteFile(statePath, row);

        int? exit = await StageStepAsync(drive).ConfigureAwait(false);
        exit ??= await SpawnStepAsync(drive, cancellationToken).ConfigureAwait(false);
        exit ??= await SteerStepAsync(drive, cancellationToken).ConfigureAwait(false);
        exit ??= await LivenessStepAsync(drive, cancellationToken).ConfigureAwait(false);
        exit ??= await ArchiveStepAsync(drive, cancellationToken).ConfigureAwait(false);
        exit ??= await DoneAsync(drive).ConfigureAwait(false);
        return exit.Value;
    }

    /// <summary>
    /// Step 2: stage the agent into the successor's project scope (V2AgentFile; the model by R3's rule, Q8).
    /// Nothing is spawned yet, so a failure here is the failure ladder's first row: exit 2, notice
    /// succession-stage, nothing spawned.
    /// </summary>
    private static async Task<int?> StageStepAsync(Drive drive)
    {
        try
        {
            _ = V2AgentFile.StageInWorkspace(drive.Run.Spawn.Directory, drive.Provider, drive.Model);
            return null;
        }
        catch (LaunchException ex)
        {
            return await FailedAsync(drive, StepStage, 1, NoticeStage, $"{ex.Message}; nothing was spawned", needsAttention: false).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Step 3: spawn — an existing deterministic id is the resume (a 200 on the get means resume-at-step, not
    /// skip), confirmed to be this very spawn; a missing id is created (3 attempts) and confirmed by the get
    /// (L1: id, metadata, directory, not archived). Then the predecessor's re-read (R3's pre-post re-read): an
    /// archived or gone predecessor is the plugin path's win, exit 0 (design §3.3's first failure row).
    /// </summary>
    private static async Task<int?> SpawnStepAsync(Drive drive, CancellationToken cancellationToken)
    {
        SuccessionSpawn spawn = drive.Run.Spawn;
        try
        {
            if (await drive.Run.Read.GetSessionAsync(spawn.SuccessorId, cancellationToken).ConfigureAwait(false) is { } existing)
            {
                // The resume: the id exists, so the create is past. What is there must be this very spawn (an
                // existing id is answered unchanged, I4): confirmed like a create's, with the create's posture.
                _ = await drive.Run.Client.ConfirmAsync(existing, spawn.SuccessorId, spawn.Meta, spawn.Directory, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                _ = await CreateAsync(drive, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (StepFailure(ex))
        {
            return await FailedAsync(drive, StepSpawn, CreateAttempts, NoticeCreate,
                $"the successor {spawn.SuccessorId} could not be spawned and confirmed: {Shown(ex)}", needsAttention: false).ConfigureAwait(false);
        }

        if (await PredecessorGoneAsync(drive.Run, cancellationToken).ConfigureAwait(false))
        {
            return await SkippedAsync(drive.Run).ConfigureAwait(false);
        }

        drive.PromptId = SessionMeta.SuccessionSteerId(spawn.SuccessorId);
        Persist(drive, StepSteer, 0);
        return null;
    }

    /// <summary>
    /// Step 4: steer — the synthetic steer with the deterministic id (a double delivery is the server's dedupe
    /// no-op, HX-R2-steer-repeat), the handoff pointer and the next round (WP-L4's shape, no chatter). The prompt
    /// may already be listed (a resume, or an answer lost): then no post at all; after refused posts, the design's
    /// re-read gives the prompt its last chance before the failure row.
    /// </summary>
    private static async Task<int?> SteerStepAsync(Drive drive, CancellationToken cancellationToken)
    {
        drive.Messages = await drive.Run.Read.MessagesAsync(drive.Run.Spawn.SuccessorId, cancellationToken).ConfigureAwait(false);
        if (IndexOfId(drive.Messages, drive.PromptId) >= 0)
        {
            return null;
        }

        if (await PostSteerAsync(drive, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        drive.Messages = await drive.Run.Read.MessagesAsync(drive.Run.Spawn.SuccessorId, cancellationToken).ConfigureAwait(false);
        if (IndexOfId(drive.Messages, drive.PromptId) >= 0)
        {
            return null;
        }

        string successor = drive.Run.Spawn.SuccessorId;
        return await FailedAsync(drive, StepSteer, SteerAttempts, NoticeSteer,
            $"the successor {successor} was not prompted: the steer's id {drive.PromptId} was refused {SteerAttempts.ToString(CultureInfo.InvariantCulture)} times "
            + "and the prompt is not listed; the successor stays empty and live; the next tick resumes at the steer",
            needsAttention: false).ConfigureAwait(false);
    }

    /// <summary>
    /// Step 5: liveness — a finished step after the prompt that is not a failed one (#301's rule) within the
    /// bound (R4's clock); a demonstrably failed first step decides at once, without waiting the bound out.
    /// </summary>
    private static async Task<int?> LivenessStepAsync(Drive drive, CancellationToken cancellationToken)
    {
        Persist(drive, StepLiveness, 0);
        if (await LivenessAsync(drive, cancellationToken).ConfigureAwait(false) is { } failure)
        {
            return await FailedAsync(drive, StepLiveness, 1, NoticeFirstStep,
                $"{failure}; the successor is left as it stands (never archived empty); the next tick resumes at the liveness", drive.SecondMiss).ConfigureAwait(false);
        }

        Persist(drive, StepArchive, 1);
        return null;
    }

    /// <summary>
    /// Step 6: archive the predecessor (Q5: archive only), confirmed by time.archived; a demonstrably running
    /// turn is interrupted after the confirmed archive (the #300 path, a failure noted only). An archive refused
    /// is retried every tick — the verb fails with the reason, the successor works meanwhile.
    /// </summary>
    private static async Task<int?> ArchiveStepAsync(Drive drive, CancellationToken cancellationToken)
    {
        return await ArchiveAsync(drive.Run, cancellationToken).ConfigureAwait(false) is not { } archiveWhy
            ? null
            : await FailedAsync(drive, StepArchive, 1, notice: null,
                $"{archiveWhy}; the successor works meanwhile (K3 routes wakes to it); the next tick retries the archive", needsAttention: false).ConfigureAwait(false);
    }

    /// <summary>
    /// The done row and the run's one plain line (--json keeps stdout to the tick's decision object, already out).
    /// </summary>
    private static async Task<int> DoneAsync(Drive drive)
    {
        Persist(drive, StepDone, 0);
        Run run = drive.Run;
        string generation = run.Spawn.Meta.Generation.ToString(CultureInfo.InvariantCulture);
        await run.Output.WriteLineAsync($"opencode2 succeed: track {run.Track}: succession done: successor {run.Spawn.SuccessorId} "
            + $"(generation {generation}) took its first step; predecessor {run.Spawn.PredecessorId} archived").ConfigureAwait(false);
        return 0;
    }

    /// <summary>
    /// The create's attempts: <see cref="CreateAttempts"/> posts, <see cref="Timing.CreateWait"/> apart, each
    /// confirmed; a confirmation that names another session refuses at once (NotAskedFor — never a retry), and so
    /// does a refusal of the connection. After the last refused post the successor is re-read (the plugin's m4: the
    /// answer may have landed). A refusal of every attempt is the create step's failure, thrown as one
    /// <see cref="LaunchException"/> (notice succession-create, the reason carried).
    /// </summary>
    private static async Task<SessionInfo> CreateAsync(Drive drive, CancellationToken cancellationToken)
    {
        Run run = drive.Run;
        SuccessionSpawn spawn = run.Spawn;
        Exception? last = null;
        for (int attempt = 1; attempt <= CreateAttempts; attempt++)
        {
            try
            {
                SessionInfo created = await run.Client.CreateSessionAsync(spawn.SuccessorId, spawn.Meta, spawn.Directory, V2AgentFile.Name, drive.Provider, drive.Model, cancellationToken).ConfigureAwait(false);
                return await run.Client.ConfirmAsync(created, spawn.SuccessorId, spawn.Meta, spawn.Directory, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is LaunchException { NotAskedFor: true } or LaunchRefusedException)
            {
                throw;
            }
            catch (Exception ex) when (StepFailure(ex))
            {
                last = ex;
                Persist(drive, StepSpawn, attempt, NoticeCreate, Shown(ex));
                if (attempt < CreateAttempts)
                {
                    await Task.Delay(run.Timing.CreateWait, run.Clock, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        try
        {
            if (await run.Read.GetSessionAsync(spawn.SuccessorId, cancellationToken).ConfigureAwait(false) is { } landed)
            {
                return await run.Client.ConfirmAsync(landed, spawn.SuccessorId, spawn.Meta, spawn.Directory, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (StepFailure(ex))
        {
            throw new LaunchException($"the successor {spawn.SuccessorId} exists after the last create attempt, but its confirmation failed: {Shown(ex)}");
        }

        Exception final = last ?? new LaunchException("the server refused every attempt");
        throw new LaunchException($"the successor {spawn.SuccessorId} could not be created in {CreateAttempts.ToString(CultureInfo.InvariantCulture)} attempts ({Shown(final)})");
    }

    /// <summary>
    /// The steer's attempts: <see cref="SteerAttempts"/> posts of the same deterministic id, the waits of
    /// <see cref="Timing.SteerWait"/> apart (the posts span the design's 60 s). Whether the prompt landed is the
    /// step's re-read of the messages. False: every post was refused.
    /// </summary>
    private static async Task<bool> PostSteerAsync(Drive drive, CancellationToken cancellationToken)
    {
        Run run = drive.Run;
        string text = SteerText(run.Spawn, run.Track);
        for (int attempt = 1; attempt <= SteerAttempts; attempt++)
        {
            try
            {
                await run.Client.SteerAsync(run.Spawn.SuccessorId, drive.PromptId, text, cancellationToken).ConfigureAwait(false);
                return true;
            }
            catch (Exception ex) when (StepFailure(ex))
            {
                Persist(drive, StepSteer, attempt, NoticeSteer, Shown(ex));
                if (attempt < SteerAttempts)
                {
                    await Task.Delay(run.Timing.SteerWait, run.Clock, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        return false;
    }

    /// <summary>
    /// The first step's wait (design §3.3's step 5, #301's rule): a finished step after the prompt, with no failed
    /// idle before it, that is not itself a failed step — polled every <see cref="Timing.Poll"/> until
    /// <see cref="Timing.LivenessWait"/> is out. A demonstrably failed first step (a failed idle before any
    /// finished step, or a finished step that failed) returns at once. Null: the successor took its first step. A
    /// poll that cannot be read keeps waiting until the bound (a re-read that never succeeds fails with it, #302's rule).
    /// </summary>
    private static async Task<string?> LivenessAsync(Drive drive, CancellationToken cancellationToken)
    {
        Run run = drive.Run;
        long deadline = run.Clock.GetUtcNow().ToUnixTimeMilliseconds() + (long)run.Timing.LivenessWait.TotalMilliseconds;
        while (true)
        {
            try
            {
                drive.Messages = await run.Read.MessagesAsync(run.Spawn.SuccessorId, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (StepFailure(ex))
            {
                if (run.Clock.GetUtcNow().ToUnixTimeMilliseconds() >= deadline)
                {
                    return $"the successor {run.Spawn.SuccessorId}'s messages could not be re-read ({Shown(ex)})";
                }

                await Task.Delay(run.Timing.Poll, run.Clock, cancellationToken).ConfigureAwait(false);
                continue;
            }

            (int step, int failedIdle) = AfterPrompt(drive.Messages, drive.PromptId);
            if (step >= 0 && !(failedIdle >= 0 && failedIdle < step) && !FailedStep(drive.Messages[step]))
            {
                return null;
            }

            if (failedIdle >= 0 && (step < 0 || failedIdle < step))
            {
                return $"the successor {run.Spawn.SuccessorId}'s first execution failed before a finished step (a failed idle is listed after its succession prompt)";
            }

            if (step >= 0)
            {
                return $"the successor {run.Spawn.SuccessorId}'s first step failed (its finish is an error, or it carries one)";
            }

            if (run.Clock.GetUtcNow().ToUnixTimeMilliseconds() >= deadline)
            {
                string minutes = ((int)run.Timing.LivenessWait.TotalMinutes).ToString(CultureInfo.InvariantCulture);
                return $"the successor {run.Spawn.SuccessorId} took no finished step within {minutes} minutes of its succession prompt";
            }

            await Task.Delay(run.Timing.Poll, run.Clock, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The predecessor's end (design §3.3's step 6, Q5): <c>PATCH archived: true</c> confirmed by a read's
    /// <c>time.archived</c> — a predecessor already archived (the plugin's, or a resume's past archive) is done, a
    /// gone one too; then the demonstrably running turn's interrupt (the #300 path), a failure of that noted only.
    /// Null: archived. A refusal is the archive step's failure, returned as the reason.
    /// </summary>
    private static async Task<string?> ArchiveAsync(Run run, CancellationToken cancellationToken)
    {
        string predecessor = run.Spawn.PredecessorId;
        try
        {
            if (await run.Read.GetSessionAsync(predecessor, cancellationToken).ConfigureAwait(false) is { } found && !found.Archived)
            {
                await run.Client.PatchSessionAsync(predecessor, new JsonObject { ["archived"] = true }, cancellationToken).ConfigureAwait(false);
                if (await run.Read.GetSessionAsync(predecessor, cancellationToken).ConfigureAwait(false) is not { } read || !read.Archived)
                {
                    return $"the archive of the predecessor {predecessor} was not confirmed (no time.archived in the read-back)";
                }
            }
        }
        catch (Exception ex) when (StepFailure(ex))
        {
            return $"the archive of the predecessor {predecessor} was refused ({Shown(ex)})";
        }

        bool active;
        try
        {
            active = await run.Read.IsActiveAsync(predecessor, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (StepFailure(ex))
        {
            active = false;
        }

        if (!active)
        {
            return null;
        }

        try
        {
            _ = await run.Client.InterruptAsync(predecessor, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (StepFailure(ex))
        {
            await run.Error.WriteLineAsync($"lean-worker: the predecessor {predecessor} is archived and still runs a turn; the interrupt failed ({Shown(ex)}); the turn finishes in the archived session (#300's overlap)").ConfigureAwait(false);
        }

        return null;
    }

    /// <summary>
    /// R3's pre-post re-read (design §3.4): whether the predecessor is archived or gone, the plugin path's win. A
    /// re-read that cannot be had is no skip (the step it precedes fails with its own posture).
    /// </summary>
    private static async Task<bool> PredecessorGoneAsync(Run run, CancellationToken cancellationToken)
    {
        try
        {
            SessionInfo? predecessor = await run.Read.GetSessionAsync(run.Spawn.PredecessorId, cancellationToken).ConfigureAwait(false);
            return predecessor?.Archived is not false;
        }
        catch (Exception ex) when (StepFailure(ex))
        {
            return false;
        }
    }

    /// <summary>
    /// The skip line (design §3.3's first failure row: exit 0, the plugin path wins) — plain on the output, a note
    /// on the error when --json prints its object and the output is closed to the ladder's lines.
    /// </summary>
    private static async Task<int> SkippedAsync(Run run)
    {
        const string Reason = "the predecessor is archived or gone (the plugin path got there first; the plugin path wins)";
        if (ReferenceEquals(run.Output, TextWriter.Null))
        {
            await run.Error.WriteLineAsync($"lean-worker opencode2 succeed: skipped: {Reason}").ConfigureAwait(false);
            return 0;
        }

        await run.Output.WriteLineAsync($"opencode2 succeed: track {run.Track}: skip: {Reason}").ConfigureAwait(false);
        return 0;
    }

    /// <summary>
    /// A failed step's posture (R4 as amended): the row carries the step, the notice and the reason; the verb exits
    /// 2 with the reason. Nothing is retried here — the next tick resumes the ladder at its step.
    /// </summary>
    private static async Task<int> FailedAsync(Drive drive, string step, int attempts, string? notice, string reason, bool needsAttention)
    {
        Persist(drive, step, attempts, notice, reason, needsAttention);
        string shown = needsAttention ? $"{reason} (needs-attention: a previous run of this successor missed its first step too)" : reason;
        string prefix = notice is { } named ? $"failed: {step} ({named}): " : $"failed: {step}: ";
        await drive.Run.Error.WriteLineAsync($"lean-worker opencode2 succeed: {prefix}{shown}").ConfigureAwait(false);
        return 2;
    }

    /// <summary>
    /// Writes the row of a step on the way (no notice, no reason).
    /// </summary>
    private static void Persist(Drive drive, string step, int attempts) =>
        SuccessionState.WriteFile(drive.StatePath, drive.Row.With(drive.Run.Clock, step, attempts));

    /// <summary>
    /// Writes the row of a failed step (its notice and reason; needs-attention on the second missed first step).
    /// </summary>
    private static void Persist(Drive drive, string step, int attempts, string? notice, string? reason, bool needsAttention = false) =>
        SuccessionState.WriteFile(drive.StatePath, drive.Row.With(drive.Run.Clock, step, attempts, notice, reason, needsAttention));

    /// <summary>
    /// The steer's text (WP-L4's shape: directive, digest, handoff pointer — no chatter): the succession named, the
    /// handoff to read first, and the next round when the declaration carried one.
    /// </summary>
    internal static string SteerText(SuccessionSpawn spawn, string track)
    {
        string generation = spawn.Meta.Generation.ToString(CultureInfo.InvariantCulture);
        string text = $"lean-worker: this session succeeds orchestrator session {spawn.PredecessorId} (track {track}, generation {generation}), "
            + $"which reached its context line and wrote its handoff. Read the handoff {spawn.HandoffPath} first, then go on from its next step.";
        return spawn.NextRound is { } round ? $"{text} The next round: {round}." : text;
    }

    /// <summary>
    /// R3's rule's "provider/model" as the agent file's and the create body's two parts; a reference of no slash
    /// names no provider (the agent file takes no model line, the create body no model key — the server's default).
    /// </summary>
    private static (string? Provider, string? Model) SplitModel(string? modelRef)
    {
        if (string.IsNullOrEmpty(modelRef))
        {
            return (null, null);
        }

        int slash = modelRef.IndexOf('/', StringComparison.Ordinal);
        return slash > 0 ? (modelRef[..slash], modelRef[(slash + 1)..]) : (null, modelRef);
    }

    /// <summary>
    /// Where the succession prompt sits in a message read (-1: not listed), and after it the first finished step
    /// and the first failed idle (the plugin's afterPrompt, M2).
    /// </summary>
    private static (int Step, int FailedIdle) AfterPrompt(IReadOnlyList<JsonObject> messages, string promptId)
    {
        int prompt = IndexOfId(messages, promptId);
        int step = -1;
        int failedIdle = -1;
        for (int i = prompt + 1; prompt >= 0 && i < messages.Count; i++)
        {
            JsonObject m = messages[i];
            if (step < 0 && Finished(m))
            {
                step = i;
            }

            if (failedIdle < 0 && Json.Str(m, "type") is "idle" && Json.Str(m, "outcome") is "failed")
            {
                failedIdle = i;
            }
        }

        return (step, failedIdle);
    }

    /// <summary>
    /// A finished assistant message (the plugin's finished, SessionFollower's rule): one step.
    /// </summary>
    private static bool Finished(JsonObject m) =>
        Json.Str(m, "type") is "assistant" && Json.Str(m, "id") is { Length: > 0 } && Json.Str(m, "finish") is not null;

    /// <summary>
    /// A finished step that failed (the plugin's failedStep): its finish is <c>error</c>, or it carries an error.
    /// </summary>
    private static bool FailedStep(JsonObject m) =>
        Json.Str(m, "finish") is "error" || (m.TryGetPropertyValue("error", out JsonNode? error) && error is not null);

    private static int IndexOfId(IReadOnlyList<JsonObject> messages, string id)
    {
        for (int i = 0; i < messages.Count; i++)
        {
            if (string.Equals(Json.Str(messages[i], "id"), id, StringComparison.Ordinal))
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>
    /// Whether an exception is one step of the ladder's own failures (the failure posture, exit 2), not a refusal
    /// of the connection (exit 8, propagated) and not a cancelled wait (propagated).
    /// </summary>
    private static bool StepFailure(Exception ex)
    {
        return ex is LaunchException or HttpRequestException or IOException or TaskCanceledException
            or UnauthorizedAccessException or InvalidOperationException;
    }

    private static string Shown(Exception ex) => LaunchException.ShownOf(ex);
}
