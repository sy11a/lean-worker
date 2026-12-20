// The succession decision (spec R7, design §3.1-3.2; amended by #491's R9 — the revert-restart is the PRIMARY
// path): a pure function from the ISuccessionApi read model to {Revert(plan) | Spawn(plan) | Skip(reason) |
// Refuse(reason)} — the six-part signal, every row of it decided from what the server and the filesystem hold at
// the moment of the call, never from a cache. Each signal is one step below; the loop guard (config defaults, Q4)
// refuses a too-young or too-shallow predecessor's fresh SPAWN and does not bound the revert (a revert is not a
// spawn). When the six hold and no successor exists, the arm is chosen: a session the reload plugin covers takes
// the fallback (R9's transition rule — the arm refuses there until the plugin-obligations slice deploys the hold
// and the revert detection), a park whose cause names a revert rung takes the fallback (R9 (e): the park is the
// primary path's verdict), anything else takes the revert, with the fallback's spawn plan riding along for the
// rungs that hand over. A worker run, a session that ended cleanly below the line, one whose handoff says none,
// one with a stale handoff, and an archived session are the false positives: none of them spawns or reverts
// (design §3.1).

using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace LeanWorker;

internal static class SuccessionPlan
{
    /// <summary>
    /// The most pages read of a listing (50 sessions each), the bound <see cref="TrackSessions"/> uses.
    /// </summary>
    public const int MaxPages = TrackSessions.MaxPages;

    /// <summary>
    /// The plan for <paramref name="track"/>: the six-part signal over <paramref name="api"/> and the loop guard
    /// <paramref name="guard"/>, on <paramref name="clock"/>'s now. A listing that cannot be finished (too many
    /// pages, a repeated cursor) throws, as a server that cannot be read refuses the verb rather than guessing.
    /// </summary>
    public static async Task<SuccessionDecision> DecideAsync(ISuccessionApi api, string track, SuccessionGuard guard, TimeProvider clock, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(api);
        ArgumentNullException.ThrowIfNull(clock);
        if (!OwnerKeys.ValidTrack(track))
        {
            return SuccessionDecision.Refuse($"\"{ContextLine.Escape(track)}\" is not a track name <repo> or <repo>/<name> (I1)");
        }

        long now = clock.GetUtcNow().ToUnixTimeMilliseconds();
        List<SessionInfo> live = await ListAsync(api, archived: false, track, "the sessions not archived", cancellationToken).ConfigureAwait(false);
        (TrackCandidate? owner, SuccessionDecision refusal) = await OwnerOfAsync(api, track, live, cancellationToken).ConfigureAwait(false);
        if (owner is null)
        {
            return refusal;
        }

        IReadOnlyList<JsonObject> messages = await api.MessagesAsync(owner.Info.Id, cancellationToken).ConfigureAwait(false);

        // 2. Exhausted: reloadFailed, or the R2 fill at or above the line, or blocked at the line with an ended turn.
        (FillRead fill, SuccessionDecision? notExhausted) = await ExhaustionAsync(api, owner, messages, cancellationToken).ConfigureAwait(false);
        if (notExhausted is not null)
        {
            return notExhausted;
        }

        // 3. The turn ended, with the grace on the covered route only (the revert arm's route skips it — R9's
        // arbitration: the verb goes first, unconditionally).
        SuccessionDecision? notEnded = await EndedAsync(api, owner, messages, now, cancellationToken).ConfigureAwait(false);
        if (notEnded is not null)
        {
            return notEnded;
        }

        // 4. + 5. The handoff present, valid and fresh (R3's write evidence), and what its Succession: line declares.
        (string handoff, SuccessionDeclaration declaration, SuccessionDecision? refusal4) = await HandoffOfAsync(api, owner, track, messages, fill).ConfigureAwait(false);
        if (refusal4 is not null)
        {
            return refusal4;
        }

        // 5. The declaration gates the spawn (design §3.2, Q3): the write evidence of 4 holds here, so it counts —
        // none is a parked lane; a missing or malformed line never spawns and asks for attention.
        SuccessionDecision? declared = DeclarationGate(handoff, declaration);
        if (declared is not null)
        {
            return declared;
        }

        // 6. No successor yet, by the deterministic id; a live one answers "resume the ladder at its step".
        (SuccessionSpawn spawn, SuccessionDecision? done) = await SuccessorAsync(api, owner, track, messages, handoff, declaration, cancellationToken).ConfigureAwait(false);
        if (done is not null)
        {
            return done;
        }

        // The arm is chosen below, on what the signal held: the park's verdict (a revert-named cause), the
        // plugin's coverage (R9's transition rule), or the revert itself.
        return await ArmAsync(api, owner, track, live, messages, guard, now, fill, handoff, declaration, spawn, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The arm the plan runs when the six-part signal holds, the declaration gate passed and no live successor
    /// exists (R9's arbitration, amended by the re-review 4): a revert-named park takes the fallback (the park is
    /// the primary path's verdict — the verb never re-attempts the revert past it, (e) as narrowed by follow-up 2),
    /// a session the reload plugin covers takes the fallback (the transition rule, follow-up 5 — the arm refuses
    /// there until the plugin-obligations slice deploys the hold and the revert detection), anything else takes the
    /// revert with the fallback's spawn plan riding along. The loop guard bounds the fallback only (a revert is not
    /// a spawn).
    /// </summary>
    private static async Task<SuccessionDecision> ArmAsync(ISuccessionApi api, TrackCandidate owner, string track, List<SessionInfo> live,
        IReadOnlyList<JsonObject> messages, SuccessionGuard guard, long now, FillRead fill, string handoff, SuccessionDeclaration declaration,
        SuccessionSpawn spawn, CancellationToken cancellationToken)
    {
        // (e), r3 — the park precedence NARROWED by the re-review 4's follow-up 2: a park whose CAUSE names a revert
        // rung is the primary path's verdict — the tick selects the fallback spawn directly and never re-attempts
        // the revert. An older park whose cause names no revert rung (a no-handoff park from an earlier life) does
        // not decide the arm; the verb clears such a park once a revert has committed (the stale-park clear).
        if (owner.ReloadFailed && SuccessionRevert.NamesRevertRung(owner.ReloadFailedCause))
        {
            SuccessionDecision? parked = await GuardAsync(api, owner, track, live, messages, guard, now, cancellationToken).ConfigureAwait(false);
            return parked ?? new SuccessionDecision(SuccessionKind.Spawn,
                $"all six hold ({fill.ExhaustedWhy}); reloadFailed names the revert rung \"{ContextLine.Escape(owner.ReloadFailedCause ?? "unknown")}\" (R9 (e)): the park is the primary path's verdict, so the fallback ladder runs and the revert is not re-attempted",
                NeedsAttention: false, Resume: false, spawn);
        }

        // R9's transition rule (the re-review 4's follow-up 5): the revert arm REFUSES on a session the reload
        // plugin covers — the plugin listed active at the session's location from its pinned folder (R1's own
        // location check; the check fails closed). Until the plugin-obligations slice deploys the arbitration hold
        // and the revert detection, the plugin's built drive would fork the track against a mid-flight revert and
        // its kept marks would block the new life; the landed fallback (the loop guard, then the spawn ladder)
        // runs there unchanged, the deterministic ids keeping the verb-plugin race harmless on the fallback. The
        // refusal lifts with the slice-6 deployment (the design's dependency line).
        if (await api.ReloadCoversAsync(owner.Info.Directory, cancellationToken).ConfigureAwait(false))
        {
            SuccessionDecision? guarded = await GuardAsync(api, owner, track, live, messages, guard, now, cancellationToken).ConfigureAwait(false);
            return guarded ?? new SuccessionDecision(SuccessionKind.Spawn,
                $"all six hold ({fill.ExhaustedWhy}; the handoff {ContextLine.Escape(handoff)} is fresh and declares Succession: {declaration.Value}; no successor exists); "
                + "the reload plugin covers the session, so the revert arm refuses (R9's transition rule: the plugin-obligations slice deploys the hold and the revert detection) and the fallback ladder runs",
                NeedsAttention: false, Resume: false, spawn);
        }

        // The primary path (R9): the same signal, the same handoff, no spawn — the session is its own successor and
        // the fallback's spawn plan rides along for the rungs that hand over. The loop guard does not bound the
        // revert (not a spawn: no generation minted, no cap consumed; Q11 holds the revert's own loop bound).
        return new SuccessionDecision(SuccessionKind.Revert,
            $"all six hold ({fill.ExhaustedWhy}; the handoff {ContextLine.Escape(handoff)} is fresh and declares Succession: {declaration.Value}; no successor exists); "
            + "the reload plugin does not cover the session, so the revert-restart runs (R9: stage the listing's oldest row, commit, and prompt the same session from the handoff)",
            NeedsAttention: false, Resume: false, spawn);
    }

    /// <summary>
    /// 1. The owner resolved (I7, K3): the session the verb can act for; exactly one (two live orchestrators refuse,
    /// R4's sweep note), a worker is never a candidate, a track with none is skipped. R7's signal 6 resolves before
    /// the generation rule: a live session at a candidate's deterministic successor id means the succession it
    /// started is mid-ladder, so that candidate — the chain head the successor names — stays the owner for the
    /// resume decision (a 200 on the successor's id is "resume the ladder at its step", never a skip; the
    /// highest-generation rule alone would pick the successor itself and read an empty session). A successor plus
    /// the predecessor it names is therefore never "two live orchestrators". The refusal is set whenever the owner
    /// is not.
    /// </summary>
    private static async Task<(TrackCandidate? Owner, SuccessionDecision Refusal)> OwnerOfAsync(ISuccessionApi api, string track, List<SessionInfo> live, CancellationToken cancellationToken)
    {
        List<TrackCandidate> candidates = CandidatesOf(track, live);
        foreach (TrackCandidate candidate in candidates.OrderBy(c => c.Generation))
        {
            string run = candidate.Run ?? DerivedRun(candidate.Info.Id);
            string successorId = SessionMeta.SuccessorId(track, run, candidate.Generation + 1);
            // The successor's project is the candidate's own (the spawn ran in its project) and an archived one is
            // in no live list, so the read is seeded with the candidate's project before the get.
            api.Seed(successorId, candidate.Info.ProjectId);
            if (await api.GetSessionAsync(successorId, cancellationToken).ConfigureAwait(false) is { } successor && !successor.Archived)
            {
                return (Owner: candidate, Refusal: SuccessionDecision.Skip("(unreached: the owner resolved)"));
            }
        }

        return OwnerOf(track, candidates);
    }

    /// <summary>
    /// The sessions of <paramref name="track"/> the verb can act for: every live one that names the track and is
    /// not a worker's (design §3.1).
    /// </summary>
    private static List<TrackCandidate> CandidatesOf(string track, List<SessionInfo> live)
    {
        List<TrackCandidate> candidates = [];
        foreach (SessionInfo session in live)
        {
            TrackCandidate candidate = TrackCandidate.Of(session);
            if (string.Equals(session.MetadataTrack, track, StringComparison.Ordinal) && !candidate.IsWorker)
            {
                candidates.Add(candidate);
            }
        }

        return candidates;
    }

    /// <summary>
    /// The owner among the candidates: the highest generation, exactly one of it (two live orchestrators refuse,
    /// R4's sweep note), a track with none is skipped. Reached only when no candidate's deterministic successor is
    /// live (the chain-head check of <see cref="OwnerOfAsync"/> found nothing). The refusal is set whenever the
    /// owner is not.
    /// </summary>
    private static (TrackCandidate? Owner, SuccessionDecision Refusal) OwnerOf(string track, List<TrackCandidate> candidates)
    {
        if (candidates.Count is 0)
        {
            return (Owner: null, SuccessionDecision.Skip("the track has no live session it can act for (none names the track, or only worker sessions do)"));
        }

        int highest = candidates.Max(c => c.Generation);
        List<TrackCandidate> top = [.. candidates.Where(c => c.Generation == highest)];
        if (top.Count is not 1)
        {
            string ids = string.Join(", ", top.Select(c => ContextLine.Escape(c.Info.Id)));
            return (Owner: null, SuccessionDecision.Refuse(string.Create(CultureInfo.InvariantCulture,
                $"track {track} has {top.Count} candidate sessions of generation {highest} that are not archived ({ids}); two live orchestrators are a status fault (R4's sweep note) and the owner cannot be told")));
        }

        return (top[0], SuccessionDecision.Skip("(unreached: the owner resolved)"));
    }

    /// <summary>
    /// What the fill read of the predecessor: the line and divisor this side resolved, the crossing step's index
    /// (-1 when either is not known), and why the session is exhausted.
    /// </summary>
    private sealed record FillRead(double? Line, long? Divisor, int Crossing, string ExhaustedWhy);

    /// <summary>
    /// 2. Exhausted (the plugin's park, the R2 fill, the line steer's block with an ended turn); a session that is
    /// not exhausted comes back as the skip.
    /// </summary>
    private static async Task<(FillRead Fill, SuccessionDecision? NotExhausted)> ExhaustionAsync(ISuccessionApi api, TrackCandidate owner, IReadOnlyList<JsonObject> messages, CancellationToken cancellationToken)
    {
        if (owner.ReloadFailed)
        {
            return (new FillRead(Line: null, Divisor: null, Crossing: -1, ExhaustedWhy: "metadata.reloadFailed is set (R4's park)"), NotExhausted: null);
        }

        StepRead step = NewestStepOf(messages);
        string? model = step.Model;
        ContextLineResolution? resolution = model is null ? null : api.LineFor(model);
        double? line = resolution?.Line;
        long? divisor = null;
        if (resolution is not null && model is { } named)
        {
            divisor = ModelLimits.Resolve(ModelLimits.FromApiModel(await api.ModelsAsync(owner.Info.Directory, cancellationToken).ConfigureAwait(false), named), resolution).Divisor;
        }

        int crossing = line is { } knownLine && divisor is { } knownDivisor ? CrossingOf(messages, knownDivisor, knownLine) : -1;
        (bool exhausted, string why) = ExhaustionOf(step, model, line, divisor);
        if (exhausted)
        {
            return (new FillRead(line, divisor, crossing, why), NotExhausted: null);
        }

        if (LineSteerListed(messages, owner.Info.Id) && NewestIdle(messages))
        {
            // The fill's word is not the last one: the line steer's block with an ended turn exhausts too.
            return (new FillRead(line, divisor, crossing, "the session is blocked at its line with an ended turn (the line steer is listed and the newest message is idle)"), NotExhausted: null);
        }

        return (new FillRead(line, divisor, crossing, why), SuccessionDecision.Skip("not exhausted: " + why));
    }

    /// <summary>
    /// The R2 fill's word on exhaustion: true with the why when the newest finished step's fill is at or above the
    /// line; false with the why (no steps, unreadable tokens, an unreadable line or limit, a fill below the line)
    /// when it is not. Every unreadable reading is not exhausted — fail closed against spawning.
    /// </summary>
    private static (bool Exhausted, string Why) ExhaustionOf(StepRead step, string? model, double? line, long? divisor)
    {
        if (step.Unreadable is { } why)
        {
            return (false, why);
        }

        if (model is null)
        {
            return (false, "the session has no finished step yet");
        }

        if (line is null)
        {
            return (false, $"the line cannot be read for {ContextLine.Escape(model)} (C3), so the fill is not known");
        }

        if (divisor is null)
        {
            return (false, $"{ContextFill.UnknownLimitMessage(ContextLine.Escape(model))} (C5), so the fill is not known");
        }

        double fill = (double)step.Tokens!.Sum / divisor.Value;
        return fill >= line.Value
            ? (true, $"the newest finished step's fill {OrchestratorReads.FillText(fill)} is at or above the line {OrchestratorReads.FillText(line.Value)} (C1, as R2 computes it)")
            : (false, $"the newest finished step's fill {OrchestratorReads.FillText(fill)} is below the line {OrchestratorReads.FillText(line.Value)}");
    }

    /// <summary>
    /// 3. The turn ended (the newest message an idle one, or the session not active). The 3-minute grace after it
    /// (R7: the plugin may still be driving) holds the fallback's spawn path only: a parked session skips it (R4
    /// has fired — <see cref="GraceOf"/>'s early-out), and so does the route the revert arm decides on — R9's
    /// arbitration runs the verb first, unconditionally, its triple on the tick's first pass after the turn end
    /// (a grace-wait would outlast the plugin's hold and bend the sizing invariant's premise). The grace therefore
    /// runs only when the plugin covers the session — the route R9's transition rule sends to the fallback —
    /// unchanged from the pre-revert behavior; an un-parked, uncovered session goes straight to the arm selection.
    /// </summary>
    private static async Task<SuccessionDecision?> EndedAsync(ISuccessionApi api, TrackCandidate owner, IReadOnlyList<JsonObject> messages, long now, CancellationToken cancellationToken)
    {
        if (!NewestIdle(messages) && await api.IsActiveAsync(owner.Info.Id, cancellationToken).ConfigureAwait(false))
        {
            return SuccessionDecision.Skip("the turn has not ended (the newest message is not idle and the session is active)");
        }

        if (owner.ReloadFailed || !await api.ReloadCoversAsync(owner.Info.Directory, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return GraceOf(owner, messages, now);
    }

    /// <summary>
    /// The grace after the turn ended (R7): none when reloadFailed is set (R4 has fired; this is the gap the trigger
    /// exists for), otherwise the turn's end has to be 3 minutes past. Null: the grace is done. Reached from
    /// <see cref="EndedAsync"/> on the covered route only — the revert arm's route and the park skip the grace
    /// before this runs.
    /// </summary>
    private static SuccessionDecision? GraceOf(TrackCandidate owner, IReadOnlyList<JsonObject> messages, long now)
    {
        if (owner.ReloadFailed)
        {
            return null;
        }

        double? endedAt = NewestTime(messages);
        if (endedAt is null)
        {
            return SuccessionDecision.Skip("the turn's end cannot be timed (the newest message carries no time), so the grace after it cannot run");
        }

        return now - (long)endedAt.Value < (long)SuccessionGuard.TurnEndedGrace.TotalMilliseconds
            ? SuccessionDecision.Skip(string.Create(CultureInfo.InvariantCulture,
                $"within the {(int)SuccessionGuard.TurnEndedGrace.TotalMinutes}-minute grace after the turn ended (reloadFailed is absent; the plugin may still be driving)"))
            : null;
    }

    /// <summary>
    /// 4. + 5. The handoff present and valid: its path from the metadata or synthesised from the track registry
    /// (Q1), #298's safe open, R3's write evidence after the crossing step (the line steer's message anchoring when
    /// the crossing cannot be computed), and the parsed declaration it carries. Any failure of the four is
    /// the third value; the handoff path and the parsed declaration come back for the gate and the spawn.
    /// </summary>
    private static async Task<(string Handoff, SuccessionDeclaration Declaration, SuccessionDecision? Refusal)> HandoffOfAsync(ISuccessionApi api, TrackCandidate owner, string track, IReadOnlyList<JsonObject> messages, FillRead fill)
    {
        string repo = track.Split('/')[0];
        bool synthesised = owner.Handoff is null;
        string? registered = synthesised ? await api.RegisteredRootAsync(repo, owner.Info.Directory).ConfigureAwait(false) : string.Empty;
        if (synthesised && string.IsNullOrEmpty(registered))
        {
            return (Handoff: string.Empty, Declaration: NoDeclaration(), Refusal: SuccessionDecision.Refuse(
                $"session {owner.Info.Id} names no usable \"handoff\", and the handoff path cannot be synthesised: the track's repository \"{repo}\" is not registered in repositories.json (register it with LeanWorker repo add); the succession never invents a handoff"));
        }

        string handoff = synthesised ? Path.Combine(registered!, OrchestratorCommand.DefaultHandoff) : owner.Handoff!;
        SuccessionHandoffRead file = api.ReadHandoff(handoff);
        if (file.Problem is { } problem)
        {
            return (handoff, NoDeclaration(), SuccessionDecision.Skip($"the handoff {ContextLine.Escape(handoff)} is refused: {ContextLine.Escape(problem)}"));
        }

        if (!file.Holds)
        {
            return (handoff, NoDeclaration(), SuccessionDecision.Skip(synthesised
                ? $"no handoff file exists at the synthesised path {ContextLine.Escape(handoff)} yet (the session names no usable \"handoff\", and nothing was written there)"
                : $"no handoff file at {ContextLine.Escape(handoff)} yet (nothing written, or it reads back empty)"));
        }

        int steerAt = LineSteerIndexOf(messages, owner.Info.Id);
        int anchor = fill.Crossing >= 0 ? fill.Crossing : steerAt;
        if (anchor < 0)
        {
            return (handoff, NoDeclaration(), SuccessionDecision.Skip("the handoff's write evidence cannot be anchored: no crossing step (the line or the limit is not known from this side) and no line steer is listed"));
        }

        if (!WroteHandoffAfter(messages, anchor, handoff, owner.Info.Directory))
        {
            return (handoff, NoDeclaration(), SuccessionDecision.Skip($"the handoff was not written after the crossing step (no completed write or edit of {ContextLine.Escape(handoff)} in the messages after it): the file is stale, or another writer's (R3's write evidence)"));
        }

        return (handoff, SuccessionDeclaration.Parse(file.Text!), Refusal: null);
    }

    /// <summary>
    /// The declaration a handoff that could not be judged carries: none the plan reads (the refusal comes with it).
    /// </summary>
    private static SuccessionDeclaration NoDeclaration() => new(SuccessionDeclarationKind.Missing, Value: null);

    /// <summary>
    /// The gate of the declaration (design §3.2, Q3), reached only when the handoff holds and R3's write evidence
    /// says it is fresh, so the declaration counts: <c>continue</c> lets the spawn through; <c>none</c> is a parked
    /// lane (a plain skip); a missing or malformed line never spawns and carries the needs-attention flag — a spawn
    /// default could loop. Null: the spawn is not gated.
    /// </summary>
    private static SuccessionDecision? DeclarationGate(string handoff, SuccessionDeclaration declaration)
    {
        return declaration.Kind switch
        {
            SuccessionDeclarationKind.Continue => null,
            SuccessionDeclarationKind.None => SuccessionDecision.Skip(
                $"the handoff {ContextLine.Escape(handoff)} declares Succession: none (the lane is parked: no mintable work; a wake or the operator ends it)"),
            SuccessionDeclarationKind.Missing => SuccessionDecision.Skip(
                $"the handoff {ContextLine.Escape(handoff)} is fresh but carries no Succession: line (the declaration is missing), so nothing spawns and the track needs attention (Q3: a spawn default could loop)", needsAttention: true),
            _ => SuccessionDecision.Skip(
                $"the handoff {ContextLine.Escape(handoff)} is fresh but its Succession: line is malformed (neither continue nor none), so nothing spawns and the track needs attention (Q3: a spawn default could loop)", needsAttention: true),
        };
    }

    /// <summary>
    /// 6. No successor yet, by the deterministic id: a live successor resumes the ladder at its step (never a skip),
    /// an archived one is over (R4's sweep or the succession's own end), none means a fresh spawn's plan.
    /// </summary>
    private static async Task<(SuccessionSpawn Spawn, SuccessionDecision? Done)> SuccessorAsync(ISuccessionApi api, TrackCandidate owner, string track, IReadOnlyList<JsonObject> messages, string handoff, SuccessionDeclaration declaration, CancellationToken cancellationToken)
    {
        int nextGeneration = owner.Generation + 1;
        string run = owner.Run ?? DerivedRun(owner.Info.Id);
        string successorId = SessionMeta.SuccessorId(track, run, nextGeneration);
        SuccessionSpawn spawn = new(owner.Info.Id, successorId, MetaFor(owner, track, run, nextGeneration, handoff), owner.Info.Directory, handoff, SuccessorModel(messages, owner.Info), declaration.NextRound);
        // The successor's project is the owner's own (the spawn ran in its project) and an archived one — the
        // succession over — is in no live list, so the read is seeded with the owner's project before the get.
        api.Seed(successorId, owner.Info.ProjectId);
        SessionInfo? successor = await api.GetSessionAsync(successorId, cancellationToken).ConfigureAwait(false);
        if (successor is null)
        {
            return (spawn, Done: null);
        }

        return successor.Archived
            ? (spawn, SuccessionDecision.Skip($"the successor {successorId} exists but is archived (the succession is over, or R4's sweep archived it unprompted); end the predecessor by hand"))
            : (spawn, new SuccessionDecision(SuccessionKind.Spawn, $"the successor {successorId} already exists: resume the ladder at its step", NeedsAttention: false, Resume: true, spawn));
    }

    /// <summary>
    /// The loop guard on a fresh spawn (Q4): a predecessor younger than <see cref="SuccessionGuard.MinAge"/> or
    /// shallower than <see cref="SuccessionGuard.MinSteps"/> finished steps exhausted without doing work, and a
    /// track at <see cref="SuccessionGuard.MaxGenerationsPerDay"/> minted generations in 24 h. Null: the guard holds.
    /// </summary>
    private static async Task<SuccessionDecision?> GuardAsync(ISuccessionApi api, TrackCandidate owner, string track, List<SessionInfo> live, IReadOnlyList<JsonObject> messages, SuccessionGuard guard, long now, CancellationToken cancellationToken)
    {
        if (owner.Info.Created > 0 && now - (long)owner.Info.Created < (long)guard.MinAge.TotalMilliseconds)
        {
            return SuccessionDecision.Refuse(string.Create(CultureInfo.InvariantCulture,
                $"the predecessor was created {AgeText(now - (long)owner.Info.Created)} ago, under the loop guard's {(int)guard.MinAge.TotalMinutes} minutes: it exhausted without doing work (succession-loop)"), needsAttention: true);
        }

        int steps = messages.Count(m => Finished(m));
        if (steps < guard.MinSteps)
        {
            return SuccessionDecision.Refuse(string.Create(CultureInfo.InvariantCulture,
                $"the predecessor finished {steps} steps, under the loop guard's {guard.MinSteps}: it exhausted without doing work (succession-loop)"), needsAttention: true);
        }

        List<SessionInfo> archived = await ListAsync(api, archived: true, track, "the archived sessions", cancellationToken).ConfigureAwait(false);
        int minted = MintedOf(live, archived, track, now);
        return minted >= guard.MaxGenerationsPerDay
            ? SuccessionDecision.Refuse(string.Create(CultureInfo.InvariantCulture,
                $"the track minted {minted} generations in the last 24 h, at the loop guard's cap of {guard.MaxGenerationsPerDay} (succession-loop)"), needsAttention: true)
            : null;
    }

    /// <summary>
    /// The sessions of the track with a generation above 1 that this day created: the successions minted in the
    /// guard's window, live or archived.
    /// </summary>
    private static int MintedOf(List<SessionInfo> live, List<SessionInfo> archived, string track, long now)
    {
        int minted = 0;
        foreach (SessionInfo session in live.Concat(archived))
        {
            if (string.Equals(session.MetadataTrack, track, StringComparison.Ordinal) && session.Created > 0
                && now - (long)session.Created < DayMilliseconds && TrackCandidate.Of(session).Generation >= 2)
            {
                minted++;
            }
        }

        return minted;
    }

    /// <summary>
    /// The successor's metadata (R3's inheritance, Q1's synthesis): the track's orchestrator of the predecessor's
    /// run and generation + 1, the handoff, the predecessor. Every input is checked on the way in, so this holds.
    /// </summary>
    private static SessionMeta MetaFor(TrackCandidate owner, string track, string run, int generation, string handoff) => SessionMeta.ForOrchestrator(track, run, generation, handoff, predecessor: owner.Info.Id);

    /// <summary>
    /// The successor's model (R3's rule, Q8): the predecessor's newest finished assistant message's, else the
    /// predecessor session's, else none (the server's default).
    /// </summary>
    private static string? SuccessorModel(IReadOnlyList<JsonObject> messages, SessionInfo predecessor)
    {
        for (int i = messages.Count - 1; i >= 0; i--)
        {
            if (Finished(messages[i]) && SessionInfo.ModelRef(messages[i]["model"]) is { } model)
            {
                return model;
            }
        }

        return predecessor.Model;
    }

    /// <summary>
    /// A run for a successor whose predecessor names none: derived from the predecessor's session id, so the
    /// deterministic successor id is the same on every tick (a fresh random one would break the resume).
    /// </summary>
    private static string DerivedRun(string sessionId) => "succession-" + Convert.ToHexString(SHA256.HashData(Json.Utf8.GetBytes(sessionId)))[..12].ToLowerInvariant();

    /// <summary>
    /// The newest finished step of a message read (oldest first), the plugin's newestStep: a finished message whose
    /// fields are all zero keeps the last fill (C6) and the read goes on to the one before it; the newest finished
    /// one without valid tokens is unreadable (fail closed). <see cref="StepRead.Unreadable"/> null with null tokens:
    /// no finished step yet.
    /// </summary>
    private static StepRead NewestStepOf(IReadOnlyList<JsonObject> messages)
    {
        for (int i = messages.Count - 1; i >= 0; i--)
        {
            JsonObject m = messages[i];
            if (!Finished(m))
            {
                continue;
            }

            if (m["tokens"] is not JsonObject tokens || !SessionFollower.ValidTokens(tokens))
            {
                return new StepRead($"the newest finished step {ContextLine.Escape(Json.Str(m, "id") ?? "(no id)")} has no valid tokens, so the fill is not known", Tokens: null, Model: null);
            }

            StepTokens t = StepTokens.FromV2Message(m)!;
            if (!t.IsEmpty)
            {
                return new StepRead(Unreadable: null, t, SessionInfo.ModelRef(m["model"]));
            }
        }

        return new StepRead(Unreadable: null, Tokens: null, Model: null);
    }

    /// <summary>
    /// One step as the fill read it: unreadable names why the fill fails closed; tokens and model carry the newest
    /// finished step that had numbers.
    /// </summary>
    private sealed record StepRead(string? Unreadable, StepTokens? Tokens, string? Model);

    /// <summary>
    /// The crossing step in a message read (the plugin's crossingOf): the first finished step whose fill reached the
    /// line (-1: none found).
    /// </summary>
    private static int CrossingOf(IReadOnlyList<JsonObject> messages, long divisor, double line)
    {
        for (int i = 0; i < messages.Count; i++)
        {
            JsonObject m = messages[i];
            if (StepReached(m, divisor, line))
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>
    /// Whether one message is the finished step whose fill reached the line: a finished assistant message with valid
    /// tokens that are not all zero (C6) and a sum at or above the line over the divisor.
    /// </summary>
    private static bool StepReached(JsonObject m, long divisor, double line)
    {
        return Finished(m) && m["tokens"] is JsonObject tokens && SessionFollower.ValidTokens(tokens)
            && StepTokens.FromV2Message(m) is { } t && !t.IsEmpty && (double)t.Sum / divisor >= line;
    }

    /// <summary>
    /// R3's write evidence in a message read: a completed write or edit tool part of exactly the handoff path, after
    /// <paramref name="anchor"/> (the crossing step, else the line steer's message).
    /// </summary>
    private static bool WroteHandoffAfter(IReadOnlyList<JsonObject> messages, int anchor, string handoff, string directory)
    {
        for (int i = anchor + 1; i < messages.Count; i++)
        {
            if (WroteHandoff(messages[i], handoff, directory))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Whether one assistant message carries the completed write or edit of exactly the handoff (the plugin's
    /// wroteHandoff).
    /// </summary>
    private static bool WroteHandoff(JsonObject m, string handoff, string directory)
    {
        if (Json.Str(m, "type") is not "assistant" || m["content"] is not JsonArray parts)
        {
            return false;
        }

        foreach (JsonNode? node in parts)
        {
            if (WroteHandoffPart(node, handoff, directory))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Whether one message part is a completed write or edit tool part naming exactly the handoff.
    /// </summary>
    private static bool WroteHandoffPart(JsonNode? node, string handoff, string directory)
    {
        return node is JsonObject part && Json.Str(part, "type") is "tool"
            && Json.Str(part, "name") is { } name && name is "write" or "edit"
            && Json.Str(part["state"] as JsonObject, "status") is "completed"
            && NamesExactly(part["state"]?["input"] as JsonObject, handoff, directory);
    }

    /// <summary>
    /// Whether the tool input names exactly the handoff: every path field a string, exactly one distinct path, no
    /// ".." part, its real path the handoff's (the plugin's isHandoffCall).
    /// </summary>
    private static bool NamesExactly(JsonObject? input, string handoff, string directory)
    {
        string? named = PathOf(input);
        if (named is null)
        {
            return false;
        }

        return !named.Split('/', '\\').Contains("..", StringComparer.Ordinal) && NamesRealPath(named, handoff, directory);
    }

    /// <summary>
    /// Whether the full path the call names (resolved against the session's directory) is the handoff's, spelled or
    /// real; a path that cannot be resolved names nothing.
    /// </summary>
    private static bool NamesRealPath(string named, string handoff, string directory)
    {
        try
        {
            string full = Path.GetFullPath(named, directory);
            return string.Equals(full, handoff, StringComparison.Ordinal)
                || string.Equals(ResolvedPath.Of(full), ResolvedPath.Of(handoff), StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is LaunchException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>
    /// The path a write or edit input names, when exactly one distinct string path is named (the plugin's pathOf
    /// over its PATH_KEYS); null when none, two, or a field of another kind.
    /// </summary>
    private static string? PathOf(JsonObject? input)
    {
        if (input is null)
        {
            return null;
        }

        string? named = null;
        foreach (string key in _pathKeys)
        {
            if (!input.TryGetPropertyValue(key, out JsonNode? node) || node is null)
            {
                continue;
            }

            if (node is not JsonValue v || !v.TryGetValue(out string? value) || value.Length is 0)
            {
                return null;
            }

            if (named is not null && !string.Equals(named, value, StringComparison.Ordinal))
            {
                return null;
            }

            named = value;
        }

        return named;
    }

    /// <summary>
    /// The path fields of a write or edit call, the plugin's PATH_KEYS.
    /// </summary>
    private static readonly string[] _pathKeys = ["filePath", "path", "file_path", "file"];

    /// <summary>
    /// A finished assistant message, as the plugin's finished: type "assistant", a non-empty id, a finish. One step.
    /// </summary>
    private static bool Finished(JsonObject m) => Json.Str(m, "type") is "assistant" && Json.Str(m, "id") is { Length: > 0 } && Json.Str(m, "finish") is not null;

    /// <summary>
    /// Whether the newest message is an idle one (the turn's end, signal 3's first leg).
    /// </summary>
    private static bool NewestIdle(IReadOnlyList<JsonObject> messages) => messages.Count > 0 && Json.Str(messages[^1], "type") is "idle";

    /// <summary>
    /// The newest message's time.created (milliseconds), or null when it carries none — the grace after the turn's
    /// end cannot run then.
    /// </summary>
    private static double? NewestTime(IReadOnlyList<JsonObject> messages)
    {
        if (messages.Count is 0 || messages[^1]["time"] is not JsonObject time)
        {
            return null;
        }

        return ServerSession.Number(time["created"]);
    }

    /// <summary>
    /// Whether the line steer the plugin posts at the context line is listed among the messages (the session was
    /// blocked at its line) — under EITHER key shape (R9 (a)'s transition rule, the re-review 3's MAJOR): the
    /// unsalted <see cref="SessionMeta.LineSteerId(string)"/> the current plugin posts, or the oldest-row-salted
    /// shape a slice-6 plugin build posts. No salted key is generated here: the salted id is computed only to match.
    /// </summary>
    private static bool LineSteerListed(IReadOnlyList<JsonObject> messages, string sessionId) => LineSteerIndexOf(messages, sessionId) >= 0;

    /// <summary>
    /// The index of the line steer in a message read under either key shape (-1: none listed). The salted candidate
    /// is computed only against the listing's OLDEST row (the life the salt names is the one this listing is of),
    /// and only when the unsalted id is not listed.
    /// </summary>
    private static int LineSteerIndexOf(IReadOnlyList<JsonObject> messages, string sessionId)
    {
        int plain = IndexOfId(messages, SessionMeta.LineSteerId(sessionId));
        if (plain >= 0 || messages.Count is 0)
        {
            return plain;
        }

        return Json.Str(messages[0], "id") is { Length: > 0 } oldest
            ? IndexOfId(messages, SessionMeta.SaltedLineSteerId(sessionId, oldest))
            : -1;
    }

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
    /// Every page of a listing, at most <see cref="MaxPages"/> pages, a repeated cursor refused (I7's bounds, without
    /// the metadata shape check: the succession reads sessions the plugin does not classify, leniently).
    /// </summary>
    private static async Task<List<SessionInfo>> ListAsync(ISuccessionApi api, bool archived, string track, string what, CancellationToken cancellationToken)
    {
        List<SessionInfo> sessions = [];
        HashSet<string> cursors = new(StringComparer.Ordinal);
        string? cursor = null;
        int pages = 0;
        do
        {
            if (pages == MaxPages)
            {
                throw new LaunchException(string.Create(CultureInfo.InvariantCulture,
                    $"the opencode 2 server lists more than {MaxPages * Opencode2Api.PageSize} root sessions ({MaxPages} pages read) while listing track {track} ({what}); nothing is decided (I7)"));
            }

            SessionPage page = archived
                ? await api.ListArchivedSessionsAsync(cursor, cancellationToken).ConfigureAwait(false)
                : await api.ListSessionsAsync(cursor, cancellationToken).ConfigureAwait(false);
            pages++;
            sessions.AddRange(page.Sessions);
            cursor = page.Next;
            if (cursor is not null && !cursors.Add(cursor))
            {
                throw new LaunchException($"the opencode 2 server gave the same session cursor twice while listing track {track} ({what}) (I7)");
            }
        }
        while (cursor is not null);

        return sessions;
    }

    private const long DayMilliseconds = 24 * 60 * 60 * 1000;

    private static string AgeText(long milliseconds)
    {
        return milliseconds switch
        {
            < 60_000 => $"{(milliseconds / 1000).ToString(CultureInfo.InvariantCulture)} s",
            < 3_600_000 => $"{(milliseconds / 60_000).ToString(CultureInfo.InvariantCulture)} min",
            _ => $"{(milliseconds / 3_600_000).ToString(CultureInfo.InvariantCulture)} h",
        };
    }
}
