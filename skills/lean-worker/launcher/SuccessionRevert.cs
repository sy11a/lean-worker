// The revert-restart arm (spec R9, design §4 slice 1 — the #491 revert seam): the PRIMARY succession path the
// `succeed` verb executes when the plan's decision is a Revert. The launcher-side triple — the pending-prompt row
// persisted and verified FIRST, then stage on the message listing's OLDEST ROW whatever its type, commit, and the
// synthetic prompt salted with the boundary target — keeps the SAME session alive under its own id; no successor is
// spawned, nothing is archived, and the loop guard does not bound it (a revert is not a spawn). The landed fallback
// ladder (R3/R7, SuccessionLadder) stands UNCHANGED behind this arm: every failed rung hands over to it with the
// plan's spawn plan, and the handover retires the pending-prompt row (the invariant: the row survives the arm only
// in its authoritative pending-prompt state — the commit happened and the prompt is still owed).
//
// The busy 409 (SessionBusyError) is a TYPED outcome ridden out, not fatal: the refused call is retried after the
// session goes idle, bounded by the ride-out bound — one bound for the whole attempt's pre-commit phase, sized so
// that tick latency + ride-out stays SHORTER than the plugin hold window (R9's REQUIRED invariant, amended r4 and
// corrected by the re-review 4's follow-up 1: the invariant is tick-latency + ride-out < hold, not "expiry
// strictly implies the attempt is over"; while the attempt is inside its ride-out the hold still stands, and the
// plugin cannot spawn against a mid-flight revert). The prompt retries (after a commit) need no hold coverage: the
// collapsed listing already stands the plugin down by its revert detection.

using System.Globalization;
using System.Text.Json.Nodes;

namespace LeanWorker;

internal static class SuccessionRevert
{
    /// <summary>
    /// The state row's <c>step</c> while the triple runs, and while the row is authoritative for the
    /// commit-succeeded-prompt-failed rung.
    /// </summary>
    public const string StepRevert = "revert";
    public const string StepPendingPrompt = "pending-prompt";

    /// <summary>
    /// The rung causes the (e) park names — the vocabulary this slice finalizes (R9 (e): "the cause naming the
    /// revert rung"). A park whose cause is one of these makes the next tick select the fallback spawn directly and
    /// never another revert attempt; an older park of any other cause does not decide the arm.
    /// </summary>
    public const string CauseStage = "revert-stage";
    public const string CauseCommit = "revert-commit";
    public const string CausePrompt = "revert-prompt";

    /// <summary>
    /// The needs-attention park's notice (the pending prompt not delivered past the retries — the session idles
    /// empty and an operator word or a wake restarts it, R9 (d)).
    /// </summary>
    public const string NoticePendingPrompt = "succession-pending-prompt";

    /// <summary>
    /// Whether a park's cause names a revert rung: the narrowed park-wins precedence (the re-review 4's follow-up
    /// 2) — the park wins over a pending-prompt row, and the tick skips the revert, only on these causes.
    /// </summary>
    public static bool NamesRevertRung(string? cause) => cause is CauseStage or CauseCommit or CausePrompt;

    /// <summary>
    /// The arm's numbers. The ride-out is ONE bound for the attempt's pre-commit phase (the stage and the commit
    /// share its deadline); with the tick's 30 s census cadence (lw-runs-waits G1) it keeps tick latency + ride-out
    /// at 60 s, under the plugin hold window's default 90 s — the relation the plugin-obligations slice
    /// config-checks when it finalizes the numbers. The prompt retries reuse the ladder's steer numbers (three
    /// posts over 90 s worst case) and stay inside the hold window; the collapsed listing already stood the plugin
    /// down, so they need no hold coverage.
    /// </summary>
    public const int ClearAttempts = 2;
    internal sealed record Timing(TimeSpan RideOut, TimeSpan RideOutPoll, int PromptAttempts, TimeSpan PromptWait)
    {
        internal static readonly Timing Default = new(
            RideOut: TimeSpan.FromSeconds(30),
            RideOutPoll: TimeSpan.FromSeconds(2),
            PromptAttempts: SuccessionLadder.SteerAttempts,
            PromptWait: SuccessionLadder.SteerWait);
    }

    /// <summary>
    /// One arm run: the verified client (the writes), the read model (the re-reads), the fallback's spawn plan (null
    /// on a resume — a resume's fallback re-derives through the plan), the track, the state row's path (null when no
    /// state root is known: the persist cannot verify and the arm refuses), the clock, the waits, the two writers
    /// and whether the run is the --json one (the resume prints its own object then; the fresh arm prints plain
    /// lines only — the plan's decision object is the tick's), and the dry-run flag (a resume decides and prints,
    /// and mutates nothing).
    /// </summary>
    internal sealed record Run(Opencode2Api Client, ISuccessionApi Read, SuccessionSpawn? Spawn, string Track, string? StatePath,
        TimeProvider Clock, Timing Timing, TextWriter Output, TextWriter Error, bool Json = false, bool DryRun = false);

    /// <summary>
    /// What one fresh-arm run ended as: <see cref="FellBack"/> names the rungs that hand over to the landed ladder
    /// (the command runs it, with <see cref="Reason"/> as the handover's reason — the fallback's --json object's
    /// reason too); every other outcome carries its own exit (0 reverted, 2 failed or parked) and the reason the
    /// verb's plain line or the row carries.
    /// </summary>
    internal sealed record ArmResult(bool FellBack, string Reason, int Exit)
    {
        public static ArmResult HandOver(string reason) => new(FellBack: true, reason, Exit: 0);

        public static ArmResult Done(string reason) => new(FellBack: false, reason, Exit: 0);

        public static ArmResult Failed(string reason) => new(FellBack: false, reason, Exit: 2);
    }

    // ------------------------------------------------------------------------------------------------------------
    // The fresh attempt (the plan decided Revert; the spawn plan rides along).

    /// <summary>
    /// The arm's rungs, in order: the fresh listing → the oldest row (whatever its type) → the authoritative
    /// pending-prompt row persisted and read-back verified (THIS attempt's ids) → stage (the busy 409 ridden out; a
    /// wrong answer — a boundary on another message — clears before the handover too) → commit (ridden out; refused
    /// past the ride-out clears the boundary before the handover) → the target verified gone → the prompt (only if
    /// gone; the row stays authoritative when it is not delivered) → the row retired.
    /// Never throws for a rung's own failure; a refusal of the connection (exit 8) and a shape error of an answer
    /// propagate (a left row self-heals on the next tick's resume: the target still listed and no boundary staged
    /// drops it). The one result line is the arm's own (reverted on the output, a failure or the handover on the
    /// error), as the ladder's are.
    /// </summary>
    public static async Task<ArmResult> RunAsync(Run run, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArmResult result = await RunRungsAsync(run, cancellationToken).ConfigureAwait(false);
        await ReportAsync(run, result).ConfigureAwait(false);
        return result;
    }

    /// <summary>
    /// The result line of a fresh attempt (the resume prints through <see cref="PrintAsync"/> itself): a handover
    /// note and a failure on the error, the reverted line on the output — under --json the output is
    /// <see cref="TextWriter.Null"/> and the plan's decision object plus the handover's speak.
    /// </summary>
    private static async Task ReportAsync(Run run, ArmResult result)
    {
        if (result.FellBack)
        {
            await run.Error.WriteLineAsync($"lean-worker opencode2 succeed: the revert arm handed over to the fallback ladder: {result.Reason}").ConfigureAwait(false);
        }
        else if (result.Exit is 0)
        {
            await run.Output.WriteLineAsync($"opencode2 succeed: track {run.Track}: reverted: {result.Reason}").ConfigureAwait(false);
        }
        else
        {
            await run.Error.WriteLineAsync($"lean-worker opencode2 succeed: failed: {StepRevert}: {result.Reason}").ConfigureAwait(false);
        }
    }

    private static async Task<ArmResult> RunRungsAsync(Run run, CancellationToken cancellationToken)
    {
        SuccessionSpawn spawn = run.Spawn ?? throw new InvalidOperationException("the revert arm runs on a spawn plan");
        string session = spawn.PredecessorId;

        string target = await OldestRowAsync(run, session, cancellationToken).ConfigureAwait(false);
        string promptId = SessionMeta.RevertPromptId(session, target);

        // The authoritative row FIRST (R9 (d), r3): no commit without the verified row on disk — a state root can be
        // absent (the path null, WriteFile a silent no-op) and a swallowed write leaves a stale row; the read-back
        // checks THIS attempt's session, target and prompt id (the re-review 4's follow-up 3). A persist failure
        // refuses the whole arm to the fallback (no boundary was staged, so there is nothing to clean).
        PersistPending(run, session, target, promptId, spawn);
        if (!RowVerified(run.StatePath, session, target, promptId))
        {
            return ArmResult.HandOver($"the pending-prompt row for {session} (target {target}) could not be written and verified, so no commit happens without it (R9 (d)); the fallback ladder runs");
        }

        if (await StageAndCommitAsync(run, session, target, cancellationToken).ConfigureAwait(false) is { } held)
        {
            return held;
        }

        // The commit answered: the prompt goes ONLY IF the target is gone from the listing (R9 (d), amended r4 — the
        // prompt never goes into a session the commit never reverted).
        (bool gone, string? goneWhy) = await TargetGoneAsync(run, session, target, cancellationToken).ConfigureAwait(false);
        if (!gone)
        {
            return ArmResult.Failed($"the commit of {session} answered but the boundary target {target} is still listed ({goneWhy ?? "the listing still carries it"}); no prompt goes and the pending-prompt row stands for the next tick's resume");
        }

        await ClearStaleParkAsync(run, session, cancellationToken).ConfigureAwait(false);
        return await PromptAsync(run, session, target, promptId, spawn, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The stage and the commit rungs (the attempt's pre-commit phase, under ONE shared ride-out deadline): the busy
    /// 409 ridden out; a wrong-answer stage — the 200 stood the boundary on ANOTHER message than the one asked for —
    /// and a refused commit both go through the clear-before-fallback rung (a boundary stands, the fallback must not
    /// spawn under it); a plain refusal hands over with nothing to clean (no boundary was staged). Null says the
    /// triple held and the arm proceeds to the prompt.
    /// </summary>
    private static async Task<ArmResult?> StageAndCommitAsync(Run run, string session, string target, CancellationToken cancellationToken)
    {
        long deadline = DeadlineOf(run.Clock, run.Timing.RideOut);
        (RevertCall stage, string? stageWhy) = await RideOutAsync(run, session, deadline,
            async () => await run.Client.StageRevertAsync(session, target, cancellationToken).ConfigureAwait(false),
            staged => staged is { } s && !string.Equals(s.MessageId, target, StringComparison.Ordinal)
                ? $"the stage answered a boundary on {s.MessageId}, not the target {target} it was asked for"
                : null,
            cancellationToken).ConfigureAwait(false);
        if (stage is RevertCall.WrongAnswer)
        {
            // The wrong-answer stage: the 200 came back with the boundary on ANOTHER message than the one asked for —
            // a boundary DOES stand (on that other message), and the fallback must not spawn under it. The
            // clear-before-fallback rung DELETEs it, confirms `revert` null and retires the row before the handover —
            // the same path the refused-commit rung takes.
            return await ClearAndHandOverAsync(run, session, "stage", stageWhy ?? "the stage answered a boundary on another target", cancellationToken).ConfigureAwait(false);
        }

        if (stage is not RevertCall.Done)
        {
            RetirePending(run);
            return ArmResult.HandOver($"the stage of the boundary on {target} did not hold ({stageWhy ?? "refused"}); nothing was staged and nothing needs cleanup; the fallback ladder runs");
        }

        (RevertCall commit, string? commitWhy) = await RideOutAsync(run, session, deadline,
            async () => await run.Client.CommitRevertAsync(session, cancellationToken).ConfigureAwait(false),
            _ => null, cancellationToken).ConfigureAwait(false);
        if (commit is RevertCall.Done)
        {
            return null;
        }

        // The refused-commit rung (R9): the boundary stands — it withholds children's finish replies — so the
        // clear-before-fallback rung DELETEs it, confirms `revert` null, and retires the row before the handover.
        // A clear that fails is retried, and a clear that still fails leaves the row standing for the next tick's
        // resume (which finishes or clears) and refuses the fallback: no spawn under a standing boundary.
        return await ClearAndHandOverAsync(run, session, "commit", commitWhy ?? "refused", cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The listing's OLDEST ROW, whatever its type (R9's rule as amended r3 — not "the first user message": the
    /// succession prompt is delivered by the synthetic route, so a second life's oldest row IS that synthetic
    /// prompt, and a real first life's oldest row is often a switch row). A listing that cannot be finished
    /// propagates; an empty one, or an oldest row without an id, refuses the arm (a shape error, fail loud — the
    /// world changed under the arm).
    /// </summary>
    private static async Task<string> OldestRowAsync(Run run, string session, CancellationToken cancellationToken)
    {
        IReadOnlyList<JsonObject> messages = await run.Read.MessagesAsync(session, cancellationToken).ConfigureAwait(false);
        if (messages.Count is 0)
        {
            throw new LaunchException($"the listing of {session} is empty, so no boundary target can be chosen (R9 stages on the listing's oldest row, whatever its type)");
        }

        return Json.Str(messages[0], "id") is { Length: > 0 } oldest
            ? oldest
            : throw new LaunchException($"the oldest message of {session} carries no id, so the boundary target cannot be named");
    }

    // ------------------------------------------------------------------------------------------------------------
    // The resume (a pendingPrompt row on disk: the next tick's first act, before the plan — on the emptied session
    // the plan's own signal no longer holds, and the row is the state bullet's ONE authoritative exception).

    /// <summary>
    /// The next tick's branch on the row AND the listing (R9 (d), amended r4): the prompt goes ONLY IF the boundary
    /// target is GONE from the listing; a boundary still staged on the listed target finishes the run (the commit
    /// retried) or is cleared; a boundary staged on ANOTHER message than the row's target is not this attempt's — the
    /// verb fails and it is LEFT STANDING (the boundary-target check, the slice-1 review's follow-up); with no
    /// boundary the row is dropped outright and the ordinary re-derived arms take over. A revert-named park wins over
    /// the row (the narrowed precedence, follow-up 2) and drops it; a park of an older cause does not. Returns null
    /// when the row was dropped and the ordinary plan decides; otherwise the verb's exit, with the decision already
    /// printed (the object under --json, the line plain).
    /// </summary>
    public static async Task<int?> ResumeAsync(Run run, PendingPrompt pending, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(pending);

        (SessionInfo? read, int? headExit) = await ResumeHeadAsync(run, pending, cancellationToken).ConfigureAwait(false);
        if (headExit is { } head)
        {
            return head;
        }

        if (read is null)
        {
            // The row was dropped (the session is gone, or a revert-named park won): the ordinary arms re-derive.
            return null;
        }

        IReadOnlyList<JsonObject> messages;
        try
        {
            messages = await run.Read.MessagesAsync(pending.Session, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (StepFailure(ex))
        {
            await run.Error.WriteLineAsync(FailLine($"the pending-prompt row for {pending.Session} (target {pending.Target}) stands but the listing could not be read ({Shown(ex)}); the row stands and the next tick retries")).ConfigureAwait(false);
            return 2;
        }

        bool targetGone = IndexOfId(messages, pending.Target) < 0;
        if (run.DryRun)
        {
            // A dry-run decides and prints, and mutates nothing: the branch the real run would take — including the
            // foreign-boundary one (the boundary-target check): the operator's boundary is named, never an action on it.
            string would;
            if (targetGone)
            {
                would = $"the boundary target {pending.Target} is gone from the listing, so the commit happened; a real run would send the pending prompt {pending.Attempt} and retire the row (R9 (d))";
            }
            else if (ForeignBoundary(read, pending.Target))
            {
                would = $"the boundary target {pending.Target} is still listed, but the boundary staged on {pending.Session} names {StagedBoundaryId(read.Revert) ?? "no readable message id"}, not the row's target: the boundary is not the launcher's and is LEFT STANDING for the operator; a real run would drop the row and fail (R9 (d))";
            }
            else
            {
                would = $"the boundary target {pending.Target} is still listed, so the commit never happened; a real run would finish the staged boundary (retry the commit) or clear it, then drop the row (R9 (d))";
            }

            await PrintAsync(run, pending.Session, $"{would} (dry run)", needsAttention: false, resume: true).ConfigureAwait(false);
            return 0;
        }

        if (targetGone)
        {
            return await ResumePromptAsync(run, read, pending, cancellationToken).ConfigureAwait(false);
        }

        return await ResumeListedAsync(run, read, pending, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The resume's head: the project seeding, the row session's read (fail closed on a read that fails — the row
    /// stands and the next tick retries), the gone-session drop, and the park precedence (narrowed, follow-up 2).
    /// A non-null exit is the verb's; read null with no exit says the row was dropped and the ordinary arms take
    /// over; read non-null says the arm proceeds.
    /// </summary>
    private static async Task<(SessionInfo? Read, int? Exit)> ResumeHeadAsync(Run run, PendingPrompt pending, CancellationToken cancellationToken)
    {
        string session = pending.Session;

        // The resume starts from a BARE id (the row's session) — L6's rule: the project context must be learned
        // from a list answer before the first by-id call, or the server answers a scaffold row (null metadata,
        // null location) that the read refuses. The two listings teach the map (the real client) everything it
        // needs for the session's by-id reads below; a session in no listing is one the server does not hold
        // (404 → the drop below), and a listing that cannot be finished propagates.
        await SeedAsync(run, cancellationToken).ConfigureAwait(false);

        SessionInfo? read;
        try
        {
            read = await run.Read.GetSessionAsync(session, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (StepFailure(ex))
        {
            // Fail closed: the row is authoritative and the session may be mid-something; the next tick retries.
            await run.Error.WriteLineAsync(FailLine($"the pending-prompt row for {session} (target {pending.Target}) stands but the session could not be read ({Shown(ex)}); the row stands and the next tick retries")).ConfigureAwait(false);
            return (null, 2);
        }

        if (read is null)
        {
            // The session is gone: the row can never retire on it. Drop it and let the ordinary arms re-derive.
            RetirePending(run);
            await run.Error.WriteLineAsync(NoteLine($"the pending-prompt row's session {session} is gone; the row was dropped and the ordinary arms re-derive")).ConfigureAwait(false);
            return (null, null);
        }

        // The park precedence, narrowed (follow-up 2): a revert-named park wins — the row is dropped and the plan
        // selects the fallback spawn directly. An older park (a no-handoff park from an earlier life) does NOT drop
        // a row whose commit already happened; the row's arm proceeds and the stale park is cleared with the prompt.
        if (ParkWins(read))
        {
            RetirePending(run);
            await run.Error.WriteLineAsync(NoteLine($"reloadFailed on {session} names the revert rung \"{ContextLine.Escape(TrackCandidate.Of(read).ReloadFailedCause ?? "unknown")}\" (R9 (e)): the pending-prompt row was dropped and the fallback ladder runs (follow-up 2: the park wins)")).ConfigureAwait(false);
            return (null, null);
        }

        return (read, null);
    }

    /// <summary>
    /// The resume's project seeding (L6): every page of the live and the archived listings, so the client's learned
    /// map holds the row session's project before the resume's first by-id read. Reads are not verified against a
    /// model — this teaches, it does not decide.
    /// </summary>
    private static async Task SeedAsync(Run run, CancellationToken cancellationToken)
    {
        foreach (bool archived in new[] { false, true })
        {
            string? cursor = null;
            for (int page = 0; page < SuccessionPlan.MaxPages; page++)
            {
                SessionPage listing = archived
                    ? await run.Read.ListArchivedSessionsAsync(cursor, cancellationToken).ConfigureAwait(false)
                    : await run.Read.ListSessionsAsync(cursor, cancellationToken).ConfigureAwait(false);
                cursor = listing.Next;
                if (cursor is null || listing.Sessions.Count is 0)
                {
                    break;
                }
            }
        }
    }

    /// <summary>
    /// Whether a revert-named park wins over the pending-prompt row (R9 (e) as narrowed by the re-review 4's
    /// follow-up 2): the session is parked AND the cause names a revert rung. An older park of any other cause — a
    /// no-handoff park from an earlier life — does not win: the row's arm proceeds after a successful commit, and
    /// the stale park is cleared with the prompt.
    /// </summary>
    private static bool ParkWins(SessionInfo read)
    {
        if (read.Metadata is null)
        {
            return false;
        }

        TrackCandidate candidate = TrackCandidate.Of(read);
        return candidate.ReloadFailed && NamesRevertRung(candidate.ReloadFailedCause);
    }

    /// <summary>
    /// The staged boundary's target message id, read LENIENTLY off the session row's <c>revert</c> (the shape the
    /// #491 probe measured, <c>{messageID, files}</c>): the <c>messageID</c> string, null when the row names none
    /// readable — read leniently like every key the launcher reads no stricter shape of, since a boundary whose id
    /// cannot be read is not one the launcher can claim.
    /// </summary>
    private static string? StagedBoundaryId(JsonNode? revert) => revert is JsonObject row ? Json.Str(row, "messageID") : null;

    /// <summary>
    /// Whether the boundary standing on <paramref name="read"/> is NOT provably this attempt's: a boundary stands
    /// (the row's <c>revert</c> is non-null) whose <c>messageID</c> is missing or names another message than
    /// <paramref name="target"/> — an operator-staged boundary, which the launcher never commits or clears (the
    /// boundary-target check, the slice-1 review's follow-up).
    /// </summary>
    private static bool ForeignBoundary(SessionInfo read, string target) =>
        read.Revert is not null && !string.Equals(StagedBoundaryId(read.Revert), target, StringComparison.Ordinal);

    /// <summary>
    /// The resume's branch when the boundary target is STILL LISTED (the commit never happened): a boundary still
    /// staged on the row (the verb died between the stage and the commit, or a clear failed last time) finishes the
    /// run — the commit retried, on success the prompt arm in the same tick; a refused one is cleared before the row
    /// is dropped. A boundary standing on ANOTHER message than the row's target — or one whose message id cannot be
    /// read — is not this attempt's (an operator-staged boundary): it is never committed or cleared; the row retires
    /// (its arm could never act on it) and the verb fails with the boundary LEFT STANDING for the operator (the
    /// boundary-target check, the slice-1 review's follow-up). With no boundary the row is dropped outright and the
    /// ordinary re-derived arms take over. The row is never cleared while the launcher's own boundary stands.
    /// </summary>
    private static async Task<int?> ResumeListedAsync(Run run, SessionInfo read, PendingPrompt pending, CancellationToken cancellationToken)
    {
        string session = pending.Session;
        if (read.Revert is null)
        {
            RetirePending(run);
            await run.Error.WriteLineAsync(NoteLine($"the pending-prompt row's target {pending.Target} is still listed with no boundary staged on {session}: the commit never happened; the row was dropped and the ordinary arms re-derive (R9 (d))")).ConfigureAwait(false);
            return null;
        }

        if (ForeignBoundary(read, pending.Target))
        {
            // The boundary-target check (the slice-1 review's follow-up): a boundary on ANOTHER message — or one whose
            // message id is unreadable — is not proven this attempt's, and the only staged boundary the launcher may
            // commit or clear is its own. Committing would tear the operator's staged state down; clearing it is not
            // the launcher's call either. The row retires (a row whose target never leaves the listing would resume
            // into this same refusal forever) and the verb fails; the boundary stands for the operator.
            string staged = StagedBoundaryId(read.Revert) ?? "no readable message id";
            RetirePending(run);
            await run.Error.WriteLineAsync(FailLine($"the pending-prompt row's target {pending.Target} of {session} is still listed, but the boundary staged on it names {staged}, not the row's target: the boundary is not the launcher's and is LEFT STANDING for the operator — never committed, never cleared; the row was dropped (R9 (d))")).ConfigureAwait(false);
            return 2;
        }

        long deadline = DeadlineOf(run.Clock, run.Timing.RideOut);
        (RevertCall commit, string? why) = await RideOutAsync(run, session, deadline,
            async () => await run.Client.CommitRevertAsync(session, cancellationToken).ConfigureAwait(false), _ => null, cancellationToken).ConfigureAwait(false);
        if (commit is not RevertCall.Done)
        {
            return await ClearAndDropAsync(run, read, why ?? "refused", cancellationToken).ConfigureAwait(false);
        }

        (bool gone, string? goneWhy) = await TargetGoneAsync(run, session, pending.Target, cancellationToken).ConfigureAwait(false);
        if (!gone)
        {
            await run.Error.WriteLineAsync(FailLine($"the finished commit of {session} answered but the boundary target {pending.Target} is still listed ({goneWhy ?? "the listing still carries it"}); no prompt goes and the row stands for the next tick")).ConfigureAwait(false);
            return 2;
        }

        await ClearStaleParkAsync(run, session, cancellationToken).ConfigureAwait(false);
        return await ResumePromptAsync(run, read, pending, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The resume's prompt arm: the prompt may already be listed (a previous run's answer was lost — then no post at
    /// all); otherwise the prompt is retried within the hold window's bound, and past the retries the rung parks
    /// needs-attention and DROPS the row (the re-review 4's follow-up 4, the adopted recommendation: a later tick
    /// must not send "continue from the handoff" into a session the operator already restarted).
    /// </summary>
    private static async Task<int> ResumePromptAsync(Run run, SessionInfo read, PendingPrompt pending, CancellationToken cancellationToken)
    {
        string session = pending.Session;
        string text = PromptText(run.Track, TrackCandidate.Of(read).Generation, pending.Handoff, NextRoundOf(run, pending.Handoff));

        if (await PromptDeliveredAsync(run, session, pending.Attempt, text, attempts: run.Timing.PromptAttempts, cancellationToken).ConfigureAwait(false))
        {
            await ClearStaleParkAsync(run, session, cancellationToken).ConfigureAwait(false);
            RetirePending(run);
            await PrintAsync(run, session,
                $"the pending prompt {pending.Attempt} of {session} is delivered (the commit had emptied the session; the boundary target {pending.Target} is gone from the listing); the pending-prompt row is retired (R9 (d))",
                needsAttention: false, resume: true).ConfigureAwait(false);
            return 0;
        }

        // The needs-attention park: the row does NOT survive it (follow-up 4) — the notice row stands for `status`
        // and no later tick sends the prompt off the dropped row.
        string reason = $"the pending prompt {pending.Attempt} of {session} was not delivered in {run.Timing.PromptAttempts.ToString(CultureInfo.InvariantCulture)} attempts after the commit emptied it (the boundary target {pending.Target} is gone from the listing); the session idles empty, the handoff file keeps the declaration, and an operator word or a wake restarts it";
        SuccessionState.WriteFile(run.StatePath, new SuccessionState(SuccessionState.SchemaName, run.Track, session, session,
            StepPendingPrompt, run.Timing.PromptAttempts, NoticePendingPrompt, reason, NeedsAttention: true, SuccessionState.IsoTime(run.Clock)));
        if (run.Json)
        {
            // The park prints the same decision object the other terminal dispositions print (needsAttention true),
            // so the tick reads a consistent last object; plain mode keeps its one failure line on the error.
            await PrintAsync(run, session, reason, needsAttention: true, resume: true).ConfigureAwait(false);
        }

        await run.Error.WriteLineAsync(FailLine(reason + " (needs-attention: the pending-prompt row was dropped with the park, so no later tick prompts a session the operator may have restarted)")).ConfigureAwait(false);
        return 2;
    }

    // ------------------------------------------------------------------------------------------------------------
    // The rungs' shared pieces.

    /// <summary>
    /// One revert call ridden out (R9's failure posture): the busy 409 is retried after the session goes idle —
    /// polled every <see cref="Timing.RideOutPoll"/> until the attempt's shared <paramref name="deadline"/> — and a
    /// refusal (any other HTTP error) or the bound's end returns refused. The extra check lets a caller refuse on an
    /// answer that came back wrong (a boundary on another target than the one asked for) as
    /// <see cref="RevertCall.WrongAnswer"/> — a boundary stands there, so the caller clears before any fallback step.
    /// Each retry is paced one <see cref="Timing.RideOutPoll"/> from the call before it, so a busy answer whose
    /// active read says idle — <see cref="WaitIdleAsync"/> returns true at once — cannot spin the loop hot to the
    /// bound (the re-review's follow-up: the busy ride-out must not hammer the route).
    /// </summary>
    private static async Task<(RevertCall Outcome, string? Reason)> RideOutAsync(Run run, string session, long deadline,
        Func<Task<RevertResult>> call, Func<SessionRevert?, string?>? wrongAnswer, CancellationToken cancellationToken)
    {
        while (true)
        {
            RevertResult result = await call().ConfigureAwait(false);
            if (result.Outcome is RevertCall.Done)
            {
                if (wrongAnswer?.Invoke(result.Staged) is { } wrong)
                {
                    return (RevertCall.WrongAnswer, wrong);
                }

                return (RevertCall.Done, null);
            }

            if (result.Outcome is RevertCall.Refused)
            {
                return (RevertCall.Refused, result.Reason);
            }

            if (run.Clock.GetUtcNow().ToUnixTimeMilliseconds() >= deadline
                || !await WaitIdleAsync(run, session, deadline, cancellationToken).ConfigureAwait(false))
            {
                return (RevertCall.Refused, $"the session stayed busy past the ride-out bound ({result.Reason})");
            }

            // The pace before each retry (the re-review's follow-up): one poll's wait even when the active read
            // answered idle at once, so the loop advances by RideOutPoll steps instead of spinning to the deadline.
            await Task.Delay(run.Timing.RideOutPoll, run.Clock, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The wait for the session to go idle, bounded by the attempt's shared deadline (R9: the refused call is retried
    /// after the session goes idle, bounded). A read that fails keeps waiting until the bound.
    /// </summary>
    private static async Task<bool> WaitIdleAsync(Run run, string session, long deadline, CancellationToken cancellationToken)
    {
        while (run.Clock.GetUtcNow().ToUnixTimeMilliseconds() < deadline)
        {
            try
            {
                if (!await run.Read.IsActiveAsync(session, cancellationToken).ConfigureAwait(false))
                {
                    return true;
                }
            }
            catch (Exception ex) when (StepFailure(ex))
            {
                // An unreadable active state keeps waiting until the bound (the retry decides).
            }

            await Task.Delay(run.Timing.RideOutPoll, run.Clock, cancellationToken).ConfigureAwait(false);
        }

        return false;
    }

    /// <summary>
    /// Whether the boundary target is GONE from a fresh listing (the prompt's only permission, R9 (d)): a read that
    /// fails is not "gone" (fail closed — no prompt on an unreadable listing).
    /// </summary>
    private static async Task<(bool Gone, string? Why)> TargetGoneAsync(Run run, string session, string target, CancellationToken cancellationToken)
    {
        try
        {
            IReadOnlyList<JsonObject> messages = await run.Read.MessagesAsync(session, cancellationToken).ConfigureAwait(false);
            return IndexOfId(messages, target) < 0
                ? (true, null)
                : (false, "the fresh listing still carries the target");
        }
        catch (Exception ex) when (StepFailure(ex))
        {
            return (false, Shown(ex));
        }
    }

    /// <summary>
    /// The prompt arm of a fresh attempt (the commit succeeded and the target is verified gone): the prompt is
    /// posted with THIS life's salted id, retried like the ladder's steer; delivered, the row retires and the
    /// session continues in place; not delivered, the row STAYS authoritative (the commit happened — the prompt is
    /// owed) and the next tick's resume sends it prompt-only-if-gone.
    /// </summary>
    private static async Task<ArmResult> PromptAsync(Run run, string session, string target, string promptId, SuccessionSpawn spawn, CancellationToken cancellationToken)
    {
        string text = PromptText(run.Track, spawn.Meta.Generation, spawn.HandoffPath, spawn.NextRound);
        if (await PromptDeliveredAsync(run, session, promptId, text, attempts: run.Timing.PromptAttempts, cancellationToken).ConfigureAwait(false))
        {
            RetirePending(run);
            return ArmResult.Done($"the session {session} was reverted to its start under its own id (the boundary target {target} is gone from the listing) and the prompt {promptId} was delivered from the handoff; the session continues in place (R9)");
        }

        return ArmResult.Failed($"the commit emptied {session} but the prompt {promptId} was not delivered in {run.Timing.PromptAttempts.ToString(CultureInfo.InvariantCulture)} attempts; the pending-prompt row stands (authoritative for this rung) and the next tick sends it prompt-only-if-gone (R9 (d))");
    }

    /// <summary>
    /// Whether the prompt is listed already (a previous post's answer was lost — then no post at all, the ladder's
    /// steer rule) or lands within <paramref name="attempts"/> posts of the same id (the server's dedupe makes a
    /// double delivery a no-op); the listing is re-read after the posts and gives the prompt its last chance.
    /// </summary>
    private static async Task<bool> PromptDeliveredAsync(Run run, string session, string promptId, string text, int attempts, CancellationToken cancellationToken)
    {
        IReadOnlyList<JsonObject> messages = await run.Read.MessagesAsync(session, cancellationToken).ConfigureAwait(false);
        if (IndexOfId(messages, promptId) >= 0)
        {
            return true;
        }

        for (int attempt = 1; attempt <= attempts; attempt++)
        {
            try
            {
                await run.Client.SteerAsync(session, promptId, text, cancellationToken).ConfigureAwait(false);
                return true;
            }
            catch (Exception ex) when (StepFailure(ex))
            {
                if (attempt < attempts)
                {
                    await Task.Delay(run.Timing.PromptWait, run.Clock, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        try
        {
            messages = await run.Read.MessagesAsync(session, cancellationToken).ConfigureAwait(false);
            return IndexOfId(messages, promptId) >= 0;
        }
        catch (Exception ex) when (StepFailure(ex))
        {
            return false;
        }
    }

    /// <summary>
    /// The clear-before-fallback rung of a fresh attempt — the refused commit, and (the re-review's finding 2) the
    /// wrong-answer stage whose 200 stood a boundary on ANOTHER message than the one asked for: the clear, retried
    /// (<see cref="ClearAttempts"/>), then <c>revert</c> confirmed null BEFORE the handover — no fallback step under a
    /// standing boundary (a staged boundary withholds children's finish replies). The row retires with the clear; a
    /// clear that still fails keeps the row standing for the next tick's resume (which finishes or clears) and refuses
    /// the fallback.
    /// </summary>
    private static async Task<ArmResult> ClearAndHandOverAsync(Run run, string session, string rung, string why, CancellationToken cancellationToken)
    {
        (bool cleared, string? clearWhy) = await ClearAsync(run, session, cancellationToken).ConfigureAwait(false);
        if (!cleared)
        {
            return ArmResult.Failed($"the {rung} of {session} did not hold ({why}) and the staged boundary could not be cleared either ({clearWhy}); the boundary stands, the pending-prompt row stands for the next tick's resume, and no fallback step runs under a standing boundary");
        }

        RetirePending(run);
        return ArmResult.HandOver($"the {rung} of {session} did not hold ({why}); the staged boundary was cleared and confirmed null and the pending-prompt row retired before the handover; the fallback ladder runs");
    }

    /// <summary>
    /// The resume's clear-and-drop rung: the same clear-before-fallback posture, and the row is dropped so the
    /// ordinary re-derived arms take over (the session still reads as exhausted at its line).
    /// </summary>
    private static async Task<int?> ClearAndDropAsync(Run run, SessionInfo read, string why, CancellationToken cancellationToken)
    {
        string session = read.Id;
        (bool cleared, string? clearWhy) = await ClearAsync(run, session, cancellationToken).ConfigureAwait(false);
        if (!cleared)
        {
            await run.Error.WriteLineAsync(FailLine($"the pending-prompt row's commit of {session} did not hold ({why}) and the staged boundary could not be cleared either ({clearWhy}); the boundary stands, the row stands for the next tick's resume, and no fallback step runs under a standing boundary")).ConfigureAwait(false);
            return 2;
        }

        RetirePending(run);
        await run.Error.WriteLineAsync(NoteLine($"the pending-prompt row's commit of {session} did not hold ({why}); the staged boundary was cleared and confirmed null and the row was dropped; the ordinary arms re-derive")).ConfigureAwait(false);
        return null;
    }

    /// <summary>
    /// The clear of a staged boundary, retried (<see cref="ClearAttempts"/> times — "a clear that fails is retried
    /// before any fallback step"), then verified by a session read's <c>revert</c> being null.
    /// </summary>
    private static async Task<(bool Cleared, string? Why)> ClearAsync(Run run, string session, CancellationToken cancellationToken)
    {
        string? last = null;
        for (int attempt = 1; attempt <= ClearAttempts; attempt++)
        {
            RevertResult result = await run.Client.ClearRevertAsync(session, cancellationToken).ConfigureAwait(false);
            if (result.Outcome is RevertCall.Done)
            {
                try
                {
                    SessionInfo? read = await run.Read.GetSessionAsync(session, cancellationToken).ConfigureAwait(false);
                    if (read is { Revert: null })
                    {
                        return (true, null);
                    }

                    last = read is null ? "the session is gone" : "the row's revert is not null after the clear";
                }
                catch (Exception ex) when (StepFailure(ex))
                {
                    last = $"the read-back after the clear failed ({Shown(ex)})";
                }
            }
            else
            {
                last = result.Reason;
            }

            if (attempt < ClearAttempts)
            {
                await Task.Delay(run.Timing.RideOutPoll, run.Clock, cancellationToken).ConfigureAwait(false);
            }
        }

        return (false, last);
    }

    /// <summary>
    /// The stale park's clear (the re-review 4's follow-up 2 — "say when the verb clears such an older park"): after
    /// a successful commit, before the prompt, a `reloadFailed` an older life left is read off the session and
    /// PATCHed away, so the new life does not carry a park that says "spawn" beside a session that just continued in
    /// place. Best-effort: the metadata-survival gate is still open (whether the row's metadata survives the commit
    /// at all is unmeasured), so a failure is noted and never fatal, and a session with no metadata or no park is
    /// simply left. A revert-named park cannot meet a successful revert (the park is the primary path's verdict and
    /// the verb never re-attempts past it), so any park read here is an older life's.
    /// </summary>
    private static async Task ClearStaleParkAsync(Run run, string session, CancellationToken cancellationToken)
    {
        try
        {
            SessionInfo? read = await run.Read.GetSessionAsync(session, cancellationToken).ConfigureAwait(false);
            if (read?.Metadata is not JsonObject meta || !meta.TryGetPropertyValue("reloadFailed", out JsonNode? failed) || failed is null)
            {
                return;
            }

            JsonObject cleaned = (JsonObject)meta.DeepClone();
            _ = cleaned.Remove("reloadFailed");
            await run.Client.PatchSessionAsync(session, new JsonObject { ["metadata"] = cleaned }, cancellationToken).ConfigureAwait(false);
            await run.Error.WriteLineAsync($"lean-worker opencode2 succeed: the stale reloadFailed park of {session} was cleared after the revert (an older life's park must not ride into the new one; R9 (e), follow-up 2)").ConfigureAwait(false);
        }
        catch (Exception ex) when (StepFailure(ex))
        {
            await run.Error.WriteLineAsync($"lean-worker opencode2 succeed: the stale reloadFailed park of {session} could not be cleared ({Shown(ex)}); it rides into the new life if the metadata survived the commit (the gate is open)").ConfigureAwait(false);
        }
    }

    // ------------------------------------------------------------------------------------------------------------
    // The state row, the texts, the lines.

    /// <summary>
    /// The authoritative pending-prompt row: written BEFORE the stage and the commit (R9 (d), r3), predecessor and
    /// successor both the session (the session is its own successor), step <see cref="StepPendingPrompt"/>, the
    /// pendingPrompt object carrying the session, the boundary target, the prompt id and the handoff path of THIS
    /// attempt.
    /// </summary>
    private static void PersistPending(Run run, string session, string target, string promptId, SuccessionSpawn spawn)
    {
        SuccessionState row = new(SuccessionState.SchemaName, run.Track, session, session, StepPendingPrompt, Attempts: 0,
            Notice: null, Reason: null, NeedsAttention: false, SuccessionState.IsoTime(run.Clock),
            new PendingPrompt(session, target, promptId, spawn.HandoffPath, SuccessionState.IsoTime(run.Clock)));
        SuccessionState.WriteFile(run.StatePath, row);
    }

    /// <summary>
    /// The write-back verification (the re-review 4's follow-up 3): the row read back off the disk must be a row of
    /// this shape carrying a pendingPrompt that verifies THIS attempt's session, boundary target and prompt id. No
    /// state path (no state root) verifies nothing — the arm refuses the commit.
    /// </summary>
    private static bool RowVerified(string? statePath, string session, string target, string promptId)
    {
        return statePath is { } path
            && SuccessionState.ReadFile(path)?.PendingPrompt is { } pending
            && pending.Verifies(session, target, promptId);
    }

    /// <summary>
    /// "Delete the row" (the rung's retirement): exactly the pendingPrompt object leaves the track's row — the row
    /// object itself stays (the ladder's cache carrier); a row that cannot be read is left as it stands.
    /// </summary>
    private static void RetirePending(Run run)
    {
        if (run.StatePath is not { } path || SuccessionState.ReadFile(path) is not { } row)
        {
            return;
        }

        SuccessionState.WriteFile(path, row with { PendingPrompt = null, At = SuccessionState.IsoTime(run.Clock) });
    }

    /// <summary>
    /// The revert prompt's text (WP-L4's shape: directive, digest, handoff pointer — no chatter): the same pointer
    /// and next round the ladder's steer carries, addressed to the session that continues in place. A handoff path
    /// the row carries is named; the next round is the declaration's digest when the handoff read gave one.
    /// </summary>
    internal static string PromptText(string track, int generation, string handoffPath, string? nextRound)
    {
        string text = $"lean-worker: this session was reverted to its start (track {track}, generation {generation.ToString(CultureInfo.InvariantCulture)}) after reaching its context line; its history was emptied under the same id. Read the handoff {handoffPath} first, then go on from its next step.";
        return nextRound is { } round ? $"{text} The next round: {round}." : text;
    }

    /// <summary>
    /// The declaration's next-round digest a resume's prompt carries, read off the handoff the row names (the same
    /// #298 safe open the plan reads through); null when the file does not hold or declares nothing — the prompt
    /// then carries the pointer alone.
    /// </summary>
    private static string? NextRoundOf(Run run, string handoffPath)
    {
        try
        {
            SuccessionHandoffRead file = run.Read.ReadHandoff(handoffPath);
            return file.Holds ? SuccessionDeclaration.Parse(file.Text!).NextRound : null;
        }
        catch (Exception ex) when (StepFailure(ex))
        {
            return null;
        }
    }

    /// <summary>
    /// The resume's --json object or plain line (the resume prints its own terminal dispositions; the plan's decision
    /// object is the fresh arm's): decision "revert" with the session as its own predecessor and successor, the
    /// resume flag true — the same eight keys in the landed order.
    /// </summary>
    private static async Task PrintAsync(Run run, string session, string reason, bool needsAttention, bool resume)
    {
        if (run.Json)
        {
            JsonObject json = new()
            {
                ["track"] = run.Track,
                ["decision"] = "revert",
                ["reason"] = reason,
                ["predecessor"] = session,
                ["successor"] = session,
                ["resume"] = resume,
                ["needsAttention"] = needsAttention,
                ["dryRun"] = run.DryRun,
            };
            await run.Output.WriteLineAsync(json.ToJsonString()).ConfigureAwait(false);
            return;
        }

        await run.Output.WriteLineAsync($"opencode2 succeed{(run.DryRun ? " (dry run)" : string.Empty)}: track {run.Track}: "
            + (run.DryRun ? "would resume the pending prompt: " : "reverted (resumed): ") + reason).ConfigureAwait(false);
    }

    private static string NoteLine(string note) => $"lean-worker opencode2 succeed: {note}";

    private static string FailLine(string reason) => $"lean-worker opencode2 succeed: failed: {StepPendingPrompt}: {reason}";

    private static long DeadlineOf(TimeProvider clock, TimeSpan within) =>
        clock.GetUtcNow().ToUnixTimeMilliseconds() + (long)within.TotalMilliseconds;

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
    /// Whether an exception is one rung's own failure (a refused call, a dropped connection mid-call, a cancelled
    /// wait), not a refusal of the connection itself (exit 8, propagated) — the ladder's rule.
    /// </summary>
    private static bool StepFailure(Exception ex)
    {
        return ex is LaunchException or HttpRequestException or IOException or TaskCanceledException
            or UnauthorizedAccessException or InvalidOperationException;
    }

    private static string Shown(Exception ex) => LaunchException.ShownOf(ex);
}
