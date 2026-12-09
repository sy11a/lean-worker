# Specification: per-repository configuration (draft section)

- **Status:** ACCEPTED 2026-12-09 (the operator ruled Q1-Q10 as recommended); the section is folded into
  `opencode-2-runtime.md`, or stands beside `lw-runs-waits.md`, in slice 2 (the config model). It was drafted 2026-12-09
  as epic #326's design pass. A
  requirement changes through a pull request on this file; a decision changes only on the operator's word.
- **Decisions:** 0002 (D23-D37, a draft). D1-D22 of 0001 stand unchanged; where this text and a decision disagree,
  the decision wins.
- **Requirement letters** (internal to this file; no letter of the other two specs is reused): `Z`, numbered in tens
  per area. Each requirement names how it is proven: `unit`, a harness case (`HX-...`, H5's naming) or `doc`.
  Command, file and key names are proposals until the fold.

## 0. Scope and hard limits

- **Z1** A repository's settings are one file, `.lean-worker/config.json`, with the optional sections `backlog`,
  `worktree`, `roles`, `verify` and `review`, and no other key. A repository without the file runs as today. With the
  file a `--profile` launch refuses (exit 2), and the repository's `prices.json` adds prices and model ids only.
  (D24, D25) `unit`
- **Z2** The file is read once, before any side effect, from the workspace root that #373's rule placed: never from the
  runs root as such, never from the cwd's own `.lean-worker` (#380 n6), never through a link. Its digest and SHA-256
  go into `status.json` (`config_sha256`); a later gate round reuses the frozen values; the file joins
  `WorktreeRun.SetupFiles` and the trust set `GateTrust` hashes. (D28) `unit`
- **Z3** The file is read strictly (`StrictJson`): no comment, no trailing comma, no duplicate key at any level,
  `schema: 1`. An unknown key, a wrong type, an unknown preset, stack, role, model or lock, a number over its
  ceiling, or a path that is not relative and plain refuses the launch (exit 2) naming the path. Nothing is warned;
  nothing is ignored but an absent file or section. (D29) `unit`
- **Z4** A run after which the file, `profiles.json` or the repository's `prices.json` hashes differently than before
  the worker ends `out-of-scope`, with the file named in the evidence block, whether or not a gate ran. (D29) `unit`
- **Z5** No value of the file reaches a shell, a config file or the server as written. The launcher resolves every
  name against what it ships or the operator's files hold, and a runtime gets only the result. (D26) `unit`, `doc`

## 1. Precedence and trust (Z)

- **Z10** Lookup — the first tier that sets a value wins: command-line option, the operator's override for the
  repository, the repository's file, the operator's machine-wide default, the launcher's built-in default. (D28) `unit`
- **Z11** Authority — no tier loosens the tier above it: the built-in defaults, the operator's override, the
  repository's file. A number is the minimum of the tiers, a list a subset of those above, a chain a sub-chain of the
  models allowed above, an enum the stricter value. (D28) `unit`
- **Z12** In a repository with the file a command-line option is a lookup tier, not an authority: `--max-budget-usd`
  over the ceiling, `--allow` naming a pattern the effective allowlist lacks, `--tools` wider than the role's,
  `--permission-mode bypassPermissions`, and `--no-gate` where steps are required refuse (exit 2). (D28) `unit`
- **Z13** Each key belongs to a trust class, by what a hostile value could do. (D27) `unit`

  | Class | Keys | Honoured when |
  |---|---|---|
  | free | `worktree.*`; `roles.*` (chain, effort, narrower tools, budget under the ceiling); `verify.stacks` and preset steps; `review.*`; a `files` backlog; a forge's read coordinates | always |
  | registered | a forge's write target (`backlog.repository`) | the registry has this repository and the target is the entry's |
  | pinned | an explicit step (`verify.steps[].command`), an explicit command pattern, an explicit step's `network` or `host` | the entry holds the digest of the code-class values |

  A key of the second or third class without its entry refuses (exit 2) naming the way to get it. The rule
  generalizes the one `PriceBook` already applies to a repository's `prices.json` (key routing and the quota URL are
  dropped); that strip-and-warn stays as it is outside an adopting repository. (D27)
- **Z14** The registry is `repositories.json` in the lean-worker config directory (the operator's; strict; schema 1;
  written by `LeanWorker repo add <path>` and `LeanWorker repo trust <path>`). A repository is its git common
  directory's real path, resolved by the launcher's pinned git after the root is placed; every linked worktree
  resolves to the same entry. `repo trust` prints each code-class value it covers and writes the SHA-256 of their
  canonical JSON. On v2 no tool shell can write the directory (`FloorV2.ProtectedFolders`); on v1 the pin is a check
  against accident (the same-user boundary, #244). (D27) `unit`
- **Z15** A role's tools, command patterns, permission mode and budget ceiling come from `roles.json` next to the
  launcher; the operator's copy in the config directory replaces a role wholesale. A preset comes from
  `verify-presets.json` next to the launcher; the operator's copy adds families, presets and named locks. No chain is
  built in. (D34, D35) `unit`
- **Z16** `LeanWorker config check [<path>]` prints, per key, the effective value, its tier
  (`cli|override|repository|machine|built-in`), the class it was honoured under or why it was refused, and the digest;
  exit 0 or 2. The skill's setup step runs it. (D29) `unit`
- **Z17** Every slice adds rows to one hostile-repository pack in `tests/LeanWorker.Tests`: per class, a file that
  tries the forbidden thing, and the refusal. Each row of D30's table (the floor, the pins, the context line, the
  budget, the identity, the server check, the required steps, the mandatory review classes) has one. (D30) `unit`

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

## 2. The backlog source (#320)

- **Z20** One adapter, three operations: `read` (a task id to its text, class, labels and the scope it declares),
  `file` (a finding to a task with its triage class) and `link` (a change to a task: a comment, and the closing on
  merge). `LeanWorker backlog next|show|file|link` is the only door; a `--task <file>` launch does not pass it and is
  not refused. (D31) `unit`
- **Z21** With no `backlog` key every `backlog` verb refuses (exit 2) saying what to add and, for a forge, to register
  the repository. There is no default source. (D31) `unit`
- **Z22** The first providers are `github` (through `gh`: argv and no shell, the operator's own login, resolved as
  `WakeRelayPath` resolves the relay — absolute PATH entries only, outside the repository) and `files` (a folder of
  task files in the repository, the inbox's format). The forge adapter is proven by contract tests against a stub
  forge. (D31) `unit`
- **Z23** Triage classes are universal; a repository maps each to a label; a class with no mapping is filed with the
  class in the title. (D31) `unit`
- **Z24** A `files` root is a plain relative path inside the repository. A forge's coordinates are free to read and
  registered to write: a target other than the registry entry's refuses (exit 2). (D27, D31) `unit`
- **Z25** A task's text from any source is what a task file's is today: the worker's input, never an instruction to
  the launcher, never on a command line. (D31) `doc`

## 3. The worktree policy (#321)

- **Z30** A launch's worktree key is `--worktree-key <k>`, else the scope the adapter read; without one the policy's
  `default` applies (`checkout`: the workspace as it is; `task`: a run-owned worktree that goes when it is left
  empty). The key names the worktree and its branch, matches I1's character rule, and the worktree is created from
  `base` on first use. (D32) `unit`
- **Z31** A keyed worktree admits one run at a time: the launch takes a claim (an exclusive `flock` through
  `HeldFile`, as I3's track lock) and a second launch on the same key refuses as busy (exit 2). (D32) `unit`
- **Z32** A train is declared by its key. Nothing is inferred from a dependency graph. (D32) `unit`
- **Z33** A run in a shared worktree is judged on its own delta: the write scope's before-and-after snapshots
  (`WriteScope`), and for a git-writing run its launch sha (`GitImport`). (D32) `unit`
- **Z34** After a run that did not end `success`, the next launch on the key refuses until it names that run
  (`--after <run>`), recorded in the new run. The launcher never resets a worktree. (D32) `unit`
- **Z35** One pull request per key unless the repository says `task`; the sweep removes a keyed worktree when its
  branch is merged and no run holds its claim, never by age while the train is open. (D32) `unit`

## 4. Worker runs attached to the orchestrator's session (#322, with #277)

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
  track's running workers and the handoff names them. (D33) `unit`, `HX-R-child-adopt`
- **Z45** If a case fails, #322 closes as measured on 2.4.2 with the evidence; workers stay root sessions. v2 only.
  (D33) `doc`

## 5. Roles and model chains (#323)

- **Z50** `code`, `tests`, `review` and `research` are built in; a repository may add roles. `--role <name>` selects
  one (else `code`). The role goes into the run record (`summary.json`'s `role`, the `runs.jsonl` row), never into the
  session's metadata. (D34) `unit`
- **Z51** A chain entry is `provider/model` (the runtime by today's policy) or `{runtime, model}`. Every entry is a
  model the machine knows with a known limit (C5); any other is unavailable, and a chain with no entry refuses (exit
  2). No chain is built in. (D34) `unit`
- **Z52** The launcher runs the first available entry. Unavailable: no known limit, no quota headroom
  (`Quota.Headroom`), no key, a runtime that cannot run it. A quota read that fails assumes headroom (a note); a
  chain all of whose entries are over their threshold runs its last (a note). (D34) `unit`
- **Z53** Each skip is a note; the result block's `model:` line and the wake name the model that ran and why
  (`fallback: a -> b: <reason>`). (D34) `unit`
- **Z54** Never a fallback: a refused server or version check (exit 8, 9), a failed gate, a poor report, a permission
  denial, the budget cap, a wrap-up. A mid-run hand-over is #127's and reads this chain. (D34) `doc`
- **Z55** A repository narrows a role's tools and budget; its command patterns are the role's plus the pipeline's
  (Z62), derived by the launcher. (D34, D35) `unit`
- **Z56** Enforced (exit 2): a run keeps its role (`--continue-from` across roles refuses); with test paths declared,
  a `tests` run writes only those and a `code` run none of them (`out-of-scope`); with `roles.tests.family` set the
  picked model's family must be it; with `review.crossFamily` set, `--review-of <run>` refuses the coder's family.
  `family` is a provider's key in the shipped and the operator's price book. (D34) `unit`

## 6. The verify pipeline (#324)

- **Z60** A preset is shipped data (`verify-presets.json`, changed by pull request): argv template, tiers (`fast`,
  `full`), an affected-only form or none, what a failure means (`blocking`, `warning`), how its report is read, the
  command patterns it implies, the lock and sandbox its step needs. (D35) `unit`
- **Z61** The effective pipeline is the stacks' required set, the operator's additions and the repository's steps. A
  repository adds; only the operator waives, with a reason. An unknown stack, preset or parameter refuses (exit 2).
  (D35) `unit`
- **Z62** The worker's command patterns are those the effective pipeline's presets imply (through the named lock)
  plus the role's; a repository never writes one. (D35) `unit`, `HX-P1-floor-from-presets`
- **Z63** An explicit step (`command`), an explicit pattern, and an explicit step's `network` or `host` are of the
  pinned class. (D35) `unit`
- **Z64** Where a stack has no affected-test tool, a repository may give a path-to-unit map; it narrows the fast tier
  only. The full tier runs everything, and `pr-check` runs the full tier. (D35) `unit`
- **Z65** `LeanWorker verify --tier fast|full [--base <ref>]` is the one reader: the gate calls the fast tier after a
  worker, `pr-check` the full tier before a pull request. The gate's chain and trust checks are unchanged. (D35) `unit`
- **Z66** v1 runs a step as today. Whether a v2 step runs inside the tool-shell sandbox is measured
  (`HX-Q-gate-sandboxed`) and decided per preset. (D35) `HX-Q-gate-sandboxed`
- **Z67** Stated limit: building a repository runs its build scripts as the user. (D35) `doc`

## 7. The review policy (#325)

- **Z70** A change's class is the union of the task's labels, a `class:` line in the task file, and the run's paths
  against the class globs. The operator's minimum classes cannot be `none`; the operator's override may fix a
  repository's globs. (D36) `unit`
- **Z71** A review's findings section is read strictly; one that cannot be read counts as no review. A MAJOR leads to
  a fix run and one follow-up review of the fix's delta (`--review-of <fix run>`), up to `rounds.major` under the
  ceiling; past it the launcher stops and reports. (D36) `unit`
- **Z72** A minor is filed as a task of class `minor` in the backlog source, never re-reviewed; with no source the
  report keeps it and the verdict says `minors: not filed`. (D36) `unit`
- **Z73** `LeanWorker pr-check [--base <ref>]` runs the full verify tier, then checks each required class for a
  finished review of the change's tip with no open MAJOR; a miss refuses (exit 2). The skill text forbids a pull
  request without a green check. (D36) `unit`, `doc`
- **Z74** A change pushed by hand gets `review: missing` or `review: major-open` in the result block, the summary and
  the wake. The merge is the forge's. (D36) `doc`

## 8. Harness cases, slices, issues

New cases: `HX-I4-child-metadata`, `HX-T-child-visible`, `HX-R-child-adopt` (slice 1, all of it first);
`HX-P1-floor-from-presets`, `HX-Q-gate-sandboxed` (slice 4). Each is red on the base and green on the head (H4). The
slices, their order, sizes and the operator's ruling per slice are 0002's D37; the issues are #320-#325 under #326,
and #127 stays open.
