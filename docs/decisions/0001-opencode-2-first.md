# 0001. opencode 2 as the first runtime

- **Status:** accepted by the operator, 2026-11-29 (a grilling of 23 questions).
- **Evidence:** sy11a_investigations `opencode-2-first/article.md` (problems V1-V9, X1-X7, the lab L1-L14 on
  opencode 2.4.2, concepts C1-C8) and its notes. This record holds the choices only; it does not repeat the evidence.
- **Specification built on it:** [../spec/opencode-2-runtime.md](../spec/opencode-2-runtime.md).

Each decision names the option taken, the reason, and what was turned down.

## Scope

**D1. v2 is the only opencode runtime for the covered tracks.** The v1 path stays behind a flag while the v2 runtime
is ported and piloted, and is deleted afterwards (see D2 for when). The Claude runtime stays as it is.
*Why:* the 1.x line still gets security fixes, so nothing forces a port without a parallel period; supporting both
for good would specify and test every feature twice for a runtime that cannot give the server view.
*Turned down:* both runtimes for the long term; replacing the v1 code with no flag.

**D2. `sy11a_proxyctl`, `sy11a_egressctl` and `sy11a_securityLabs` are not covered and are not interrupted.** They
stay on opencode 1.19.6 for as long as the operator says. v2 is installed **beside** v1: its own binary path, home,
database and plugins directory. The v1 binary (`~/.opencode/bin/opencode`), the shared v1 database and the global
plugins in `~/.config/opencode/plugins` are not changed by this work. Nobody stops their units, edits their
repositories or changes their configuration (the proxyctl heartbeat unit, the proxyctl 600,000-token threshold file
and the securityLabs launcher copy stay as they are). The v1 path in lean-worker is deleted only on the operator's
word, after the last track has left it. The specification has a short section on how a track moves later.
*Why:* the operator's rule of 2026-11-29: those tracks live in isolation.
*Turned down:* moving every track at one cutover.

## Server and identity

**D3. One v2 server per machine for the covered tracks.** A systemd user unit holds every covered session,
orchestrators and workers. TUI windows and `opencode run --server` are clients.
*Why:* one place that knows every session; one address for a wake; no registry of servers to drift.
*Turned down:* one server per track; one for orchestrators and one for workers.
*Open, for the harness:* what a server restart does to sessions in flight. No track moves before that is proven.

**D4. The launcher refuses to launch when the server does not answer.** It checks the server before every opencode
launch and passes `--server <url>` explicitly. It never starts the server and never lets `opencode run` fall back to
a private one.
*Why:* a refused launch is loud; a private server is a run nobody can see, wake or guard.
*Turned down:* starting the unit from the launcher; a private server as a fallback.

**D5. v2 starts on a fresh database.** The v1 database is not migrated and not touched.
*Why:* orchestrators already restart from handoff files, so a fresh database costs one reload per track; the
migration of the 48 GB file is untested and has no documented rollback.
*Turned down:* migrating the real database; migrating a copy later as an experiment.

**D6. A track is the identity of an orchestrator.** Its name is the repository name by default; a second
orchestrator in the same repository must be started with an explicit name (`<repo>/<name>`). A second live
orchestrator under a taken name is refused. A worker launch with no resolvable track is refused. The owner of a run
is its track, never a pid.
*Why:* pid owners die at every relaunch and unit-started runs had no owner at all.
*Turned down:* an explicit name always, from a machine-wide list; a name derived from the working directory.

## Status

**D7. The live view is `lw status` and `lw status --watch` in lean-worker.** One table from the v2 server, the run
index and the Claude orchestrator records (D8). `--watch` is the operator's terminal view. `sy11a_agentdesk` is
archived.
*Why:* agents need the same table, so it has to exist in lean-worker anyway; one reader of the server, no second
codebase.
*Turned down:* reviving agentdesk on the v2 API; deciding agentdesk after the pilot.

**D8. Claude Code orchestrators are rows in the table.** A session-start hook writes a record (track, session id,
pid, transcript path) to the state directory; liveness comes from the pid, context fill from the transcript. The
track rules of D6 apply. Built after the opencode view.
*Turned down:* opencode sessions and workers only; a later, separate decision.

**D9. Run records live in the state directory.** `~/.local/state/lean-worker/runs/<track>/<run>/`, kept 30 days;
a one-line verdict per run is kept for good. The worktree holds only the inbox. The wake (D15) carries the report
path; the launcher copies a previous report into a continuation run's inbox.
*Why:* 72 % of a week's indexed runs had lost their record with their worktree.
*Turned down:* records in the worktree with the verdict copied to the index; records kept forever.

## Context and reload

**D10. One machine-wide file sets the reload line.** 40 % of the model's window by default; per-model entries are
allowed. An entry above 40 % is a loosened gate: only the operator adds it, with a reason. There is no per-project
override. A model whose window is unknown is an error shown in `status`, never a line that does not fire. Status,
the reload trigger and the worker wrap-up read the same file and the same number.
*Turned down:* 40 % for every model with no table; per-model and per-project overrides.

**D11. An opencode orchestrator reloads by succession.** A pinned server plugin asks for the handoff and blocks the
other tools; when the handoff exists it creates the successor under the same track with the generation raised by
one, prompts it with the handoff path, waits for its first finished step and only then archives the predecessor. A
failed step unblocks the predecessor and shows in `status`. Native compaction is set a few points above the line,
with the handoff as its summary, as the backstop.
*Turned down:* native compaction only; succession with no backstop.
*Open, for the harness:* succession end to end (never run), and whether an attached TUI follows the successor.

**D12. Claude Code orchestrators use the same definition of context fill.** Output tokens are counted. The line is
set under Claude Code's own compaction point, which is measured first (28 of 29 November auto-compactions came
before the 300,000-token handoff line; the cause is not established). The handoff-and-relaunch mechanism stays for
Claude windows, so the `relaunch` wrapper is retired for opencode only.
*Turned down:* leaving the Claude side out; relying on Claude Code's own compaction.

**D13. A worker wraps up on the context line alone.** The dollar budget is a hard cap, not a wrap-up signal: the
`wrapUpAt` share is removed. At the cap the worker gets one final turn with its tools blocked to write its report
(that turn may overshoot the budget by one step), and the run ends as `budget-exceeded`, which the orchestrator must
look at.
*Why:* the budget is an agent's estimate made before the run and differs several times between models; an estimate
should stop a runaway, not steer the work. The final turn keeps the report.
*Turned down:* wrap-up at the context line or a share of the budget, whichever comes first; a cap with no report.

**D14. A step without token numbers is counted, not ignored.** The fill keeps its last known value and `status`
marks it as old; three such steps in a row end the run as `no-usage`. How often such steps occur is counted from the
run logs before the rule is switched on.
*Turned down:* ending the run at the first such step; estimating tokens from the text.

## Wakes, versions, permissions, client

**D15. The launcher sends the wake itself, for every run.** One message to the owner track's inbox with the verdict,
the exit status and the report path; its id is derived from the run name, so a retry cannot wake twice. An opencode
owner gets it through the server, a Claude owner through msg-relay. An undeliverable wake is written to a log before
the first retry and shows in `status`. An orchestrator launches, ends its turn and is woken; `status --wait` and
sleep loops inside a turn are not an agent's way to wait. `sy11a-unit-run` stays for jobs that are not worker runs,
on the same transport.
*Turned down:* the unit stop hook as the only sender; no wakes and a blocking wait on the server.
*Open, for the harness:* a wake that arrives during a succession.

**D16. An exact list of accepted opencode versions.** The launcher asks the server for its version before every
launch and refuses any version that is not on a list of versions that passed the harness battery. opencode's
self-update is off; plugins are pinned to exact versions. An upgrade is a pull request that adds a version after a
battery run in the isolated home.
*Why:* v2 changes fail quietly (a renamed tool disabled a guard; an unknown stream line reads as zero usage).
*Turned down:* a tested range; a warning outside the tested set.

**D17. A request outside the profile is rejected automatically and the run is not a success.** The launcher writes
the permission floor explicitly, including the rule for directories outside the project; `--auto` is never used; no
agent answers a permission request. The refused action is recorded and sent in the wake, and the run ends as
`permission-denied` unless its gates pass and the report shows the work was finished without the refused action.
*Turned down:* holding the request for an answer; holding it for a few minutes and then rejecting.

**D18. The launcher drives the session through the API.** It creates the session with its metadata (track, role,
run, owner, generation) and follows it through the server's events and state; `opencode run --server <url> -s <id>`
only delivers the task. A timeout interrupts through the API (or SIGTERM), never by SIGKILL alone.
*Turned down:* HTTP only with no `opencode run`; `opencode run` and its stdout as the main source.

## How it is built

**D19. Harness first.** The harness (the real binary, an isolated home, a stub model) and contract fixtures for
1.19.6 and 2.4.2 come before any v2 code. Every pull request that ports a behaviour adds a harness case that fails
before the change and passes after it. The battery runs in the nightly and is the only way onto the version list
(D16). The harness refuses to run unless `HOME` and all four `XDG_*` variables point into its own directory: a plain
v2 start would rewrite the shared v1 database. #173 is fixed first.
*Turned down:* harness alongside the port; port first.

**D20. Repairs on v1 now, as issues, next to the harness.** The current `relaunch` binary installed; `status --here`
covers linked worktrees; the owner is the track name, with a warning on an ownerless launch (v1); #173; the rest of
the wake repair (the failure line before the first retry). Nothing that touches the tracks of D2.
*Done already (2026-11-29):* the current `sy11a-unit-run` and `sy11a-unit-notify` are installed, so a lost wake is
logged (sy11a_investigations #131).

**D21. The pilot is the lean-worker work orchestrator with its workers.** It builds the v2 runtime and is the first
to run on it, in its own isolated v2 home with its own server and a fresh database. The pilot ends when the battery
is green, five working days have passed, twenty worker runs ended with a correct verdict and a delivered wake, three
successions completed, and no run was invisible in `status`.
*Turned down:* the research coordinator's delegated work first; a synthetic track.

**D22. Decisions and the specification live in this repository.** `docs/decisions/` and `docs/spec/`. The parts that
live in `sy11a_tools` (msg-relay, `relaunch`, `idle-handoff`, `cost-guard`, `sy11a-unit-run`) are specified in the
same document and built through issues there that point back to it.
*Turned down:* keeping them in sy11a_investigations; running the legislator on this repository first.

## Left to the harness, not decided here

1. What a server restart does to sessions in flight (D3).
2. Succession end to end, and whether an attached TUI follows the successor (D11).
3. A wake that arrives during a succession (D15).
4. How often steps come without token numbers (D14).
5. Where Claude Code compacts, and why (D12).
6. Model limits as v2 reports them for the proxied GLM and MiniMax models; usage-limit handling.
