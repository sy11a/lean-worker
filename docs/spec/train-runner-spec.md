# The Train Runner (spec) — a declarative train file executed by an external runner that survives its session

Status: draft for the adversarial review round (the operator's word of 2026-12-14; epic #462,
decision:do, VERY IMPORTANT per the operator). Prior art: `docs/research/train-runner-prior-art.md`
(cited below as PA-x). Evidence base: the 2026-12-13/14 trains' failures (the logout killed a
running unit mid-verification, s7f; a session abort killed a review leg's relaunch, packfr; a
hand-built script's heredoc ate a variable, wave6; an illegal parallel battery poisoned the
suite, the SY-LOAD race).

## 0. The law this spec encodes (never redefines)

The runner executes the fleet's EXISTING stop-gate law; it introduces no gate and widens none.
Defaults come from the repository's AGENTS.md: a red row is an operator gate (no self-rearm);
same-cause twice per leg is a stop; the review/fallback lane's own limits are the stop on its
legs; prepare refusals are stops; custody claims carry evidence. Where this spec and a
repository's AGENTS.md disagree, AGENTS.md wins and the mismatch is reported (the existing
"existing code wins" rule, applied to law).

## 1. The three-way split (PA-1: Argo/Airflow/CI/systemd all separate the artifact, the state,
the engine)

- **The train file** — a declarative artifact, frozen into the run record at dispatch (PA-10,
  GitLab's config snapshot).
- **The state file** — machine-readable, append-only events; the pickup's read model (and,
  post-cutover, the lean-orchestrator plugin's — the operator's 2026-12-14 stack word).
- **The runner** — an external process (a systemd user unit or a foreground process); never a
  session, never a worker. The orchestrating session is a disposable client: it writes the
  train file, arms the runner, and reads the state later.

The runner's death does not decide the train: a heartbeat distinguishes "running" from
"orphaned" (PA-9), and a new runner instance re-enters from the state file — the same train
file, no flags, no re-derivation.

## 2. The train file (strict; parse-time fail-fast, PA-10)

A single JSON file (JSON, not YAML: the launcher already embeds and strictly parses JSON;
one parser, no new dependency). Placed anywhere; its absolute path is the runner's only
argument. Known keys only; unknown key = parse refusal before any leg runs (PA-10).

```json
{
  "schema": 1,
  "train": "pack-2",
  "worktree": { "name": "pack2-verify", "branch": "feature/<slug>", "from": "origin/master" },
  "legs": [
    { "name": "pack2f",
      "brief": "pack2f-task.md",
      "profile": "code-glm",
      "lane": "subscription",
      "budgetUsd": 8, "capMinutes": 75,
      "onFail": "stop" },
    { "name": "pack2fr",
      "brief": "pack2fr-task.md",
      "profile": "review",
      "lane": "fallback",
      "budgetUsd": 6, "capMinutes": 40,
      "after": ["pack2f", "pack2ft"],
      "onFail": "stop" }
  ],
  "gates": { "battery": true },
  "custody": { "pr": "Closes #240, #337, #392, #437", "branch": "feature/batch-pack-2" },
  "lanes": { "exempt": ["s-files", "pack1574"] },
  "epilogue": { "state": true }
}
```

Field rules:

- **TR1 (legs)** — each leg: `name` (unique, the state file's key), `brief` (a path to the
  task file, resolved against the train file's directory), `profile` (a profile of the target
  worktree's profiles.json — the runner reads allowlists the way today's run scripts do),
  `lane` (`subscription` | `fallback`; the runner checks the lane's own limits at point of use
  — the fallback lane's notice board and balance floor, the subscription's wall — and refuses
  the leg, marking it `blocked:lane`, when its lane says no), `budgetUsd`, `capMinutes`,
  `after` (leg names; a DAG, not just a list), `onFail`.
- **TR2 (the failure vocabulary)** — `onFail: stop` (default; the train ends, the state
  records it, the pickup decides), `continue` (the train proceeds; the leg's red is carried in
  the state), `skip` (the leg is marked skipped-with-reason before running — the #454(b)
  convention's train-level form; downstream `trigger` decides), bounded `retry: {attempts,
  backoffSeconds}` — absent by default: the fleet's no-self-rearm law means **no retry unless
  the train file declares it** (PA-2's four verbs, collapsed).
- **TR3 (trigger rules)** — `trigger` on each leg, from exactly three values (PA-4, Airflow's
  list collapsed): `all_success` (default: every `after` leg ended success), `none_failed`
  (skipped/blocked legs do not cascade-stop — the SKIPPED-row prior art), `always`. Anything
  else refuses at parse.
- **TR4 (two-level budgets)** — per-leg `budgetUsd`+`capMinutes` and an optional whole-train
  `budgetUsd`/`deadlineMinutes` (PA-5, Argo's leg timeout + activeDeadlineSeconds). The
  whole-train deadline stops the train with every running leg killed and the state recording
  `deadline` — the operator decides next (a stop, never a retry).
- **TR5 (the freeze)** — at dispatch the runner copies the train file verbatim into the run
  directory (`train.frozen.json`); every later decision cites the frozen copy (PA-10).
- **TR6 (parse-time fail-fast, PA-10)** — unknown keys, unknown profiles (checked against the
  worktree's profiles.json after the worktree exists), cycles in `after`, missing briefs, an
  empty `legs`, a `lane` value outside the vocabulary: each refuses at parse, before any headroom
  wait or leg launch.
- **TR7 (lanes)** — `lanes.exempt` names the tracks whose workers do not hold the headroom gate
  (today's s-files/pack1574 case branches, declared). The headroom rule itself (MemAvailable,
  no non-exempt lean-worker-zone worker) is the runner's constant, from the law.
- **TR8 (gates + custody)** — `gates.battery: true` runs the repository's battery as the law's
  verify section defines it, sequential, after the last leg, before custody (the SY-LOAD race
  is why battery steps stay sequential and tree-exclusive — the 2026-12-14 evidence).
  `custody` is a DECLARATION ONLY: the runner stages everything (the diff stat, the state
  summary, the leg reports' paths, the closes list) and then STOPS — the custody PR's body and
  the merge remain the pickup session's judgment (the law: claims carry evidence, custody is
  judgment).

## 3. The state file (the chain.md successor)

One JSONL file per train run (`<run-dir>/state.jsonl`), append-only, one event per line:
`{ts, seq, event, leg?, detail?}` with `event` ∈
`dispatched | leg-armed | leg-blocked | leg-launched | leg-exit | gate-run | epilogue | stopped | suspended | done`.
The train file (frozen) + the state replay = the full position. Every leg's exit carries the
launcher's own evidence pointers (the run dir, report.md, summary.json) — the runner adds no
evidence of its own; it points at the launcher's.

- **TR9 (statuses)** — a leg is `armed → launched → exited(0|red) → judged`, or `blocked`
  (a lane refused), or **`suspended`** (PA-8: a stop-gate that needs the operator parks the
  train `suspended` with the reason, a first-class resumable state — not `failed`; the pickup
  edits nothing, the operator's word resumes it by re-dispatch with the same train file).
- **TR10 (omitted, PA-7)** — legs never started (a stop upstream) are recorded `omitted` in the
  final state: machine-readable "not run" beats silent absence.
- **TR11 (the epilogue, PA-6)** — `epilogue: {state: true}` (default true): after the last leg
  whatever the ending, the runner writes the state summary (per-leg outcomes, the gate results,
  the next-step line) — the Argo `onExit`/`ExecStopPost` shape.

## 4. The runner process

- **TR12 (external, heartbeat, PA-9)** — the runner writes a heartbeat line into the state
  file every 60 s while a leg is live. A pickup distinguishes orphaned (no heartbeat for
  > capMinutes + 5 min) from running. An orphaned train re-enters by re-dispatch: the runner
  sees the frozen file + the state's last event and resumes from there (a leg mid-flight at
  re-entry is treated `red: orphaned` — the operator decides; the runner never guesses a
  mid-flight leg's outcome).
- **TR13 (tree exclusivity)** — the runner runs one battery step at a time, all on one
  worktree, nothing concurrent on that tree (the SY-LOAD evidence). Legs on DIFFERENT worktrees
  may run concurrently only if the train file declares separate `worktree` blocks per leg —
  default: one worktree, serial legs.
- **TR14 (no model calls of its own)** — the runner never writes briefs, never diagnoses reds,
  never routes to the operator beyond parking `suspended`, never edits law. It is a waiter with
  a state file.

## 5. Out of scope (the judgment stays in the session)

Brief minting; red-row diagnosis; operator routing beyond `suspended`; custody body prose;
law-file edits; the wake plane (dead, #450 — the runner is the waiter; sessions end their turn
and a pickup reads the state; no session needs waking for the runner to proceed).

## 6. Delivery slices

- **Slice A** — the runner (a launcher verb `train run <file>` + `train status <file>`), the
  strict parse, one-worktree serial legs, the state file, the heartbeat, stop rules, the
  battery gate, the custody staging stop. Dogfood: batch pack 2 runs entirely through it.
- **Slice B** — lanes as declarations (`exempt`, the fallback lane's point-of-use checks),
  `blocked:lane`, trigger rules beyond the default, `suspend`/resume by re-dispatch.
- **Slice C** — multi-worktree concurrency, `retry` (only if a train ever declares it), the
  orchestrator plugin's read model contract (the state file as the view plane's source —
  coordinated with the lean-orchestrator research, inputs/f5).

## 7. Acceptance (per slice)

- Slice A: a train file with a deliberate parse refusal refuses before any leg; a 3-leg train
  with one `onFail: stop` red mid-train stops with legs after it `omitted`; a heartbeat proves
  liveness; killing the runner mid-leg and re-dispatching resumes from the state with the
  mid-flight leg judged `red: orphaned`; the battery gate runs sequential and blocks custody on
  red; every state line cites launcher evidence paths. The fleet's own night timers
  (rigfix/packfr3, 2026-12-14/15) are the reference scenario.
- Each slice lands with its H-style case red on the base and green on the head, like the
  harness law (H4) demands elsewhere.
