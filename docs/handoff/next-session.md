# Handoff — 2026-12-20 ~20:25 CET (#491 slice 0 landed; slice 1 in flight)

- HEAD 192e480 on local master, ahead of origin by 12 (unpushed). The #490 train landed at 71de1fc
  (closed with the outcome comment; the review follow-ups listed there). **#491 slice 0 landed at
  192e480**: the R9 spec amendment (revert-restart PRIMARY; R3/R7 the fallback; the plugin arbitration
  hold + the collapsed-listing revert detection; the park → the tick alone runs the fallback; the
  restart-safe pending-prompt rung; the survived-state OPENs: metadata survival, synthetic-id staging,
  agent/model-switch-row staging — each a gate item of `HX-R9-revert-restart`). Five review rounds
  converged it (FIX-FIRST ×3 → APPROVE-with-follow-ups); **five follow-ups ride into slice 1**: the
  tick-latency+ride-out<hold invariant (correct the "strictly implies" wording), the park precedence
  narrowed to revert-cause `reloadFailed`, the row read-back checks THIS attempt's target id, the
  prompt-retry-after-`needs-attention` decision, and `succeed`'s revert arm not running on
  plugin-covered sessions until slice 6 deploys. Q9–Q11 await the operator (the primary path's flag;
  the keep-handoff default; the revert-restart bound).
- **In flight: #491 slice 1 — the revert seam** (the brief: `.lean-worker/inbox/oc2-491-impl1/task.md`
  when launched): the Opencode2Api stage/commit/clear seams, the verb's revert arm in SuccessionPlan
  (primary first, fallback arms unchanged), the dual-shape steer-key read, the authoritative state
  row, the oldest-row target + salts, the unit ladder + the dual-shape/header pins; the live gate
  `HX-R9-revert-restart` (a metadata-carrying scratch session on a scratch v2 home without the reload
  plugin — the plugin registers GLOBALLY in the v2 home's config, a repo without the folder still
  loads it) runs AFTER the implementation lands, then tests leg, then review.
- Launch hygiene (MUST): from an opencode2-hosted session, scrub the env —
  `env HOME=/home/admin XDG_CONFIG_HOME=/home/admin/.config XDG_DATA_HOME=/home/admin/.local/share
  XDG_STATE_HOME=/home/admin/.local/state XDG_CACHE_HOME=/home/admin/.cache PATH=<opencode2
  bin>:<v1 bin>:~/.local/bin:<standard> LeanWorker --task <t> --profile <p>` (a HOME/XDG leak reads
  the fleet's config/DB; a GIT_CONFIG_* leak — the unit's protocol.file.allow=never — kills every
  local-path clone in the suite, 372 false failures). Suite acceptance: `env -i HOME=/home/admin
  PATH=/home/admin/.local/bin:/usr/local/bin:/usr/bin ...` through the gate lock; the baseline is 13
  TrackLease #487 (+ the known systemd-text flake).
- Operator decisions pending: the ms-playwright cache in the v2 home (V3 refuses new orchestrator
  starts; the uicheck monitor owns it — see the 16:10 handoff's finding); Q9–Q11; the relay-gemini
  route was down at 17:32 (reviews fell back to the subscription lane per #455).
- Standing note: the v2 server resolves file-form agents PER PROJECT (<workspace>/.opencode/agent/);
  the launcher stages there on every v2 launch.
