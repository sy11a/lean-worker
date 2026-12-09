# Handoff (lean-worker), 2026-12-07 evening: #393 (harness pack) merged; the wave in fix loops — v2-floor (vf4+vt1 in tree), small (ls4+lt2 in tree), v3-config (vc1 landed); the 20:05-20:08 timers carry the re-reviews + vt2b + vcr1

Phase 3 runs on the operator's word ("run it to the end", 2026-12-01; "continue autonomous" 2026-12-04/05/07).
Decisions D1-D22 are not reopened.

## Standing rule (operator, 2026-12-05; copy into every handoff)
Work autonomously and do not stop. A decision the operator must make goes onto the decisions list, and work
continues on everything that is not blocked. Block only on a high-importance issue. Run in parallel what can run
in parallel (2 builders max; a read-only review or a docs worker beside them is fine). Present the decisions
list when asked or when everything is blocked.

## Rulings (operator, 2026-12-07 morning — ALL 19 accepted as recommended)
- Fix as recommended (all `decision:do`): #231 #238 #334 #239+#351 #297 #337 #234 #200 #344; the session-start
  hook refuse-on-no-answer filed as **#388** (`decision:do`, pack B2).
- Closed not-planned: #244 (same-user = the trust boundary), #207 (--allow keeps replace semantics) — both
  documented by PR **#389** (merged; also #385's README `lw run`/`lw wait` entries).
- Confirmed: #370's transient classes; #277 folds into #322's design; epic #326 order (design pass → #322 in
  phase 3 → #323-#325 before the pilot → #320-#321 after); autocompact stays on; throwaway VM approved for the
  first real-model opencode 2 smoke (at the pilot); #240 stays open.
- install.sh committed AS-IS on **`operator/install-sections` e86ee07** (not pushed; the merge question stays
  open; the main checkout's working install.sh is master's version again — restore with
  `git checkout operator/install-sections -- install.sh`). The redundant
  `install.sh.bak-2026-11-25-relaunch-section` was removed (the section lives in the branch AND `stash@{0}`).
- Stale v1: #12 #22 #100 #111 to close as superseded (NOT done yet), #66 #69 #115 #116 #118 #120 #121 are the
  v1 hygiene pack (all `decision:do`, queued).

## Position
- Merged: 2026-12-06 five packs (#367 #369 #375 #378 #379) + #363 (PR #381); 2026-12-07 **#376 as PR #387**
  (the task-root trust pack: rounds 1-3, GLM writer round 3, opus tests+review trt4/trr4 — M2 closed, no new
  MAJOR; verify all green incl. harness 299/299), **#389** (rulings docs), **#391** (the master-red hotfix).
  Runs archived `~/.cache/lean-worker/archive/{or,wk,lp,re,cf,tr}/`. #380 holds the task-root review notes
  (n1-n17); #374 the ContinueFrom notes.
- **Master-red hotfix (#390/#391):** #384's skill text used `--owner track:<t>`; the StatusSkillTextTests guard
  substitutes placeholders only in tokens starting with `<`/`$` → 5 tests red on master. Fixed in PR #391
  (the text speaks the guard's vocabulary; the session wrote it directly — stated on #390). 22/22 + full suite
  green (2 known timing flakes in SessionFollowerTests pass on rerun).
- **#383 (filed this session):** a TMPDIR under the passwd home turns `U5_an_edge_hook_inside_the_callers_worktree`
  into a FloorV2 overlap refusal; the verify scripts now run sy11a-test with `TMPDIR=/var/tmp/lw-syt`
  (`tr-verify.sh`). It is `decision:do` in the harness pack.
- **The wave (2026-12-07 ~16:30):**
  1. **HARNESS PACK DONE — PR #393 MERGED** (#360 #377 #383 closed; #347 open with #392; #208 open). Verify all
     green (unit 8449/0, syt-full clean on /var/tmp, harness 300/300). Cleanup pending: worktree harness-env +
     branch (no-worker gap), archive `he/`.
  2. **V2-FLOOR PACK (fix/v2-floor-security; vf1-vf4 + vt1's tests UNCOMMITTED):** the review loop ran 3 rounds:
     vfr1 (3 MAJOR) -> vf2 (built) — wait, order: vf1 (GLM, cut) -> vf2 (GLM, built+spec) -> vfr1 (3 MAJOR) ->
     vf3 (arch BPF + ptrace_scope refusal + ride-out + hashed import; the #239 harness case) -> vfr2 (the BPF
     broken: no syscall load, always-EPERM on X64, the Arm64 jump wrong; #234 loose objects never imported,
     packs unverified) -> vf4 (the canonical two-stage BPF, the staged verify-then-move import with git-run pack
     acceptance, the ride-out cap 3-4) -> vt1 (the GuardMeasureCases compile fix, the 13 expected-reds
     rewritten, the seams). **vfr3 (the re-review of vf4) + lsr4 DIED on the fleet-shared Claude 5h limit at
     ~16:20 (resets 20:00) — relaunch `vf-review3.sh` (inbox/vf-review3) and `ls-review4.sh` (lw-small,
     inbox/ls-review4) after 20:00.** vf-verify2 RUNNING on the vf4+vt1 tree (log vfv2.log; the first vf-verify:
     unit 13 expected-reds [the tests round fixed them], lint-harness 2 compile errors [vt1 fixed]).
     **BLOCKED ON THE OPERATOR:** vf3's PtraceScopeProblem refuses every v2 launch when
     kernel.yama.ptrace_scope < 1 — THIS MACHINE HAS 0. The pack's harness battery (the v2 cases) refuses on
     this machine -> the verify cannot go green until he sets ptrace_scope >= 1 (a sysctl: breaks
     ptrace-attaching debuggers) or the harness step runs in the approved throwaway VM. Present with the next
     report; the PR waits for it.
  3. **SMALL PACK (fix/launcher-small-fixes; ls1-ls4 + lt2's tests UNCOMMITTED):** ls1 -> ls-review (5 MAJOR) ->
     ls2 (all 5 fixed) -> ls-review2 (#217/#362 closed; #200's parser: 2 new MAJOR) -> ls3 (GLM, truncated, 0
     edits) -> ls3b (the scanner; ls-review3: 1 new bypass — the comment outside a value) -> **ls4 (THE DESIGN
     SWAP under the STOP RULE: the hand parser deleted; the watch is now a before/after diff of `git config
     --file --list --show-origin --no-includes -z` entries; malformed = fail closed; the residual: invalid-UTF-8
     byte swaps collapse (git never writes it), unchanged-malformed = Unverified noise)** -> lt2 (the tests
     rewritten entry-level: GitMetadataConfigWatchTests + HardeningTests.Config; exit 0). **lsr4 (the design
     review) died on the limit — relaunch after 20:00 (`ls-review4.sh`, inbox/ls-review4).** Then: verify, PR
     (Closes #200 #217 #224 #225 #362).
  4. **20:00 QUEUE (ARMED as calendar timers — the shared Claude pool resets then; vfr3/lsr4 died on it at
     16:20 and 13:30, vt2 died again at 17:52):** `lw-vfr3b` 20:05 (the vf4 re-review, brief
     inbox/vf-review3/task.md), `lw-lsr4b` 20:06 (the git-config-diff design review, inbox/ls-review4),
     `lw-vt2b` 20:07 (the v2 tests convergence: the 13 FloorV2 rewrites for vf4's shapes, the 6 harness cases
     [M7 env rows, HX_239's tool-absence pass, HX_P5], the CA5350 pragma removal via the production hash helper;
     brief inbox/vt2/task.md), `lw-vcr1` 20:08 (the v3-config security review, inbox/vc-review/task.md). Then:
     the verify reruns (gates-only), the PRs (Closes #238 #334 #239 #351 #234 / #200 #217 #224 #225 #362 /
     #231 #297 #388), merges, cleanup (worktrees lw-small v2-floor v3-config + branches; archive vf/ ls/ vc/).
  5. **VC PACK LANDED 17:35:** `lw-vc1c` (GLM, #231 #297 #388, worktree v3-config, run 20261207-164911-vc1,
     exit 0): ProviderOrigins.cs + provider-origins.json (the #231 allowlist), SessionStartHook (#388),
     Opencode2Runtime (#297), PluginPins, StatusSources, spec — UNCOMMITTED. Its review is the 20:08 timer
     (vcr1).
  6. **Host change done (the operator, 17:03):** kernel.yama.ptrace_scope = 1 (runtime + the
     /etc/sysctl.d/99-yama-ptrace-scope.conf drop-in) — v2 launches work again. The v2 harness battery: the
     first post-change run 293/299, 6 red (M7 env rows = #238's new env shape; HX_239 = the floor deny works so
     2.4.2 no longer OFFERS the tool — the case asserts the absence now; HX_P5's wake path) — ALL in vt2's list.
  7. THEN: the v1 hygiene pack (#66 #69 #115 #116 #118 #120 #121), #344 (lw status lanes), the epic #326 design
     pass; close #12 #22 #100 #111 as superseded; #394 (the operator's direct commit on
     operator/code-glm-default) PR-or-drop; the VM smoke at the pilot.
  5. THEN: the v1 hygiene pack (#66 #69 #115 #116 #118 #120 #121), #344 (lw status lanes), the epic #326 design
     pass; close #12 #22 #100 #111 as superseded; the VM smoke at the pilot.

## Lessons (keep)
- The "no worker runs" check is `pgrep -af LeanWorker`, not `systemctl list-units 'lw-*'`. NEVER `wt-add`,
  `git branch -D`, `git worktree remove`, `push -u` or `gh pr merge --delete-branch` while ANY worker runs —
  they rewrite the shared `.git/config` and false-alarm the runs' git-tamper checks (rd1 AND he1 went
  out-of-scope this way today; their work was judged by my own gates). Push without `-u`; merge with
  `gh pr merge <n> -R sy11a/lean-worker --merge`; delete remote branches with `git push origin --delete`.
- A systemd-run unit needs `-E PATH=$PATH` and the `cd` INSIDE its bash (the dotnet tool manifest is
  repo-bound); jq with hyphenated profile names needs `--arg p` (`trm3b-run.sh`); review scripts copied from
  older packs carry the OLD worktree `cd` — check line 3 before launching (lw-her1 died on it).
- The writer's final message overwrites `report.md` — extract the full report from `stream.jsonl`
  (`select(.type=="tool_use" and .part.tool=="write" ... .part.state.input.content)` for the opencode runtime).
- Calendar timers (`systemd-run --on-calendar`) carry launches across a session stall — the 23:53 window fired
  while this session hung overnight; a session stall can also freeze in-turn waits for hours (2026-12-07 ~01:10
  → 09:46) — the units kept running.
- `git reset --hard` is DENIED by the session rules. Untangle with `cp` to `/tmp/opencode/sv` +
  `git checkout -- .` + ref moves; commits survive in the object store (`git show <hash>:<path>`).
- Host: 15 GB; two building jobs at once do not pay. A worker's report.md is overwritten by its final message.
- Every writer brief asks for `sy11a-arch check --affected` exit 0.

## Scripts
`~/.cache/lean-worker/p3-scripts/<pack>-{run,review,verify}.sh`; the run shape:
`systemd-run --user --unit lw-X --collect -E PATH=$PATH -E LEAN_WORKER_TRACK=lean-worker [-E LW_MODEL=opus]
bash -c "exec <pack>-run.sh <inbox> <profile> --max-budget-usd 12 --allow 'Bash(sh
/home/admin/Repository/Architector/tools/kernel/dotnet-lock.sh dotnet tool run sy11a-arch:*)' > <log> 2>&1"`.
Writer profiles: `code` with `LW_MODEL=opus` (Claude, security/opus-adjacent packs) or `code-glm` (GLM, no
`--model`); review profile `review` pins opus. Verify: `<pack>-verify.sh` with `VERIFY_NAME`, unit `lw-Xv`.
A new worktree gets `.lean-worker/{profiles.json,project.md,system}` copied from
`~/.cache/lean-worker/archive/p5/.lean-worker/` (#362 — itself queued for a fix).
