# What opencode 2.4.2 does: measured by the harness (issue #181)

Measured by `MeasureCases.cs` (and, for issue #186, `LimitCases.cs` and `UsageLimitCases.cs`; for #183 and #185,
`FillCases.cs` and `NoUsageCases.cs`, which also run 1.19.6) with the 2.4.2 binary in a guarded temp home against the in-process stub model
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

## HX-M6-model-limits (open item 6, issue #186)

Run (`LimitCases.cs`): the machine's provider blocks reproduced without keys, every `baseURL` at the stub: the
built-in `zai-coding-plan` (`options.baseURL`, models `glm-5.3` and `glm-5.3-flash` with `name` and `headers`) and
`minimax-coding-plan` (`options.baseURL` only), and the custom `bailian-cli` (`npm: "@ai-sdk/openai-compatible"`,
models `glm-5.2` and `deepseek-v4-pro` with `name` only). No `limit` anywhere, `OPENCODE_DISABLE_MODELS_FETCH` set
(the harness default). Then `GET /api/model?location[directory]=<work>` is read until it settles.
- The catalog fills in stages: right after the start the answer is `{data: []}`, then the `opencode` models alone,
  and about 2 s later every configured provider (plus `ollama`). A reader that takes the first 200 sees no model.
- **(a) As configured:** `glm-5.3` and `glm-5.3-flash` report `limit: {context: 1000000, output: 131072}`, no
  `input`. These come from a models snapshot bundled in the binary (package
  `@opencode/ai/providers/zai-coding-plan/chat`, a release time, costs), not from the config, the network or a
  cache file. `minimax-coding-plan/MiniMax-M3` is **not listed**: the provider is, but its bundled models do not
  include `MiniMax-M3` and the config names no models for it.
- The same with a placeholder `options.apiKey` reports the same values. Without any key a run on
  `zai-coding-plan/glm-5.3` fails before a model call: `error: {type: "provider.auth", message: "ZAI_API_KEY is not
  set"}`, exit 1, `outcome: "failed"`. With the placeholder it reaches the stub as model `glm-5.3`.
- **(b) With a `limit` block per model:** the config wins, field by field: `glm-5.3` `{context: 222222, input:
  200000, output: 22222}`, `glm-5.3-flash` `{context: 233333, output: 23333}` (no `input` when the config has none),
  and `MiniMax-M3`, once the config names it, `{context: 111111, output: 11111}`.
- **(c) The custom provider without `limit`:** both models report `{context: 200000, output: 32000}`. This is a
  default, not 0 and not absent: a reader cannot tell it from a configured limit.
- **(d) A seeded `$XDG_CACHE_HOME/opencode/models.json`** (models.dev shape, other limits and names) is not read: the
  values are those of (a) and the file is left unchanged. No run writes a `models.json`; the cache folder gets only
  `bin/`. The network fetch was not enabled.
- Control: the harness's own stub config (`limit: {context: 200000, output: 8192}`) reports exactly that.

Consequence for C1/C5: the GLM limits on 2.4.2 come from the bundled snapshot unless the config gives `limit`;
`MiniMax-M3` has no limit at all (C5 refuses it unless the config names it with a `limit` or `context-line.json`
has a `window`); a custom provider's model always reports 200000/32000, so a missing limit there is not visible as 0.

## HX-M6-usage-limit (open item 6, issue #186)

Run (`UsageLimitCases.cs`): the stub model fails the calls of one session (markers `FAIL_STATUS`, `FAIL_BODY`,
`FAIL_TIMES`, `RETRY_AFTER`) while `GET /api/event` is read; the session runs through `run --server -s <id> --format
json`.
- **z.ai's usage limit** (429, `{"error":{"code":"1308","message":"Usage limit reached for 5 hour. Your limit will
  reset at <time>"}}`, every call): **no retry**. One agent call, then `session.step.failed` and
  `session.execution.failed`, both with `data.error = {type: "provider.quota", message: <the provider's message>,
  status: 429, response: {body: <the raw body>}}`. The client prints `step_start` and one `error` line with the same
  `error` object and exits 1. `outcome: "failed"`. No `session.retry.*` event, no `retry` line.
- **Any other 429** (no body code, or code 1308 with another message, so the message decides, not the code) is
  `provider.rate-limit` and is **retried**: each failed call gives a `session.retry.scheduled` (`data.{attempt,
  at, assistantMessageID, error}`, attempt 2, 3, ...) and a `retry` line (`attempt`, `nextRetryAt`, `messageID`,
  `error`); the step is started again under the same assistant message; no step fails. After the failures stop the
  session ends `succeeded`, client exit 0.
- The delay is a backoff of about 2 s, then 4 s, then about 10 s for every later attempt (seen: 1.6-2.3, 3.5-4.8,
  8.6-11.1 s). `Retry-After` is reported as `error.retryAfterMs`; a shorter one (1 s) does not shorten the backoff, a
  longer one (20 s) is waited out exactly. Without the header the field is absent.
- **A 429 on every call** is retried **without end**: after 45 s the session is still `running` with no outcome
  (6 agent calls). An interrupt then ends it `outcome: "interrupted"` with `session.execution.interrupted`
  (`reason: "user"`) and no failed step; the client prints `error: {type: "aborted"}` and exits 1.
- The side call (the title request) fails once in every scenario and is never retried.

## HX-C1-fill-cached and HX-C5-unknown-limit (context fill, issue #183)

Run (`FillCases.cs`): the launcher's own parsers read what the binaries print, the stub reporting `PROMPT_TOKENS=30000
CACHED=20000` for two prompts.
- **2.4.2:** each `session.step.ended` has `data.tokens = {input: 10000, output: 5, reasoning: 0, cache: {read: 20000,
  write: 0}}`: `input` is the prompt without the cached part, so the step's five fields add up to 30005 (prompt +
  completion). `GET /api/model` gives the stub model `limit {context: 200000, output: 8192}`: fill 30005/200000. The
  session's own `tokens` is cumulative and counts **three** calls for two prompts (the title request too):
  `{input: 30000, output: 15, cache.read: 60000}`, so it is 90015 and not the context.
- **1.19.6:** each `run --format json` `step_finish` has the same five fields (`part.tokens`, with an extra `total`);
  the second run continues the first's session (`--continue`). The limit is the config's `limit` of the model entry.
- **C5:** with `minimax-coding-plan` configured at the stub and no `models` block, `GET /api/model` lists the provider
  but not `MiniMax-M3`: unknown (never 0), so `ContextFill.Compute` is the error `no context limit for
  minimax-coding-plan/MiniMax-M3`. With a `limit {context: 111111}` for it in the config the server lists it with that.

Consequence: a usage limit shows as `session.execution.failed` with `error.type: "provider.quota"` (the event to
read, together with `outcome: "failed"`); a rate limit shows only as `session.retry.scheduled` while the session
stays `running`, and does not end by itself.

## HX-C6-no-usage (the no-usage rule, issue #185)

Run (`NoUsageCases.cs`): one session, three prompts. The first, `NO_USAGE TOOL_STEPS=2 USE_TOOL=<shell or bash>`, is
one turn of three steps (two tool steps and the answer), and the stub sends no `usage` in any of its answers. The
second, `PROMPT_TOKENS=300`, reports usage. The third, `NO_USAGE`, is one step without usage again. On 2.4.2 the
prompts go through `POST /api/session/<id>/prompt` (the shell tool allowed) and the steps are the
`session.step.ended` events. On 1.19.6 they are three `run --format json` runs (`--continue`) and the steps are the
`step_finish` lines.
- **Both versions:** a step whose answer had no usage **still carries its tokens, all zero**. 2.4.2 sends
  `data.tokens = {input: 0, output: 0, reasoning: 0, cache: {read: 0, write: 0}}` and `cost: 0`. 1.19.6 sends
  `part.tokens = {input: 0, output: 0, reasoning: 0, cache: {write: 0, read: 0}}` and `cost: 0`, without the
  `total` key that a step with usage has (`{total: 305, input: 300, output: 5, ...}`). Neither version leaves
  `tokens` out, so C6's "no tokens" form is not what these versions emit; the all-zero form is.
- The turn still ends normally: 2.4.2 `outcome: "succeeded"`, with the session's cumulative `tokens` all zero after it;
  1.19.6 exit 0. The finish reasons are `tool-calls`, `tool-calls`, `stop`.
- Fed through the launcher's parsers (`StepTokens`, `FillGauge`, and on 1.19.6 `OpencodeRuntime.Parse`), the streak
  after each of the five steps is 1, 2, 3, 0, 1. `Meter.StopForNoUsage` fires after the third step and after no
  other, and `no_usage_steps_max` is 3.

Consequence for C6: on these versions a no-usage step reaches the launcher as a usage line with all-zero tokens, so
the stop comes from the usage branch of the stream handler (after the cap check), not from the "no tokens" branch.

The four HX-M7 cases (phase 3, P3-00) are in `SessionConfigCases.cs`, with helpers in `M7Probe.cs` and probe
plugins in `fixtures/2.4.2/plugins/`. Unlike the sections above, they do **not** assert their findings. They assert
only that the server started and the calls answered, so a later version that behaves differently stays green;
re-read its `measure/HX_M7_*.txt` when the pinned version changes. All four ran on 2.4.2 under `tests/harness/run.sh`
(bwrap) on 2026-11-30 and passed.

## HX-M7-session-config (plan G1, A1, A8; W2's mid-run PATCH)

Run: `GET /openapi.json`, recorded once as `fixtures/2.4.2/openapi.json`. The global config allows the shell
(`permissions: [{action: shell, resource: "*", effect: allow}]`). Then five runs, each with a shell call from the
stub: (a) on a session created with `permissions: [{shell, "*", deny}]`; (b) after a `PATCH` with that array, before
any prompt; (c) after a `PATCH` sent while the first model call of a two-tool-step turn is held (`SLOW=4
TOOL_STEPS=2`); (d) through `run --server <url> -s <existing id> --agent plan -m stub/stub-model`; (e) through a
`run --server` client whose `OPENCODE_CONFIG_CONTENT` denies the shell.
- The create body takes `id`, `parentID`, `title`, `agent`, `model`, `location`, `metadata` and `permissions`
  (`Permission.Ruleset`, "applied on top of the agent's rules; child sessions inherit the parent's rules"). `PATCH`
  takes `title`, `metadata`, `permissions` and `archived`. Agent and model change through `POST
  /api/session/<id>/agent` and `/model`. Neither create nor PATCH has an instructions or system field.
  Instructions are a separate route (`/api/experimental/session/<id>/instructions/entries`).
- (a) and (b): `GET` shows the session's `permissions` array. The shell call ends `session.tool.failed`
  `{type: "tool.execution", message: "No tool named \"shell\" is currently available..."}`. The tool is removed
  from the session's tool list, and its file is not written.
- (c): the PATCH answers 204 while the step is held. The first shell call, already chosen in that step, fails
  `{type: "permission.rejected", message: "Permission denied: shell"}`. The second, in the next step, fails "No
  tool named shell". The file is not written, and the turn ends `outcome: "succeeded"`.
- (d): the client's lines carry only the given session id. Root and all-session counts stay 4 → 4. The messages
  show `agent-switched` (`plan`) and `model-switched` before the user message, and the session keeps `agent:
  "plan"` and `model`. `--agent` takes the agent's **id** (`plan`, `build`), not its name: the first run passed
  `Build` and the client exited 1 with `Agent not found: "Build"`. The session was left `outcome: "failed"`, with
  the agent-switched message already written.
- (e): the tool **ran** (`session.tool.success`, file written). A `run --server` client's
  `OPENCODE_CONFIG_CONTENT` does not reach the server.

Consequence: the per-session floor is `permissions` on create, and it holds as strongly as a global deny: the tool
is not even offered. A PATCH changes the floor of a running session from its next tool call on. The client's config
is ignored under `--server`, so nothing per-run may ride on it.

## HX-M7-tool-env (plan G2)

Run: one shell call prompted through the API and one through a `run --server` client. Each writes `env`, `pwd`
and its `/proc` parent chain to files in the work folder. The openapi properties named like `env` are listed.
- Both calls see the same environment: `HOME` = the server's home (the temp home); `XDG_DATA/STATE/CONFIG/CACHE_HOME`
  under it; `TMPDIR` the server's; `PATH=/usr/local/bin:/usr/bin:/bin`; no `SHELL`, `USER` or `XDG_RUNTIME_DIR`.
  Added by opencode: `OPENCODE=1`, `OPENCODE_SESSION_ID`, `OPENCODE_TERMINAL`, `AGENT`, `AI_AGENT`, `TERM`.
  **`OPENCODE_PASSWORD` is present and equal to the server's password** (the value is not written).
- The cwd is the session's `location.directory`. The chain is `bash` → `opencode-pty` → the server, in both calls.
  The client's call runs under the server's same `opencode-pty`, never under the client.
- No config or API field sets a tool shell's environment. `env` appears only on `POST /api/pty`, LSP servers,
  formatters, local MCP servers (`environment`) and providers.

Consequence: a tool shell inherits the server process's environment, and the API cannot change that per session.
Removing `OPENCODE_PASSWORD` from tool shells means the server must not hold it in its environment, or a plugin
must rewrite the command (see HX-M7-plugin-api).

## HX-M7-plugin-api (plan A2, G17)

Run: a text scan of the binary around the hook names. Two probe plugins are listed in `plugins` by absolute path,
each exporting `{ id, setup }`, with `plugin.use` allowed. `GET /api/plugin` is read after start and at the end. The
probes are supposed to log to `$HOME/m7-plugin.log`. Then (a) an allowed shell call, (b) a call holding `M7_REFUSE`
for the probe's `execute.before` to refuse, and (c) a turn for the session probe. Last, (d) three servers with
`compaction.buffer` set to 150000 (60000 prompt tokens), `"50%"` and `"30%"` (120000 prompt tokens each), all
against a 200000 window.
- **The probe plugins did not load.** `/api/plugin` lists 102 plugins, all `source: builtin`, with no entry,
  active or failed, for either path. The log file is never created (not even the module's top-level line), and
  (b)'s shell call succeeds. Earlier runs got the same result with a `file://` entry and with a function as the
  default export. Why the config's `plugins` entries are not loaded is not known.
- The binary scan shows what 2.4.2 expects. Config `plugins` (or the legacy `plugin`) holds strings or `{package,
  options}`. An absolute path is `{type: "local", path}`; anything else, `file://` included, is a package to
  install. A `plugin.use` deny blocks an entry. The module's default export must be `{id, effect}` or `{id, setup}`
  ("Plugin must export a default definition with an id and an effect or setup function").
- Hook names from the built-in plugins' code: `tool.hook("execute.before")` (it may rewrite `tool` and `input`) and
  `tool.hook("execute.after")`; `session.hook("context" | "compaction" | "generate")`; `permission.hook("evaluate")`
  (it may set `effect: "deny"` and a message); `tool.transform` / `mcp.transform` / `skill.transform` (remove
  entries); and `session.synthetic`, `session.prompt`, `session.get`, `session.update`. **There is no `shell.env`**
  (0 occurrences) and no `PluginInput` or `definePlugin`. `event.subscribe` appears only as the client SDK's
  `/api/event` call.
- (d) `compaction.buffer` is an integer (**tokens**) or a `"N%"` string (**percent of the context window**).
  `Config.InfoEncoded` in the openapi has no other form. A first run's `0.5` started the server without an error
  and did not compact at 120000. With 150000 and
  60000 used, compaction starts after the first turn (`session.compaction.started`, reason `auto`). With `"50%"`
  and 120000 used, it starts. With `"30%"` and 120000 used, it does not. Compaction then fails against the stub
  ("summary did not match the required template"), which is a property of the stub's answer.

Consequence: hook names and the module shape are known from the binary, but no external plugin has run yet. A
guard (P2), a reload plugin (R) or an env scrub still has to be shown to load before a slice builds on one. R5's
buffer can be written as a percent directly.

## HX-M7-attach (plan G7, A4)

Run: `opencode attach --help` and `opencode run --help`. The TUI is not started: it needs a terminal.
- 2.4.2 has **no `attach` subcommand**: `attach --help` prints the top-level help. The top-level command
  (`opencode [directory]`, the TUI) takes `--server <url>` and `--session, -s <id>` ("Session ID to continue, or to
  create if it does not exist"), plus `--standalone`, `--continue`, `--prompt` and `--auto`.
- `run` takes `--session, -s`, `--fork`, `--agent`, `--model, -m` (`provider/model#variant`), `--format json`,
  `--title`, `--archived`, `--auto` and `--server`.

Consequence: an operator opens a given session as `opencode --server <url> -s <id>` (from the help; not opened in a
case). A mistyped id creates a new session instead of failing, so the launcher prints the id it confirmed.

## Measuring on a live machine

A v1 opencode in use on the same machine checkpoints its database every few seconds, so the database's mtime moves
during a case even though `tests/harness/run.sh` mounts the v1 files read-only. A case that lasts longer than that
interval can then end on a red v1 sentinel while every observation above holds. The sentinel is left as it is (spec
H2). The battery is green only on a machine where the v1 opencode is idle.
