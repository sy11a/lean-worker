# Handoff — 2026-12-21 ~05:00 CET (#491 slice 6 LANDED; the lane's remaining steps are the tick integration + live enable, both operator-side)

- HEAD 9294c5a on local master, ahead of origin by 17 (unpushed). This session landed: the #490 train
  (71de1fc, closed), #491 slice 0 (192e480), slice 1 (d2e68c2) + its live gate PASSED (3fcfb70), and
  **#491 slice 6** (9294c5a, the plugin obligations — the reload plugin 1.1.0 → **1.2.0**): the spawn
  hold (`LEAN_WORKER_RELOAD_HOLD_SECONDS`, default 90 s, the 60 s floor refused-below), the
  collapsed-listing/oldest-row-id revert detection on every read (a FAILED fetch is tri-state and
  decides nothing — the review's deploy-blocking MAJOR fixed and pinned with a case proven to bite),
  the exact `clearLife`, the declaration gate on the plugin's spawn, the salted steer/marker keys,
  the `no-handoff` suppression, the spec floor corrected (tick 30 + ride-out 30 = 60). Loop: writer
  glm (all 8 duties, wrap-up inside the window) → tests sonnet (the in-sandbox 388 = the known
  GIT_CONFIG_COUNT leak; clean-env 10503/10516 + 13 #487) → review sonnet APPROVE-with-follow-ups →
  microfix glm. Final acceptance: **10498/10511-equivalent + 13 #487** after the repin — **NOTE**: the
  microfix edited the plugin without recomputing the pin and the equality pins caught it exactly as
  designed (the brief's miss, the pins' win): any plugin edit MUST recompute
  `opencode-versions.json`'s pin in the same round.
- **#491's remaining lane is operator-side**: (a) the DEPLOY — the fleet v2 home's reload plugin
  restage to 1.2.0 (until then the fleet runs 1.1.0 semantics; the verb's dual-shape read handles
  both, and `succeed`'s revert arm stays dead on plugin-covered sessions until the deploy); (b) the
  live gate `HX-R9-plugin-obligations` after the deploy (the second-exhaustion steer under the
  regenerated key; the park → the tick's ladder); (c) the tick integration (sessionctl-side, the
  census step + `succession.enabled` per track); (d) live enable (needs the deploy + the tick + slice
  1). #491 stays OPEN until the live enable is observed.
- Slice-6 follow-ups (from the review, non-blocking): hold vs `LEAN_WORKER_RELOAD_WAIT_SECONDS`
  cross-validation or documentation (a hold ≥ the wait can park `successor-create` mid-window); the
  hold delaying `afterCreate` on a fresh process; the stale-state race after the check's `await`
  (serialized by the succession lock in practice); the direct pins for `clearLife`'s `failure` and the
  shared marks; the marker-salting dedicated pin; the header sections 9–11's stale narration (a docs
  pass).
- The scratch world: the gate server on 8879 may still be running (pid 1942563) — inert; tear down or
  reuse for the plugin-obligations live gate (a REINSTALL into the scratch home reseeds BOTH plugins —
  hand-edit the plugins array again after).
- Operator decisions pending: the ms-playwright cache in the fleet v2 home (V3 refuses NEW orchestrator
  starts; the uicheck monitor owns it); Q9–Q11 (the primary path's flag; the keep-handoff default; the
  revert-restart bound); the relay-gemini route outage at 17:32 yesterday.
- **Launch hygiene (MUST)**: from an opencode2-hosted session scrub the env —
  `env HOME=/home/admin XDG_CONFIG_HOME=/home/admin/.config XDG_DATA_HOME=/home/admin/.local/share
  XDG_STATE_HOME=/home/admin/.local/state XDG_CACHE_HOME=/home/admin/.cache PATH=/home/admin/.local/share/opencode2/bin:/home/admin/.opencode/bin:/home/admin/.local/bin:/usr/local/bin:/usr/bin
  LeanWorker --task <t> --profile <p>`. Suite acceptance: `env -i HOME=/home/admin
  PATH=/home/admin/.local/bin:/usr/local/bin:/usr/bin ...` through the gate lock; the baseline is 13
  TrackLease #487. **Plugin-edit rule**: any `lean-worker-reload` edit recomputes the pin in the SAME
  round (the equality pins enforce it). **Deadline note**: the 60-minute deadline cut two rounds
  (slice 1's writer and tests — recovered by wrap-up rounds); slice 6's writer finished in 20 m under
  the wrap-up-early discipline.
- Standing note: the v2 server resolves file-form agents PER PROJECT (<workspace>/.opencode/agent/);
  the launcher stages there on every v2 launch.
