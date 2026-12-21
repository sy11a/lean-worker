# Handoff — 2026-12-21 ~08:05 CET (#488 closed at 49a8aa2; the #491 lane is operator-gated; THIS session carries a reloadFailed park)

- HEAD 49a8aa2 on local master, ahead of origin by 18 (unpushed). The tree is clean. This session
  landed: the #490 train (71de1fc, closed), #491 slice 0 (192e480), slice 1 (d2e68c2) + its live gate
  PASSED (3fcfb70), slice 6 (9294c5a, plugin obligations), and **#488 closed at 49a8aa2** (all seven
  r2b follow-ups: items 1-6 fixed, 7 resolved-by c19ae3c; plus slice 6's review follow-ups; the plugin
  1.2.1 with the pin recomputed and re-verified after a post-repin drift). Acceptance: **10513/10526 +
  the 13 TrackLease #487, 0 skipped** (clean env, fresh build).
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
- The in-repo queue behind the gated lane: #487 (the 13 TrackLease pre-existing failures — never
  ordered); then the standing backlog.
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
