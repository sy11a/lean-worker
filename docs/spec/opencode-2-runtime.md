# Specification: the opencode 2 runtime

- **Status:** DRAFT of 2026-11-29, written from the decisions; to be finalized by the lean-worker session (see
  "To finalize" at the end) before the first port issue is started.
- **Decisions:** [../decisions/0001-opencode-2-first.md](../decisions/0001-opencode-2-first.md) (D1-D22). A
  requirement names the decision it comes from. Where this text and a decision disagree, the decision wins.
- **Evidence:** sy11a_investigations `opencode-2-first/article.md`, `lab.md` (L1-L14) and `notes/`.

Requirements are numbered per area (`S` server, `I` identity, `T` status, `C` context, `R` reload, `W` worker,
`K` wakes, `P` permissions, `L` launcher client, `V` versions, `H` harness). Each one is proven by a harness case
(D19) unless it says "unit".

## 0. Scope and hard limits

- **0.1** Covered: lean-worker's opencode runtime, its status command, the reload and wake path of covered
  orchestrators, and the tools in `sy11a_tools` they use. (D1)
- **0.2** Not covered and not touched: `sy11a_proxyctl`, `sy11a_egressctl`, `sy11a_securityLabs`; the v1 binary
  `~/.opencode/bin/opencode`; the shared v1 database; `~/.config/opencode/plugins`. (D2)
- **0.3** A v2 binary is never started without `HOME`, `XDG_DATA_HOME`, `XDG_STATE_HOME`, `XDG_CONFIG_HOME` and
  `XDG_CACHE_HOME` pointing into the v2 home. The v2 installer is never run in a way that writes
  `~/.opencode/bin/opencode`. (D2, D19)
- **0.4** The v1 runtime path stays selectable by a flag until the operator says it is deleted. (D1, D2)

## 1. Server (S)

- **S1** One systemd user unit runs the v2 server from the v2 home, with `Restart=on-failure` and a memory cap. (D3)
- **S2** The server's address and the v2 home are read from one config file; nothing guesses a port. (D3)
- **S3** The server answers a version and health route; that route is what S4 and V1 call. (D4, D16)
- **S4** Before every opencode launch the launcher calls the server. No answer: exit with a distinct code and a
  message naming the unit. It does not start the unit and does not pass `--standalone`. (D4)
- **S5** The server starts on a fresh database in the v2 home. (D5)
- **S6** Harness, before any track moves: a restart of the server with a session in flight, with what the launcher
  and `status` then show. The observed behaviour is written into this section. (D3, open 1)

## 2. Identity (I)

- **I1** A track name is `<repo>` or `<repo>/<name>`, matching `^[A-Za-z0-9._-]{1,64}(/[A-Za-z0-9._-]{1,64})?$`.
  (D6)
- **I2** An orchestrator's track is the name of the repository it is started in, unless a name is given. (D6)
- **I3** Starting an orchestrator under a track that already has a live orchestrator session is refused. (D6)
- **I4** The launcher creates every worker session itself with metadata `{track, role, run, owner, generation}`,
  where `owner` is the launching orchestrator's track. (D6, D18)
- **I5** A worker launch whose owner track cannot be resolved is refused on v2. On v1 it warns. (D6, D20)
- **I6** A successor session inherits track and owner and has `generation + 1` and `predecessor`. (D11)

## 3. Status (T)

- **T1** `lw status` prints one table from three sources: the v2 server, the run index, the Claude orchestrator
  records. Default scope: the whole machine. (D7, D8)
- **T2** Columns: track, role, state, current step or tool, time in that step, context fill, cost, verdict. (D7)
- **T3** States: `running` (in the server's active list), `waiting` (an inbox item or an open request), `idle`,
  `interrupted`, `failed`, `lost` (the server does not know the session), `stale` (a source stopped reporting). A
  state is never derived from the age of a file. (D7)
- **T4** `lw status --watch` refreshes the table from the event stream and offers: interrupt a session, send a
  message. It asks no model. (D7)
- **T5** A Claude Code session-start hook writes `{track, session id, pid, transcript path}` to the state directory;
  the row's liveness is the pid, its fill is C4. It shows no step or tool. (D8)
- **T6** Run records are written to `~/.local/state/lean-worker/runs/<track>/<run>/`. A daily sweep removes records
  older than 30 days and keeps one verdict line per run. (D9)
- **T7** `status --here` includes the runs of linked worktrees of the repository. (D20; v1 as well)
- **T8** An undelivered wake and a `budget-exceeded`, `no-usage` or `permission-denied` run are visible in the
  default table without a flag. (D13, D14, D15, D17)

## 4. Context fill (C)

- **C1** fill = (input + cache.read + cache.write + output + reasoning of the last finished step of the root
  session) / min(limit.input, limit.context) of the session's model, both from the server. The session's cumulative
  `tokens` field is never used for it. (D10; lab L2, L5)
- **C2** One file holds the line: a default of 0.40 and optional per-model entries. Status, the reload trigger and
  the worker wrap-up read it. No per-project file is read. (D10)
- **C3** An entry above 0.40 needs a `reason` and `signedBy: operator`; without them the file is invalid and every
  reader fails loudly. (D10)
- **C4** For a Claude session the same sum is taken from the transcript's last assistant usage (output included)
  over the window Claude Code uses; the entry is set from the measurement of open item 5. (D12)
- **C5** A model with no known limit is an error row in `status` and refuses a launch. (D10)
- **C6** A finished step without token numbers keeps the last fill, sets `fillStale`, and increments a counter in
  the run record. Three in a row end the run as `no-usage`. (D14)

## 5. Reload of an opencode orchestrator (R)

- **R1** One server plugin, pinned to an exact version, checks C1 at every finished step of a root orchestrator
  session. (D11)
- **R2** At the line it posts a steering message asking for the handoff and blocks every tool but the ones the
  handoff needs. (D11)
- **R3** When the handoff file is written it creates the successor (I6), prompts it with the handoff path and waits
  for the successor's first finished step. Only then it archives the predecessor. (D11)
- **R4** A failure in R2 or R3 unblocks the predecessor and emits an event that `status` shows. (D11)
- **R5** `compaction.buffer` is set so that native compaction starts a few points above the line; the plugin's
  compaction hook supplies the handoff as the summary. (D11)
- **R6** Harness: fill 39 % no reload; 41 % reload; successor alive; predecessor archived; each failure path; what
  an attached TUI does. (D11, open 2)
- **R7** Claude windows keep handoff-and-relaunch through `idle-handoff` and `relaunch`, with the line of C4. (D12)

## 6. Worker runs (W)

- **W1** A worker wraps up when its fill (C1) reaches the line (C2). `wrapUpAt` and the dollar share are removed
  from options, profiles and the skill text. (D13)
- **W2** At the dollar budget the launcher blocks the worker's tools and gives it one final turn to write its
  report; the run ends as `budget-exceeded` (exit code as today). (D13)
- **W3** A run with a refused permission request ends as `permission-denied` unless every configured gate passes and
  the report lists the refused action and how the work was finished without it. (D17)
- **W4** The launcher copies the predecessor's report into the inbox of a `--continue-from` run. (D9)
- **W5** A launcher timeout interrupts the session through the API, waits for `interrupted`, then SIGTERMs the
  client. SIGKILL is used only after both. (D18; lab L10, L11)

## 7. Wakes (K)

- **K1** At the end of every run the launcher posts one message to the owner track: verdict, exit status, report
  path, refused actions. (D15)
- **K2** The message id is derived from the run name and is the same on every retry. (D15; lab L12)
- **K3** Opencode owner: `POST /api/session/<id>/synthetic`, the session resolved from the track's metadata. Claude
  owner: msg-relay, command line unchanged. (D15)
- **K4** A failed send is written to the undelivered log before the first retry. (D15, D20)
- **K5** A wake addressed to a track in succession is delivered to the successor. Harness case. (D15, open 3)
- **K6** The skill text tells orchestrators: launch, end the turn, be woken. `status --wait` is documented for
  scripts only. (D15)

## 8. Permissions (P)

- **P1** The launcher writes the floor as the ordered v2 `permissions` array, with `external_directory` set
  explicitly and `shell` rules; it never relies on a default. (D17; lab L7)
- **P2** The redirect guard is a v2 plugin hook on the `shell` tool, pinned to an exact version. (D17; lab L14)
- **P3** `--auto` is never passed. No automation with a shell action is created. (D17)
- **P4** Harness battery: compound commands, paths outside the worktree, writes to `.git`, each with the expected
  rejection and the resulting run status. (D17)

## 9. Launcher client (L)

- **L1** The launcher creates the session (I4), starts `opencode run --server <url> -s <id>` to deliver the task,
  and reads tokens, steps, rejections and the end state from the server's events. (D18)
- **L2** Stdout of `run` is kept as a log; no verdict, usage or status is taken from it alone. An unknown event type
  the launcher depends on is an error, not a skipped line. (D18)
- **L3** If the `run` client dies while the session lives, the launcher re-attaches to the events. (D18; lab L10)

## 10. Versions (V)

- **V1** A file in this repository lists the accepted opencode versions. The launcher compares the server's version
  with it before every launch and refuses any other. (D16)
- **V2** A version is added only by a pull request that carries a green battery run on that version. (D16, D19)
- **V3** The v2 home's config switches self-update off; every plugin reference is an exact version. (D16)

## 11. Harness (H)

- **H1** The harness runs the real opencode binary in a temp home against a stub OpenAI-compatible model that
  returns the token numbers a case asks for. It spends no model tokens. (D19)
- **H2** It refuses to start unless 0.3 holds, and checks that the v1 database's size and mtime are unchanged at the
  end. (D19)
- **H3** Contract fixtures: the `run --format json` lines and the events the launcher and the plugins read, recorded
  from 1.19.6 and 2.4.2 and compared field by field. (D19)
- **H4** Every pull request that ports a behaviour adds a case that is red on the base and green on the head. (D19)
- **H5** The battery runs in the nightly; #173 is closed first. (D19)

## 12. Phases

| Phase | What | Decisions |
|---|---|---|
| 0 | v1 repairs: `relaunch` installed, T7, I5 (warning), #173, K4 | D20 |
| 1 | Harness H1-H5 and fixtures; open items 1-3 answered | D19 |
| 2 | Context fill C1-C6 for both runtimes; open items 4-5 counted and measured | D10, D12, D14 |
| 3 | v2 runtime behind a flag: S, I, L, P, W, K, T, R | D3-D18 |
| 4 | Pilot: the lean-worker work orchestrator on its own v2 home | D21 |
| 5 | The other covered tracks move, each from its handoff | D1, D5 |
| 6 | Retire the v1 path, on the operator's word only | D2 |

## 13. How a track moves later

For a track of 0.2, when the operator says so: write its handoff; start its orchestrator on the v2 home under its
track name (I2); carry its threshold as a per-model entry only if the operator signs it (C3); point its launcher at
the shared one; remove its v1-only helpers. Nothing here is done ahead of that word.

## To finalize (lean-worker session)

1. Check every route, event and field named here against the 2.4.2 source and the lab; replace names that differ.
2. Fix the exit codes and status strings of `budget-exceeded`, `no-usage`, `permission-denied` against
   `LaunchRun.cs` `Status()` and the skill text.
3. Name the config files and their schemas (S2, C2, V1) and where the v2 home lives.
4. Give each requirement its harness case id; mark the ones that are unit tests.
5. Split phases 0-3 into issues (`backlog` + type labels), and file the `sy11a_tools` ones there with a pointer back.
6. Fold or close the open issues this replaces or changes: #60, #26, #71, #22 (wrap-up escalation), #127.
