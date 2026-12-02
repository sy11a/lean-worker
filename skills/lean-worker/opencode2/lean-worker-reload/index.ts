// lean-worker-reload: the opencode 2 reload plugin of a lean-worker orchestrator (spec R1, R2, C1, C2, C3, C5; plan
// P3-12, part 1 of #196). A package folder (package.json `main`), installed by `LeanWorker opencode2 install` into
// <v2 home>/plugins/ and pinned by its folder hash (V3), exactly as lean-worker-guard. It imports only node: modules.
// `opencode2 orchestrator` refuses unless the server's version entry pins it and GET /api/plugin lists it active. It
// registers only the hooks of HOOKS, each checked against KNOWN_HOOKS first (2.4.2's session hooks accept any name
// silently, HX-M7-plugin-api).
//
// Which sessions: root sessions (no parentID) whose metadata.role is "orchestrator". Every other session is untouched:
// no check, no steer, no refusal (the guard owns workers). A session is classified only from a real answer (an object
// whose id is the session's and whose metadata is an object); anything else is a failed read. A failed read of a
// session not known as an orchestrator is not acted on, and a line goes to the log (stderr, which the unit's journal
// keeps); it is never refused for that. A failed read of a session known as one (its role remembered as one, or a state of
// it written by a check; a state the event subscriber made never counts) blocks it with cause session-read and one steer, as the other fail-closed causes (review M3).
//
// What it reads: the session (ctx.session.get: parentID, metadata.role, metadata.handoff, location.directory, model);
// from the environment only LEAN_WORKER_BIN (the launcher) and LEAN_WORKER_CONFIG_DIR (the operator's lean-worker config
// directory), both set by the unit (plan G18); <v2 home>/.config/opencode/service.json ({port, password}) for
// GET /api/model and GET /api/session/<id>/message. The password goes only into those calls' Authorization header:
// never into argv, the log, a steer or an error text. Every server answer is bounded in size and time and read field by
// field (a field of the wrong type is a failed read).
//
// What it does:
// 1. R1, the step: the check reads the session's messages through the server (GET /api/session/<id>/message,
//    order=asc, MESSAGE_PAGE per page following cursor.next, as the launcher's L3 re-read; at most MAX_MESSAGE_PAGES
//    pages, MAX_READ_BYTES in all, within READ_TIMEOUT_MS in all). The step is the newest finished assistant message
//    (type "assistant", an id, a finish, as SessionFollower.Finished): its five fields (C1: input, output, reasoning,
//    cache.read, cache.write; never the session's cumulative tokens), valid only as the launcher's ValidTokens takes
//    them (each a finite non-negative number) and read as StepTokens reads them. One whose fields are all zero keeps the
//    last fill (C6): the newest earlier finished one with a positive field is taken. No finished assistant message yet:
//    no check (the first call). The event stream does not decide the step: session.step.ended reaches the subscriber
//    asynchronously, after the next call's context hook may already have run (HX-R2-handoff-asked on 028af64).
// 2. The cache: ctx.event.subscribe is iterated (HX-M7-plugin-api: an async iterable of every server event); each
//    session.step.ended with valid tokens and an assistantMessageID keeps that message id and its five fields for its
//    session. A check uses them only when they name the same message its read found newest, never instead of the read.
//    The subscriber never awaits anything and never throws out; a session whose role is not known yet is recorded and
//    its role looked up beside the loop (a non-orchestrator's record is then dropped). At most MAX_SESSIONS sessions are
//    kept, the least recently recorded unblocked one dropped first. A stream that ends or fails is subscribed again
//    after 1 s, doubling to 30 s.
// 3. R1, the check: ctx.session.hook("context") runs before every agent model call. For an orchestrator: fill = the
//    step's sum / min(limit.input, limit.context) of the call's model (else the session's), the limit from
//    GET /api/model?location[directory]=<the session's directory> (a known limit cached per model and directory for the
//    plugin's life; an unknown one asked again on the next check); the line from
//    `$LEAN_WORKER_BIN context-line --model <provider/model> --json` (an argv array, no shell; its resolved.line),
//    cached per model and run again when either context-line.json (the user's in LEAN_WORKER_CONFIG_DIR, the shipped one
//    beside the launcher) changes inode, size, mtime or ctime. The message read, the line and the limit run side by side.
// 4. Fail closed (C3, C5): an invalid context-line.json (the command's non-zero exit, or an answer without a line), a
//    LEAN_WORKER_BIN or LEAN_WORKER_CONFIG_DIR that is not an absolute path, an unknown limit (absent or 0, a model that
//    cannot be named, GET /api/model failing), or a step that cannot be read (the message read failing, timing out,
//    too large or of the wrong shape, or the newest finished assistant message without valid tokens: cause step-read)
//    blocks the session's tools and steers once per cause and session saying why; a check that finds the cause gone
//    unblocks (a later break of the same cause blocks again, without a steer: m6). A read with no finished step is not
//    checked against the line and the limit: for a session whose state had a step it is a step-read failure (m1);
//    otherwise (the first call) it lifts only a step-read block, and any other cause stays.
// 5. R2: at fill >= line the session is at its line for the rest of its life (one generation is one session; P3-13's
//    succession or R4 ends it): one steer, once per session, naming metadata.handoff and asking for the handoff written
//    there and the turn ended. A session without a usable handoff (a non-empty absolute path with no `..` part and no
//    control character) is blocked all the same, and its steer names the missing key.
// 6. The block: tool.hook("execute.before") throws for every call of a blocked session (the throw reads as
//    session.tool.failed {type: "unknown"}), except a read, write or edit naming exactly one path, with no `..` part,
//    whose real path (the deepest existing ancestor resolved, as the guard resolves it) is the handoff's. A session with
//    no usable handoff allows nothing. A session with no state whose role is not known as "other" (after a plugin
//    reload or a server restart, the state is gone) is checked first: execute.before awaits its session read and one
//    check (one per session at a time, at most PROBE_TIMEOUT_MS) and then decides; a session that proves to be an
//    orchestrator but whose read or check failed is refused (M2). A session with a state never awaits.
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
// Concurrency: the context hooks of one session, the subscriber and execute.before interleave only at awaits. A check
// reads the cache, and writes its result, only after its last await, in one synchronous run: it is numbered when it
// starts, and its result is dropped when a later-started check of the session already wrote one (so a slow check over an
// old context-line.json or an old message read cannot undo a newer one). The steer's in-flight mark is set in that same
// run. execute.before awaits only for a session without a state (6.).
//
// State: in memory per plugin instance, keyed by session id, behind state(sessionId) (fill, line, steered,
// blockedSince, cause), which P3-13 reads to start the succession. A server restart or a plugin reload loses it: the
// session's next context hook, or its next tool call, rebuilds it from the message read (a block at the line comes back
// at that check; its steer is skipped when the message read lists it, else sent again with the same id, which the
// server's id dedupe delivers once: HX-R2-steer-repeat).
//
// Test seams: under SEAMS, an unregistered Symbol exported from this module (tests import it), on a ctx that has no
// `location`; opencode's ctx always has one, so the seams are ignored there (m9).

import { execFile } from "node:child_process"
import { Buffer } from "node:buffer"
import { createHash } from "node:crypto"
import { readFileSync, realpathSync, statSync } from "node:fs"
import { basename, dirname, isAbsolute, join, resolve } from "node:path"
import { fileURLToPath } from "node:url"

const PREFIX = "lean-worker-reload: "
const KNOWN_HOOKS = new Set(["session:context", "tool:execute.before"])
const HOOKS: ReadonlyArray<readonly [string, string]> = [["session", "context"], ["tool", "execute.before"]]
const ORCHESTRATOR = "orchestrator"
const STEP_ENDED = "session.step.ended"
const LAUNCHER_VARIABLE = "LEAN_WORKER_BIN"
const CONFIG_DIR_VARIABLE = "LEAN_WORKER_CONFIG_DIR"
const PASSWORD_VARIABLES = ["OPENCODE_PASSWORD", "OPENCODE_SERVER_PASSWORD"]
const LINE_FILE = "context-line.json"
const MESSAGE_PREFIX = "msg_lw"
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
type StepRead = { kind: "none" } | { kind: "step"; message: string; tokens: Tokens } | { kind: "bad"; why: string }
// One GET on the v2 server (the seam under both server reads).
type Get = (path: string, signal: AbortSignal) => Promise<Response>
type Failure = { cause: Cause; why: string }
type LineResult = { ok: true; line: number } | { ok: false; cause: Cause; why: string }
type LimitResult = { divisor: number; why: null } | { divisor: null; why: string }
type RunResult = { code: number | null; stdout: string; stderr: string; error: string | null }
type Info = { orchestrator: boolean; directory: string; handoff: unknown; model: string | null }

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
}

// What P3-13 reads (state(sessionId)).
type ReloadState = { fill: number | null; line: number | null; steered: boolean; blockedSince: number | null; cause: Cause | null }

type Seams = {
  env?: Record<string, string | undefined>
  now?: () => number
  log?: (line: string) => void
  run?: (file: string, args: string[], env: Record<string, string>) => Promise<RunResult>
  stamp?: (paths: string[]) => string
  models?: (directory: string) => Promise<unknown>
  // The message read: every message of the session, oldest first (replaces the paged GET below it).
  messages?: (sessionID: string) => Promise<unknown>
  // The GET under the default models and messages reads (a Response per path; the signal aborts at the read's time).
  server?: Get
  readTimeoutMs?: number
  maxReadBytes?: number
  steerWaitMs?: number
  probeTimeoutMs?: number
  ready?:(api: { state: (sessionId: string) => ReloadState | null }) => void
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
    if (tokens !== null) return { kind: "step", message: m.id, tokens }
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

// "provider/model" of a model reference ({providerID, id} as the create body has it, {providerID, modelID} as
// GET /api/model has it, or the text itself), or null.
const modelOf = (m: any): string | null => {
  if (typeof m === "string") return m
  if (m === null || typeof m !== "object") return null
  const provider = typeof m.providerID === "string" ? m.providerID : typeof m.provider?.id === "string" ? m.provider.id : null
  const id = typeof m.modelID === "string" ? m.modelID : typeof m.id === "string" ? m.id : null
  return provider !== null && id !== null ? provider + "/" + id : null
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

// Why metadata.handoff cannot be the handoff path, or null when it can.
const handoffProblem = (h: unknown): string | null => {
  if (h === undefined || h === null) return "the session's metadata has no \"handoff\" key"
  if (typeof h !== "string" || h === "") return "the session's metadata \"handoff\" is not a non-empty string"
  if (h.length > MAX_HANDOFF) return `the session's metadata "handoff" is longer than ${MAX_HANDOFF} characters`
  if (/[\u0000-\u001f\u007f-\u009f]/.test(h)) return "the session's metadata \"handoff\" holds a control character"
  if (!isAbsolute(h)) return "the session's metadata \"handoff\" is not an absolute path"
  if (h.split("/").includes("..")) return "the session's metadata \"handoff\" holds a \"..\" part"
  return null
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
const isHandoffCall = (tool: string, input: any, st: SessionState): boolean => {
  if (st.handoff === null || st.directory === null) return false
  if (!READ_TOOLS.has(tool) && !WRITE_TOOLS.has(tool)) return false
  const paths = new Set<string>()
  for (const key of PATH_KEYS) {
    const v = input?.[key]
    if (v === undefined || v === null) continue
    if (typeof v !== "string" || v === "") return false
    paths.add(v)
  }
  if (paths.size !== 1) return false
  const p = [...paths][0]
  if (p.split(/[\\/]/).includes("..")) return false
  try { return realOf(resolve(st.directory, p)) === realOf(st.handoff) } catch { return false }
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

// One GET on the v2 server: `path` with HTTP Basic (user opencode) and the password of the v2 home's service.json. No
// error text carries the file's content.
const defaultServer: Get = async (path, signal) => {
  if (V2_HOME === null) throw new Error("the plugin does not know the v2 home")
  let port: number
  let password: string
  try {
    const service = JSON.parse(readFileSync(join(V2_HOME, ".config", "opencode", "service.json"), "utf8"))
    port = service?.port
    password = service?.password
  } catch {
    throw new Error("the v2 home's service.json cannot be read as {port, password}")
  }
  if (!Number.isInteger(port) || port < 1 || port > 65535 || typeof password !== "string" || password === "") {
    throw new Error("the v2 home's service.json has no usable port and password")
  }
  const authorization = "Basic " + Buffer.from("opencode:" + password, "utf8").toString("base64")
  return await fetch(`http://127.0.0.1:${port}${path}`, { headers: { authorization }, signal })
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
  const body = answer.body
  if (!answer.ok) {
    try { void body?.cancel().catch(() => undefined) } catch { /* nothing to cancel */ }
    throw new Error(`${what} answered ${answer.status}`)
  }
  if (body === null) throw new Error(`${what} answered no body`)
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
  try {
    return { json: JSON.parse(Buffer.concat(chunks).toString("utf8")), size }
  } catch {
    throw new Error(`${what} answered no JSON`)
  }
}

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

  const states = new Map<string, SessionState>()
  const roles = new Map<string, "orchestrator" | "other">()
  const classifying = new Set<string>()
  // execute.before's check of a session without a state, one per session at a time (M2).
  const probing = new Map<string, Promise<void>>()
  const lines = new Map<string, { stamp: string; result: Promise<LineResult> }>()
  const limits = new Map<string, Promise<LimitResult>>()

  const blocked = (st: SessionState): boolean => st.atLine || st.failure !== null

  const causeOf = (st: SessionState): Cause | null =>
    st.atLine ? (st.handoff !== null ? "line" : "no-handoff") : st.failure?.cause ?? null

  const state = (sessionId: string): ReloadState | null => {
    const st = states.get(sessionId)
    if (st === undefined) return null
    return { fill: st.fill, line: st.line, steered: st.steered.has("line"), blockedSince: st.blockedSince, cause: causeOf(st) }
  }

  // A known orchestrator: its role cached as one (from a real answer), or a check has written its state (applied > 0).
  // A state the subscriber made for an unclassified session never makes it known.
  const knownOrchestrator = (sessionID: string): boolean =>
    roles.get(sessionID) === "orchestrator" || (states.get(sessionID)?.applied ?? 0) > 0

  const remember = (sessionID: string, role: "orchestrator" | "other"): void => {
    roles.delete(sessionID)
    roles.set(sessionID, role)
    bound(roles, MAX_ROLES)
    if (role === "other") {
      const st = states.get(sessionID)
      if (st !== undefined && !blocked(st)) states.delete(sessionID)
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
        inFlight: new Map(), started: 0, applied: 0,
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

  const readInfo = async (sessionID: string): Promise<Info> => {
    const api = ctx?.session
    if (typeof api?.get !== "function") throw new Error("ctx.session.get is missing")
    let answer: any
    try { answer = await api.get({ sessionID }) } catch { answer = await api.get(sessionID) }
    const info = isObject(answer?.data) ? answer.data : answer
    // M3: a classification only from a real answer (the session itself, with an object metadata); else a failed read.
    if (!isObject(info)) throw new Error("the session's answer is not an object")
    if (info.id !== sessionID) throw new Error("the session's answer is not this session (its id differs)")
    const meta = info.metadata
    if (!isObject(meta)) throw new Error("the session's answer has no metadata object")
    const parent = info.parentID
    const root = parent === undefined || parent === null || parent === ""
    const orchestrator = root && meta.role === ORCHESTRATOR
    if (!orchestrator) return { orchestrator: false, directory: "", handoff: undefined, model: null }
    const directory = info.location?.directory
    if (typeof directory !== "string" || !isAbsolute(directory)) throw new Error("the orchestrator session has no absolute location.directory")
    return { orchestrator: true, directory, handoff: meta.handoff, model: modelOf(info.model) }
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
      if (String(event?.type ?? "") !== STEP_ENDED) return
      const data = event?.data ?? event?.properties ?? event
      const sessionID = typeof data?.sessionID === "string" && data.sessionID !== "" ? data.sessionID : null
      if (sessionID === null || roles.get(sessionID) === "other") return
      const messageID = typeof data?.assistantMessageID === "string" && data.assistantMessageID !== "" ? data.assistantMessageID : null
      const tokens = validTokens(data?.tokens) ? tokensOf(data.tokens) : null
      if (messageID === null || tokens === null) return
      stateFor(sessionID).step = { message: messageID, tokens }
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
    try { line = JSON.parse(r.stdout)?.resolved?.line } catch { line = undefined }
    if (typeof line !== "number" || !(line > 0 && line <= 1)) {
      return { ok: false, cause: "line-file", why: `${LAUNCHER_VARIABLE} context-line --json gave no line in (0, 1] for ${model}` }
    }
    return { ok: true, line }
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
      ? `This session's context is at ${percent(st.fill)} of ${st.model ?? "its model"}'s limit, at or above its line of ${percent(st.line)}.`
      : "This session's context is at its line."
    if (st.handoff === null) {
      return `${PREFIX}${where} It must hand over now, but ${st.handoffProblem ?? "the session's metadata has no usable \"handoff\""}, so no handoff file can be written and every tool is refused. `
        + "Say in your reply that the session's metadata needs an absolute \"handoff\" path, then end your turn."
    }
    return `${PREFIX}${where} Write your handoff now to ${st.handoff} (the session's metadata "handoff"): the goal, what is done, `
      + "what is in flight (runs, branches, files), the open decisions and the next step. Then end your turn. "
      + `From now on every tool but reading and writing ${st.handoff} is refused.`
  }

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
      kept = { id: steerId(sessionID, key), text }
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
  const stepOf = async (sessionID: string): Promise<{ step: StepRead; ids: Set<string> | null }> => {
    let list: unknown
    try { list = await messages(sessionID) } catch (e) {
      return { step: { kind: "bad", why: `its messages cannot be read through the server (${clean(message(e))}), so its fill is not known` }, ids: null }
    }
    return { step: newestStep(list), ids: Array.isArray(list) ? idsOf(list) : null }
  }

  // R1, the check before a model call (see the header).
  const check = async (request: any): Promise<void> => {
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
      }, null)
    }
    if (!info.orchestrator) {
      remember(sessionID, "other")
      return
    }
    remember(sessionID, "orchestrator")
    const st = stateFor(sessionID)
    const number = ++st.started
    const model = modelOf(request?.model) ?? info.model
    const reading = stepOf(sessionID)
    let read: { step: StepRead; ids: Set<string> | null }
    let line: LineResult
    let limit: LimitResult
    if (model === null || !MODEL_NAME.test(model)) {
      line = { ok: false, cause: "unknown-limit", why: `the model of this call is not known${model === null ? "" : ` ("${clean(model, 100)}" is not a provider/model name)`}, so its context limit is not known (C5)` }
      limit = { divisor: null, why: line.why }
      read = await reading
    } else {
      [read, line, limit] = await Promise.all([reading, lineOf(model), limitOf(model, info.directory)])
    }
    const step = read.step

    // From here to the steer's in-flight mark: no await.
    if (states.get(sessionID) !== st) {
      log(`session ${sessionID}: its state was dropped during the check`)
      return
    }
    if (number < st.applied) return
    st.applied = number
    const problem = handoffProblem(info.handoff)
    st.directory = info.directory
    st.handoff = problem === null ? info.handoff as string : null
    st.handoffProblem = problem
    st.model = model
    let failure: Failure | null = null
    if (step.kind === "none") {
      // m1: no finished step read. A session that had one: step-read. Else the first call: not checked against the
      // line and the limit; it lifts only a step-read block, any other cause stays.
      if (st.step !== null) {
        failure = { cause: "step-read", why: `its message read found no finished step, but this session had one (${clean(st.step.message, 100)}), so its fill is not known` }
      } else if (st.failure !== null && st.failure.cause !== "step-read") {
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
    return conclude(sessionID, st, model, failure, read.ids)
  }

  // The synchronous end of a check (no await): the line, the failure, the block and the steer. `ids`: the ids of the
  // check's message read, null without one.
  const conclude = (sessionID: string, st: SessionState, model: string | null, failure: Failure | null, ids: Set<string> | null): void => {
    if (failure === null && st.fill !== null && st.line !== null && st.fill >= st.line && !st.atLine) {
      st.atLine = true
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

    if (st.atLine) steer(sessionID, st, "line", lineText(st), ids)
    else if (st.failure !== null) steer(sessionID, st, st.failure.cause, failureText(st, st.failure), ids)
  }

  // M2: the check of a session without a state, run by execute.before; one per session at a time.
  const probe = (sessionID: string): Promise<void> => {
    let running = probing.get(sessionID)
    if (running === undefined) {
      running = (async (): Promise<void> => {
        try { await check({ sessionID }) } finally { probing.delete(sessionID) }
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
    if (!blocked(st)) return
    const tool = String(call?.tool ?? "")
    if (isHandoffCall(tool, call?.input ?? {}, st)) return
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

  for (const [member, name] of HOOKS) {
    if (!KNOWN_HOOKS.has(member + ":" + name)) throw new Error(PREFIX + "unknown hook " + member + "." + name)
    const target = ctx?.[member]
    const register = target?.hook
    if (typeof register !== "function") throw new Error(PREFIX + "ctx." + member + ".hook is missing, so the reload plugin cannot run")
    register.call(target, name, name === "context" ? context : before)
  }
  void follow()
  seams.ready?.({ state })
  return {}
}

export default { id: "lean-worker-reload", setup }
