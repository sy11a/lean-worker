# Specification: the opencode 2 runtime

- **Status:** final, 2026-11-29. Finalized by the lean-worker work orchestrator from the research coordinator's draft
  of the same day. A requirement changes through a pull request on this file; a decision changes only on the
  operator's word.
- **Decisions:** [../decisions/0001-opencode-2-first.md](../decisions/0001-opencode-2-first.md) (D1-D22). A
  requirement names the decision it comes from. Where this text and a decision disagree, the decision wins.
- **Evidence:** sy11a_investigations `opencode-2-first/article.md`, `lab.md` (L1-L14) and `notes/` (private). API
  names were checked against the opencode source at tag `v2.4.2` (commit `fc31a48`) and the lab on 2026-11-29; a
  name marked *(unconfirmed)* is to be fixed by the harness case named next to it, and the fix lands in this file.
  Routes under `/api/experimental/` are covered by the contract fixtures (H3) like every other route.

Requirements are numbered per area (`S` server, `I` identity, `T` status, `C` context, `R` reload, `W` worker,
`K` wakes, `P` permissions, `L` launcher client, `V` versions, `H` harness; section 16 adds `Z`, the per-repository
configuration). Each one names how it is proven: a
harness case id (`HX-...`, section 11) or `unit` (a test in `tests/LeanWorker.Tests`, no opencode binary), or `doc`
(text only, checked in review).

## 0. Scope and hard limits

- **0.1** Covered: lean-worker's opencode runtime, its status command, the reload and wake path of covered
  orchestrators, and the tools in `sy11a_tools` they use. (D1) `doc`
- **0.2** Not covered and not touched: `sy11a_proxyctl`, `sy11a_egressctl`, `sy11a_securityLabs`; the v1 binary
  `~/.opencode/bin/opencode`; the shared v1 database; `~/.config/opencode/plugins`. (D2) `HX-H2-v1-untouched`
- **0.3** A v2 binary is never started without `HOME`, `XDG_DATA_HOME`, `XDG_STATE_HOME`, `XDG_CONFIG_HOME` and
  `XDG_CACHE_HOME` pointing into the v2 home. The v2 installer script is never run; a v2 binary is installed only as
  in 0.5. (D2, D19) `unit` (the launcher's environment builder and the harness guard), `HX-H2-v1-untouched`
- **0.4** The v1 runtime path stays selectable until the operator says it is deleted: `--opencode v1|v2` on the
  launcher, default from `opencodeDefault` in `runtime.json` (section 13); the default stays `v1` until phase 5.
  (D1, D2) `unit`
- **0.5** A v2 binary is installed only by `LeanWorker opencode2 install <version>`, and only for a version listed in
  the embedded `opencode-versions.json` (V1; no flag, file or variable widens the list). It fetches the npm platform
  package's tarball `https://registry.npmjs.org/@opencode/cli-linux-x64/-/cli-linux-x64-<version>.tgz` (https only,
  no redirect to anything else, size and time capped) and checks its sha512 against the entry's `integrity` before
  unpacking anything. The launcher unpacks it itself (no npm, no install script): only folders and regular files, and
  an absolute name, a `..` component, a link (symbolic or hard), a device or FIFO, or a name that leaves the target
  refuses the install. It unpacks into a fresh folder under `<v2 home>/lib/`, then swaps that folder into
  `<v2 home>/lib/<version>/` (an existing one is moved aside and removed). The binary `package/bin/opencode` must be a
  regular file (made `u+x`) and is started directly (the wrapper package refuses to run without its postinstall step,
  lab). `<v2 home>/bin/opencode` is a symlink to it, replaced atomically (a new link under a temp name, renamed over
  the old one). The install never starts the binary and never runs `systemctl`. (D2, D16) `unit`

## 1. Server (S)

- **S1** One systemd user unit, `lean-worker-opencode2.service`, runs `<v2 home>/bin/opencode serve --service`
  (`Type=exec`, `WorkingDirectory=<v2 home>`, no `--port`). Under `--service` the server reads its port and password
  from `<v2 home>/.config/opencode/service.json` = `{"port": <port>, "password": "<password>"}` (mode 600), which
  `opencode2 install` writes: the port from `runtime.json`'s url, the password made once (32 random bytes, base64url)
  and kept on a later install. The unit sets no password variable (`OPENCODE_PASSWORD` and
  `OPENCODE_SERVER_PASSWORD` never appear) and has no `EnvironmentFile`, so a tool shell under the server inherits no
  password (operator ruling G2, `HX-M7-plugin-load`). The one process outside the server that holds the password in
  its environment is a v2 run's client (`OPENCODE_PASSWORD`, operator decision #232, L1); a tool shell cannot
  read it there: it runs in a pid namespace of its own (section 8a). `ExecStartPre=<LEAN_WORKER_BIN> opencode2 check --home <v2
  home>` runs the home and V3 checks before every start, a restart after a crash included (V3); `check` refuses
  unless `--home` resolves to the same real path as `runtime.json`'s v2 home, and `ExecStart=` and
  `WorkingDirectory=` use that same root, so a `runtime.json` edited after the unit was generated stops the server
  instead of passing a home it does not run from. `check` guards the v2 home against the v1 folders under the passwd
  entry's home only (the unit points `HOME` and the XDG variables into the v2 home); a custom `XDG_*` v1 folder is
  guarded by the check every launch makes from its own environment (accepted, review 3 minor-6). Its `Environment=` lines are the
  five of 0.3, `OPENCODE_DISABLE_AUTOUPDATE=true`, the three project-config switches of V3
  (`OPENCODE_DISABLE_CLAUDE_CODE=1`, `OPENCODE_DISABLE_EXTERNAL_SKILLS=1`, `OPENCODE_DISABLE_PROJECT_CONFIG=1`),
  the code-load switches of V3 (`BUN_RUNTIME_TRANSPILER_CACHE_PATH=0`, `GIT_CONFIG_COUNT`,
  `GIT_CONFIG_GLOBAL=<v2 home>/.gitconfig`, `GIT_CONFIG_NOSYSTEM=1`, `OPENCODE_DISABLE_DEFAULT_PLUGINS=1`), where the
  unit's `GIT_CONFIG_COUNT` is not the home environment's `0` but the number of the server's git pins, each written
  as `GIT_CONFIG_KEY_n`/`GIT_CONFIG_VALUE_n` (`V2Home.ServerGitPins`: `submodule.recurse=false`,
  `diff.ignoreSubmodules=all`, `status.submoduleSummary=false`, `core.fsmonitor=` (the only empty value a unit line
  may carry), `core.hooksPath=/dev/null`, `protocol.file.allow=never`, `core.untrackedCache=false`; section 8a, Git),
  `LEAN_WORKER_CONFIG_DIR=<the real lean-worker config dir>` and
  `LEAN_WORKER_BIN=<the launcher's own executable>` (for the plugins, plan G18), and
  `NUGET_PACKAGES=<real home>/.nuget/packages` (the caller's `NUGET_PACKAGES` when set; ruling G2);
  `SHELL=/bin/bash` (the user manager would pass on the login shell; the guard's quoting is POSIX and it refuses
  every shell call under another `SHELL`, P2); then
  `UnsetEnvironment=` with the cleared variables, none of which the unit sets: `OPENCODE_CONFIG OPENCODE_CONFIG_DIR
  OPENCODE_CONFIG_CONTENT OPENCODE_PERMISSION OPENCODE_SERVER_USERNAME OPENCODE_PASSWORD OPENCODE_SERVER_PASSWORD
  NODE_PATH NODE_OPTIONS BUN_OPTIONS BUN_INSTALL BUN_CONFIG_REGISTRY BUN_CONFIG_NO_VERIFY NPM_CONFIG_REGISTRY
  npm_config_registry BUN_INSTALL_CACHE_DIR BUN_INSTALL_GLOBAL_DIR BUN_CONFIG_TOKEN NPM_CONFIG_TOKEN
  GIT_CONFIG_PARAMETERS GIT_EXEC_PATH GIT_SSH_COMMAND GIT_SSH GIT_ASKPASS SSH_ASKPASS GIT_PROXY_COMMAND
  GIT_EXTERNAL_DIFF GIT_TEMPLATE_DIR GIT_DIR GIT_WORK_TREE GIT_OBJECT_DIRECTORY GIT_ALTERNATE_OBJECT_DIRECTORIES
  GIT_INDEX_FILE LD_PRELOAD
  LD_LIBRARY_PATH DOTNET_STARTUP_HOOKS DOTNET_ADDITIONAL_DEPS` (the user manager's environment could carry them and
  point the server at config V3 never reads, change its permissions or login, resolve or preload unhashed modules,
  override the checked `.gitconfig`, run a program for the git the server runs or point that git at other data (the set `GIT_CONFIG_GLOBAL` and
  `GIT_CONFIG_COUNT` override inherited ones, and the unit's own `GIT_CONFIG_KEY_n`/`GIT_CONFIG_VALUE_n` replace the
  pairs below the count while inherited ones above it stay unread), or
  inject code into the server or into the `ExecStartPre=` check; `DOTNET_ROOT` stays, the launcher may need it; nor does
  any later client built from `Environment()` pass them through),
  `Restart=on-failure`, `MemoryMax=8G`, `WantedBy=default.target`. A path or value with a character outside
  `A-Z a-z 0-9 / . _ @ + -` refuses the unit (nothing is quoted). The install also writes `<v2 home>/.gitconfig`
  holding only `[user] name` and `email`, read from the operator's global git config (git from `/usr/bin` or `/bin`);
  no other git key, no credential helper, no gh login, no NuGet credentials (ruling G2). The unit file is generated by
  `LeanWorker opencode2 unit [--output <file>]` from `runtime.json` (written atomically, mode 644, never through a
  link); nothing else writes it, and nothing here runs `systemctl`. It never uses the machine's managed service
  (`opencode service start`, port 49374). S6 decided the mode: only service mode resumes orphaned sessions at boot.
  (D3) `unit` (the generated text)
- **S2** The server's URL, the password file and the v2 home are read from `runtime.json` (section 13); nothing
  guesses a port or falls back to the default port 4096. The launcher and every v2 client read the password from
  `runtime.json`'s `passwordFile` (default `<state>/opencode2/server.password`, outside the v2 home, mode 600, the
  copy `opencode2 install` writes next to `service.json`), never from `service.json`; a v2 run's client gets it from
  the launcher as `OPENCODE_PASSWORD` (L1). (D3) `unit`
- **S3** The reachability and version call is `GET /api/info` (HTTP Basic, user `opencode`), which returns
  `{version, pid, urls, ...}`; it has no health field, so an answer with a `version` is the health check. It is
  what S4 and V1 call. `run --server` only warns on a version mismatch, so V1 is the launcher's own check. (D4, D16)
  `HX-S3-info`
- **S4** Before every v2 launch the launcher calls S3. No answer within 5 s, or a 401: exit **8** with
  `LEAN-WORKER LAUNCH FAILED: opencode 2 server at <url> does not answer; start lean-worker-opencode2.service`. It
  does not start the unit, does not pass `--standalone`, and always passes `--server <url>`. (D4)
  `HX-S4-server-down`
- **S5** The server starts on a fresh database in the v2 home; the v1 database is never opened. (D5)
  `HX-S5-fresh-db`
- **S6** Before any track moves: a restart of the server with a session in flight, in plain `serve` and in
  `serve --service` mode (both inside an isolated home). (D3, open 1) `HX-S6-restart-in-flight`. Measured on 2.4.2
  (2026-11-29, `tests/LeanWorker.Harness/MEASURED.md`): the attached `run` client exits 1 with a transport error in
  both modes. Plain `serve` does not resume the session: it stays with `time.busy` and no `time.idle`, no
  `outcome`, not active, and nothing marks it failed. `serve --service` does not detach, registers in the home's
  `service.json`, and resumes the session at once with an appended "server restarted" message, redoing the cut model
  call (its tokens are spent twice); but it files sessions it creates under `$HOME`, whatever the directory header
  says. The choice of S1's mode, and what the launcher and `status` show after a restart, are made in the phase-3
  pull request of S1 from these notes. What the launcher does (P3-04): a restart means the server process changed,
  and only that. The launcher records the server's identity when it begins to follow: the pid of the process that
  holds the server side of a verified connection opened for `GET /api/info` alone (the listener check's holder, not
  the pid the server reports about itself; when the `pid` of `/api/info` is not that holder, in another pid namespace
  for example, the launch is refused, exit 8) and that process's start time (field 22 of `/proc/<pid>/stat`). A start
  time that cannot be read when following begins refuses the launch (exit 8) before the client starts. It compares
  the identity on every reconnect after a drop, again after the re-read that catches up (a restart in between is not
  left to a later drop), and in the liveness check (every 30 s of a silent stream): another pid, or the same pid with
  another start time, is a restart; a start time that cannot be read later is a restart too (fail closed). A root
  call counts as open at a drop also while no root `session.execution.*` event has been seen yet (its start can fall
  into the drop). A drop of the stream while the same
  server process keeps running cuts no call and redoes none: it is a drop (L3: re-read and catch up), with no
  resume note, whatever was open at the drop. A restart stays pending until it is
  handled: a reconnect attempt that fails before the re-read does not forget it. Under `serve --service` the session
  is active again within 15 s (`GET /api/session/active`): the run goes on and records the note `resumed after a
  server restart; the cut call was redone: <the call open at the drop and its model, and the open tool call if
  any>`; it is not reported clean: **a resumed run reports `error`** (the cut call, possibly a tool call, ran twice),
  whatever the session's outcome. Any end of a session that had a call open at a restart carries that note and is
  never `success`, also when the session ended before the launcher saw it active again (the redone call can finish
  inside the reconnect window). Under plain `serve` the session stays busy without idle and is not active: after
  15 s the run ends `crashed` with the note `server restarted`. Both notes are in the run's summary and in
  `status.json` (`session_notes`, with `session_state`: the session's outcome, `crashed`, or `still-running` when the
  session ran on past its stop, W5), and `status` shows them in the run's row detail, live and after the end.
  - *Listener identity pack (#332), as built:* a refusal of the listener check (and of the identity read: a pid the
    server gives that is not a holder, an answer on an unchecked connection) is exit 8 with the message
    `cannot verify the process listening on <url>: <reason>`; the reason is also its detail, and the follower's drop
    and reconnect notes and `status.json`'s `error` show a refusal's detail when the message does not hold it. A
    refusal is *transient* (`LaunchRefusedException.Transient`) when a check of a new connection may not find it
    again: `/proc/net/tcp{,6}` is read in pieces while the kernel's tables change, so no listener, more than one
    listener, or more than one established socket for the connection can be a listing that left a socket out or
    listed it twice; the server side still in SYN_RECV, not established (the probe connection closed by the peer
    included) or not accepted (inode 0) when the 5 s window ends; its inode not among the expected holder's
    descriptors after the two extra reads (a server thread pre-empted inside `accept()`; the check cannot tell that
    from another holder). Definitive, never retried: not Linux, `/proc/net/tcp{,6}` unreadable or garbled, the
    listener or the server side owned by another uid, a connected socket without a local endpoint, the identity
    read's refusals, and `UnitCgroup`'s (launch only). On a transient refusal the connection is closed and the whole
    check runs once more on a new connection, inside the same call deadline (the connect callback's token: no longer
    wait) and only then is the connection used; a second refusal, of either kind, names both reasons
    (`<first>; checked again on a new connection: <second>`), and a deadline that ends the second check names the
    first reason in its "no answer". The retry is in `ServerProbe.ConnectVerifiedAsync`, so it covers every verified
    connection: the launch probe (S4, under its 5 s), the follower's identity reads and every client call.

## 2. Identity (I)

- **I1** A track name is `<repo>` or `<repo>/<name>`, matching `^[A-Za-z0-9._-]{1,64}(/[A-Za-z0-9._-]{1,64})?$`.
  On disk (T6) the `/` is written as `@`. (D6) `unit`
- **I2** An orchestrator's track is the name of the git repository it is started in (the main worktree's directory
  name, the same from a linked worktree), unless `--track <name>` is given. An opencode orchestrator is started by
  `LeanWorker opencode2 orchestrator [--track <t>] [--handoff <path>] [--model <providerID>/<modelID>]` (plan G7):
  after the checks of a v2 launch
  (S4, V1, V3) and I3 it creates the session (I4's shape with `role: orchestrator`, `owner` = its own track,
  `generation` 1, `handoff` = the absolute `--handoff`, default `<git root>/.lean-worker/handoff.md`, and `run` = the
  start's UTC time, `-orchestrator-` and 8 random hex digits) in the current directory's git root, confirms it with
  `GET /api/session/<id>`, and prints the id and the TUI command `<v2 home>/bin/opencode --server <url> -s <id>`
  (2.4.2 has no `attach`, `HX-M7-attach`); it starts no binary itself. (D6) `unit`
  As built (#490, 2026-12-20): the session is never created unpinned — the unpinned session runs the server's global
  default, which is the bug #490 fixes. The start takes `--model <providerID>/<modelID>`, split on the FIRST `/`
  into provider id and model id, both parts required: a value without `/` (or with an empty part) is refused (exit 2)
  before any server call; the body's `variant` key stays unsent (a null part sends no key). Without the option the
  model comes from `<git root>/.lean-worker/profiles.json`: `defaultProfile` → `profiles[<name>].model`, used only
  when that profile's `runtime` is `opencode` (a claude-runtime profile cannot name an opencode model). Each refusal
  is exit 2 and names `--model`: a missing profiles.json, a missing or unresolvable default (no `defaultProfile`, the
  named profile not found in `profiles`, no `model` key, profiles.json not readable), a default whose `runtime` is
  not `opencode`, and a model string without `/`. The resolution runs with the other pre-checks — before the server
  is reached and before the track lock is taken. The create pins the model in its body
  (`model: {id, providerID}`, the R7 create shape without `agent`: the orchestrator resolves its agent from the
  home-side file as before), and the two calls stand in this order: the create's pin, then — after the confirm
  (#355/#366) and the plugin check and the second list (#228) — the post-create switch of the same model
  (`POST /api/session/<id>/model`, `session.switchModel`, answered 204, L5), idempotent (the server applies it from
  the session's next model call on), belt-and-braces on the pin; its failure archives the new session and refuses,
  as every step after the create does.
- **I3** Starting an orchestrator under a track that already has a live orchestrator session is refused (exit 2).
  Live: an opencode session with that track's metadata and `role: orchestrator` that is not archived (2.4.2 has no
  `lost` state: `outcome` is `succeeded`, `failed` or `interrupted`), or a Claude record (T5) that is `running` by
  the reader's pid rule (T5 as built). (D6) `unit`, `HX-I3-track-taken`
  As built (orchestrator records pack, #273, #228): one lock per track, `<state>/orchestrators/<track@>.lock` (an
  exclusive `flock`, `HeldFile`), taken by both starts. `opencode2 orchestrator` takes it after the server checks (S4,
  V1, V3, R1), waits for it up to 30 s (`OrchestratorFiles.StartLockWait`) and is refused (exit 2) past that, and holds
  it across the Claude record check (again; the first one still runs before the server is reached), the opencode list,
  the create, the plugin check after the create and a second list. The session-start hook holds it across its opencode
  check (bounded to 3 s, now under the lock), its record reads, removals and writes; it waits for it up to 5 s
  (`OrchestratorFiles.LockWait`) and past that writes nothing and says so in the session's context. So a start and a
  hook, or two starts, of one machine and one state directory cannot both pass I3. Worst case for a hook: up to 5 s for
  the lock, then under it up to 3 s for the server, 2 s for the record read (its read budget) and 2 s for each
  `.taken.` file it reads (a FIFO swapped in after the regular-file check), plus the fsyncs of its writes: about
  5 + 3 + 2 + 2n s with n `.taken.` files. A start waits 30 s. It is the only lock either takes (no order to keep);
  the kernel drops a dead holder's `flock`, the lock file is never removed, and a hung live holder only makes the
  waiters refuse. Under it the start runs no child process (the plugin check and every session call are HTTP, `git`
  runs before the lock). The hook's server check can: with a unit configured, `ServerProbe` runs `systemctl --user
  show` (`UnitCgroup`). The lock's descriptors are opened close-on-exec, so that child never holds the lock, and it is
  killed when the 3 s check is cancelled.
  After the create the start lists the track again (#228's second belt): another live orchestrator session created
  earlier (an older `time.created`; the same, and a lower id) archives the new session and refuses (exit 2), as does a
  list that fails there. Of two racing starts, both stay only when the server's list lags behind a confirmed create
  (the later lister does not see the other yet); with a list that shows every confirmed session the later lister sees
  the other and exactly one yields. Both can refuse: when one racer's check after the create or its second list fails
  and it archives its session, the other may have listed before that archive, seen it as older and archived its own
  too, so zero orchestrators and two exit 2 (fails closed; start again). An archive that fails leaves the newer
  session live beside the older one; the refusal names it and says to archive it by hand. It covers what the lock
  cannot: no state directory known (no lock), a track that names no
  record file (I1 allows a part starting with `.`), two state directories, another host on the same server. Closed
  (#388, operator ruling 2026-12-07): a hook whose server check gets no answer in 3 s — or whose server cannot be
  checked at all — refuses and writes no record (A3 still: exit 0, the reason in the session's context and on
  stderr); until then the record was the last route to two orchestrators on one track. Still not closed: a Claude
  session and an opencode start with different state directories do not see each other's lock or record.
  As built (orchestrator residue pack, #354, #355, #285): a Claude record of the track that cannot be judged refuses
  the start (exit 2; fails closed), both before the server is reached and under the lock: one that cannot be read (no
  access, a FIFO, no answer within its read budget), holds no usable record (no JSON object, no schema 1, track or
  pid), is `stale` by the reader's pid rule (a pid that cannot be checked, an old record without `startedAt`), or is
  `running` but names another track or carries `takenBy` (`ClaudeRecordSource.TrackHolder`). The message names the
  file and the reason and says to remove the file if no Claude session holds the track. Only a `lost` record (pid
  provably not live) or no file at all lets the start go on. After the create every failure archives the start's own
  session before refusing: the confirming `GET /api/session/<id>` (fails or finds nothing; #355), the plugin check
  after the create and the second list. A confirmation that finds a session that is not this start's (the create
  answered another id than the one asked for, or an existing session with this id unchanged) archives nothing (it may
  be a live one) and refuses with "... is not archived: whether the session asked for (<id>) is this start's own,
  mangled by the server, or another session's cannot be told; check it and archive it by hand" (#366: a mismatch under
  the start's own random id may be its own session, so the refusal no longer states "not this start's session"). The archive (`PATCH {archived: true}`) is
  confirmed by reading the session back; a PATCH that fails, a read back that fails or finds nothing, or a session that
  reads back not archived is reported as not archived, "archive it by hand". A server check refused there (exit 8,
  `LaunchRefusedException`, e.g. the server stops answering) keeps its exit code, its fixed message and its detail,
  with what became of the session added to the detail; any other failure is exit 2 as before. Not closed: a create
  whose own answer fails (no answer in time, a malformed answer) may have made a session the start cannot name; it is
  not archived, and the refusal does not name it (its id would be the one the start asked for, `ses_lw` + the hash of
  `<track>/<run>`); if it exists it holds the track (fails closed) until archived by hand.
- **I4** The launcher creates every worker session itself with metadata `{track, role, run, owner, generation,
  runDir}`, where `role` is `worker`, `owner` the launching orchestrator's track, `track` the same owner track (the
  role tells a worker from its orchestrator), `runDir` the run directory's absolute path (plan G6) and `generation`
  1, or the continued run's plus one (W4); an orchestrator's session carries `handoff` (its handoff file's absolute
  path, plan G6) instead of `runDir`. It is `POST /api/session` with `metadata` (opaque, inherited by child
  sessions), `location: {directory}` (the run's worktree; 2.4.2 ignores the `x-opencode-directory` header and a
  `location[directory]` query, MEASURED.md G2) and a launcher-chosen `id` (`ses_lw` + the first 24 hex digits of
  SHA-256 of `<track>/<run>`, as K2); an existing id is answered with that session unchanged, so the launcher
  confirms id, metadata and directory with `GET /api/session/<id>` (L1) and records the id in `status.json`
  (`session_id`). (D6, D18) `HX-I4-worker-metadata`
- **I5** The owner track of a worker launch comes from `--owner-track <track>`, else `LEAN_WORKER_TRACK` in the
  environment (set by the orchestrator's start: T5 for Claude, the session metadata for opencode), else, when the
  launch has a calling session (session keys found, or a parent run), the repository name (I2). None: refused on
  v2 (exit 2); on v1 the launch goes on with `WARNING: no owner track: pass --owner-track or set LEAN_WORKER_TRACK`
  on stderr and `owner_track: null` in `status.json` and `summary.json`. The owner keys gain `track:<name>`, so
  `status --owner track:<name>` finds the run. (D6, D20) `unit` (v1), `HX-I5-no-owner` (v2)
- **I6** A successor session inherits track, owner and `handoff` and has `generation + 1` and
  `predecessor: <session id>`, all inside `metadata`. (D11) `HX-R3-succession`
  As built (P3-13): the reload plugin creates it (R3) with exactly `{track, role: orchestrator, run, owner, generation
  + 1, handoff, predecessor}` (the predecessor's `run` kept), in the predecessor's `location.directory`, with the id
  `ses_lw` + the first 24 hex of SHA-256 of `<track>/<run>#<generation + 1>`, so every plugin instance and every retry
  names the same session. `SessionMeta` reads R4's `reloadFailed` (`{at, cause}`, written by the plugin only), so a
  track whose reload failed is still found by I3, I7 and K3.
  As built (#293): the plugin inherits `track` and `owner` only when each passes the launcher's
  `OwnerKeys.ValidTrack` (1 or 2 `/` parts, each 1 to 64 of `[A-Za-z0-9._-]`) and `run` only when it passes
  `OwnerKeys.RunId` (1 to 196 of `[A-Za-z0-9._-]`, not `.` or `..`; the check `SessionMeta.Checked` applies to what
  `OrchestratorCommand.NewRunId` makes), ported with a comment naming that source. Either failing is the existing
  R4 `successor-create` at the trigger, so nothing unchecked reaches the succession prompt, the successor's metadata
  or its id's hash input.
- **I7** Sessions of a track are found by paging `GET /api/session?parentID=null&archived=false` (50 a page,
  `cursor`) and matching `metadata.track` in the client: the list route has no metadata filter. A later page sends
  only `cursor` (it carries the first page's filters). At most 100 pages are read; more is refused (exit 2). (D6)
  `unit`, `HX-I4-worker-metadata`

## 3. Status (T)

- **T1** `lw status` (`LeanWorker status`) prints one table from three sources: the v2 server, the run index, the
  Claude orchestrator records. Default scope: the whole machine. (D7, D8) `unit` (sources faked),
  `HX-T1-status-live`
- **T2** Columns: track, role, state, current step or tool, time in that step, context fill, cost, verdict. (D7)
  `unit`
- **T3** States: `running` (in `GET /api/session/active`), `waiting` (an inbox item or an open permission
  request), `idle`, `interrupted`, `failed`, `lost` (the server does not know the session), `stale` (a source
  stopped reporting). A state is never derived from the age of a file. (D7) `unit`, `HX-T3-states` (a slow step,
  a hung model call, a killed client, a SIGTERM)
- **T4** `lw status --watch` refreshes the table from `GET /api/event` and offers two actions: interrupt a session
  (L4) and send a message (K3). It asks no model. (D7) `unit` (the table model), `HX-T4-watch-actions`
- **T5** A Claude Code `SessionStart` hook (`LeanWorker hook session-start`) writes
  `<state>/orchestrators/<track@>.json` = `{schema:1, track, sessionId, pid, transcriptPath, startedAt, startTicks,
  bootId}`; I3 is checked there. The row's liveness is the pid, its fill is C4. It shows no step or tool. (D8) `unit`

  As built (P3-11): `LeanWorker hook session-start [--track <t>]` reads the hook JSON on stdin (`session_id`,
  `transcript_path`, `cwd`, `source`; at most 64 KiB of strict JSON, each field checked on its own: ids of
  `[A-Za-z0-9._-]`, paths absolute, bounded, without control characters) and always exits 0 (A3: every problem is a
  line on stderr and no record). The track is `--track`, else `LEAN_WORKER_TRACK`, else the repository name of the
  hook's `cwd` (I2, the rule of `opencode2 orchestrator`); not a track (I1, or a part starting with `.`), or no
  repository: no record. The pid is the Claude Code process: the first ancestor of the hook process (at most 8) whose
  command is not `sh`, `bash`, `zsh`, `dash`, `ksh`, `mksh`, `fish`, `busybox`, `env`, `dotnet`, `LeanWorker` or
  `lean-worker`; none, or off Linux: no record. `startTicks` is that pid's `/proc/<pid>/stat` starttime (field 22),
  `bootId` the current `/proc/sys/kernel/random/boot_id`. I3 (plan G8) runs under an exclusive lock on
  `<state>/orchestrators/<track@>.lock`: no record, a record of the same session (a resume, clear or compact fires the
   hook again) or one that is not `running` by the reader's rule is replaced; a `running` record of another session, or
   a live opencode orchestrator session of the track (checked only with a v2 server configured, bounded to 3 s; a
   server that does not answer within 3 s — or that cannot be checked at all — refuses and the hook writes no record,
   the reason in the context and on stderr, fail closed, #388) takes the track: the hook writes no record,
   prints `track <t> already has a live orchestrator (...); this session is not that track's orchestrator: end it or
  start it with another track` as SessionStart `hookSpecificOutput.additionalContext` and to stderr, and writes
  `<track@>.taken.<8 hex of SHA-256 of its session id>.json` (the record's fields plus `takenBy`, the holder's
  session id). Each run removes the track's `.taken.` files that are not `running`, and the new holder's own. Files:
  folder 0700, files 0600, written atomically (a temporary file in the folder, renamed), a link at the folder or a file
  refused. With the record written and `CLAUDE_ENV_FILE` set, `export LEAN_WORKER_TRACK=<track>` is appended to that
  file (never through a link), so the session's launches carry the owner track (I5). `install.sh` prints the hook
  entry and adds it to `~/.claude/settings.json` only with `--add-session-hook` (backup first, jq, once).

  As built (orchestrator records pack, #271, #272, #273, #274; these replace the rules above where they differ):
  - *Lock (#273):* the hook takes the track's lock first and asks the opencode server under it (I3 as built); the lock
    is shared with `opencode2 orchestrator`. Not had within 5 s (or a link or other entry at its path): no record, a
    stderr line, and the context line `lean-worker: the lock of track <t> could not be had, so the track was not
    checked for another orchestrator and this session is not recorded as its orchestrator`. When the holder was an
    `opencode2 orchestrator` start that then fails (a plugin list that stays empty, its session archived, exit 2), the
    session runs with no record and no `.taken.` file: the track is free, `status` does not show the session and
    `LEAN_WORKER_TRACK` is not exported, until its next resume, clear or compact fires the hook again (fails closed:
    zero holders, never two).
  - *Own record on an opencode refusal (#272):* when a live opencode orchestrator refuses the session and the
    track's `<track@>.json` is this same session's (an earlier start of it), that record is removed under the lock
    (a regular file with one link only), so the track never shows two orchestrators. The `.taken.` file is written
    first; a removal that fails is a stderr line naming the `.taken.` file written and the record not removed.
  - *`.taken.` files (#271):* each run removes, besides the track's `.taken.` files that are not `running`, those that
    are unparseable: read, but no JSON object, no schema 1, track or pid, no `takenBy`, empty or over 1 MiB. Only
    regular files with one link whose names have the track's `.taken.` shape; never one whose content names another
    track, never one with `<name>.lock` beside it (`<t>.taken.<8 hex>.json` is also the record name of the track
    `<t>.taken.<8 hex>`), never one that could not be read this time (no answer in time, no access, changed while read).
  - *pid walk (#274):* within the same 8 ancestors the first that is Claude Code wins: its command name is `claude`,
    or its exe (`/proc/<pid>/exe`, not followed further) is named `claude` or lies in `.../claude/versions/<version>`
    (the native installer's layout). Only when none is, the first ancestor not on the skip list is taken (the rule
    above). A wrapper (`timeout`, `nice`, `flock`, a Node shim) between the hook and Claude Code is passed over that
    way; a Claude Code whose command and exe are both `node`, under such a wrapper, still records the wrapper. Nested:
    such a `node` Claude Code within 8 hops under an outer `claude` (started from the outer one's Bash tool, say)
    records the outer pid, so its record reads `running` for as long as the outer process runs, after the inner
    session has ended: it blocks the track and never frees it (fails closed).

  As built (orchestrator residue pack, #352, #353, #354; these replace the rules above where they differ):
  - *`.taken.` name (#352):* a refused session's file is now `<track@>+taken.<8 hex of SHA-256 of its session
    id>.json`. `+` is no track character (I1), so the name is never a track's record name, and the hook of one track
    can no longer overwrite the record of the track `<t>.taken.<8 hex>`. Chosen over refusing track names that contain
    `.taken.` in I1: that would change `OwnerKeys.ValidTrack` everywhere it is used (launch, `status --owner`, session
    metadata, the reload plugin's port of it, #293), turn existing runs, sessions and records of such a track invalid
    (a session whose metadata fails the check would drop out of I3, failing open), and need a migration; the rename
    touches only the hook's own files. Files of the old name `<track@>.taken.<8 hex>.json` are still read by `status`
    (a `lost` one hidden and counted as before) and still removed by the hook under the #271 rules, the `<name>.lock`
    guard kept as a belt; the session's own old-name file (naming this track and a holder) is removed on every run of
    its hook, so a session never shows two marked rows. No track name is refused for this.
  - *Unset on a refusal (#353):* a refused session also gets `unset LEAN_WORKER_TRACK` appended to `CLAUDE_ENV_FILE`
    (the same checks as the export: an absolute path, a regular file with one link, never through a link; a failure is
    a stderr line). Claude Code sources that file, in order, before each Bash command, so the later unset wins over
    an `export` an earlier start of the same session appended when it held the track; its worker launches no longer
    carry the track (I5 falls back to `--owner-track` or the repository rule). It is appended on every refusal, also
    when the session never held the track, and also when the variable came from the user's own environment. It does
    not change the owner for the repository's default track (a session started without `--track`, the common case):
    I5's repository rule gives the same name the hook used as the default track (`OrchestratorCommand.DefaultTrackAsync`),
    so that session's worker launches still carry the held track. It only takes effect for an explicit `--track`. The
    owner is attribution only, no gate.
  - *A record that cannot be judged (#354):* a whole record of the track of another session (schema 1, track, pid,
    no `takenBy`) that is `stale` (its pid cannot be checked, an old record's start cannot be read or it has no
    `startedAt`) now takes the track like a `running` one: the hook writes no record and refuses with `track <t> has an
    orchestrator record that cannot be judged (<file>: <reason>; Claude session <id>, pid <pid>); this session is not
    that track's orchestrator: if that session is gone, remove the file and start this session again, or start it with
    another track`, plus the `.taken.` file and the unset above. A file at the record path whose content could not be
    read (no access, an I/O error, no answer within the 2 s read budget, changed while it was read, a folder) or that
    is no regular file with one link (a FIFO, a hard link) may hold a live holder's record, so it takes the track too
    (fails closed), the shape named (#366): `track <t> has an orchestrator record file that cannot be read (<file>:
    <reason>)` when the content did not come, `... that is empty or not a regular file (<file>: the record is empty or
    not a regular file)` for the length-less entry (a FIFO, a device), and `... that was read, but is not a regular
    file with one link (<file>: <reason>)` for a hard link whose content came and is no record — each `; this session
    is not that track's orchestrator: check the entry by hand, remove it when no live session holds the track, then
    start this session again, or start it with another track` (`ClaudeRecordSource.Record.ReadFailed`; the advice no
    longer says "if that session is gone", which a folder or FIFO names no session for). #366: a record whose read
    answered "not there" is not replaced either — that answer is `FileInfo.Exists`, false for every failed stat (EIO,
    ESTALE) — the hook rechecks with `StatusFile.Exists` as `TrackHolder` does, and only a real no (the path provably
    names nothing) lets it replace; a yes or an unanswered stat refuses with `... that read as not there but is not
    provably gone (<file>: the record is not there; its content was never read)`. Only a regular file whose content was read and holds
    no usable record (empty, not JSON, no schema 1, track or pid: `Record.Unparseable`) names no holder and is still
    replaced by the new record, as before: the hook cleans it up rather than refusing every later session over it.
  - *The hook and the opencode start judge some files differently (#354):* `opencode2 orchestrator` refuses (I3 as
    built), and the hook replaces: a regular file of unparseable content, a `running` file that carries `takenBy`, and
    a `stale` record that names another track than the one of its path. Both fail closed for the opencode start (its
    message says to remove the file); the hook cleans them up.
  - *An old-name `.taken.` file and the track `<t>.taken.<8 hex>` (#352):* an old-name file `<t@>.taken.<H>.json` is at
    the record path of the track `<t>.taken.<H>`. While the refused Claude session that wrote it runs, it reads
    `running` with `takenBy`, so `opencode2 orchestrator --track <t>.taken.<H>` is refused ("it is a refused session's
    file"). The block ends when that session ends (the file reads `lost` and the start goes on; the next hook of `<t>`
    removes it). It fails closed and needs such a track name.
- **T6** Run records are written to `<state>/runs/<track@>/<run>/` (`<state>` = `LEAN_WORKER_STATE_DIR`, else
  `$XDG_STATE_HOME/lean-worker`, else `~/.local/state/lean-worker`; `<run>` is the run id of the index). Phase 3
  applies it to **v2 runs only** (plan G10): their worktree keeps `.lean-worker/inbox/` only (no `runs/<run>/`, no
  `system/<sha>.md`; the `runs.jsonl` ledger of the runs root is still appended, so `cost` and `stats` count them);
  v1 and Claude runs keep `<runs-root>/runs/<run>/` until phase 5. `<track@>` is the run's owner track (I5) with
  every `/` written as `@`; a v2 run without a track (none can launch, I5) would use the literal folder `_`. A track
  with a part that starts with `.` (so no `.` or `..` part) is refused at launch (exit 2) beside I1's rules, before the
  worktree; so is a v2 launch when no state directory is known, or when `<state>/runs` or the track folder is a link.
  Both folders are made with mode 0700. A v2 run's `summary.json` carries `ended_at` (UTC). The index pointer files
  stay directly in `<state>/runs/` and name either layout by the run dir's absolute path; every reader of the index
  (`status`, `--wait`, the scan, the reaper) lists both, and the track folders are never taken for pointers.
  `status --here` still reads the runs roots only, so it does not show v2 runs (P3-10 adds them to `lw status`).
  `LeanWorker sweep-runs [--older-than-days N] [--apply]` (default 30, 0 to 36500; a dry run without `--apply`)
  removes the record directories under `<state>/runs/<track@>/` (never the v1 layout, never a pointer) whose age is
  over N days: the age is `summary.json`'s `ended_at`, else the record folder's last write time. A run that may be
  live is never swept (kept): `status.json` cannot be read, or neither it nor `summary.json` is there, or its `phase`
  is not `done` or `failed` **and** its launcher may still run (the pid is alive with the recorded start ticks and
  boot id when both are known, `/proc` cannot tell, or no launcher pid and start ticks are recorded). A `phase` not
  ended whose launcher is gone (dead pid, other start ticks or boot id) is a crashed run, swept by age like any
  other; its verdict line has `status: "crashed"` and `exit: null` unless the files say otherwise. Before a
  folder is removed one line `{run, track, owner, status, exit, endedAt, model, cost}` is appended to
  `<state>/verdicts.jsonl` (mode 0600, flushed to disk, kept): `track` is the folder's track (`null` for `_`),
  `owner` the first owner key of `status.json`, `status` `summary.json`'s (else `status.json`'s end, else `crashed` for a `phase` not ended), `exit` the
  launcher's exit code from `status.json`'s end, `endedAt` `summary.json`'s `ended_at` (else `status.json`'s end
  time), `model` and `cost` (`total_cost_usd`) `summary.json`'s; `null` for what the record does not hold. A run
  (track and run id) already in the file is not appended again, so a crash between the append and the removal leaves
  both and the next sweep removes the folder without a second line; the file is held exclusively for the whole
  `--apply` sweep, so a second sweep is refused (exit 2). Links are never followed: a track folder or record that is a
  link is refused (reported, not removed); a link inside a record is removed as a link. Exit 0 done, 1 a record was
  refused or could not be removed, 2 usage, no state directory, or `<state>/runs` or `verdicts.jsonl` a link. The
  daily user timer is `lean-worker-sweep-runs.timer` (`OnCalendar=daily`, `Persistent=true`) with
  `lean-worker-sweep-runs.service` (`Type=oneshot`, `ExecStart=<launcher> sweep-runs --apply`,
  `Environment=LEAN_WORKER_STATE_DIR=<state>` as the generating shell resolves it), printed by `LeanWorker opencode2
  unit --sweep-timer` and, like the server's unit (S1), never written or enabled by the launcher. (D9) `unit`
- **T7** `status --here` includes the runs of linked worktrees of the repository. (D20; v1 as well) `unit`
- **T8** An undelivered wake and a `budget-exceeded`, `no-usage` or `permission-denied` run are visible in the
  default table without a flag. (D13, D14, D15, D17) `unit`

As built (P3-10):
- **Sources** (`StatusSources`): the server is the one `runtime.json` names (`RuntimeConfig.FromEnvironment`), reached
  with the password file (`ServerPassword.Read`; the password never goes into argv, the table, a log or an
  exception text), the verified listener (`ServerProbe`) and the shipped-version check (V); `status` skips the
  password-inside-home and V3 pin checks. Without a configured server, a Claude record and an open wake the v1
  table, its `--json` and its goldens are unchanged; an open wake alone (a broken or removed `opencode2` block, the
  case in which wakes are not delivered) draws the one table, so its marks stay visible. The records
  (`<state>/orchestrators/*.json`, T5) are read, never written by `status`: a record that cannot be read (a link, not
  JSON) or lacks `schema: 1`, `track` or `pid` is a `stale` row with the reason in its note. A record with `startTicks`
  and `bootId` (P3-11, issue #268): another boot than the current one is `lost`; the same boot with a live pid (not a
  zombie) whose `/proc/<pid>/stat` starttime is `startTicks` is `running`, other ticks a reused pid, `lost`; gone or
  exited is `lost`; no clock is read, so a wall-clock step does not move the result. An older record without them
  keeps the P3-10 rule: `running` only when the live pid's process started no later than its `startedAt`
  (`/proc/<pid>/stat` starttime over `sysconf(_SC_CLK_TCK)` plus `/proc/stat` `btime`, 2 s slack), a later start
  `lost`. `/proc` that cannot tell, a current boot id that cannot be read, an old record without `startedAt`, or any
  record off Linux is `stale`, never `running` unverified. The fill of a `running` record is C4 over its
  `transcriptPath` (`ClaudeTranscriptFill`, read under the scan's budget; a path that is not a regular file or cannot
  be read, no call since the last compaction, no `window` for the model or an invalid `context-line.json` give `-`,
  never an error row); the row's step is `-`. A `.taken.` file (a session the hook refused) is a row of its track with
  the attention mark and the note `! track-taken (held by <id>)`; its liveness is the same pid rule.
  As built (#271): a `.taken.` row that is `lost` is left out of the table in every scope that adds the records, as an
  idle session of another tool is, and counted in the header (`<n> lost track-taken records not shown`); a `stale`
  one or one that cannot be read is still a row. `status` still only reads; the hook removes the file.
  `opencode2 orchestrator` refuses (exit 2) a track whose `<track@>.json` is `running` by this rule, before it
  reaches the server (and again under the track's lock, I3 as built); #354: also one whose `<track@>.json` is there but
  not `lost` (it cannot be judged, I3 as built). The wake log `<state>/wakes/undelivered.jsonl` (K4) is read without a lock (the writers
  hold it only for one append), its last 1 MiB at most; a torn last line is skipped.
- **Scope** (T1): with a configured server and no `--here`, `--run` or `--owner`, `status` (one-shot, `--json` and
  `--watch`, not `--wait`) reads the index as `--all` and the header names it `whole machine (...)`. `--here` and
  `--run` add no server or record rows; `--owner track:<t>` adds that track's; another `--owner` adds none.
- **Server reads** (`ServerSource`, every answer untrusted: bounded sizes, a wrong type refused per field, never a
  crash; one 10 s deadline per snapshot): `GET /api/session?parentID=null&archived=false&limit=50` paged by cursor
  (I7's page bound; a repeated cursor ends it, with a note), `GET /api/session/active`, `GET /api/permission/request`
  for the default location and each session's directory (at most 16), `GET /api/session/<id>/inbox` for sessions not
  active (at most 64) and `GET /api/session/<id>` for each session id a run recorded that the list lacks (404:
  `lost`); at most 4 at once. The lookups run first, so a joined run's archived session gets its waiting reads too;
  the permission and inbox slots go first to active sessions, then the launcher's (a track in their metadata) and the
  joined runs', then other tools' (orchestrators first within each). A failed list or active read makes the snapshot
  stale; a failed sub-read only drops its item and is counted in the header note. A session whose permission read
  (its location's) or inbox read was skipped by a bound or failed is recorded (`ServerSnapshot.PermissionsUnchecked`,
  `InboxUnchecked`): it is never shown `idle` or `running` with confidence (its state reads `stale`, its note
  `waiting not checked`, and the header counts such sessions); `waiting`, `interrupted` and `failed` stay as read. An
  active session's inbox is not read and it is in `InboxUnchecked` too, which counts only once it is not active: when
  an event ends its execution in the watch, it reads `stale` and the event asks for a snapshot at once. A permission
  read whose list is longer than 10,000 items (`MaxItems`, the rest not read) does not count its location as read.
- **Merge** (`StatusMerge`): one row per run or session, joined by `status.json` `session_id` only when the session's
  `metadata.run` is the run id (a session the server does not show, lost or stale, stays joined by its id). A
  recorded session the server shows as another run's is not joined: the run keeps its own state, its note says
  `session mismatch`, the session is a row of its own, and the watch's actions refuse the run's row. A session no run
  joins is a row when its metadata names a track or it is running or waiting (or active with its waiting not
  checked); an idle session of another tool is counted in the header only. Each record is a row; each open wake whose
  run the index no longer lists is a row. States as T3, in order: stale (no answer), lost (404), waiting (an open
  permission request, or not active with an inbox item), running (active), interrupted or failed (the outcome),
  failed (busy without idle and not active: cut by a restart), idle; running or idle become stale when the waiting
  reads are missing (above). A run without a session keeps the reader's state; an ended one shows idle or failed by
  its end. The fill of a worker session row is `-`; a Claude record's is C4 from its transcript (P3-11, above). An
  opencode orchestrator session's (P3-13) is C1 as the reload plugin computes it: for each live one (role
  `orchestrator`, not archived, with a directory; at most 64) `GET /api/session/<id>/message?order=desc&type=assistant&limit=50`
  gives the newest finished assistant step (an id and a `finish`; all-zero fields skipped, C6; the newest finished
  one without valid tokens gives none), its five fields over min(`limit.input`, `limit.context`) of that message's own
  model from `GET /api/model` for the session's directory (read once per directory per snapshot); anything missing is
  `-`. The desc order and the type filter are the openapi's, not measured: a server that ignores them gives an older
  fill or `-`; one past the 64 gets no read and shows `-`. The same reads check, per live orchestrator directory (at
  most 16), `GET /api/plugin?location[directory]=` (R1's location check: `lean-worker-reload` listed `active` as a
  local plugin from its pinned folder, a `source.path` of `<v2 home>/plugins/lean-worker-reload` or below it, the v2
  home being runtime.json's `opencode2.home`, as the launch checks match it; a folder of that name elsewhere does not
  count; the answer for that location; the folder's hash is not compared, as `status` skips V3): a failed check (the
  plugin not listed active from that folder, another location answered, an error status) marks the rows there
  `! reload plugin not active here`; a live orchestrator whose check did not run (its directory past the 16, the read
  cut by the deadline or the connection or its answer not readable, no directory, the v2 home not known) is marked
  `! reload plugin not checked` (the cut read also counts in the header's failed reads). A row never has both; a live
  orchestrator row with neither was checked and the plugin is active where it runs (#295).
- **T8 marks** (a `!` after the verdict and in the note; a marked row is never cut by the listing's window): a
  `budget-exceeded`, `no-usage` or `permission-denied` run; an undelivered wake (`status.json` `wake: undelivered`,
  `pending` while the launcher is dead, or a `undelivered.jsonl` id without a `delivered` line, unless `status.json`
  says `pending` while the launcher lives); `reloadFailed` in a session's metadata (`! reload failed (<cause>)`, the
  cause from `reloadFailed.cause`, P3-13); a live orchestrator whose location does not show the reload plugin active
  (`! reload plugin not active here`, P3-13), or whose location check did not run (`! reload plugin not checked`,
  #295).
- **Table** (`UnifiedTable`, T2): TRACK, ROLE, STATE, NAME, STEP, TIME, FILL, COST, VERDICT, NOTE. On a terminal the
  width drops FILL, COST, TIME, ROLE, STEP, TRACK, NOTE in that order; STATE, NAME and VERDICT stay; a marked row's
  verdict is fitted to its column less 2 and ` !` appended, so the mark is never cut. Every cell is cleaned
  (`TerminalText`). `--json` rows carry a `table` object (`source`, the cells, `marks`, `session_id`).
- **`--watch`** (T4, `WatchFeed`, `WatchActions`): the index, the files, the server snapshot and `GET /api/event` each
  run on a loop of their own; the draw loop reads their latest copies and never awaits a source. Events update an
  overlay (state, step, permissions, inbox, cost) on top of the last snapshot; a new session or a dropped stream asks
  for a snapshot at once; the stream is reopened after 1 s doubling to 30 s. A snapshot that fails keeps the last
  sessions, marked stale. An index read that fails keeps the last rows, its time (the first failure since the last
  good read) and reason go in the header, and the index rows not known to have ended read `stale` until a read
  succeeds (a one-shot `status` reads the index once and has no earlier rows to freeze: its read fails as in v1).
  Keys: up/down (or
  k/j) select a row, `i` interrupt (L4) and `m` message (K3, `msg_lw` id, delivery `steer`), each confirmed with `y`;
  `a` acknowledges, `q` quits. The session is fixed when the action is chosen; a row whose session is archived, or a
  run's row with a session mismatch, is refused. Right before the call `GET /api/session/<id>` checks the target
  again: archived, gone (404), or (a run's row) its `metadata.run` no longer the run id refuses it ("target
  changed"). The message id is made at the confirmation and kept per session and text: a retry of the same text to
  the same session after an unknown outcome reuses it (K2: no second turn), also after sends to other sessions in
  between; a retry that ends before its POST (the re-check failed, timed out or refused) keeps it, and only a call
  with that id that answered drops it. Once the POST was sent, a timeout or error reads "outcome unknown (msg_... may
  have landed)", never "failed". One action runs at a time, on a connection of its own, bounded at 20 s (its only
  deadline: neither a stop signal nor quitting cuts it), its answer in the footer. `q` with an action in flight
  waits for its answer up to 20 s (the footer says so; `q` again abandons it) and prints the answer, or "outcome
  unknown" when abandoned, on the restored terminal. A stop signal (Ctrl+C is SIGINT on Unix; SIGTERM, SIGHUP) with
  an action in flight does the same: the first one starts the wait and does not end the process, a second abandons
  the wait, a third ends the process at once. The v1 watch is unchanged without a v2 source; when the state
  directory is known it re-runs the file check every interval and, once an open wake or a Claude record appears,
  hands the latest listing over to the one table's watch.

As built (status pack, #264 #265 #266 #267 #269 #275 #296; these replace the rules above where they differ):
- **#264 (rows)**: the listing's window always keeps `stale` rows and rows whose liveness is unknown, except legacy
  rows (no status file), which keep the age rule (m1). A snapshot
  that holds a session's running flag and does not show it active clears the step its events left (m3). The session
  lookups take the live runs' ids first, then the window's rows', then the rest, within the 64 (m12). When the selected
  row goes away no row is selected, and `i`/`m` are refused ("the selected row is gone; select a row (up/down) first")
  until up/down selects one; the first draw still selects the first row (m10).
- **#265 (sources)**: a session left busy without idle and not active is `failed` only after a second look: it is
  looked up again (at most 64) and the active set is read once more; one shown ended or running then is not a cut, one
  the second look could not settle reads `stale` with a header count (m2). The watch's event overlay evicts sessions a
  snapshot settled (nothing on top, no step), keeps at most 20,000 permission and inbox items over all sessions, and an
  event past either bound asks for a snapshot at most once per 5 s (m4). A wake-log tail cut at 1 MiB, or open wakes
  dropped past 1000, is a header problem (m6). The wake log's open is tried again up to 3 times 25 ms apart; in the
  watch a failed read keeps the last good set's marks, its problem in the header (m7). A records folder not listed in
  time, or records past the 200 not read, is a header note (m8).
- **#266**: every connection of `status` also runs the launch path's v2 home check, password-inside-home check and,
  with the server's version, the V3 pin check, read-only; a failure is a header problem (`v2 launches would refuse:
  ...`), never a refusal of `status` (the `status` skips sentence above no longer holds).
- **#267**: after an interrupt whose outcome is unknown, the session's `Busy` time its re-check saw is kept; a retry
  whose re-check shows another `Busy` is refused ("a new turn began since; choose again") and the kept time dropped;
  an interrupt that answered drops it.
- **#269**: an exception out of the draw loop restores the terminal, prints the final line and ends the call in
  flight; a closed output then ends the watch (exit 0), any other failure is thrown again (N1-a). During a wait `q`
  started, the first stop signal abandons it (N1-b). At the v1 -> one-table hand-over the one table starts from the
  states the last v1 listing drawn showed (keyed by both the v1 and the one-table key), so a run that ended in between
  rings or is bold, or prints `running -> failed` in line mode (N3-a).
- **#275**: in `--watch` a Claude record's transcript read is cached per (path, size, mtime) of the opened file (at
  most 200 paths, the least recently used dropped).
- **#296**: the orchestrator fill's page must be newest-first by each message's numeric `time.created` (none later
  than the one before it, every message with one); otherwise the fill is `-`.
- The watch's server and event loops end on no exception but the watch's own cancellation (a failed round is
  dropped and the next opens a new connection).

## 4. Context fill (C)

- **C1** fill = (`input` + `cache.read` + `cache.write` + `output` + `reasoning`) of the last
  `session.step.ended` of the root session / min(`limit.input`, `limit.context`) of the session's model, the limit
  from `GET /api/model` with the project as `location[directory]=<abs>` or the `x-opencode-directory` header (a
  plain `directory=` is not read by the source, though lab L6 got an answer with it). `limit.input` is optional:
  when it is absent the divisor is `limit.context`, as opencode's own window is; a limit of 0 is unknown (C5).
  `input` is the non-cached part (lab L2). The session's cumulative `tokens` field is never used (lab L5). (D10)
  `unit`, `HX-C1-fill-cached`
- **C2** `context-line.json` (section 13) holds the line: `default` 0.40 and optional per-model entries. Status,
  the reload trigger (R1) and the worker wrap-up (W1) read it through one reader; no per-project file is read. A
  missing file means the default alone. (D10) `unit`
- **C3** An entry with `line` above 0.40 needs `reason` and `signedBy: "operator"`; without them the file is
  invalid and every reader fails loudly (status: an error row; a launch: exit 2; the plugin: no tool of an
  orchestrator runs but reading and writing its handoff until the file is fixed, R1 as built). (D10) `unit`
- **C4** For a Claude session the same sum (input + cache creation + cache read + output) is taken from the
  transcript's last assistant usage, over the `window` of the model's entry in `context-line.json`. The Claude
  entries' `line` is set under Claude Code's measured compaction point (open item 5); until it is measured the
  default applies. (D12) `unit` (transcript fixtures with a compaction boundary and a sidechain)
- **C5** A model with no known limit (none from the server, no `window` entry) is an error row in `status` and
  refuses a launch (exit 2). (D10) `unit`, `HX-C5-unknown-limit`
- **C6** A finished step without token numbers (no `tokens`, or all of them zero) keeps the last fill, sets
  `fillStale`, and increments `noUsageSteps` in the run record; a step with numbers resets it. A step counts as
  without numbers only when `tokens` (Claude: `usage`) is missing, or no field is a positive number: a field that
  is not a number (null, a string) counts as 0, so a step with any positive field resets the streak, and its fill
  reads the fields the way the meter does (a field that is not a number as 0). Three in a row end the run as
  `no-usage`. The rule is on since the count of open item 4 (#185): over 49,030 opencode steps the longest
  stretch without numbers was 1. (D14) `unit`, `HX-C6-no-usage`

## 5. Reload of an opencode orchestrator (R)

- **R1** One server plugin, `lean-worker-reload`, loaded from the v2 home and pinned to an exact version (V3),
  checks C1 for every root session whose metadata says `role: orchestrator`. v2 has no step-end hook: the plugin
  acts in `ctx.session.hook("context")`, which runs before each model call, and reads the session's newest finished
  step there through the server (`GET /api/session/<id>/message`), so no model call starts past the line
  unchecked. `session.step.ended` through `ctx.event.subscribe` arrives asynchronously, possibly after the next
  call's hook (HX-R2-handoff-asked on 028af64), so it is only a cache, never the source. (D11) `HX-R1-reload-line`
- **R2** At the line it posts a steering message (`ctx.session.synthetic`, `delivery: "steer"`) asking for the
  handoff (the track's handoff path from the session's metadata) and blocks every tool but reading and writing that
  path (`ctx.tool.hook("execute.before")` throws). (D11) `HX-R2-handoff-asked`
  Amended (2026-12-19/20, sessionctl#30): the steer asks the ending session, in the handoff file it writes, for a
  first-level `Succession: continue — <one line: the next round>` or `Succession: none` line (sessionctl WP-L4's
  handoff shape) declaring whether mintable work remains, so the external trigger (R7) can read the declaration; it
  counts only with R3's write evidence for exactly that file. The changed steer text SHIPPED (commit 6bf9bee — the
  slice the R7 design carried as slice 5 and the #491 amendment renumbered slice 6, the declaration steer serving
  both succession paths; plugin version 1.1.0, `PluginPins` recomputed), and the steer text above is superseded by
  the shipped one.
  Amended (2026-12-20, #491): after the handoff the succession itself is R9's in-session revert-restart (the
  primary). R2's detection is unchanged; its one-steer-per-life rule is restated, because the plugin's built
  assumption "one generation is one session" breaks under R9: a revert-restart starts a NEW session life under the
  SAME id, so a life is the stretch between reverts, not a session id. The trigger marks do not survive a revert
  (R9's plugin-side obligation — the full clearing list and the revert detection, of which the #304 clock rule is
  only the shared-clocks part: the next check rebuilds from the empty read, so the new life
  is not at its line until a new crossing), and a NEW crossing in the same id is a new line event whose steer id
  salts the key with the CURRENT life's OLDEST-ROW id — the message listing's oldest row, whatever its type
  (R9's steer-key rule (a), r2 — the server's `sha(sessionID, key)` dedupe may outlast the revert; unmeasured;
  retargeted r3, the re-review's BLOCKER: not "first user message" — the succession prompt is delivered by the
  synthetic route and a fresh life's oldest row IS that synthetic prompt, so no user row exists to salt with),
  so the second life's handoff steer cannot be silently dropped as a duplicate of the first life's.
- **R1, R2 as built** (P3-12; `skills/lean-worker/opencode2/lean-worker-reload/`, a package folder embedded,
  installed, hashed and checked exactly as `lean-worker-guard`, V3):
  - *Sessions:* only root sessions (no `parentID`) whose `metadata.role` is `orchestrator`; every other session gets
    no check, no steer and no refusal (the guard owns workers, and passes these root orchestrator sessions through
    untouched when they carry an absolute `handoff` and no `runDir`, P2, #277). A session is classified only from a real answer (an
    object whose `id` is the session's, with an object `metadata`). A failed read of a session not known as an
    orchestrator is not acted on and a line goes to the plugin's log (the server's stderr); a failed read of one known
    as an orchestrator (its role remembered or its state kept) blocks it with cause `session-read` and one steer.
  - *Step:* each check reads the session's messages through the server (`GET /api/session/<id>/message`,
    `order=asc`, 200 per page following `cursor.next`, at most 100 pages, 32 MiB and 10 s in all, every field
    typed). The step is the newest finished `assistant` message (an id and a `finish`): its five C1 fields (never the
    cumulative `tokens`), valid only when each is a finite non-negative number (the launcher's `ValidTokens`); one
    whose fields are all zero keeps the last fill (C6: the finished one before it is taken). No finished assistant
    message yet: no check (the first call).
  - *Cache:* the plugin iterates `ctx.event.subscribe` and keeps, per session, the message id and five fields of the
    last `session.step.ended` with valid tokens, at most 1,000 sessions (the least recently recorded unblocked one
    dropped first). A check uses them only when they name the message its read found newest, never instead of the
    read. The loop awaits nothing; a session's role is looked up beside it. A stream that ends is subscribed again
    after 1 s, doubling to 30 s.
  - *Check* (`ctx.session.hook("context")`, before every model call; the message read, the line and the limit side by
    side): fill = the step's sum / min(`limit.input`, `limit.context`) of the call's model (else the session's)
    from `GET /api/model` with `location[directory]` = the session's directory (HTTP Basic with the password of the
    v2 home's
    `service.json`; a known limit cached per model and directory for the plugin's life, an unknown one asked again);
    the line from `$LEAN_WORKER_BIN context-line --model <provider/model> --json` (argv, no shell; the unit sets
    `LEAN_WORKER_BIN` and `LEAN_WORKER_CONFIG_DIR`, plan G18), cached per model while the user's and the shipped
    `context-line.json` keep their inode, size, mtime and ctime.
  - *Fail closed (C3, C5):* the command's non-zero exit (an invalid file), an answer without a line, a missing
    `LEAN_WORKER_BIN` or `LEAN_WORKER_CONFIG_DIR`, an unknown limit (absent or 0, the model not named, the call
    failing), or a step that cannot be read (the message read failing, timing out, too large or of the wrong shape, or
    the newest finished assistant message without valid tokens) blocks the session's tools as at the line, with one
    steer per cause and session saying why (a cause that comes back blocks again without a second steer); the next
    check that finds the cause gone unblocks. A read with no finished step is a step-read failure for a session that
    had a step; otherwise (the first call) it is not checked and lifts only a step-read block (any other cause stays).
  - *At the line* (fill >= line): the session stays blocked for its life (P3-13 ends it). One steer per session
    (`ctx.session.synthetic`, `delivery: "steer"`) names `metadata.handoff` and asks for the handoff written there and
    the turn ended; a session without a usable handoff (absolute, at most 4,096 characters, no `..`, no control
    character, not in a refused folder, not a hard link: #298 below) is blocked from every tool and its steer names the missing key. Each steer's id is `msg_lw` + the first
    24 hex of SHA-256(session id + NUL + key), the key `line` or the fail-closed cause, so every plugin instance and
    every retry sends the same id. What keeps a resend (a retry, a plugin reload, a server restart) from a second
    delivery is the server's id dedupe of `synthetic` (MEASURED `HX-R2-steer-repeat`: the same id posted twice, both
    200, delivers once and starts one execution, to an idle session and during a turn). A key whose id the check's
    message read already holds is not sent; that skip is an optimisation and covers only a steer already delivered,
    since a queued steer is not listed by `GET /api/session/<id>/message` while the call after the crossing step is
    held (MEASURED `HX-R2-steer-visible`, 10 reads over 2 s: the user prompt and the assistant only). The text is kept
    until a call answers; a failure is logged and the same steer sent again on the next check; a call unanswered after
    20 s counts as unanswered (sent again, same id, on the next check). The check does not wait for the call: a steer
    sent from the `context` hook reaches the next model call, not the one the hook precedes (MEASURED HX-R1); the tools
    of the call in between are already blocked.
  - *Block:* `execute.before` throws for every call but a `read`, `write` or `edit` naming exactly one path, with no
    `..` part, whose real path (deepest existing ancestor resolved, as the guard resolves it) is the handoff's, and
    whose handoff passes #298's check again at that call (follow-up m3).
  - *Concurrency:* a check reads the cache and writes its result only after its last await, in one synchronous run;
    a check whose result a later-started check of the same session already wrote drops its own; one call is in
    flight per steer key, so overlapping checks send it once; `execute.before` awaits nothing for a session a check
    has written a state for. A session without one whose role is not known as other (after a plugin reload or a
    server restart) is checked by `execute.before` first (one check per session at a time, at most 30 s); a session
    that proves to be an orchestrator but whose read or check failed is refused.
  - *State:* in memory per plugin instance, behind `state(sessionId)` (fill, line, steered, blockedSince, cause; P3-13
    adds reloadFailed and done), a test seam only: R3 never decides on it alone. A server restart or a plugin reload loses it: the session's next check or tool call rebuilds it from the
    message read (a session past its line is blocked again at that check; its steer is skipped when the read lists
    it, else sent again with the same id and delivered once by the server's dedupe, `HX-R2-steer-repeat`).
  - `opencode2 orchestrator` refuses (exit 2) unless the server's version entry pins `lean-worker-reload` and
    `GET /api/plugin` lists it active (the guard's list rule), for the server's default location and, before the
    create, for the git root the session is placed in (a project's plugin folder or config applies at its location
    only); after the create the git root's list is read again, and a failure archives the new session (exit 2). A
    worker launch does not need it. `status` (one-shot and `--watch`, each snapshot) repeats the location check for
    each live orchestrator's directory (P3-13, T8 above).
  - *P3-13 changes to the above:* a check without a request model takes the session's model, else the model of the
    newest finished assistant message of its read (#282); a probe (`execute.before`'s check of a session without a
    state, or the scan's, R3 below) may block and refuse but never steers. The session read bounds `ctx.session.get`
    by 5 s and, when it fails (a throw, no answer, an answer that is not the session), reads `GET /api/session/<id>`
    through the plugin's server access (#283). A session whose metadata has `reloadFailed` is never at its line.
- **R3** When the handoff file is written it creates the successor (I6), prompts it with the handoff path and
  waits for the successor's first finished step (`ctx.session.create` with `metadata`, then `.prompt`). Only then it
  archives the predecessor (`PATCH /api/session/<id>` `{archived: true}`). (D11) `HX-R3-succession`
  Amended (2026-12-20, #491): R3's spawn succession — and R7's ladder below — is the FALLBACK path, taken when the
  revert triple of R9 (the primary) fails: a stage or commit refused past the busy 409's ride-out, or the session
  unreadable — and taken only after R9's clear-before-fallback rung has removed a boundary a refused commit left
  staged (a refused commit leaves the boundary standing, and children's replies are withheld while it does; the
  suppression must not outlive the primary path). The PLUGIN-side fires only once R9's arbitration hold has
  expired and its revert detection found no collapse (R9's rule, r2 — the plugin holds its spawn for the revert
  window first, or the successor forks the track before any revert can run); after a revert-caused
  `reloadFailed` park the plugin never fires — it stands down and the tick runs the ladder (the arbitration,
  r2). Same detection signal, same handoff. The declaration gate: the PLUGIN has none today — it spawns on
  write plus turn end — so the plugin-obligations slice ADDS it to the plugin's spawn (LANDED, 2026-12-21,
  #491 slice 6, plugin `lean-worker-reload` 1.2.0; the hold, the revert detection, the exact clearing, the salted
  keys and the fired-held-drive suppression landed with it): before the hold's spawn
  decision the plugin reads the `Succession:` line from the handoff file it just steered for (the same #298
  safe-read the trigger's read-back already makes, the plugin's own write evidence anchoring it), and
  `Succession: none` — and a missing or malformed line, Q3's default — spawns nothing (a `none` session stays
  the parked lane it declared: no spawn, no park, the drive ends — and a drive ended at this gate is a FIRED
  drive deciding NO `no-handoff` park either, R9's fired-held-drive rule, r3: the fired drive is its own
  handoff evidence, so the built 10-minute check must not catch the session after the gate ends its drive).
  R4's wording stands (the plugin does not
  retry the succession; the external trigger does).
- **R4** A failure in R2 or R3 (no handoff in 10 minutes, successor create or first step failed) unblocks the
  predecessor and writes `reloadFailed: {at, cause}` into the predecessor's `metadata`; `status` shows it. (A
  plugin's own `rpc.<id>.<event>` events are not used: on 2.4.2 `ctx.rpc` offers only `register`, and no publish
  route was found, `HX-M7-plugin-api`.) (D11)
  `HX-R4-reload-failures`
- **R5** `compaction.buffer` in the v2 home config is set so that native compaction starts 5 points above the
  highest line in use; the plugin's `ctx.session.hook("compaction")` sets the handoff as the result's summary (it
  skips the model call; it cannot veto the compaction). (D11)
  `HX-R5-compaction-backstop`
- **R3, R4, R5 as built** (P3-13, the same plugin; #279, #282, #283 folded in):
  - *Trigger (R3):* a session at its line (blocked, no `reloadFailed`) whose handoff was written and whose turn then
    ended. Written: a `write` or `edit` of exactly the handoff path seen in `tool.hook("execute.after")` with status
    `completed` (#289 below; any other status is not a write), or, from the message read (what survives a plugin reload), a tool part of an assistant
    message after the crossing step (the first finished step whose fill reached the line; the line steer's message
    when the fill cannot be recomputed) with that name, `state.status: "completed"` and the handoff path. Ended: a
    `session.execution.*` end event after the write, or an `idle` message after it in the read. And the file reads back
    non-empty (a regular file, opened without following a final link, at most 64 KiB read; the opened file's real path
    passes #298's list again and its link count is 1, else it is not read and a log line says why). Until then it
    stays blocked.
  - *Succession (R3, I6):* one step per drive, every step decided from what the server holds. The successor's id is
    deterministic (I6). Absent and triggered: `POST /api/session {id, metadata, location: {directory}, model, agent}`
    (an existing id is answered unchanged, I4; `model` as 2.4.2's create body's `Model.Ref` `{id, providerID,
    variant?}` and `agent` as its `Agent.ID`, both taken from the predecessor's newest finished assistant message, else
    from the predecessor session, each left out when neither names one), confirmed with `GET /api/session/<id>` (the id, the seven keys, the directory, not
    archived, no parent); a failed create or confirmation is tried again on the next drive, 3 attempts in all.
    Present: it must be this predecessor's successor; it is prompted by `ctx.session.synthetic` with the fixed id
    `msg_lw` + 24 hex of SHA-256(successor id + NUL + `succession`), `delivery: "steer"` (to an idle session one call,
    HX-K5 a; a resend of the same id is delivered once), again at most once a minute until its message read lists that
    id; the predecessor is re-read right before each prompt post (and before the create POST): a `reloadFailed` found
    there stops the succession as below. While the read does not list the prompt the drive ends after its post attempt
    (a wake's turn before the prompt is not the first step). Then the drive waits for the successor's first finished
    assistant message after the prompt in its read (not the event alone); one whose `finish` is `error` or that carries
    an `error`, or an `idle` message with outcome `failed` after the prompt and before it, is a failed step. Then the
    predecessor is re-read (an R4 decided meanwhile keeps it live) and archived (`PATCH /api/session/<id> {archived:
    true}`, a repeat is a no-op), confirmed by `time.archived` in a read. Once a read showed that first step no failed
    drive decides any R4 cause: each drive goes straight to the archive, retried with no clock and no read of the
    successor's messages (the predecessor stays held, the successor works). That mark, and R4's clocks below, are
    succession marks kept in a map under a registered Symbol of `globalThis`, so every plugin instance in the server
    process and every reload shares them (a server restart loses them).
  - *Failures (R4):* `no-handoff` (10 minutes after the crossing step's `time.created` when a read lists it, #292
    below; else after the line steer, its message's `time.created` when the read lists it, else when this plugin
    instance first saw the line; with no trigger and no successor), `successor-create` (3
    failed attempts, unless a re-read then finds the successor, whose answer was lost: the drive goes on with it; a session holding the successor's id that is not this predecessor's successor, or a predecessor
    without track, owner, run and an integer generation, decided at the trigger: before it such a session stays
    blocked as at its line), `successor-first-step` (no finished step within 10 minutes of the successor's
    `time.created`, or a failed one). Both waits are 10 minutes unless the server's environment sets
    `LEAN_WORKER_RELOAD_WAIT_SECONDS` (read as the plugin reads `LEAN_WORKER_BIN`): an integer 5..600 is the wait in
    seconds; anything else is 600 with a line in the plugin's log. A drive whose read fails (the predecessor, its
    messages, the successor or its messages) counts against the clock of where the succession stands:
    `successor-first-step` from the successor's `time.created` once it was confirmed, `successor-create` from the
    trigger once seen (by a read, or by the hooks' marks alone: a handoff write in `execute.after`, then an execution
    end event), `no-handoff` from the line steer before; past it that cause is decided, so a read that keeps
    failing never holds the session blocked beyond the wait (the metadata write then retries as below). `no-handoff`
    is decided only after a read of the successor's id answered 404: a failed read of it throws (before the trigger
    too), and past the wait the successor is re-read first: found, the drive goes on as after its create (no cause);
    the re-read failing again, nothing is decided until twice the wait has passed, then `no-handoff` (a successor
    read that never answers cannot hold the session for good). Likewise `successor-first-step` by a failed drive is
    decided only after a re-read of the successor's messages: a step after its prompt there sets the first-step mark
    and decides nothing; the re-read failing, nothing is decided until twice the wait (and #302 below). A session that no longer reads
    as an orchestrator loses its state and any block (one log line); the guard owns it. A `reloadFailed` found in the
    predecessor's metadata (another instance's decision, read by a drive, a check or the archive's re-read) unblocks
    it. On any: the predecessor is unblocked at once (no line block
    and no line steer for the rest of its life: a session whose metadata has `reloadFailed` is never at its line, also
    after a reload), then its metadata is re-read and written whole with `reloadFailed: {at: <ISO time>, cause}`
    (`ctx.session.update` replaces the metadata, HX-M7-plugin-api; `PATCH /api/session/<id> {metadata}` when it fails),
    confirmed by a re-read and written again on the next drive until it holds. The plugin does not retry the
    succession; the external trigger (R7) does (amended 2026-12-19/20, sessionctl#30). Then the
    sweep: after any R4 (this instance's own cause or another's `reloadFailed`) a shared "sweep pending" mark keeps
    the predecessor driven, unblocked throughout, until a read shows its successor at 404, not this predecessor's
    successor, archived, or with a finished step after its succession prompt. A successor created unprompted, or
    prompted without a step, is archived (`PATCH /api/session/<id> {archived: true}`, confirmed by `time.archived` in
    a read). A failed sweep is tried again on each drive; the 15 s timer and the scan drive a pending sweep (the scan
    although the metadata says `reloadFailed`), and a check that unblocks on `reloadFailed` drives at once. A successor
    that already took its step stays, with a log line naming both: `status` then shows two live orchestrators of the
    track (the predecessor marked `! reload failed (<cause>)`), I3 refuses a new start, and K3 wakes the higher
    generation. An archived successor whose first step is still running is interrupted after its archive (#300
    below); when that fails, the turn finishes in the archived session.
    One cause per succession: the decided `{cause, at}` is a shared succession mark beside the sweep's, set wherever a
    decision sets the sweep. Another instance that holds the predecessor at its line adopts it at once (its tool
    guard, a check or a drive, before any read or sweep): unblocked with that cause, and the same `{cause, at}` kept
    as its own write, so whichever instance drives writes it while the metadata lacks `reloadFailed`; no instance
    decides a second cause. A failing write never holds the sweep back, and a failing sweep never keeps any instance
    blocked.
  - *#279:* while no successor exists, a drive whose read shows the turn ended (the newest message an `idle` one) and
    the line steer's id not listed posts the line steer again with the same id (`msg_lw` + SHA-256(id + NUL + `line`));
    listed means delivered. At most once a minute per plugin instance.
  - *Reload pack R1 (#289, #290, #293, #294, #298, #299), as built:*
    - *#289 (R3, R5):* R3's hook path counts a handoff write only for `execute.after` status `completed`, the one
      success status MEASURED.md records (the message part's `state.status` of a done write, `HX-R3-succession`;
      HX-M7-plugin-api a records only that `execute.after` adds `status`); every other status, an unknown one included,
      is not a write. R5 adds the handoff to the compaction request only when its current contents are this session's
      own write (review round, M2): the time of this session's last completed `write` or `edit` of the *current*
      handoff path is the later of the R3 written mark (which stores the path and the time; a mark of another path is
      no evidence) and the newest such tool part in the session's message read (bounded as R1's; the part's own
      `time.completed`, 2.4.2's `Session.Message.Assistant.Tool` `time.{created, ran, completed}`, since its
      `ToolState.Completed` has no time; a part without `time.completed` is no evidence, with no fallback to the
      message's time: follow-up m1). The later of the file's mtime and ctime, both taken with `fstat` on the descriptor
      the text is read from, must not be later than that time + 2 s (follow-up m2: a file moved, copied with `cp -p` or
      `touch`ed over the handoff keeps an old mtime but gets a new ctime, which no user can set). No such write, an
      unknown mtime or ctime, or a later one (another session's write, such as a second track's orchestrator in the
      same repository or a kept successor, or a file moved over it): nothing is added, and a log line names why. An mtime after the session's `time.created` is no evidence on its own. The added
      text no longer claims the handoff is newer than the conversation; it says it is the handoff this session wrote
      before the compaction.
    - *#290 (R4):* a decided failure is made durable before the unblock: first a `synthetic` steer with the fixed id
      `steerId(predecessor, "reloadFailed")` (`msg_lw` + 24 hex of SHA-256(id + NUL + `reloadFailed`)) and a fixed text
      naming the cause, bounded by 5 s; then the unblock; then the metadata write as before. A failed post is logged and
      the session unblocked all the same (no session held for ever; the metadata write is then the only record). Any
      read of the session's messages that lists that id (a check's, a drive's) treats it exactly as `reloadFailed` in
      its metadata: never at its line again, no new succession, the sweep as after another instance's decision. The
      marker, as any steer, is listed only once delivered (`HX-R2-steer-visible`) and to an idle session starts one
      call (HX-K5 a); its text tells the session its tools are unblocked.
    - *#293 (I6):* see I6 as built: track, owner and run are inherited only as the launcher checks them.
    - *#294 (R3):* the successor's `model` is kept only when `<providerID>/<id>` matches the plugin's `MODEL_NAME`
      (no leading `-`, no space or control character), is at most 400 characters in all and each `/`-part is at most
      200 characters (a `variant` only
      when a plain name of at most 200); the `agent` only when a plain name (the class of a `MODEL_NAME` part, no `/`)
      of at most 200 characters. A value named but refused is left out of the create body (the server's default), with a
      log line; a value not named falls back to the predecessor session's, itself checked the same way.
    - *#298 (R1-R5):* the handoff path is not usable (so R1's block refuses every tool, and R3 and R5 never read or send
      it) when its path or its real path (the deepest existing ancestor resolved) is inside `/proc`, `/sys`, `/dev`, the
      v2 home (the plugin's own), `~/.ssh`, `~/.gnupg`, `~/.aws`, `~/.docker`, `~/.kube`, `~/.config/gh`,
      `~/.config/opencode`, `~/.local/share/opencode`, `~/.nuget` or `~/.local/state/lean-worker` (the launcher's
      default state folder, with the default password file) (each also by its own real path), or is `~/.netrc`,
      `~/.git-credentials` or the server's password file as `<LEAN_WORKER_CONFIG_DIR>/runtime.json`'s
      `opencode2.passwordFile` names it (read once at setup; `~/` is the passwd home). `~` is checked under both homes,
      as the launcher's `V2Home.ThisUsersV1Folders` (review round, M1): the passwd entry's home, which `HOME` does not
      change (the server and every v2 client run with `HOME` = the v2 home, so `os.homedir()` alone protected only the
      v2 home), and `$HOME`. The v2 server runs plugins under Bun: there the passwd home is read from `/etc/passwd`
      (the entry of the effective uid), else taken from `os.userInfo().homedir` only when that differs from `$HOME`;
      under node (the tests) it is `os.userInfo().homedir` (getpwuid_r). No absolute passwd home: every handoff is
      refused, the reason naming why. Read-back (R3, R5; review minors 4, 5): the opened file's real path
      (`/proc/self/fd/<fd>`) is checked on the same list (unreadable: refused) and a link count other than 1 (a hard
      link, or a file removed since) is refused; then nothing is read and a log line says why. The path check itself
      (follow-up m3) also refuses an existing regular file at the path (links followed) whose link count is not 1, so
      the R2 steer names it; and R1's guard runs the whole check again for every read, write or edit of the handoff it
      would allow, refusing the call when it fails (a link placed at the path or a parent folder since the check, a hard
      link). Not covered: a state folder or password file the operator moved with `LEAN_WORKER_STATE_DIR` or
      `XDG_STATE_HOME` and runtime.json does not name (the server's environment carries neither); and an operator `HOME`
      other than the passwd home (follow-up m4): the plugin cannot see it (the server's `HOME` is the v2 home), so the
      refused `~` places under it are not checked, and `opencode2.passwordFile`'s `~/` is taken against the passwd home,
      while the launcher (`RuntimeConfig.Expand`) takes it against its own `HOME`, so such a file is not refused either. One constant list, defence in depth; the reason names
      the rule, not the path. `<git root>/.lean-worker/handoff.md` and repository paths such as
      `docs/handoff/next-session.md` stay usable.
    - *#299 (R4):* after the confirming read of the `reloadFailed` write, every key but `reloadFailed` is compared
      with the read before the write; a difference is a concurrent writer's: merged (its keys win, `reloadFailed` stays
      this write's) and written again, 3 writes in all in one drive; past that, a confirmed `reloadFailed` is kept with
      a log line (else the next drive writes again, as before). No new wait. A change that lands between the read and
      the write is overwritten unseen (no version or ETag to compare; not closed).
  - *Reload pack R2 (#291, #292, #300-#305), as built:*
    - *#291 (resumption):* each plugin instance takes a number at setup from a process-wide counter under a registered
      Symbol of `globalThis`. A second registered Symbol holds the live mark: the highest instance number whose hook
      has fired in this process. Each hook (context, compaction, `execute.before`/`after`; the plugin registers no
      permission hook) first sets `live = max(live, its number)`, as does a turn-end event an instance handles for a
      session at its line whose hooks fire on that instance. An instance below the live mark is superseded: its timers
      (the 15 s drive, the scan) and its drives return at once; a timer that fires then is not scheduled again (one
      log line). Its hooks still run, and a kick from them drives nothing. Before any hook fired (live 0, e.g. right
      after a server start) no instance is superseded, and an instance set up later but silent is not superseded
      either (both may drive; the shared chain keeps one drive at a time). A value of another shape under either key
      is replaced. Not "newest by setup", because 2.4.2 sets the plugin up more than once in one server and a session's
      hooks fire on one instance only, which need not be the last one set up (MEASURED.md HX-M7-plugin-load r1-r3,
      HX-R3-reload-realm): gating by setup stopped the very instance that held the session, and R3 never ran. The
      shared marks and the drive chain stay shared.
    - *#292 (R4):* `no-handoff`'s clock starts at the crossing step's `time.created` (the first finished step whose
      fill reached the line, the anchor R3's trigger uses), kept once a read lists it; only when no read found it (the
      divisor or the line not known) the line steer's `time.created`, else when this instance saw the line. A reload
      before the line steer is listed no longer restarts the clock; the hold is never shorter than the wait from the
      crossing.
    - *#300 (sweep):* MEASURED.md records an abort route for a running turn on 2.4.2 (`HX-T3-states`:
      `POST /api/session/<id>/interrupt` ends a running turn `outcome: "interrupted"`), so after the sweep's confirmed
      archive of a successor it calls that route (bounded by 5 s, its answer's `interrupted` logged; a failure logged
      only, the sweep is settled all the same). Not measured: the interrupt of an *archived* session; when it fails, the
      running first step finishes in the archived session, a one-turn overlap with the unblocked predecessor.
    - *#301 (R3, R4, sweep):* one rule decides whether the successor took its first step: a finished step after its
      succession prompt, with no failed `idle` before it, that is not itself a failed step (finish `error` or an
      error). The create's next step, the failed drive's re-read and the sweep all use it; the sweep archives a
      successor whose first step failed (it used to keep it as a second live orchestrator).
    - *#302 (R4):* a failed re-read of the successor's messages sets a shared `rereadFailedAt` once in the process;
      `successor-first-step` by a failed drive is decided only when, besides twice the wait from the successor's
      `time.created`, the wait has passed since the later of that and `rereadFailedAt`. After a server restart (fresh
      marks, an old `time.created`) two failed reads alone no longer decide it.
    - *#303 (sweep):* a predecessor read at 404 settles its sweep (logged). The sweep has a deadline: twice the wait
      after this process first ran it (a shared `sweepSince`); past it the sweep settles with a log line naming the
      successor and its last failure (an archive refused every time, a message read past its caps, a read that never
      answers). Settling never unblocks or archives anything; a later sweep starts a new deadline.
    - *#304 (R4):* when a check puts a session at its line anew and the shared marks hold no successor, no decided
      cause and no sweep, the succession clocks (trigger, successor, #302's `rereadFailedAt`, #303's `sweepSince`)
      start again (logged), so a session rebuilt below its line by a compaction does not inherit an old trigger.
      This also restarts a trigger clock another instance set in the same life before a reload (longer, not shorter).
      (#491: the same non-inheritance is R9's plugin-side obligation for a REVERTED session — after a revert commit
      the next check rebuilds from the empty read; the design's plugin-obligations slice lands it, with the
      arbitration hold, the spawn re-check and the steer-key regeneration — LANDED (2026-12-21, #491 slice 6:
      `clearLife` clears decided/successor with the #304 clocks, `lifeCollapsed` detects, `saltedSteerId`
      regenerates the keys).)
    - *#305 (R3):* before the straight-to-archive path (first step seen) archives the predecessor, one read of the
      successor (no message read): 404, archived, or not this predecessor's successor takes the confirmation's path
      (`successor-create`, the predecessor unblocked and kept live, the sweep as after any R4); a failed read archives
      nothing now and the next drive tries again (no cause is decided, as before, once the first step was seen).
  - *Reload pack R3 (#278, #280, #281, #284, #328, #329, #330), as built:*
    - *#278 (R1):* only known orchestrators have a state. The event subscriber keeps the step of a session not yet
      classified in a map of its own (1000 at most, the oldest dropped first); classified as an orchestrator, the step
      moves into its state (a check's step already there is kept), as anything else it is dropped. A state dropped
      during its own check gets the check's result in the session's current state, unless a later check already wrote
      that one or runs on it, or the session now reads as `other` (no state is brought back for it).
    - *#280 (C1, C5):* `context-line --model <m> --json` already prints `resolved.window` (the entry's validated
      window, `null` when none) through `ContextLine.Resolve`; no launcher change. The plugin divides by it only when
      `GET /api/model` lists no limit for the model (`ModelLimits.Resolve`'s precedence); a value that is not a
      positive integer is no window; neither: `unknown-limit`.
    - *#281, #330 (R1):* the check reads `order=desc&limit=200` following `cursor.next` (the cursor query as the asc
      read sends it; not measured on 2.4.2), with the asc read's page, byte and time caps, each message checked for
      order by `time.created` across pages (as `OrchestratorReads.NewestFirst`), and stops at the page that holds the
      newest finished assistant message with a positive field (past zero-token steps) or the newest finished one
      without valid tokens. A page out of order (or a message without `time.created`) falls back to the whole `asc`
      read. So does a check where the `reloadFailed` marker decides (the metadata without `reloadFailed`, and the
      session at its line in the check's state or the current one, or the step read at or over it, by the tokens the fill uses: the cached ones when they name
      the same message): the marker may lie past the stop. So does a partial read that does not hold the step the
      subscriber cached last; when no cached step exists, page 1's window is trusted on its order check alone (a
      server that sorts each page but windows from the oldest messages is not detected then). Steps with equal
      `time.created` may be ordered differently by the asc and desc reads, so the newest step picked can differ. Past
      the caps the whole read stays a `step-read` block (no unblock after a wait). The drives (the crossing step is the *first* one at the
      line), the successor's message reads (the prompt's place, or its absence) and R5's write evidence keep the whole
      read.
    - *#284 (R1):* the first call's branch (no finished step read, none had) lifts a `session-read` block too. A
      session reverted before its first finished step, or with only zero-token steps, after one was recorded stays
      `step-read` (fail closed; not changed). A session answer whose `id` matches and whose `metadata` is absent or
      `null` is a good read: remembered as `other`, not read again on each call, only for a session not known as an
      orchestrator, and only when `GET /api/session/<id>` answers plain for the same id too (a plain answer from
      `ctx.session.get` is never taken alone; that GET failing is a failed read). For a known one (its role remembered as one, or a check has written its state) such an answer is
      a failed read, as before: the check blocks it with `session-read`, and no caller (the check, the subscriber's
      classification, the drive, the scan's probe, compaction) changes its role to `other` from it.
    - *#328 (R4):* a shared per-session "posting" mark is set before the `reloadFailed` marker's post is awaited and
      cleared after it; the tool guard waits on it (at most 5 s) and then re-reads the decided mark before it adopts;
      a check's synchronous adopt does not adopt while it is set and kicks a drive (chained behind the deciding one)
      instead. A marker found (by a check or a drive) with no `reloadFailed` in the metadata and no decided mark is
      taken over as this instance's write: the cause whose fixed marker text the message holds, else `step-read`; `at`
      from the marker's `time.created` (else now); the next drive writes it. m3 (both the post and the write fail,
      then a restart) stays the drive's log line "reloadFailed could not be written".
    - *#329 (R4):* when any confirming read (before the concurrent-writer test), or the drive's read at entry, shows a
      `reloadFailed` other than this instance's, the earlier by `at` is kept: theirs is never written over when it is
      earlier (a merge write carries theirs), ours is written, or written again, within the 3 writes when theirs is
      later or has no valid `at`; both values are logged once, and every log line names the value actually read. Past
      the 3 writes with a later value read, the drive fails, the write stays pending and the next drive compares
      again, against the earliest value seen: an adopted earlier value (one whose cause the plugin writes) becomes the
      pending write. Without compare-and-set the two-writer race is not fully closed: the earlier value wins whenever either
      side re-reads after the other's write.
    - *#330 (R2):* the line and failure steers name the model only when it matches `MODEL_NAME` (at most 400
      characters); otherwise "its model", and an `unknown-limit` reason no longer quotes an unnamed model. A model
      longer than 400 characters is now `unknown-limit` (it was looked up).
  - *Resumption and concurrency:* a timer drives each session at its line every 15 s; a scan (10 s after setup, then
    every 60 s) pages `GET /api/session?parentID=null&archived=false` and probes each orchestrator without a state (no
    steer), so an idle predecessor is found again after a plugin reload or a server restart; the execution end events
    and a handoff write in `execute.after` drive at once. Drives of one session never overlap within the server
    process: they are chained on a map under a registered Symbol of `globalThis`, shared by every instance of the
    plugin there (an older instance keeps its hooks, but its timers and drives stop once a newer instance's hook has fired: #291 below), as are the succession marks (R4's clocks, the
    first-step mark, the sweep, the decided cause). Each drive re-reads the predecessor, the successor
    and their messages; a second instance that gets there finds the same successor id, the same prompt id (deduped)
    and an archive that repeats as a no-op. Not closed: instances in separate realms would not share the chain (not
    measured); then two drives may cross; the re-reads of `reloadFailed` before the create and the prompt narrow, but
    do not close, a `no-handoff` written while the other creates the successor. A `reloadFailed` decided but not
    yet written is lost with a reload; the new instance then drives the session from the start.
  - *Compaction (R5):* `session.hook("compaction")` gets the compaction model request (`sessionID`, `model`,
    `system`, `messages`, `options`, `agent`, `tools`; HX-M7-plugin-api d). Measured on 2.4.2
    (`HX-R5-compaction-backstop` on 0067f4f): a `summary` set on it is ignored; the summary model call still runs
    (5 stub requests, none with the handoff text) and the handoff is not in the session's messages; the summary
    instruction is the last user message of that call. So the hook, for an orchestrator whose handoff file reads back
    non-empty (at most 64 KiB, read as R3's read-back) and whose current contents are its own write (#289 above), adds the handoff's text, under a line asking the summary to
    carry it whole, to the request: to `system` (a string: appended; a list of strings, of `{type: "text", text}` or
    of `{role: "system", content}`: one more entry of that shape), else to `messages` (one user message, in the last
    message's content shape, before the last). A request of neither shape is left as is, with a log line naming it.
    Which of the two 2.4.2 forwards to the summary model is for `HX-R5-compaction-backstop` to show; nothing depends on
    the call being skipped (R5 above assumed it would be; 2.4.2 does not). `opencode2 install` writes `compaction: {buffer:
    "N%"}` into the v2 home config (plan G17), N = floor(100 - 5 - the highest line in percent) over the default and
    every model entry of the operator's and the shipped `context-line.json` (0.40: `"55%"`, compaction at 45 % of the
    window; a line above 0.94 holds N at 1), and prints the string with what it came from. V3's config check allows
    `compaction` only as exactly `{buffer: "<1-99>%"}`; a config without it (an install before P3-13) passes. At a v2
    launch (and at `status`'s launch check) the buffer is recomputed from the host's context line and compared (#297):
    a config whose buffer differs from what the line now computes — a buffer the line cannot produce — refuses (exit
    2, naming both numbers), so raising or lowering a line needs a reinstall; the configured value is never rewritten.
- **R6** The battery for R1-R5: fill 39 % no reload; 41 % reload; successor alive; predecessor archived; each
  failure path of R4; what an attached TUI does (recorded here when measured). (D11, open 2) the `HX-R*` cases
- **R7** The external succession trigger (2026-12-19/20, sessionctl#30; design
  `docs/design/succession-on-exhaustion.md`, its Q1-Q8 ruled by the operator; amended 2026-12-20, #491: the spawn
  ladder demotes to the FALLBACK succession — the primary is R9's in-session revert-restart, and this ladder is
  taken when the revert triple fails or the states below leave the revert path unrunnable; Q5 as amended: the
  predecessor's end is the revert-restart itself when the triple succeeds, the archive otherwise). The plugin path
  (R1-R5) stays the fast path; the #491 arbitration adds ONE obligation to it — R3's spawn holds for the revert
  window and re-checks before spawning (R9's rule; LANDED by the plugin-obligations slice, 2026-12-21, plugin
  1.2.0) — and R7 closes
  the states in which an exhausted owner with
  mintable work is parked or stuck anyway (R4's park, a plugin not active or reloaded, a session the plugin does not
  classify, a server restart before R3's drive) when the revert did not or could not run. sessionctl's tick (the
  30 s census, `lw-runs-waits` G1) drives the trigger: for
  each track whose succession flag is on it calls `LeanWorker opencode2 succeed --track <t> [--dry-run] [--json]`
  (exit 0 done or skipped, 2 refused, nonzero failed). The tick owns *when* only; lean-worker owns the decision and
  every primitive (Q2, no code linking — the dependency direction is the plugin's `$LEAN_WORKER_BIN context-line`
  call). The flag is per track (Q7), default off; the step ships disabled and the operator turns it on per track
  after each slice's live probe. Ruled:
  - *The signal* (all six must hold, evaluated per track from the server and the filesystem, never from a cache):
    (1) the owner resolved per I7/K3 — the not-archived root orchestrator session of the track with the highest
    `generation`, exactly one candidate (two live orchestrators is already a `status` fault per R4's sweep note, and
    it refuses); a session the plugin does not classify (no `role: orchestrator`, no usable `handoff` key — the
    design's G-c gap, Q1's #30 case) is a candidate all the same, and the verb synthesises the successor's metadata
    from sessionctl's track registry, the handoff path from the registry too when the session names none; (2)
    exhausted — the last finished step's fill >= the model's line, computed as R2 computes it, or
    `metadata.reloadFailed` set, or the session blocked at the line with an ended turn; an unreadable fill or limit
    is not exhausted (fail closed); (3) the turn ended (the newest message an `idle` one, or the session not in
    `GET /api/session/active`); (4) the handoff present and valid per #298 and written after the crossing step —
    R3's write evidence, a completed `write`/`edit` tool part of exactly that path after the crossing step; an mtime
    after the session's `time.created` is no evidence on its own; (5) the handoff's first-level `Succession:` line
    (the declaration R2's steer asks for): `continue — <one line: the next round>` or `none`, counted only when
    (4)'s evidence holds; (6) no successor yet, by the deterministic id (I6's `ses_lw` + 24 hex of
    SHA-256(`<track>/<run>#<generation + 1>`); `GET /api/session/<id>` answering 200 resumes the ladder at its step,
    it does not skip).
  - *Not candidates:* a session that ended cleanly below the line; one over the line whose handoff says
    `Succession: none` (a parked lane stays as it is and still wakes on operator word through K3); one whose handoff
    is stale (not written after the crossing step); an archived session; a worker run (not an orchestrator); a
    session whose handoff is the native compaction's summary (R5's backstop, no handoff file written): that case
    stays manual (Q6).
  - *The ladder* (R3's identities reused, so the plugin and the verb race harmlessly: the same deterministic
    successor id, I6; the same steer id, `msg_lw` + 24 hex of SHA-256(successor id + NUL + `succession`); the
    server's id dedupe, `HX-R2-steer-repeat`, makes a double delivery a no-op): under the track's succession lock
    (`<state>/tracks/<track@>.succession.lock`, exclusive `flock` through `HeldFile`, the same mechanism and folder
    as the track lease's decision lock; it serialises two ticks and two verbs; it is not the dispatch lease — a
    succession is not a launch, a worker still in flight keeps its lease, and the successor's later launches meet
    the lease like any orchestrator's, with the `--after <run>` escape) the verb re-evaluates the signal
    (`--dry-run` stops here and prints the decision and the reason), stages the agent file into the successor's
    project scope (`V2AgentFile` — `S`'s `location.directory`, else the track's git root; the model by R3's rule,
    Q8: the predecessor's newest finished assistant message, else the predecessor session — an operator-set track
    model does not win), spawns `POST /api/session {id, metadata, location: {directory}, model, agent}` with
    metadata `{track, role: orchestrator, run, owner, generation + 1, handoff, predecessor: <S.id>}` (an existing
    id answered unchanged, I4), confirmed by `GET /api/session/<id>` (id, metadata, directory, not archived, no
    parent), steers `POST /api/session/<id>/synthetic` with the flat `{id, text, delivery: "steer"}` body naming
    the handoff path (and carrying the text of a wake that triggered the succession, K5's second leg), waits for
    liveness (a finished step after the prompt that is not a failed one, #301's rule, within 10 minutes, R4's
    clock), and only then archives the predecessor (`PATCH /api/session/<id>` `{archived: true}`, confirmed by
    `time.archived` in a read) — archive only, no interrupt (Q5).
  - *Failure posture:* the plugin does not retry the succession; the external trigger does (R4 as amended). A
    create refused after 3 attempts, a steer never listed, a first step missed, or an archive refused leaves both
    sessions as they stand — a successor is never archived empty by the verb — and the next tick resumes the ladder
    at its step; a second consecutive missed first step raises `needs-attention`. A missing or malformed
    `Succession:` line on a fresh, write-evidenced handoff spawns nothing and raises `needs-attention` (Q3; a spawn
    default could loop). The loop guard refuses a succession when the predecessor's generation was created under
    20 minutes ago or finished fewer than 10 steps, and caps the track at 6 generations per 24 h — config defaults,
    not spec constants (Q4); tripped, it spawns nothing and raises `needs-attention` (#491: the guard bounds the
    spawn ladder only — R9's revert-restart is not a spawn: it keeps the session id and generation and does not
    consume the cap. Two consequences stated by the #491 review: the revert-restart itself has no loop bound yet —
    a session that re-exhausts at once after each revert could revert for ever; the bound is the design's Q11,
    pending the operator. And a fallback that follows a revert measures the guard's age from the session's
    ORIGINAL `time.created`, which a revert keeps (measured), so a freshly reverted session that re-exhausts
    reads as too young and the guard refuses the spawn). The verb refuses to act while
    the plugin's drive is live (no `reloadFailed` and the `no-handoff` clock not yet past is **wait**, not spawn
    — the 10-minute `no-handoff` clock is RULED for the verb but UNBUILT in it, the design's marker verbatim: as
    built code the clock exists only in the plugin's drive, r4)
    and waits a 3-minute grace after the turn ended when `reloadFailed` is absent — a posture that governs the
    FALLBACK (spawn) arm only. Amended (r2, the re-review's BLOCKER: the r1 text let the plugin's 90 s hold expire
    inside this 3-minute grace, so the plugin spawned the successor before the revert could run — the very fork
    the hold was meant to prevent): R9's revert arm skips the grace entirely — the grace guards against racing a
    live turn, and at R9's trigger the handoff is written and the turn has already ended — and never waits on the
    plugin's drive: the tick's first `succeed` after the turn end runs the triple at once. The verb goes first,
    unconditionally; the plugin yields the window instead (R9's hold and re-check, the arbitration below).
  - *Wakes:* a wake queued for an exhausted owner with a valid handoff is itself the mintable-work signal (the
    design's G-e gap): the verb runs first with the wake text carried into the steer, and the wake then reports
    delivered to the successor (a 409 on its id is "accepted earlier", K2); a wake whose owner is exhausted without
    a valid handoff stays undelivered for the handoff, as K5 rules.
  - *State:* per attempt in `<state>/succession/<track@>.json` (`{predecessor, successor, step, attempts, at}`), a
    cache for `status` and the notices only; every decision is re-derived from the server (amended r3 — ONE
    exception: R9's pending-prompt rung, below, persists the boundary-target id and the pending-prompt fact BEFORE
    the revert commit, and that row is AUTHORITATIVE, not a cache, until the rung retires it — amended r4 (the
    re-review 3's BLOCKER), a row retires FOUR ways (the fourth added by the re-review 4's follow-up 4, the
    disposition taken): the prompt sent and the row cleared (the commit happened), the commit proven never to have
    happened (the target still listed) with the row dropped, the (e) park winning with the row dropped, or the
    prompt parked needs-attention past its retries with the row dropped — and the commit itself does not happen
    unless the row is verified on disk first (the rung below): its input is un-derivable after the commit, because
    the staged-on row is gone from the listing).
- **R8** Claude windows keep handoff-and-relaunch through `idle-handoff` and `relaunch` (sy11a_tools), with the
  line of C4 in place of the absolute 300,000 tokens. (D12) `unit` (their self-tests, sy11a_tools)
- **R9** In-session revert-restart succession — the PRIMARY path (operator ruling 2026-12-20, #491; measured seam:
  MEASURED.md `HX-R9-revert-restart-probe` (renamed in place from `HX-S0-revert-restart-probe` by the #491 review
  amendment), the live 2.4.2 probe on the scratch session `ses_probe_rev_20261220_183735`; the probe's report and
  `raw/calls.tsv` are kept in the tree beside the case,
  `tests/LeanWorker.Harness/fixtures/revert-probe-20261220/` — a reboot must not lose the evidence; the original
  run tree lived under `/tmp/opencode/revert-probe-20261220-183735/`). At the context line
  the ending session writes the handoff as today (R2's steer; the `Succession:` declaration gate applies unchanged,
  Q3), then the succession side of the launcher truncates the SAME session in place: `POST
  /api/session/<id>/revert/stage` with the OLDEST ROW of the session's message listing as `{messageID}`, whatever
  its type — amended r3 (the re-review's BLOCKER): NOT "the first user message". The succession prompt is
  delivered by the synthetic route (below; MEASURED.md records the delivered item as `type: "synthetic"`), so a
  second life has NO user row to stage on, and under the old wording an operator-typed message would silently
  become the revert's target while the synthetic prompt and its work survived it. That `revert/stage` accepts a
  SYNTHETIC message id is an OPEN measurement — the probe staged only user rows — and a gate item of
  `HX-R9-revert-restart`, which stages a synthetic-targeted boundary (the real flow always produces one); and a
  SWITCH row is OPEN the same way (amended r4, the re-review 3's MAJOR): MEASURED.md records `agent-switched` and
  `model-switched` rows AHEAD of the first user message (the HX-M7-session-config (d) listing), and the #490 orchestrator start
  switches the model right after create — so a REAL first life's oldest row is often a switch row, neither user
  nor synthetic. That the stage and commit accept one, and what a commit on a switch row does to the session's
  pinned model or agent (whether the commit undoes them — the metadata gate below covers only role, handoff and
  generation), is unmeasured, and it is a gate item of `HX-R9-revert-restart` too: the gate stages on the
  session's REAL first-life oldest row and reads the session row's `model` and `agent` after the commit. The
  stage itself answers (200,
  `{data: Session.Revert {messageID, files: []}}` — the staged boundary shows on the session row as `revert`; no
  `partID`/`snapshot` machinery appeared without file state worth snapshotting), then `POST
  /api/session/<id>/revert/commit` (204). The boundary drops from the target message INCLUSIVE and keeps strictly
  before it, so a commit on the oldest row empties the history under the SAME session id (the probe's oldest row
  was its first user message) — measured: the
  six-row two-turn history shrank to an empty listing, and the row kept its id and `time.created`, with
  `revert` cleared to null by the commit itself (no separate clear after a success). The row's METADATA survival
  is an OPEN measurement, not a claimed one: the probe's create body was `{id, location}` only, so the session
  carried no metadata to keep — that role, handoff and generation survive a commit intact is unmeasured, and it
  is a gate item of the seam's live case (`HX-R9-revert-restart`, the implementation slice): a
  metadata-carrying scratch session must survive the commit with those keys intact before the seam ships (the
  path reads them back for everything else). What is EXPECTATION, not measurement: nothing in the triple's
  mechanics touches the track's lease, the wake routing (K3) or the operator's window — no spawn, no archive, the
  same id — so they are expected to carry over unchanged; the probe observed none of them (no lease holder, no
  wake, no attached client in the scratch run), and the window claim additionally awaits the open TUI gate (a TUI
  client attached across a commit was deliberately not run — MEASURED.md's entry). A revert-restart is not a
  spawn, and R7's loop guards bound the FALLBACK only. The session
  stays usable: the succession prompt — the R3/R7 steer text naming the handoff path ("continue from the handoff")
  — is delivered to the same session as its fresh first prompt, its synthetic id `msg_lw` + 24 hex of
  SHA-256(session id + NUL + `succession` + NUL + the REVERTED life's OLDEST-ROW id, whatever its type) — the
  session is its own successor, and the salt is the boundary target the stage call itself names (`{messageID}`),
  read from the same listing the steer keys' component (a) comes from — and the probe ran a third prompt
  in-session right after a commit, which is that property at the API level (the steer/synthetic route itself is
  measured, P3-12); a
  SECOND revert-restart of the same session must not reuse a prompt id an earlier life already delivered — each
  life's revert stages on its own oldest row, so each life's prompt id differs. The NEW life's own
  oldest-row id cannot serve here (r2): the fresh prompt itself is about to become that row (in a fresh life it
  IS the listing's first and oldest row), so the id would be self-referential — the verb salts with the boundary
  target it read from the listing to stage, and PERSISTS it before the commit (r3, below), and keeps it for the
  retries (the commit-succeeded-prompt-failed rung).
  A keep-handoff variant is stated here, not built: if a variant wants the turn that carried the handoff to
  survive, the boundary must target the first message AFTER that turn (the boundary keeps everything strictly
  before the target; targeting the handoff turn's own user message would drop it) — the full-restart flavor above
  is the recommended default (the design's Q10, open for the operator). Failure posture: the busy 409
  (`SessionBusyError`,
  the body `_tag`/`sessionID`/`message`, matching the openapi fixture's `SessionBusyErrorEncoded`) is ridden out,
  not fatal — the refused call is retried after the session goes idle, and the attempt itself does not disturb a
  running turn; the openapi fixture lists the 409 for the COMMIT as well as the stage (L5). A refused STAGE
  leaves nothing to clean (no staged boundary was created, the row's `revert` stays null — measured). A refused
  COMMIT leaves the boundary STAGED, and a staged boundary withholds children's finish replies (below) — so its
  failure rung DELETEs `…/revert` (the clear, 204; the call appends the synthetic `idle` row) and confirms
  `revert` back to null BEFORE the fallback handover, so the suppression is not left standing indefinitely, and
  DELETES the pending-prompt row with the clear (amended r4, the re-review 3's BLOCKER: a row left standing would
  say "prompt" while the `reloadFailed` park the fallback writes says "spawn" — the park wins, the precedence at
  (d) below; the handover to the fallback retires the row); a
  clear that fails is retried before any fallback step. The FALLBACK (the R3/R7 spawn ladder) is taken when the
  revert triple fails past that rung: a stage or commit refused past the
  ride-out, or the session unreadable — same detection signal, same handoff; the declaration gate applies on both
  sides (the verb has it built, 5aa4491; the plugin's is added by the plugin-obligations slice — the R3
  amendment; added, 2026-12-21, plugin 1.2.0), and after the park the TICK ALONE runs the ladder, the plugin standing down (the arbitration
  below, r2) — the parked owner's next tick enters the ladder DIRECTLY: the verb does not re-attempt the revert
  once `reloadFailed` names a revert rung ((e), r3 — otherwise the next tick could re-attempt the revert
  indefinitely). The measured
  side semantics this rule rests on (2.4.2, the probe): every turn end appends an `idle` message row (carrying the
  turn's `outcome`), and the revert clear (`DELETE /api/session/<id>/revert`, which discards a staged boundary)
  appends one too — a synthetic turn-end row; message-list diffs around `revert` calls must expect it (harmless to
  the meter and to succession's finished-step scan, which filter on `type: "assistant"`); a `finish: "error"` step
  counts as a finished step with `tokens: null` — the SHAPE is measured; the fill-hiding consequence (the meter
  returns null on it, never skipping over it to an older step, so an errored final turn shows no fill even when
  older steps had usage) is READ FROM `OrchestratorReads`' code, not observed with real usage (the probe's turns
  produced none — the implementation slice's usage-bearing live probe closes it);
  archival lives in `time.archived` (no boolean on the row) and is accepted while a turn is in flight; in-flight
  assistant rows can lag out of the message listing (a poller must not conclude "no assistant row yet ⇒ turn not
  started" from a single listing); and while a boundary is staged, a child session WITHHOLDS its finish reply to
  this session — the openapi create-body docstring (a docstring, not a probe observation) says only "unless the
  parent has a staged revert": the reply is withheld while the boundary stands, not deferred, and may be LOST
  across the stage-to-commit window. That loss is exactly why the refused-commit rung clears the boundary before
  any fallback (above), and a revert-restart on a session with attached workers holds the window only as long as
  the ride-out requires.
  The state that survives the same id — what this rule must assume across a revert, each with its status:
  (a) the steer dedupe keys are `sha(sessionID, key)` (`msg_lw` + 24 hex of SHA-256(session id + NUL + key)) and
  the server dedupes by id (`HX-R2-steer-repeat`); whether a dedupe entry OUTLASTS a revert is UNMEASURED — open,
  into the slice-1 gate's observation (closed by slice 6's gate). The mitigation, amended r2 (the re-review found
  both r1 replacements non-deterministic across restarts and instances — the reverted turn's message id is gone
  from the listing after the commit, and an in-memory ordinal resets on a server restart): the post-revert keys
  salt with a SERVER-READABLE component that CHANGES across the revert — the CURRENT life's OLDEST ROW of the
  message listing, WHATEVER ITS TYPE (amended r3, the re-review's BLOCKER: "FIRST USER MESSAGE" named a row a
  fresh life does not have — its oldest row is the synthetic succession prompt itself), read fresh from the
  server by whichever side computes a key (the
  plugin in its check's read, the verb in its own): it changes on every revert (a commit on the oldest row
  empties the listing; the new life's oldest row — the synthetic prompt, or an operator message typed ahead of
  it — is a new row), it is deterministic across plugin
  instances, plugin reloads and server restarts (it is server state, not memory), and the generation cannot
  serve, because the revert keeps id AND generation. The line steer AND the fail-cause and `reloadFailed` marker
  keys all salt with it (a per-cause key in a new life must not collide with the old life's delivered id), so the
  new life's handoff steer cannot be silently dropped as a duplicate of the previous life's. Amended r4 (the
   re-review 3's MAJOR), SATISFIED by the revert seam's slice: the verb's side of this rule is the TRANSITION rule —
   it computes the same oldest-row salt and matches BOTH shapes (the unsalted `LineSteerId(sessionId)` of
   `SessionMeta.cs:129`, the current plugin's, and the salted one) from the revert seam's slice on — the plan's
   dual-shape index matches either listed steer, and the launcher GENERATES no salted key (it computes the salted
   id only to match; the plugin-obligations slice's build posts the salted ones — it does, 2026-12-21, plugin 1.2.0) — so a salted plugin build never
   lands against a verb that cannot find the line steer (the owning
  oldest-first fetch that reads it is the plugin-obligations slice's pin (the route's `order`/`limit` parameters
  are measured in use, R2's reads) — landed as the pinned one-row fetch `GET /api/session/<id>/message?order=asc&limit=1`
  (2026-12-21, plugin 1.2.0: the check's anchor and salt; a drive's whole read takes its first row);
  (b) R2's one-steer-per-life assumption breaks under R9 and is restated, not kept: a life is the stretch between
  reverts, not a session id (R2's amendment above);
  (c) the post-commit succession prompt's id derives from the session's OWN id — the session is its own
  successor, no separate successor id enters the hash — salted with the reverted life's oldest-row id (the
  boundary target, whatever its type — r2, retargeted r3 with (a) above);
  (d) the commit-succeeded-prompt-failed rung is its own rung: past a successful commit the session is empty and
  no longer reads as exhausted, so neither the busy ride-out nor the fallback's signal covers it — the verb
  PERSISTS the boundary-target id and the pending-prompt fact in the succession state file BEFORE the commit
  (r3, the re-review's MAJOR: after the commit the listing no longer carries that row, so a verb process that
  dies between commit and prompt would leave an empty session with no prompt and no park, the next tick unable
  to recompute the id or to see exhaustion; the state row is authoritative for this rung, the state bullet's one
  exception) — and the persist is VERIFIED before the commit, amended r4 (the re-review 3's BLOCKER) and narrowed
  by the re-review 4's follow-up 3: the row is the rung's only authority, so the commit does not happen without it
  on disk; a state root can be ABSENT — `StateRoot` null, the path null — and `SuccessionState.WriteFile` silently
  skips a null path, the ladder's own pass-through, `SuccessionLadder.cs:115,130`; the file is PER TRACK (one row
  object per track: the pending-prompt fact rides it as the `pendingPrompt` object — {session, target, attempt,
  handoff, at} — beside the ladder's fields, which name the same session for predecessor and successor and step
  `pending-prompt`; a ladder row never carries the object, and every ladder write retires it by dropping it), so
  the read-back verifies THIS attempt's ids — the object's session, boundary target and attempt (the prompt id
  this attempt derives) all match the attempt in hand: a swallowed write leaves whatever the file held before (a
  ladder row, an earlier attempt's row) and fails the check, as a stale row of a different life does. "Delete the
  row" (the rung's retirement) removes exactly the `pendingPrompt` object; the row object itself stays (the
  ladder's cache carrier), and the arm's invariant is that no fallback handover leaves one behind: the row
  survives the arm ONLY in its authoritative pending-prompt state. The verb reads the row back, and if it cannot
  be persisted it REFUSES the commit and hands over to the fallback with no clear — the persist precedes the
  STAGE, so at persist-failure time nothing is staged and there is no boundary to clean (the clear-before-fallback
  is the refused-commit rung's alone; amended 2026-12-20, #491's slice-1 report: the built persist rung hands over
  before anything is created). The NEXT TICK reads the row AND the message listing, and branches on the
  boundary-target id (amended r4, the same BLOCKER — the r3 text sent the prompt off the row alone, which fires
  "continue from the handoff" into a session the commit never reverted, still at its line): the prompt is sent
  ONLY IF the target id is GONE from the listing (the commit happened) — then the prompt (same
  id, idempotent by the server's dedupe) is sent and the row cleared, the verb retrying it within the same hold
  window and past the window parking `needs-attention` — with the row NOT surviving the park (the re-review 4's
  follow-up 4, the disposition taken: a later tick must not send "continue from the handoff" into a session the
  operator already restarted; the notice row stands for `status` and no later tick prompts off the dropped row;
  the session idles empty, the handoff file keeps the
  declaration, and an operator word or a wake restarts it — the probe's third prompt shows the session accepts
  one). If the target id is STILL LISTED, the commit never happened — the session was never reverted and no
  prompt goes: if a boundary is still STAGED on that row (`revert` non-null — the verb died between the stage
  and the commit; under a staged boundary the synthetic route does not even start the agent — the openapi
  fixture's create-body docstring, "Starts the agent unless … the session has a staged revert"), the tick
  FINISHES the run (it retries the commit — the stage is done; on success the prompt arm above proceeds in the
  same tick) or CLEARs the boundary, and only then drops the row: the row is never cleared while a boundary
  stands. With no boundary staged, the row is dropped outright and the ordinary re-derived arms take over (the
  state bullet's rule resumes; the session still reads as exhausted at its line). PRECEDENCE (r4, the BLOCKER's
  last hole; NARROWED by the re-review 4's follow-up 2): a row saying "prompt" beside a `reloadFailed` park
  saying "spawn" — the park wins ONLY when its cause names a revert rung (the vocabulary the revert seam's slice
  finalizes: `revert-stage`, `revert-commit`, `revert-prompt`); the row is dropped on that park and the parked
  owner's next tick enters the ladder, the arm (e) already states. A park of any OTHER cause — an older life's
  `no-handoff` park, say — does NOT drop the row of a commit that already happened: the row's arm proceeds (the
  prompt if the target is gone) and the verb CLEARS the older park once the revert has committed (the stale-park
  clear: the new life must not carry a park that says "spawn" beside a session that continued in place; the clear
  is best-effort while the metadata-survival gate is open, noted when it fails, never fatal) — the arm (e)'s
  converse, built in the revert seam's slice instead of waiting for the gate to close. (The
  refused-commit rung deletes its row as it clears, above; a stale row still read beside a revert-named park is
  dropped, not acted on.) No
  derive-from-what-survives alternative is taken: the session id alone cannot serve (the prompt id must differ
  per life, and the only life-varying server state is the very row the commit removes — r2's self-reference).
  (e) `metadata.reloadFailed`'s applicability is decided here by recommendation: yes — a revert-caused fallback
  parks the predecessor with the same `reloadFailed {at, cause}` write R4 uses (the cause naming the revert rung;
  the implementation slice finalizes the vocabulary), so `status` shows the park and the trigger's exhausted test
  sees it, AND the park decides the owner's NEXT arm (r3, the re-review's minor): a `reloadFailed` whose cause
  names a revert rung makes the next tick select the SPAWN — the R7 fallback ladder directly, at its step — and
  never another revert attempt (the park is the primary path's verdict; a revert retry after it could otherwise
  repeat indefinitely); named OPEN for the operator with the park semantics of a revert failure (beside the
  design's Q9); and
  once the metadata-survival gate closes, the slice decides the converse: a SUCCESSFUL revert must not carry a
  stale `reloadFailed` from the previous life into the new one — if metadata survives the commit, the verb
  clears it. (The revert seam's slice BUILDS the clear already, best-effort and noted when it fails — the
  re-review 4's follow-up 2: an older life's park must not ride into a life that continued in place; the gate
  still measures whether metadata survives at all, and the clear is harmless when it does not.)
  Plugin-side obligations — they get their OWN slice in the design's amended order (the plugin-text/pins slice,
  the old slice 5's shape), not "a later slice". Amended r2 (the re-review found the r1 wording — the #304
  extension alone — insufficient: the built code does the opposite of "rebuilds from the empty read"), the slice's
  clearing duty is stated EXACTLY. On the revert signal (below) the plugin clears, per session: `atLine` (set
  once and never cleared by a check today, so tools stay blocked for a life that is over) and its `lineSince`; the
  cached `step` and the `fill` computed from it (a kept `step` with no finished step in the new life's listing
  fails every check `step-read`); the held `failure` (any block cause, `step-read` included); the steer keys'
  `steered` and `pending` marks (a kept `line` key would skip the new life's steer, or re-post the old one);
  the hooks' write and end marks `writeSeq`/`endSeq`/`written` (today `triggered` accepts them alone —
  `(write >= 0 || st.writeSeq > 0) && (readEnded || hookEnded)` — so a kept pair can spawn, or re-post the
  steer, after the revert); the crossing and line times `crossingCreated`/`steerCreated`; and the shared
  succession marks `decided`/`successor` with the succession clocks (`triggerAt`, `successorAt`,
  `rereadFailedAt`, `sweepSince` — the #304 clock list, which the r1 text named alone: part of this duty, not
  the duty). The REVERT DETECTION's READ COST, stated honestly (amended r3, the re-review's minor — "needs no new
  read" was inaccurate): recording the life's oldest-row id when the state is built needs ONE EXTRA oldest-row
  fetch — a check reads newest-first and can stop before the oldest row (its window closes on the NEWEST FINISHED
  step, plugin:1743; the cached-step hold test is the separate whole-read fallback, plugin:1749-1753 — amended
  r4, the re-review 3's minor), so the build-time record is not free; it is the one-row oldest-first fetch (a)'s
  pin, already owned. After a revert the detection adds nothing: the cached step the read no longer holds (the
  old life's, kept in state) already forces the whole listing read (plugin:1749-1753). On a drive or check the plugin reads the message listing
  anyway — a COLLAPSED listing (the history emptied by a commit on the oldest row), or a listing whose
  OLDEST-ROW id differs from the life the state was built for (the id recorded when the state is built —
  the same component the steer keys salt with, (a)), while `atLine`/`step` was set, IS the revert signal; the
  plugin then clears the enumerated state and rebuilds from the empty read (the new life is not at its line
  until a new crossing). The remaining obligations: the steer-key regeneration component (a), the R2-per-life
  restatement (b), the arbitration hold and re-check of the rule below, the FIRED-held-drive `no-handoff`
  suppression (the rule below; it guards the `Succession: none` arm too), and the declaration gate added to the
  plugin's spawn (the R3 amendment — the plugin today has none).
  **Arbitration with the plugin's spawn (R3) — amended r2 (2026-12-20, #491; the re-review found the r1 fork —
  the plugin's hold expiring inside the verb's grace — and an unimplementable re-check; the plugin-obligations
  slice implements this text and finalizes the numbers):** R3's drive must not race the primary path — a
  successor spawned before the revert can run forks the track, under a boundary that also suppresses the
  children's replies. Amended by the re-review 4's follow-up 5 (the TRANSITION rule, built in the revert seam's
  slice): until the plugin-obligations slice deploys the hold and the revert detection, the verb's revert arm
  REFUSES on a session the reload plugin COVERS (this TRANSITION rule is now SPENT: the slice-6 build landed
  2026-12-21, plugin 1.2.0 — the hold and the detection are in the tree behind its pin; the refusal lifts when
  the operator deploys that pin — the design's dependency line; the verb's refusal vocabulary names it) — the
  plugin listed active at the session's location from its
  pinned folder (R1's own location check, `GET /api/plugin?location[directory]=<directory>` matched by the
  launcher's `OrchestratorReads.ReloadProblem` rule; the check FAILS CLOSED, a list that cannot be read counting
  covered). There the plugin's built drive runs with no hold and no revert detection: a spawn against a
  mid-flight revert forks the track (the very race the hold exists for), and the plugin's kept marks — `atLine`,
  the steer keys, the hooks' marks — would block or deafen the new life. On such a session the landed fallback
  (R3/R7's spawn ladder) runs unchanged — the deterministic ids keep the verb-plugin race harmless on the
  fallback, where two spawns are the "harmless race" case — and the refusal lifts with the slice-6 deployment
  (the design's dependency line; the verb's refusal vocabulary names it). The order is fixed and one-sided: **the verb goes first, unconditionally.**
  - *The verb's half:* the revert arm (R7 as amended above) skips the 3-minute turn-end grace and waits on
    nothing of the plugin's — it runs the triple on the tick's first pass after the turn end (stage and commit
    measured in single-digit milliseconds). Built (amended 2026-12-20, #491's slice-1 report): the plan decides
    the skip at its turn-end check, before any arm is chosen — a fresh turn end with no park and no plugin cover
    goes straight to the arm selection (that route IS the revert arm's: uncovered, it never selects the
    fallback), while the covered route keeps the grace for the fallback's spawn path unchanged.
  - *The plugin's half:* from the handoff write and turn end (R3's trigger) the plugin HOLDS its R3 spawn for a
    config-bounded window — default 90 s, three 30 s tick cadences (lw-runs-waits G1), sized to cover the tick's
    worst-case latency (one missed census pass — the turn ends just after one — plus the verb's bounded run,
    ride-out included; finalized (2026-12-21, plugin 1.2.0: `LEAN_WORKER_RELOAD_HOLD_SECONDS`, default 90 s,
    `holdOf` refuses a window below the invariant's floor — the plugin's tick latency 30 s + its ride-out bound 30 s =
    60 s — and keeps the default, logging the refusal)) — read from the
    environment the way `LEAN_WORKER_RELOAD_WAIT_SECONDS` is. Amended r4 (the re-review 3's minor) and CORRECTED
    by the re-review 4's follow-up 1: the sizing is a REQUIRED invariant, not a hope, and the invariant is
    **tick-latency + ride-out < hold** — each a config number, the relation config-checked where the slice
    finalizes the numbers (the revert seam's slice sets the verb's side: the ride-out bound is one tick cadence,
    30 s, so tick latency 30 s + ride-out 30 s = 60 s stands under the default hold 90 s). It is the invariant —
    not wording alone — that makes the ordering sound: the verb's attempt begins at most one tick latency after
    the trigger (the hold's start) and its ride-out is bounded, so while the attempt is inside its ride-out the
    hold still stands and the plugin cannot spawn against a mid-flight revert ("harmless race" covers two
    spawns, not a spawn against a revert — a stage refused with 409 leaves no boundary and no park, and a spawn
    then forks the track); expiry with no park therefore implies the attempt is over — reverted (the
    detection stands the plugin down) or parked (`reloadFailed`) — never mid-flight, UNDER THAT INVARIANT (the
    r4 "strictly implies" was unconditional, which is exactly the hole the tick-latency term fills). The hold is
    a spawn gate
    only: it sets no clock R7
    reads. Every drive and check read inside the window doubles as the revert detection (the obligations block
    below), so an early revert is stood down at once, not only at expiry.
  - *The re-check:* there is no second mechanism — the hold's expiry re-check IS the revert detection of the
    plugin-obligations block. The r1 wording is dropped as unimplementable: the plugin stores no crossing step id
    (it keeps `crossingCreated`, a time — `crossingOf` recomputes from the listing and returns -1 once the
    listing is empty, so "the crossing step's message id no longer listed" is not computable across a revert, a
    reload or a restart); "the fill recomputing below the line" has no fill to recompute on an empty history; and
    a launcher refusal leaves NO server-side trace the plugin could read. What the plugin reads is its own
    listing: a COLLAPSED listing, or a changed oldest-row id (whatever its type), while `atLine`/`step` was set
    IS the revert signal — the primary ran; the plugin clears the enumerated state, rebuilds from the empty read, and never
    spawns: the session continues in place.
  - *The hold expires with an over-line listing only if the tick never came* — amended r4 (the re-review 3's
    minor): the r3 parenthetical "(or the verb is still inside its bounded ride-out)" is GONE, the ride-out <
    hold invariant above rules it out, and "no park ⇒ spawn" is sound only with it ruled out ("harmless race"
    covers two spawns, not a spawn against a revert). The branch splits by the park. The verb having attempted and failed past the
    ride-out has already written `reloadFailed` (the (e) park), and a `reloadFailed` the plugin reads stands it
    down exactly as it does today — it abandons, unblocks, never spawns (R4's rule, applied to the fallback: the
    plugin does not retry the succession; the external trigger does): the TICK ALONE runs the fallback ladder
    then, and R7's waits key on `reloadFailed`'s absence, so the park lifts them and the next tick passes. With
    NO park — the tick never came at all (sessionctl down; the invariant is what makes this the only no-park
    case) — the plugin's spawn proceeds at expiry, R3's built
    behavior delayed by the hold; the tick, when it returns, finds the successor by the signal's sixth part and
    resumes the ladder at its step. The deterministic ids make either crossing order a harmless race.
  - *A staged boundary still on the row (`revert` non-null) holds the spawn past the window's end until it is
    committed or cleared (a revert mid-flight; spawning under a staged boundary would suppress child replies).*
  - *A FIRED, held drive decides NO `no-handoff` park (amended r3, the re-review's MAJOR):* the hold — and a
    staged boundary holding the spawn — is the plugin's OWN spawn gate, and the drive it belongs to has FIRED
    (the handoff write plus the turn end the trigger exists for), so the handoff-existence clock is satisfied by
    the drive's own handoff evidence: while the hold stands (or a boundary holds the spawn), the drive must not
    fall through to the built 10-minute `no-handoff` check (the built code's fall-through, plugin:2514-2536) and
    write `reloadFailed`. With a handoff written near minute 9 of that clock, the hold (or a held boundary) runs
    past it, and the built fall-through would park the session mid-flight of the primary path — contradicting
    the terminal states below, and a park the revert detection may never get to stand down. The same suppression
    covers the `Succession: none` arm (the R3 amendment's gate: its "no park" below needs it — a drive ended at
    that gate is a fired drive too). The suppression is the plugin-obligations slice's code — landed (2026-12-21,
    plugin 1.2.0: the held and gated drives return before the fall-through, and `gateDown`/the boundary hold
    guard `overdue`'s no-handoff branch too).
  - *No cycle remains:* the verb never waits on the plugin (no grace, no drive wait on the revert arm), and the
    plugin's wait is bounded — the hold is a config number that expires on its own, and every expiry path lands
    in one of three terminal states: revert detected (stand down), park read (stand down, the tick takes over),
    over-line with no park (spawn) — the fired-held-drive suppression above being what keeps a held drive from
    adding a fourth (`no-handoff` parked while the primary is mid-flight). The revert-restart itself has no loop
    bound yet (a revert neither increments
    the generation nor consumes R7's cap — the design's Q11, pending the operator), and a fallback that follows a
    revert measures R7's guard age from the session's original `time.created`, which the revert keeps (measured).
  Fill after the commit: structurally recomputed — the meter's only input is the
  message list (C1's newest finished step), and that list shrank to empty at the commit; the row's cumulative
  `tokens` field stayed all-zero across every probe snapshot, which decides nothing by itself — no turn produced
  usage, so those zeros cannot distinguish carryover from its absence, and the field's behavior across a commit
  is folded into the open measurement below (C1's rule that the cumulative field is never the fill stands); that
  the provider-reported context total of the NEXT completed model call drops
  accordingly remains an OPEN measurement — every probe turn hit the free gateway's in-band 429
  `provider.free-limit` and produced no usage (`tokens: null` everywhere) — the implementation slice's live
  probe closes it with a usage-bearing turn (two turns with usage, stage the listing's OLDEST ROW whatever its
  type — a fresh probe life's oldest row is its first user message, unless the start's model switch puts the
  switch row ahead of it, the OPEN item at the stage rule; r4 — commit, one more turn,
  compare the new step's token sum). Every session-scoped call of the triple carries the project header (L6),
  like every session call. Whether the primary path needs a per-track flag of its own is the design's Q9.
  (2026-12-20, #491) `HX-R9-revert-restart` (live gate), the harness case with
  the implementation slice.

## 6. Worker runs (W)

- **W1** A worker wraps up when its fill (C1, C4 for the Claude runtime) reaches the line (C2). `wrapUpAt` and the
  dollar share are removed from options, profiles and the skill text; a profile that still names `wrapUpAt` is
  refused (exit 2) with the reason. (D13) `unit`, `HX-W1-wrapup-line`
  As built (P3-07, operator ruling G11): `Meter.CheckLine` writes the same `wrapup.json` (its `reason` read by the
  Claude hook and the v1 plugin; with `fill`, `spent_usd`, `budget_usd`) once the last fill of the root session
  reaches the line, checked right after each finished step fed the gauge; a bare Claude run has no wrap-up. The
  refusal applies to v2 runs only in phase 3: a `--wrap-up-at` or a profile's `wrapUpAt` refuses a v2 run (exit 2,
  before the server is asked); a v1 or Claude run ignores it with `WARNING: wrapUpAt is removed (W1)` on stderr and
  wraps up on the line. The refusal everywhere comes with phase 5. `--mode auto` is now always lean. On a v2 run the
  guard reads `wrapup.json` too (P3-08): once it exists in the run dir (any entry of that name; an `lstat` that fails
  for any reason but "no such entry" counts) every tool but a write of `<runDir>/report.md` is refused, as under
  `metadata.blocked`; the run is `wrapped-up` when the session ends on its own after the line. The meter counts the run as wrapped up only once `wrapup.json` is written; a write that
  fails is a metering failure (the run is stopped and ends as error), never a wrap-up without its marker.
- **W2** At the dollar budget the launcher sets `blocked: "budget"` in the session's `metadata`; the guard plugin
  (P2) then refuses every tool but writing `report.md`, and the launcher sends one steering message asking for the
  report. After that turn the run ends as `budget-exceeded` (exit 1). (`PATCH /api/session/<id>` with a deny-all
  `permissions` array is the other route. It applies mid-run (`HX-M7-session-config`): a tool call already chosen
  in the running step fails `permission.rejected`, and from the next step on the denied tool is not offered.) (D13)
  `unit`, `HX-W2-budget-cap`
  As built (P3-08), v2 (`V2FinalTurn`): at the cap the follower starts the final turn instead of the stop. First, on
  the follower's own thread, it writes `<runDir>/wrapup.json` with the budget reason (`Meter.WriteBudgetMarkerFile`):
  the guard treats that marker as blocked, so a tool call chosen before the PATCHes land is refused too (fix 1, m1).
  Then on a pool thread the launcher (1) PATCHes the session's `metadata` with `blocked: "budget"` (`SessionMeta` accepts `blocked`,
  only `"budget"`, only on a worker), (2) PATCHes its `permissions` with the session's floor followed by `{*, *, deny}`
  and allows of `edit`/`write` of `<runDir>/report.md` and of `external_directory` for the run dir, `<runDir>/*` and
  the report (the run dir lies outside the worktree; each path as written and real; last match wins, so nothing the
  floor allowed survives), (3) sends exactly one steer (`POST /api/session/<id>/synthetic`, `delivery: "steer"`, input
  id `msg_lw` + 24 hex of SHA-256 of `<track>/<run>/budget`, so a retry never doubles the turn) asking for the report
  with the `HANDOFF` block, unless the session's end was already seen, (4) lets the turn end: the run waits for the
  session's end, and asks the stop once 3 root steps ended after the cap's (the step in flight, the report write, the
  closing text), or once `V2FinalTurn.Deadline` (3 minutes) passed after the cap, whatever the steps did (fix 1, m2: a
  step that never ends does not run on to the run's timeout), (5) stops through the one stop (W5) however the turn
  ended, the session's own end included. Before
  that stop the final turn is closed: a cap reached later sends nothing, and a lock or steer under way is awaited (each
  call time-limited), so no steer reaches the session after the stop. A marker write, PATCH or steer that fails asks
  the stop at once (fail closed) and the summary names each failed step; a failed lock step does not skip the others
  (the marker and both PATCHes are each attempted, fix 1, m1), and the steer is sent only when all of them held. A run
  dir (as written or real) holding `*`, `?`, `[` or `]` is never written into the lock's patterns: the permissions
  PATCH is refused and fails closed the same way (fix 1, m9). The run is `budget-exceeded` whatever way the turn ended. A
  `report.md` the worker wrote itself (only possible while blocked) is read once with `ContinueFrom`'s bounded,
  no-link read and becomes the body of the launcher's `report.md`; a refused one (a link, not a regular file, over
  1 MiB) is noted and not used. Not measured: the resource 2.4.2 gives an `external_directory` request for a file
  outside the worktree (the guard accepts the run dir, its `/*` or `/**` pattern, or the report, by real path, and
  nothing else while blocked); `HX-W2-budget-cap` must show the report write passing.
  - *As built (#248):* when the run's end (`CloseAsync`) comes while the lock is being applied, the lock is still
    completed (the close waits for it) and no steer is sent; the log line says "the session ended during the lock; the
    lock was completed, no steer was sent" (the line "ended before the steer" is kept for a session end seen with no
    close). The result block's status line shows the launcher's exit code (`Launcher.ChainExitCode` over the round's
    code), not the worker's: a run W3 made `permission-denied` reads `(subtype=success, reason=succeeded, exit=1)`.
  - *As built (#249):* step (3)'s "unless the session's end was already seen" leaves a race: the session may end
    between that check and the steer's POST, and the steer then starts a turn the follower (which stops at the end)
    never sees. The follower is not kept running past the end (V2Stop's confirm returns at once on the end already
    seen, so the late turn's events would still be cut). Instead, once the follower has stopped and the stop has
    completed, a run whose final turn sent its steer re-reads the root session's messages once
    (`SessionFollower.MeterAfterStopAsync`, bounded at 15 s in all). It first waits, within that bound, until the
    session is idle (its active state polled every second; interrupted once more if still active after the first
    poll); a session still active (or whose state cannot be read) at the bound's end is recorded as `StillRunning` (the
    V2Stop route: a note, the live status `still-running`, never a success) and nothing is read. Then it meters every
    finished assistant message (the `finish` rule of the L3 re-read) with valid tokens the follower did not meter (by
    message id, so nothing is counted twice; not only those after the steer, since the steer's message is not told
    apart in the list, and any unmetered message is spend). Only the meter is updated: not the turns, the last step's
    reason and output, the fill gauge or the final-turn hooks. An unfinished message, or a finished one without valid
    tokens, is a summary note (its spend is not metered); a re-read that fails is a note naming how many messages were
    metered before it failed. The run is `budget-exceeded` either way (`error` when still running). V2Stop itself still
    accepts the end seen before the steer (its own issue).
  - *As built (#251):* from just before the permissions PATCH is sent (`V2FinalTurn.LockActive` →
    `Refusals.LockActive`), a `session.tool.failed` with `error.type` `tool.execution` and a message `No tool named X
    ...` (HX-M7 a/b: the lock removed the tool) counts as a refusal of X (X read from the quotes, else up to the next
    space; else the call's tool name), with the call's input as its resources, in the result block and `summary.json`'s
    `refused`. Before the lock such a failure is the floor's (the tool was never offered) and is not counted. Such a
    failure is never joined to a rejected ask (a removed tool has none) and never waits for one.
  - *Not measured (#252):* HX-W2 cannot tell last-wins from first-match evaluation of the lock, because the guard's
    blocked mode denies everything anyway; a probe needs the guard's blocked mode off in the harness (no such seam in
    production today).
  As built (P3-08), v1 and Claude (G12): the cap writes `wrapup.json` with the budget reason (`Meter.WriteBudgetMarker`;
  a write that fails is a metering failure, so the worker is stopped at once and the note names it), which the
  existing Claude hook and v1 plugin read to deny every tool call; one more step may give the report, then the
  existing v1 stop (the stream thread's one kill). Never more than one extra step: a second call first seen after
  the cap stops at once (Claude reports a call at its start, so that call is stopped before any output; a final step
  that ends the turn is followed by Claude's result line and the worker's own exit), the final call finishing on the
  line it was first seen on stops (opencode v1 reports a call only at its end), and a finished step without usage or
  of an older call stops. Only runs with wrap-up on (the hook or the plugin installed) get the final turn; a run
  without that tool block keeps the immediate stop at the cap. After the cap no W1 wrap-up is written.
- **W3** A run with a refused permission request ends as `permission-denied` (exit 1) unless the worker ended with
  `success`, at least one gate is configured and every gate passes, and `report.md` has a `## Refused actions`
  section naming each refused action (its permission and resource) and how the work was finished without it. With
  no gate configured the status stays `permission-denied` (the closed reading of D17). (D17) `unit`,
  `HX-W3-permission-denied`
  As built (P3-08): `LaunchRun.Status()` (through `Outcome.RefusalStatus`) applies the rule after `out-of-scope` when
  `Refusals.Total` is above 0 (v2 runs; v1 and Claude runs have no `refused` list). The status is decided before the
  gate and again after it: on a `success` with a gate configured the rule waits for the gate (which runs only on a
  `success`), then turns the run `permission-denied` unless the gate's round is clean (every command clean) and the
  report covers the refusals; a clean gate then keeps the round's exit code (1 for `permission-denied`), not 0. A
  round that ends anything but `success` ends the gate chain, whatever its gate decided: the chain goes on only while
  the gate says `continue` and the round ended `success` (`LaunchRun.ContinuesChain`), and the launcher exits with the
  non-success round's own code (`Launcher.ChainExitCode`), so a later clean round can never turn an earlier round's
  refusals green (fix 1, M1); the result block's gate line then reads `chain ended: round <status>`. The `gate`
  section of `summary.json` and the `runs.jsonl` row carries `continues` (`ContinuesChain`: true only when the chain
  goes on to another round), so a `continue` decision on a round that ended the chain is not read as "the chain goes
  on" (additive, the schema version stays); a clean gate on a round that did not end `success` reads
  `clean after N round(s), findings …; round <status>`, and `stats` counts a gated row as a success only when its
  decision is clean and its status is `success` (fix 2). The
  report is the body the launcher writes to `report.md` (the worker's final message, or its own `report.md`, W2).
  `ReportSections` checks it, closed: the heading is the line `## Refused actions`, exactly, at line start, outside
  fenced code (a fence opens at up to three spaces and three or more backticks or tildes and closes at a line of the
  same character, at least as long; an unclosed fence runs to the end), once (a second one counts as none); the
  section runs to the next level-1 or level-2 heading (ATX, or a setext underline, which also takes the line above it
  out); a line outside fences starting with `<` (a possible HTML block) makes the whole report not covered; each
  refused `{action, resources}` must have a list item line (`-`, `*`, `+`, or `N.`/`N)`, then a space) holding the
  action and each resource literally, each on token boundaries (the line's start or end, whitespace, a backtick, a
  single or a double quote on each side: `edit` inside "credit" or `/etc/x` inside `/etc/xyz` does not count; fix 1,
  m5), the action outside the resource's span; continuation lines do not count.
  Refusals not itemised exactly (more than `Refusals.MaxItems`, a text cut at `MaxText`, or an item whose real pair is
  unknown: the placeholder action `permission` of an ask no `permission.asked` matched, `?` for a tool never named, or
  no resource; fix 1, m4) are never covered.
  - *As built (#250):* the report is split into lines on `\n`, `\r\n` and `\r` only (not on U+2028, U+2029, U+0085
    or a form feed, which `ReplaceLineEndings` also took). A line of the section, fenced or not, that a rendered reader
    may not see as written makes the whole report not covered (fail closed: none of its pairs is named): one holding
    `<` followed by a letter, `!`, `?` or `/` anywhere (inline HTML, or a comment opened on a list item that hides the
    items after it), a link reference definition (`[label]: x`, also after list item or block quote markers; read
    broadly: `[` then `]:` anywhere after it), one holding U+2028, U+2029, U+0085, a vertical tab or a form feed, one
    holding `](`, `][`, `![` or `[^` (a link's target or title, an image's alt text, a full reference link's label or
    a footnote reference hide text; a visible link is rejected too), or one holding a C0 control other than tab (ESC
    hides text on a terminal) or U+200E, U+200F, U+202A–U+202E, U+2066–U+2069, U+061C (they reorder it on screen).
    U+2028, U+2029, U+0085, a vertical tab or a form feed in any line, before the section too (fenced or not), also
    makes the report not covered: a reader breaking there may see a fragment open an HTML comment or a fence that
    hides the heading.
- **W4** A `--continue-from` run copies the predecessor's `report.md` into its inbox as `previous-report.md`, and
  its run record gains `continuesFrom` and `generation` (previous + 1). (D9; replaces #71) `unit`
  As built (P3-07, `ContinueFrom`): `--continue-from` takes a run dir or a run id; a run id (since #372: a value
  spelled as one, whether or not a folder of that name exists; see the #372 note below) is looked up in the run
  index (its pointers name either record layout, T6; two run dirs under one id are refused, exit 2). The previous run's `report.md` is copied to `<runs-root>/inbox/<name>/previous-report.md` (the task text
  still carries the report as before); a previous run without `report.md` is refused (exit 2), after the git
  metadata refusals (exit 1). `continuesFrom` (the previous run id; null on a run that continues nothing and on a
  later gate round) and `generation` (the previous summary's `generation` + 1, a summary without one counting as
  1; 1 for a run that continues nothing) go into `summary.json` and `status.json` (`run.continuesFrom`,
  `run.generation`), and the generation into a v2 worker session's metadata.
  Pointers are not authenticated (a v1 worker runs as the same user and can plant one), so the lookup fails closed: a
  run dir a pointer names is used only when it is a real folder (no link on its last part) named for the run id,
  whose real path lies directly in the real `runs/` folder of a known runs root (the given `--runs-root`, else
  `.lean-worker`, from the launcher's cwd and its git root; without `--runs-root` also every worktree's
  `.lean-worker`, as `status --here` reads them) or in a track folder of the real `<state>/runs/`, and whose own
  `status.json` (read as the status reader reads run files) names that run id as `run.id`. Any other pointer is
  skipped as if absent; when none is left the launch is refused (exit 2; before #372 the value was used as given). The
  resolved run dir is the validated real path, never the pointer's own path (a folder above it swapped for a link
  after the check cannot lead the read elsewhere); pointers whose real paths are one run dir count as one. The
  report, whether the run dir came from the index or was given, is handed on (the inbox copy and the task text) only
  when `report.md` is a regular file, not a link, directly in the run dir, of at most 1 MiB (1048576 bytes, the
  status reader's cap; an empty file counts as an empty report); otherwise the launch is refused (exit 2) with the
  reason. On Linux the report is read once through one descriptor: opened with `O_NOFOLLOW`, checked on that
  descriptor to be a regular file and read from it, the cap checked on the bytes read (elsewhere the status reader's
  layered path and handle checks stay). The copy writes the bytes so read, never the file a link leads to.
  - *#359, as built (`ContinueFrom.RunFileText`, `LaunchRun.LoadPrevious`):* `summary.json` (the #114 verdict: git
    tamper, `git_metadata_verified: false`) and `task.md` (handed on to the new worker) of the previous run are read
    as its `report.md` is, each once: for a run id the index resolved (Linux), through the run dir opened again
    (`O_DIRECTORY|O_NOFOLLOW`) and refused unless it is the folder that was validated (device, inode and birth time,
    #374 n2 — a folder deleted and created again can come back with the same inode number but not with the creation's
    new birth time, and a filesystem that reports no birth time refuses, fail closed), the path
    still names it, the kernel's path of the open folder is the checked path and its `status.json` names the run;
    the file is then read relative to that descriptor (`O_NOFOLLOW`, a regular file, at most 1 MiB). A run dir given
    as a path is read without following a link on the file's last part (Linux); off Linux both are read by path
    (the status reader's checks) and nothing is pinned. A read so refused is exit 2 before the git verdict; a missing
    `summary.json` or `task.md` keeps its meaning (exit 2, "needs a finished run dir"). The `task.md` text so read is
    what goes into the new worker's task; it is not read again by path. New limits: either file over 1 MiB, or a link,
    refuses the continuation; off Linux an empty `task.md` refuses it (the fallback cannot tell an empty file from a
    device). Not pinned on this route: the run dir's path itself, which `continued_from` records (the workspace is
    no longer anchored on it, #373 below).
  - *#372, as built (`ContinueFrom.RunIdForm`, `ResolveGivenAsync`, `ResolveRun`):* the value's spelling alone says
    what it is. A value with no directory separator (`/`; on Windows `\` too) that is a run id (1 to 196 letters,
    digits, `.`, `_`, `-`, not `.` or `..`: `OwnerKeys.RunId`, a run dir's name) is a run id: it is looked up in the
    run index only, under the checks above, and a run id the index does not resolve (no state directory, no accepted
    pointer) is refused, exit 2, with a message that a folder of that name is never taken for it and that a path
    (`./<run-id>`, or the absolute path) continues a run dir by its path. A folder `./<run-id>/` or
    `<repo>/<run-id>/` is never read for it: the relative retry against the git root (`Workspace.ResolveRelativeAsync`)
    runs for paths only, and a bare run id with nothing pinned is refused before any read of `report.md`,
    `summary.json` or `task.md` (`ContinueFrom.UnpinnedRunId`, in `ReadReport` and `RunFileText`). Every other value
    is a path, as before: a `/` anywhere (`./<run-id>`, `<run-id>/` with its trailing slash, an absolute path), `.`,
    `..`, or a name that is no run id (a space, a `:`); a relative path that misses under the cwd is retried against
    the cwd's git root. Before, a folder of the run id's name was taken first and read unpinned, so a worker could
    leave a `<repo>/<run-id>/` with a clean `summary.json` that passed the #114 refusal.
  - *#373, as built (`ContinueRoot.PlaceAsync`, `ContinueRoot.Check`, `ContinueFrom.RootRefusal`;
    `LaunchRun.ResolveWorkspaceAsync` through `Options.ContinueFromWorkspaceAsync`):* the workspace root of a
    continued run is never git's root of a run dir that lies in a known runs root or the state directory (a `.git`
    a worker leaves in its run dir, in `.lean-worker/` or in `.lean-worker/runs/` would make that folder the root).
    It is derived from where the run dir's real path lies, and nothing an index pointer or a summary recorded is
    used. First the launcher's own workspace: git's root of the cwd under #243's verdict (`RepoToken.ProbeAsync`):
    inside a working tree its root, really outside git the cwd, an unknown verdict refused (exit 2: git failing is
    not outside git). Then:

    | the run dir lies directly in | the root is | markers refused in (each folder: `.git` folder or file, `HEAD`, `commondir`, as `GitPlaces.Entries`; an empty `.git` folder is none) |
    |---|---|---|
    | `runs/` of the given runs root (`--runs-root`, else `.lean-worker`, from the cwd or, relative, from its git root) | the launcher's workspace | every folder from just below the root down to the run dir; when the runs root does not lie under the root (an absolute `--runs-root` elsewhere), from the runs root down |
    | `runs/` of another worktree's `.lean-worker` (no `--runs-root`) | that worktree | every folder from just below the worktree down to the run dir |
    | a track folder of `<state>/runs/` (v2) | the launcher's workspace | from `<state>/runs` down to the run dir (from just below the root when the state directory lies under it) |
    | anywhere else: only a run dir given as a path (one the index resolved is refused) | git's root of the run dir under #243's verdict (unknown refused), outside git the launcher's workspace | none (git takes the nearest marker itself): the rule before #373 plus the verdict |

    A marker found refuses the launch (exit 2, naming it). Then, for a run dir the index resolved, the run dir still
    resolves to the real path it was placed at, the root (when it holds the run dir) still holds it, resolved again,
    and on Linux the run dir opened again is still the folder that was validated (device, inode and birth time, the path naming
    it, the kernel's path the checked one, its `status.json` naming the run); else exit 2. The root and marker rules
    need no pin and run off Linux too; only the pin check is Linux's. A run dir given as a path gets the same rules
    for its location (a path into a known runs root or the state directory is placed as above, its markers refused),
    with no pin check. Gate rounds: the chain resolves `--continue-from` once (round 1) and keeps the validated run
    dir (`Options.ContinueFromRun`) and its placing; every later round keeps round 1's root and checks again that the
    run dir resolves to the same real path, the markers and the pin, and reads `summary.json` and `report.md`
    through the pin as round 1 did. Behaviour change: a run under an absolute `--runs-root` outside the launcher's
    workspace continues in the launcher's workspace, not in the repository holding the runs root (launch from that
    repository). Left open: every use of the root after the check (`profiles.json`, the runs root, the worktree, the
    worker's cwd) is by path, as for any workspace; the launcher's workspace is git's root of the cwd, which a
    marker planted between the repository and the cwd (a cwd below the repository's root) still moves, as it moves
    a `--task` launch.
  - *#244, the trust boundary:* what the continuation checks is where the continued run's dir is and that it is
    the one named — #372's resolution (a run id only through the run index, a path by the rules above) and
    #373's placing, markers, pin and re-checks. What it trusts is the run dir's content: `status.json`,
    `summary.json` and the worktree list are read as the same-user worker that wrote them left them. Same-user
    is the trust boundary the launcher assumes; nothing inside a run dir is authenticated beyond it.
  - *#376, as built (`Workspace.PlaceTaskAsync`, `Workspace.CheckTask`, `Workspace.ResolveRelativeAsync`, `RootRule`,
    `NestedRepo`; `LaunchRun.ResolveWorkspaceAsync` through `Options.TaskWorkspaceAsync`; fix round 1 closes the
    review's M1, fix round 2 its M2):* the root of a `--task` launch is placed by #373's rule, now shared (`RootRule`: the verdict,
    the runs root owners, the floor, the marker scan, the re-check `RootRule.Recheck` of both flags). Before, it was
    git's nearest root of the task's folder, else the cwd, so a `.git` a worker left in `.lean-worker/`,
    `.lean-worker/inbox/` or the task's folder made that folder the next launch's root, with the `profiles.json`
    (model, budget, write scope, tools, gates) beside it. First the launcher's own workspace W, as for #373 (an unknown
    verdict refused, exit 2). A relative `--task` (or relative `--continue-from` path) is resolved first (below). Then
    the task's folder is placed by its absolute path **as written** (`Path.GetFullPath`, no link resolved; a folder
    that does not exist is refused as "task file not found", exit 2) against the runs roots known from the cwd (each in
    its listed and its real form) and the folders named `.lean-worker` on it; only a written path that crosses no
    launcher state is placed again by its real path (the same rows, then the last one):

    | the task's path (as written) lies | the root is | refused (exit 2) | markers refused in |
    |---|---|---|---|
    | under a runs root known from the cwd (`--runs-root`, else `.lean-worker`, from the cwd and, relative, from W; without `--runs-root` each worktree's `.lean-worker`) that lies in the workspace owning it | that workspace (W, or the worktree) | a symbolic link followed below the runs root (naming it); a runs root that lies in its owner as written but whose real path (or the task's) leads out of the owner's real path | every folder from just below the root down to and including the task's folder, along its real path |
    | else under a folder named `.lean-worker`, or under a known runs root outside its owner (an absolute `--runs-root` elsewhere); the innermost such anchor | git's root of the folder holding the anchor under #243's verdict (unknown refused), really outside git the cwd | a link followed below the anchor; a real path outside the folder holding the anchor; a root git found strictly inside W when W, or a working tree between, has a `.lean-worker` (`NestedRepo`) | every folder from just below that root down to the task's folder; from just below the anchor's folder when the root does not hold the task |
    | anywhere else (no launcher state on the path, as written or real) | git's root of the task's folder under #243's verdict (unknown refused), really outside git the cwd | | none (git takes the nearest marker itself): the rule before #376 plus the verdict |

    What a link may still do: a link at or above the runs root (the runs root itself, `.lean-worker` a link, or a link
    in the path to the repository) is followed; `.lean-worker` itself a link is kept only while its target lies in the
    folder that owns it (the owner stays that workspace, and the markers are scanned along the real path, so a
    `.lean-worker` that leads to `R/scratch` with `R/scratch/.git` is refused by the marker). Row 2's own root: its
    marker lies at the floor, where the scan does not look, so that root is compared with W instead: a root strictly
    inside W is refused when W, or a working tree between them, has a `.lean-worker` (below), whatever git data links
    them; start the launcher inside the nested checkout with the task's absolute path if its launcher state is meant.
    In rows 1 and 2 the task file itself (`task.md`, or the name `--task` gives) must not be a symbolic link: the task
    text comes from the folder that was placed, so a link there is refused naming it (`Workspace.CheckTask`, also on a
    later gate round); in row 3 it is read as given. A marker (`.git` folder or file, `HEAD`, `commondir`, as
    `GitPlaces.Entries`; an empty `.git` folder is none) refuses the launch (exit 2, naming it). A later gate round
    keeps round 1's root, and checks again that the task's folder resolves to the same real path and that no marker
    lies below the floor.

    A relative path (`Workspace.ResolveRelativeAsync`, M2): inside a working tree W (git's root of the cwd), the path
    is refused (exit 2) when W lies inside an enclosing working tree that has a `.lean-worker` folder
    (`NestedRepo.CheckEnclosingAsync`), whether that tree lists W as a worktree, holds it as a gitlink in its `HEAD`
    tree, or neither: fix round 2 no longer takes either for proof, because a worker can make either during its own run
    (`git worktree add` under v1; objects and the branch file under v2; or a `sub/.git` with a commit left for the
    orchestrator's own `git add -A && git commit` to store as a gitlink). Fix round 3: no answer of git decides which
    folders are looked at (round 2 went from one git root to the next, and a planted `R/a/.git` with
    `core.worktree=/`, or any ancestor of R, made that step jump past R). The walk goes over every ancestor folder of
    W's real path on the file system, up to the file system root (row 2: up to and including the launcher's W). An
    ancestor is probed only when it has an entry named `.lean-worker` (an lstat: a folder, or a symbolic link, dangling
    or not, a file or anything else of that name, all taken as launcher state, fail closed; a name that cannot be
    examined refuses); #243's verdict on it Inside, whatever root git gives, or Unknown refuses; Outside refuses
    nothing and the walk goes on. An ancestor without one is not probed (a dotfiles repository in the home folder
    refuses nothing; neither does a stray `HEAD` above W). A `.git` planted in an ancestor below R can only add a
    refusal: the walk reaches R whatever git says there, and R's verdict is steered only by R's own `.git` (#114's
    watch). Before the walk, git's root of the cwd must be the nearest folder at or above the cwd's real path that
    has a `.git` entry (`NestedRepo.RefuseMovedRoot`; an empty `.git` folder is none, as git skips it), else the path
    is refused: a planted `.git` whose config (or the git dir its `gitdir:` file names) sets `core.worktree` would
    otherwise move W itself, and the walk would start from a folder the worker chose; `GIT_DIR`/`GIT_WORK_TREE` set by
    the operator are refused the same way for a relative path. The message names W and the ancestor ("the working tree
    A" when git's root of A is A, else "the folder A (git's root of it: …)", and what its `.lean-worker` is) and says
    to give the path absolute if the nested checkout is meant: an absolute `--task` is never probed. Limit: an absolute task into a nested repository's
    own `.lean-worker`, launched from inside that repository, is accepted (row 1 with W the nested repository): the
    operator named it. A relative path that names a file or folder
    both under the cwd and under W, and they are not the same (by real path), is refused naming both (a copy planted
    under a subfolder would replace the task text); one that exists in one place only resolves as before. What each
    use gets: a task in the
    repository's own `.lean-worker` from its root or a subfolder: that repository, as before; a task in another
    repository's `.lean-worker` by its path (the cwd elsewhere, `--runs-root` not given or given as that runs root):
    that repository, as before; a task in a worktree's `.lean-worker`: that worktree, as before; `--worktree`: the
    worktree is still made from the root placed here; a task in an absolute `--runs-root` outside every repository:
    the cwd, as before (now with the markers below the runs root's parent refused); a task
    outside launcher state (a submodule, a nested checkout, a scratch folder): git's root of its folder, else the cwd,
    as before. Behaviour changes: git's unknown verdict over the cwd or the task's folder refuses (before: the cwd);
    a nested repository inside launcher state (a scratch repository in a run dir holding a task, a `.lean-worker`
    versioned as its own repository) is refused; a symbolic link below `.lean-worker` on the task's path (an inbox
    or a task folder that is a link) is refused, as is a `.lean-worker` or `--runs-root` that is a link leading out of
    the folder that holds it (launcher state on another disk is given by an absolute `--runs-root`, not by a link); a
    `task.md` that is a link in rows 1 and 2; a relative path from a repository nested in an enclosing tree with a
    `.lean-worker` (a submodule, an in-repo worktree or a nested clone alike), and a relative path that names two
    different files, are refused. `--continue-from` given as a path
    (#373's last row, the review's outside finding 2): a run dir whose written path lies in a known runs root is
    refused when its resolution follows a link below that runs root's `runs/` folder (`ContinueRoot.RefuseLinkInRunsRoot`;
    `runs/` itself a link stays #373's); a run id is unchanged (pinned). Left open: a run dir given as a path deeper
    than `runs/<run>` in a runs root, without a link, is still placed by git's root of its real folder; a marker
    planted between the repository and a cwd below its root still moves W for an absolute `--task` (the relative one
    is now refused when that repository lies in a tree with a `.lean-worker`). Roots still taken from git without the
    file system check (fix round 3; none reachable by a relative path, which `RefuseMovedRoot` checks first): W for an
    absolute `--task` or `--continue-from` from a planted subfolder (it chooses the runs roots of row 1 and row 2's
    bound; a task in R's own `.lean-worker` is still placed at git's root of R); row 2's root, which a planted
    `core.worktree` can move to a folder that does not hold the task (the root is then that folder, the floor the
    folder holding the anchor; it needs an operator naming the plant's path absolutely); row 3 and #373's last row
    (git's root of a path the operator named); a `--continue-from` run id from a planted subfolder (the runs roots
    known from git's root of the cwd, not walked); and a planted implicit git dir (`HEAD`, `objects/`, `refs/`, a
    config) in the cwd whose `core.worktree` names the true nearest `.git` folder (the root is right; git commands
    run from that cwd read the plant's config). Run end: the launcher scans its state folders (the workspace's `.lean-worker`,
    the invoking repository's with `--worktree`, the runs root; each at its real path, then two levels down: the inbox
    and the runs folder, a task's folder and a run dir; no link followed, but every symbolic link to a folder, or a
    dangling one, in a folder it lists is recorded; at most `GitPlaces.BelowFolders` folders) before the worker and
    after it (`GitPlaces.BelowWithLinks`, `RepoToken.BelowVerdict`; a link is judged by a stat that follows it and
    reports "missing" — on Linux statx, elsewhere its final target — so a dangling one, a loop or a path through a
    non-folder is kept and a link to a file or to another kind of entry is left out; fix round 3: `File.Exists` is true
    for a dangling link on Linux and had left it out), inside git or out; a marker or such a link that
    appeared, or a scan that could not judge, sets `git_metadata_verified: false` with a note (a new link is named in
    its own note), so neither `continue:` nor `escalate:` is offered and `--continue-from` refuses the run (#114's
    unverified refusal). A marker or link that was already there before the run is named in a note (m3; it says a
    later launch crossing a marker, or a link below the runs root, is refused, while a link that is the runs root itself
    is followed inside its workspace, #373) and not blamed on the run (`git_metadata_verified` unchanged). Not the tamper mark: nothing in the watched git metadata
    changed, and git-status passes do not read a nested repository's config. A v2 run dir in the state directory is
    not scanned at run end (#373's marker rule refuses it at `--continue-from`).
  - *#374 n1, as built (`ContinueFrom.ContinueValueAsync`):* the `continue:` and `escalate:` lines name the run by its
    run id when the run index, from the launcher's cwd, resolves that run id to this very run dir (so the next
    launch takes the pinned route), else by its absolute path (any failure of the lookup gives the path).
  - *#357, as built (`LaunchRun.ContinuationAllowed`):* the `escalate:` line of a failed run (and the summary's
    `escalate_to`) follows the rule of the `continue:` line (#243): offered when `git_metadata_verified` is not false —
    really outside git (the field left out), or inside git with a known verdict and no findings; not offered when
    git's verdict is unknown or a git marker appeared during the run. Before, it needed a known verdict inside git,
    so a failed run outside git never offered it.
- **W5** A launcher timeout interrupts the session through the API (L4), waits up to 30 s for `interrupted`, then
  SIGTERMs the `run` client. SIGKILL is used only after both. The run ends as `timed-out`. (D18; lab L10, L11)
  `HX-W5-timeout-interrupt` (a model call that never returns; replaces #60). As built (P3-04), the same stop serves
  the budget cap (`budget-exceeded`), the no-usage rule (`no-usage`) and a metering failure (`error`, L2), never v1's
  tree kill: interrupt; up to 30 s for the session's end; SIGTERM to the client's pid only (never a group; 2.4.2 cancels
  the session's work on it); up to 10 s for the session's end or the client's exit; SIGKILL to the client only then.
  A SIGKILL leaves the session running (L3), so whenever the stop got past the first wait without seeing the end (no
  client left to signal, the client gone after the SIGTERM, or the SIGKILL), it interrupts again, waits up to 10 s
  for the end, and reads the session (`GET /api/session/<id>`, `GET /api/session/active`): a session still busy
  without idle or active, or one that cannot be read, is noted (`the opencode 2 session <id> was still running after
  the stop (<why>; <step>): ...`, in the summary and `session_notes`) with `session_state: still-running`, and the run
  is never `success`. **Every end of a v2 run other than the session's own outcome stops the session** with this
  stop (the interrupt, then the confirm): the follower's own `crashed` (the server lost for the reconnect window, a
  restart that cut the session, the session gone, the client exiting while the session is not running), a metering
  failure, the timeout, a cap, and a launcher failure on the way (any step after the client's start: the group
  resolve, the output files, the stdin write, the wait, the stop itself; then before the client's group is
  signalled). A stop that itself fails is not run a second time: the bare interrupt follows. A `crashed` end, or a
  follower that stopped without an end, does not end the stop's waits: they wait for the session's own end, read from
  the server, so a session that runs on is recorded `still-running`. One place enforces this
  (`WorkerProcess.FeedAndFollowAsync`; a failure before the stdin write, in `WorkerProcess.RunAsync`). Not covered: a
  launcher killed by a signal (SIGTERM, SIGINT, SIGHUP) does not stop the session, which runs on with no cap; the
  same gap as v1, tracked by #121. A stop reason the follower asked for is the run's stop even when the
  session's end reached the wait first (a cap reached on the last step reads `budget-exceeded`, as v1 marks it on the
  line); it is read again after the stop, the client's exit and the end wait, so a cap reached during the stop is never
  `success`. A run with a `still-running` or a resumed note ends `error`, never `wrapped-up`. When the session ended (on its own or after a stop), the client gets 30 s to exit on its own, then
  SIGTERM, then after 10 s SIGKILL. After the client step the run waits up to 30 s more for the session's end. A v2 run's tool
  processes are children of the server, not of the client, so no group of the run holds them: its evidence reads
  `leftovers: unknown` (plan G3).
- **W6** Exit codes and status strings (`LaunchRun.cs` `Status()`, SKILL.md section 5). The new strings are
  checked in this order, before the existing ones: `budget-exceeded` (W2), `no-usage` (C6); after the existing
  ones, `out-of-scope` before `permission-denied` (W3), which replaces `success` and `wrapped-up`.

  | Status | Exit | Meaning |
  |---|---|---|
  | `success` | 0 | as today |
  | `wrapped-up` | 3 | the fill reached the line (W1); a continuation is offered |
  | `budget-exceeded` | 1 | the cap (W2); the report of the final turn is in the run directory |
  | `no-usage` | 1 | three steps in a row without token numbers (C6) |
  | `permission-denied` | 1 | W3; the refused actions are in `summary.json` (`refused`) and in the wake |
  | `truncated`, `timed-out`, `crashed`, `no-result`, `error`, `out-of-scope` | 1 | as today |
  | gate clean / stuck / error | 0 / 4 / 5 | as today |
  | launch refused (profile, identity, line file, unknown limit) | 2 | as today |
  | v2 server does not answer (S4) | 8 | new |
  | server version not accepted (V1) | 9 | new |

  `status --wait` keeps its codes (0, 1, 3, 6, 7) and counts the three new statuses as failed (1). (D13, D14, D17)
  `unit`
  As built (P3-07): `RunEnd` holds the statuses, their order and their exit codes; `LaunchRun.Status()` decides in
  that order (a v2 session's own `crashed`/`error` right after `no-usage`), and `permission-denied` comes last (W3,
  produced since P3-08). `StatusWait.Judge` counts every end but `success` (exit 0) and
  `wrapped-up` as failed.

## 7. Wakes (K)

- **K1** At the end of every run the launcher posts one message to the owner track: verdict, exit status, report
  path, refused actions. (D15) `HX-K1-wake`
- **K2** The message id is `msg_lw` + the first 24 hex digits of SHA-256 of `<track>/<run>`, the same on every
  retry; a second post with the same id starts no second turn (lab L12). The same id posted to another session
  gets 409: a retry that finds the owner's session changed (a succession) is handled by K5, not resent blindly.
  (D15) `unit`, `HX-K2-wake-retry`
- **K3** Opencode owner: `POST /api/session/<id>/synthetic` `{id, text, delivery: "steer"}`, the session resolved
  (I7) as the not archived root session whose metadata has `track` = the owner, `role: orchestrator` and the highest
  `generation`. The
  launcher never sends to an archived session: a synthetic message starts an archived session's agent and leaves it
  archived. Claude
  owner: msg-relay, command line unchanged. (D15) `HX-K3-wake-opencode`, `unit` (msg-relay, sy11a_tools)
- **K4** A failed send is written to `<state>/wakes/undelivered.jsonl` before the first retry; three retries 20 s
  apart; a delivery after a failure appends a `delivered` line for the same id. `status` shows a wake with no
  `delivered` line. (D15, D20) `unit`
- **K5** A wake addressed to a track in succession is delivered to the successor, or, when it reached the
  predecessor first, is in the handoff the successor reads. (D15, open 3) `HX-K5-wake-succession`
  Measured on 2.4.2 (#181): to an idle live session, one turn; the same id again, no second turn; the same id to
  another session, 409 `ConflictError`; to an archived session, 200, a turn runs, and it stays archived.
  Amended (2026-12-20, #491): under the primary path (R9) the session id never changes, so a wake arriving while a
  revert-restart runs is delivered to the same session — no successor exists and K2's 409-changed-owner rerouting
  arises on the fallback ladder only.
- **K6** The skill text tells orchestrators: launch, end the turn, be woken. `status --wait` is documented for
  scripts only. (D15) `doc`

As built (P3-09):
- Only v2 runs send a launcher wake (plan G13); v1 and Claude-worker runs keep `sy11a-unit-notify`. In a gate chain
  only the chain's end wakes, whatever ends it (P3-09 fix, review M3): `Launcher.RunAsync` sends the wake from the
  last round, after a round that does not continue the chain (after its result block) and after an exception (a
  launch that failed, a gate chain that died after a continuing round, a server that stopped answering): then the
  status is `error` and the exit code the one the launcher ends with for that exception (2, or 8/9 for a refused
  server check), from the last round that has a run dir; then the exception goes on as before. A later round that
  returns before it claims a run dir (a continue refusal) leaves the wake to the round before too, with status
  `error` and the launcher's exit code. Whether the chain's end wakes is decided by the chain (a v2 round with an
  owner track started), not by the current round's server: a later round whose server check fails (exit 8/9) clears
  its own server, and the wake goes through the server of the round it wakes for (`Outcome.RoundServer`, captured
  by that round; never another round's, #261); a server that no longer answers leaves
  the wake `undelivered` with its `undelivered.jsonl` and launcher-log lines, and a wake step that fails outright
  ends `undelivered` with a launcher-log line and a `wake: not delivered` line on stderr, never silently nothing. A
  launch that fails before the owner track is resolved, or before any run dir exists, has nothing to wake. The
  launcher stays up for the retries, and the wake never throws and never changes the run's status or exit code.
- `status.json` gets a top-level `wake`: `pending` before the first send, then `delivered` or `undelivered`; the end
  state is written even while a signal record is held.
- One send (K3, K5): the owner is resolved per I7 (`TrackSessions`); the session found is read again right before
  the post and never posted to when it is archived or gone. An archived or a missing target is "target changed": the
  owner is resolved once more in the same send and a different session found gets the same id; none (or the same
  one) leaves the wake undelivered for the handoff. A 409 means the id was already accepted by another session
  (MEASURED HX-K5 b, c: the same id to the same session is a 200 with no second turn, to another a 409), i.e. an
  earlier send reached a predecessor whose answer was lost: it is recorded as delivered (route `opencode`, target
  `accepted earlier (409)`) and not sent again. A server that cannot be listed fails the send.
- Nothing records which runtime the owner track runs (`owner.runtime` is the launching session's). The route is
  chosen once per wake: once any send has seen an orchestrator session of the track (found, then delivered, 409,
  archived or gone), no later send uses msg-relay, and a send that finds no successor yet stays undelivered for the
  handoff (no successor poll). A track no send has seen an orchestrator session of goes through msg-relay, run as
  `msg-relay send <relay name> --text <text>` (argv, no shell, 30 s limit) to the relay name the run recorded
  (`MSG_RELAY_NAME`); exit 0 is delivered (A9). The command is `runtime.json`'s `wake.relay` (absolute), else
  `msg-relay` searched by the launcher itself on PATH: only absolute entries, and only a hit whose real path and
  every link on the way to it lie outside the run's repository, worktree and run dir, and that is a regular file with
  an execute bit; its real path runs (a bare name never reaches `Process`, which would look in the current directory
  first). None found, or no relay name: the wake is undelivered (no owner is guessed).
- The text: `lean-worker run <run> (track <track>) ended: <status>, exit <code>`, `report: <run dir>/report.md`, then
  `refused actions:` with the result block's lines (at most 100 items, each text cut at 300 characters, the rest
  counted, as `summary.json`); the track and the report path are escaped like the refused lines; the whole text is
  at most 32 KiB. No task text, environment value or password.
- K4: `<state>/wakes/undelivered.jsonl` (folder 0700, file 0600, a link refused). The log is write-ahead: every wake
  appends `{id, state: "undelivered", track, run, status, exit, report, route: "pending", target: null, error:
  "pending", at}` before its first send; a failed send appends another undelivered line with its route, target and
  error before the first retry; a delivery appends `{id, state: "delivered", track, run, route, target, attempt, at}`.
  So a wake with no `delivered` line is one `status` shows, also when the launcher was killed mid-send (unless its
  run's `status.json` says `wake: delivered`, #258: the reconcile trusts the run dir's status.json, as status already
  does; a worker that can write its run dir can hide its own run's undelivered wake from the handoff). Every line is
  flushed to disk. Appends hold the file exclusively (`flock`, through `FileShare.None`, waited for up to 10 s), and a
  torn last line is closed first, as `sweep-runs` does for `verdicts.jsonl`.
- Stop signals: the wake's handler is registered before the round's end is recorded (before the run's own handlers
  go), so there is no gap up to the wake. The first SIGTERM, SIGINT or SIGHUP after that ends the wake as undelivered
  (a line naming the stop written when the failure did not write one yet) and the launcher returns the run's own
  code; a second one takes its default action.

As built (wakes pack, #255-#262):
- The wake's server is the one the round that ends the chain captured right after its runtime was resolved
  (`Outcome.RoundServer`); a round that is not v2 sends no launcher wake, whatever an earlier round used, and the
  fallback wake of round N-1 goes through round N-1's server (#261; `Options.WakeServer` is gone, and so is the text
  above that names it: the wake never goes through another round's server).
- After a 200 on the post the session is read again; archived now, the wake is `undelivered` with the reason
  `archived after the post` and is not sent again (a resend would be a 409); a failed re-read keeps `delivered` with
  `archived_after: unknown` in the launcher log (#255).
- A 409 `ConflictError` (also from the successor on the target-changed path) reads again, with the same bounded read
  and in order, every distinct opencode session an earlier send of this wake posted to (only tried no longer counts:
  #316 below) (route `opencode`, a
  session id, not `accepted earlier (409)`; at most the sends made; not the session that answered the 409, which by
  HX-K5 does not hold the id). Any archived: the wake sits on that archived predecessor, so it is `undelivered`, final,
  with the reason `archived after the post` naming the archived session (the line's target) and the session the 409
  came from, as #255. None archived: `accepted earlier (409)` as before. A read that fails (or a stop during it) with
  none found archived keeps `delivered` with `archived_after: unknown` in the launcher log. No earlier target (a 409 on
  the first post: the id came from an earlier launcher process of the same round) keeps `delivered`, with a
  launcher-log note that the earlier holder is not known to this process (#310).
- Only the post is inside the 409 catch, and only a 409 whose body's `_tag` is `ConflictError` is "accepted earlier";
  any other 409, or one on the read, fails the send (#259).
- With no live owner and no earlier sighting, the track's archived `role: orchestrator` root sessions are listed
  (`archived=true`, paged as I7, at most 100 pages); any makes it an opencode track (#260). A listing that reaches
  its bound or fails without finding one tells nothing: the route is told as before (a Claude owner still gets its
  msg-relay wake), with one launcher-log note, and the listing is not tried again for that wake.
- msg-relay runs in its own process group (`setsid --wait`); at the time limit the group is killed and the wake is
  `undelivered` with `unknown: true` and is not run again; a non-zero exit is still retried (#256; narrowed to exits 2
  and 3 by #311 below). The runner
  reports how the relay ended (`RelayRun`: exited with a code, killed on the time limit, killed on a stop, not
  started). The group is read once, right after the start, from the still unreaped child (a read kept only when the
  relay had not exited after it), and that group is finished both after a kill and after a normal exit (what the
  relay left in it); 0, 1 and the launcher's own group are never signalled. An exit seen at the time limit before any
  signal is the relay's own exit (0: delivered). A relay that had started and is killed by a stop also ends with
  `unknown: true` on its stop line, whether or not an earlier failure was logged.
- msg-relay's exit codes (its source, named once in `WakeSender` beside `RelayCommand`): 0 delivered; 2 (usage,
  thrown before anything is read, posted or written) and 3 (no live session, nothing posted or written) prove nothing
  was delivered, so the send fails and is retried or rerouted as before. Any other exit after the start (1, any other
  exception, possibly after the inbox file was written; 4, a non-2xx answer or an HTTP exception such as its 10 s
  timeout, after which the post may have landed; a signal's 128 + n; anything else) is `unknown`, final and not run
  again, as the time-limit kill: one undelivered line with `unknown: true` and the error `unknown: msg-relay (<cmd>)
  exited with <n> after it started; it may have delivered, so it is not run again`; the handoff takes it (K5). A relay
  that could not be started is still a plain failure (retried) (#311).
- A relay that exits before its group is read (the /proc read right after the start finds it gone) still has its group
  finished: grouped (setsid by full path, `--wait`), the relay is not a group leader when it starts, so setsid calls
  setsid() in place and its group id is its started pid. The moment the exit is seen is read at once (`/proc/uptime` in
  clock ticks); the group is finished only while live members are left in it, every one started (stat field 22) not
  later than that moment, and no live process has the id itself; else nothing is finished, as before (a process that
  reused the pid and called setsid after the relay's end is never signalled). `FinishAsync`'s bound and guards stay
  (#313).
- One sender may deliver several wakes, one at a time (never concurrently): `DeliverAsync` starts each wake with no
  attempts, no orchestrator seen, no archived-listing failure and no stopped relay. Each attempt records `Posted` (the
  opencode post request was sent to its target, whatever its answer); a 409 re-reads posted targets only, so a session
  only tried (archived or gone before any post) no longer makes a 409 from a live holder `undelivered`. A 409 whose
  earlier targets were all its own session notes `409 from session <id>: no earlier session other than <id> to read`
  (the first-post note stays for no earlier target), and a stop after a failed re-read notes the stop's own reason
  (#316).
- `undelivered.jsonl`: on Linux it is opened with `O_NOFOLLOW|O_CREAT`, and the held stream (`FileShare.None`'s
  `flock`) is opened on that same inode through the descriptor's `/proc/self/fd` entry, so the open never follows a
  link swapped in after the check (the track lock, T5, opens the same way); after the open the handle's
  device and inode must equal an lstat of the path (a regular file with one link), else the append is refused; the
  append that creates the file fsyncs its folder (#257). The `delivered` line is tried for up to 30 s in all;
  `status` drops an open wake whose run's `status.json` says `wake: delivered` (#258). The reconcile trusts the run
  dir's `status.json`, as `status` already does; a worker that can write its run dir can hide its own run's
  undelivered wake from the handoff (accepted, K4).
- A failed stdout flush does not stop the send; a wake step that fails outright also writes a best-effort
  undelivered line (route `none`), and the outer catch writes the launcher-log note and the stderr line (#262). The
  stderr line after an undelivered end is best effort too, so a closed stderr never adds a `route: none` line over
  the sender's own final line.

As built (wakes pack 3, #318, #319; these replace the rules above where they differ):
- A relay whose own exit is first seen at the time limit or on a stop (seen before any signal: m1) is ended as an exit
  the wait saw: when the group read right after the start missed it, the moment is read at once and the group its
  started pid leads is finished under the same proof as #313 (live members left, every one started not later than
  that moment, no process holding the id); a relay still running there is killed as before (#318 m5).
- The /proc scans of a group's finish read one listing; a stat read that fails because the process exited mid-scan
  (its `/proc/<pid>` gone) counts as absent; any other failed read still finishes nothing left behind (the SIGKILL
  of a signalled group has its own rule for those, below). A process holding the
  group's id blocks a left-behind finish whatever its group, a zombie too (#318 m3).
- `FinishAsync` reads the moment of the SIGTERM (`/proc/uptime` in clock ticks) before it sends it, and after the
  wait sends the SIGKILL when all of these hold (#318 M1, M2; the worker's group, the relay's kill and the relay's
  finish alike, m-c): (1) a live member is left — or none is: #368, a tight fork-and-exit chain can slip the listing
  (a listed parent a zombie or gone by the time its stat is read, its child not yet in the listing), so an empty scan
  no longer holds the kill back; a SIGKILL to an empty group is ESRCH, harmless, and a member that turned up between
  the scan and the kill gets it; (2) the process holding the group's id
  (`/proc/<pgid>/stat`) is absent or gone, or started not later than the moment; (3) every live member is in session
  `pgid` (`ProcStat.Session`). A member started after the SIGTERM no longer withholds the kill, so a group that forks
  on SIGTERM (or forks a replacement and exits) is killed: the group is made by setsid in place (pgid == sid), a pid
  number is not handed out again while it is a live group's or session's id, and a group can only be joined from its
  own session. An entry that cannot be read while its `/proc/<pid>` is still there (another user's under `hidepid`)
  is no member and withholds nothing, as before #318; the holder's entry unreadable withholds the kill unless a member
  started not later than the moment is alive (that member kept the id reserved since then) — with no member left there
  is no such member, so it still withholds (#368). The moment unreadable:
  only an absent holder passes (2). The listing unreadable: no SIGKILL. An empty scan with a late or unreadable holder
  sends none either (#368): the id may have been reused, so the group the kill would reach may be a foreign one, and
  that window still needs the pid-wrap proof. Remaining window, accepted and not provable
  from /proc: the whole session dies inside the five seconds, the pid allocator wraps all the way round to the id, and
  a new process takes it, calls setsid, forks and exits before the SIGKILL, which then reaches that foreign group (only
  the worker could arrange it, and it can signal those processes itself). The left-behind check (#313) keeps its rule.
- A withheld SIGKILL (members left after the SIGTERM, the rule not met) is recorded as such: the run's note is
  `process-group: N processes left after SIGTERM, SIGKILL withheld (the group could not be proven the worker's)`, not
  `N processes survived SIGKILL` (#318 m-b; `ProcessGroup.GroupEnd.KillWithheld`). The same withheld record covers an
  empty scan that could not prove the kill safe (the holder late or unreadable), so members seen only after the scan
  are never read as having survived a SIGKILL none got (#368). And when the survivor count itself cannot be read (the
  process listing fails), the note is `process-group: processes left after SIGTERM, SIGKILL withheld (the process
  listing could not be read)` — how many are left is not known (#368; `WorkerGroup` counts its survivors on its own
  `GroupHost`, and records when the listing failed).
- Recorded, no fix (#368): under `hidepid=1` a holder whose entry cannot be read withholds the kill — a group leader
  can make itself non-dumpable and fork readable late members on the SIGTERM. This gives a worker nothing new (under
  `hidepid` it could already make every member unreadable); the withheld note is honest about it.
- A runner throws only before the relay started (a plain failure, retried); once started, a failure of the real
  runner kills what is left of the relay (its group when it was told at the start, finished under the rule above, then
  its tree; an unknown group, the tree only: #319 m-d) and ends `Faulted` (`RelayRun`): `unknown: true`, final, never run
  again, with the error `unknown: msg-relay (<cmd>) started and its end could not be followed (the runner failed); it
  may have delivered, so it is not run again` (#319 m4). A failure after the group's finish was started does not
  finish the group a second time (#368: no second SIGTERM and rule; the faulted kill then covers the tree only).
  On a 409 that ends archived after the post, the attempt's
  `Posted` is about the session the post went to while its target is the archived earlier holder; the attempt is final
  and never read again (#319 m6).
- Seams: `ProcessGroup`'s finish, left-behind check and member count take a `GroupHost` (the process table: listing,
  stat probe, gone check; the uptime in ticks; the group signal; the clock of the waits; the launcher's own group);
  `WakeRelay` has an internal constructor taking a `GroupHost`, the group read after the start and the wait for the
  exit; `WorkerGroup` counts its survivors on a `GroupHost` of its own (#368).

As built (the m2 probe on 2.4.2, #322's measurement round, 2026-12-09; two shape quirks of the session API the wake
path rides):
- The single-session `GET /api/session/<id>` body never exposes the archive flag: `archived` is null even for a
  session the server itself lists as archived. The flag is reliable only in the `GET /api/session?archived=…`
  listings (I7's paging, #260's archived listing). A reader that judges the archive state from a body misjudges it:
  the wake's re-reads (the read right before the post, the 409 re-reads, #255's read back) and the launcher's archive
  confirmations (a `PATCH` then a read back, I3, #285, R3) all read bodies, so on 2.4.2 they do not see the flag
  there; only a listing tells the archive state.
- `PATCH /api/session/<id>` `{"archived": true}` is the archive route (204, and the effect shows in the listings, not
  in the body): the launcher's archives — a failed step's new session (#285), a succession's predecessor (R3), a
  swept successor, the probe's own archive of the parent — all ride it.

## 8. Permissions (P)

- **P1** The launcher writes the floor as the ordered v2 `permissions` array of `{action, resource, effect}` (later
  rules win, lab L8) in the worker session's create body (`FloorV2.Build`, through `Opencode2Runtime.PermissionFloor`),
  and the create's confirm refuses a session whose `permissions` are not exactly that array (an existing session with
  the id and another floor). It never relies on a default (lab L7: the defaults allow shell and reads outside the
  project). Built from the same profile inputs as v1's floor, in this order: (1) `{*, *, deny}`; (2) the allows: each
  profile tool's actions with `*` (`Read`: `read`; `Edit`: `edit`, `apply_patch`; `Write`: `edit`, `write`;
  `WebFetch`, `WebSearch`: their own), and the shell asks (`Bash`, and `Glob`/`Grep`, below); (3) the denies:
  `{external_directory, *, deny}`; `list`, `glob` and `grep` (below); the guessed worktree-tool actions
  (`worktree`, `worktree*`, `opencode_worktree_remove`, `opencode_worktree*`, `FloorV2.WorktreeActions`, #239; a
  redundant belt that changes no decision: 2.4.2's worktree removal asks `edit`, see "As built (floor pack)");
  every v1 shell deny (`Denied`, which holds `DeniedFloor`) both raw and in the wrapped form, then v1's project plugin
  deny `*.opencode/plugin*` (#236) raw and wrapped; for every
  edit-like action (`edit`, `write`, `patch`, `apply_patch`, `multiedit`; a deny on a name 2.4.2 does not use is
  inert) `.git`, `.git/**`, `**/.git`, `**/.git/**`, `.opencode`, `.opencode/**`, `**/.opencode`, `**/.opencode/**`,
   `**/.opencode/plugin*/**`, the worktree's `.git` and `.opencode` as absolute paths, the whole v2 home
   (`<home>`, `<home>/**`) and the worktree base 2.4.2's worktree tools create under
   (`<home>/.local/share/opencode/worktree`, `<home>/.local/share/opencode/worktree/**`, #239: the removal tool asks
   an out-of-location worktree by its absolute path, so this scoped deny is the floor's refusal of it; redundant with
   `<home>/**`, kept explicit); for every read-like and edit-like action both `service.json` files (`<home>/.config/opencode/`
   and `<home>/.local/state/opencode/`) and the password file. Every path is given as written and as its real path.
  **Shell rules are in the wrapped form, and none is an allow**: the guard rewrites every shell command into
  `<sandbox prefix> '<command>'` (section 8a) and 2.4.2 evaluates the floor on the rewritten text (`HX-M7-plugin-api`
  b2), so each allowed pattern `p` of the profile is the rule `{shell, "<prefix> '<p>'", ask}` (v1's `:*` split kept:
  `Bash(ls:*)` gives `'ls'` and `'ls *'`; a bypass profile gets `'*'`), and each deny `{…, deny}`. Only the guard's
  `evaluate` raises such an ask to allow, and only for the exact text its own `execute.before` produced for that call
  in the same server process (keyed by the call id, used once, P2). Without the guard every shell call stays an ask,
  which the run client rejects, so a shell never runs outside the sandbox; a command whose text the model wrote to
  match a wrapped rule (`<prefix> 'git status x; …' > ~/x`: a redirect is not part of 2.4.2's one resource per
  command, and `*` spans the inner `'`) is not the guard's text and is denied. The floor sees the command as one quoted
  word and so cannot split a compound command; **the guard evaluates the model's own command**: it splits it into
  simple commands and checks each against these same rules (P2). **No server-side search tool**: 2.4.2's `list`,
  `glob` and `grep` walk the file system inside the server, unsandboxed, and may follow a link a tool shell made
  (`ln -s /proc w/p`, then a grep of every `/proc/*/environ`; v1's ripgrep calls pass `--follow`), so they are denied
  outright, and a profile's `Glob` and `Grep` become sandboxed shell asks: `find`, `find *`,
  `rg --no-config --files`, `rg --no-config --files *` and `rg --no-config`, `rg --no-config *`, `grep`, `grep *`
  (rg only with `--no-config` first, as the guard requires, P2), with the command runners of those tools denied (`find *-exec*`,
  `*-ok*`, `*-delete*`, `*-fprint*`, `*-fls*`; `rg *--pre*`, `rg *--hostname-bin*`, `rg *--search-zip*`; a
  `RIPGREP_CONFIG_PATH=` assignment). These globs read the text as written, so a quoted or
  escaped flag (`'-exec'`, `-e\xec`, `--pr""e`) passes them: they are the second belt, the guard's argv parse (P2)
  the first. This limit is lifted only after a harness case
  measures that 2.4.2's search tools do not follow links. Every v1 deny has a v2 twin: v1's `*` deny, its edit denies
  of `.git` and `.opencode` and its bash denies. Stated limits: 2.4.2's action names other than `shell` and
  `external_directory`, and whether a file tool's resource is relative or absolute, are not measured (both forms are
  denied; an unknown name fails closed, as only the names above are allowed); `HX-P1-floor-explicit` must show them,
  and that `evaluate` can raise an `ask` to `allow` (if it cannot, every shell call is refused: closed). (D17)
  `HX-P1-floor-explicit`
- **P2** The guard plugin, `lean-worker-guard` (`skills/lean-worker/opencode2/lean-worker-guard/`: `package.json`
  with `main`, `index.ts`), is a package folder pinned by its folder hash (V3) and installed by `opencode2 install`
  like every pinned plugin. A v2 worker launch refuses (exit 2), before any side effect, unless the server's version
  entry pins it, the sandbox runs (section 8a) and `GET /api/plugin` lists it active from its pinned folder
  (`V2WorkerChecks`). After the worker session's create, before the client starts, `GET
  /api/plugin?location[directory]=<the session's directory>` must answer for that location (its `location.directory`
  the same real path; a server that ignores the query answers for its default location and so refuses) and pass the
   same check, so the guard is known active where the session runs; during the run a sweep re-checks it every 30 s
   (one `GET /api/plugin` per tick, #351: a definitive failure — the guard no longer active, an answer for another
   location, a plugin outside the pinned set — stops the run and makes it an `error`, like the check after the run;
   a transport failure is ridden out, the next tick reads again); after the run the same check runs again (a plugin
   dropped into a project plugin folder during the run is hot-loaded), and its failure makes the run an `error`. It
  registers only `tool.hook("execute.before")`, `tool.hook("execute.after")` and `permission.hook("evaluate")`, each
  checked against its own list first. **Which sessions it constrains** (the operator's decision, #277): every session
  but a root orchestrator session. Each of its hooks first reads the session, on every call and before any lock or
  state (nothing of the answer is kept): a real answer of `ctx.session.get` (an object whose `id` is the call's
  session id) for a root session (`parentID` absent or null) whose `metadata` is an object with `role: orchestrator`,
  an absolute string `handoff` and **no `runDir` key** (I2, I4, I6) passes untouched: `execute.before` takes no id
  and no lock and refuses nothing, `execute.after` releases nothing, `evaluate` leaves the effect as the server set
  it. Such a session's only constraint is the reload plugin (R1, R2). Every other session (a child session, which
  inherits its parent's metadata; a session with both `runDir` and `role: orchestrator`; a read that is not such an
  answer: a throw, another id, a non-object) takes the worker path below unchanged. A session can be made to pass
  only by whoever holds the server password (a create, a metadata update) or runs code in the server (a plugin): a
  worker's tool shell runs in the sandbox with the password variables unset and the v2 home and the password file's
  folder hidden (section 8a), and its server-side file tools are denied both `service.json` files and the password
  file by the floor (P1) and held to its worktree by real path below. The worker launch's checks above (pinned,
  active at the session's location, before and after the run) are unchanged. It reads the session (`ctx.session.get`: `location.directory`,
  `metadata.runDir`, `metadata.blocked`, `permissions`) on every call; of the environment it reads only `SHELL`: a
  shell call is refused unless the server's `SHELL` is an absolute path to `bash` or `sh` (the guard's `'\''` quoting
  is POSIX; under fish `\'` would end the wrapped word early), and the unit pins `SHELL=/bin/bash` (S1). A session it
  cannot read refuses every tool (fail closed). **One tool call at a time per session**: `execute.before` takes the
  session's lock, released by `execute.after` and by every failure path the guard sees (its own throw, a deny in
  `evaluate` for the call it names, the call's `session.tool.failed`/`success` event); a call that cannot take it
  within 300 s is refused. Each take of the lock has its own token (a guard-wide counter), mapped to the call's session
  and id; only that mapping releases it, and the first release deletes it, so a late or repeated end event for the same
  id releases nothing. A call id the session used before is refused **at once, before the lock is waited for**
  (review round 3, F1; the id is taken before the wait, the set of used ids is never cleared, and past 100 000 ids
  every call of the session is refused): a refused duplicate never waits, never times out and never holds a token. Its
  end event still carries the shared id and can release the original call's mapping, so a duplicate that arrives
  while the original call with its id is waiting for the lock or running **taints the session**: every later
  `execute.before` of a tainted session is refused at once (a call that was already waiting is refused when it gets
  the lock, which it releases by its token), and `evaluate` denies every shell request of it. An early release of the
  original's lock then lets nothing run beside it (fail closed). A timed-out wait holds no token and sets no mapping,
  and the lock's release matches its holder by token, never by id. A provider that reuses ids (`call_0` in every step)
  gets its reused calls refused (and, if one overlaps, its session stopped) rather than another call's lock released.
  So no tool shell can swap a checked folder for a link between a server-side file tool's real-path check and
  its use (the sandbox prefix's epilogue kills anything a shell left running when its command ends, and its exit as
  the namespace's pid 1, `--as-pid-1`, then ends the namespace, section 8a, #331; the test run measures it). `execute.before`: while
  `metadata.blocked` is set, or `<runDir>/wrapup.json` exists (W1; any entry of that name, and an `lstat` failure
  other than `ENOENT`, counts), every tool but a write (`edit`/`write`) of `<runDir>/report.md` is refused (W2); a tool
  name the guard does not know (`shell`, `read`, `edit`, `write`, `apply_patch`, `patch`, `multiedit`, `webfetch`,
  `websearch`) is refused; a shell call keeps only `command`, `description` and `timeout` (any other field refuses),
  its command must hold no C0 control character but tab and newline, no DEL and no C1 character, it runs the v1
  redirect scanner (its text kept identical to `opencode-plugin.ts` between the `BEGIN`/`END shared redirect scanner`
  lines) and then every simple command of it (split at `;`, `&`, `&&`, `|`, `||`, newlines, and into `$( )`,
  backticks, `<( )`, `>( )`, `( )`, inside double quotes too; a quote or bracket that does not close refuses;
  operators are recognised from the tokenizer's own quote and escape state, never from the character before, so
  `\>&` splits at `&` as bash does), with and without its leading `NAME=value` assignments, must be asked by the
  session's last matching shell rule in the wrapped form; then the command is rewritten into the sandbox and that
  exact text is recorded for the call id. **Search commands are parsed as bash parses them**: every simple command
  holding a word named `find`, `rg`, `grep`, `egrep` or `fgrep` (after quote removal, any path) is split into argv
  (quotes removed, escapes applied, a redirection and its target dropped, a comment ended); it is refused when it
  holds a construct the parser does not model (`$` or a backtick outside single quotes, a command or process
  substitution, an unquoted `{` in a word, an unquoted glob whose text before it is empty or starts with `-`, so it
  could expand to a flag: `./*.c` passes, `*.c` does not; a heredoc or here-string), when a `NAME=value` word stands
  before the tool in the same simple command (`RIPGREP_CONFIG_PATH=f rg …` would give rg options the guard never
  sees), when an `rg` does not carry **`--no-config` as its first option** (auto-review 6: rg then reads no config
  file, whatever `RIPGREP_CONFIG_PATH` an earlier piece, an `export` or the server's environment set; the model's
  text must carry it, and the floor's rg rules start `rg --no-config` (P1), so the floor and the guard agree), and
  when **any option is outside the tool's allow-list** (auto-review 4; a positive list, not a deny-list of
  runners). The lists (`SEARCH_OPTIONS`, `FIND_PRIMARIES` in the guard): `find`: the primaries `-name -iname -path
  -ipath -wholename -iwholename -regex -iregex -regextype -lname -ilname -type -xtype -size -mtime -mmin -atime -amin
  -ctime -cmin -used -newer -anewer -cnewer -maxdepth -mindepth -perm -user -group -uid -gid -links -inum -samefile
  -fstype -printf` (one value each, skipped) and `-print -print0 -ls -true -false -empty -readable -writable
  -executable -prune -quit -not -and -or -a -o -depth -mount -xdev -noleaf -daystart -nouser -nogroup`, each matched
  exactly; `rg`: the shorts `isSFPwxvclnNHIoULaqu0.bhV` and, with a value, `egtTABCmdfEMjr`, and the long options for
  the pattern (`--regexp`, `--file`, `--fixed-strings`, `--pcre2`, `--engine`), case (`--ignore-case`,
  `--case-sensitive`, `--smart-case`), globs and types (`--glob`, `--iglob`, `--type`, `--type-not`, `--type-list`),
  context (`--after-context`, `--before-context`, `--context`, `--context-separator`), counts and files (`--count`,
  `--count-matches`, `--files`, `--files-with-matches`, `--files-without-match`, `--max-count`), line numbers and
  output shape, hidden and ignore files (`--hidden`, `--no-hidden`, `--no-ignore*`, `--unrestricted`), `--follow`,
  `--max-depth`, `--max-filesize`, `--sort`/`--sortr`, `--no-config` and the like; `grep`: the shorts
  `iywxvclLnhHoqsFEGPrRaIZzTbUV` and the digits, with a value `efABCmdD`, and the matching long options
  (`--include`, `--exclude`, `--exclude-dir`, `--recursive`, `--color[=WHEN]` …). A long option passes only by its full
  name (`--name=value` or `--name value`), so no abbreviation can expand to an option outside the list; a short
  cluster is read letter by letter, and a letter that takes a value ends it. After `--` the rest are operands.
  **What a Glob/Grep profile loses:** every option not listed, among them find's `-exec`, `-execdir`, `-ok`, `-okdir`,
  `-delete`, `-fprint*`, `-fls`, `-follow`, `-newerXY` and the leading `-H`, `-L`, `-P`, `-D`, `-O`;
  rg's `--pre`, `--pre-glob`, `-z`/`--search-zip`, `--hostname-bin`, `--ignore-file`, `--type-add`/`--type-clear`,
  `-p`/`--pretty`, `--passthru`, `--binary`, `--debug`/`--trace` and every abbreviation; grep's `--exclude-from`
  and every abbreviation (`--ign` for `--ignore-case`); a pattern starting with `-`
  needs `-e` or `--`; a `NAME=value` prefix on a search command; an `rg` without a leading `--no-config`; and
  `RIPGREP_CONFIG_PATH` named as a variable anywhere in the command: as the second belt to `--no-config`, a command
  is refused when its raw text assigns it (`RIPGREP_CONFIG_PATH=`, `+=`) or when any piece, after quote removal,
  holds a word that is it or assigns it (a plain assignment, `export`, `declare`, `typeset`, `readonly`, `local`,
  `env NAME=…`, `unset`, `read`). A `grep` or `rg` `-f`/`--file` pattern file must
  also lie in the worktree (a relative one is refused when the command holds a `cd`, `pushd` or `popd`). The floor's
  second belt mirrors what a glob can express (`rg *--hostname-bin*`, `rg *--search-zip*`, `RIPGREP_CONFIG_PATH=*`
  besides the runners; no short cluster, no quoted spelling). The sandbox prefix is **rebuilt by the
  guard and compared token by token** (m9): the fixed head; `--bind W W` for the session's directory; the git binds
  read from the same files `FloorV2` reads (`.git` masked when absent or an empty folder, which is what bwrap leaves
  in the worktree after the first shell call masked it; else read-only with the git dir and common dir read-only,
  then the allow-list binds in `FloorV2`'s order, each present only if it existed at launch); `W/.opencode` masked;
  `--bind <runDir>/sandbox/tmp /tmp --bind <runDir>/sandbox/home …`; `/run/user/<uid>` masked (required when it
  exists); the v2 home (taken from the guard's own folder, as written and real) masked with only its `.gitconfig`
  shown; the password file's folder (from the floor's read denies, as written and real) masked (required when it
  exists); then the parts taken from the operator's machine, which the guard cannot list, each held to a form that
  uncovers nothing: a protected folder `--ro-bind P P` or masked, `P` under a writable bind and neither at, under nor
  over a hidden path, and `--ro-bind /dev/null <socket>`; then exactly the environment part with `HOME` =
  `<runDir>/sandbox/home`. Any other prefix refuses every shell call. Every `read` and writing tool's path (a patch's file lines too) must
  lie in the worktree both as written and as its real path (so a symlink the worker made does not lead a server-side
  read or write out), and a write must not lie in a `.git` or `.opencode` folder; a write whose paths cannot be read
  is refused. A refused shell command is rewritten into the no-op `: 'lean-worker-guard refused' '<why>'`, which the
  floor denies and `evaluate` denies; 2.4.2 records it as `permission.rejected` with the message
  `Permission denied: shell` (measured): the reason `evaluate` gives does not reach the event, but the call still
  fails closed, and the reason stays only in the rewritten command's text; every other refusal is a
  throw, read as `session.tool.failed {type: "unknown", message: "lean-worker-guard: …"}`; when `evaluate` could not
  be registered, every shell call is refused. `evaluate` raises a shell ask to `allow` only for the text recorded
  for the call it names (the request's `source` fields and `callID`; which one 2.4.2 sets is not measured, and a
  wrong guess refuses), once, and denies every other shell resource, a prefix the model typed itself included; it also
  denies when the session cannot be read, when it is blocked (but for the report write and an `external_directory`
  request naming only the run dir, its `/*` or `/**` pattern, or the report, by real path), for `list`, `glob` and
  `grep`, for a file action (by action, whatever the tool's name) whose resources lie outside the worktree or, for an
  edit action, in `.git` or `.opencode`, and whenever the session's floor, evaluated again in the guard (`*` any
  text, `?` one character, last match wins), says deny. D16 (plan section 9): a v2 worker launch also refuses (exit
  2) when its working directory, the run's worktree, or a folder above either up to its git root holds
  `.opencode/plugin` or `.opencode/plugins` (the climb stops only at a real git root — a `.git` folder holding
  `HEAD`, `objects` and `refs`, or a gitdir file naming a folder that holds them, the folder `git rev-parse
  --show-toplevel` answers for (#240); any other `.git` entry — empty (the sandbox mask's leftover mount point),
  non-empty but no repository (no `HEAD`), a gitdir file naming nothing, one that cannot be read — does not stop it:
  2.4.2's own search skips such entries too and was measured (HX_V3_project_climb, #240) to climb past them and past
  the session's home to the file system root (it loads `~/.opencode/plugin` for a session deep under a non-git home),
  so with no real git root above every folder up to `/` is checked), and when `GET /api/plugin` lists a local plugin outside the version's
  pinned folders or a plugin of any source type but `builtin` and `local`; v1's floor denies edits of `.opencode`
  and every bash command naming `.opencode/plugin` (a list, not a boundary: v2's check after the run is; v2's floor
  keeps the same deny as its twin, #236, section 8a). Stated
  limits: the guard's matcher reimplements opencode's wildcard (a difference refuses or allows a simple command the
  floor would treat otherwise, while the floor still holds the whole command); shell keywords and groups (`if`, `{`)
  are simple commands of their own, so a profile without a broad allow refuses them; in a bypass profile the deny
  patterns are a list, not a boundary (`env rm …`, `sh -c …`), the sandbox is; tool calls of one session run one at a
  time (if 2.4.2 runs every `execute.before` of a step before any tool, a parallel call waits 300 s and is refused).
  (D17; lab L14) `HX-P2-redirect-guard`
- **P3** `--auto`, `--yolo` and `--dangerously-skip-permissions` are never passed: `Opencode2Runtime.ClientCommand`
  refuses an argument list holding one (`ForbiddenFlags`). No automation with a shell action is created. (D17) `unit`
- **P4** Battery: compound commands, paths outside the worktree, writes to `.git`, each with the expected rejection
  and the resulting run status (W3: `permission-denied`, with the `refused` list). (D17) `HX-P4-*`
- **P5** A refused action is read from the event stream (`Refusals`, fed by `SessionFollower` for the run's session
  and its children) on every path, **each refusal counted once, on its tool call's failure**: a rule that says `deny`
  (the floor's, or the guard's `evaluate`) makes no request, only `session.tool.failed` with `error.type:
  "permission.rejected"`; an `ask` makes `permission.asked`, then `permission.replied` with `reply: "reject"` from the
  `run` client, and the ask only fills in the action and resources of its call: the call its `source.id` names when
  that is a tool call the run saw, else the next refusal failure no ask was joined to (an ask comes before its call's
  failure). That call's failure counts it, whatever its error type. The join runs the other way too: an ask that names
  no known call and arrives after a refusal failure no ask was joined to belongs to the most recent such failure, which
  already counted it. A rejected ask whose call never fails counts once,
  under its request id, when the refusals are first read after the follower stopped, and only if no failure for its
  call arrived by then. What a rejected ask's `tool.failed` carries is not measured (`HX-P4-*` must record it); the
  guard's throw is `session.tool.failed {type: "unknown"}` whose message starts `lean-worker-guard: `; while the
  cap's permissions lock is active (W2, as built #251) a `{type: "tool.execution"}` failure "No tool named X" is a
  refusal of X too (outside the lock it is the floor's and not counted). Counted keys
  are never dropped, so no call counts twice. All count; the run's exit code says nothing (lab L8: exit 0). They are
  itemised as `{action, resources, count}` (the action: the ask's action, else the tool's name; the resources: the
  ask's resources, else the call's input from `session.tool.called`, the model's own command for a shell call;
  escaped, each cut at 300 characters, at most 100 items, the rest counted) into
  `summary.json`'s `refused` (every v2 run; absent for v1) and the result block (`refused:` lines);
  `permission_denials` is their total. Stated limit: a refusal that falls into an event-stream drop (L3) is not
  counted. The run's status becomes `permission-denied` in P3-08. (D17; replaces #26) `HX-P4-*`

### 8a. The tool-shell sandbox

The sandbox is a worker's: the guard wraps the shell calls of every session it constrains (P2). A root orchestrator
session (`role: orchestrator`, an absolute `handoff`, no `runDir`; the operator's decision, #277) is passed through
untouched, so its tool shells run unsandboxed under the server, as a v1 opencode orchestrator's do; the reload plugin
is its only constraint. The hiding below is what keeps a worker from making such a session: it holds no password.
The accepted trade-off: those shells run with `HOME` = the v2 home and can reach the password, so an orchestrator
steered by a worker's text could change live worker sessions through the API (`blocked`, `permissions`, `runDir`). That
is no worse in kind than a v1 orchestrator running with the user's uid, and P2's hash checks before and after each run
still catch a swapped guard.

A tool shell runs under the server (`bash` → `opencode-pty` → server, `HX-M7-tool-env`) with the server's uid,
environment and `HOME` = the v2 home, and the host's `ptrace_scope` is 0 on the machine the P3-04 measurements ran on
(a v2 launch refuses there since #334's round 2: `PtraceScopeProblem`, the seccomp row below); `/proc/<pid>/environ` needs only
`PTRACE_MODE_READ`. Floor rules cannot reach what a shell does, so the guard runs every shell command through
`bwrap` at the fixed path `/usr/bin/bwrap` (never taken from `PATH`): `<prefix> '<command>'`, where `<prefix>` is
`FloorV2.SandboxPrefix`, carried by the floor's shell rules (the guard takes it from there and checks its shape, P2).
A v2 worker launch refuses (exit 2) unless `/usr/bin/bwrap` is a regular file owned by root and writable by no one
else, every folder on its path (`/usr/bin`, `/usr`, `/`) is a folder (not a link) owned by root and writable by no one
else, and it runs a test sandbox (a new pid namespace, its own `/proc`, a read-only root); the guard checks at its
setup that bwrap runs and otherwise refuses every shell call. Every path in the prefix must be absolute and plain
(`A-Z a-z 0-9 . _ / + : @ % = , -`). Every writable bind (the worktree, the per-run tmp and HOME)
is checked against every hidden path (the v2 home, the password file's folder, `/run/user/<uid>`) and every protected
folder (`~/.config/systemd`, `~/.config/environment.d`, `~/.config/autostart`, opencode v1's folders, the lean-worker
config directory with `runtime.json`), as written and as real paths: a writable bind at or under one of them, one that
holds a hidden path, or a worktree that holds the user's home refuses the launch (exit 2); a protected folder under a
writable bind (a worktree of `~/.config`) is bound read-only again (an absent one masked with an empty read-only
folder). The prefix, in order (every hiding mount after every writable bind, so none can uncover it):

| Flags | Denies | Plan section 9 / spec |
|---|---|---|
| `/usr/bin/env -i` with the allow-list (`PATH`, `SHELL`, `GIT_CONFIG_NOSYSTEM=1`, `GIT_CONFIG_COUNT` + one `GIT_CONFIG_KEY_n`/`GIT_CONFIG_VALUE_n` pair per server git pin, `GIT_CONFIG_GLOBAL=<v2 home>/.gitconfig`; `FloorV2.SandboxEnvironment`) before `bwrap` (#238) | every other variable of the server's environment: the provider API keys and the unit's other variables never reach bwrap, its pid 1 or a tool shell (`env` and `/proc/1/environ` show the allow-list alone; bwrap's `--setenv` section adds `HOME`, `TMPDIR` and the XDG folders on top) | — |
| `--unshare-pid --proc /proc` | every other process: no `/proc/<pid>/environ` (`/proc/*/task/*/environ` too), `cmdline` or `mem` of the run client (its `OPENCODE_PASSWORD`) or the server, nothing outside to `ptrace` or `pidfd_getfd` | P3-04 (#232) environ; f2 ptrace/pidfd; L1 |
| `--as-pid-1` (after `--unshare-pid`) | a command that kills the outer script (`kill -KILL $PPID`, `kill -KILL -1`) and so skips its epilogue (#331, below) | — |
| `--new-session`; pid 1 started through `/usr/bin/setpriv --pdeathsig KILL` (in the tail, #343) | `TIOCSTI` into the server's terminal; a process left running after its tool call is aborted or timed out (the outer bwrap killed, so pid 1 and with it the namespace) | — |
| `--unshare-ipc` | SysV IPC and POSIX message queues shared with the host | — |
| `--seccomp 35` (after `--unshare-ipc`; the prefix's tail opens the filter on the descriptor, `35< <runDir>/sandbox/seccomp.bpf`, #334) | the filter loads `seccomp_data.arch` (offset 4) first and returns `EPERM` for any architecture that is neither `AUDIT_ARCH_X86_64` nor `AUDIT_ARCH_AARCH64` — a syscall arriving through an emulation table (IA32's `int 0x80`, nr 26 and 348) carries another architecture and is denied, so the numbers cannot be bypassed — then each stage loads the syscall number (`seccomp_data.nr`, offset 0) before it is compared: on X64 every number at or above `0x40000000` (x32), `ptrace` (101) and `process_vm_writev` (311); on Arm64 `ptrace` (117) and `process_vm_writev` (271): a tool shell cannot attach to pid 1 or call its memory-writing syscalls, so it cannot clear the parent-death signal the abort and timeout kill rests on (#343). The second route, writing pid 1's memory (`/proc/1/mem`) with no ptrace syscall, is closed at the launch: the launch refuses (exit 2) when the kernel's Yama `ptrace_scope` is below 1 or the file cannot be read (`V2WorkerChecks.PtraceScopeProblem`), for under the classic scope 0 a same-uid tool shell can open `/proc/1/mem`, which no syscall filter denies. A bwrap or host that cannot install the filter fails the shell call, and the launch probe refuses the machine (fail closed) | — |
| `--ro-bind / /`, `--ro-bind /sys /sys` | every write outside the binds below, `/sys/fs/cgroup` (`cgroup.procs` of the user's delegated subtree) and `~/.config/systemd` included | f2 cgroup write, user units |
| `--bind <worktree> <worktree>`; `--ro-bind <worktree>/.git` (or `--tmpfs <worktree>/.git --remount-ro` when absent or an empty folder), the git dir and common dir `--ro-bind` in every mode; `--tmpfs <worktree>/.opencode --remount-ro` | writes are confined to the worktree; its `.git`, the git dir and the common dir cannot be written, replaced or created; no project plugin can be written | P4 git write; D16 |
| `--bind <runDir>/sandbox/tmp /tmp`, `--bind <runDir>/sandbox/home …`, `--setenv HOME`, `TMPDIR`, `XDG_*` | `HOME` and the XDG folders outside the v2 home (a per-run folder, mode 700, made before the session) | P3-02 HOME |
| `--tmpfs /run/user/<uid> --remount-ro …` | the user bus (`bus`) and `systemd/private` (`AttachProcessesToUnit`) | f2 user bus |
| `--tmpfs <v2 home>` (and its real path) `--ro-bind <home>/.gitconfig` `--remount-ro <v2 home>` | every read and write of the v2 home: both `service.json` files, the database, the plugin folders, `.cache/opencode` | P3-02 v2 home write; G2 password files; D16 |
| `--tmpfs <password file's folder> --remount-ro …` (and its real path) | reading the server's password copy and its temporary or backup neighbours | G2 password files |
| `--ro-bind <p> <p>` (or `--tmpfs <p> --remount-ro <p>` when absent) for each protected folder under a writable bind | writing `~/.config/systemd`, `runtime.json` and the v1 folders through a worktree that holds them | user units; S2 |
| `--ro-bind /dev/null <socket>` for each known socket on disk that exists (`/run/docker.sock`, `/var/run/docker.sock`, `/run/podman/podman.sock`, `/run/containerd/containerd.sock(.ttrpc)`, `/run/snapd(-snap).socket`, `/run/dbus/system_bus_socket`, `/run/libvirt/*-sock*`, `~/.docker/run/docker.sock`, `~/.docker/desktop/docker.sock`, `~/.colima/default/docker.sock`, `~/.rd/docker.sock`); a known path whose `statx` fails with `EACCES` (a folder on it the user cannot search, such as a root-only `/run/podman` of mode 700) is treated as absent and not masked, because the user cannot `connect()` to it either; any other `statx` error refuses the run | connecting to a container engine, the system bus or libvirt (a socket in a read-only folder still connects) | — |
| `--` (after the git-copy `--setenv` section when there is one, #234) `/usr/bin/setpriv --pdeathsig KILL /bin/bash -c '/bin/bash -c "$1"; s=${PIPESTATUS[0]}; kill -KILL -1 2>&-; exit $s' lean-worker-shell` (`FloorV2.PidOneDeathSignal`, `FloorV2.ShellScript`, the guard's `WRAP_TAIL`), then `'<command>'`, then the seccomp redirection `35< <runDir>/sandbox/seccomp.bpf` (#334) | a process left running after its tool call (#331, #343, below); a missing filter file fails the shell command (closed) | — |

**As built (measurement 5, `HX_P5_pid1_kills_leftovers`; #331).**
- **The race:** a shell call `(sleep 4242 &); …` returned success, and once in 9 runs of `SandboxCases` bwrap's
  pid 1 and its child `sleep 4242` stayed alive for minutes, reparented to the user's systemd after the outer bwrap
  had exited: `--die-with-parent` did not end pid 1, and pid 1 kept waiting on the orphaned `sleep` (its reaper waits
  for its children, not only the first). Whether the call's end left them depended on which of the two ran first.
  Note (#343, below): the outer bwrap exits before pid 1 only when it is killed, so the sender was most likely the
  #343 one (its own `--die-with-parent` fired by the exit of the `opencode-pty` thread that spawned it); bwrap's own
  init was then also never armed (no `--as-pid-1` yet).
- **The epilogue:** the prefix ends with a fixed outer `bash -c` script whose `$1` is the model's command (still the
  one single-quoted word after the prefix, quoted as before). It runs the command in a child `bash -c "$1"`, so an
  `exit` or `exec` in the command, or a signal that kills it, ends only that child; it then keeps the status, runs
  `kill -KILL -1` (in a pid namespace this reaches every process but pid 1 and the caller) and exits with the kept
  status. With `--as-pid-1` the outer script is the namespace's pid 1 itself (bwrap runs no init of its own in the namespace):
  the kernel drops a SIGKILL sent to it from inside the namespace, and its exit kills every process left in the
  namespace. So a command that kills its parent (`kill -KILL $PPID`) is ignored and the epilogue runs, a command's own
  `kill -KILL -1` spares the outer script, and even a skipped `kill -1` would leave nothing once pid 1 exits. The
  epilogue's `kill` runs with its stderr closed (`2>&-`), not sent to `/dev/null`: a command could replace `/dev/null`
  in a writable `/dev` with a FIFO, and opening it would block pid 1 in the epilogue. The script holds no `'`, `?`,
  `*` or backslash, so the floor's wildcard reads it literally (`${PIPESTATUS[0]}` in place of `$?`).
  `FloorV2.SandboxPrefix` writes it and the guard's shape check (m9) takes exactly these tokens after the environment
  part: a prefix ending in the old `-- /bin/bash -c`, or with any other script, refuses every shell call.
- **Measured (bwrap on the dev machine, the outer script as above):** without / with `--as-pid-1`:
  `(sleep &); kill -KILL $PPID; echo after` exit 137, epilogue skipped / ignored, exit 0, epilogue runs;
  `(sleep &); kill -KILL -1; echo x` exit 137 / outer script spared, exit 0; `exit 3`, `exec true`, `kill -KILL $$`
  3, 0, 137 either way. A tool shell's `$$ $PPID` reads `2 1` (was `3 2`): the command's bash is pid 2, its parent
  the outer script, pid 1. Nothing in the guard, the launcher or this spec relies on those values (the guard refuses
  `$$` in a command, `unsupported shell syntax: pid`; `$PPID` is allowed and now names the outer script).
- #331 kept `--die-with-parent` for the timeout or abort route of a shell call (the outer bwrap killed). #343 replaced
  it (below).

**As built (#343, `HX_P5_pid1_is_the_outer_script` red 2 in 5 full runs).**
- **The sender:** `--die-with-parent` arms `PR_SET_PDEATHSIG=SIGKILL` on the **outer** bwrap too, and the kernel
  sends it when the parent **thread** exits. The outer bwrap's parent is `opencode-pty` (bash execs bwrap), and
  `opencode-pty` spawns from a short-lived thread. Usually that thread is gone before bwrap arms the signal, and the
  signal is armed against another thread. A bwrap slowed by host load arms it first, so the thread's exit SIGKILLs the
  outer bwrap during the sandbox's setup. 2.4.2 then reports `Exit code: 137 (SIGKILL)` (`signal: SIGKILL`). The
  orphaned child (PPid the user's systemd) had no signal armed yet, so it still ran the command with nothing above it.
  Measured: bwrap with `--die-with-parent` started from a thread that exits 300 ms later: 137; the thread living, or
  without the flag: the command's status. The `echo $PPID` call under CPU load (2 × ncpu busy loops): 9 of 30 calls
  SIGKILLed, the sandbox's child seen reparented during setup in each failing call where it was caught.
- **The fix:** no `--die-with-parent`. The tail starts pid 1 through `/usr/bin/setpriv --pdeathsig KILL`, which arms
  pid 1's parent-death signal against the outer bwrap (one thread for its whole life) and execs the outer script, so
  pid 1 is still the outer script. The signal survives the `exec`. The outer bwrap has no parent-death signal and
  always reports pid 1's status. Measured: a SIGKILL to the outer bwrap 700 ms in leaves no `sleep` behind with
  setpriv (as with `--die-with-parent`); with neither, the `sleep` outlives it. Thread exit: the command's status.
  `V2WorkerChecks` and the guard's `checkBwrap` probe with the same `setpriv` start, so a machine without `setpriv` (or
  without `--pdeathsig`, util-linux 2.33) refuses (fail closed). The guard's shape check takes the new tail token by
  token and refuses the old one.
- **The residual setup window:** an outer bwrap killed before `setpriv` has armed the signal (during bwrap's own
  setup, or `setpriv`'s exec and loading) still leaves pid 1 unarmed, so it runs on, orphaned. The window existed
  before (`--die-with-parent` also left the sandbox child unarmed until bwrap armed it during its setup; read from bwrap, not measured) and is slightly longer now, by `setpriv`'s exec.
  Nothing in this design closes it: pid 1 cannot see its parent from inside the pid namespace.
- **When the server dies:** the server is the systemd user unit (`UnitText`, default `KillMode=control-group`). Its
  stop, including its main process's exit, kills every process of its cgroup, a sandbox's pid namespace included.
  `opencode-pty` dying alone, with the server still up, no longer kills the outer bwrap (the old link was armed against
  whichever `opencode-pty` thread the race left). The outer bwrap then lives until pid 1 exits, at the latest when the
  unit stops. Unverified: whether `opencode-pty` is a separate process that can die alone at all (its source was not
  read); if it is only threads of the server, this case does not arise.

**As built (floor pack: #335, #239, #236).**
- **#335, `BASH_ENV` and `ENV`:** a non-interactive bash sources the file `BASH_ENV` names (`ENV` in sh mode), and
  since #331 two run per call (pid 1's outer script, the inner `bash -c "$1"`). The operator, not the model, sets the
  server's environment, so this is hardening, not a model escape. `FloorV2.SandboxPrefix` now has
  `--unsetenv DBUS_SESSION_BUS_ADDRESS --unsetenv BASH_ENV --unsetenv ENV` before `--setenv HOME`, and the guard's
  `checkShape` takes the same tokens in the same place, token by token: a prefix without them (or in another order) is
  refused, so every shell call of a session with an older floor is refused (fail closed).
- **#239, the worktree tools: the floor cannot refuse them; the guard is the only refusal (a stated limit).**
  2.4.2 offers `opencode_worktree_remove` to the model under the production floor (`HX_P5_tool_names`,
  `HX-239-worktree-remove`). Measured with the guard unloaded (`HX-239-worktree-remove`), its permission request
  uses the key **`edit`**, and the resource is the worktree's path relative to the location (`lw-239-wt/lw-239`).
  That is the same action and resource shape as a file edit. So a profile that allows `edit` (`Edit`, `Write`,
  bypass) makes the floor allow the call: it removed a project worktree, untracked file included, with
  `force: true`. The floor cannot tell a worktree removal from an edit. A deny on `edit` for the worktree's path
  is not expressible either: a worktree may have any name at any depth, and the resource is just a path.
  - **`FloorV2.WorktreeActions` changes no decision.** It denies `worktree`, `worktree*`,
    `opencode_worktree_remove` and `opencode_worktree*`. 2.4.2 uses none of these names, and no allow names them,
    so the floor's first rule `{*, *, deny}` already denied them. They are kept only as a redundant belt.
  - **The only refusal is the guard's.** In `execute.before` it refuses a tool it does not know (`KNOWN_TOOLS`,
    `lean-worker-guard/index.ts`, `HX_P5_denied_call_hooks`), before any permission request.
  - **What keeps a worker off a server without the guard** is the launcher, not the server:
    - before the launch, `GET /api/plugin` for the server's default location must list the guard active
      (`Options` → `V2WorkerChecks.CheckPluginsAsync`);
    - after the worker session's create and before the client starts, the same check runs for the session's own
      location (`V2Client.RunAsync` → `V2WorkerChecks.CheckPluginsAtAsync`). A refusal runs no tool.
  - **Not covered (superseded where the security pack below says so):**
    - a guard that goes away during the run is seen only by the check after the run (m8), which makes the run not a
      success but stops no call — the #351 sweep below takes the mid-run half of this away;
    - a session that something other than the launcher creates on the server is not checked.
  - **Not found: a switch that keeps the tool from being offered.** 2.4.2 offers it with
    `OPENCODE_DISABLE_DEFAULT_PLUGINS=1` set (`V2Home.CodeLoadSwitches`; that switch concerns the npm default plugins).
    Two config routes are unmeasured candidates:
    - a `plugins` entry `-<id>` that removes a plugin by id (the loader, HX-M7-plugin-load). The built-in that
      provides the tool is not identified; `opencode.config.worktree` and `opencode.tools` are listed built-ins;
    - the config's `policies: [{action: "tool.use", resource, effect: "deny"}]` (`Config.InfoEncoded`).

    Either one would need a harness measurement against the production config writer and a V3 config check (today
    `PluginPins.ConfigKeys` and the pinned-folder rule for `plugins` refuse both) before it can be relied on. (Both
    are accepted by the 2026-12-07 #239/#351 ruling now: the security pack below, and V3's `policies`/`-<id>`
    paragraphs — measured for the config check; whether 2.4.2 itself evaluates them stays unmeasured until the pack's
    verify run.)
- **#236, a nested `.opencode/plugin`:** the boundary is #287's: under the server's project-config switches
  (`V2Home.ProjectConfigSwitches`, `OPENCODE_DISABLE_PROJECT_CONFIG`) no project plugin folder at any depth, hot or
  cold, shell-written or not, loads (`HX-287-nested-plugin`, asserted on every harness run, with a positive control),
  and lean-worker never creates a session whose location lies below the worktree. As the second belt the floor keeps
  v1's deny `*.opencode/plugin*` (`FloorV2.ProjectPluginDeny`, the same text as `OpencodeRuntime.ProjectPluginDeny`)
  raw and wrapped, after the profile's denies, in every floor (raw only without a shell). The guard checks each simple
  command of the model's in the wrapped form against the floor, so `mkdir -p sub/.opencode/plugins` is refused there,
  and 2.4.2 refuses the whole text. Like every shell deny it is a list, not a boundary (a path built at run time passes).
  Chosen over a refusal at session create for a folder below the worktree: it adds two rules and no new code path, it
  catches the write during the run (a create-time walk sees only what is there before the first tool call, and the
  session's location is always the worktree anyway, which `RefuseProjectPlugins` already checks with every folder up to
  its git root).

**As built (v2 floor and sandbox security pack, 2026-12-07: #238, #334, the #239/#351 ruling, #351, #234; vf5).** The
paragraphs above stand except where this pack says otherwise: #335's `--unsetenv` pairs are gone (superseded by the
cleared head, below), #239's "the guard is the only refusal" and its "not covered"/"not found" lists are superseded
by the ruling (as re-derived in vf5, below), the guard mid-run is caught by the sweep (#351), and the git allow-list
is replaced by the git-copy mode (#234, the Git section below).
- **#238, the cleared head:** the sandbox head starts through `/usr/bin/env -i` with the allow-list
  (`FloorV2.SandboxEnvironment`): `PATH=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin`,
  `SHELL=/bin/bash` (`UnitText.ServerShell`), `GIT_CONFIG_NOSYSTEM=1`, then `GIT_CONFIG_COUNT=7` and one
  `GIT_CONFIG_KEY_n`/`GIT_CONFIG_VALUE_n` pair per server git pin (`V2Home.ServerGitPins`, in order: the empty
  `core.fsmonitor` included), then `GIT_CONFIG_GLOBAL=<v2 home>/.gitconfig` (shown read-only in the sandbox). Nothing
  else of the server's environment — the provider API keys included — reaches bwrap, its pid 1 or a tool shell: a
  tool shell's `env` and `/proc/1/environ` show the allow-list alone, plus bwrap's `--setenv` section (`HOME`,
  `TMPDIR`, the XDG folders, and `GIT_DIR`/`GIT_WORK_TREE`/`GIT_OBJECT_DIRECTORY`/`GIT_ALTERNATE_OBJECT_DIRECTORIES`
  in git-copy mode, #234). The server git pins are set back explicitly, so worker git behaves as the server's does
  (the old "the tool shell keeps these pairs" trade of the pinned-pairs paragraph is kept by re-setting, not by
  passing on). The `--unsetenv` rows of the pre-#238 prefix (`XDG_RUNTIME_DIR DBUS_SESSION_BUS_ADDRESS`,
  `OPENCODE_PASSWORD OPENCODE_SERVER_PASSWORD`, `BASH_ENV ENV`, #335) are gone: the cleared head covers them, and the
  guard's shape check takes the new head token by token and refuses the old one (fail closed).
- **#334, the seccomp filter:** bwrap runs every tool shell under a seccomp-bpf filter (`--seccomp 35`,
  `FloorV2.SeccompFilter`). The file `<runDir>/sandbox/seccomp.bpf` holds the raw bytes of a classic-BPF program (an
  array of 8-byte `sock_filter` instructions, host endianness), as bwrap's `--seccomp` contract expects it: the
  canonical two-stage shape. The head loads `seccomp_data.arch` (offset 4) and returns `ERRNO(EPERM)` for
  anything that is neither `AUDIT_ARCH_X86_64` (`0xc000003e`) nor `AUDIT_ARCH_AARCH64` (`0xc00000b7`); then each
  stage loads the syscall number (`seccomp_data.nr`, offset 0) before it is compared — no comparison reads a value
  but the one its instruction loaded. The X64 stage denies every number at or above `0x40000000` (the x32 table),
  `ptrace` (101) and `process_vm_writev` (311); the Arm64 stage denies `ptrace` (117) and `process_vm_writev` (271,
  the asm-generic table); both return `ALLOW` for every other call of their architecture, and both jump forward to
  one shared `ERRNO(EPERM)` return. Fourteen instructions (offsets 0-13), every jump forward and in range, the
  program ending on a `ret` (bwrap's contract); the offsets are checked against the instruction table in
  `SeccompFilter`. The architecture check is what makes the numbers hold: on a kernel with IA32 emulation a
  tool shell could otherwise reach `ptrace` (nr 26 and 348) through `int 0x80`, which the number table does not cover;
  a syscall arriving that way carries another architecture and is denied first. A tool shell can therefore no longer
  attach to pid 1 or call its memory-writing syscalls, and the abort/timeout kill (pid 1's parent-death signal, #343)
  keeps working. The second route — writing pid 1's memory (`/proc/1/mem`) needs no ptrace syscall, and under Yama
  `ptrace_scope` 0 a same-uid descendant can open it — is closed at the launch: `V2WorkerChecks.PtraceScopeProblem`
  reads `/proc/sys/kernel/yama/ptrace_scope` and the launch refuses (exit 2) when it cannot be read (missing is a
  refusal, not an allow) or when it is below 1. A machine of neither architecture refuses the launch (exit 2).
  Fail closed on every seam: a filter that cannot be written refuses the launch (`WriteSeccompFilter`); the launch
  probe (`V2WorkerChecks.RunsSandbox`) runs a test sandbox with the filter installed, so a bwrap or host that cannot
  install it (`--seccomp` unsupported, seccomp unavailable) refuses the machine before any run; the prefix's tail
  opens the filter with a shell redirection (`35< <runDir>/sandbox/seccomp.bpf`), so a missing file fails the shell
  command; the guard's shape check takes the `--seccomp 35` flag and the redirection token by token.
- **#239, the ruling as re-derived in vf5 (vt2 measured the first belt inert): the floor refuses the removal route a
  model can reach.** The measured request of `opencode_worktree_remove` is `{edit, [<the worktree's path>]}` — the
  path relative to the location when the worktree sits at or under it, the absolute path otherwise
  (HX-239-worktree-remove); the rule engine decides by the last rule whose action and resource glob match, so such a
  request is the same shape as a file edit and no rule keyed on the action alone can tell them apart. The ruling's
  first belt — the floor's `{tool.use, <name>, deny}` rules (`FloorV2.WorktreeTools`, `FloorV2.PolicyAction`) and the
  matching config routes — is **measured inert**: vt2 (`GuardMeasureCases.HX_239_worktree_remove_floorAsync` (b),
  guard unloaded, the tool.use denies in the floor) watched the call evaluate `edit` to `allow` and remove the
  worktree; 2.4.2 never evaluates a session ruleset's `tool.use` entries against a tool call, and its own tool-offer
  filter hides a tool only when the action's rules carry no effect but `deny` (which would deny every edit). Those
  floor rules are removed, and the config widening they premised is reverted (V3, below). What the floor does
  instead (`FloorV2.AddFileDenies`): it denies, for every edit-like action, the **worktree base 2.4.2's tools create
  worktrees under** — the loader default `<data>/worktree/<project id>` under the v2 home's XDG data folder, the only
  base an accepted launch can have (V3 refuses a config `worktree.directory` key, and the project config is switched
  off). The tool removes only a worktree in 2.4.2's own saved inventory and evaluates its request before it removes,
  and a worktree outside the session's location is asked by its **absolute path**: so every worktree the model can
  create (`worktree_create` names a worktree, never a directory) is asked under the v2 home and refused by the
  scoped deny (the whole-v2-home deny behind it), and a directory in no inventory fails in the tool itself ("it is
  not a worktree of this project"). The guard's `execute.before` refusal of a tool it does not know stays as the
  second belt, and the launch checks of the floor pack (the guard listed active before and after the run) stand.
  **Stated limit (the case pins it):** a worktree the API created at an explicit directory — `POST /api/worktree`
  takes one, and the harness case creates its target that way — sits wherever its creator chose, and an in-location
  request for it is a plain `edit` on a path, which no rule can refuse without refusing file edits. Creating one
  needs the server password — the holder could as well create an unrestricted session — and no model tool names a
  directory, so the route is outside a worker's reach; the floor cannot refuse it, and the case keeps that limit
  measured.
- **#351, the sweep:** a lost guard no longer stops nothing mid-run. While the run client works, the launcher
  re-verifies every 30 s (`V2Client.SweepStep`) that the guard is still active for the session's location and that
  the answer is still for it, with the pinned set intact — one `GET /api/plugin?location[directory]=<the session's
  directory>` per tick (`V2WorkerChecks.SweepTickAsync`, the same check the create-time and post-run checks make). A
  definitive failure (a `LaunchException`: the guard no longer active, an answer for another location, a plugin
  outside the pinned set) is kept once as `V2Client.GuardLost`, the session is stopped like any other stop (N1), and
   the run is never a success — the same way the post-run check fails it (m8). A transport failure is not a verdict:
   it is logged and the next tick reads again; the post-run check still decides. What a transport failure is (round 2,
   so one bad tick does not error the run): a socket error (`HttpRequestException` or `IOException`), the exit-8
   refusal `V2Call` wraps every timeout, socket failure and refused password in (`LaunchRefusedException`,
   `LaunchRefused.ServerDown`), and a 5xx answer (an HTTP status of 500 or more, the server restarting under the run,
   as L3 reads it). A definitive refusal — any other `LaunchException`: the guard no longer active, an answer for
   another location, a plugin outside the pinned set, a 4xx — stops the run.
   Stated limit: the sweep widens the mid-run window to one tick (30 s); the check itself is the P2 check, so its
   own stated limits (a session created by something other than the launcher) stand. The ride-out itself is bounded
   (round 3, `V2Client.MaxBlindTicks` = 4): after four consecutive ticks with no answer — about two minutes of
   `SweepStep` — the launcher stops the run with the same verdict, for a server that cannot be read that long cannot
   vouch for the guard; a shorter outage (the server restarting under the run) still rides out to the next tick, and
   the post-run check decides either way.
- **#234, the git-copy mode:** a git-writing profile can commit again (the old allow-list `Limit` is closed by the
  ruling). The Git section below is rewritten for it: the allow-list binds are gone, worker git writes a private
  `GIT_DIR` copy under the run dir, and the launcher imports the copy into the real git dir after the run with the
  pinned config (`GitImport`). The real git dir stays read-only to the sandbox in every mode.

**Git.** The real git dir and the common dir stay read-only to the sandbox in every mode. For a git-writing profile —
a bypass profile or one that allows a git command other than `diff`, `status`, `log`, `show`, `blame`, `rev-parse`,
`ls-files` and `grep` (`FloorV2.GitWritable`) — the launcher makes a private copy of the state git needs to write,
under the run dir (`<runDir>/sandbox/git`, mode 700; `FloorV2.CreateGitCopy`, #234), before the worker runs. Copied,
every source a regular file or a folder, never a link and never through one (anything else, or a copy that cannot be
made, refuses the launch): `HEAD`, the real `index` (so a commit commits the staged tree, not an empty one),
`packed-refs`, and every regular file under both the git dir's and the common dir's `refs/` (so the branch and its
parents resolve); the copy's folders are made by the launcher, so the parent folders a `*.lock` rename needs exist
and `git add`, `git commit` and a ref update work in the sandbox (the old allow-list `Limit` is closed by the
2026-12-07 ruling). Never copied: `config`, `config.worktree`, `hooks`, `info`, `objects`, `commondir`, `gitdir`,
`worktrees/`, `modules/`. No real git dir (an absent or empty `.git`, or a `HEAD` that names no plain branch, whose
commits the launcher could not land) makes no copy and sets none of the git-write environment: the sandbox sees
`.git` read-only as always. When the copy exists, the prefix sets, after the XDG pairs (where the guard's shape
check takes them): `GIT_DIR=<runDir>/sandbox/git`, `GIT_WORK_TREE=<worktree>`,
`GIT_OBJECT_DIRECTORY=<runDir>/sandbox/git/objects` and
`GIT_ALTERNATE_OBJECT_DIRECTORIES=<common>/objects` — worker git writes the copy and reads the real objects (and
only them) through the alternates; the unit clears both object variables for the server, and the prefix sets them
here on purpose.

**The import (#234, `GitImport`).** The plan is resolved at launch, before the worker runs: the copy made, the git
dirs git itself resolves for the pin (`GitMetadata.ResolveAsync`; a repository whose git dirs cannot be resolved
refuses — the copy could not be imported), the branch `HEAD` names and the branch's launch-time sha (unborn: the
empty string). After the run, between the git-metadata pass and the changed-files pass, and only when the metadata
watch found no tampering (an untrusted repository takes nothing), the launcher imports the copy:
- the copy's `refs/heads/<branch>` (its loose file, else its line in the copy's `packed-refs`) absent, or still at
  the launch-time sha, imports nothing (a worker that committed nothing; neither is a note);
- the sha must be 40 lowercase hex digits, must resolve to a commit with the copy's objects beside the real ones
  (pinned git, the two object variables set for the read), and its tree (`ls-tree -r`) must hold no gitlink (mode
  `160000`): a staged gitlink is the nested-repository route (N2), so a commit carrying one is refused and nothing
  is imported;
- the copy's objects are accepted through a staging folder (round 3: `<runDir>/sandbox/git-import`, made by the
  launcher and deleted after the import, every rejected or superseded staged file with it — nothing reaches the real
  store before it is accepted). Every entry under `objects/` is examined and copied there first (the loose folders
  `<2 hex>/` included, round 2; before it, only `objects/` and `objects/pack` themselves were listed, so a normal
  commit's loose objects were never imported at all), then verified, then moved into the real common dir: a loose
  object `<2 hex>/<38 hex>` is inflated (git's zlib wrap) and accepted only when the SHA-1 of its
  `<type> <size>\0<content>` is its name — git's own rule for a loose object, so a renamed or edited one refuses; a
  pack `pack-<40 hex>.pack` is accepted only by git, `git index-pack --strict --fsck-objects` over the staged copy
  (pinned env per `Git.Pin`: the safe options, global and system config off, `GIT_CONFIG_NOSYSTEM`) run in a
  launcher-made temp git dir under the staging folder with the real objects dir as its alternate, so fsck resolves
  cross-pack links and nothing of the real store is written; on success the pack's name must be the checksum git
  just verified, the `.idx` git wrote beside it is taken instead of the worker's own, and the pack and that `.idx`
  move into the real store; a `.rev` is accepted only beside its own accepted pack and only when its trailing
  checksum is the SHA-1 of its content and the pack checksum it carries is that pack's; `.mtimes`, `.promisor` and
  `.bitmap` and any other entry — a subfolder included — refuse the import, and an `.idx` whose pack is not in the
  copy refuses (an `.idx` alone can map any object name to any content); each file a regular file (never a link) of
  exactly that name; a destination that already exists is kept (objects are content-addressed); a pack git refuses
  (corrupt, a broken link, a thin pack's unresolved deltas, fsck anomalies) refuses the import;
- the real branch must still be at its launch-time sha (a branch that moved during the run refuses: the worker's
  commit would drop someone else's), and then the launcher lands the commit with
  `git update-ref refs/heads/<branch> <sha> <launch sha>`, pinned (`Git.Pin`: the git dir, the work tree and the
  common dir resolved before the worker; the safe options — no hooks, no fsmonitor, no submodule recursion; the
  global and system config off), so the reflog it writes runs nothing and reads nothing of the worker's.

The copy's `index` is deliberately never imported: a crafted index could stage a gitlink the launch-time submodule
refusal cannot vouch for; the commit's tree is checked instead, which the import reads before it lands anything.
Every refusal is a note and fails the run (round 2): the launcher turns the import's why into the error the
session's end would have given it — the run is never a success when the worker's commit did not land, because the
worker's report may name it. The import never throws, and it never touches the real config,
hooks, `HEAD`, index or any other ref of the real git dir, which stays read-only to the sandbox the whole time.
After the run the launcher still looks for a symlink under the folders git writes loose objects and reflogs into
(`logs/` of the git dir, `logs/` and `objects/` of the common dir; `WriteScope.GitSymlinks`): the sandbox can no
longer write them (the copy took the writes), so a link there predates the run or was planted another way — each one
found is an `error:` note and a `git-tamper: git-symlink: …` finding, so the git-status pass is skipped.

This masking of the real git dir keeps a tool shell from planting a config, hook or `commondir` in the worktree's
own git dir or common dir, and from creating or replacing the worktree's top-level `.git`. An absent
`<worktree>/.git` is masked with an empty read-only folder, so no tool shell can create one (git skips an empty
`.git` folder and looks further up). bwrap makes each mount point a mask needs inside the read-write worktree on the
host and leaves it there as an empty folder after the call (`<worktree>/.git`, `<worktree>/.opencode`, an absent
protected folder under a writable bind). An empty `<worktree>/.git` folder (no entry at all; `lstat` a folder, not a
link) therefore counts as absent, in `FloorV2.AddGitBinds` and in the guard's rebuild alike, and is masked the same
way; masking an empty folder with an empty read-only tmpfs hides nothing. Without this rule the guard saw a folder
from the second shell call on, expected `--ro-bind` and refused every tool of the session. A `.git` with any entry
or a link keeps the rules above. A `.git` folder that cannot be listed is not masked as absent either: its git dir
cannot be examined (`cannot examine <worktree>/.git/commondir: statx failed (errno 13)`), so the launch is refused
(fail closed). This masking does **not** cover a `.git` deeper in the worktree: a tool
shell can write `sub/.git` (made by `git init sub`, or written by hand: a folder with a `HEAD`, a ref and a config of
its own with `core.fsmonitor=<command>`, or a submodule's `gitdir:` file repointed at a folder it made) and
`sub/.gitattributes`. git recurses into `sub` when the index or `HEAD` it reads holds a gitlink there, and **any git
that runs `add` over the worktree makes that gitlink itself**: `add .` stages a nested repository as an embedded one
(a gitlink), and the next `status` or `diff` of that index runs `status` inside `sub`, which reads `sub/.git/config`
and runs its fsmonitor command. So the route is not only the worktree's own repository (which the submodule refusal
sees) but every server-side git that runs `add` over the worktree, such as the server's snapshot repository
(`git --git-dir <snapshot> --work-tree <worktree> add .`, as 1.x did), whose gitlinks no launcher check can see. It is
closed by:
- **snapshots off:** V3 requires `"snapshots": false` in the v2 home's `opencode.json` (2.4.2's key; Config.InfoEncoded
  of the pinned `openapi.json`), exactly like `formatter` and `lsp`: any other value, or the key absent, refuses, and
  `opencode2 install` writes it. With snapshots off, 2.4.2 runs no git in `location.directory` during a run (harness
  measurement `HX-P3-snapshot-off`, below);
- **the server's git pinned:** the unit (S1) sets `GIT_CONFIG_COUNT` and `GIT_CONFIG_KEY_n`/`GIT_CONFIG_VALUE_n` for
  `submodule.recurse=false`, `diff.ignoreSubmodules=all`, `status.submoduleSummary=false`, `core.fsmonitor=` (empty:
  git's false), `core.hooksPath=/dev/null`, `protocol.file.allow=never` and `core.untrackedCache=false`
  (`V2Home.ServerGitPins`). Environment pairs outrank every config file, a repository's own included, so any git the
  server still runs (the vcs member's branch and status reads) neither recurses into a nested repository nor runs a
  fsmonitor command or a hook from the worktree's or a nested repository's config (harness measurement
  `HX-P3-server-git-pinned`, below). The tool shell holds these pairs by re-setting (#238): bwrap passes no server
  environment on (the head starts from `env -i`), and the allow-list sets the same pairs back explicitly
  (`FloorV2.SandboxEnvironment`), so worker git in the sandbox behaves as the server's does (no
  recursion, no fsmonitor; a repository's own hooks do not run for a worker commit either). A worker that unsets them
  changes only its own sandboxed git;
- **the launcher's git pinned:** every git call of the launcher carries `-c submodule.recurse=false`, and every
  `status` and `diff` `--ignore-submodules=all` (`Git.NoRecursion`; a diff of two commits, which reads no work tree,
  may name `--ignore-submodules=none` to see a gitlink change); the real `index` and `HEAD` stay read-only in the
  sandbox (the git-copy mode writes the copy's own, #234, and the import checks the landed commit's tree for
  gitlinks);
- **the launch-time submodule check, kept:** a v2 launch refuses (exit 2) a repository with submodules: a
  `.gitmodules` entry at its top level, or a gitlink in its index or in `HEAD`'s tree
  (`V2WorkerChecks.RefuseSubmodulesAsync`, run for the launch directory and the repository root, and again for the
  session's directory before the create).

Measurements this rests on (the test run settles them; until then each closure above fails closed on its own):
`HX-P3-snapshot-off`: a 2.4.2 server whose config holds `"snapshots": false` runs a session with a shell and an edit
call in a worktree that holds a planted `sub/.git` with `core.fsmonitor=<a marker command>`; no git process runs with
`location.directory` (or a folder under it) as its work tree during the run, and the marker never appears.
`HX-P3-server-git-pinned`: under the unit's environment (the pins set), a git status the server runs in that worktree
(the vcs member) does not run the planted `core.fsmonitor` of `sub/.git` nor the worktree's own `core.fsmonitor`.

**Search tool config.** The tool shell inherits the server's environment, and a piece of the same command could set
more; rg reads options from the file `RIPGREP_CONFIG_PATH` names (a `--pre` there would run a program the guard's
allow-list never saw). So every `rg` runs with `--no-config` as its first option, which the guard requires and the
floor's rg rules carry (P1, P2; auto-review 6): rg reads no config file whatever the environment holds. A command
naming `RIPGREP_CONFIG_PATH` as a variable in any piece is refused as the second belt. find reads no options from the
environment; GNU grep has ignored `GREP_OPTIONS` since 3.6 (an older grep is a stated limit).

The server-side file tools are not in the sandbox: the floor (P1), the guard's real-path check and its one-call-at-a-
time lock (P2) hold them. **Formatters and LSP servers** that the server starts on files a worker wrote (outside the
sandbox, as the server: a project's `node_modules/.bin/prettier`, its `tsserver.js`) are off: V3 requires
`"formatter": false` and `"lsp": false`; the server's **snapshot git** is off as well (`"snapshots": false`, see Git
above). The server's **automations** are off too (`"automations": false`, the fourth V3 off key, #466): without it
the at/every/cron and MCP-event routes (a recurring `shell` action among them) run unsandboxed on a timer, outside
the run, wake and verdict machinery.

**Stated limits** of the sandbox: the network is not unshared (workers fetch packages), so abstract unix sockets and
the server's loopback port stay reachable (the port asks for the password, which no tool shell can read); a unix
socket on disk outside `/run/user/<uid>` and the masked list above stays connectable from the read-only root (a
connect needs no write); the host's read-only files stay readable (the root is bound read-only, not hidden), so a
secret outside the v2 home and the password file's folder that the user's files hold is readable by a tool shell, as
it is to v1 workers; bwrap passes the file descriptors the tool shell inherits from `opencode-pty` on to the sandbox
(the test run lists `/proc/self/fd` from a tool shell); a fresh per-run `HOME` means tools start without the user's
caches and logins; the sandbox stands only while the guard is loaded: every launch checks `GET /api/plugin` for the
server's default location and, after the create, for the session's own, during the run every 30 s (#351, P2), and
again after the run; a guard that fails mid-run is caught by the sweep within a tick (the run is stopped, an
`error`), and until then leaves every shell call an ask (the floor holds no shell allow), which the run client
rejects, so the run loses its shell rather than its sandbox. Each requirement of plan section 9 has a harness case:
the run client's environ, ptrace and `pidfd_getfd` of the server, the user bus, a cgroup write, a v2 home write and
the password file read.

## 9. Launcher client (L)

- **L1** The launcher creates the session (I4) and confirms it with `GET /api/session/<id>` before it starts
  `opencode run --server <url> -s <id> --format json` to deliver the task (`-s` creates a session when the id does
  not exist, so an unconfirmed id is never passed), and reads tokens, steps, rejections and the end state from `GET /api/event` and
  `GET /api/session/<id>`. (D18) `HX-L1-client`. As built (P3-04): the create body carries, besides `{id, metadata,
  location}`, the worker's `agent` (`build`) and `model` (`{id, providerID, variant?}`), by id only (A1/A8), so the
  client gets no `--agent` or `-m`; it carries the floor as `permissions` (P1, `Opencode2Runtime.PermissionFloor`),
  which the confirm checks. The session id is known before the create (it derives from the
  run, I4), and the create must return exactly it. Once confirmed, the run's system notes (project notes and the
  task's system file, what v1 puts into its config's `instructions`) go in as the session's instruction entry
  `lean-worker` (`PUT /api/experimental/session/<id>/instructions/entries/lean-worker`, A1/G1); nothing goes through
  the client's `OPENCODE_CONFIG_CONTENT`, which `--server` ignores. The id is noted in the summary and recorded as
  `session_id` in `status.json`. The client is `<v2 home>/bin/opencode run --server <url> -s <id> --format json` with
  the task on stdin as v1 delivers it, in the run's worktree (else its workspace). Its environment is
  `V2Home.Environment()` plus `PATH` and `LANG` from the launcher's, plus `OPENCODE_PASSWORD` set to the server's
  password, plus `PWD`, the client's working directory (`WorkerProcess.StartInfo`, which also removes `OLDPWD`),
  and nothing else: every other variable of the launcher is removed, so none of `V2Home.ClearedVariables`,
  no config content, and neither password variable (`OPENCODE_SERVER_PASSWORD`, `OPENCODE_PASSWORD`) as the
  launcher's own environment holds it (one that would reach the client from there is a launcher error). Measured
  (`HX-L1-client`): 2.4.2's `run --server` does not read `service.json`; with no password variable it exits 1
  ("requires a password; set OPENCODE_PASSWORD"). So, by operator decision #232, the client gets exactly
  `OPENCODE_PASSWORD`, its value taken from the verified connection (`V2Connection`, read from `runtime.json`'s
  `passwordFile`, S2), never from the launcher's environment; it never gets `OPENCODE_SERVER_PASSWORD`. The seam is
  `Opencode2Runtime.ClientEnvironment(home, server, environment)`, which takes the launcher's environment as a
  parameter so the harness observes what the client gets. Only the v2 run client gets the password: no gate, hook or
  v1 worker does, and it is never in the argv, `command.txt`, `run.log`, `stderr.txt.launcher`, `status.json`,
  `summary.json`, a note or an error message (`Prepared.Env` is never logged or shown). Tool shells cannot read
  `/proc/*/environ`, including `/proc/*/task/*/environ` (so not the client's password): the tool-shell sandbox gives
  them a pid namespace and a `/proc` of their own (section 8a), not Yama, as `ptrace_scope` does not restrict a
  same-uid READ-mode access such as this one. The follower
  subscribes to `GET /api/event` before the client starts, so no event of the run is missed; the end of the run is
  the session's end (`session.execution.succeeded`, `failed` or `interrupted` of the root session, or its `outcome` on
  a re-read), never the client's exit: a client that exits while its session runs (busy without idle, or active) does
  not end the run, and the run follows the session on. A client that exits while the session is not running (it never
  started: no password, a bad argument, a crash on start) is raced against the session's end: the session is
  interrupted once (a prompt in flight) and read again, and if it is still neither busy nor active the run ends
  `crashed` with the note `the run client exited with code <n> and the session is not running`. A session that has
  ended is left to the follower, which reports its end.
- **L2** Stdout of `run` is kept as `run.log`; no verdict, usage or status is taken from it alone (it is never
  metered). An unknown event type the launcher depends on is an error, not a skipped line. (D18) `HX-H3-contract`,
  `HX-L2-unknown-event`. As built: one `GET /api/event` reader per run, filtered to the run's session and its child
  sessions (a `session.created` or `session.forked` whose `parentID` is followed adds the child; at most 500
  sessions, more is a metering failure). It feeds the meter from every
  `session.step.ended` (priced per step, counted once by its `assistantMessageID`), the fill gauge from the root
  session's steps only (a child has a context of its own), the outcome from the root's `session.text.ended`, the last
  step's `finish` and output and `session.tool.failed` with `permission.rejected`, and the live status from
  `session.tool.*`, `session.step.failed` and `session.retry.scheduled`. Every event is read through the verified
  connection (the same exit-8 mapping as every call: a refused password, a listener check that fails, no answer in
  time, a transport error), each line and each event's data at most 4 MiB (a line is read through a fixed buffer and
  fails as soon as 4 MiB of it arrived without its end), and parsed strictly (no duplicate key; an object with a
  string `type`). The type is checked before the shape. A metering failure is: a `session.*` or `permission.*` type
  outside 2.4.2's known set on a followed session or without a readable `data.sessionID`; a known type of these
  families without `data.sessionID`; on a followed session, a known type missing a field 2.4.2 requires and the
  follower depends on (`session.step.started` without `assistantMessageID` or `model.id`, `session.step.ended`
  without `assistantMessageID` or `tokens` with `input`, `output`, `reasoning`, `cache.read` and `cache.write` as
  non-negative numbers, `session.text.ended` without `assistantMessageID` or `text`, `session.tool.input.started`
  without `id` or `name`, `session.tool.success`/`failed` without `id`, `session.forked` without `parentID`); a
  re-read finished step without such tokens (never priced at $0); an event that is not such JSON, or a re-read that
  does not parse; and any exception that ends the follower other than the run's own end (as v1's pump stops the
  worker in its `finally`). A metering failure stops the run (W5's stop) and it ends `error`, with the reason in its
  notes; a wrap-up never turns that `error` into `wrapped-up`. Tool names, call ids and model ids from the server are
  escaped before they reach notes, `status.json` or the summary.
- **L3** If the `run` client or the event stream drops while the session lives, the launcher follows the session
  to its end: it re-reads `GET /api/session/<id>` and `GET /api/session/<id>/message` for what it missed, then
  `GET /api/event` (live events only). Measured on 2.4.2 (#181): a `kill -9` of the client leaves the session
  running to `succeeded`; `GET /api/experimental/session/<id>/log?after=0` returns only a `log.synced` line and
  `follow=true` sends nothing live, so the log route is not a replay source on this version. (D18; lab L10)
  `HX-L3-client-dies`. As built: after a drop the launcher reads the server's identity (S6: the listener check's
  holder of the `/api/info` connection and its start time from `/proc/<pid>/stat`; another process is a restart),
  opens `GET /api/event` again first and only then re-reads, so nothing falls between the re-read and the live
  events. A 5xx or a 429 during this (on `/api/info`, `/api/event`, the session or its messages; a 5xx while the
  service restarts) is a drop too, retried every second; any other non-200 answer (a 4xx) is a metering failure,
  as is an answer of the wrong shape (L2). A session that cannot be followed again within 2 min of the drop ends the
  run `crashed`, and the session is then stopped (W5: interrupt and confirm). While the
  stream is silent, every 30 s the launcher reads the server's identity again: a server that does not answer, or is
  another process (S6: another pid or start time, or a start time that cannot be read), ends the subscription as a
  drop. A drop with the same server process is only a drop: the re-read catches up and the run is not marked
  resumed. On a 2.4.2 server only the instruction entry's `PUT` may answer
  204; a 204 to any other call (a get of the session) is an error, never "not found". The re-read covers the root session
  and every child session at any depth (`GET /api/session?parentID=<id>`, every page, so a child created during the
  drop is found and followed from then on; at most 500 sessions, more is a metering failure), every message page of
  each (`order=asc`, 200 per page, at most 100 pages). A finished assistant message is a step, counted once by its
  id: a step seen live and again on the re-read, or a step a child finished during the drop, counts once. The text of
  the root's newest finished message on the re-read replaces what the stream gave for the report (a final text whose
  `session.text.ended` fell into the drop is not lost). A session that ended meanwhile ends the run; a session that
  no longer exists ends it `crashed`.
- **L4** Interrupt is `POST /api/session/<id>/interrupt`; `{interrupted: false}` means nothing was running. The
  launcher then waits for `session.execution.interrupted` (or `outcome: interrupted` on the session). (D18)
  `HX-W5-timeout-interrupt`. As built: one stop for the budget cap, the no-usage rule, a metering failure and the
  timeout alike (W5); `{interrupted: false}`, or an interrupt that fails, goes straight to the wait. Every step of the
  stop (interrupt, SIGTERM, SIGKILL) is appended to `stderr.txt.launcher` in the run dir, with the follower's own steps
  (stream drops, reconnects, restarts).
- **L5** The measured model and revert surface of a session on 2.4.2 (2026-12-20, #490; each operationId measured on
  the 2.4.2 server, the OpenAPI of the version), session-scoped like every session call (the project header of the
  client). `POST /api/session/<id>/model`, `session.switchModel`, body `{model: Model.Ref}` (required; `Model.Ref` =
  `{id (required), providerID (required), variant?}`, `additionalProperties: false`), answers 204 and "change[s] the
  model the session uses from its next model call on" (errors 400, 401, 404) — measured on 2.4.2 (live 204), used by
  the launcher as of #490: the create bodies carry `model` (I4, R7) and the orchestrator start switches the session
  once more after the create (I2). The revert routes are measured on 2.4.2 and NOT used by the launcher — the seam
  the revert issue (#491) builds on: `POST /api/session/<id>/revert/stage`, `session.revert.stage`, body
  `{messageID (required), files?: bool|null}` (`additionalProperties: false`), answers 200 `{data: Session.Revert}`
  ("stage or move a reversible session boundary and optionally apply its file changes") with 409 `SessionBusyError`
  among its errors — measured on 2.4.2; `POST /api/session/<id>/revert/commit`, `session.revert.commit`, answers 204
  (409 on busy) — measured on 2.4.2; `DELETE /api/session/<id>/revert`, `session.revert.clear`, answers 204 and
  clears a staged revert — measured on 2.4.2.
- **L6** Every session-scoped read and write carries the project context: the `x-opencode-project` header with the
  project id learned from the answers that name one (the create answer's `projectID`, the session lists' rows).
  A by-id read without it answers a scaffold row on 2.4.2 (null metadata, null location, no permissions; measured
  live 2026-12-20; the #491 probe did NOT re-test the un-headered lookup — its report says so — it carried the
  header on every session-scoped call instead). The launcher does this for every call made on the learned project
  map (#490: the map crosses client instances and the raw path scopes by the path's session); the bare by-id
  lookup of an id the map has never learned stays unscoped (71de1fc's own follow-up note) — so a client that
  starts from a bare id (the succession verb among them, R9's revert triple included) must learn the project from
  a list or create answer before its first by-id call. (2026-12-20, #490/#491) `unit` (Opencode2ProjectScopeTests;
  the probe carried the header on every session-scoped call)

## 10. Versions (V)

- **V1** `skills/lean-worker/launcher/opencode-versions.json` (section 13) lists the accepted opencode 2
  versions. The launcher compares the server's version (S3) with it before every v2 launch and refuses any other
  (exit 9). The list starts empty: no v2 launch is possible before the first battery pull request. (D16)
  `unit`, `HX-V1-version-refused`
- **V2** A version is added only by a pull request that carries a green battery run on that version (the nightly's
  log link in the entry). (D16, D19) `doc` (review)
- **V3** The v2 home's global config (`<v2 home>/.config/opencode/opencode.json`; `update` is read only from the
  global config, never from a project) has `"update": "disable"`, and the unit and every v2 client set
  `OPENCODE_DISABLE_AUTOUPDATE=true`. Before every v2 launch, after S4 and V1 (it needs the server's version) and
  before any side effect, the launcher reads that file strictly (a missing file, a duplicate key at any level, a
  comment or a trailing comma refuses) and refuses (exit 2) unless `update` is the string `"disable"` and each of
  `plugin` and `plugins` (2.4.2 reads both) is absent or an array of strings, every entry a local plugin folder given
  exactly as `<v2 home>/plugins/<name>` (`name` not `package.json` or `node_modules`), with no symlink on its path,
  holding a `package.json` whose `main` names a regular file inside the folder (2.4.2 drops an entry that names a
  file, with `configured plugin path must be a directory`, `HX-M7-plugin-load`), and whose folder hash equals the
  `plugins[<name>]` of the server's version's entry in `opencode-versions.json`. No npm plugin is allowed in the v2
  home: an npm entry (`name@1.2.3`, a range, `@latest`, a tag, url, git or `file:` specifier, a bare name) refuses,
  as opencode would install it with `bun install` into a `node_modules` nothing hashes (and the plugin updater runs
  every 24 h). An object-form entry refuses. A plugin folder is self-contained: it imports nothing but its own files
   and `node:` modules, since a bare import would resolve outside the hashed folder. `opencode.json` holds only the
   top-level keys `$schema`, `update`, `plugin`, `plugins`, `provider`, `formatter`, `lsp`, `snapshots`,
   `automations` and
   `compaction` (`opencode2 install` writes `update`, `plugins`, `formatter`, `lsp`, `snapshots` and `automations`; the operator may
   add `provider`); any other key refuses, as
   several run programs or install unpinned packages (`mcp`, `experimental.hook`). **`policies` refuses like any
   other key** (#239, re-derived in vf5): the deny-only form was accepted by the 2026-12-07 ruling as a
   configuration that keeps 2.4.2's worktree tools away without the guard, and vt2 measured the premise false —
   2.4.2 never evaluates a ruleset's (or the config's) `tool.use` entries against a tool call, so a `policies` deny
   refuses nothing; the floor's own scoped edit deny (FloorV2.AddFileDenies, the #239 paragraph above) refuses the
   removal route regardless of user config, so no configuration is needed and none is accepted for it (fail
   closed). Likewise a `plugin`/`plugins` entry `-<id>` (a plugin removal by id, the loader's `HX-M7-plugin-load`
   form) refuses: the same measured premise stood behind its acceptance, and removing a plugin by id is a
   configuration nothing needs — every entry must name a pinned, hashed folder. **`formatter`, `lsp`, `snapshots` and
   `automations` must each be present and exactly `false`** (any other value, an object included, or the key absent
  refuses): with their defaults the server runs its built-in formatters and LSP servers on the files a worker wrote,
  outside the tool-shell sandbox, as the server (v1: an edit runs `bun x prettier` from the project's
  `node_modules/.bin`, the TypeScript LSP loads the project's `tsserver.js`), and its snapshot git runs `add` over the
  worktree, which turns a nested `.git` the worker planted into a gitlink and recurses into it (section 8a, Git).
  2.4.2's key is `snapshots` (1.x's `snapshot` is not a key of 2.4.2's config and would switch nothing off). The test
  run measures that editing a `.ts`, `.py`, `.go` and `.rs` file starts no process outside the sandbox, and
  `HX-P3-snapshot-off` that no git runs in `location.directory` during a run. **`automations` is the fourth off key**
   (#466): with it unset 2.4.2 enables its automations — at/every/cron and MCP-event actions, prompt, code and `shell`
   among them, creatable through `POST /api/experimental/automation` — which the server process executes on a timer,
   unsandboxed and outside the run, wake and verdict machinery; a root orchestrator session is deliberately unguarded
   (no parentID, role=orchestrator, #277), so the model could create a recurring shell automation itself. The refusal
   names the key and the fix (`opencode2 install` rewrites the config): a v2 home without the key runs automations
   default-on, and that home IS the defect — the check is the gate before every start. 2.4.2's own openapi names the
   switch (the automation routes: "Set automations to false in the directory's config to disable access"; the config
   schema holds `automations` as a boolean), and `HX-A-automations-off` measures both postures: with the key the same
   create is refused (403 "Automations are disabled"), without it the automation creates (and is deleted).
  **`provider`** (P3-04; plan G1: provider blocks live in the v2 home's global config,
  since a v2 client's config content is ignored) is for providers bundled in the binary only, and is checked
  strictly; anything not allowed here refuses (exit 2) with its path:
  - `provider` is an object; each entry's id matches `[A-Za-z0-9._-]{1,64}` and the entry is an object holding only
    `name`, `options` and `models`; `npm` refuses (no SDK is installed at run time);
  - `options` holds only `baseURL`, `apiKey` and `headers`. `baseURL` is an absolute `https://` URL, or `http://` to a
     loopback host, with no user info (`https://user:pass@host` refuses), and names a host pinned for that provider id
     (#231, `ProviderOrigins`): the pin is on the host, so port and path are free. `http://` passes only to a loopback
     host, for every provider (the operator's local proxy or a test stub; the key never leaves the machine). Every
     remote origin must be `https://` and on the provider's list in `provider-origins.json`: the shipped file next to
     the launcher holds each known provider's own API origin, and the operator's file in the lean-worker config
     directory replaces a provider's list wholesale (the exact list is the operator's: add its proxy or regional
     origins there; entries are `https://` URLs without user info, and a provider with no entry anywhere may reach no
     remote host at all). A missing, unreadable or malformed `provider-origins.json` refuses every `baseURL` (fail
     closed), and the check runs only where a `baseURL` stands, so a config without one never needs the surface. A
     `baseURL` outside the list refuses (exit 2) naming the provider and the origin. `apiKey`, when present, is exactly
    `{env:<ID>_API_KEY}`, where `<ID>` is that entry's own provider id upper-cased with `-` turned into `_`
    (`provider.zai`: `{env:ZAI_API_KEY}`; `provider.zai-coding-plan`: `{env:ZAI_CODING_PLAN_API_KEY}`; an id whose
    name would not match `^[A-Z][A-Z0-9_]*_API_KEY$`, one with a `.` for example, can hold no `apiKey`). No literal
    key is on disk; the whole string must match, a trailing newline included. Binding the name to the provider keeps
    one provider's key (say `ANTHROPIC_API_KEY`, in the server's environment for another use) from being sent to the
    `baseURL` of a made-up provider. The name is never one of the server's password variables
    (`OPENCODE_SERVER_PASSWORD`, `OPENCODE_PASSWORD`) nor any `OPENCODE_*` name, even where the rule would let it
    through (a provider id `opencode`), so a config cannot send the server's password to a provider as its bearer
    key. `headers` is an object of plain strings. Stated limit (the ids, not the origins: #231 pinned the origins):
    ids that differ only in case or `-`/`_` still map to one key variable; each of their `baseURL`s is pinned on its
    own, so such a duplicate can only reach the loopback hosts unless the operator pinned it, but the surface cannot
    tell the two ids apart; refusing two ids that map to one variable is the operator's decision;
  - `models.<m>` holds only `name`, `limit`, `headers` (plain strings: the zai affinity headers v1 sets) and
    `options`. `limit` holds only `context`, `input` and `output`, each a non-negative integer. A model's `options` is
    an object that may not hold `baseURL`, `apiKey`, `headers` or `npm` (they would bypass the checks above), and
    every string in it, at any depth, is plain;
  - a **plain string** is a JSON string without `{env:` and `{file:`. opencode substitutes both in the config's raw
    text, keys included, so a header name, a model id, a key inside a model's `options`, a name or a value could carry
    a variable or a file's content to any `https://` host. The rule is therefore on the whole file, not only the
    provider values: `{env:` and `{file:` (either case) refuse anywhere in `opencode.json`, in its raw text and in
    every key and string of the parsed document (so an escaped form such as `{env:` is caught too), except as
    the whole value of a provider's `options.apiKey` in the exact form above, which in the raw text must stand as the
    plain JSON string `"{env:<ID>_API_KEY}"`. `{file:` is allowed nowhere.
  
  `opencode2 install` writes no provider block; the operator adds one to `<v2 home>/.config/opencode/opencode.json`
  by hand (the file stays 0600), for example `"provider": {"zai": {"options": {"apiKey": "{env:ZAI_API_KEY}"}}}`; the key
  itself has to be in the server's environment (the unit's), never in the file. `opencode2 check` and every v2
  launch then read it with the rules above. opencode also reads other files of its config folders, among them any `.ts`/`.js` under
  `plugin/` or `plugins/` with no config entry (`HX-M7-plugin-load`, A2), other config files (`opencode.jsonc`,
  `config.json`) and `agent/`, `command/`, `mode/` and `tool/` folders, so the folder is closed to an allow-list
  rather than checked for known dangers: `<v2 home>/.config/opencode/` may hold only `opencode.json` and
  `service.json`; any other entry, of any type, refuses with its name (`package.json`, `bun.lock`, `node_modules/` and
  `.gitignore` included: opencode runs `bun install` in a config folder with a `package.json`, whose lifecycle
  scripts run and whose lockfile can point anywhere). `<v2 home>/.opencode` (a second global config folder, the
  server's `HOME` being the v2 home) must be absent or an empty folder; install creates nothing in it. The server
  runs in the v2 home, so opencode reads it as a project and the binary's runtime may read its own files there
  (`bunfig.toml` can preload code, `.env` can set variables the unit clears); the rest of the home is closed to
  allow-lists too, each entry of any type, a symlink included, and anything else refuses with its name:
  `<v2 home>/` may hold only `bin`, `lib`, `plugins`, `.config`, `.local`, `.cache` (folders), `.opencode` (absent or
  an empty folder) and `.gitconfig` (a regular file whose text is exactly the `[user]` name and email install writes),
  so `bunfig.toml`, `.env`, `AGENTS.md`, `CLAUDE.md`, `.agents`, `opencode.json`, `package.json`,
  `node_modules` and the like refuse; `<v2 home>/.config/` may hold only `opencode` and the tool-scratch folders
  tolerated below (so `.bunfig.toml` there refuses);
  `<v2 home>/plugins/` only folders with a valid plugin name that the version's entry pins (`node_modules`,
  `package.json` or an unlisted folder refuses); `<v2 home>/lib/` only version folders (a valid version name, accepted
  or not, a folder, no link); `<v2 home>/bin/` only the `opencode` link; `<v2 home>/.cache/` only the folder `opencode`
  and the scratch folders tolerated below (bun's install
  and transpiler caches would hand the server unhashed code), and `<v2 home>/.cache/opencode/` none of `node_modules`,
  `package.json`, `bun.lock`, `bun`, `bunfig.toml`, `.bunfig.toml` and `.npmrc`, of any type (opencode installs its
  default npm plugins and provider SDKs there with bun, which reads its install config there, and imports them at
  every start). Next to those allow-lists the check tolerates the scratch a redirected HOME collects, each name
  only in its tolerated type and everything else about it refusing as before: the dotnet scratch (`.dotnet` and
  `.nuget` at the home root, `Microsoft` under `.cache`, each a folder only — defect 1); the tool-scratch folders
  `go`, `goimports`, `go-build`, `uv`, `uv-cache`, `uv-rust` and, #493, `gh` and `incus` under `.config/` and
  `.cache/` (one shared list, both roots take it, each a folder only); and at the home root, #493, `.aspnet`
  (ASP.NET DataProtection keys) and `.claude` (the claude CLI's folder) as folders and `.claude.json` (the claude
  CLI's state file) as a regular file. The policy (#493): a tool family that writes XDG entries (or root-level
  state) under a redirected HOME gets its names on the launcher's scratch lists — incus, gh, claude and aspnet
  DataProtection are the current members beside the language tooling (#479) and dotnet (defect 1); a new family
  lands as a list edit, never as an outage (the overnight #493 refusals fail-closed every launch and the server
  with it). `opencode2 check --home <v2 home> --sweep` (run by hand; the unit's ExecStartPre sweeps nothing) moves
  the swept names — never deletes — into the tool-scratch root's `swept/<home|.config|.cache>/<name>`; a listed
  name that is not a folder (`.claude.json` among them) is left in place for the check to judge, and an entry NOT
  on the lists still refuses, fail closed. **Stated limit:** `OPENCODE_DISABLE_DEFAULT_PLUGINS` does not stop provider SDK installs, so a
  provider whose SDK opencode installs at run time writes `.cache/opencode/node_modules`, which the next `opencode2
  check` refuses (fails closed: the server stops restarting); only providers bundled in the binary are supported
  until a later slice pins SDKs, and `HX-V3-pins` records which providers 2.4.2 bundles if it can; `<v2 home>/.local/share/opencode/bin` (tools opencode downloads and the server
  runs, such as `rg`) refuses, of any type. A refused entry with one of install's own temp names (`lib/.download-*`,
  `lib/.unpack-*`, `plugins/.<name>.new-*`, `.<name>.old-*`, `.<name>.tmp-*`) is named as a crashed install's
  leftover to delete by hand; install never deletes it itself. The other contents of `.local` and `.cache` are
  opencode's own data, covered by the 0.3 link walk. **Stated limit:** these file checks cover what install writes and
  the known code-load points; the server's data folders as a whole (`.local/share/opencode`, such as the snapshot git
  folders the server runs git on, and the rest of `.cache/opencode`) are protected by the floor and the tool-shell
  sandbox (P1, section 8a: tool shells see the v2 home as an empty read-only folder, the file tools are denied edits
  under it), not by `Check`. The unit (and any later client built from `Environment()`)
  also sets the code-load switches: `OPENCODE_DISABLE_DEFAULT_PLUGINS=1` (no default npm plugins),
  `BUN_RUNTIME_TRANSPILER_CACHE_PATH=0` (no transpiler cache), and `GIT_CONFIG_GLOBAL=<v2 home>/.gitconfig`,
  `GIT_CONFIG_NOSYSTEM=1` and `GIT_CONFIG_COUNT=0` (git reads the checked `.gitconfig` and no system or environment
  config); the unit replaces that `0` with the server's git pins (S1, section 8a). No ancestor of the v2 home, up to `/`, along its path as written
  and its real path, may hold a `node_modules` of any type: a plugin's bare import that its own folder does not
  satisfy would climb to it (whether 2.4.2 reads `bunfig.toml`/`.env` from its working directory or auto-installs a
  missing bare import is measured by `HX-V3-pins`). The unit (and any later client built from `Environment()`)
  also sets the project-config switches v1 sets: `OPENCODE_DISABLE_PROJECT_CONFIG=1`, `OPENCODE_DISABLE_CLAUDE_CODE=1`
  and `OPENCODE_DISABLE_EXTERNAL_SKILLS=1`, so neither the server's own folder and its ancestors nor a client's
  directory adds config, plugins, agents or skills; whether 2.4.2 honours them is measured by `HX-V3-pins`.
  **Stated limit:** the folders above the v2 home are checked for `node_modules` only; their `opencode.json(c)`,
  `.opencode/`, `AGENTS.md` and `CLAUDE.md` (with the default home, the operator's real `~` among them) are kept out
  by these switches alone, so `HX-V3-pins` measuring that 2.4.2 honours `OPENCODE_DISABLE_PROJECT_CONFIG` is a hard
  gate before the server runs. (A worker
  directory's `.opencode/plugin(s)` refuses a v2 worker launch, P2.) `opencode2 install` makes the same allow-list and ancestor
  checks, against the entry of the version it installs, before it writes. `LeanWorker opencode2 check --home <v2
  home>` runs the 0.3 home check and this check without a server, refusing unless `--home` is `runtime.json`'s v2
  home (S1): the version is the one `<v2 home>/bin/opencode` links to (exactly
  `<v2 home>/lib/<version>/package/bin/opencode`, a regular file, no symlink on any component below the home), which
  must be accepted (V1); it reads `runtime.json` and the v1 folders from the passwd entry's home (the unit points
  `HOME` and the XDG variables into the v2 home) and exits 0 or 2. The unit runs it before every start (S1). The **folder hash** (`sha256-<base64>`), used by the install and by
  this check alike: walk the folder without following a link; any entry that is not a regular file or a folder (a
  symlink included) refuses; for each regular file, in ordinal order of its relative path (`/` separators), feed
  `<relative path>\0<lowercase sha256 hex of the file>\n` into one SHA-256. The plugin sources ship embedded in the
  launcher (from `skills/lean-worker/opencode2/<name>/`), and `opencode2 install` copies each pinned one to
  `<v2 home>/plugins/<name>/` and refuses a hash mismatch. (D16) `HX-V3-pins`

## 11. Harness (H)

- **H1** The harness, `tests/LeanWorker.Harness` (an xunit project), runs the real opencode binary in a temp home
  against a stub OpenAI-compatible model served from the test process (no node; it ports the lab's
  `stub.mjs` markers `PROMPT_TOKENS`, `CACHED`, `SLOW`, `USE_TOOL`, plus `NO_USAGE` and `HANG`). It spends no model
  tokens. Binaries are fetched by `tests/harness/fetch-opencode.sh <version>` into
  `~/.cache/lean-worker/harness/opencode/<version>/` (0.5). (D19) `unit` (the stub and the guard)
- **H2** It refuses to start unless 0.3 holds for its temp home and the real home's v1 folders
  (`.local/share/opencode`, `.config/opencode`, `.opencode`) are read-only to it: `tests/harness/run.sh` mounts them
  read-only (bwrap), and a probe file that can be created means "not under the belt", nothing is started. The v1
  database's size and mtime and the plugins listing are recorded before and after every case and reported, not
  asserted: other v1 sessions on a live machine write the database during a run, so a stat cannot tell who wrote
  (measured 2026-11-29, #181). (D19) `HX-H2-v1-untouched`, `unit` (the probe)
- **H3** Contract fixtures: the `run --format json` lines and the events the launcher and the plugins read,
  recorded from 1.19.6 and 2.4.2 into `tests/LeanWorker.Harness/fixtures/<version>/` and compared field by field.
  An unknown line or event type fails the case. (D19) `HX-H3-contract`
- **H4** Every pull request that ports a behaviour adds a case that is red on the base and green on the head; the
  pull request shows both runs (`dotnet test --project tests/LeanWorker.Harness --filter "FullyQualifiedName~<case>"`
  on each commit). (D19) `doc` (review)
- **H5** The whole battery runs in the nightly, which first has #173 fixed. A case id is the test's name
  (`HX-<req>-<slug>` → `HX_<req>_<slug>Async`; the analyzers require the suffix, and `FullyQualifiedName~HX_<req>_<slug>` still selects it). (D19)

Case ids in use, by phase: phase 1: `HX-H2-v1-untouched`, `HX-H3-contract`, `HX-S3-info`, `HX-S5-fresh-db`,
`HX-S6-restart-in-flight`, `HX-L3-client-dies`, `HX-T3-states`, the succession primitives of `HX-R3-succession`
and `HX-K5-wake-succession` (by API, before the plugin exists); phase 2: `HX-C1-fill-cached`, `HX-C5-unknown-limit`,
`HX-C6-no-usage`; phase 3: the rest, the succession gates named explicitly — the R9 primary path's
`HX-R9-revert-restart-probe` (the live probe record), `HX-R9-revert-restart` (the seam's live gate, the
implementation slice's case) and `HX-R9-plugin-obligations` (the plugin-obligations slice's live gate, planned),
the R7 fallback's `HX_R7_verb_*` (the ladder smoke, built under the legacy name
`HX_S3_verb_*`, `SuccessionSlice3Cases.cs`), `HX-R7-decision-dry-run`, `HX-R7-agent-stage` and `HX-R7-tick`
(planned), and the R2 declaration steer's `HX-R2-succession-declaration-steer` (the operator's live probe,
pending). (2026-12-20, #491: the succession gate names are rule-keyed per H5 — the design's earlier
slice-numbered `HX-S1..S6` shift collided with the S section's own case ids and is withdrawn; the built
`HX_S3_verb_*` names stand until a code slice renames them.)

## 12. Phases

| Phase | What | Decisions |
|---|---|---|
| 0 | v1 repairs: `relaunch` installed, T7, I5 (warning), #173, K4 (v1: `sy11a-unit-notify`) | D20 |
| 1 | Harness H1-H5 and fixtures; open items 1-3 answered | D19 |
| 2 | Context fill C1-C6 for both runtimes; open items 4-5 counted and measured | D10, D12, D14 |
| 3 | v2 runtime behind a flag: S, I, L, P, W, K, T, R | D3-D18 |
| 4 | Pilot: the lean-worker work orchestrator on the v2 home | D21 |
| 5 | The other covered tracks move, each from its handoff | D1, D5 |
| 6 | Retire the v1 path, on the operator's word only | D2 |

Phase 1 and phase 0 run in parallel; phase 2 starts when `HX-H3-contract` is green; no phase-3 pull request
without its `HX` case (H4). The pilot (D21) runs on the machine's v2 home of section 13: no other track joins it
until the pilot ends.

## 13. Files

| File | Where | Written by | Schema |
|---|---|---|---|
| `runtime.json` | `$XDG_CONFIG_HOME/lean-worker/` (else `~/.config/lean-worker/`; `LEAN_WORKER_CONFIG_DIR` for tests) | the operator, `install.sh` writes the default | below |
| `context-line.json` | same directory | the operator (entries above 0.40), PRs of this repository for the defaults it ships | below |
| `provider-origins.json` | next to the launcher (shipped defaults), the operator's in the same lean-worker config directory replacing a provider's list | PRs of this repository for the shipped defaults, the operator for proxies and regional hosts (V3, #231) | `{providers: {<provider id>: ["https://<origin>", ...]}}`, entries `https://` URLs without user info; loopback `http://` is allowed without an entry |
| `opencode-versions.json` | `skills/lean-worker/launcher/`, embedded in the build | pull requests (V2) | below |
| v2 home | `~/.local/share/lean-worker/opencode2/` (`HOME` of the server and of every v2 client) | `LeanWorker opencode2 install <version>` | `.config/opencode/opencode.json` (0600, `{"update": "disable", "plugins": [...]}` with the off keys `formatter`, `lsp`, `snapshots` and `automations` (all exactly `false`; the fourth is #466: without it 2.4.2 runs its at/every/cron and MCP-event automations — shell actions included, on a timer, unsandboxed, outside the run machinery) as install writes it; a `provider` block only as the operator adds it, V3), `.config/opencode/service.json` (0600, `{port, password}`, read by `serve --service` only), `.gitconfig` (`[user] name`, `email` only), `.local/share/opencode/` (database), `.local/state/`, `.cache/`, `lib/<version>/`, `bin/opencode` (link), `plugins/<name>/`; no `server.password` inside the home |
| password file | `runtime.json`'s `passwordFile`, default `<state>/opencode2/server.password` (outside the v2 home) | `LeanWorker opencode2 install <version>` (folder 0700 when new, file 0600) | the server's password, read by the launcher and every v2 client (S2); the launcher passes it to a v2 run's client as `OPENCODE_PASSWORD` only (operator decision #232, L1) |
| run records | `<state>/runs/<track@>/<run>/` (v2 runs; `_` without a track; v1 and Claude runs: `<runs-root>/runs/<run>/` until phase 5) | the launcher; removed by `sweep-runs` | T6 |
| run index | `<state>/runs/*.json` (pointer files, beside the track folders) | the launcher | `lean-worker.pointer/1`, T6 |
| verdicts | `<state>/verdicts.jsonl` (0600, kept) | `sweep-runs`, one line per removed run | `{run, track, owner, status, exit, endedAt, model, cost}`, T6 |
| sweep units | `lean-worker-sweep-runs.timer`, `lean-worker-sweep-runs.service` | printed by `LeanWorker opencode2 unit --sweep-timer` (the operator installs them) | T6 |
| orchestrator records | `<state>/orchestrators/<track@>.json` | the session-start hook | T5 |
| undelivered wakes | `<state>/wakes/undelivered.jsonl` | the launcher | K4 |

```jsonc
// runtime.json
{ "schema": 1,
  "opencodeDefault": "v1",                       // 0.4: v1 | v2
  "opencode2": {
    "home": "~/.local/share/lean-worker/opencode2",
    "url": "http://127.0.0.1:4296",              // S2: fixed, not 4096, not 49374
    "passwordFile": "~/.local/state/lean-worker/opencode2/server.password",  // default <state>/opencode2/server.password
    "unit": "lean-worker-opencode2.service" },
  "wake": {                                      // K3, optional
    "relay": "~/.local/bin/msg-relay" } }        // absolute (or ~/); default: msg-relay on PATH

// context-line.json
{ "schema": 1,
  "default": 0.40,
  "models": {
    "<provider>/<model>": { "line": 0.35 },
    "anthropic/<model>":  { "window": <tokens> },                 // C4: Claude runtime, no server limit
    "<provider>/<model2>": { "line": 0.50, "reason": "<why>", "signedBy": "operator", "date": "YYYY-MM-DD" } } }

// opencode-versions.json
{ "schema": 1,
  "accepted": [
    { "version": "2.4.2",                       // exact string, listed once
      "integrity": "sha512-<base64>",           // required: npm integrity of the cli-linux-x64 tarball (0.5)
      "battery": "<nightly log link>",          // required, non-empty (V2)
      "added": "YYYY-MM-DD",                    // required, non-empty
      "plugins": { "lean-worker-reload": "sha256-<base64>", "lean-worker-guard": "sha256-<base64>" } } ] }
                                                // required, may be {}: plugin folder name -> folder hash (V3)
```

The shipped list is `{"schema": 1, "accepted": []}`; a test or the harness gives its own list in-process only.

Unknown keys in any of these files are an error, not ignored; a `schema` other than 1 is refused.

A v2 run's record (T6) is `<state>/runs/<track@>/<run>/` and has, besides v1's files: `run.log` (the client's
stdout, never metered, L2) instead of `stream.jsonl`, `stderr.txt.launcher` (the follower's and the stop's steps, L3,
L4, W5), `sandbox/` (the tool shell's `HOME` and `/tmp`, section 8a), in `status.json` `session_id` (L1),
`session_state` and `session_notes` (S6), and in `summary.json` `ended_at` (the age `sweep-runs` measures).

**Stated limits** (P3-04):
- a resumed run reports `error`: after a `serve --service` restart the run records `resumed after a server restart`
  with the redone call, and is never a clean success, whatever the session's outcome (S6);
- a v2 run's client holds the server's password in its environment (`OPENCODE_PASSWORD`, operator decision #232:
  2.4.2's `run --server` does not read `service.json`, `HX-L1-client`); tool shells cannot read it (section 8a: a pid
  namespace of their own), but any other same-uid process outside the sandbox can (L1);
- a v2 run's leftovers are `unknown`: tool processes are children of the server (W5, plan G3);
- the provider block is the operator's: install writes none, and only providers bundled in the binary are
  supported (V3);
- no v2 launch is possible yet, as V1's accepted list is empty; the entry that adds 2.4.2 must pin
  `lean-worker-guard` (P2) and `lean-worker-reload` (R1: `opencode2 orchestrator` refuses without it), whose hashes
  it records then.

## 14. How a track moves later

For a track of 0.2, when the operator says so: write its handoff; start its orchestrator on the v2 home under its
track name (I2); carry its threshold as a per-model entry only if the operator signs it (C3); point its launcher at
the shared one; remove its v1-only helpers. Nothing here is done ahead of that word.

## 15. Issues

Phase 0-3 issues carry `backlog` and a type label and point to the requirement ids they build; the `sy11a_tools`
  ones point back to this file. Replaced issues: #60 (W5), #26 (P5), #71 (W4); #22 items 2 and 3 are dropped by D13
  (wrap-up on the context line, the final turn as the report reserve); items 1, 4 and 5 stay. #127 stays open: usage-limit handling is open
  item 6, measured in phase 2.

## 16. Per-repository configuration (Z)

- **Status:** accepted 2026-12-09 (the operator ruled Q1-Q10 of decision 0002 as recommended). Folded here from the
  draft `per-repository-configuration-draft.md` in slice 2 of epic #326 (the config model); the draft is deleted and
  this section is the text. A requirement changes through a pull request on this file; a decision changes only on the
  operator's word.
- **Slice 2 (the config model) must satisfy:** Z1-Z5 and Z10-Z16 (marked *(slice 2)* below); all of them `unit`, proven
  by the tests round that follows the production round. **Ahead, listed and not built here:** Z17 (the
  hostile-repository pack: every slice adds its rows; slice 2 adds the rows of Z1-Z5 and Z10-Z16, per trust class and per
  row of D30's table); Z20-Z25 (the backlog source: the `files` provider is pulled forward to slice 5 — its part is
  landed in production, marked *(slice 5, files)* below, its `unit` proof the tests round that follows; the `backlog`
  verbs, Z21's refusal and the forge adapter are slice 6); Z30-Z35 (the worktree policy, slice 7); Z40-Z45 (worker runs
  attached, slice 1, measured first); Z70-Z74 (the
  review policy, slice 5). Slice 2 parses and classifies all five sections and enforces the refusals and the
  bookkeeping above; it gives a chain, a pipeline step, a review class, a worktree key and a backlog source no
  behaviour.
- **Slice 3 (roles and chains) must satisfy:** Z50-Z56 (marked *(slice 3)* below); all of them `unit` but Z54's `doc`,
  proven by the tests round that follows the production round. Slice 3 wires a launch to its role: the chain, the pick
  and its fallback, the record's `role`, the scope and family rules of Z56; a repository without the file still runs as
  today (Z1). The pipeline's implied patterns wait for Z62 (slice 4), the review rounds for slice 5 (`--review-of` is
  the refusal rule only), and a mid-run hand-over stays #127's.
- **Slice 4 (the verify pipeline) must satisfy:** Z60-Z67 (marked *(slice 4)* below); all of them `unit` but Z66's
  measurement — its case `HX-Q-gate-sandboxed` is ahead, so the per-preset decision ships with the default — and Z67's
  `doc`; proven by the tests round that follows the production round. Slice 4 wires the pipeline: the one reader
  (`LeanWorker verify --tier fast|full`), the gate calling the fast tier after a worker, the floor's implied patterns
  (Z62's seam), the repository's path-to-unit map (Z64) and the presets' `sandboxed` field (Z66); `pr-check` is Z73
  (slice 5), which runs the full tier through this reader. Z63's enforcement is the slice-2 pin (Z13's table) — slice 4
  found it already wired and adds nothing to it.
- **Slice 5 (the review policy) must satisfy:** Z70-Z74 (marked *(slice 5)* below); all of them `unit` but Z74's
  `doc`; proven by the tests round that follows the production round. Slice 5 wires the review policy's doing: the
  class union (Z70; the task's labels through the files provider's map, Z23's pulled-forward part), the strict
  findings read, the rounds accounting and the stop (Z71 — the fix run and its follow-up are the orchestrator's
  orders, off the skill text), the minors filed to the files backlog or kept (Z72), `pr-check` running the full tier
  through slice 4's reader (Z73) and the verdict in the result block, the summary and the wake (Z74). The merge is
  the forge's, the forge adapter slice 6.
- **Decisions:** 0002 (D23-D37). D1-D22 of 0001 stand unchanged; where this text and a decision disagree, the decision
  wins.
- **Evidence:** 0002's evidence list; the launcher as slice 2 builds it (`RepoConfig`, `TierConfig`, `RepoRegistry`,
  `RoleTable`, `VerifyPresets`, `ConfigCommand`, `LaunchRun.ReadRepoConfigAsync`). The measured #322 constraints (m1
  move-leg MISS: create in the final directory; m3 MISS: the archive waits, bounded; m2: a parent turn runs on every
  child result) ride the epic; nothing in slice 2 touches session creation or attachment.
- **Requirement letters** (internal to this section; no letter of the other areas is reused): `Z`, numbered in tens per
  area. Each requirement names how it is proven: `unit`, a harness case (`HX-...`, H5's naming) or `doc`.
- **Slice 2's choices where the draft was silent** (each a pull-request change if the operator wants another): the
  operator's machine-wide default is the top-level `defaults` object of `repositories.json` (the shape of an entry's
  `override`); a repository's `roles` may name only a role that `roles.json` (shipped or the operator's) knows, so a role
  a repository adds waits for Z50; `--role <name>` selects the role whose ceilings apply (default `code`), the chain, the
  write scope and the run record's `role` being Z50-Z56's; the authority order is built-in, machine, override,
  repository (a machine default caps an override, which caps the file); the command line must not loosen what the tiers
  allow (a number over the effective one, a list that is not a subset, a looser permission mode); in `status.json` and
  `summary.json` `config_sha256` is the SHA-256 of the file's bytes and `config_digest` the code-class digest `repo trust`
  pins; in an adopting repository the repository's `prices.json` keeps its `models` table and loses every other key
  (one note names them; the strip-and-warn of a repository without the file is unchanged until phase 5).

### 16.1 Scope and hard limits

- **Z1** *(slice 2)* A repository's settings are one file, `.lean-worker/config.json`, with the optional sections
  `backlog`, `worktree`, `roles`, `verify` and `review`, and no other key. A repository without the file runs as today.
  With the file a `--profile` launch refuses (exit 2), and the repository's `prices.json` adds prices and model ids only.
  (D24, D25) `unit`
- **Z2** *(slice 2)* The file is read once, before any side effect, from the workspace root that #373's rule placed:
  never from the runs root as such, never from the cwd's own `.lean-worker` (#380 n6), never through a link. Its digest
  and SHA-256 go into `status.json` (`config_sha256`); a later gate round reuses the frozen values; the file joins
  `WorktreeRun.SetupFiles` and the trust set `GateTrust` hashes. (D28) `unit`
- **Z3** *(slice 2)* The file is read strictly (`StrictJson`): no comment, no trailing comma, no duplicate key at any
  level, `schema: 1`. An unknown key, a wrong type, an unknown preset, stack, role, model or lock, a number over its
  ceiling, or a path that is not relative and plain refuses the launch (exit 2) naming the path. Nothing is warned;
  nothing is ignored but an absent file or section. (D29) `unit`
- **Z4** *(slice 2)* A run after which the file, `profiles.json` or the repository's `prices.json` hashes differently
  than before the worker ends `out-of-scope`, with the file named in the evidence block, whether or not a gate ran.
  (D29) `unit`
- **Z5** *(slice 2)* No value of the file reaches a shell, a config file or the server as written. The launcher resolves
  every name against what it ships or the operator's files hold, and a runtime gets only the result. (D26) `unit`, `doc`

### 16.2 Precedence and trust

- **Z10** *(slice 2)* Lookup — the first tier that sets a value wins: command-line option, the operator's override for
  the repository, the repository's file, the operator's machine-wide default, the launcher's built-in default. (D28) `unit`
- **Z11** *(slice 2)* Authority — no tier loosens the tier above it: the built-in defaults, the operator's override, the
  repository's file. A number is the minimum of the tiers, a list a subset of those above, a chain a sub-chain of the
  models allowed above, an enum the stricter value. (D28) `unit`
- **Z12** *(slice 2)* In a repository with the file a command-line option is a lookup tier, not an authority:
  `--max-budget-usd` over the ceiling, `--allow` naming a pattern the effective allowlist lacks, `--tools` wider than the
  role's, `--permission-mode bypassPermissions`, and `--no-gate` where steps are required refuse (exit 2). (D28) `unit`
- **Z13** *(slice 2)* Each key belongs to a trust class, by what a hostile value could do. (D27) `unit`

  | Class | Keys | Honoured when |
  |---|---|---|
  | free | `worktree.*`; `roles.*` (chain, effort, narrower tools, budget under the ceiling); `verify.stacks` and preset steps; `review.*`; a `files` backlog; a forge's read coordinates | always |
  | registered | a forge's write target (`backlog.repository`) | the registry has this repository and the target is the entry's |
  | pinned | an explicit step (`verify.steps[].command`), an explicit command pattern, an explicit step's `network` or `host` | the entry holds the digest of the code-class values |

  A key of the second or third class without its entry refuses (exit 2) naming the way to get it. The rule
  generalizes the one `PriceBook` already applies to a repository's `prices.json` (key routing and the quota URL are
  dropped); that strip-and-warn stays as it is outside an adopting repository. (D27)
- **Z14** *(slice 2)* The registry is `repositories.json` in the lean-worker config directory (the operator's; strict;
  schema 1; written by `LeanWorker repo add <path>` and `LeanWorker repo trust <path>`). A repository is its git common
  directory's real path, resolved by the launcher's pinned git after the root is placed; every linked worktree
  resolves to the same entry. `repo trust` prints each code-class value it covers and writes the SHA-256 of their
  canonical JSON. On v2 no tool shell can write the directory (`FloorV2.ProtectedFolders`); on v1 the pin is a check
  against accident (the same-user boundary, #244). (D27) `unit`
- **Z15** *(slice 2)* A role's tools, command patterns, permission mode and budget ceiling come from `roles.json` next to
  the launcher; the operator's copy in the config directory replaces a role wholesale. A preset comes from
  `verify-presets.json` next to the launcher; the operator's copy adds families, presets and named locks. No chain is
  built in. (D34, D35) `unit`
- **Z16** *(slice 2)* `LeanWorker config check [<path>]` prints, per key, the effective value, its tier
  (`cli|override|repository|machine|built-in`), the class it was honoured under or why it was refused, and the digest;
  exit 0 or 2. The skill's setup step runs it. (D29) `unit`
- **Z17** *(ahead: every slice adds its rows; slice 2's are those of Z1-Z5 and Z10-Z16)* Every slice adds rows to one
  hostile-repository pack in `tests/LeanWorker.Tests`: per class, a file that tries the forbidden thing, and the refusal.
  Each row of D30's table (the floor, the pins, the context line, the budget, the identity, the server check, the
  required steps, the mandatory review classes) has one. (D30) `unit`

```jsonc
// .lean-worker/config.json (the repository's; every section optional)
{ "schema": 1,
  "backlog": { "provider": "github", "repository": "sy11a/lean-worker",     // or { "provider": "files", "root": "docs/backlog" }
                "labels": { "backlog": "backlog", "type": "type:*", "needs-decision": "needs-decision" } },
  "worktree": { "default": "checkout", "base": "origin/master", "pullRequest": "train" },
  "roles": { "code":   { "chain": ["minimax-coding-plan/MiniMax-M3", "zai-coding-plan/glm-5.3", "sonnet"] },
             "tests":  { "chain": ["sonnet"], "family": "anthropic", "paths": ["tests/**"] },
             "review": { "chain": ["opus", "zai-coding-plan/glm-5.4"] } },
  "verify": { "stacks": ["dotnet"], "steps": [ { "preset": "sy11a-lint" }, { "preset": "sy11a-test", "affected": true } ] },
  "review": { "classes": { "security": ["skills/**/permissions/**"], "concurrency": ["**/Wake*.cs"] },
              "rounds": { "major": 1 }, "minors": "backlog" } }

// ~/.config/lean-worker/repositories.json (the operator's)
{ "schema": 1,
  "repositories": { "lean-worker": {
    "gitCommonDir": "/home/admin/Repository_v2/lean-worker/.git",            // the identity
    "backlog": "sy11a/lean-worker",                                          // the one write target a forge may use
    "codeDigest": "<64 hex>",                                                // pins the repository's code-class values
    "override": { "verify": { "waive": [{ "step": "dotnet-format", "reason": "<why>" }] },
                  "review": { "rounds": { "major": 3 } } } } } }              // the operator's tier for this repository
```

Slice 2's keys inside these sections: a role holds `chain`, `effort`, `tools`, `maxBudgetUsd`, `family`, `paths` and
`commands` (a pinned explicit pattern); the operator's tiers add a role's `permissionMode` and `verify.waive`; a step is
`{preset, affected?, tiers?}` or an explicit `{name, command, tiers?, failure?, network?, host?}`; `review` holds
`classes`, `rounds.major` (ceiling 3), `minors` (`backlog` | `report`) and `crossFamily`; the operator's machine-wide tier
is the top-level `defaults` of `repositories.json`. Slice 4's keys: the repository's `verify.units` (the path-to-unit
map of Z64, the repository's file only) and the presets' `sandboxed` (Z66's measured decision, in `verify-presets.json`).

### 16.3 The backlog source (#320)

- **Z20** *(slice 6)* One adapter, three operations: `read` (a task id to its text, class, labels and the scope it declares),
  `file` (a finding to a task with its triage class) and `link` (a change to a task: a comment, and the closing on
  merge). `LeanWorker backlog next|show|file|link` is the only door, wired over the seam for both sources; a
  `--task <file>` launch does not pass it and is not refused. On this tree the files half's read and link keep
  their slice-5 refusal by name (the forge half carries the read and the link; `next` and `file` serve both
  sources). (D31) `unit`
- **Z21** *(slice 6)* With no `backlog` key every `backlog` verb refuses (exit 2) saying what to add and, for a forge, to register
  the repository. There is no default source. (D31) `unit`
- **Z22** *(slice 6; the contract pack against a stub forge is the tests leg's)* The first providers are `github` (through `gh`: argv and no shell, the operator's own login, resolved as
  `WakeRelayPath` resolves the relay — absolute PATH entries only, outside the repository) and `files` (a folder of
  task files in the repository, the inbox's format). The forge adapter stands behind the seam, so the contract
  tests prove it against a stub forge. (D31) `unit`
- **Z23** *(slice 5, files: the files adapter reads the repository's class-to-label map — `labels.json` in the configured
  root, strict, schema 1, present or not; slice 6, forge: the filing carries the class's mapped label from
  `backlog.labels`, a class with no mapping in the title)* Triage classes are universal; a repository maps each to a label; a class with no
  mapping is filed with the class in the title. (D31) `unit`
- **Z24** *(slice 5, files: the root rules are enforced at parse (relative, plain) and again when the adapter resolves
  the root (inside the repository); a forge's write-target rules do not reach a files root; slice 6, forge: the
  coordinates come from the registry entry for the repository's identity — refuse-closed when it is missing or
  ambiguous — and the entry's target or nothing)*
  A `files` root is a plain relative path inside the repository. A forge's coordinates are free to read and
  registered to write: a target other than the registry entry's refuses (exit 2), before any write. (D27, D31) `unit`
- **Z25** A task's text from any source is what a task file's is today: the worker's input, never an instruction to
  the launcher, never on a command line. (D31) `doc`

### 16.4 The worktree policy (#321)

- **Z30** *(slice 7)* A launch's worktree key is `--worktree-key <k>`, else the scope the adapter read; without one the policy's
  `default` applies (`checkout`: the workspace as it is; `task`: a run-owned worktree that goes when it is left
  empty). The key names the worktree and its branch, matches I1's character rule, and the worktree is created from
  `base` on first use. (D32) `unit`
- **Z31** *(slice 7)* A keyed worktree admits one run at a time: the launch takes a claim (an exclusive `flock` through
  `HeldFile`, as I3's track lock) and a second launch on the same key refuses as busy (exit 2). (D32) `unit`
- **Z32** *(slice 7)* A train is declared by its key. Nothing is inferred from a dependency graph. (D32) `unit`
- **Z33** *(slice 7)* A run in a shared worktree is judged on its own delta: the write scope's before-and-after snapshots
  (`WriteScope`), and for a git-writing run its launch sha (`GitImport`). (D32) `unit`
- **Z34** *(slice 7)* After a run that did not end `success`, the next launch on the key refuses until it names that run
  (`--after <run>`), recorded in the new run. The launcher never resets a worktree. (D32) `unit`
- **Z35** *(slice 7)* One pull request per key unless the repository says `task`; the sweep removes a keyed worktree when its
  branch is merged and no run holds its claim, never by age while the train is open. (D32) `unit`

### 16.5 Worker runs attached to the orchestrator's session (#322, with #277)

- **Z40** Three cases land first, and no launcher change before they are green (H4): `HX-I4-child-metadata` (a child
  created with `parentID` and the launcher's own `metadata` and `permissions` keeps them; after
  `POST /api/session/<id>/move` its directory is the run's worktree and its floor is the launcher's array),
  `HX-T-child-visible` (what arrives in the parent at a child's end and how many turns it starts; by hand, what the
  TUI shows), `HX-R-child-adopt` (what archiving a parent does to its running child). (D33) `HX-I4-child-metadata`,
  `HX-T-child-visible`, `HX-R-child-adopt`
- **Z41** If they hold: a v2 worker launch creates its session with `parentID` = the live owner's session id (K3's
  lookup), moves it to the run's worktree, and confirms id, metadata, directory and floor before the client starts;
  a miss archives the session and refuses (exit 2). With no live owner session the worker is a root session as built,
  and the summary notes it. I4's metadata does not change. (D33) `HX-I4-child-metadata`
- **Z42** P2 and 8a are unchanged: the pass-through is for root sessions only; a child that inherits an orchestrator's
  metadata is refused every tool (`HX-277-child-guarded`). (D33, #277) `HX-277-child-guarded`
- **Z43** K3's wake stays the run's one wake (D15): a run costs the orchestrator one turn, as today. If the
  measurement shows that a child's end starts a turn of its own beside it, Z45 applies. (D33) `HX-T-child-visible`
- **Z44** `status` finds workers by the run index and by `parentID`; their rows do not change. K3, R1 and the reload
  plugin's scan look at roots only; C1 counts the run's own session. At a succession the predecessor is archived as
  built, unless the measurement shows that archiving stops or hides a running child: then the archive waits for the
  track's running workers and the handoff names them. (#491: on the primary path, R9, nothing is archived — the
  same session continues in place; while a boundary is staged a child withholds its finish reply — the create
  body's docstring, so withheld rather than deferred, and the reply may be LOST across the stage-to-commit
  window, which is why R9's failure rung clears a staged boundary before any fallback.) (D33) `unit`,
  `HX-R-child-adopt`
- **Z45** If a case fails, #322 closes as measured on 2.4.2 with the evidence; workers stay root sessions. v2 only.
  (D33) `doc`

### 16.6 Roles and model chains (#323)

- **Z50** *(slice 3)* `code`, `tests`, `review` and `research` are built in; a repository may add roles. `--role <name>` selects
  one (else `code`). The role goes into the run record (`summary.json`'s `role`, the `runs.jsonl` row), never into the
  session's metadata. (D34) `unit`
- **Z51** *(slice 3)* A chain entry is `provider/model` (the runtime by today's policy) or `{runtime, model}`. Every entry is a
  model the machine knows with a known limit (C5); any other is unavailable, and a chain with no entry refuses (exit
  2). No chain is built in. (D34) `unit`
- **Z52** *(slice 3)* The launcher runs the first available entry. Unavailable: no known limit, no quota headroom
  (`Quota.Headroom`), no key, a runtime that cannot run it. A quota read that fails assumes headroom (a note); a
  chain all of whose entries are over their threshold runs its last (a note). (D34) `unit`
- **Z53** *(slice 3)* Each skip is a note; the result block's `model:` line and the wake name the model that ran and why
  (`fallback: a -> b: <reason>`). (D34) `unit`
- **Z54** *(slice 3)* Never a fallback: a refused server or version check (exit 8, 9), a failed gate, a poor report, a permission
  denial, the budget cap, a wrap-up. A mid-run hand-over is #127's and reads this chain. (D34) `doc`
- **Z55** *(slice 3)* A repository narrows a role's tools and budget; its command patterns are the role's plus the pipeline's
  (Z62), derived by the launcher. A repository-added role has nothing above it to narrow: the budget stays under
  `RoleTable.BudgetLimit` and the PR-reviewed repository config is the operator's consent — no further tools ceiling
  (the operator's 2026-12-12 ruling of #434's m2). (D34, D35) `unit`
- **Z56** *(slice 3)* Enforced (exit 2): a run keeps its role (`--continue-from` across roles refuses); with test paths declared,
  a `tests` run writes only those and a `code` run none of them (`out-of-scope`); with `roles.tests.family` set the
  picked model's family must be it; with `review.crossFamily` set, `--review-of <run>` refuses the coder's family.
  `family` is a provider's key in the shipped and the operator's price book. (D34) `unit`

### 16.7 The verify pipeline (#324)

- **Z60** *(slice 4)* A preset is shipped data (`verify-presets.json`, changed by pull request): argv template, tiers (`fast`,
  `full`), an affected-only form or none, what a failure means (`blocking`, `warning`), how its report is read, the
  command patterns it implies, the lock and sandbox its step needs. (D35) `unit`
- **Z61** *(slice 4)* The effective pipeline is the stacks' required set, the operator's additions and the repository's steps. A
  repository adds; only the operator waives, with a reason. An unknown stack, preset or parameter refuses (exit 2).
  (D35) `unit`
- **Z62** *(slice 4)* The worker's command patterns are those the effective pipeline's presets imply (through the named lock)
  plus the role's; a repository never writes one. (D35) `unit`, `HX-P1-floor-from-presets`
- **Z63** *(slice 4)* An explicit step (`command`), an explicit pattern, and an explicit step's `network` or `host` are of the
  pinned class. (D35) `unit`
- **Z64** *(slice 4)* Where a stack has no affected-test tool, a repository may give a path-to-unit map (`verify.units`: changed-path
  globs to the argv pieces that select the unit); it narrows the fast tier
  only. The full tier runs everything, and `pr-check` runs the full tier. (D35) `unit`
- **Z65** *(slice 4)* `LeanWorker verify --tier fast|full [--base <ref>]` is the one reader: the gate calls the fast tier after a
  worker, `pr-check` the full tier before a pull request. The gate's chain and trust checks are unchanged. (D35) `unit`
- **Z66** *(slice 4; the case ahead)* v1 runs a step as today. Whether a v2 step runs inside the tool-shell sandbox is measured
  (`HX-Q-gate-sandboxed`) and decided per preset (`sandboxed` in `verify-presets.json`; the shipped default is the host,
  and a preset decided for the sandbox refuses until the measured path exists — slice 4 could not run the case).
  (D35) `HX-Q-gate-sandboxed`
- **Z67** *(slice 4)* Stated limit: building a repository runs its build scripts as the user. (D35) `doc`

### 16.8 The review policy (#325)

- **Z70** *(slice 5)* A change's class is the union of the task's labels, a `class:` line in the task file, and the run's paths
  against the class globs. The operator's minimum classes cannot be `none`; the operator's override may fix a
  repository's globs. (D36) `unit`
- **Z71** *(slice 5)* A review's findings section is read strictly; one that cannot be read counts as no review. A MAJOR leads to
  a fix run and one follow-up review of the fix's delta (`--review-of <fix run>`), up to `rounds.major` under the
  ceiling; past it the launcher stops and reports. (D36) `unit`
- **Z72** *(slice 5)* A minor is filed as a task of class `minor` in the backlog source, never re-reviewed; with no source the
  report keeps it and the verdict says `minors: not filed`. (D36) `unit`
- **Z73** *(slice 5)* `LeanWorker pr-check [--base <ref>]` runs the full verify tier, then checks each required class for a
  finished review of the change's tip with no open MAJOR; a miss refuses (exit 2). The skill text forbids a pull
  request without a green check. (D36) `unit`, `doc`
- **Z74** *(slice 5)* A change pushed by hand gets `review: missing` or `review: major-open` in the result block, the summary and
  the wake. The merge is the forge's. (D36) `doc`

### 16.9 Harness cases, slices, issues

New cases: `HX-I4-child-metadata`, `HX-T-child-visible`, `HX-R-child-adopt` (slice 1, all of it first);
`HX-P1-floor-from-presets`, `HX-Q-gate-sandboxed` (slice 4). Each is red on the base and green on the head (H4). Slice
4's production round wires what `HX-P1-floor-from-presets` names (the floor derivation of Z62) and leaves
`HX-Q-gate-sandboxed` ahead: the per-preset decision field ships with the default (Z66), and the measurement proves the
value a later pull request ships. The
slices, their order, sizes and the operator's ruling per slice are 0002's D37; the issues are #320-#325 under #326,
and #127 stays open.

### 16.10 The files of this section

| File | Where | Written by | Schema |
|---|---|---|---|
| `config.json` | `<workspace root>/.lean-worker/` (the placed root only, Z2) | the repository | Z1, Z3, Z13: `schema` 1 and the optional sections `backlog`, `worktree`, `roles`, `verify`, `review` |
| `roles.json` | next to the launcher; the operator's in the lean-worker config directory replaces a role wholesale | pull requests of this repository; the operator | `schema` 1, `roles.<name>`: `tools`, `commands`, `permissionMode`, `maxBudgetUsd` (Z15) |
| `verify-presets.json` | next to the launcher; the operator's in the config directory adds | pull requests of this repository; the operator | `schema` 1, `locks`, `families.<name>`: `required`, `presets.<id>`: `argv`, `tiers`, `affected`, `failure`, `report`, `commands`, `lock`, `sandbox`, `sandboxed` (Z15, Z60, Z66) |
| `repositories.json` | the lean-worker config directory (`FloorV2.ProtectedFolders` covers it on v2) | `LeanWorker repo add`, `LeanWorker repo trust` | `schema` 1, `defaults`, `repositories.<name>`: `gitCommonDir`, `backlog`, `codeDigest`, `override` (Z14) |
| `labels.json` | the files backlog's root (`backlog.root`, Z24); read when present (Z23) | the repository | `schema` 1, `labels.<class>`: the label a filed task's title carries |

Unknown keys in any of these files are an error, not ignored; a `schema` other than 1 is refused (section 13's rule).
