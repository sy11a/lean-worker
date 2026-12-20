# #491 step 1 — HX probe: the revert triple (stage / commit / clear) on a scratch session

Probe run: 2026-12-20 18:38:34–18:38:42 CET (+ a follow-up settle check at ~18:39).
Server: fleet opencode **2.4.2**, `http://127.0.0.1:8793`, pid 66030 (`GET /api/info` → 200).
Scratch session: `ses_probe_rev_20261220_183735` in `/tmp/opencode/revert-probe-20261220-183735/`.
projectID (learned from the create answer, sent as `x-opencode-project` on every session-scoped call):
`a0b0f47277ce6aec9802c9f23f380fd91662eb91`. Raw evidence: `raw/` in this directory (one file per call:
`raw/<name>.req` / `.body`, the log of every call with epoch timestamps and durations in `raw/calls.tsv`,
`raw/summary.json` for the digests). Auth: Basic user `opencode`; the password was read into a 0600
curl header file and deleted afterwards — never on a command line, never printed. No tree changes, no
commits. The session is archived (cleanup, end of this report).

## 0. Environment surprise that shapes every answer below (verified)

The session was created with no `model` field, so turns ran on the server default
`opencode/deepseek-v4.1-flash-free` (named by each assistant message's `model`). **The opencode free
gateway refused every turn** with HTTP-429-in-band error `provider.free-limit`:

```json
{"type":"provider.free-limit","status":429,
 "message":"Free usage limit reached. Connect a provider or subscribe to OpenCode Go to keep going, or switch models.",
 "retryAfterMs":3975000}
```

(raw/msgs-final-settled.json, assistant `msg_29488beff001...`). So every turn errored in ~0.8–1.0 s
(created→completed), produced **no answer text, no `tokens`, no usage** (`tokens: null` on every
assistant message; session row `tokens` all-zero, `cost` 0 throughout). Consequence, labeled honestly:

- **Verified**: everything about the revert mechanics, message lists, session-row fields, 409 shape,
  archive — none of it depends on the model answering.
- **Unresolved (this run)**: the *usage-level* half of the fill-recompute question — no turn ever
  produced usage numbers, so "the provider-reported context total shrinks after commit" could not be
  observed. Retest path at the end.
- Also: `GET /api/model?location[directory]=<scratch>` answered `{"data":[]}` — an **empty model
  catalog** for the fresh location (the catalog fills in stages after a server start, as
  `ModelLimits.cs` already says). So the fill meter had no divisor available either way.

## 1. Setup (verified)

| request | status | evidence |
|---|---|---|
| `GET /api/info` | 200 (0.001 s) | raw/info.body — `{"version":"2.4.2","pid":66030,...}` |
| `POST /api/session` `{"id":"ses_probe_rev_20261220_183735","location":{"directory":"<scratch>"}}` | 200 (0.016 s) | raw/create.body |

Create answer = `{data: Session.Info}` with `projectID`, `revert: null`, `model: null` (the row never
carries a model even after turns; the model lives on assistant messages), `tokens` all-zero, no
`archived` key. Note: the create is answered **without** project context (none exists yet) and teaches
the map; everything below carried the header. `GET /api/session/<id>` without the header was not
re-tested here (already measured 2026-12-20: answers a scaffold row).

Model turn latency observed: ALPHA prompt POST 200 in 0.284 s (first call on the session),
BRAVO/CHARLIE/DELTA prompts 200 in ~0.004 s. Turn settle waits (poll
`GET /api/session/<id>/message?order=asc&limit=200` until the assistant row has a non-null `finish`):
ALPHA 2.1 s (one 2 s poll round), BRAVO 2.1 s, CHARLIE 2.1 s (raw/calls.tsv `WAIT` rows). Each turn
appended exactly **three** message rows: `user`, `assistant`, `idle` (see §6 on the `idle` type).

Message list after both turns (`raw/msgs-before-stage.json`), ids and types:

```
msg_29488acd7001B3Us6qhAunDxLg  user       (ALPHA prompt)
msg_29488ae0c0011254TJk1H7rXEJ  assistant  finish=error
msg_29488b1ef001WHVZT7hal0G0bB  idle       outcome=failed
msg_29488b632001lf3icVenuR0gE6  user       (BRAVO prompt)
msg_29488b646001SfmGXa2KkG97rW  assistant  finish=error
msg_29488b834001I2NeYovL413nI5  idle       outcome=failed
```

**The fill the launcher would compute from it** (per `OrchestratorReads.NewestStep` / C6): the newest
finished assistant step is BRAVO's; `finish` is non-null so it is a *finished* step, but its `tokens`
is null → `ValidTokens` fails → the meter gives **no fill ("-")**, never an error. Same for every
other step of this run. (With the empty `/api/model` answer the divisor side would also have been
unknown.) So the launcher-visible FILL column this run is "-" before and after the commit — and the
session row's cumulative `tokens` field stayed all-zero across the whole probe (verified in every row
snapshot), i.e. no hidden carryover total appeared anywhere.

## 2. Stage (verified)

`POST /api/session/<id>/revert/stage` `{"messageID":"msg_29488acd7001B3Us6qhAunDxLg"}` (the FIRST user
message) → **200** in 0.004 s, body:

```json
{"data":{"messageID":"msg_29488acd7001B3Us6qhAunDxLg","files":[]}}
```

Measured shape of the staged `Session.Revert`: `messageID` echoed, **`files: []`** (present, empty —
text-only session, no file diffs), **`partID` absent, `snapshot` absent** (no snapshot machinery
appeared without file state worth snapshotting). The session row (`raw/row-after-stage.body`) carries
`"revert":{"messageID":"...","files":[]}` — the staged boundary persists on the row exactly as staged.
Staging alone changed **nothing else**: message list 6 → 6 (raw/msgs-after-stage), no timestamps on
existing rows moved. `time.updated` on the row moved (…319 371).

**What the boundary MEANS (verified by the commit below): the boundary drops `messageID` itself and
everything AFTER it; everything strictly BEFORE it survives.** It is an *inclusive-from-target*
truncation point, not a "keep from here" marker. Staged on the first user message, the surviving set
is empty — the whole session history.

## 3. Commit (verified)

`POST /api/session/<id>/revert/commit` → **204**, empty body (0.004 s; raw/commit.body is 0 bytes).

- Message list after commit: **n = 0** (raw/msgs-after-commit). Exactly the 6 rows above were dropped
  (both turns: user + assistant + idle each), ids as listed in §1. Nothing survived — consistent with
  the inclusive boundary on the first user message.
- Session row after commit (`raw/row-after-commit.body`): **id unchanged**, **`revert` cleared to
  `null`**, `model` stays null (was null at create — the model choice is per-message, not row state),
  `tokens`/`cost` untouched (all-zero / 0), `time.created` unchanged.
- A third prompt in the same session still works: `POST /api/session/<id>/prompt`
  `{"text":"Reply with the single word CHARLIE. No tools."}` → **200** in 0.003 s; the turn ran
  (user `msg_29488beed00175G7ZZe6nQqvu3` + assistant `msg_29488beff001a44YTBIC2buE0p` + an `idle` row
  appended; the assistant row errored on the free limit like every other turn, which is the model
  provider's refusal, not session damage). **The property the primary path needs — the session stays
  usable and accepts new turns after the truncation — holds at the API level.** (The model-level
  "answer lands" part is the unresolved §0 item; the refusal is provider-side and unrelated to the
  revert.)

**Answer to #491 question 1: yes — commit drops the messages, physically, from the listing.**
6 → 0 with the first-user-message target; the successor prompt then appends fresh rows with fresh ids.

## 4. Clear — a staged boundary is discardable (verified)

On the same session, `POST .../revert/stage` `{"messageID":"msg_29488beed00175G7ZZe6nQqvu3"}` (the
post-commit first user message) → 200, `{"data":{"messageID":"...","files":[]}}`; row shows
`revert:{messageID,files:[]}`. Then `DELETE /api/session/<id>/revert` → **204**, empty body.

- `revert` back to `null` on the row (raw/row-after-clear.body).
- Nothing dropped: the CHARLIE user/assistant/idle rows are all still there. **One surprise:** the
  list grew from 3 to 4 rows — an **`idle` message row was appended during the DELETE window**
  (created 18:38:41.633, inside the clear call's 18:38:41.623–.634 window; outcome `succeeded`, no
  error): `{"id":"msg_29488c761001HOFh2A9r6gCW76","type":"idle","outcome":"succeeded"}`. Reading: the
  clear transition writes a synthetic turn-end (`idle`) marker row. A spec that diffs message lists
  around `revert` calls must expect synthetic `idle` rows, not just user/assistant. (Harmless to the
  launcher: the fill meter and the follower filter on `type:"assistant"`; succession's finished-step
  scan likewise.)

## 5. Busy — revert/stage while a turn is in flight (verified)

`POST /api/session/<id>/prompt` (DELTA) accepted 200 at 18:38:41.675; **4 ms later** (18:38:41.679)
`POST .../revert/stage` → **409** in 0.012 s, body:

```json
{"_tag":"SessionBusyError","sessionID":"ses_probe_rev_20261220_183735",
 "message":"Session is busy: ses_probe_rev_20261220_183735"}
```

Matches the openapi fixture's `SessionBusyErrorEncoded` exactly (`_tag`, `sessionID`, `message` — no
retry hint). The stage attempt itself did NOT disturb the turn: DELTA's user row
(`msg_29488c786001...`) and assistant row (finish=error, free-limit) landed normally afterwards, and
a later stage in the same session succeeds. The launcher must treat 409 as "ride it out": retry the
stage after the session goes idle; nothing needs cleanup after a refused stage (no boundary was
created — verified: rows fetched after the 409 show `revert: null`).

Timing detail worth keeping: the turns of this run settle in ~1 s, so a busy-window probe needs the
stage call to follow the prompt within tens of ms — it did, first try.

## 6. Shapes and behaviors the spec amendment should know about

1. **Message rows have a third type, `idle`.** Every turn end appends one (`outcome` of the turn;
   `error` carried on it when the turn errored), and the revert *clear* appends one too. The openapi
   fixture's Session.Inbox.User / assistant shapes did not surface this; message-list diffs in the
   spec must count it.
2. **`finish: "error"` is a finished step by the meter's rule** (non-null finish) with `tokens: null`
   — `OrchestratorReads` correctly yields no fill for it, and does not skip over it to older steps
   (`return null` on the newest finished step without valid tokens). A session whose last turn errored
   shows "-" fill even if older steps had usage. Relevant to succession-on-exhaustion: an errored
   final turn *hides* the older steps' fill. (Nearest: read from `OrchestratorReads.cs` L60–78; the
   behavior was not observed with real usage in this run.)
3. **Prompt answers carry `"delivery":"steer"`** even for plain prompts (the queued user message in
   `raw/prompt-*.body`). Cosmetic, but the spec should not equate `delivery:"steer"` with the
   `/synthetic` steer route.
4. **Archival lives in `time.archived`** (epoch on the row), not in an `archived` boolean: after
   `PATCH /api/session/<id> {"archived":true}` → 204, the by-id row has
   `"time":{"...,"archived":1797788321791}` and no `archived` key. (SessionFollower reads the archived
   listing, unaffected.)
5. **Archive was accepted while a turn was in flight** (the probe's own script bug made the archive
   land during DELTA's turn): 204, `time.archived` set, and the turn continued and completed after
   the archive — consistent with the already-measured "an archived session can still run its agent"
   (MEASURED.md / WakeSender note). Not harmful here; worth remembering for cleanup ordering.
6. **In-flight listing lag (observed, mechanism nearest):** DELTA's assistant row carried
   `time.created` 18:38:41.693 but was absent from a listing fetched at 18:38:41.769 (n=5, ending at
   DELTA's user row) and present in the settled listing. A poller must not conclude "no assistant row
   yet ⇒ turn not started" from a single listing; the row's `time.created` is authoritative only once
   it is listed. (The launcher's follower uses events, not listing polls — unaffected.)
7. **Commit clears the staged boundary** (`revert` null after 204) — the spec does not need a
   separate clear after a successful commit; and a refused (409) stage leaves nothing to clean.
8. The create-body docstring (openapi) adds an unrelated fact relevant to spawn-succession: a child
   session stops notifying its parent **while the parent has a staged revert** — i.e. staging is
   itself a pause signal for the parent/child channel. Not needed by this probe; noted for the R3/R7
   demotion writing.

## 7. Answers to the three open questions of #491

1. **Does commit drop the messages?** — **Yes (verified).** After a 204 commit on a boundary staged
   at the first user message, `GET /message` returns 0 rows; the 6 pre-commit rows (both turns, ids in
   §1) are gone. The session id, metadata location and row continuity survive; new prompts append
   fresh rows.
2. **Does the fill recompute?** — **Structurally yes (verified); usage-level unverified this run.**
   Verified: the fill meter's only input is the message list (`GET /message`, newest finished
   assistant step), and that list shrank to empty at commit — every pre-commit step is gone from the
   meter's reach; the session row's cumulative `tokens` field showed no carryover (all-zero across
   every snapshot). Unverified: that the *provider-reported* context total of the first post-commit
   turn actually drops — no turn in this run produced usage (`tokens: null` everywhere; the free
   gateway 429'd every turn). The recompute therefore remains **open by one measurement**: two turns
   with real usage → stage first-user → commit → one more turn → compare the new step's
   `tokens` sum (five fields over `min(limit.input, limit.context)`) against the pre-commit steps'.
3. **Does the TUI stay coherent?** — **Cannot be shown at the API level (the operator's gate
   stands).** What the API evidence *can* show and did: the message store is self-consistent after
   the commit (empty list, fresh ids after, no dangling references visible, `revert` cleared, session
   row coherent, busy/idle transitions recorded on the row). What it *cannot* show: how a TUI client
   attached to the session renders the truncation (stale parts, scrollback, the staged banner) — that
   needs a TUI session attached across a commit, which this probe deliberately did not do (scratch
   session, no client attached). Note for the gate: the snapshot/partID machinery never appeared at
   the API (no `snapshot` in the staged answer), so a TUI rendering diff has no server-side snapshot
   data to reconcile against in this shape.

## 8. Is the FIRST user message the right revert target for the succession?

Verified boundary rule: **drop from the target message inclusive; keep strictly before it.** For the
in-session revert-restart (primary succession path):

- **Full restart flavor (recommended target):** stage the FIRST user message → commit → the session
  is an empty-history session under the same id; then send the handoff text as the first prompt.
  This is exactly what the probe executed: after the commit the session accepted CHARLIE in-stream.
  The handoff-carrying turn never needs to survive — it does not exist yet at commit time.
- **Keep-handoff flavor:** if a variant wants the turn that carried the handoff to survive, the
  boundary must target the first message AFTER that turn (the boundary keeps everything strictly
  before the target). Targeting the handoff turn's own user message would drop it.

Also measured for the amendment's "steer 'continue from the handoff' must work after the
truncation": the post-commit prompt was accepted and ran in-session (§3) — the steer/synthetic route
was not separately exercised here (it is already measured in the harness, P3-12).

## 9. Cleanup and leftovers

- Session `ses_probe_rev_20261220_183735` archived: `PATCH {"archived":true}` → 204,
  `time.archived` set (raw/row-archived.body). One scratch session only; no other session touched.
- Scratch dir left in place as the evidence trail: `/tmp/opencode/revert-probe-20261220-183735/`
  (`probe.sh`, `summarize.py`, `raw/` with every request body, response body, `calls.tsv` timings and
  `summary.json`). The auth header file was deleted after use (0600 while it existed; the password
  never appeared on a command line or in any log).
- No tree changes, no commits.

## 10. Open items for the next step (the slice-0 spec amendment)

1. Fold in the boundary rule (§8) and the `idle` marker row (§6.1).
2. Decide the post-commit turn-size assertion for the implementation (needs one usage-bearing turn;
   retest when the opencode free tier resets — the last refusal carried `retryAfterMs: 3975000`
   (~66 min) — or on a model the operator names; the probe script is reusable as-is, only the free
   tier assumption changes).
3. The errored-final-turn fill-hiding behavior (§6.2) is worth a line in the succession-on-exhaustion
   spec: a turn that dies on a provider error leaves the orchestrator row with "-" fill even when
   older steps had usage.
4. TUI coherence stays the operator's gate (§7.3); the API-level evidence it can lean on is in §7.
