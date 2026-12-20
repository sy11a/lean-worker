# Handoff — 2026-12-20 ~16:10 CET (post-reboot, operator word #490 → #491)

- HEAD 6bf9bee on local master, **ahead of origin by 8 commits** (unpushed). Landed locally: the succession
  track's spec R7 587ffab + slices 1+2 5aa4491 + 3 7cfcd7f + 5 6bf9bee (tests t11/t12-t14/t16) and c19ae3c
  (tests t7-r2) which RESOLVED the 31 expectation-drift failures e0cf803 named — the old "tests-worker round
  owed" line is done. Suite 10382 passed / 13 TrackLease #487 (last full run, t16).
- Reboot ~15:13 CET. The rollover loop's 15:16 resume crashed (`Model unavailable: zai-coding-plan/glm-5.3-flash`,
  run lean-worker@loop-20261220-151557, wake undelivered). This session continues by hand on the same model.
- **Operator word 2026-12-20: #490 first, then #491**, both through the standard writer→tests→review loop;
  everything else keeps its order behind them (#488's 7 non-blocking follow-ups incl. the MEDIUM
  workspace-stage write-through, #487's 13 TrackLease).
  - #490 (decision:do): the orchestrator model pin — `--model <providerID>/<modelID>` + default from the track
    repo's profiles.json (defaultProfile → model, opencode runtime only); pin at create via `Model.Ref`
    `{id, providerID}` on POST /api/session, correct post-create via POST /api/session/{id}/model (204 live).
    The revert endpoints get documented in the spec on the same train (the #490 comment).
  - #491 (decision:do): in-session revert-restart as the PRIMARY succession path — HX probe of the revert
    triple on a scratch session FIRST, then the slice-0 spec amendment demoting R3/R7 to fallback, then
    implementation.
- Measured evidence (live 2.4.2 OpenAPI, /tmp/opencode/oa2.json, snapshotted into the task folders):
  POST /api/session/{sessionID}/model `{model: Model.Ref}` → 204 (session.switchModel, "from its next model
  call on"); POST …/revert/stage `{messageID req, files?: bool|null}` → 200 `{data: Session.Revert}`, 409
  SessionBusyError; POST …/revert/commit → 204; DELETE …/revert (clear) → 204. Create body takes
  `model: Model.Ref|null` (additionalProperties false).
- Standing note: the v2 server resolves file-form agents PER PROJECT (<workspace>/.opencode/agent/) — the
  launcher stages there on every v2 launch; home-side file serves home-scoped runs only.
