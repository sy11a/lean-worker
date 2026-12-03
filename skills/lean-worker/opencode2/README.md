# opencode 2 plugin folders

Each subfolder `<name>/` here is the source of one local plugin folder of the opencode 2 runtime (spec V3): a
`package.json` whose `main` names the entry file, and that file. The launcher embeds every file below a subfolder at
build time (`LeanWorker.csproj`) and never reads this folder at run time. `LeanWorker opencode2 install <version>`
copies the folders that the version's entry in `opencode-versions.json` pins to `<v2 home>/plugins/<name>/`,
checks each against its listed `sha256-` folder hash and lists it in the v2 home's global config. A launch checks the
hash again before every v2 run.

- `lean-worker-guard/` (P3-05; spec P2, section 8a): the redirect guard, the `evaluate` hook (the only thing that
  raises the floor's shell asks to allow, for the exact sandboxed text it issued per call, and the belt over the
  floor), one tool call at a time per session, the blocked mode, and the tool-shell sandbox (every shell command
  rewritten into a `bwrap` invocation). Every v2 worker launch refuses unless the server's version entry pins it and
  `GET /api/plugin` lists it active, for the server's default location and for the session's own. Its redirect scanner
  is kept text-identical to `launcher/opencode-plugin.ts` between the `BEGIN`/`END shared redirect scanner` lines.
  It constrains every session but a root orchestrator session (no `parentID`; `metadata.role: orchestrator`, an
  absolute `handoff`, no `runDir`), which it passes through untouched, decided from a real session read on every
  call (#277, the operator's decision); such a session's only constraint is `lean-worker-reload`.
- `lean-worker-reload/` (P3-12, part 1 of R; spec R1, R2, C1-C3, C5): for root sessions whose `metadata.role` is
  `orchestrator` only, it reads the newest finished step (`GET /api/session/<id>/message`; `session.step.ended` from
  `ctx.event.subscribe` is only a cache) and checks its C1 fill against the C2 line
  (`$LEAN_WORKER_BIN context-line --model <m> --json`) in `session.hook("context")` before every model call,
  and at the line steers once (`session.synthetic`, `delivery: "steer"`) to write the handoff at `metadata.handoff`;
  from then on `execute.before` refuses every tool but reading and writing that path. An invalid `context-line.json`,
  a missing `LEAN_WORKER_BIN`/`LEAN_WORKER_CONFIG_DIR`, an unknown limit or a step that cannot be read blocks the same
  way until fixed (C3, C5).
  `opencode2 orchestrator` refuses unless the server's version entry pins it and `GET /api/plugin` lists it active; a
  worker launch does not need it. P3-13 (R3-R5): once the handoff is written (`execute.after`, or the message read)
  and the turn ended, it creates the successor (`POST /api/session`, deterministic id), prompts it (`synthetic`, fixed
  id; created with the predecessor's model and agent), waits for its first finished step after that prompt and
  archives the predecessor (once that step was seen, a failing archive is retried, never an R4); on no handoff in 10 minutes (`LEAN_WORKER_RELOAD_WAIT_SECONDS`, 5..600, in the server's environment
  sets both waits), a failed create or a failed or missing first step, or reads that keep failing past those waits, it
  unblocks the predecessor and writes `reloadFailed {at, cause}` into its metadata, then archives a successor without
  a step after its prompt, retried on each drive (one that took its step is kept and logged); the succession marks are
  shared by every plugin instance and reload in the server process, the decided cause too (another instance holding
  the predecessor adopts it at once, unblocked, and writes it while the metadata lacks it; a failing sweep or write
  never keeps one blocked); `session.hook("compaction")` adds
  the handoff's text to the compaction request (2.4.2 ignores a `summary` set there). A timer and a scan of root sessions resume it after a
  reload or restart.

Both are embedded, installed, hashed and checked by the same code (`LeanWorker.csproj`'s glob, `Opencode2Install`,
`PluginPins`): a plugin is just a folder name in the version entry's `plugins` map.

Change a plugin only in the same pull request that updates its hash in `opencode-versions.json`. The shipped list
accepts no version yet (V2: a version is added only with a battery run), so the plugins' hashes are first written by
the pull request that adds 2.4.2; until then a test or the harness pins them in-process with `PluginPins.FolderHash`
of the installed folder.

This README is not a plugin and is not embedded.
