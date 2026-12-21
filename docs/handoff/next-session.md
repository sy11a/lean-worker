# Handoff — 2026-12-21 ~01:35 CET (#491 slice 1 LANDED + its live gate PASSED; next: slice 6, the plugin obligations)

- HEAD 3fcfb70 on local master, ahead of origin by 15 (unpushed). This session landed: the #490 train
  (71de1fc, closed), **#491 slice 0** (192e480, the R9 amendment), **#491 slice 1** (d2e68c2, the
  revert seam — the verb's PRIMARY arm), and **slice 1's live gate PASSED** (3fcfb70): both passes
  `decision: "revert"` exit 0 on the hand-assembled scratch v2 world (no reload plugin), metadata
  SURVIVES key-for-key (OPEN #1 resolved), the switch-row stage ACCEPTED and the switched pin
  SURVIVES the commit (OPEN #2 resolved), the dedupe-by-id property observed, the model read the
  handoff and worked its next round IN-SESSION. Raw evidence in-repo:
  `tests/LeanWorker.Harness/fixtures/hx-r9-gate-20261221-011257/` (auth-scanned clean);
  MEASURED.md's `HX-R9-revert-restart` entry recorded.
- **NEXT: #491 slice 6 — the plugin obligations** (the design's slice 6, the arbitration's other half):
  the plugin's spawn hold (config-numbered, default 90 s, sized to cover the tick's worst-case
  latency), the over-line re-check before spawning (the collapsed-listing/oldest-row-id revert
  detection), the trigger-mark clearing (the enumerated state: `atLine`+`lineSince`, cached
  `step`+`fill`, held `failure`, `steered`/`pending`, the hook marks, `crossingCreated`/`steerCreated`,
  the shared `decided`/`successor` marks + the #304 clocks), the declaration gate on the plugin's
  spawn (the `Succession:` line from the handoff it steered for; none/missing/malformed = no spawn),
  the salted steer keys (salt = the current life's OLDEST-ROW id, whatever its type), the reloadFailed
  park semantics for revert-caused fallbacks, the `no-handoff` suppression for a fired held drive, and
  the ride-out<hold invariant's config check. This is a PLUGIN text change → the plugin version bump +
  PluginPins + opencode-versions.json's pin update + the harness steer pins (the slice-5 shape:
  writer → tests → review). The built `HX_S3_verb_*` → `HX_R7_verb_*` rename rides the next code slice
  touching the file (per the design).
- Slice-1 follow-ups still assigned forward: the resume-side boundary-target check; the ride-out
  invariant's config check (slice 6); the salted-plugin shipping gate (a salted plugin must not ship
  before the dual-shape verb binary — d2e68c2 IS that binary, so slice 6 may ship after it); the
  covered-world cases' vacuous-pass hardening; the revert arm is dead code on plugin-covered sessions
  until slice 6 deploys.
- The scratch world from the gate: the scratch server on 8879 may still be running (pid 1942563,
  `/tmp/opencode/hx-r9-config/server.log` holds its password — do not print it); tear it down when
  fully done with the scratch world or leave it (it is inert scratch). The scratch sessions are
  archived on the scratch server.
- Operator decisions pending: the ms-playwright cache in the fleet v2 home (V3 refuses NEW orchestrator
  starts; the uicheck monitor owns it); Q9–Q11 (the primary path's flag; the keep-handoff default; the
  revert-restart bound — Q11); the relay-gemini route outage at 17:32 (reviews fell back to the
  subscription lane per #455).
- **Launch hygiene (MUST)**: from an opencode2-hosted session scrub the env —
  `env HOME=/home/admin XDG_CONFIG_HOME=/home/admin/.config XDG_DATA_HOME=/home/admin/.local/share
  XDG_STATE_HOME=/home/admin/.local/state XDG_CACHE_HOME=/home/admin/.cache PATH=/home/admin/.local/share/opencode2/bin:/home/admin/.opencode/bin:/home/admin/.local/bin:/usr/local/bin:/usr/bin
  LeanWorker --task <t> --profile <p>` (a HOME/XDG leak reads the fleet's config/DB; a GIT_CONFIG_*
  leak kills every local-path clone in the suite). Suite acceptance: `env -i HOME=/home/admin
  PATH=/home/admin/.local/bin:/usr/local/bin:/usr/bin ...` through the gate lock; the baseline is 13
  TrackLease #487. **Deadline note**: two 60-minute worker deadlines cut healthy rounds mid-wrap-up
  (writer slice 1, tests slice 1 — both works landed; wrap-up rounds recovered the reports): size big
  rounds so the wrap-up fits, or split them.
- Standing note: the v2 server resolves file-form agents PER PROJECT (<workspace>/.opencode/agent/);
  the launcher stages there on every v2 launch.
