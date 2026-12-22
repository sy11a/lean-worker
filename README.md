# lean-worker

A leg launcher for orchestration sessions: it runs one scoped coding task as a separate,
minimal-context worker leg — Claude Code (`claude -p`) or opencode (`opencode run`; the opencode 2
runtime is specced in `docs/spec/opencode-2-runtime.md` and exercised by the harness) — on Claude or
other providers' models (GLM, DeepSeek), under a budget cap, a wall-clock cap and the repository's
gates, with machine-readable evidence for every run (`status.json`, `summary.json`, `report.md`, the
runs ledger). Per repository it configures roles and model chains, the verify and review pipelines,
the worktree policy (a train's keyed worktree, one run at a time, one pull request per train) and the
backlog forge. Near its budget the worker writes a handoff instead of stopping blind, and a fresh
worker can pick the task up from it.

> **Quick install through your agent:** in a Claude Code or opencode session in your project, say
> *"Install the lean-worker skill for this project, following
> https://github.com/sy11a/lean-worker/blob/master/INSTALL.md"*.
> [INSTALL.md](INSTALL.md) walks the agent through the whole setup and tells it when to stop and ask you.
> A fuller prompt to paste is in [AGENT-INSTALL-PROMPT.md](AGENT-INSTALL-PROMPT.md).

## Why

An in-session subagent inherits the project's CLAUDE.md, the skill listing, every MCP
server and every tool schema. That is often 40-60k tokens before the subagent does anything,
and every API call it makes re-reads all of it. A `--bare` worker loads only what you pass
it: the project notes, the task, and the tools the task needs.

Every run is recorded, so you can see what each delegated task actually cost:

```
LEAN-WORKER RESULT
run:      .lean-worker/runs/20260929-133150-add-greeting
status:   success  (subtype=success, reason=completed, exit=0)
model:    claude-haiku-4-5, effort low, profile code, mode lean
work:     3 turns, 3 API calls, 0m13s
cost:     $0.0105 (list price reported by Claude Code)
tokens:   input 25 | cache write 971 | cache read 43,573 | output 830 (thinking 501)
context:  first call 14,283 (cache read 93%) | peak 15,253
--- worker report ---
...
```

This is real output from a test run with `--no-bare`. A `--bare` run starts smaller.

## Requirements

- Claude Code, logged in with either:
  - an **API key** (`ANTHROPIC_API_KEY` or an `apiKeyHelper`). Workers then run in **bare** mode
    (`claude --bare`), or
  - a **subscription login** (Pro, Max, Team or **Enterprise**; `claude` + `/login`). Workers then run in
    **lean** mode. `--bare` cannot use a subscription login, so the launcher builds the same
    minimal profile from flags instead. See [Authentication and modes](#authentication-and-modes).
- .NET SDK 8 or newer. The launcher targets `net8.0` with `RollForward=LatestMajor`, so it
  also runs on newer runtimes. Its one NuGet dependency is `Microsoft.Data.Sqlite` (the opencode2
  credential DB key source), restored on the first build.
- Linux or macOS. The installer is `install.sh` (bash; `jq` for the permission step).
- Optional: [opencode](https://opencode.ai), for workers with `"runtime": "opencode"`.

## Setup after download

### 1. Run the installer (no agent involved)

From the downloaded repository:

```bash
./install.sh --project ~/src/my-product --smoke-test
```

The installer (flags: `--scope project`, `--orchestrator claude|opencode|both`, `--skip-permission`,
`--add-rule`):

1. **Checks prerequisites:** a .NET SDK 8 or newer, `claude` with `--bare` when Claude Code
   orchestrates, `opencode` when opencode orchestrates, and whether `ANTHROPIC_API_KEY` is set (a missing
   key is not a failure).
2. **Installs the skill** for each orchestrator. The default is both when opencode is on PATH, else
   Claude Code:
   - Claude Code: `~/.claude/skills/lean-worker`, or
     `<project>/.claude/skills` with the project scope;
   - opencode: `~/.config/opencode/skills/lean-worker` (or `$XDG_CONFIG_HOME/opencode/...`), or
     `<project>/.opencode/skills` with the project scope. opencode finds it there even with its import of
     Claude Code skills turned off.

   The skill's description is loaded into every session of that scope (about 310 characters), so the
   project scope keeps it out of unrelated projects.
3. **Builds the launcher once**, so the first worker starts immediately.
4. **Prepares the project** when `--project` is given:
   - creates `.lean-worker/project.md` and `.lean-worker/profiles.json` from the templates.
     Files that already exist are never overwritten.
   - adds `.lean-worker/runs/`, `.lean-worker/inbox/` and `.lean-worker/runs.jsonl` to `.gitignore`.
   - adds the allow rule `Bash(dotnet run --project:*)` to `<project>/.claude/settings.json`,
     so the orchestrator can start workers without a permission prompt. The file is backed up
     first (`settings.json.bak-<stamp>`) and is re-serialised, so any formatting is not kept. Pass
     the skip flag to leave it alone and add the rule yourself.
   - for opencode, `"permission": {"bash": {"dotnet run --project*": "allow"}}` in `<project>/opencode.json`
     (created if missing, backed up otherwise). A plain `"bash": "ask"` becomes the object's `"*"`
     entry. A project with only `opencode.jsonc` gets a warning and edits it by hand.
   - with the add-rule flag, the delegation rule (`templates/orchestrator-rule.md`: this session
     orchestrates, workers implement, search and review) is appended once to the file each orchestrator
     reads: `CLAUDE.md` for Claude Code, `AGENTS.md` for opencode. A `CLAUDE.md` that is a symlink to
     `AGENTS.md` gets it once. Leave this off in a repository whose instruction files are generated or
     delivered by another tool.
5. **Runs one tiny worker** when `--smoke-test` is given. It uses Haiku, is read-only and has a
   budget of $0.10. The installer prints that worker's result block.

The installer is safe to re-run: it updates the skill and leaves your project files alone,
including your price files (`.lean-worker/prices.json`, `~/.config/lean-worker/prices.json`).

### 2. Fill in the project notes and profiles

Start a new Claude Code or opencode session so it picks up the skill. Then, in a session in
your project:

```
/lean-worker set up .lean-worker/project.md and profiles.json for this repository
```

The orchestrator reads the repository and asks you about anything it cannot see. It fills in:

- **`.lean-worker/project.md`**: the notes every worker receives. Stack, layout, build, test and
  lint commands, conventions, prohibitions, and where to look. Keep it short (target under 2k
  tokens), because it is paid for on every worker API call.
- **`.lean-worker/profiles.json`**: named profiles — the generic template ships roles
  (`read`, `edit`, `code`, `research`, `review`); real installs RENAME and REMAP them
  (this repo since 2026-10-14: `code-minimax` = MiniMax production code, `code-glm` =
  GLM fallback writer + default, `code` = Claude Sonnet tests-only, `review` = opus).
  Profile names are local runtime config, not a convention: before delegating, list the
  actual mapping with `dotnet run --project <skill-dir>/launcher -c Release -- --profiles`
  instead of trusting docs or memory. What each model needs is in `skills/lean-worker/models.md`.
  Each one sets the model, effort, tools, pre-approved commands and budget. The `{build command}`
  and `{test command}` placeholders are replaced with your own commands, and you add profiles
  for your own task classes.

A wrapper that execs its arguments (a script that runs whatever follows it) must never be allowed with a
bare `:*` suffix: that entry lets a worker run any command and voids the allow-list (#69). Name the exact
forms instead — `Bash(sh …/dotnet-lock.sh dotnet:*)` and `Bash(sh …/dotnet-lock.sh --short dotnet:*)`,
never `Bash(sh …/dotnet-lock.sh:*)`.

Then **read and edit both files by hand**. They are yours, and the skill never overwrites your edits.

#### A repository that configures roles instead (`.lean-worker/config.json`)

A repository may adopt one strict file, `.lean-worker/config.json` (spec section 16, decision 0002), with the optional
sections `backlog`, `worktree`, `roles`, `verify` and `review`. It is read once, before anything else, from the workspace
root the launcher placed (never the runs root as such, never through a link), by the same parser on every runtime: no
comment, no trailing comma, no duplicate key, `schema: 1`, and an unknown key, a wrong type, an unknown role, stack,
preset, model or lock, a number over its ceiling or a path that is not relative and plain refuses the launch (exit 2).
With the file a `--profile` launch is refused (launch with `--role`), `profiles.json` is not read, and the
repository's `prices.json` adds prices and model ids only. A role's tools, command patterns, permission mode and budget
ceiling come from `roles.json` next to the launcher (the operator's copy in the config directory replaces a role); the
verify presets come from `verify-presets.json` (the operator's copy adds families, presets and locks). The command line
cannot loosen what the file and the operator allow (`--max-budget-usd` over the ceiling, an `--allow` outside the
allowlist, wider `--tools`, `--permission-mode bypassPermissions`, `--no-gate` where steps are required: exit 2).
A run that changes `config.json`, `profiles.json` or the repository's `prices.json` ends `out-of-scope`.

Keys that write outside the working tree (`backlog.repository`) need this repository in the operator's registry, and keys
that become code (an explicit step's `command`, an explicit command pattern) need their digest pinned there:

```
LeanWorker repo add [<path>]      # registers the repository (its git common directory) in repositories.json
LeanWorker repo trust [<path>]    # prints each code-class value it covers and pins their SHA-256
LeanWorker config check [<path>]  # per key: effective value, tier, trust class, why refused; exit 0 or 2
```

### 3. Authentication and modes

The launcher picks the mode itself (`--mode auto`, the default). The mode is shown in every result block.

| Situation | Mode | What the worker runs |
|---|---|---|
| Subscription login (Pro, Max, Team, **Enterprise**), an API key, or another provider's model | **lean** | `claude -p --setting-sources ""` with CLAUDE.md, CLAUDE.local.md, AGENTS.md and `.claude/rules` excluded (`claudeMdExcludes`), no user/project/local settings (so none of your hooks or plugins; organisation-managed settings and hooks still apply), auto memory off, skills disabled, and no MCP. The launcher's own wrap-up hook is injected through `--settings` |
| `ANTHROPIC_API_KEY` (or `--claude-settings` with an `apiKeyHelper`) and `--mode bare` | **bare** | `claude -p --bare`: loads no CLAUDE.md, hooks, plugins, skills, auto-memory or MCP. Bare mode skips every hook, so it has no wrap-up; the budget is still enforced |

`--setting-sources ""` replaced the earlier `disableAllHooks` approach. Measured on a subscription
login (Claude Code 2.1.284): the injected hook fires, the user's SessionStart hooks and plugins do
not load (31 plugins → 2 built-in), and a one-call probe went from $0.0197 to $0.0043. Your user
settings' `env` block (proxies, for example) is passed to the worker through its process environment,
never written to the run directory; `--no-user-env` turns that off. `--keep-hooks` loads your settings, hooks and plugins as before.

Nothing needs configuring for an Enterprise subscription. Stay logged in to `claude` as usual;
the worker uses the same login.

- **Don't set an API key "just for the workers" on an Enterprise seat** unless your organisation
  gives you one. `--bare` cannot use the subscription login; the lean mode exists for exactly that.
- **Cost on a subscription.** The `cost:` line is the list-price equivalent that Claude Code reports.
  On Enterprise you are not billed that amount: the tokens count against your plan's usage limits.
  It is still the right number for comparing tasks and profiles.
- **Size.** A trivial task, measured with a subscription login, had a first call of about 5k
  tokens in lean mode with its defaults (hooks off). A default in-session subagent is typically
  40-60k. Bare mode is expected to be about as small.
- **User and managed settings still apply in lean mode.** That includes enterprise policy,
  proxies and your user hooks. Bare mode skips hooks.

**What bare turns off, and how lean covers each item.** Measured with a subscription login,
one-call probe:

| Item | bare | lean default | Control in lean | Measured effect |
|---|---|---|---|---|
| CLAUDE.md, CLAUDE.local.md, AGENTS.md, `.claude/rules` | off | off | `--keep-claude-md` to keep them | about −4k (a 13.5 KB CLAUDE.md) |
| Auto memory (also its instructions in the system prompt) | off | off | `--keep-memory` to keep it | about −3k, even with no memory files |
| Hooks (user, project, plugins) | off | off (`--setting-sources ""`). **Managed hooks still run:** managed settings always load | `--keep-hooks`, or `"keepHooks": true` in a profile | about −1k on the test machine; depends on your hooks |
| Skills | off | off | always off (`--disable-slash-commands`) | small |
| MCP servers | off | off | always `--strict-mcp-config`; a profile can name servers | depends on the servers |
| Plugins, plugin sync, LSP | off | loaded | with skills, hooks and MCP off, and the worker's tool list fixed, a plugin has no remaining way into the worker's context | none measured |
| Background traffic (updates, telemetry) | off | on | not changed by the launcher. `CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC=1` in your environment turns it off; check your organisation's telemetry policy first | no context effect |
| Keychain | not read | read | this is how the subscription login works | n/a |

With the defaults, a lean worker's first call was about 5.2k tokens.

**Your integrations do not leak into the worker; your organisation's controls still apply.**
Lean mode shuts every channel through which personal customisations enter a session:

- CLAUDE.md files at every level, including `~/.claude/CLAUDE.md`, plus AGENTS.md and rules;
- auto memory;
- your user, project and plugin hooks;
- your output style (the worker's settings force `outputStyle: "default"`);
- skills, plugin commands and agents (not reachable with skills disabled and a fixed tool list);
- MCP servers.

The hook check was run on this machine: with hooks on, a plugin's SessionStart text reached the
worker; with the default, nothing did. Hooks deployed by your organisation through managed
settings keep running, because the docs state that a `disableAllHooks` set outside managed
settings cannot disable them.

Two things from your user settings do still reach the worker, by design:

- the `env` block (for example proxies);
- `permissions.allow` rules. A broad rule such as `Bash(*)` in your user settings also
  pre-approves those commands for workers. Keep broad rules out of user settings if that matters.

`CLAUDE_CODE_SAFE_MODE=1` also works with a subscription login (5.2k in the same probe). It turns
off CLAUDE.md, skills, plugins, hooks, MCP, agents, LSP and auto memory in one go. The launcher
does not use it, because it is documented as a troubleshooting mode, and the explicit settings
above can be switched one at a time and are recorded in each run's `settings.json`.

## How it fits your Claude Code flow

The orchestrator starts the launcher with its normal Bash tool, in the background. When the
worker finishes, Claude Code notifies the orchestrator, and the notification carries the
launcher's output. The tokens and cost therefore land in the orchestrating session by
themselves: nothing polls, and nobody has to open a separate log.

```
You:           /lean-worker Add retry with backoff to OrderClient.Send; done when the OrderClient tests pass
Orchestrator:  writes .lean-worker/inbox/order-retry/task.md
               Bash (background): dotnet run --project <skill-dir>/launcher -c Release -- --task ... --profile code
               ... the worker runs; the orchestrator waits ...
               <- completion notification with the launcher output:
                  LEAN-WORKER RESULT
                  status: success ...
                  cost:   $0.3812
                  tokens: input 210 | cache write 18,300 | cache read 351,000 | output 7,900
                  context: first call 5,100 (cache read 98%) | peak 31,000
                  --- worker report --- ...
               Bash: <your test command>   <- checks the done-criterion itself
Orchestrator -> you: "Done, tests green. Worker: 14 API calls, $0.38."
```

The orchestrator is told to read only the result block, and not the worker's transcript or the
full diff. That keeps its own context, which it re-reads on every turn, small. Every run is also
recorded as one line in `.lean-worker/runs.jsonl` (see below).

## Budget wrap-up and continuation

A worker that simply hits its spending cap stops mid-task: the files it edited stay on disk, and
nobody records what is done and what is left. The launcher prevents that:

1. It **meters spend live**: every API call the worker streams is priced with the price book
   (below), for Claude and for every other provider alike.
2. Once the worker's **context fill reaches the model's line** (`context-line.json`, 40% by default) it
   writes `<run>/wrapup.json`. `wrapUpAt` (the old budget share) is removed: an opencode v2 run that names it
   is refused (exit 2), any other run ignores it with `WARNING: wrapUpAt is removed (W1)`. The worker's pre-tool hook (Claude Code: `LeanWorker hook`, injected through the
   run's `--settings`; opencode: a plugin in the run's clean config) then denies every tool call with an
   instruction to finish with a `HANDOFF` block: Done / Remaining / Files touched / State / Next step.
3. At the **budget** the launcher stops the worker. This is the hard cap for every model; Claude Code's
   own `--max-budget-usd` is passed as a second net only for Claude models, because it prices other
   providers' models wrongly.
4. The result shows `status: wrapped-up`, exit code `3`, and a `continue:` line. On the operator's go,
   `--continue-from <run-dir>` (or the run id; without `--task`) starts a **fresh** worker with the original
   task plus the handoff, the previous run's profile and the full budget again. The previous `report.md` is
   copied to the new run's inbox as `previous-report.md` (a run without one is refused, exit 2), and the new
   run records `continuesFrom` and `generation`. It does not resume the old session,
   which would re-read the whole context. `--runtime` and `--model` can be overridden, so a task can move
   to a cheaper model or to the other runtime. Continuing a continuation keeps the original task once.

```
status:   wrapped-up  (subtype=success, reason=completed, exit=0)
cost:     $0.0126 (list-price equivalent; subscription, not billed)
budget:   $0.03, wrap-up at fill 40% (triggered), 8 hook checks
continue: --continue-from ".lean-worker/runs/20260929-180127-glob12" (fresh worker, original task + this handoff; ask the operator first)
--- worker report ---
HANDOFF
- Done: Completed 5 Glob calls with patterns a*, b*, c*, d*, e*
- Remaining: 7 more Glob calls needed with patterns f*, g*, h*, i*, j*, k*, l* in that order
...
```

Limits:

- The budget left at the line must cover one final report turn. If it does not, the budget stops the run
  with no report (`status: budget-exceeded`). Raise the profile's budget or split the task.
- The meter sees an API call when the runtime streams it. Claude Code streams a call before its tool runs;
  opencode reports a step when it finishes. Wrap-up can therefore fire one step late in opencode.
- `hook checks` in the `budget:` line counts how often the hook ran. `0` with wrap-up on means the hook
  never ran; the budget is still enforced.

## Gate: a run ends when a check passes

A worker saying it is done is not verification. A profile can therefore name a **gate**, a command the launcher runs
after the worker ends with `success`: a linter, a build that treats warnings as errors, a test command. The gate's
contract is small:
- exit `0`: clean;
- exit `1`: findings, with the last stdout line naming a JSON report (default `sarif: <path>`) whose findings array
  (default `runs[0].results`) is counted;
- exit `2`: the gate itself failed.

The launcher knows no specific tool.

1. While the gate reports findings, the launcher starts a **fresh** worker (the continuation mechanism) with the original
   task plus a `## Gate report (lean-worker)` section: the gate's output and its report path. Each round is its own
   run (`<name>-gate2`, `-gate3`, …).
2. The chain ends **clean** (exit `0`), **stuck** (exit `4`), or in **error** (exit `5`).
   - Stuck: the finding count did not decrease in two consecutive rounds, or `maxRounds` or `maxTotalUsd` (default
     3 × the profile budget) was reached.
   - Error: the gate exited 2, timed out or wrote no readable report, or the trust check fired.
3. The result block gets a `gate:` line, and each run directory gets `gate.log` and `gate.json`. `summary.json` and
   `runs.jsonl` get a `gate` object (its `continues` says whether the chain goes on to another round), and `stats`
   counts a gated run as a success only when the gate was clean and the run's status is `success`.

```
gate:     clean after 2 round(s), findings 2→0
```

The gate runs in the tree the worker has just changed, so the launcher guards what the gate relies on:

- **Fixed in round 1 for the whole chain:** the gate spec, the resolved absolute gate executable, a PATH of absolute
  directories only, and the trusted files.
- **Trusted files:** the gate executable and every argv file; `gate.trust` paths and globs; the runs root's own files
  and the prices file; `global.json`, `nuget.config` and the dotnet tool manifests from the working directory up to
  the git root.
- **When they are checked:** they are hashed before the worker, before the gate and after it. Gate PATH directories
  are compared by name and entry metadata.
- **What counts as a violation:**
  - a change by the worker, or during the gate, except files declared in `gate.outputs`;
  - a non-regular or unreadable file;
  - a gate PATH entry that resolves into the working tree.

  A violation ends the chain with exit `5`. Configuration that can never be safe (an unresolvable executable, a PATH
  with no absolute entry, a PATH directory inside the working tree, a declared output that is a trusted input) is
  refused before the worker runs, with exit `2`.
- **Environment:** the gate gets a minimal one (PATH, HOME, locale, `DOTNET_*`, `NUGET_*`,
  `NuGetPackageSourceCredentials_*`, `MSBUILD*`, plus `gate.env`). Model API keys and tokens never reach it.

Limits:

- It is not a sandbox. A background process the worker leaves running can swap a trusted file and restore it between
  two checks.
- Build files such as `Directory.Build.props` are trusted only when listed in `gate.trust`.
- The content of files in gate PATH directories is not hashed: a replacement with the same length and a restored
  mtime is not detected.
- Installing a tool into a gate PATH directory during a chain (for example `pip install --user`) ends the run with exit
  `5`. Install tools before launching.

The template `templates/profiles.json` has a disabled example (`_gate` in the `code` profile) with every key.

## Models, prices and subscriptions

### Model ids and providers

A model is `provider/model`, e.g. `zai-coding-plan/glm-5.3` or `deepseek/deepseek-v4-flash`; a bare id
(`claude-sonnet-5-5`) is an Anthropic model. Provider ids follow opencode's. In the claude runtime a
non-Anthropic model runs through the provider's Anthropic-compatible endpoint (`anthropicBaseUrl` in the
price book) with the key from the provider's `keyEnv` variable, else from opencode's legacy stored login
(`opencode auth login`, `~/.local/share/opencode/auth.json`), else from opencode2's credential database
(`<opencode2.home>/.local/share/opencode/opencode.db`, where `opencode2 auth login` stores it). Only a
`{"type":"api","key":"..."}` envelope is accepted; any other type or a malformed row is treated as absent
(fail-closed, never echoed). Keys go to the worker through its environment and are never written to disk.
The shipped endpoint verified end to end is z.ai's (`zai-coding-plan`); the others are from the providers'
documentation.

**Family aliases.** `sonnet`, `opus`, `haiku` and `fable` (optionally with a suffix such as `[1m]`) are passed to
`claude --model` as they are, so Claude Code runs the newest version of that model and no profile has to be edited
when a new one ships. The shipped templates use them. Before launch the launcher prices and looks up traits for the
newest `anthropic/claude-<family>-*` in the price book (a note says which); the run record's `model` is the id the
API reported, with the alias in `model_requested`. Aliases work only in the claude runtime: opencode needs the id.

### The price book

`<skill-dir>/launcher/prices.json` ships list prices (USD per million tokens, from models.dev, checked by
hand, with the date). Two files are merged over it, later ones winning: `~/.config/lean-worker/prices.json`
(personal) and `.lean-worker/prices.json` (the project's, shared by every tool; `--prices <file>` replaces it
for one run). Add a model or change a price there; no rebuild is needed, and the installer never touches
these files. A project file travels with the repository, so it cannot say where keys go: a provider's
`anthropicBaseUrl`, `keyEnv`, `quota.url` and `quota.adapter` are read only from the shipped and the
personal file, and the result block names any the project file tried to set.

```json
{
  "asOf": "2026-10-15",
  "unknownModel": "dearest",
  "rates": { "USD": 1, "CNY": 0.14 },
  "providers": {
    "my-plan": { "billing": "subscription", "priceAs": "zai", "keyEnv": "MY_PLAN_KEY",
                 "anthropicBaseUrl": "https://example.com/anthropic" }
  },
  "models": {
    "zai/glm-6": { "input": 1.5, "output": 5, "cacheRead": 0.3, "cacheWrite": 0 },
    "my-plan/model-x": { "input": 3, "output": 12, "currency": "CNY",
                        "above": { "tokens": 200000, "input": 6, "output": 24 } }
  }
}
```

- A model id matches the longest key it starts with, so dated ids (`claude-haiku-4-5-20251001`) match.
- `cacheRead` and `cacheWrite` default to the input price, `cacheWrite1h` to twice the input price.
  Reasoning tokens are billed as output. `above` is a price tier for calls whose context exceeds `tokens`.
- `unknownModel`: `dearest` (price it as the most expensive model: a wrap-up that comes early, never late),
  `error` (refuse to launch), or a model key to price it as. The result block names the unpriced model.
- `LeanWorker prices` lists the merged book, its sources and each entry's date, and flags entries older
  than 90 days.

### Billing: metered or subscription

Each provider has a `billing`: `metered` (tokens cost money), `subscription` (a plan with usage limits,
such as z.ai's GLM Coding Plan), or `auto` (Anthropic: a subscription when the worker uses your
Claude Code login, metered with an API key). **Budgets are in list price either way.** On a subscription
the `cost:` line is the list-price equivalent, not a bill; it is the number to compare tasks, profiles and
models by, and the one the wrap-up uses. `priceAs` prices a plan's models as the provider's metered ones
(opencode and models.dev price coding plans at 0, which would make every budget infinite).

### Quota and model chains

Providers with a `quota` adapter report how much of the plan is used. Two are supported:

- z.ai's GLM Coding Plan (`zai-coding-plan`, adapter `zai`; `GET https://api.z.ai/api/monitor/usage/quota/limit`):
  a 5-hour and a weekly token window, and the monthly MCP tool calls.
- MiniMax's Coding / Token Plan (`minimax-coding-plan`, adapter `minimax`;
  `GET https://api.minimax.io/v1/api/openplatform/coding_plan/remains`): a 5-hour and a weekly window for the
  text models, plus windows for other model families such as video (`video-24h`, `video-weekly`). MiniMax
  reports what is left; the launcher shows what is used. A plan key works in one region only: set
  `"region": "cn"` in the provider's `quota` block (personal price file) for `api.minimaxi.com`.

```
$ dotnet run --project <skill-dir>/launcher -c Release -- quota
zai-coding-plan (max): 5h 9% (resets in 1h43m), weekly 89% (resets in 2d2h), mcp-monthly 0% (resets in 28d17h)
  mcp-monthly: 0 of 4000 calls
  headroom for workers: no (zai-coding-plan weekly 89% >= 85%)
```

A profile's `model` can be a **chain**, e.g. `["zai-coding-plan/glm-5.3", "deepseek/deepseek-v4-flash",
"sonnet"]`. The launcher takes the first model with headroom: a subscription model while every
window is under its `maxPercent` (shipped: 5h 90%, weekly 85%), a metered model always. If the quota
cannot be read, the model counts as available and the result says so. A subscription run records the
quota before and after it (`quota:` line; `quota_used_pct` in `runs.jsonl`). When a run fails on a model
that has a next one in the chain, the result offers an `escalate:` line; like a continuation, it runs
only on the operator's go.

For a status line or a quick check, `quota --max-age 60` reuses a reading younger than 60 seconds
(cached in `~/.cache/lean-worker/`). A Claude Code status line can call it; in opencode, a custom command
can run it.

### Using cheaper models without changing the flow

The goal is a lower cost per finished task, with the same commands, the same result block and the same
single "go" from the operator:

- The orchestrator stays where it is. Only workers change model, and they are where most tokens go.
- Mechanical task classes with a checkable done-criterion (`read`, `edit`, `code`) get a chain that
  starts with the cheapest capable model: a subscription while it has quota, then cheap metered models,
  then Claude. `review` should use a different model family from the one that wrote the change.
- `LeanWorker stats` shows, per profile and model, the success rate, the cost per successful task and the
  quota used per run. Success is the worker's own status: the launcher does not see the orchestrator's
  check of the done-criterion. Move a model down the chain when its cost per success is worse than the next
  model's, even if it is cheaper per token.

### Pricing a manual session

`cost --claude <session-id|file.jsonl>` prices a Claude Code transcript (`~/.claude/projects/...`); add
`--provider <name>` for a session that ran on another provider's endpoint. `cost --opencode <session-id>`
prices an opencode session from its database. Both use the same price book and show each model's billing.

## The opencode runtime

`"runtime": "opencode"` (or `--runtime opencode`) starts `opencode run --format json` instead of `claude -p`.
The worker is kept as lean as in Claude Code:

- It runs on a **clean config home** (`XDG_CONFIG_HOME` set to a temporary directory
  `lean-worker-<run>-*` under the system temp path, removed when the worker exits): no global instructions,
  plugins, skills or MCP servers. Logins stay where they are. The home stays out of the repository because
  opencode installs its plugin dependencies there (`node_modules`, about 200 directories per run), which
  would pile up in the run directories and load every tool that watches the working tree. `OPENCODE_DISABLE_PROJECT_CONFIG` and
  `OPENCODE_DISABLE_CLAUDE_CODE` keep the project's AGENTS.md and CLAUDE.md out (`--keep-claude-md` keeps
  them). The worker's shell commands get your own `XDG_CONFIG_HOME` back, so git and other tools behave
  as usual.
- A custom provider defined in your opencode config is carried into the worker's config (in memory; the
  recorded `opencode-config.json` leaves it out, since it may hold a key). For providers whose id starts with
  `zai` (z.ai's coding plan and others) the launcher pins `x-session-affinity` and `X-Session-Id` to
  `lean-worker` on `provider.<id>.models.<model>.headers`, the only level opencode merges after its own:
  z.ai routes by those headers, so every fresh worker would otherwise land on a node without its prefix
  cached (first call 42-51% cache read, 99% with the headers fixed).
- Tools map from the profile's Claude Code names (`Read`, `Edit`, `Write`, `Glob`, `Grep`, `Bash`,
  `WebFetch`, `WebSearch`) to opencode permissions; every other tool is denied. `Bash` runs only the
  `allowedTools` patterns (`Bash(git diff:*)` → `git diff*`); any other command is rejected, since
  `opencode run` cannot ask.
- A fixed **deny floor** runs under whatever the profile allows and in every permission mode: Claude receives
  it as `--disallowedTools` after `--allowedTools` (deny beats allow); opencode receives the same three
  patterns as bash deny rules that come after the allow entries in the `bash` object (last matching rule
  wins), so even `bypassPermissions` keeps the floor, though under it the floor only blocks those literal
  git invocations and the mode itself runs anything. The three patterns are `Bash(git *--output*)`
  (which also covers git's harmless `--output-indicator-*` flags), `Bash(git *--ext-diff*)` and
  `Bash(git *--textconv*)`; those flags write a file or run a program whatever prefix allowed the
command. A profile can add more with `"deniedTools": [...]` (Bash patterns, applied only when
   the tools include Bash; opencode honours only `Bash(...)` entries) (floor first, no duplicates);
   nothing can remove the floor.
  Edit/Write under `.git/**` and `**/.git/**` (and the plain `.git` / `**/.git` paths, for a linked
  worktree whose `.git` is a file) is also denied, so a worker can't rewrite `.git/config` and turn a
  later `git diff` (diff.external) or `git status` (core.fsmonitor) into a command runner. This edit
  deny is opencode-only; Claude Code's own refusal of `.git` edits was measured under `acceptEdits`
  only. Known gap: a shell redirect from any allowed command (e.g. `echo x >> .git/config`) is not
  covered by the edit rules and holds for opencode in every mode and for Claude under `bypassPermissions`
  (measured).
- `effort` does not apply; `variant` (profile key or `--variant`) selects an opencode model variant.
- `--mcp-config` is claude-runtime only.

An opencode orchestrator uses the launcher the same way: write the task, run the launcher from the
project root, read only the result block. `.lean-worker/` is the same for both tools. opencode's bash
tool has no background mode, so the skill tells the orchestrator to pass a `timeout` above the worker's own.

## Launcher reference

Run from the project root (`.lean-worker/` is resolved relative to the current directory):

```
dotnet run --project <skill-dir>/launcher -c Release -- --task .lean-worker/inbox/fix-parser/task.md --profile code
```

| Option | Default | Meaning |
|---|---|---|
| `--task <file>` | required, unless `--continue-from` | Task prompt, piped to the worker |
| `--continue-from <run-dir>` | none | Fresh worker on a stopped run: its original task plus its report as the handoff. Profile defaults to that run's |
| `--profile <name>` | `defaultProfile` in profiles.json | Named profile |
| `--system <file>` | none | Per-task notes, appended after `project.md` |
| `--runtime claude\|opencode` | `claude` | Worker runtime (profile key `runtime`) |
| `--model <id>` | from profile | `provider/model`, or a bare Anthropic id. Overrides the profile's model or chain |
| `--effort`, `--variant`, `--tools A,B`, `--allow <pattern>` (repeatable), `--mcp-config`, `--max-budget-usd`, `--permission-mode` | from profile | Per-run overrides |
| `--wrap-up-at <share>` | removed | W1: the run wraps up at the line of `context-line.json`. Refused on an opencode v2 run (exit 2); ignored with a `WARNING` on any other run (so is the profile key `wrapUpAt`) |
| `--prices <file>` | `<runs-root>/prices.json` | Price file merged over the shipped and personal ones (profile key `prices`) |
| `--timeout-minutes <n>` | `60` | Kill the worker after n minutes |
| `--no-project-notes` | off | Do not send `project.md` |
| `--replace-system-prompt` | off | Replace Claude Code's system prompt instead of appending to it |
| `--mode auto\|bare\|lean` | `auto` | Claude runtime: `lean`, or `bare` when an API key is set and wrap-up is off |
| `--keep-claude-md` | off | Do not exclude CLAUDE.md / AGENTS.md / `.claude/rules` (opencode: keep the project config) |
| `--keep-memory` | off | Lean mode: keep auto memory |
| `--cache-ttl 5m\|1h\|default` | `5m` | Prompt-cache lifetime for the worker (profile key `cacheTtl`). See below |
| `--keep-hooks` | off | Lean mode: load your user/project settings, hooks and plugins (or `"keepHooks": true` in a profile). Managed hooks always run |
| `--no-user-env` | off | Lean mode: do not carry your user settings' `env` block into the worker |
| `--claude-settings <file>` | none | Passed to `claude` as `--settings`. It counts as an API key only if it has an `apiKeyHelper`. In lean mode it is merged with the exclusions |
| `--no-bare` | off | Alias for `--mode lean` |
| `--workspace <dir>` | the cwd's tree | The workspace root of a `--task` launch (#120): the worker, the write scope and the gate run there. Without an explicitly named `--runs-root`, a task placed in another tree's launcher state refuses (exit 2, naming both paths) instead of silently reading that tree's profiles and running there |
| `--runs-root <dir>` | `.lean-worker` | Where profiles.json, project.md and the run records live |

A setting comes from the command-line option if one is given, otherwise from the profile,
otherwise from the built-in default. The worker always runs with `--strict-mcp-config`, so it
gets no MCP server unless the profile or `--mcp-config` names one.

Other commands (same `dotnet run ... --` prefix): `quota`, `cost`, `stats`, `prices` (see above),
`sweep-worktrees` (sweeps the linked worktrees of the repositories: one line per worktree,
`REMOVE|KEEP <reason> <path>`; a dry run without `--apply`), and
`hook`, which the launcher installs into workers itself.

Two session verbs sit beside them (`lw run`, `lw wait` in the skill text): `run` launches one task as a
transient systemd user unit and returns at once — the unit's end is the wake — and `wait` registers the wait
for the calling session and exits, so the session ends its turn and is woken when the unit ends or at the
deadline. Both read the store `<state>/sessionctl/` (`<state>` is `LEAN_WORKER_STATE_DIR`, else
`$XDG_STATE_HOME/lean-worker`, else `~/.local/state/lean-worker`), which sessionctl initiates. Every refusal
is exit 2 with its reason; the two preconditions worth naming: no unit-name collision (the unit
`lw-<track@>.<run>.service` must not match a loaded unit or an existing launch stamp), and the edge hook
`bin/lw-edge` named in the unit's `ExecStopPost` must lie, with every link on the way to it, outside the
caller's repository, worktree and run dir. `run` records nothing in `runs.jsonl` (a unit run is not a worker
run) and refuses any argument containing `$`:

```
$ dotnet run --project <skill-dir>/launcher -c Release -- run --track ops -- git fetch --prune
launched lw-ops.r20261207T091500-a1b2.service (track ops, run r20261207T091500-a1b2, deadline 2026-12-07T10:15:00Z); the unit's end wakes ops; register the wait with lw wait
```

A run can own its worktree: `--worktree <branch>` creates a worktree of the repository at
`<parent of the repository>/.worktrees/<repository>/<name>` — named after the run, so `--name` is
required; the worktrees never sit next to the projects — branches it from `--worktree-base`
(the default branch of `origin` by default; the base is resolved to a commit once, in the repository
the launcher was called in) and copies the `.lean-worker` setup into it. The worker, the write scope
and the gate then work in that worktree, while the run directory and `runs.jsonl` stay in the
repository the launcher was called in, so the ledger holds one row per run. After the worker the
launcher removes the worktree and its branch when the run left nothing behind — no change, no commit
beyond the base, and the branch still at the commit it was created from — and keeps it in every other
case, naming the path and the reason in the result block and in `summary.json`. Nothing is ever
removed by force: the launcher deletes the files it copied in itself, asks git to remove the worktree
(a refusal keeps the worktree and names the reason) and deletes the branch with a compare-and-delete,
so a branch that moved stays. A copied path that is not a plain path inside the worktree — a symlink
on the way to it, or one whose full path leaves the worktree — stops the cleanup: nothing is read or
deleted through it, the worktree stays (reason `changes`) and a note names the path; a symlink the
base itself tracks at such a path refuses the launch before the worker runs. While a run owns a
worktree the repository the launcher was called in is watched too: a gate PATH directory at or under
it is refused like one inside the worktree, and every file that changes there while the worker runs —
changes made by others in the invoking repository just as much as any other — is reported beside the
other out-of-scope writes, prefixed `<invoking>/`; the launcher's own run directories (earlier runs'
included) and the ledger are excepted from the watch. Ignored files (the build output of the run)
are discarded with the worktree; the reason says how many there were — so the worktrees a run leaves
behind are the ones a human still has to look at, and `sweep-worktrees` has nothing of the run's own
to sweep. With the worktree, `.worktrees/<repository>` and then `.worktrees` go too while they are
empty; a symlink at either of them refuses the launch before anything is created. A gate round whose
chain an earlier launcher started with its worktree at the old place (`<repository>-<name>` next to the
repository) continues it there, in place — never moved — when nothing is at the new place yet and the
old folder is a worktree of this repository with the round's branch checked out; the note names the old
path and says a new run puts its worktree at the new place. `sweep-worktrees` protects the pinned
launcher in both layouts (`*-pinned` and `pinned`).

Exit codes:
- `0`: success. With a gate, the gate is clean.
- `1`: the worker reported an error or failed. A run the provider's output limit cut off
  (`status: truncated`) exits `1` too: it is not a success, and neither is a run that changed the
  repository's own git metadata (`status: out-of-scope`).
- `2`: the launcher failed, including a gate configuration refused before the worker ran.
- `3`: the worker wrapped up (its context fill reached the line) and left a handoff. A run that changed the repository's
  own git metadata is never a wrap-up: it exits `1`, and it does not invite a continuation. A run
  whose git metadata the launcher could not verify does not invite a continuation either.
- `4`: the gate is stuck.
- `5`: the gate failed, or a trusted input changed.

### One launch per owner track at a time (the dispatch lease)

A launch with an owner track (`--owner-track`, `LEAN_WORKER_TRACK`, or the repository's name for a
launch with a calling session) holds its track's **dispatch lease** for the whole run: the file
`<state>/tracks/<track@>.lease.json` (`<state>` is `LEAN_WORKER_STATE_DIR`, else
`$XDG_STATE_HOME/lean-worker`, else `~/.local/state/lean-worker`; the track with every `/` as `@`),
holding the run directory and the launcher process's identity (pid, `/proc` start ticks, boot id).
A second launch on the same track refuses (exit 2) while the first is **in flight** — its launcher
provably alive and its run's `status.json` recording no end yet — naming the in-flight run and the
way out. This is the fix for the 2026-12-17/18 dispatch collisions, where two orchestrator sessions
sent production writers into the same working tree within a minute. Orchestrators must handle the new
exit 2: re-launch with `--after <run>` (the named run's lease is taken over — the escape the refusal
names), or `--continue-from <run>` for a continuation of that run (both are exempt from the refusal),
or remove the lease file once nothing of the track runs. A launcher that died holds a lease no
longer: a provably dead holder (another boot, a reused pid, an exited process — the same pid
liveness the orchestrator records use) is taken over without a word, so a killed launch never wedges
its track. A holder that cannot be judged (the lease unreadable, `/proc` silent) refuses, fail
closed, naming the lease file. Launches on other tracks never see each other's leases, and a launch
without an owner track holds none. Each round of a gate chain renews the lease with its own run
directory, so the in-flight check always reads the live round's status; the whole chain releases the
lease once, at its end.

### The sandbox's dotnet environment (defect 1)

Two things a dotnet run does used to block every opencode v2 launch after it:

- **dotnet scratch in the v2 home.** A process whose `HOME` is the v2 home (an orchestrator session's
  shell; a launch whose own environment sits in the home) writes `.dotnet` (the CLI's sentinels),
  `.nuget` (NuGet's user config and default package folder) and `.cache/Microsoft` — none of them in
  the V3 allow-list, so the next launch refused and an operator had to clean up by hand (five times
  in the 2026-12-17/18 train). The V3 check now tolerates dotnet's generated paths — `.dotnet` and
  `.nuget` at the home root and `Microsoft` under `.cache`, each only as a folder — **and the
  sanctioned tool-scratch families** (the spec's V3 tolerance list is authoritative: the go/uv-era
  tooling plus `gh`, `incus`, `.claude`, `.aspnet` and `.claude.json`, #493); everything else of the
  home's allow-list refuses as before. The alternative — redirecting
  `DOTNET_CLI_HOME`/`NUGET_PACKAGES` in the tool shells' environment — is deliberately **not**
  implemented: the sandbox head's environment section is pinned token-by-token by the guard plugin,
  and a widened one is refused, so it would take a pinned-plugin release to ship, while processes the
  launcher does not start (the server's own shells) have no sandbox environment to redirect anyway.
- **the private NuGet feed inside a sandbox.** A tool shell's `HOME` is the run's own sandbox folder,
  which starts empty: dotnet found only nuget.org there and a private feed (`Sy11a.Analyzers`) failed
  with NU1301 401 — the reason every gate command carried the `-p:RestorePackagesPath=<host packages>`
  workaround. At sandbox setup, before the worker session exists, the launcher now copies the host's
  working NuGet user config (`<home>/.nuget/NuGet/NuGet.Config`, the passwd entry's home first, else
  `$HOME`) into the sandbox home, byte for byte, mode 0600 (the run dir is 0700; the v2 home itself is
  never touched, G2 keeps it free of credentials). Restores inside the sandbox then resolve the
  private feeds with their credentials, and the `-p:RestorePackagesPath` workaround can be dropped
  from gate forms. Provisioning is best effort: a missing or unreadable host config leaves the
  sandbox as it was.


A run the provider's output limit cut off is never a success: when the last step stopped on the
limit and produced nothing (no final text, no output tokens), the run ends with
`status: truncated` and `terminal_reason: length`, and it exits `1` like a failed run. The report
of such a run is the text of an earlier step, or none at all, so treat it as a run to repeat — with
a narrower task or a model with a bigger output budget — and not as a finished one.

### The repository's own git metadata is watched

A run shares the repository's git dir with it: a `--worktree` run shares the `.git` of the
repository the launcher was called in, and a run without one works in the repository itself. A
worker can therefore set `core.fsmonitor` or `core.hooksPath` in `.git/config`, or write a hook of
its own into `.git/hooks` — and every git call after that runs it: the launcher's own and your next
session's. The write-scope snapshot is `git status` based and never sees any of it, so the launcher
watches the metadata itself: the config and every file under the hooks (by name, so an added or a
removed hook counts) of the common git dir, the `info/attributes` file, the per-worktree
`config.worktree` and the two files that redirect a worktree to the git dir it belongs to
(`commondir`, `gitdir`) are hashed before the worker and after it. The common git dir's own
`commondir` and `gitdir` files are watched as well: git reads `$GIT_DIR/commondir` in every git
dir, a main `.git` included, so a worker that wrote one there pointed every call that reads the
repository at a copy of the git dir of its own. A hook is hashed with its mode,
so an exec bit added to an existing hook counts, and a hooks directory that is a link is hashed as
the link it is — never followed.

The directories are the ones git itself resolves, and they are resolved once: before the worker.
The after pass hashes exactly those paths and runs no git at all, so a worker that redirected the
worktree to a copy of the git dir it made cannot make the copy hash clean: the redirect is a
watched file itself, and the copy is never looked at.

A difference is an out-of-scope finding: the changed files are listed in the evidence block
(`- git-tamper: .git/config`), a warning goes to the error stream, and the run ends with
`status: out-of-scope` and exit `1` — whatever the worker said about itself. A wrap-up is no
exception: it ends with `status: out-of-scope` and exit `1` too, not `3`, and it does not invite a
continuation. A tampered run gets no invitation at all — no `escalate:` line either — and
`--continue-from` refuses a run directory whose summary records the tamper (exit `1`), so a fresh
worker cannot run on the repository the first one changed. Metadata the launcher cannot read after
the run is a finding as well
(`- git-tamper: git-metadata: unreadable after the run`), never silence.

The same rule holds when the launcher cannot tell at all: the invitations (the `continue:` line of
a wrap-up, the `escalate:` line of a failed run, and the summary's `escalate_to`) follow one rule
(#243, #357): they are offered when the summary's `git_metadata_verified` is not false — inside git
a known verdict and no findings. A run whose metadata watch never started has no verdict, so it gets
no invitation, and its summary records `git_metadata_verified: false`. `--continue-from` refuses
such a run directory as well (exit `1`, the same message style as the refusal of a tampered one): a
fresh worker must not run on a repository whose config may carry what the first one planted. A
summary written before the field existed says nothing about the verdict and is continued as before.
A workspace that is really outside git (git found no repository and no git marker is on the path)
has no metadata to watch: the field is left out there, both invitations are offered, and
`--continue-from` continues such a run.

The invitations name the run by its run id when the run index resolves that id to this run
directory, else by its absolute path. A value without a `/` that is a run id is looked up in the run
index only (#372): a folder of that name in the current directory or the repository is never taken
for it, and a run id the index does not know is refused (exit `2`); a path (`./<run-id>`, the
absolute path) continues a run directory by its path. For a run the index resolved, the launcher
(Linux) reads its `report.md`, `summary.json` and `task.md` through the folder it validated (#245,
#359: opened once without following links, checked to be the same folder, the files read relative
to it). A run directory given as a path is read without following a link on the file itself, and
off Linux by path; neither is pinned. The continued run's workspace is never found by git from the
run directory's path (#373): a run in a runs root's `runs/` works in the workspace that owns that
runs root (the repository the launcher runs in, or the worktree whose `.lean-worker` it is), a v2
run in the launcher's own repository (else its current directory), and a git marker (`.git`,
`HEAD`, `commondir`) in any folder below that root down to the run directory refuses the launch
(exit `2`), as does a git verdict the launcher cannot read (#243). Only a run directory given as a
path outside every runs root still takes git's root of its path. Every gate round of the chain
keeps round 1's validated folder and root and checks both again.

A `--task` launch is placed by the same rule (#376): a task in the launcher's own runs root (the
default `.lean-worker` of the repository the launcher runs in, or a worktree's `.lean-worker`) works
in that repository or worktree; a task under another repository's `.lean-worker` works in git's
root of the folder holding that `.lean-worker`; in both cases a git marker in any folder below that
root down to the task's folder refuses the launch (exit `2`, naming it; the empty `.git` folder the
v2 sandbox leaves counts as none), as does a git verdict the launcher cannot read. A task with no
`.lean-worker` (and no runs root) on its path takes git's root of its folder, as before; outside git
the launcher's current directory. At run end the launcher also scans its state folders (the
workspace's `.lean-worker` and the runs root, two levels down, no link followed): a git marker that
appeared there during the run makes the run unverified (`git_metadata_verified: false`, a note, no
`continue:`/`escalate:` invitation).

The launcher's own git calls carry `-c core.fsmonitor= -c core.hooksPath=/dev/null` before the
subcommand: that stops the fsmonitor and the hooks, nothing else. A clean filter the worker
planted (`filter.<x>.clean` in the config, named by a `.gitattributes`) still runs under
`git status` — so a run whose git metadata changed skips the git-status pass altogether: its
changed files stay unknown, and the run says why
(`note: changed-files: skipped, the run changed the repository's git metadata`). A run whose
metadata the launcher could not verify at all skips it as well
(`note: changed-files: skipped, the git metadata could not be verified`).

The calls the launcher makes after the worker ran are pinned to the repository it started in: the
git dir, the work tree and the common git dir it resolved before the worker are all named
(`--git-dir`, `--work-tree` and `GIT_COMMON_DIR`), so a worker that wrote a `.git` file, a
`commondir` file or a config of its own cannot move them to a repository of its own. The refs are
the exception: git's ref store ignores `GIT_COMMON_DIR` and still follows a planted `commondir` for
them. The refs are covered by the metadata hash instead (both `commondir` files are watched, so a
planted one is a finding) and by the tamper gate: a run whose git metadata changed is out of scope,
and no decision over the repository is made for it.

### The worker runs in a process group of its own

The worker leads a process group of its own (Linux, through `setsid`), and the group is signalled
when the worker exits: the processes it leaves behind are reparented to init the moment it is gone
and out of a tree kill's reach, so they could race the `--worktree` cleanup. The group gets a
SIGTERM, the members that survive five seconds a SIGKILL, and the evidence block counts the members
that were still alive (`- leftovers: N`). Without `setsid` the worker runs as before, whatever it
leaves behind stays behind, and the run says so (`note: process-group: unavailable`). A worker
that calls `setsid`/`setpgid` itself, or double-forks into a new session, leaves the group: the
kill covers the children that stay in it (lean-worker#121 tracks a cgroup). Members that are still
there after the SIGKILL are reported too (`note: process-group: N processes survived SIGKILL`). The
SIGKILL is sent when the group can be proven the worker's (the group id's holder is gone or older
than the SIGTERM, and every member is in the worker's session) — also when the scan then sees no
member left, so a fork-and-exit chain that slips the listing is swept all the same (#368; a SIGKILL
to an empty group is ESRCH, harmless); otherwise it is withheld and the run
says so (`note: process-group: N processes left after SIGTERM, SIGKILL withheld (the group could not
be proven the worker's)`) — that withheld record also covers members that turn up only after a scan
that could not prove the kill safe, so they never read as `survived SIGKILL` (#368). When the
survivors themselves cannot be counted (the process listing unreadable), the note says so:
`note: process-group: processes left after SIGTERM, SIGKILL withheld (the process listing could not
be read)` (#368).

## Cost notes from real runs

- **Cache TTL.** A `claude -p` worker on a subscription login writes its cache with the 1-hour TTL by
  default, which costs 2x base input. An API key defaults to 5 minutes, at 1.25x. A worker's calls
  follow each other within seconds, so the launcher sets `CLAUDE_CODE_PROMPT_CACHE_TTL=5m` for the
  worker. On two measured runs the 1-hour writes were 25-45% of the cost; at 5m they cost about 40% less.
- **Tools are the base now.** With instructions excluded, most of a worker's first call is tool schemas.
  Bash, Edit, Write and WebFetch are large. Give each profile only the tools its task class uses.
- **Pre-approve harmless read commands** (`ls`, `cat`, `pwd`) in coding profiles. Each denied call is a
  wasted API call.
- **Research workers** grow with every fetched page: a docs task peaked at 99.5k tokens, and the
  WebFetch summaries cost another 16%. Give exact URLs and split research by source.
- **Keep the orchestrator short-lived.** Its long history is re-read on every one of its turns, so it is
  easily the most expensive part. Let a `review` worker check a worker's result, and read only verdicts.
- **Other providers' runtimes misprice.** Claude Code prices a GLM model through z.ai's endpoint at its
  own guess ($0.0200 where the list price was $0.0074 in one run), and opencode prices coding-plan models
  at 0. The launcher prices every call with the price book; the runtime's figure is shown only when it
  differs by more than 5%.
- **Claude Code's stream undercounts output.** Its `assistant` events repeat the output count from the
  start of a message; only the `message_delta` of `--include-partial-messages` carries the final one.
  The launcher reads that, which matched Claude Code's own cost to the cent. z.ai's endpoint sends
  every count in the delta and zeros at the start; the meter keeps the largest value of each field.

## What is recorded

`.lean-worker/runs/<stamp>-<name>/` holds:

- `task.md`
- `system.md`, the notes the worker actually received (the worker reads them through a content-addressed path `<runs-root>/system/<sha12>.md` that stays the same across runs of identical content, so Anthropic's prompt cache survives a repeat; opencode prints the instructions file's path into the system prompt, and a per-run path breaks it)
- `command.txt`
- `stream.jsonl`, the worker's JSON output (Claude Code's token-by-token deltas are left out)
- `settings.json` (claude runtime, lean mode) or `opencode-config.json` (opencode runtime)
- `wrapup.json` when the wrap-up fired, and `hook.log`, one line per hook check
- `summary.json`
- `report.md`, the worker's own report with the launcher's evidence block appended (a `## Evidence (written by the launcher)` section: the run's status, exit code, terminal reason and duration, the gate's results, the files the run changed, the files the launcher could not read, the files of the repository's own git metadata the run changed and the processes the worker left behind). The last Evidence block in report.md is the launcher's; anything above it is the worker's text.

`.lean-worker/runs.jsonl` gets one JSON line per run, recording:

- profile, runtime, provider, model (and why it was picked from the chain), effort and billing;
- status, turns, and API calls (deduplicated by message id);
- cost as metered with the price book, and the cost the runtime reported, if any;
- budget, wrap-up threshold, whether it fired, and hook checks;
- the input / cache-write / cache-read / output / thinking token split;
- first-call and peak context, the first call's cache-read tokens, and the cache-read share of the first call (3 decimals);
- quota before and after the run, and the percentage it used, on a subscription with a quota adapter;
- the next model the run offered (`escalate_to`), if any;
- the write scope, the files the run changed in the git working tree, and those outside the scope;
- the verdict over the repository's own git metadata (`git_metadata_verified`: true when the launcher knows the run left the config and the hooks alone, false when it knows it changed them or could not tell), in a git working tree; a workspace really outside git (git ran and found no repository, or no `.git` entry exists along its path, and none appeared during the run) has no metadata to watch, and the field is left out there; when git could not tell (not started, a timeout, a refusal, a broken repository) the field is false (#358);
- the worktree the run owned (`worktree`: its path, its branch, whether it was removed or kept and why), when it had one;
- the evidence lines (`evidence_lines`): the same facts the report's evidence block carries, one string per line.

Each row carries `schema_version` (currently 1). Fields may be added within a version. The version goes up
when a field changes meaning or is removed. Rows written before the field existed count as version 0: the same
fields, without `schema_version`, `escalate_to` and the write-scope fields. Other tools read the ledger
directly, or its aggregate with `stats --json`: per profile and model, runs, successes, wrap-ups,
escalations, cost, cost per success and quota % per run.

## Verification status

Checked on 2026-09-29 with Claude Code 2.1.284, opencode 1.18.32 and .NET SDK 10, on Linux (Fedora).

**Tested on Linux:**
- the launcher builds with no warnings; 48 unit tests (`dotnet test --project tests/LeanWorker.Tests`): pricing,
  stream parsing for Anthropic, z.ai and opencode (including permission denials and cut-off sessions), the
  meter, quota parsing, the key-routing guard, the write scope, the profile templates and `stats`;
- `tests/acceptance.sh`, 25 checks with real workers (about $0.65 list price in total, most of it one
  deliberately overpriced case), all passing:
  - wrap-up, continuation and continuation of a continuation on Claude Haiku (subscription login);
  - the meter matching Claude Code's own cost within 5% (to the cent in practice);
  - `--keep-hooks` loading a project hook, and the default keeping it out;
  - wrap-up off, a price change without a rebuild, and the unknown-model policy;
  - GLM-5.3 on z.ai's GLM Coding Plan, in the claude runtime (Anthropic-compatible endpoint) and in
    the opencode runtime, including wrap-up and a cross-runtime continuation;
  - the quota command and the chain fallback over a quota threshold;
  - an opencode permission denial, model traits, the write scope, `stats --json` and `cost`;
  - run and scratch paths containing a space;
- `install.sh` into a sandbox home and project, for Claude Code
  and opencode orchestrators, user and project scope, with the permission and delegation-rule steps, and
  a re-run that duplicates nothing: `tests/installer-test.sh`, 8 checks;
- an opencode orchestrator (MiniMax-M3, Claude Code skill import off) finding the project-scope skill in
  `.opencode/skills` and launching a worker through it (2026-09-30);
- the hook's overhead: about 60 ms per tool call.

From earlier checks, still valid: lean mode keeps the project's CLAUDE.md, AGENTS.md and
`.claude/rules` out of the worker (codeword probes), and `--keep-claude-md` brings them back.

**Not yet tested:**
- MiniMax quota in the CN region (the international endpoint was verified on 2026-09-29);
- a `--bare` run with an API key;
- DeepSeek end to end (its prices and endpoint ship from its documentation). MiniMax-M3 on the
  Token Plan runs as a worker in both runtimes (2026-09-29/30; acceptance cases 11 and 12 with
  `LW_OPENCODE_MODEL=minimax-coding-plan/MiniMax-M3`).

## License

MIT
