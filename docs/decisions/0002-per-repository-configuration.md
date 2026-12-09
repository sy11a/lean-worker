# 0002. Per-repository configuration of lean-worker

- **Status:** ACCEPTED 2026-12-09 — the operator ruled Q1-Q10 as recommended (the word: "да, как по рекомендациям";
  the ruling also recorded on sy11a/lean-worker#326). The design is law; the Z-section folds into the runtime spec in
  slice 2. Draft v1, 2026-12-09 (epic #326, the design pass). Nothing is built yet: D1-D22 of
  [0001](0001-opencode-2-first.md) stand unchanged, and the slices build in D37's order.
- **Evidence:** the sub-issues #320-#325 and the ruling of 2026-12-07 on #322 (#277 folded in); the launcher as it
  reads a repository today (`LaunchRun.cs`, `ModelChain.cs`, `PriceBook.cs`, `GateTrust.cs`, `FloorV2.cs`,
  `WorktreeRun.cs`, `LaneDecisions.cs`); [../spec/opencode-2-runtime.md](../spec/opencode-2-runtime.md) (I4, I7, K3,
  R1, P1, P2, 8a, V3, W1-W3, section 13); 2.4.2's recorded API
  (`tests/LeanWorker.Harness/fixtures/2.4.2/openapi.json`) and its measurements (`MEASURED.md`); #380's notes.
- **Specification built on it:** [../spec/per-repository-configuration-draft.md](../spec/per-repository-configuration-draft.md),
  a sibling section to be folded into the spec at acceptance.

Each decision names the option taken, the reason, and what was turned down. The numbering continues 0001's.

## What a repository configures, and what it never does

**D23. A repository configures five things, all of them policy: where tasks live (#320), how work is placed in
worktrees (#321), which chain of models each role runs (#323), what verifies a change (#324), and which changes get
a review and how (#325).** #322 belongs to the epic and configures nothing: it changes where a worker run is shown
(D33).
*Why:* the operator's word of 2026-12-03 names what differs between repositories — where tasks live, stack, models.
What does not differ must not become a place where a floor is lower.
*Turned down:* a general settings file (every launcher option settable per repository).

**D24. The repository's files are untrusted input, the existing ones included. A repository that adopts the new file
gets the closed model; one that does not runs as today. [rule]**
*Today,* honoured as written: `.lean-worker/profiles.json` (lenient JSON, `Json.ParseLenient`; read from the runs
root, which #380 n6 lets be the cwd's own `.lean-worker`) gives the model chain, the tools, the budget, an
`allowedTools` that becomes the v2 floor's allows (P1), and a `gate` of free argv the launcher runs as the user,
outside the sandbox. `.lean-worker/prices.json` merges over the shipped and the operator's book (`PriceBook.Load`):
its `modelTraits.<prefix>.allowedTools` are added to the allowlist at launch (`PriceBook.ApplyTraits`; an empty prefix
matches every model), a second route to wider commands. The launcher already draws one line there — a key's route and
a quota's URL are dropped, "a project file travels with the repository" (`PriceBook.StripKeyRouting`). What else
protects the two files: which root is read (#373, #376), the hashes taken around a gate (`GateTrust`), the marker and
link scan at run end. A file at rest — committed by a hostile repository, or edited in a train's worktree between two
runs — passes.
*Adopting is exclusive.* With `.lean-worker/config.json` present a `--profile` launch is refused (exit 2: "this
repository configures roles; launch with --role"), and the repository's `prices.json` adds prices and model ids only.
There is no window in which two sources both widen. Without the file nothing changes, which is what keeps D2's tracks
untouched.
*One parser for every runtime.* The file is the launcher's, not a runtime's: v1, v2 and Claude read it alike, and a
refusal that needs no server applies on v1 from the first slice, so a hostile file does not pass on v1 what v2
refuses. W1's precedent (a new rule on v2 in phase 3, everywhere at phase 5) is for a *changed* key; this one is new,
opt-in, and read on v1 from the slice that introduces the file.
*Why:* a second parser for v1 is D1's own argument against two runtimes — every rule specified and tested twice.
*Turned down:* v2-only parsing; the file mandatory everywhere at once; both sources honoured side by side.

**D25. One strict file, `.lean-worker/config.json`, in the repository's `.lean-worker/` beside `project.md`, with one
optional section per area.**
*Why one file:* one strict document, one `schema`, one digest to pin (D27), one `config check`, one line in the skill's
setup.
*Why not per-key files:* five readers, five digests, five places where "absent" has to be defined; the sections are
independent keys already.
*Why not `profiles.json`:* it is lenient, keyed by launch profile, and already feeds the floor; adding policy areas to
a lenient file widens the surface a strict reader has to close.
*Against the v2-home rules:* the v2 home is closed to allow-lists (V3) and is not per-repository (one server per
machine, D3), and opencode's project config is off and stays off (V3). So the repository's settings are neither there
nor opencode's.
*Turned down:* a `.lean-worker/config/` folder of per-key files; a `lean-worker` key in an opencode project config.

**D26. The file is data, and the launcher translates it. No runtime reads it.** It names things — a preset, a stack,
a role, a `provider/model` — and sets numbers and enums. The launcher resolves every name against what it ships or
what the operator's files hold, and hands a runtime only the result: the session's create body, its own arguments, the
gate's spec, the wake, the backlog call. No value reaches a shell, a config file or the server as written; a name
nothing knows refuses (exit 2).

## Trust

**D27. Three classes of key, by what a hostile value could do: data is free, writes are registered, code is pinned.
[rule]**
- *Free (honoured from any repository's file):* a choice among what the machine already allows, and numbers under the
  operator's ceiling — role chains (each entry a model the machine knows, with a known limit, C5), review classes and
  rounds, the worktree policy, the stacks and their preset steps, a forge's read coordinates, a `files` backlog inside
  the repository. The most a hostile file gains is a costlier known model or a stricter policy.
- *Registered (honoured when the operator's registry has an entry for this repository):* a write that leaves the
  working tree — filing a finding, commenting on or closing a task on a forge. The entry records the one target
  approved (`owner/name`); a `backlog` naming another refuses. *Why:* a file a worker edited must not redirect the
  findings of a private repository (paths, quoted code) elsewhere.
- *Pinned (honoured when the entry holds the digest of the repository's code-class values):* anything that becomes
  code or a permission as written — an explicit verify step (argv the gate runs as the user), an explicit command
  pattern, an explicit step's network or host loosening. The digest is the SHA-256 of the canonical JSON of exactly
  those values; `LeanWorker repo trust <path>` prints each value it covers and writes the digest. So editing a chain
  asks for no re-pin, and adding or changing a command does: the pin model of D16 and V3, reviewed content accepted by
  its hash. *What the pin is:* the operator's visible consent to run the repository's commands as the user. It is not a
  sandbox — a preset that builds already runs the repository's build scripts as the user (D35), and on v1 the same
  user is the boundary (#244).

The registry is the operator's: `repositories.json` in the lean-worker config directory (strict, schema 1), written by
`LeanWorker repo add <path>` and `LeanWorker repo trust <path>`. On v2 no tool shell can write that directory
(`FloorV2.ProtectedFolders`); on v1 the pin is a check against accident. A repository's identity is its git common
directory's real path — every linked worktree resolves to the same entry, a nested or planted repository to another.
A key of the second or third class in a repository that lacks its entry is refused with the way to get it, never
ignored.
*Turned down:* trusting the file because the operator owns the repository (a worker edits the working tree, and a train
shares it); trusting the version on the default branch (a remote-tracking ref is worker-writable, as #376 found);
pinning the whole file (a chain edit would ask for a re-pin); code-class values in the operator's file only (it
splits one repository's settings over two places); signing everything (presets keep the common path free of the
operator).

**D28. Discovery and precedence. [rule]** The file is read from the workspace root that #373/#376's rule placed, and
only there: not from the runs root as such, not from the cwd's own `.lean-worker` (#380 n6 lets `profiles.json` come
from there; this file must not), not through a link. It is read once before any side effect (as the context line, C3),
its digest and hash go into the run record, a later gate round reuses the frozen values, and it joins the setup copied
into a worktree (`WorktreeRun.SetupFiles`).
Two orders, because "first set" and "may loosen" are not the same thing:
- *Lookup (the first tier that sets a value wins):* command-line option > the operator's override for this repository >
  the repository's file > the operator's machine-wide default > the launcher's built-in default.
- *Authority (no tier loosens the tier above it):* built-in defaults (the floors never; the rest only by a pull
  request) > the operator's override (which loosens a default only where a decision says so, with a reason, as D10's
  line above 40 %) > the repository's file. A number is the minimum of the tiers, a list a subset of those above, a
  chain holds only models the tiers above allow, an enum takes the stricter value.

A command-line option is a lookup tier, not an authority: in a repository with the file, `--max-budget-usd` above the
ceiling, `--allow` naming a pattern the effective allowlist lacks, `--tools` wider than the role's, `--permission-mode
bypassPermissions`, and `--no-gate` where steps are required refuse (exit 2) — the orchestrator that types them is
steerable by a worker's text (8a's accepted trade-off). Where an issue says "no silent default" (the backlog source) an
absent value is refused with the way to set it, on every tier.
*Turned down:* one order for both (it makes the repository's file an authority, or the operator's override unable to
tighten); the cwd and runs-root fallbacks of #380 n6.

**D29. Strictness: the file refuses, it never warns.** It is read with section 13's rule for the operator's files
(`StrictJson`): no comment, no trailing comma, no duplicate key at any level, `schema: 1`, and an unknown key at any
level is an error naming its path. A wrong type, an unknown preset, stack, role, model or lock, a number over a
ceiling, a path that is not relative and plain: exit 2 before any side effect (W6's "launch refused" row gains
"repository config"). Nothing is ignored but an absent file or section, and nothing is warned: a warning on stderr is
missed by an orchestrator that reads the result block, and an ignored key is a setting the operator believes is in
force. *A run that changes the file* — or `profiles.json`, or the repository's `prices.json` — *ends `out-of-scope`*,
as a run that changed git metadata does: the hash is taken before the worker and compared after it, whether or not a
gate runs (today the trust set is compared around a gate only). `LeanWorker config check [<path>]` prints, per key, the
effective value, the tier it came from (`cli|override|repository|machine|built-in`), the class it was honoured under or
why it was refused, and the digest. Every slice adds its rows to one hostile-repository pack in `tests/LeanWorker.Tests`:
for each class and each row of D30's table, a file that tries the forbidden thing and the refusal it must get.

## What a repository may and may not configure

**D30.** May, inside D27's classes: the backlog provider, its coordinates and label map; the worktree policy and the
pull-request unit; roles beyond the four and each role's chain, tools narrower than the machine's role table, and a
budget under its ceiling; effort; the stacks, their preset steps, order, parameters and tiers; the review classes,
rounds under the ceiling, and where minors go. May not, from any tier below the operator — and some not from the
operator either, where a decision forbids it:

| Fixed by | A repository cannot |
|---|---|
| P1, P2, 8a (D17) | widen the floor, the sandbox or the guard: it narrows tools, never adds a permission |
| V1, V3 (D16), #231 | accept a version or plugin, name a provider origin, carry a key, an endpoint, a quota URL or a model's traits (on v2 a provider exists only in the operator's config) |
| D10, C2-C5, #297 | set the reload line, a model's window or the compaction buffer (the buffer is recomputed from the host's line) |
| D13 (W1, W2) | turn the budget into a wrap-up signal; `wrapUpAt` stays refused |
| D6, I4, I5, D9, D15 | choose the track, the owner, a session's shape, where run records live, or the wake |
| D4, S4 (D16) | skip the server and version checks; a refused check (exit 8, 9) is never a fallback |
| D35 | remove a required verify step, or write a command the launcher runs |
| D36 | set a review class the operator makes mandatory to `none` |

## The five areas

**D31. The backlog source (#320): one adapter of three operations, `github` and `files` first, no silent default.
[rule]** The operations are `read` (a task id to its text, class, labels and the scope it declares), `file` (a finding
to a task with its triage class) and `link` (a change to a task: a comment, and the closing on merge). The verbs
`LeanWorker backlog next|show|file|link` are the only door; a `--task <file>` launch does not pass it and is unchanged.
Today the launcher reads one backlog: `status --lanes --decisions` lists `needs-decision` issues by starting `gh`
under its bare name with the repository root as its working directory (`LaneDecisions`) — harmless for a list; the adapter's
write door resolves `gh` as the wake resolves `msg-relay` (`WakeRelayPath`: absolute PATH entries only, outside the
repository), by argv and no shell, under the operator's own login. `files` is a folder of task files in the repository
(the inbox's format). With no `backlog` key the verbs refuse (exit 2) saying what to add and, for a forge, to register
the repository. Triage classes stay universal — reports, wakes and the skill text speak them — and a repository maps
each to its label. A `files` root is a plain relative path inside the repository; a forge is free to read and
registered to write (D27). A task's text from any source is what a task file's is today: the worker's input, never an
instruction to the launcher, never on a command line.
*Turned down:* inferring the provider from the git remote (a silent default, and the remote is worker-writable);
triage classes per repository (the reports would speak a different language per repository).

**D32. The worktree policy (#321): one mechanism, a named worktree that admits one run at a time. [rule]** An epic's
own worktree and a train's shared one are the same thing to the launcher: a worktree named by a key
(`--worktree-key <k>`, else the scope the adapter read), created from the base on first use and reused after. The
policy sets what a launch without a key gets (`checkout`: the workspace as it is, today's default; `task`: a run-owned
worktree that goes when it is left empty), the base ref, and the pull-request unit (`train`, the default, or `task`).
A worktree admits one run at a time: the launch takes a claim (an exclusive `flock` through `HeldFile`, as I3's track
lock) and a second launch on the same key refuses as busy (exit 2). Parallel is between keys, never inside one: two
workers in one tree would have the gate judge a tree another worker is changing. A train is declared by its key,
never inferred from a dependency graph (the graph is data the task and the backlog control, and a task would place its
successor's worktree). A run in a shared worktree is judged on its own delta: the write scope's before-and-after
snapshots already tell a run's changes from the dirty tree it started in (`WriteScope`), and a git-writing run lands
its commit by compare-and-swap on its launch sha (`GitImport`). A failed task holds the train: the next launch on that
key refuses until it names the failed run (`--after <run>`), recorded in the new run; the launcher never resets a
worktree (a reset throws away the predecessor's work, the train's point). The sweep removes a keyed worktree when its
branch is merged and no run holds its claim — never by age while the train is open; `checkout` keeps today's
`sweep-worktrees` rule (clean, landed, unused, three days old).
*Turned down:* parallel runs inside one worktree; inferring the train from dependencies; an age-based sweep for a
train; an automatic reset on failure.

**D33. Worker runs attached to the orchestrator's session (#322), and #277 as it bears here. [rule]**
*#277 stays as decided (2026-12-02) and built:* the guard's pass-through is for a root orchestrator session only (P2,
8a). A worker attached as a child is on the worker path — guard, sandbox, floor, one-call lock — which is what a worker
must be. Measured (`HX-277-child-guarded`): a child that inherits an orchestrator's metadata is refused every tool. The
parent link is a relation for showing a run, never an exemption.
*What 2.4.2's recorded API says,* read for this design: own `metadata` and `permissions` are kept ("child sessions
inherit the parent's ... unless you pass your own"); the create's `location` is ignored with a `parentID` — a child is
made at its parent's location, and there is a `POST /api/session/<id>/move`; each time a child finishes running it
sends its last reply to the parent as a `<background-result kind="subagent">` message and wakes the parent; and `PATCH`
takes `title`, `metadata`, `permissions` and `archived` — nothing re-parents a session.
*The last two are the real cost.* The wake is D15's: one message with the verdict, the exit status and the report path,
none of the worker's text. A child's end would wake the orchestrator a second time and put the worker's own report —
text the launcher fences as claims to verify — into the session that holds the server password. And a successor cannot
adopt its predecessor's children.
*So it is a measurement first (H4, D19), and each case is a gate:*
- (m1) `HX-I4-child-metadata`: a session created with `parentID` and the launcher's own `metadata` and `permissions`
  reads back with exactly those; after the move its directory is the run's worktree and its floor is still the
  launcher's array. A miss means an attached worker is impossible on 2.4.2.
- (m2) `HX-T-child-visible`: what arrives in the parent at a child's end (its text and size), whether it starts a
  turn, and how many turns one run costs beside K3's wake; by hand in the isolated home, what the TUI shows for a
  running child and at its end (a case cannot start the TUI).
- (m3) `HX-R-child-adopt`: what archiving a parent does to its running child — it goes on, it is interrupted, and where
  the lists and the view show it after.
*The design if the gates hold:* the launcher creates the session with `parentID` = the live owner's session id (K3's
lookup: the not archived root with the owner's track and the highest generation), moves it to the run's worktree, and
confirms id, metadata, directory and floor as L1 does before the client starts; a miss archives the session and refuses
(fail closed, as #364's pack does). With no live owner session (a Claude orchestrator, a track not yet started) the
worker is a root session as built and the summary says so. I4's metadata does not change; K3, R1 and the reload
plugin's scan look at roots and are untouched; C1 counts the run's own session, so a child's tokens never reload its
parent; `status` finds workers by the run index and by `parentID`. At a succession the predecessor is archived as built;
if (m3) shows that archiving stops or hides a running child, the archive waits for the track's running workers, each
bounded by its own timeout, and the handoff names them. K3's stays the wake.
v2 only; the Claude Code side is designed separately, as the issue says.
*If a gate fails:* #322 closes as measured on 2.4.2, with the evidence; workers stay root sessions and the
orchestrator's interface is `lw status --watch` (D7) and the wake (D15). Nothing is weakened for the view.
*Why first:* it is the ruling's order and the one slice that is pure measurement; it needs no config, so it starts
while this draft is ruled on; and if it holds, its answer fixes where a worker session sits before roles (D34) put
anything on worker runs. It is phase 3 — the v2 runtime the pilot's orchestrator runs on (D21).
*Turned down:* progress posted into the orchestrator's session as messages (each one wakes it, K5); a plugin that
exempts an orchestrator's children (it reopens what #277 closed).

**D34. Roles and chains (#323): roles are first-class, the fallback has one meaning, and it is reported. [rule]**
`code`, `tests`, `review` and `research` are built in and a repository may add roles; a launch names one (`--role
<name>`, else `code`), and the role is written to the run record (`summary.json`'s `role`), not to the session: I4's
metadata stays as built. A role has an ordered chain; an entry is `provider/model` (the runtime by today's policy:
`--runtime`, then `runtimeByProvider`, then the role's `runtime`, then the provider's default) or `{runtime, model}`.
*Where:* a role's tools, command patterns, permission mode and budget ceiling are the shipped `roles.json` (next to the
launcher, changed by pull request; the operator's copy in the config directory replaces a role wholesale —
`provider-origins.json`'s pattern, #231). No chain is built in: a role's chain comes from the repository, else from the
operator's machine-wide file, else the launch refuses (exit 2). A repository narrows tools and budget; its chain may
name any model the machine knows with a known limit (C5).
*The rule:* the launcher runs the first entry that is available; an entry is unavailable when it has no known limit,
its provider's quota has no headroom (`Quota.Headroom`), it has no key, or its runtime cannot run it — all known before
any side effect. Today's two softenings stay and are kept visible: a quota read that fails assumes headroom (noted),
and a chain whose entries are all over their threshold runs its last (noted). Each skip is a note, and the result
block's `model:` line and the wake name the model that ran and why (`fallback: a -> b: <reason>`).
Never a fallback: a refused server or version check (exit 8, 9 — a broken server is loud, and a silent move to a
costlier plan would hide it), a failed gate, a poor report, a permission denial, the budget cap, a wrap-up; a change of
model after a failure is the orchestrator's explicit act on the `escalate:` line. Mid-run, a quota refusal hands the run
to the next entry: that is #127, open (spec 15); this chain is what #127 will read, and nothing here builds the
hand-over.
*Constraints the launcher enforces* (each read from run records, exit 2): a run keeps its role (`--continue-from` across
roles refuses); where test paths are declared, a `tests` run writes only those and a `code` run none of them
(`out-of-scope`); with `roles.tests.family` set (a `family` on a provider in the shipped and the operator's price book —
a new key, which a repository's file cannot set) the `tests` chain must satisfy it, and a chain that cannot refuses
rather than fall back out of it; with `review.crossFamily` set, `--review-of <run>` refuses a reviewer of the coder's
family. The order of roles in a workflow, research before code, who plans: policy, in the skill text.
*Turned down:* roles as profile names (today's convention, in the orchestrator's instructions, which the launcher can
neither see nor enforce); a role in the session's metadata (a strict shape the guard reads, changed for a label);
falling back on a failed gate (it hides a model that cannot do the work).

**D35. The verify pipeline (#324): presets first; a repository adds steps, never removes them. [rule]** A preset is
data the launcher ships (`verify-presets.json` next to the launcher, changed by pull request and unit-tested): its argv
template, its tiers (`fast`, `full`), an affected-only form or none, what a failure means (`blocking`, `warning`), how
its report is read (as the gate spec reads one today), the command patterns it implies, and the lock and sandbox its
step needs. Shipped families: `dotnet` (build, test, format) and `rust` (`fmt --check`, `clippy`, `test`, `deny`). The
operator's copy adds families and presets — this repository's `sy11a-lint`, `sy11a-arch` and `sy11a-test` are the
operator's, not the stack's — and names the machine's locks (here the `dotnet-lock.sh` wrapper), applied by family.
A repository declares its stacks (one or several) and its steps `{preset, ...parameters}`; parameters are narrow and
validated (a project path relative to the root, a base ref). The effective pipeline is the stacks' required set, the
operator's additions and the repository's steps; only the operator waives a required step, with a reason. An explicit
step (`{command: [argv]}`) is of the pinned class (D27) and is what a stack without presets needs. Where a stack has no
affected-test tool the repository may give a path-to-unit map for the fast tier — a narrowing of that tier only; the
full tier always runs everything. One reader serves both doors: `LeanWorker verify --tier fast|full [--base <ref>]` is
what the gate runs after a worker (fast, with its rounds) and what `pr-check` runs before a pull request (full); the
gate's chain and trust checks are unchanged. *The allowlist follows from the same file:* the worker's command patterns
are the presets' implied ones (through the lock, where one is named) plus the role's, derived by the launcher — the
worker can run what verifies it, and nothing a repository wrote. v1 runs a step as today (host, the frozen PATH, the
trust checks). Whether a v2 gate step runs inside the tool-shell sandbox is measured (`HX-Q-gate-sandboxed`: a
restore needs the network and the package cache) and decided per preset. *Stated limit:* building a repository runs its
build scripts (`Directory.Build.props`, `build.rs`) as the user; that is so today, and presets fix which commands run,
not what a build executes.
*Turned down:* fully explicit steps for everyone; presets a repository may edit (an edited preset is an explicit step);
presets as compiled code (the operator could not add a stack without a pull request).

**D36. The review policy (#325): the class is a union, a MAJOR gets one follow-up, and the launcher refuses at its own
door. [rule]** A repository sets the classes that get a review (`security`, `concurrency`, `all`, `none`), the rounds,
and where minors go; the chain is the `review` role (D34). A change's class is the union of three sources, any one of
which is enough: the task's labels, a `class:` line in the task file, and the paths of the run's own delta against class
globs the repository declares — a class missed is a review missed. The operator's machine-wide minimum cannot be set to
`none` by a repository, and the operator's override may fix a repository's globs. A review ends with a findings section
the launcher reads strictly (MAJOR and minor, each with file:line); one it cannot read counts as no review. A MAJOR
leads to a fix run and one follow-up review of the fix's delta (`--review-of <fix run>`), up to `rounds.major` under the
ceiling; past it the launcher stops and reports, as the gate's `maxRounds` does. Minors are filed, not re-reviewed: each
becomes a task of class `minor` in the backlog source; with none, the report keeps them and the verdict says
`minors: not filed`. *Enforcement:* `LeanWorker pr-check` — the pre-CI check — runs the full verify tier, then for each
required class a finished review of the change's tip with no open MAJOR, and refuses (exit 2) at a miss; the skill text
forbids a pull request without a green check. A push made by hand gets `review: missing` or `review: major-open` in the
result block, the summary and the wake; the merge is the forge's, where the operator may require the check's status
through the adapter. *What it is not:* a process rule, not a trust boundary — it decides what the orchestrator must
order, and a model review does not make a change safe.
*Turned down:* enforcing at the git-copy import (#234: the review needs the change on its branch first); class by
labels alone (a repository without labels would never review).

## How it is built

**D37. The order: #322's measurement now; the config model; then #323, #324, #325 before the pilot; #320 and #321
after it. [rule]** The ruling's order, with what each slice stands on:

| # | Slice | Stands on | Harness first (H4) | Size | The operator rules |
|---|---|---|---|---|---|
| 1 | Worker runs attached (#322, #277) | nothing | yes: m1-m3 before any launcher change (D33) | S to measure; M to build if the gates hold | Q5 |
| 2 | The config model (no issue of its own: the file, the registry, `roles.json`, `verify-presets.json`, `config check`, the hostile-repository rows) | — | no (`unit`) | M | Q1-Q4 |
| 3 | Roles and chains (#323) | 2 | no (`unit`) | M | Q6 |
| 4 | Verify pipeline (#324) | 2, 3 | two: the floor built from a preset's patterns; a step in the sandbox | L | Q7 |
| 5 | Review policy (#325) | 2, 3 | no (`unit`) | M | Q8 |
| — | the pilot (D21) | 1-5 green | | | |
| 6 | Backlog source (#320; the `files` provider earlier if Q8 says so) | 2 | no (contract tests against a stub forge) | L | Q9 |
| 7 | Worktree policy (#321) | 2 | no (real git in `unit`) | L | Q10 |

S: one pull request, unit tests. M: two or three, one spec section. L: more, several sections or a plugin, or a
measurement first. #323 precedes #324 and #325 because a role's tools and the reviewer chain are roles; #324 precedes
#325 because the pre-CI check reads the pipeline. #320 and #321 are independent of each other (the worktree key is
explicit): either order after the pilot.

## Decision requests

Each is **[rule]**; the recommendation is what this draft builds on.

- **Q1. The file (D25).** One strict `.lean-worker/config.json`, per-key files, or `profiles.json`?
  *Recommend:* one file, for the single reader and the single digest.
- **Q2. The trust classes and the registry (D24, D27).** Data free, writes registered, code pinned by a digest of the
  code-class values; identity by the git common directory; adopting is exclusive (no `--profile`, the repository's
  `prices.json` adds prices only). *Recommend:* accept. *Separate:* extend the `prices.json` strip (traits, billing,
  quota thresholds) to every repository at phase 5? *Recommend:* yes, with W1's refusal.
- **Q3. Precedence (D28).** Two orders; a command-line option is under the ceilings in a repository with the file.
  *Recommend:* accept — `--allow`, `--max-budget-usd` and `--no-gate` are typed by a steerable orchestrator; the
  operator widens through the override file.
- **Q4. The v1 stance (D24).** One parser for every runtime, opt-in per repository. *Recommend:* accept.
- **Q5. #322 (D33).** Are m1-m3 the gates, and is the fallback (root sessions, `status --watch`, the wake) accepted
  when one fails? K3's wake stays and a second turn per run closes the issue? *Recommend:* yes to all; the guard stays
  root-only whatever the harness shows.
- **Q6. Roles (D34).** No built-in chain; today's two softenings stay; a `family` key on a provider (shipped and
  operator's book only); the four named constraints enforced, the rest policy. *Recommend:* accept.
- **Q7. Verify (D35).** Presets as shipped data, the operator's file for its own tools and locks; a required set a
  repository cannot remove; the sandboxed gate step measured in slice 4 and built later. *Recommend:* accept.
- **Q8. Review (D36).** Refuse at `pr-check` and report elsewhere; class by the union; a forge status only if the
  operator asks. #325 lands before #320 yet files minors into a backlog: pull the `files` provider forward (S) or
  accept `not filed` until #320? *Recommend:* accept; pull `files` forward — it is the no-forge backlog itself and
  needs no registration.
- **Q9. Backlog (D31).** `github` and `files` first; classes universal with a label map; no silent default — a
  `--task` launch is not refused. *Recommend:* accept.
- **Q10. Worktree (D32).** One mechanism: a named worktree, one run at a time; one pull request per train; a failed
  task holds the train until acknowledged; the sweep on merge. *Recommend:* accept.

## Ruled (2026-12-09)

The operator's word: "да, как по рекомендациям" — Q1-Q10 accepted exactly as recommended. Two specifics carry the
ruling's detail: **Q2** — the `prices.json` strip extends to every repository at phase 5, with W1's refusal; **Q8** —
the `files` backlog provider is pulled forward (slice 5, size S) so review minors file from the first day. D37's
order stands: slice 1 (#322's m1-m3 measurement) starts now, while the packs' train finishes.

## Left to the harness, not decided here

1. Whether 2.4.2 keeps a child session's own metadata, permissions and (after a move) directory (D33, m1).
2. What a child's end puts into its parent and how many turns it starts; what the TUI shows (m2).
3. What archiving a parent does to its running child (m3).
4. Whether a gate step (a `dotnet` build with a restore) runs inside the tool-shell sandbox (D35).
