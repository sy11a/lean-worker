# Succession on exhaustion — the mechanical trigger (sessionctl#30)

Status: DESIGN, no code. Date: 2026-12-19. Read-only toward `src`.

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
path stays the fast path and is not modified except for one steer-text line (slice 5).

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
line: the next round>` or `Succession: none`. The steer text that R2 sends (slice 5) asks for it. The tick reads the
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

### 3.3 Spawn + steer — API sequence and failure ladder

Reuse R3's identities so the plugin and the tick can race harmlessly: the same session id, the same steer id, the
server's id dedupe (`HX-R2-steer-repeat`, K2) makes a double delivery a no-op.

Steps (a new lean-worker verb `LeanWorker opencode2 succeed --track <t> [--dry-run] [--json]`, section 3.4, executes
these; it holds all the primitives: `SessionMeta`, `Opencode2Api`, `V2AgentFile`, `WakeSender`):

1. **Re-evaluate** the signal under the track's succession lock (3.4). `--dry-run` stops here and prints the
   decision and the reason.
2. **Stage the agent into the successor's scope.** The server reads file-form agents per project directory
   (measured 2026-12-19). Write `<directory>/.opencode/agent/lean-worker.md` for the track's repo root with
   `V2AgentFile.Text(provider, model)`, the model from `S`'s newest finished assistant message (R3's rule).
   `OpencodeRuntime.StageAgentFile` does this inline for runs; slice 2 extracts the write into a shared
   `V2AgentFile.StageInWorkspace(root, provider, model)` (fail loud on a missing/unwritable root). The directory is `S`'s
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
  re-reads `S` and `reloadFailed` before spawn and before the steer, like R3's pre-post re-read. The verb refuses
  while the plugin's non-failed drive is in progress: no `reloadFailed` and the 10-minute `no-handoff` clock not yet
  past means **wait**, not spawn, so the tick only acts in G-a..G-e. The tick evaluates "exhausted" but waits a
  grace of 3 minutes after the turn ended before acting when `reloadFailed` is absent.
- *Wake fabric*: K3 never posts to an archived session and resolves the highest generation, so wakes land on the
  successor once it exists, and before the archive both sessions are live but only the successor is the highest.
  A **parked lane that has no mintable work** (`Succession: none`) is not a candidate, stays as it is and still wakes
  on operator word through K3 as today. A wake queued for an exhausted owner with a valid handoff is itself the
  mintable-work signal (G-e): the tick runs `succeed` first with the wake text carried into the steer (K5's
  second leg), and the wake then reports delivered to the successor (the K2 id is not re-sent: a 409 is
  "accepted earlier"). A wake whose owner is exhausted and has **no** valid handoff stays undelivered for the
  handoff, as K5 rules.

### 3.5 What stays manual (operator acts)

- Installing/updating units: the tick's change (adding the census step), `opencode2 install`, the plugin pin bump of
  slice 5, `context-line.json` edits, any change to the line.
- Deploying the trigger into the live trains: the tick step ships **disabled** (`succession.enabled: false` in
  sessionctl's `config.json`) and is enabled per track by the operator after the live probe of each slice.
- The `Succession: none` / missing-declaration decision, a `needs-attention` notice and a second consecutive miss.
- Publishing a new `LeanWorker` binary to `~/.local/bin`.
- Anything on a track without a valid handoff: the system never invents a handoff or a task for a session.

## 4. Slices

Order: spec first (it amends ruled text), then the smallest end to end slice. Each slice's live-probe gate is a
`HX-S*` case recorded in `tests/LeanWorker.Harness/MEASURED.md` against the real server on a scratch repo and a
scratch track, never a live train.

0. **Spec PR** (docs only). Amend `opencode-2-runtime.md`: R2's steer asks for the `Succession:` line; R4's "No retry
   of the succession" becomes "the plugin does not retry; the external trigger (R7) does"; new **R7** (tick
   trigger: the six-part signal, the ladder, the lock, deterministic-id sharing); K5's note on wake-triggered
   succession; I6 unchanged. Test surface: `StatusSkillTextTests`-style text pins if the skill text changes. Gate:
   operator review of R7. **No build step starts before it merges.**
1. **Decision core + `--dry-run`** (smallest e2e slice that proves the detector): `SuccessionPlan`, a pure function
   from an `ISuccessionApi` read model (sessions, messages, fill, line, handoff file read) to
   `{Spawn|Skip(reason)|Refuse(reason)}`, and `opencode2 succeed --dry-run --track`. Tests: xUnit table for every row of
   3.1's signal and the four false positives, with fakes (the `IWakeSessions` pattern); the handoff safe-open cases
   reuse #298's. Gate `HX-S1`: dry-run against a scratch session over the line (low line via a scratch
   `context-line.json`) says Spawn; a fresh session says Skip(not exhausted).
2. **Agent staging seam**: extract `V2AgentFile.StageInWorkspace` from `OpencodeRuntime.StageAgentFile`. Tests: the
   11 DenyFloor/agent-stage pins unchanged, new pins for the shared seam and fail-loud roots. Gate `HX-S2`: a
   session created in a repo with no `.opencode/agent` file dies "Agent not found"; after staging it does not (the
   measurement the 2026-12-19 fleet failure already made, repeated for the verb).
3. **Spawn + steer + liveness + archive** (`succeed` without `--dry-run`): steps 2-6, the lock, the state file.
   Tests: fake-API ladder for every row of the failure table, id determinism and equality with the plugin's
   (a golden against R3's hash inputs, as `SessionMetaTests`), idempotent re-run at each step, lock contention.
   Gate `HX-S3`: scratch track, exhausted session, one `succeed`; successor alive with a finished step, predecessor
   archived; second `succeed` is a no-op; kill the verb between spawn and steer and re-run; plugin racing
   (R3 enabled and the verb run at the same instant, one successor, one steer delivered).
4. **Tick integration** (sessionctl repo, outside this one; this repo ships the contract): census step, config flag
   (default off), grace, loop guard, notices, wake-triggered succession (G-e). Contract tests in this repo: the
   verb's exit codes and `--json` shape are pinned (`LauncherProgramProcess`-style). Gate `HX-S4`: with the flag on
   for the scratch track only, a session forced into `reloadFailed` (plugin path broken) is succeeded within two
   ticks; a `Succession: none` track is untouched; a wake to an exhausted track reaches the successor.
5. **Plugin steer text + version pin**: `lean-worker-reload` asks for the `Succession:` line (one changed string, a
   version bump, hashes updated as for the guard). Tests: plugin text pin, `PluginPins`. Operator deploys. Gate
   `HX-S5`: R2 steer at the line yields a handoff carrying the line in a live probe.
6. **Live enable** (operator act, section 3.5): the flag on per train, watched for two real exhaustions; `status`
   shows succession notices.

Slices 2 and 5 are independent of 1 and can go in parallel with it. 3 needs 1 and 2. 4 needs 3. 6 needs 4 and 5.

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
7. **Per-track opt-in granularity** for slice 6: flag per track, per repo or global.
8. **Model for the successor**: R3 takes it from the predecessor's newest finished assistant message. Keep, or
   should an operator-set model for the track win?
