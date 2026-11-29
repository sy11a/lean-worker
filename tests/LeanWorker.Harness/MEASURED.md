# What opencode 2.4.2 does: measured by the harness (issue #181)

Measured by `MeasureCases.cs` with the 2.4.2 binary in a guarded temp home against the in-process stub model
(spec section 11). Each section below lists what the case runs and what it saw; the case asserts each of these
observations, so a later version that behaves differently turns the case red. The spec is not edited here; S1's
mode, L3 and K5 are decided from these notes in the pull requests that port them. Each case writes what it saw to
`bin/<configuration>/net8.0/measure/<case>.txt`.

Shapes used throughout: `GET /api/session/<id>` answers `{data: {id, outcome?, time: {created, updated, busy?, idle?,
archived?}, metadata?, location: {directory}, ...}}`; `GET /api/session/active` answers `{data: {<id>: {type:
"running"}}}`, which is `{data: {}}` when nothing runs. `outcome` is absent until the first execution ends.

## HX-S6-restart-in-flight (open item 1)

Run: a session created by the API, `run --server <url> -s <id> --format json "SLOW=6 restart"`, and once the
session is listed as running with its model call held at the stub, a SIGTERM to the server. Then the same command
is started again on the same home and port. This was run once with `serve --port <p>` and once with
`serve --service` (port and password in `$XDG_CONFIG_HOME/opencode/service.json`).

Both modes:
- On the server's SIGTERM the `run` client exits 1 and prints one line, `{"type":"error",...,"error":{"type":
  "unknown","message":"Transport: ECONNRESET: ..."}}`.

Plain `serve --port`:
- After the restart the session is **not resumed**. It is not in `/api/session/active`, it has no `outcome`, and
  `time.busy` is set with no `time.idle`. The stub sees no further call in the next 10 s. The session stays like
  that: a reader can tell "was busy, never ended" only from `busy` without `idle`, and nothing marks it failed or
  interrupted.

`serve --service`:
- It does **not** detach: the pid in `/api/info` is the started process. It registers
  `{id, version, url, pid, password}` in `$XDG_STATE_HOME/opencode/service.json` inside the temp home, so it can be
  stopped by that pid or by the started process.
- After the restart the session is **resumed** at once: it is listed as `running` right after the restart, the stub
  sees one more agent call, and the session ends `outcome: "succeeded"`. No client is attached during the resumed
  run. That call repeats the cut turn with one user message appended: `The server restarted while you were working.
  Continue from where you left off without repeating completed work.` The model call that was cut is redone, not
  continued, so its tokens are spent twice.
- A session it creates is filed under `$HOME` (`location.directory` is the home, a project of its own), whatever
  `x-opencode-directory` says. Plain `serve` files it under the header's directory.

Consequence for S1: only `serve --service` finishes the work that was in flight. Under plain `serve`, a session cut by
a restart has to be detected (`busy` without `idle`, not active) and restarted by the launcher.

## HX-L3-client-dies (open item 2)

Run: plain `serve`, `run --server <url> -s <id> "SLOW=6 client dies"`, and a SIGKILL to the client while the model
call is held.
- The session stays in `/api/session/active` as `running` and ends `outcome: "succeeded"`, with exactly one agent
  call. The server does not need the client.
- `GET /api/experimental/session/<id>/log?after=0` answers 200 with a single SSE line,
  `{"type":"log.synced","aggregateID":<id>,"seq":N}`, and **no durable event**. N is 4 while the call is held and 13
  at the end, so the events are committed but not returned. The answer is the same without `x-opencode-directory`.
  `after=-1` is a 400 (`Expected a value greater than or equal to 0`).
- `?after=<N>&follow=true`, opened while the session still runs, delivers the same `log.synced` line and then
  nothing for 15 s, through the session's end. Live events do not arrive either.
- What a reader can use instead: `GET /api/session/<id>/message` holds the finished turn (`user`, `assistant` with
  tokens and `finish`, and an `idle` item with `outcome`). `GET /api/event` delivers the durable events live, each with
  `durable: {aggregateID, seq, version}`, but only to a listener that is connected at the time.

Consequence for L3: on 2.4.2 the replay route the spec names returns nothing to replay. After a client drop, the
launcher's way back is `GET /api/session/<id>` (outcome) plus `/message`, followed by `/api/event` from then on.

## HX-T3-states (open item 2)

Run: one plain server with five sessions, each started by `run --server <url> -s <id>`.
- **Slow step** (`SLOW=3`): listed `running`, no `outcome`, `time.busy` only. Afterwards: not listed,
  `outcome: "succeeded"`, `time.idle` set, client exit 0.
- **Hung model call** (`HANG`): still listed `running` with no `outcome` after 8 s. The server sets no timeout of its
  own on the model call (within 8 s), so a hang looks exactly like a slow step.
- **Interrupt by API** (on the hung session): `POST /api/session/<id>/interrupt` answers `{"interrupted":true}`. The
  session then drops out of active with `outcome: "interrupted"`. Its client exits 1 with
  `{"type":"error",...,"error":{"type":"aborted","message":"Session interrupted: user"}}`. A second interrupt answers
  `{"interrupted":false}`.
- **Killed client** (SIGKILL, `SLOW=4`): listed `running` right after the kill, then `outcome: "succeeded"`.
- **SIGTERMed client** (`SLOW=8`): the client exits 143 with no output, and the session is `outcome: "interrupted"`
  and not active within about 0.2 s. A SIGTERM of the client cancels the work. A SIGKILL does not.

So the T3 states map as: `running` = listed in active; `idle` = not listed, with `outcome` `succeeded`;
`interrupted` = `outcome: "interrupted"`; a hang cannot be told from a slow step; and after a plain restart a session
is neither active nor ended (S6).

## HX-R3-succession (primitives, open item 3)

Run, all by API with no plugin: create the predecessor with `metadata {track, role: "orchestrator",
generation: 1}`, then `POST /api/session/<id>/prompt {text}` and wait for `succeeded`. Create the successor with
`metadata {track, role, generation: 2, predecessor: <id>}` and prompt it, with `/api/event` read first. Its first
`session.step.ended` (`data.sessionID` = successor, `durable.seq`) arrives. Then `PATCH /api/session/<pred>
{archived: true}`.
- `POST /api/session` accepts a launcher-chosen `id` (`ses_lw` + 24 hex) and an opaque `metadata`. Both come back
  unchanged on create, get and list.
- `prompt` answers 200 with the inbox item (`type: "user"`, `delivery: "steer"`).
- The archive answers 204 and sets `time.archived`. `outcome` and `metadata` stay as they were.
- `GET /api/session?parentID=null&archived=false` then lists the successor only (with a `cursor`).
  `archived=true` lists the predecessor.

## HX-K5-wake-succession (open item 3)

Run: `POST /api/session/<id>/synthetic {id: "msg_lw" + 24 hex, text, delivery: "steer"}`.
- (a) To an idle live session: 200 with the item (`type: "synthetic"`). It starts exactly one agent call, which
  carries the text, and the session ends `succeeded` again.
- (b) The same id to the same session again: **200** (the same item, a new `time.created`), and **no second call**.
- (c) The same id to another session: **409**, `{"_tag":"ConflictError","message":"Synthetic input ID conflicts with
  an existing durable record: <id>"}`. No call is made.
- (d) A new id to an archived session: 200. It **starts one agent call** and the session ends `succeeded`, but it
  **stays archived** (`time.archived` unchanged, still missing from the `archived=false` listing).

So a wake that reaches the predecessor after the handoff is not refused. It runs the archived predecessor's agent
unseen, which is why K3 never sends to an archived session. A retry with the same id never doubles a turn, and on a
changed target it gets a 409.

## Measuring on a live machine

A v1 opencode in use on the same machine checkpoints its database every few seconds, so the database's mtime moves
during a case even though `tests/harness/run.sh` mounts the v1 files read-only. A case that lasts longer than that
interval can then end on a red v1 sentinel while every observation above holds. The sentinel is left as it is (spec
H2). The battery is green only on a machine where the v1 opencode is idle.
