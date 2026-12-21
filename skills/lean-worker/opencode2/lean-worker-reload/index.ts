// lean-worker-reload: the opencode 2 reload plugin of a lean-worker orchestrator (spec R1, R2, C1, C2, C3, C5; plan
// P3-12, part 1 of #196). A package folder (package.json `main`), installed by `LeanWorker opencode2 install` into
// <v2 home>/plugins/ and pinned by its folder hash (V3), exactly as lean-worker-guard. It imports only node: modules.
// `opencode2 orchestrator` refuses unless the server's version entry pins it and GET /api/plugin lists it active. It
// registers only the hooks of HOOKS, each checked against KNOWN_HOOKS first (2.4.2's session hooks accept any name
// silently, HX-M7-plugin-api).
//
// Which sessions: root sessions (no parentID) whose metadata.role is "orchestrator". Every other session is untouched:
// no check, no steer, no refusal (the guard owns workers). A session is classified only from a real answer (an object
// whose id is the session's and whose metadata is an object, or absent or null: #284 n5, a plain session, remembered
// as "other", but only when the session is not known as an orchestrator: for one that is, a plain answer is a failed
// read and never makes it "other"; a plain answer from ctx.session.get counts only when GET /api/session/<id> answers
// plain for the same id too); anything else is a failed read. A failed read of a
// session not known as an orchestrator is not acted on, and a line goes to the log (stderr, which the unit's journal
// keeps); it is never refused for that. A failed read of a session known as one (its role remembered as one, or a state of
// it written by a check; a state the event subscriber made never counts) blocks it with cause session-read and one steer, as the other fail-closed causes (review M3).
//
// What it reads: the session (ctx.session.get: parentID, metadata.role, metadata.handoff, location.directory, model);
// from the environment only LEAN_WORKER_BIN (the launcher) and LEAN_WORKER_CONFIG_DIR (the operator's lean-worker config
// directory), both set by the unit (plan G18), and LEAN_WORKER_RELOAD_WAIT_SECONDS (R4's two waits, 10.); once at setup
// (#298) the operator's home (os.userInfo() under node, /etc/passwd under Bun) and <config dir>/runtime.json's
// opencode2.passwordFile (only that key); <v2 home>/.config/opencode/service.json ({port, password}) for
// GET /api/model and GET /api/session/<id>/message. The password goes only into those calls' Authorization header:
// never into argv, the log, a steer or an error text. Every server answer is bounded in size and time and read field by
// field (a field of the wrong type is a failed read).
//
// What it does:
// 1. R1, the step: the check reads the session's messages through the server newest first (#281: GET
//    /api/session/<id>/message?order=desc, MESSAGE_PAGE per page following cursor.next, every message checked for
//    order by time.created across pages as the launcher's OrchestratorReads; at most MAX_MESSAGE_PAGES pages,
//    MAX_READ_BYTES in all, within READ_TIMEOUT_MS in all), stopping at the page that holds the step. A page out of
//    order, or a check where the reloadFailed marker decides (no reloadFailed in the metadata, the session at its line
//    or this step at or over it), reads the whole history instead (order=asc, the same caps, as the launcher's L3
//    re-read; past the caps: step-read). The drives, the successor reads and R5 read the whole history. The step is the newest finished assistant message
//    (type "assistant", an id, a finish, as SessionFollower.Finished): its five fields (C1: input, output, reasoning,
//    cache.read, cache.write; never the session's cumulative tokens), valid only as the launcher's ValidTokens takes
//    them (each a finite non-negative number) and read as StepTokens reads them. One whose fields are all zero keeps the
//    last fill (C6): the newest earlier finished one with a positive field is taken. No finished assistant message yet:
//    no check (the first call). The event stream does not decide the step: session.step.ended reaches the subscriber
//    asynchronously, after the next call's context hook may already have run (HX-R2-handoff-asked on 028af64).
// 2. The cache: ctx.event.subscribe is iterated (HX-M7-plugin-api: an async iterable of every server event); each
//    session.step.ended with valid tokens and an assistantMessageID keeps that message id and its five fields for its
//    session. A check uses them only when they name the same message its read found newest, never instead of the read.
//    The subscriber never awaits anything and never throws out; a session whose role is not known yet is recorded
//    apart (#278: its own map of MAX_SESSIONS, the oldest dropped first; never a state) and its role looked up beside
//    the loop (an orchestrator's record then moves into its state, a non-orchestrator's is dropped). At most
//    MAX_SESSIONS orchestrator states are kept, the least recently recorded unblocked one dropped first; a state
//    dropped during its own check has the check's result written into the session's current state. A stream that ends or fails is subscribed again
//    after 1 s, doubling to 30 s.
// 3. R1, the check: ctx.session.hook("context") runs before every agent model call. For an orchestrator: fill = the
//    step's sum / min(limit.input, limit.context) of the call's model (else the session's), the limit from
//    GET /api/model?location[directory]=<the session's directory> (a known limit cached per model and directory for the
//    plugin's life; an unknown one asked again on the next check); the line from
//    `$LEAN_WORKER_BIN context-line --model <provider/model> --json` (an argv array, no shell; its resolved.line, and
//    resolved.window, the divisor when GET /api/model lists no limit: #280, ModelLimits.Resolve's precedence),
//    cached per model and run again when either context-line.json (the user's in LEAN_WORKER_CONFIG_DIR, the shipped one
//    beside the launcher) changes inode, size, mtime or ctime. The message read, the line and the limit run side by side.
// 4. Fail closed (C3, C5): an invalid context-line.json (the command's non-zero exit, or an answer without a line), a
//    LEAN_WORKER_BIN or LEAN_WORKER_CONFIG_DIR that is not an absolute path, an unknown limit (absent or 0, a model that
//    cannot be named, GET /api/model failing), or a step that cannot be read (the message read failing, timing out,
//    too large or of the wrong shape, or the newest finished assistant message without valid tokens: cause step-read)
//    blocks the session's tools and steers once per cause and session saying why; a check that finds the cause gone
//    unblocks (a later break of the same cause blocks again, without a steer: m6). A read with no finished step is not
//    checked against the line and the limit: for a session whose state had a step it is a step-read failure (m1);
//    otherwise (the first call) it lifts only a step-read or a session-read block (#284 n3), and any other cause
//    stays. A session reverted before its first finished step, or with only zero-token steps, stays step-read (n4).
// 5. R2: at fill >= line the session is at its line for the rest of its life (one generation is one session; P3-13's
//    succession or R4 ends it): one steer, once per session, naming metadata.handoff and asking for the handoff written
//    there, its first-level `Succession: continue — <one line>` / `Succession: none` declaration (R7 slice 5), and the
//    turn ended. A session without a usable handoff (a non-empty absolute path with no `..` part and no
//    control character, whose real path is not inside /proc, /sys, /dev, the v2 home, ~/.ssh, ~/.gnupg, ~/.aws,
//    ~/.docker, ~/.kube, ~/.config/gh, ~/.config/opencode, ~/.local/share/opencode, ~/.nuget or
//    ~/.local/state/lean-worker and is not ~/.netrc, ~/.git-credentials or the server's password file; `~` both the
//    passwd entry's home (M1: HOME is the v2 home in the server; an unknown passwd home refuses every handoff) and
//    $HOME: #298, defence in depth; an existing regular file at it, links followed, with a link count other than 1: m3)
//    is blocked all the same, and its steer names the missing key; R3 and R5 never read it. Their read checks the opened
//    file again: its real path (/proc/self/fd/<fd>) on the same list, its link count 1.
// 6. The block: tool.hook("execute.before") throws for every call of a blocked session (the throw reads as
//    session.tool.failed {type: "unknown"}), except a read, write or edit naming exactly one path, with no `..` part,
//    whose real path (the deepest existing ancestor resolved, as the guard resolves it) is the handoff's and whose
//    handoff passes 5.'s checks again at that call (m3: a link placed since the check, a hard link). A session with
//    no usable handoff allows nothing. A session with no state whose role is not known as "other" (after a plugin
//    reload or a server restart, the state is gone) is checked first: execute.before awaits its session read and one
//    check (one per session at a time, at most PROBE_TIMEOUT_MS) and then decides; a session that proves to be an
//    orchestrator but whose read or check failed is refused (M2). A session with a state awaits only a reloadFailed
//    marker post in flight in this process (#328 m1, at most API_TIMEOUT_MS) before it adopts that decision.
// 7. The steer: ctx.session.synthetic({sessionID, id, text, delivery: "steer"}). The key is the cause ("line" at the
//    line, else the fail-closed cause): each is steered at most once per session (the episode of a failure goes to the
//    log only, m6). The id is deterministic, `msg_lw` + the first 24 hex of SHA-256(sessionID + "\0" + key), so every
//    instance of the plugin and every retry sends the same id (M2). What keeps a steer from reaching the session twice
//    is the server: `synthetic` dedupes by id (MEASURED HX-R2-steer-repeat: the same id posted twice, both answered
//    200, is delivered once and starts one execution, to an idle session and during a turn). A key whose id is already
//    among the ids of the check's message read is marked steered and not sent; that skip is only an optimisation and
//    covers only a steer already delivered: a steer still queued (the call after the crossing step held) is not in the
//    message read (MEASURED HX-R2-steer-visible), so after a reload or restart it is sent again and the server's
//    dedupe drops it. The text is kept per key until a call answers. A call is in flight per key; it is not awaited by
//    the check (MEASURED HX-R1: a steer sent from the context hook reaches the next model call, not the one the hook
//    precedes, so waiting only delayed the call, m3). A call unanswered after STEER_WAIT_MS is logged and counts as
//    unanswered: the id is kept, the mark cleared, and the next check sends the same id again (m5), safe by the
//    server's id dedupe. A failed call is sent again, with the same id, on the next check.
//
// P3-13 (#196 part 2; #279, #282, #283):
// 8. R3, the trigger: a session at its line (blocked, no reloadFailed) whose handoff was written and whose turn then
//    ended. Written: a write or edit of exactly the handoff path seen in tool.hook("execute.after") with status
//    "completed" (the measured success status; any other status is not a write, #289), or, from the message read (what survives a reload), a tool part of an assistant message after the
//    crossing step (the first finished step whose fill reached the line; the line steer's message when the fill cannot
//    be recomputed) with that name, state.status "completed" and the handoff path. Ended: a session.execution.* end
//    event after the write, or an `idle` message after the write in the read. And the file reads back non-empty
//    (MAX_HANDOFF_BYTES at most, a regular file). Until then the session stays blocked.
// 8b. R9's arbitration (the plugin-obligations slice, #491): the spawn HOLDS for the config-bounded window after the
//    handoff write and turn end (LEAN_WORKER_RELOAD_HOLD_SECONDS, 90 s = three of the tick's 30 s cadences by
//    default; the invariant tick latency + ride-out < hold refuses a smaller window, holdOf; and a CONFIGURED hold
//    at or above R4's wait is refused too — it would park successor-create mid-window, so the decision waits one
//    tick cadence past the hold, loudly logged, 10.) — a spawn gate that sets
//    no clock R7 reads — and while a staged boundary (the session row's `revert`) holds it; a held drive decides NO
//    `no-handoff` park. EVERY drive and check read tests R9's revert detection first: the COLLAPSED-LISTING signal
//    (the history emptied, or the oldest-row id changed, whatever its type, from the life the state was built for —
//    the anchor recorded at the state's build, the one-row fetch on a newest-first check read) while `atLine`/`step`
//    was set. Detected, the life's state is cleared EXACTLY (clearLife: atLine+lineSince, step+fill, failure, the
//    steer keys' steered/pending/inFlight, writeSeq/endSeq/written, crossingCreated/steerCreated, and the shared
//    decided/successor marks with the #304 clocks) and rebuilt from the new read. At expiry, before spawning, the
//    declaration gate reads the handoff's first-level `Succession:` line through the #298 safe-read: `continue`
//    spawns; `none`, a missing or malformed line spawn nothing, the drive ends with no `no-handoff` park either
//    (gateDown). The steer keys — line, fail causes and the reloadFailed marker — salt with the life's oldest row
//    (saltedSteerId, R9 (a); the verb's dual-shape read matches both shapes), one steer per LIFE.
// 9. R3, the succession (drive(), one step per call, every step decided from what the server holds): the successor's
//    id is `ses_lw` + 24 hex of SHA-256(`<track>/<run>#<generation + 1>`) of the predecessor's metadata, so a reload,
//    a second plugin instance or a retry finds the same session. A predecessor whose metadata has no track, owner, run
//    and integer generation (track and owner as the launcher's OwnerKeys.ValidTrack, run as its OwnerKeys.RunId, #293)
//    is R4 successor-create at the trigger (before it, it stays blocked as at its line). Absent
//    and triggered: POST /api/session {id, metadata: {track, role: "orchestrator", run, owner, generation + 1, handoff,
//    predecessor}, location: {directory}, model, agent} (model {id, providerID, variant} and agent from the predecessor's
//    newest finished assistant message, else from the predecessor session; each left out when neither names one, and
//    left out, with a log line, when the one named is not a MODEL_NAME with `/`-parts of at most 200 characters or an
//    agent that is not a plain name of at most 200 characters, #294; an existing id is answered unchanged, I4), confirmed with GET /api/session/<id> (id, those keys, the directory); a
//    failed create or confirmation is tried again on the next drive, CREATE_ATTEMPTS in all. Present: it must be this
//    predecessor's successor; it is prompted by ctx.session.synthetic with the fixed id steerId(successor,
//    "succession") (delivery "steer"; to an idle session it starts one call, HX-K5 a) until its message read lists that
//    id (the predecessor's reloadFailed re-read before each post and before the create POST); while the read does not
//    list the prompt the drive ends after its post attempt (M2). Then the drive waits for its first finished assistant
//    message after the prompt in the read (not the event alone); one whose finish is "error" or that carries an error,
//    or an `idle` message with outcome "failed" after the prompt and before it, is a failed step. Then the predecessor
//    is archived (PATCH /api/session/<id> {archived: true}, confirmed by GET: time.archived); once that step was seen
//    (firstStepSeen, a succession mark every instance shares, M1') no failed drive decides a cause, and each drive goes
//    straight to the archive, retried with no clock and no successor message read (M1, n5), after one read of the
//    successor (#305: 404, archived or not this predecessor's: successor-create as a failed confirmation, nothing
//    archived; the read failing: nothing archived, the next drive tries again). A step counts only by tookStep (#301:
//    the first finished step after the prompt, no failed idle before it, not itself a failed step), in afterCreate,
//    overdue's re-read and the sweep alike.
// 10. R4: no-handoff (FAILURE_WAIT_MS after the crossing message's time.created, #292, when a read lists it; else the
//    line steer's time.created when the read lists it, else the time this instance saw the line; with no trigger and no
//    successor), successor-create (CREATE_ATTEMPTS failed, or a
//    session holds the successor's id that is not this one's successor), successor-first-step (no finished step
//    within FAILURE_WAIT_MS of the successor's time.created, or a failed one). The wait is FAILURE_WAIT_MS, or
//    LEAN_WORKER_RELOAD_WAIT_SECONDS of the server's environment (an integer 5..600; anything else is the default and
//    a log line), and it must outlast a CONFIGURED hold (8b): with the hold at or above the wait, overdue's
//    successor-create decision waits one tick cadence past the hold (loudly logged at the setup), else a drive
//    failing mid-window parks successor-create before the spawn's window closes. A drive
//    whose read fails (the predecessor, its messages, the successor or its messages) counts against
//    the clock of where the succession stands: successor-first-step from the successor's time.created once it was
//    confirmed, successor-create from the trigger once seen, no-handoff from the line steer before; past it that cause
//    is decided as above, so a server that keeps failing a read never holds the session blocked for longer. The hooks'
//    marks alone start successor-create's clock (m5). no-handoff only after the successor's id read answered 404: a
//    failed read of it throws, and overdue re-reads it first (found: on as after its create; failing: nothing until
//    twice the wait, M3 a). successor-first-step by a failed drive only after overdue re-read the successor's
//    messages: a step after its prompt sets firstStepSeen and decides nothing; the re-read failing: nothing until twice
//    the wait (M1' b) and until the wait has passed since the later of the successor's time.created and the first
//    failed re-read in this process (rereadFailedAt, #302: after a server restart two failed reads alone decide nothing).
//    The clocks and firstStepSeen are succession marks in a map under a registered Symbol of
//    globalThis, shared by every instance and every reload in the server process (M1' a). A session at its line anew
//    whose marks hold no successor, no decided cause and no sweep gets its clocks reset (#304). After the last failed create
//    a successor read goes on with it (m4); a session read as a non-orchestrator loses its state and block (M4). On
//    any (#290): first the reloadFailed marker, a synthetic steer with the life's salted id (saltedSteerId with
//    FAILED_KEY, 8b; the plain steerId(predecessor, "reloadFailed") before R9 (a)) and a fixed text naming the cause (bounded; a failed post is logged and the session unblocked all
//    the same; #328 m1: while it is in flight a shared "posting" mark keeps every other caller in this process from
//    adopting the decision first); then the predecessor is unblocked; then its metadata is re-read and written whole with reloadFailed
//    {at (ISO time), cause} (ctx.session.update replaces the metadata, HX-M7-plugin-api; PATCH /api/session/<id>
//    {metadata} when it fails), confirmed by a re-read (#299: a key other than reloadFailed changed between the read
//    and the confirming read is a concurrent writer's: merged, its value kept, and written again, 3 writes at most,
//    then logged and the last confirmed state kept; #329: any confirming read, or the read at entry, showing another
//    reloadFailed keeps the earlier by `at` (theirs never written over when earlier, a merge carries it; ours written
//    again when theirs is later), both logged once, every line naming the value read), and tried again on the next
//    drive until it holds. #328 m2: a marker found with no reloadFailed in the metadata and no decided mark is taken
//    over as this instance's write (cause matched from its text, else step-read; `at` its time.created). No line block
//    and no line steer for the rest of its life, also after a reload: a session whose metadata has reloadFailed, or
//    whose message read lists the marker's id, is never at its line and never succeeded. No retry of the succession. The sweep (n1, n3): after any R4 (this
//    instance's own cause, or another's reloadFailed read by a drive, a check or the archive's re-read), a shared
//    "sweep pending" mark keeps the predecessor driven, unblocked, until a read shows its successor at 404, not its
//    successor, archived, or with a finished step after its succession prompt (kept: a log line names both
//    orchestrators, which may then both be live; status shows both, K3 wakes the higher generation); a successor
//    created unprompted, or prompted without a step that counts (#301), is archived (PATCH {archived: true}, confirmed
//    by a read) and then interrupted (#300: POST /api/session/<id>/interrupt, HX-T3-states; bounded, a failure logged,
//    and then a running first step finishes in the archived session). A predecessor read at 404 settles the sweep, and
//    so does its deadline, 2x the wait after this process first ran it (sweepSince, #303), with a log line naming
//    what was still open; neither unblocks nor archives anything. A
//    failed sweep is tried again on each drive; the timer and the scan drive a pending sweep (the scan also when the
//    metadata says reloadFailed), and a check that unblocks on reloadFailed kicks a drive. One cause per succession
//    (fix 4): the decided {cause, at} is a shared succession mark set with the sweep's by every decision (fail,
//    abandon, a check's and the archive's re-read); an instance holding the predecessor at its line adopts it at once
//    (its tool guard, a check, a drive before any read or sweep): unblocked with that cause, the same {cause, at} kept
//    as its own write (retried by whichever instance drives while the metadata lacks reloadFailed), never a second
//    cause. A failing write never holds the sweep back; a failing sweep never keeps an instance blocked.
// 11. #279: while no successor exists, a drive whose read shows the turn ended (the newest message an `idle` one) and the
//    line steer's id not listed posts the line steer again with the same id (the life's salted line id, 8b; to an idle
//    session it starts one call),
//    at most once per REPOST_WAIT_MS per instance; listed means delivered, nothing to do.
// 12. R5: session.hook("compaction") gets the compaction model request (sessionID, model, system, messages, options,
//    agent, tools: HX-M7-plugin-api d). 2.4.2 ignores a `summary` set there: the summary model call still runs, and the
//    handoff reached neither that call nor the messages (HX-R5-compaction-backstop on 0067f4f). So for an orchestrator
//    whose handoff file reads back non-empty (MAX_HANDOFF_BYTES at most, as R3's read-back) and whose current contents
//    are its own write (#289, M2: this session's last completed write or edit of the current handoff path, the later of
//    R3's written mark when it names that path and the newest such tool part of its message read, the part's own
//    time.completed (m1; none: no evidence from that part); and the later of the file's mtime and ctime (m2), by fstat
//    on the descriptor the text is read from, not later than that + WRITE_MARGIN_MS; the mtime alone is no evidence;
//    otherwise nothing is added, a log line says why), the hook adds the handoff's
//    text, with a line asking the summary to carry it whole, to the request the summary model sees: to `system` (a
//    string: appended; a list of strings, of {type: "text", text} or of {role: "system", content}: one more entry of
//    that shape), else to `messages` (one user message, of the last message's content shape, before the last, which is
//    2.4.2's summary instruction). A request of neither shape is left as is, with a log line. Nothing depends on the
//    call being skipped.
// 13. #282: a check without a request model takes the session's model, else the model of the newest finished assistant
//    message of its read; a probe (execute.before's check of a session without a state, or the scan's) never steers.
//    #283: readInfo bounds ctx.session.get by API_TIMEOUT_MS and, when it fails, reads GET /api/session/<id> through
//    the plugin's server access.
// 14. Resumption: a timer drives every session at its line every DRIVE_INTERVAL_MS, and a scan (first after
//    SCAN_FIRST_MS, then every SCAN_INTERVAL_MS) lists the root sessions not archived and probes each orchestrator
//    without a state, so an idle predecessor (after a reload or a server restart) is found and driven again. Drives of
//    one session never overlap: they are chained on a map under a registered Symbol of globalThis, which every instance
//    of this plugin in the server process shares, as are the succession marks (M1'); each drive re-reads what it
//    decides on. #291: each instance takes a number at setup from a process-wide counter (a registered Symbol of
//    globalThis). A second registered Symbol holds the live mark: the highest instance number whose hook has fired in
//    this process (each hook, and an event an instance handles for a session whose hooks fire on it, first sets
//    live = max(live, its number)). An instance below the live mark is superseded: its timers and drives return at
//    once (a timer that fires then is not scheduled again); its hooks still run. Not "newest by setup": on 2.4.2 the
//    plugin is set up more than once in one server, and a session's hooks fire on one instance only, which need not be
//    the last one set up (HX-M7-plugin-load r1-r3, HX-R3-reload-realm). Before any hook fired (live 0) none is
//    superseded. A value of another shape under either key is replaced.
//
// Concurrency: the context hooks of one session, the subscriber and execute.before interleave only at awaits. A check
// reads the cache, and writes its result, only after its last await, in one synchronous run: it is numbered when it
// starts, and its result is dropped when a later-started check of the session already wrote one (so a slow check over an
// old context-line.json or an old message read cannot undo a newer one). The steer's in-flight mark is set in that same
// run. execute.before awaits only for a session without a state (6.).
//
// State: in memory per plugin instance (but the succession marks, shared in the process, M1'), keyed by session id,
// behind state(sessionId) (fill, line, steered,
// blockedSince, cause). The succession never decides on it alone (its steered false does not mean no steer was posted,
// a null state does not mean unblocked): each drive re-reads the server. A server restart or a plugin reload loses it: the
// session's next context hook, or its next tool call, rebuilds it from the message read (a block at the line comes back
// at that check; its steer is skipped when the message read lists it, else sent again with the same id, which the
// server's id dedupe delivers once: HX-R2-steer-repeat).
//
// Test seams: under SEAMS, an unregistered Symbol exported from this module (tests import it), on a ctx that has no
// `location`; opencode's ctx always has one, so the seams are ignored there (m9).

import { execFile } from "node:child_process"
import { Buffer } from "node:buffer"
import { createHash } from "node:crypto"
import { closeSync, fstatSync, openSync, readFileSync, readlinkSync, readSync, realpathSync, statSync, constants as fsConstants } from "node:fs"
import { homedir, userInfo } from "node:os"
import { basename, dirname, isAbsolute, join, resolve } from "node:path"
import { fileURLToPath } from "node:url"

const PREFIX = "lean-worker-reload: "
const KNOWN_HOOKS = new Set(["session:context", "session:compaction", "tool:execute.before", "tool:execute.after"])
const HOOKS: ReadonlyArray<readonly [string, string]> = [["session", "context"], ["session", "compaction"], ["tool", "execute.before"], ["tool", "execute.after"]]
const ORCHESTRATOR = "orchestrator"
const STEP_ENDED = "session.step.ended"
// The end of an execution (a turn), any outcome (fixtures/2.4.2/events.json).
const EXECUTION_ENDS = new Set(["session.execution.succeeded", "session.execution.failed", "session.execution.interrupted"])
const SESSION_PREFIX = "ses_lw"
// R4's two waits: the handoff after the line steer, and the successor's first finished step after its create. The
// server's environment may set them (whole seconds, WAIT_MIN_SECONDS..WAIT_MAX_SECONDS; anything else: the default).
const FAILURE_WAIT_MS = 10 * 60 * 1000
const WAIT_VARIABLE = "LEAN_WORKER_RELOAD_WAIT_SECONDS"
const WAIT_MIN_SECONDS = 5
const WAIT_MAX_SECONDS = 600
// R9's arbitration hold (the plugin-obligations slice, design section 4 item 6): after the handoff write and turn end
// the plugin holds its spawn for this window — three of the tick's 30 s cadences by default — then re-checks by the
// revert detection before spawning. A config number of the server's environment, not a spec constant. The invariant
// (duty 8 of the slice; the spec's arbitration block): tick latency + ride-out < hold — the pair under HOLD_FLOOR_MS
// below — so a window configured below the floor cannot cover the verb's triple and is refused: the default is kept
// and the problem logged loudly (see holdOf).
const HOLD_DEFAULT_MS = 90 * 1000
const HOLD_VARIABLE = "LEAN_WORKER_RELOAD_HOLD_SECONDS"
const HOLD_MAX_SECONDS = 600
// The invariant's two config numbers (the spec's arbitration block, finalized here by the plugin-obligations
// slice): the tick's worst-case latency (one missed census pass — the turn ends just after one; the tick cadence,
// 30 s) and the verb's busy-409 ride-out bound (the revert seam's slice set it: one tick cadence, 30 s).
const TICK_LATENCY_MS = 30 * 1000
const RIDE_OUT_MS = 30 * 1000
// tick latency + ride-out < hold: 60 s stands under the default hold of 90 s; a window configured below the floor
// cannot cover the verb's triple and is refused (holdOf keeps the default and logs the refusal loudly).
const HOLD_FLOOR_MS = TICK_LATENCY_MS + RIDE_OUT_MS
// How often a session at its line is driven, when the scan of root sessions first runs and then runs again, how long a
// #279 re-post of the line steer waits before the next, how often a failed successor create is tried.
const DRIVE_INTERVAL_MS = 15000
const SCAN_FIRST_MS = 10000
const SCAN_INTERVAL_MS = 60000
const REPOST_WAIT_MS = 60000
const CREATE_ATTEMPTS = 3
// #299: the most writes of R4's reloadFailed in one drive when a concurrent writer changes the metadata meanwhile.
const WRITE_ATTEMPTS = 3
// The most pages of the scan's session list (50 a page, as the launcher's I7 listing), and the most bytes of an answer
// of a single session call (create, get, patch, a list page).
const SCAN_PAGE = 50
const MAX_SCAN_PAGES = 100
const MAX_SESSION_BYTES = 4 << 20
// The most bytes of the handoff file read back (R3's non-empty check) and added to the compaction request (R5).
const MAX_HANDOFF_BYTES = 64 << 10
// The execute.after status of a write that succeeded (R3, #289): exactly the measured one. MEASURED.md records only
// that execute.after adds `status` (HX-M7-plugin-api a) and, for a done write, the message part's state.status
// "completed" (HX-R3-succession, P3-13); it records no other success status. Every other status, an unknown one
// included, is not a write.
const WRITTEN_STATUS = "completed"
// The key of the drive chains every instance of this plugin in one server process shares (14.).
const DRIVES = Symbol.for("lean-worker-reload.drives")
// The key of the succession marks (Marks) every instance of this plugin in one server process shares (M1'), and the
// most predecessors kept there (the oldest dropped).
const SUCCESSIONS = Symbol.for("lean-worker-reload.successions")
// #291: the process-wide instance counter ({last}: the number of the newest instance's setup), and the live mark
// ({live}: the highest instance number whose hook has fired); an instance below the live mark runs no timer and no drive.
const INSTANCES = Symbol.for("lean-worker-reload.instances")
const LIVE = Symbol.for("lean-worker-reload.live")
const MAX_MARKS = 10000
type ReloadCause = "no-handoff" | "successor-create" | "successor-first-step"
// #328 m2: a cause written into reloadFailed: a decided one, or step-read's for a marker whose text names none.
type WrittenCause = ReloadCause | "step-read"
const LAUNCHER_VARIABLE = "LEAN_WORKER_BIN"
const CONFIG_DIR_VARIABLE = "LEAN_WORKER_CONFIG_DIR"
const PASSWORD_VARIABLES = ["OPENCODE_PASSWORD", "OPENCODE_SERVER_PASSWORD"]
const LINE_FILE = "context-line.json"
const MESSAGE_PREFIX = "msg_lw"
// #290: the steer key of the reloadFailed marker (its id steerId(session, FAILED_KEY)).
const FAILED_KEY = "reloadFailed"
// The most sessions whose state is kept, and the most sessions whose role is remembered.
const MAX_SESSIONS = 1000
const MAX_ROLES = 10000
// The most models whose line, and model and directory pairs whose limit, are cached.
const MAX_LINES = 100
const MAX_LIMITS = 1000
// How long the context-line command may run, how long GET /api/model may take, how long a steer call stays in flight
// before it counts as unanswered (m5), how long execute.before waits for the check of a session without a state (M2).
const LINE_TIMEOUT_MS = 10000
const API_TIMEOUT_MS = 5000
const STEER_WAIT_MS = 20000
const PROBE_TIMEOUT_MS = 30000
// The longest metadata.handoff taken (m10).
const MAX_HANDOFF = 4096
// The message read (R1): the page size and most pages, as the launcher's Opencode2Api.MessagePage and MaxMessagePages;
// the most bytes and the longest time of the whole read. The most bytes of the GET /api/model answer.
const MESSAGE_PAGE = 200
const MAX_MESSAGE_PAGES = 100
const MAX_READ_BYTES = 32 << 20
const READ_TIMEOUT_MS = 10000
const MAX_MODELS_BYTES = 16 << 20
const RESUBSCRIBE_FIRST_MS = 1000
const RESUBSCRIBE_MAX_MS = 30000
const READ_TOOLS = new Set(["read"])
const WRITE_TOOLS = new Set(["write", "edit"])
const PATH_KEYS = ["filePath", "path", "file_path", "file"]
// A provider/model name as the launcher's --model takes it: no leading `-` (never read as an option), no space or
// control character.
const MODEL_NAME = /^[A-Za-z0-9][A-Za-z0-9._@+:-]*\/[A-Za-z0-9._@+:\/-]+$/
// #294: the longest `/`-part of a successor's model, and the longest agent name; an agent is a plain name (the class
// of a MODEL_NAME part, no `/`), as is a model's variant.
const MAX_REF_PART = 200
// #294 (minor 8): the longest whole "provider/model" name of a successor's model.
const MAX_MODEL_NAME = 400
// #289 (M2): R5 adds the handoff only when the file's mtime is not later than this session's last write of it plus this.
const WRITE_MARGIN_MS = 2000
// #298 (minor 4): where the real path of an opened descriptor is read.
const FD_LINKS = "/proc/self/fd/"
// #298 (M1): the passwd database read for the operator's home when the runtime cannot be trusted to ignore HOME, and the
// most bytes read of it and of runtime.json.
const PASSWD_FILE = "/etc/passwd"
const MAX_SMALL_FILE = 4 << 20
const RUNTIME_FILE = "runtime.json"
const PLAIN_NAME = /^[A-Za-z0-9][A-Za-z0-9._@+:-]*$/
// #293: a track and a run id as the launcher checks them. Mirrors OwnerKeys.ValidTrack / OwnerKeys.TrackPart
// (skills/lean-worker/launcher/OwnerKeys.cs: 1 or 2 `/` parts, each 1..TrackPartLength (64) of [A-Za-z0-9._-]) and
// OwnerKeys.RunId (the run-id check SessionMeta.Checked uses; OrchestratorCommand.NewRunId makes one: 1..196
// (MaxLength 200 - "run:".length) of [A-Za-z0-9._-], not "." or "..").
const TRACK_PART = /^[A-Za-z0-9._-]{1,64}$/
const validTrack = (t: unknown): t is string => {
  if (typeof t !== "string") return false
  const parts = t.split("/")
  return (parts.length === 1 || parts.length === 2) && parts.every((p) => TRACK_PART.test(p))
}
const validRunId = (r: unknown): r is string =>
  typeof r === "string" && r !== "." && r !== ".." && /^[A-Za-z0-9._-]{1,196}$/.test(r)
// The in-process seams of a test (never set by opencode): the ctx a test hands to setup carries them under this key, an
// unregistered Symbol only an importer of this module can name (m9); taken only from a ctx without `location`.
export const SEAMS: unique symbol = Symbol("lean-worker-reload.seams")
// The v2 home: this file lives in <v2 home>/plugins/lean-worker-reload/ (opencode2 install).
const V2_HOME = ((): string | null => {
  try { return dirname(dirname(dirname(fileURLToPath(import.meta.url)))) } catch { return null }
})()

// Why a session is blocked: at its line (with or without a usable handoff), or a fail-closed cause.
type Cause = "line" | "no-handoff" | "line-file" | "no-launcher" | "unknown-limit" | "step-read" | "session-read"
type Tokens = { input: number; output: number; reasoning: number; cacheRead: number; cacheWrite: number }
// The newest finished step of a message read: none yet, its message id and fields, or why it cannot be read.
// A step carries the model of its message (#282), null when the message names none.
type StepRead = { kind: "none" } | { kind: "step"; message: string; tokens: Tokens; model: string | null } | { kind: "bad"; why: string }
// One GET on the v2 server (the seam under both server reads).
type Get = (path: string, signal: AbortSignal) => Promise<Response>
// One call with a JSON body on the v2 server (POST /api/session, PATCH /api/session/<id>): the seam under the succession.
type Send = (method: string, path: string, body: unknown, signal: AbortSignal) => Promise<Response>
type Failure = { cause: Cause; why: string }
// #280: `window` is the context-line.json entry's resolved window (a positive safe integer), null when none.
type LineResult = { ok: true; line: number; window: number | null } | { ok: false; cause: Cause; why: string }
type LimitResult = { divisor: number; why: null } | { divisor: null; why: string }
type RunResult = { code: number | null; stdout: string; stderr: string; error: string | null }
// A session as readInfo reads it: for an orchestrator also its whole metadata (R4 writes it back whole), whether it
// is archived, its reloadFailed (any non-null value) and its time.created (null when not a number); its model as the
// create body's Model.Ref and its agent (the successor's, when its messages name none).
type ModelRef = { id: string; providerID: string; variant?: string }
type Info = {
  orchestrator: boolean; directory: string; handoff: unknown; model: string | null
  meta: Record<string, unknown> | null; archived: boolean; reloadFailed: boolean; created: number | null
  ref: ModelRef | null; agent: string | null
  // #294: why the session's model or agent, named but not kept, was left out (logged when the successor takes them).
  refused: string[]
  // R9's arbitration (the plugin-obligations slice): the boundary staged on the session row (the probe's `revert`
  // {messageID, files}, null once the commit or the clear removed it) and its target, null when none. A staged
  // boundary holds the plugin's spawn while the verb's triple is in flight.
  revert: string | null
}

type SessionState = {
  // The cache: the last session.step.ended with valid tokens, by its assistant message id (or the last check's step).
  step: { message: string; tokens: Tokens } | null
  directory: string | null
  // The usable handoff path, or null with the reason in handoffProblem.
  handoff: string | null
  handoffProblem: string | null
  model: string | null
  fill: number | null
  line: number | null
  // At the line: set once, never cleared here (P3-13's succession or R4 ends it).
  atLine: boolean
  failure: Failure | null
  // Counts the failures that cleared (the log names it; the steer key is the cause alone, m6).
  episode: number
  blockedSince: number | null
  // The steer keys a call answered or the message read showed; the kept id and text per key until then; per key the
  // mark of its call in flight (cleared when it answers or after steerWaitMs, m5).
  steered: Set<string>
  pending: Map<string, { id: string; text: string }>
  inFlight: Map<string, object>
  // The number of the last check started, and of the last check whose result was written.
  started: number
  applied: number
  // The divisor of the last check (R3 recomputes the crossing step from the read with it), null when unknown.
  divisor: number | null
  // R4 holds for this session (its metadata says so, or this instance decided it): never at its line again.
  reloadFailed: boolean
  // R4 decided here but its metadata write not confirmed yet: the cause and time, written again on the next drive.
  failedWrite: { cause: WrittenCause; at: string } | null
  // R3: the succession ended here (the predecessor archived), nothing more to drive.
  done: boolean
  // When this instance first saw the session at its line (no-handoff's clock when the read does not list the steer).
  lineSince: number | null
  // R3, from the hooks: the sequence number of the last handoff write seen in execute.after, and of the last execution
  // end event (0: none); the turn ended after the write when endSeq > writeSeq.
  writeSeq: number
  endSeq: number
  // #289 (M2): the R3 written mark's path (the handoff the hook saw written) and when (now()), null before any.
  written: { path: string; at: number } | null
  // Failed successor creates so far, the time of the last #279 re-post and of the last succession prompt.
  createFailures: number
  repostAt: number | null
  promptAt: number | null
  // R4's no-handoff clock for a drive whose read fails (10.): the line steer's time.created once a read listed it (the
  // other clocks are the succession's Marks).
  steerCreated: number | null
  // #292: the crossing message's time.created (the first finished step whose fill reached the line, as `triggered`
  // finds it) once a read listed it: no-handoff's clock before steerCreated and lineSince.
  crossingCreated: number | null
  // R9's revert detection (the plugin-obligations slice): the id of the listing's OLDEST row, whatever its type,
  // recorded when the state is built (the one-row fetch on a check's newest-first read, which can stop before the
  // oldest row) and kept for the life it anchors: the detection compares every read's oldest row against it, and the
  // salted steer keys hash with it (R9 (a)). Null before the first read of the life and while the listing is empty.
  oldestRow: string | null
  // R9's declaration gate (the plugin-obligations slice) decided no spawn for this life (`Succession: none`, a
  // missing or malformed line, a handoff that does not read back): the plugin stands down, and NO no-handoff park is
  // decided for the life (the fired drive is its own handoff evidence, r3). Cleared with the life.
  gateDown: boolean
}

// M1': the succession marks of one predecessor, in a map under SUCCESSIONS that every instance of this plugin in the
// server process shares, so neither another instance nor a reload loses them (a server restart does).
type Marks = {
  // R4's clocks for a drive whose read fails (10.): when an instance first saw the trigger, the successor's
  // time.created (else when it was first confirmed).
  triggerAt: number | null
  successorAt: number | null
  // The successor's id once confirmed (overdue's re-read, the archive's retry).
  successor: string | null
  // M1: a read of the successor showed a finished step after its succession prompt. From then on no R4 cause is
  // decided by a failed drive, and a drive goes straight to the archive (n5): no clock, no successor message read.
  firstStepSeen: boolean
  // n1, n3: an R4 holds (any instance's) and the successor is not settled yet: the predecessor stays driven (its
  // block lifted) until a read shows the successor at 404, archived (by a read), or with a step after its prompt.
  sweep: boolean
  // The R4 decided for this succession (any instance's cause and time, or the one its metadata holds), set with sweep
  // wherever a decision sets it. Every instance adopts it (one cause, one at): it unblocks a predecessor it holds at its
  // line at once and writes this reloadFailed when the metadata does not hold one yet; none decides a second cause.
  decided: { cause: ReloadCause; at: string } | null
  // #302: when this process first failed overdue's re-read of the successor's messages (successor-first-step is then
  // decided only `wait` after the later of this and the successor's time.created).
  rereadFailedAt: number | null
  // #303: when this process first ran the pending sweep, and what its last failed attempt said; the sweep settles
  // (logged) 2x the wait after sweepSince. Both cleared when the sweep settles.
  sweepSince: number | null
  sweepOpen: string | null
  // #328 m1: the reloadFailed marker's post in flight (set before it is awaited, cleared in a finally); adopt in this
  // process waits on it (at most API_TIMEOUT_MS) before it unblocks. Absent on marks an older plugin made: none.
  posting?: Promise<void> | null
}

// What P3-13 reads (state(sessionId)).
// reloadFailed: R4 holds (this instance decided it or read it from the metadata); done: R3 archived the session here.
type ReloadState = {
  fill: number | null; line: number | null; steered: boolean; blockedSince: number | null; cause: Cause | null
  reloadFailed: boolean; done: boolean
}

// The handoff file read back: its text, its mtime and its ctime in ms (null when unknown; a seam's read without a
// ctime counts its mtime only), or not read (`refused` null: absent, empty or not a regular file; else why the opened
// file is refused).
type HandoffRead = { ok: true; text: string; mtime: number | null; ctime?: number | null } | { ok: false; refused: string | null }

type Seams = {
  env?: Record<string, string | undefined>
  now?: () => number
  log?: (line: string) => void
  run?: (file: string, args: string[], env: Record<string, string>) => Promise<RunResult>
  stamp?: (paths: string[]) => string
  models?: (directory: string) => Promise<unknown>
  // The message read: every message of the session, oldest first (replaces the paged GET below it; with it set the
  // check reads the whole history too, #281's newest-first read runs only through `server`).
  messages?: (sessionID: string) => Promise<unknown>
  // The GET under the default models and messages reads (a Response per path; the signal aborts at the read's time).
  server?: Get
  readTimeoutMs?: number
  maxReadBytes?: number
  steerWaitMs?: number
  probeTimeoutMs?: number
  // The call with a body under the succession (default: the same service.json access as `server`).
  send?: Send
  // The handoff file read back (R3, R5) in place of defaultReadHandoff (which also runs the deny list on the opened
  // file): its text, at most `max` bytes, or null when it is not a non-empty regular file; or a HandoffRead.
  readHandoff?: (path: string, max: number) => string | HandoffRead | null
  // With a readHandoff seam that answers a string only: the file's modification time in ms, or null (R5, #289).
  handoffMtime?: (path: string) => number | null
  // The homes and the v2 home the handoff path may not be in (#298): `home` is $HOME's side (default os.homedir();
  // null or "": not checked), `passwdHome` the operator's passwd entry's (default passwdHomeOf(); null or not absolute:
  // every handoff refused), `v2Home` this file's v2 home; `passwordFile` the server's password file (default:
  // runtime.json's opencode2.passwordFile, null when it names none).
  home?: string | null
  passwdHome?: string | null
  v2Home?: string | null
  passwordFile?: string | null
  // The timers (0 switches one off; a test drives by hand through ready's drive).
  driveIntervalMs?: number
  scanFirstMs?: number
  scanIntervalMs?: number
  failureWaitMs?: number
  // R9's arbitration hold (the plugin-obligations slice), in place of the environment variable.
  holdMs?: number
  ready?: (api: { state: (sessionId: string) => ReloadState | null; drive: (sessionId: string) => Promise<void>; scan: () => Promise<void> }) => void
}

const message = (e: unknown): string => String((e as { message?: unknown })?.message ?? e)

// A text for the log or a steer: control characters as spaces, at most `max` characters.
const clean = (s: string, max = 300): string => {
  const t = s.replace(/[\u0000-\u001f\u007f-\u009f]/g, " ").trim()
  return t.length > max ? t.slice(0, max) + "…" : t
}

const percent = (x: number): string => (Math.floor(x * 1000) / 10).toFixed(1) + " %"

// One token field as StepTokens.Field reads it: a non-number 0, a negative 0, a positive fraction below 1 as 1, else
// truncated.
const field = (v: unknown): number => {
  if (typeof v !== "number" || Number.isNaN(v) || v <= 0) return 0
  if (!Number.isFinite(v)) return Number.MAX_SAFE_INTEGER
  return Math.max(1, Math.trunc(v))
}

// The step's five fields (C1), or null when there is no tokens object or no field is positive (C6: the last fill stays).
const tokensOf = (tokens: any): Tokens | null => {
  if (tokens === null || typeof tokens !== "object" || Array.isArray(tokens)) return null
  const cache = tokens.cache !== null && typeof tokens.cache === "object" ? tokens.cache : {}
  const t = { input: field(tokens.input), output: field(tokens.output), reasoning: field(tokens.reasoning), cacheRead: field(cache.read), cacheWrite: field(cache.write) }
  return t.input + t.output + t.reasoning + t.cacheRead + t.cacheWrite > 0 ? t : null
}

const sumOf = (t: Tokens): number => t.input + t.output + t.reasoning + t.cacheRead + t.cacheWrite

const isObject = (v: unknown): boolean => v !== null && typeof v === "object" && !Array.isArray(v)

// A token usage as the launcher's SessionFollower.ValidTokens takes it (2.4.2's TokenUsage.Info): an object with input,
// output, reasoning and cache.read/write, each a finite non-negative number.
const validTokens = (t: any): boolean => {
  const n = (v: unknown): boolean => typeof v === "number" && Number.isFinite(v) && v >= 0
  return isObject(t) && isObject(t.cache) && n(t.input) && n(t.output) && n(t.reasoning) && n(t.cache.read) && n(t.cache.write)
}

// A finished assistant message, as SessionFollower.Finished: type "assistant", a non-empty id, a finish.
const finished = (m: any): boolean => m.type === "assistant" && typeof m.id === "string" && m.id !== "" && typeof m.finish === "string"

// R1: the newest finished step of the session's messages (oldest first). none: no finished assistant message yet. bad:
// a message that is not an object, or the finished message read without valid tokens. A finished message whose fields
// are all zero keeps the last fill (C6): the read goes on to the one before it.
const newestStep = (messages: unknown): StepRead => {
  if (!Array.isArray(messages)) return { kind: "bad", why: "the session's messages are not a list" }
  for (let i = messages.length - 1; i >= 0; i--) {
    const m: any = messages[i]
    if (!isObject(m)) return { kind: "bad", why: "a message of the session is not an object" }
    if (!finished(m)) continue
    if (!validTokens(m.tokens)) return { kind: "bad", why: `the session's finished step ${clean(m.id, 100)} has no valid tokens` }
    const tokens = tokensOf(m.tokens)
    if (tokens !== null) return { kind: "step", message: m.id, tokens, model: modelOf(m.model) }
  }
  return { kind: "none" }
}

// The ids of a message read's messages (the steer's read-based skip, M2, an optimisation only: a queued steer is not
// listed, HX-R2-steer-visible): every object's string id.
const idsOf = (messages: unknown): Set<string> => {
  const ids = new Set<string>()
  if (!Array.isArray(messages)) return ids
  for (const m of messages) if (isObject(m) && typeof (m as any).id === "string") ids.add((m as any).id)
  return ids
}

// The steer id of `key` for the session (M2): the same in every plugin instance and on every retry, so the server's
// id dedupe of `synthetic` delivers it once (HX-R2-steer-repeat).
const steerId = (sessionID: string, key: string): string =>
  MESSAGE_PREFIX + createHash("sha256").update(sessionID + "\u0000" + key, "utf8").digest("hex").slice(0, 24)

// R9 (a) r2/r3: the steer keys of a life whose listing's oldest row is `salt`, whatever its type — the salted shape
// SessionMeta.SaltedLineSteerId computes to match (the verb reads both shapes, the dual-shape index of the revert
// seam's slice; this build POSTS the salted ones). The same component salts the line steer, every fail-cause key and
// the reloadFailed marker key, so one steer per LIFE holds (a life is the stretch between reverts, R2's amendment):
// within a life the salt is fixed, across a revert it changes (a commit on the oldest row empties the listing). A
// `null` salt — no anchor yet (an empty listing) — is the unsalted shape of the current plugin.
const saltedSteerId = (sessionID: string, key: string, salt: string | null): string =>
  salt === null ? steerId(sessionID, key) : steerId(sessionID, key + "\u0000" + salt)

// R3: the successor's id, `ses_lw` + the first 24 hex of SHA-256(`<track>/<run>#<generation>`) (I4's digits, with the
// generation), the same in every plugin instance and on every retry.
const successorId = (track: string, run: string, generation: number): string =>
  SESSION_PREFIX + createHash("sha256").update(`${track}/${run}#${generation}`, "utf8").digest("hex").slice(0, 24)

// The handoff file's text: at most `max` bytes of a regular file (opened without following a final link, as O_NOFOLLOW),
// with its mtime and ctime taken by fstat on the same descriptor (#289, minor 7; m2); `refused` null when it is absent, not a regular
// file, unreadable, or holds nothing but white space, else why the opened file is refused (#298: minor 4, its real path
// /proc/self/fd/<fd> is on the deny list `check` runs, or cannot be read; minor 5, a link count other than 1).
const defaultReadHandoff = (path: string, max: number, check: (real: string) => string | null): HandoffRead => {
  let fd: number | null = null
  try {
    fd = openSync(path, fsConstants.O_RDONLY | (fsConstants.O_NOFOLLOW ?? 0) | (fsConstants.O_NONBLOCK ?? 0))
    const stat = fstatSync(fd)
    if (!stat.isFile()) return { ok: false, refused: null }
    if (stat.nlink !== 1) return { ok: false, refused: `the opened handoff file has ${stat.nlink} links, not 1 (a hard link is refused: #298)` }
    let real: string
    try { real = readlinkSync(FD_LINKS + fd) } catch (e) {
      return { ok: false, refused: `the opened handoff file's real path cannot be read from ${FD_LINKS}<fd> (${clean(message(e), 80)}; refused: #298)` }
    }
    const problem = check(real)
    if (problem !== null) return { ok: false, refused: `the opened handoff file's real path is refused: ${problem}` }
    const buffer = Buffer.alloc(max)
    let used = 0
    while (used < max) {
      const n = readSync(fd, buffer, used, max - used, null)
      if (n <= 0) break
      used += n
    }
    const text = buffer.subarray(0, used).toString("utf8")
    if (text.trim() === "") return { ok: false, refused: null }
    // m2: the ctime from the same fstat (a rename, utime, chmod or link changes it, and no user can set it); either one
    // not known gives an unknown mtime, so R5 adds nothing.
    const known = Number.isFinite(stat.mtimeMs) && Number.isFinite(stat.ctimeMs)
    return { ok: true, text, mtime: known ? stat.mtimeMs : null, ctime: known ? stat.ctimeMs : null }
  } catch {
    return { ok: false, refused: null }
  } finally {
    if (fd !== null) try { closeSync(fd) } catch { /* closed */ }
  }
}

// The path a tool input names (the PATH_KEYS fields), when exactly one distinct string path is named.
const pathOf = (input: any): string | null => {
  const paths = new Set<string>()
  for (const key of PATH_KEYS) {
    const v = input?.[key]
    if (v === undefined || v === null) continue
    if (typeof v !== "string" || v === "") return null
    paths.add(v)
  }
  return paths.size === 1 ? [...paths][0] : null
}

// Whether two JSON values are equal (objects by their keys, in any order; depth bounded, deeper counts as different).
const sameJson = (a: unknown, b: unknown, depth = 0): boolean => {
  if (a === b) return true
  if (depth > 32 || a === null || b === null || typeof a !== "object" || typeof b !== "object") return false
  if (Array.isArray(a) !== Array.isArray(b)) return false
  const ka = Object.keys(a as object)
  const kb = Object.keys(b as object)
  if (ka.length !== kb.length) return false
  return ka.every((k) => Object.prototype.hasOwnProperty.call(b, k) && sameJson((a as any)[k], (b as any)[k], depth + 1))
}

// #299: the keys (but `own`) whose values differ between two metadata objects (a key present in one only included).
const changedKeys = (before: Record<string, unknown>, after: Record<string, unknown>, own: string): string[] => {
  const keys = new Set([...Object.keys(before), ...Object.keys(after)])
  keys.delete(own)
  return [...keys].filter((k) => !(Object.prototype.hasOwnProperty.call(before, k) && Object.prototype.hasOwnProperty.call(after, k) && sameJson(before[k], after[k])))
}

// #330: a model as a steer may name it: only a MODEL_NAME of at most MAX_MODEL_NAME characters (unchecked metadata
// never reaches a steer); anything else is "its model".
const steerModel = (model: string | null): string =>
  model !== null && model.length <= MAX_MODEL_NAME && MODEL_NAME.test(model) ? model : "its model"

// A millisecond time of the server (a finite non-negative number), else null.
const timeOf = (v: unknown): number | null => typeof v === "number" && Number.isFinite(v) && v >= 0 ? v : null

// "provider/model" of a model reference ({providerID, id} as the create body has it, {providerID, modelID} as
// GET /api/model has it, or the text itself), or null.
const modelOf = (m: any): string | null => {
  if (typeof m === "string") return m
  if (m === null || typeof m !== "object") return null
  const provider = typeof m.providerID === "string" ? m.providerID : typeof m.provider?.id === "string" ? m.provider.id : null
  const id = typeof m.modelID === "string" ? m.modelID : typeof m.id === "string" ? m.id : null
  return provider !== null && id !== null ? provider + "/" + id : null
}

// A model reference as the create body's Model.Ref ({id, providerID, variant?}, fixtures/2.4.2/openapi.json), read as
// modelOf reads one ("provider/model" split at its first `/`), or null. #294: kept only when "provider/id" matches
// MODEL_NAME, is at most MAX_MODEL_NAME characters and each `/`-part at most MAX_REF_PART; a variant only when a plain name of at most
// MAX_REF_PART (else left out). `refused` (when given) gets why a model that was named is not kept.
const refOf = (m: any, refused?: (why: string) => void): ModelRef | null => {
  let ref: ModelRef | null = null
  if (typeof m === "string") {
    const at = m.indexOf("/")
    ref = at > 0 && at < m.length - 1 ? { id: m.slice(at + 1), providerID: m.slice(0, at) } : null
  } else if (m !== null && typeof m === "object") {
    const provider = typeof m.providerID === "string" ? m.providerID : typeof m.provider?.id === "string" ? m.provider.id : null
    const id = typeof m.modelID === "string" ? m.modelID : typeof m.id === "string" ? m.id : null
    if (provider !== null && provider !== "" && id !== null && id !== "") {
      ref = { id, providerID: provider }
      if (typeof m.variant === "string" && m.variant !== "") {
        if (m.variant.length <= MAX_REF_PART && PLAIN_NAME.test(m.variant)) ref.variant = m.variant
        else refused?.("its variant is not a plain name of at most " + MAX_REF_PART + " characters (left out)")
      }
    }
  }
  if (ref === null) {
    if (m !== undefined && m !== null) refused?.("it is not a provider/model reference")
    return null
  }
  const name = ref.providerID + "/" + ref.id
  if (name.length > MAX_MODEL_NAME || !MODEL_NAME.test(name) || name.split("/").some((p) => p.length > MAX_REF_PART)) {
    refused?.(`it is not a provider/model name of at most ${MAX_MODEL_NAME} characters with parts of at most ${MAX_REF_PART}`)
    return null
  }
  return ref
}

// An agent id (Agent.ID, a string; or an object's string id or name), or null. #294: only a plain name (PLAIN_NAME)
// of at most MAX_REF_PART characters; `refused` (when given) gets why an agent that was named is not kept.
const agentOf = (a: any, refused?: (why: string) => void): string | null => {
  const v = typeof a === "string" ? a : typeof a?.id === "string" ? a.id : typeof a?.name === "string" ? a.name : null
  if (v !== null && v !== "" && v.length <= MAX_REF_PART && PLAIN_NAME.test(v)) return v
  if (a !== undefined && a !== null) refused?.(`it is not a plain name of at most ${MAX_REF_PART} characters`)
  return null
}

// R4's wait from the server's environment (WAIT_VARIABLE): whole seconds within its bounds; unset is the default, and
// anything else the default with the reason.
const waitOf = (raw: string | undefined): { ms: number; problem: string | null } => {
  if (raw === undefined) return { ms: FAILURE_WAIT_MS, problem: null }
  if (!/^[0-9]{1,6}$/.test(raw)) return { ms: FAILURE_WAIT_MS, problem: `${WAIT_VARIABLE} ${JSON.stringify(clean(raw, 40))} is not a whole number of seconds` }
  const seconds = Number(raw)
  if (seconds < WAIT_MIN_SECONDS || seconds > WAIT_MAX_SECONDS) {
    return { ms: FAILURE_WAIT_MS, problem: `${WAIT_VARIABLE} ${seconds} is not within ${WAIT_MIN_SECONDS}..${WAIT_MAX_SECONDS} seconds` }
  }
  return { ms: seconds * 1000, problem: null }
}

// A wait as the log and R4's reason name it.
const waitText = (ms: number): string => ms % 60000 === 0 ? `${ms / 60000} minutes` : `${Math.round(ms / 1000)} seconds`

// R9's arbitration hold from the server's environment (HOLD_VARIABLE): whole seconds within 1..HOLD_MAX_SECONDS;
// unset is the default (HOLD_DEFAULT_MS, three of the tick's 30 s cadences). The invariant (see HOLD_FLOOR_MS):
// tick latency + ride-out < hold — a window below the floor (60 s: one missed census pass + the verb's ride-out)
// cannot cover the verb's triple and is REFUSED: the default is kept and the problem logged loudly. A second
// relation is cross-checked where both numbers are known (the setup): a CONFIGURED hold at or above R4's
// succession wait (LEAN_WORKER_RELOAD_WAIT_SECONDS) would let a failed drive park successor-create mid-window;
// there the decision waits one tick cadence past the hold, loudly (10.).
const holdOf = (raw: string | undefined): { ms: number; problem: string | null } => {
  if (raw === undefined) return { ms: HOLD_DEFAULT_MS, problem: null }
  if (!/^[0-9]{1,6}$/.test(raw)) return { ms: HOLD_DEFAULT_MS, problem: `${HOLD_VARIABLE} ${JSON.stringify(clean(raw, 40))} is not a whole number of seconds` }
  const seconds = Number(raw)
  if (seconds * 1000 < HOLD_FLOOR_MS) {
    return { ms: HOLD_DEFAULT_MS, problem: `${HOLD_VARIABLE} ${seconds} is refused: the invariant tick latency ${TICK_LATENCY_MS / 1000} s + ride-out ${RIDE_OUT_MS / 1000} s < hold does not hold` }
  }
  if (seconds > HOLD_MAX_SECONDS) return { ms: HOLD_DEFAULT_MS, problem: `${HOLD_VARIABLE} ${seconds} is not within 1..${HOLD_MAX_SECONDS} seconds` }
  return { ms: seconds * 1000, problem: null }
}

// R5: the text the compaction request gets (the handoff whole, with what the summary must do with it). #289: added
// only when this session evidently wrote it, so the text says just that.
const carriedText = (path: string, text: string): string =>
  `${PREFIX}This orchestrator session wrote its handoff to ${path} before this compaction. The summary must carry the `
  + `handoff below whole, word for word: it is the handoff this session wrote before the compaction.\n\n`
  + `<handoff path="${path}">\n${text}\n</handoff>`

// #290: the text of the reloadFailed marker (posted with the fixed id steerId(session, "reloadFailed") before R4
// unblocks the session; the id salts with the life's oldest row since R9 (a), saltedSteerId): fixed per cause.
const failedText = (cause: WrittenCause): string =>
  `${PREFIX}The reload of this orchestrator session failed (${cause}). It is no longer held at its context line and its `
  + `tools are unblocked; go on with the work in this session.`

// A JSON text of a value for the log (never throws).
const safeJson = (v: unknown): string => {
  try { return JSON.stringify(v) ?? String(v) } catch { return "(not JSON)" }
}

// #328 m2: the causes a marker's text is matched against (failedText of each).
const RELOAD_CAUSES: ReloadCause[] = ["no-handoff", "successor-create", "successor-first-step"]

// #328 m2: the strings of a message (its fields and parts, depth 6, at most 200 strings), for matching a marker's text.
const stringsOf = (v: unknown): string[] => {
  const out: string[] = []
  const walk = (x: unknown, depth: number): void => {
    if (out.length >= 200 || depth > 6) return
    if (typeof x === "string") { out.push(x); return }
    if (x === null || typeof x !== "object") return
    for (const y of Array.isArray(x) ? x : Object.values(x as object)) walk(y, depth + 1)
  }
  walk(v, 0)
  return out
}

// R5: `note` added to the compaction request where the summary model sees it (12.): `system` when its shape is known,
// else `messages`; which one, or null when neither has a known shape (the request is then left as is).
const carry = (request: any, note: string): "system" | "messages" | null => {
  const system = request?.system
  if (typeof system === "string") {
    request.system = system === "" ? note : system + "\n\n" + note
    return "system"
  }
  if (Array.isArray(system)) {
    if (system.every((s: unknown) => typeof s === "string")) { system.push(note); return "system" }
    if (system.every((s: any) => isObject(s) && s.type === "text" && typeof s.text === "string")) { system.push({ type: "text", text: note }); return "system" }
    if (system.every((s: any) => isObject(s) && s.role === "system" && typeof s.content === "string")) { system.push({ role: "system", content: note }); return "system" }
  }
  const messages = request?.messages
  if (Array.isArray(messages) && messages.length > 0) {
    const last: any = messages[messages.length - 1]
    if (isObject(last) && typeof last.role === "string") {
      const content = typeof last.content === "string" ? note : Array.isArray(last.content) ? [{ type: "text", text: note }] : null
      if (content !== null) {
        messages.splice(messages.length - 1, 0, { role: "user", content })
        return "messages"
      }
    }
  }
  return null
}

// A positive integer, else null (C5: absent, 0, negative or not a number is unknown), as ModelLimits.Count.
const count = (v: unknown): number | null => typeof v === "number" && Number.isSafeInteger(v) && v > 0 ? v : null

// C1's divisor for `model` in a GET /api/model answer: min(limit.input, limit.context), or limit.context without
// limit.input; null when the model is not listed or its context is unknown.
const divisorOf = (answer: any, model: string): number | null => {
  const data = answer?.data
  if (!Array.isArray(data)) return null
  for (const m of data) {
    if (typeof m?.providerID !== "string" || typeof m?.modelID !== "string" || m.providerID + "/" + m.modelID !== model) continue
    const context = count(m?.limit?.context)
    if (context === null) return null
    const input = count(m?.limit?.input)
    return input === null ? context : Math.min(input, context)
  }
  return null
}

// #298: where a handoff may never be (defence in depth: metadata.handoff is set by the launcher, but R1's block would
// let the session read and write it, R3 reads it back and R5 sends it to a model). Folders below the home (and the
// v2 home itself, given apart), refused with everything inside them; files refused themselves.
// `.local/state/lean-worker` is the launcher's default state folder (StatusIndex.StateRoot without LEAN_WORKER_STATE_DIR
// or XDG_STATE_HOME), which holds the default password file <state>/opencode2/server.password (minor 5).
const REFUSED_HOME_FOLDERS = [".ssh", ".gnupg", ".aws", ".docker", ".kube", ".config/gh", ".config/opencode", ".local/share/opencode", ".nuget", ".local/state/lean-worker"]
const REFUSED_HOME_FILES = [".netrc", ".git-credentials"]
// #298 (minor 5): the kernel's and the devices' trees (/proc/self/environ holds the server's environment).
const REFUSED_ROOTS = ["/proc", "/sys", "/dev"]

// Where a handoff may not be (#298): `passwdHome` the operator's home from the passwd entry (null: unknown, `passwdWhy`
// says why, and every handoff is refused), `home` $HOME's (null or "": not checked; the v2 home in production), the
// v2 home and the server's password file (null or "": not checked).
type DenyPlaces = { passwdHome: string | null; passwdWhy: string; home: string | null; v2Home: string | null; passwordFile: string | null }

// Why metadata.handoff cannot be the handoff path, or null when it can: REFUSED_ROOTS, the v2 home, the password file,
// and REFUSED_HOME_* under both homes (M1: the passwd home, which ignores HOME, and $HOME, as the launcher's
// V2Home.ThisUsersV1Folders). The path's real path (realOf) and the places' real paths are compared too, so a link into
// one is refused; an existing regular file with a link count other than 1 is refused (m3). The reason names the rule,
// never the path's content.
const handoffProblem = (h: unknown, places: DenyPlaces): string | null => {
  if (h === undefined || h === null) return "the session's metadata has no \"handoff\" key"
  if (typeof h !== "string" || h === "") return "the session's metadata \"handoff\" is not a non-empty string"
  if (h.length > MAX_HANDOFF) return `the session's metadata "handoff" is longer than ${MAX_HANDOFF} characters`
  if (/[\u0000-\u001f\u007f-\u009f]/.test(h)) return "the session's metadata \"handoff\" holds a control character"
  if (!isAbsolute(h)) return "the session's metadata \"handoff\" is not an absolute path"
  if (h.split("/").includes("..")) return "the session's metadata \"handoff\" holds a \"..\" part"
  const passwd = places.passwdHome
  if (passwd === null || passwd === "" || !isAbsolute(passwd)) {
    return `the operator's home (its passwd entry) is not known (${passwd === null || passwd === "" ? places.passwdWhy : "not an absolute path"}), so the handoff cannot be checked against ~/.ssh and the other refused places (refused: #298)`
  }
  const known = (p: string | null): p is string => p !== null && p !== "" && isAbsolute(p)
  try {
    const paths = new Set([resolve(h), realOf(h)])
    const under = (dir: string, exact: boolean): boolean => {
      for (const d of new Set([resolve(dir), realOf(dir)])) {
        for (const p of paths) if (p === d || (!exact && p.startsWith(d.endsWith("/") ? d : d + "/"))) return true
      }
      return false
    }
    for (const r of REFUSED_ROOTS) if (under(r, false)) return `the session's metadata "handoff" is inside ${r} (refused: #298)`
    if (known(places.v2Home) && under(places.v2Home, false)) {
      return "the session's metadata \"handoff\" is inside the opencode 2 home (refused: #298)"
    }
    if (known(places.passwordFile) && under(places.passwordFile, true)) {
      return "the session's metadata \"handoff\" is the server's password file (refused: #298)"
    }
    const homes = [passwd, ...(known(places.home) && resolve(places.home) !== resolve(passwd) ? [places.home] : [])]
    for (const home of homes) {
      for (const f of REFUSED_HOME_FOLDERS) {
        if (under(join(home, f), false)) return `the session's metadata "handoff" is inside ~/${f} (refused: #298)`
      }
      for (const f of REFUSED_HOME_FILES) {
        if (under(join(home, f), true)) return `the session's metadata "handoff" is ~/${f} (refused: #298)`
      }
    }
  } catch {
    return "the session's metadata \"handoff\" cannot be resolved to a real path"
  }
  // m3: when the file exists, a regular file (links followed) with a link count other than 1 (a hard link) is refused;
  // a stat failing other than as absent (ENOENT, ENOTDIR, or ENAMETOOLONG: no file can exist at such a path) is
  // refused too.
  let links: number | null = null
  try {
    const s = statSync(h)
    if (s.isFile()) links = s.nlink
  } catch (e: any) {
    if (e?.code !== "ENOENT" && e?.code !== "ENOTDIR" && e?.code !== "ENAMETOOLONG") {
      return `the session's metadata "handoff" cannot be checked for hard links (${clean(String(e?.code ?? message(e)), 40)}; refused: #298)`
    }
  }
  if (links !== null && links !== 1) return `the session's metadata "handoff" is a file with ${links} links, not 1 (a hard link is refused: #298)`
  return null
}

// A small file's text (at most MAX_SMALL_FILE bytes), or null when it is absent; throws when it cannot be read.
const smallFile = (path: string): string | null => {
  let fd: number
  try { fd = openSync(path, fsConstants.O_RDONLY | (fsConstants.O_NONBLOCK ?? 0)) } catch (e: any) {
    if (e?.code === "ENOENT") return null
    throw e
  }
  try {
    const stat = fstatSync(fd)
    if (!stat.isFile()) throw new Error("not a regular file")
    if (stat.size > MAX_SMALL_FILE) throw new Error(`larger than ${MAX_SMALL_FILE} bytes`)
    const buffer = Buffer.alloc(MAX_SMALL_FILE)
    let used = 0
    while (used < MAX_SMALL_FILE) {
      const n = readSync(fd, buffer, used, MAX_SMALL_FILE - used, null)
      if (n <= 0) break
      used += n
    }
    return buffer.subarray(0, used).toString("utf8")
  } finally {
    try { closeSync(fd) } catch { /* closed */ }
  }
}

// M1: the operator's home from the passwd entry of this process's effective uid, which HOME does not change (the v2
// server runs with HOME = the v2 home). Under node, os.userInfo() is getpwuid_r (libuv's uv_os_get_passwd) and
// ignores HOME. Under Bun (the v2 server's runtime) that is not established, so there the entry is read from
// PASSWD_FILE, and os.userInfo().homedir is taken only when it differs from $HOME (so it cannot have come from HOME).
// Null, with why, when none of these gives an absolute path.
const passwdHomeOf = (): { home: string | null; why: string } => {
  const bun = typeof (process as any).versions?.bun === "string"
  let fromInfo: string | null = null
  let infoWhy = ""
  try { fromInfo = userInfo().homedir } catch (e) { infoWhy = `os.userInfo() failed: ${clean(message(e), 80)}` }
  if (!bun && fromInfo !== null) {
    return isAbsolute(fromInfo) ? { home: fromInfo, why: "" } : { home: null, why: "os.userInfo().homedir is not an absolute path" }
  }
  const uid = typeof process.geteuid === "function" ? process.geteuid() : null
  let fileWhy: string
  if (uid === null) fileWhy = "no effective uid"
  else {
    try {
      const text = smallFile(PASSWD_FILE)
      fileWhy = `${PASSWD_FILE} has no entry for uid ${uid}`
      if (text !== null) {
        for (const line of text.split("\n")) {
          const fields = line.split(":")
          if (fields.length >= 7 && fields[2] === String(uid)) {
            if (isAbsolute(fields[5])) return { home: fields[5], why: "" }
            fileWhy = `the home of uid ${uid} in ${PASSWD_FILE} is not an absolute path`
            break
          }
        }
      }
    } catch (e) {
      fileWhy = `${PASSWD_FILE} cannot be read (${clean(message(e), 80)})`
    }
  }
  if (fromInfo !== null && isAbsolute(fromInfo) && fromInfo !== process.env.HOME) return { home: fromInfo, why: "" }
  return { home: null, why: `${fileWhy}; ${infoWhy !== "" ? infoWhy : "under Bun, os.userInfo().homedir equal to $HOME may be HOME itself"}` }
}

// minor 5: the server's password file as runtime.json in the operator's config folder names it (opencode2.passwordFile,
// `~/` the passwd home, as RuntimeConfig.Expand), else null (the default <state>/opencode2/server.password lies under
// the refused default state folder); `why` says why a named one is not known.
const passwordFileOf = (configDir: string | undefined, passwdHome: string | null): { file: string | null; why: string | null } => {
  if (configDir === undefined || configDir === "" || !isAbsolute(configDir)) return { file: null, why: null }
  let doc: any
  try {
    const text = smallFile(join(configDir, RUNTIME_FILE))
    if (text === null) return { file: null, why: null }
    doc = JSON.parse(text)
  } catch (e) {
    return { file: null, why: `${RUNTIME_FILE} cannot be read (${clean(message(e), 80)})` }
  }
  const v = doc?.opencode2?.passwordFile
  if (v === undefined) return { file: null, why: null }
  if (typeof v !== "string") return { file: null, why: `${RUNTIME_FILE}'s opencode2.passwordFile is not a string` }
  const file = v === "~" || v.startsWith("~/") ? (passwdHome === null ? null : passwdHome + v.slice(1)) : v
  return file !== null && isAbsolute(file) ? { file, why: null } : { file: null, why: `${RUNTIME_FILE}'s opencode2.passwordFile is not an absolute path (or ~/ without a known home)` }
}

// The real path of `p`, as the guard's realOf: its deepest existing ancestor resolved (links followed), the rest appended.
const realOf = (p: string): string => {
  let current = resolve(p)
  const rest: string[] = []
  for (;;) {
    try { return join(realpathSync(current), ...rest.reverse()) } catch { /* not there yet: one level up */ }
    const parent = dirname(current)
    if (parent === current) return resolve(p)
    rest.push(basename(current))
    current = parent
  }
}

// Whether a blocked session's call reads or writes exactly its handoff: a read, write or edit, every path field a string,
// exactly one distinct path, no `..` part, its real path the handoff's.
const isHandoffCall = (tool: string, input: any, st: { handoff: string | null; directory: string | null }): boolean => {
  if (st.handoff === null || st.directory === null) return false
  if (!READ_TOOLS.has(tool) && !WRITE_TOOLS.has(tool)) return false
  const p = pathOf(input)
  if (p === null) return false
  if (p.split(/[\\/]/).includes("..")) return false
  try { return realOf(resolve(st.directory, p)) === realOf(st.handoff) } catch { return false }
}

// A completed write or edit of exactly the handoff in an assistant message's tool parts (R3's read, R5's evidence).
const wroteHandoff = (m: any, where: { handoff: string | null; directory: string | null }): boolean =>
  isObject(m) && m.type === "assistant" && Array.isArray(m.content)
  && m.content.some((p: any) => isObject(p) && p.type === "tool" && typeof p.name === "string" && WRITE_TOOLS.has(p.name)
    && isObject(p.state) && p.state.status === WRITTEN_STATUS && isHandoffCall(p.name, p.state.input ?? {}, where))

// #289 (M2, R5's evidence): when this session last completed a write or edit of exactly the handoff in its message read:
// the newest such tool part's own time.completed (m1: 2.4.2's Session.Message.Assistant.Tool `time.{created, ran,
// completed}`; its ToolState.Completed has no time); a part without one is no evidence (no fallback to the message's
// time); null when none has one.
const lastHandoffWrite = (messages: unknown, where: { handoff: string | null; directory: string | null }): number | null => {
  if (!Array.isArray(messages)) return null
  let last: number | null = null
  for (const m of messages) {
    if (!isObject(m) || (m as any).type !== "assistant" || !Array.isArray((m as any).content)) continue
    for (const p of (m as any).content) {
      if (!isObject(p) || (p as any).type !== "tool" || typeof (p as any).name !== "string" || !WRITE_TOOLS.has((p as any).name)) continue
      const state: any = (p as any).state
      if (!isObject(state) || state.status !== WRITTEN_STATUS || !isHandoffCall((p as any).name, state.input ?? {}, where)) continue
      const time: any = (p as any).time
      const at = isObject(time) ? timeOf(time.completed) : null
      if (at !== null && (last === null || at > last)) last = at
    }
  }
  return last
}

const defaultRun = (file: string, args: string[], env: Record<string, string>): Promise<RunResult> =>
  new Promise<RunResult>((done) => {
    try {
      execFile(file, args, { env, timeout: LINE_TIMEOUT_MS, killSignal: "SIGKILL", maxBuffer: 1 << 20, encoding: "utf8", windowsHide: true },
        (error: any, stdout: any, stderr: any) => {
          const code = error === null || error === undefined ? 0 : typeof error.code === "number" ? error.code : null
          const why = code === null ? (error?.killed ? `killed after ${LINE_TIMEOUT_MS / 1000} s` : String(error?.code ?? message(error))) : null
          done({ code, stdout: String(stdout ?? ""), stderr: String(stderr ?? ""), error: why })
        })
    } catch (e) {
      done({ code: null, stdout: "", stderr: "", error: message(e) })
    }
  })

// The stamp of the line files: inode, size, mtime and ctime of each, "none" when absent.
const defaultStamp = (paths: string[]): string => paths.map((p) => {
  try {
    const s = statSync(p)
    return `${s.ino}:${s.size}:${s.mtimeMs}:${s.ctimeMs}`
  } catch (e) {
    const code = (e as { code?: unknown })?.code
    return code === "ENOENT" ? "none" : "error:" + String(code)
  }
}).join("|")

// The port and HTTP Basic header (user opencode) from the v2 home's service.json. No error text carries the file's
// content.
const service = (): { port: number; authorization: string } => {
  if (V2_HOME === null) throw new Error("the plugin does not know the v2 home")
  let port: number
  let password: string
  try {
    const doc = JSON.parse(readFileSync(join(V2_HOME, ".config", "opencode", "service.json"), "utf8"))
    port = doc?.port
    password = doc?.password
  } catch {
    throw new Error("the v2 home's service.json cannot be read as {port, password}")
  }
  if (!Number.isInteger(port) || port < 1 || port > 65535 || typeof password !== "string" || password === "") {
    throw new Error("the v2 home's service.json has no usable port and password")
  }
  return { port, authorization: "Basic " + Buffer.from("opencode:" + password, "utf8").toString("base64") }
}

// One GET on the v2 server: `path` with the service.json credentials.
const defaultServer: Get = async (path, signal) => {
  const { port, authorization } = service()
  return await fetch(`http://127.0.0.1:${port}${path}`, { headers: { authorization }, signal })
}

// One call with a JSON body on the v2 server, with the same credentials.
const defaultSend: Send = async (method, path, body, signal) => {
  const { port, authorization } = service()
  return await fetch(`http://127.0.0.1:${port}${path}`, {
    method, headers: { authorization, "content-type": "application/json" }, body: JSON.stringify(body ?? {}), signal,
  })
}

// `p`, or a rejection naming `what` when `signal` aborts first (a body read that ignores the signal still ends).
const until = <T>(p: Promise<T>, signal: AbortSignal, what: string): Promise<T> => new Promise<T>((done, fail) => {
  const abort = (): void => fail(new Error(`${what} took longer than its time`))
  if (signal.aborted) { abort(); return }
  signal.addEventListener("abort", abort, { once: true })
  p.then((v) => { signal.removeEventListener("abort", abort); done(v) }, (e) => { signal.removeEventListener("abort", abort); fail(e) })
})

// One GET's JSON answer and its size in bytes: a 2xx of at most `max` bytes, read before `signal` aborts; else an error
// naming `what`.
const getJson = async (get: Get, path: string, what: string, signal: AbortSignal, max: number): Promise<{ json: unknown; size: number }> => {
  const answer = await until(Promise.resolve().then(() => get(path, signal)), signal, what)
  return await bodyJson(answer, what, signal, max, false)
}

// A call's JSON answer: a 2xx of at most `max` bytes read before `signal` aborts (`empty`: a 2xx without a body, or
// with an empty one, is null); else an error naming `what`.
const bodyJson = async (answer: Response, what: string, signal: AbortSignal, max: number, empty: boolean): Promise<{ json: unknown; size: number }> => {
  const body = answer.body
  if (!answer.ok) {
    try { void body?.cancel().catch(() => undefined) } catch { /* nothing to cancel */ }
    throw new Error(`${what} answered ${answer.status}`)
  }
  if (body === null) {
    if (empty) return { json: null, size: 0 }
    throw new Error(`${what} answered no body`)
  }
  const reader = body.getReader()
  const chunks: Uint8Array[] = []
  let size = 0
  try {
    for (;;) {
      const { done, value } = await until(reader.read(), signal, what)
      if (done) break
      size += value.byteLength
      if (size > max) throw new Error(`${what} answered more than ${max} bytes`)
      chunks.push(value)
    }
  } catch (e) {
    try { void reader.cancel().catch(() => undefined) } catch { /* already closed */ }
    throw e
  }
  const text = Buffer.concat(chunks).toString("utf8")
  if (empty && text.trim() === "") return { json: null, size }
  try {
    return { json: JSON.parse(text), size }
  } catch {
    throw new Error(`${what} answered no JSON`)
  }
}

// GET /api/session/<id> through the server: the session object (the answer's data, or the answer itself), null for a
// 404, else an error (bounded by API_TIMEOUT_MS and MAX_SESSION_BYTES).
const readSession = async (get: Get, sessionID: string): Promise<unknown | null> => {
  const what = "GET /api/session/<id>"
  const signal = AbortSignal.timeout(API_TIMEOUT_MS)
  const answer = await until(Promise.resolve().then(() => get(`/api/session/${encodeURIComponent(sessionID)}`, signal)), signal, what)
  if (answer.status === 404) {
    try { void answer.body?.cancel().catch(() => undefined) } catch { /* nothing to cancel */ }
    return null
  }
  const { json } = await bodyJson(answer, what, signal, MAX_SESSION_BYTES, false)
  const doc: any = json
  return isObject(doc) && isObject(doc.data) ? doc.data : doc
}

// #303: readInfo's failure when GET /api/session/<id> answered 404 (the session is gone), told apart from a failed read.
class SessionGone extends Error {}

// One call with a JSON body (bounded by API_TIMEOUT_MS and MAX_SESSION_BYTES): its answer, null when empty.
const sendJson = async (send: Send, method: string, path: string, body: unknown, what: string): Promise<unknown> => {
  const signal = AbortSignal.timeout(API_TIMEOUT_MS)
  const answer = await until(Promise.resolve().then(() => send(method, path, body, signal)), signal, what)
  return (await bodyJson(answer, what, signal, MAX_SESSION_BYTES, true)).json
}

// `p`, or a rejection naming `what` after `ms` (a call that ignores its own time; the call itself is not cut).
const within = <T>(p: Promise<T>, ms: number, what: string): Promise<T> => until(p, AbortSignal.timeout(ms), what)

// GET /api/model for `directory` (C1: the location query).
const readModels = async (get: Get, directory: string): Promise<unknown> => {
  const path = `/api/model?${encodeURIComponent("location[directory]")}=${encodeURIComponent(directory)}`
  return (await getJson(get, path, "GET /api/model", AbortSignal.timeout(API_TIMEOUT_MS), MAX_MODELS_BYTES)).json
}

// R1: every message of the session, oldest first: GET /api/session/<id>/message?order=asc, MESSAGE_PAGE per page,
// following cursor.next (as the launcher's Opencode2Api.MessagesAsync), at most MAX_MESSAGE_PAGES pages, `maxBytes` in
// all and `timeoutMs` in all. An answer without a data list, or with a message that is not an object, is a failed read.
const readMessages = async (get: Get, sessionID: string, timeoutMs: number, maxBytes: number): Promise<unknown[]> => {
  const what = "GET /api/session/<id>/message"
  const signal = AbortSignal.timeout(timeoutMs)
  const path = `/api/session/${encodeURIComponent(sessionID)}/message`
  const messages: unknown[] = []
  let query = `?order=asc&limit=${MESSAGE_PAGE}`
  let used = 0
  for (let page = 0; page < MAX_MESSAGE_PAGES; page++) {
    const { json, size } = await getJson(get, path + query, what, signal, maxBytes - used)
    used += size
    const answer: any = json
    const items = isObject(answer) ? answer.data : undefined
    if (!Array.isArray(items)) throw new Error(`${what} answered no data list`)
    for (const item of items) {
      if (!isObject(item)) throw new Error(`${what} answered a message that is not an object`)
      messages.push(item)
    }
    const next = isObject(answer.cursor) ? answer.cursor.next : undefined
    if (typeof next !== "string" || next === "" || items.length === 0) return messages
    query = `?cursor=${encodeURIComponent(next)}&limit=${MESSAGE_PAGE}`
  }
  throw new Error(`${what} has more than ${MAX_MESSAGE_PAGES} pages`)
}

// #281: a newest-first read whose order cannot be trusted (a message without a numeric time.created, or one created
// later than the message before it, across pages): the caller falls back to readMessages.
class OutOfOrder extends Error {}

// #281: the session's messages newest first: GET /api/session/<id>/message?order=desc, MESSAGE_PAGE per page following
// cursor.next (the cursor query as readMessages sends it; not measured on 2.4.2, so every page is checked), stopping as
// soon as `enough` (given the messages read so far, newest first) says the caller has what it needs. The same caps as
// readMessages: MAX_MESSAGE_PAGES pages, `maxBytes` and `timeoutMs` in all. Every message is checked for order as
// OrchestratorReads.NewestFirst does (#296), across pages: a break throws OutOfOrder. The messages oldest first, and
// whether they are the whole history (false: the read stopped at `enough`).
const readNewest = async (get: Get, sessionID: string, timeoutMs: number, maxBytes: number, enough: (newestFirst: unknown[]) => boolean): Promise<{ list: unknown[]; complete: boolean }> => {
  const what = "GET /api/session/<id>/message (newest first)"
  const signal = AbortSignal.timeout(timeoutMs)
  const path = `/api/session/${encodeURIComponent(sessionID)}/message`
  const newest: unknown[] = []
  let query = `?order=desc&limit=${MESSAGE_PAGE}`
  let used = 0
  let before: number | null = null
  for (let page = 0; page < MAX_MESSAGE_PAGES; page++) {
    const { json, size } = await getJson(get, path + query, what, signal, maxBytes - used)
    used += size
    const answer: any = json
    const items = isObject(answer) ? answer.data : undefined
    if (!Array.isArray(items)) throw new Error(`${what} answered no data list`)
    for (const item of items) {
      if (!isObject(item)) throw new Error(`${what} answered a message that is not an object`)
      const created = timeOf((item as any).time?.created)
      if (created === null) throw new OutOfOrder(`${what} answered a message without a time.created`)
      if (before !== null && created > before) throw new OutOfOrder(`${what} answered a message created later than the one before it (not newest first)`)
      before = created
      newest.push(item)
    }
    const next = isObject(answer.cursor) ? answer.cursor.next : undefined
    const last = typeof next !== "string" || next === "" || items.length === 0
    if (last) return { list: newest.reverse(), complete: true }
    if (enough(newest)) return { list: newest.reverse(), complete: false }
    query = `?cursor=${encodeURIComponent(next)}&limit=${MESSAGE_PAGE}`
  }
  throw new Error(`${what} has more than ${MAX_MESSAGE_PAGES} pages`)
}

const defaultLog = (line: string): void => {
  try { process.stderr.write(PREFIX + clean(line, 2000) + "\n") } catch { /* no log */ }
}

const delay = (ms: number): { promise: Promise<void>; cancel: () => void } => {
  let timer: ReturnType<typeof setTimeout> | undefined
  const promise = new Promise<void>((done) => { timer = setTimeout(done, ms) })
  return { promise, cancel: () => { if (timer !== undefined) clearTimeout(timer) } }
}

// Keeps a map at `max` entries, dropping the oldest (insertion order).
const bound = <K, V>(map: Map<K, V>, max: number): void => {
  while (map.size > max) {
    const oldest = map.keys().next()
    if (oldest.done) return
    map.delete(oldest.value)
  }
}

const setup = async (ctx: any) => {
  // m9: opencode's ctx always carries `location`; seams only on a test's ctx without one.
  const seams: Seams = (ctx !== null && typeof ctx === "object" && ctx.location === undefined ? ctx[SEAMS] : undefined) ?? {}
  const env = seams.env ?? process.env
  const now = seams.now ?? (() => Date.now())
  const log = seams.log ?? defaultLog
  const run = seams.run ?? defaultRun
  const stamp = seams.stamp ?? defaultStamp
  const server = seams.server ?? defaultServer
  const readTimeoutMs = seams.readTimeoutMs ?? READ_TIMEOUT_MS
  const maxReadBytes = seams.maxReadBytes ?? MAX_READ_BYTES
  const models = seams.models ?? ((directory: string) => readModels(server, directory))
  const messages = seams.messages ?? ((sessionID: string) => readMessages(server, sessionID, readTimeoutMs, maxReadBytes))
  const steerWaitMs = seams.steerWaitMs ?? STEER_WAIT_MS
  const probeTimeoutMs = seams.probeTimeoutMs ?? PROBE_TIMEOUT_MS
  const send = seams.send ?? defaultSend
  const home = seams.home !== undefined ? seams.home : ((): string | null => { try { return homedir() } catch { return null } })()
  const v2Home = seams.v2Home !== undefined ? seams.v2Home : V2_HOME
  // #298 (M1, minor 5): the passwd home and the password file, found once.
  const passwd = seams.passwdHome !== undefined ? { home: seams.passwdHome, why: "the test's passwd home is null" } : passwdHomeOf()
  if (passwd.home === null) log(`the operator's home (passwd entry) is not known (${passwd.why}); every handoff path is refused (#298)`)
  const password = seams.passwordFile !== undefined ? { file: seams.passwordFile, why: null } : passwordFileOf(env[CONFIG_DIR_VARIABLE], passwd.home)
  if (password.why !== null) log(`the server's password file is not known (${password.why}); a handoff is not checked against it (#298)`)
  const places: DenyPlaces = { passwdHome: passwd.home, passwdWhy: passwd.why, home, v2Home, passwordFile: password.file }
  const problemOf = (h: unknown): string | null => handoffProblem(h, places)
  // The handoff read back (R3, R5): the seam's (a plain string gets the handoffMtime seam's mtime), else
  // defaultReadHandoff with the deny list run again on the opened file's real path (#298, minor 4).
  const readHandoff = (path: string): HandoffRead => {
    if (seams.readHandoff === undefined) return defaultReadHandoff(path, MAX_HANDOFF_BYTES, problemOf)
    const r = seams.readHandoff(path, MAX_HANDOFF_BYTES)
    if (r === null) return { ok: false, refused: null }
    return typeof r === "string" ? { ok: true, text: r, mtime: seams.handoffMtime?.(path) ?? null } : r
  }
  const driveIntervalMs = seams.driveIntervalMs ?? DRIVE_INTERVAL_MS
  const scanFirstMs = seams.scanFirstMs ?? SCAN_FIRST_MS
  const scanIntervalMs = seams.scanIntervalMs ?? SCAN_INTERVAL_MS
  // R4's wait (10.): a test's seam, else the server's environment (a bad value: the default and a log line).
  const failureWaitMs = seams.failureWaitMs ?? ((): number => {
    const wait = waitOf(env[WAIT_VARIABLE])
    if (wait.problem !== null) log(`${wait.problem}; R4's waits are ${waitText(wait.ms)}`)
    return wait.ms
  })()
  // R9's arbitration hold (the plugin-obligations slice): a test's seam, else the server's environment
  // (HOLD_VARIABLE); a value below the invariant's floor (tick latency + ride-out < hold) is refused by holdOf —
  // the default keeps the window and the problem is logged loudly.
  const holdConfigured = seams.holdMs !== undefined || env[HOLD_VARIABLE] !== undefined
  const holdMs = seams.holdMs ?? ((): number => {
    const hold = holdOf(env[HOLD_VARIABLE])
    if (hold.problem !== null) log(`${hold.problem}; the arbitration hold is ${waitText(hold.ms)}`)
    return hold.ms
  })()
  // The two config numbers cross-checked where both are known (the r2b follow-up): a CONFIGURED hold at or above
  // R4's wait would let overdue's successor-create decision fire mid-window — that clock runs from the same trigger
  // the hold runs from — so from then on the decision waits one tick cadence past the hold (see overdue's
  // patience), loudly logged once here. The other clocks are not touched: no-handoff's runs from the crossing
  // (before any trigger), so a hold cannot cover it. The 5..600 bound governs the operator's WAIT; repairing an
  // incoherent pair overrides it only here. An UNCONFIGURED hold (the default) changes nothing: the wait alone
  // governs, as it always has.
  if (holdConfigured && holdMs >= failureWaitMs) {
    log(`${HOLD_VARIABLE} ${waitText(holdMs)} is at or above R4's wait ${waitText(failureWaitMs)}: a failed drive would park successor-create mid-window; its decision waits ${waitText(holdMs + TICK_LATENCY_MS)} (the hold + one tick cadence)`)
  }
  // The drive chains of every instance in this process (14.): session id -> the last drive's promise.
  const drives: Map<string, Promise<void>> = ((globalThis as any)[DRIVES] ??= new Map<string, Promise<void>>())
  // The succession marks of every instance in this process (M1'): predecessor session id -> its Marks.
  const successions: Map<string, Marks> = ((globalThis as any)[SUCCESSIONS] ??= new Map<string, Marks>())
  // #291: the process-wide live mark ({live}: the highest instance number whose hook has fired in this process; 0 before
  // any). A value of another shape is replaced by {live: 0}.
  const liveMark = (): { live: number } => {
    const g = globalThis as any
    const l = g[LIVE]
    if (isObject(l) && Number.isSafeInteger(l.live) && l.live >= 0) return l as { live: number }
    return (g[LIVE] = { live: 0 })
  }
  // #291: this instance's number, taken at setup from the process-wide counter. A value of another shape is replaced by
  // one that starts at the live mark, so an instance set up then is never below it.
  const counter: { last: number } = ((): { last: number } => {
    const g = globalThis as any
    const c = g[INSTANCES]
    if (isObject(c) && Number.isSafeInteger(c.last) && c.last >= 0) return c
    let start = 0
    try { start = liveMark().live } catch { /* a frozen or odd globalThis: 0 */ }
    return (g[INSTANCES] = { last: start })
  })()
  const instance = ++counter.last
  // Every hook of this instance marks it first: live = max(live, this instance's number). Never throws.
  const touch = (): void => {
    try {
      const l = liveMark()
      if (l.live < instance) l.live = instance
    } catch { /* a frozen or odd globalThis: no mark */ }
  }
  // Superseded: a newer instance's hook has fired (the session's hooks fire on one instance only, not always the last one
  // set up: HX-M7-plugin-load r1-r3, HX-R3-reload-realm). Its timers and drives return at once; its hooks still run.
  const superseded = (): boolean => {
    try { return liveMark().live > instance } catch { return false }
  }
  // The sessions whose hooks fired on this instance (an event counts as handled for a session only for one of these).
  const hooked = new Set<string>()
  const marksOf = (sessionID: string): Marks => {
    let mk = successions.get(sessionID)
    if (mk === undefined) {
      mk = {
        triggerAt: null, successorAt: null, successor: null, firstStepSeen: false, sweep: false, decided: null,
        rereadFailedAt: null, sweepSince: null, sweepOpen: null, posting: null,
      }
      successions.set(sessionID, mk)
      bound(successions, MAX_MARKS)
    }
    return mk
  }
  // The decided R4 of a metadata's reloadFailed {at, cause} (another instance's write), kept as the succession's.
  const noteDecided = (sessionID: string, meta: Record<string, unknown> | null): void => {
    const r: any = meta?.reloadFailed
    if (!isObject(r) || typeof r.at !== "string" || r.at === "") return
    if (r.cause !== "no-handoff" && r.cause !== "successor-create" && r.cause !== "successor-first-step") return
    marksOf(sessionID).decided ??= { cause: r.cause, at: r.at }
  }
  // This instance's drives waiting in a chain (one per session at a time).
  const queued = new Set<string>()
  // The sequence of the hooks' R3 marks (writeSeq, endSeq).
  let sequence = 0

  const states = new Map<string, SessionState>()
  // #278: the subscriber's steps of sessions not classified yet (never in states), MAX_SESSIONS at most.
  const unclassified = new Map<string, { message: string; tokens: Tokens }>()
  const roles = new Map<string, "orchestrator" | "other">()
  const classifying = new Set<string>()
  // execute.before's check of a session without a state, one per session at a time (M2).
  const probing = new Map<string, Promise<void>>()
  const lines = new Map<string, { stamp: string; result: Promise<LineResult> }>()
  const limits = new Map<string, Promise<LimitResult>>()

  const blocked = (st: SessionState): boolean => st.atLine || st.failure !== null

  // m5: the hooks' marks alone satisfy R3's trigger (a handoff write, then a turn's end): successor-create's clock
  // starts here, so a drive whose reads fail is not labelled no-handoff.
  const hookTrigger = (sessionID: string, st: SessionState): void => {
    if (st.writeSeq > 0 && st.endSeq > st.writeSeq) marksOf(sessionID).triggerAt ??= now()
  }

  const causeOf = (st: SessionState): Cause | null =>
    st.atLine ? (st.handoff !== null ? "line" : "no-handoff") : st.failure?.cause ?? null

  const state = (sessionId: string): ReloadState | null => {
    const st = states.get(sessionId)
    if (st === undefined) return null
    return {
      fill: st.fill, line: st.line, steered: st.steered.has("line"), blockedSince: st.blockedSince, cause: causeOf(st),
      reloadFailed: st.reloadFailed, done: st.done,
    }
  }

  // A known orchestrator: its role cached as one (from a real answer), or a check has written its state (applied > 0).
  // A state the subscriber made for an unclassified session never makes it known.
  const knownOrchestrator = (sessionID: string): boolean =>
    roles.get(sessionID) === "orchestrator" || (states.get(sessionID)?.applied ?? 0) > 0

  const remember = (sessionID: string, role: "orchestrator" | "other"): void => {
    roles.delete(sessionID)
    roles.set(sessionID, role)
    bound(roles, MAX_ROLES)
    // #278: a step the subscriber kept while the session was not classified moves into states for an orchestrator
    // (a step already there, a check's, is kept), and is dropped for any other.
    const kept = unclassified.get(sessionID)
    unclassified.delete(sessionID)
    if (role === "orchestrator" && kept !== undefined) {
      const st = stateFor(sessionID)
      st.step ??= kept
    }
    if (role === "other") {
      // M4: a session read as a non-orchestrator loses its state, blocked or not (the guard owns it; a kept block would
      // refuse its tools forever, since no drive acts on a non-orchestrator).
      const st = states.get(sessionID)
      if (st !== undefined) {
        states.delete(sessionID)
        if (blocked(st)) log(`session ${sessionID}: no longer reads as an orchestrator, so its block (${causeOf(st)}) and state are dropped; the guard owns it`)
      }
    }
  }

  // The session's state, made when absent and moved to the newest place; past MAX_SESSIONS the oldest unblocked state
  // is dropped (the oldest of all when every one is blocked).
  const stateFor = (sessionID: string): SessionState => {
    let st = states.get(sessionID)
    if (st === undefined) {
      st = {
        step: null, directory: null, handoff: null, handoffProblem: null, model: null, fill: null, line: null,
        atLine: false, failure: null, episode: 0, blockedSince: null, steered: new Set(), pending: new Map(),
        inFlight: new Map(), started: 0, applied: 0, divisor: null, reloadFailed: false, failedWrite: null, done: false,
        lineSince: null, writeSeq: 0, endSeq: 0, written: null, createFailures: 0, repostAt: null, promptAt: null,
        steerCreated: null, crossingCreated: null, oldestRow: null, gateDown: false,
      }
    } else {
      states.delete(sessionID)
    }
    states.set(sessionID, st)
    while (states.size > MAX_SESSIONS) {
      let victim: string | null = null
      for (const [id, s] of states) if (id !== sessionID && !blocked(s)) { victim = id; break }
      if (victim === null) victim = states.keys().next().value as string
      states.delete(victim)
      log(`session ${victim}: its state is dropped (more than ${MAX_SESSIONS} sessions recorded)`)
    }
    return st
  }

  // A session answer read as Info (M3: a classification only from a real answer, the session itself with an object
  // metadata; anything else throws).
  const infoOf = (sessionID: string, answer: any): Info => {
    const info = isObject(answer?.data) ? answer.data : answer
    if (!isObject(info)) throw new Error("the session's answer is not an object")
    if (info.id !== sessionID) throw new Error("the session's answer is not this session (its id differs)")
    const meta = info.metadata
    const archived = timeOf(info.time?.archived) !== null
    // #284 n5: this session's answer with no metadata (absent or null) is a good read: no role, so not an orchestrator;
    // but for a session known as an orchestrator it is a failed read (M3 as before n5): every caller (the check, the
    // subscriber's classify, driveOnce, the scan through its probe's check, compaction, the R4 write, archive and
    // sweep reads) sees a throw, so the check blocks it with session-read and nothing remembers it as "other".
    const plain = meta === undefined || meta === null
    if (plain && knownOrchestrator(sessionID)) throw new Error("the session's answer has no metadata, but this session is known as an orchestrator")
    if (!plain && !isObject(meta)) throw new Error("the session's answer has a metadata that is not an object")
    const parent = info.parentID
    const root = parent === undefined || parent === null || parent === ""
    const orchestrator = !plain && root && meta.role === ORCHESTRATOR
    if (!orchestrator) return { orchestrator: false, directory: "", handoff: undefined, model: null, meta: null, archived, reloadFailed: false, created: null, ref: null, agent: null, refused: [], revert: null }
    const directory = info.location?.directory
    if (typeof directory !== "string" || !isAbsolute(directory)) throw new Error("the orchestrator session has no absolute location.directory")
    const refused: string[] = []
    return {
      orchestrator: true, directory, handoff: meta.handoff, model: modelOf(info.model), meta: { ...meta }, archived,
      reloadFailed: meta.reloadFailed !== undefined && meta.reloadFailed !== null, created: timeOf(info.time?.created),
      ref: refOf(info.model, (why) => refused.push(`the session's model: ${why}`)),
      agent: agentOf(info.agent, (why) => refused.push(`the session's agent: ${why}`)), refused,
      // R9's arbitration: the staged boundary on the session row (the probe's {messageID, files}, null after the
      // commit or the clear), its target when staged.
      revert: isObject(info.revert) && typeof (info.revert as any).messageID === "string" ? (info.revert as any).messageID : null,
    }
  }

  // #283: ctx.session.get bounded by API_TIMEOUT_MS; when it fails (a throw, no answer in time, an answer that is not
  // this session), GET /api/session/<id> through the plugin's server access (a 404 is a failed read too).
  const readInfo = async (sessionID: string): Promise<Info> => {
    let first: string
    const api = ctx?.session
    if (typeof api?.get === "function") {
      try {
        const answer = await within((async () => {
          try { return await api.get({ sessionID }) } catch { return await api.get(sessionID) }
        })(), API_TIMEOUT_MS, "ctx.session.get")
        const info = infoOf(sessionID, answer)
        // Review minor 4: a plain answer (this session, no metadata) is not taken alone: GET /api/session/<id> decides
        // (plain again for this id: not an orchestrator; with metadata: that answer; failed: a failed read).
        const data: any = isObject((answer as any)?.data) ? (answer as any).data : answer
        if (!(data.metadata === undefined || data.metadata === null)) return info
        first = "ctx.session.get answered without metadata"
      } catch (e) {
        first = message(e)
      }
    } else {
      first = "ctx.session.get is missing"
    }
    let answer: unknown
    try {
      answer = await readSession(server, sessionID)
    } catch (e) {
      throw new Error(`${first}; GET /api/session/<id> failed too (${message(e)})`)
    }
    if (answer === null) throw new SessionGone(`${first}; GET /api/session/<id> answered 404`)
    return infoOf(sessionID, answer)
  }

  // The role of a session recorded by the subscriber, looked up beside the loop (never awaited by it).
  const classify = (sessionID: string): void => {
    if (classifying.has(sessionID) || roles.has(sessionID)) return
    classifying.add(sessionID)
    void (async () => {
      try {
        const info = await readInfo(sessionID)
        remember(sessionID, info.orchestrator ? "orchestrator" : "other")
      } catch (e) {
        log(`session ${sessionID}: its metadata cannot be read, so it is not acted on (${message(e)})`)
      } finally {
        classifying.delete(sessionID)
      }
    })()
  }

  // R1, the cache: synchronous, never throws.
  const record = (event: any): void => {
    try {
      const type = String(event?.type ?? "")
      if (EXECUTION_ENDS.has(type)) {
        // R3: a turn of a session at its line ended; a drive (beside the loop, never awaited) decides on the read.
        const data = event?.data ?? event?.properties ?? event
        const sessionID = typeof data?.sessionID === "string" ? data.sessionID : ""
        const st = states.get(sessionID)
        if (st !== undefined && st.atLine && !st.reloadFailed && !st.done) {
          // #291: an event this instance handles for a session whose hooks fire here marks it live first.
          if (hooked.has(sessionID)) touch()
          st.endSeq = ++sequence
          hookTrigger(sessionID, st)
          kick(sessionID)
        }
        return
      }
      if (type !== STEP_ENDED) return
      const data = event?.data ?? event?.properties ?? event
      const sessionID = typeof data?.sessionID === "string" && data.sessionID !== "" ? data.sessionID : null
      if (sessionID === null || roles.get(sessionID) === "other") return
      const messageID = typeof data?.assistantMessageID === "string" && data.assistantMessageID !== "" ? data.assistantMessageID : null
      const tokens = validTokens(data?.tokens) ? tokensOf(data.tokens) : null
      if (messageID === null || tokens === null) return
      // #278: only known orchestrators live in states; a session not classified yet keeps its step in `unclassified`
      // (MAX_SESSIONS, the oldest dropped first) until remember moves it (orchestrator) or drops it (other).
      if (roles.get(sessionID) === "orchestrator" || states.has(sessionID)) {
        stateFor(sessionID).step = { message: messageID, tokens }
      } else {
        unclassified.delete(sessionID)
        unclassified.set(sessionID, { message: messageID, tokens })
        bound(unclassified, MAX_SESSIONS)
      }
      if (!roles.has(sessionID)) classify(sessionID)
    } catch (e) {
      log(`a ${STEP_ENDED} event could not be recorded (${message(e)})`)
    }
  }

  const follow = async (): Promise<void> => {
    const subscribe = ctx?.event?.subscribe
    if (typeof subscribe !== "function") {
      log("ctx.event.subscribe is missing: no step is cached (each check reads the session's messages)")
      return
    }
    let wait = RESUBSCRIBE_FIRST_MS
    for (;;) {
      try {
        for await (const event of subscribe.call(ctx.event, {})) {
          record(event)
          wait = RESUBSCRIBE_FIRST_MS
        }
        log(`the event stream ended; subscribing again in ${wait / 1000} s`)
      } catch (e) {
        log(`the event stream failed (${message(e)}); subscribing again in ${wait / 1000} s`)
      }
      await delay(wait).promise
      wait = Math.min(wait * 2, RESUBSCRIBE_MAX_MS)
    }
  }

  // C2: the model's line from the launcher's one reader, cached while the line files keep their stamp; a failure is not
  // cached (the next check runs the command again).
  const lineOf = (model: string): Promise<LineResult> => {
    const bin = env[LAUNCHER_VARIABLE]
    const configDir = env[CONFIG_DIR_VARIABLE]
    if (typeof bin !== "string" || !isAbsolute(bin)) {
      return Promise.resolve({ ok: false, cause: "no-launcher", why: `${LAUNCHER_VARIABLE} is not set to an absolute path in the server's environment (the unit sets it, plan G18), so the line cannot be read` })
    }
    if (typeof configDir !== "string" || !isAbsolute(configDir)) {
      return Promise.resolve({ ok: false, cause: "no-launcher", why: `${CONFIG_DIR_VARIABLE} is not set to an absolute path in the server's environment (the unit sets it, plan G18), so the line cannot be read` })
    }
    const current = stamp([join(configDir, LINE_FILE), join(dirname(bin), LINE_FILE)])
    const cached = lines.get(model)
    if (cached !== undefined && cached.stamp === current) return cached.result
    const entry = { stamp: current, result: readLine(bin, configDir, model) }
    lines.delete(model)
    lines.set(model, entry)
    bound(lines, MAX_LINES)
    void entry.result.then((r) => { if (!r.ok && lines.get(model) === entry) lines.delete(model) })
    return entry.result
  }

  const readLine = async (bin: string, configDir: string, model: string): Promise<LineResult> => {
    const childEnv: Record<string, string> = {}
    for (const [k, v] of Object.entries(env)) if (typeof v === "string" && !PASSWORD_VARIABLES.includes(k)) childEnv[k] = v
    childEnv[CONFIG_DIR_VARIABLE] = configDir
    let r: RunResult
    try { r = await run(bin, ["context-line", "--model", model, "--json"], childEnv) } catch (e) {
      r = { code: null, stdout: "", stderr: "", error: message(e) }
    }
    if (r.code !== 0) {
      let why = r.error ?? r.stderr.split("\n").find((l) => l.trim() !== "") ?? `exit ${r.code}`
      try {
        const doc = JSON.parse(r.stdout)
        if (typeof doc?.error === "string") why = doc.error
      } catch { /* not the --json error line */ }
      return { ok: false, cause: "line-file", why: r.code === null
        ? `${LAUNCHER_VARIABLE} context-line did not run (${clean(why)}), so the line cannot be read`
        : `context-line.json is invalid (C3): ${clean(why)}` }
    }
    let line: unknown
    let window: unknown
    try {
      const resolved = JSON.parse(r.stdout)?.resolved
      line = resolved?.line
      window = resolved?.window
    } catch { line = undefined }
    if (typeof line !== "number" || !(line > 0 && line <= 1)) {
      return { ok: false, cause: "line-file", why: `${LAUNCHER_VARIABLE} context-line --json gave no line in (0, 1] for ${model}` }
    }
    // #280: the entry's window as the launcher validates one (a positive integer); anything else is no window.
    return { ok: true, line, window: typeof window === "number" && Number.isSafeInteger(window) && window > 0 ? window : null }
  }

  // C1, C5: the model's divisor in the session's directory, a known one cached for the plugin's life.
  const limitOf = (model: string, directory: string): Promise<LimitResult> => {
    const key = model + "\u0000" + directory
    const cached = limits.get(key)
    if (cached !== undefined) return cached
    const result = (async (): Promise<LimitResult> => {
      try {
        const divisor = divisorOf(await models(directory), model)
        return divisor === null
          ? { divisor: null, why: `no context limit for ${model} (C5: GET /api/model lists no positive limit.context for it)` }
          : { divisor, why: null }
      } catch (e) {
        return { divisor: null, why: `GET /api/model failed (${clean(message(e))}), so the context limit of ${model} is not known (C5)` }
      }
    })()
    limits.set(key, result)
    bound(limits, MAX_LIMITS)
    void result.then((r) => { if (r.divisor === null && limits.get(key) === result) limits.delete(key) })
    return result
  }

  const lineText = (st: SessionState): string => {
    const where = st.fill !== null && st.line !== null
      ? `This session's context is at ${percent(st.fill)} of ${steerModel(st.model)}'s limit, at or above its line of ${percent(st.line)}.`
      : "This session's context is at its line."
    if (st.handoff === null) {
      return `${PREFIX}${where} It must hand over now, but ${st.handoffProblem ?? "the session's metadata has no usable \"handoff\""}, so no handoff file can be written and every tool is refused. `
        + "Say in your reply that the session's metadata needs an absolute \"handoff\" path, then end your turn."
    }
    return `${PREFIX}${where} Write your handoff now to ${st.handoff} (the session's metadata "handoff"): the goal, what is done, `
      + "what is in flight (runs, branches, files), the open decisions and the next step, and as a first-level line whether mintable work remains: "
      + "`Succession: continue — <one line: the next round>` or `Succession: none`. Then end your turn. "
      + `From now on every tool but reading and writing ${st.handoff} is refused.`
  }

  // #330: the model is never named here but through the failure's own text, which names one only when it is a
  // MODEL_NAME (lineOf and limitOf run only for one).
  const failureText = (st: SessionState, failure: Failure): string => {
    const allowed = st.handoff !== null ? `every tool but reading and writing ${st.handoff} is refused` : "every tool is refused"
    return `${PREFIX}this orchestrator session's context cannot be checked against its line: ${failure.why}. Until that is fixed, ${allowed}. `
      + "Tell the operator what this message says, then end your turn."
  }

  // R2, the steer: synchronous, never awaited by the check (m3). Once per key and session (m6); one call in flight per
  // key, unanswered after steerWaitMs (m5). M2: the id is deterministic, and the server's id dedupe of `synthetic` is
  // what keeps a resend (retry, reload, restart) from a second delivery (HX-R2-steer-repeat). The skip below is an
  // optimisation for a steer already delivered: a queued one is not in the message read (HX-R2-steer-visible).
  const steer = (sessionID: string, st: SessionState, key: string, text: string, ids: Set<string> | null): void => {
    if (st.steered.has(key) || st.inFlight.has(key)) return
    let kept = st.pending.get(key)
    if (kept === undefined) {
      // R9 (a): the id salts with this life's oldest row (saltedSteerId); one steer per LIFE (a life is the stretch
      // between reverts): within the life the salt is fixed, so the server's id dedupe still delivers it once.
      kept = { id: saltedSteerId(sessionID, key, st.oldestRow), text }
      st.pending.set(key, kept)
    }
    const send = kept
    if (ids !== null && ids.has(send.id)) {
      st.steered.add(key)
      st.pending.delete(key)
      log(`session ${sessionID}: steer ${send.id} (${key}) is already in the session's messages, so it is not sent again`)
      return
    }
    const synthetic = ctx?.session?.synthetic
    if (typeof synthetic !== "function") {
      log(`session ${sessionID}: ctx.session.synthetic is missing, so the ${key} steer cannot be sent (the block holds)`)
      return
    }
    const mark = {}
    st.inFlight.set(key, mark)
    const timer = setTimeout(() => {
      if (st.inFlight.get(key) !== mark) return
      st.inFlight.delete(key)
      log(`session ${sessionID}: steer ${send.id} (${key}) has not answered in ${steerWaitMs / 1000} s; it counts as unanswered and is sent again, with the same id, on the next check`)
    }, steerWaitMs)
    try { (timer as any)?.unref?.() } catch { /* no unref */ }
    void (async (): Promise<void> => {
      try {
        await synthetic.call(ctx.session, { sessionID, id: send.id, text: send.text, delivery: "steer" })
        // R9: a life cleared while this steer was in flight (the revert detection, clearLife) emptied `pending`:
        // the answer marks nothing (a kept `steered` would silence the new life's steer of the same key). The
        // unanswered-then-late path (steerWaitMs passed, inFlight gone, pending kept) still marks steered.
        if (st.pending.get(key) !== send) return
        st.steered.add(key)
        if (st.pending.get(key) === send) st.pending.delete(key)
        log(`session ${sessionID}: steer ${send.id} (${key}) sent`)
      } catch (e) {
        log(`session ${sessionID}: steer ${send.id} (${key}) failed (${clean(message(e))}); it is sent again, with the same id, on the next check`)
      } finally {
        clearTimeout(timer)
        if (st.inFlight.get(key) === mark) st.inFlight.delete(key)
      }
    })()
  }

  // R1: the session's newest finished step, read through the server (a failed read is bad: fail closed for this check),
  // and the ids of the messages read (null when the read failed).
  // #281: `whole` false: newest first (readNewest), stopping at the newest finished step with a positive field or the
  // newest finished one without valid tokens (newestStep's answer, past zero-token steps); a page out of order falls
  // back to the whole read (readMessages, oldest first, its caps). `whole` true, or a messages seam (a test's whole
  // read): the whole read. `partial`: the list is the newest part of the history only. `list`: the messages read
  // (oldest first), null when the read failed.
  type CheckRead = { step: StepRead; ids: Set<string> | null; list: unknown[] | null; partial: boolean }
  const stepOf = async (sessionID: string, whole = false): Promise<CheckRead> => {
    let list: unknown
    let partial = false
    try {
      if (whole || seams.messages !== undefined) {
        list = await messages(sessionID)
      } else {
        try {
          const r = await readNewest(server, sessionID, readTimeoutMs, maxReadBytes, (n) => newestStep([...n].reverse()).kind !== "none")
          list = r.list
          partial = !r.complete
          // Review minor 6: a partial read that does not hold the subscriber's cached step (a server that sorts each
          // page but windows from the oldest messages) is not trusted: the whole read instead. Without a cached step,
          // page 1's window is trusted on its order check alone.
          const cached = states.get(sessionID)?.step ?? unclassified.get(sessionID) ?? null
          if (partial && cached !== null && !idsOf(r.list).has(cached.message)) {
            log(`session ${sessionID}: its newest-first message read does not hold its last seen step ${clean(cached.message, 100)}; the whole history is read instead`)
            list = await messages(sessionID)
            partial = false
          }
        } catch (e) {
          if (!(e instanceof OutOfOrder)) throw e
          log(`session ${sessionID}: its newest-first message read is not in order (${clean(message(e))}); the whole history is read instead`)
          list = await messages(sessionID)
        }
      }
    } catch (e) {
      return { step: { kind: "bad", why: `its messages cannot be read through the server (${clean(message(e))}), so its fill is not known` }, ids: null, list: null, partial: false }
    }
    return { step: newestStep(list), ids: Array.isArray(list) ? idsOf(list) : null, list: Array.isArray(list) ? list : null, partial }
  }

  // #328 m2: the reloadFailed marker found in a message read while the metadata has no reloadFailed and the shared
  // marks hold no decided cause (the deciding process died, or the server restarted, before the metadata write): the
  // decision is taken over as this instance's write (failedWrite: the cause matched from the marker's text, `step-read`
  // when none matches; `at` from the marker's time.created, else now) and kept as the succession's decided mark, so the
  // next drive writes it. True when it set one.
  const markerOnly = (sessionID: string, st: SessionState, list: unknown[] | null, info: Info): boolean => {
    if (info.reloadFailed || st.failedWrite !== null || st.done || list === null) return false
    const mk = marksOf(sessionID)
    if (mk.decided !== null) return false
    const id = saltedSteerId(sessionID, FAILED_KEY, st.oldestRow)
    const marker: any = list.find((m: any) => isObject(m) && m.id === id)
    if (marker === undefined) return false
    const texts = stringsOf(marker)
    const cause = RELOAD_CAUSES.find((c) => texts.some((t) => t.includes(failedText(c)))) ?? "step-read"
    const created = timeOf(marker.time?.created)
    let at: string
    try { at = new Date(created ?? now()).toISOString() } catch { at = new Date(now()).toISOString() }
    st.failedWrite = { cause, at }
    if (cause !== "step-read") mk.decided ??= { cause, at }
    log(`session ${sessionID}: its reloadFailed marker is in its messages but its metadata has no reloadFailed; {at: ${at}, cause: ${cause}} is written by the next drive (#328)`)
    return true
  }

  // R1, the check before a model call (see the header).
  // `probe`: execute.before's or the scan's check (no request model): it may block and refuse, never steer (#282).
  const check = async (request: any, probe = false): Promise<void> => {
    const sessionID = typeof request?.sessionID === "string" ? request.sessionID : ""
    if (sessionID === "" || roles.get(sessionID) === "other") return
    let info: Info
    try { info = await readInfo(sessionID) } catch (e) {
      // M3: a session known as an orchestrator is blocked (fail closed); any other is not acted on (no worker refused).
      if (!knownOrchestrator(sessionID)) {
        log(`session ${sessionID}: its metadata cannot be read, so it is not checked (${message(e)})`)
        return
      }
      const known = stateFor(sessionID)
      known.applied = ++known.started
      return conclude(sessionID, known, null, {
        cause: "session-read",
        why: `this session cannot be read through the server (${clean(message(e))}), so its fill is not known`,
      }, null, probe)
    }
    if (!info.orchestrator) {
      remember(sessionID, "other")
      return
    }
    remember(sessionID, "orchestrator")
    let st = stateFor(sessionID)
    let number = ++st.started
    let model = modelOf(request?.model) ?? info.model
    const reading = stepOf(sessionID)
    if (model === null) {
      // #282: no request model (a probe) and none on the session (opencode2 orchestrator creates it without one): the
      // model of the newest finished assistant message.
      const early = await reading
      if (early.step.kind === "step") model = early.step.model
    }
    let read: CheckRead
    let line: LineResult
    let limit: LimitResult
    if (model === null || model.length > MAX_MODEL_NAME || !MODEL_NAME.test(model)) {
      // #330: the unchecked name is not repeated (this text reaches the failure steer).
      line = { ok: false, cause: "unknown-limit", why: `the model of this call is not known${model === null ? "" : " (its name is not a provider/model name)"}, so its context limit is not known (C5)` }
      limit = { divisor: null, why: line.why }
      read = await reading
    } else {
      [read, line, limit] = await Promise.all([reading, lineOf(model), limitOf(model, info.directory)])
      // #280: no limit from the server: the context-line.json entry's window (`context-line --json`'s
      // resolved.window), the precedence of the launcher's ModelLimits.Resolve; neither: unknown-limit.
      if (limit.divisor === null && line.ok) {
        limit = line.window !== null ? { divisor: line.window, why: null } : { divisor: null, why: `${limit.why}; its context-line.json entry has no window either` }
      }
    }
    // #281: a newest-first read stops at the newest finished step, so the reloadFailed marker may lie past it. Where
    // the marker decides anything (the metadata without reloadFailed, the session at its line or this step at or over
    // it), the whole history is read (readMessages, its caps; past them the step-read block, fail closed).
    // Review minor 3: the trigger uses the tokens conclude's fill uses (the cached ones when they name the same message).
    if (read.partial && !info.reloadFailed && read.ids !== null && !read.ids.has(saltedSteerId(sessionID, FAILED_KEY, (states.get(sessionID) ?? st).oldestRow))
      && read.step.kind === "step" && line.ok && limit.divisor !== null) {
      const held = states.get(sessionID) ?? st
      const tokens = held.step !== null && held.step.message === read.step.message ? held.step.tokens : read.step.tokens
      if (st.atLine || held.atLine || sumOf(tokens) / limit.divisor >= line.line) read = await stepOf(sessionID, true)
    }
    const step = read.step

    // From here to the steer's in-flight mark: no await.
    if (states.get(sessionID) !== st) {
      // #278: the state was dropped (or replaced) during the check: the result goes into the session's current state,
      // never into the dropped object; one a later check already wrote into keeps that check's result.
      // Review minor 5: a session now cached as other (M4 dropped the state) gets no state back from here.
      if (roles.get(sessionID) === "other") {
        log(`session ${sessionID}: its state was dropped during the check and it now reads as not an orchestrator, so this check's result is dropped`)
        return
      }
      const current = stateFor(sessionID)
      // Review minor 5: another check running on the new state (started) or one that wrote it (applied) keeps it.
      if (current.applied > 0 || current.started > 0) {
        log(`session ${sessionID}: its state was replaced during the check and a later check runs on or wrote the new one, so this check's result is dropped`)
        return
      }
      log(`session ${sessionID}: its state was dropped during the check; the result goes into a new one`)
      st = current
      number = ++st.started
    }
    if (number < st.applied) return
    st.applied = number
    // R9's revert detection on the check read (the plugin-obligations slice, every check read tests it): the
    // collapsed listing clears the life before any of this check's results land on it — what follows then rebuilds
    // the cleared state from this (post-revert) read. The anchor (the life's oldest row, the steer keys' salt) is
    // recorded when the state is built: a complete read carries it in its first row, a partial newest-first read
    // takes the pinned one-row fetch (oldestRowOf). A FAILED read (`read.list === null`, or a failed one-row fetch:
    // `undefined`) decides nothing — no collapse, no clear, the anchor stays.
    let firstRow: string | null | undefined
    if (read.list !== null) firstRow = read.partial ? await oldestRowOf(sessionID) : oldestRowId(read.list)
    if (firstRow !== undefined) {
      if (lifeCollapsed(st, firstRow)) {
        clearLife(sessionID, st, firstRow, firstRow === null ? "the history emptied" : `its oldest row changed (${clean(st.oldestRow as string, 60)} -> ${clean(firstRow, 60)})`)
      } else if (st.oldestRow === null) {
        st.oldestRow = firstRow
      }
    }
    const problem = problemOf(info.handoff)
    st.directory = info.directory
    st.handoff = problem === null ? info.handoff as string : null
    st.handoffProblem = problem
    st.model = model
    // R4 holds for the session's life: its metadata's reloadFailed (any instance's decision) never lets it be at its line.
    // #290: the reloadFailed marker in the message read counts exactly as the metadata's reloadFailed.
    // #328 m2: a marker with no metadata key and no decided mark: its write taken over (a drive is kicked below).
    // R9 (a): the marker key salts with this life's oldest row (the salted build posts and matches the salted one;
    // the verb's dual-shape read matches either).
    const marked = read.ids !== null && read.ids.has(saltedSteerId(sessionID, FAILED_KEY, st.oldestRow))
    // #328 m2: a marker with no metadata key and no decided mark: its write taken over (a drive is kicked below).
    const takenOver = marked && markerOnly(sessionID, st, read.list, info)
    if (info.reloadFailed || marked) {
      if (st.atLine) noteDecided(sessionID, info.meta)
      // The marker without the metadata's reloadFailed while the shared marks hold a decided {cause, at} (its write still
      // pending): left to conclude's adopt (unblocked with that cause, logged, kept as this instance's write, a drive
      // kicked to write it). Setting reloadFailed here first would make adopt a no-op, so the write would be lost.
      const d = successions.get(sessionID)?.decided ?? null
      const adoptable = marked && !info.reloadFailed && d !== null && !st.reloadFailed && !st.done
      if (!adoptable) st.reloadFailed = true
    }
    if (limit.divisor !== null) st.divisor = limit.divisor
    let failure: Failure | null = null
    if (step.kind === "none") {
      // m1: no finished step read. A session that had one: step-read. Else the first call: not checked against the
      // line and the limit; it lifts only a step-read block, any other cause stays.
      if (st.step !== null) {
        failure = { cause: "step-read", why: `its message read found no finished step, but this session had one (${clean(st.step.message, 100)}), so its fill is not known` }
      } else if (st.failure !== null && st.failure.cause !== "step-read" && st.failure.cause !== "session-read") {
        // #284 n3: a session-read block is lifted here too (this read succeeded), as the branch below lifts it.
        failure = st.failure
      }
    } else {
      if (!line.ok) failure = { cause: line.cause, why: line.why }
      else st.line = line.line
      if (limit.divisor === null) failure ??= { cause: "unknown-limit", why: limit.why }
      if (step.kind === "bad") {
        failure ??= { cause: "step-read", why: step.why }
      } else {
        // The cache counts only when it names the step the read found newest.
        const tokens = st.step !== null && st.step.message === step.message ? st.step.tokens : step.tokens
        st.step = { message: step.message, tokens }
        if (limit.divisor !== null) st.fill = sumOf(tokens) / limit.divisor
      }
    }
    conclude(sessionID, st, model, failure, read.ids, probe)
    // #328 m2: the taken-over reloadFailed written by a drive (driveOnce goes on for a failedWrite).
    if (takenOver) kick(sessionID)
  }

  // The synchronous end of a check (no await): the line, the failure, the block and the steer. `ids`: the ids of the
  // check's message read, null without one. `probe`: no steer (#282).
  const conclude = (sessionID: string, st: SessionState, model: string | null, failure: Failure | null, ids: Set<string> | null, probe: boolean): void => {
    if (st.reloadFailed && st.atLine) {
      // R4 (another instance's decision, read from the metadata): unblocked for the rest of its life; its successor
      // swept by a drive (n1: a check may see it before any drive of this instance does).
      st.atLine = false
      log(`session ${sessionID}: its metadata says reloadFailed, so it is no longer held at its line`)
      marksOf(sessionID).sweep = true
      kick(sessionID)
    }
    // Another instance's decided R4 whose write has not landed yet: adopted (never at its line again, its write retried).
    // #328 m1: its marker post still in flight: not adopted here (synchronous); a drive, chained behind the deciding
    // one, adopts it once the marker is stored.
    if (adopt(sessionID, st) || postingOf(successions.get(sessionID)) !== null) kick(sessionID)
    if (failure === null && st.fill !== null && st.line !== null && st.fill >= st.line && !st.atLine && !st.reloadFailed) {
      st.atLine = true
      st.lineSince ??= now()
      // #304: at the line anew with no succession under way in the shared marks (no successor, no decided R4, no sweep):
      // the clocks a former life of the session left (a compaction, then a reload or an eviction) start again.
      const old = successions.get(sessionID)
      if (old !== undefined && old.successor === null && old.decided === null && !old.sweep
        && (old.triggerAt !== null || old.successorAt !== null || old.rereadFailedAt !== null || old.sweepSince !== null)) {
        old.triggerAt = null
        old.successorAt = null
        old.rereadFailedAt = null
        old.sweepSince = null
        old.sweepOpen = null
        log(`session ${sessionID}: at its line anew with no succession under way, so the succession's clocks start again`)
      }
      log(`session ${sessionID}: at its line (${percent(st.fill)} >= ${percent(st.line)} of ${model}); its tools are blocked but for its handoff${st.handoff === null ? " (none usable: every tool)" : ""}`)
    }
    const before = st.failure
    st.failure = st.atLine ? null : failure
    if (before !== null && (st.failure === null || st.failure.cause !== before.cause)) st.episode++
    if (st.failure !== null && (before === null || before.cause !== st.failure.cause)) {
      log(`session ${sessionID}: tools blocked (${st.failure.cause}, episode ${st.episode}): ${st.failure.why}`)
    } else if (before !== null && st.failure === null && !st.atLine) {
      log(`session ${sessionID}: unblocked (${before.cause} is gone)`)
    }
    if (blocked(st)) st.blockedSince ??= now()
    else st.blockedSince = null

    if (probe) return
    if (st.atLine) steer(sessionID, st, "line", lineText(st), ids)
    else if (st.failure !== null) steer(sessionID, st, st.failure.cause, failureText(st, st.failure), ids)
  }

  // M2: the check of a session without a state, run by execute.before; one per session at a time.
  const probe = (sessionID: string): Promise<void> => {
    let running = probing.get(sessionID)
    if (running === undefined) {
      running = (async (): Promise<void> => {
        try { await check({ sessionID }, true) } finally { probing.delete(sessionID) }
      })()
      probing.set(sessionID, running)
    }
    return running
  }

  // R2, the block. A session with a checked state: no await. A session without one (none, or only the subscriber's
  // record) whose role is not known as "other": its check first, at most probeTimeoutMs (M2).
  const before = async (call: any): Promise<void> => {
    const sessionID = typeof call?.sessionID === "string" ? call.sessionID : ""
    if (sessionID === "") return
    let st = states.get(sessionID)
    if (st === undefined || st.applied === 0) {
      if (roles.get(sessionID) === "other") return
      let failed = "no check wrote its state"
      const timer = delay(probeTimeoutMs)
      try {
        const done = await Promise.race([probe(sessionID).then(() => true), timer.promise.then(() => false)])
        if (!done) failed = `its check took longer than ${probeTimeoutMs / 1000} s`
      } catch (e) {
        failed = `its check failed (${clean(message(e))})`
      } finally {
        timer.cancel()
      }
      st = states.get(sessionID)
      if (st === undefined || st.applied === 0) {
        // Not proven an orchestrator: untouched (no worker refused). Proven one: fail closed.
        if (!knownOrchestrator(sessionID)) return
        throw new Error(`${PREFIX}this orchestrator session could not be checked against its context line (${failed}), so this tool call is refused; the next check decides again`)
      }
    }
    // The succession's R4 decided by any instance: its line block is lifted here at once, before any drive or sweep;
    // #328 m1: once its marker post in flight (if any) settled, at most API_TIMEOUT_MS (the only await of a session
    // with a state).
    if (await adoptWhenPosted(sessionID, st)) kick(sessionID)
    if (!blocked(st)) return
    const tool = String(call?.tool ?? "")
    if (isHandoffCall(tool, call?.input ?? {}, st)) {
      // m3: every allowed handoff call runs the deny list again (a link placed since the check) and the link count (a
      // hard link: handoffProblem's statSync, links followed).
      const problem = problemOf(st.handoff)
      if (problem === null) return
      log(`session ${sessionID}: a ${clean(tool, 20)} of its handoff is refused: ${problem}`)
      throw new Error(`${PREFIX}this orchestrator session's handoff path is refused now (${problem}), so this ${clean(tool, 20)} is refused`
        + (st.atLine ? "; end your turn" : ""))
    }
    if (st.atLine) {
      throw new Error(st.handoff === null
        ? `${PREFIX}this orchestrator session is at its context line and has no usable handoff path (${st.handoffProblem}), so every tool is refused; end your turn`
        : `${PREFIX}this orchestrator session is at its context line: only reading and writing its handoff ${st.handoff} is allowed; write the handoff there and end your turn`)
    }
    const failure = st.failure as Failure
    throw new Error(`${PREFIX}this orchestrator session's tools are blocked (${failure.cause}): ${failure.why}`
      + (st.handoff === null ? "" : `; only reading and writing ${st.handoff} is allowed`))
  }

  const context = async (request: any): Promise<void> => {
    try { await check(request) } catch (e) {
      log(`the check of session ${String(request?.sessionID ?? "")} failed (${message(e)})`)
    }
  }

  // ---- P3-13: R3, R4, #279 (see 8.-11. and 14. in the header) ----

  // A drive beside the caller: never awaited, never throws out.
  const kick = (sessionID: string): void => { void drive(sessionID) }

  // One drive of a session at a time in the whole process (the chain every instance shares); this instance queues at
  // most one behind it. A drive's every call is bounded, so a chain never stalls for long.
  // #291: a superseded instance drives nothing (the live one's hooks, timers and scan drive the session).
  const drive = (sessionID: string): Promise<void> => {
    if (superseded()) return Promise.resolve()
    if (queued.has(sessionID)) return drives.get(sessionID) ?? Promise.resolve()
    queued.add(sessionID)
    const prior = drives.get(sessionID) ?? Promise.resolve()
    const mine: Promise<void> = prior.catch(() => undefined).then(async () => {
      queued.delete(sessionID)
      // #291: a newer instance's hook fired while this drive waited in the chain: it returns at once.
      if (superseded()) return
      try { await driveOnce(sessionID) } catch (e) {
        const why = clean(message(e))
        // #303: a pending sweep's failed drive, named by the sweep's deadline line.
        const pending = successions.get(sessionID)
        if (pending !== undefined && pending.sweep) pending.sweepOpen = why
        try {
          if (!(await overdue(sessionID, why))) log(`session ${sessionID}: the succession's step failed (${why}); the next drive tries again`)
        } catch (e2) {
          log(`session ${sessionID}: reloadFailed could not be written (${clean(message(e2))}); the next drive writes it again`)
        }
      }
    }).finally(() => { if (drives.get(sessionID) === mine) drives.delete(sessionID) })
    drives.set(sessionID, mine)
    return mine
  }

  // A synthetic steer with a fixed id, bounded by API_TIMEOUT_MS (the server's id dedupe makes a resend safe).
  const postSteer = async (sessionID: string, id: string, text: string): Promise<void> => {
    const synthetic = ctx?.session?.synthetic
    if (typeof synthetic !== "function") throw new Error("ctx.session.synthetic is missing")
    await within(Promise.resolve().then(() => synthetic.call(ctx.session, { sessionID, id, text, delivery: "steer" })), API_TIMEOUT_MS, "ctx.session.synthetic")
  }

  // R4, locally: no line block and no line steer for the rest of the session's life.
  const unblock = (sessionID: string, st: SessionState, why: string): void => {
    const was = st.atLine
    st.reloadFailed = true
    st.atLine = false
    st.pending.delete("line")
    if (!blocked(st)) st.blockedSince = null
    if (was) log(`session ${sessionID}: unblocked: the reload failed (${clean(why)})`)
  }

  // Fix 4: the succession's R4 decided by any instance (the shared mark) taken over by this one for a state not yet
  // reloadFailed: unblocked at once with that cause, and its {cause, at} kept as this instance's failedWrite, so
  // whichever instance drives writes it (a metadata that already holds reloadFailed keeps the earlier by `at`, #329). True
  // when it adopted. Synchronous: the tool guard, a check and a drive call it before any read or sweep, so neither a
  // failing read nor a failing sweep keeps the predecessor blocked, and no instance decides a second cause.
  // #328 m1: while the deciding call's marker post is in flight (the shared `posting` mark), nothing is adopted here
  // ("marker before unblock" for every caller): adoptWhenPosted waits for it; a check's conclude kicks a drive instead.
  const adopt = (sessionID: string, st: SessionState): boolean => {
    const mk = successions.get(sessionID)
    const d = mk?.decided ?? null
    if (d === null || st.reloadFailed || st.done) return false
    if (postingOf(mk) !== null) return false
    st.failedWrite ??= { cause: d.cause, at: d.at }
    unblock(sessionID, st, `${d.cause}: decided for this succession at ${d.at}`)
    return true
  }

  // #328 m1: the marker post in flight under the shared marks (a value of another shape counts as none).
  const postingOf = (mk: Marks | undefined): Promise<void> | null => {
    const p = mk?.posting
    return p instanceof Promise ? p : null
  }

  // #328 m1: adopt after the marker post in flight, if any, has settled, waiting at most API_TIMEOUT_MS (the post's
  // own bound); then the decision is read again (adopt reads the shared marks afresh). Past the bound with the post
  // still in flight nothing is adopted now (the block holds; the next call, check or drive adopts). Never throws.
  const adoptWhenPosted = async (sessionID: string, st: SessionState): Promise<boolean> => {
    const p = postingOf(successions.get(sessionID))
    if (p !== null) {
      const timer = delay(API_TIMEOUT_MS)
      try {
        await Promise.race([p.catch(() => undefined), timer.promise])
      } finally {
        timer.cancel()
      }
    }
    return adopt(sessionID, st)
  }

  // R4: unblocked at once, then reloadFailed {at, cause} written into the metadata (confirmed; else the next drive
  // writes it again), then the successor swept (n3: an unprompted one, or one prompted without a step, is archived; a
  // sweep that fails is tried again on each drive). The succession's cause is the first one decided (fix 4): a decided
  // mark of another instance is adopted instead of `cause`. The sweep runs although the write failed (it rethrows).
  const fail = async (sessionID: string, st: SessionState, cause: ReloadCause, why: string): Promise<void> => {
    const mk = marksOf(sessionID)
    st.failedWrite ??= mk.decided ?? { cause, at: new Date(now()).toISOString() }
    if (st.failedWrite.cause !== "step-read") mk.decided ??= { cause: st.failedWrite.cause, at: st.failedWrite.at }
    const f = st.failedWrite
    // #290: the decision made durable before the unblock: the marker (fixed id, so every instance and retry posts the
    // same one; bounded by API_TIMEOUT_MS). A failed post still unblocks (no session held for ever): the metadata
    // write below is then the only durable record (#328 m3: when that write fails too, the drive's log line
    // "reloadFailed could not be written" is all that remains; accepted, #290).
    // #328 m1: the posting mark, set in the same synchronous run as the decided mark and cleared in the finally, so
    // adopt in this process never unblocks before the marker is stored.
    // R9 (a): the marker key salts with this life's oldest row (saltedSteerId) — a park's marker of one life never
    // collides with another life's keys.
    const failedId = saltedSteerId(sessionID, FAILED_KEY, st.oldestRow)
    const posting = (async (): Promise<void> => {
      try {
        await postSteer(sessionID, failedId, failedText(f.cause))
        log(`session ${sessionID}: the reloadFailed marker ${failedId} (${f.cause}) is posted`)
      } catch (e) {
        log(`session ${sessionID}: the reloadFailed marker could not be posted (${clean(message(e))}); it is unblocked all the same, its metadata write follows`)
      }
    })()
    mk.posting = posting
    try {
      await posting
    } finally {
      if (mk.posting === posting) mk.posting = null
    }
    unblock(sessionID, st, f.cause === cause ? `${cause}: ${why}` : `${f.cause}: decided for this succession at ${f.at} (not ${cause}: ${why})`)
    mk.sweep = true
    try {
      await writeFailure(sessionID, st)
    } finally {
      await sweepLogged(sessionID, null)
    }
  }

  // R4 for a drive that failed (10.): the clock of where the succession stands (successor-first-step once a successor
  // was confirmed, successor-create once the trigger was seen, no-handoff before); past it, that cause is decided.
  // True when it was (the session is then unblocked; its metadata write may still have failed and throw).
  // M1: never once the successor's first step was seen (the archive is retried on each drive, no clock).
  // M1' (b): successor-first-step only after a re-read of the successor's messages shows no step after its prompt
  // (any instance's mark, or a step that finished just before a failed read); a step there sets the mark and decides
  // nothing; the re-read failing decides nothing until twice the wait has passed.
  // M3 (a): no-handoff only after a re-read finds no successor (404); a found one continues as after its create, a
  // failing re-read decides nothing until twice the wait has passed (then no-handoff, so a session never stays
  // blocked for good by a successor read that never answers).
  const overdue = async (sessionID: string, why: string): Promise<boolean> => {
    const st = states.get(sessionID)
    const mk = marksOf(sessionID)
    // Fix 4: a cause another instance decided for this succession is adopted, never a second one decided here.
    if (st !== undefined && adopt(sessionID, st)) {
      await writeFailure(sessionID, st)
      return true
    }
    if (st === undefined || st.done || !st.atLine || st.reloadFailed || st.failedWrite !== null || mk.firstStepSeen) return false
    const [cause, since]: [ReloadCause, number | null] = mk.successorAt !== null ? ["successor-first-step", mk.successorAt]
      : mk.triggerAt !== null ? ["successor-create", mk.triggerAt] : ["no-handoff", st.crossingCreated ?? st.steerCreated ?? st.lineSince]
    // The cross-checked patience of successor-create (the r2b follow-up; the loud log at the setup): a CONFIGURED
    // hold at or above R4's wait must not be raced by this decision — the clock runs from the same trigger the hold
    // runs from — so the decision waits one tick cadence past the hold. No configured hold (the default), or any
    // other cause: the wait alone, as it always has.
    const patience = cause === "successor-create" && holdConfigured && holdMs >= failureWaitMs ? holdMs + TICK_LATENCY_MS : failureWaitMs
    if (since === null || now() - since < patience) return false
    if (cause === "successor-first-step" && mk.successor !== null) {
      const nextId = mk.successor
      try {
        const list = await messages(nextId)
        if (!Array.isArray(list)) throw new Error("the successor's messages are not a list")
        if (tookStep(list, steerId(nextId, "succession"))) {
          mk.firstStepSeen = true
          log(`session ${sessionID}: successor-first-step is not decided: its successor ${nextId} took a step after its prompt; the archive is retried`)
          return false
        }
      } catch (e) {
        // #302: the first failed re-read in this process starts a wait of its own (after a server restart the marks
        // are fresh and successorAt is the old time.created: no decision on two failed reads alone).
        mk.rereadFailedAt ??= now()
        if (now() - since < 2 * failureWaitMs || now() - Math.max(since, mk.rereadFailedAt) < failureWaitMs) {
          log(`session ${sessionID}: successor-first-step is not decided: whether its successor ${nextId} took a step could not be read (${clean(message(e))})`)
          return false
        }
        why = `${why}; the successor's messages could not be read either (${clean(message(e))})`
      }
    }
    if (cause === "no-handoff") {
      // R9's fired-held-drive rule (r3): a life the declaration gate stood down (`Succession: none`/missing/malformed)
      // decides no no-handoff park, and a boundary a revert triple staged holds the spawn (the verb is mid-triple).
      if (st.gateDown) return false
      let found: { info: Info; nextId: string; expected: Record<string, unknown>; h: Inherited; succ: unknown } | null = null
      try {
        const info = await readInfo(sessionID)
        if (!info.orchestrator || info.meta === null || info.archived || info.reloadFailed) return false
        if (info.revert !== null) return false
        const h = st.handoff === null ? null : inherited(info.meta, st.handoff)
        if (h !== null) {
          const nextId = successorId(h.track, h.run, h.generation + 1)
          const succ = await readSession(server, nextId)
          if (succ !== null) found = { info, nextId, expected: successorMeta(sessionID, h), h, succ }
        }
      } catch (e) {
        if (now() - since < 2 * failureWaitMs) {
          log(`session ${sessionID}: no-handoff is not decided: whether its successor exists could not be read (${clean(message(e))})`)
          return false
        }
        why = `${why}; the successor could not be read either (${clean(message(e))})`
      }
      if (found !== null) {
        log(`session ${sessionID}: its successor ${found.nextId} exists, so no-handoff is not decided; the succession goes on`)
        try {
          await afterCreate(sessionID, st, found.info, found.nextId, found.expected, found.h, found.succ)
        } catch (e) {
          log(`session ${sessionID}: the succession's step failed (${clean(message(e))}); the next drive tries again`)
        }
        // Handled here (logged; any cause afterCreate decided is its own), so the caller logs nothing more.
        return true
      }
    }
    await fail(sessionID, st, cause, `the succession's step kept failing for ${waitText(patience)} (${why})`)
    return true
  }

  // R4's metadata write: re-read first and write the whole object (ctx.session.update replaces it; PATCH when that
  // fails), then a re-read must show reloadFailed. A metadata that already has it (another instance) keeps the earlier
  // value by `at` (#329, see writeFailure).
  // The whole metadata written: ctx.session.update (bounded), PATCH /api/session/<id> when it fails.
  const putMeta = async (sessionID: string, metadata: Record<string, unknown>): Promise<void> => {
    const update = ctx?.session?.update
    if (typeof update === "function") {
      try {
        await within(Promise.resolve().then(() => update.call(ctx.session, { sessionID, metadata })), API_TIMEOUT_MS, "ctx.session.update")
        return
      } catch (e) {
        log(`session ${sessionID}: ctx.session.update failed (${clean(message(e))}); PATCH /api/session/<id> instead`)
      }
    }
    await sendJson(send, "PATCH", `/api/session/${encodeURIComponent(sessionID)}`, { metadata }, "PATCH /api/session/<id>")
  }

  // #299: the confirming read is compared, on every key but reloadFailed (the one key this write sets), with the read
  // before the write; a difference is a concurrent writer's: merged (its keys win; reloadFailed is the kept one, see
  // #329) and written again, WRITE_ATTEMPTS writes in all, then logged and the last confirmed state kept.
  // #329: a reloadFailed other than this instance's (found at entry or on any confirming read) is compared by `at`:
  // the earlier is kept (theirs is never written over when it is earlier; ours is written, or written again, when it
  // is earlier), both logged once, and every log line names the value actually read. Without compare-and-set a later
  // value can still win the plain lost-update race; the earlier wins whenever either side re-reads after the other.
  const writeFailure = async (sessionID: string, st: SessionState): Promise<void> => {
    const f = st.failedWrite
    if (f === null) return
    const info = await readInfo(sessionID)
    if (!info.orchestrator || info.meta === null) throw new Error("the predecessor is no longer an orchestrator session, so reloadFailed is not written")
    const ours = { at: f.at, cause: f.cause }
    const oursText = `{at: ${f.at}, cause: ${f.cause}}`
    const atOf = (v: unknown): number => isObject(v) && typeof (v as any).at === "string" ? Date.parse((v as any).at) : NaN
    // The value to have in the metadata: ours, or a read value whose `at` is not later than it.
    let target: unknown = ours
    let both = false
    // A read reloadFailed against the target: true when it is the one kept (equal, or earlier by `at`).
    const keepRead = (read: unknown, readText: string, where: string): boolean => {
      if (sameJson(read, target)) return true
      const readAt = atOf(read)
      const targetAt = atOf(target)
      const keep = Number.isFinite(readAt) && (!Number.isFinite(targetAt) || readAt <= targetAt)
      if (!both) {
        both = true
        log(`session ${sessionID}: ${where} shows another writer's reloadFailed ${readText}, not this one ${oursText}; the earlier by "at" is kept: ${keep ? "theirs" : "this one, written again"}`)
      }
      if (keep) {
        target = read
        // Review note: the adopted value is kept as this instance's failedWrite, so a drive after a throw compares
        // against the earliest value seen, not ours (when its cause is not one this plugin writes, ours stays).
        const cause = (read as any).cause
        if (cause === "step-read" || RELOAD_CAUSES.includes(cause)) st.failedWrite = { cause, at: (read as any).at }
      }
      return keep
    }
    const without = (meta: Record<string, unknown>): Record<string, unknown> => {
      const rest: Record<string, unknown> = { ...meta }
      delete rest.reloadFailed
      return rest
    }
    let shown = oursText
    let base: Record<string, unknown> = info.meta
    let write = true
    if (info.reloadFailed) {
      // #329 at entry (another instance's value, or this one's after lost writes): rewritten only when ours is earlier.
      const read: unknown = info.meta.reloadFailed
      const readText = sameJson(read, ours) ? oursText : clean(safeJson(read), 200)
      if (keepRead(read, readText, "the metadata")) {
        shown = readText
        write = false
      } else base = without(info.meta)
    }
    for (let attempt = 1; write; attempt++) {
      const metadata = { ...base, reloadFailed: target }
      await putMeta(sessionID, metadata)
      const again = await readInfo(sessionID)
      if (!again.orchestrator || again.meta === null) throw new Error("the predecessor no longer reads as an orchestrator session after the reloadFailed write")
      const changed = changedKeys(base, again.meta, "reloadFailed")
      const changedText = changed.map((k) => clean(k, 40)).join(", ")
      if (!again.reloadFailed) {
        if (changed.length === 0) throw new Error("the metadata does not show reloadFailed after the write")
        if (attempt >= WRITE_ATTEMPTS) throw new Error(`the metadata does not show reloadFailed after ${attempt} writes (a concurrent writer changed ${changedText})`)
        log(`session ${sessionID}: a concurrent writer changed ${changedText} of its metadata during the reloadFailed write; merged and written again`)
        base = without(again.meta)
        continue
      }
      // #329 on every confirming read, before the changed test.
      const read: unknown = again.meta.reloadFailed
      const readText = sameJson(read, ours) ? oursText : clean(safeJson(read), 200)
      const kept = keepRead(read, readText, "the confirming read")
      if (kept) shown = readText
      if (changed.length === 0) {
        if (kept) break
        if (attempt >= WRITE_ATTEMPTS) throw new Error(`another writer's reloadFailed ${readText} replaced the earlier one after ${attempt} writes`)
        base = without(again.meta)
        continue
      }
      if (attempt >= WRITE_ATTEMPTS) {
        // A later value than the kept one is never confirmed as written: failedWrite stays, the next drive compares again.
        if (!kept) throw new Error(`the metadata shows a later reloadFailed ${readText} after ${attempt} writes (a concurrent writer changed ${changedText})`)
        log(`session ${sessionID}: a concurrent writer changed ${changedText} of its metadata after each of ${attempt} reloadFailed writes; the last confirmed metadata (which shows reloadFailed ${readText}) is kept`)
        break
      }
      log(`session ${sessionID}: a concurrent writer changed ${changedText} of its metadata during the reloadFailed write; merged and written again`)
      // Their keys win; reloadFailed is the kept one (theirs when it is earlier: never ours written over it).
      base = without(again.meta)
    }
    st.failedWrite = null
    log(`session ${sessionID}: reloadFailed ${shown} is in its metadata`)
  }

  // R9's revert detection (the plugin-obligations slice): the COLLAPSED-LISTING signal — the history emptied, or the
  // oldest-row id changed (whatever its type) from the life the state was built for, while `atLine`/`step` was set.
  // `first`: the read's oldest row id (null: none listed). The anchor is the state's `oldestRow` (null: not recorded
  // yet — nothing to compare, the read itself records the life).
  const lifeCollapsed = (st: SessionState, first: string | null): boolean => {
    if (st.oldestRow === null) return false
    if (!(st.atLine || st.step !== null)) return false
    return first === null || first !== st.oldestRow
  }

  // The listing's oldest row id, whatever its type (null: none listed or none carries an id).
  const oldestRowId = (list: unknown[]): string | null => {
    const first: any = Array.isArray(list) && list.length > 0 ? list[0] : null
    return isObject(first) && typeof first.id === "string" && first.id !== "" ? first.id : null
  }

  // The pinned one-row fetch (R9 (a)'s owning fetch): the anchor and the salt of a check whose newest-first read can
  // stop before the oldest row. GET /api/session/<id>/message?order=asc&limit=1 — the route's order/limit parameters
  // are measured in use (R2's reads); null when the listing is empty, undefined when the fetch fails (a timeout, a
  // 5xx, an answer without a data list): a failed read decides nothing, the anchor stays as it is.
  const oldestRowOf = async (sessionID: string): Promise<string | null | undefined> => {
    try {
      const { json } = await getJson(server, `/api/session/${encodeURIComponent(sessionID)}/message?order=asc&limit=1`,
        "GET /api/session/<id>/message (oldest row)", AbortSignal.timeout(API_TIMEOUT_MS), MAX_SESSION_BYTES)
      const items = isObject(json) ? (json as any).data : undefined
      if (!Array.isArray(items)) return undefined
      return oldestRowId(items)
    } catch (e) {
      log(`session ${sessionID}: its oldest row could not be read (${clean(message(e))}); the life's anchor and salt stay as they are`)
      return undefined
    }
  }

  // R9's clearing (the plugin-obligations slice, the re-review's BLOCKER — the built code kept it all): the reverted
  // life's state cleared EXACTLY — `atLine`+`lineSince`; the cached `step` and the `fill` from it (a kept `step`
  // fails every new check `step-read`); the held `failure`; the steer keys' `steered`/`pending` (and `inFlight`; a
  // kept pair spawns or re-posts the steer after the revert); the hooks' `writeSeq`/`endSeq`/`written`; the crossing
  // and line times `crossingCreated`/`steerCreated`; and the shared `decided`/`successor` marks with the #304 clocks
  // (trigger, successor, reread, sweep; `firstStepSeen` with them: a kept one would silence the new life's R4) —
  // then the next check or drive rebuilds from the new read. `first` is the collapsed read's oldest row: the new
  // life's anchor (null while the listing is empty). NOT the duty's: a pending `sweep` of a fired spawn's real
  // successor keeps sweeping, the marker post in flight (`posting`) is awaited elsewhere, the metadata's
  // `reloadFailed` (a park outlives a revert — the plugin stands down, the tick runs the ladder) and the durable
  // keys that re-adopt it. `gateDown` is the life's own, cleared with it.
  const clearLife = (sessionID: string, st: SessionState, first: string | null, why: string): void => {
    st.atLine = false
    st.lineSince = null
    st.step = null
    st.fill = null
    st.failure = null
    st.steered.clear()
    st.pending.clear()
    st.inFlight.clear()
    st.writeSeq = 0
    st.endSeq = 0
    st.written = null
    st.crossingCreated = null
    st.steerCreated = null
    st.oldestRow = first
    st.gateDown = false
    const mk = marksOf(sessionID)
    mk.decided = null
    mk.successor = null
    mk.firstStepSeen = false
    mk.triggerAt = null
    mk.successorAt = null
    mk.rereadFailedAt = null
    mk.sweepSince = null
    mk.sweepOpen = null
    log(`session ${sessionID}: its history collapsed (${why}); the reverted life's state is cleared (atLine, step+fill, failure, steer keys, write/end marks, crossing/line times, decided/successor and the #304 clocks) and rebuilds from the new read`)
  }

  // R9's declaration gate (the plugin-obligations slice; the R3 amendment): the first-level `Succession:` line of a
  // handoff, read back through the same #298 safe-read the trigger's read-back makes. `Succession: continue …`
  // spawns; `Succession: none` — and a missing or malformed line, Q3's default — spawns nothing (the verb's
  // needs-attention notice stays the verb's side; the plugin just stands down).
  const successionVerdict = (sessionID: string, st: SessionState): { up: boolean; why: string } => {
    if (st.handoff === null) return { up: false, why: "no usable handoff path" }
    const read = readHandoff(st.handoff)
    if (!read.ok) return { up: false, why: read.refused !== null ? `the handoff does not read back (${read.refused})` : "the handoff reads back empty" }
    for (const raw of read.text.split("\n")) {
      if (/^[ \t]/.test(raw)) continue
      const m = /^Succession:[ \t]*(.*)$/.exec(raw)
      if (m === null) continue
      const value = m[1].trim()
      if (value === "none") return { up: false, why: "it declares Succession: none" }
      if (/^continue(?:\s|$)/.test(value)) return { up: true, why: `it declares ${clean(value, 60)}` }
      return { up: false, why: `its Succession: line is malformed (${clean(value, 60)})` }
    }
    return { up: false, why: "no Succession: line" }
  }

  // The crossing step in a message read of the predecessor: the first finished step whose fill reached the line (-1:
  // none found, or the divisor or the line not known).
  const crossingOf = (st: SessionState, list: unknown[]): number => {
    if (st.divisor === null || st.line === null) return -1
    for (let i = 0; i < list.length; i++) {
      const m: any = list[i]
      if (!isObject(m) || !finished(m) || !validTokens(m.tokens)) continue
      const t = tokensOf(m.tokens)
      if (t !== null && sumOf(t) / st.divisor >= st.line) return i
    }
    return -1
  }

  // R3's trigger in a message read of the predecessor (oldest first), with the hooks' marks (8.).
  const triggered = (st: SessionState, list: unknown[], steerAt: number): boolean => {
    let anchor = crossingOf(st, list)
    if (anchor < 0) anchor = steerAt
    let write = -1
    if (anchor >= 0) {
      for (let i = anchor + 1; i < list.length; i++) if (wroteHandoff(list[i], st)) write = i
    }
    const readEnded = write >= 0 && list.slice(write + 1).some((m: any) => isObject(m) && m.type === "idle")
    const hookEnded = st.writeSeq > 0 && st.endSeq > st.writeSeq
    return (write >= 0 || st.writeSeq > 0) && (readEnded || hookEnded)
  }

  // The successor's metadata (I6): the predecessor's track, owner, run and handoff, generation + 1, the predecessor.
  type Inherited = { track: string; run: string; owner: string; generation: number; handoff: string }
  const inherited = (meta: Record<string, unknown>, handoff: string): Inherited | null => {
    const { track, run, owner, generation } = meta as any
    // #293: track and owner as OwnerKeys.ValidTrack, run as OwnerKeys.RunId (SessionMeta.Checked's checks), so nothing
    // unchecked reaches the succession prompt, the successor's metadata or its id's hash input.
    if (!validTrack(track) || !validRunId(run) || !validTrack(owner)) return null
    if (typeof generation !== "number" || !Number.isSafeInteger(generation) || generation < 1) return null
    return { track, run, owner, generation, handoff }
  }
  const successorMeta = (sessionID: string, h: Inherited): Record<string, unknown> =>
    ({ track: h.track, role: ORCHESTRATOR, run: h.run, owner: h.owner, generation: h.generation + 1, handoff: h.handoff, predecessor: sessionID })

  // Why a session answer is not the expected successor, or null.
  const successorProblem = (answer: any, id: string, expected: Record<string, unknown>, directory: string): string | null => {
    if (!isObject(answer) || answer.id !== id) return `the answer for ${id} is not that session`
    const parent = answer.parentID
    if (!(parent === undefined || parent === null || parent === "")) return `${id} is a child session`
    if (!isObject(answer.metadata)) return `${id} has no metadata object`
    for (const [key, value] of Object.entries(expected)) {
      if (answer.metadata[key] !== value) return `${id}'s metadata ${key} is not ${JSON.stringify(value)}`
    }
    if (answer.location?.directory !== directory) return `${id} is not in ${directory}`
    if (timeOf(answer.time?.archived) !== null) return `${id} is archived`
    return null
  }

  const successionText = (sessionID: string, h: Inherited): string =>
    `${PREFIX}This session continues the work of orchestrator session ${sessionID} (track ${h.track}, generation ${h.generation + 1}), `
    + `which reached its context line and wrote its handoff. Read ${h.handoff} first, then go on from its next step.`

  // One step of the succession of a session at its line (9.-11.), decided from what the server holds.
  const driveOnce = async (sessionID: string): Promise<void> => {
    const st = states.get(sessionID)
    const mk = successions.get(sessionID)
    // n1, n3: a sweep pending is driven with or without a state of this instance (after a reload too), unblocked.
    const sweeping = mk !== undefined && mk.sweep
    // Fix 4: the succession's decided R4 (any instance's) unblocks a predecessor held here before any read or sweep.
    if (st !== undefined) adopt(sessionID, st)
    if (!sweeping && (st === undefined || st.done || (!st.atLine && st.failedWrite === null))) return
    let info: Info
    try {
      info = await readInfo(sessionID)
    } catch (e) {
      // #303: a predecessor that is gone (404) settles its sweep (logged); any other failure is the drive's, and a sweep
      // past its deadline settles here too (a pending reloadFailed write is still retried: failedWrite drives on).
      if (sweeping && e instanceof SessionGone) return settleSweep(sessionID, mk as Marks, `its successor is not swept: the predecessor itself is gone (${clean(message(e))})`)
      if (sweeping) sweepOverdue(sessionID, mk as Marks)
      throw e
    }
    // M4: no longer an orchestrator: its state (and any block) is dropped, the guard owns it.
    if (!info.orchestrator) {
      if (sweeping) {
        mk.sweep = false
        log(`session ${sessionID}: no longer reads as an orchestrator, so its successor is not swept`)
      }
      return remember(sessionID, "other")
    }
    if (info.meta === null) return
    if (sweeping) {
      if (info.reloadFailed) noteDecided(sessionID, info.meta)
      if (st !== undefined && info.reloadFailed && st.atLine) unblock(sessionID, st, "its metadata says reloadFailed")
      if (st !== undefined) adopt(sessionID, st)
      // Fix 4: a failing write never holds the sweep back (both are tried again on the next drive).
      if (st !== undefined && st.failedWrite !== null && !info.archived) {
        try {
          await writeFailure(sessionID, st)
        } catch (e) {
          log(`session ${sessionID}: reloadFailed could not be written (${clean(message(e))}); the next drive writes it again`)
        }
      }
      return await sweepLogged(sessionID, info.meta)
    }
    if (st === undefined) return
    if (info.archived) {
      st.done = true
      log(`session ${sessionID}: archived, so its succession is over`)
      return
    }
    if (st.failedWrite !== null) return await writeFailure(sessionID, st)
    if (info.reloadFailed) return await abandon(sessionID, st, info, "its metadata already says reloadFailed")
    // n5: the successor's first step was seen (by any instance): straight to the archive, no successor message read.
    const marks = marksOf(sessionID)
    if (marks.firstStepSeen && marks.successor !== null) {
      // #305: one read of the successor (no message read) before the predecessor is archived: one an outside actor
      // archived or deleted meanwhile takes the confirmation's path (successor-create; the predecessor stays live). A
      // failed read throws: nothing is archived now, the next drive tries again (no cause: the first step was seen).
      const nextId = marks.successor
      let succ: unknown
      try {
        succ = await readSession(server, nextId)
      } catch (e) {
        throw new Error(`the successor ${nextId} could not be read before the predecessor's archive (${message(e)})`)
      }
      const h = st.handoff === null ? null : inherited(info.meta, st.handoff)
      const problem = succ === null ? `${nextId} does not exist (404)`
        : successorProblem(succ, nextId, h === null ? { predecessor: sessionID } : successorMeta(sessionID, h), info.directory)
      if (problem !== null) return await fail(sessionID, st, "successor-create", `the successor's confirmation before the predecessor's archive failed: ${problem}`)
      return await archive(sessionID, st, nextId)
    }
    const list = await messages(sessionID)
    if (!Array.isArray(list)) throw new Error("the predecessor's messages are not a list")
    // R9's revert detection on the drive read (the plugin-obligations slice, every drive read tests it): the
    // collapsed listing clears the life and the drive ends — the next check or drive rebuilds from the new read.
    // The anchor is recorded at the state's build (the whole read's first row is the oldest one).
    if (st.oldestRow === null) st.oldestRow = oldestRowId(list)
    if (lifeCollapsed(st, oldestRowId(list))) {
      clearLife(sessionID, st, oldestRowId(list), oldestRowId(list) === null ? "the history emptied" : `its oldest row changed (${clean(st.oldestRow as string, 60)} -> ${clean(oldestRowId(list) as string, 60)})`)
      return
    }
    // #290: the reloadFailed marker counts exactly as the metadata's reloadFailed (no new succession).
    // #328 m2: with no metadata key and no decided mark, its write is taken over (the next drive writes it).
    // R9 (a): the marker key salts with this life's oldest row (the salted build posts and matches the salted one).
    if (idsOf(list).has(saltedSteerId(sessionID, FAILED_KEY, st.oldestRow))) {
      markerOnly(sessionID, st, list, info)
      return await abandon(sessionID, st, info, "its reloadFailed marker is in its messages")
    }
    const lineId = saltedSteerId(sessionID, "line", st.oldestRow)
    const steerAt = list.findIndex((m: any) => isObject(m) && m.id === lineId)
    if (steerAt >= 0) st.steerCreated ??= timeOf((list[steerAt] as any).time?.created)
    // #292: no-handoff's clock from the crossing message's time.created (the step `triggered` anchors on), so a reload
    // before the line steer is listed does not start it again; unknown: the line steer's, else when this instance saw
    // the line (never shorter than the wait from the crossing).
    const crossing = crossingOf(st, list)
    if (crossing >= 0) st.crossingCreated ??= timeOf((list[crossing] as any).time?.created)
    const since = st.crossingCreated ?? st.steerCreated ?? st.lineSince
    const fired = triggered(st, list, steerAt)
    if (fired) marks.triggerAt ??= now()
    // R9's arbitration hold (the plugin-obligations slice, r2): the spawn waits for the config-bounded window after
    // the handoff write and turn end (three of the tick's 30 s cadences by default), and a boundary a refused commit
    // left staged holds it while the verb's triple is in flight — the detection above re-checked this drive's fresh
    // read first, so a hold that reaches here found no collapse. A held drive decides NO spawn and NO no-handoff park
    // (the fired-held-drive rule, r3): it returns here, before the spawn and the park's fall-through below.
    if (info.revert !== null || (marks.triggerAt !== null && now() - marks.triggerAt < holdMs)) {
      log(`session ${sessionID}: the spawn is held (${info.revert !== null ? `a boundary is staged on ${clean(info.revert, 60)}` : `the arbitration hold runs ${Math.max(0, Math.ceil((holdMs - (now() - (marks.triggerAt as number))) / 1000))} s more`}); no spawn, no no-handoff park`)
      return
    }
    if (st.handoff !== null) {
      const h = inherited(info.meta, st.handoff)
      // 9.: the metadata to inherit is checked at the trigger; before it the session stays blocked as at its line
      // (#279 and no-handoff below still apply).
      if (h === null && fired) {
        return await fail(sessionID, st, "successor-create", "the predecessor's metadata has no track, owner, run and integer generation to inherit (each valid as the launcher checks it: ValidTrack, RunId)")
      }
      if (h !== null) {
        const nextId = successorId(h.track, h.run, h.generation + 1)
        const expected = successorMeta(sessionID, h)
        let existing: unknown = null
        try {
          existing = await readSession(server, nextId)
        } catch (e) {
          // M3 (a): a failed read throws, before the trigger too (another instance may have created the successor):
          // no-handoff is decided only in a drive whose successor read answered 404, else overdue re-reads it.
          throw new Error(`the successor ${nextId} could not be read (${message(e)})`)
        }
        if (existing !== null) return await afterCreate(sessionID, st, info, nextId, expected, h, existing)
        if (fired) {
          // R9's declaration gate (the plugin-obligations slice; the R3 amendment — the plugin today spawns on write
          // plus turn end with no gate): the Succession: line of the handoff this drive would spawn from, read back
          // through the same #298 safe-read the trigger's read-back makes. `none`, a missing or malformed line (and a
          // handoff that does not read back) spawn nothing: the plugin stands down (the needs-attention notice stays
          // the verb's side), the drive ends, and NO no-handoff park is decided — a drive ended at this gate is a
          // FIRED drive, its own handoff evidence (r3; the mark `gateDown` holds the suppression for the life).
          const verdict = successionVerdict(sessionID, st)
          if (!verdict.up) {
            if (!st.gateDown) {
              st.gateDown = true
              log(`session ${sessionID}: the declaration gate stands the spawn down (${verdict.why}); no succession is spawned and no no-handoff park is decided`)
            }
            return
          }
          const back = readHandoff(h.handoff)
          if (back.ok) return await createSuccessor(sessionID, st, info, nextId, expected, h, list)
          log(back.refused !== null
            ? `session ${sessionID}: its handoff ${h.handoff} was written but is not read: ${back.refused}`
            : `session ${sessionID}: its handoff ${h.handoff} was written but does not read back as a non-empty file`)
        }
      }
    }
    // #279: the turn ended (the newest message idle) and the line steer is not listed: post it again, same id.
    const last: any = list.length > 0 ? list[list.length - 1] : null
    if (steerAt < 0 && isObject(last) && last.type === "idle" && (st.repostAt === null || now() - st.repostAt >= REPOST_WAIT_MS)) {
      st.repostAt = now()
      try {
        await postSteer(sessionID, lineId, lineText(st))
        log(`session ${sessionID}: its turn ended without the line steer ${lineId} delivered; posted again with the same id`)
      } catch (e) {
        log(`session ${sessionID}: the line steer ${lineId} could not be posted again (${clean(message(e))})`)
      }
    }
    if (since !== null && now() - since >= failureWaitMs) {
      // R9's fired-held-drive rule (r3): a drive the hold or a boundary held returned above; a drive the declaration
      // gate ended (`none`/missing/malformed) marked the life gateDown — neither decides the no-handoff park (the
      // fired drive is its own handoff evidence).
      if (st.gateDown) return
      return await fail(sessionID, st, "no-handoff", `no handoff written and turn ended within ${waitText(failureWaitMs)} of the line steer`)
    }
  }

  // R3 (9.): the successor's model and agent, from the predecessor's newest finished assistant message, else
  // from the predecessor session (each on its own; null when neither names one).
  // #294: a model or agent named there but refused by refOf/agentOf is left out (the server default), with a log line;
  // one not named falls back to the session's (itself checked the same way).
  const lineage = (sessionID: string, list: unknown[], info: Info): { model: ModelRef | null; agent: string | null } => {
    const refused: string[] = []
    let from: { model: ModelRef | null; agent: string | null } | null = null
    for (let i = list.length - 1; i >= 0 && from === null; i--) {
      const m: any = list[i]
      if (!isObject(m) || !finished(m)) continue
      // Named: a model modelOf reads, an agent of a string id or name (any other shape is not named, as before).
      const a: any = m.agent
      const modelNamed = modelOf(m.model) !== null
      const agentNamed = typeof a === "string" || typeof a?.id === "string" || typeof a?.name === "string"
      const model = modelNamed ? refOf(m.model, (why) => refused.push(`the newest step's model: ${why}`)) : info.ref
      const agent = agentNamed ? agentOf(a, (why) => refused.push(`the newest step's agent: ${why}`)) : info.agent
      if (!modelNamed) refused.push(...info.refused.filter((r) => r.startsWith("the session's model")))
      if (!agentNamed) refused.push(...info.refused.filter((r) => r.startsWith("the session's agent")))
      from = { model, agent }
    }
    if (from === null) {
      refused.push(...info.refused)
      from = { model: info.ref, agent: info.agent }
    }
    for (const r of refused) log(`session ${sessionID}: the successor's create leaves out ${r}`)
    return from
  }

  // R3: the successor created and confirmed (CREATE_ATTEMPTS in all, one per drive), then the next step at once.
  const createSuccessor = async (sessionID: string, st: SessionState, info: Info, nextId: string, expected: Record<string, unknown>,
    h: Inherited, list: unknown[]): Promise<void> => {
    let got: unknown
    const from = lineage(sessionID, list, info)
    const body: Record<string, unknown> = { id: nextId, metadata: expected, location: { directory: info.directory } }
    if (from.model !== null) body.model = from.model
    if (from.agent !== null) body.agent = from.agent
    // M3 (b): an R4 another instance decided meanwhile stops the create (and archives a successor it finds unprompted).
    const again = await readInfo(sessionID)
    if (again.reloadFailed) return await abandon(sessionID, st, again, "its metadata says reloadFailed before the successor's create")
    try {
      await sendJson(send, "POST", "/api/session", body, "POST /api/session")
      got = await readSession(server, nextId)
      if (got === null) throw new Error(`GET /api/session/<id> answered 404 for the new successor ${nextId}`)
    } catch (e) {
      st.createFailures++
      if (st.createFailures >= CREATE_ATTEMPTS) {
        // m4: a POST whose answer was lost may have landed: a successor read now goes on after its create.
        let landed: unknown = null
        try { landed = await readSession(server, nextId) } catch (e2) {
          log(`session ${sessionID}: the successor ${nextId} could not be read after its last create (${clean(message(e2))})`)
        }
        if (landed !== null) {
          log(`session ${sessionID}: successor ${nextId} exists after its last create attempt (its answer was lost)`)
          return await afterCreate(sessionID, st, info, nextId, expected, h, landed)
        }
        return await fail(sessionID, st, "successor-create", `the successor ${nextId} could not be created (${clean(message(e))}, ${st.createFailures} attempts)`)
      }
      log(`session ${sessionID}: the successor ${nextId} could not be created (${clean(message(e))}); the next drive tries again`)
      return
    }
    log(`session ${sessionID}: successor ${nextId} created (generation ${h.generation + 1}, model ${from.model === null ? "-" : clean(from.model.providerID + "/" + from.model.id, 120)}, agent ${from.agent === null ? "-" : clean(from.agent, 60)})`)
    return await afterCreate(sessionID, st, info, nextId, expected, h, got)
  }

  // R3 after the create: the successor checked, prompted (until its read lists the prompt), its first finished step
  // waited for, then the predecessor archived; R4 on a wrong successor, a failed first step or none in time.
  const afterCreate = async (sessionID: string, st: SessionState, info: Info, nextId: string, expected: Record<string, unknown>,
    h: Inherited, succ: unknown): Promise<void> => {
    const problem = successorProblem(succ, nextId, expected, info.directory)
    if (problem !== null) return await fail(sessionID, st, "successor-create", `the successor's confirmation failed: ${problem}`)
    // From here a failed read counts against successor-first-step's clock (overdue), in every instance (M1').
    const mk = marksOf(sessionID)
    mk.successorAt = timeOf((succ as any).time?.created) ?? mk.successorAt ?? now()
    mk.successor = nextId
    const list = await messages(nextId)
    if (!Array.isArray(list)) throw new Error("the successor's messages are not a list")
    const promptId = steerId(nextId, "succession")
    const first = afterPrompt(list, promptId)
    if (first.prompt < 0) {
      // M2: the prompt is not listed: no step counts yet (a wake's turn is not the succession). The drive ends after
      // its post attempt; successor-first-step's clock bounds the wait.
      if (st.promptAt === null || now() - st.promptAt >= REPOST_WAIT_MS) {
        // M3 (b): an R4 another instance decided meanwhile: no prompt, the unprompted successor archived.
        const again = await readInfo(sessionID)
        if (again.reloadFailed) return await abandon(sessionID, st, again, "its metadata says reloadFailed before the succession prompt")
        st.promptAt = now()
        try {
          await postSteer(nextId, promptId, successionText(sessionID, h))
          log(`session ${sessionID}: successor ${nextId} prompted with the handoff ${h.handoff} (${promptId})`)
        } catch (e) {
          st.promptAt = null
          log(`session ${sessionID}: successor ${nextId} could not be prompted (${clean(message(e))}); the next drive tries again`)
        }
      }
      return await firstStepClock(sessionID, st, nextId)
    }
    // #301: the step counts only as tookStep takes it (the rule afterCreate, overdue and the sweep share).
    if (tookStep(list, promptId)) {
      // M1: from here no failed drive decides a cause; the archive is retried on each drive (every instance's, M1').
      mk.firstStepSeen = true
      return await archive(sessionID, st, nextId)
    }
    if (first.failedIdle >= 0 && (first.step < 0 || first.failedIdle < first.step)) {
      return await fail(sessionID, st, "successor-first-step", `the successor ${nextId}'s first execution failed before a finished step`)
    }
    if (first.step >= 0) {
      // A failed first step (its finish "error", or an error on it): decided, unless any instance's read already showed
      // a step that counts (M1).
      if (!mk.firstStepSeen) return await fail(sessionID, st, "successor-first-step", `the successor ${nextId}'s first step failed`)
      return await archive(sessionID, st, nextId)
    }
    return await firstStepClock(sessionID, st, nextId)
  }

  // #301: the successor took its first step: a finished step after its succession prompt, with no failed idle before
  // it, that is not itself a failed step. afterCreate, overdue and the sweep take a step only by this rule.
  const tookStep = (list: unknown[], promptId: string): boolean => {
    const first = afterPrompt(list, promptId)
    return first.step >= 0 && !(first.failedIdle >= 0 && first.failedIdle < first.step) && !failedStep(list[first.step])
  }

  // M2: where the succession prompt is in a successor's messages (-1: not listed), and after it the first finished
  // assistant step and the first failed idle (-1: none).
  const afterPrompt = (list: unknown[], promptId: string): { prompt: number; step: number; failedIdle: number } => {
    const prompt = list.findIndex((m: any) => isObject(m) && m.id === promptId)
    let step = -1
    let failedIdle = -1
    if (prompt >= 0) {
      for (let i = prompt + 1; i < list.length; i++) {
        const m: any = list[i]
        if (!isObject(m)) continue
        if (step < 0 && finished(m)) step = i
        if (failedIdle < 0 && m.type === "idle" && m.outcome === "failed") failedIdle = i
      }
    }
    return { prompt, step, failedIdle }
  }

  // A finished step that failed: its finish is "error", or it carries an error.
  const failedStep = (step: any): boolean => step.finish === "error" || (step.error !== undefined && step.error !== null)

  // successor-first-step's clock from the successor's create (never once its first step was seen, M1).
  const firstStepClock = async (sessionID: string, st: SessionState, nextId: string): Promise<void> => {
    const mk = marksOf(sessionID)
    const created = mk.successorAt
    if (!mk.firstStepSeen && created !== null && now() - created >= failureWaitMs) {
      return await fail(sessionID, st, "successor-first-step", `the successor ${nextId} has no finished step ${waitText(failureWaitMs)} after its create (none after its succession prompt)`)
    }
  }

  // M3 (b): R4 found in the predecessor's metadata (another instance's decision): unblocked here, and its successor
  // swept (n1).
  // #300: the sweep archives a successor whose first step may still be running; an archive does not stop a running turn
  // (archived sessions still run), so after a confirmed archive the sweep interrupts it (POST /api/session/<id>/interrupt,
  // the abort route HX-T3-states measured on 2.4.2; bounded, a failure logged). Until that answers, or when it fails,
  // that turn finishes in the archived session: a one-turn overlap with the unblocked predecessor.
  const abandon = async (sessionID: string, st: SessionState, info: Info, why: string): Promise<void> => {
    unblock(sessionID, st, why)
    noteDecided(sessionID, info.meta)
    marksOf(sessionID).sweep = true
    await sweepLogged(sessionID, info.meta)
  }

  // n1, n3: the sweep after any R4 (this instance's own, or another's read from the metadata). The successor of this
  // predecessor (its id from the metadata's track, run and generation) settles it when a read shows it at 404, not
  // this predecessor's successor, archived, or with a finished step after its succession prompt (kept: two
  // orchestrators may be live, the log names both); else (created unprompted, or prompted without a step) it is
  // archived (PATCH {archived: true}, confirmed by a read's time.archived). Until it settles the sweep stays pending
  // and each drive tries again (a failure throws). The predecessor stays unblocked throughout.
  // #303: the end of a sweep (the mark and its clock cleared), logged.
  const settleSweep = (sessionID: string, mk: Marks, line: string): void => {
    mk.sweep = false
    mk.sweepSince = null
    mk.sweepOpen = null
    log(`session ${sessionID}: ${line}`)
  }

  // #303: a pending sweep's deadline, 2x the wait after this process first ran it (sweepSince, shared): past it, the
  // sweep settles with a log line naming what was still open. Nothing is unblocked or archived by it. True: settled.
  const sweepOverdue = (sessionID: string, mk: Marks): boolean => {
    if (!mk.sweep) return false
    mk.sweepSince ??= now()
    if (now() - mk.sweepSince < 2 * failureWaitMs) return false
    const open = `its successor ${mk.successor ?? "(its id from the metadata)"} was not settled (${mk.sweepOpen === null ? "no failure recorded" : `last: ${clean(mk.sweepOpen)}`})`
    settleSweep(sessionID, mk, `the sweep after reloadFailed gives up after ${waitText(2 * failureWaitMs)}: ${open}; it is left as it is`)
    return true
  }

  const sweep = async (sessionID: string, meta: Record<string, unknown>): Promise<void> => {
    const mk = marksOf(sessionID)
    if (!mk.sweep) return
    if (sweepOverdue(sessionID, mk)) return
    const settled = (line: string): void => settleSweep(sessionID, mk, line)
    const h = inherited(meta, "")
    const nextId = mk.successor ?? (h === null ? null : successorId(h.track, h.run, h.generation + 1))
    if (nextId === null) return settled("reloadFailed holds and its metadata names no successor id (no track, owner, run and integer generation), so no successor is swept")
    const succ: any = await readSession(server, nextId)
    if (succ === null) return settled(`reloadFailed holds and its successor ${nextId} does not exist (404), so none is swept`)
    if (!isObject(succ) || succ.id !== nextId) throw new Error(`the answer for ${nextId} is not that session`)
    if (!isObject(succ.metadata) || succ.metadata.predecessor !== sessionID) {
      return settled(`reloadFailed holds and ${nextId} is not its successor, so it is left as is`)
    }
    if (timeOf(succ.time?.archived) !== null) return settled(`reloadFailed holds and its successor ${nextId} is archived`)
    if (!mk.firstStepSeen) {
      const list = await messages(nextId)
      if (!Array.isArray(list)) throw new Error("the successor's messages are not a list")
      // #301: a failed first step (or a failed idle before it) does not count: that successor is archived below.
      if (tookStep(list, steerId(nextId, "succession"))) mk.firstStepSeen = true
    }
    if (mk.firstStepSeen) {
      return settled(`its successor ${nextId} already took a step after its prompt, so it is kept: two orchestrators may be live, ${sessionID} (reloadFailed, unblocked) and ${nextId}`)
    }
    await sendJson(send, "PATCH", `/api/session/${encodeURIComponent(nextId)}`, { archived: true }, "PATCH /api/session/<id>")
    const after: any = await readSession(server, nextId)
    if (!isObject(after) || timeOf(after.time?.archived) === null) throw new Error(`the archive of the successor ${nextId} is not confirmed (no time.archived)`)
    settled(`reloadFailed holds, so its successor ${nextId} (no step after a succession prompt) is archived`)
    // #300: a first step still running is interrupted (bounded; a failure only logged: that turn then finishes).
    try {
      const answer: any = await sendJson(send, "POST", `/api/session/${encodeURIComponent(nextId)}/interrupt`, {}, "POST /api/session/<id>/interrupt")
      const data = isObject(answer?.data) ? answer.data : answer
      log(`session ${sessionID}: its archived successor ${nextId} is interrupted (${data?.interrupted === true ? "a turn was running" : "no turn was running"})`)
    } catch (e) {
      log(`session ${sessionID}: its archived successor ${nextId} could not be interrupted (${clean(message(e))}); a turn still running there finishes`)
    }
  }

  // The sweep, its failure logged (the next drive tries again); `meta` null: the predecessor is read first.
  const sweepLogged = async (sessionID: string, meta: Record<string, unknown> | null): Promise<void> => {
    try {
      if (meta === null) {
        const mk = successions.get(sessionID)
        if (mk === undefined || !mk.sweep || sweepOverdue(sessionID, mk)) return
        let info: Info
        try {
          info = await readInfo(sessionID)
        } catch (e) {
          // #303: the predecessor gone (404) settles the sweep (logged).
          if (e instanceof SessionGone) return settleSweep(sessionID, mk, `its successor is not swept: the predecessor itself is gone (${clean(message(e))})`)
          throw e
        }
        if (!info.orchestrator || info.meta === null) throw new Error("the predecessor no longer reads as an orchestrator session")
        meta = info.meta
      }
      await sweep(sessionID, meta)
    } catch (e) {
      // #303: what was still open, named by the deadline's log line.
      const mk = successions.get(sessionID)
      if (mk !== undefined && mk.sweep) mk.sweepOpen = message(e)
      log(`session ${sessionID}: its successor could not be swept after reloadFailed (${clean(message(e))}); the next drive tries again`)
    }
  }

  // R3's end: the predecessor archived (PATCH, a repeat is a no-op) and confirmed by a read; an R4 decided meanwhile
  // (its metadata's reloadFailed) keeps it live, and its successor is swept (kept when it took its step).
  const archive = async (sessionID: string, st: SessionState, nextId: string): Promise<void> => {
    const again = await readInfo(sessionID)
    if (again.reloadFailed) {
      unblock(sessionID, st, "its metadata says reloadFailed")
      noteDecided(sessionID, again.meta)
      marksOf(sessionID).sweep = true
      return await sweepLogged(sessionID, again.meta)
    }
    if (!again.archived) await sendJson(send, "PATCH", `/api/session/${encodeURIComponent(sessionID)}`, { archived: true }, "PATCH /api/session/<id>")
    const after: any = await readSession(server, sessionID)
    if (!isObject(after) || timeOf(after.time?.archived) === null) throw new Error("the archive is not confirmed (no time.archived)")
    st.done = true
    log(`session ${sessionID}: archived; successor ${nextId} took over (R3)`)
  }

  // R3 from execute.after: a successful write or edit of exactly the handoff by a session at its line (never throws).
  const after = async (call: any): Promise<void> => {
    try {
      const sessionID = typeof call?.sessionID === "string" ? call.sessionID : ""
      const st = states.get(sessionID)
      if (st === undefined || !st.atLine || st.reloadFailed || st.done) return
      const tool = String(call?.tool ?? "")
      if (!WRITE_TOOLS.has(tool) || !isHandoffCall(tool, call?.input ?? {}, st)) return
      const status = call?.status
      const text = typeof status === "string" ? status : typeof status?.status === "string" ? status.status : ""
      // #289: only the measured success status counts; any other (an unknown one included) is not a write.
      if (text !== WRITTEN_STATUS || (call?.error !== undefined && call?.error !== null)) {
        log(`session ${sessionID}: a ${clean(tool, 20)} of its handoff ended with status ${JSON.stringify(clean(text, 40))}, not "${WRITTEN_STATUS}", so it does not count as written`)
        return
      }
      st.writeSeq = ++sequence
      if (st.handoff !== null) st.written = { path: st.handoff, at: now() }
      hookTrigger(sessionID, st)
      log(`session ${sessionID}: its handoff ${st.handoff} was written (${clean(tool, 20)}, ${clean(text, 40)})`)
      kick(sessionID)
    } catch (e) {
      log(`execute.after could not be read (${message(e)})`)
    }
  }

  // R5: an orchestrator's compaction request gets its handoff's text where the summary model sees it (12.; never
  // throws; HX-R5 measures the effect).
  const compaction = async (request: any): Promise<void> => {
    try {
      const sessionID = typeof request?.sessionID === "string" ? request.sessionID : ""
      if (sessionID === "" || roles.get(sessionID) === "other") return
      const info = await readInfo(sessionID)
      if (!info.orchestrator) return remember(sessionID, "other")
      const problem = problemOf(info.handoff)
      if (problem !== null) {
        log(`session ${sessionID}: compaction: no handoff is added: ${problem}`)
        return
      }
      const path = info.handoff as string
      const read = readHandoff(path)
      if (!read.ok) {
        if (read.refused !== null) log(`session ${sessionID}: compaction: its handoff ${path} is not added: ${read.refused}`)
        return
      }
      const text = read.text
      // #289 (M2): only a handoff whose current contents are this session's own write. This session's last completed
      // write or edit of the current path: R3's written mark (only when it names this path), and the newest completed
      // write or edit of it in the session's message read (bounded as R1's; the part's time.completed, m1); the later of
      // the two. The file's mtime and ctime (fstat on the descriptor the text came from, m2) must not be later than that
      // plus WRITE_MARGIN_MS.
      const mark = states.get(sessionID)?.written ?? null
      let at: number | null = null
      let evidence = ""
      if (mark !== null && mark.path === path) { at = mark.at; evidence = "R3's written mark" }
      let list: unknown = null
      try { list = await messages(sessionID) } catch (e) {
        log(`session ${sessionID}: compaction: its messages could not be read (${clean(message(e))})`)
      }
      const fromRead = lastHandoffWrite(list, { handoff: path, directory: info.directory })
      if (fromRead !== null && (at === null || fromRead > at)) { at = fromRead; evidence = "a completed write of it in the session's messages" }
      if (at === null) {
        log(`session ${sessionID}: compaction: its handoff ${path} is not added: nothing shows this session wrote it (${mark === null ? "no R3 written mark" : "R3's written mark is of another path"}, no completed write or edit of it with a time in the session's messages read)`)
        return
      }
      if (read.mtime === null) {
        log(`session ${sessionID}: compaction: its handoff ${path} is not added: its modification time is not known, so it cannot be shown to be this session's write`)
        return
      }
      // m2: the later of mtime and ctime (a file moved or copied over the handoff keeps an old mtime, not an old ctime).
      const ctime = typeof read.ctime === "number" && Number.isFinite(read.ctime) ? read.ctime : null
      const changed = ctime === null ? read.mtime : Math.max(read.mtime, ctime)
      if (changed > at + WRITE_MARGIN_MS) {
        log(`session ${sessionID}: compaction: its handoff ${path} is not added: it was modified after this session's last write of it (${ctime === null ? "mtime" : "max(mtime, ctime)"} ${Math.round(changed)} > ${Math.round(at)} + ${WRITE_MARGIN_MS} ms; another writer)`)
        return
      }
      const where = carry(request, carriedText(path, text))
      log(where === null
        ? `session ${sessionID}: compaction: its handoff ${path} is not added: the request has neither a system nor a messages list of a known shape`
        : `session ${sessionID}: compaction: its handoff ${path} (${text.length} characters; ${evidence}, not modified since) is added to the request's ${where}`)
    } catch (e) {
      log(`the compaction hook of session ${String(request?.sessionID ?? "")} failed (${message(e)})`)
    }
  }

  // 14.: the root sessions not archived, paged; each orchestrator without a state probed (no steer), each at its line
  // driven.
  const scan = async (): Promise<void> => {
    let query = `?parentID=null&archived=false&limit=${SCAN_PAGE}`
    const seen = new Set<string>()
    for (let page = 0; page < MAX_SCAN_PAGES; page++) {
      const { json } = await getJson(server, "/api/session" + query, "GET /api/session", AbortSignal.timeout(API_TIMEOUT_MS), MAX_SESSION_BYTES)
      const doc: any = json
      const items = isObject(doc) ? doc.data : undefined
      if (!Array.isArray(items)) throw new Error("GET /api/session answered no data list")
      for (const item of items) {
        if (!isObject(item) || typeof item.id !== "string" || item.id === "" || seen.has(item.id)) continue
        seen.add(item.id)
        const parent = item.parentID
        const meta = item.metadata
        if (!(parent === undefined || parent === null || parent === "") || !isObject(meta) || meta.role !== ORCHESTRATOR) continue
        // n1: a sweep pending is driven although the metadata says reloadFailed.
        if (successions.get(item.id)?.sweep === true) {
          kick(item.id)
          continue
        }
        if (timeOf(item.time?.archived) !== null || (meta.reloadFailed !== undefined && meta.reloadFailed !== null)) continue
        const known = states.get(item.id)
        if (known === undefined || known.applied === 0) await probe(item.id)
        const st = states.get(item.id)
        if (st !== undefined && !st.done && (st.atLine || st.failedWrite !== null)) kick(item.id)
      }
      const next = isObject(doc.cursor) ? doc.cursor.next : undefined
      if (typeof next !== "string" || next === "" || items.length === 0) return
      query = `?cursor=${encodeURIComponent(next)}&limit=${SCAN_PAGE}`
    }
    log(`the scan of root sessions stopped after ${MAX_SCAN_PAGES} pages`)
  }

  // A loop on a timer (unref'd; 0 switches it off): `run` after `first`, then `interval` after each run ends.
  const every = (first: number, interval: number, run: () => Promise<void>, what: string): void => {
    if (interval <= 0) return
    const schedule = (ms: number): void => {
      const timer = setTimeout(() => {
        // #291: superseded: this timer is cleared and never scheduled again.
        if (superseded()) {
          clearTimeout(timer)
          log(`${what} stops: a newer instance of the plugin has taken this process's hooks`)
          return
        }
        void (async (): Promise<void> => {
          try { await run() } catch (e) { log(`${what} failed (${clean(message(e))})`) }
          schedule(interval)
        })()
      }, ms)
      try { (timer as any)?.unref?.() } catch { /* no unref */ }
    }
    schedule(Math.max(0, first))
  }

  const handlers: Record<string, (x: any) => Promise<void>> = {
    "session:context": context, "session:compaction": compaction, "tool:execute.before": before, "tool:execute.after": after,
  }
  for (const [member, name] of HOOKS) {
    if (!KNOWN_HOOKS.has(member + ":" + name)) throw new Error(PREFIX + "unknown hook " + member + "." + name)
    const target = ctx?.[member]
    const register = target?.hook
    if (typeof register !== "function") throw new Error(PREFIX + "ctx." + member + ".hook is missing, so the reload plugin cannot run")
    const handler = handlers[member + ":" + name]
    // #291: every hook marks this instance live first, then runs (always).
    register.call(target, name, (x: any): Promise<void> => {
      touch()
      const sessionID = typeof x?.sessionID === "string" ? x.sessionID : ""
      if (sessionID !== "") {
        hooked.delete(sessionID)
        hooked.add(sessionID)
        if (hooked.size > MAX_ROLES) hooked.delete(hooked.values().next().value as string)
      }
      return handler(x)
    })
  }
  void follow()
  every(driveIntervalMs, driveIntervalMs, async () => {
    for (const [id, st] of states) if (!st.done && (st.atLine || st.failedWrite !== null)) kick(id)
    for (const [id, mk] of successions) if (mk.sweep) kick(id)
  }, "the drive timer")
  every(scanFirstMs, scanIntervalMs, scan, "the scan of root sessions")
  seams.ready?.({ state, drive, scan })
  return {}
}

export default { id: "lean-worker-reload", setup }
