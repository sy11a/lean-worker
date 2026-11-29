# Handoff (lean-worker), 2026-11-29 late: the opencode 2 runtime, phases 0 and 1 merged

The operator's word was to go on until phases 0 and 1 are merged. That is done. Decisions D1-D22 are not reopened.

## Position
- Spec: `docs/spec/opencode-2-runtime.md`. Issues: lean-worker #177-#196 (phases 0-3), sy11a_tools #29-#33.
- **Phase 0: merged** (#177, #178, #173, sy11a_tools #29 and #30).
- **Phase 1: merged.** #179 (PRs #198, #199), #181 (PR #202; the Opus security review found no MAJOR, and its 7 minors
  are #203), #180 (PR #204; contract fixtures for 1.19.6 and 2.4.2), #182 (PR #205; `tests/harness/nightly.sh`).
- Pending outside this repository: sy11a/sy11a_analyzers#1528 adds `extra=tests/harness/nightly.sh` to the
  lean-worker nightly row. The analyzers coordinator merges `tools/` PRs. Once it has run, put the nightly log link on
  #182 (the V2 evidence).
- Triage done: #200 is `triage:operator` (the real fix adds an allowance to the git-tamper check), #203 is
  `triage:batch` (area: harness guard and v1 belt).

## Things learned (keep)
- Workers need `--allow "Bash(sh /home/admin/Repository/Architector/tools/kernel/dotnet-lock.sh sh tests/harness/run.sh*)"`
  to run the harness. The profile `code` does not allow `sy11a-lint`, so the orchestrator runs lint.
- Harness test options: MTP (global.json) rejects `--logger`. Use `--report-xunit-trx`.
- #200 also fires on `wt-add <repo> <name> -b <branch> origin/master`: it writes a `[branch]` section with upstream
  `master` into the shared `.git/config`. Create worktrees before launching workers, and push the new branch with `-u`
  once no worker runs (that also fixes the upstream).
- MiniMax-M3 is down through opencode (`UnknownError`). Acceptance ran with `LW_OPENCODE_MODEL=zai-coding-plan/glm-5.3-flash`.
- D2: `~/.local/share/sy11a_tools/bin/relaunch` (Oct 1 build) stays untouched; the current build is `relaunch-0e0c025`.
- `install.sh` in the main checkout has an uncommitted relaunch-handoff section (from 2026-11-25, with
  `install.sh.bak-2026-11-25-relaunch-section`). It is not part of this train and was left alone.

## Next step
Phase 2, on the operator's word (#184-#189, #191). Before then, report open items 1-3 to the operator
(`tests/LeanWorker.Harness/MEASURED.md`): plain `serve` does not resume in-flight sessions after a restart.
`serve --service` does, but it redoes the cut model call and files sessions under `$HOME`. S1's mode is chosen in
the phase-3 PR of S1.
