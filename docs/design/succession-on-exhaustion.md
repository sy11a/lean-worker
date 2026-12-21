# Succession on exhaustion — the mechanical trigger (sessionctl#30)

Status: DESIGN — and, since the #491 slices began landing, a behavior specification: parts of it are built code
(section 4 marks the landed slices with their hashes), the rest specifies behavior still to build.
Date: 2026-12-19. Read-only toward `src`.
Amended 2026-12-20 (#491, the operator confirmed the ruling): **in-session revert-restart is the PRIMARY
succession path.** At the line, after the handoff is written, the launcher truncates the SAME session in place —
revert stage on the message listing's OLDEST ROW, whatever its type (amended r3, the re-review's BLOCKER: not
"the first user message" — the succession prompt is delivered by the synthetic route, so a second life's oldest
row IS that synthetic prompt and no user row exists to stage on) → commit (measured on 2.4.2 by the #491 probe,
MEASURED.md `HX-R9-revert-restart-probe` — the probe staged only user rows, so `revert/stage` accepting a
synthetic message id is an OPEN measurement and a gate item of `HX-R9-revert-restart`: the boundary drops from
the target inclusive, a commit on the oldest row emptied the six-row history under the unchanged session id, and
a fresh prompt ran in-session right after). The
spawn succession of this design (R3's ladder, R7's trigger) **demotes to the FALLBACK**: taken when the revert
triple fails — a stage or commit refused past the busy 409's ride-out, or the session unreadable, and only after
R9's clear-before-fallback rung and the arbitration hold (R9's rule: the hold gates the PLUGIN's spawn; after a
park the TICK alone runs the ladder, r2) — same detection
signal, same handoff, the same `Succession:` declaration gate on the launcher side (Q3 unchanged; the plugin's
gate is added by the plugin-obligations slice). The spec carries this as rule R9;
the slice order below is re-shaped twice: first the #491 renumber (the revert seam slice 1, the former slices
1-6 shifted to 2-7), then the review's re-shape of the same day — the fallback's decision core, staging seam,
ladder and steer text already LANDED (5aa4491, 7cfcd7f, 6bf9bee), so section 4 marks them done with their
hashes and the remaining work is the revert seam, the plugin obligations, the tick integration and live enable.
Q5's end-state for the predecessor becomes revert-restart when it
succeeds and archive otherwise, and a revert-restart is not a spawn — the loop guard of 3.2 bounds the fallback
ladder only (its revert-side consequences: 3.2's closing note and Q11).

Sources read: `docs/spec/opencode-2-runtime.md` (I6, I7, R1-R6 and their "as built" notes, W1, K1-K5, L1),
`TrackLeases.cs`, `V2AgentFile.cs`, `OpencodeRuntime.StageAgentFile`, `Opencode2Api.CreateSessionAsync`,
`SessionMeta.cs`, `WakeSender.cs`, `OrchestratorCommand.cs`, `docs/spec/lw-runs-waits.md` (section 4, G1).
**Not read** (outside this repo, which this run may not touch): sessionctl's WP-L1 note, lean-brain, issue #30's
text. Issue #30's evidence is taken from the task statement only (POST /api/session, then a synthetic steer with the
flat body `{id,text,delivery}`; the parts-shape is refused).

## 1. Problem

A session that runs out of context while work remains parks (WP-L1) and waits for the operator. The operator
ruled (2026-12-19, #30): a context-exhausted session with mintable work must **succeed**. A fresh session is
spawned carrying the handoff, the steer is injected, liveness is verified, and only then does the old one end.
It worked by hand. The task is to make it mechanical.

## 2. What is already ruled (not re-ruled here)

The succession mechanism for opencode-2 orchestrators already exists. It is **D11 / R1-R5, as built P3-12/13**,
inside the `lean-worker-reload` server plugin:

- R1/R2: at fill >= the line (C2 `context-line.json`, 0.40 default) the plugin steers once for the handoff and
  blocks every tool but read/write of `metadata.handoff`.
- R3/I6: once the handoff is written and the turn has ended, the plugin creates the successor with the deterministic
  id `ses_lw` + 24 hex SHA-256(`<track>/<run>#<generation+1>`) and metadata `{track, role: orchestrator, run, owner,
  generation+1, handoff, predecessor}`. It prompts it with `ctx.session.synthetic`, `delivery: "steer"`, id `msg_lw`
  + 24 hex SHA-256(successor id NUL `succession`). It waits for the successor's first finished non-error step, then
  archives the predecessor. The order is create, prompt, first step, archive.
- R4: any failure (no handoff in 10 min, create failed x3, no first step) unblocks the predecessor, writes
  `metadata.reloadFailed {at, cause}` and says **"No retry of the succession"**. That is the park.
- K3/K5: wakes resolve the highest-generation non-archived orchestrator of the track, never an archived one.
- W1: worker runs (launcher-driven, `claude -p` / `opencode run`) wrap up at the line and end with `wrapped-up`.
  Continuing is the orchestrator's `--continue-from` (W4). A worker is not a session that "succeeds".

**Consequence (the central finding).** In-line succession is already mechanical when the plugin is active, the
session carries `role: orchestrator` and a valid absolute `handoff`, and nothing fails. What #30 needs is the
**gap closure**: every state in which an exhausted session ends up parked or stuck anyway.

| Gap | Today |
|---|---|
| G-a R4 fired (`reloadFailed`: `no-handoff`, `successor-create`, `successor-first-step`) | parked, "no retry" |
| G-b plugin not active in that project location, or a plugin reload/restart lost the marks | blocked or unchecked |
| G-c the session has no usable `handoff` key, or is not `role: orchestrator` (a sessionctl-spawned track session) | steer names the missing key; parked |
| G-d the session crossed the line, ended, and the server restarted before R3's drive | the plugin's scan may recover it; no guarantee |
| G-e a wake or operator word arrives at an exhausted, parked owner | delivered to a blocked session (K3) |

The design below closes these by a **second, external, idempotent trigger that reuses R3's identities**. The plugin
path stays the fast path; the #491 amendment modifies it in exactly two named ways — the steer-text line (SHIPPED,
6bf9bee: the plugin asks for the `Succession:` declaration) and R9's arbitration obligation (the plugin's spawn
HOLDS for a config-bounded window after the handoff write, then re-checks by R9's revert detection before
spawning — R9's rule, r2;
the plugin-obligations slice lands it, and without it the successor would fork the track before any revert could
run).
(#491: the whole ladder is the FALLBACK — it fires only when the primary revert-restart (R9, slice 1) failed or
could not run, past the clear-before-fallback rung and the arbitration hold — the hold gating the PLUGIN's spawn;
after a park the TICK alone runs the ladder, the plugin standing down (R9's arbitration, r2); the gaps G-a..G-e
below describe the states the fallback closes when the revert is not available.)

## 3. Answers

### 3.1 Detection — the tick, not the worker and not the launcher

Who detects: **sessionctl's tick** (30 s, G1), as a census step. Reasons:

- The ending session cannot be the detector. At the line R2 blocks every tool but read/write of the handoff, so a
  session cannot call a `LeanWorker succeed` verb (no shell). The plugin is the in-session detector, and it is what
  failed in G-a..G-d.
- The launcher is wrong: it exists per worker run and dies with it. An orchestrator session is not a launcher run.
  The launcher's end path (`Launcher.RunAsync` wake, K1) only addresses the owner.
- The tick is the only component that survives session death, server restarts and plugin reloads, and it already
  carries the liveness contract (G7).

The signal (all must hold, evaluated per track from the server and the filesystem, never from a cache):

1. **Owner resolved** (I7, K3): the not-archived root orchestrator session `S` of the track with the highest
   `generation`. Exactly one candidate; two live orchestrators is already a `status` fault (R4 sweep note) and
   refuses.
2. **Exhausted**: `S`'s last finished step fill >= the model's line. The fill is computed the way R2 does it (C1
   five fields over `min(limit.input, limit.context)`, line from `context-line --model … --json`). Or
   `S.metadata.reloadFailed` is set. Or `S` is blocked at the line with an ended turn (newest message `idle`).
   An unreadable fill/limit is **not** exhausted (fail closed against spawning; it shows in `status`).
3. **Turn ended**: newest message is an `idle` one, or `GET /api/session/active` does not list `S`.
4. **Handoff present and valid**: `metadata.handoff` passes #298's rules (absolute, no `..`, no control chars, not in
   a refused folder, regular file, link count 1, non-empty, <= 64 KiB) **and** was written after the crossing step
   (R3's write evidence: a completed `write`/`edit` tool part of exactly that path after the crossing step; an mtime
   after `S.time.created` is no evidence on its own, per R3's note).
5. **Mintable work declared** (section 3.2).
6. **No successor yet**: no session with `metadata.predecessor == S.id`, found by the deterministic id (`GET
   /api/session/<ses_lw…#gen+1>`); a 200 answer means "resume the ladder at its step", not "skip".

**The false positive that must not spawn:** a session that ended cleanly with fill below the line (fails 2); one over
the line whose handoff declares `Succession: none` (fails 5); one whose handoff is stale, i.e. not written after the
crossing step (fails 4); one that is archived (fails 1). A run that "ended cleanly with nothing mintable" is the
`none` row. A worker run is never a candidate (not `role: orchestrator`).

### 3.2 Mintable-work signal — an explicit line in the handoff, validated by write evidence

Pick: **the ending session declares it in the handoff file**, as a first-level line `Succession: continue — <one
line: the next round>` or `Succession: none`. The steer text that R2 sends asks for it (SHIPPED, 6bf9bee — the
plugin's one changed string, version 1.1.0, the pin updated; its live gate
`HX-R2-succession-declaration-steer` is the operator's, still pending). The tick reads the
file (4's safe open), and the declaration counts only when 4's write evidence holds.

Why not the others:

- *mtime/content hash vs the last commit*: heuristic. A handoff is touched without a next round, and a repo with
  nothing left to commit still has a handoff. R3's own note rejects "mtime after create is no evidence on its own".
- *The runs index*: records what ran, not what the session intends; it cannot say "there is a next round".
- *A flag in the wrap-up report*: reports belong to workers (`<runDir>/report.md`); an orchestrator has none.

Missing or malformed declaration with a fresh handoff: **do not spawn**. Mark `needs-attention` (a notice, no
session) and let the operator or a wake decide. A default of "spawn" can loop forever. Default is the open question
Q3, recommended as stated.

Loop guard (a runaway chain of exhausted successors with nothing done): refuse a succession when the predecessor's
own generation was created less than **20 minutes** ago or finished fewer than **10 steps** (it exhausted without
doing work), and cap at **6 generations per track per 24 h**. Both are tick config values, not spec constants (Q4).
(#491: the guard bounds the spawn ladder — the FALLBACK — only. A revert-restart is not a spawn: it keeps the
session id and its generation, spawns nothing, and does not consume the cap.) Two #491-review consequences,
stated: the revert-restart itself has NO loop bound yet — a session that re-exhausts at once after each revert
could revert for ever (a revert neither increments the generation nor consumes the cap); the bound — a
per-session revert cap, or R7's 20-minute/10-step guard applied to the post-revert steps — is Q11, pending the
operator. And a fallback that follows a revert measures the guard's age from the session's ORIGINAL
`time.created`, which a revert keeps (measured), so a freshly reverted session that re-exhausts reads as too
young and the guard refuses the spawn — conservative, and whether that is the intended bound is Q11's to settle.

### 3.3 Spawn + steer — API sequence and failure ladder

(#491, r2: this whole section is the FALLBACK ladder. It is entered two ways. The revert triple failed past its
ride-out: the verb parks `reloadFailed` (R9 (e)), the plugin stands down — it never spawns after a park — and the
TICK ALONE runs this ladder on its next pass (the park's `reloadFailed` lifts R7's waits, which key on its
absence). Or the tick never came at all (sessionctl down) and the plugin's hold expired over-line: the plugin
spawns (R9's arbitration), and the tick resumes at the existing successor when it returns (signal 6).)

Reuse R3's identities so the plugin and the tick can race harmlessly: the same session id, the same steer id, the
server's id dedupe (`HX-R2-steer-repeat`, K2) makes a double delivery a no-op.

Steps (a new lean-worker verb `LeanWorker opencode2 succeed --track <t> [--dry-run] [--json]`, section 3.4, executes
these; it holds all the primitives: `SessionMeta`, `Opencode2Api`, `V2AgentFile`, `WakeSender`):

1. **Re-evaluate** the signal under the track's succession lock (3.4). `--dry-run` stops here and prints the
   decision and the reason.
2. **Stage the agent into the successor's scope.** The server reads file-form agents per project directory
   (measured 2026-12-19). Write `<directory>/.opencode/agent/lean-worker.md` for the track's repo root with
   `V2AgentFile.Text(provider, model)`, the model from `S`'s newest finished assistant message (R3's rule).
   `OpencodeRuntime.StageAgentFile` does this inline for runs; the shared write is
   `V2AgentFile.StageInWorkspace(root, provider, model)` (fail loud on a missing/unwritable root) — LANDED
   (5aa4491; the run's own staging calls it, the `OpencodeRuntime` call site carries the seam comment). The
   directory is `S`'s
   `location.directory`; if `S` has none, the track's git root. The home-scope restage (`V2AgentFile.Stage`) is
   unrelated and not repeated.
3. **Spawn.** `POST /api/session {id, metadata, location: {directory}, model, agent}` with `metadata =
   SessionMeta.ForOrchestrator(track, run, generation+1, handoff, predecessor: S.id)`, then `GET /api/session/<id>`
   to confirm (id, seven keys, directory, not archived, no parent). An existing id is answered unchanged (I4).
4. **Steer.** `POST /api/session/<id>/synthetic` with the **flat** body `{id, text, delivery: "steer"}` (the parts
   shape is refused). `id` is `msg_lw` + 24 hex SHA-256(successor id NUL `succession`). `text` names the handoff path
   and, for G-e, appends the wake text that triggered the succession (K5: a wake that reached the predecessor is
   carried into the successor).
5. **Verify liveness**: poll `GET /api/session/<id>/message` until a finished assistant message after the prompt
   exists that is not an error (#301's rule), at most 10 minutes (R4's clock).
6. **End the predecessor**: `PATCH /api/session/<S.id> {archived: true}`, confirmed by `time.archived`. Only after 5.
   (Q5 as amended by #491: on the primary path there is no predecessor end at all — the session continues in place
   under its own id; this archive is the FALLBACK's end-state.)

Failure ladder:

| Failure | Action |
|---|---|
| Re-evaluation no longer holds (plugin got there first) | exit 0 `skipped: <reason>`; the plugin path wins |
| Agent staging fails | exit 2, nothing spawned, notice `succession-stage` |
| POST /api/session refused or confirm fails | 3 attempts, 5 s apart, then report: notice `succession-create`, predecessor stays parked as today, `reloadFailed` untouched, **the next tick tries again** (this is the difference from R4's "no retry") |
| Spawn ok, steer refused | retry the same id (idempotent) 3x over 60 s, then re-read messages: the prompt may be listed (answer lost). Still absent: notice `succession-steer`; the successor stays, empty and live, and the next tick resumes at step 4. It is never archived-empty by this verb. |
| Steer accepted, no first step in 10 min | notice `succession-first-step`; successor is left (R4's sweep archives an unprompted successor only; one with a prompt stays). Predecessor not archived. Next tick resumes at 5; at the second miss, `needs-attention`. |
| Archive refused | retry every tick; the successor works meanwhile and K3 already routes wakes to it (higher generation) |
| Loop guard trips | no spawn, notice `succession-loop`, `needs-attention` |

State per attempt is kept in `<state>/succession/<track@>.json` (`{predecessor, successor, step, attempts, at}`), a
cache for `status` and the notice only; every decision is re-derived from the server (R3's rule).

### 3.4 Home — the tick drives, a `LeanWorker opencode2 succeed` verb executes

Chosen: **the tick calls `LeanWorker opencode2 succeed --track <t>`** (one process, exit 0 done/skipped, 2 refused,
nonzero failed, `--json` result). The decision and every primitive stay in lean-worker; the tick owns *when*.

- Not a launcher post-run hook (3.1: the launcher is per worker run, and an orchestrator is not one).
- Not a verb the ending session calls (3.1: no shell at the line; it also makes the trigger depend on the failing
  party).
- Not re-implemented in sessionctl (a second copy of `SessionMeta`, `V2AgentFile`, I6's ids would drift; the repo
  already has the K-section primitives). Dependency direction stays: sessionctl calls `$LEAN_WORKER_BIN`, as the
  plugin already does for `context-line`.

**Concurrency.**

- *Per-track succession lock*: `<state>/tracks/<track@>.succession.lock`, `HeldFile` exclusive open, the same
  mechanism and folder as the lease's decision lock. It serialises two ticks and two verbs. It is not the dispatch
  lease: `TrackLeases` guards worker *launches* on an owner track (a launcher pid and a run dir). A succession is
  not a launch and must not take or refuse on the lease; a worker still in flight on the track when the
  orchestrator succeeds keeps its lease. The successor's later launches meet the lease like any orchestrator's: refuse
  with the `--after <run>` escape. The successor's first steer should name any live lease holder (the tick reads
  `<state>/tracks/<track@>.lease.json`), so the new session does not collide on its first dispatch.
- *Versus the plugin (R3)*: no lock is shared (different processes). Safety is the deterministic ids: the same
  successor id and the same steer id, the server answers an existing id unchanged and dedupes the steer. The verb
  re-reads `S` and `reloadFailed` before spawn and before the steer, like R3's pre-post re-read.
  **The #491 arbitration, r2 (the re-review found the r1 fork — the plugin's hold expired at 90 s, inside the
  verb's 3-minute grace, so the plugin spawned the successor before the revert could run): the order is one-sided
  — the verb goes first,
  unconditionally.** The revert arm skips the 3-minute turn-end grace entirely (the grace guards against racing a
  live turn; at R9's trigger the handoff is written and the turn has already ended) and never waits on the
  plugin's drive — the tick's first pass after the turn end runs the launcher-side triple plus the post-revert
  prompt. The FALLBACK (spawn) posture keeps the waits of R7's ruled posture — marked honestly (amended r3, the
  re-review's minor: "built waits" was wrong): the BUILT verb implements only the 3-minute turn-end grace
  (`SuccessionPlan.cs`'s `GraceOf`); the 10-minute `no-handoff` clock is RULED for the verb but UNBUILT in it
  (the clock exists as built code only in the plugin's drive): no `reloadFailed` and the `no-handoff`
  clock not yet past is **wait**, not spawn, and the 3-minute grace when `reloadFailed` is absent — a park lifts
  both (its `reloadFailed` is what they key on). **The plugin yields:** from the handoff write and turn end (R3's
  trigger) it HOLDS its R3 spawn for a config-bounded window — default 90 s, three 30 s tick cadences, sized to
  cover the tick's worst-case latency (one missed census pass plus the verb's bounded run; a config number, not a
  spec constant) — and the sizing carries a REQUIRED invariant (amended r4, the re-review 3's minor; CORRECTED by
  the re-review 4's follow-up 1): the invariant is **tick-latency + ride-out < hold** — each a config number,
  checked where the slice finalizes the numbers (the revert seam's slice sets the verb's side: the ride-out bound
  is one tick cadence, 30 s, so 30 + 30 < 90 holds on the defaults) —
  while the verb is mid-ride-out the hold stands, so the plugin cannot spawn against a mid-flight revert ("harmless
  race" covers two spawns, not a spawn against a revert), and expiry with no park implies the verb's
  attempt is over — reverted or parked — UNDER THAT INVARIANT, not unconditionally (the attempt starts at most one
  tick latency after the trigger, the hold's start; the r4 "strictly implies" was the unconditional wording the
  follow-up corrects). The hold expires with an over-line re-check only if the tick never came (the invariant is what
  keeps an expiry from landing mid-verb). There is no
  second re-check mechanism (the re-review's MAJOR: the plugin stores no crossing step id — `crossingOf`
  recomputes from the listing and returns -1 once it is empty — and a launcher refusal leaves no server-side
  trace): the hold's re-check IS R9's revert detection — the collapsed-listing signal (the history emptied, or
  the oldest-row id changed (whatever its type) from the life the state was built for, while `atLine`/`step` was
  set).
  Detected, the plugin clears the enumerated state, rebuilds from the empty read and never spawns — the session
  continues in place. The over-line history with the hold expired and NO `reloadFailed` park means the tick never
  came — the plugin's spawn proceeds (its built behavior, delayed). With a park read it stands down exactly as it
  does today and the TICK ALONE runs the fallback (R4's rule applied to the fallback) — and the parked owner's
  next tick selects the SPAWN, never another revert attempt (r3, the re-review's minor; R9 (e)). A staged
  boundary still on
  the row holds the spawn until it is committed or cleared. A FIRED, held drive decides NO `no-handoff` park
  (amended r3, the re-review's MAJOR): the hold — or a held boundary — is the plugin's own spawn gate and the
  drive has fired, so its own handoff evidence satisfies the handoff-existence clock; the drive must not fall
  through to the built 10-minute `no-handoff` check while it holds, or a handoff written near minute 9 parks
  `reloadFailed` mid-flight of the primary path. The same suppression covers the `Succession: none` arm (a drive
  ended at that gate is a fired drive too). No cycle remains: the verb never waits on the plugin,
  and the plugin's wait is bounded — the hold is a config number that expires on its own, and every expiry path
  lands in one of the three terminal states, the fired-held-drive suppression keeping a held drive from adding a
  fourth. The hold, the revert detection and clearing, the steer-key
  regeneration, the fired-held-drive suppression and the declaration gate added to the plugin's spawn land in the
  plugin-obligations slice (slice 6
  of the amended order).
- *Wake fabric*: K3 never posts to an archived session and resolves the highest generation, so wakes land on the
  successor once it exists, and before the archive both sessions are live but only the successor is the highest.
  A **parked lane that has no mintable work** (`Succession: none`) is not a candidate, stays as it is and still wakes
  on operator word through K3 as today. A wake queued for an exhausted owner with a valid handoff is itself the
  mintable-work signal (G-e): the tick runs `succeed` first with the wake text carried into the steer (K5's
  second leg), and the wake then reports delivered to the successor (the K2 id is not re-sent: a 409 is
  "accepted earlier"). A wake whose owner is exhausted and has **no** valid handoff stays undelivered for the
  handoff, as K5 rules.

### 3.5 What stays manual (operator acts)

- Installing/updating units: the tick's change (adding the census step), `opencode2 install`, the plugin pin
  bumps (the steer text shipped, 6bf9bee; the plugin-obligations slice's bump ahead), `context-line.json` edits,
  any change to the line.
- Deploying the trigger into the live trains: the tick step ships **disabled** (`succession.enabled: false` in
  sessionctl's `config.json`) and is enabled per track by the operator after the live probe of each slice.
- The `Succession: none` / missing-declaration decision, a `needs-attention` notice and a second consecutive miss.
- Publishing a new `LeanWorker` binary to `~/.local/bin`.
- Anything on a track without a valid handoff: the system never invents a handoff or a task for a session.

## 4. Slices

Order: spec first (it amends ruled text), then the smallest end to end slice. Each slice's live-probe gate is a
rule-keyed case (`HX-<rule>-<slug>`, H5's convention) recorded in `tests/LeanWorker.Harness/MEASURED.md` against
the real server on a scratch repo and a scratch track, never a live train.
**Amended 2026-12-20 (#491), then re-shaped by the review of the same day.** The revert seam is slice 1, BEFORE
the spawn ladder. The review then found the fallback slices already LANDED: old slices 1+2 (the decision core,
the declaration gate, the `succeed` verb with `--dry-run` and the `--json` contract, the track succession lock,
the `V2AgentFile.StageInWorkspace` extraction) shipped in **5aa4491**; old slice 3 (the executed ladder, the
state file, the wired loop guards, the resume path) in **7cfcd7f**; old slice 5 (the plugin's `Succession:`
steer text, the version and pin bump) in **6bf9bee**. The list below marks them DONE with their hashes; the
remaining work is slice 1 (the revert seam), slice 5 (the tick integration), a NEW slice 6 (the plugin
obligations R9 needs — the arbitration hold, the spawn re-check, the trigger-mark clearing, the steer-key
regeneration; the old slice 5's shape: one plugin change + a version bump + pins) and slice 7 (live enable).
**Gate names are rule-keyed per H5's convention (`HX-<rule>-<slug>`), not slice numbers.** The #491
amendment's original blanket shift (`HX-S1`→`HX-S2`, `HX-S2`→`HX-S3`, `HX-S3`→`HX-S4`, `HX-S4`→`HX-S5`,
`HX-S5`→`HX-S6-succession-declaration-steer`) is withdrawn: it collided three ways — with the S section's own
case ids (`HX-S3-info`, `HX-S5-fresh-db`, `HX-S6-restart-in-flight` had the numbers first, and the succession
`HX-S5-succession-declaration-steer` — the committed id, corrected r2: the r1 text said `HX-S6` — already doubled
`HX-S5-fresh-db`), with the ladder's BUILT
`HX_S3_verb_*` names (which the shift would have renamed on paper only), and with the probe's `HX-S0` record.
The built cases keep their built names (`HX_S3_verb_*`, `SuccessionSlice3Cases.cs` — the name carries the old
slice 3; the next code slice that touches the file renames them `HX_R7_verb_*`); every gate named here that
nothing built yet takes its rule-keyed name; MEASURED.md's two succession entries are renamed in place
(`HX-R9-revert-restart-probe` was `HX-S0-revert-restart-probe`; `HX-R2-succession-declaration-steer` was
`HX-S5-succession-declaration-steer` — corrected r2; the r1 text said `HX-S6-succession-declaration-steer`,
which no committed file ever carried). **Gate state:** none of the fallback slices' live gates has run —
MEASURED.md records none of the dry-run, staging, ladder or declaration-steer gates, and the built
`HX_S3_verb_*` smoke cases are not recorded as executed (the harness binary cache is absent on this machine);
what DID run is the landed slices' unit tests (5aa4491: 10328 passed; 7cfcd7f: 10378 passed, no succession
failures; 6bf9bee: 10382 passed — the commit messages' records) and the revert probe (MEASURED.md's
`HX-R9-revert-restart-probe` entry).

0. **Spec PR** (docs only). Amend `opencode-2-runtime.md`: R2's steer asks for the `Succession:` line; R4's "No retry
   of the succession" becomes "the plugin does not retry; the external trigger (R7) does"; new **R7** (tick
   trigger: the six-part signal, the ladder, the lock, deterministic-id sharing); K5's note on wake-triggered
   succession; I6 unchanged. DONE in 587ffab. Amended by #491 (2026-12-20): new **R9** — the in-session
   revert-restart PRIMARY path
   (the measured triple, the boundary rule, the busy-409 ride-out with the refused-commit clear-before-fallback
   rung, the measured side semantics with the metadata-survival gate item, the state that survives the same id,
   the arbitration rule, the plugin obligations with their own slice, L6's project-header rule) and the R3/R7
   demotion to the fallback — this slice 0 amendment is IN FLIGHT (the first review's seven MAJORs, then the
   re-review's two BLOCKERs, five MAJORs (findings 3-7) and the nit's record fixes, applied in the r2 pass; then
   the re-review 2's BLOCKER (the synthetic first row), three MAJORs (the held drive's `no-handoff` park, the
   plugin-free scratch repo, the restart-safe prompt retry) and three minors, applied in the r3 pass; then the
   re-review 3's BLOCKER (the pending-prompt rung's restart safety), two MAJORs (the verb's salted-key slice, the
   real first life's switch-row oldest case) and four minors, applied in the r4 pass, under
   operator review). Test surface:
   `StatusSkillTextTests`-style text pins if the skill text changes. Gate: operator review of R9. **No build
   step starts before it merges.**
1. **The revert-restart seam (R9, the primary path) — LANDED as the revert seam's slice (the #491 code slice):**
   the launcher-side revert triple on the succession client
   (every session-scoped call under L6's project header, the project learned from a list or create answer before
   the first by-id call) — stage the listing's OLDEST ROW, whatever its type (the R9 rule as amended r3; the
   keep-handoff variant stays stated-not-built) (200, `Session.Revert
   {messageID, files: []}`) → commit (204); the busy 409 (`SessionBusyError`) ridden out on BOTH calls (retry
   after the session goes idle, bounded by ONE ride-out bound for the attempt's pre-commit phase — the invariant
   tick-latency + ride-out < hold per follow-up 1, the verb's side set: ride-out 30 s, one tick cadence, so
   30 + 30 < 90 holds on the defaults, and the plugin-obligations slice config-checks the relation when it
   finalizes the hold); a refused COMMIT past the ride-out leaves the boundary STAGED, so its rung DELETEs
   `…/revert` and confirms `revert` null BEFORE handing over; a refused stage needs no cleanup
   (measured; the empty-listing and id-less-oldest-row cases refuse the arm loud — a shape or world error, no row
   persisted yet, the next tick re-derives); a refused triple past that rung, or an unreadable session, hands over
   to the
   landed fallback ladder (slices 2-4 below; a revert-caused `reloadFailed` park makes the NEXT tick enter the
   ladder directly — the revert arm not retried, r3); the verb's steer-key read goes DUAL-SHAPE in this slice
   (amended r4, the re-review 3's MAJOR): the built verb matches the unsalted `LineSteerId(sessionId)`
   (`SessionMeta.cs:129`, used at the "blocked at line, turn ended" exhaustion rung and the handoff-anchor
   fallback), so slice 1 makes it compute the same oldest-row salt slice 6's plugin
   build salts with (R9 (a)) and match EITHER id — the unsalted plugin of today and the salted plugin of slice 6
   are both found, and no ordering of plugin and binary updates breaks the verb's line-steer detection (no salted
   key is GENERATED by the launcher: the salted id is computed only to match);
   the LANDED `SuccessionPlan` outcome (5aa4491) gains the
   revert-first arm (`Revert | Spawn | Skip | Refuse`) — LANDED as `SuccessionKind.Revert` —
   over the same read model, the same detection signal and the same `Succession:` declaration gate (Q3); the arm
   REFUSES on a session the reload plugin COVERS (the re-review 4's follow-up 5, the transition rule: the plugin
   listed active at the session's location from its pinned folder, R1's own location check, fail closed — until
   the plugin-obligations slice deploys the hold and the revert detection, the landed fallback runs there
   unchanged; the refusal lifts with the slice-6 deployment), and the plan's park check is NARROWED (follow-up 2):
   a `reloadFailed` whose cause names a revert rung (`revert-stage` | `revert-commit` | `revert-prompt`, the
   vocabulary the slice finalizes) selects the fallback directly and never another revert attempt, while an older
   park of any other cause does not decide the arm — the verb CLEARS such a stale park once the revert has
   committed (best-effort, noted when it fails; the (e) converse built now);
   the commit-succeeded-prompt-failed rung (the boundary-target id and the pending-prompt fact PERSISTED in the
   succession state file BEFORE the commit and READ-BACK verified — no row on disk, no commit: a state root can
   be absent (`StateRoot` null) and `SuccessionState.WriteFile` silently skips a null path, the ladder's own
   pass-through, `SuccessionLadder.cs:115,130`; the state row authoritative for this rung, r3 — amended r4 (the
   re-review 3's BLOCKER, the four holes) and narrowed by the re-review 4's follow-up 3: the file is PER TRACK,
   so the pending-prompt fact rides the track's row object as the `pendingPrompt` object {session, target,
   attempt, handoff, at} BESIDE the ladder's fields (a ladder row never carries the object; every ladder write
   retires it by dropping it — `With` does that on purpose), and the read-back verifies THIS attempt's ids — the
   object's session, boundary target and attempt against the attempt in hand, a swallowed write or a stale row of
   an earlier life failing it; "delete the row" removes exactly the `pendingPrompt` object, the row object
   itself stays); the next tick branches on the LISTING — the prompt goes ONLY IF the
   boundary-target id is GONE from it (the commit happened); the target still listed means the session was never
   reverted, no prompt goes and the row is dropped (a boundary still staged is finished (the commit retried) or
   cleared first, and the row is never cleared while a boundary stands; the refused-commit rung deletes the row
   with its clear); a `reloadFailed` whose cause names a revert rung wins over a row — the row is dropped and the
   ladder runs (the narrowed precedence, follow-up 2);
   the prompt retried within the hold window, then parked `needs-attention` WITH the row dropped (the re-review
   4's follow-up 4, the disposition taken: a later tick must not send "continue from the handoff" into a session
   the operator already restarted — the notice row stands for `status`, no later tick prompts off the dropped
   row). The arm's outcomes join the verb's contract: decision "revert" over the landed eight keys (a handover to
   the fallback prints the fallback's own object, decision "spawn", the failed rung in the reason — the tick
   reads the last object on stdout).
   Tests:
   xUnit with fakes — the ride-out ladder (busy → idle → refused), the no-clean-up-after-a-refused-stage pin, the
   clear-before-fallback pin for a refused commit, the
   idle-row tolerance in any message-list diff (every turn end and the revert clear append one), the
   boundary-target rule (the listing's oldest row, whatever its type; the keep-handoff variant's rule stated, not
   built), the pre-commit persist and the next-tick prompt-from-state pin, the
   prompt-failure rung, and the restart-safety pins (amended r4, the re-review 3's BLOCKER): no verified row —
   no commit; the target still listed — the row dropped with no prompt, a staged boundary finished or cleared
   first; the refused commit deletes the row; the park over a stale row. Plus the dual-shape key pin (r4): the
   verb's line-steer detection matches the unsalted id AND the oldest-row-salted id. Gate
   `HX-R9-revert-restart` — runs WITHOUT the plugin (the r2 gate split, the re-review's MAJOR: the gate's
   second-exhaustion steer needs slice 6's key regeneration, which cannot precede slice 1, and under today's
   plugin it would hit the arbitration's blockers besides). Amended r3 (the re-review's MAJOR: the
   "plugin-free scratch repo" does NOT exist — the install registers the plugin folders in the v2 home's GLOBAL
   config, `Opencode2Install.cs`'s `WriteSettings` plugin list, seeded from `<v2 home>/plugins/`, so a repo
   without the folder still loads the plugin): the gate runs against a scratch v2 HOME (or a scratch server)
   whose global `plugins` list omits `lean-worker-reload`, assembled by hand for the gate — the verb's
   `opencode2 install` always seeds both — or, alternatively, against the stock home for its VERB-SIDE
   observations only, with every plugin-interaction observation moved to `HX-R9-plugin-obligations`: the verb
   alone on a scratch session. The
   `HX-R9-revert-restart-probe` replayed against the real server on a METADATA-CARRYING
   scratch session — role, handoff and generation intact after the commit (the probe's own session carried none,
   so metadata survival is part of this gate); a session with
   a two-turn history takes the triple, the listing drops to 0 under the same id, the fresh succession prompt runs
   in-session, a still-refused stage lands on the fallback arm, and a SYNTHETIC-targeted boundary stages and
   commits (the OPEN measurement: `revert/stage` on a synthetic id — the real flow's target, the probe's
   user-row staging left it unmeasured); and a SWITCH-row-targeted boundary (amended r4, the re-review 3's
   MAJOR): the gate stages on the session's REAL first-life oldest row — MEASURED.md records
   `agent-switched`/`model-switched` rows ahead of the first user message, and the #490 start switches the model
   right after create — and reads the session row's `model` and `agent` after the commit (whether the commit
   undoes the pinned model or agent is unmeasured; the staging/committing on a switch row is OPEN with the
   synthetic case); and the dedupe-survival OBSERVATION (observed,
   not a pass/fail item): the gate records whether a second exhaustion-and-restart delivers its handoff steer
   under TODAY's keys — the dedupe-outlasts-a-revert question R9 names open, feeding slice 6's gate, which owns
   the check (the steer's delivery there proves the key regeneration).
2. **Decision core + `--dry-run`** — **DONE (5aa4491**; the old slice 1, renumbered 2 by #491): the
   FALLBACK ladder's detector — the `SuccessionPlan` pure
   function, from an `ISuccessionApi` read model (sessions, messages, fill, line, handoff file read) to
   `{Spawn|Skip(reason)|Refuse(reason)}`, and `opencode2 succeed --dry-run --track` under the track succession
   lock with the `--json` contract; the declaration gate Q3 (none = skip, missing/malformed = skip +
   needs-attention, never spawn). Unit table for every row of
   3.1's signal and the four false positives, with fakes (the `IWakeSessions` pattern); the handoff safe-open cases
   reuse #298's. Live gate `HX-R7-decision-dry-run` — PENDING (not run): dry-run against a scratch session over
   the line (low line via a scratch
   `context-line.json`) says Spawn; a fresh session says Skip(not exhausted).
3. **Agent staging seam** — the extraction **DONE (5aa4491**: `V2AgentFile.StageInWorkspace` extracted, the
   `OpencodeRuntime.StageAgentFile` call site on the shared seam); fallback-only — a revert keeps the session's
   own agent. Tests: the
   11 DenyFloor/agent-stage pins unchanged, new pins for the shared seam and fail-loud roots (landed with the
   extraction). Live gate `HX-R7-agent-stage` — PENDING (not run): a
   session created in a repo with no `.opencode/agent` file dies "Agent not found"; after staging it does not (the
   measurement the 2026-12-19 fleet failure already made, repeated for the verb).
4. **Spawn + steer + liveness + archive** — **DONE (7cfcd7f**; the old slice 3, renumbered 4 by #491): the
   fallback ladder executed, `succeed` without
   `--dry-run`: steps 2-6, the lock, the state file, the loop guards wired, the resume path made reachable.
   Fake-API ladder for every row of the failure table, id determinism and equality with the plugin's
   (a golden against R3's hash inputs, as `SessionMetaTests`), idempotent re-run at each step, lock contention
   (~45 tests, the commit's record: the suite green, no succession failures). Harness smoke BUILT, EXECUTION NOT
   RECORDED: `HX_S3_verb_*` (`SuccessionSlice3Cases.cs` — the legacy name keeps the old slice 3; renamed
   `HX_R7_verb_*` by the next code slice that touches the file): scratch track, exhausted session, one `succeed`;
   successor alive with a finished step, predecessor
   archived; second `succeed` is a no-op; kill the verb between spawn and steer and re-run; plugin racing
   (R3 enabled and the verb run at the same instant, one successor, one steer delivered).
5. **Tick integration** (sessionctl repo, outside this one; this repo
   ships the contract — the contract half LANDED with 5aa4491: the
   verb's exit codes and `--json` shape are pinned): census step, config flag
   (default off), grace, loop guard, notices, wake-triggered succession (G-e). NOT BUILT. Gate
   `HX-R7-tick`: with the flag on
   for the scratch track only, a session forced into `reloadFailed` (plugin path broken) is succeeded within two
   ticks; a `Succession: none` track is untouched; a wake to an exhausted track reaches the successor.
6. **Plugin obligations (R9's arbitration) — LANDED (2026-12-21, #491 slice 6; the hold, the detection, the exact
   clearing, the declaration gate, the salted keys, the no-hold park suppression are in the plugin
   `lean-worker-reload` 1.2.0, pin `sha256-sKtHlUe0+l571OGUk8DhuTMInHmXwxJe6twxYdcvCuo=`; its tests are the tests
   leg's)**; the old slice 5's shape (one plugin change + a
   version bump + pins, hashes updated as for the guard). The plugin: HOLDS its R3 spawn for the config-bounded
   window after the handoff write and turn end (default three tick cadences; a config number, not a spec
   constant), the hold a spawn gate that sets no clock R7 reads; re-checks by R9's revert detection — there is no
   stored crossing id to recompute against (`crossingOf` returns -1 on an empty listing) and no launcher refusal
   is readable server-side: every drive and check read tests the COLLAPSED-LISTING signal (the history emptied,
   or the oldest-row id changed (whatever its type) from the life the state was built for, while
   `atLine`/`step` was set);
   detected, it CLEARS the reverted life's state EXACTLY (the re-review's BLOCKER — the built code keeps it all):
   `atLine` and `lineSince`; the cached `step` and the `fill` from it (a kept `step` fails every new check
   `step-read`); the held `failure`; the steer keys' `steered`/`pending` (and `inFlight`); the hooks' write and
   end marks `writeSeq`/`endSeq`/`written` (today `triggered` accepts them alone: a kept pair spawns, or re-posts
   the steer, after the revert); the crossing and line times `crossingCreated`/`steerCreated`; and the shared
   succession marks `decided`/`successor` with the succession clocks (the #304 clock list — part of the duty, not
   the whole of it) — then rebuilds from the empty read; ADDS the declaration gate to its spawn (the plugin today
   has none — it spawns on write plus turn end): the `Succession:` line read from the handoff file it just
   steered for (the same #298 safe-read the trigger's read-back makes), `none` and a missing or malformed line
   spawn nothing; REGENERATES the steer keys with the current life's OLDEST-ROW id, whatever its type (R9 (a),
   r2, retargeted r3 — the r1
   alternatives are dropped: the reverted handoff turn's message id is gone from the listing after the commit and
   a per-session restart ordinal resets on a server restart, neither deterministic across instances), the
   fail-cause and `reloadFailed` marker keys salting with the same component (the verb's matching half is slice
   1's dual-shape key read — this slice's salted build must not ship before that read is in the published
   binary, the dependency line; r4); restates one-steer-per-LIFE (R2's
   amendment); and SUPPRESSES the `no-handoff` park for a fired, held drive (r3, the re-review's MAJOR: while
   the hold stands — or a boundary holds the spawn — the drive must not fall through to the built 10-minute
   `no-handoff` check, plugin:2514-2536; the `Succession: none` arm's "no park" needs the same suppression). The
   steer-text half of the old slice 5 already SHIPPED (6bf9bee). Tests: plugin text pins, `PluginPins`, the
   hold/detection/clearing unit table over a fake server. Operator deploys. Gate
   `HX-R9-plugin-obligations`: with the plugin carrying the hold, an exhausted session at the line is
   revert-restarted by the verb inside the window with NO successor spawned (the detection stands the plugin
   down); a session whose triple is refused past the ride-out parks `reloadFailed` — the plugin abandons and never
   spawns, and the TICK's ladder spawns after the park (the boundary cleared); and the second-exhaustion steer,
   moved here from slice 1's gate: a second exhaustion-and-restart of the same session delivers its handoff steer
   (the regenerated key proves the dedupe did not drop it).
7. **Live enable** (operator act, section 3.5): the flag on per train, watched for two real exhaustions; `status`
   shows succession notices.

Landed: slices 2, 3's extraction, 4 and the steer text (5aa4491, 7cfcd7f, 6bf9bee), and — the revert seam's slice
(the #491 code slice, 2026-12-20) — slice 1: the revert triple's typed seams, the `SuccessionRevert` arm over the
landed plan's new `Revert` verdict, the pending-prompt row and its resume, the dual-shape steer-key read, and the
five re-review-4 follow-ups' dispositions (the plugin-covered refusal, the corrected invariant, the read-back's
target check, the needs-attention park's row drop, the narrowed park precedence with the stale-park clear). Slice 1
is NOT independent — it extends the landed `SuccessionPlan` outcome and rides the declaration gate and the verb
contract 5aa4491 put in the tree; its tests are the tests leg's (the expected-red list is in the slice's report).
Slice 5 (the tick) needs slice 4's landed ladder and ships only the contract (already pinned). Slice 6 (the plugin
obligations) needs slice 1's semantics — the hold window, the revert detection, the mark-clearing and the
steer-key rules are R9's — and lands as one plugin change + pin bump; it cannot precede slice 1. Amended r4 (the
re-review 3's MAJOR), now SATISFIED by the revert seam's slice: slice 6's salted-key build REQUIRES the verb-side
dual-shape key read to be in the published binary first — the built verb now matches BOTH shapes (the unsalted
`LineSteerId(sessionId)` and the oldest-row-salted one, `SuccessionPlan`'s dual-shape index), so the incompatible
window exists only if a salted plugin build ships before the dual-shape verb is PUBLISHED — which this ordering
forbids (a salted plugin without the dual-shape verb would deafen the verb to the
line steer: the exhaustion rung and the handoff-anchor fallback die, silently — a false green, not an error).
With the verb understanding BOTH shapes from slice 1 on, every mixed ordering of binary and plugin updates stays
consistent — and the ordering HOLDS as landed: slice 6's salted plugin build (2026-12-21) lands on the published
dual-shape verb (d2e68c2, already in the published tree), so no salted plugin ever faces a single-shape verb. Slice 7
(live enable) needs 5 AND 6 AND
slice 1: the primary path must be live before the flag turns on, or enablement lights a fallback-only
succession.

## 5. Open questions for the operator

1. **Which population was #30's session?** If it was a plugin-covered orchestrator, the gaps are G-a..G-e and this
   design stands. If it was a sessionctl-created track session without `role: orchestrator` / `handoff` metadata
   (G-c), the verb must synthesise the successor's metadata from sessionctl's track registry, and the
   handoff path would come from there. This needs sessionctl's WP-L1 note, which I did not read. Which was it,
   and what caused R3 not to run in the manual case (the `reloadFailed.cause`, if any)?
2. **Where does the tick live**: confirm sessionctl calls `LeanWorker opencode2 succeed` (this design) rather than
   linking lean-worker code.
3. **Missing `Succession:` line with a fresh handoff**: recommended no spawn plus `needs-attention`. Alternative:
   treat as `continue`. The alternative costs a possible spawn loop; the guard in 3.2 bounds it.
4. **Loop guard numbers** (20 min / 10 steps / 6 per day) are guesses; no measured exhaustion cadence exists in this
   repo. Confirm or supply.
5. **"End" for the predecessor**: archive (R3's rule, and K3 never posts to an archived session) versus
   archive plus interrupt of a still-running turn. Recommended: archive only, an interrupt only if the turn is
   demonstrably running after the successor's first step (#300 path).
6. **Past-the-line hard exhaustion**: if the session compacted natively (R5 backstop) before it wrote a handoff,
   the "handoff" is the compaction summary written into `metadata.handoff`'s place. Is that a valid handoff for
   succession, or does that case stay manual?
7. **Per-track opt-in granularity** for slice 7: flag per track, per repo or global.
8. **Model for the successor**: R3 takes it from the predecessor's newest finished assistant message. Keep, or
   should an operator-set model for the track win?
9. **(#491, left open by the amendment) A flag for the primary path**: does R9's revert-restart need a per-track
   flag of its own, or does R7's per-track succession flag govern both paths (the primary and the fallback
   sharing one switch, the same default-off and enable-after-live-probe posture)? The verb is one component; the
   revert is a launcher-side mutation of an operator's live session, which may deserve its own switch.
10. **(#491, left open by the amendment) The keep-handoff variant's default**: the primary path stages the message
   listing's OLDEST ROW, whatever its type (the probe's was its first user message — a full restart, the probe's
   recommended target: an empty-history session under the same id, the
   handoff text sent as the fresh first prompt). The stated-but-not-built variant that keeps the handoff-carrying
   turn targets the first message AFTER that turn (the boundary keeps everything strictly before the target).
   Which is the default when the operator enables the path?
11. **(#491 review) The revert-restart loop bound**: R9's revert is unbounded today — no generation increment, no
   cap consumption — so a session that re-exhausts at once after each revert could revert for ever. Bind it (a
   per-session revert cap, or R7's 20-minute/10-step guard applied to the post-revert steps), or declare it
   unbounded with a reason; and settle whether the fallback's age-from-original-`time.created` behavior after a
   revert (a revert keeps the row's `time.created` — measured) is the intended bound for post-revert fallbacks.
   The park semantics of a revert failure ride here too (R9's (e) recommends the R4 `reloadFailed` park; the
   operator confirms).
