# Handoff — 2026-12-20 ~23:50 CET (#491 slice 1 landed; the live gate is the next step)

- HEAD d2e68c2 on local master, ahead of origin by 13 (unpushed). Landed this session: the #490 train
  (71de1fc, closed with the outcome comment) and **#491 slice 0** (192e480, the R9 amendment) and
  **#491 slice 1** (d2e68c2, the revert seam — the verb's PRIMARY arm built: the three API seams with
  the typed busy-409 outcome, the rung ladder per R9 (persist-verified row → stage → commit → the
  salted synthetic prompt; clear-before-fallback incl. the wrong-answer-stage case; the paced
  busy ride-out; park-wins narrowed; the needs-attention drop), the grace skip routed, the dual-shape
  steer-key read, the plugin-coverage refusal (lifts with slice 6), the --json contract fixed and
  pinned). Loop per slice: writer glm (slice 1 deadline-cut at 60 m, the work landed — wrap-up rounds
  recovered the reports) → tests sonnet (also deadline-cut, recovered) → review sonnet
  APPROVE-with-follow-ups ×2 → microfixes glm. Acceptance (clean env): **10498/10511 + 13 TrackLease
  #487, 0 skipped** (the contract pin un-skipped and green).
- **NEXT STEP — the live gate `HX-R9-revert-restart`** (the operator-side probe; the recipe is in
  MEASURED.md's entry + the design's slice 1): a metadata-carrying scratch session (role/handoff/
  generation must survive the commit — OPEN), a scratch v2 HOME whose global plugins list omits
  `lean-worker-reload` (the plugin registers GLOBALLY — a repo without the folder still loads it),
  stage on the REAL first-life oldest row (the switch-row OPEN: does committing on a model-switch row
  undo the pin?), a SYNTHETIC-targeted boundary (OPEN), the in-session continue prompt, the
  dedupe-survival OBSERVATION. Copy the raw evidence into the harness fixtures folder. Then slices 2+
  in the design's order (the tick integration, the plugin obligations — the arbitration hold, the
  state clearing, the declaration gate, the salted keys + the version bump — live enable needs 5 AND 6
  AND 1).
- Slice-1 follow-ups assigned: the resume-side boundary-target check (commit whatever stands → check
  `read.Revert.MessageId` against `pending.Target`), the ride-out invariant's slice-6 config check
  (tick latency + ride-out < hold; nothing enforces it yet), the mixed-ordering shipping gate (a
  salted plugin must not ship before the dual-shape binary — written, not enforced), the covered-world
  cases' vacuous-pass hardening (assert the cover read SUCCEEDED, not just the end state), the
  revert-arm-dead-on-plugin-machines note (until slice 6).
- Operator decisions pending: the ms-playwright cache in the v2 home (V3 refuses NEW orchestrator
  starts; the uicheck monitor owns it — move it or teach V3 the family); Q9–Q11 (the primary path's
  flag; the keep-handoff default; the revert-restart bound); the relay-gemini route outage at 17:32.
- **Launch hygiene (MUST)**: from an opencode2-hosted session scrub the env —
  `env HOME=/home/admin XDG_CONFIG_HOME=/home/admin/.config XDG_DATA_HOME=/home/admin/.local/share
  XDG_STATE_HOME=/home/admin/.local/state XDG_CACHE_HOME=/home/admin/.cache PATH=/home/admin/.local/share/opencode2/bin:/home/admin/.opencode/bin:/home/admin/.local/bin:/usr/local/bin:/usr/bin
  LeanWorker --task <t> --profile <p>` (a HOME/XDG leak reads the fleet's config/DB; a GIT_CONFIG_*
  leak kills every local-path clone in the suite). Suite acceptance:
  `env -i HOME=/home/admin PATH=/home/admin/.local/bin:/usr/local/bin:/usr/bin ...` through the gate
  lock; the baseline is 13 TrackLease #487. **Deadline note**: two 60-minute worker deadlines cut
  healthy rounds mid-wrap-up (the work landed; wrap-up rounds recovered the reports) — size big
  slices so the wrap-up fits, or raise the deadline.
- Standing note: the v2 server resolves file-form agents PER PROJECT (<workspace>/.opencode/agent/);
  the launcher stages there on every v2 launch.
