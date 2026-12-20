# Handoff — 2026-12-20 ~18:05 CET (the #490 train landed; #491 next)

- HEAD 71de1fc on local master, ahead of origin by 10 (unpushed). The #490 train (decision:do)
  landed in one commit: the orchestrator's model pin (--model + the never-unpinned profiles.json
  default; create carries `model {id, providerID}`; the new SwitchModelAsync posts
  `POST /api/session/{id}/model` as the last CreateHeldAsync step, 204 via expectNoContent), the spec's
  I2 as-built + the new L5 (the measured switchModel + revert routes — the #491 seam), AND the
  project-scoping completion the review filed MAJOR against c677480 (the learned project map now
  crosses instance boundaries: the worker follower/stop/final-turn instance seeds from the confirmed
  session, state/child reads learn, the raw path scopes by the path's session, the watch re-check seeds,
  the succession's archived-successor reads seed, ServerSource seeds its by-id reads from the listed
  rows; the bare LookupAsync of a never-listed id stays pre-scoping — needs-decision). Tests: the pins
  re-owned + OrchestratorModelTests + Opencode2ProjectScopeTests; FakeV2Server records
  `x-opencode-project`. Acceptance (clean env): 10415/10428 + 13 TrackLease #487 (the systemd flake did
  systemd-text flake. Writer glm oc2-490-code, tests sonnet oc2-490-tests, fixes glm oc2-490-fixes,
  review sonnet oc2-490-review APPROVE-with-follow-ups (relay-gemini route was down ~17:32; the review
  ran on the subscription lane per #455).
- #490 closed with the outcome comment. Review follow-ups (all nit-grade, in the close comment):
  the verb's linked-worktree profiles staging (LaunchRun's #362 shape), the reload plugin's stale
  "creates its session without a model" text at the next plugin bump (+ PluginPins), SKILL.md's
  refusal list + the 401/403-on-switch pin, the LookupAsync needs-decision, an explicit
  orchestrator-model profiles key for claude-default repos (their arg-less orchestrator starts now
  REFUSE — audit the other track repos before installing this on them).
- **Operator decision pending (machine):** the `uicheck` monitor (started 16:21 with a leaked
  opencode2-sandbox env, HOME/XDG → the v2 server home) parked a 681 MB `ms-playwright` browser cache
  in the v2 home; V3 rightly refuses it, so every NEW `opencode2 orchestrator` start on this machine
  refuses until the cache is moved out (breaks uicheck's next browser launch — it would re-download
  under a CLEAN env) or V3 learns the family. Live browser pid at report time: 325118.
- **Operator word next: #491** — revert-restart as the PRIMARY succession path. Order: the HX probe of
  the revert triple on a scratch session FIRST (brief staged: `.lean-worker/inbox/oc2-491-probe/task.md`;
  the measured evidence is complete in `.lean-worker/inbox/oc2-490-code/evidence-openapi.json` —
  Session.Revert {messageID required}, 409 SessionBusyError on stage+commit, clear 204), then the
  slice-0 spec amendment (R3/R7 demoted to fallback), then implementation. Both through the standard
  writer→tests→review loop; everything else keeps its order behind them (#488's follow-ups, #487's 13
  TrackLease).
- Standing note: the v2 server resolves file-form agents PER PROJECT (<workspace>/.opencode/agent/) —
  the launcher stages there on every v2 launch; home-side file serves home-scoped runs only.
- **Launch hygiene (this session's lessons):** launches from an opencode2-hosted session MUST scrub
  HOME/XDG_* (a leak reads the fleet's config/DB — the guard then refuses metadata-less sessions) and
  GIT_CONFIG_* (the unit's protocol.file.allow=never kills every local-path clone in the suite — the
  in-sandbox 372 Worktree failures were exactly this). The clean launch shape:
  `env HOME=/home/admin XDG_CONFIG_HOME=/home/admin/.config XDG_DATA_HOME=/home/admin/.local/share
  XDG_STATE_HOME=/home/admin/.local/state XDG_CACHE_HOME=/home/admin/.cache PATH=<opencode2
  bin>:<v1 bin>:~/.local/bin:<standard> LeanWorker --task <t> --profile <p>`; suite acceptance runs use
  `env -i HOME=... PATH=...`.
