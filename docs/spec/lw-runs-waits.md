# Specification: lw runs and waits (`lw run`, `lw wait`, the waits view)

- **Status:** draft v1, 2026-12-06. Spec-first stage of lean-worker#363 (`decision:do`): this document is what the
  build implements. A requirement changes through a pull request on this file; a decision changes only on the
  operator's word.
- **Decisions:** [../decisions/0001-opencode-2-first.md](../decisions/0001-opencode-2-first.md) (D1-D22) stand
  unchanged. Where this text and a decision disagree, the decision wins.
- **Evidence:** the session-orchestrator investigation (private): article §4b (the three-tier wait-watching design,
  adopted as corrected by f4, ruling item 18), §9 (spikes S1-S5, all PASS), §10 (operator rulings, esp. the
  2026-12-06 boundary amendment), §11 (run ledger); spike notes S1-S5. This file cites them; it does not re-prove
  them.
- **Split of the work (operator ruling, 2026-12-06):** a new small private repo, `sy11a_sessionctl`, owns the
  process end-to-end on the machine side: store initiation (registry + outbox, durable files), the tick, the
  tier-2 cgroup tap, the `ExecStopPost` edge hook, the delivery of wakes, and the installation of its units and
  timers. lean-worker stays the worker-side mechanics: the verbs `lw run` and `lw wait`, the stamp `lw run` writes
  at launch, and the waits view — which renders sessionctl's snapshot and keeps no store of its own. The stamp
  format, the store location and the snapshot shape are the contract between the two; sections 3, 4, 5 and 6 name
  that contract as sessionctl must build it. lean-worker adds no resident process.
- **Requirement letters** (internal to this file; no letter of `opencode-2-runtime.md` is reused): `U` `lw run`,
  `A` `lw wait`, `O` the outbox and store, `G` deadline, escalation and tick, `N` the waits view, `E` the tier-2
  wrap, `F` the Claude-side sender rule, `X` cutover and boundaries. Each requirement names how it is proven:
  `unit` (a test in `tests/LeanWorker.Tests`), `live` (a machine probe against the user manager; S3/S5 proved the
  substrate this way) or `doc` (rule text, checked in review).

## 0. Scope and hard limits

- **0.1** Covered: the two verbs (`lw run`, `lw wait`) and the stamp they write; the store contract (location and
  shapes); the tick's, outbox's and tier-2 wrap's behaviour as sessionctl must implement it; the waits section of
  `lw status` and `lw status --watch`; the Claude-side sender rule; the cutover boundary against
  `sy11a-unit-run`/`sy11a-unit-notify`. Not covered and not touched: succession mechanics, the attention states,
  the decisions inbox, held-wake fate beyond the named default, `sy11a_proxyctl`/`sy11a_egressctl`/
  `sy11a_securityLabs`, and every rule and file of `docs/spec/opencode-2-runtime.md` (this spec is v1-side tooling
  beside it). (2026-12-06 amendment) `doc`
- **0.2** No root, ever. Every mechanism runs as the invoking user against the systemd user manager. Tier-2
  attribution is cgroup-first: no argv heuristics; cn_proc stays deferred to its own spike (root surface on the
  daily driver must be justified, and per-session subcgroups already attribute without it). (item 18, S5) `live`
- **0.3** lean-worker ships no resident process and no always-on unit. The only always-on piece of this design is
  sessionctl's tick (G1), which carries the liveness contract of piece 9 (G7). Everything lean-worker adds is a
  verb that runs and exits, a property it stamps onto a transient unit, or a reader of files. (x2 M6) `doc`
- **0.4** Auto-kill never happens. Killing background work is a human act-verb; nothing here sends a signal to a
  unit, scope or process it watches, and no deadline is wired to any systemd timeout or kill property. Overdue
  work escalates (G4); the operator kills. (operator, 2026-12-05, item 19) `doc`
- **0.5** Background work of a session goes through `lw run`. A bare `cmd &` and a hand `systemd-run` are banned
  by rule (the skill text, wait-guard style, not by hope): a manager-spawned transient escapes the session's
  cgroup and its attribution is unsolved (f4 §3.1), so the ban is load-bearing. The machine does not refuse the
  violation; it surfaces as a tier-2 row and the census's one alert on first appearance (E6, N3). (items 4/6, 18)
  `doc`
- **0.6** The gates stand: every `dotnet` command goes through the gate lock; the analyzers' gates, the test
  battery and the review path apply to the new verbs as to the old code (max-.NET rule, 2026-12-06 ruling). No
  gate is loosened for this work. `doc`
- **0.7** The launcher's systemd contact points stay exactly what they are: reads through
  `systemctl --user show -p <prop> --value <unit>` as `UnitCgroup` does today and the collision probe
  `systemctl --user list-units 'lw-*.service'` (U3) — argument list, no shell, fixed paths `/usr/bin/systemctl`
  or `/bin/systemctl` — and never `systemctl` to install, enable or start a unit file. `lw run` adds one new
  contact point, `systemd-run --user` for transient units (U4); it never touches another unit. (S1 discipline)
  `unit`

## 1. `lw run` (U) — tier 1, the door

- **U1** `lw run [--track <t>] [--owner-track <o>] [--run <id>] [--deadline <dur>] [--note <text>] -- <command>
  [args…]` launches one transient systemd user service and returns at once. It is background work's only door: the
  unit is stamped (U2), its end is an edge (O2), its end wakes the owner (A5, G6). Exit codes: 0 launched, 2
  refused (no store, no hook, no track, bad name, name taken, `systemd-run` failed), each with its reason on
  stderr. `run` and `wait` join the verb switch of `Program.cs` beside `status`; today a bare first word reaches
  `ArgReader` and is refused as an unknown option (exit 2), so the new verbs shadow no working invocation — the
  build's first unit pins that. (article §4b tier 1) `unit`
- **U2** The stamp is written before the launch (write-ahead, as the wake log K4 is): the launch record
  `<state>/sessionctl/launches/<unit>.json` = `{"schema":1, unit, track, owner, run, deadline, note, createdAt,
  callerKey}`. `track`/`owner` resolve per the I5 chain (`--owner-track`, else `LEAN_WORKER_TRACK`, else the
  repository name of the caller; none: refused, exit 2 — tier 1 has no ownerless launches and no warning
  downgrade, D6). `run` = `--run <id>`, else `r<yyyyMMddTHHmmss>-<4 hex>` in the charset of `OwnerKeys.RunId` — bare
  second-resolution stamps collided under S3's 4-unit bursts, so the suffix is A2's waitId style. `deadline`
  = `--deadline`, else the store's `waits.default` (`config.json`, G2), stored as RFC 3339 UTC. `callerKey` is
  the caller's
  first owner key (`OwnerKeys.CallerOf`). UTF-8 JSON, mode 0600, written by exclusive create: the content goes to
  a temp file in the same folder, then `link()` onto the final name — `EEXIST` loses the race and exits 2 (name
  taken); rename-over is only ever a content swap of a name this verb created, never the stamp's first create; a
  link at the path refused. The stamp file is the attribution mechanism; nesting is not (S5
  verdict 3: the manager-created job scope lands as a sibling under `app.slice`). `unit`
- **U3** The unit is `lw-<track@>.<run>.service`: `<track@>` is the track with every `/` written as `@` (I1, T6's
  disk form), `run` the run id; every character stays inside systemd's unit-name alphabet
  (`A-Z a-z 0-9 . _ @ -`). A track with a part that starts with `.` is refused (exit 2) before the stamp, as T6
  refuses it. A unit name already loaded (`systemctl --user list-units 'lw-*.service'`) or already stamped is a
  collision: exit 2 naming the unit. `unit`
- **U4** The launch is one `systemd-run --user` call (argv, no shell): `systemd-run --user --unit=<unit> --collect
  -p Description=lw <track> <run> -p ExecStopPost=<state>/sessionctl/bin/lw-edge <unit> [-p
  Environment=LEAN_WORKER_STATE_DIR=<state>] -- <command> [args…]`, the Environment property present exactly when the
  caller set `LEAN_WORKER_STATE_DIR` to an absolute path (its only effective form): the ExecStopPost hook inherits the
  unit's environment, not the caller's session, so without the pin a store at a non-default state directory loses
  every edge wake to the hook's default-store resolution (#382). The pinned value must be a plain absolute path of a
  unit line (the sweep timer's rule: `A-Z a-z 0-9 / . _ @ + -`, no `.` or `..` part); anything wilder is refused
  (exit 2) before the stamp, after the edge hook's own path check, whose rule the wilder characters fail first. A
  relative or unset value pins nothing, and the unit stays as the default-store deployments know it.
  `--collect` always: the unit garbage-collects after its end, and the edge precedes the GC often enough that the
  tick heals the rest (G3, S5 verdict 4). The deadline of U2 is never passed to systemd (0.4). Hard rule of the
  verb: `lw run` refuses any argument containing `$` (exit 2, naming the argument) — systemd unescapes `$$` in
  unit commands (S3's footgun), so a shell variable would reach the unit corrupted. If the call fails (the exit 2
  path of U1), `lw run` deletes its U2 stamp before exiting — a stamp for a unit that never started would haunt
  the tick's reconciliation (G3) forever. `unit`
- **U5** Preconditions, in order, each refusing exit 2 with its reason: the store root `<state>/sessionctl/`
  exists and is a real directory (never a link) holding `launches/`, `waits/`, `outbox/`, `bin/` (sessionctl
  initiated the store, O1; the message names the path and says to install or enable sessionctl); `config.json`
  (G2) is read by the launcher's config-layer rules, not a
  precondition refusal: missing = the defaults stand, malformed = skipped with one log line (defaults stand), a
  link at the path = refused (exit 2, O1's no-links rule); `bin/lw-edge`
  under it is a regular file with an execute bit whose real path, and every link on the way to it, lies outside
  the current repository, worktree and run dir — the same discipline as the `msg-relay` PATH search (K as built);
  no name collision (U3's probe is advisory — the stamp's exclusive create is the arbiter, U2); the stamp write of
  U2 succeeded. The edge hook is sessionctl's program; lean-worker
  never runs it, only names it in the unit property. `unit`
- **U6** On success `lw run` prints one line to stdout and exits 0: `launched <unit> (track <t>, run <r>, deadline
  <RFC3339>); the unit's end wakes <owner track>; register the wait with lw wait`. It does not wait, does not
  follow the unit, and records nothing in `runs.jsonl`, `status.json` or the run index — a unit run is not a
  worker run (D15; `sy11a-unit-run` keeps that class until cutover, X2). The completion wake's idempotent id is
  decided at the edge, not by the verb (O2): keyed `(unit, invocation)`, stable across every retry (S1: a retried
  wake with a stable id returns 200 and the original item, zero new turns; a 409 is the succession re-resolve
  signal, never resent blindly). `unit`

## 2. `lw wait` (A) — end the turn and be woken

- **A1** `lw wait [--for <unit>] [--deadline <dur>] [--note <text>] [--owner-track <o>]` registers a wait for the
  calling session and exits 0. The owner track resolves per the I5 chain; none: refused, exit 2 — `lw wait` never
  registers a wake it cannot address, because an unresolvable address is the lost-wake defect by construction
  (S4: the lost class is 100 % opencode orchestrator names, zero `ses_` addresses). `unit`
- **A2** The wait record is `<state>/sessionctl/waits/<waitId>.json` = `{"schema":1, waitId, track, owner, unit,
  wakeId, deadline, note, createdAt, state:"waiting"}`. `waitId` = `w<yyyyMMddTHHmmss>-<4 hex>`. `unit` = `--for`
  (which must have a launch stamp of U2, else exit 2: no stamp, no edge, no promise — tier 1 wakes only house
  work) or `null` for a plain timed wait. `wakeId`: for a unit wait the literal `unit:<unit>` (the tick joins the
  outbox row by unit; the idempotent wake id is the edge's `(unit, invocation)` id, O2), for a timed wait
  `msg_lw` + the first 24 hex digits of SHA-256 of `<track>/wait/<waitId>` — stable across every tick retry (S1's
  dedupe makes the replay a 200 with no second turn); a `unit:null` wait has no edge, so that row is written by
  the tick at the deadline (A3, G3) and is its only wake. Mode 0600, atomic write, link refused. `unit`
- **A3** `--deadline` overrides. Without it: the stamped deadline of the `--for` unit, else the store's
  `waits.default` (`config.json`, G2) counted from now. The deadline is a declaration, not a timeout: nothing is
  cancelled at it (0.4). For a `unit:null` wait the deadline is also the wake: when it passes with no unit end,
  the tick writes the wait's `msg_lw` wake row (A2) to the outbox — that row is the wake and the turn ends on it;
  escalation (G4) is the separate ladder on top, never the wake itself. For a unit wait the deadline only arms
  escalation; the wake stays the unit's end (O2). `unit`
- **A4** On success `lw wait` prints one line and exits 0: `waiting <waitId> until <RFC3339> (wake <wakeId>);
  end your turn`. The model reads the line and ends its turn (K6: launch, end the turn, be woken); the wake
  arrives later as a delivered message into the session (K3's synthetic route for an opencode owner, F for a
  Claude owner; delivery is G6's — the tick for an opencode owner, the F1 hook's sender for a Claude one).
  `lw wait` never blocks, never polls, never sleeps — it is not
  `status --wait`, which stays documented for scripts waiting on indexed runs inside a turn (K6). (D15) `unit`
- **A5** Behind the mode gate (G6: in `manual` nothing is sent automatically and every wake lands held, O4),
  delivery failure follows S4 exactly. An address that does not resolve on the first attempt — no live
  opencode orchestrator session of the track by the I7 rule, no msg-relay name, and for a Claude track no census
  record that proves liveness (F1) — classifies the wake **lost** at once: one `deliveries.jsonl` line with
  `outcome:"lost"`, the wake held in the outbox (O4), **no retry** (S4 measured: retries rescued 0 of 163 —
  a retry policy on an unresolvable address is pure latency). Only transient errors retry — connection refused
  to a live server, HTTP 5xx, a timeout before an answer — 3 attempts 20 s apart (K4's policy). A 2xx counts
  delivered (S1); a 409 is the succession signal: re-resolve the owner once in the same send (K5's rule), never
  resend blindly; a second 409 — the re-resolved successor rejects the id too, the synthetic-id store being
  instance-global — ends the send `lost` (held in the outbox, O4, no further attempt). `unit`

## 3. The outbox (O) — the store, capture at the edge (contract)

- **O1** The store is `<state>/sessionctl/` (`<state>` = `LEAN_WORKER_STATE_DIR`, else `$XDG_STATE_HOME/
  lean-worker`, else `~/.local/state/lean-worker`, T6's rule). sessionctl initiates it: root and subfolders
  `launches/`, `waits/`, `outbox/`, `tier2/`, `bin/` mode 0700, files 0600, every entry a real directory or
  regular file — a link refused at any path — every write atomic, every append flushed and fsynced, plus
  `config.json` (G2) at the root. lean-worker creates none of
  it: both verbs refuse (exit 2) when the root or the folder they need is missing (U5). `unit`
- **O2** The edge captures the whole payload — S3's hold leg is the proof that a pointer without the payload is a
  loss (`failed.log` kept `unit -> address` and dropped the body; for a successful unit the journal carries no
  result at all). sessionctl's `lw-edge` hook (the unit's `ExecStopPost`, U4) writes
  `<state>/sessionctl/outbox/<wakeId>.json` = `{"schema":1, wakeId, state:"pending"|"handed"|"delivered"|"lost", unit,
  invocation, track, owner, run, result, code, status, endedAt, journalCursor, deadline, note}`: `wakeId` =
  `msg_lw` + the first 24 hex digits of SHA-256 of `<unit>#<INVOCATION_ID>`, computed at the edge from the hook's
  `$INVOCATION_ID`, the rest joined from the stamp file of U2; the edge writes the row `pending`, and every state
  change after creation is the tick's alone: its send moves a Claude owner's row to `handed` (G6, O3, F1), and
  the tick alone moves the row to `delivered` or `lost` at its next pass, mirroring the outcome of the row's
  `deliveries.jsonl` line (G5; the sender stays append-only to that log, its line the source of truth, the
  row's state the derived mirror the view reads); `result` = `$SERVICE_RESULT`, `code` = `$EXIT_CODE`, `status` = `$EXIT_STATUS`
  (S3's producer leg: `ExecStopPost` fires on clean exit and on SIGKILL alike and forms the complete payload at
  unit end); `journalCursor` best effort and often empty (S3: a successful end leaves no journal line). The
  tick's deadline row for a `unit:null` wait (A3) joins the same folder: `{"schema":1, wakeId,
  state:"pending"|"handed"|"delivered"|"lost", waitId, track, owner, deadline, note, reason:"deadline", createdAt}` —
  `wakeId` is the wait's `msg_lw` id (A2), the row is written `pending` and moves the same way, and the
  unit-end fields (`unit`, `run`, `result`, `code`, `status`, `journalCursor`) are absent, no unit having ended.
  The wake text rendered from a payload is at most 32 KiB (K's rule) and never carries an environment dump or a
  secret. One outbox file per wake id, edge-written or tick-written; a second write of the same id is refused
  (idempotent by name, a tick retry re-posts the existing file). Tier-2 rows (E4)
  carry no wake id; they live under the store's own `tier2/` prefix and dedupe by name the same way. `live`
- **O3** Delivery reads the outbox and never re-derives a payload: the tick posts an opencode owner's wake
  rendered from the payload file and marks a Claude owner's row `handed` for F1's Stop-hook sender (G6),
  at-least-once with stable ids (S1). The outbox row
  stays until its `deliveries.jsonl` line says `delivered` or `lost`, so a crash between post and record replays
  the same id — dedupe at the session makes that safe. `unit`
- **O4** A held wake is an outbox row whose delivery is `lost`, whose owner is mid-turn (F2), or which sits
  handed to the Stop-hook route with no confirming `deliveries.jsonl` line yet — a hook-fed wake counts `held`
  while undelivered, the same as any row (G5). Its fate is the
  adopted default (item 3): `auto` mode — one succession per held wake, replayed when the successor binds;
  `manual` mode or a failed succession — notify only; two successions with no turn between — needs-attention,
  stop. Succession is sessionctl's mechanic; lean-worker's verbs never guess or re-address an owner ("no owner is
  guessed", K as built). `doc`
- **O5** Retention, enforced by the tick's GC each pass: a launch stamp is deleted when its unit has been gone
  from the registry for 7 d (and by `lw run` itself on a failed launch, U4); a wait record is deleted 7 d after
  it reaches `delivered` or its O4 fate; an outbox row is kept until its terminal `deliveries.jsonl` line
  (`delivered`/`lost`) plus 7 d; a tier-2 row the same — terminal `deliveries.jsonl` line plus 7 d (E5);
  `deliveries.jsonl` lines older than 30 d are pruned — the counters of G5 are
  maintained state and need no replay of the log. A held row is never pruned while its O4 fate is pending. `doc`

## 4. Deadline, escalation and the tick (G) — contract; sessionctl builds it

- **G1** The tick is one systemd user timer + oneshot service pair, `sessionctl-tick.timer` /
  `sessionctl-tick.service` (`OnBootSec=30s` + `OnUnitActiveSec=30s`, `AccuracySec=1s`; no `Persistent=` — it is
  valid only beside `OnCalendar=`, and the `OnBootSec` arm already covers the boot catch-up) — the machine's only
  always-on piece of this design (0.3). Cadence is a contract number: 30 s (§4b's 20-30 s window). `doc`
- **G2** The deadline default is one machine-wide number in sessionctl's own store, not in `runtime.json` —
  `opencode-2-runtime.md` §13 keeps RuntimeConfig at schema 1 with unknown keys an error, and this spec does not
  edit that file (0.1): `<state>/sessionctl/config.json` = `{"schema":1, waits:{"default":"30m"}}`, created at
  store initiation (O1), operator-editable, read by both verbs (U5). One file, one number, no per-project
  override — D10's philosophy applied to waits; a stamp-declared or `--deadline` value overrides it (item 11: a
  stamp-declared deadline overrides the threshold default). `unit`
- **G3** Each pass the tick: reconciles registry vs live units (`systemctl --user list-units 'lw-*.service'`
  against the stamps of U2); walks the wait records of A2; writes the deadline wake row of a `unit:null` wait past
  its deadline (A3); hands ready wakes to their delivery routes through the outbox (O3, A5, F, behind G6's mode
  gate) — an opencode owner's wake it posts itself, a Claude owner's row it marks `handed` for F1's Stop-hook
  sender;
  checks overdue waits (G4); runs the presence-diff for foreign ends (S3's decider leg: failure and signal ends
  are in the journal with results, successful ends are not — a unit present at tick N and gone at N+1 is a census
  row `ended (no payload)`, never a wake); updates the counters (G5); writes the snapshot (N2) atomically. The
  tick is the correctness layer, not a fallback (f4, KEP-3386's rule): the edges (O2, E4) are the optimisation, a
  missed edge is healed by the next pass. `doc`
- **G4** An overdue wait escalates only without progress evidence: the unit's journal cursor advanced since the
  last pass, or the CPU time of the unit's main process grew (`cpu.stat` of the unit's cgroup) — either renews
  the wait silently by one default interval and counts the renewal in the wait record (`renewed`: n). A retried
  model step counts as progress (S1's tangential finding: v2's patient retry keeps a lane alive; the journal
  advance covers it). No cap on renewals and no kill (0.4); the view shows `renewed ×n`, so a forever-spinning
  job stays visible (issue 10.3). Escalation is a desktop notification only (item 12: the needs-attention class;
  `notify-send` from a user unit is a build-time micro-spike of sessionctl). `live`
- **G5** The standing counters are the lost-vs-ignored split (item 16, S4), appended per send — the tick's own
  posts and F1's sender alike — to
  `<state>/sessionctl/deliveries.jsonl` = `{"schema":1, wakeId, track, route, target, outcome:"delivered"|"lost"|
  "transient"|"unknown", error, at}`. `lost` = an address that did not resolve on the first attempt (A5);
  `ignored` = delivered and no new turn of the addressed session within 15 minutes (the response window; issue
  10.2). The snapshot's `counters` (`lost`, `ignored`, `held`, `delivered`, `tier2`) are **maintained state**: the
  tick updates them on each transition (a send resolves `delivered`/`lost`; the 15-minute no-turn flips
  `delivered` to `ignored`; a lost, mid-turn or handed-but-unconfirmed wake — and a held tier-2 row (E5) —
  count `held`; E5's rows of both kinds count `tier2`) — never recomputed
  from `deliveries.jsonl`, where `ignored` and `held` leave no line of their own. Only the ignored class
  escalates by model-compliance rules; the lost class is a
  design defect that resolvable-by-construction addressing (registry-keyed tracks) removes — it never belongs to
  the model (S4 verdict 1). `unit`
- **G6** Delivery first checks the mode gate (O4, item 13): in `manual` nothing is sent automatically — every
  wake lands held until the operator's act-verb releases it. Otherwise it resolves the owner track once per
  send: an opencode owner per the K3 rule (the not-archived
  root session of the track, `role: orchestrator`, highest `generation`; `POST /api/session/<id>/synthetic`
  `{id, text, delivery:"steer"}`); a Claude owner per F — resolved, the tick marks the row `handed` for F1's
  Stop-hook sender and never posts to Claude itself; no resolution = lost (A5). The tick never addresses an
  archived session. `unit`
- **G7** The tick's own liveness is external (f4 §4, piece 9): `sessionctl-tick.service` carries `WatchdogSec=90`
  and `Restart=on-failure`, and the tick pings the watchdog every pass. A reader outside — the view, N4 —
  declares the waits surface stale within two periods (60 s): a watchdog inside the watched process does not
  cover its own death. `doc`
- **G8** The tick never kills, never restarts, never edits a unit, a scope or a session (0.4); its only writes
  are the store's files — deliveries, snapshot, outbox state fields, the wait records' state transitions and
  `renewed` counts (G4, N2), the tier-2 rows of a scope it reconciles (E4, G3), the timed wait's deadline row
  (A3, O2), and the GC's prunes of stamps, waits, outbox rows, tier-2 rows and log lines (O5) — and the desktop
  notification. `doc`

## 5. The waits view (N)

- **N1** `lw status` renders a WAITS section from sessionctl's snapshot alone (`<state>/sessionctl/
  snapshot.json`): lean-worker reads it, never writes it, and never derives a wait from its own stores (the
  2026-12-06 amendment). The section shows in the default (machine) scope of the one-shot listing and of
  `--watch`, when the snapshot exists; `--here`, `--run` and `--wait` scopes add no waits section. `unit`
- **N2** The snapshot is sessionctl's write, atomic (temp + rename), mode 0600, schema:
  `{"schema":1, generatedAt, waits:[{waitId, track, owner, unit, wakeId, state, deadline, renewed, note}],
  units:[{unit, track, run, state:"running"|"ended"|"ended-no-payload", result, code, status, endedAt}],
  scopes:[{scope, track, session, state:"populated"|"idle", jobs:[{scope, state:"ended", endedAt}]}],
  counters:{lost, ignored, held, delivered, tier2}}`. A wait's `state` is `waiting`, `held`, `overdue` or `delivered`.
  A state is never derived from the age of a file (T3's rule): the tick writes the state, the view reads it.
  `unit`
- **N3** The section's columns: STATE, WAIT, TRACK, UNIT/JOB, DEADLINE, RENEWED, NOTE; its header line carries
  `waits: lost <n> ignored <n> held <n> (snapshot <generatedAt>)`. `overdue` and `held` rows carry the `!`
  attention mark after the verdict and in the note, and a marked row is never cut by the listing's window (T8's
  shape). Tier-2 rows (E) render under the same section: the session scope as STATE `populated`/`idle`, each
  per-call job as a UNIT/JOB row saying `ended` — honestly without an exit code (S5 verdict 4: the tap carries
  no exit code; a row never says `exit N`; the row's note points at `lw run` when a result is wanted). An
  unstamped child renders no per-job row at all: only its session scope's state shows (S5 leg 1: tier 2 without
  sub-scopes is session-liveness only). `unit`
- **N4** A snapshot older than 60 s (two tick periods, G1/G7) is stale: the header says `snapshot stale (<age>);
  tick dead?` and every waits row reads STATE `stale` — rows are never dropped and never invented. This is the
  external dead-man's reader side (G7). `unit`
- **N5** `lw status --waits` shows only the WAITS section (one-shot and `--watch`); `--json` carries the section
  as a `waits` array beside the `table` rows (T's `--json` shape). The view never triggers a tick, never
  delivers, never writes the store. `unit`

## 6. Tier-2 wrap (E) — visibility for everything else (contract; sessionctl builds it)

- **E1** At relaunch the session body is wrapped in one delegated systemd scope: `systemd-run --user --scope
  -p Delegate=yes --unit=lw-sess-<track@>.scope` around the relaunched process (S5's setup). `Delegate=` exists
  on scope and service units only, and each cgroup has a single writer: systemd stays the cgroup writer; no
  hand-made directories under someone else's unit (f4 §3.4). Children inherit the scope at fork (kernel rule:
  survives double-fork, setsid, reparenting inside the tree). `live`
- **E2** Attribution is the launch stamp, not nesting (S5 verdict 3): whatever records a session's work joins by
  the stamp written at launch (U2's shape, extended by sessionctl's wrapper with the session scope's name), never
  by cgroup distance. A `systemd-run` child of the session lands as a sibling under `app.slice` and stays
  attributed through its stamp; without one it is an unstamped child (E6). `live`
- **E3** Per-tool-call sub-scopes give per-job edges: each tool call of a wrapped session runs in a sibling
  scope `lw-job-<track@>.<seq>.scope` (`--collect`), launched by sessionctl's wrapper. One cgroup per session
  alone fires only when everything is gone (S5 leg 1; f4 §3.2: `populated` is subtree-wide) — the sub-scope is
  the only per-job edge there is. `live`
- **E4** The tap is a user-level inotify watcher on each scope's `cgroup.events` (S5's tap): each `populated`
  1→0 edge writes one row — `{"schema":1, scope, kind:"session"|"job", track, session, state:"ended",
  endedAt}` — to `<state>/sessionctl/tier2/<scope>.json`, best effort, addressed to the owning session: one row
  per scope, the file exclusive-created, a second write refused (`EEXIST`; a re-armed scope's next 1→0 writes
  nothing new) — tap and tick reconciliation converge on the one name (O2's rule), and the row's id is
  `tier2:<scope>` (the deliveries line's `wakeId`, G5). The edge says `ended` and nothing
  more: no exit code (`PIDFD_INFO_EXIT` needs a pidfd opened while the process lives, f4 §3.3), no result. The
  edge precedes `--collect` GC (observed once, not a guarantee — S5 verdict 4): a fast consumer wins the read
  race; the tick is the correctness layer and reconciles a scope gone without a row into the same `ended` row
  (G3). `live`
- **E5** Delivery of a tier-2 row goes through the same outbox and the same address resolution (O3, G6) to the
   originating session, best effort: **no succession promise** — undeliverable → held + escalate
   needs-attention (article §4b tier 2). Tier-2 rows are census and event rows; the counters keep them separate:
   rows of both kinds (`kind:"session"` and `kind:"job"`) count under the `tier2` counter when delivered, never
   under `delivered`; a held tier-2 row counts in `held` (G5). `doc`
- **E6** An unstamped child (bare inheritance inside the session scope) produces no per-job edge, ever; its only
  surface is the session scope's own liveness (S5 leg 1). The census rule of items 4/6 applies: a census row
  plus ONE alert on first appearance — never silence, never a per-tick nag. `doc`
- **E7** lean-worker builds none of E1-E5 (0.1, amendment): the verbs never create scopes or sub-scopes, and no
  lean-worker process watches `cgroup.events`. The whole lean-worker side of tier 2 is N3's rendering of the
  `scopes` rows. `doc`

## 7. The Claude-side sender rule (F)

- **F1** The Claude route for outbox-fed wakes is the Stop-hook async wake (sy11a_tools#20, reopened; ruling
  item 8, 2026-12-06): the outbox is the feed: the tick hands a Claude owner's row over by marking it `handed`
  (G3, O3) and never posts to Claude itself, the lane's Stop hook fires at idle and its sender delivers the
  handed wake then; no watch cron is kept alive for it. Constraint on that sender, before any send — liveness
  first, in order: `claude agents --json` (lists backgrounded sessions with status and waitingFor) and the census
  record `<state>/orchestrators/<track@>.json` (T5's pid rule) — a running foreground `-p` process is not in
  `agents --json`, so the census owns that half of the check. Neither answers: the wake is not sent (held, O4),
  never guessed. `doc`
- **F2** The sender never resumes a running target: the wake is held until the target is idle or stopped
  (S2: a resume of a running target forks to a new id with the original untouched — a blind resume mid-turn
  silently splits the lane into two sessions). A fork, whenever observed (the resume answers a session id other
  than the target's), is a **binding event that fences the predecessor**: the store binds the fork id to the
  track, further wakes of the track address the fork, the predecessor's id is fenced (no further sends; its
  census row notes `fenced by <id>`), and the in-flight wake counts delivered to the fork. `live`
- **F3** Idle and process-stopped targets resume in place (same id; S2 legs A and B); delivered = F1's sender's
  send exited 0 with its `backgrounded` confirmation (2.1.337+; S2) — the sender's `deliveries.jsonl` line, not
  any send-time tick action, marks a Claude wake delivered, the tick mirroring its outcome into the row at the
  next pass; the sender never edits the outbox row (O2, O3, G5). A send refused with the trust gate (`Workspace
  not trusted`, S2) is a lost-class failure with its reason recorded — a consent defect, not a transient error,
  so no retry. `live`
- **F4** The existing wake path's msg-relay route (K3 as built) is unchanged for its own wakes. This spec has
  exactly one Claude transport, F1's Stop-hook wake; `lw run`/`lw wait` add no transport of their own, and
  nothing here keeps a watch cron alive (ruling item 8). `doc`

## 8. Cutover and boundaries (X)

- **X1** This slice replaces `sy11a-unit-run`/`sy11a-unit-notify` at cutover (article items 14/16) and until
  then coexists with them: lean-worker builds no part of the cutover and deletes nothing. The cutover is
  sessionctl's milestone, run in report mode for 7 days beside the bash watchers (row comparison against
  `~/.cache/sy11a-rollout/`), and only the operator deletes the `~/.cache` scripts — sessionctl prepares the
  manifest list. (item 14) `doc`
- **X2** Until cutover both pairs may be installed. From the day `lw run`/`lw wait` land, the skill text (K6's
  successor) points new background work at `lw run`, and `sy11a-unit-run` stays for jobs that are not session
  waits (D15 keeps it for that class until the fabric owns delivery). No D1-D22 changes;
  `docs/spec/opencode-2-runtime.md` is not edited by this work (0.1). `doc`
- **X3** The fabric's host is the new private repo `sy11a_sessionctl` (item 2's host sub-question, 2026-12-06
  ruling; not a `sy11a_tools` slice, not inside lean-worker), .NET like every house repo, through the analyzers'
  gates and the factory (2026-12-06 ruling). The contract this file fixes for it: the store location (O1), the
  stamp shape (U2), the wait-record shape (A2), the outbox row shapes (O2, E4), the deliveries shape (G5), the
  deadline default (G2), the snapshot shape (N2), the 30 s cadence (G1) and the view flags (N5). A change to any of them is a pull request
  on this file, passing both repos' gates. `doc`
- **X4** Deferred, not designed here: cn_proc as an observation tier (its own spike; root — 0.2); the D-Bus
  `Subscribe()` listener for manager-spawned units (a resident piece, a B-class cost — rejected for A′); push
  notifications (item 12: not now); the decisions inbox's filing surfaces (item 17's who-may-file default is
  ruled; its mechanics are the fabric's, above this spec). `doc`

## 9. Files

| File | Where | Written by | Schema |
|---|---|---|---|
| store root | `<state>/sessionctl/` (0700) | sessionctl initiates it; the verbs refuse without it (U5) | O1 |
| launch stamps | `<state>/sessionctl/launches/<unit>.json` | `lw run` (U2) | U2 |
| wait records | `<state>/sessionctl/waits/<waitId>.json` | `lw wait` (A2); the tick's state and `renewed` updates (G3, G4, N2) | A2 |
| edge hook | `<state>/sessionctl/bin/lw-edge` | sessionctl installs it; `lw run` names it in `ExecStopPost` | U4, U5 |
| outbox rows | `<state>/sessionctl/outbox/<wakeId>.json` | the `lw-edge` hook (O2); the tick for a timed wait's deadline row (A3, G3) and the rows' state writes — `handed`, then the `delivered`/`lost` mirror of `deliveries.jsonl` (O2, O3, G8) | O2 |
| tier-2 rows | `<state>/sessionctl/tier2/<scope>.json` | the tier-2 tap; the tick's reconciliation to the same name (E4, G3) | E4 |
| delivery log | `<state>/sessionctl/deliveries.jsonl` (append, flushed) | the tick's own posts and F1's sender's lines (G5, F3) | G5 |
| waits snapshot | `<state>/sessionctl/snapshot.json` | the tick, atomic | N2 |
| tick units | `sessionctl-tick.timer`, `sessionctl-tick.service` | sessionctl prints and installs them (never lean-worker, 0.7) | G1, G7 |
| waits default | `<state>/sessionctl/config.json` | sessionctl creates at initiation (O1); the operator edits | G2 |

`<state>` = `LEAN_WORKER_STATE_DIR`, else `$XDG_STATE_HOME/lean-worker`, else `~/.local/state/lean-worker`
(T6's rule). Files 0600, folders 0700, links refused at every path (O1).

## 10. Issues

- open: `lw wait` has no cancel verb; a resumed session that stopped caring about its `<waitId>` leaves a row
  until the deadline escalates — `lw wait --cancel <waitId>` should join this slice or the next.
- open: the ignored class's response window (G5: 15 minutes) is a guess; re-baseline after 30 days of standing
  counters.
- open: deadline renewal (G4) is uncapped by ruling (progress renews forever); a cap, or a second-tier deadline
  after n renewals, needs an operator word.
- open: tier-2 job rows carry no exit code ever (E4); if a class of work needs results, the door is tier 1
  (`lw run`) — should the row's note say so from the first build?
- open: snapshot schema evolution across sessionctl/lean-worker releases (N2): which side may read an older
  `schema`, and for how long.
- open: `lw run` for work that never exits (a watching unit): the deadline collapses into endless renewal
  (G4); a `--no-deadline` that skips escalation would contradict the silence rule of G4 and needs a ruling.
- open: the Stop-hook wake's own wiring — trigger, the verified 8-block cap — is sy11a_tools#20's (F1); this
  spec fixes only the sender constraints (F2/F3) and the outbox feed, not the hook's build.
