# Verification note — 2026-12-22 (credential-DB feature COMMITTED at 479319a, continuation #2)

- The opencode2 credential-DB key source is COMMITTED at 479319a (Runtimes.cs, Opencode2Config.cs,
  RuntimeConfig.cs, LeanWorker.csproj, Directory.Packages.props, architecture.yaml, docs, and new
  tests/LeanWorker.Tests/CredentialDbKeyTests.cs). Nothing was left uncommitted by that leg.
- Pin `P2_a_missing_db_file_is_absent` — `Runtimes.DbPathOverride` at a NON-EXISTENT path (never
  created) -> the DB source is ABSENT. Class was 14 tests at 479319a; targeted run 14/14 green.
- Battery at 479319a (polluted worker env, full run to completion): total 10614, succeeded 10236,
  failed 378, skipped 0, 14m00s, exit 2. The 378 are env contamination, NOT substrate, and add up
  exactly as 372 local `git clone` fixtures on `fatal: transport 'file' not allowed` (inherited
  `GIT_CONFIG_COUNT`/`GIT_CONFIG_*` pins) + 3 RoleRowsZ52 rows reading the inherited
  `LEAN_WORKER_CONFIG_DIR` + 1 signal + 2 pre-existing (`TrackLeaseTests` #487 remainder and
  `FillLaunchTests.Every_model_..._has_a_shipped_window` for `deepseek/deepseek-chat`; the latter is
  FIXED in 479319a by the shipped context-line window). The brief's 376+1+2 counts the signal red
  twice.
- Clean reruns were recorded for exactly three classes: `WorktreeTrainSweepTests` 18/18,
  `RoleRowsZ52Tests` 8/8, `LauncherSignalProcessTests` 2/2. A full clean-env battery was NOT re-run
  to the end at 479319a: it needs ~14 min and the foreground cap was 10 min; those three per-class
  clean runs were the only clean reruns recorded.
- Gates at 479319a: `sy11a-lint check --full` exit 1 — its only finding is the gitignored scratch
  `.lean-worker/inbox/accounting-r2-fix/nuget.config` (globalPackagesFolder), not our files.
  `sy11a-arch check --affected` exit 1 — 7 findings, one rule (SYA1201 clones) in pre-existing
  Opencode2Api.cs / OrchestratorCommand.cs / SuccessionCommand.cs / SuccessionLadder.cs; NOTHING in our
  files. `dotnet build skills/lean-worker/launcher -c Release` succeeded (0 warnings, 0 errors); the
  deployed symlink is served.
- The `.git/config` warning is fixture output from the launcher git-metadata tamper tests
  (GitMetadataHardeningTests), not a leak: real `.git/config` sha256 stays
  96b2afdfc0ead73bdae8be54148341bbcc5835a4ad9095bb0f5a053c82b7efaf after the full battery.
- No profile gate chain runs: the shipped profiles carry `_gate` (commented), and the runs-root copy has
  no `gate` key.

# Handoff — 2026-12-21 ~14:35 CET (#492 watchdog LANDED ce0829d; #491 remaining slices are operator-gated; THIS session carries a reloadFailed park)

- HEAD 6c9cc85 on local master, ahead of origin by 35 (unpushed). The tree is clean. This session
  landed: the #490 train (71de1fc, closed), #491 slice 0 (192e480), slice 1 (d2e68c2) + its live gate
  PASSED (3fcfb70), slice 6 (9294c5a, plugin obligations), **#488 closed at 49a8aa2**, **#487's
  TrackLease set 13 → 2 failures** (6c0613f; 11 were a TEST FIXTURE GAP), **#491 slice-1's two open
  review follow-ups (f10cae0** — the resume's boundary-target check: a staged boundary naming a
  different message than the row's target → exit 2, the row retired, the boundary LEFT STANDING,
  never committed or cleared; + the covered-world cases' hardening; pinned 43/43), and **#492's
  steer-on-quiet watchdog (LANDED at ce0829d** — `ops/oc2-steer-on-quiet` + the oneshot/5-min user
  units + 28 decision-table tests; the writer→tests→review loop all green: tests leg 20 adversarial
  cases, every spec conjunct pinned; review APPROVE-with-follow-ups, all four mechanical follow-ups
  applied: the MIN_STREAK header warning, curl `--max-time 15`, state+log 0600/0700, and the steer id
  as a deterministic digest of sessionId + frozenSince — a retried pair derives the SAME id so the
  server's id dedupe actually holds; the review's AGENTS.md finding landed separately at 5ab9ad3:
  the test-sandbox TMPDIR recipe follows decision 0009 now, `/var/tmp/lw-syt` → `/tmp/opencode/lw-syt`).
  Acceptance: **10555/10557 + the 2 known #487 remainders, 0 skipped** (clean env, fresh build; the
  writer leg's in-sandbox 377 Worktree failures were the documented GIT_CONFIG leak signature, NOT
  substrate drift — no new issue). The #487 diagnosis stands: the 2 are one judging-order question
  (an alive holder with an unreadable run status.json → the built Judge refuses `in flight`, the test
  expects `unjudgeable` + `no readable status.json`; fail-closed either way) — needs-decision on
  #487 with the corrected found-list. #492's verdict: issuecomment-7912930620.
- **#466 LANDED at 6c9cc85 (2026-12-21 evening)**: automations off in the shipped v2 posture — the
  installer writes `"automations": false` (the off-keys block's fourth member), the V3 check refuses
  the key absent or not-exactly-false (the absent-key home IS the defect), and the harness case
  measures BOTH postures on the fetched 2.4.2: with the key the automation create answers 403
  ForbiddenError "Automations are disabled…", without it the same create succeeds (the control,
  deleted at once; the 403 pinned by status+_tag, not the human wording). 8 pinned rows re-owned, the
  value theory 40 rows, no re-enable route in the pinned openapi. Writer→review loop, review
  APPROVE-with-follow-ups (the three mechanical follow-ups applied: the airtight finally-retry, the
  status+_tag pin, the stale V3PinsCases comment). Verdict: issuecomment-7919483627. Acceptance:
  **10567/10569 + the 2 known #487, 0 skipped** (clean env, fresh build). #466's two endorsed
  non-blocking doc gaps landed at 388d9bf (the usage text names all four off keys;
  HarnessHome.WriteConfig loudly NOT a V3 shape). **#487 dropped 2 → 1** at 978734a (a THIRD fixture
  artifact: the second direct-write helper WriteRawLease had the same missing-folder gap) — the one
  genuine remainder now has its DECISION BRIEF on the issue (issuecomment-7921858137): the built
  order (alive + unreadable status → in-flight refusal) is the more accurate judge; recommended: keep
  it + enrich RefuseInFlight's message with the unreadable-status note, re-own the test — one small
  round once ruled.
- **DELEGATION RULE (operator, 2026-12-21, in the template at 4798aac)**: the WRITER leg for
  production code launches `--profile code-deepseek` (deepseek/deepseek-chat, $3 cap) FIRST — GLM
  (`code-glm`) is the fallback. The profile's role: production code only, never tests — tests stay
  with a Claude-family worker (the tests leg keeps `code-glm`/Claude-family per its availability).
  The live runs-root `.lean-worker/profiles.json` already maps the profile, so the next writer leg
  can use it immediately; a DeepSeek-unavailable leg falls back to GLM without a re-launch decision.
  `deepseek-reasoner` is the hard-legs variant (the codified global rule).
  **2026-12-21 note: `code-deepseek` is mapped in the runs root but the FLEET RUNTIME HAS NO KEY FOR
  PROVIDER deepseek** (the launch fails fast: "no available model in the chain: deepseek/deepseek-chat:
  no key for provider deepseek") — the #240 writer leg fell back to `code-glm` per the rule's clause.
  Adding the DeepSeek key to the opencode2 runtime auth is an operator step; until then every writer
  delegation lands on GLM via the documented fallback.
- **AUTOMATIC TRIAGE (2026-12-21 evening, the decision gate's sweep — every open needs-decision issue
  classed, one comment each)**: 14 batch classes added (#489 #487 #484 #483 #482 #478 #477 #468 #467
  #465 #460 #456 #450 #448, areas named in the comments), 3 operator-reserved (#486 the guard's trust
  surface, #485 the operator's own rule, #480 a new gate rule), 3 drop-closed with non-reproduction
  evidence (#481 NU1301, #479 wrapUpAt, #469 host-dependent reds — all green in the current lanes),
  and #466 closed completed (the fix landed 6c9cc85). Final state: 35 open needs-decision, ALL
  classed (25 batch / 3 operator / 7 decision:do variants), 0 unclassed.
- **LANDED ROUND: #240** (62b8e9b + the review follow-ups 36663de; the outcome comment
  issuecomment-7926560843) — RefuseProjectPlugins' climb matches 2.4.2's project-plugin search: real
  git roots only (HEAD shape + objects/refs, **commondir answers a linked worktree's gitdir**),
  gitdir files parsed per git's read_gitfile (strict prefix, first line, one bounded read), else the
  climb runs to `/`; the home-inclusion caution resolved by MEASUREMENT (2.4.2 loads
  `~/.opencode/plugin` for a non-git-home session — the refusal matches the real search; review
  ruling: correct-and-loud, no carve-out). V2WorkerChecksTests 72/72, the harness case green,
  acceptance **10574/10576 + the 2 known #487, 0 skipped**. The writer leg was killed by a server
  restart before its wrap-up — the deliverable was verified and carried by the orchestrator (its
  out-of-scope profiles.json model edit REVERTED: deepseek-flash is not a real model).
- **LANDED ROUND: #374** (5b99a43, 2026-12-22; the outcome comment issuecomment-7931361114) — the
  four-item pack: n1 verified already-landed (d8e118a; the issue's refs stale), **n2 the #245 pin
  hardened with statx birth time** (FolderId carries Birth; a null-birth identity refuses; the
  no-btime FS refusal teaches the remedy; measured: tmpfs + btrfs report btime; the review's rulings:
  fail-closed right, the blast radius narrower than feared — path-form runs bypass the pin path — and
  no legitimate flow can rewrite btime), **n4 the tamper hint survives a refused task.md** (the
  TamperProbe-null path pinned end to end), n3 the README reconciled. V2WorkerChecks-area untouched;
  the touched classes 150/150, acceptance **10579/10581 + the 2 known #487, 0 skipped**. One honest
  gap recorded: the CheckPinned no-btime branch unpinned (needs an FS that hides btime; its
  FolderId.Of backstop is pinned).
- **LANDED ROUND: #493** (16c93c6, 2026-12-22; CLOSED, outcome issuecomment-7938343568) — the V3
  sweep list caught up with the tool families (the overnight fleet-server outage's cause): gh+incus
  family-level in the shared XDG list, a new root-level enumeration for .aspnet/.claude/.claude.json,
  sweep semantics untouched, the policy line in spec+usage (a redirected-HOME tool family lands as a
  list edit, never an outage); review APPROVE-with-follow-ups, all applied (the occupied-destination
  row, the .config/gh sweep row, the .randomjunk file-form row, the doc clause, the README one-liner);
  touched classes 372/372, acceptance **10598/10600 + the 2 known #487, 0 skipped**. **DEPLOY NOTE:
  until the new launcher deploys, returning debris still refuses the server — the deploy train
  (plugin 1.2.1 + the config reseed with the provider-block MUST) carries this fix.**
- **THE QUEUE — the age-order decision:do set is FULLY WORKED**: #240 ✓ (62b8e9b + 36663de), #337 ✓
  (e6bdcc9, the rule → triage:operator), #374 ✓ (5b99a43), #392 ✓ (b2851bf, CLOSED — the tax is
  once-per-home, ~nil amortized, the waiter named: a ~75 s statm self-poll inside the 1.19.6 binary),
  #437 ✓ (4a706f2, CLOSED — the tamper row's wait deterministic, the argv assertion intent-fixed, the
  recurrence table green 2 nights running; verdict issuecomment-7934852598). **What remains needs NO
  in-repo mint**: the open needs-decision set is all sub-5 batches (the V3-checks trio #484/#482/#468
  is the closest pack at 3) or operator-reserved (#485/#486/#480). The operator-gated lanes: #491
  slices + the deploy train with the provider-block MUST, #492's timer/probe/push. The decisions
  pending: the #487 brief, the **DeepSeek key for the fleet runtime** (writer delegations land on the
  GLM fallback until it exists), the #337 shell-timeout-cap rule, ms-playwright/V3, item 6, Q9–Q11.
- **MACHINE LESSON (2026-12-22 ~04:00)**: the night's freezes + a dotnet-lock giveup (2400 s) were
  the nightly battery's memory crunch (zram 97–100%, 6–7 GB swap) — confirmatory re-runs of slow test
  classes should wait out the nightly window instead of queuing on the lock; the writer legs' own
  gate evidence (198/198 + load loops + the affected gate) is the primary verdict, the nightly TRX
  the independent one.
- **THE FIRST POST-#437 NIGHTLY (2026-12-22T0248Z)**: both hardened rows **green** (the tamper rows
  Passed, the RepoToken launch row Passed) — the hardening holds. But the nightly's red is a
  ROTATING CAST of other timing rows (StepTokens, RunEnd, GithubForge, PrepareScratch,
  StatusIndexTaken, V2FinalTurn; retry: LauncherProgramProcess ×2, Opencode2HostEnvironment) —
  #437's class on a larger population, filed as **#494** (triage:batch, the audit = the durable
  deliverable; an idle-night red on one row reclasses that row to now). The morning glance is done;
  the lane is parked on operator gates and decisions.
- **DEPLOY-SEQUENCE MUST (the review's finding — applies to ANY deploy of this launcher)**:
  `WriteSettings` rebuilds `opencode.json` from scratch and does NOT preserve a hand-added `provider`
  block. The sequence: snapshot the live config → `LeanWorker opencode2 install <version>` → re-add
  the provider block → only then allow unit starts/runs. Until install lands the key, the new check
  refuses STARTS, v2 RUNS, and STATUS reads (the check sits in `ExecStartPre=` and
  `Restart=on-failure` re-runs it — a crashed server stays down; `ConnectAsync` and `status` check on
  every call). Rides the same train as the plugin 1.2.1 deploy.
- **THIS SESSION'S STATE**: the reload plugin parked this orchestrator session `reloadFailed`
  (successor-create failed at the context line; the park is by design — the plugin abandons and never
  succeeds this session; the operator drives it directly, which is what happened). The park stays in
  the session metadata until the operator clears it or the session archives. The session wrote a
  `Succession: continue` handoff at the line and then continued by hand — the fallback-spawn path
  failed and the manual continuation IS the recovery (recorded here so the park's provenance is
  clear).
- **The #491 lane is operator-gated**: (a) DEPLOY the fleet v2 home's reload plugin restage to 1.2.1
  (the tree's pin: `sha256-Ps6+VbkK…`; until then the fleet runs 1.1.0 semantics and `succeed`'s
  revert arm is unrefused only on plugin-free sessions); (b) the live gate
  `HX-R9-plugin-obligations` after the deploy (the second-exhaustion steer under the regenerated key;
  the park → the tick's ladder); (c) the tick integration (sessionctl-side: the census step +
  `succession.enabled` per track); (d) live enable (needs the deploy + the tick + slice 1). #491 stays
  OPEN until live enable is observed.
- **The plugin-edit-repin rule (enforced by the equality pins — it caught two misses this session)**:
  any `lean-worker-reload` edit recomputes `opencode-versions.json`'s pin in the SAME round. Pin
  formula (PluginPins.cs:293-297): per file in ordinal order feed `relative-path\0lowercase-hex\n`
  into one SHA-256 → `sha256-<base64>`. And: rewrite content files COMPACT (`jq -c`) — the embedded
  -resource test asserts the exact compact prefix; a pretty-printed rewrite fails it.
- Operator decisions pending: the ms-playwright cache in the fleet v2 home (V3 refuses NEW orchestrator
  starts; the uicheck monitor owns it); item 6's enforcement question (does the guard enforce a
  worker's mid-run `permission:`/`tools:` additions to the staged agent file); Q9–Q11 (the primary
  path's flag; the keep-handoff default; the revert-restart bound); the relay-gemini outage (2026-12-20
  17:32).
- The lane per the operator's sequencing (2026-12-21): **#492 LANDED** (the timer enable, the live
  probe, push remain the operator's) **and #466 LANDED** (the automations-off posture + the
  DEPLOY-SEQUENCE MUST above). **The operator-gated deploy train now carries both**: the plugin 1.2.1
  deploy + the config reseed (snapshot → install → re-add provider → starts) → the
  `HX-R9-plugin-obligations` live gate → the tick integration in sessionctl → live enable (design
  §3.5 — never deploy unilaterally). Behind that: #487's 2 remainders (the judging-order decision —
  one small round once ruled); then the standing backlog (#462/#460, the epics).
- Recipes: launch a worker from an opencode2-hosted session with the scrubbed env (`env
  HOME=/home/admin XDG_CONFIG_HOME=/home/admin/.config XDG_DATA_HOME=/home/admin/.local/share
  XDG_STATE_HOME=/home/admin/.local/state XDG_CACHE_HOME=/home/admin/.cache
  PATH=/home/admin/.local/share/opencode2/bin:/home/admin/.opencode/bin:/home/admin/.local/bin:/usr/local/bin:/usr/bin
  LeanWorker --task <t> --profile <p>`); suite acceptance `env -i HOME=/home/admin
  PATH=/home/admin/.local/bin:/usr/local/bin:/usr/bin …` through the gate lock, fresh build (never
  `--no-build` on a filtered run after content-file edits — stale output copies make the equality
  tests lie); the 60-minute worker deadline cut two rounds (wrap-up rounds recovered them; slice 6's
  writer finished in 20 m under wrap-up-early). Standing note: the v2 server resolves file-form agents
  PER PROJECT (<workspace>/.opencode/agent/); the launcher stages there on every v2 launch. The gate
  scratch server on 8879 (pid 1942563, /tmp/opencode/hx-r9-config/) is inert scratch — a REINSTALL
  into the scratch home reseeds BOTH plugins (hand-edit the plugins array after).
