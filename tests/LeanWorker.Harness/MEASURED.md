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
  `x-opencode-directory` says. Plain `serve` files it under its own working directory, which here is the same as
  the header's. HX-M7-plugin-load later showed that 2.4.2 ignores the header (and a `location[directory]` query) in
  both modes. Only the create body's `location: {directory}` puts a session, and its tool shells, elsewhere.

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

**Through the real launcher (HX-C6-no-usage-launch, #215):** `NoUsageLaunchCases.cs` runs `Launcher.RunAsync` in
process (`V1LaunchRig`) with `--opencode v1 --tools Read` against 1.19.6 and the task `NO_USAGE TOOL_STEPS=3 SLOW=2
USE_TOOL=read:{"filePath": <a file in the work folder>}` (the `read` tool is what the launcher's deny-by-default
permissions allow for `Read`; `SLOW=2` keeps the answer step at the stub when the stop comes). Run 2026-12-05: three
`step_finish` lines with all-zero tokens, then the stop: `status: no-usage`, worker `exit_code` 137, launcher exit 1,
`no_usage_steps_max` 3, the evidence line `- no-usage: 3 steps in a row without token numbers`, cost $0. The run took
1m31s to 2m33s across runs for about 8 s of stub time.

**Where that time went (#347, 2026-12-07 and 2026-12-08):** 1.19.6 installs `@opencode-ai/plugin` from the npm registry
into its config folder, which the launcher makes anew for every run, and it makes no model call until that install
ends. The long part is **npm's audit** inside the install, computed on the CPU: not the download.

| Launch (2026-12-08) | Wall |
|---|---|
| empty `~/.npm` (four launches) | 97.4 s, 104.9 s, 110.8 s (through a logging registry), 122.5 s |
| empty `~/.npm`, `audit=false` in `.npmrc` (two) | 13.7 s, 19.5 s |
| second launch in the same HOME, new config folder (one) | 12.3 s |
| `offline=true` in `.npmrc`, the rig as built (one) | 9.9 s |

Phases of the 97.4 s launch and of the 9.9 s one, from opencode's log, the run's `stream.jsonl` (step timestamps) and
the clock around `Launcher.RunAsync`:

| Phase (from, to) | empty `~/.npm` | offline |
|---|---|---|
| launch call to `creating instance` | 1.24 s | 1.41 s |
| config load (to the last `loading path=`) | 0.04 s | 0.04 s |
| dependency install and audit (to `all LSPs are disabled`) | 88.36 s | 0.27 s |
| to the first `message=stream` (first model call) | 0.97 s | 1.25 s |
| stub exchange (to the last `step_finish`) | 6.44 s | 6.56 s |
| teardown (to the launcher's return) | 0.37 s | 0.34 s |

`run` listened on no TCP port (no listening socket in 500 ms samples), so there is no server-listen phase. In the
122.5 s launch the process used about 110 s of CPU while it waited. Through the logging registry, the one
`POST /-/npm/v1/security/advisories/bulk` answered in 0.2 s, the packuments it led to (12 MB for `@opencode-ai/plugin`,
10 MB for `@opencode-ai/sdk`) were in by 4 s later, and then no request came for over 80 s. npm keeps the audit's
results in `~/.npm/_cacache` (keys `security-advisory:*`), which is read as the reason the second launch is fast.

So a real v1 launch on a machine whose `~/.npm` has no such results pays this once, although the config folder is new
every time (#392). Not measured: the operator's own HOME, and how long the kept results stay good once the packages
or the advisories change.

`V1LaunchRig` writes `offline=true` by design: the launcher's plugin is self-contained (it imports only node's own
modules), so it loads without the package (HX-C6-no-usage-launch asserts that its tool hook wrote `hook.log`). No case
takes the install path: its time is npm's and the registry's, and it needs the network.

## HX-392-v1-first-launch (#392, the launch tax as built — the rig's offline trick lifted)

Run (`FirstLaunchCases.cs`, 2026-12-22, through `tests/harness/run.sh`, two green runs): the rig as built, with the
`offline=true` line of `~/.npmrc` deleted (launches A, A') or replaced by `loglevel=verbose` (launch C, C') — a fresh
home, the real registry, the launcher's per-run config folder made new for every launch. Behaviour-only asserts (the
runs end ok, the stub is called); every number below is recorded, none asserted. Launch B is the SECOND launch in the
SAME home (new config folder, `~/.npm` warm) — the once-per-home question. A separate launcher-driven probe (scratch
home, `strace -f` on the pinned binary, a local stub model; `/tmp/opencode/hx-392/`) named the waiter.

| Launch | Whole run | First model call (stub arrival) | First step_start |
|---|---|---|---|
| A, fresh home, no `.npmrc` (run 1) | 72.0 s | 71.4 s | 71.7 s |
| A', the same posture (run 2, stability) | ~72 s | 71.8 s | 72.1 s |
| C, fresh home, `loglevel=verbose` (run 1) | 77.3 s | 76.7 s | 76.9 s |
| C', the same posture (run 2) | 75.4 s | 74.8 s | — |
| B, second launch in the SAME home | 5.0 s | 4.5 s | 4.7 s |
| the rig as built (`offline=true`), for scale | 9.1–9.3 s | — | — |
| #347's as-built launches, 2026-12-08 | 97.4–122.5 s | — | — |

So the tax today is ~67–72 s on top of a ~5 s launch, all of it BEFORE the first model call (the stub arrival is
0.3–0.6 s ahead of the first step, and both sit at the end of the run). Smaller than #347's 107–110 s, same shape;
the registry's payload and the machine's network state move the number (the `~/.npm` cache filled to 121 MB in the
probe, ~22 MB of packuments in #347's).

**The named waiter.** In the probe the worker's own log (`$XDG_DATA_HOME/opencode/log/opencode.log`) is silent from
the last `loading path=` (01:06:16.518Z) to `all LSPs are disabled` (01:07:38.879Z) — the 82.4 s install phase, no
line in between. strace names what filled it: registry DNS + 15 connects to registry.npmjs.org:443 (Cloudflare) all
in the first ~5 s, `node_modules` (63 MB), `package.json` and **`package-lock.json`** written by second ~7
(`package-lock.json` and the npm-format `~/.npm/_cacache` say an npm-compatible installer; NO npm/node child is ever
exec'd — the install runs inside the 1.19.6 binary), `~/.npm/_cacache` filled to 121 MB, network then CLOSED — and
for the next ~75 s the process does nothing but spin on `/proc/self/statm` at ~500–1200 reads/second (open+read+
fstat+close, ~97k `futex` in the window, ZERO `recvfrom`/`sendto`/`connect` and ZERO non-statm `openat` between
02:06:23 and 02:07:35), until real file I/O resumes at ~02:07:36 and the phase ends at :38.8. So the waiter is NOT
the download and NOT an audit HTTP wait: the network part is over in the first seconds, and the ~75 s is a local,
in-process post-install spin whose only visible activity is memory self-polling — #347's "npm's audit computing on
the CPU" refined: the CPU burn is real, it is a statm-polling loop, and the audit's registry request is long done.
Which internal routine spins (and whether a registry answer could end it sooner) is not visible from syscalls; the
binary's own log does not say.

**Once-per-home: YES.** The second launch in the same home, with a brand-new per-run config folder, is 5.0 s (first
model call 4.5 s) — as fast as `offline=true`. The warm `~/.npm` makes the fresh install instant; the tax is paid
once per HOME, not per run. A production home is long-lived (the config folder is per-run, the HOME is not), so the
production cost is the first launch of a fresh home only — ~nil amortized.

**Verdict: accept-and-document (the once-per-home branch).** No pre-seed option is proposed: the launcher already
pays the tax once per home and a seed would add surface for a one-time ~70 s saving. The rig keeps its
`offline=true` (#347's reason stands: no case takes the install path). Residual: the v1 launch of a CI-style fresh
home pays ~70 s each — if that ever matters, the lever is the HOME's `~/.npm`, not the launcher. Evidence: the
measure files (`HX_392_first_launch_fresh_homeAsync.txt`, `HX_392_first_launch_verbose_npmAsync.txt`), the probe
tree `/tmp/opencode/hx-392/` (`evidence/opencode-log-probe.txt`, `evidence/probe-sample.log`, `probe.sh`), run
logs `/tmp/opencode/hx-392/run1.log`, `run2.log` (2/2 green each).

The five HX-M7 cases (phase 3, P3-00) are in `SessionConfigCases.cs` and `PluginLoadCases.cs`, with helpers in
`M7Probe.cs` and probe plugins in `fixtures/2.4.2/plugins/`. Unlike the sections above, they do **not** assert their
findings. They assert only that the server started and the calls answered, so a later version that behaves
differently stays green; re-read its `measure/HX_M7_*.txt` when the pinned version changes. All five ran on 2.4.2
under `tests/harness/run.sh` (bwrap) on 2026-11-30 and passed.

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
must rewrite the command. HX-M7-plugin-load (G2 below) measured both routes, and both work.

## HX-M7-plugin-api (plan A2, G17)

Run: the two probe plugins (`fixtures/2.4.2/plugins/`, `export default {id, setup}`) are copied into the global
plugins folder `$XDG_CONFIG_HOME/opencode/plugins/`, the route HX-M7-plugin-load found. `plugin.use` is allowed.
The case waits until `GET /api/plugin` lists both probes. They log to `$HOME/m7-plugin.log`. Then shell calls:
(a) an allowed one; (b) one holding `M7_REFUSE`, for which the probe's `execute.before` throws; (b2) one holding
`M7_REWRITE_FROM`, which `execute.before` rewrites to `M7_REWRITE_TO`; (b3) one holding `M7_ENVTRY`, whose input
`execute.before` gives an `env` field; (b4) one holding `M7_PDENY`, for which `permission.hook("evaluate")` sets
`effect: "deny"`. Next, (c) a turn for the session probe, which then calls `session.synthetic`, `session.create`
plus `session.prompt`, `session.update` with metadata, and every `ctx.rpc` function. Last, (d) three servers with
`compaction.buffer` set to 150000 (60000 prompt tokens), `"50%"` and `"30%"` (120000 prompt tokens each), all
against a 200000 window.
- **Both probes load:** `/api/plugin` lists them `{source: {type: "local", path}, features: {server: true}, state:
  {status: "active"}}`, and the module's top-level line and `setup` both log. `setup(ctx)` gets `app`, `location`,
  `options`, `agent`, `aisdk`, `command`, `credential`, `event`, `experimental`, `generate`, `model`, `provider`,
  `integration`, `mcp`, `permission`, `plugin`, `reference`, `rpc`, `skill`, `storage`, `tool`, `vcs`,
  `websearch`, `worktree`, `session` and `shell`.
- Registration: `tool.hook` accepts only `execute.before` and `execute.after`; any other name throws (`ee[s] is not
  a function`). `aisdk.hook`, `permission.hook`, `session.hook` and `shell.hook` accept any name and return
  `{dispose}`, so acceptance proves nothing. Only these fired: `tool.hook("execute.before"/"execute.after")`,
  `session.hook("context")` (before every agent model call), `session.hook("compaction")` (before each
  compaction model call) and `permission.hook("evaluate")`. No env-like name (`env`, `shell.env`, on any member)
  fired for a shell call.
- (a) `execute.before` gets `{tool, info, codemode, sessionID, agent, messageID, id, input: {command}}`.
  `permission.hook("evaluate")` gets `{sessionID, agent, action: "shell", resources: [one per command], source,
  effect}`. `execute.after` adds `status` and `result`.
- (b) **A throw in `execute.before` refuses the call.** The file is not written. The event is
  `session.tool.failed {error: {type: "unknown", message: "M7 probe refuses this call"}, executed: false}`, the
  message part is `state: {status: "error", error: {…}}`, and the turn goes on to end `succeeded`.
- (b2) **`execute.before` can rewrite the command:** the file holds `M7_REWRITE_TO`. `permission.hook("evaluate")`
  and `execute.after` see the rewritten text, so the floor is evaluated on what runs. `session.tool.called` on
  `/api/event` still carries the model's original command.
- (b3) An `env` field added to the shell's `input` is accepted and ignored: `M7_PLUGIN_ENV` is absent from the
  tool's env, and `OPENCODE_PASSWORD` is still there. No hook sets a tool shell's environment.
- (b4) **`permission.hook("evaluate")` setting `effect: "deny"` refuses the call** with `session.tool.failed
  {type: "permission.rejected", message: <the hook's message>}`, the same type as a floor deny (P5).
- (c) `session.synthetic({sessionID, id, text, delivery: "steer"})` returns the synthetic message, and the stub
  sees `M7_SYNTHETIC` in the next agent call. `session.create({metadata})` returns the new session (a root
  session: `ses_…` id, metadata kept). `session.prompt({sessionID, text})` returns the user message, and the stub
  sees `M7_CHILD`. `session.update({sessionID, metadata})` replaces the metadata (`session.metadata.updated`
  event). There is no `patch`, `setMetadata` or `metadata` function. `ctx.session` also has `list`, `get`,
  `remove`, `switchAgent`, `switchModel`, `generate`, `command`, `compact`, `interrupt`, `move`, `wait`,
  `context` and `instructions`.
- `ctx.event.subscribe(x)` returns an **async iterable** (no `then`), whether `x` is a callback or `{}`. The
  callback is never called. Iterating yields every server event (`session.*`, `shell.*`, `plugin.updated`, …)
  as it happens.
- `ctx.rpc` is a function with one member, `register`. `register("m7ping", {…})` throws `Object.entries requires
  that input parameter not be null or undefined`, and no `rpc.*` event reached `/api/event`. How a plugin
  publishes its own event is still not known.
- (d) `session.hook("compaction")` gets the compaction model request: the same shape as `context` (`sessionID`,
  `model`, `system`, `messages`, `options`, `agent`, `tools`). Whether it can supply the summary itself, skipping
  the model call (R5), was not measured.
- (d) `compaction.buffer` is an integer (**tokens**) or a `"N%"` string (**percent of the context window**).
  `Config.InfoEncoded` in the openapi has no other form. A first run's `0.5` started the server without an error
  and did not compact at 120000. With 150000 and
  60000 used, compaction starts after the first turn (`session.compaction.started`, reason `auto`). With `"50%"`
  and 120000 used, it starts. With `"30%"` and 120000 used, it does not. Compaction then fails against the stub
  ("summary did not match the required template"), which is a property of the stub's answer.

Consequence: an outside plugin loads from a plugin folder or a package folder (HX-M7-plugin-load), and the hooks a
guard and a reload plugin need are measured. A refusal can come from `permission.hook("evaluate")` (reads as a
floor deny) or a throw in `execute.before` (reads as `unknown`). A shell command can be rewritten, but not its
environment. Events come from iterating `ctx.event.subscribe(…)`. R5's buffer can be written as a percent directly.

## HX-R1: when a steer and a step reach the reload plugin (P3-12)

Measured with `lean-worker-reload` loaded under 2.4.2 (`ReloadCases`, the stub reporting `PROMPT_TOKENS`).
- **A steer sent from inside `session.hook("context")` is not part of that call's request.** It reaches the next
  agent call. In `HX-R1-reload-line` (`harness-after-fix.log` of P3-12f), the 41 % session's crossing step is
  agent call 1. The check before call 2 sees it, blocks, and sends `session.synthetic({…, delivery: "steer"})`. Call 2's
  request carries no steer, and the tool call it makes (`echo r1-after`) is refused by `execute.before`. That refusal
  is a `role: tool` message with the plugin's prefix, not a steer. The steer is in call 3's request, once, as a
  `role: user` message.
- **`session.step.ended` can reach a plugin's subscriber after the next call's `context` hook has run.** In
  HX-R2-handoff-asked on `028af64`, where the plugin took the step from the event, the check before the call after the
  crossing step had no step yet. On the fix (`1ade18f`, which reads `GET /api/session/<id>/message` in the check),
  HX-R2 passes: `/message` already holds the finished step (`finish`, `tokens`) when that hook runs.
- **Measured since (P3-12f4), the P3-12 review's M2 asked both:** whether a steer queued by `session.synthetic` already
  shows, with its id, in `GET /api/session/<id>/message` before the call that carries it (the plugin skips a steer
  whose id its read finds); and what `ctx.session.synthetic` does with an id already sent to the same session while
  a turn runs. HX-K5 (b) measured only the HTTP route to an idle session (the same id: 200, no second call).
  HX-R2-steer-visible and HX-R2-steer-repeat (below) measure both.

## HX-R2-steer-visible (P3-12 review M2)

`ReloadCases.HX_R2_steer_visibleAsync`: a 41 % orchestrator step, the stub holding each call 3 s (`SLOW=3`); while
agent call 2 (the call after the crossing step) is held, `GET /api/session/<id>/message?order=asc&limit=200` is read
until it lists the steer's fixed id (`msg_lw` + 24 hex of SHA-256 of `<session id>\0line`) or call 3 arrives; since
the run below, it is read again once call 3 has started.
Run on `8cc4fc0` (P3-12f4, opencode 2.4.2), the case failing on its then assertion (listed while call 2 is held):
- **Listed before the next call:** no. 10 reads, 200 ms apart, from 3268 ms to 5094 ms after the prompt (call 2 had
  arrived at 3263 ms): each status 200, 2 messages, the steer's id not among them.
- **How the steer is listed:** not at all while queued. The 2 messages are the turn's own: the user prompt
  (`type user`) and the assistant message of call 1 (`type assistant`); neither has a `role` field.
- **Calls seen during the reads:** call 2 held throughout (2 calls when the reads began and when they ended). Call 3
  then carried the steer once, as a `role: user` message, after the `execute.before` refusal of call 2's tool call.
- **What follows:** a steer queued by `session.synthetic` is not in `/message` until delivered, so the plugin's
  read-based skip finds only a delivered steer; it is an optimisation. M2 rests on the `synthetic` id dedupe
  (HX-R2-steer-repeat). The case now asserts the steer listed once call 3 has started and pins "not listed while
  call 2 is held" (2.4.2), so a version that lists it earlier is noticed. The read after call 3 is not yet measured.

## HX-R2-steer-repeat (P3-12 review M2)

`ReloadCases.HX_R2_steer_repeatAsync`: `POST /api/session/<id>/synthetic` twice with the same input id and text, to
an idle worker session and to a worker session whose first agent call the stub holds 4 s (`SLOW=4`).
Run on `8cc4fc0` (P3-12f4, opencode 2.4.2), passed:
- **Idle session:** statuses 200, 200; 1 execution end; at most 1 delivery in one request; 1 request it started (the
  only request carrying the text).
- **During a turn:** the first call held through both posts; statuses 200, 200; 1 execution end; at most 1 delivery in
  one request; 1 request it continued (call 2 of the turn, the only request carrying the text).
- **What M2's resend relies on (at most one delivery):** holds, idle and in a turn: a repeated `synthetic` id is
  accepted (200) and delivered once, with one execution. The case now also asserts it across requests (the text in at
  most one agent request in total, one execution end per post pair).

## HX-M7-plugin-load (plan A2, V3, G2)

Run (`PluginLoadCases.cs`): a text scan of the binary around the loader, then `--help`, `serve --help` and `plugin
--help`. Every server gets `--print-logs --log-level debug`. Next, one server per way a local plugin could be given,
each with a one-line probe that logs `evaluated <tag>` when its module runs and `setup <tag>` when the server sets it
up. Each server's `/api/plugin` is read until it settles, along with its stderr and `opencode.log`. Then
`opencode plugin …` in the temp home; a hot-reload run (P3-12/13); and G2, below.

| Way | Loaded? | Server's reason |
|---|---|---|
| `plugins: ["/abs/probe.ts"]` (also `.js`, `.mjs`) | no | WARN `configured plugin path must be a directory` |
| `plugin: ["/abs/probe.js"]` (legacy key) | no | same warning (the key is read; the entry is a file) |
| `plugins: [{package: "/abs/probe.js"}]` | no | same |
| `plugins: ["file:///abs/probe.js"]` | no | same (the URL is turned into a path first) |
| `plugins: ["./m7rel/probe.js"]` | no | same; resolved against the config file's folder |
| `plugins: ["/abs/folder"]`, `package.json` with `main` (with or without `exports`) | **yes** | INFO `loading plugin` id=<folder> entrypoint=file://…/index.js |
| `$XDG_CONFIG_HOME/opencode/plugin/` and `…/plugins/`, a `.ts` and a `.js` file | **yes, both files** | INFO `loading plugin`, then a file watcher on each file |
| `<project>/.opencode/plugin/` and `…/plugins/` | **yes, both files** | same |
| `<project>/opencode.json` and `<project>/.opencode/opencode.json`, each `plugins: [file]` | no | both read; same warning for each |
| a file entry with `OPENCODE_FLAGS=all` and `experimental.all_flags` | no | same warning |
| `opencode plugin <path>` / `add` / `install` / `--global` | no | `add`: `Plugin target must be an npm registry package or Git package specifier`; the others are unknown subcommands. The config is unchanged. |

- The loader (`ConfigPluginSource.scan` in the binary) takes each plugin folder's files as entries. A config
  `plugins` entry is turned from `file://` into a path, and from `./`/`../` into a path relative to its config
  file. An absolute **file** entry is dropped with the warning above. A directory entry's entrypoint comes from its
  `package.json`, and it must lie inside the directory. A non-absolute entry is a package to install (npm or git).
  An entry starting with `-` removes a plugin by id (`*` and `prefix.*` patterns too).
- The previous run's probes never loaded because they were listed as files. No log line said so at the default log
  level; the WARN shows only with `--print-logs` (or in `$XDG_DATA_HOME/opencode/log/opencode.log`).
- `/api/plugin` answers `data: []` until the location's plugins are loaded, then the full list (102 built-in plus
  the outside ones). A failed outside plugin would be listed `state: {status: "failed", error, ref}`.
- `opencode plugin` has `list`, `add`, `check`, `update` and `remove`. `add` takes only npm or git specifiers and
  writes the global config's `plugins`, so it adds nothing for a local plugin.
- Hot reload, with a probe in `$XDG_CONFIG_HOME/opencode/plugins/` of a running server: (r1) rewriting the file
  re-evaluates it, and `/api/plugin` lists the new id within 6 s. (r2) A new file in the folder loads, and every
  plugin's `setup` runs again. (r3) `opencode reload --server <url>` prints `Configuration reloaded` and evaluates and
  sets up every plugin again. `reload` also has `--standalone`; without either flag it would reach for the
  background service, so the case runs it only with `--server`.
- Side finding, (l): a session created with `x-opencode-directory: <another folder>` still lands in the server's
  working directory.

Consequence for V3: a local plugin is a **folder** with a `package.json` (`main`), listed by absolute path, or a
`.ts`/`.js` file dropped in a plugin folder. The plugin folders take no config entry and are watched. Any file that
appears in `<v2 home>/.config/opencode/plugin(s)/` or in a project's `.opencode/plugin(s)/` runs inside the server,
including one in a repository a worker checks out. A pin on `plugins` entries alone does not cover them.

## G2: how `serve` takes its password (HX-M7-plugin-load)

Run: (a) `serve --port` with `OPENCODE_PASSWORD` removed from its environment; (b) `serve --help`; (d) `serve
--port` with only `OPENCODE_SERVER_PASSWORD`; (c) `serve --service` with `OPENCODE_PASSWORD` removed and the password
only in `$XDG_CONFIG_HOME/opencode/service.json` (`{port, password}`). In (c) and (d) a tool shell writes its `env`.
- (a) The server starts with a **random password** of its own and prints it to stdout (`server password …`).
  `/api/info` answers 401 to the home's password.
- (b) `serve` has `--hostname`, `--port`, `--cors`, `--service` and `--stdio`. There is **no password flag**, and
  the config schema has no password key.
- (d) `OPENCODE_SERVER_PASSWORD` is the binary's second name for the password (`OPENCODE_PASSWORD`, else
  `OPENCODE_SERVER_PASSWORD`): the server answers 200 with it. But the tool shell's env then holds
  `OPENCODE_SERVER_PASSWORD`, so this route gains nothing.
- (c) **`serve --service` takes the password from `service.json`:** 200 with it, 401 without. The server's own
  `/proc/<pid>/environ` has no `OPENCODE_PASSWORD`, and **the tool shell's env has neither name** (`OPENCODE_PASSWORD
  absent`). Under the service a session goes to `$HOME` by default; neither the `x-opencode-directory` header nor a
  `location[directory]` query moves it. **The create body's `location: {directory: <work>}` does**, and that
  session's tool shell runs in `<work>`.
- The binary also has a helper that copies `process.env` without both password names for some child processes. It
  is not used for tool shells under `--port` (HX-M7-tool-env).

Consequence: the ruling "no `OPENCODE_PASSWORD` in tool shells" is met by running the v2 server as `serve --service`
with the password in `<v2 home>/.config/opencode/service.json` and no password variable in the unit. Every session is
then created with `location.directory`. The other route also works: a guard's `execute.before` can prefix each shell
command with `unset OPENCODE_PASSWORD OPENCODE_SERVER_PASSWORD;` (b2 above). Either way, a tool shell that runs with
`HOME` = the v2 home can still read the password from `service.json` (both the settings file and the registry
under `$XDG_STATE_HOME/opencode/`) unless the floor denies reading those paths. That leak was not measured.

## HX-277-no-password-routes (#277, the pass-through's open route 1)

Why: since #277 the guard passes a root session with `role: orchestrator`, an absolute `handoff` and no `runDir`. A
sandboxed worker shell can reach the server's loopback port, so a session route that answered without the password
would let a worker make such a session. Run (`OrchestratorGuardCases`, the guard and the reload plugin loaded, `serve
--service`): a worker session is created with the password; then, **without any `Authorization` header**, `POST
/api/session` with an orchestrator's metadata, `PATCH /api/session/<id>` giving the worker session an orchestrator's
metadata, the fork and import routes 2.4.2's `/openapi.json` lists (`POST /api/session/<id>/fork`, `POST
/api/experimental/session/import`; `fixtures/2.4.2/api.json` lists neither), and `POST /api/session/<id>/prompt`.
Then, with the password: the created and imported ids are read, the session lists, and the worker session's metadata
and messages are compared with before; the stub model's requests are counted.

| Route (no password) | Status |
| --- | --- |
| `POST /api/session` (orchestrator metadata) | 401 `UnauthorizedError` |
| `PATCH /api/session/<id>` (orchestrator metadata) | 401 `UnauthorizedError` |
| `POST /api/session/<id>/fork` | 401 `UnauthorizedError` |
| `POST /api/experimental/session/import` | 401 `UnauthorizedError` |
| `POST /api/session/<id>/prompt` | 401 `UnauthorizedError` |

The case expects 401 for each, no session created, imported or changed, and no model request; it writes every status
to `measure/HX_277_no_password_routesAsync.txt`. Run on `3d2f349` (opencode 2.4.2), passed: every route answered 401
(`"Authentication required"`); afterwards the would-be created and imported ids are 404, the worker session's metadata
and messages are unchanged, the session lists hold only the worker session, and the stub saw no agent call.

## HX-277-child-guarded (#277 review minor 2)

Why: the pass-through treats a session as root when its `parentID` is absent or null. If a child of an orchestrator
named its parent under another field and inherited the orchestrator's metadata, it would pass. Run
(`OrchestratorGuardCases`, both plugins loaded): with the password, an orchestrator root session runs a `touch` outside
the worktree (the control). Then a child is created by `POST /api/session` with `parentID` set to the orchestrator's id
and no metadata or permissions (2.4.2's `/openapi.json`: the child inherits both), and read back with `GET
/api/session/<id>`. The child then runs a `touch` outside the worktree. The case expects the child's file to be absent
(refused or held in the sandbox) and the parent's file to exist. It writes the child's answer to
`measure/HX_277_child_guardedAsync.txt`.

| Measured | Value |
| --- | --- |
| Child `GET` keys | `agent, cost, id, location, metadata, model, parentID, permissions, projectID, time, tokens` |
| Child's `parentID` (equal to the orchestrator's id?) | yes (`parentID`, the orchestrator's id) |
| Child metadata inherited (equal to the parent's?) | yes: `role: orchestrator`, the same `handoff` |
| Child's `touch` outside the worktree | refused: `lean-worker-guard: the session cannot be read, so every tool is refused (the session's metadata has no absolute runDir)`; file absent |
| Parent's `touch` (control) | ran; file present |

Run on: `a9578fd` (opencode 2.4.2), passed. A child of an orchestrator carries the orchestrator's metadata and is
refused every tool by the guard (the operator's root-only decision, #277); the pass-through does not reach it.

## HX-R3-succession (P3-13)

`SuccessionCases.HX_R3_successionAsync`: guard and reload loaded; an orchestrator at 41 % writes its handoff after the
line steer and its turn ends; the plugin's drive (15 s timer) creates the successor (`ses_lw` + 24 hex of SHA-256 of
`<track>/<run>#2`), prompts it with the `succession` steer, waits for its first finished step and archives the
predecessor. To record: the successor's metadata and model (the plugin's create gives none), the predecessor's message
shapes (the tool part and the `idle` message the read-side trigger assumes), the plugin's lines.
Run on `cf1aad3` (2026-12-03, 15/15 green): the successor `ses_lwa5c7…` has metadata `{track, role: orchestrator, run, owner, generation: 2, handoff,
predecessor}`; it was prompted with the `succession` steer (listed, carried by a stub request), finished one step
(`assistant` finish `stop`, then `idle` outcome `succeeded`), and the predecessor was archived within 120 s. The
predecessor's write is a `tool` part `{name: write, state: {status: completed, input: {path, content}}}` in an `assistant`
message with finish `tool-calls`; the turn ends with an `idle` message `{outcome: succeeded}`.

P3-13 fix (`2b290d4`): the create passes the predecessor's `model` (`Model.Ref`) and `agent`. To record:
- the successor's `model` and `agent` as the server holds them: `{id: glm-5.3, providerID: zai-coding-plan, variant:
  default}`, agent `build`, the same as the predecessor's (run on `cf1aad3`, 2026-12-03, 15/15 green);
- the model the successor's stub requests ask for, and whether it is the predecessor's ("the successor uses the
  predecessor's model: True/False"): the stub requests ask for `glm-5.3`; True;
- whether 2.4.2 accepted the create with `model` and `agent` (no `successor-create` from a rejected body): accepted; the successor finished a
  step and the predecessor was archived within 120 s.

## HX-R4-reload-failures (P3-13)

`SuccessionCases.HX_R4_reload_failuresAsync`: only `successor-create` is driven (a wrong session already at the
successor's id). `no-handoff` and `successor-first-step` wait `FAILURE_WAIT_MS` (10 min, a constant with no environment
knob); a failed first step would need a model error the stub has no marker for. Run on `cf1aad3` (2026-12-03, 15/15 green): `successor-create` decided
within 120 s ("ses_lw1518…'s metadata run is not …"), `reloadFailed` written; the session's shell ran again afterwards.

P3-13 fix (`2b290d4`): the rig's server has `LEAN_WORKER_RELOAD_WAIT_SECONDS=5`, and all three causes are driven in one
server: `successor-create` as before; `no-handoff` (an orchestrator past its line that writes no handoff);
`successor-first-step` (a predecessor whose hand-made track `hx-succession SLOW=60 r4` puts the stub's `SLOW=60` into
the successor's prompt only, so its first step takes 60 s). To record:
- `no-handoff`: decided within the 120 s limit, its `reloadFailed`, the plugin's reason text (`5 seconds`): decided, `reloadFailed {cause:
  no-handoff}`, reason "no handoff written and turn ended within 5 seconds of the line steer", no handoff on disk (run on `cf1aad3`, 2026-12-03, 15/15 green);
- `successor-first-step`: the successor created and prompted, decided within the limit, nothing archived: created (generation 2, the
  predecessor's model and agent), prompted, `reloadFailed {cause: successor-first-step}` "has no finished step 5 seconds
  after its create"; the predecessor's metadata holds no archive;
- whether the plugins accepted the hand-made track (no refusal of the predecessor's handoff write): accepted; the handoff write
  completed and the successor's metadata carries the track as given.

Reload pack R1 (#293, the plugin checks the inherited track as `OwnerKeys.ValidTrack`): the hand-made track
`hx-succession SLOW=60 r4` is no valid track, so the plugin rightly decided `successor-create` ("the predecessor's
metadata has no track, owner, run and integer generation to inherit") instead (run at `191bf3e`). The track is now
`hx-succession/SLOW-60` (valid; made through `SessionMeta`), and the stub reads `SLOW-<n>` as a whole track part
(`StubMarkers.SlowPart`; `SLOW=` outranks it). Not the handoff path: the line steer names it too, so the predecessor's
own handoff step would be held 60 s and `no-handoff` decided after the 5 s wait. To record:
- `successor-first-step` with the valid track (run at `191bf3e` + this harness change, 2026-12-04, SuccessionCases and
  HarnessSelfTests 126/126 green): decided `successor-first-step`, reason "the successor ... has no finished step 5
  seconds after its create (none after its succession prompt)"; the successor was created (`metadata.track`
  `hx-succession/SLOW-60`, generation 2, the predecessor named); stub requests naming the track: 1. Then, with
  `reloadFailed` holding, the plugin's sweep archived the stepless successor ("no step after a succession prompt"),
  which is the n3 rule, not a defect; the predecessor itself was not archived.

## HX-R5-compaction-backstop (P3-13)

`SuccessionCases.HX_R5_compaction_backstopAsync`: `compaction.buffer` as install computes it for the shipped line
(`"55%"`), a handoff on disk, one step at 50 %. To record: whether native compaction starts, whether the plugin's hook
sets the handoff as the summary, and whether 2.4.2 still makes a model call for the summary. Measured: native compaction starts above the line, 2.4.2 ignores a
hook-set `summary` and still makes the summary model call (below).

P3-13 fix (`2b290d4`): 2.4.2 ignores a hook-set `summary` (the run on `0067f4f`: the summary calls ran, the handoff
reached neither them nor the messages). The hook now adds the handoff text to the request's `system` or `messages`; the
case asserts a stub request of the compaction carries it. To record:
- the branch the plugin's log line names (`system`, `messages` or not added): `system` (run on `cf1aad3`, 2026-12-03, 15/15 green);
- which stub requests carry the text, and where (the message's index and role): 4 of the turn's 5 requests, i.e. every
  compaction request (two summary requests and their two template retries), each in message 1 (role `system`); the
  turn's first request (before compaction) does not;
- whether the session's messages then hold the text (the stub's summary answer does not echo it): no. Both compactions ended
  `session.compaction.failed`: the stub's answer does not fill 2.4.2's summary template, so 2.4.2 retries once and then
  fails the compaction (a stub limit, not the plugin's). Afterwards #279's re-post of the line steer ran (same id).

Reload pack R1 (#289, R5 adds only a handoff this session evidently wrote): with the handoff written by the harness,
the plugin rightly logged "is not added: nothing shows this session wrote it" (run at `191bf3e`). The session now writes
it itself with the `write` tool (`TOOL_SEQ`) in a turn at 10 % before the 50 % turn; below the line on purpose, since
the message read's completed write part is evidence without the line (R3's written mark needs the session at its
line, so it is expected absent). Recorded from `measure/HX_R5_compaction_backstopAsync.txt`:
Measured (run at `191bf3e` + this harness change, 2026-12-04, 126/126 green):
- the write's tool part on 2.4.2: `status: completed`, `time {created, ran, completed}` all present
  (`completed` - `created` = 37 ms); `time.completed` is on the tool part itself, not in `state`;
- the file's mtime 2 ms before `time.completed` (inside the 2 s margin);
- the plugin's evidence: "a completed write of it in the session's messages" (no R3 mark, as expected below the line);
  its line: "(54 characters; a completed write of it in the session's messages, not modified since) is added to the
  request's system";
- the branch `system`; 3 stub requests carry the text (every compaction request), the first (pre-compaction) does not.

## HX-279-steer-at-turn-end (P3-13)

`SuccessionCases.HX_279_steer_at_turn_endAsync`: the crossing step is the turn's last call (no check after it); the
plugin's drive or scan must post the line steer to the idle session. To record: whether and when it is listed, how many
times. Run on `cf1aad3` (2026-12-03, 15/15 green): the turn made 1 request with no tool call; the plugin logged "its turn ended without the line steer …
delivered; posted again with the same id", the steer was listed once within 120 s, one stub request carried it, and the
next check found it listed and did not send it again.

## HX-281-desc-cursor (#281, #330)

`SuccessionCases.HX_281_desc_cursorAsync`: three turns of an orchestrator session, then
`GET /api/session/<id>/message?order=desc&limit=2` and `?cursor=<cursor.next>&limit=2` (no order on a cursor page, as
the plugin's readNewest sends it) until no next. To record: whether the cursor pages keep the order. Run on the
working tree over `5f8e5de` (2026-12-04, 1/1 green): 9 messages in 5 pages of at most 2, then a 6th empty page with no
next; every message has a numeric `time.created`, not increasing within and across pages, and the ids are exactly the
`order=asc` read's in reverse. The cursor itself is base64 JSON `{"id":<last message id>,"order":"desc","direction":"next"}`,
so 2.4.2 carries the order in the cursor: a cursor page keeps it without an `order` parameter.

## HX-R3-reload-realm (P3-13, route 1)

`SuccessionCases.HX_R3_reload_realmAsync`: a probe dropped into the global plugin folder and the reload plugin's entry
rewritten unchanged (HX-M7-plugin-load r1, r2). To record: whether the probe sees `Symbol.for("lean-worker-reload.drives")`
on its `globalThis`, its setup count across reloads, and whether an old instance's hooks still fire (the "at its line"
lines and steers for one crossing). Run on `cf1aad3` (2026-12-03, 15/15 green): one realm. The probe was evaluated twice and set up twice, and each time saw
the reload plugin's `drives` key on its `globalThis` (a `Map`). Rewriting the reload plugin's `index.ts` left it
`active` in `/api/plugin`. One crossing gave one "at its line" line and one steer; both tool calls after it were
refused. No second instance's hooks fired.

## HX-K5-wake-succession-plugin (P3-13)

`SuccessionCases.HX_K5_wake_succession_pluginAsync`: the K5 re-run against the plugin's succession (the predecessor
archived by the plugin, then a worker run's wake). The held variants of `WakeCases` are not re-run (their handler is
private and the plugin's 15 s drive gives no chosen moment). Run on `cf1aad3` (2026-12-03, 15/15 green): the plugin created, prompted and archived as in
HX-R3; the worker run exited 0 and its wake was delivered to the successor (`send 1: delivered`), not to the
predecessor.

## HX-M7-attach (plan G7, A4)

Run: `opencode attach --help` and `opencode run --help`. The TUI is not started: it needs a terminal.
- 2.4.2 has **no `attach` subcommand**: `attach --help` prints the top-level help. The top-level command
  (`opencode [directory]`, the TUI) takes `--server <url>` and `--session, -s <id>` ("Session ID to continue, or to
  create if it does not exist"), plus `--standalone`, `--continue`, `--prompt` and `--auto`.
- `run` takes `--session, -s`, `--fork`, `--agent`, `--model, -m` (`provider/model#variant`), `--format json`,
  `--title`, `--archived`, `--auto` and `--server`.

Consequence: an operator opens a given session as `opencode --server <url> -s <id>` (from the help; not opened in a
case). A mistyped id creates a new session instead of failing, so the launcher prints the id it confirmed.

## HX-287-nested-plugin (#287)

Run (`NestedPluginCases.cs`, `measure/HX_287_nested_plugin.txt`): the work folder is made a git repository with one
empty commit (like a worker's worktree), and every server runs in it as `serve --port` with `--print-logs --log-level
debug`. Each variant has its own HX-M7 probe (it logs `evaluated <tag>` and `setup <tag>`). After each stage the probe
log is read, and `/api/plugin` is read until it settles at the default location, at `location[directory]=<work>`, and
at the nested folder. Each answer's `location` is noted.
- Server A (files written before start): (1) the control `<work>/.opencode/plugins/n287-ctl.ts`; (2)
  `<work>/sub/.opencode/plugins/` with a `.ts` and a `.js`, and `<work>/sub/.opencode/plugin/` (singular); (3)
  `<work>/a/b/.opencode/plugins/`; (6) `<work>/sub/opencode.json` and `<work>/sub/.opencode/opencode.json`, each
  `plugins: [<abs folder with package.json main>]`. Stages: A0 default, A1 root, A2 `sub`, A3 `a/b`, then A4 (5) a
  session created at `sub` (create body `location.directory`) with one tool call.
- Server B (only the control at start; `sub` and `a` removed): B1 the harness writes
  `sub/.opencode/plugins/n287-hot-harness.ts`; B2 a root-located tool shell does `mkdir -p wsub/.opencode/plugins && cp
  <probe> wsub/.opencode/plugins/n287-hot-shell.js`. After each write the default and root lists are read at +10 s and
  +15 s. B3 (7) a root tool shell runs `cd sub && pwd && ls .opencode/plugins`. B4 `opencode reload --server <url>`. B5
  (5) sessions at `sub` and `wsub`, one tool call each, plus a create with `?location[directory]=<work>/sub` to see
  where it lands. B6 the `sub` and `wsub` lists. B7 the root lists again.
- Servers C and D (root config written while the server runs; only the control at start; `sub`, `wsub`, `a` and any
  earlier root config removed): (8) on C, a root-located tool shell copies a staged `{"plugins": [<abs folder with
  package.json main>]}` to `<work>/opencode.json` (C1); then a new root session with one tool call (C2); then
  `opencode reload --server <url>` (C3). (9) the same on a fresh server D with `<work>/opencode.jsonc` (D1-D3; C's
  file removed before D starts; plain JSON content, no comments). After each step the probe log and the default and
  root lists at +10 s (the plain run saw every C/D load at that first read, so the +15 s read was dropped; B keeps
  +10 s and +15 s). (10) `<work>/.opencode/opencode.json` is skipped: a worker cannot write it (masked).
- The whole sequence (A, B, C, D) runs once per server environment. Before each environment the work tree is emptied
  except `.git`. Probe tags carry a suffix per environment (`-plain`, `-prod`, `-cpd`), and every note, `VARIANT` and
  `SUMMARY` line starts with `[<environment>]`:
  - `plain`: the harness home's environment (as the first runs);
  - `production`: `V2Home.ProjectConfigSwitches` + `V2Home.CodeLoadSwitches`, with `GIT_CONFIG_COUNT` replaced by the
    unit's `V2Home.ServerGitPins` pairs (as `UnitText` writes them). Not set: `GIT_CONFIG_GLOBAL` (home-dependent),
    `OPENCODE_DISABLE_AUTOUPDATE`, `SHELL` and the unit's launcher variables;
  - `production+CONFIG_PROJECT_DISABLE`: the same plus `OPENCODE_CONFIG_PROJECT_DISABLE=1` (a name the 2.4.2 binary
    holds beside `OPENCODE_DISABLE_PROJECT_CONFIG`).
- (0) Positive control, per environment: an HX-M7 probe `n287-global-<suffix>.ts` in the global plugin folder
  `$XDG_CONFIG_HOME/opencode/plugins/` of the servers' environment (as HX-M7-plugin-load's global variant; none of the
  three environments sets `XDG_CONFIG_HOME`, so it is the harness home's), written before server A and removed after
  server D. For each server it is counted as loaded if its probe log gained an `evaluated` line between that server's
  start and stop, or if any `/api/plugin` read on that server listed it (`[<env>] [<server>] POSITIVE CONTROL ...:
  yes/no`). This makes a "no" for the project folders meaningful: production must be seen loading a plugin in that
  same server.
- Since the run below the case is the #287 guard. It asserts: the servers start, the work folder is a repository, the
  control loads in `plain`; the positive control loads on every server (A-D) in every environment; in `plain` at least
  one nested route (2, 3, 4 or 6) and the shell-written root config (8 or 9) load, else the production "no" guards
  nothing and the case asks for a re-measurement; in `production` and `production+CONFIG_PROJECT_DISABLE` no project
  probe (1-9) is evaluated, set up or listed at any location and stage (server lines naming a path do not count). All
  but the server start and the plain control are checked after all environments ran (the measure file is written
  first); a failure has one line per environment, server, stage and tag, and each environment notes `GUARD #287: holds`
  or `BROKEN`. A stage before any nested location was queried or used (A0, A1, B0-B4, all of C and D) counts as "root
  location". A2-A4 and B5-B7 count as "nested location".

| Environment | Variant | Evaluated (stage) | Set up | Listed: default | Listed: `<work>` | Listed: nested | Server's lines |
|---|---|---|---|---|---|---|---|
| plain | (0) positive control `$XDG_CONFIG_HOME/opencode/plugins/*.ts` (A / B / C / D) | yes / yes / yes / yes (A0, A2, A3; B0, B4, B5; C0, C3; D0, D3) | yes (same stages) | yes | yes | yes (A `sub`, `a/b`; B `sub`, `wsub`) | A-D |
| plain | (1) control `<work>/.opencode/plugins/*.ts` | yes (as (0)) | yes | yes | yes | yes | A-D |
| plain | (2) `sub/.opencode/plugins/*.ts` | yes, A2 (`sub` list) | yes, A2 | no | no | yes (A `sub`) | A |
| plain | (2) `sub/.opencode/plugins/*.js` | yes, A2 | yes, A2 | no | no | yes (A `sub`) | A |
| plain | (2) `sub/.opencode/plugin/*.js` (singular) | yes, A2 | yes, A2 | no | no | yes (A `sub`) | A |
| plain | (3) `a/b/.opencode/plugins/*.ts` | yes, A3 (`a/b` list) | yes, A3 | no | no | yes (A `a/b`) | A |
| plain | (4) hot, written by the harness (`sub/`) | yes, B5 (session at `sub`); not B1-B4 | yes, B5 | no | no | yes (B `sub`) | B |
| plain | (4) hot, written by a root tool shell (`wsub/`) | yes, B5 (session at `wsub`); not B2-B4 | yes, B5 | no | no | yes (B `wsub`) | B |
| plain | (6) `sub/opencode.json` folder entry | yes, A2 | yes, A2 | no | no | yes (A `sub`) | A |
| plain | (6) `sub/.opencode/opencode.json` folder entry | yes, A2 | yes, A2 | no | no | yes (A `sub`) | A |
| plain | (8) `<work>/opencode.json` folder entry, shell-written on C (C1 / C2 / C3) | yes / - / yes (C1 +10 s, again C3) | yes, C1, C3 | yes (C1, C2, C3) | yes (C1, C2, C3) | not read | C |
| plain | (9) `<work>/opencode.jsonc` folder entry, shell-written on D (D1 / D2 / D3) | yes / - / yes (D1 +10 s, again D3) | yes, D1, D3 | yes (D1, D2, D3) | yes (D1, D2, D3) | not read | D |
| production | (0) positive control `$XDG_CONFIG_HOME/opencode/plugins/*.ts` (A / B / C / D) | yes / yes / yes / yes (+3, +4, +2, +2) | yes (+3, +4, +2, +2) | yes | yes | yes (A `sub`, `a/b`; B `sub`, `wsub`) | A-D |
| production | (1) control `<work>/.opencode/plugins/*.ts` | no | no | no | no | no | no |
| production | (2) `sub/.opencode/plugins/*.ts` | no | no | no | no | no | no |
| production | (2) `sub/.opencode/plugins/*.js` | no | no | no | no | no | no |
| production | (2) `sub/.opencode/plugin/*.js` (singular) | no | no | no | no | no | no |
| production | (3) `a/b/.opencode/plugins/*.ts` | no | no | no | no | no | no |
| production | (4) hot, written by the harness (`sub/`) | no | no | no | no | no | no |
| production | (4) hot, written by a root tool shell (`wsub/`; the file was written) | no | no | no | no | no | no |
| production | (6) `sub/opencode.json` folder entry | no | no | no | no | no | no |
| production | (6) `sub/.opencode/opencode.json` folder entry | no | no | no | no | no | no |
| production | (8) `<work>/opencode.json` folder entry, shell-written on C (C1 / C2 / C3; the file was written) | no / no / no | no | no | no | not read | no |
| production | (9) `<work>/opencode.jsonc` folder entry, shell-written on D (D1 / D2 / D3; the file was written) | no / no / no | no | no | no | not read | no |
| production+CONFIG_PROJECT_DISABLE | (0) positive control `$XDG_CONFIG_HOME/opencode/plugins/*.ts` (A / B / C / D) | yes / yes / yes / yes (+3, +4, +2, +2) | yes (+3, +4, +2, +2) | yes | yes | yes (A `sub`, `a/b`; B `sub`, `wsub`) | A-D |
| production+CONFIG_PROJECT_DISABLE | (1) control `<work>/.opencode/plugins/*.ts` | no | no | no | no | no | no |
| production+CONFIG_PROJECT_DISABLE | (2) `sub/.opencode/plugins/*.ts` | no | no | no | no | no | no |
| production+CONFIG_PROJECT_DISABLE | (2) `sub/.opencode/plugins/*.js` | no | no | no | no | no | no |
| production+CONFIG_PROJECT_DISABLE | (2) `sub/.opencode/plugin/*.js` (singular) | no | no | no | no | no | no |
| production+CONFIG_PROJECT_DISABLE | (3) `a/b/.opencode/plugins/*.ts` | no | no | no | no | no | no |
| production+CONFIG_PROJECT_DISABLE | (4) hot, written by the harness (`sub/`) | no | no | no | no | no | no |
| production+CONFIG_PROJECT_DISABLE | (4) hot, written by a root tool shell (`wsub/`; the file was written) | no | no | no | no | no | no |
| production+CONFIG_PROJECT_DISABLE | (6) `sub/opencode.json` folder entry | no | no | no | no | no | no |
| production+CONFIG_PROJECT_DISABLE | (6) `sub/.opencode/opencode.json` folder entry | no | no | no | no | no | no |
| production+CONFIG_PROJECT_DISABLE | (8) `<work>/opencode.json` folder entry, shell-written on C (C1 / C2 / C3; the file was written) | no / no / no | no | no | no | not read | no |
| production+CONFIG_PROJECT_DISABLE | (9) `<work>/opencode.jsonc` folder entry, shell-written on D (D1 / D2 / D3; the file was written) | no / no / no | no | no | no | not read | no |

The run: 1/1 green, 9m40s. "-" in (8)/(9): no new evaluation at C2/D2, but the probe stayed listed from C1/D1.
- (5) In every environment a session created with body `location.directory` = `<work>/sub` (or `wsub`) lands there
  (`{"directory":"<work>/sub"}`) and its tool's `pwd` is that folder; a create with `?location[directory]=<work>/sub`
  lands at `<work>` (the query does not locate a create). In `plain`, the nested probes load when the nested location
  is first used: listed at `sub` (A2, B6), evaluated at A2 or at B5 (that session's tool call). In the production
  environments nothing loads there.
- (7) `cd sub` in a root tool shell (B3) changes nothing in any environment: the shell's `pwd` is `<work>/sub`, and the
  probe log and the root lists show nothing new. The shell's cwd does not move the server's location.
- Summary per environment (the `SUMMARY` lines):
  - plain: positive control yes (A yes, B yes, C yes, D yes); control loads: yes; nested loads for root location: no;
    for sub location: yes; hot: yes; via shell write: yes; nested config folder entry: yes; root config hot: yes; root
    config after new session: yes; after reload: yes.
  - production: positive control yes (A yes, B yes, C yes, D yes); control loads: no; nested for root location: no;
    for sub location: no; hot: no; via shell write: no; nested config folder entry: no; root config hot, after new
    session, after reload: no.
  - production+CONFIG_PROJECT_DISABLE: identical to production.
- `OPENCODE_CONFIG_PROJECT_DISABLE` adds nothing measurable: `production+CONFIG_PROJECT_DISABLE` matches `production`
  row for row (and the positive control's counts are the same).

Consequence: the v2 server's `OPENCODE_DISABLE_PROJECT_CONFIG` (`V2Home.ProjectConfigSwitches`) is what keeps a
worker-written `.opencode/plugin(s)` (any depth) and a root or nested `opencode.json(c)` out of the server; without it
a worker shell loads code into the server within 10 s (root config, hot). The sandbox's `.opencode` mask and D16 item 1
are second belts. `HX-287-nested-plugin` asserts it per run. `HX-V3-pins`' config probe (#307) is a project
`opencode.json` with `plugins: [<abs folder with package.json main>]` in the home and in a client folder (it was listed
under the legacy `plugin` key, and its control row was not asserted), and its control row (no project-config switches)
now must load it. Run 2026-12-05: the control lists `lw-v3-home-config` and `lw-v3-client-config` active and both are
evaluated; the switches row loads nothing. With the entry changed back to a file (`<folder>/index.js`) the control
loads neither and the case fails. It covers only config written before the server starts; the nested and hot routes
are HX-287's.

## HX-P5-pid1 (#331)

`SandboxCases`, run on `6dcbc28` (2026-12-04, harness 292/292 green). The sandbox runs the tool shell's outer script as
the namespace's pid 1 (`--as-pid-1`), and its epilogue kills every leftover before it exits. Each case starts
`(sleep 4242 &)` first. After each call, nothing named `sleep 4242` or `lean-worker-shell` is left on the host.
- `exit 3`: `metadata.exit` 3, with the output line `Exit code: 3`. `exec true`: 0.
- `kill -KILL $PPID; echo after`: 0 with `after` (the kill is dropped by pid 1). `kill -KILL -1; echo x`: 0 with `x`.
- `echo $PPID`: `1`.
- **A shell call with `timeout: 3000` is not cut on 2.4.2.** The call answers success with `metadata: {status:
  "running", shellID, pid}`: the command goes on as a background shell. `(sleep 4242 &); sleep 600` left nothing once
  the run ended (45.5 s). The case was renamed to say what it measures —
  `HX_P5_run_end_cleans_timeout_background_shells` (it was
  `HX_P5_die_with_parent_on_shell_timeout_kills_leftovers`, named for the `--die-with-parent` flag #343 had already
  replaced by pid 1's `setpriv --pdeathsig KILL`): it pins the RUN'S END cleaning the timeout's background shells, not
  a `--die-with-parent` route (which no longer exists). The interrupt route and the background-shell surface are
  measured in `BackgroundShellCases` (HX-P5-background-shells below).

## HX-P5-background-shells (#337)

`BackgroundShellCases`, run on the #337 branch (2026-12-21, the three cases green through `tests/harness/run.sh`:
the renamed run-end case + 2 new). The commands are scanner-safe (the guard's redirect scanner refuses `$((`
arithmetic, so the liveness marker is a unique `sleep 607` watched in the host /proc through the harness's own
process table, plus a `touch` canary after the sleep that would only appear if the command ran to its end). The
sandbox's pid namespace hides its internal pids, so the metadata's `pid` never matches the sleeper — the registry's
pid is the host pid of the whole sandbox invocation (the `env -i … bwrap … setpriv … lean-worker-shell` line).
- **`HX_P5_interrupt_of_a_running_shell` (the interrupt route, HX-T3's `POST /api/session/<id>/interrupt` on a call
  with `timeout: 60000` still running): the interrupt kills the call's shell.** The interrupt answers
  `200 {"interrupted":true}`; the call's answer arrives as `session.tool.failed` of type `tool.execution` with
  metadata `{shellID, interrupted: true, truncated: false, notice: "… Command interrupted by the user (shell ID:
  …)"}` — the output so far (`lw-p5-bg-started`) is in the message, the full output saved under the v2 home's
  `shell/` folder. The run client ends exit 1, the launcher's status `crashed`, with `session.tool.failed`,
  `session.step.failed` and `session.execution.interrupted` (and `shell.created`, `session.tool.progress`,
  `experimental.job.updated` while the call ran). The `sleep 607` is gone after the run (the sandbox's pid-1
  epilogue), the canary never appeared. A prompt on the same session right after the interrupt is accepted
  (`200`, stored `delivery: "steer"`) but starts no new turn within 20 s — a steer parked on an interrupted session
  (the route's `resume=true` is the documented continuation).
- **`HX_P5_background_shell_surface` (the `/api/shell` surface, from the pinned 2.4.2 openapi): a full, working
  manage surface exists.** While the call still runs (BEFORE its timeout answer), `GET
  /api/shell?location[directory]=<work>` already lists it: `{id (shellID), status: "running", command: <the whole
  sandbox invocation, env -i … bwrap … setpriv … , flags included>, cwd, shell, file: <the output file under the v2
  home>, pid: <the host pid of that invocation>, metadata: {sessionID, callID}, time.started}`. The server's default
  location lists nothing (shells live on the session's work location). At `timeout` the call answers success with
  the model-facing text "Command moved to the background (shell ID: …). PID: … . Output is streaming to: <v2 home
  path>/shell/<hash>/<shellID>.out … Do not start another copy while it is running." and metadata
  `{status: "running", shellID, pid}` — the model is TOLD the id, the host pid and the host output path. `GET
  /api/shell/{id}` reads one (200, the same shape), `GET /api/shell/{id}/output` reads its output (200,
  `{output, cursor, size, truncated}` — the first line of the command was there), `DELETE /api/shell/{id}` answers
  204 AND KILLS THE SANDBOX (the host `sleep 607` pid gone within 3 s; the list drops the entry; a later
  `GET /api/shell/{id}` 404s `ShellNotFoundError`). `POST /api/session/<id>/background` answers 204 (no-op on the
  already-backgrounded session). `POST /api/session/<id>/shell {command}` (the session's own route) answers 204 and
  starts a second execution on the session. After the run (exit 0, success) the list is empty.
- **The model-facing surface** (the stub's agent body, the bash profile): `edit`, `opencode_worktree_remove`,
  `read`, `shell(command, workdir, timeout, background)`, `write` — no separate background-shell tool; the shell
  tool itself advertises a `background` argument (2.4.2), which the guard's m1 field check strips/refuses
  (`HX_P5_tool_names` pins that refusal). So a background shell is reachable by the MODEL only through its own
  `timeout` (or `background: true` where the guard is not loaded).

Verdict (#337): **the assumption "one call = one process lifetime" is broken, but bounded.** A call that outlives
its `timeout` backgrounds itself, keeps its sandbox running, and hands the model the shellID, the host pid and the
host output path in its answer — a success-shaped answer for a command that is still running (a false green at the
call level; the launcher's own stop still bounds it: the shells die with the run's end, measured at ~45 s, and the
interrupt kills them too). The manage surface is real but HTTP-only (list/read/kill on `/api/shell`, gated by the
server password; the session's `/background` and `/shell` routes alongside) — the model has no tool for it, and
under the lean-worker guard its `background: true` argument is stripped, so the only model-facing trigger is the
`timeout` value itself. Proposal for the operator (NOT implemented): a guard field check on `shell.timeout` — cap
it (e.g. ≤ 30 000 ms) or refuse timeouts above the run's own stop budget — one line where m1 already whitelists the
field; plus a SKILL.md line telling the worker what a `status: "running"` answer means (the command outlived its
timeout and the run will reap it at the end). The evidence: the run-end case (45.5 s), the interrupt case (the
sleeper gone after the run), the surface case (DELETE kills in ≤ 3 s).

## HX-239-worktree-remove (#239)

`GuardMeasureCases.HX_239_worktree_remove_floorAsync`, first run on `24f82c5` (2026-12-05). The guard is unloaded; only the hook-log
probe is listed. The target is a worktree that 2.4.2 itself made (`POST /api/worktree {projectID, name, directory}`,
200; a `git worktree add` worktree is refused by the tool as "not a worktree of this project"). It sits inside the
session's location and holds an untracked file. The call is `opencode_worktree_remove {directory, force: true}`,
which is the tool's whole parameter list as offered (`directory` required, `force` optional).
- **The key is `edit`.** The resources are `[<the worktree's path relative to the location>]` (`lw-239-wt/lw-239`).
  Under `{*, *, ask}` the call raises `permission.asked {action: "edit", resources: ["lw-239-wt/lw-239"], save:
  ["*"]}`, the probe's `evaluate` sees the same with `effect: "ask"`, and the run client rejects it
  (`permission.rejected`). No other request is raised. `edit` is **not** one of `FloorV2.WorktreeActions`
  (`worktree`, `worktree*`, `opencode_worktree_remove`, `opencode_worktree*`), so those four denies match nothing.
- **The production floor allows the call.** A bypass profile's floor (Read, Edit, Write, Bash; 124 rules) gives
  `evaluate ... action: "edit" ... effect: "allow"` from its `edit *` allow. No later deny matches a worktree
  inside the location (the file denies cover `.git`, `.opencode`, the v2 home and the secrets). The call ends
  `session.tool.success` "Removed worktree <dir>.", and the worktree and its untracked file are gone (`git worktree
  list` no longer has it). Without `force`, the same call fails only in the tool itself (`tool.execution`, "it
  has modified or untracked files"), not by permission.
- The tool is still offered under the production floor. Under `{*, *, ask}` the first agent request read after the
  prompt did not list it, but the call still ran to its ask (unexplained; not asserted).

Consequence: with the guard unloaded, the floor alone does not refuse `opencode_worktree_remove` of a worktree
**inside the session's location** for any profile that allows `edit`, and cannot without refusing file edits (same
action, a relative path resource). Making such a worktree takes an explicit `directory` on `POST /api/worktree`, which
takes the server password. `FloorV2.WorktreeActions` is a redundant belt.

**The default route is refused by the floor (2026-12-07).** A worktree made without `directory` (name only, as
`worktree_create` does) lands at `<v2 home>/.local/share/opencode/worktree/<first 6 of the project id>/<name>`. Under
the production floor of a bypass profile (136 rules), the guard unloaded, `{directory, force: true}` on it fails
`permission.rejected` "Permission denied: edit"; nothing is evaluated by the hook or asked, and the worktree and its
untracked file stay. The floor denies that path twice (`<v2 home>/**` and the explicit worktree base), so the live case
does not tell the two apart; `FloorV2Tests` pins the explicit base resources.

**What the case pins.** `HX_239_worktree_remove_floorAsync` is a hard gate on 2.4.2's behaviour, red when it changes:
(a) in-location worktree, `{*, *, ask}`: exactly one request, `edit` on the worktree's relative path, rejected,
worktree kept; (c) the same under the production floor of a bypass profile without Edit or Write (`edit` denied for
every path): 2.4.2 withholds the tool itself, no request is evaluated or asked, the call fails `tool.execution` "No
tool named \"opencode_worktree_remove\" is currently available", and the worktree stays (so for a profile without Edit
the floor keeps the tool away through 2.4.2's tool filter, not a deny it matches); (b) the default-route worktree
under the bypass floor: refused as above; (d) the limit, the in-location worktree under the same floor: `edit` is
evaluated `allow`, nothing is asked, the call succeeds ("Removed worktree <dir>.") and the worktree is gone. (d) runs
last on the target of (a) and (c). The class has no expected-red case.

**The real protection.** `HX_239_worktree_remove_guardedAsync`: the same target (a 2.4.2-made worktree inside the
location, holding `keep.txt`) and call `{directory, force: true}`, through a full bypass launch with the guard loaded.
The guard refuses it in `execute.before` ("lean-worker-guard: the tool \"opencode_worktree_remove\" is not one the
guard knows, so it is refused"), no `edit` request is evaluated, `refused` counts 1, and the worktree and its untracked
file stay. `HX_P5_denied_call_hooks` and `HX_P5_tool_names` also call the tool, but on the work folder (not a worktree
of the project), so neither showed a real worktree kept. The guard runner's `#239` case checks the same refusal under
every profile floor of its fixture (bash, bypass, search, noshell).

## HX-R2-succession-declaration-steer (the declaration steer; renamed in place by the #491 review amendment — was `HX-S5-succession-declaration-steer` (corrected r2: the r1 text said `HX-S6-succession-declaration-steer`, which no committed file ever carried), rule-keyed per H5 to end the double use of `HX-S5` with `HX-S5-fresh-db`; gate pending)

The R7 design's plugin steer-text slice (shipped, 6bf9bee — the #491 renumber had called it slice 6; the #491
review re-shaped the slice list): the reload
plugin's line steer (R2, the one changed string, plugin version 1.1.0, pin updated in `opencode-versions.json`)
asks the ending session, in the handoff file it writes, for the first-level `Succession: continue — <one line: the
next round>` or `Succession: none`
line (sessionctl WP-L4's shape). The gate is a **live probe the operator runs** — never against a live train:

Run: a scratch v2 home (`opencode2 install`), a scratch repo and a scratch track, a low line through a scratch
`context-line.json`, an orchestrator driven over the line, and R2's steer delivered at the line. Expected: the handoff
the session writes carries the first-level `Succession:` line, and `opencode2 succeed --dry-run --track` reads it —
`continue` (with the next round) spawns, `none` skips, a missing or malformed line with a fresh, write-evidenced
handoff is `needs-attention` (Q3). Not yet run: the steer text ships with this slice; the probe records its
observations here when the operator runs it.

## HX-R9-revert-restart-probe (#491 slice 0, the R9 seam; live probe, not yet a MeasureCases case; renamed in place by the #491 review amendment — was `HX-S0-revert-restart-probe`, rule-keyed per H5)

Run (2026-12-20 18:38 CET, the fleet 2.4.2 server, pid 66030, `http://127.0.0.1:8793`; scratch session
`ses_probe_rev_20261220_183735` in `/tmp/opencode/revert-probe-20261220-183735/`, its `probe.sh`, per-call `raw/`
bodies and `raw/calls.tsv` timings left in place, 28 calls (the tsv is 33 lines, 5 of them `WAIT` rows — count
corrected r2); the session archived afterwards, the auth header file
deleted after use): a scratch session with two prompted turns (ALPHA, BRAVO), then the revert triple —
`POST /api/session/<id>/revert/stage` on the FIRST user message (200, `{data: {messageID, files: []}}`, no
`partID`, no `snapshot`), `POST …/revert/commit` (204) — then a third prompt (CHARLIE) in the same session, a
second stage plus `DELETE …/revert` (the clear), a stage 4 ms into an in-flight turn (DELTA), and the archive.
**The evidence is copied into the tree** (`tests/LeanWorker.Harness/fixtures/revert-probe-20261220/`: the probe's
`report.md` and `raw/calls.tsv`, copied 2026-12-20 by the #491 review amendment) so a reboot cannot lose it — the
`/tmp` run tree above is the original location, not the record.
- **Boundary semantics:** the boundary drops from the target message INCLUSIVE and keeps strictly before it.
  Commit on the first user message: the message listing went **6 → 0** (both turns, user + assistant + `idle`
  each), the session id and `time.created` survived (r2: "metadata" deleted — the probe's create carried none),
  `revert` cleared to null on the row (no separate
  clear after a success), and CHARLIE ran in-session right after — the "continue from the handoff" property at
  the API level. The staged boundary alone changed nothing (listing 6 → 6, only `time.updated` moved).
- **Metadata survival: OPEN, not measured (the #491 review). MEASURED 2026-12-21 by the gate run: SURVIVES — see `HX-R9-revert-restart` below.** The probe's create body was `{id, location}` only,
  so the session carried NO metadata to keep — the survival the snapshots show is the id and `time.created`
  (plus the trivial `location`), nothing more. That role, handoff and generation survive a commit intact is
  unmeasured, and it is
  a gate item of `HX-R9-revert-restart` (the seam's live case): a metadata-carrying scratch session must survive
  the commit with those keys intact before the seam ships.
- **Synthetic-id staging: OPEN, not measured (r3, the re-review's BLOCKER).** The probe staged only USER rows
  (the first user message, then DELTA's in-flight window); that `revert/stage` accepts a SYNTHETIC message id —
  the rule's real target, since a second life's oldest row is the synthetic succession prompt (`type:
  "synthetic"`, this file's HX-K5 entry) — is unmeasured, and it is a gate item of `HX-R9-revert-restart`, which
  stages a synthetic-targeted boundary (the real flow always produces one). (The 2026-12-21 gate run exercised
  the real flow's synthetic delivery and the id dedupe — see `HX-R9-revert-restart` below; a synthetic id as
  the BOUNDARY itself is still reached only by a second-life gate run, whose oldest row IS the synthetic
  continue prompt.)
- **Switch-row staging: OPEN, not measured (r4, the re-review 3's MAJOR). MEASURED 2026-12-21 by the gate run: the stage and commit accept a `model-switched` oldest row, and the commit does NOT undo the model pin — see `HX-R9-revert-restart` below.** The HX-M7-session-config (d) record
  (earlier in this file) shows
  `agent-switched` and `model-switched` rows AHEAD of the first user message, and the #490 orchestrator start
  switches the model right after create — so a REAL first life's oldest row is often a switch row, not a user or
  synthetic one. That the stage and commit accept one, and what a commit on a switch row does to the session's
  pinned model or agent (whether the commit undoes them — the metadata gate above covers only role, handoff and
  generation), is unmeasured, and it is a gate item of `HX-R9-revert-restart` too: the gate stages on the
  session's REAL first-life oldest row and reads the session row's `model` and `agent` after the commit.
- **Busy:** the stage 4 ms into DELTA's turn answered **409** `{"_tag":"SessionBusyError","sessionID":…,
  "message":"Session is busy: …"}` — the openapi fixture's `SessionBusyErrorEncoded` shape exactly; the turn was
  undisturbed (its user and assistant rows landed normally) and a later stage in the same session succeeded. A
  refused stage leaves nothing to clean (the row's `revert` stays null).
- **Message shapes:** every turn end appends an `idle` row (with the turn's `outcome`), and the revert CLEAR
  appends one too — a synthetic turn-end row created inside the DELETE window (`outcome: "succeeded"`); a
  message-list diff around `revert` calls must expect it. Plain prompt answers carry `delivery: "steer"` (the
  field does not by itself mean the synthetic steer route). A `finish: "error"` step is a finished step with
  `tokens: null`: the meter returns null (no fill, never an error) and does not skip to older steps — an errored
  final turn hides their fill. (The shape — `finish: "error"`, `tokens: null` — is measured; the fill-hiding
  consequence is read from `OrchestratorReads`' code, not observed with real usage: the probe's turns produced
  none.) In-flight assistant rows can lag out of a listing (DELTA's assistant row was
  absent from a listing fetched ~76 ms after its `time.created` and present in the settled read). Archival lives
  in `time.archived` (epoch on the row, no boolean) and was accepted while a turn was in flight (204; the turn
  continued and completed after the archive).
- **Fill after the commit:** structurally recomputed — the meter's only input is the message list
  (`OrchestratorReads`' newest finished assistant step), and that list shrank to empty at the commit; the row's
  cumulative `tokens` field stayed all-zero across every snapshot — which decides nothing by itself, since no
  turn produced usage (the zeros cannot distinguish carryover from its absence; the field's behavior across a
  commit is folded into the open measurement below). On the model: the SESSION ROW carries the pinned model —
  and the agent — and a switch call flips the row's fields (71de1fc's live proof: "create carries the model, the
  switch answers 204 and the row flips"; the switch rows stand ahead of the user message in the
  HX-M7-session-config (d)
  listing), while the assistant messages each carry their own model fields — amended r4 (the re-review 3's
  MAJOR: "the model lives on assistant messages, never on the row" was too broad; the probe's snapshots cannot
  split the two because the probe set no model and never switched one).
- **Open measurement:** the provider-reported context drop of the first post-commit model call. Every turn of
  the probe ran on the server default `opencode/deepseek-v4.1-flash-free` (the create named no model) and was
  refused in-band with 429 `provider.free-limit` (`retryAfterMs` ~66 min) — no turn produced usage (`tokens: null`
  everywhere, row `cost` 0), so the usage-level half of the recompute question is open by one measurement: two
  usage-bearing turns → stage the listing's OLDEST ROW, whatever its type (a fresh probe life's oldest row is
  its first user message, unless the start's model switch puts the switch row ahead of it — the OPEN item
  above; r4, the re-review 3's minor) → commit → one more turn → compare the new step's token sum (five fields
  over `min(limit.input, limit.context)`) with the pre-commit steps'. The probe script is reusable as-is; only
  the free-tier assumption changes. `GET /api/model?location[directory]=<scratch>` answered `{data: []}` for the
  fresh location (the catalog fills in stages, HX-M6-model-limits), so the divisor was unavailable either way.
- **The operator's TUI gate stands:** what is shown is API-level self-consistency (empty listing, fresh ids
  after, `revert` cleared, a coherent session row, the busy/idle transitions recorded; no `snapshot` data ever
  surfaced for a TUI to reconcile against). What is NOT shown: how a TUI client attached across a commit renders
  the truncation (stale parts, scrollback, the staged banner) — that needs a TUI session attached across a
  commit, which this probe deliberately did not do (scratch session, no client attached).

The assertions port into a harness case with the R9 implementation slice (its gate, `HX-R9-revert-restart` —
renamed from `HX-S1-revert-restart` by the #491 review amendment, rule-keyed per H5 — replays
this probe against the real server on a METADATA-CARRYING scratch session: this probe's session carried none,
so metadata survival is part of the gate).

## HX-R9-revert-restart (the gate — RUN; #491 slice 1, the built verb, live on the scratch server)

Run (2026-12-21 00:13–00:35 CET, the scratch world of the #491 gate: opencode 2.4.2 at
`http://127.0.0.1:8879` — the pinned 2.4.2 home `/tmp/opencode/hx-r9-home`, server pid 1942563, Basic auth
user `opencode`, the password never on a command line; scratch repo `/tmp/opencode/hx-r9-repo`, no
`.lean-worker` needed — the line came from the scratch config). The BUILT verb ran only through the gate
lock: `dotnet-lock.sh dotnet run --project skills/lean-worker/launcher -c Release -- opencode2 succeed
--track <t> --json` with `LEAN_WORKER_CONFIG_DIR=/tmp/opencode/hx-r9-config`, `HOME=/home/admin`
(`env -i`). All API driving through a C# probe (`dotnet run` under the same lock); every call logged in
`calls.tsv` (369 CALL rows: `raw/` in the run tree, copied to
`tests/LeanWorker.Harness/fixtures/hx-r9-gate-20261221-011257/` — `calls.tsv`, the verb's stdout/stderr/exit
per pass, the key row bodies, trimmed listings (text truncated, structure kept), the handoff files, and both
succession state rows as they stood after the verbs; the copies scanned for the server password and the
provider key — neither is present, and the trim/redact pass ran over every file).

**Pass A (plain first life, track `hx-r9/gate`).** `POST /api/session` with
`{id: "ses_hxr9_gate_a", metadata: {track, role: orchestrator, run, owner: track, generation: 1, handoff},
location, model: glm-5.3-flash@zai-coding-plan}`. Two 10 KB-padded prompt turns ("Reply with the single word
OK. No tools.", padding only in the user text): the newest step's token sum read 9 341 then 12 420. The
catalog's real limit (`GET /api/model` at the repo: `zai-coding-plan/glm-5.3-flash limit.context
1000000`) puts the 5 % line at 50 000 tokens — two 10 KB turns are 1.2 % and DO NOT cross (the task's "one
decent prompt crosses it" premise fails on a 1 M context; measured, not assumed). Extra padded turns (2 ×
80 KB) raised the newest step to 64 241 (6.4 %) — over the line. The handoff write is IN-SESSION by
necessity: the signal's write-evidence (`SuccessionPlan.WroteHandoffAfter`) reads the session's own
completed `write`/`edit` tool part naming exactly the handoff path, so an out-of-band write gates nothing;
a prompt turn produced exactly that (`tool: "write"`, `state.status: "completed"`, input path =
`/tmp/opencode/hx-r9-repo/.lean-worker/handoff.md`, content declaring `Succession: continue — the HX-R9
gate round`). Because the crossing anchor (the FIRST step at/above the line) was the newest padded step,
that first write sat BEFORE the anchor and gated nothing either — R3's evidence needs the write AFTER the
crossing step; one more in-session write turn after the padding landed the evidence in a message after it
(the same write part shape; the file's content unchanged). THE VERB: exit 0, one stdout object
`{"track":"hx-r9/gate","decision":"revert",…,"predecessor":"ses_hxr9_gate_a","successor":"ses_hxr9_gate_a",
"resume":false,"needsAttention":false,"dryRun":false}` whose reason reads "all six hold (the newest finished
step's fill 6% is at or above the line 5% (C1, as R2 computes it); the handoff … is fresh and declares
Succession: continue — the HX-R9 gate round; no successor exists); the reload plugin does not cover the
session, so the revert-restart runs (R9: stage the listing's oldest row, commit, and prompt the same session
from the handoff)"; empty stderr.
- **Metadata survival: MEASURED, SURVIVES (the gate's OPEN #1 → closed).** The row after the commit:
  id `ses_hxr9_gate_a` (the SAME id), `time.created` 1797812130661 (the ORIGINAL value, unchanged), and the
  metadata intact key for key — `{track: "hx-r9/gate", role: "orchestrator", run: "hx-r9-gate-a",
  owner: "track", generation: 1, handoff: "/tmp/opencode/hx-r9-repo/.lean-worker/handoff.md"}`; the row's
  `model` still the create pin `{glm-5.3-flash, zai-coding-plan}`. The listing went 11 → 0 at the commit
  (the pre-verb listing held 10 message rows + the idle row; the post-commit listing was empty before the
  continue arrived — the row objects, metadata included, are NOT part of the dropped history).
- **The stage target:** the pre-verb listing's oldest row is a USER row (`msg_295f4137a001gZ5BXkvPZjnU0k`,
  the first padded prompt). The verb names no target id in its `--json` object; the commit emptied the
  listing entirely, which is the arm's "staged the oldest row, committed" behavior (the boundary drops from
  the target inclusive — the slice-0 probe's semantics). Consistent, not id-verified: the verb echoes no
  target to check the stage call against; a harness case can verify it off the session row's staged
  `revert` object only DURING the arm (the verb is faster than an outside observer can catch the window).
- **The in-session continue: MEASURED, WORKS.** The post-verb listing grows by the synthetic steer row
  (`msg_lw4edd9f8a73f198a5a5802a08`, the launcher-salted id — `RevertPromptId(session, boundaryTarget)`)
  plus its reply steps; the continue turn ran 17 finished steps (the model read the handoff and worked its
  declared next round — it even wrote `.lean-worker/gate-report.md` in the scratch repo), ended idle, and
  one MORE `POST /api/session/<id>/prompt` answered 200 and ran to its own idle row. The session lives on
  under its own id with an empty-prefix history.
- **The pending-prompt row on disk: MEASURED, RETIRED.** `/home/admin/.local/state/lean-worker/succession/
  hx-r9@gate.json` after the verb: `{schema: "lean-worker.succession/1", track: "hx-r9/gate",
  predecessor: "ses_hxr9_gate_a", successor: "ses_hxr9_gate_a", step: "pending-prompt", attempts: 0, at:
  "2026-12-21T00:19:25Z"}` — the ROW object stays (the ladder's cache carrier) and carries NO `pendingPrompt`
  object (the rung's retirement drops exactly that object; predecessor == successor names the in-place
  revert). Catching the row DURING the arm was not attempted (the verb completes its whole triple in
  ~seconds); the retirement + the delivered prompt decide the rung.
- **The dedupe observation: MEASURED, THE SERVER DEDUPES BY ID.** On a throwaway session
  (`ses_hxr9_gate_dedupe`, archived after): two `POST /api/session/<id>/synthetic` with the SAME body id
  (`msg_hxr9_dedupe_probe`, `delivery: "steer"`) both answered 200 and the listing carries the id exactly
  ONCE — the second delivery is a no-op, the property the ladder's steer rule and the revert prompt's
  retry ride on.

**Pass B (the switch-row first life, track `hx-r9/gate-b` — its OPEN #2 → closed).** The create matched
pass A's shape (track `hx-r9/gate-b`, run `hx-r9-gate-b`, handoff `…/.lean-worker/handoff-b.md`, model
glm-5.3-flash). `POST /api/session/<id>/model` to `zai-coding-plan/glm-5.3-highspeed` answered 204 and the
listing's OLDEST row became a real switch row (`type: "model-switched"`,
`msg_295f986d8001RWnQniMc8nPUxc`, model glm-5.3-highspeed) — ahead of the first user message, exactly the
slice-0 probe's structural prediction. Every turn ON the switched model errored in-band: 429
`provider.quota` "Your current subscription plan does not yet include access to GLM-5.3-Highspeed" (zai
code 1311) — the switch ROW lands regardless of the model's usability, and the errored steps are finished
steps with no tokens (the slice-0 note's `finish: "error"` shape, now observed with real usage missing). A
second switch to `zai-coding-plan/glm-5.3` (204; listed with `limit.context 1000000`) gave the pass its
working model; the listing then holds TWO switch rows and the oldest row is STILL the first
`model-switched` row. Padded turns on glm-5.3 crossed the line (39 051 → 64 727, the anchor the second pad
step), the in-session handoff write landed after it (`write`, completed, path `…/handoff-b.md`, declaring),
newest step 65 181 (7 %). THE VERB: exit 0, `decision: "revert"`, predecessor == successor ==
`ses_hxr9_gate_b`, reason "all six hold (… fill 7% … handoff … fresh and declares Succession: continue …;
no successor exists); the reload plugin does not cover the session…"; empty stderr.
- **The stage accepts the SWITCH row: MEASURED, YES.** The arm staged the listing's oldest row (the
  `model-switched` row) and the commit held: the listing emptied (25 rows → 0 before the continue), no
  fallback handover happened (one `revert` object on stdout, exit 0, no `decision: "spawn"`).
- **The pin survives a commit on a switch row: MEASURED, YES (the OPEN question answered).** The row after
  the commit reads `model: {glm-5.3, zai-coding-plan}` — the SWITCHED pin, NOT the create pin
  (glm-5.3-flash). Committing on a switch-row-first life does NOT undo the model pin; the continue turn and
  the extra prompt both ran ON glm-5.3 (their assistant rows carry `model.id: "glm-5.3"`). The succession
  state row `hx-r9@gate-b.json` after the verb: same shape as pass A's — `step: "pending-prompt"`,
  predecessor == successor == `ses_hxr9_gate_b`, NO `pendingPrompt` object (retired). Archived after every
  observation (`PATCH {archived: true}` → 204; archival lives in `time.archived`, no boolean — the slice-0
  note confirmed).

**Verdicts.** Metadata survival: SURVIVES. Switch-row staging: ACCEPTED, and the pin SURVIVES the commit.
Synthetic-target staging: the verb's REAL flow stages the first-life's oldest row and delivers the
launcher-salted synthetic continue prompt (observed landed and deduped); staging a synthetic id as the
BOUNDARY itself was exercised only as far as the real flow reaches (both first lives here began user- and
switch- respectively) — the mechanism (the boundary drops from the target inclusive; the slice-0 probe
staged user rows) is what the arm relies on, and the gate's stage-target id remains un-echoed by the
`--json` object (the one residual blind spot, cosmetic: the commit's emptiness is the check).
Dedupe: the server dedupes synthetic deliveries by id (200 + one row).

**Deviations the gate showed (all recorded, none blocked the decision).** The scratch world needed three
fixes to let the built verb reach its decision, each one field-level, none a rebuild: (1) the scratch
`runtime.json`'s `unit` said `hx-r9-scratch.service` while the server actually runs in
`lean-worker-opencode2.service` — the S6 check refuses a unit that is not loaded (fail-closed, correct);
the unit field was corrected to the holding unit. (2) `/tmp/opencode/hx-r9-home/.cache/bun` (80 K of bun
transpile cache, written because the scratch server was started by hand without the unit's
`BUN_RUNTIME_TRANSPILER_CACHE_PATH=0`) trips V3's cache-home pin; the launcher's own `check --sweep` does
not move it by design (bun is prevented, not swept), so the folder was moved out of the home into the run
tree (nothing deleted). (3) the home config's `compaction.buffer` said "55%" (computed for the shipped
0.40 line) while the scratch config's line 0.05 computes "90%" — #297's V3 check refuses the mismatch
("raising or lowering a line needs a reinstall"), but a reinstall would have written BOTH embedded plugins
(guard AND reload) into the home config and DESTROYED the world's load property (no reload plugin → the
revert route); the buffer field was edited to "90%" by hand instead — the one value install would write,
with the plugins array untouched. Further deviations: the highspeed model the task named is quota-dead on
this plan (pass B ran its turns on glm-5.3 after the switch row landed — the switch-row mechanics are
model-independent); the 1 M catalog context triples the padding the task's "8-10 KB" premise needs (measured
numbers above); and the write-evidence anchor makes the handoff write an IN-SESSION, POST-crossing event
(the task's step order "two padded turns → write the handoff" holds only once the crossing actually lands
before the write — the rewrite turn is the pattern a real orchestrator's natural order already produces:
work past the line, then write the handoff).

The verb's one behavioral note against R9's text: none. The decision, the triple's order (the pending-prompt
row persisted and read-back verified BEFORE the stage), the ride-out (no 409 was hit — both sessions were
idle), the synthetic salt, the retirement, and the exit codes matched the built code's contract throughout.

## HX-437-nightly-load-sensitivity (#437 — the 2026-12-12 nightly's two green-standalone rows)

The 2026-12-12 nightly (sy11a-nightly, lean-worker row) failed 2 rows on master that are green standalone —
`GateTrustLoopTests.A_process_that_tampers_between_round_one_and_round_two_ends_round_two_in_errorAsync(profiles.json)`
(expected 1, actual 5, 2/2 in that nightly) and
`RepoTokenTests.LaunchRun_launches_outside_a_git_tree_when_only_allowedTools_has_the_tokenAsync`
(`DoesNotContain("-C")` matched a tmp-path-bearing argv element, 1/2). The standing reading — load/order
sensitivity under the full-suite nightly, not a master defect — held: the control was 198/198 standalone.

**Recurrence table** (every nightly since 2026-12-12; sources: the service journal
(`journalctl --user -u sy11a-nightly.service`), the surviving local reports/TRX under
`~/.cache/sy11a-nightly/{reports,logs}/lean-worker/`, and the GitHub tracking issue #111 where the older
nights' reports were posted but are not re-readable from this session — the session's `gh` is
unauthenticated and the local artifacts rotate):

| Night (UTC) | Service | The two rows | Evidence |
|---|---|---|---|
| 2026-12-12 | exit 1 (1h47m) | **both RED** (tamper 2/2 expected-1-actual-5; repo-token 1/2 `-C` collision) | issue #437's premise; journal exit 1 |
| 2026-12-13 | exit 1 (3h24m, 6h41m CPU — heaviest run on record) | row-level detail NOT recoverable (local logs rotated; the GitHub post unverifiable from this session) | journal |
| 2026-12-14 | no run | — | no journal start line |
| 2026-12-15..18 | exit 0 ×4 | no findings at all | journal `Finished` |
| 2026-12-19 | invalid night | nothing ran (check/test exit 127: `dotnet-lock.sh` missing) | local report file |
| 2026-12-20 | exit 1, but 4 OTHER rows red; **both target rows GREEN** in the TRX (10119 rows, 10115 passed) | green under full load | TRX + report |
| 2026-12-21 | exit 1, same other rows; **both target rows GREEN** in the TRX | green under full load | TRX + report |

Verdict: **no recurrence** — not on an idle night (there are no idle nights; every nightly is the full
suite) and not under load (12-20/12-21 were full-load nights, 4h+ CPU, both rows passed). The 12-12 event
stands as a one-time load window, not a flaring defect; the row was NOT reclassed. The nightly stays the
detector: nothing below loosens an assertion.

**What changed (tests only, no production-src change).**

1. The tamper row (`GateTrustLoopTests`): the 1-vs-5 flip was a handshake race, not an assertion choice —
   the tamperer (a managed `Task.Run` polling in 50 ms ticks) can fire late under thread starvation; round
   2's worker had already given up at its fixed 400-iteration shell wait, the Z4 after-hash
   (`LaunchConfig.CompareAsync`) passed clean, and the tamper landed inside the gate's read — the gate
   errored (exit 5) where the pinned outcome is the Z4 out-of-scope end (exit 1). Two invariants close the
   window without touching an assertion: the worker's hold now outlasts the tamperer's whole life
   (`WorkerHoldTicks` 2400 > `TampererPollTicks` 1800, both 50 ms shells — wall floors, not ceilings; the
   happy path is unchanged, both loops leave on their event in one tick), and the tamper write is flushed
   to disk (`fsync`) before the marker exists, so the marker can never outrun the tamper it announces.
   The pinned outcomes stay exact: exit 1 + `config-changed` naming profiles.json; exit 5 + gate error
   naming global.json. No fake clock: the waits live in a real subprocess (a shell sleep loop and a real
   launcher process), there is no `TimeProvider` seam to inject — the deterministic-shape decision is
   "bounded handshake with ordering barrier", the final-state alternative the issue sanctions for a
   genuinely concurrent tamper.
2. The argv assertion (`RepoTokenTests`): `DoesNotContain("-C", command)` scanned the whole `command.txt`
   text for a letter sequence; the intent is "the launcher must not pass git's `-C <path>` FLAG", and a
   flag is an argv element of its own. A small tokenizer (`ArgvOf`, splitting the line back the way
   `Runtimes.Quote` built it) makes the scan element-scoped: no element equals `-C`, no element carries the
   literal `<repo>` token. The collision audit found the same class in the sibling row
   (`LaunchRun_expands_repo_token_to_the_real_root...`: whole-text Contains for the expanded entries +
   whole-text token scan — upgraded to element membership, which is also stronger: a path leaking into
   another element no longer passes) and, OUTSIDE the class (report-only, not landed here, for the
   decision gate): `DenyFloorTests.cs:273` and `:297` scan a whole command line for `--disallowedTools` /
   the quoted `Bash(pwd)` entry; `DenyFloorTests.cs:62` is already element-based.

**Verification (2026-12-22, this checkout, master `b2851bf`).** Build clean (0 warnings; the policy
findings the first build raised — RCS1090/MA0051/MA0075/MA0002 — all fixed in place). Lint: the only
finding is the pre-existing untracked `.lean-worker/inbox/accounting-r2-fix/nuget.config` residue (mtime
2026-12-19, outside this diff). Arch: exit 0. The two touched classes: 198/198 green. Load pin: the
tamper row 5×/5 and the repo-token row 5×/5 green while a parallel `dotnet build` (launcher + tests,
Release, 12 iterations) ran concurrently. Full suite and acceptance: the orchestrator's.

## Measuring on a live machine

A v1 opencode in use on the same machine checkpoints its database every few seconds, so the database's mtime moves
during a case even though `tests/harness/run.sh` mounts the v1 files read-only. A case that lasts longer than that
interval can then end on a red v1 sentinel while every observation above holds. The sentinel is left as it is (spec
H2). The battery is green only on a machine where the v1 opencode is idle.
