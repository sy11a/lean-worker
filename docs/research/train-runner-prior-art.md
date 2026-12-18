# Train runner prior art — declarative pipeline primitives

Researched 2026-12-14 against primary documentation only (official docs/specs), to inform the design of
a small local train runner: a declared sequence of worker legs with budgets, caps, stop rules, gates and
evidence, surviving the orchestrating session's death.

**Summary.** Every mature runner converges on the same decomposition: a *declarative artifact* (the train:
ordered legs, per-leg timeout/retry, per-leg failure policy), a *machine-readable run state* kept separate
from the process that started the run (spec/status split in Argo; task-instance rows in a DB in Airflow;
server-side run/job objects in GitHub/GitLab; unit state + journal in systemd), and an *external engine*
(controller, scheduler, CI service, PID 1) that advances the state machine so no client's death matters.
The failure vocabulary also converges: a default *stop* on failure, an explicit *continue* override
(`continue-on-error` / `allow_failure` / `continueOn` / `ignore_error` / `-` prefix), an explicit
*skip/mark* record distinct from success (systemd `ExecCondition`, Airflow "marked skipped"), a bounded
*retry* (count + backoff + failure-cause filter), and an *always-run epilogue* hook for cleanup/evidence
(`onExit` / `ExecStopPost` / `when: always` / Airflow trigger rules). Budgets appear at two levels:
per-leg timeouts and a whole-run deadline (`activeDeadlineSeconds`), plus burst caps on retries
(`StartLimitBurst`, fail-fast, auto-pause).

## GitHub Actions (workflow syntax)

- `jobs.<job_id>.needs` — jobs that "must complete successfully before this job will run"; "a failure or
  skip applies to all jobs in the dependency chain from the point of failure onwards" unless overridden
  with `always()` in `if`. <https://docs.github.com/en/actions/reference/workflows-and-actions/workflow-syntax>
- `jobs.<job_id>.timeout-minutes` — per-job budget; GitHub auto-cancels the job; default 360 (same page).
- `jobs.<job_id>.continue-on-error` — "Prevents a workflow run from failing when a job fails. Set to
  `true` to allow a workflow run to pass when this job fails" (same page).
- `jobs.<job_id>.strategy.fail-fast` — default `true`: "GitHub will cancel all in-progress and queued
  jobs in the matrix if any job in the matrix fails" (same page).
- `concurrency` (workflow or job level) — group string; "at most one running job or workflow in a
  concurrency group"; new arrivals cancel pending ones (`queue: single|max`), and
  `cancel-in-progress: true` cancels the running one (same page).
- State exposure: job outputs are addressable downstream (`jobs.<id>.outputs.<name>` referenced via the
  `jobs` context); skipped-workflow checks stay "Pending" so gates do not report a false green (same page).
  Run/job state lives server-side — any client process is disposable.

## GitLab CI (YAML reference)

- `stages` — "Jobs in the next stage run after the jobs from the previous stage complete successfully";
  "If any job fails, the pipeline is marked as `failed` and jobs in later stages do not start. Jobs in
  the current stage are not stopped" (default stop rule is stage-gated). `needs` breaks stage order.
  <https://docs.gitlab.com/ci/yaml/>
- `allow_failure` — "To let the pipeline continue running subsequent jobs, use `allow_failure: true`";
  a failed-but-allowed job shows a warning while "the pipeline is successful" (mark-and-continue;
  default `false`, `true` for manual jobs) (same page).
- `retry` — `0|1|2` max; split into `retry:max` + `retry:when` with a **failure-cause taxonomy**
  (`always`, `script_failure`, `api_failure`, `runner_system_failure`, `runner_interrupted`,
  `stuck_or_timeout_failure`, `job_execution_timeout`, `scheduler_failure`, `data_integrity_failure`,
  …) and `retry:exit_codes` for exit-code-scoped retries (same page). Settable pipeline-wide via
  `default:` (same page).
- `timeout` — job-level timeout in natural-language duration; breach fails the job (same page).
- `when` — `on_success` (default) / `on_failure` / `always` / `never` / `manual` / `delayed` (+
  `start_in`) — the run-condition vocabulary for cleanup and human-gate legs (same page).
- `rules` — ordered condition list (`if`/`changes`/`exists`) each carrying its own `when` +
  `allow_failure`; `interruptible` marks a job cancelable "when made redundant by a newer run";
  `workflow:auto_cancel:on_job_failure: all` cancels running jobs on first failure (same page).

## Argo Workflows

- Steps: a nested list — outer list is sequential, inner list is parallel; DAG templates instead declare
  tasks with `depends` boolean expressions over sibling phases
  (`depends: "a.Succeeded && b.Succeeded"`, `task.Failed`, `task.Errored`).
  <https://argo-workflows.readthedocs.io/en/latest/walk-through/steps/>,
  <https://argo-workflows.readthedocs.io/en/latest/dag-and-steps-execution/>
- Phases are the node-state vocabulary: `Pending`, `Running`, `Succeeded`, `Failed`, `Error`, `Skipped`,
  and `Omitted` — a never-started downstream step after a failed step group is still *shown*, with phase
  `Omitted` (dag-and-steps-execution page). `continueOn.failed` / `continueOn.error` per step/task lets
  the template continue past that phase; DAG `failFast` (default true) "stops scheduling new steps" on a
  failure but "waits until all DAG nodes are completed before failing the DAG" (same page + fields ref).
- Budgets: workflow-level `activeDeadlineSeconds` ("duration … the workflow is allowed to run before the
  controller terminates" — value 0 force-terminates a running workflow) and template-level `timeout`
  ("total node execution timeout … also includes time in which the node spends in Pending state").
  <https://argo-workflows.readthedocs.io/en/latest/fields/>
- `retryStrategy` — `{limit, backoff, retryPolicy, expression}`; `limit` "does not include the original
  container; the maximum number of total attempts will be `limit + 1`"; `expression` gates whether a
  retry happens at all (fields ref). Settable workflow-wide or per template.
- `onExit` — "a template reference which is invoked at the end of the workflow, irrespective of the
  success, failure, or error of the primary" (fields ref); deprecated in favor of `hooks[exit]`.
- `suspend` — workflow-level flag "prevent[s] execution of any future steps" while the workflow stays
  alive; `SuspendTemplate` pauses when the step is reached, resumable externally (fields ref).
- External supervision: the run is a `Workflow` custom resource with `spec` (declaration) and `status`
  (per-node phases) persisted in the cluster; the controller reconciles it, and `argo retry` resets
  failed nodes to run again — any scheduling client can die without effect (fields ref +
  dag-and-steps-execution page).

## Apache Airflow

- Task-instance states: `none`, `scheduled`, `queued`, `running`, `success`, `restarting`, `failed`,
  `skipped`, `upstream_failed`, `up_for_retry`, `up_for_reschedule`, `deferred`, `awaiting_input`,
  `removed`; final states are `success`, `failed`, `skipped`, `upstream_failed`, `removed`.
  <https://airflow.apache.org/docs/apache-airflow/stable/core-concepts/tasks.html>
- Trigger rules (`trigger_rule` on a task) — `all_success` (default), `all_failed`, `all_done`,
  `one_failed`, `one_success`, `one_done`, `none_failed`, `none_failed_min_one_success`, `none_skipped`,
  `all_skipped`, `always`. Downstream evaluation is by trigger rule, so a skip cascades under
  `all_success` but flows under `none_failed` (dags.html#concepts-trigger-rules).
  <https://airflow.apache.org/docs/apache-airflow/stable/core-concepts/dags.html>
- Mark-and-skip semantics: an operator can mark a task instance `skipped` to record "that it was
  intentionally not run … this does not suggest the task's work was done"; downstream tasks are still
  evaluated by their trigger rules (tasks.html#concepts-task-mark-as-skipped). This is exactly the
  lean-worker `SKIPPED`-row convention (#454): visible, distinct from success, suite/run still green.
- Budgets and retries: `execution_timeout` per attempt ("maximum permissible runtime", enforced
  externally by the task supervisor with SIGTERM/SIGKILL), sensor `timeout` as an overall budget;
  `retries` + `retry_delay`; retry policies return `RETRY` / `FAIL` (skip remaining retries) /
  `RESCHEDULE` (wait without spending a retry) / `DEFAULT`; `AirflowFailException` fails "ignoring any
  remaining retry attempts", `AirflowSkipException` marks skipped (tasks.html).
- Crash survival: stuck `running` tasks ("zombie") are detected via task-instance heartbeat timeout,
  "cleaned up, and mark[ed] … as failed or retry[ied] if it has available retries"; clearing a task
  re-runs it as a new try with retries reset while the old try stays in history (tasks.html). The
  scheduler + metadata DB are the external supervisor.
- Stop rule: `max_consecutive_failed_dag_runs` auto-pauses a Dag after N consecutive failed runs
  (dags.html#concepts-dag-auto-pausing).

## systemd unit chaining

- `Type=oneshot` — the manager "will consider the unit up after the main process exits" and only then
  starts follow-up units; `ExecStart=` may list multiple commands, "invoked sequentially"; if one fails
  (and is not prefixed with `-`), "other lines are not executed, and the unit is considered failed".
  The `-` prefix ignores an error and continues.
  <https://www.freedesktop.org/software/systemd/man/latest/systemd.service.html>
- `ExecCondition=` — exit 1–254 skips remaining commands *without* failing the unit (clean skip);
  exit 255 or abnormal exit fails it (same page).
- `ExecStopPost=` — "executed after the service is stopped. This includes … where the service exited
  unexpectedly", with `$SERVICE_RESULT`, `$EXIT_CODE`, `$EXIT_STATUS` exported — an always-run evidence
  hook regardless of outcome (same page). Argo's `onExit` is the declarative twin.
- `Restart=` vocabulary — `no`, `on-success`, `on-failure`, `on-abnormal`, `on-watchdog`, `on-abort`,
  `always`, scoped by `RestartPreventExitStatus=` / `RestartForceExitStatus=`; backoff via
  `RestartSec=` + `RestartSteps=` + `RestartMaxDelaySec=` (exponential); overall burst cap via
  `StartLimitIntervalSec=` / `StartLimitBurst=` rate limiting (same page + systemd.unit).
- Timeouts — `TimeoutStartSec=` (note: **disabled by default for `Type=oneshot`**), `TimeoutStopSec=`
  (SIGTERM then SIGKILL); `RuntimeMaxSec=` explicitly has no effect on oneshot services (same page).
- Ordering vs pull-in — `After=`/`Before=` order only; `Requires=`/`Wants=` pull in, and `Requires=` +
  `After=` means "this unit will not be started" when the prerequisite fails; `Wants=` is recommended
  over `Requires=` for robustness. Failure handlers: `OnFailure=` units activated when the unit "enters
  the `failed` state" (`OnSuccess=` for inactive), with `OnFailureJobMode=`.
  <https://www.freedesktop.org/software/systemd/man/latest/systemd.unit.html>
- State: the manager itself survives everything (PID 1 / user manager); failed units are retained —
  default `CollectMode=inactive` keeps a `failed` unit loaded (with its exit results) until
  `systemctl reset-failed`; the caveat that unloading loses "all execution results … except for what is
  stored in the log subsystem" makes the journal the durable evidence store (systemd.unit).

## Taskfile / Just / Make (brief)

- Task (taskfile.dev): a failed command stops its task by default; `ignore_error: true` per command or
  per task (does not propagate to called tasks); `defer:` registers cleanup "to run when the task
  finishes, including if a later command fails" (reverse order), with `.EXIT_CODE` exposed to the
  deferred command; `preconditions` enforce requirements before running.
  <https://taskfile.dev/docs/guide/errors-and-cleanup>
- Just: "a command runner, not a build system"; recipes with dependencies (`b: a`); "errors are resolved
  statically. Unknown recipes and circular dependencies are reported before anything runs" — parse-time
  fail-fast, but no run-state model at all. <https://just.systems/man/en/>
- GNU make: after each recipe line, nonzero exit → give up on the current rule "and perhaps on all
  rules"; `-` prefix ignores a line's error; `-k`/`--keep-going` continues independent prerequisites
  before failing; `.DELETE_ON_ERROR` removes a half-written target on failure.
  <https://www.gnu.org/software/make/manual/html_node/Errors.html>

## Implications for a minimal local train runner

1. **[grounded]** Keep the declaration static and the run state separate: Argo's `spec`/`status` split
   and Airflow's DB rows show the run needs its own machine-readable record (per-leg id, phase, exit
   code, attempts, timestamps), not just the input file.
2. **[grounded]** The engine must be external to the orchestrator: systemd's manager, Argo's controller,
   Airflow's scheduler and the CI services all outlive whoever queued the run. Run the train-runner as a
   systemd user unit (`Type=oneshot` chains, or one unit per leg with `After=`/`Requires=`), so the
   orchestrating session is just a client.
3. **[inference]** State file format: one JSON status file per train run, written append-only per leg
   transition plus a JSONL journal — the local analog of Argo's status object and the repo's own
   ledger/spend-state pattern; resume = re-read the file, skip legs in a terminal state, re-enter the
   first non-terminal leg.
4. **[grounded]** Failure vocabulary of four verbs, not more: `stop` (default), `continue`
   (`continue-on-error`/`allow_failure`/`continueOn`/`ignore_error` all name it), `skip` (systemd
   `ExecCondition` exit 1–254 semantics; Airflow mark-skipped), `retry` (counted).
5. **[grounded]** Distinguish skip from success explicitly: Airflow's marked-skipped "does not suggest
   the task's work was done" and downstream still evaluates by trigger rule — this *is* the lean-worker
   `SKIPPED`-row convention (#454); keep the finding in the leg's record and the run verdict.
6. **[grounded, collapse is inference]** Borrow Airflow's trigger rules but ship only three:
   `all_success` (default), `none_failed` (tolerates skipped legs — needed so a SKIPPED row doesn't
   cascade-stop the train), `always` (evidence/cleanup leg). The other nine are for graphs this runner
   should not have.
7. **[grounded]** Two budget levels: per-leg timeout (GitHub `timeout-minutes`, GitLab `timeout`, Argo
   template `timeout`, Airflow `execution_timeout`) and a whole-train deadline (Argo
   `activeDeadlineSeconds`). Note Argo counts Pending time toward the leg timeout — locally, time
   waiting in queue should count too.
8. **[grounded]** Retry = small struct, not a flag: `{attempts, backoff, when}` — Argo's
   `{limit, backoff, retryPolicy, expression}`; GitLab adds a failure-cause taxonomy; systemd adds
   exponential backoff (`RestartSteps`) and a burst cap (`StartLimitBurst`). Locally: attempts +
   fixed/exponential delay + optional exit-code filter is enough; cap total retries per train, not just
   per leg.
9. **[grounded]** An always-run epilogue leg for evidence: Argo `onExit` ("irrespective of the success,
   failure, or error"), systemd `ExecStopPost` with `$SERVICE_RESULT`, GitLab `when: always`, Airflow
   `all_done`. The train's evidence-writing and notification belong there, exported exit codes included.
10. **[grounded]** Enforce parse-time validation like `just`: unknown legs, cycles and type errors
    reported before anything runs — a train that starts and then dies on a typo burns real budget.
11. **[grounded → inference]** Single-flight per train: GitHub's `concurrency` group +
    `cancel-in-progress`, GitLab's `interruptible`/`resource_group`. Locally: a lock file per train id;
    a new dispatch cancels or refuses, never double-runs.
12. **[grounded]** Circuit breaker as stop rule: systemd `StartLimitBurst`, Airflow
    `max_consecutive_failed_dag_runs`, GitHub `fail-fast`. N consecutive leg failures → pause the train
    instead of burning the remaining budget.
13. **[grounded]** Suspend is a first-class state: Argo `suspend` keeps the workflow alive with future
    steps held; Airflow paused Dags still accept manual runs. A `needs-decision` gate should park the
    train in `suspended` (resumable), not `failed`.
14. **[grounded]** Half-written work is suspect: make's `.DELETE_ON_ERROR` and the stack-failure
    principle — a leg that times out or is killed must leave its row non-terminal (`killed`/`timeout`),
    never `success`, so resume does not trust it.
15. **[grounded]** Logs outlive state: systemd loses unit results on garbage collection "except for what
    is stored in the log subsystem". Point every leg's evidence at an on-disk log path recorded in the
    status file; the journal/status file is the only durable claim ledger.

### Tensions with "declarative file + external runner"

- No source contradicts the split itself; all six converge on it. Two refine it:
- **Snapshot at start, not live read** [grounded]: GitLab fetches `include` files when the pipeline is
  created and persists the resolved config in its database; rerunning a job uses the snapshot
  (<https://docs.gitlab.com/ci/yaml/>). A train runner should resolve and freeze its declaration into
  the run record at dispatch; edits to the file mid-run must not affect the running train.
- **Declarative purity is not the goal** [grounded]: Airflow deliberately allows Dags as Python code
  ("there is no need for it to be purely declarative", dags.html), and systemd "recommend[s] to use
  [dependency] functionality only sparingly" in favor of implicit activation (systemd.unit). Keep the
  declared graph minimal; put sequencing logic in the runner, not in a richer declaration language.
