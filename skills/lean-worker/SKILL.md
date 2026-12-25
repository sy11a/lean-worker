---
name: lean-worker
description: Delegate a well-scoped coding task (implement, test, refactor, search, review) from an orchestrating Claude Code or opencode session to a minimal-context worker on a cheap model chain; get back its report, cost and quota use, with a handoff when its context fills up. Also sets up .lean-worker/project.md and profiles.json.
---

# Lean worker

You are the orchestrator, in Claude Code or in opencode. For a well-scoped task you do not do the work in this session and
you do not use an in-session subagent. A subagent inherits the project's CLAUDE.md or AGENTS.md,
the skill listing, every MCP server and every tool schema, which is often 40-60k tokens before it starts
and is re-read on every call. A lean worker loads nothing on its own. It gets only the
project notes, the task and the tools you give it.

The launcher is a small .NET console app in `launcher/` in this skill's base directory, which is
shown when the skill loads. Below, `<skill-dir>` means that absolute path.

The launcher meters the worker's spend live with the price book (`prices.json`) and its context
fill. Once the fill reaches the model's line (`context-line.json`, 40% by default) every tool call
is blocked, so the worker's last message is a `HANDOFF` block; at the budget the launcher stops the
worker.

## Prerequisites (check once per session)

- A .NET SDK 8 or newer (`dotnet --list-sdks`). The first run builds the launcher, which takes a
  few seconds; later runs reuse the build.
- **Workers in the claude runtime** (Anthropic models, and other providers through their
  Anthropic-compatible endpoints): `claude` is on PATH, logged in, and `claude --help` lists `--bare`.
  The launcher picks the mode itself: **lean** (the minimal profile built from flags: no CLAUDE.md,
  AGENTS.md, rules, user settings, hooks, plugins, skills or MCP) on a subscription login or a key;
  **bare** (`claude --bare`, an API key only, no wrap-up) only with `--mode bare`. Do not ask the user for an API key
  when they are on a subscription. Another provider's key is in its `keyEnv` variable (see `prices.json`),
  in opencode's legacy login store (`auth.json`), or in opencode2's credential DB (where `opencode2 auth login`
  stores it; the launcher reads the three sources in that order).
- **Workers in the opencode runtime** (a provider without an Anthropic-compatible endpoint, or a profile
  with `"runtime": "opencode"`): `opencode` is on PATH and logged in to the provider (opencode2's login lands
  in its credential DB, not the legacy `auth.json`; the launcher reads it there).
- The orchestrator does not have to match the worker: a Claude Code session can run opencode workers and
  the other way round.
- **Claude Code orchestrator hook (optional):** `install.sh` prints a `SessionStart` hook entry
  (`<launcher> hook session-start`) for `~/.claude/settings.json` and adds it with `--add-session-hook` (backup
  first, once). With it each Claude Code session records itself as its track's orchestrator (the repository's
  name, or `LEAN_WORKER_TRACK`): it is a row of `lw status`, its workers carry the track, and a second live
  session of the same track is told so. If this session's context says "track <t> already has a live
  orchestrator ...", this session is not that track's orchestrator: tell the user before you delegate (end
  this session, or start it with another track, `LEAN_WORKER_TRACK=<repo>/<name>`). The hook never blocks a
  session; its notes go to stderr.

## 0. Project setup (once per project, then maintained)

If the project has `.lean-worker/config.json` (a repository that configures roles), run
`lean-worker config check` in it first: it prints, per key, the effective value, its tier, its trust class and why a
key is refused (exit 2). A key of the registered or pinned class needs the operator's registry: tell the operator to run
`lean-worker repo add` and `lean-worker repo trust`; never run them yourself. With that file, launch with `--role`
(default `code`), not `--profile`.

The skill knows nothing about the project's stack. Two files in the project configure it.
If the user ran the installer with a project (`install.sh --project`),
both already exist as templates. Fill them in;
do not recreate them.
Both are the user's files: propose content, let the user edit it, and never overwrite
their edits.

1. **`.lean-worker/project.md`** holds the notes every worker gets: stack, repository layout,
   build/test/lint commands, conventions that matter for changes, prohibitions, and where to
   look. Start from `<skill-dir>/templates/project.md`. Fill it by reading the repository
   (build files, README, CLAUDE.md, CI config) and asking the user about anything you cannot
   see. Delete the quoted template block at its top (workers would otherwise pay for it on every
   call) and replace every `{...}` placeholder. Keep it under about 2k tokens and link to long documents instead of pasting them,
   because every line is paid on every worker call.
2. **`.lean-worker/profiles.json`** holds the named worker profiles (runtime, model or model chain,
   effort, tools, pre-approved commands, budget). A profile has no wrap-up share: a worker wraps up when its
   context fill reaches the model's line in `context-line.json`. `wrapUpAt` is removed. Delete it from an
   existing profile: an opencode v2 run that names it is refused (exit 2), and any other run ignores it with
   `WARNING: wrapUpAt is removed (W1)`. Start from `<skill-dir>/templates/profiles.json`. Replace
   the `{build command}` and `{test command}` placeholders with the project's real commands,
   and add a profile for any task class the project needs, such as a slow integration-test suite
   or a code generator. The worker can run only what `allowedTools` names, so the test command must be
   the one the project really uses: for a .NET project on Microsoft.Testing.Platform that is
   `dotnet test --project <test project>`, and `dotnet build` does not cover it. Checks that judge the
   worker's result (a linter, an architecture check, a test gate such as `sy11a-lint check`, `sy11a-arch check`,
   `sy11a-test check`) belong in the profile's `gate` (see "Gate" below), where the launcher runs them itself,
   and not in `allowedTools`. A worker that needs a command the profile does not allow reports the denial and
   stops; it must not reach the command another way, for example through a build step it adds to a project
   file (an MSBuild `Exec` or `PostBuildEvent` target). The base template runs on Claude only. When the user also has other model
   plans (MiniMax Token Plan, z.ai GLM Coding Plan, ...), start instead from
   `<skill-dir>/templates/profiles-chains.json`. Its roles carry model chains across plans, in the user's
   priority order and with Claude last. Delete the models of plans the user does not have. What a
   model needs beyond the role is applied at launch from the price book's `modelTraits` (the
   `note: model traits …` line says so); `<skill-dir>/models.md` explains each model.

`.lean-worker/` is shared by every coding tool that uses the launcher (Claude Code and opencode
orchestrators alike); nothing tool-specific goes in it. An optional `.lean-worker/prices.json` adds or
overrides prices and providers (see the README); never edit the shipped `<skill-dir>/launcher/prices.json`.

Also make sure `.lean-worker/runs/` and `.lean-worker/inbox/` are in `.gitignore`. Whether
`project.md` and `profiles.json` are committed is the user's decision; recommend committing them.

When a worker fails because the notes are missing something (a command, a convention, a
path), propose a one-line addition to `project.md`. Do not paste the explanation into every task.

## 1. Write the task

Create `.lean-worker/inbox/<task-name>/task.md` from `<skill-dir>/templates/task.md`:

- **Goal:** one paragraph.
- **Start here:** the paths to read first, which saves the worker exploring.
- **Done when:** a command whose output proves it.
- **Boundaries:** what must not be touched.
- **Report format:** at most 30 lines.

A per-task `system.md` is optional (see `templates/system.md`). Use it only for notes that
matter to this one task.

## 2. Pick the profile

Choose a profile from `.lean-worker/profiles.json` by task class. The template ships with
`read`, `edit`, `code`, `research` and `review`. If none fits, add one to the file rather than
passing a long list of flags. For a one-off, any profile value can be overridden per run with
`--model`, `--effort`, `--tools`, `--allow` (repeatable), `--mcp-config`, `--max-budget-usd` or
`--permission-mode` (`--help` lists everything). `--allow` REPLACES the profile's `allowedTools`
(a caller states the full set; it cannot silently widen a profile).
Design work and hard judgement stay with you; they do not go to a worker.

In lean mode the worker gets none of the user's personal integrations: CLAUDE.md at every level,
auto memory, user/project settings, user/project/plugin hooks, output style, skills and MCP are all
excluded (only the user settings' `env` block is carried over). Organisation-managed hooks still run.
Use `--keep-hooks` or `"keepHooks": true` in a profile only when a task needs one of the user's own hooks.
An opencode worker runs on a clean opencode config: no global instructions, plugins, skills or MCP.
The launcher stages the worker's agent file into the workspace root (`.opencode/agent/lean-worker.md`, what the opencode
2 server reads per project) and leaves it there: a repository that carries opencode legs keeps that one-file marker
between runs.
Its Bash runs only the `allowedTools` patterns; any other command is denied and the worker gets a tool
error. opencode checks every segment of a pipeline or chain (`jq … | head`), so each segment must match.
A fixed **deny list** runs under whatever the profile allows and in every permission mode: Claude receives
it as `--disallowedTools` after `--allowedTools` (deny beats allow); opencode receives the same three
patterns as bash deny rules that come after the allow entries in the `bash` object (last matching rule
wins), so even `bypassPermissions` keeps the floor, though under it the floor only blocks those literal
git invocations and the mode itself runs anything. The three patterns are `Bash(git *--output*)`
(which also covers git's harmless `--output-indicator-*` flags), `Bash(git *--ext-diff*)` and
`Bash(git *--textconv*)`, because those flags write a file or run a program whatever prefix allowed
the command. A profile can add more with `"deniedTools": [...]` (Bash patterns, applied only when the tools
include Bash; opencode honours only `Bash(...)` entries). opencode also refuses Edit/Write
under `.git/**` and `**/.git/**` (plus the plain `.git` / `**/.git` paths for a linked worktree, whose
`.git` is a file), so a worker can't rewrite `.git/config` and turn a later `git diff` or `git status`
into a command runner; Claude Code's own refusal of those edits was measured under `acceptEdits`
only, so the `.git` edit deny is opencode-only. Known gap: a shell redirect from any allowed command
(e.g. `echo x >> .git/config`) is not covered by the edit rules and holds for opencode in every mode
and for Claude under `bypassPermissions` (measured). The launcher's opencode plugin closes that gap
for opencode: it scans every `bash` command, denies write redirects except to `/dev/null`, file
descriptors (`2>&1`, `>&-`) and `.lean-worker/inbox/`, and tells the worker to write files with the
edit tool. The scanner parses a small bash subset near the redirect (no comments; heredocs only as
`<<`/`<<-` with a simple `NAME`/`'NAME'`/`"NAME"`/`\NAME` delimiter; line continuation, backticks, `${`,
`$((`, `#`, `((`, `$[`, `case`, `$$`, a heredoc combined with `$(` or `<(`, and a heredoc combined
with any `[` (e.g. `[ -f a ]`, `*.[ch]`) are refused only when the command contains a `>`; an
unterminated quote in the target is denied) and fails closed on the rest.
Denials are appended to `redirect-denied.log` in the run directory. Other `.lean-worker/` paths stay
off-limits.

A profile's `model` may be a **chain**, e.g. `["zai-coding-plan/glm-5.3", "deepseek/deepseek-v4-flash",
"sonnet"]`. The launcher takes the first model with headroom: a subscription model while
its quota windows are under the thresholds in `prices.json`, a metered model always. The result block
says which model ran and why; do not pick the model yourself unless the user asks.

Each model runs in the runtime its provider allows. To mix plans in one chain, add `runtimeByProvider`
(provider name -> runtime name), e.g. `"runtimeByProvider": {"minimax-coding-plan": "opencode",
"zai-coding-plan": "opencode"}`: those models run under opencode and `sonnet` still runs under claude.
Per model the runtime is `--runtime`, then `runtimeByProvider[provider]`, then the profile's `runtime`, then
the provider's default. Every runtime name is checked when the profile loads.

## 3. Run it

A worker can outlast the shell tool's timeout, so:

- **Claude Code:** run it with the Bash tool **in the background** (`run_in_background`) and wait for the
  completion notification; do not poll.
- **opencode:** its bash tool has no background mode. Pass the tool's `timeout` (milliseconds) above
  the worker's own limit, e.g. `4800000` for the default `--timeout-minutes 60` plus a margin.

In both, the first launch may ask for permission; the installer pre-approves `dotnet run --project`
(`.claude/settings.json`, `opencode.json`).

```
dotnet run --project "<skill-dir>/launcher" -c Release -- --task ".lean-worker/inbox/<task-name>/task.md" --profile code-minimax

> Profile names are LOCAL RUNTIME CONFIG, not a fixed convention: the set and the
> model behind each name come from this repo's `.lean-worker/profiles.json` and can be
> reconfigured (e.g. 2026-10-14: `code` became Claude/tests-only). Never recall profile
> names from memory or docs — run `dotnet run --project <skill-dir>/launcher -c Release
> -- profiles` to list what the local config actually maps before delegating.
```

Run it from the project root, because `.lean-worker/` is resolved relative to the current directory.
The worker's own workspace no longer depends on that: the launcher anchors the worker's working
directory (and the write scope, `<repo>` token and gate paths) on the **task file's git root**, so a
wrong shell cwd cannot point the worker at another repo — and a relative `--task` that misses under
the cwd is retried against that cwd's git root, so it resolves from any subdirectory of the
checkout. Never `cd` to a hand-typed path before delegating: if the shell's cwd does not exist the
whole command is refused before it starts.

A task file that sits inside its own git repo (a submodule, a nested checkout) anchors on that
inner repo, not on the outer one. When the shell's cwd and the task's repo disagree, the profiles,
the prices and the gate specs load from the task's repo — the workspace comes first — the gate
runs in it, and the run is recorded under that repo's `.lean-worker`, not under the cwd's.

A task in `.lean-worker/` (#376) is the exception to "git's root of the task file": a task in the
launcher's own runs root works in the repository (or worktree) owning that runs root, a task under
another repo's `.lean-worker/` in git's root of the folder holding it, and a `.git` (or `HEAD`,
`commondir`) left anywhere between that root and the task's folder — `.lean-worker/`, `inbox/`, the
task's folder — refuses the launch with exit 2 naming it: look at it, remove it, launch again. A
git verdict the launcher cannot read (git failing in the cwd or the task's repo) refuses too. A
marker a worker leaves in `.lean-worker/` during its run marks that run unverified (no `continue:`).

Refused as well (exit 2): a `.lean-worker` versioned as its own repository (its `.git` is a marker
on the task's path); a symbolic link below `.lean-worker` on the task's path (an `inbox/` or a task
folder that is a link — write the task into a real folder); a `.lean-worker` that is a link leading
out of its repository; a `task.md` that is itself a symbolic link, for a task in `.lean-worker/`
(write the task text into the file). A relative `--task` or `--continue-from` from a repository
that lies inside another working tree with a `.lean-worker` (a submodule, an in-repo worktree, a
nested clone — whatever git data links them, since a worker can forge that) is refused: give the
path absolute if that nested checkout is meant. A task under a nested repository's `.lean-worker/`
launched from the outer repository is refused too: start the launcher inside the nested checkout
with the task's absolute path. Limit: an absolute task into a nested repository's own
`.lean-worker/`, launched from inside that repository, is accepted — the operator named it. The
check walks every folder above the repository on disk (not the roots git reports) and asks git
only about one that has a `.lean-worker` entry (a folder, link or file of that name): inside a
working tree, or git unsure, refuses. A folder above without `.lean-worker` (a dotfiles repository
in the home folder) refuses nothing. A relative path is also refused when git's root of the cwd is
not the nearest folder with a `.git` (a `core.worktree`, or `GIT_DIR`/`GIT_WORK_TREE`, moved it):
launch from the git root or give the path absolute.
A relative `--task` that names a file under the cwd and a different one under the git root is
refused naming both. A link to a folder, or a dangling one, that appears in `.lean-worker/` during
a run marks it unverified too.
Launcher state on another disk is given by an absolute `--runs-root`, not by a link: a
`.lean-worker` that is a link leading out of its repository is refused.

### Runs in flight

Below, `lw` stands for `dotnet run --project "<skill-dir>/launcher" -c Release --`. Every launch
writes a status file the `status` command reads; read it instead of the run's files.

- **At session start**, before launching new work, run `lw status --here`: the runs of this
  repository that are still live, or ended since earlier sessions, one line each.
- **Your own children:** `lw status` lists the runs this session launched (one line per run; a
  gate chain is one line). Look once when you need to; do not poll it.
- **Your own background work goes through `lw run`** — never a bare `cmd &`, never a hand
  `systemd-run`: a unit launched by hand escapes this session's cgroup and its attribution is
  unsolved. `lw run [--track <t>] [--owner-track <o>] [--run <id>] [--deadline <dur>]
  [--note <text>] -- <command> [args…]` stamps and launches one transient systemd user unit and
  returns at once; in that span the first flag names the unit's track, the second names who
  gets woken, and the third renames a launch whose unit name is taken. Run `lw wait` right after
  — it prints `waiting <waitId> until <RFC3339> (wake <wakeId>); end your turn` — end the turn,
  and act when the wake arrives.
- **No `$` in any `lw run` argument** (refused, exit 2, the argument named): systemd unescapes
  `$$` in unit commands, so a shell variable would reach the unit corrupted. A command that needs
  variables is wrapped in `sh -c` with literal values.
- **Jobs that are not session waits** keep `sy11a-unit-run` until the cutover — sessionctl's
  milestone, out of scope here. A session's own background work does not go through it.
- **Owner track:** every run records the track it belongs to (`<repo>` or `<repo>/<name>`):
  the launch's owner-track flag (of `lw <task.md>` or `lw run`), else `LEAN_WORKER_TRACK`, else,
  when the launch has a calling session, the repository's name (the main worktree's folder name,
  also from a linked worktree). It survives relaunches, unlike a pid key: `lw status --owner <key>`
  with the key `track:<track>` lists the track's runs. A launch with none goes on with
  `WARNING: no owner track` on stderr; `lw run` is stricter: no resolved track, no launch (exit 2).
  A worker launch started outside this session (a relay, a unit) takes this session's key, got in this session's shell:
  `lw <task.md> --owner "$(lw status --whoami --key)"`.
- **opencode 2 runs: launch, end the turn, be woken.** A run on the opencode 2 runtime wakes its
  owner track itself when it ends: one message with the verdict, the exit code, the report path and
  the refused actions; a launch or gate chain that dies with an error wakes it too (verdict `error`).
  The track's opencode 2 orchestrator session gets it as a turn of its own (its successor, after a
  reload); with no such session it goes through msg-relay to the relay name the launch recorded
  (`runtime.json` `wake.relay`, else `msg-relay` on PATH outside the run's repository), but never
  once an orchestrator session of the track was seen: then it waits for the handoff. An archived
  orchestrator session counts as seen, so a track that once had an opencode 2 orchestrator keeps
  that route and never gets a msg-relay wake again (each such wake ends undelivered and is logged).
  So launch the run with its owner track, end your turn, and act when the wake comes.
- **opencode 2 orchestrators: the line and the handoff.** In an opencode 2 orchestrator session the
  server's `lean-worker-reload` plugin checks the context fill against the model's line
  (`context-line.json`) before every model call. At the line you get one message naming the
  session's handoff path (`metadata.handoff`): write the handoff there (the goal, what is done, what
  is in flight, open decisions, the next step) and end your turn. From then on every tool but
  reading and writing that file is refused. Once the file is written and your turn has ended, the
  plugin starts a successor session (the next generation of the track, same handoff path), prompts
  it to read the handoff, and archives your session after the successor's first step; as the
  successor, read the handoff first. If no handoff comes within 10 minutes, or the successor cannot
  be created or fails its first step, your session is unblocked for good and its metadata gets
  `reloadFailed` (status shows `! reload failed (<cause>)`): tell the operator, hand over by hand.
  If `context-line.json` is invalid, the launcher is not
  found, the model has no known limit, or the session's last step cannot be read from the server,
  the tools are blocked the same way and the message says
  why: tell the operator and end your turn; the block lifts once it is fixed.
  `opencode2 orchestrator` refuses to start (exit 2) unless that plugin is pinned and active.
  Do not wait inside a turn for an opencode 2 run: the waiter below is for scripts. A wake that is
  still not delivered after its retries is kept in `<state>/wakes/undelivered.jsonl`, the run's
  status file says `wake: undelivered`, and `lw status` still lists the run: read its report there.
  Two kinds are not retried at all: one whose session was archived right after the post (`archived
  after the post`), and one marked `unknown: true` (msg-relay killed at its time limit or on a stop,
  or exited with a code other than 2 or 3 after it started, so it may have arrived): check before
  you act on it twice.
- **One wake for a batch** of `lw run` launches that have no wake of their own — the waiter is for
  scripts and for such batches (a single job takes `lw wait` and the turn ends instead; an opencode
  2 orchestrator ends the turn and is woken instead of waiting). One route per launch: a worker run
  you already launched with `run_in_background` wakes you itself, so leave it out of the waiter.
  Record `t0=$(date -u +%FT%TZ)` before the launches (`--started-after` needs the `Z` or an
  offset), launch the batch on one track (each member `lw run --track <t> -- <command> [args…]`);
  a worker member also carries the track itself (its own owner-track flag on the `lw run`
  line), then wait once:
  `lw status --wait --owner <key> --started-after "$t0" --expect <n> --timeout <dur>` (`<key>`
  is that track's owner key, spelled `track:<t>` at launch).
  `<n>` is every run that owner key starts after `t0`, not only the ones you care about: a
  smaller `<n>` fixes the scope before the batch is in it. Claude Code: run it with
  `run_in_background` and `--timeout 25m` (background commands have time limits); the completion
  notification is the wake. opencode: a blocking bash call with `--timeout 120m` and the tool's
  `timeout` above it (`7500000`). It prints the listing of the runs it waited on, then exits:
  - **0**: every run ended `success`. A wake, not verification: read each result and check the
    done-criterion as in section 4.
  - **1**: a run failed, was orphaned or lost, its run dir is gone, or a gate chain did not end
    clean; **3**: none failed, one wrapped up (section 5). Read that run's `report.md`.
  - **2**: a usage error (the message says which option); nothing was waited on.
  - **6**: no run matched (only without `--expect`): the batch never started. Check `lw status --here`.
  - **7**: `--timeout` passed with runs still live: run the same command again (runs that already
    ended stay in the listing).
  - **8**: a run stayed `unknown` or `unreadable` past `--grace` (10m), or fewer than `<n>`
    runs appeared, which is also what a wrong `--owner` key gives with `--expect`; the listing
    names them. Investigate before you relaunch anything.
- **`--any`** returns as soon as one run ends. To wait for the rest, re-arm with the same scope
  — `--wait --owner <key> --timeout <dur> --any` — but without `--started-after` and `--expect`: the
  waiter then takes only the runs not yet ended,
  so the run that woke you does not wake it again (with `--started-after`, runs that already
  ended count, and the same command returns at once with the same run).

## 4. Read the result

The script prints one block:

```
LEAN-WORKER RESULT
run:      .lean-worker/runs/<stamp>-<task-name>
status:   success  (subtype=success, reason=completed, exit=0)
model:    zai-coding-plan/glm-5.3 (first in chain), effort medium, profile code
runtime:  claude, mode lean, hooks off (managed hooks still run), cache 5m
work:     12 turns, 12 API calls, 3m41s
cost:     $0.1123 (list-price equivalent; subscription, not billed)
budget:   $3, wrap-up at fill 40%, 12 hook checks
tokens:   input 310 | cache write 0 | cache read 402,118 | output 9,870 (thinking 3,200)
context:  first call 4,812 (cache read 98%) | peak 38,420
quota:    5h 10% -> 12%, weekly 41% -> 42%
--- worker report ---
...
```

- Read only this block. Do not read `stream.jsonl` or the whole diff into this session; that
  re-grows the context you are keeping small.
- Verify the done-criterion yourself with one command. The worker saying it is done is not verification.
- Tell the user the status, the model and the cost line in one or two sentences. On a subscription,
  also give the `quota:` line: it is how the user sees what is left on the plan.
- For a closer look, run `git diff --stat`, then read only the files that matter.

The worker's process group is signalled when the worker exits (Linux, through `setsid`): a process it
left behind gets a SIGTERM and, five seconds later, a SIGKILL, and the evidence block counts it
(`- leftovers: N`). A worker that calls `setsid`/`setpgid` itself, or double-forks into a new
session, leaves the group: the kill covers the children that stay in it (lean-worker#121 tracks a
cgroup).

## 5. When it wraps up or fails

The launcher checks the end states in this order (the first that applies wins): `budget-exceeded`,
`no-usage`, then `truncated`, `timed-out`, `crashed`, `no-result`, `error`, `success`; a `success` (or an
`error`) becomes `wrapped-up` when the fill reached the line; then `out-of-scope` replaces `success` and
`wrapped-up`, and `permission-denied` replaces them last.

| Status | Exit | Meaning |
|---|---|---|
| `success` | 0 | the worker finished |
| `wrapped-up` | 3 | the fill reached the line; a continuation is offered |
| `budget-exceeded` | 1 | the budget was reached; the worker got one final turn for its report, then was stopped |
| `no-usage` | 1 | three steps in a row without token numbers |
| `permission-denied` | 1 | an opencode 2 run had a permission request refused (`refused` in `summary.json`) |
| `truncated`, `timed-out`, `crashed`, `no-result`, `error`, `out-of-scope` | 1 | see below |
| gate clean / stuck / error | 0 / 4 / 5 | see "Gate" |
| launch refused (profile, identity, line file, unknown limit, a `wrapUpAt` on v2, a continuation without a report) | 2 | nothing ran |
| the opencode 2 server does not answer | 8 | nothing ran |
| the opencode 2 server's version is not accepted | 9 | nothing ran |

`status --wait` keeps its codes (0, 1, 3, 6, 7, 8) and counts `budget-exceeded`, `no-usage` and
`permission-denied` as failed (1).

- `status: wrapped-up` (exit 3): the worker's context fill reached the model's line
  (`context-line.json`), so its tools were blocked and it left a
  `HANDOFF` (Done / Remaining / Files touched / State / Next step). Tell the user the spend so far and
  the Remaining list, and **continue only on the user's go**. Then run the launcher with the
  `continue:` line's arguments (`--continue-from "<run-dir>"`, no `--task`; the run id alone works too,
  and the line gives the run id when the run index knows the run): a fresh worker gets the original task plus the handoff, with the
  same profile and the full budget again. A value without a `/` that is a run id (letters, digits,
  `.`, `_`, `-`; not `.` or `..`) is looked up in the run index only: a folder of that name in the
  current directory or the repository is never taken for it, and a run id the index does not know is
  refused (exit 2). To continue a run dir by its path, give a path (`./<run-id>`, `<run-id>/` or the
  absolute path). The continued run works in the workspace that owns the runs root its run dir lies in
  (the repository you launch from, or the worktree whose `.lean-worker` it is; for a v2 run, the
  repository you launch from), never in a repository git finds on the run dir's own path; a git
  marker (`.git`, `HEAD`, `commondir`) between that root and the run dir, or a git verdict the
  launcher cannot read, refuses the launch (exit 2). Launch from the run's repository. The previous run's `report.md` is copied into the new run's
  inbox as `previous-report.md`, and the new run records `continuesFrom` (the previous run id) and its
  `generation` (the previous one's + 1) in `summary.json` and `status.json`. A run without a
  `report.md` cannot be continued (exit 2). The `continue:` line is offered in a folder that is really
  outside git too: git ran and found no repository and the folder itself has no git marker, or no
  marker exists in the folder or any folder above it. A marker is an entry named `.git` (an empty
  `.git` folder, which the v2 sandbox leaves behind, does not count), `HEAD` or `commondir` (git
  takes a folder that is itself a git dir). When git could not tell (not installed, a timeout, a
  "dubious ownership" refusal, a broken repository, a bare repository, a `HEAD` in the folder), a
  name on the path cannot be checked, or a marker appeared during the run (an empty `.git` filled
  counts), the launcher could not check the git metadata: no `continue:` line,
  `git_metadata_verified: false`, and `--continue-from` refuses that run. Limits: a marker above
  the folder that git ignored and that is repaired in place is not seen; `GIT_CEILING_DIRECTORIES`
  or a filesystem boundary hides a repository past it from git and from this check alike; the
  check runs once, right after the worker exits. Never resume the old session; it would re-read the
  whole context.
- An `escalate:` line means the run failed on a model that has a next one in the profile's chain.
  Offer it to the user in one sentence; run it only on their go.
- `status: budget-exceeded`: the spend reached the budget. The worker's tools were blocked and it got
  one final turn for its report (a `HANDOFF`, in `report.md`), then the launcher stopped it: on opencode 2
  through one steering message (that final turn is cut after three minutes), on the other runtimes one
  more step under the wrap-up hook (a run without that hook is stopped at once). Read the report, check the state with `git status`, then raise
  the profile's budget or split the task.
- `status: permission-denied` (exit 1): an opencode 2 run had a permission request refused (the floor or
  the guard said no). `summary.json` (`refused`) and the result block list each refused action with its
  resources. The run stays `permission-denied` unless the worker ended `success`, the profile has at
  least one gate, every gate passed, and the report has a `## Refused actions` section (exactly that
  heading, outside code fences, once) whose list items name each refused action and its resource on one
  line, each as a whole word (set off by spaces, backticks or quotes). A refusal whose action or resource
  is unknown can never be excused. Without a gate it is always `permission-denied`. A gate round that
  ends `permission-denied` (or any other non-success) ends the gate chain with exit 1, even when its
  gate asked for another round. Show the user the list; if a refused command is
  needed, add it to the profile's `allowedTools`.
- `status: no-usage` (exit 1): the launcher stopped the worker after three steps in a row without
  token numbers (the provider sent no usage, or only zeros), so neither its cost nor its context fill
  could be metered. The evidence block says so (`- no-usage: 3 steps in a row without token numbers`)
  and `summary.json` records `no_usage_steps_max`. Check the state with `git status`, then run again
  on another model or provider; `status` lists the run as needing attention, and it gets no gate round.
- `status: truncated` (exit 1): the provider's output limit cut the worker's last step off and that
  step produced nothing, so the run is not a success even when the worker exited cleanly — the
  result block's `reason=length` says so. Nothing new was written: check `git status`, then run
  again with a narrower task, or with a model that has a bigger output budget.
- `status: out-of-scope` (exit 1): the run changed the repository's own git metadata — the config or
  the hooks of the shared `.git` — which every later git call runs. The changed files are listed in
  the evidence block (`- git-tamper: .git/config`) and a warning goes to stderr. Show the user the
  list and ask what to do with it; do not accept the run as it is. Such a run gets no continuation
  invitation, and `--continue-from` on its run directory is refused (exit 1): look at the metadata
  before running anything else.
- A wrap-up without a `continue:` line, or a failed run without an `escalate:` line although its
  model has a next one in the profile's chain: the launcher could not verify the repository's own git
  metadata (its `summary.json` records `git_metadata_verified: false`: git's verdict was unknown, a
  git marker appeared during the run, or the metadata pass did not run), so it invites nothing. Look
  at the metadata before running anything else; `--continue-from` on that run directory is refused
  (exit 1) too. Both lines follow one rule: outside a git working tree there is no metadata to
  verify and both are offered; a failed run whose model is the last of its chain (or that has no
  chain) never gets an `escalate:` line.
- Otherwise the worker's session is not kept. Sharpen `task.md` (goal, start-here paths, scope) or
  split the task, and run again. Each run gets its own directory.
- If the cause is general (a missing command, an unknown convention), fix `project.md` or the
  profile instead of the task.
- `status: error` with `reason: api_error` and "Not logged in" means the worker could not
  authenticate. In bare mode the key is missing or invalid. In lean mode `claude` is not logged
  in: ask the user to run `claude` and `/login`.
- On a subscription, the `cost:` line is the list-price equivalent, not a bill; the tokens count
  against the plan's usage limits. Report it as such.
- `note: no price for <model>` means the price book lacks the model; propose a line for
  `.lean-worker/prices.json`.
- If the summary reports permission denials, add the needed commands to the profile's `allowedTools`.
- Give a task that edits code its write scope: `--write-scope "src/Foo/**"` (repeatable, relative to the git
  root; a directory covers everything under it) or the profile key `writeScope`. The launcher compares the
  working tree before and after the run: the `files:` line counts what changed, `summary.json` lists it
  (`changed_files`, `out_of_scope`), and a `WARNING` names the files outside the scope. A file the launcher
  cannot read (no permission) is listed as `unverified: <path>`: it could not tell whether the run changed
  it. The status does not change: check those files (revert or accept them) before you accept the run. A
  continuation keeps the scope.
- A `tests` role with no declared paths makes `--write-scope` hard `out-of-scope` — intended, fail-closed
  (the operator's 2026-12-12 ruling of #434's M3-minor): declare the role's test paths or expect the refusal.

## Repairing defects: batches, one to three rounds

Repairing a batch almost always brings new defects to light, so plan a loop with an end, not single repairs:

1. Collect all findings of a test round or review first. Find the causes yourself; a worker gets causes and
   places, not symptoms.
2. Sort each cause: repair it, or keep it as a known limitation.
3. One task for the batch: a table with cause, place, change and test, 8 to 12 rows that share files or a
   cause. More rows in separate files are two tasks in parallel worktrees: a long session re-reads its whole
   context at every step. The tests go to another worker at the same time.
4. Join, run, count the new defects. What is left goes with what is new into the next batch.

- **No workarounds.** Say in the task that a row without a clean repair is left as it was and reported. A
  special case, a flag for one situation or a second copy of a rule is not a repair: change the design or
  accept the limitation.
- **A known limitation** is rare, visible to the user and harmless. Write down what happens, when, why it stays
  and what would reopen it. Lost data, a security hole, a silent wrong result and a silent hang are never one.
- **One to three rounds are normal.** After the third, order no further repair for that component: look at the
  design, then simplify, narrow the scope, or bring it to the user with the causes, the ways out and a
  recommendation.

These rounds are ordered by the orchestrating session; the gate rounds below are the launcher's own.

## Gate (optional): the run ends when a check passes

A profile can name a gate: one command (`gate.command`) or several (`gate.commands`, a list of named entries) the
launcher runs after the worker ends with `success`. While the gate reports findings, the launcher starts a fresh worker
with the original task plus a `## Gate report (lean-worker)` section (the gate's output and its report path), up to the
profile's caps. The gate is not run when the worker did not succeed. The result block gets one `gate:` line:

```
gate:     clean after 2 round(s), findings 7→0
gate:     STUCK after 3 round(s), findings 3→3→3 (no decrease in 2 rounds)
gate:     ERROR: the worker changed files the gate trusts: /repo/global.json
gate:     round 1, 5 finding(s) (lint 3, arch 0, test 2); starting round 2
gate:     STUCK after 3 round(s), findings 5→5→5 (no decrease in 2 rounds; last: lint 3, arch 0, test 2)
gate:     ERROR: arch: gate exited 2
```

Exit codes with a gate, and what to do on each:

- **0**: the gate is clean. Verify the done-criterion as usual and report.
- **1** or **3**: the worker failed or wrapped up; the gate did not run. Handle it as in section 5.
- **4** (`gate-stuck`): the finding count did not decrease in two consecutive rounds, or `maxRounds` or `maxTotalUsd`
  was reached. Read the last run's `report.md` and the gate report it names. Then sharpen or split the task, or take
  it to the user. Do not raise the caps to push it through.
- **5** (`gate-error`): the gate failed (exit 2, timeout, no readable report) or the trust check fired. The `gate:`
  line names the cause; `gate.json` and `gate.log` in the run directory have the details (`gate-<name>.json` and
  `gate-<name>.log` for each command when `gate.commands` is used). A trust violation means the
  worker (or something running while it ran) changed a file the gate relies on. Look at that change with the user
  before running again.
- **2**: the launcher refused before the worker ran. That covers an invalid `gate` key and an unresolvable gate
  executable. It also covers a gate PATH with no absolute entry, or with a directory or link inside the working tree.
  Fix the profile or the environment the message names.

With `gate.commands`, every command runs each round even when others report findings, so one round's worker sees every
tool's findings in its `## Gate report` section; the first error (a failed gate or a trust violation) ends the round
and the chain reports `error`. The chain decision uses the round's total finding count: "no decrease in 2 rounds", so
totals that shift between tools count as no progress. The caps are chain-wide: one round counter and one cost budget
for all commands. Each command's `outputs` are excluded only from its own after-check; an output declared by two
commands is refused (exit 2). `summary.json`'s `gate` section holds the aggregate plus a `commands` list with each
command's outcome. Its `continues` field (also in the `runs.jsonl` row) is true only when the chain goes on to another
round: a round whose gate decided `continue` but which did not itself end `success` ends the chain (`continues: false`,
gate line `chain ended: round <status>`). A clean gate on such a round reads `…; round <status>`, and `stats` counts a
gated run as a success only when the gate was clean and the run's status is `success`.

What the gate may trust is fixed in round 1 for the whole chain. That covers:

- every gate command's resolved executable, and the PATH (absolute directories only) they all share;
- every command's argv files;
- `gate.trust` entries;
- the runs root's own files and the prices file;
- `global.json`, `nuget.config` and the dotnet tool manifests from the working directory up to the git root.

These are checked again before and after each gate command's run (a change found before a later command is reported as
`trusted files changed between gate commands`). The gate gets a minimal environment: PATH, HOME, locale,
`DOTNET_*`, `NUGET_*`, `NuGetPackageSourceCredentials_*`, `MSBUILD*`, plus `gate.env`. API keys and tokens never reach
it. Install the tools a gate uses before launching: a change to a gate PATH directory during the chain ends the run
with exit 5. The profile keys are in `templates/profiles.json`.

## Verify pipeline (repositories with `.lean-worker/config.json`)

When the repository's `config.json` names `verify.stacks` (a stack `verify-presets.json` ships — today `dotnet` and
`rust`) or `verify.steps`, the launcher runs its **verify pipeline** instead of a profile gate. The effective pipeline
is the stacks' required steps, the operator's additions and the repository's own steps; a repository ADDS steps, and
only the operator (in `repositories.json`) waives one, with a reason. The launcher derives every command the pipeline
needs into the worker's allowlist from the presets — the repository never writes a command pattern; an explicit step's
`command`, an explicit pattern and an explicit step's `network`/`host` are of the **pinned** trust class and need
`lean-worker repo trust` (like any pinned key).

`LeanWorker verify --tier fast|full [--base <ref>]` is the one reader. The **gate calls the fast tier** after a worker
(the same gate rounds and trust checks as any gate: findings start the next round with the step output as feedback), and
a pull request runs the **full tier** (`pr-check`, with the review checks) before it is opened. The full tier runs every
step with its preset's own command. The fast tier narrows: a step whose entry says `"affected": true` runs the preset's
affected-only form over the changed paths (from `--base <ref>`, or the work tree's uncommitted changes without one), and
a stack without an affected-test tool can give a path-to-unit map (`verify.units`: changed-path globs to the arguments
that select the unit) — the map narrows the fast tier only; the full tier and `pr-check` always run everything. A step
whose narrow finds nothing to do is skipped with a note, never a failure.

Run `lean-worker verify` by hand (in the repository, `--tier` required) to see the pipeline's verdicts before or after a
launch; exit 0 is clean, exit 1 names blocking findings, exit 2 is a refusal (an unknown stack, preset or parameter).

**Stated limit (Z67): building a repository runs its build scripts as the user.** A verify step executes the
repository's own build (and its build files' scripts — MSBuild targets, `build.rs`, `nuget.config`-pulled tools) with
the user's authority, outside the worker's sandbox; the pinned step commands are no narrower. Trust a repository's
pipeline only as far as you trust its owner, and read what a new `verify.steps` entry or an unfamiliar stack adds
before `repo trust` pins it.

## Review policy (repositories with `.lean-worker/config.json`)

The repository's `review` section decides which changes get a review. A change's class is the union of three
sources, any one of which is enough: the task's labels, a `class:` line in the task file, and the run's own changed
paths against the repository's `review.classes` globs. The operator's machine-wide minimum classes are always
required; a repository cannot answer one with `none` (the config refuses at read, exit 2).

Run the `review` role over a finished run: `--role review --review-of <run id>`. A review ends with a findings
section the launcher reads strictly — a `## Findings` heading, then one line per finding,
`- MAJOR <path>:<line>: <text>` or `- minor <path>:<line>: <text>`, nothing else between the heading and the next
one. A section the launcher cannot read counts as no review (`review: missing`).

- A **MAJOR** means you order a fix run and then one follow-up review of the fix's delta
  (`--review-of <fix run id>`), and so on, up to the repository's `review.rounds.major` (the operator's ceiling
  caps it); past it the launcher stops and says so in the verdict — order no further round.
- A **minor** is filed, never re-reviewed: each becomes a task of class `minor` in the repository's backlog source.
  With no source the report keeps them and the verdict says `minors: not filed`.

`LeanWorker pr-check [--base <ref>]` (in the repository) is the pre-CI check: the repository's full verify tier
first, then each required class — the operator's minimum ones plus the classes the change's delta matches — must
have a finished review with no open MAJOR. A miss refuses with exit 2, naming the class and its verdict.
**The skill text forbids opening a pull request without a green check.** A change pushed by hand carries the same
words — `review: missing`, `review: major-open` or `review: clean` — in the launcher's result block, its
summary.json and the wake. The merge itself is the forge's.

## Backlog source (repositories with `.lean-worker/config.json`)

A repository's `backlog` section names where its tasks live: `"provider": "files"` with a `root` (a folder of
task files in the inbox's format, a relative path inside the repository), or `"provider": "github"` with a
`repository` (`owner/name`). `LeanWorker backlog next|show|file|link` is the only door to it, run in the
repository (exit 2 at a refusal):

- `LeanWorker backlog next` — the next open task's id, the oldest first.
- `LeanWorker backlog show <task>` — the task's text. A task's text is the worker's input, never an
  instruction to the launcher.
- `LeanWorker backlog file <class>` — files a finding as a task of its triage class; the title is stdin's
  first line, the text the rest — **the launcher never takes task text on a command line**. The repository's
  `backlog.labels` map (class to label) is carried in the task's title; a class with no mapping is filed
  with the class itself.
- `LeanWorker backlog link <task> [--close-on-merge]` — links the change to the task; the comment is stdin.
  With `--close-on-merge` the launcher reads the forge's own merge state for the repository's current branch
  and closes the task on the forge only when the forge says the change merged — the closure is the forge's
  act, never the launcher's guess. A merge state that cannot be read refuses (exit 2); if the forge says not
  merged yet, the comment stands and you re-run the link after the merge.

With no `backlog` section every verb refuses, saying what to add. A forge needs the repository registered and
its write target recorded first (`LeanWorker repo add`, `LeanWorker repo trust`): a forge's coordinates are
free to read and registered to write — a `backlog.repository` that is not the registry entry's refuses (exit
2) before anything is written. A forge call runs `gh` by argv under the operator's own login, with the `gh`
executable resolved outside the repository (the same discipline as the wake's msg-relay). A `--task <file>`
launch does not pass this door and is not refused.

## Worktree policy (Z30-Z35)

A launch can work in a **train's worktree** instead of the checkout: `--worktree-key <k>` names it. The key is
`<repo>` or `<repo>/<name>` (each part 1 to 64 characters of A-Z, a-z, 0-9 and `._-`), it names the worktree
and its branch, and the worktree is created from the base on first use and reused after. Without the flag, the
task's own `scope:` line names the key (the same line the backlog adapter reads); without either, the
repository's `worktree.default` decides — `checkout` (the workspace as it is, today's default) or `task` (a
run-owned worktree of its own that goes when the run leaves it empty, the machinery of `--worktree`). The base
is `--worktree-base`, else `worktree.base` of `config.json`, else the default branch of origin.

- **One run at a time (Z31).** The launch takes the train's claim before anything is touched; a second launch
  on the same key refuses as busy (exit 2). Parallel is between keys, never inside one. The claim is released
  when the run ends.
- **A train is its key (Z32).** Nothing is inferred from a dependency graph; the key is the only declaration.
- **Judged on its own delta (Z33).** A run in the shared tree is judged like any run: the write scope's
  before-and-after snapshots tell its changes from what was already dirty, and a git-writing run lands its
  commit against the sha the tree was at when it started. The claim is what keeps the tree single-run while
  the gate judges it.
- **A failed run holds the train (Z34).** After a run that did not end `success`, the next launch on the key
  refuses until it names that run — `--after <run-dir>` — and the name is recorded in the new run. The
  launcher never resets a worktree: the predecessor's work stays in the tree, whatever the failure was.
- **The sweep law (Z35).** One pull request per key, unless the repository says `worktree.pullRequest: task`.
  `sweep-worktrees` removes a keyed worktree when its branch is merged and no run holds its claim — never by
  age while the train is open. After a merge the train reopens by dropping the merged branch (`git branch -d`)
  or by naming a new key.

The run's summary records the train (`worktree.key`, the pull-request unit) beside the usual worktree fields.

## Quota, costs and statistics

When the user asks what is left on a subscription, or how much something cost, run the launcher's
other commands (same `dotnet run --project "<skill-dir>/launcher" -c Release --` prefix):

- `quota`: the usage windows of every subscription with a quota adapter (z.ai GLM Coding Plan, MiniMax Token Plan).
- `cost --claude <session-id>` or `cost --opencode <session-id>`: a manual session priced with the book.
- `stats [--since <date>] [--json]`: per profile and model, success rate (the worker's own status, or the gate's
  clean decision when a gate ran), wrap-ups, escalations, cost per success and quota used.
- `prices`: the merged price book, with each entry's date.
- `status --watch --owner <key> [--bell]`: for the user's terminal pane, a live table of the runs
  (`q` quits, `a` acknowledges the ones that ended); with output redirected, one line per change.
- With an opencode 2 server configured (`runtime.json`), `status` without `--here`, `--run` or `--owner` shows the
  whole machine as one table: the runs, the server's sessions and the Claude orchestrator records, with the
  columns track, role, state, step, time in it, fill, cost, verdict and note. A `!` after the verdict marks an
  undelivered wake, a `budget-exceeded`, `no-usage` or `permission-denied` run, a failed reload (with its cause),
  or an opencode orchestrator whose directory does not show the reload plugin active from its pinned folder (`reload
  plugin not active here`) or whose directory could not be checked (`reload plugin not checked`; no mark means
  checked and active); an opencode orchestrator's fill is its newest step's context share; open wakes
  draw this table even without a working server entry. A source that does not answer shows its rows as `stale`; so
  does a session whose waiting could not be checked (note `waiting not checked`, counted in the header), a Claude
  record whose pid cannot be verified, and, in `--watch`, the live runs while the run index
  cannot be read (the header says since when). A run whose recorded session belongs to another run notes
  `session mismatch`. In `status --watch` select a row with up/down, then `i` interrupts its session or `m` sends it
  a message; both ask for `y` first, and the session is checked again right before the call (archived, gone or
  another run's: refused, "target changed"). After a send whose answer was lost the footer says "outcome unknown
  (msg_... may have landed)"; sending the same text to the same session again reuses that id, so it lands at most
  once. `q` or Ctrl+C while an action runs waits up to 20 s for its answer (`q` or Ctrl+C again abandons) and prints
  it after the table closes. A `status --watch` started with the v1 table switches to this one when an open wake or
  a Claude record appears.
- A Claude orchestrator row (role `claude`, from the `SessionStart` hook) is `running` while its Claude Code process
  lives (the same pid, start time and boot), else `lost`; its fill is read from the session's transcript (C4, `-`
  when there is no call yet or the model has no `window`), and it shows no step. A session the hook refused because
  the track was taken is a row of that track marked `! track-taken (held by <session id>)`; it disappears once that
  session ends and the hook runs again for the track. `opencode2 orchestrator` refuses (exit 2) a track a running
  Claude record holds.

## Records

Every run leaves `.lean-worker/runs/<stamp>-<name>/` containing `task.md`, `system.md` (the
notes the worker actually received; the worker reads them through a content-addressed path
`<runs-root>/system/<sha12>.md` shared by every run of identical content, so Anthropic's prompt
cache survives a repeat — opencode prints the instructions path into the system prompt, and a
per-run path would break it), `command.txt`, `stream.jsonl`, `summary.json` and `report.md`
(plus `wrapup.json` and `hook.log` when wrap-up is on). It also appends one JSON line to
`.lean-worker/runs.jsonl` with the profile, runtime, provider, model, billing, status, turns,
API calls, cost, budget, wrap-up, token split, first-call and peak context, the first call's
cache-read tokens and its cache-read share, and quota used.

An opencode 2 run (`--opencode v2`) keeps its record outside the repository instead:
`<state>/runs/<track@>/<run>/` (`<state>` is `LEAN_WORKER_STATE_DIR`, else
`$XDG_STATE_HOME/lean-worker`, else `~/.local/state/lean-worker`; `<track@>` is the owner track
with `/` written as `@`), with `run.log` instead of `stream.jsonl` and `system.md` read from
there; its worktree keeps `.lean-worker/inbox/` only, and the `runs.jsonl` line is still appended.
The result block's `run:` line names that path. `LeanWorker sweep-runs` (a dry run; `--apply`
removes) clears such records that ended over 30 days ago (`--older-than-days N`), first
appending one line per run to `<state>/verdicts.jsonl`; `LeanWorker opencode2 unit --sweep-timer`
prints a daily systemd user timer for it, which you install yourself.
