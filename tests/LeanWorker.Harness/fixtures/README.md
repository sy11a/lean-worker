# Contract fixtures (spec H3, L2)

`HX_H3_contractAsync` records the shapes the launcher and the plugins read from the real opencode binary of
each version against the stub model, and compares them field by field (names, nesting, JSON types; never
values) with the files here. The runs per version: `hi` (2.4.2: `SLOW=3 hi`, so `GET /api/session/active`
is read while busy), `USE_TOOL=shell:{"command":"echo hi"}`, `PROMPT_TOKENS=30000 CACHED=20000 hi`, and a
shell call the floor denies (`echo denied`). 2.4.2 adds a shell call whose rule says `ask` (`echo asked`;
the `run` client rejects it), a 429 the stub sends once with `Retry-After: 1`
(`FAIL_STATUS=429 RETRY_AFTER=1 FAIL_TIMES=1`), a 429 with z.ai's usage-limit body on every call
(`FAIL_BODY=`, issue #186), and a `HANG` run interrupted with `POST /api/session/<id>/interrupt`. On 1.19.6
the tool is `bash` with a `description`, and the floor is the v1 `permission` object; on 2.4.2 it is the
ordered `permissions` array (`{action, resource, effect}`, `Permission.Rule` of `/openapi.json`).

| file | what | versions |
|---|---|---|
| `<version>/run-lines.json` | every `run --format json` line type and its shape | 1.19.6, 2.4.2 |
| `<version>/events.json` | every `session.*` and `permission.*` type of `GET /api/event` during the runs | 2.4.2 |
| `<version>/api.json` | `GET /api/info`, `/api/session/<id>`, `/api/session/active` (busy, idle), `/api/model?location[directory]=` | 2.4.2 |

Shape format (`JsonShape.cs`): a leaf is `"string"`, `"number"`, `"boolean"` or `"null"` (several joined by
`|`); an array holds the merged shape of its items (`[]` when empty); `{"$union": [...]}` is a field of mixed
kinds; map keys that are ids or paths are `<id>` / `<path>`. A line or event type not in the fixture fails as
`unknown run line type <name>` / `unknown event type <name>`; a fixture type not seen fails too.

A missing fixture file is written by the case, which then fails: review the new file, commit it, run again.
When a file differs, the case writes this run's shape to `bin/.../contract-actual/<version>/` (and the raw
values to `raw.tsv` there, for reading the difference); copy a shape into the fixture only after review: the
raw file holds ids and paths of the machine and is never committed.

## Observed types (recorded 2026-11-29)

- **1.19.6 `run --format json` lines:** `step_start`, `text`, `tool_use`, `step_finish`. No `error` line was
  seen. `step_finish.part.tokens` has `total` beside `input`, `output`, `reasoning`, `cache.{read,write}`.
  A refused call is a `tool_use` with `state.status` and `state.error` ("The user has specified a rule which
  prevents you from using this specific tool call...").
- **2.4.2 `run --format json` lines:** `step_start`, `text`, `tool_use`, `step_finish`, `error` (on the
  interrupt `error: {type: "aborted", message}`; on the usage limit `error: {type: "provider.quota", message,
  status, response.body}`), `retry` (`attempt`, `nextRetryAt`, `messageID`, `error: {type:
  "provider.rate-limit", message, status, response.body, retryAfterMs}`; recorded 2026-11-29, #186).
- **2.4.2 events of the list:** all seen; `session.execution.failed` (`data.error`, the same object as the
  `error` line) since the usage-limit run (#186).
- **2.4.2 other session events seen:** `session.retry.scheduled` (`data.{assistantMessageID, attempt, at,
  error}`; #186), `session.instructions.updated`, `session.renamed`,
  `session.step.first-token`, `session.step.streamed`, `session.step.failed`, `session.text.started`,
  `session.text.delta`, `session.text.ended`, `session.tool.input.started`, `session.tool.input.ended`,
  `session.tool.called`, `session.tool.progress`, `session.tool.success`.

## Differences from the spec's names (section 4 C1, 8 P5, 9 L1-L4)

- C1: the step's numbers are `session.step.ended` `data.tokens.{input, output, reasoning, cache.read,
  cache.write}` and `data.cost`, as named. `GET /api/model` answers `{data: [...], location}`, and the limit is
  `data[].limit.{context, input, output}`. No field says the session is the root: no `parentID` was seen in
  `session.created` or `GET /api/session/<id>` (these runs made no child session).
- L1: `GET /api/session/<id>` wraps the session in `data` (`data.{id, projectID, cost, tokens, time, location,
  outcome, title}`); `GET /api/session/active` is `{data: {<sessionID>: {type}}}` and `{data: {}}` when idle.
- L2: the 2.4.2 `tool_use` line has `part.partID` and no `part.callID` (1.19.6 has `callID`, which
  `OpencodeRuntime` reads for the tool's end). `run` exits 0 after a denied and after a rejected call.
- L3: `durable.{aggregateID, seq, version}` is on most events but not on `session.text.delta`,
  `session.tool.progress`, `session.usage.updated`, `permission.asked` or `permission.replied`.
  `session.execution.*` and `session.usage.updated` have no top-level `location`.
- L4: `POST /api/session/<id>/interrupt` answers `{interrupted: true}`, not wrapped in `data`; the run then
  sends `session.step.failed` (`data.error.type: "aborted"`), then `session.execution.interrupted` with
  `data.reason` ("user").
- P5: `session.tool.failed` carries the refusal as `data.error.{type, message}` (`type:
  "permission.rejected"`, `message: "Permission denied: shell"` for a `deny` rule). A rejected `ask` makes
  `permission.asked` (`data.{id, action, resources[], save[], source.{type, messageID, id}}`),
  `permission.replied` (`data.{requestID, reply: "reject"}`) **and** a `session.tool.failed` with the same
  `type` and another message ("This non-interactive run cannot ask the user for permission..."): counting
  both paths counts one refusal twice unless they are joined by the tool call id (`data.id` of
  `tool.failed` = `source.id` of `permission.asked`). The spec's "permission and resource" are `action` and
  `resources` (an array).
