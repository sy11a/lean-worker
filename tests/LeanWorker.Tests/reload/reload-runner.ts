// The unit cases of lean-worker-reload (P3-12; spec R1, R2, C1-C5), run by one xUnit test (ReloadPluginTests):
//   node --experimental-strip-types reload-runner.ts <fixture.json>
// The plugin is loaded as opencode 2 loads it, `default.setup(ctx)`, from a copy installed in <home>/plugins/ (it takes
// the v2 home from its own folder), with a fake ctx (session.get, session.synthetic, session.hook, tool.hook,
// event.subscribe) and the plugin's in-process seams under its exported, unregistered SEAMS symbol on a ctx without
// `location` (review m9; env, now, log, run, stamp, models, messages, steerWaitMs, probeTimeoutMs, ready). Two instances
// can share one session and message list (`share`), as a plugin reload or a server restart leaves them (review M2). The
// "review" cases cover the P3-12 review's fixes (M2, M3, m1, m3, m5, m6, m9, m10). The step comes from the session's
// messages (R1: the read in the check):
// r.step adds a finished assistant message to the session's list that the `messages` seam answers, and sends its
// session.step.ended (the cache) too; r.message adds a message without an event (the race HX-R2 showed). The
// "message read:" cases leave `messages` out and answer the plugin's paged GET through the `server` seam
// (readTimeoutMs, maxReadBytes). A few cases leave a seam out to run the plugin's own default: GET /api/model and
// GET /api/session/<id>/message against a loopback server of this runner (service.json in the fixture's v2 home), the
// context-line command as a real script, and the line files' real stamps. Every case prints one JSON line
// {name, ok, message}; the process exits 0 unless the runner itself broke.
// P3-13 (R3, R4, R5, #279, #282, #283): the fake ctx also has session.update (replaces the metadata) and the
// session.compaction and tool.execute.after hooks; the `send` seam is a fake server's POST /api/session (an existing id
// answered unchanged, I4) and PATCH /api/session/<id> ({archived}, {metadata}); r.serveSessions() answers GET
// /api/session/<id> and the root listing from the sessions; r.deliver lists an accepted synthetic in the session's
// messages (deduped by id, as the server does); the drive and scan timers are off and a case drives by hand (ready's
// drive and scan); failureWaitMs and readHandoff are seams. The trigger's message shapes (a tool part {type: "tool",
// name, state: {status, input}} of an assistant message, an `idle` message with an outcome) are the plugin's reading of
// 2.4.2; HX-R3-succession measures the real ones.

import { mock } from "node:test"
import { createHash } from "node:crypto"
import { createServer } from "node:http"
import { chmodSync, linkSync, mkdirSync, readFileSync, renameSync, rmSync, statSync, symlinkSync, utimesSync, writeFileSync } from "node:fs"
import { dirname, join } from "node:path"
import { pathToFileURL } from "node:url"

const fx: any = JSON.parse(readFileSync(process.argv[2], "utf8"))
const PREFIX = "lean-worker-reload: "
const pluginModule: any = await import(pathToFileURL(fx.plugin).href)
// The registered key the plugin used before review m9; it is ignored now ("review minor: m9").
const REGISTERED = Symbol.for("lean-worker-reload.seams")
// The plugin's own seams key (m9). A plugin without the export (before the fix) gets the registered key, so the runner
// still runs its cases against it (the red checks); "review minor: m9" fails there.
const SEAMS: symbol = typeof pluginModule.SEAMS === "symbol" ? pluginModule.SEAMS : REGISTERED
const SECRET = "pw-reload-secret-7f3c"
const STEP = "session.step.ended"
const HANDOFF = join(fx.worktree, ".lean-worker", "handoff.md")
const MODEL = { providerID: "acme", id: "m" }
const BIN = "/opt/lw/LeanWorker"
const CONFIG = "/opt/lw-config"
const plugin: any = pluginModule.default
// The steer id of `key` for the session (review M2): msg_lw + the first 24 hex of SHA-256(sessionID + "\0" + key).
// Slice 6 (R9 (a)): the plugin salts it with the life's oldest row id (`key + "\0" + oldestRowId`, SaltedLineSteerId's
// shape); steerIdOf(sessionID, key) takes the salt from the session's first listed row in the newest runner that lists
// it (the registry LISTS, reset per case), no listed row = the unsalted shape. The successor's prompt key
// ("succession") is the fresh successor's own and stays unsalted.
const LISTS: Array<Map<string, any[]>> = []
const firstRowOf = (sessionID: string): string | null => {
  for (let i = LISTS.length - 1; i >= 0; i--) {
    const first = LISTS[i].get(sessionID)?.[0]
    if (first !== undefined && typeof first?.id === "string" && first.id !== "") return first.id
  }
  return null
}
const idHash = (sessionID: string, key: string): string =>
  "msg_lw" + createHash("sha256").update(sessionID + "\u0000" + key, "utf8").digest("hex").slice(0, 24)
const saltedIdOf = (sessionID: string, key: string, salt: string | null): string => idHash(sessionID, salt === null ? key : key + "\u0000" + salt)
const steerIdOf = (sessionID: string, key: string): string =>
  key === "succession" ? idHash(sessionID, key) : saltedIdOf(sessionID, key, firstRowOf(sessionID))

mkdirSync(join(fx.worktree, ".lean-worker"), { recursive: true })
writeFileSync(join(fx.worktree, "a.cs"), "class A {}\n")

const out: string[] = []
const emit = (name: string, ok: boolean, message?: string): void => { out.push(JSON.stringify({ name, ok, message })) }
const fail = (why: string): never => { throw new Error(why) }
const expect = (cond: boolean, why: string): void => { if (!cond) fail(why) }
const eq = (actual: unknown, expected: unknown, what: string): void => {
  const a = JSON.stringify(actual)
  const e = JSON.stringify(expected)
  expect(a === e, `${what}: expected ${e}, got ${a}`)
}

// Lets every pending promise callback run (no timer involved, so mocked timers do not stop it).
const settle = async (turns = 400): Promise<void> => { for (let i = 0; i < turns; i++) await Promise.resolve() }
const settled = async (p: Promise<unknown>): Promise<boolean> => {
  let done = false
  p.then(() => { done = true }, () => { done = true })
  await settle()
  return done
}
const sleep = (ms: number): Promise<void> => new Promise<void>((done) => { setTimeout(done, ms) })
const deferred = <T>() => {
  let resolve: (v: T) => void = () => undefined
  let reject: (e: unknown) => void = () => undefined
  const promise = new Promise<T>((res, rej) => { resolve = res; reject = rej })
  return { promise, resolve, reject }
}

const cases: Array<[string, () => Promise<void>]> = []
const test = (name: string, fn: () => Promise<void>): void => { cases.push([name, fn]) }

// ---- the fake ctx ----

const channel = () => {
  const items: any[] = []
  let wake: (() => void) | null = null
  return {
    push: (x: any): void => { items.push(x); const w = wake; wake = null; if (w !== null) w() },
    iter: async function* () { for (;;) { while (items.length > 0) yield items.shift(); await new Promise<void>((r) => { wake = r }) } },
  }
}

// One step's tokens summing to `sum`, spread over the five fields (all in input below 4000, so every field stays a valid
// non-negative number).
const tok = (sum: number): any => sum < 4000
  ? { input: sum, output: 0, reasoning: 0, cache: { read: 0, write: 0 } }
  : { input: sum - 4000, output: 1000, reasoning: 1000, cache: { read: 1000, write: 1000 } }
const limits = (entries: Array<[string, string, any]>): any => ({ data: entries.map(([p, m, limit]) => ({ providerID: p, modelID: m, limit })) })
const lineAnswer = (model: string, line: number) => ({ code: 0, stdout: JSON.stringify({ schema: 1, default: 0.4, resolved: { model, line, source: { line: "default (shipped)" } } }) + "\n", stderr: "", error: null })

// A step's tokens with every field present: the missing ones 0 (a message's tokens must be valid to be read).
const five = (t: any): any => ({ input: 0, output: 0, reasoning: 0, ...t, cache: { read: 0, write: 0, ...t.cache } })
const ZERO = five({})
// A finished assistant message as 2.4.2's /message lists it (SessionFollower.Finished: type, id, finish).
const assistant = (id: string, tokens: any, extra: any = {}): any => ({ id, type: "assistant", sessionID: "s1", finish: "stop", tokens, cost: 0, ...extra })
const user = (id: string): any => ({ id, type: "user", text: "go" })

type Opts = {
  env?: Record<string, string | undefined>
  noSessionHook?: boolean
  noToolHook?: boolean
  noEvents?: boolean
  realModels?: boolean
  // No `messages` seam: the plugin's own paged GET, through the `server` seam unless realServer.
  realMessages?: boolean
  realServer?: boolean
  readTimeoutMs?: number
  maxReadBytes?: number
  realRun?: boolean
  realStamp?: boolean
  steerWaitMs?: number
  // execute.before's wait for the check of a session without a state (review M2); 2000 unless given.
  probeTimeoutMs?: number
  stream?: () => any
  // Another instance whose sessions and message lists this one shares (a plugin reload or a server restart, M2).
  share?: any
  // The key the seams are put under (default SEAMS), and a `location` on the ctx (review m9: then they are ignored).
  seamsKey?: symbol
  ctxLocation?: any
  // P3-13: R4's wait (default: the plugin's 10 min), the drive and scan timers (default off: a case drives by hand),
  // no ctx.session.update (the PATCH fallback), the real handoff read (default) or a replacement.
  failureWaitMs?: number
  // R9's spawn hold (slice 6): the harness default is 0 (the pre-R9 behavior); a hold case sets it.
  holdMs?: number
  // No holdMs seam at all: the plugin resolves the hold from `env` (LEAN_WORKER_RELOAD_HOLD_SECONDS) itself.
  realHold?: boolean
  driveIntervalMs?: number
  scanFirstMs?: number
  scanIntervalMs?: number
  noUpdate?: boolean
  // A string (or null), or the plugin's HandoffRead ({ok: true, text, mtime} or {ok: false, refused}).
  readHandoff?: (path: string, max: number) => any
  // R1 fixes: the handoff's mtime (#289) and the home and v2 home a handoff may not be in (#298); round 2: the passwd
  // home (M1: null refuses every handoff) and the server's password file (minor 5).
  handoffMtime?: (path: string) => number | null
  home?: string | null
  v2Home?: string | null
  passwdHome?: string | null
  passwordFile?: string | null
}

let callNumber = 0
let messageNumber = 0

const make = async (o: Opts = {}) => {
  const hooks = new Map<string, any>()
  const sessions: Map<string, any> = o.share?.sessions ?? new Map<string, any>()
  const events = channel()
  const r: any = {
    hooks, sessions, events, steers: [] as any[], delivered: [] as any[], logs: [] as string[], runs: [] as any[], modelCalls: [] as string[],
    gets: 0, clock: 1000, stamp: "stamp-1", line: 0.4, subscribes: 0, getThrows: false, hangGet: new Set<string>(),
    modelsAnswer: limits([["acme", "m", { context: 200000 }], ["acme", "n", { context: 100000 }]]), modelsFail: null as string | null,
    synthetic: null as ((m: any) => Promise<any>) | null, api: null as any, stampPaths: null as string[] | null,
    // Per session its messages, oldest first, as the `messages` seam answers them; the reads; a replacement answer.
    msgs: (o.share?.msgs ?? new Map<string, any[]>()) as Map<string, any[]>, reads: [] as string[], readMessages: null as ((id: string) => Promise<any>) | null,
    // A replacement answer of ctx.session.get (review M3: a wrong id, no metadata, {error}).
    getAnswer: null as ((id: string) => any) | null,
    // The `server` seam: the paths asked and the answer per path.
    paths: [] as string[], serve: null as ((path: string, signal: AbortSignal) => Promise<Response>) | null,
    // P3-13: the `send` seam's calls (POST /api/session, PATCH /api/session/<id>) and a replacement answer (undefined:
    // the fake server's own); ctx.session.update's calls and a failure; whether a synthetic is listed in the session's
    // messages (as the server lists a delivered one, deduped by id).
    sends: [] as any[], onSend: null as ((method: string, path: string, body: any) => Promise<Response | undefined>) | null,
    updates: [] as any[], updateFail: null as string | null, updateNoop: false, deliver: false,
  }
  LISTS.push(r.msgs)
  r.runAnswer = (_file: string, args: string[]) => lineAnswer(args[2], r.line)
  const seams: any = {
    env: o.env ?? { LEAN_WORKER_BIN: BIN, LEAN_WORKER_CONFIG_DIR: CONFIG, OPENCODE_PASSWORD: SECRET, OPENCODE_SERVER_PASSWORD: SECRET, PATH: "/usr/bin:/bin" },
    now: () => r.clock,
    log: (l: string) => { r.logs.push(l) },
    steerWaitMs: o.steerWaitMs ?? 5000,
    ...(o.realHold ? {} : { holdMs: o.holdMs ?? 0 }),
    probeTimeoutMs: o.probeTimeoutMs ?? 2000,
    ready: (api: any) => { r.api = api },
    driveIntervalMs: o.driveIntervalMs ?? 0,
    scanFirstMs: o.scanFirstMs ?? 0,
    scanIntervalMs: o.scanIntervalMs ?? 0,
    // The fake server's POST /api/session (I4: an existing id answered unchanged) and PATCH /api/session/<id>
    // ({archived: true} sets time.archived, {metadata} replaces it).
    send: async (method: string, path: string, body: any, _signal: AbortSignal): Promise<Response> => {
      r.sends.push({ method, path, body: JSON.parse(JSON.stringify(body ?? null)) })
      if (r.onSend !== null) {
        const answer = await r.onSend(method, path, body)
        if (answer !== undefined) return answer
      }
      if (method === "POST" && path === "/api/session") {
        if (!sessions.has(body.id)) {
          sessions.set(body.id, { id: body.id, metadata: { ...body.metadata }, location: { ...body.location }, time: { created: r.clock, updated: r.clock } })
        }
        return json({ data: sessions.get(body.id) })
      }
      const m = /^\/api\/session\/([^/?]+)$/.exec(path)
      if (method === "PATCH" && m !== null) {
        const s = sessions.get(decodeURIComponent(m[1]))
        if (s === undefined) return json({ error: "not found" }, 404)
        if (body?.archived === true) s.time = { ...(s.time ?? {}), archived: r.clock }
        if (isObj(body?.metadata)) s.metadata = { ...body.metadata }
        return json({ data: s })
      }
      return json({ error: "no route" }, 404)
    },
  }
  if (o.failureWaitMs !== undefined) seams.failureWaitMs = o.failureWaitMs
  if (o.readHandoff !== undefined) seams.readHandoff = o.readHandoff
  if (o.handoffMtime !== undefined) seams.handoffMtime = o.handoffMtime
  if (o.home !== undefined) seams.home = o.home
  if (o.v2Home !== undefined) seams.v2Home = o.v2Home
  if (o.passwdHome !== undefined) seams.passwdHome = o.passwdHome
  if (o.passwordFile !== undefined) seams.passwordFile = o.passwordFile
  if (!o.realRun) seams.run = async (file: string, args: string[], env: Record<string, string>) => { r.runs.push({ file, args: [...args], env: { ...env } }); return await r.runAnswer(file, args, env) }
  if (!o.realStamp) seams.stamp = (paths: string[]) => { r.stampPaths = [...paths]; return r.stamp }
  if (!o.realModels) {
    seams.models = async (directory: string) => {
      r.modelCalls.push(directory)
      if (r.modelsFail !== null) throw new Error(r.modelsFail)
      return r.modelsAnswer
    }
  }
  if (!o.realMessages) {
    seams.messages = async (id: string) => {
      r.reads.push(id)
      if (r.readMessages !== null) return await r.readMessages(id)
      return (r.msgs.get(id) ?? []).map((m: any) => ({ ...m }))
    }
  }
  if (!o.realServer) {
    seams.server = async (path: string, signal: AbortSignal) => {
      r.paths.push(path)
      if (r.serve === null) throw new Error("no server answer set for " + path)
      return await r.serve(path, signal)
    }
  }
  if (o.readTimeoutMs !== undefined) seams.readTimeoutMs = o.readTimeoutMs
  if (o.maxReadBytes !== undefined) seams.maxReadBytes = o.maxReadBytes
  const ctx: any = {
    session: {
      get: async (q: any) => {
        r.gets++
        const id = typeof q === "string" ? q : q?.sessionID
        if (r.hangGet.has(id)) return await new Promise(() => undefined)
        if (r.getThrows) throw new Error("the server is gone")
        if (r.getAnswer !== null) return r.getAnswer(id)
        const s = sessions.get(id)
        if (s === undefined) throw new Error("no such session")
        return { data: s }
      },
      synthetic: async (m: any) => {
        r.steers.push({ ...m })
        if (r.synthetic !== null) {
          const answer = await r.synthetic(m)
          r.delivered.push({ ...m })
          r.listIt(m)
          return answer
        }
        r.delivered.push({ ...m })
        r.listIt(m)
        return { data: { id: m.id, type: "synthetic" } }
      },
      update: async (q: any) => {
        r.updates.push(JSON.parse(JSON.stringify(q)))
        if (r.updateFail !== null) throw new Error(r.updateFail)
        const s = sessions.get(q?.sessionID)
        if (s === undefined) throw new Error("no such session")
        if (!r.updateNoop) s.metadata = { ...q.metadata }
        return { data: s }
      },
    },
    [o.seamsKey ?? SEAMS]: seams,
  }
  if (o.ctxLocation !== undefined) ctx.location = o.ctxLocation
  if (o.noUpdate) delete ctx.session.update
  // P3-13: a synthetic the server accepted is listed in the session's messages when r.deliver (deduped by id), with
  // the clock as its time.created.
  r.listIt = (m: any): void => {
    if (!r.deliver) return
    const list = r.msgs.get(m.sessionID) ?? []
    if (!list.some((x: any) => x?.id === m.id)) list.push({ id: m.id, type: "user", text: m.text, time: { created: r.clock } })
    r.msgs.set(m.sessionID, list)
  }
  if (!o.noEvents) ctx.event = { subscribe: (_x: any) => { r.subscribes++; return o.stream !== undefined && r.subscribes === 1 ? o.stream() : events.iter() } }
  if (!o.noSessionHook) ctx.session.hook = (name: string, fn: any) => { hooks.set("session:" + name, fn); return { dispose: () => undefined } }
  if (!o.noToolHook) ctx.tool = { hook: (name: string, fn: any) => { hooks.set("tool:" + name, fn); return { dispose: () => undefined } } }
  r.result = await plugin.setup(ctx)
  r.ctx = ctx
  // A root orchestrator session in the worktree, its handoff HANDOFF and its model MODEL, with cumulative tokens far
  // past any line (they must never count).
  r.orchestrator = (id = "s1", meta: any = {}, top: any = {}) => {
    sessions.set(id, {
      id, location: { directory: fx.worktree }, metadata: { track: "repo", role: "orchestrator", run: "r", owner: "repo", generation: 1, handoff: HANDOFF, ...meta },
      model: MODEL, tokens: { input: 9000000, output: 900000, reasoning: 0, cache: { read: 9000000, write: 0 } }, cost: 12.5, ...top,
    })
  }
  // A message added to the session's list (what /message holds), no event.
  r.message = (m: any, id = "s1") => {
    const list = r.msgs.get(id) ?? []
    list.push(m)
    r.msgs.set(id, list)
  }
  // A step's session.step.ended only (the cache), for `messageID`.
  r.event = async (messageID: string, tokens: any, id = "s1") => { events.push({ type: STEP, data: { sessionID: id, assistantMessageID: messageID, finish: "stop", tokens } }); await settle() }
  // A finished step: its assistant message in the list and its event; the message id.
  r.step = async (tokens: any, id = "s1"): Promise<string> => {
    const messageID = "msg_step" + String(++messageNumber).padStart(6, "0")
    r.message(assistant(messageID, tokens, { sessionID: id }), id)
    await r.event(messageID, tokens, id)
    return messageID
  }
  // The context hook itself; r.check also lets the steer call it started answer (the check no longer waits for it, m3).
  r.rawCheck = (id = "s1", model: any = MODEL) => hooks.get("session:context")({ sessionID: id, model, agent: "build", system: [], messages: [] })
  r.check = async (id = "s1", model: any = MODEL): Promise<void> => { await r.rawCheck(id, model); await settle() }
  r.call = (tool: string, input: any, id = "s1") => hooks.get("tool:execute.before")({ tool, sessionID: id, id: "call_" + ++callNumber, input })
  r.state = (id = "s1") => r.api.state(id)
  r.allowed = async (tool: string, input: any, id = "s1") => {
    try { await r.call(tool, input, id) } catch (e) { fail(`${tool} ${JSON.stringify(input)} was refused: ${String((e as any)?.message ?? e)}`) }
  }
  r.refused = async (tool: string, input: any, part = "", id = "s1"): Promise<string> => {
    try { await r.call(tool, input, id) } catch (e) {
      const m = String((e as any)?.message ?? e)
      expect(m.startsWith(PREFIX), "the refusal does not start with the plugin's prefix: " + m)
      expect(m.includes(part), `the refusal ${JSON.stringify(m)} does not say ${JSON.stringify(part)}`)
      return m
    }
    return fail(`${tool} ${JSON.stringify(input)} was not refused`)
  }
  // Every text the plugin wrote anywhere: logs, steers, refusals seen (the caller adds those).
  r.texts = (): string => JSON.stringify([r.logs, r.steers])
  // ---- P3-13 ----
  // The `server` seam answers GET /api/session/<id> from the sessions (404 when absent; r.getFails: 500) and the root
  // listing GET /api/session?... (one page, not archived).
  r.getFails = new Set<string>()
  r.serveSessions = (): void => {
    r.serve = async (path: string): Promise<Response> => {
      const m = /^\/api\/session\/([^/?]+)$/.exec(path)
      if (m !== null) {
        const id = decodeURIComponent(m[1])
        if (r.getFails.has(id)) return json({ error: "boom" }, 500)
        const s = sessions.get(id)
        return s === undefined ? json({ error: "not found" }, 404) : json({ data: s })
      }
      if (path.startsWith("/api/session?")) {
        const roots = [...sessions.values()].filter((s: any) => (s.parentID ?? null) === null && typeof s.time?.archived !== "number")
        return json({ data: roots, cursor: null })
      }
      return json({ error: "no route" }, 404)
    }
  }
  // tool.hook("execute.after") of a call (default: a completed write of the handoff).
  r.after = async (id = "s1", input: any = { filePath: HANDOFF, content: "x" }, tool = "write", status: any = "completed", extra: any = {}): Promise<void> => {
    await hooks.get("tool:execute.after")({ tool, sessionID: id, callID: "call_" + ++callNumber, input, status, ...extra })
  }
  // A session.execution.* end event of the session.
  r.end = async (id = "s1", type = "session.execution.succeeded"): Promise<void> => { events.push({ type, data: { sessionID: id } }); await settle() }
  // One drive of the session, awaited to its end (after any drive already in its chain).
  r.drive = async (id = "s1"): Promise<void> => { await r.api.drive(id); await settle() }
  r.compact = async (request: any): Promise<any> => { await hooks.get("session:compaction")(request); return request }
  r.sent = (method: string, path?: string): any[] => r.sends.filter((s: any) => s.method === method && (path === undefined || s.path === path))
  return r
}

const isObj = (v: unknown): boolean => v !== null && typeof v === "object" && !Array.isArray(v)

// P3-13: the successor's id of R3: ses_lw + the first 24 hex of SHA-256(`<track>/<run>#<generation>`).
const successorIdOf = (track: string, run: string, generation: number): string =>
  "ses_lw" + createHash("sha256").update(`${track}/${run}#${generation}`, "utf8").digest("hex").slice(0, 24)

const throwsFrom = async (fn: () => Promise<unknown>, part: string): Promise<void> => {
  try { await fn() } catch (e) {
    const m = String((e as any)?.message ?? e)
    expect(m.includes(part), `the error ${JSON.stringify(m)} does not say ${JSON.stringify(part)}`)
    return
  }
  fail("no error, expected one saying " + JSON.stringify(part))
}

const link = (name: string, target: string): string => {
  const path = join(fx.worktree, name)
  rmSync(path, { force: true, recursive: true })
  symlinkSync(target, path)
  return path
}

// ---- load ----

test("load: setup registers only session.context, session.compaction, tool.execute.before and tool.execute.after, returns no hook object and hands state()", async () => {
  const r = await make()
  // P3-13 adds session.compaction (R5) and tool.execute.after (R3's trigger).
  eq([...r.hooks.keys()].sort(), ["session:compaction", "session:context", "tool:execute.after", "tool:execute.before"], "hooks")
  eq(plugin.id, "lean-worker-reload", "id")
  eq(r.result, {}, "setup's answer")
  expect(typeof r.api?.state === "function", "ready did not hand state()")
  eq(r.state("nobody"), null, "an unknown session's state")
})

test("load: without ctx.session.hook or ctx.tool.hook setup throws (so /api/plugin shows it failed)", async () => {
  await throwsFrom(() => make({ noSessionHook: true }), "ctx.session.hook is missing, so the reload plugin cannot run")
  await throwsFrom(() => make({ noToolHook: true }), "ctx.tool.hook is missing, so the reload plugin cannot run")
})

test("load: the plugin imports only node: modules", async () => {
  const text = readFileSync(fx.plugin, "utf8")
  const imports = [...text.matchAll(/^import .* from "([^"]+)"/gm)].map((m) => m[1])
  expect(imports.length > 0 && imports.every((m) => m.startsWith("node:")), "imports: " + imports.join(", "))
})

test("load: without ctx.event.subscribe a log line says so and the check still reads the step from the session's messages", async () => {
  const r = await make({ noEvents: true })
  r.orchestrator()
  await r.check()
  eq([r.steers.length, r.state().fill, r.state().cause], [0, null, null], "steers, fill and cause before a step")
  await r.step(tok(82000))
  await r.check()
  eq([r.state().fill, r.state().cause, r.steers.length], [0.41, "line", 1], "fill, cause and steers from the read alone")
  eq(r.reads, ["s1", "s1"], "message reads (one per check)")
  expect(r.logs.some((l: string) => l.includes("ctx.event.subscribe is missing: no step is cached (each check reads the session's messages)")), "logs: " + r.logs.join(" | "))
})

// ---- which sessions ----

test("scope: a worker root session far past any line is never checked, steered or refused", async () => {
  const r = await make()
  r.sessions.set("w1", { id: "w1", location: { directory: fx.worktree }, metadata: { track: "repo", role: "worker", runDir: "/x/run", handoff: HANDOFF }, model: MODEL })
  await r.step(tok(190000), "w1")
  await r.check("w1")
  await r.check("w1")
  eq([r.runs.length, r.modelCalls.length, r.steers.length, r.reads.length], [0, 0, 0, 0], "runs, limit asks, steers, message reads")
  await r.allowed("shell", { command: "rm -rf /" }, "w1")
  eq(r.state("w1"), null, "the worker's state")
  eq(r.gets, 1, "session gets (the role is remembered after the first)")
})

test("scope: a child session whose metadata says orchestrator is untouched", async () => {
  const r = await make()
  r.orchestrator("c1", {}, { parentID: "ses_parent" })
  await r.step(tok(190000), "c1")
  await r.check("c1")
  eq([r.runs.length, r.modelCalls.length, r.steers.length, r.reads.length], [0, 0, 0, 0], "runs, limit asks, steers, message reads")
  await r.allowed("shell", { command: "echo x" }, "c1")
  eq(r.state("c1"), null, "the child's state")
})

test("scope: a root session without metadata, or without role orchestrator, is untouched", async () => {
  const r = await make()
  r.sessions.set("n1", { id: "n1", location: { directory: fx.worktree }, model: MODEL })
  r.sessions.set("n2", { id: "n2", location: { directory: fx.worktree }, metadata: { handoff: HANDOFF }, model: MODEL })
  r.sessions.set("n3", { id: "n3", location: { directory: fx.worktree }, metadata: { role: "Orchestrator", handoff: HANDOFF }, model: MODEL })
  for (const id of ["n1", "n2", "n3"]) {
    await r.step(tok(190000), id)
    await r.check(id)
    await r.allowed("shell", { command: "echo x" }, id)
  }
  eq([r.runs.length, r.steers.length], [0, 0], "runs, steers")
})

test("scope: a session whose metadata cannot be read is not acted on, is logged and never refused", async () => {
  const r = await make()
  r.orchestrator()
  r.getThrows = true
  await r.step(tok(190000))
  await r.check()
  eq([r.runs.length, r.modelCalls.length, r.steers.length, r.reads.length], [0, 0, 0, 0], "runs, limit asks, steers, message reads")
  await r.allowed("shell", { command: "echo x" })
  expect(r.logs.some((l: string) => l.includes("session s1: its metadata cannot be read")), "logs: " + r.logs.join(" | "))
  // An orchestrator whose location.directory is not absolute cannot be read as one either.
  const q = await make()
  q.orchestrator("s2", {}, { location: { directory: "relative/dir" } })
  await q.step(tok(190000), "s2")
  await q.check("s2")
  eq([q.runs.length, q.steers.length], [0, 0], "runs, steers (relative directory)")
  expect(q.logs.some((l: string) => l.includes("no absolute location.directory")), "logs: " + q.logs.join(" | "))
})

// ---- C1: the fill ----

test("C1: the fill is the last step's five fields over min(limit.input, limit.context), never the session's cumulative tokens", async () => {
  const r = await make()
  r.modelsAnswer = limits([["acme", "m", { context: 400000, input: 200000 }]])
  r.orchestrator()
  // Cumulative tokens on other events never count.
  r.events.push({ type: "session.updated", data: { sessionID: "s1", tokens: { input: 9000000 } } })
  r.events.push({ type: "message.updated", properties: { sessionID: "s1", tokens: { input: 9000000 } } })
  await r.step({ input: 30000, output: 5000, reasoning: 5000, cache: { read: 30000, write: 8000 } })
  await r.check()
  eq(r.state().fill, 0.39, "fill of 78000 over min(200000, 400000)")
  eq([r.state().cause, r.steers.length], [null, 0], "cause and steers below the line")
  // Each of the five fields counts on its own.
  for (const [key, tokens] of [["input", { input: 82000 }], ["output", { output: 82000 }], ["reasoning", { reasoning: 82000 }],
    ["cache.read", { cache: { read: 82000 } }], ["cache.write", { cache: { write: 82000 } }]] as Array<[string, any]>) {
    const q = await make()
    q.orchestrator()
    await q.step(five(tokens))
    await q.check()
    eq(q.state().fill, 0.41, "fill from " + key + " alone")
    eq(q.steers.length, 1, "steers from " + key)
  }
})

test("C1: the last step only: a small step after a big one is the fill, not their sum", async () => {
  const r = await make()
  r.orchestrator()
  await r.step(tok(78000))
  await r.step(tok(8000))
  await r.check()
  eq(r.state().fill, 0.04, "fill")
  eq(r.steers.length, 0, "steers")
})

test("C1: without limit.input the divisor is limit.context; an input limit above the context does not raise it", async () => {
  for (const limit of [{ context: 200000 }, { context: 200000, input: 300000 }, { context: 200000, input: 0 }]) {
    const r = await make()
    r.modelsAnswer = limits([["acme", "m", limit]])
    r.orchestrator()
    await r.step(tok(82000))
    await r.check()
    eq(r.state().fill, 0.41, "fill with " + JSON.stringify(limit))
  }
})

test("C1: no finished assistant message yet = no check, even with invalid step events; a valid one the read does not hold is step-read (m1)", async () => {
  const r = await make()
  r.orchestrator()
  await r.check()
  eq([r.steers.length, r.state().fill, r.state().cause], [0, null, null], "steers, fill and cause before a step")
  // Events alone (no id, invalid tokens, an id the read does not hold) never make a step.
  r.events.push({ type: STEP, data: { sessionID: "s1" } })
  r.events.push({ type: STEP, data: { sessionID: "s1", tokens: tok(82000) } })
  r.events.push({ type: STEP, data: { sessionID: "s1", assistantMessageID: "msg_x", tokens: { input: 0, output: -5, cache: { read: 0 } } } })
  r.events.push({ type: STEP, data: { sessionID: "s1", assistantMessageID: "msg_y", tokens: "82000" } })
  await settle()
  await r.check()
  eq([r.steers.length, r.state().fill, r.state().cause], [0, null, null], "steers, fill and cause after events that make no step")
  await r.allowed("shell", { command: "echo x" })
  // A valid step event whose message the read does not hold: the state had a step, the read shows none (review m1):
  // step-read, never a fill from the event.
  await r.event("msg_z", tok(82000))
  await r.check()
  eq([r.steers.length, r.state().fill, r.state().cause], [1, null, "step-read"], "steers, fill and cause after a step event the read does not hold")
  await r.step(tok(78000))
  await r.check()
  eq([r.state().fill, r.state().cause], [0.39, null], "fill and cause after a real step")
  // A later step without a positive field keeps the last fill (C6).
  await r.step(ZERO)
  await r.check()
  eq([r.state().fill, r.state().cause], [0.39, null], "fill and cause after a step without a positive field")
})

test("C1: a field is read as StepTokens reads it: a fraction truncated, a positive fraction below 1 as 1", async () => {
  const r = await make()
  r.orchestrator()
  await r.step(five({ input: 80000.7, cache: { read: 0.2 } }))
  await r.check()
  eq(r.state().fill, 80001 / 200000, "fill")
})

// ---- R1: the step comes from the session's messages, the event is only a cache ----

test("R1: the race: no step event delivered yet when the context hook runs, /message holding the finished 41 % step -> blocked and steered at that check", async () => {
  const r = await make()
  r.orchestrator()
  r.message(user("msg_u1"))
  r.message(assistant("msg_a1", tok(82000)))
  await r.check()
  eq([r.state().fill, r.state().cause, r.steers.length], [0.41, "line", 1], "fill, cause and steers at the check")
  expect(r.steers[0].text.includes("Write your handoff now to " + HANDOFF), "steer " + r.steers[0].text)
  expect(r.steers[0].text.includes("`Succession: continue — <one line: the next round>` or `Succession: none`"), "the steer does not ask the Succession: line: " + r.steers[0].text)
  await r.refused("shell", { command: "echo r1-after" }, "context line")
  await r.allowed("write", { filePath: HANDOFF, content: "x" })
  // The event arriving late changes nothing: one steer.
  await r.event("msg_a1", tok(82000))
  await r.check()
  eq([r.state().cause, r.steers.length], ["line", 1], "cause and steers after the late event")
})

test("R1: the event cache counts only when it names the newest finished assistant message; an older cached step never wins", async () => {
  // An older step's event (82000) cached; the read's newest finished message is a later 10000 step without an event.
  const r = await make()
  r.orchestrator()
  r.message(assistant("msg_a1", tok(82000)))
  await r.event("msg_a1", tok(82000))
  r.message(assistant("msg_a2", tok(10000)))
  await r.check()
  eq([r.state().fill, r.state().cause, r.steers.length], [0.05, null, 0], "fill from the newest message, not the older cached step")
  await r.allowed("shell", { command: "echo x" })
  // An event of a newer step the read does not hold yet is not taken either.
  await r.event("msg_a3", tok(90000))
  await r.check()
  eq([r.state().fill, r.steers.length], [0.05, 0], "fill with a cached step the read does not hold")
  // The cache naming the newest message: its tokens are the ones counted.
  const q = await make()
  q.orchestrator()
  q.message(assistant("msg_b1", tok(78000)))
  await q.event("msg_b1", tok(82000))
  await q.check()
  eq([q.state().fill, q.state().cause], [0.41, "line"], "fill from the cache naming the newest message")
})

test("R1: the newest finished step, never an unfinished one; all-zero tokens -> the newest earlier step with real numbers", async () => {
  // A step in progress (no finish, no tokens) after a finished one: the finished one counts.
  const r = await make()
  r.orchestrator()
  r.message(user("msg_u1"))
  r.message(assistant("msg_a1", tok(82000)))
  r.message(user("msg_u2"))
  r.message({ id: "msg_a2", type: "assistant", sessionID: "s1" })
  await r.check()
  eq([r.state().fill, r.state().cause, r.steers.length], [0.41, "line", 1], "fill from the finished step behind an unfinished one")
  // An unfinished step with tokens, or a finished one without an id, is not the step either.
  const q = await make()
  q.orchestrator()
  q.message(assistant("msg_b1", tok(78000)))
  q.message(assistant("msg_b2", tok(90000), { finish: undefined }))
  q.message(assistant("", tok(90000)))
  q.message(assistant("msg_b3", tok(90000), { type: "user" }))
  await q.check()
  eq([q.state().fill, q.state().cause, q.steers.length], [0.39, null, 0], "fill without unfinished, id-less or non-assistant messages")
  // All-zero tokens: the newest earlier finished step with a positive field.
  const p = await make()
  p.orchestrator()
  p.message(assistant("msg_c1", tok(82000)))
  p.message(assistant("msg_c2", tok(78000)))
  p.message(assistant("msg_c3", ZERO))
  p.message(assistant("msg_c4", ZERO))
  await p.check()
  eq([p.state().fill, p.state().cause], [0.39, null], "fill from the newest step with real numbers")
  p.message(assistant("msg_c5", tok(82000)))
  await p.check()
  eq([p.state().fill, p.state().cause], [0.41, "line"], "fill after a real step")
  // Only all-zero finished steps: no check.
  const z = await make()
  z.orchestrator()
  z.message(assistant("msg_d1", ZERO))
  await z.check()
  eq([z.state().fill, z.state().cause, z.steers.length], [null, null, 0], "fill, cause and steers with only all-zero steps")
})

test("R1 step-read: a failing read, a wrong shape or invalid tokens blocks (step-read) with one steer; the next good check lifts it", async () => {
  const variants: Array<[string, (r: any) => void, string]> = [
    ["read throws", (r) => { r.readMessages = async () => { throw new Error("the server is gone") } }, "its messages cannot be read through the server (the server is gone)"],
    ["not a list", (r) => { r.readMessages = async () => ({ data: [] }) }, "the session's messages are not a list"],
    ["not an object", (r) => { r.readMessages = async () => [assistant("msg_a1", tok(10000)), null] }, "a message of the session is not an object"],
    ["no tokens", (r) => { r.message(assistant("msg_a2", undefined)) }, "the session's finished step msg_a2 has no valid tokens"],
    ["no cache", (r) => { r.message(assistant("msg_a2", { input: 82000, output: 0, reasoning: 0 })) }, "msg_a2 has no valid tokens"],
    ["negative", (r) => { r.message(assistant("msg_a2", five({ output: -5 }))) }, "msg_a2 has no valid tokens"],
    ["string", (r) => { r.message(assistant("msg_a2", five({ input: "82000" }))) }, "msg_a2 has no valid tokens"],
    ["NaN", (r) => { r.message(assistant("msg_a2", five({ cache: { write: Number.NaN } }))) }, "msg_a2 has no valid tokens"],
    ["infinite", (r) => { r.message(assistant("msg_a2", five({ reasoning: Number.POSITIVE_INFINITY }))) }, "msg_a2 has no valid tokens"],
  ]
  for (const [label, breakIt, part] of variants) {
    const r = await make()
    r.orchestrator()
    r.message(assistant("msg_a1", tok(10000)))
    await r.check()
    eq([r.state().fill, r.state().cause], [0.05, null], label + ": fill and cause before")
    breakIt(r)
    r.clock = 2000
    await r.check()
    await r.check()
    eq([r.state().cause, r.state().blockedSince, r.steers.length], ["step-read", 2000, 1], label + ": cause, blockedSince, steers")
    expect(r.steers[0].text.includes(part) && r.steers[0].text.includes("cannot be checked against its line"), label + ": steer " + r.steers[0].text)
    await r.refused("shell", { command: "echo x" }, "tools are blocked (step-read)")
    await r.allowed("write", { filePath: HANDOFF, content: "x" })
    // Fixed: the next good check lifts it.
    r.readMessages = null
    r.message(assistant("msg_a9", tok(20000)))
    await r.check()
    eq([r.state().fill, r.state().cause, r.state().blockedSince], [0.1, null, null], label + ": fill, cause, blockedSince after the fix")
    await r.allowed("shell", { command: "echo x" })
    expect(r.logs.some((l: string) => l.includes("unblocked (step-read is gone)")), label + ": logs " + r.logs.join(" | "))
  }
  // A later break is a new episode: blocked again, but not steered again (one steer per cause and session, review m6).
  const r = await make()
  r.orchestrator()
  r.message(assistant("msg_a1", tok(10000)))
  r.readMessages = async () => { throw new Error("down") }
  await r.check()
  r.readMessages = null
  await r.check()
  r.readMessages = async () => { throw new Error("down again") }
  await r.check()
  eq([r.state().cause, r.steers.length], ["step-read", 1], "cause and steers after a second break")
  await r.refused("shell", { command: "echo x" }, "down again")
})

test("R1 step-read: no finished assistant message -> no check, an earlier step-read block lifted; a line-file failure is named first", async () => {
  const r = await make()
  r.orchestrator()
  r.readMessages = async () => { throw new Error("down") }
  r.message(assistant("msg_a1", tok(10000)))
  await r.check()
  eq(r.state().cause, "step-read", "cause on a failed read")
  // The read answers, with no finished assistant message (a new session's first call): no check, the block lifted.
  r.readMessages = async () => [user("msg_u1"), { id: "msg_a2", type: "assistant" }]
  await r.check()
  eq([r.state().cause, r.state().blockedSince, r.steers.length], [null, null, 1], "cause, blockedSince and steers with no finished step")
  await r.allowed("shell", { command: "echo x" })
  // With no finished step, a broken line file or limit does not block either.
  r.stamp = "stamp-2"
  r.runAnswer = () => ({ code: 2, stdout: JSON.stringify({ error: "bad file" }), stderr: "", error: null })
  r.modelsFail = "down"
  await r.check()
  eq([r.state().cause, r.steers.length], [null, 1], "cause and steers with no finished step and a broken line file and limit")
  // Several causes: the line file is reported, not step-read.
  r.readMessages = async () => { throw new Error("down") }
  await r.check()
  eq([r.state().cause, r.steers.length], ["line-file", 2], "cause and steers with a broken line file and a failed read")
})

test("R1 step-read: at the line a later failed read changes nothing; the line steer is the only one", async () => {
  const r = await make()
  r.orchestrator()
  await r.step(tok(82000))
  await r.check()
  r.readMessages = async () => { throw new Error("down") }
  await r.check()
  r.readMessages = null
  await r.check()
  eq([r.state().cause, r.steers.length], ["line", 1], "cause and steers")
  await r.refused("shell", { command: "echo x" }, "context line")
  // R9 (slice 6): an EMPTY listing that ANSWERS is the collapse signal (a revert's commit), not a failed read: the
  // life is cleared and the session unblocked (the failed reads above decided nothing).
  r.readMessages = async () => []
  await r.check()
  eq([r.state().cause, r.steers.length], [null, 1], "cause and steers after an empty answered listing")
})

// ---- the line: the launcher command ----

test("line: the launcher command runs as a file with the exact argv, its env without a password and with LEAN_WORKER_CONFIG_DIR", async () => {
  const r = await make()
  r.orchestrator()
  await r.step(tok(10000))
  await r.check()
  eq(r.runs.length, 1, "runs")
  eq(r.runs[0].file, BIN, "the file run")
  eq(r.runs[0].args, ["context-line", "--model", "acme/m", "--json"], "argv")
  expect(!("OPENCODE_PASSWORD" in r.runs[0].env) && !("OPENCODE_SERVER_PASSWORD" in r.runs[0].env), "a password variable reached the command: " + Object.keys(r.runs[0].env).join(","))
  eq([r.runs[0].env.LEAN_WORKER_CONFIG_DIR, r.runs[0].env.PATH, r.runs[0].env.LEAN_WORKER_BIN], [CONFIG, "/usr/bin:/bin", BIN], "the command's env")
  eq(r.stampPaths, [CONFIG + "/context-line.json", "/opt/lw/context-line.json"], "the line files stamped")
  eq(r.state().line, 0.4, "line")
  eq(r.modelCalls, [fx.worktree], "GET /api/model asked for the session's directory")
})

test("line: cached while the line files keep their stamp; a changed stamp runs the command again and its line applies", async () => {
  const r = await make()
  r.orchestrator()
  await r.step(tok(78000))
  await r.check()
  await r.check()
  eq([r.runs.length, r.steers.length], [1, 0], "runs and steers at one stamp")
  r.line = 0.38
  await r.check()
  eq(r.runs.length, 1, "runs while the stamp holds (the new line is not seen)")
  r.stamp = "stamp-2"
  await r.check()
  eq(r.runs.length, 2, "runs after the stamp changed")
  eq([r.state().line, r.state().cause, r.steers.length], [0.38, "line", 1], "line, cause and steers after the re-read")
  // A known limit is cached for the plugin's life.
  eq(r.modelCalls.length, 1, "limit asks")
})

test("line: the call's model wins over the session's; the session's model when the call names none", async () => {
  const r = await make()
  r.orchestrator()
  await r.step(tok(41000))
  await r.check("s1", { providerID: "acme", modelID: "n" })
  eq(r.runs.map((x: any) => x.args[2]), ["acme/n"], "the model run for {providerID, modelID}")
  eq([r.state().fill, r.state().cause], [0.41, "line"], "fill over acme/n's 100000")
  const q = await make()
  q.orchestrator()
  await q.step(tok(10000))
  await q.check("s1", undefined)
  await q.check("s1", "acme/n")
  eq(q.runs.map((x: any) => x.args[2]), ["acme/m", "acme/n"], "the session's model, then a string model")
})

// ---- R2: at the line ----

test("R2: at 39 % no steer and no block", async () => {
  const r = await make()
  r.orchestrator()
  await r.step(tok(78000))
  await r.check()
  eq(r.steers.length, 0, "steers")
  eq(r.state(), { fill: 0.39, line: 0.4, steered: false, blockedSince: null, cause: null, reloadFailed: false, done: false }, "state")
  await r.allowed("shell", { command: "echo x" })
  await r.allowed("read", { filePath: join(fx.worktree, "a.cs") })
})

test("R2: at 41 % exactly one steer (delivery steer, id msg_lw + 24 hex, text naming the handoff); later checks send none", async () => {
  const r = await make()
  r.orchestrator()
  await r.step(tok(82000))
  await r.check()
  eq(r.steers.length, 1, "steers")
  const s = r.steers[0]
  eq(Object.keys(s).sort(), ["delivery", "id", "sessionID", "text"], "the synthetic's fields")
  eq([s.sessionID, s.delivery], ["s1", "steer"], "session and delivery")
  expect(/^msg_lw[0-9a-f]{24}$/.test(s.id), "id " + s.id)
  expect(s.text.startsWith(PREFIX) && s.text.includes("Write your handoff now to " + HANDOFF) && s.text.includes("Then end your turn"), "text " + s.text)
  expect(s.text.includes("Succession: continue") && s.text.includes("Succession: none") && s.text.indexOf("Succession:") < s.text.indexOf("Then end your turn"), "the Succession: ask is missing or after the end-turn ask: " + s.text)
  expect(/context is at 4[01]\.\d % of acme\/m's limit, at or above its line of (39\.9|40\.0) %/.test(s.text), "the text does not give fill, line and model: " + s.text)
  eq(r.state(), { fill: 0.41, line: 0.4, steered: true, blockedSince: 1000, cause: "line", reloadFailed: false, done: false }, "state")
  r.clock = 5000
  await r.step(tok(90000))
  await r.check()
  await r.step(tok(1000))
  await r.check()
  eq(r.steers.length, 1, "steers after more checks")
  eq([r.state().blockedSince, r.state().cause], [1000, "line"], "the line holds for the session's life")
  // Another orchestrator gets its own steer, with another id.
  r.orchestrator("s2")
  await r.step(tok(84000), "s2")
  await r.check("s2")
  eq(r.steers.length, 2, "steers with a second session")
  expect(r.steers[1].sessionID === "s2" && r.steers[1].id !== s.id, "the second steer " + JSON.stringify(r.steers[1]))
})

test("R2 block: after the line every tool is refused but read, write or edit of exactly the handoff", async () => {
  const r = await make()
  r.orchestrator()
  r.orchestrator("s2")
  writeFileSync(HANDOFF, "old\n")
  await r.step(tok(82000))
  await r.check()
  // The handoff, by absolute or relative path and by every path field.
  await r.allowed("read", { filePath: HANDOFF })
  await r.allowed("write", { filePath: HANDOFF, content: "x" })
  await r.allowed("edit", { filePath: HANDOFF, oldString: "a", newString: "b" })
  await r.allowed("write", { path: ".lean-worker/handoff.md", content: "x" })
  await r.allowed("read", { file_path: HANDOFF })
  await r.allowed("write", { file: HANDOFF, filePath: HANDOFF, content: "x" })
  // A link whose real path is the handoff is the handoff (links resolved as the guard resolves them, task R2).
  await r.allowed("write", { filePath: link("h-same", HANDOFF), content: "x" })
  // Everything else.
  const why = "only reading and writing its handoff " + HANDOFF + " is allowed"
  await r.refused("shell", { command: "echo hi" }, why)
  await r.refused("read", { filePath: join(fx.worktree, "a.cs") }, why)
  await r.refused("write", { filePath: HANDOFF + ".bak", content: "x" }, why)
  await r.refused("write", { filePath: join(fx.worktree, ".lean-worker", "other.md"), content: "x" }, why)
  await r.refused("write", { filePath: fx.worktree + "/.lean-worker/x/../handoff.md", content: "x" }, why)
  await r.refused("write", { path: ".lean-worker/../.lean-worker/handoff.md", content: "x" }, why)
  await r.refused("write", { filePath: join(link("linkdir", fx.outside), "handoff.md"), content: "x" }, why)
  await r.refused("write", { filePath: link("h-other", join(fx.worktree, "a.cs")), content: "x" }, why)
  await r.refused("write", { filePath: HANDOFF, path: join(fx.worktree, "a.cs"), content: "x" }, why)
  await r.refused("write", { filePath: 7, content: "x" }, why)
  await r.refused("write", { content: "x" }, why)
  await r.refused("Write", { filePath: HANDOFF, content: "x" }, why)
  for (const tool of ["glob", "grep", "list", "task", "webfetch", "apply_patch", "todowrite"]) await r.refused(tool, { filePath: HANDOFF, pattern: "*", patchText: HANDOFF }, why)
  // execute.before awaits nothing: its answer settles at once.
  expect(await settled(r.call("read", { filePath: HANDOFF })), "execute.before did not settle at once")
  // Another session below its line is not blocked.
  await r.step(tok(10000), "s2")
  await r.check("s2")
  await r.allowed("shell", { command: "echo hi" }, "s2")
})

test("R2: at the line without a usable handoff every tool is refused and the steer names the key", async () => {
  const handoffs: Array<[string, any, string]> = [
    ["missing", undefined, "the session's metadata has no \"handoff\" key"],
    ["null", null, "the session's metadata has no \"handoff\" key"],
    ["empty", "", "is not a non-empty string"],
    ["number", 7, "is not a non-empty string"],
    ["relative", "notes/handoff.md", "is not an absolute path"],
    ["dotdot", fx.worktree + "/x/../handoff.md", "holds a \"..\" part"],
    ["control", HANDOFF + "\u0007", "holds a control character"],
  ]
  for (const [label, handoff, part] of handoffs) {
    const r = await make()
    r.orchestrator("s1", { handoff })
    if (handoff === undefined) delete r.sessions.get("s1").metadata.handoff
    await r.step(tok(82000))
    await r.check()
    eq(r.steers.length, 1, label + ": steers")
    const text = r.steers[0].text
    expect(text.includes(part) && text.includes("every tool is refused") && text.includes("\"handoff\""), label + ": steer " + text)
    eq(r.state().cause, "no-handoff", label + ": cause")
    await r.refused("read", { filePath: HANDOFF }, "has no usable handoff path")
    await r.refused("write", { filePath: typeof handoff === "string" ? handoff : HANDOFF, content: "x" }, "every tool is refused")
    await r.refused("shell", { command: "echo x" }, "every tool is refused")
  }
})

// ---- fail closed (C3, C5) ----

test("fail closed: an invalid line file (non-zero exit) blocks with one steer quoting it; fixed, the next check unblocks", async () => {
  const r = await make()
  r.orchestrator()
  r.runAnswer = () => ({ code: 2, stdout: JSON.stringify({ error: "context-line.json invalid: /cfg/context-line.json: schema must be the number 1" }) + "\n", stderr: "", error: null })
  await r.step(tok(10000))
  await r.check()
  eq(r.steers.length, 1, "steers")
  const text = r.steers[0].text
  expect(text.includes("context-line.json is invalid (C3): context-line.json invalid: /cfg/context-line.json: schema must be the number 1"), "steer " + text)
  expect(text.includes("every tool but reading and writing " + HANDOFF + " is refused"), "steer " + text)
  eq([r.state().cause, r.state().blockedSince], ["line-file", 1000], "cause and blockedSince")
  await r.refused("shell", { command: "echo x" }, "tools are blocked (line-file)")
  await r.allowed("write", { filePath: HANDOFF, content: "x" })
  r.clock = 2000
  await r.check()
  eq([r.runs.length, r.steers.length, r.state().blockedSince], [2, 1, 1000], "a failure is not cached; one steer per cause")
  r.runAnswer = (_f: string, args: string[]) => lineAnswer(args[2], 0.4)
  await r.check()
  eq([r.state().cause, r.state().blockedSince], [null, null], "unblocked after the fix")
  await r.allowed("shell", { command: "echo x" })
  expect(r.logs.some((l: string) => l.includes("unblocked (line-file is gone)")), "logs: " + r.logs.join(" | "))
  // A later break (the file changed, so its stamp did) blocks again, without a second steer (review m6).
  r.stamp = "stamp-2"
  r.runAnswer = () => ({ code: 2, stdout: "", stderr: "lean-worker: context-line.json invalid: models.x: line must be a number\n", error: null })
  await r.check()
  eq([r.state().cause, r.steers.length], ["line-file", 1], "cause and steers after a second break")
  await r.refused("shell", { command: "echo x" }, "models.x: line must be a number")
})

test("fail closed: a command that did not run, or answered no line in (0, 1], blocks as an invalid line file", async () => {
  const answers: Array<[string, any]> = [
    ["throws", () => { throw new Error("spawn EACCES") }],
    ["not run", () => ({ code: null, stdout: "", stderr: "", error: "ENOENT" })],
    ["line 0", (_f: string, a: string[]) => lineAnswer(a[2], 0)],
    ["line 1.5", (_f: string, a: string[]) => lineAnswer(a[2], 1.5)],
    ["no json", () => ({ code: 0, stdout: "line 0.4\n", stderr: "", error: null })],
  ]
  for (const [label, answer] of answers) {
    const r = await make()
    r.orchestrator()
    r.runAnswer = answer
    await r.step(tok(10000))
    await r.check()
    await r.check()
    eq([r.state().cause, r.steers.length], ["line-file", 1], label + ": cause and steers")
    await r.refused("shell", { command: "echo x" }, "(line-file)")
  }
})

test("fail closed: LEAN_WORKER_BIN or LEAN_WORKER_CONFIG_DIR missing or not absolute blocks (no-launcher), naming it", async () => {
  const envs: Array<[string, Record<string, string | undefined>, string]> = [
    ["no bin", { LEAN_WORKER_CONFIG_DIR: CONFIG }, "LEAN_WORKER_BIN is not set to an absolute path"],
    ["relative bin", { LEAN_WORKER_BIN: "LeanWorker", LEAN_WORKER_CONFIG_DIR: CONFIG }, "LEAN_WORKER_BIN is not set to an absolute path"],
    ["no config", { LEAN_WORKER_BIN: BIN }, "LEAN_WORKER_CONFIG_DIR is not set to an absolute path"],
    ["empty config", { LEAN_WORKER_BIN: BIN, LEAN_WORKER_CONFIG_DIR: "" }, "LEAN_WORKER_CONFIG_DIR is not set to an absolute path"],
  ]
  for (const [label, env, part] of envs) {
    const r = await make({ env })
    r.orchestrator()
    await r.step(tok(10000))
    await r.check()
    await r.check()
    eq([r.runs.length, r.state().cause, r.steers.length], [0, "no-launcher", 1], label + ": runs, cause, steers")
    expect(r.steers[0].text.includes(part), label + ": steer " + r.steers[0].text)
    await r.refused("shell", { command: "echo x" }, part)
  }
})

test("fail closed: an unknown limit (absent, 0, not listed, GET /api/model failing, no model) blocks (unknown-limit); fixed, unblocks", async () => {
  const variants: Array<[string, (r: any) => void, string]> = [
    ["context absent", (r) => { r.modelsAnswer = limits([["acme", "m", { input: 100000 }]]) }, "no context limit for acme/m (C5"],
    ["context 0", (r) => { r.modelsAnswer = limits([["acme", "m", { context: 0, input: 100000 }]]) }, "no context limit for acme/m (C5"],
    ["not listed", (r) => { r.modelsAnswer = limits([["acme", "other", { context: 200000 }]]) }, "no context limit for acme/m (C5"],
    ["no data", (r) => { r.modelsAnswer = { error: "x" } }, "no context limit for acme/m (C5"],
    ["failing", (r) => { r.modelsFail = "GET /api/model answered 500" }, "GET /api/model failed (GET /api/model answered 500)"],
    ["no model", (r) => { delete r.sessions.get("s1").model; r.checkModel = null }, "the model of this call is not known"],
    // #330: the unchecked name is not quoted (the "no name" check below holds every variant to it).
    ["option-like model", (r) => { r.checkModel = "-rf/x" }, "the model of this call is not known (its name is not a provider/model name), so its context limit is not known (C5)"],
  ]
  for (const [label, breakIt, part] of variants) {
    const r = await make()
    r.orchestrator()
    r.checkModel = MODEL
    breakIt(r)
    await r.step(tok(10000))
    await r.check("s1", r.checkModel)
    await r.check("s1", r.checkModel)
    eq([r.state().cause, r.steers.length], ["unknown-limit", 1], label + ": cause and steers")
    expect(r.steers[0].text.includes(part), label + ": steer " + r.steers[0].text)
    await r.refused("shell", { command: "echo x" }, "(unknown-limit)")
    expect(!r.runs.some((x: any) => String(x.args[2]).startsWith("-")), label + ": an option-like model reached the command")
    expect(!r.texts().includes("-rf/x"), label + ": the option-like model is named in " + r.texts())
  }
  // An unknown limit is asked again on the next check; once known, the session is unblocked and the limit cached.
  const r = await make()
  r.orchestrator()
  r.modelsAnswer = limits([])
  await r.step(tok(10000))
  await r.check()
  eq(r.state().cause, "unknown-limit", "cause")
  r.modelsAnswer = limits([["acme", "m", { context: 200000 }]])
  await r.check()
  await r.check()
  eq([r.state().cause, r.state().blockedSince, r.modelCalls.length], [null, null, 2], "cause, blockedSince, limit asks")
  await r.allowed("shell", { command: "echo x" })
})

test("fail closed: one steer per cause: an unknown limit, then an invalid line file, gives two steers", async () => {
  const r = await make()
  r.orchestrator()
  r.modelsFail = "down"
  await r.step(tok(10000))
  await r.check()
  eq([r.state().cause, r.steers.length], ["unknown-limit", 1], "cause and steers on the unknown limit")
  r.modelsFail = null
  r.stamp = "stamp-2"
  r.runAnswer = () => ({ code: 2, stdout: JSON.stringify({ error: "bad file" }), stderr: "", error: null })
  await r.check()
  await r.check()
  eq([r.state().cause, r.steers.length], ["line-file", 2], "cause and steers")
  expect(r.steers[0].text.includes("GET /api/model failed (down)") && r.steers[1].text.includes("bad file"), "steers " + JSON.stringify(r.steers.map((s: any) => s.text)))
})

test("fail closed: at the line a later invalid line file changes nothing: the line steer is the only one", async () => {
  const r = await make()
  r.orchestrator()
  await r.step(tok(82000))
  await r.check()
  r.stamp = "stamp-2"
  r.runAnswer = () => ({ code: 2, stdout: JSON.stringify({ error: "bad file" }), stderr: "", error: null })
  await r.check()
  eq([r.state().cause, r.steers.length], ["line", 1], "cause and steers")
})

// ---- concurrency ----

test("concurrency: two overlapping context hooks of one session send one steer", async () => {
  const r = await make()
  r.orchestrator()
  const slow = deferred<any>()
  r.runAnswer = () => slow.promise
  await r.step(tok(82000))
  const a = r.check()
  const b = r.check()
  await settle()
  slow.resolve(lineAnswer("acme/m", 0.4))
  await Promise.all([a, b])
  eq([r.runs.length, r.steers.length, r.delivered.length], [1, 1, 1], "runs, steers, delivered")
  // And with the steer itself slow: the second hook does not send another while the first is in flight.
  const q = await make()
  q.orchestrator()
  const answer = deferred<any>()
  q.synthetic = () => answer.promise
  await q.step(tok(82000))
  const c = q.check()
  await settle()
  const d = q.check()
  await settle()
  answer.resolve({ data: {} })
  await Promise.all([c, d])
  eq([q.steers.length, q.delivered.length, q.state().steered], [1, 1, true], "steers, delivered, steered")
})

test("concurrency: a failed steer is retried on the next check with the same id and text; never two delivered", async () => {
  const r = await make()
  r.orchestrator()
  let first = true
  r.synthetic = async () => { if (first) { first = false; throw new Error("the server answered 500") } return { data: {} } }
  await r.step(tok(82000))
  await r.check()
  eq([r.steers.length, r.delivered.length, r.state().steered], [1, 0, false], "after the failed steer")
  expect(r.logs.some((l: string) => l.includes("failed (the server answered 500); it is sent again, with the same id")), "logs: " + r.logs.join(" | "))
  await r.refused("shell", { command: "echo x" }, "context line")
  await r.step(tok(95000))
  await r.check()
  eq([r.steers.length, r.delivered.length, r.state().steered], [2, 1, true], "after the retry")
  eq([r.steers[1].id, r.steers[1].text], [r.steers[0].id, r.steers[0].text], "the retry's id and text")
  await r.check()
  eq([r.steers.length, r.delivered.length], [2, 1], "after a further check")
})

test("concurrency: a steer in flight within its wait: a later check sends no second one; its answer marks it steered", async () => {
  const r = await make()
  r.orchestrator()
  const answer = deferred<any>()
  r.synthetic = () => answer.promise
  await r.step(tok(82000))
  await r.check()
  eq([r.steers.length, r.delivered.length, r.state().steered], [1, 0, false], "after the wait")
  await r.check()
  eq(r.steers.length, 1, "steers while the first is in flight")
  answer.resolve({ data: {} })
  await settle()
  await r.check()
  eq([r.steers.length, r.delivered.length, r.state().steered], [1, 1, true], "after the answer")
})

test("concurrency: an older check never overwrites a newer one (a slow read of an old line file is dropped)", async () => {
  const r = await make()
  r.orchestrator()
  const old = deferred<any>()
  r.runAnswer = () => old.promise
  await r.step(tok(82000))
  const a = r.check()
  await settle()
  r.stamp = "stamp-2"
  r.runAnswer = (_f: string, args: string[]) => lineAnswer(args[2], 0.45)
  await r.check()
  eq([r.state().line, r.state().cause, r.steers.length], [0.45, null, 0], "the newer check's result")
  old.resolve(lineAnswer("acme/m", 0.38))
  await a
  eq([r.state().line, r.state().cause, r.steers.length], [0.45, null, 0], "after the older check ended")
})

test("concurrency: the event subscriber never throws, skips what it cannot read, and never waits on a session lookup", async () => {
  const r = await make()
  r.orchestrator()
  const bad = { get type(): string { throw new Error("a getter that throws") } }
  for (const e of [null, undefined, "x", 7, {}, bad, { type: STEP }, { type: STEP, data: null }, { type: STEP, data: { sessionID: 5, tokens: tok(82000) } },
    { type: STEP, data: { sessionID: "", tokens: tok(82000) } }, { type: STEP, data: { sessionID: "s1", tokens: [1, 2] } }]) r.events.push(e)
  await settle()
  expect(r.logs.some((l: string) => l.includes("could not be recorded (a getter that throws)")), "logs: " + r.logs.join(" | "))
  // A session whose lookup never answers does not hold up the next event. The cached tokens (82000) differ from the
  // message's (10000) only to show the event was recorded: a cache naming the newest message is what counts.
  r.hangGet.add("s9")
  await r.event("msg_s9", tok(90000), "s9")
  r.message(assistant("msg_s1", tok(10000)))
  await r.event("msg_s1", tok(82000))
  await r.check()
  eq([r.state().fill, r.steers.length], [0.41, 1], "s1 was recorded behind a hanging lookup")
  // The step event's payload may sit in properties too.
  const q = await make()
  q.orchestrator()
  q.message(assistant("msg_q1", tok(10000)))
  q.events.push({ type: STEP, properties: { sessionID: "s1", assistantMessageID: "msg_q1", tokens: tok(82000) } })
  await settle()
  await q.check()
  eq(q.state().fill, 0.41, "fill from properties")
})

test("concurrency: a slow message read of an older check is dropped when a newer check already wrote its result", async () => {
  const r = await make()
  r.orchestrator()
  const old = deferred<any>()
  r.readMessages = () => old.promise
  const a = r.check()
  await settle()
  r.readMessages = null
  r.message(assistant("msg_a1", tok(82000)))
  r.message(assistant("msg_a2", tok(10000)))
  await r.check()
  eq([r.state().fill, r.state().cause, r.steers.length], [0.05, null, 0], "the newer check's result")
  old.resolve([assistant("msg_a1", tok(82000))])
  await a
  eq([r.state().fill, r.state().cause, r.steers.length], [0.05, null, 0], "after the older check ended")
})

test("concurrency: a stream that fails or ends is subscribed again after 1 s, doubling", async () => {
  mock.timers.enable({ apis: ["setTimeout"] })
  try {
    const r = await make({ stream: () => (async function* () { throw new Error("the stream broke") })() })
    await settle()
    eq(r.subscribes, 1, "subscribes at once")
    expect(r.logs.some((l: string) => l.includes("the event stream failed (the stream broke); subscribing again in 1 s")), "logs: " + r.logs.join(" | "))
    mock.timers.tick(999)
    await settle()
    eq(r.subscribes, 1, "subscribes before 1 s")
    mock.timers.tick(1)
    await settle()
    eq(r.subscribes, 2, "subscribes after 1 s")
    r.orchestrator()
    r.message(assistant("msg_n1", tok(10000)))
    await r.event("msg_n1", tok(82000))
    await r.check()
    eq(r.state().fill, 0.41, "a step cached from the new stream")
  } finally {
    mock.timers.reset()
  }
})

// ---- the bound ----

test("bound: at most 1000 session states; the oldest unblocked is dropped first and a blocked one is kept", async () => {
  const r = await make()
  r.orchestrator("s0")
  await r.step(tok(82000), "s0")
  await r.check("s0")
  eq(r.state("s0").cause, "line", "s0 blocked")
  for (let i = 0; i < 1000; i++) {
    r.orchestrator("x" + i)
    r.events.push({ type: STEP, data: { sessionID: "x" + i, assistantMessageID: "msg_x" + i, tokens: tok(1000) } })
  }
  await settle(30000)
  eq(r.state("s0")?.cause, "line", "the blocked session's state")
  eq(r.state("x0"), null, "the oldest unblocked state")
  expect(r.state("x1") !== null && r.state("x999") !== null, "a newer state was dropped")
  eq(r.logs.filter((l: string) => l.includes("its state is dropped (more than 1000 sessions recorded)")).length, 1, "drop log lines")
  await r.refused("shell", { command: "echo x" }, "context line", "s0")
})

// ---- the password ----

test("password: no password in any log, steer, refusal, error or the command's env through every cause", async () => {
  const r = await make()
  r.orchestrator()
  const refusals: string[] = []
  r.modelsFail = "down"
  r.runAnswer = () => ({ code: 2, stdout: JSON.stringify({ error: "bad" }), stderr: "", error: null })
  await r.step(tok(10000))
  await r.check()
  refusals.push(await r.refused("shell", { command: "echo x" }, "(line-file)"))
  r.runAnswer = (_f: string, a: string[]) => lineAnswer(a[2], 0.4)
  await r.check()
  refusals.push(await r.refused("shell", { command: "echo x" }, "(unknown-limit)"))
  r.modelsFail = null
  await r.step(tok(82000))
  await r.check()
  refusals.push(await r.refused("shell", { command: "echo x" }, "context line"))
  eq(r.steers.length, 3, "steers")
  const all = r.texts() + JSON.stringify(refusals) + JSON.stringify(r.runs) + JSON.stringify(r.state())
  expect(!all.includes(SECRET), "the password appears in: " + all)
})

// ---- the P3-12 review: M2, the steer's fixed id and the tool call after a reload ----

test("review M2: the steer id is msg_lw + 24 hex of SHA-256(sessionID \\0 key), the key the cause; two instances send the same id", async () => {
  const r = await make()
  r.orchestrator()
  await r.step(tok(82000))
  await r.check()
  eq(r.steers.map((s: any) => s.id), [steerIdOf("s1", "line")], "the line steer's id")
  // A second instance (a reload) over the same session and messages, which do not list the steer: the same id.
  const q = await make({ share: r })
  await q.check()
  eq(q.steers.map((s: any) => s.id), [steerIdOf("s1", "line")], "the second instance's steer id")
  // A fail-closed cause: its own key, per session.
  const p = await make()
  p.orchestrator()
  p.orchestrator("s2")
  p.modelsFail = "down"
  await p.step(tok(10000))
  await p.step(tok(10000), "s2")
  await p.check()
  await p.check("s2")
  eq(p.steers.map((s: any) => s.id), [steerIdOf("s1", "unknown-limit"), steerIdOf("s2", "unknown-limit")], "the unknown-limit steers' ids")
})

test("review M2: a steer whose id is already among the session's messages is not sent and counts as sent", async () => {
  const r = await make()
  r.orchestrator()
  // R9 (a): the steer's id is salted with the life's oldest row, so the listing opens with another row (the user's).
  r.message(user("msg_u_first"))
  r.message({ id: steerIdOf("s1", "line"), type: "user", text: PREFIX + "an earlier instance's steer" })
  await r.step(tok(82000))
  await r.check()
  eq([r.steers.length, r.state().steered, r.state().cause], [0, true, "line"], "steers, steered and cause")
  expect(r.logs.some((l: string) => l.includes("steer " + steerIdOf("s1", "line") + " (line) is already in the session's messages")), "logs: " + r.logs.join(" | "))
  await r.refused("shell", { command: "echo x" }, "context line")
  await r.check()
  eq(r.steers.length, 0, "steers after a further check")
  // A fail-closed cause's steer listed: not sent either; another cause's is.
  const q = await make()
  q.orchestrator()
  q.message(user("msg_u_first"))
  q.message({ id: steerIdOf("s1", "unknown-limit"), type: "user", text: "x" })
  q.modelsFail = "down"
  await q.step(tok(10000))
  await q.check()
  eq([q.steers.length, q.state().cause], [0, "unknown-limit"], "steers and cause with the unknown-limit steer listed")
  q.modelsFail = null
  q.stamp = "stamp-2"
  q.runAnswer = () => ({ code: 2, stdout: JSON.stringify({ error: "bad file" }), stderr: "", error: null })
  await q.check()
  eq(q.steers.map((s: any) => s.id), [steerIdOf("s1", "line-file")], "the line-file steer, not listed, is sent")
})

test("review M2: a second instance over the same messages past the line sends no second steer; the first sends none either", async () => {
  const r = await make()
  r.orchestrator()
  await r.step(tok(82000))
  await r.check()
  eq(r.steers.length, 1, "the first instance's steers")
  // The server lists the delivered steer (HX-R2-steer-visible measures that it does).
  r.message({ id: r.steers[0].id, type: "user", text: r.steers[0].text })
  const q = await make({ share: r })
  await q.check()
  await q.check()
  eq([q.steers.length, q.state().cause, q.state().steered], [0, "line", true], "the second instance's steers, cause and steered")
  await q.refused("shell", { command: "echo x" }, "context line")
  await r.check()
  eq(r.steers.length, 1, "the first instance's steers after another check")
})

test("review M2: after a reload a tool call of a session past its line is refused before any context hook; workers and plain sessions pass", async () => {
  const r = await make()
  r.orchestrator()
  await r.step(tok(82000))
  // No check of the old instance needed: a fresh one (the reload) gets a tool call first.
  const q = await make({ share: r })
  await q.refused("shell", { command: "echo x" }, "context line")
  eq([q.reads, q.state().cause], [["s1"], "line"], "message reads and cause after the tool call's check")
  await q.allowed("write", { filePath: HANDOFF, content: "x" })
  eq(q.reads.length, 1, "message reads after a second tool call (the state is checked: no second wait)")
  // P3-13 (#282): a probe never steers; the next context hook sends the line steer, once.
  eq(q.steers.length, 0, "the probe's steers")
  await q.check()
  await q.check()
  eq(q.steers.map((s: any) => s.id), [steerIdOf("s1", "line")], "the context hook after the probe steers once")
  // A worker and a plain root session (no metadata) pass, and are not kept as orchestrators.
  q.sessions.set("w1", { id: "w1", location: { directory: fx.worktree }, metadata: { track: "repo", role: "worker", runDir: "/x/run", handoff: HANDOFF }, model: MODEL })
  q.sessions.set("n1", { id: "n1", location: { directory: fx.worktree }, model: MODEL })
  // Their steps in the message lists only (no step event): the "scope:" cases cover a step event of such a session.
  q.message(assistant("msg_w1", tok(190000), { sessionID: "w1" }), "w1")
  q.message(assistant("msg_n1", tok(190000), { sessionID: "n1" }), "n1")
  await q.allowed("shell", { command: "echo x" }, "w1")
  await q.allowed("shell", { command: "echo x" }, "n1")
  eq([q.state("w1"), q.state("n1")], [null, null], "the worker's and the plain session's states")
  // A session whose read never answers passes after probeTimeoutMs.
  const p = await make({ share: r, probeTimeoutMs: 50 })
  p.hangGet.add("h1")
  const started = Date.now()
  await p.allowed("shell", { command: "echo x" }, "h1")
  expect(Date.now() - started < 1500, "the hung probe took " + String(Date.now() - started) + " ms")
  // An orchestrator whose check fails (its message read never answers) is refused.
  const o = await make({ share: r, probeTimeoutMs: 50 })
  o.readMessages = () => new Promise<any>(() => undefined)
  await o.refused("shell", { command: "echo x" }, "this orchestrator session could not be checked against its context line (its check took longer than 0.05 s)")
})

// ---- the P3-12 review: M3, a failed session read ----

// The failed session reads: a wrong id, no metadata, {error}, a throw (r.getThrows).
const badReads: Array<[string, (r: any) => void]> = [
  ["wrong id", (r) => { r.getAnswer = (id: string) => ({ data: { ...r.sessions.get(id), id: "ses_other" } }) }],
  ["no metadata", (r) => { r.getAnswer = (id: string) => { const s = { ...r.sessions.get(id) }; delete s.metadata; return { data: s } } }],
  ["{error}", (r) => { r.getAnswer = () => ({ error: { name: "NotFound", data: { message: "no such session" } } }) }],
  ["a throw", (r) => { r.getThrows = true }],
]
const fixRead = (r: any): void => { r.getAnswer = null; r.getThrows = false }

test("review M3: a failed session read of a known orchestrator blocks it (session-read) with one steer; a good read lifts it", async () => {
  for (const [label, breakIt] of badReads) {
    const r = await make()
    r.orchestrator()
    await r.step(tok(10000))
    await r.check()
    eq([r.state().fill, r.state().cause], [0.05, null], label + ": fill and cause before")
    breakIt(r)
    r.clock = 3000
    await r.check()
    await r.check()
    eq([r.state().cause, r.state().blockedSince, r.steers.length], ["session-read", 3000, 1], label + ": cause, blockedSince and steers")
    eq(r.steers[0].id, steerIdOf("s1", "session-read"), label + ": the steer's id")
    expect(r.steers[0].text.includes("this session cannot be read through the server") && r.steers[0].text.includes("cannot be checked against its line"), label + ": steer " + r.steers[0].text)
    await r.refused("shell", { command: "echo x" }, "tools are blocked (session-read)")
    await r.allowed("write", { filePath: HANDOFF, content: "x" })
    fixRead(r)
    await r.check()
    eq([r.state().cause, r.state().blockedSince, r.steers.length], [null, null, 1], label + ": cause, blockedSince and steers after a good read")
    await r.allowed("shell", { command: "echo x" })
  }
  // At the line a failed read changes nothing: the line steer is the only one.
  const q = await make()
  q.orchestrator()
  await q.step(tok(82000))
  await q.check()
  q.getThrows = true
  await q.check()
  eq([q.state().cause, q.steers.length], ["line", 1], "cause and steers at the line")
})

test("review M3: a failed session read of an unknown session leaves it untouched and never caches it as \"other\"", async () => {
  // #284 n5: "no metadata" for a session not known is a good read (cached as "other"), covered by "#284:".
  for (const [label, breakIt] of [...badReads.filter(([l]) => l !== "no metadata"), ["a hang", (r: any) => { r.hangGet.add("s1") }] as [string, (r: any) => void]]) {
    const r = await make({ probeTimeoutMs: 50 })
    r.orchestrator()
    // The step in the message list only (no step event): the "scope:" cases cover a step event of an unreadable session.
    r.message(assistant("msg_a1", tok(82000)))
    breakIt(r)
    if (label !== "a hang") {
      await r.check()
      eq([r.state(), r.steers.length, r.reads.length, r.runs.length], [null, 0, 0, 0], label + ": state, steers, message reads and runs")
      expect(r.logs.some((l: string) => l.includes("session s1: its metadata cannot be read, so it is not checked")), label + ": logs " + r.logs.join(" | "))
    }
    await r.allowed("shell", { command: "echo x" })
    eq([r.state(), r.steers.length], [null, 0], label + ": state and steers after a tool call")
    // The read answers again: the session is an orchestrator past its line (it was not kept as "other").
    fixRead(r)
    r.hangGet.delete("s1")
    await r.check()
    eq([r.state().cause, r.steers.length], ["line", 1], label + ": cause and steers once the read answers")
  }
})

// ---- the P3-12 review: the minor fixes ----

test("review minor: m1: a read with no finished step after a step blocks (step-read); on a first call only a step-read block is lifted", async () => {
  const r = await make()
  r.orchestrator()
  await r.step(tok(10000))
  await r.check()
  // The oldest row stays (a changed one would be R9's collapse): the step's message listed unfinished, no finished one.
  r.readMessages = async () => [{ id: firstRowOf("s1"), type: "assistant" }]
  await r.check()
  eq([r.state().cause, r.steers.length], ["step-read", 1], "cause and steers on a no-step read after a step")
  expect(r.steers[0].text.includes("its message read found no finished step, but this session had one (msg_step"), "steer " + r.steers[0].text)
  await r.refused("shell", { command: "echo x" }, "(step-read)")
  r.readMessages = null
  await r.check()
  eq([r.state().cause, r.state().fill], [null, 0.05], "cause and fill once the step is read again")
  // A first call (no step read yet) blocked by a line file: a no-step read does not lift that block.
  const q = await make()
  q.orchestrator()
  q.readMessages = async () => { throw new Error("down") }
  q.runAnswer = () => ({ code: 2, stdout: JSON.stringify({ error: "bad file" }), stderr: "", error: null })
  await q.check()
  eq(q.state().cause, "line-file", "cause with a failed read and a broken line file")
  q.readMessages = async () => [user("msg_u1")]
  await q.check()
  eq(q.state().cause, "line-file", "cause after a no-step read on a first call")
  await q.refused("shell", { command: "echo x" }, "(line-file)")
  // A step-read block alone is lifted by it.
  const p = await make()
  p.orchestrator()
  p.readMessages = async () => { throw new Error("down") }
  await p.check()
  eq(p.state().cause, "step-read", "cause on a failed first read")
  p.readMessages = async () => [user("msg_u1")]
  await p.check()
  eq(p.state().cause, null, "cause after a no-step read on a first call")
})

test("review minor: m3: the check does not wait for its steer call", async () => {
  const r = await make()
  r.orchestrator()
  r.synthetic = () => new Promise<any>(() => undefined)
  await r.step(tok(82000))
  expect(await settled(r.rawCheck()), "the check waited for its steer call")
  eq([r.steers.length, r.delivered.length, r.state().cause], [1, 0, "line"], "steers, delivered and cause")
  await r.refused("shell", { command: "echo x" }, "context line")
})

test("review minor: m5: a steer call unanswered after steerWaitMs is cleared and sent again with the same id and text", async () => {
  const r = await make({ steerWaitMs: 30 })
  r.orchestrator()
  r.synthetic = () => new Promise<any>(() => undefined)
  await r.step(tok(82000))
  await r.check()
  await r.check()
  eq(r.steers.length, 1, "steers within the wait")
  await sleep(80)
  expect(r.logs.some((l: string) => l.includes("(line) has not answered in 0.03 s; it counts as unanswered")), "logs: " + r.logs.join(" | "))
  r.synthetic = null
  await r.check()
  eq([r.steers.length, r.delivered.length, r.state().steered], [2, 1, true], "steers, delivered and steered after the resend")
  eq([r.steers[1].id, r.steers[1].text], [r.steers[0].id, r.steers[0].text], "the resend's id and text")
  await r.check()
  eq(r.steers.length, 2, "steers after a further check")
})

test("review minor: m6: one steer per cause and session across episodes; another cause gets its own", async () => {
  const r = await make()
  r.orchestrator()
  await r.step(tok(10000))
  const broken = () => ({ code: 2, stdout: JSON.stringify({ error: "bad file" }), stderr: "", error: null })
  const fixed = (_f: string, args: string[]) => lineAnswer(args[2], 0.4)
  for (let episode = 0; episode < 3; episode++) {
    r.stamp = "stamp-b" + String(episode)
    r.runAnswer = broken
    await r.check()
    eq(r.state().cause, "line-file", "cause in episode " + String(episode))
    await r.refused("shell", { command: "echo x" }, "(line-file)")
    r.stamp = "stamp-f" + String(episode)
    r.runAnswer = fixed
    await r.check()
    eq(r.state().cause, null, "cause after the fix of episode " + String(episode))
  }
  eq(r.steers.map((s: any) => s.id), [steerIdOf("s1", "line-file")], "steers after three episodes")
  expect(r.logs.some((l: string) => l.includes("tools blocked (line-file, episode 2)")), "logs: " + r.logs.join(" | "))
  // Another cause: a model whose limit is not listed (acme/m's limit is cached for the plugin's life).
  await r.check("s1", { providerID: "acme", id: "zz" })
  eq(r.state().cause, "unknown-limit", "cause with an unlisted model")
  eq(r.steers.map((s: any) => s.id), [steerIdOf("s1", "line-file"), steerIdOf("s1", "unknown-limit")], "steers after another cause")
})

test("review minor: m9: the seams are taken only from a ctx without `location`, only under the exported unregistered SEAMS", async () => {
  expect(typeof pluginModule.SEAMS === "symbol" && Symbol.keyFor(pluginModule.SEAMS) === undefined, "SEAMS is not an unregistered exported symbol: " + String(pluginModule.SEAMS))
  const r = await make()
  expect(r.api !== null, "the seams under SEAMS on a ctx without location were not used")
  const q = await make({ ctxLocation: { directory: fx.worktree } })
  eq(q.api, null, "the ready seam on a ctx with location")
  eq([...q.hooks.keys()].sort(), ["session:compaction", "session:context", "tool:execute.after", "tool:execute.before"], "hooks on a ctx with location")
  const p = await make({ seamsKey: REGISTERED })
  eq(p.api, null, "the ready seam under Symbol.for")
})

test("review minor: m10: a handoff of 4097 characters is unusable; of 4096 it is used", async () => {
  const long = "/" + "a".repeat(4096)
  const r = await make()
  r.orchestrator("s1", { handoff: long })
  await r.step(tok(82000))
  await r.check()
  eq(r.state().cause, "no-handoff", "cause with 4097 characters")
  expect(r.steers[0].text.includes("the session's metadata \"handoff\" is longer than 4096 characters"), "steer " + r.steers[0].text.slice(0, 400))
  await r.refused("write", { filePath: long, content: "x" }, "every tool is refused")
  const q = await make()
  q.orchestrator("s1", { handoff: long.slice(0, 4096) })
  await q.step(tok(82000))
  await q.check()
  eq(q.state().cause, "line", "cause with 4096 characters")
})

// ---- P3-13: R3 (the trigger, the succession), R4, idempotence, resumption, #279, #282, #283, R5 ----
// Every case uses its own session id and run: the drive chains live on globalThis, shared by every instance of the run.

// R9's declaration gate (slice 6): a spawn needs a first-level `Succession: continue` line in the handoff.
const CONTINUE_TEXT = "# handoff\nSuccession: continue\nnext: go on\n"
type LineOpts = Opts & { id?: string; deliver?: boolean; handoff?: string | null; meta?: any; top?: any }

// An orchestrator `id` (run `id` unless meta says otherwise) past its line (41 %) and blocked, the fake server serving
// the sessions, its line steer listed once delivered (unless deliver is false), the handoff file holding `handoff`
// (default a short text; null: absent).
const atLine = async (o: LineOpts = {}): Promise<any> => {
  const id = o.id ?? "s1"
  const r = await make(o)
  r.serveSessions()
  r.deliver = o.deliver ?? true
  r.orchestrator(id, { run: id, ...(o.meta ?? {}) }, o.top ?? {})
  rmSync(HANDOFF, { force: true, recursive: true })
  if (o.handoff !== null) writeFileSync(HANDOFF, o.handoff ?? CONTINUE_TEXT)
  await r.step(tok(82000), id)
  await r.check(id)
  expect(r.state(id)?.cause === "line", "not at its line: " + JSON.stringify(r.state(id)))
  return r
}

// Another instance over the same sessions and messages (a plugin reload), serving them and listing delivered steers.
const fresh = async (r: any, o: Opts = {}): Promise<any> => {
  const q = await make({ ...o, share: r })
  q.serveSessions()
  q.deliver = true
  return q
}

// In the message read only: a completed write (or `tool`) of `input` by an assistant message, then the turn's end (an
// idle message), as /message lists them. `times` (#289, M2; m1): `completed` the tool part's own time.completed (2.4.2's
// Session.Message.Assistant.Tool `time: {created, ran?, completed?}`, its created then `created` or else `completed`),
// the only write time R5 reads; `created` alone a part time with created and no completed; `end` a state.time
// {start, end} and `message` the message's time.created, both shapes no evidence since m1.
type WriteTimes = { completed?: number; created?: number; end?: number; message?: number }
const wroteAndEnded = (r: any, id: string, input: any = { filePath: HANDOFF, content: "x" }, tool = "write", status = "completed", ended = true, times: WriteTimes = {}): void => {
  const state: any = { status, input }
  if (times.end !== undefined) state.time = { start: times.end, end: times.end }
  const part: any = { type: "tool", name: tool, state }
  if (times.completed !== undefined) part.time = { created: times.created ?? times.completed, completed: times.completed }
  else if (times.created !== undefined) part.time = { created: times.created }
  const m: any = { id: "msg_wr" + String(++messageNumber).padStart(6, "0"), type: "assistant", sessionID: id, content: [part] }
  if (times.message !== undefined) m.time = { created: times.message }
  r.message(m, id)
  if (ended) r.message({ id: "msg_idle" + String(++messageNumber).padStart(6, "0"), type: "idle", outcome: "succeeded" }, id)
}

// A file's real mtime in ms (#289, M2: R5 compares the evidence's write time with it, 2 s margin).
const mtimeOf = (p: string): number => statSync(p).mtimeMs
// The later of a file's real mtime and ctime in ms (m2: R5 compares the evidence's write time with that).
const changedOf = (p: string): number => { const s = statSync(p); return Math.max(s.mtimeMs, s.ctimeMs) }

// The successor's first finished step in its message list.
const successorStep = (r: any, next: string, extra: any = {}): void => {
  r.message(assistant("msg_sc" + String(++messageNumber).padStart(6, "0"), tok(5000), { sessionID: next, ...extra }), next)
}

const metaOf = (r: any, id: string): any => r.sessions.get(id)?.metadata
const promptsTo = (r: any, next: string): any[] => r.steers.filter((s: any) => s.sessionID === next)
const archives = (...rs: any[]): any[] => rs.flatMap((x: any) => x.sent("PATCH").filter((s: any) => s.body?.archived === true))
const posts = (...rs: any[]): any[] => rs.flatMap((x: any) => x.sent("POST", "/api/session"))

test("R3 trigger: a completed write of exactly the handoff in execute.after, then the execution's end event, starts the succession; neither alone, nor the end before the write", async () => {
  const handoffReads: Array<[string, number]> = []
  const r = await atLine({ id: "r3t1", readHandoff: (p: string, max: number) => { handoffReads.push([p, max]); return CONTINUE_TEXT } })
  await r.after("r3t1")
  await r.drive("r3t1")
  eq(posts(r).length, 0, "creates after the write alone")
  await r.end("r3t1")
  await r.drive("r3t1")
  eq(posts(r).length, 1, "creates after the write and the end")
  expect(handoffReads.length > 0 && handoffReads.every(([p, max]) => p === HANDOFF && max === 65536), "the handoff read back: " + JSON.stringify(handoffReads))
  // The end event before the write: the turn did not end after it.
  const q = await atLine({ id: "r3t1b" })
  await q.end("r3t1b")
  await q.after("r3t1b", { filePath: HANDOFF, oldString: "a", newString: "b" }, "edit")
  await q.drive("r3t1b")
  eq(posts(q).length, 0, "creates with the end before the write")
  await q.end("r3t1b", "session.execution.interrupted")
  await q.drive("r3t1b")
  eq(posts(q).length, 1, "creates after an edit and a later (interrupted) end")
  // The end alone.
  const p = await atLine({ id: "r3t1c" })
  await p.end("r3t1c")
  await p.drive("r3t1c")
  eq(posts(p).length, 0, "creates after the end alone")
})

test("R3 trigger: another path, a failed or errored write, a read, a write without a status, or a write before the line never counts", async () => {
  const r = await atLine({ id: "r3t2" })
  await r.after("r3t2", { filePath: HANDOFF + ".bak", content: "x" })
  await r.after("r3t2", { filePath: fx.worktree + "/.lean-worker/x/../handoff.md", content: "x" })
  for (const status of ["error", "failed", "denied", { status: "error" }, ""]) await r.after("r3t2", { filePath: HANDOFF, content: "x" }, "write", status)
  await r.after("r3t2", { filePath: HANDOFF, content: "x" }, "write", "completed", { error: "permission denied" })
  await r.after("r3t2", { filePath: HANDOFF }, "read")
  await r.after("r3t2", { filePath: HANDOFF, content: "x" }, "shell")
  await r.end("r3t2")
  await r.drive("r3t2")
  eq(posts(r).length, 0, "creates")
  // In the read: a failed write part, a write of another path, then a turn's end.
  wroteAndEnded(r, "r3t2", { filePath: HANDOFF }, "write", "error")
  wroteAndEnded(r, "r3t2", { filePath: HANDOFF + ".bak" })
  await r.drive("r3t2")
  eq(posts(r).length, 0, "creates from the read")
  // Before the line: an execute.after below the line is ignored, and a write part before the crossing step is not after it.
  const q = await make()
  q.serveSessions()
  q.deliver = true
  q.orchestrator("r3t2b", { run: "r3t2b" })
  writeFileSync(HANDOFF, "text\n")
  await q.step(tok(10000), "r3t2b")
  await q.check("r3t2b")
  await q.after("r3t2b")
  wroteAndEnded(q, "r3t2b")
  await q.step(tok(82000), "r3t2b")
  await q.check("r3t2b")
  q.message({ id: "msg_idle_late", type: "idle", outcome: "succeeded" }, "r3t2b")
  await q.end("r3t2b")
  await q.drive("r3t2b")
  eq([q.state("r3t2b").cause, posts(q).length], ["line", 0], "cause and creates with the write before the line")
})

test("R3 trigger: rebuilt from the message read (a completed write or edit part after the crossing step, an idle message after it): a reloaded instance with no hook marks starts the succession", async () => {
  for (const tool of ["write", "edit"]) {
    const id = "r3t3" + tool
    const r = await atLine({ id })
    wroteAndEnded(r, id, { filePath: ".lean-worker/handoff.md", content: "x" }, tool)
    const q = await fresh(r)
    await q.check(id)
    eq([q.state(id).cause, q.steers.length], ["line", 0], tool + ": the reloaded instance's cause and steers (the line steer is listed)")
    await q.drive(id)
    eq(posts(r, q).length, 1, tool + ": creates by the reloaded instance")
    // Without the idle message after the write the turn has not ended.
    const p = await atLine({ id: id + "x" })
    wroteAndEnded(p, id + "x", { filePath: HANDOFF, content: "x" }, tool, "completed", false)
    const s = await fresh(p)
    await s.check(id + "x")
    await s.drive(id + "x")
    eq(posts(p, s).length, 0, tool + ": creates without the turn's end")
  }
})

test("R3 trigger: a missing, empty, white-space-only or non-file handoff does not start it; written with text, the next drive does", async () => {
  const r = await atLine({ id: "r3t4", handoff: "" })
  await r.after("r3t4")
  await r.end("r3t4")
  await r.drive("r3t4")
  eq(posts(r).length, 0, "creates with an empty handoff")
  expect(r.logs.some((l: string) => l.includes("the declaration gate stands the spawn down (the handoff reads back empty)")), "logs: " + r.logs.join(" | "))
  writeFileSync(HANDOFF, "  \n\t\n")
  await r.drive("r3t4")
  rmSync(HANDOFF, { force: true })
  await r.drive("r3t4")
  mkdirSync(HANDOFF, { recursive: true })
  await r.drive("r3t4")
  rmSync(HANDOFF, { force: true, recursive: true })
  symlinkSync(join(fx.worktree, "a.cs"), HANDOFF)
  await r.drive("r3t4")
  rmSync(HANDOFF, { force: true })
  eq([posts(r).length, r.state("r3t4").cause], [0, "line"], "creates and cause with white space, no file, a folder, a link")
  writeFileSync(HANDOFF, CONTINUE_TEXT)
  await r.drive("r3t4")
  eq(posts(r).length, 1, "creates once the handoff holds text")
})

test("R3 succession: the successor's id, metadata (generation + 1, predecessor, the inherited keys), location and confirming GET; the prompt with the fixed succession id; no archive before its first finished step in the read", async () => {
  const r = await atLine({ id: "r3s1", meta: { run: "run-s1", generation: 3, owner: "repo/main", note: "not inherited" } })
  await r.after("r3s1")
  await r.end("r3s1")
  await r.drive("r3s1")
  const next = successorIdOf("repo", "run-s1", 4)
  eq(posts(r), [{ method: "POST", path: "/api/session", body: {
    id: next,
    metadata: { track: "repo", role: "orchestrator", run: "run-s1", owner: "repo/main", generation: 4, handoff: HANDOFF, predecessor: "r3s1" },
    location: { directory: fx.worktree },
    // The predecessor session's model (its steps name none), as Model.Ref; no agent named anywhere: left out.
    model: { id: "m", providerID: "acme" },
  } }], "the create")
  const path = "/api/session/" + next
  eq(r.paths.filter((p: string) => p === path).length >= 2, true, "a GET of the successor before and after the create: " + JSON.stringify(r.paths))
  const prompts = promptsTo(r, next)
  eq(prompts.map((s: any) => [s.id, s.delivery]), [[steerIdOf(next, "succession"), "steer"]], "the prompt")
  expect(prompts[0].text.startsWith(PREFIX) && prompts[0].text.includes("Read " + HANDOFF + " first") && prompts[0].text.includes("r3s1") && prompts[0].text.includes("generation 4"), "prompt " + prompts[0].text)
  eq([archives(r).length, r.state("r3s1").cause, r.state("r3s1").done], [0, "line", false], "archives, cause and done before the successor's step")
  // The successor's step.ended event alone (no message in its read) is not its first finished step.
  await r.event("msg_ev_only", tok(5000), next)
  await r.drive("r3s1")
  eq(archives(r).length, 0, "archives after the step event alone")
  // An unfinished assistant message neither.
  r.message({ id: "msg_unfinished", type: "assistant", sessionID: next, tokens: tok(100) }, next)
  await r.drive("r3s1")
  eq(archives(r).length, 0, "archives after an unfinished message")
  successorStep(r, next)
  await r.drive("r3s1")
  eq(archives(r).map((s: any) => [s.path, s.body]), [["/api/session/r3s1", { archived: true }]], "the archive")
  expect(typeof r.sessions.get("r3s1").time?.archived === "number", "the predecessor is not archived on the server")
  eq(r.state("r3s1").done, true, "done")
  const sent = r.sends.length
  await r.drive("r3s1")
  await r.end("r3s1")
  eq([r.sends.length, posts(r).length, promptsTo(r, next).length], [sent, 1, 1], "sends, creates and prompts after done")
})

test("R3 succession: the prompt is resent with the same id until the successor's read lists it, at most once a minute; a failed prompt is tried on the next drive", async () => {
  const r = await atLine({ id: "r3s2" })
  r.deliver = false
  await r.after("r3s2")
  await r.end("r3s2")
  await r.drive("r3s2")
  const next = successorIdOf("repo", "r3s2", 2)
  eq(promptsTo(r, next).length, 1, "prompts after the create")
  await r.drive("r3s2")
  eq(promptsTo(r, next).length, 1, "prompts within the minute")
  r.clock += 60000
  await r.drive("r3s2")
  const prompts = promptsTo(r, next)
  eq([prompts.length, prompts[1].id, prompts[1].text], [2, prompts[0].id, prompts[0].text], "the resend")
  r.message({ id: prompts[0].id, type: "user", text: prompts[0].text }, next)
  r.clock += 60000
  await r.drive("r3s2")
  eq(promptsTo(r, next).length, 2, "prompts once listed")
  // A prompt whose call fails is tried again on the next drive, with the same id.
  const q = await atLine({ id: "r3s2b" })
  q.synthetic = async (m: any) => { if (m.sessionID !== "r3s2b") throw new Error("busy"); return {} }
  await q.after("r3s2b")
  await q.end("r3s2b")
  await q.drive("r3s2b")
  const next2 = successorIdOf("repo", "r3s2b", 2)
  const failed = promptsTo(q, next2).length
  expect(failed >= 1 && q.delivered.every((m: any) => m.sessionID !== next2), "the failed prompts: " + JSON.stringify(q.steers))
  q.synthetic = null
  await q.drive("r3s2b")
  // Each failed prompt is tried again on the next drive (no minute's wait), always with the same id.
  const retried = promptsTo(q, next2)
  eq([retried.length, q.delivered.filter((m: any) => m.sessionID === next2).length], [failed + 1, 1], "prompts and delivered after the retry")
  expect(retried.every((s: any) => s.id === steerIdOf(next2, "succession")), "the prompt ids: " + JSON.stringify(retried.map((s: any) => s.id)))
})

test("R3 succession: an archive the read does not confirm is not done, and the next drive archives again", async () => {
  const r = await atLine({ id: "r3s3" })
  await r.after("r3s3")
  await r.end("r3s3")
  await r.drive("r3s3")
  successorStep(r, successorIdOf("repo", "r3s3", 2))
  r.onSend = async (method: string) => method === "PATCH" ? json({ data: {} }) : undefined
  await r.drive("r3s3")
  eq([archives(r).length, r.state("r3s3").done], [1, false], "archives and done when the archive does not show")
  expect(r.logs.some((l: string) => l.includes("the archive is not confirmed")), "logs: " + r.logs.join(" | "))
  r.onSend = null
  await r.drive("r3s3")
  eq([archives(r).length, r.state("r3s3").done], [2, true], "archives and done on the next drive")
})

test("R3 succession: a session holding the successor's id that is not this predecessor's successor is R4 successor-create, nothing created or archived", async () => {
  const r = await atLine({ id: "r3s4" })
  const next = successorIdOf("repo", "r3s4", 2)
  r.sessions.set(next, { id: next, location: { directory: fx.worktree }, metadata: { track: "repo", role: "orchestrator", run: "r3s4", owner: "repo", generation: 2, handoff: HANDOFF, predecessor: "ses_other" }, time: { created: 1 } })
  await r.after("r3s4")
  await r.end("r3s4")
  await r.drive("r3s4")
  eq([posts(r).length, archives(r).length, metaOf(r, "r3s4").reloadFailed?.cause, r.state("r3s4").cause], [0, 0, "successor-create", null], "creates, archives, the cause and the block")
})

// ---- R4 ----

test("R4 no-handoff: 10 minutes after the listed line steer without the trigger: unblocked, reloadFailed {at, cause} written whole and confirmed; a moment less nothing", async () => {
  const r = await atLine({ id: "r4n", meta: { note: "kept" } })
  const before = { ...metaOf(r, "r4n") }
  r.clock = 1000 + 600000 - 1
  await r.drive("r4n")
  eq([r.updates.length, r.state("r4n").cause, r.state("r4n").reloadFailed], [0, "line", false], "updates, cause and reloadFailed a moment before")
  await r.refused("shell", { command: "echo x" }, "context line", "r4n")
  // #290: the reloadFailed marker is posted while the session is still held at its line (before the unblock and the write).
  const marker = steerIdOf("r4n", "reloadFailed")
  let atMarker: any = null
  r.synthetic = async (m: any) => {
    if (m.id === marker) atMarker = { cause: r.state("r4n").cause, reloadFailed: r.state("r4n").reloadFailed, meta: metaOf(r, "r4n").reloadFailed ?? null }
    return { data: { id: m.id, type: "synthetic" } }
  }
  r.clock = 601000
  await r.drive("r4n")
  eq(atMarker, { cause: "line", reloadFailed: false, meta: null }, "the session when the marker was posted")
  const at = new Date(601000).toISOString()
  eq(r.updates, [{ sessionID: "r4n", metadata: { ...before, reloadFailed: { at, cause: "no-handoff" } } }], "the one metadata write, whole")
  eq(metaOf(r, "r4n"), { ...before, reloadFailed: { at, cause: "no-handoff" } }, "the metadata on the server")
  eq([r.state("r4n").cause, r.state("r4n").reloadFailed, r.state("r4n").blockedSince], [null, true, null], "cause, reloadFailed and blockedSince")
  await r.allowed("shell", { command: "echo x" }, "r4n")
  expect(r.logs.some((l: string) => l.includes("reloadFailed {at: " + at + ", cause: no-handoff} is in its metadata")), "logs: " + r.logs.join(" | "))
  // Never held at the line again, and no retry: no new steer, no create, no second write.
  await r.step(tok(150000), "r4n")
  await r.check("r4n")
  await r.after("r4n")
  await r.end("r4n")
  r.clock += 600000
  await r.drive("r4n")
  // #290: the second steer is the reloadFailed marker (the line steer, then the marker), no other.
  eq([r.state("r4n").cause, r.steers.length, r.steers[0].id, r.steers[1].id, posts(r).length, r.updates.length], [null, 2, steerIdOf("r4n", "line"), marker, 0, 1], "cause, steers (the line steer, then the marker), creates and writes after")
  // A reload reads reloadFailed from the metadata: not at its line either.
  const q = await fresh(r)
  await q.allowed("shell", { command: "echo x" }, "r4n")
  await q.check("r4n")
  eq([q.state("r4n").cause, q.state("r4n").reloadFailed, q.steers.length], [null, true, 0], "the reloaded instance's cause, reloadFailed and steers")
})

test("R4 no-handoff: without the line steer listed the clock is when this instance saw the line", async () => {
  const r = await atLine({ id: "r4n2", deliver: false, failureWaitMs: 5000 })
  r.clock = 5999
  await r.drive("r4n2")
  eq(r.state("r4n2").cause, "line", "cause before")
  r.clock = 6000
  await r.drive("r4n2")
  eq(metaOf(r, "r4n2").reloadFailed, { at: new Date(6000).toISOString(), cause: "no-handoff" }, "reloadFailed")
})

test("R4: a failing ctx.session.update falls back to PATCH {metadata}; a write the re-read does not show is written again on the next drive with the first decision's time, unblocked meanwhile", async () => {
  const r = await atLine({ id: "r4w", failureWaitMs: 1000 })
  r.updateFail = "down"
  r.clock = 2000
  await r.drive("r4w")
  const patch = r.sent("PATCH", "/api/session/r4w")
  eq(patch.length, 1, "the PATCH fallback")
  eq(patch[0].body.metadata.reloadFailed, { at: new Date(2000).toISOString(), cause: "no-handoff" }, "the PATCH's reloadFailed")
  eq([patch[0].body.metadata.track, patch[0].body.metadata.handoff], ["repo", HANDOFF], "the PATCH writes the whole metadata")
  eq(metaOf(r, "r4w").reloadFailed?.cause, "no-handoff", "on the server")
  // Without ctx.session.update at all: PATCH.
  const p = await atLine({ id: "r4w2", failureWaitMs: 1000, noUpdate: true })
  p.clock = 2000
  await p.drive("r4w2")
  eq(p.sent("PATCH", "/api/session/r4w2").length, 1, "PATCH without ctx.session.update")
  // A write that does not hold: unblocked at once, written again later with the same at.
  const q = await atLine({ id: "r4w3", failureWaitMs: 1000 })
  q.updateNoop = true
  q.clock = 2000
  await q.drive("r4w3")
  eq([q.updates.length, metaOf(q, "r4w3").reloadFailed, q.state("r4w3").cause, q.state("r4w3").reloadFailed], [1, undefined, null, true], "writes, metadata, cause and reloadFailed after a write that did not hold")
  expect(q.logs.some((l: string) => l.includes("the metadata does not show reloadFailed after the write")), "logs: " + q.logs.join(" | "))
  await q.allowed("shell", { command: "echo x" }, "r4w3")
  q.updateNoop = false
  q.clock = 9000
  await q.drive("r4w3")
  eq(metaOf(q, "r4w3").reloadFailed, { at: new Date(2000).toISOString(), cause: "no-handoff" }, "the second write keeps the decision's time")
  await q.drive("r4w3")
  eq(q.updates.length, 2, "writes once it holds")
})

test("R4 successor-create: a create (or its confirming GET) failing on 3 drives unblocks with successor-create; 2 failures do not; no further create", async () => {
  for (const how of ["the POST fails", "the POST answers but the GET finds nothing"]) {
    const id = how.startsWith("the POST fails") ? "r4c1" : "r4c2"
    const r = await atLine({ id })
    wroteAndEnded(r, id)
    r.onSend = async (method: string) => method !== "POST" ? undefined : how === "the POST fails" ? json({ error: "boom" }, 500) : json({ data: {} })
    await r.drive(id)
    await r.drive(id)
    eq([posts(r).length, r.state(id).cause, metaOf(r, id).reloadFailed], [2, "line", undefined], how + ": after 2 attempts")
    await r.drive(id)
    eq([posts(r).length, r.state(id).cause, metaOf(r, id).reloadFailed?.cause], [3, null, "successor-create"], how + ": after 3 attempts")
    expect(!r.sessions.has(successorIdOf("repo", id, 2)), how + ": a successor exists")
    await r.drive(id)
    eq(posts(r).length, 3, how + ": creates after R4")
  }
})

test("R4 successor-create: a predecessor whose metadata has no track, owner, run or integer generation to inherit stays blocked at its line without a cause before the trigger (#279 and no-handoff still apply) and is successor-create once the trigger fires", async () => {
  for (const [label, meta] of [["generation text", { generation: "1" }], ["no owner", { owner: "" }], ["no track", { track: "" }], ["no run", { run: "" }], ["generation 0", { generation: 0 }]] as Array<[string, any]>) {
    const id = "r4m" + label.replace(/ /g, "")
    // Before the trigger: blocked as at its line; the undelivered line steer is posted again after the turn's end
    // (#279); no-handoff after the wait.
    const r = await atLine({ id, meta, deliver: false, failureWaitMs: 1000 })
    await r.drive(id)
    eq([posts(r).length, metaOf(r, id).reloadFailed, r.state(id).cause, r.state(id).reloadFailed], [0, undefined, "line", false], label + ": before the trigger")
    await r.refused("shell", { command: "echo x" }, "context line", id)
    r.message({ id: "msg_idle" + id, type: "idle", outcome: "succeeded" }, id)
    await r.drive(id)
    eq([r.steers.length, r.steers[1]?.id], [2, steerIdOf(id, "line")], label + ": #279's re-post")
    r.clock = 2000
    await r.drive(id)
    eq([posts(r).length, metaOf(r, id).reloadFailed?.cause, r.state(id).cause], [0, "no-handoff", null], label + ": no-handoff after the wait")
    // The trigger fires: successor-create, nothing created.
    const q = await atLine({ id: id + "t", meta })
    await q.drive(id + "t")
    eq([metaOf(q, id + "t").reloadFailed, q.state(id + "t").cause], [undefined, "line"], label + ": a drive before the trigger")
    await q.after(id + "t")
    await q.end(id + "t")
    await q.drive(id + "t")
    eq([posts(q).length, metaOf(q, id + "t").reloadFailed?.cause, q.state(id + "t").cause], [0, "successor-create", null], label + ": at the trigger")
  }
})

test("R4 successor-first-step: none 10 min after the successor's create, a first step that finished with error or carries one, or a failed idle before it: unblocked, and the sweep archives the successor (P3-13 fix 3, n3; a failed first step is no step, #301)", async () => {
  const cases: Array<[string, (r: any, next: string) => void]> = [
    ["no step in time", (r) => { r.clock += 999 }],
    ["finish error", (r, next) => successorStep(r, next, { finish: "error" })],
    ["an error on the step", (r, next) => successorStep(r, next, { error: { name: "APIError", data: { message: "overloaded" } } })],
    ["a failed idle first", (r, next) => { r.message({ id: "msg_idlef", type: "idle", outcome: "failed" }, next); successorStep(r, next) }],
  ]
  let n = 0
  for (const [label, act] of cases) {
    const id = "r4f" + String(++n)
    const r = await atLine({ id, failureWaitMs: 1000 })
    await r.after(id)
    await r.end(id)
    await r.drive(id)
    const next = successorIdOf("repo", id, 2)
    expect(r.sessions.has(next), label + ": no successor")
    act(r, next)
    await r.drive(id)
    if (label === "no step in time") {
      eq(metaOf(r, id).reloadFailed, undefined, label + ": reloadFailed a moment before")
      r.clock += 1
      await r.drive(id)
    }
    // #301: a failed first step (or a failed idle before it) is no step: every one of these successors is swept.
    eq([metaOf(r, id).reloadFailed?.cause, r.state(id).cause, archives(r).map((s: any) => s.path)], ["successor-first-step", null, ["/api/session/" + next]], label + ": cause, block and archives")
    eq([r.sessions.has(next), typeof r.sessions.get(next)?.time?.archived === "number", typeof r.sessions.get(id).time?.archived === "number"], [true, true, false], label + ": the successor there, archived, the predecessor archived")
    eq(logged(r, `session ${id}: reloadFailed holds, so its successor ${next} (no step after a succession prompt) is archived`), 1, label + ": the sweep's log line")
    eq(logged(r, `session ${id}: its successor ${next} already took a step after its prompt, so it is kept`), 0, label + ": no log keeping it")
    await r.allowed("shell", { command: "echo x" }, id)
  }
})

// ---- R4: the stalled drive (a drive read that keeps failing counts against the clock of where the succession stands) ----

type StallRead = "the predecessor" | "its messages" | "the successor" | "the successor's messages"

// Makes one of the drive's reads fail (on) or answer again (off): the predecessor's ctx.session.get and its GET
// fallback, the predecessor's or the successor's message read, the successor's GET.
const stall = (r: any, id: string, next: string, what: StallRead, on: boolean): void => {
  const failing = (target: string) => async (x: string): Promise<any> => {
    if (x === target) throw new Error("the message read failed")
    return (r.msgs.get(x) ?? []).map((m: any) => ({ ...m }))
  }
  if (what === "the predecessor") {
    r.getThrows = on
    if (on) r.getFails.add(id); else r.getFails.delete(id)
  } else if (what === "the successor") {
    if (on) r.getFails.add(next); else r.getFails.delete(next)
  } else {
    r.readMessages = on ? failing(what === "its messages" ? id : next) : null
  }
}

// One drive at `at` with the read failing; the drive's own failure is not the case's.
const stalledDrive = async (r: any, id: string, at: number): Promise<void> => {
  r.clock = at
  try { await r.drive(id) } catch { /* the drive's own failure */ }
}

// Before the wait: still blocked at the line, nothing written; at it: unblocked with `cause`; once the reads answer
// again, reloadFailed {at: the decision's time, cause} is in the metadata (a failed predecessor read cannot write it
// before). `wait` is when the cause is decided (the seam's 1000, or 2000: no-handoff while whether a successor exists
// cannot be read, P3-13 review M3 a); with 2000, a drive at 1x the wait decides nothing either.
// `after`: when the reads answer again, after `from` (#303: a case whose sweep follows keeps it inside the sweep's
// deadline, 2x the wait after the decision).
const stalledDecides = async (r: any, id: string, next: string, what: StallRead, from: number, cause: string, label: string, wait = 1000, after = 5000): Promise<void> => {
  stall(r, id, next, what, true)
  if (wait > 1000) {
    await stalledDrive(r, id, from + 1000)
    eq([r.state(id).cause, r.state(id).reloadFailed, metaOf(r, id).reloadFailed], ["line", false, undefined], label + ": at 1x the wait")
  }
  await stalledDrive(r, id, from + wait - 1)
  eq([r.state(id).cause, r.state(id).reloadFailed, metaOf(r, id).reloadFailed], ["line", false, undefined], label + ": a moment before the wait")
  await r.refused("shell", { command: "echo x" }, "context line", id)
  await stalledDrive(r, id, from + wait)
  eq([r.state(id).cause, r.state(id).reloadFailed, r.state(id).blockedSince], [null, true, null], label + ": at the wait")
  await r.allowed("shell", { command: "echo x" }, id)
  stall(r, id, next, what, false)
  r.clock = from + after
  await r.drive(id)
  eq(metaOf(r, id).reloadFailed, { at: new Date(from + wait).toISOString(), cause }, label + ": reloadFailed")
  expect(r.logs.some((l: string) => l.includes("unblocked: the reload failed (" + cause)), label + ": logs " + r.logs.join(" | "))
}

test("R4 stall: before the trigger a drive read that keeps failing is no-handoff by the line steer's clock: its messages at the wait; the predecessor or the successor's GET (whether a successor exists unknown) nothing at the wait, at twice it; blocked before, unblocked and reloadFailed written at it", async () => {
  for (const [what, wait] of [["the predecessor", 2000], ["its messages", 1000], ["the successor", 2000]] as Array<[StallRead, number]>) {
    const id = "stn" + what.replace(/[^a-z]/g, "")
    const r = await atLine({ id, failureWaitMs: 1000 })
    await stalledDecides(r, id, successorIdOf("repo", id, 2), what, 1000, "no-handoff", "before the trigger, " + what, wait)
    eq(posts(r).length, 0, what + ": creates")
    const undecided = r.logs.some((l: string) => l.includes(`session ${id}: no-handoff is not decided: whether its successor exists could not be read`))
    eq(undecided, wait > 1000, what + ": the log that no-handoff is not decided")
  }
})

test("R4 stall: after the trigger with no successor confirmed, a drive read that keeps failing (the predecessor, its messages, the successor's GET) is successor-create by the trigger's clock", async () => {
  for (const what of ["the predecessor", "its messages", "the successor"] as StallRead[]) {
    const id = "stc" + what.replace(/[^a-z]/g, "")
    // An empty handoff: the trigger is seen at 1500, no successor is created.
    const r = await atLine({ id, failureWaitMs: 1000, handoff: "" })
    // The end event drives at once: the trigger is seen then.
    r.clock = 1500
    await r.after(id)
    await r.end(id)
    await r.drive(id)
    eq([posts(r).length, r.state(id).cause], [0, "line"], what + ": the trigger without a create")
    await stalledDecides(r, id, successorIdOf("repo", id, 2), what, 1500, "successor-create", "after the trigger, " + what)
  }
  // The successor's GET failing at the drive that sees the trigger starts the clock there.
  const q = await atLine({ id: "stcfirst", failureWaitMs: 1000 })
  stall(q, "stcfirst", successorIdOf("repo", "stcfirst", 2), "the successor", true)
  q.clock = 1500
  await q.after("stcfirst")
  await q.end("stcfirst")
  await stalledDrive(q, "stcfirst", 1500)
  await stalledDecides(q, "stcfirst", successorIdOf("repo", "stcfirst", 2), "the successor", 1500, "successor-create", "the successor's GET failing from the trigger")
  eq(posts(q).length, 0, "creates while the successor's GET fails")
})

test("R4 stall: once a successor is confirmed, a drive read that keeps failing (the predecessor, its messages, the successor's GET) is successor-first-step by the successor's time.created at the wait, its messages at twice it (P3-13 fix 3, M1' b); the sweep then archives the prompted successor without a step (confirmed), never the predecessor", async () => {
  for (const [what, wait] of [["the predecessor", 1000], ["its messages", 1000], ["the successor", 1000], ["the successor's messages", 2000]] as Array<[StallRead, number]>) {
    const id = "stf" + what.replace(/[^a-z]/g, "")
    const r = await atLine({ id, failureWaitMs: 1000 })
    r.clock = 1200
    await r.after(id)
    await r.end(id)
    await r.drive(id)
    const next = successorIdOf("repo", id, 2)
    eq([posts(r).length, r.sessions.get(next)?.time?.created], [1, 1200], what + ": the successor created at 1200")
    // #303: the reads answer 1 s after the decision, inside the sweep's deadline (2x the wait), so the sweep archives.
    await stalledDecides(r, id, next, what, 1200, "successor-first-step", "after the successor, " + what, wait, wait + 1000)
    eq(archives(r).map((s: any) => s.path), ["/api/session/" + next], what + ": the archives (the successor's only)")
    expect(typeof r.sessions.get(next)?.time?.archived === "number" && typeof r.sessions.get(id).time?.archived !== "number", what + ": the successor archived, the predecessor live")
    eq(logged(r, `session ${id}: reloadFailed holds, so its successor ${next} (no step after a succession prompt) is archived`), 1, what + ": the sweep's log line")
    const undecided = logged(r, `session ${id}: successor-first-step is not decided: whether its successor ${next} took a step could not be read`)
    eq(undecided > 0, wait > 1000, what + ": the log that successor-first-step is not decided")
  }
})

// ---- R4: LEAN_WORKER_RELOAD_WAIT_SECONDS (the `env` seam) ----

const waitEnv = (value: string | undefined): Record<string, string | undefined> => ({
  LEAN_WORKER_BIN: BIN, LEAN_WORKER_CONFIG_DIR: CONFIG, OPENCODE_PASSWORD: SECRET, OPENCODE_SERVER_PASSWORD: SECRET, PATH: "/usr/bin:/bin",
  ...(value === undefined ? {} : { LEAN_WORKER_RELOAD_WAIT_SECONDS: value }),
})
const waitLogged = (r: any): boolean => r.logs.some((l: string) => l.includes("LEAN_WORKER_RELOAD_WAIT_SECONDS"))

// no-handoff after `waitMs` from the listed line steer (1000): nothing a moment before, decided at it, its reason text.
const decidesAfter = async (r: any, id: string, waitMs: number, text: string, label: string): Promise<void> => {
  r.clock = 1000 + waitMs - 1
  await r.drive(id)
  eq([r.state(id).cause, metaOf(r, id).reloadFailed], ["line", undefined], label + ": a moment before the wait")
  r.clock = 1000 + waitMs
  await r.drive(id)
  eq(metaOf(r, id).reloadFailed?.cause, "no-handoff", label + ": at the wait")
  expect(r.logs.some((l: string) => l.includes("no handoff written and turn ended within " + text + " of the line steer")), label + ": the reason says " + text + ": " + r.logs.join(" | "))
}

test("R4 wait: LEAN_WORKER_RELOAD_WAIT_SECONDS 5 and 600 are the wait in seconds (said as seconds or minutes); 4, 601, abc and empty are 600 with a log line; unset is 600 silently", async () => {
  for (const [value, ms, text] of [["5", 5000, "5 seconds"], ["600", 600000, "10 minutes"], ["45", 45000, "45 seconds"], ["120", 120000, "2 minutes"]] as Array<[string, number, string]>) {
    const id = "wt" + value
    const r = await atLine({ id, env: waitEnv(value) })
    expect(!waitLogged(r), value + ": a log line names the variable: " + r.logs.join(" | "))
    await decidesAfter(r, id, ms, text, value)
  }
  let n = 0
  for (const value of ["4", "601", "abc", "", "5.5", "-5", " 5"]) {
    const id = "wtbad" + String(++n)
    const r = await atLine({ id, env: waitEnv(value) })
    expect(waitLogged(r), JSON.stringify(value) + ": no log line names the variable: " + r.logs.join(" | "))
    await decidesAfter(r, id, 600000, "10 minutes", JSON.stringify(value))
  }
  const u = await atLine({ id: "wtunset", env: waitEnv(undefined) })
  expect(!waitLogged(u), "unset: a log line names the variable: " + u.logs.join(" | "))
  await decidesAfter(u, "wtunset", 600000, "10 minutes", "unset")
})

test("R4 wait: the failureWaitMs seam wins over LEAN_WORKER_RELOAD_WAIT_SECONDS (a bad value is then not even logged); successor-first-step's reason names the wait too", async () => {
  const r = await atLine({ id: "wtseam", env: waitEnv("600"), failureWaitMs: 1000 })
  await decidesAfter(r, "wtseam", 1000, "1 seconds", "the seam over 600")
  const q = await atLine({ id: "wtseam2", env: waitEnv("abc"), failureWaitMs: 1000 })
  expect(!waitLogged(q), "the seam with abc: a log line names the variable: " + q.logs.join(" | "))
  const p = await atLine({ id: "wtfs", env: waitEnv("5") })
  await p.after("wtfs")
  await p.end("wtfs")
  await p.drive("wtfs")
  const next = successorIdOf("repo", "wtfs", 2)
  expect(p.sessions.has(next), "no successor")
  p.clock = 1000 + 4999
  await p.drive("wtfs")
  eq(metaOf(p, "wtfs").reloadFailed, undefined, "successor-first-step a moment before 5 seconds")
  p.clock = 1000 + 5000
  await p.drive("wtfs")
  eq(metaOf(p, "wtfs").reloadFailed?.cause, "successor-first-step", "successor-first-step at 5 seconds")
  expect(p.logs.some((l: string) => l.includes("has no finished step 5 seconds after its create")), "the reason: " + p.logs.join(" | "))
})

// ---- R3: the successor's model and agent ----

// The create body of the case's succession: the predecessor `id` at its line, `msgs` added to its read after the
// crossing step, then the trigger in the read.
const createBody = async (id: string, msgs: any[], top: any = {}): Promise<any> => {
  const r = await atLine({ id, top })
  for (const m of msgs) r.message({ sessionID: id, ...m }, id)
  wroteAndEnded(r, id)
  await r.drive(id)
  const created = posts(r)
  eq(created.length, 1, id + ": creates")
  return created[0].body
}

test("R3 model: the successor's model and agent come from the predecessor's newest finished assistant message, else from the predecessor session, each on its own, left out when neither names one", async () => {
  const fin = (n: string, extra: any): any => assistant("msg_md" + n, tok(83000), extra)
  // Both from the newest finished message (an unfinished newer one and an older finished one do not count).
  let b = await createBody("md1", [fin("1a", { model: { providerID: "old", modelID: "o" }, agent: "old" }), fin("1b", { model: { providerID: "p2", modelID: "x", variant: "high" }, agent: "plan" }),
    { id: "msg_md1c", type: "assistant", model: { providerID: "un", modelID: "u" }, agent: "unfinished" }], { agent: "sess" })
  eq([b.model, b.agent], [{ id: "x", providerID: "p2", variant: "high" }, "plan"], "both from the newest finished message")
  // The message names the model only: the agent from the session ({id}), and the other way round.
  b = await createBody("md2", [fin("2", { model: "p3/y" })], { agent: { id: "build" } })
  eq([b.model, b.agent], [{ id: "y", providerID: "p3" }, "build"], "the model from the message, the agent from the session")
  b = await createBody("md3", [fin("3", { agent: "review" })])
  eq([b.model, b.agent], [{ id: "m", providerID: "acme" }, "review"], "the model from the session, the agent from the message")
  // The newest finished message names neither, an older one does: the session's (not the older message's).
  b = await createBody("md4", [fin("4a", { model: { providerID: "old", modelID: "o" }, agent: "old" }), fin("4b", {})], { agent: "sess" })
  eq([b.model, b.agent], [{ id: "m", providerID: "acme" }, "sess"], "the session's when the newest names neither")
  // Neither names one: both keys left out.
  b = await createBody("md5", [fin("5", { model: "no-slash", agent: "" })], { model: undefined })
  eq(["model" in b, "agent" in b], [false, false], "the keys without a model or agent: " + JSON.stringify(b))
  eq(Object.keys(b), ["id", "metadata", "location"], "the body's keys")
})

// ---- the P3-13 review's MAJORs (M1-M4) and m4, m5 ("succession review ...") ----

// The successor of `id` as another instance created it (nothing prompted), at the clock.
const addSuccessor = (r: any, id: string): string => {
  const next = successorIdOf("repo", id, 2)
  r.sessions.set(next, { id: next, location: { directory: fx.worktree }, metadata: { track: "repo", role: "orchestrator", run: id, owner: "repo", generation: 2, handoff: HANDOFF, predecessor: id }, time: { created: r.clock } })
  return next
}
// Another instance's R4 written into the predecessor's metadata (once).
const reloadFailedBy = (r: any, id: string): void => {
  const s = r.sessions.get(id)
  if (s.metadata.reloadFailed === undefined) s.metadata = { ...s.metadata, reloadFailed: { at: new Date(r.clock).toISOString(), cause: "successor-first-step" } }
}
const delivered = (r: any, next: string): number => r.delivered.filter((m: any) => m.sessionID === next).length
const logged = (r: any, part: string): number => r.logs.filter((l: string) => l.includes(part)).length

test("succession review M1: once the successor's step after its prompt is listed, an archive whose PATCH fails, does not show or whose confirming GET fails past the wait decides no cause: no reloadFailed, held at the line, retried; done once the archive holds", async () => {
  const variants: Array<[string, (r: any, id: string) => void]> = [
    ["the PATCH fails", (r, id) => { r.onSend = async (method: string, path: string) => method === "PATCH" && path === "/api/session/" + id ? json({ error: "boom" }, 500) : undefined }],
    ["the PATCH does not show", (r, id) => { r.onSend = async (method: string, path: string) => method === "PATCH" && path === "/api/session/" + id ? json({ data: {} }) : undefined }],
    ["the confirming GET fails", (r, id) => { r.getFails.add(id) }],
  ]
  let n = 0
  for (const [label, breakIt] of variants) {
    const id = "m1v" + String(++n)
    const r = await atLine({ id, failureWaitMs: 1000 })
    await r.after(id)
    await r.end(id)
    await r.drive(id)
    const next = successorIdOf("repo", id, 2)
    eq([posts(r).length, promptsTo(r, next).length, r.sessions.get(next)?.time?.created], [1, 1, 1000], label + ": created at 1000 and prompted")
    successorStep(r, next)
    breakIt(r, id)
    // Past the successor's wait (and twice it): the archive fails, no cause is decided.
    r.clock = 2500
    await r.drive(id)
    eq([metaOf(r, id).reloadFailed, r.state(id).cause, r.state(id).reloadFailed, r.state(id).done], [undefined, "line", false, false], label + ": past the wait")
    expect(logged(r, `session ${id}: the succession's step failed`) >= 1, label + ": the failed archive is not logged: " + r.logs.join(" | "))
    await r.refused("shell", { command: "echo x" }, "context line", id)
    if (label !== "the confirming GET fails") {
      r.clock = 3500
      await r.drive(id)
      eq([metaOf(r, id).reloadFailed, r.state(id).cause, r.state(id).done], [undefined, "line", false], label + ": past twice the wait")
    }
    r.onSend = null
    r.getFails.delete(id)
    r.clock = 4000
    await r.drive(id)
    eq([r.state(id).done, metaOf(r, id).reloadFailed, r.state(id).reloadFailed], [true, undefined, false], label + ": done once the archive holds")
    expect(typeof r.sessions.get(id).time?.archived === "number" && typeof r.sessions.get(next).time?.archived !== "number", label + ": the predecessor archived, the successor live")
  }
})

test("succession review M2: a step in the successor's read before its prompt is listed (the prompt's post failing) archives nothing; archived once the prompt and a step after it are listed", async () => {
  const id = "m2p"
  const r = await atLine({ id })
  const next = successorIdOf("repo", id, 2)
  r.synthetic = async (m: any) => { if (m.sessionID === next) throw new Error("busy"); return {} }
  await r.after(id)
  await r.end(id)
  await r.drive(id)
  eq([posts(r).length, delivered(r, next)], [1, 0], "created, the prompt not delivered")
  // A finished step of the successor (a wake's turn, say) with no succession prompt listed before it.
  successorStep(r, next)
  await r.drive(id)
  eq([archives(r).length, r.state(id).done, r.state(id).cause], [0, false, "line"], "archives, done and cause with a step and no prompt")
  r.synthetic = null
  await r.drive(id)
  eq(delivered(r, next), 1, "the prompt delivered on the retry")
  await r.drive(id)
  eq([archives(r).length, r.state(id).done], [0, false], "archives and done with the step listed before the prompt only")
  successorStep(r, next)
  await r.drive(id)
  eq(archives(r).map((s: any) => s.path), ["/api/session/" + id], "the archive after a step following the prompt")
  eq([r.state(id).done, metaOf(r, id).reloadFailed], [true, undefined], "done, reloadFailed")
})

test("succession review M2: a failed idle in the successor's read before its succession prompt is not a failed first step: no R4; a step after the prompt archives", async () => {
  const id = "m2i"
  const r = await atLine({ id })
  const next = addSuccessor(r, id)
  r.message({ id: "msg_idlefm2", type: "idle", outcome: "failed" }, next)
  await r.drive(id)
  eq(promptsTo(r, next).map((s: any) => s.id), [steerIdOf(next, "succession")], "the prompt")
  await r.drive(id)
  eq([metaOf(r, id).reloadFailed, r.state(id).cause, r.state(id).reloadFailed, archives(r).length], [undefined, "line", false, 0], "reloadFailed, cause and archives with a failed idle before the prompt")
  successorStep(r, next)
  await r.drive(id)
  eq([archives(r).length, r.state(id).done, metaOf(r, id).reloadFailed], [1, true, undefined], "archives, done and reloadFailed after the step")
})

test("succession review M3 a: before the trigger, a successor GET that fails in the drive but answers in the re-read after the wait decides no no-handoff: the existing successor is prompted", async () => {
  const id = "m3a1"
  const r = await atLine({ id, failureWaitMs: 1000 })
  // Created by another instance just now (its own successor-first-step clock starts at 2000).
  r.clock = 2000
  const next = addSuccessor(r, id)
  const base = r.serve
  let failures = 1
  r.serve = async (path: string, signal: AbortSignal): Promise<Response> => {
    if (path === "/api/session/" + next && failures > 0) {
      failures--
      return json({ error: "boom" }, 500)
    }
    return await base(path, signal)
  }
  await r.drive(id)
  eq(failures, 0, "the successor's GET failed once")
  eq([metaOf(r, id).reloadFailed, r.state(id).cause, r.state(id).reloadFailed], [undefined, "line", false], "reloadFailed, cause and reloadFailed")
  eq(promptsTo(r, next).map((s: any) => s.id), [steerIdOf(next, "succession")], "the successor's prompt")
  expect(logged(r, `session ${id}: its successor ${next} exists, so no-handoff is not decided`) === 1, "logs: " + r.logs.join(" | "))
  await r.refused("shell", { command: "echo x" }, "context line", id)
})

test("succession review M3 a: before the trigger, a successor GET that keeps failing decides nothing at the wait and no-handoff at twice it, the reason saying the successor could not be read", async () => {
  const id = "m3a2"
  const r = await atLine({ id, failureWaitMs: 1000 })
  r.getFails.add(successorIdOf("repo", id, 2))
  for (const at of [2000, 2999]) {
    r.clock = at
    await r.drive(id)
    eq([metaOf(r, id).reloadFailed, r.state(id).cause], [undefined, "line"], "at " + String(at))
  }
  expect(logged(r, `session ${id}: no-handoff is not decided: whether its successor exists could not be read`) === 2, "logs: " + r.logs.join(" | "))
  r.clock = 3000
  await r.drive(id)
  eq([metaOf(r, id).reloadFailed, r.state(id).cause], [{ at: new Date(3000).toISOString(), cause: "no-handoff" }, null], "at twice the wait")
  expect(logged(r, "the successor could not be read either") === 1, "the reason: " + r.logs.join(" | "))
  eq(posts(r).length, 0, "creates")
})

test("succession review M3 b: reloadFailed by another instance at the drive's start, before the succession prompt or before the create: no prompt, no create, an unprompted successor archived, the predecessor unblocked", async () => {
  const shell = { command: "echo x" }
  // At the drive's start: created, its prompt never delivered.
  const id = "m3bu1"
  const r = await atLine({ id })
  const next = successorIdOf("repo", id, 2)
  r.synthetic = async (m: any) => { if (m.sessionID === next) throw new Error("busy"); return {} }
  await r.after(id)
  await r.end(id)
  await r.drive(id)
  eq([posts(r).length, delivered(r, next)], [1, 0], "start: created, not prompted")
  r.synthetic = null
  reloadFailedBy(r, id)
  await r.drive(id)
  eq([delivered(r, next), r.sent("PATCH", "/api/session/" + next).map((s: any) => s.body)], [0, [{ archived: true }]], "start: prompts and the successor's archive")
  expect(typeof r.sessions.get(next).time?.archived === "number", "start: the successor is not archived")
  eq([r.state(id).cause, r.state(id).reloadFailed, archives(r).filter((s: any) => s.path === "/api/session/" + id).length], [null, true, 0], "start: cause, reloadFailed, the predecessor's archive")
  await r.allowed("shell", shell, id)
  // Before the prompt: written while the drive reads the (unprompted) successor's messages.
  const q = await atLine({ id: "m3bu2" })
  const next2 = addSuccessor(q, "m3bu2")
  q.readMessages = async (x: string) => {
    if (x === next2) reloadFailedBy(q, "m3bu2")
    return (q.msgs.get(x) ?? []).map((m: any) => ({ ...m }))
  }
  await q.drive("m3bu2")
  eq([promptsTo(q, next2).length, q.sent("PATCH", "/api/session/" + next2).map((s: any) => s.body)], [0, [{ archived: true }]], "prompt: prompts and the successor's archive")
  eq([q.state("m3bu2").cause, q.state("m3bu2").reloadFailed], [null, true], "prompt: cause and reloadFailed")
  expect(logged(q, "session m3bu2: unblocked: the reload failed (its metadata says reloadFailed before the succession prompt") === 1, "prompt: logs " + q.logs.join(" | "))
  await q.allowed("shell", shell, "m3bu2")
  // Before the create: written while the drive reads the predecessor's messages (the trigger in them).
  const p = await atLine({ id: "m3bu3" })
  wroteAndEnded(p, "m3bu3")
  p.readMessages = async (x: string) => {
    if (x === "m3bu3") reloadFailedBy(p, "m3bu3")
    return (p.msgs.get(x) ?? []).map((m: any) => ({ ...m }))
  }
  await p.drive("m3bu3")
  eq([posts(p).length, p.sessions.has(successorIdOf("repo", "m3bu3", 2)), p.state("m3bu3").cause, p.state("m3bu3").reloadFailed], [0, false, null, true], "create: creates, a successor, cause and reloadFailed")
  expect(logged(p, "session m3bu3: unblocked: the reload failed (its metadata says reloadFailed before the successor's create") === 1, "create: logs " + p.logs.join(" | "))
  await p.allowed("shell", shell, "m3bu3")
})

test("succession review M3 b: reloadFailed by another instance with the successor prompted but without a step: archived; with a step after its prompt: kept; the predecessor unblocked, never archived", async () => {
  const id = "m3bp1"
  const r = await atLine({ id })
  await r.after(id)
  await r.end(id)
  await r.drive(id)
  const next = successorIdOf("repo", id, 2)
  expect((r.msgs.get(next) ?? []).some((m: any) => m.id === steerIdOf(next, "succession")), "the prompt is not listed")
  reloadFailedBy(r, id)
  await r.drive(id)
  eq(r.sent("PATCH", "/api/session/" + next).map((s: any) => s.body), [{ archived: true }], "prompted, no step: the successor's archive")
  eq([r.state(id).cause, r.state(id).reloadFailed, r.sent("PATCH", "/api/session/" + id).length], [null, true, 0], "prompted, no step: cause, reloadFailed, PATCHes of the predecessor")
  await r.allowed("shell", { command: "echo x" }, id)
  // A step after the prompt: the successor is kept (it took over), nothing archived.
  const q = await atLine({ id: "m3bp2" })
  await q.after("m3bp2")
  await q.end("m3bp2")
  await q.drive("m3bp2")
  const next2 = successorIdOf("repo", "m3bp2", 2)
  successorStep(q, next2)
  reloadFailedBy(q, "m3bp2")
  await q.drive("m3bp2")
  eq([archives(q).length, q.state("m3bp2").cause, q.state("m3bp2").reloadFailed], [0, null, true], "a step after the prompt: archives, cause, reloadFailed")
  expect(logged(q, `session m3bp2: its successor ${next2} already took a step after its prompt, so it is kept`) === 1, "logs: " + q.logs.join(" | "))
  expect(typeof q.sessions.get(next2).time?.archived !== "number" && typeof q.sessions.get("m3bp2").time?.archived !== "number", "an archive on the server")
})

test("succession review abandon: a failed archive of the abandoned successor (the PATCH fails, or answers without time.archived) is logged and retried on each drive until a read confirms it (P3-13 fix 3, n1); the predecessor stays unblocked, no metadata written", async () => {
  const variants: Array<[string, (path: string) => Response]> = [
    ["the PATCH fails", () => json({ error: "boom" }, 500)],
    ["the PATCH does not show", () => json({ data: {} })],
  ]
  let n = 0
  for (const [label, answer] of variants) {
    const id = "m3bf" + String(++n)
    const r = await atLine({ id })
    await r.after(id)
    await r.end(id)
    await r.drive(id)
    const next = successorIdOf("repo", id, 2)
    eq(promptsTo(r, next).length, 1, label + ": prompted")
    r.onSend = async (method: string, path: string) => method === "PATCH" && path === "/api/session/" + next ? answer(path) : undefined
    reloadFailedBy(r, id)
    await r.drive(id)
    const tries = (): number => r.sent("PATCH", "/api/session/" + next).length
    const failed = `session ${id}: its successor could not be swept after reloadFailed`
    eq([tries(), logged(r, failed), r.state(id).cause, r.state(id).reloadFailed], [1, 1, null, true], label + ": the archive's PATCH, its log line, cause and reloadFailed")
    await r.allowed("shell", { command: "echo x" }, id)
    r.clock += 600000
    await r.drive(id)
    eq([tries(), logged(r, failed), r.state(id).cause], [2, 2, null], label + ": retried by the next drive")
    expect(typeof r.sessions.get(next).time?.archived !== "number", label + ": the successor archived while the PATCH fails")
    r.onSend = null
    await r.drive(id)
    eq([tries(), logged(r, `session ${id}: reloadFailed holds, so its successor ${next} (no step after a succession prompt) is archived`)], [3, 1], label + ": archived once the PATCH holds")
    await r.drive(id)
    await r.drive(id)
    eq([tries(), r.state(id).cause, r.state(id).reloadFailed, r.updates.length, r.sent("PATCH", "/api/session/" + id).length], [3, null, true, 0, 0], label + ": once confirmed: PATCHes, cause, reloadFailed, metadata writes, the predecessor's PATCHes")
    expect(typeof r.sessions.get(next).time?.archived === "number" && typeof r.sessions.get(id).time?.archived !== "number", label + ": the successor archived, the predecessor live")
    await r.allowed("shell", { command: "echo x" }, id)
  }
})

test("succession review m4: the third create's POST fails but its session landed: the read after it finds it, no successor-create, the successor is prompted", async () => {
  const id = "m4c"
  const r = await atLine({ id })
  wroteAndEnded(r, id)
  const next = successorIdOf("repo", id, 2)
  let n = 0
  r.onSend = async (method: string, _path: string, body: any) => {
    if (method !== "POST") return undefined
    if (++n === 3) r.sessions.set(body.id, { id: body.id, metadata: { ...body.metadata }, location: { ...body.location }, time: { created: r.clock, updated: r.clock } })
    return json({ error: "the answer was lost" }, 500)
  }
  await r.drive(id)
  await r.drive(id)
  eq([posts(r).length, r.sessions.has(next), r.state(id).cause], [2, false, "line"], "after 2 failed creates")
  await r.drive(id)
  eq([posts(r).length, metaOf(r, id).reloadFailed, r.state(id).cause, r.state(id).reloadFailed], [3, undefined, "line", false], "after the third create landed")
  eq(promptsTo(r, next).map((s: any) => s.id), [steerIdOf(next, "succession")], "the successor's prompt")
  expect(logged(r, `session ${id}: successor ${next} exists after its last create attempt`) === 1, "logs: " + r.logs.join(" | "))
})

test("succession review m5: a hook write then an execution end with every predecessor read failing start successor-create's clock: nothing before the wait from the end, successor-create at it, never no-handoff", async () => {
  const id = "m5h"
  const r = await atLine({ id, failureWaitMs: 1000 })
  const next = successorIdOf("repo", id, 2)
  stall(r, id, next, "the predecessor", true)
  r.clock = 1500
  await r.after(id)
  await r.end(id)
  await stalledDecides(r, id, next, "the predecessor", 1500, "successor-create", "the hooks' trigger")
  eq([posts(r).length, logged(r, "unblocked: the reload failed (no-handoff")], [0, 0], "creates and no-handoff")
})

test("succession review M4: a session at its line read as a non-orchestrator (by a check or a drive) loses its state and block with one log line; its tools are no longer refused", async () => {
  for (const how of ["check", "drive"]) {
    const id = "m4r" + how
    const r = await atLine({ id })
    await r.refused("shell", { command: "echo x" }, "context line", id)
    r.sessions.get(id).metadata = { ...metaOf(r, id), role: "worker", runDir: "/x/run" }
    if (how === "check") await r.check(id)
    else await r.drive(id)
    eq(r.state(id), null, how + ": the state")
    await r.allowed("shell", { command: "echo x" }, id)
    await r.check(id)
    await r.drive(id)
    await r.allowed("shell", { command: "echo x" }, id)
    eq([r.state(id), logged(r, `session ${id}: no longer reads as an orchestrator, so its block (line) and state are dropped`), r.steers.length], [null, 1, 1], how + ": the state, the log line and steers")
  }
})

// ---- P3-13 fix 3: the shared succession marks (M1'), the R4 sweep (n1, n3), the archive straight after a seen step (n5) ----

const isArchived = (r: any, id: string): boolean => typeof r.sessions.get(id)?.time?.archived === "number"
const sweptLine = (id: string, next: string): string => `session ${id}: reloadFailed holds, so its successor ${next} (no step after a succession prompt) is archived`
const keptLine = (id: string, next: string): string =>
  `session ${id}: its successor ${next} already took a step after its prompt, so it is kept: two orchestrators may be live, ${id} (reloadFailed, unblocked) and ${next}`
const sweepFailed = (id: string): string => `session ${id}: its successor could not be swept after reloadFailed`
// Every read of the predecessor `id` by `r` failing (on) or answering (off): ctx.session.get and its GET fallback.
const predecessorReads = (r: any, id: string, on: boolean): void => {
  r.getThrows = on
  if (on) r.getFails.add(id); else r.getFails.delete(id)
}
// The predecessor at its line, the trigger from the hooks at the clock, the successor created and its prompt listed.
const prompted = async (id: string, o: LineOpts = {}): Promise<{ r: any; next: string }> => {
  const r = await atLine({ id, ...o })
  await r.after(id)
  await r.end(id)
  await r.drive(id)
  const next = successorIdOf("repo", id, 2)
  eq([posts(r).length, promptsTo(r, next).length, delivered(r, next)], [1, 1, 1], id + ": created and prompted")
  return { r, next }
}

test("succession review M1' a: once one instance saw the successor's step, a fresh one after a reload, its own reads failing past twice the wait, decides no successor-first-step and archives once the reads answer; the instance that drove before the step (older, #291) does nothing", async () => {
  const id = "m1an"
  // The first instance drove while the successor had no step: its own view has the successor's clock (1000).
  const { r: o, next } = await prompted(id, { failureWaitMs: 1000 })
  // #291: the instance that sees the step is set up after it (a reload) and its hook (this check) fires before either
  // drives, so the first one is superseded.
  const r = await fresh(o, { failureWaitMs: 1000 })
  await r.check(id)
  successorStep(r, next)
  r.onSend = async (method: string, path: string) => method === "PATCH" && path === "/api/session/" + id ? json({ error: "boom" }, 500) : undefined
  r.clock = 1500
  await r.drive(id)
  eq([metaOf(r, id).reloadFailed, r.state(id).cause, r.state(id).done], [undefined, "line", false], "the instance that saw the step, after its failed archive")
  // The instance that drove before the step: superseded (the newer one's check fired), its drive (reads failing) does nothing.
  predecessorReads(o, id, true)
  o.clock = 2500
  await noDrive(o, id, "the instance that drove before the step")
  eq([o.state(id).cause, o.state(id).reloadFailed, metaOf(o, id).reloadFailed], ["line", false, undefined], "the instance that drove before the step, past twice the wait")
  await o.refused("shell", { command: "echo x" }, "context line", id)
  predecessorReads(o, id, false)
  // A fresh instance after a reload (its own state never saw anything).
  const p = await fresh(r, { failureWaitMs: 1000 })
  await p.check(id)
  predecessorReads(p, id, true)
  p.clock = 3500
  await p.drive(id)
  eq([p.state(id).cause, p.state(id).reloadFailed, metaOf(p, id).reloadFailed], ["line", false, undefined], "the reloaded instance: past twice the wait with its reads failing")
  expect(logged(p, `session ${id}: the succession's step failed`) >= 1, "the reloaded instance: the failed drive is not logged: " + p.logs.join(" | "))
  await p.refused("shell", { command: "echo x" }, "context line", id)
  predecessorReads(p, id, false)
  eq(logged(r, "unblocked: the reload failed") + logged(o, "unblocked: the reload failed") + logged(p, "unblocked: the reload failed"), 0, "an R4 in any instance")
  await p.drive(id)
  eq([p.state(id).done, metaOf(p, id).reloadFailed, isArchived(p, id), isArchived(p, next)], [true, undefined, true, false], "the reloaded instance archives the predecessor once its reads answer; the successor live")
})

test("succession review M1' b: a failed drive past successor-first-step's wait re-reads the successor's messages: a step after its prompt decides nothing (the archive follows); a failed step decides at the wait; that read failing too decides nothing before twice the wait", async () => {
  // A step listed just before the predecessor's reads fail.
  const { r, next } = await prompted("m1b1", { failureWaitMs: 1000 })
  successorStep(r, next)
  predecessorReads(r, "m1b1", true)
  for (const at of [2000, 3500]) {
    r.clock = at
    await r.drive("m1b1")
    eq([r.state("m1b1").cause, r.state("m1b1").reloadFailed, metaOf(r, "m1b1").reloadFailed], ["line", false, undefined], "a step in the re-read, at " + String(at))
  }
  eq(logged(r, `session m1b1: successor-first-step is not decided: its successor ${next} took a step after its prompt`), 1, "the re-read's log line (then the seen step skips it)")
  predecessorReads(r, "m1b1", false)
  await r.drive("m1b1")
  eq([r.state("m1b1").done, isArchived(r, "m1b1"), isArchived(r, next), metaOf(r, "m1b1").reloadFailed], [true, true, false, undefined], "archived once the reads answer")
  // A failed step in the re-read: decided at the wait.
  const f = await prompted("m1b2", { failureWaitMs: 1000 })
  successorStep(f.r, f.next, { finish: "error" })
  predecessorReads(f.r, "m1b2", true)
  f.r.clock = 2000
  await f.r.drive("m1b2")
  eq([f.r.state("m1b2").cause, f.r.state("m1b2").reloadFailed], [null, true], "a failed step in the re-read: decided at the wait")
  // The successor's messages failing too: nothing at 1x the wait, nor a moment before 2x; successor-first-step at 2x.
  const g = await prompted("m1b3", { failureWaitMs: 1000 })
  predecessorReads(g.r, "m1b3", true)
  g.r.readMessages = async (x: string) => {
    if (x === g.next) throw new Error("the successor's read failed")
    return (g.r.msgs.get(x) ?? []).map((m: any) => ({ ...m }))
  }
  for (const at of [2000, 2999]) {
    g.r.clock = at
    await g.r.drive("m1b3")
    eq([g.r.state("m1b3").cause, g.r.state("m1b3").reloadFailed], ["line", false], "the re-read failing, at " + String(at))
  }
  eq(logged(g.r, `session m1b3: successor-first-step is not decided: whether its successor ${g.next} took a step could not be read`), 2, "the undecided log lines")
  g.r.clock = 3000
  await g.r.drive("m1b3")
  eq([g.r.state("m1b3").cause, g.r.state("m1b3").reloadFailed], [null, true], "the re-read failing: decided at twice the wait")
  expect(logged(g.r, "session m1b3: unblocked: the reload failed (successor-first-step") === 1, "the unblock: " + g.r.logs.join(" | "))
  predecessorReads(g.r, "m1b3", false)
  g.r.readMessages = null
  // #303: 1 s after the decision, inside the sweep's deadline (2x the wait), so the sweep archives.
  g.r.clock = 4000
  await g.r.drive("m1b3")
  eq(metaOf(g.r, "m1b3").reloadFailed, { at: new Date(3000).toISOString(), cause: "successor-first-step" }, "reloadFailed once the reads answer")
  eq([isArchived(g.r, g.next), isArchived(g.r, "m1b3"), logged(g.r, sweptLine("m1b3", g.next))], [true, false, 1], "the sweep archives the successor, never the predecessor")
})

test("succession review n1: a check that reads reloadFailed (another instance's) kicks a drive that sweeps the prompted successor without a step; a failed archive is retried by the next drive until confirmed", async () => {
  const id = "n1c"
  const { r, next } = await prompted(id)
  r.onSend = async (method: string, path: string) => method === "PATCH" && path === "/api/session/" + next ? json({ error: "boom" }, 500) : undefined
  reloadFailedBy(r, id)
  await r.check(id)
  await sleep(20)
  await settle()
  const tries = (): number => r.sent("PATCH", "/api/session/" + next).length
  expect(tries() >= 1, "the check's drive sent no archive of the successor: " + r.logs.join(" | "))
  eq([r.state(id).cause, r.state(id).reloadFailed, logged(r, `session ${id}: its metadata says reloadFailed, so it is no longer held at its line`)], [null, true, 1], "the check: cause, reloadFailed, its log line")
  await r.allowed("shell", { command: "echo x" }, id)
  r.onSend = null
  const before = tries()
  await r.drive(id)
  eq([tries(), isArchived(r, next), isArchived(r, id), logged(r, sweptLine(id, next))], [before + 1, true, false, 1], "the next drive archives the successor (confirmed)")
  await r.drive(id)
  eq(tries(), before + 1, "PATCHes once confirmed")
})

test("succession review n1: the scan of an instance without a state drives a pending sweep although the predecessor's metadata says reloadFailed; it archives the successor the first instance could not", async () => {
  const id = "n1s"
  const { r, next } = await prompted(id)
  r.onSend = async (method: string, path: string) => method === "PATCH" && path === "/api/session/" + next ? json({ error: "boom" }, 500) : undefined
  reloadFailedBy(r, id)
  await r.drive(id)
  eq([r.sent("PATCH", "/api/session/" + next).length, logged(r, sweepFailed(id)), isArchived(r, next)], [1, 1, false], "the first instance's failed sweep")
  const q = await make({ share: r })
  q.serveSessions()
  await q.api.scan()
  await sleep(20)
  await settle()
  eq([q.sent("PATCH", "/api/session/" + next).length, isArchived(q, next), logged(q, sweptLine(id, next))], [1, true, 1], "the scan's drive: the successor's PATCH, archived, its log line")
  eq([q.state(id), q.sent("PATCH", "/api/session/" + id).length, isArchived(q, id)], [null, 0, false], "the predecessor: no state, never archived")
})

test("succession review n3: this instance's own successor-create (the successor's GET failing past the trigger's wait) sweeps the unprompted successor another instance created: retried while its GET fails, archived (confirmed) once it answers", async () => {
  const id = "n3c"
  const r = await atLine({ id, failureWaitMs: 1000 })
  const next = addSuccessor(r, id)
  r.getFails.add(next)
  r.clock = 1500
  await r.after(id)
  await r.end(id)
  await r.drive(id)
  r.clock = 2499
  await r.drive(id)
  eq([r.state(id).cause, metaOf(r, id).reloadFailed], ["line", undefined], "a moment before the wait")
  r.clock = 2500
  await r.drive(id)
  eq([r.state(id).cause, metaOf(r, id).reloadFailed?.cause], [null, "successor-create"], "successor-create at the wait")
  const tries = (): number => r.sent("PATCH", "/api/session/" + next).length
  eq([tries(), logged(r, sweepFailed(id))], [0, 1], "the sweep failing at the decision")
  r.clock = 3000
  await r.drive(id)
  eq([tries(), logged(r, sweepFailed(id)), isArchived(r, next)], [0, 2, false], "retried by the next drive")
  r.getFails.delete(next)
  await r.drive(id)
  eq([tries(), isArchived(r, next), logged(r, sweptLine(id, next))], [1, true, 1], "archived once its GET answers")
  await r.drive(id)
  eq([tries(), promptsTo(r, next).length, isArchived(r, id), posts(r).length], [1, 0, false, 0], "afterwards: PATCHes, prompts, the predecessor archived, creates")
  await r.allowed("shell", { command: "echo x" }, id)
})

test("succession review n3: this instance's own no-handoff (at twice the wait, the successor's GET failing) sweeps: retried while the GET fails, then settled by a 404 (nothing archived) or the successor archived", async () => {
  for (const exists of [false, true]) {
    const id = exists ? "n3hs" : "n3hn"
    const r = await atLine({ id, failureWaitMs: 1000 })
    const next = successorIdOf("repo", id, 2)
    if (exists) addSuccessor(r, id)
    r.getFails.add(next)
    r.clock = 3000
    await r.drive(id)
    eq([r.state(id).cause, metaOf(r, id).reloadFailed?.cause], [null, "no-handoff"], exists + ": no-handoff at twice the wait")
    r.clock = 3100
    await r.drive(id)
    const tries = (): number => r.sent("PATCH", "/api/session/" + next).length
    eq([tries(), logged(r, sweepFailed(id))], [0, 2], exists + ": the sweep failing, retried")
    r.getFails.delete(next)
    await r.drive(id)
    await r.drive(id)
    if (exists) {
      eq([tries(), isArchived(r, next), logged(r, sweptLine(id, next))], [1, true, 1], "exists: archived (confirmed), once")
    } else {
      eq([tries(), logged(r, `session ${id}: reloadFailed holds and its successor ${next} does not exist (404), so none is swept`)], [0, 1], "absent: settled by the 404, once")
    }
    eq([logged(r, sweepFailed(id)), isArchived(r, id)], [2, false], exists + ": no failure after it settled, the predecessor live")
  }
})

test("succession review n3: this instance's own successor-first-step (no step in time) sweeps the prompted successor: its archive failing is retried until the successor takes a step after its prompt: then kept, the log naming both", async () => {
  const id = "n3f"
  const { r, next } = await prompted(id, { failureWaitMs: 1000 })
  r.onSend = async (method: string, path: string) => method === "PATCH" && path === "/api/session/" + next ? json({ error: "boom" }, 500) : undefined
  r.clock = 2000
  await r.drive(id)
  eq([r.state(id).cause, metaOf(r, id).reloadFailed?.cause], [null, "successor-first-step"], "decided at the wait")
  const tries = (): number => r.sent("PATCH", "/api/session/" + next).length
  eq(tries(), 1, "the sweep's archive at the decision")
  await r.drive(id)
  eq([tries(), logged(r, sweepFailed(id))], [2, 2], "retried by the next drive")
  successorStep(r, next)
  await r.drive(id)
  eq([tries(), logged(r, keptLine(id, next))], [2, 1], "a step after its prompt: kept, the log names both")
  r.onSend = null
  await r.drive(id)
  eq([tries(), isArchived(r, next), isArchived(r, id), logged(r, keptLine(id, next))], [2, false, false, 1], "settled: no archive of either")
})

test("succession review n5: once the successor's step after its prompt was seen, each drive goes straight to the archive: no message read of the predecessor or the successor, in this instance or another; done once the archive holds", async () => {
  const id = "n5a"
  const { r, next } = await prompted(id, { failureWaitMs: 1000 })
  successorStep(r, next)
  r.onSend = async (method: string, path: string) => method === "PATCH" && path === "/api/session/" + id ? json({ error: "boom" }, 500) : undefined
  await r.drive(id)
  const archiveTries = (): number => r.sent("PATCH", "/api/session/" + id).length
  eq([archiveTries(), r.state(id).done], [1, false], "the step seen, its archive failing")
  const reads = r.reads.length
  r.clock = 5000
  await r.drive(id)
  await r.drive(id)
  eq([r.reads.length, archiveTries(), r.state(id).cause, metaOf(r, id).reloadFailed], [reads, 3, "line", undefined], "two more drives: message reads, archive tries, cause, reloadFailed")
  const q = await fresh(r)
  await q.check(id)
  const own = q.reads.length
  await q.drive(id)
  eq([q.reads.length, q.sent("PATCH", "/api/session/" + id).length, q.state(id).done, isArchived(q, id)], [own, 1, true, true], "another instance: message reads, its archive, done")
  // #291: the first instance is superseded (set up before q, and q's check fired): its drive does nothing.
  await noDrive(r, id, "the first instance after the reload")
  eq([r.reads.length, archiveTries(), isArchived(r, next)], [reads, 3, false], "the first instance: no read, no archive try, the successor live")
})

// ---- P3-13 fix 4: the succession's decided R4 {cause, at} shared beside the sweep mark, adopted by every instance ----

// A's decision: successor-first-step at 2000.
const A_AT = new Date(2000).toISOString()
const A_FAILED = { at: A_AT, cause: "successor-first-step" }
// The unblock of an instance that adopted the succession's decided cause and time.
const adoptedLine = (id: string, cause = "successor-first-step", at = A_AT): string => `session ${id}: unblocked: the reload failed (${cause}: decided for this succession at ${at})`
// A's metadata write (ctx.session.update, then PATCH {metadata}) failing; with archiveFails also its PATCH of `next`.
const failingWrite = (r: any, id: string, next = "", archiveFails = false): void => {
  r.updateFail = "update failed"
  r.onSend = async (method: string, path: string, body: any) =>
    method === "PATCH" && ((path === "/api/session/" + id && isObj(body?.metadata)) || (archiveFails && path === "/api/session/" + next)) ? json({ error: "boom" }, 500) : undefined
}
// The predecessor prompted its successor (no step); B (another instance, unless withB is false) checked it at its line;
// A decides successor-first-step at 2000 and its reloadFailed write fails (and its archive of the successor too with
// archiveFails), so the decision is only in the shared marks. #291: an instance is superseded once a newer one's hook
// fired, so with B, A is an instance set up after B (a reload after B's check) whose check fires before any drive: B's
// hooks still run, its drives do nothing.
const decidedByA = async (id: string, archiveFails = false, withB = true): Promise<{ r: any; next: string; b: any }> => {
  const p = await prompted(id, { failureWaitMs: 1000 })
  const next = p.next
  let b: any = null
  let r = p.r
  if (withB) {
    b = await fresh(p.r, { failureWaitMs: 1000 })
    await b.check(id)
    eq(b.state(id)?.cause, "line", id + ": B at its line")
    r = await fresh(p.r, { failureWaitMs: 1000 })
    await r.check(id)
    eq(r.state(id)?.cause, "line", id + ": A at its line")
  }
  failingWrite(r, id, next, archiveFails)
  r.clock = 2000
  await r.drive(id)
  eq([r.state(id).cause, r.state(id).reloadFailed, metaOf(r, id).reloadFailed], [null, true, undefined], id + ": A unblocked, its write failed")
  expect(logged(r, `session ${id}: ctx.session.update failed`) === 1, id + ": A's log: " + r.logs.join(" | "))
  return { r, next, b }
}
// The drives a guard or a check kicked, run out.
const kicked = async (): Promise<void> => { await sleep(20); await settle() }
// #291: what an instance asked or sent so far (its message reads, ctx.session.get, the server seam, the send seam,
// ctx.session.update, its steers).
const footprint = (x: any): number[] => [x.reads.length, x.gets, x.paths.length, x.sends.length, x.updates.length, x.steers.length]
// #291: a drive of a superseded instance (a newer one's hook fired): it reads, sends and writes nothing.
const noDrive = async (x: any, id: string, label: string): Promise<void> => {
  const before = footprint(x)
  await x.drive(id)
  eq(footprint(x), before, label + ": the older instance's drive (reads, gets, server, sends, updates, steers)")
}

test("succession review edge: instance A's reloadFailed write keeps failing while B (older, #291) holds the predecessor at its line: B is unblocked at once with A's cause and time (its tool guard, no drive), its drives do nothing and it decides no cause of its own; A's pending sweep never blocks B; A writes its {cause, at} and settles its sweep once its calls answer", async () => {
  for (const successorRead of ["answers", "fails"]) {
    const id = successorRead === "answers" ? "edga" : "edgf"
    const fails = successorRead === "fails"
    // "fails": A's archive of the successor fails too (the sweep stays pending).
    const { r, next, b } = await decidedByA(id, fails)
    expect(logged(r, `session ${id}: the succession's step failed`) >= 1, successorRead + ": A's failed drive is not logged: " + r.logs.join(" | "))
    if (fails) {
      eq([logged(r, sweepFailed(id)), isArchived(r, next)], [1, false], "fails: A's sweep failed in its own drive")
    } else {
      eq([isArchived(r, next), logged(r, sweptLine(id, next))], [true, 1], "answers: A's own drive swept (archived) the successor while its write failed")
    }
    // B's next tool call, no drive of B before it.
    await b.allowed("shell", { command: "echo x" }, id)
    eq([b.state(id).cause, b.state(id).reloadFailed, logged(b, adoptedLine(id))], [null, true, 1], successorRead + ": B unblocked at once with A's cause and time")
    await kicked()
    eq([metaOf(b, id).reloadFailed, b.updates.length], [undefined, 0], successorRead + ": B's guard's drive writes nothing (B is superseded)")
    for (const at of [2000, 3000, 3500]) {
      b.clock = at
      await noDrive(b, id, successorRead + ": B's drive at " + String(at))
      eq([b.state(id).cause, b.state(id).reloadFailed], [null, true], successorRead + ": B after a drive at " + String(at))
      await b.allowed("shell", { command: "echo x" }, id)
    }
    eq([logged(b, sweepFailed(id)), b.sent("PATCH", "/api/session/" + next).length], [0, 0], successorRead + ": B neither sweeps nor archives")
    eq([logged(b, "unblocked: the reload failed"), logged(b, "(successor-create"), logged(b, "(no-handoff")], [1, 0, 0], successorRead + ": one unblock in B, no second cause")
    // A's calls answer: its next drive (inside the sweep's deadline, #303) writes its {cause, at} and settles the sweep.
    r.updateFail = null
    r.onSend = null
    r.clock = 3000
    await r.drive(id)
    eq([metaOf(r, id).reloadFailed, isArchived(r, id), r.state(id).reloadFailed, isArchived(r, next), logged(r, sweptLine(id, next))], [A_FAILED, false, true, true, 1], successorRead + ": A's {cause, at} written, the successor archived once, the predecessor live")
    eq([b.state(id).cause, b.state(id).reloadFailed], [null, true], successorRead + ": B still unblocked")
  }
})

test("R4 shared read: B (older, #291), holding the predecessor at its line, its reads of the predecessor failing past twice B's wait: its drive does nothing (no read, no cause of its own); its next tool call adopts A's cause and time; A's {cause, at} written by A once its write answers", async () => {
  const id = "r4sr"
  const { r, b } = await decidedByA(id)
  predecessorReads(b, id, true)
  b.clock = 3500
  await noDrive(b, id, "B's drive with the predecessor's reads failing")
  eq([b.state(id).cause, b.state(id).reloadFailed, metaOf(b, id).reloadFailed, logged(b, "unblocked: the reload failed")], ["line", false, undefined, 0], "B after its drive: no cause decided, nothing adopted by a drive")
  await b.allowed("shell", { command: "echo x" }, id)
  eq([b.state(id).cause, b.state(id).reloadFailed, logged(b, adoptedLine(id)), logged(b, "unblocked: the reload failed")], [null, true, 1, 1], "B's one unblock (its guard), with A's cause and time")
  predecessorReads(b, id, false)
  r.updateFail = null
  r.onSend = null
  r.clock = 3000
  await r.drive(id)
  eq([metaOf(r, id).reloadFailed, b.updates.length, logged(b, "(successor-create") + logged(b, "(no-handoff")], [A_FAILED, 0, 0], "A's {cause, at} written by A; B wrote nothing, no second cause")
})

test("R4 shared sweep: A's own reloadFailed write failing still sweeps in the same drive: a stepless prompted successor (successor-first-step) or an unprompted one (successor-create) archived and confirmed; the write follows once it succeeds", async () => {
  // A successor prompted without a step: successor-first-step at 2000.
  const s = "r4ss"
  const p = await prompted(s, { failureWaitMs: 1000 })
  failingWrite(p.r, s)
  p.r.clock = 2000
  await p.r.drive(s)
  eq([p.r.state(s).cause, p.r.state(s).reloadFailed, metaOf(p.r, s).reloadFailed], [null, true, undefined], "stepless: A unblocked, its write failed")
  const tries = (r: any, next: string): number => r.sent("PATCH", "/api/session/" + next).length
  eq([tries(p.r, p.next), isArchived(p.r, p.next), logged(p.r, sweptLine(s, p.next))], [1, true, 1], "stepless: archived in the same drive")
  await p.r.drive(s)
  eq([tries(p.r, p.next), metaOf(p.r, s).reloadFailed], [1, undefined], "stepless: the next drive (the write failing) sends no archive again")
  p.r.updateFail = null
  p.r.onSend = null
  await p.r.drive(s)
  eq([metaOf(p.r, s).reloadFailed, isArchived(p.r, s)], [A_FAILED, false], "stepless: the write once it succeeds, the predecessor live")
  // A successor another instance created (never prompted): successor-create at the trigger's wait, the successor's GET
  // failing until the first read at the wait.
  const u = "r4su"
  const r = await atLine({ id: u, failureWaitMs: 1000 })
  const next = addSuccessor(r, u)
  let failNext = true
  r.getFails = {
    has: (x: string): boolean => {
      if (x !== next || !failNext) return false
      if (r.clock >= 2500) failNext = false
      return true
    },
    add: (): void => undefined,
    delete: (): void => undefined,
  }
  r.clock = 1500
  await r.after(u)
  await r.end(u)
  await r.drive(u)
  eq([r.state(u).cause, r.state(u).reloadFailed], ["line", false], "unprompted: before the wait")
  failingWrite(r, u)
  r.clock = 2500
  await r.drive(u)
  eq([r.state(u).cause, r.state(u).reloadFailed, metaOf(r, u).reloadFailed], [null, true, undefined], "unprompted: successor-create, its write failed")
  eq([tries(r, next), isArchived(r, next), logged(r, sweptLine(u, next)), promptsTo(r, next).length], [1, true, 1, 0], "unprompted: archived in the same drive, never prompted")
  r.updateFail = null
  r.onSend = null
  await r.drive(u)
  eq([metaOf(r, u).reloadFailed, isArchived(r, u)], [{ at: new Date(2500).toISOString(), cause: "successor-create" }, false], "unprompted: the write once it succeeds")
})

test("R4 shared check: B's check (B older, #291) of the predecessor over its line, while A's decided cause is only in the shared marks (its write failing), adopts it: B not at its line again, no line steer, its tools allowed; the drive the check kicked does nothing, A's next drive writes A's {cause, at}", async () => {
  const id = "r4sc"
  const { r, b } = await decidedByA(id)
  const steers = promptsTo(b, id).length
  await b.check(id)
  eq([b.state(id).cause, b.state(id).reloadFailed, logged(b, adoptedLine(id))], [null, true, 1], "B's check adopted A's cause")
  await kicked()
  eq([metaOf(b, id).reloadFailed, b.updates.length], [undefined, 0], "the check's drive (B superseded) wrote nothing")
  r.updateFail = null
  r.onSend = null
  await r.drive(id)
  eq(metaOf(b, id).reloadFailed, A_FAILED, "A's next drive wrote A's {cause, at}")
  await b.check(id)
  eq([b.state(id).cause, promptsTo(b, id).length, logged(b, "unblocked: the reload failed")], [null, steers, 1], "a later check: not at its line, no steer, one unblock")
  await b.allowed("shell", { command: "echo x" }, id)
})

test("R4 shared reload: a fresh instance after a reload, while A's decided cause is only in the shared marks (its write failing), adopts it: its check and a tool call (with or without a check first) allowed, reloadFailed, A's {cause, at} written once", async () => {
  const id = "r4sl"
  const { r } = await decidedByA(id, false, false)
  const p = await fresh(r, { failureWaitMs: 1000 })
  await p.check(id)
  eq([p.state(id).cause, p.state(id).reloadFailed], [null, true], "the reloaded instance's check")
  await p.allowed("shell", { command: "echo x" }, id)
  // Another one, its first contact a tool call (the guard's own check).
  const q = await fresh(r, { failureWaitMs: 1000 })
  await q.allowed("shell", { command: "echo x" }, id)
  eq([q.state(id).cause, q.state(id).reloadFailed], [null, true], "the instance whose first contact is a tool call")
  await kicked()
  eq([metaOf(p, id).reloadFailed, p.updates.length + q.updates.length], [A_FAILED, 1], "A's {cause, at} written once")
  eq([logged(p, "(successor-create"), logged(q, "(successor-create"), logged(p, "(no-handoff"), logged(q, "(no-handoff")], [0, 0, 0, 0], "no second cause")
})

test("R4 shared failing sweep: A's sweep of the successor (its archive PATCH failing) never blocks A or B (older, #291, its drives doing nothing): unblocked with A's cause at each drive (2.5 s, 3 s, 3.5 s: inside the sweep's deadline, #303), sweepFailed logged and retried, settled (archived) once the PATCH answers", async () => {
  const id = "r4sf"
  const { r, next, b } = await decidedByA(id, true)
  // A's metadata write answers from here; its archive of the successor keeps failing.
  r.updateFail = null
  r.onSend = async (method: string, path: string) => method === "PATCH" && path === "/api/session/" + next ? json({ error: "boom" }, 500) : undefined
  await b.allowed("shell", { command: "echo x" }, id)
  const tries = (): number => r.sent("PATCH", "/api/session/" + next).length
  let n = 1
  for (const at of [2500, 3000, 3500]) {
    n++
    r.clock = at
    await r.drive(id)
    eq([r.state(id).cause, r.state(id).reloadFailed, logged(r, sweepFailed(id)), tries(), isArchived(r, next)], [null, true, n, n, false], "A's drive at " + String(at))
    b.clock = at
    await noDrive(b, id, "B at " + String(at))
    eq([b.state(id).cause, b.state(id).reloadFailed], [null, true], "B at " + String(at))
    await b.allowed("shell", { command: "echo x" }, id)
  }
  eq([metaOf(r, id).reloadFailed, logged(b, adoptedLine(id)), logged(b, "unblocked: the reload failed"), logged(r, "unblocked: the reload failed")], [A_FAILED, 1, 1, 1], "A's {cause, at} written by A, one unblock in each")
  r.onSend = null
  await r.drive(id)
  eq([tries(), isArchived(r, next), logged(r, sweptLine(id, next)), r.state(id).cause], [n + 1, true, 1, null], "settled once the PATCH answers")
  await r.drive(id)
  eq([tries(), isArchived(r, id), b.sent("PATCH").length], [n + 1, false, 0], "no archive once settled, the predecessor live, none by B")
})

test("R4 shared abandon: after a drive's abandon read reloadFailed {at, cause} (another instance's) from the metadata, B (older, #291; its drives do nothing, its predecessor reads failing past twice its wait) adopts that cause and at in its tool guard, and decides no R4 of its own: no write of another", async () => {
  const id = "r4sa"
  const p = await prompted(id, { failureWaitMs: 1000 })
  const next = p.next
  const b = await fresh(p.r, { failureWaitMs: 1000 })
  await b.check(id)
  eq(b.state(id)?.cause, "line", "B at its line")
  // #291: A, the instance that drives, is set up after B and its check (a hook) fires before B is asked to drive.
  const r = await fresh(p.r, { failureWaitMs: 1000 })
  await r.check(id)
  const written = { at: new Date(1200).toISOString(), cause: "no-handoff" }
  const s = r.sessions.get(id)
  s.metadata = { ...s.metadata, reloadFailed: written }
  r.clock = 1200
  await r.drive(id)
  eq([r.state(id).cause, r.state(id).reloadFailed, isArchived(r, next)], [null, true, true], "A's abandon: unblocked, the successor swept")
  predecessorReads(b, id, true)
  b.clock = 3500
  await noDrive(b, id, "B's drive with its reads failing")
  await b.allowed("shell", { command: "echo x" }, id)
  eq([b.state(id).cause, b.state(id).reloadFailed, logged(b, adoptedLine(id, "no-handoff", written.at))], [null, true, 1], "B unblocked with the cause and at abandon read")
  predecessorReads(b, id, false)
  b.clock = 4000
  await noDrive(b, id, "B's drive at 4000")
  r.clock = 4000
  await r.drive(id)
  await r.drive(id)
  const metadataWrites = (x: any): number => x.updates.length + x.sends.filter((m: any) => m.method === "PATCH" && m.path === "/api/session/" + id && isObj(m.body?.metadata)).length
  eq([metaOf(b, id).reloadFailed, metadataWrites(r), metadataWrites(b), metadataWrites(p.r)], [written, 0, 0, 0], "the metadata keeps the cause and at abandon read; no write")
})

test("R4 shared guard: once A decided (its write failing), B's tool guard (execute.before; B older, #291) lets the next tool through with no drive or check in between, and every later one; the guard's drive does nothing, A's next drive writes", async () => {
  const id = "r4sg"
  const { r, b } = await decidedByA(id)
  await b.allowed("shell", { command: "echo x" }, id)
  await b.allowed("write", { filePath: "/elsewhere/x.md", content: "x" }, id)
  eq([b.state(id).cause, b.state(id).reloadFailed, logged(b, adoptedLine(id))], [null, true, 1], "B after the guard")
  await kicked()
  eq([metaOf(b, id).reloadFailed, b.updates.length], [undefined, 0], "the guard's drive (B superseded) wrote nothing")
  r.updateFail = null
  r.onSend = null
  await r.drive(id)
  eq(metaOf(b, id).reloadFailed, A_FAILED, "A's next drive wrote A's {cause, at}")
  await b.allowed("shell", { command: "echo y" }, id)
})

// ---- idempotence and resumption ----

test("idempotence: two instances sharing globalThis's drive chain create one successor, prompt once and archive once, even with a slow create; the older one's drives do nothing (#291)", async () => {
  const r = await atLine({ id: "idm" })
  wroteAndEnded(r, "idm")
  const q = await fresh(r)
  // #291: q is set up after r and its check (a hook) fires before either drives: r is superseded.
  await q.check("idm")
  const gate = deferred<void>()
  q.onSend = async (method: string) => { if (method === "POST") await gate.promise; return undefined }
  const before = footprint(r)
  const a = r.api.drive("idm")
  const b = q.api.drive("idm")
  const c = q.api.drive("idm")
  await settle()
  await sleep(20)
  gate.resolve()
  await Promise.all([a, b, c])
  await settle()
  const next = successorIdOf("repo", "idm", 2)
  eq([posts(r, q).length, promptsTo(r, next).length + promptsTo(q, next).length], [1, 1], "creates and prompts by both")
  successorStep(r, next)
  await Promise.all([r.drive("idm"), q.drive("idm"), r.drive("idm"), q.drive("idm")])
  eq(archives(r, q).length, 1, "archives by both")
  eq([footprint(r), r.state("idm").done, q.state("idm").done], [before, false, true], "the older instance asked and sent nothing (its own state not done); the newer one done")
})

test("resume: a reloaded instance at each step of the succession goes on from the server's state and repeats no step", async () => {
  const r = await atLine({ id: "rsm" })
  wroteAndEnded(r, "rsm")
  const next = successorIdOf("repo", "rsm", 2)
  // Nothing created yet.
  const q1 = await fresh(r)
  await q1.check("rsm")
  await q1.drive("rsm")
  eq([posts(q1).length, promptsTo(q1, next).length, q1.steers.length], [1, 1, 1], "the first reload: creates, prompts, all steers")
  // Created and prompted (listed): nothing again.
  const q2 = await fresh(r)
  await q2.check("rsm")
  await q2.drive("rsm")
  eq([q2.sends.length, q2.steers.length], [0, 0], "the second reload: sends and steers")
  // The successor's first step: archived.
  successorStep(r, next)
  const q3 = await fresh(r)
  await q3.check("rsm")
  await q3.drive("rsm")
  eq([posts(q3).length, promptsTo(q3, next).length, archives(q3).length, q3.state("rsm").done], [0, 0, 1, true], "the third reload")
  // Archived: done at once.
  const q4 = await fresh(r)
  await q4.check("rsm")
  await q4.drive("rsm")
  eq([q4.sends.length, q4.state("rsm").done], [0, true], "the fourth reload")
  // Created but never prompted (the instance died between): the reload prompts, never creates.
  const p = await atLine({ id: "rsm2" })
  wroteAndEnded(p, "rsm2")
  const next2 = successorIdOf("repo", "rsm2", 2)
  p.sessions.set(next2, { id: next2, location: { directory: fx.worktree }, metadata: { track: "repo", role: "orchestrator", run: "rsm2", owner: "repo", generation: 2, handoff: HANDOFF, predecessor: "rsm2" }, time: { created: p.clock } })
  const s = await fresh(p)
  await s.check("rsm2")
  await s.drive("rsm2")
  eq([posts(s).length, promptsTo(s, next2).map((m: any) => m.id)], [0, [steerIdOf(next2, "succession")]], "a created successor: creates and prompts")
})

test("resume: the scan lists the root sessions, probes an orchestrator without a state (no steer) and drives its succession; workers, children, archived and reloadFailed ones are not probed", async () => {
  const r = await atLine({ id: "scn", deliver: false })
  wroteAndEnded(r, "scn")
  r.sessions.set("w9", { id: "w9", location: { directory: fx.worktree }, metadata: { track: "repo", role: "worker", runDir: "/x/run", handoff: HANDOFF }, model: MODEL })
  r.orchestrator("c9", { run: "c9" }, { parentID: "scn" })
  r.orchestrator("a9", { run: "a9" }, { time: { archived: 5 } })
  r.orchestrator("f9", { run: "f9", reloadFailed: { at: "t", cause: "no-handoff" } })
  const q = await make({ share: r })
  q.serveSessions()
  await q.api.scan()
  await settle()
  await q.drive("scn")
  expect(q.paths.includes("/api/session?parentID=null&archived=false&limit=50"), "the scan's list: " + JSON.stringify(q.paths))
  eq([q.state("scn").cause, posts(q).length, q.steers.filter((s: any) => s.sessionID === "scn").length], ["line", 1, 0], "the scanned session's cause, creates and steers")
  eq(q.reads.filter((id: string) => ["w9", "c9", "a9", "f9"].includes(id)), [], "message reads of the skipped sessions")
})

// ---- #279, #282, #283 ----

test("#279: the turn ended without the handoff and the line steer not listed: posted again with the same id, at most once a minute; listed or still running: nothing", async () => {
  const r = await atLine({ id: "i279", deliver: false })
  eq(r.steers.length, 1, "the line steer")
  r.message({ id: "msg_idle279", type: "idle", outcome: "succeeded" }, "i279")
  await r.drive("i279")
  eq([r.steers.length, r.steers[1]?.id, r.steers[1]?.text, r.steers[1]?.delivery], [2, r.steers[0].id, r.steers[0].text, "steer"], "the re-post")
  await r.drive("i279")
  eq(r.steers.length, 2, "steers within the minute")
  r.clock += 60000
  await r.drive("i279")
  eq(r.steers.length, 3, "steers a minute later")
  r.message({ id: r.steers[0].id, type: "user", text: r.steers[0].text }, "i279")
  r.message({ id: "msg_idle279b", type: "idle", outcome: "succeeded" }, "i279")
  r.clock += 60000
  await r.drive("i279")
  eq(r.steers.length, 3, "steers once listed")
  // Listed from the start.
  const q = await atLine({ id: "i279b" })
  q.message({ id: "msg_idle279c", type: "idle", outcome: "succeeded" }, "i279b")
  await q.drive("i279b")
  eq(q.steers.length, 1, "steers with the steer listed")
  // The turn still running (no idle message last).
  const p = await atLine({ id: "i279c", deliver: false })
  await p.drive("i279c")
  eq(p.steers.length, 1, "steers while the turn runs")
})

test("#282: a probe of a session without a model takes the newest finished step's model and never steers; without one it blocks (unknown-limit), still without a steer", async () => {
  const r = await make()
  r.orchestrator("p282", { run: "p282" }, { model: undefined })
  r.message(assistant("msg_p282", tok(82000), { sessionID: "p282", model: { providerID: "acme", id: "m" } }), "p282")
  await r.refused("shell", { command: "echo x" }, "context line", "p282")
  eq([r.state("p282").cause, r.steers.length, r.runs.map((x: any) => x.args[2])], ["line", 0, ["acme/m"]], "cause, steers and the model asked")
  // A context hook without a request model may steer, with the step's model.
  await r.check("p282", null)
  eq(r.steers.map((s: any) => s.id), [steerIdOf("p282", "line")], "the context hook's steer")
  const q = await make()
  q.orchestrator("p282b", { run: "p282b" }, { model: undefined })
  q.message(assistant("msg_p282b", tok(10000), { sessionID: "p282b" }), "p282b")
  await q.refused("shell", { command: "echo x" }, "tools are blocked (unknown-limit)", "p282b")
  eq([q.state("p282b").cause, q.steers.length], ["unknown-limit", 0], "cause and steers without any model")
})

test("#283: a ctx.session.get that never answers is cut after 5 s and the session read through GET /api/session/<id>; a throwing one falls back at once; a failed fallback is a failed read", async () => {
  const r = await make()
  r.serveSessions()
  r.orchestrator("h283", { run: "h283" })
  await r.step(tok(82000), "h283")
  r.hangGet.add("h283")
  const started = Date.now()
  await r.check("h283")
  const took = Date.now() - started
  expect(took >= 4500 && took < 9000, "the hung get took " + String(took) + " ms")
  expect(r.paths.includes("/api/session/h283"), "paths " + JSON.stringify(r.paths))
  eq(r.state("h283").cause, "line", "cause through the fallback")
  const q = await make()
  q.serveSessions()
  q.orchestrator("t283", { run: "t283" })
  await q.step(tok(82000), "t283")
  q.getThrows = true
  const begun = Date.now()
  await q.check("t283")
  expect(Date.now() - begun < 2000, "the throwing get took " + String(Date.now() - begun) + " ms")
  eq(q.state("t283").cause, "line", "cause through the fallback after a throw")
  // The fallback fails too (500, or 404): an unknown session is not acted on.
  const p = await make()
  p.serveSessions()
  p.orchestrator("f283", { run: "f283" })
  // The step in the message list only: a step event would make a (subscriber's) state.
  p.message(assistant("msg_f283", tok(82000), { sessionID: "f283" }), "f283")
  p.getThrows = true
  p.getFails.add("f283")
  await p.check("f283")
  eq([p.state("f283"), p.steers.length], [null, 0], "state and steers when both reads fail")
  expect(p.logs.some((l: string) => l.includes("GET /api/session/<id> failed too")), "logs: " + p.logs.join(" | "))
})

// ---- R5 ----

// The text R5 adds: the handoff whole between its tags (a check of the handoff, not of the wording around it).
const carried = (text: string): string => `<handoff path="${HANDOFF}">\n${text}\n</handoff>`
const R5_TEXT = CONTINUE_TEXT
const R5_MESSAGES = (): any[] => [{ role: "user", content: "earlier" }, { role: "assistant", content: "done" }, { role: "user", content: "Summarize the conversation." }]
const added = (r: any, id: string, where: string): boolean => r.logs.some((l: string) => l.includes(`session ${id}: compaction: its handoff ${HANDOFF}`) && l.endsWith("is added to the request's " + where))

test("R5: the compaction hook adds an orchestrator's handoff text to `system` in each of its shapes (a string, a list of strings, of {type, text}, of {role: system, content}), never sets `summary`, and logs `system`", async () => {
  const r = await make()
  // #289's evidence (M2, m1): a completed write of the handoff in the session's messages whose part time.completed is
  // the file's real max(mtime, ctime) (the mtime after time.created alone is no evidence any more).
  r.orchestrator("c5", { run: "c5" }, { time: { created: 1000 } })
  writeFileSync(HANDOFF, R5_TEXT)
  wroteAndEnded(r, "c5", { filePath: HANDOFF, content: "x" }, "write", "completed", false, { completed: changedOf(HANDOFF) })
  const shapes: Array<[string, any, (system: any) => boolean]> = [
    ["a string", "You summarize.", (s) => typeof s === "string" && s.startsWith("You summarize.\n\n") && s.includes(carried(R5_TEXT))],
    ["an empty string", "", (s) => typeof s === "string" && s.startsWith(PREFIX) && s.includes(carried(R5_TEXT))],
    ["a list of strings", ["You summarize.", "Be brief."], (s) => s.length === 3 && s[0] === "You summarize." && typeof s[2] === "string" && s[2].includes(carried(R5_TEXT))],
    ["a list of {type, text}", [{ type: "text", text: "You summarize." }], (s) => s.length === 2 && s[1].type === "text" && Object.keys(s[1]).length === 2 && s[1].text.includes(carried(R5_TEXT))],
    ["a list of {role: system, content}", [{ role: "system", content: "You summarize." }], (s) => s.length === 2 && s[1].role === "system" && Object.keys(s[1]).length === 2 && s[1].content.includes(carried(R5_TEXT))],
  ]
  for (const [label, system, ok] of shapes) {
    r.logs.length = 0
    const request = await r.compact({ sessionID: "c5", model: MODEL, system: JSON.parse(JSON.stringify(system)), messages: R5_MESSAGES() })
    expect(ok(request.system), label + ": the system " + JSON.stringify(request.system))
    eq(request.messages, R5_MESSAGES(), label + ": the messages")
    expect(!("summary" in request), label + ": a summary is set")
    expect(added(r, "c5", "system"), label + ": logs " + r.logs.join(" | "))
  }
  // At most 64 KiB of the handoff.
  writeFileSync(HANDOFF, "a".repeat(70000))
  wroteAndEnded(r, "c5", { filePath: HANDOFF, content: "x" }, "write", "completed", false, { completed: changedOf(HANDOFF) })
  const big = await r.compact({ sessionID: "c5", system: "s" })
  expect(big.system.includes(carried("a".repeat(65536))) && !big.system.includes("a".repeat(65537)), "the handoff's bound: " + String(big.system.length) + " characters")
  expect(!("summary" in big), "a summary is set for 70000 bytes")
  eq(r.steers.length, 0, "steers")
})

test("R5: without a `system` of a known shape the handoff is one user message before the last, in the last message's content shape; neither shape leaves the request as it is with the log line", async () => {
  const r = await make()
  r.orchestrator("m5", { run: "m5" })
  // #289's evidence: a completed write of the handoff in the session's messages (no session time.created, no R3 mark),
  // its part's time.completed the file's real max(mtime, ctime) (M2, m1).
  writeFileSync(HANDOFF, R5_TEXT)
  wroteAndEnded(r, "m5", { filePath: HANDOFF, content: "x" }, "write", "completed", false, { completed: changedOf(HANDOFF) })
  for (const [label, system] of [["no system", undefined], ["a mixed list", ["a", { type: "text", text: "b" }]], ["a number", 7], ["an object", { text: "x" }]] as Array<[string, any]>) {
    r.logs.length = 0
    const request: any = { sessionID: "m5", messages: R5_MESSAGES() }
    if (system !== undefined) request.system = JSON.parse(JSON.stringify(system))
    await r.compact(request)
    eq(request.system, system, label + ": the system")
    const m = request.messages
    eq([m.length, m[0], m[1], m[3]], [4, R5_MESSAGES()[0], R5_MESSAGES()[1], R5_MESSAGES()[2]], label + ": the other messages, the last still last")
    expect(m[2].role === "user" && Object.keys(m[2]).length === 2 && typeof m[2].content === "string" && m[2].content.includes(carried(R5_TEXT)), label + ": the added message " + JSON.stringify(m[2]))
    expect(!("summary" in request), label + ": a summary is set")
    expect(added(r, "m5", "messages"), label + ": logs " + r.logs.join(" | "))
  }
  // The last message's content a list of parts: the added one is too.
  const parts: any = { sessionID: "m5", messages: [{ role: "assistant", content: [{ type: "text", text: "done" }] }, { role: "user", content: [{ type: "text", text: "Summarize." }] }] }
  await r.compact(parts)
  const p = parts.messages
  eq([p.length, p[2].content[0].text, p[0].content[0].text], [3, "Summarize.", "done"], "the parts shape: the others")
  expect(p[1].role === "user" && Array.isArray(p[1].content) && p[1].content.length === 1 && p[1].content[0].type === "text" && p[1].content[0].text.includes(carried(R5_TEXT)), "the parts shape: " + JSON.stringify(p[1]))
  // Neither shape: unchanged, with the log line.
  const neither: Array<[string, any]> = [
    ["no system, no messages", { sessionID: "m5" }],
    ["no system, empty messages", { sessionID: "m5", messages: [] }],
    ["the last message without a role", { sessionID: "m5", system: 7, messages: [{ content: "x" }] }],
    ["the last message's content an object", { sessionID: "m5", messages: [{ role: "user", content: { text: "x" } }] }],
    ["messages not a list", { sessionID: "m5", messages: "x" }],
  ]
  for (const [label, request] of neither) {
    r.logs.length = 0
    const before = JSON.stringify(request)
    await r.compact(request)
    eq(JSON.stringify(request), before, label + ": the request")
    expect(r.logs.some((l: string) => l.includes("session m5: compaction: its handoff " + HANDOFF + " is not added")), label + ": logs " + r.logs.join(" | "))
  }
  eq(r.steers.length, 0, "steers")
})

test("R5: no handoff (empty, white space, missing), a worker, a child, an unusable path or an unreadable session leave the request as it is", async () => {
  const r = await make()
  r.orchestrator("c5n", { run: "c5n" })
  const request = (id: string): any => ({ sessionID: id, system: ["You summarize."], messages: R5_MESSAGES() })
  const same = async (q: any, id: string, label: string): Promise<void> => {
    const before = JSON.stringify(request(id))
    eq(JSON.stringify(await q.compact(request(id))), before, label)
  }
  for (const [label, text] of [["empty", ""], ["white space", " \n\t"]]) {
    writeFileSync(HANDOFF, text)
    await same(r, "c5n", label)
  }
  rmSync(HANDOFF, { force: true })
  await same(r, "c5n", "a missing handoff")
  const native = await r.compact({ sessionID: "c5n", summary: "native" })
  eq(native.summary, "native", "a missing handoff leaves a summary as it is")
  writeFileSync(HANDOFF, R5_TEXT)
  r.sessions.set("w5", { id: "w5", location: { directory: fx.worktree }, metadata: { track: "repo", role: "worker", runDir: "/x/run", handoff: HANDOFF }, model: MODEL })
  r.orchestrator("k5", { run: "k5" }, { parentID: "c5n" })
  r.orchestrator("u5", { run: "u5", handoff: "notes/handoff.md" })
  for (const id of ["w5", "k5", "u5"]) await same(r, id, id)
  const q = await make()
  q.orchestrator("x5", { run: "x5" })
  q.getThrows = true
  await same(q, "x5", "an unreadable session")
  expect(q.logs.some((l: string) => l.includes("the compaction hook of session x5 failed")), "logs: " + q.logs.join(" | "))
  eq(r.steers.length + q.steers.length, 0, "steers")
})

// ---- reload pack R1 (#289, #290, #293, #294, #298, #299) ----

const r5Request = (id: string): any => ({ sessionID: id, system: "s", messages: R5_MESSAGES() })
const notAdded = (id: string): string => `session ${id}: compaction: its handoff ${HANDOFF} is not added: nothing shows this session wrote it`

test("#289: with no write evidence a handoff is not added whatever its mtime (older, the session's own time, after time.created, none), the log names why; a write part that failed, names another path or has no time is no evidence", async () => {
  const id = "e289n"
  let mtime: number | null = 500
  // M2: the mtime as the plugin's own reader gives it (fstat on the read's descriptor), through the HandoffRead seam.
  const r = await make({ readHandoff: () => ({ ok: true, text: R5_TEXT, mtime }) })
  r.orchestrator(id, { run: id }, { time: { created: 5000 } })
  const reason = "no R3 written mark, no completed write or edit of it with a time in the session's messages read"
  const none = async (label: string): Promise<void> => {
    r.logs.length = 0
    eq(await r.compact(r5Request(id)), r5Request(id), label + ": the request")
    eq(logged(r, notAdded(id)), 1, label + ": logs " + r.logs.join(" | "))
    expect(r.logs.some((l: string) => l.includes(reason)), label + ": the reason " + r.logs.join(" | "))
  }
  // M2: the mtime alone, after time.created included, is no evidence.
  for (const [label, m] of [["older than the session", 500], ["the session's own time", 5000], ["after time.created", 5001], ["far after time.created", 9e12], ["no mtime", null]] as Array<[string, number | null]>) {
    mtime = m
    await none(label)
  }
  mtime = 5001
  wroteAndEnded(r, id, { filePath: HANDOFF, content: "x" }, "write", "error", false, { completed: 5000 })
  wroteAndEnded(r, id, { filePath: HANDOFF, content: "x" }, "edit", "running", false, { completed: 5000 })
  wroteAndEnded(r, id, { filePath: HANDOFF + ".bak", content: "x" }, "write", "completed", false, { completed: 5000 })
  wroteAndEnded(r, id, { filePath: HANDOFF }, "read", "completed", false, { completed: 5000 })
  await none("failed, running, other-path and read parts")
  // M2: a completed write of the handoff with no time at all has no write time.
  wroteAndEnded(r, id, { filePath: HANDOFF, content: "x" }, "write", "completed", false)
  await none("a completed write without a time")
  // m1: only the part's own time.completed is a write time: a 2.4.2-shaped part time with created and no completed, a
  // state.time.end alone, the message's time.created alone, and all three together are no evidence (no fallback).
  wroteAndEnded(r, id, { filePath: HANDOFF, content: "x" }, "write", "completed", false, { created: 5000 })
  await none("m1: a part time with created, no completed")
  wroteAndEnded(r, id, { filePath: HANDOFF, content: "x" }, "edit", "completed", false, { end: 5000 })
  await none("m1: state.time.end alone")
  wroteAndEnded(r, id, { filePath: HANDOFF, content: "x" }, "write", "completed", false, { message: 5000 })
  await none("m1: the message's time.created alone")
  wroteAndEnded(r, id, { filePath: HANDOFF, content: "x" }, "write", "completed", false, { created: 5000, end: 5000, message: 5000 })
  await none("m1: created, state.time.end and the message's time.created together")
  // No time.created on the session either: still nothing.
  const q = await make({ readHandoff: () => ({ ok: true, text: R5_TEXT, mtime: 9e12 }) })
  q.orchestrator("e289c", { run: "e289c" })
  eq(await q.compact(r5Request("e289c")), r5Request("e289c"), "no time.created: the request")
  expect(q.logs.some((l: string) => l.includes(notAdded("e289c")) && l.includes(reason)), "no time.created: logs " + q.logs.join(" | "))
  eq(r.steers.length + q.steers.length, 0, "steers")
})

test("#289: each evidence kind adds the handoff (a completed write or edit in the messages by its part's own time.completed, R3's written mark), the file read by the plugin's own reader, and the log names it; the carried text no longer says \"newer than\"", async () => {
  writeFileSync(HANDOFF, R5_TEXT)
  // A completed write or edit in the session's messages, its write time the tool part's own time.completed (M2, m1:
  // 2.4.2's part time {created, completed}; its created a moment or a minute before); the file's real max(mtime, ctime)
  // within 2 s of it (here 1 s after).
  for (const tool of ["write", "edit"]) {
    for (const kind of ["time.completed", "time.completed, created a minute before"]) {
      const id = "e289" + tool + (kind === "time.completed" ? "c" : "m")
      const p = await make()
      p.orchestrator(id, { run: id }, { time: { created: 5000 } })
      const at = changedOf(HANDOFF) - 1000
      wroteAndEnded(p, id, { filePath: ".lean-worker/handoff.md", content: "x" }, tool, "completed", false, kind === "time.completed" ? { completed: at } : { created: at - 60000, completed: at })
      const b = await p.compact(r5Request(id))
      expect(typeof b.system === "string" && b.system.includes(carried(R5_TEXT)), tool + ", " + kind + ": the system " + JSON.stringify(b.system))
      expect(!b.system.includes("newer than") && b.system.includes("it is the handoff this session wrote before the compaction"), tool + ": the carried text " + JSON.stringify(b.system))
      expect(p.logs.some((l: string) => l.includes("a completed write of it in the session's messages, not modified since) is added to the request's system")), tool + ", " + kind + ": logs " + p.logs.join(" | "))
    }
  }
  // R3's written mark (execute.after) at the file's real mtime (the `now` seam), nothing else: before it not added,
  // after it added.
  const q = await atLine({ id: "e289r", handoff: R5_TEXT })
  eq(await q.compact(r5Request("e289r")), r5Request("e289r"), "R3 mark: the request before the write")
  eq(logged(q, notAdded("e289r")), 1, "R3 mark: logs before the write " + q.logs.join(" | "))
  q.clock = mtimeOf(HANDOFF)
  await q.after("e289r")
  const c = await q.compact(r5Request("e289r"))
  expect(c.system.includes(carried(R5_TEXT)), "R3 mark: the system " + JSON.stringify(c.system))
  expect(q.logs.some((l: string) => l.includes("R3's written mark, not modified since) is added to the request's system")), "R3 mark: logs " + q.logs.join(" | "))
})

// M2 (#289): the write time is this session's last write of the current handoff path; the mtime may be at most 2 s
// after it. Through the HandoffRead seam, so the mtime is exact.
test("#289: M2: a handoff whose mtime is more than 2 s after this session's last write (another writer) is not added, at 2 s it is; the later of the R3 mark and the message read counts; an R3 mark of another path is no evidence; an unknown mtime adds nothing", async () => {
  let mtime: number | null = 0
  const seam = { readHandoff: (): any => ({ ok: true, text: R5_TEXT, mtime }) }
  const modified = (id: string, path = HANDOFF): string => `session ${id}: compaction: its handoff ${path} is not added: it was modified after this session's last write of it`
  // The R3 mark at 10000.
  const id = "m289a"
  const r = await atLine({ id, ...seam })
  r.clock = 10000
  await r.after(id)
  for (const [label, m, add] of [["at the mark", 10000, true], ["2 s after", 12000, true], ["2001 ms after", 12001, false], ["an hour after", 10000 + 3600000, false]] as Array<[string, number, boolean]>) {
    mtime = m
    r.logs.length = 0
    const c = await r.compact(r5Request(id))
    if (add) expect(typeof c.system === "string" && c.system.includes(carried(R5_TEXT)) && logged(r, "R3's written mark, not modified since) is added") === 1, label + ": " + r.logs.join(" | "))
    else {
      eq(c, r5Request(id), label + ": the request")
      eq(logged(r, modified(id)), 1, label + ": logs " + r.logs.join(" | "))
    }
  }
  // A later write in the message read (its part's time.completed 20000, m1) moves the write time: 22000 added, 22001 not.
  wroteAndEnded(r, id, { filePath: HANDOFF, content: "x" }, "write", "completed", false, { completed: 20000 })
  mtime = 22000
  r.logs.length = 0
  expect((await r.compact(r5Request(id))).system.includes(carried(R5_TEXT)) && logged(r, "a completed write of it in the session's messages, not modified since) is added") === 1, "the later message write: " + r.logs.join(" | "))
  mtime = 22001
  r.logs.length = 0
  eq(await r.compact(r5Request(id)), r5Request(id), "past the later message write: the request")
  eq(logged(r, modified(id)), 1, "past the later message write: logs " + r.logs.join(" | "))
  // An unknown mtime: nothing added, the log says why.
  mtime = null
  r.logs.length = 0
  eq(await r.compact(r5Request(id)), r5Request(id), "no mtime: the request")
  eq(logged(r, `session ${id}: compaction: its handoff ${HANDOFF} is not added: its modification time is not known`), 1, "no mtime: logs " + r.logs.join(" | "))
  // By the message read alone: the part's time.completed (m1), its created at it or 5 s before, each 2 s margin from
  // the completed time.
  for (const [kind, times] of [["time.completed", { completed: 30000 }], ["time.completed, created 5 s before", { created: 25000, completed: 30000 }]] as Array<[string, any]>) {
    const mid = "m289" + (kind === "time.completed" ? "c" : "e")
    const p = await make(seam)
    p.orchestrator(mid, { run: mid }, { time: { created: 1000 } })
    wroteAndEnded(p, mid, { filePath: HANDOFF, content: "x" }, "write", "completed", false, times)
    mtime = 32000
    expect((await p.compact(r5Request(mid))).system.includes(carried(R5_TEXT)), kind + ": added at 2 s " + p.logs.join(" | "))
    mtime = 32001
    p.logs.length = 0
    eq(await p.compact(r5Request(mid)), r5Request(mid), kind + ": the request at 2001 ms")
    eq(logged(p, modified(mid)), 1, kind + ": logs " + p.logs.join(" | "))
  }
  // minor 6: the R3 mark names the handoff the hook saw written; the session's handoff then names another path: the
  // mark is no evidence for it (mtime equal to the mark's time).
  const o = "m289o"
  const other = join(fx.worktree, "docs", "handoff", "other-289.md")
  const q = await atLine({ id: o, ...seam })
  q.clock = 40000
  await q.after(o)
  q.sessions.get(o).metadata.handoff = other
  mtime = 40000
  q.logs.length = 0
  eq(await q.compact(r5Request(o)), r5Request(o), "a mark of another path: the request")
  eq(logged(q, `session ${o}: compaction: its handoff ${other} is not added: nothing shows this session wrote it (R3's written mark is of another path`), 1, "a mark of another path: logs " + q.logs.join(" | "))
  eq(r.steers.filter((s: any) => s.id !== steerIdOf(id, "line")).length + q.steers.filter((s: any) => s.id !== steerIdOf(o, "line")).length, 0, "steers besides the line steers")
})

// m2 (#289): R5 compares the later of the handoff's mtime and ctime (fstat on the read's descriptor) with this session's
// write time + 2 s: a file whose mtime was set back, or an older file moved over the handoff, keeps a new ctime.
test("#289: m2: a real handoff whose mtime is older than the write but whose ctime is newer (utimes set back, an older file renamed over it) is not added; through the seam a ctime at the write + 2000 ms is added, at + 2001 ms refused, naming max(mtime, ctime)", async () => {
  const modified = (id: string): string => `session ${id}: compaction: its handoff ${HANDOFF} is not added: it was modified after this session's last write of it (max(mtime, ctime) `
  const old = Date.now() - 3600000
  // The plugin's own reader. A control first: the evidence at the file's max(mtime, ctime) adds it.
  writeFileSync(HANDOFF, R5_TEXT)
  const c = await make()
  c.orchestrator("m2c", { run: "m2c" })
  wroteAndEnded(c, "m2c", { filePath: HANDOFF, content: "x" }, "write", "completed", false, { completed: changedOf(HANDOFF) })
  expect((await c.compact(r5Request("m2c"))).system.includes(carried(R5_TEXT)), "the control: " + c.logs.join(" | "))
  // utimes set back an hour: the mtime is older than the write time, the ctime (now) an hour past it.
  const back = async (id: string, label: string): Promise<void> => {
    const s = statSync(HANDOFF)
    expect(s.mtimeMs < old + 1000 && s.ctimeMs > old + 3000000, label + ": the file's times " + JSON.stringify([s.mtimeMs, s.ctimeMs, old]))
    const r = await make()
    r.orchestrator(id, { run: id })
    wroteAndEnded(r, id, { filePath: HANDOFF, content: "x" }, "write", "completed", false, { completed: old })
    eq(await r.compact(r5Request(id)), r5Request(id), label + ": the request")
    eq(logged(r, modified(id)), 1, label + ": logs " + r.logs.join(" | "))
    expect(!r.texts().includes("next: go on"), label + ": the handoff's text reached a log")
  }
  writeFileSync(HANDOFF, R5_TEXT)
  utimesSync(HANDOFF, old / 1000, old / 1000)
  await back("m2u", "utimes set back")
  // An older file (its times set back the same) renamed over the handoff: rename gives it a new ctime.
  const older = join(fx.worktree, ".lean-worker", "older-m2.md")
  writeFileSync(older, R5_TEXT)
  utimesSync(older, old / 1000, old / 1000)
  renameSync(older, HANDOFF)
  await back("m2r", "an older file renamed over it")
  // The HandoffRead seam: mtime at the write time, ctime at + 2000 ms added, at + 2001 ms refused; a ctime before the
  // mtime changes nothing.
  let ctime: number | null = 0
  let mtime = 10000
  const id = "m2s"
  const r = await make({ readHandoff: (): any => ({ ok: true, text: R5_TEXT, mtime, ctime }) })
  r.orchestrator(id, { run: id })
  wroteAndEnded(r, id, { filePath: HANDOFF, content: "x" }, "write", "completed", false, { completed: 10000 })
  for (const [label, m, ct, add] of [["ctime at + 2000 ms", 10000, 12000, true], ["ctime at + 2001 ms", 10000, 12001, false], ["ctime an hour after", 10000, 10000 + 3600000, false], ["ctime before the mtime", 12000, 5000, true], ["mtime at + 2001 ms, ctime before", 12001, 5000, false]] as Array<[string, number, number, boolean]>) {
    mtime = m
    ctime = ct
    r.logs.length = 0
    const got = await r.compact(r5Request(id))
    if (add) expect(typeof got.system === "string" && got.system.includes(carried(R5_TEXT)) && added(r, id, "system"), label + ": " + r.logs.join(" | "))
    else {
      eq(got, r5Request(id), label + ": the request")
      eq(logged(r, modified(id) + String(Math.max(m, ct)) + " > 10000 + 2000 ms"), 1, label + ": logs " + r.logs.join(" | "))
    }
  }
  eq(c.steers.length + r.steers.length, 0, "steers")
})

test("#289: an execute.after status other than \"completed\" (running, pending, succeeded, Completed, an unknown string, {status: running}) is no write: no succession, no R3 mark for R5, logged; a completed one then starts it", async () => {
  const id = "e289h"
  const r = await atLine({ id, handoffMtime: () => null, handoff: R5_TEXT })
  const statuses: any[] = ["running", "pending", "succeeded", "Completed", "weird-status", { status: "running" }]
  for (const status of statuses) await r.after(id, { filePath: HANDOFF, content: "x" }, "write", status)
  eq(logged(r, `session ${id}: a write of its handoff ended with status`), statuses.length, "the log lines " + r.logs.join(" | "))
  await r.end(id)
  await r.drive(id)
  eq([posts(r).length, r.state(id).cause], [0, "line"], "creates and cause after the other statuses")
  eq(await r.compact(r5Request(id)), r5Request(id), "R5: no written mark from them")
  await r.after(id)
  await r.end(id)
  await r.drive(id)
  eq(posts(r).length, 1, "creates after a completed write and the end")
})

test("#290: the reloadFailed marker (steerId(session, reloadFailed), delivery steer, naming the cause) is posted and logged before the unblock; a failing post still unblocks, writes reloadFailed and is logged", async () => {
  const id = "f290p"
  const r = await atLine({ id, failureWaitMs: 1000 })
  // R9 (a): the marker's id is salted with the life's oldest row, known once the listing has one.
  const marker = steerIdOf(id, "reloadFailed")
  r.clock = 2000
  await r.drive(id)
  const m = r.steers.find((s: any) => s.id === marker)
  expect(m !== undefined && m.sessionID === id && m.delivery === "steer" && m.text.includes("no-handoff"), "the marker " + JSON.stringify(r.steers))
  const posted = r.logs.findIndex((l: string) => l.includes(`session ${id}: the reloadFailed marker ${marker} (no-handoff) is posted`))
  const unblocked = r.logs.findIndex((l: string) => l.includes(`session ${id}: unblocked: the reload failed`))
  expect(posted >= 0 && unblocked > posted, "the marker's log before the unblock's: " + r.logs.join(" | "))
  // The post failing.
  const f = "f290f"
  const q = await atLine({ id: f, failureWaitMs: 1000 })
  q.synthetic = async (x: any) => { if (x.id === steerIdOf(f, "reloadFailed")) throw new Error("synthetic down"); return { data: { id: x.id } } }
  q.clock = 2000
  await q.drive(f)
  eq([q.state(f).cause, q.state(f).reloadFailed, metaOf(q, f).reloadFailed], [null, true, { at: new Date(2000).toISOString(), cause: "no-handoff" }], "unblocked and written with the marker failing")
  eq(logged(q, `session ${f}: the reloadFailed marker could not be posted`), 1, "the failure's log " + q.logs.join(" | "))
  await q.allowed("shell", { command: "echo x" }, f)
})

test("#290: a fresh instance reading only the marker (metadata without reloadFailed) is never at its line, sends no steer and never starts a succession", async () => {
  const id = "f290o"
  const r = await make()
  r.serveSessions()
  r.deliver = true
  r.orchestrator(id, { run: id })
  writeFileSync(HANDOFF, R5_TEXT)
  r.message(user("msg_u_first"), id)
  r.message({ id: steerIdOf(id, "reloadFailed"), type: "user", text: "marker", time: { created: 900 } }, id)
  await r.step(tok(82000), id)
  await r.check(id)
  eq([r.state(id).cause, r.state(id).reloadFailed, r.steers.length], [null, true, 0], "cause, reloadFailed and steers over the line")
  await r.allowed("shell", { command: "echo x" }, id)
  wroteAndEnded(r, id)
  await r.after(id)
  await r.end(id)
  await r.drive(id)
  // #328 m2: the marker alone (its text names no cause) is written into the metadata: step-read, its time.created.
  eq([posts(r).length, metaOf(r, id).reloadFailed, r.steers.length], [0, { at: new Date(900).toISOString(), cause: "step-read" }, 0], "creates, the metadata and steers after a written handoff")
  await r.step(tok(150000), id)
  await r.check(id)
  eq([r.state(id).cause, r.steers.length], [null, 0], "a later check")
  await r.allowed("shell", { command: "echo x" }, id)
})

test("#290: an instance holding the session at its line whose drive reads the marker abandons the succession: unblocked, no create; a reload is not at its line either", async () => {
  const id = "f290d"
  const r = await atLine({ id })
  r.message({ id: steerIdOf(id, "reloadFailed"), type: "user", text: "marker", time: { created: r.clock } }, id)
  wroteAndEnded(r, id)
  await r.drive(id)
  eq([posts(r).length, r.state(id).cause, r.state(id).reloadFailed], [0, null, true], "creates, cause and reloadFailed")
  eq(logged(r, `session ${id}: unblocked: the reload failed (its reloadFailed marker is in its messages)`), 1, "logs " + r.logs.join(" | "))
  await r.allowed("shell", { command: "echo x" }, id)
  const q = await fresh(r)
  await q.check(id)
  await q.drive(id)
  eq([q.state(id).cause, q.state(id).reloadFailed, q.steers.length, posts(r, q).length], [null, true, 0, 0], "the reloaded instance")
})

test("#293: an invalid track (3 parts, an empty part, a bad character, over 64), run id (bad character, `.`, `..`, `/`, over 196) or owner is successor-create at the trigger and named in no prompt; launcher-shaped values pass", async () => {
  const bad: Array<[string, any]> = [
    ["track of 3 parts", { track: "zzq/zzq/zzq" }], ["track with an empty last part", { track: "zzq/" }], ["track with an empty first part", { track: "/zzq" }],
    ["track with a space", { track: "zzq repo" }], ["track with a semicolon", { track: "zzq;x" }], ["track part of 65", { track: "zzq" + "a".repeat(62) }],
    ["run with a space", { run: "zzq run" }], ["run .", { run: "." }], ["run ..", { run: ".." }], ["run with a slash", { run: "zzq/r" }],
    ["run of 197", { run: "zzq" + "r".repeat(194) }], ["owner of 3 parts", { owner: "zzq/zzq/zzq" }], ["owner with a dollar", { owner: "zzq$" }], ["owner empty", { owner: "" }],
  ]
  let n = 0
  for (const [label, meta] of bad) {
    const id = "t293b" + String(++n)
    const r = await atLine({ id, meta })
    await r.after(id)
    await r.end(id)
    await r.drive(id)
    eq([posts(r).length, metaOf(r, id).reloadFailed?.cause, r.state(id).cause], [0, "successor-create", null], label)
    expect(!JSON.stringify(r.steers).includes("zzq"), label + ": a prompt names it: " + JSON.stringify(r.steers))
  }
  const good: Array<[string, any]> = [
    ["a one-part track", { track: "lean-worker", owner: "lean-worker", run: "20261203-211935-rr1t" }],
    ["a two-part track and owner", { track: "repo/lean_worker.v2", owner: "repo/x", run: "r.1-2_3" }],
    ["64-character parts and a 196-character run", { track: "a".repeat(64) + "/" + "b".repeat(64), owner: "c".repeat(64), run: "r".repeat(196) }],
  ]
  for (const [label, meta] of good) {
    const id = "t293g" + String(++n)
    const r = await atLine({ id, meta })
    await r.after(id)
    await r.end(id)
    await r.drive(id)
    const created = posts(r)
    eq([created.length, created[0]?.body?.id, created[0]?.body?.metadata?.track, created[0]?.body?.metadata?.run, created[0]?.body?.metadata?.owner, metaOf(r, id).reloadFailed],
      [1, successorIdOf(meta.track, meta.run, 2), meta.track, meta.run, meta.owner, undefined], label)
  }
})

test("#294: a model with a part over 200 or not a MODEL_NAME, an agent with `/`, a bad character or over 200, a bad variant are left out of the successor's create and logged; valid ones kept", async () => {
  const fin = (n: string, extra: any): any => assistant("msg_r294" + n, tok(83000), extra)
  const made = async (id: string, msgs: any[], top: any = {}): Promise<{ b: any; r: any }> => {
    const r = await atLine({ id, top })
    for (const m of msgs) r.message({ sessionID: id, ...m }, id)
    wroteAndEnded(r, id)
    await r.drive(id)
    const created = posts(r)
    eq(created.length, 1, id + ": creates")
    return { b: created[0].body, r }
  }
  const out = (r: any, id: string, what: string): number => logged(r, `session ${id}: the successor's create leaves out ${what}`)
  const refused: Array<[string, any, any, any, string]> = [
    ["a model id over 200", { providerID: "p", modelID: "x".repeat(201) }, "plan", undefined, "the newest step's model"],
    ["a provider over 200", { providerID: "p".repeat(201), modelID: "x" }, "plan", undefined, "the newest step's model"],
    ["a model id with a space", { providerID: "p", modelID: "x y" }, "plan", undefined, "the newest step's model"],
    // minor 8: 200-character parts, but the whole name 401 characters (over 400).
    ["a whole model name of 401 characters", { providerID: "p".repeat(200), modelID: "m".repeat(200) }, "plan", undefined, "the newest step's model"],
    ["a leading dash", "-p/x", "plan", undefined, "the newest step's model"],
    ["an agent with /", "p3/y", "a/b", { id: "y", providerID: "p3" }, "the newest step's agent"],
    ["an agent with a space", "p3/y", "a b", { id: "y", providerID: "p3" }, "the newest step's agent"],
    ["an agent over 200", "p3/y", "a".repeat(201), { id: "y", providerID: "p3" }, "the newest step's agent"],
  ]
  let n = 0
  for (const [label, model, agent, keptModel, what] of refused) {
    const id = "m294r" + String(++n)
    const { b, r } = await made(id, [fin(String(n), { model, agent })])
    const keptAgent = what.endsWith("agent") ? undefined : "plan"
    eq([b.model, b.agent], [keptModel, keptAgent], label + ": the create's model and agent")
    eq(out(r, id, what), 1, label + ": logs " + r.logs.join(" | "))
  }
  // A bad variant: dropped on its own, the model kept.
  const v = await made("m294v", [fin("v", { model: { providerID: "p2", modelID: "x", variant: "h i" }, agent: "plan" })])
  eq([v.b.model, v.b.agent], [{ id: "x", providerID: "p2" }, "plan"], "a bad variant")
  eq(out(v.r, "m294v", "the newest step's model: its variant"), 1, "a bad variant: logs " + v.r.logs.join(" | "))
  // The session's agent refused while the step names none.
  const s = await made("m294s", [fin("s", { model: "p3/y" })], { agent: "a/b" })
  eq(["agent" in s.b, s.b.model], [false, { id: "y", providerID: "p3" }], "the session's agent refused")
  eq(out(s.r, "m294s", "the session's agent"), 1, "the session's agent: logs " + s.r.logs.join(" | "))
  // Valid: a 200-character part in a 400-character whole name (minor 8), a `/` inside the model id, a 200-character
  // agent and variant.
  const g = await made("m294g", [fin("g", { model: { providerID: "p".repeat(200), modelID: "m".repeat(199), variant: "v".repeat(200) }, agent: "a".repeat(200) })])
  eq([g.b.model, g.b.agent], [{ id: "m".repeat(199), providerID: "p".repeat(200), variant: "v".repeat(200) }, "a".repeat(200)], "a 400-character name with a 200-character part kept")
  const h = await made("m294h", [fin("h", { model: { providerID: "openrouter", modelID: "anthropic/claude-x.1:beta" }, agent: "build_2.x-y" })])
  eq([h.b.model, h.b.agent], [{ id: "anthropic/claude-x.1:beta", providerID: "openrouter" }, "build_2.x-y"], "a nested model id and a dotted agent kept")
  eq(logged(g.r, "leaves out") + logged(h.r, "leaves out"), 0, "nothing logged for valid values")
})

test("#298: a handoff in the v2 home, a listed ~ folder or file, or behind a link into one is refused (every tool blocked, nothing read or sent); <root>/.lean-worker/handoff.md and docs/handoff/next-session.md are allowed", async () => {
  const base = join(fx.worktree, "h298")
  rmSync(base, { force: true, recursive: true })
  const home = join(base, "home")
  const v2 = join(base, "v2")
  const ok = join(base, "ok")
  const SECRET_298 = "zz-secret-298"
  const put = (p: string): string => { mkdirSync(dirname(p), { recursive: true }); writeFileSync(p, SECRET_298 + "\n"); return p }
  const refused: Array<[string, string, string]> = [
    ["the v2 home", put(join(v2, "handoff.md")), "inside the opencode 2 home"],
    ["deep in the v2 home", put(join(v2, ".config", "opencode", "x.md")), "inside the opencode 2 home"],
    ...[".ssh", ".gnupg", ".aws", ".docker", ".kube", ".config/gh", ".config/opencode", ".local/share/opencode", ".nuget"]
      .map((f): [string, string, string] => ["~/" + f, put(join(home, f, "handoff.md")), `inside ~/${f}`]),
    ["~/.netrc", put(join(home, ".netrc")), "is ~/.netrc"],
    ["~/.git-credentials", put(join(home, ".git-credentials")), "is ~/.git-credentials"],
  ]
  mkdirSync(ok, { recursive: true })
  symlinkSync(join(home, ".ssh"), join(ok, "ssh-link"))
  symlinkSync(join(home, ".netrc"), join(ok, "netrc.md"))
  symlinkSync(v2, join(ok, "v2-link"))
  refused.push(["a folder link into ~/.ssh", join(ok, "ssh-link", "handoff.md"), "inside ~/.ssh"])
  refused.push(["a file link to ~/.netrc", join(ok, "netrc.md"), "is ~/.netrc"])
  refused.push(["a folder link into the v2 home", join(ok, "v2-link", "handoff.md"), "inside the opencode 2 home"])
  let n = 0
  for (const [label, path, part] of refused) {
    const id = "p298r" + String(++n)
    const reads: string[] = []
    const r = await make({ home, v2Home: v2, handoffMtime: () => 9e12, readHandoff: (p: string) => { reads.push(p); return SECRET_298 } })
    r.serveSessions()
    r.deliver = true
    r.orchestrator(id, { run: id, handoff: path }, { time: { created: 1000 } })
    await r.step(tok(82000), id)
    await r.check(id)
    eq(r.state(id).cause, "no-handoff", label + ": cause")
    expect(r.steers.length === 1 && r.steers[0].text.includes(part) && r.steers[0].text.includes("(refused: #298)"), label + ": the steer " + JSON.stringify(r.steers))
    for (const tool of ["read", "write", "edit"]) await r.refused(tool, { filePath: path, content: "x" }, "", id)
    await r.refused("shell", { command: "echo x" }, "every tool is refused", id)
    await r.after(id, { filePath: path, content: "x" })
    wroteAndEnded(r, id, { filePath: path, content: "x" })
    await r.end(id)
    await r.drive(id)
    eq(await r.compact(r5Request(id)), r5Request(id), label + ": the compaction request")
    eq(logged(r, `session ${id}: compaction: no handoff is added: `), 1, label + ": logs " + r.logs.join(" | "))
    eq([reads.length, posts(r).length], [0, 0], label + ": handoff reads and creates")
    expect(!r.texts().includes(SECRET_298) && !JSON.stringify(r.sends).includes(SECRET_298), label + ": the handoff's content reached a log, steer or send")
  }
  const docs = join(fx.worktree, "docs", "handoff", "next-session.md")
  for (const path of [HANDOFF, docs]) {
    const id = "p298a" + String(++n)
    mkdirSync(dirname(path), { recursive: true })
    writeFileSync(path, R5_TEXT)
    const r = await make({ home, v2Home: v2 })
    r.serveSessions()
    r.deliver = true
    r.orchestrator(id, { run: id, handoff: path }, { time: { created: 1000 } })
    await r.step(tok(82000), id)
    await r.check(id)
    eq(r.state(id).cause, "line", path + ": cause")
    await r.allowed("write", { filePath: path, content: "x" }, id)
    await r.allowed("read", { filePath: path }, id)
    await r.refused("shell", { command: "echo x" }, "", id)
    // #289 (M2, m1): R5's evidence, a completed write of it in the message read, its part's time.completed the file's
    // real max(mtime, ctime).
    wroteAndEnded(r, id, { filePath: path, content: "x" }, "write", "completed", false, { completed: changedOf(path) })
    const c = await r.compact(r5Request(id))
    expect(c.system.includes(`<handoff path="${path}">\n${R5_TEXT}\n</handoff>`), path + ": the compaction system " + JSON.stringify(c.system))
  }
  rmSync(docs, { force: true })
})

// A handoff `path` refused at the check (#298, round 2): cause no-handoff, the one steer naming `part`; with write
// evidence at the mtime the read seam answers, R5 reads nothing and adds nothing.
const refusedAtCheck = async (id: string, o: Opts, path: string, part: string, label: string): Promise<void> => {
  const reads: string[] = []
  const r = await make({ ...o, readHandoff: (p: string) => { reads.push(p); return { ok: true, text: "zz-secret-298", mtime: 1000 } } })
  r.serveSessions()
  r.deliver = true
  r.orchestrator(id, { run: id, handoff: path }, { time: { created: 1000 } })
  await r.step(tok(82000), id)
  await r.check(id)
  eq(r.state(id)?.cause, "no-handoff", label + ": cause")
  expect(r.steers.length === 1 && r.steers[0].text.includes(part), label + ": the steer " + JSON.stringify(r.steers))
  wroteAndEnded(r, id, { filePath: path, content: "x" }, "write", "completed", false, { completed: 1000 })
  eq(await r.compact(r5Request(id)), r5Request(id), label + ": the compaction request")
  eq(reads.length, 0, label + ": handoff reads")
  expect(!r.texts().includes("zz-secret-298"), label + ": the handoff's content reached a log or steer")
}

test("#298: M1 and minor 5: with $HOME a fake v2 home, a handoff under the passwd home's .ssh, .netrc, .git-credentials, .config/gh or .local/state/lean-worker is refused; so are /proc, /sys, /dev, the state folder under $HOME and the server's password file (the seam's and runtime.json's); an unknown passwd home refuses every handoff, naming why", async () => {
  const base = join(fx.worktree, "h298m")
  rmSync(base, { force: true, recursive: true })
  const phome = join(base, "phome")
  const v2 = join(base, "v2")
  const home2 = join(base, "home2")
  const put = (p: string): string => { mkdirSync(dirname(p), { recursive: true }); writeFileSync(p, "zz-secret-298\n"); return p }
  mkdirSync(v2, { recursive: true })
  // M1: $HOME is the v2 home (as in the server), the operator's real home only in the passwd entry.
  const m1: Opts = { home: v2, v2Home: v2, passwdHome: phome }
  const pwFile = put(join(base, "ok", "server.pw"))
  const cfg = join(base, "cfg")
  mkdirSync(cfg, { recursive: true })
  writeFileSync(join(cfg, "runtime.json"), JSON.stringify({ opencode2: { passwordFile: "~/secrets/server.pw" } }))
  const env = { LEAN_WORKER_BIN: BIN, LEAN_WORKER_CONFIG_DIR: cfg, OPENCODE_PASSWORD: SECRET, OPENCODE_SERVER_PASSWORD: SECRET, PATH: "/usr/bin:/bin" }
  const cases: Array<[string, Opts, string, string]> = [
    ["passwd ~/.ssh", m1, put(join(phome, ".ssh", "handoff.md")), "inside ~/.ssh (refused: #298)"],
    ["passwd ~/.netrc", m1, put(join(phome, ".netrc")), "is ~/.netrc (refused: #298)"],
    ["passwd ~/.git-credentials", m1, put(join(phome, ".git-credentials")), "is ~/.git-credentials (refused: #298)"],
    ["passwd ~/.config/gh", m1, put(join(phome, ".config", "gh", "hosts.yml")), "inside ~/.config/gh (refused: #298)"],
    ["passwd ~/.local/state/lean-worker", m1, put(join(phome, ".local", "state", "lean-worker", "opencode2", "server.password")), "inside ~/.local/state/lean-worker (refused: #298)"],
    ["$HOME ~/.local/state/lean-worker", { home: home2, v2Home: v2, passwdHome: phome }, put(join(home2, ".local", "state", "lean-worker", "opencode2", "server.password")), "inside ~/.local/state/lean-worker (refused: #298)"],
    ["/proc/self/environ", m1, "/proc/self/environ", "inside /proc (refused: #298)"],
    ["/sys", m1, "/sys/kernel/handoff.md", "inside /sys (refused: #298)"],
    ["/dev/null", m1, "/dev/null", "inside /dev (refused: #298)"],
    ["the passwordFile seam's file", { ...m1, passwordFile: pwFile }, pwFile, "is the server's password file (refused: #298)"],
    ["runtime.json's passwordFile (~/ the passwd home)", { ...m1, env }, put(join(phome, "secrets", "server.pw")), "is the server's password file (refused: #298)"],
    ["no passwd home", { home: v2, v2Home: v2, passwdHome: null }, HANDOFF, "the operator's home (its passwd entry) is not known (the test's passwd home is null)"],
    ["a relative passwd home", { home: v2, v2Home: v2, passwdHome: "home/admin" }, HANDOFF, "the operator's home (its passwd entry) is not known (not an absolute path)"],
  ]
  let n = 0
  for (const [label, o, path, part] of cases) await refusedAtCheck("p298m" + String(++n), o, path, part, label)
  // The same paths with M1's homes swapped back (the passwd home elsewhere) are not refused for that home: the
  // passwd home is what is checked, not a fixed folder.
  const r = await make({ home: v2, v2Home: v2, passwdHome: home2, readHandoff: () => null })
  r.serveSessions()
  r.orchestrator("p298mx", { run: "p298mx", handoff: join(phome, ".ssh", "handoff.md") })
  await r.step(tok(82000), "p298mx")
  await r.check("p298mx")
  eq(r.state("p298mx")?.cause, "line", "the passwd home elsewhere: cause")
})

test("#298: minor 4 and 5 at the read (the plugin's own reader): a hard link (link count 2) made after the check is not read by R3 (the opened file's link count) or R5 (the path's, m3), logged; a folder link turned into ~/.ssh after the check is not read by R3; the link count back at 1 is read", async () => {
  const base = join(fx.worktree, "h298d")
  rmSync(base, { force: true, recursive: true })
  const home = join(base, "home")
  const SECRET_298 = "zz-secret-298d"
  // R9's declaration gate reads the handoff first: a declared `Succession: continue` line carries the secret text.
  const put = (p: string, text = "Succession: continue\n" + SECRET_298 + "\n"): string => { mkdirSync(dirname(p), { recursive: true }); writeFileSync(p, text); return p }
  const setup = async (id: string, path: string): Promise<any> => {
    const r = await make({ home })
    r.serveSessions()
    r.deliver = true
    r.orchestrator(id, { run: id, handoff: path })
    await r.step(tok(82000), id)
    await r.check(id)
    eq(r.state(id)?.cause, "line", id + ": cause")
    return r
  }
  // A hard link made after the check (m3: one present at the check is no-handoff): the handoff file gets a second name
  // (link count 2).
  const hard = put(join(base, "ok", "hard.md"))
  const h = "p298h"
  const r = await setup(h, hard)
  linkSync(hard, join(base, "ok", "hard-2.md"))
  // R5 runs the path's checks (m3: its link count) right before its read, so it refuses at the path, never opening it.
  wroteAndEnded(r, h, { filePath: hard, content: "x" }, "write", "completed", false, { completed: changedOf(hard) })
  eq(await r.compact(r5Request(h)), r5Request(h), "a hard link: the compaction request")
  eq(logged(r, `session ${h}: compaction: no handoff is added: the session's metadata "handoff" is a file with 2 links, not 1`), 1, "a hard link: R5's log " + r.logs.join(" | "))
  // The clock stays (a jump to the real epoch would pass R4's wait and end the reload).
  await r.after(h, { filePath: hard, content: "x" })
  await r.end(h)
  await r.drive(h)
  eq(posts(r).length, 0, "a hard link: creates")
  // The read of the drive (the declaration gate's, the first of R3's reads; the drive keeps the path the check approved)
  // is refused by the opened file's link count (fstat): the gate stands the spawn down, naming the refusal.
  expect(logged(r, `session ${h}: the declaration gate stands the spawn down (the handoff does not read back (the opened handoff file has 2 links, not 1 (a hard link is refused: #298)))`) >= 1, "a hard link: the gate's log " + r.logs.join(" | "))
  expect(!r.texts().includes(SECRET_298) && !JSON.stringify(r.sends).includes(SECRET_298), "a hard link: the content reached a log, steer or send")
  // The second name removed: the same file is read and the succession goes on.
  rmSync(join(base, "ok", "hard-2.md"))
  await r.drive(h)
  eq(posts(r).length, 1, "the link count back at 1: creates")
  // minor 4: the handoff behind a folder link into an allowed folder at the check; the link turned into ~/.ssh before
  // R3's read (while the successor is looked up). The opened file's real path (/proc/self/fd/<fd>) is in ~/.ssh.
  put(join(home, ".ssh", "handoff.md"))
  put(join(base, "real", "handoff.md"), R5_TEXT)
  const link = join(base, "ok", "swap")
  symlinkSync(join(base, "real"), link)
  const path = join(link, "handoff.md")
  const s = "p298s"
  const q = await setup(s, path)
  // Installed before the write and the end: the end event already kicks a drive.
  const serve = q.serve
  let swapped = false
  q.serve = async (p: string, signal: AbortSignal): Promise<Response> => {
    if (!swapped && p.startsWith("/api/session/") && !p.startsWith(`/api/session/${s}`)) {
      swapped = true
      rmSync(link)
      symlinkSync(join(home, ".ssh"), link)
    }
    return await serve(p, signal)
  }
  await q.after(s, { filePath: path, content: "x" })
  await q.end(s)
  await q.drive(s)
  expect(swapped, "the successor was not looked up before the read: " + q.paths.join(" | "))
  eq(posts(q).length, 0, "a link turned into ~/.ssh: creates")
  expect(q.logs.some((l: string) => l.includes(`session ${s}: the declaration gate stands the spawn down (the handoff does not read back (the opened handoff file's real path is refused: `) && l.includes("inside ~/.ssh")), "a link turned into ~/.ssh: the gate's log " + q.logs.join(" | "))
  expect(!q.texts().includes(SECRET_298) && !JSON.stringify(q.sends).includes(SECRET_298), "a link turned into ~/.ssh: the content reached a log, steer or send")
})

// m3 (#298): R1's guard runs the handoff's checks again (deny list, link count) at each read, write or edit it would
// allow; the check itself refuses a handoff that is a hard link.
test("#298: m3: a hard link, a symlink at the handoff path or a parent folder link into ~/.ssh made after the check refuses the allowed read, write and edit with the reason, logged; a hard link present at the check is no-handoff, its steer naming 2 links", async () => {
  const base = join(fx.worktree, "h298l")
  rmSync(base, { force: true, recursive: true })
  const home = join(base, "home")
  const SECRET_M3 = "zz-secret-298l"
  const put = (p: string, text = SECRET_M3 + "\n"): string => { mkdirSync(dirname(p), { recursive: true }); writeFileSync(p, text); return p }
  put(join(home, ".ssh", "handoff.md"))
  const atCheck = async (id: string, path: string): Promise<any> => {
    const r = await make({ home })
    r.serveSessions()
    r.deliver = true
    r.orchestrator(id, { run: id, handoff: path })
    await r.step(tok(82000), id)
    await r.check(id)
    eq(r.state(id)?.cause, "line", id + ": cause")
    for (const tool of ["read", "write"]) await r.allowed(tool, { filePath: path, content: "x" }, id)
    return r
  }
  const refusedNow = async (r: any, id: string, path: string, why: string, label: string): Promise<void> => {
    r.logs.length = 0
    const calls: Array<[string, any]> = [["read", { filePath: path }], ["write", { filePath: path, content: "x" }], ["edit", { filePath: path, oldString: "a", newString: "b" }]]
    for (const [tool, input] of calls) {
      const m = await r.refused(tool, input, `this orchestrator session's handoff path is refused now (`, id)
      expect(m.includes(why) && m.includes(`so this ${tool} is refused`) && m.endsWith("; end your turn"), label + ": the " + tool + " refusal " + JSON.stringify(m))
      eq(logged(r, `session ${id}: a ${tool} of its handoff is refused: `), 1, label + ": the " + tool + " log " + r.logs.join(" | "))
      expect(r.logs.some((l: string) => l.startsWith(`session ${id}: a ${tool} of its handoff is refused: `) && l.includes(why)), label + ": the " + tool + " log's reason " + r.logs.join(" | "))
    }
    await r.refused("shell", { command: "echo x" }, "", id)
    expect(!r.texts().includes(SECRET_M3), label + ": the content reached a log or steer")
  }
  // A hard link made after the check; its second name removed, the calls are allowed again.
  const hard = put(join(base, "ok", "hard.md"))
  const h = "p298lh"
  const r = await atCheck(h, hard)
  linkSync(hard, join(base, "ok", "hard-2.md"))
  await refusedNow(r, h, hard, `the session's metadata "handoff" is a file with 2 links, not 1 (a hard link is refused: #298)`, "a hard link after the check")
  rmSync(join(base, "ok", "hard-2.md"))
  for (const tool of ["read", "write"]) await r.allowed(tool, { filePath: hard, content: "x" }, h)
  // A symlink at the handoff path into ~/.ssh made after the check.
  const at = put(join(base, "ok", "at.md"))
  const s = "p298ls"
  const q = await atCheck(s, at)
  rmSync(at)
  symlinkSync(join(home, ".ssh", "handoff.md"), at)
  await refusedNow(q, s, at, "inside ~/.ssh (refused: #298)", "a symlink at the path after the check")
  // A parent folder link turned into ~/.ssh after the check.
  put(join(base, "real", "handoff.md"), R5_TEXT)
  const folder = join(base, "ok", "dir")
  symlinkSync(join(base, "real"), folder)
  const inFolder = join(folder, "handoff.md")
  const f = "p298lf"
  const p = await atCheck(f, inFolder)
  rmSync(folder)
  symlinkSync(join(home, ".ssh"), folder)
  await refusedNow(p, f, inFolder, "inside ~/.ssh (refused: #298)", "a parent folder link after the check")
  // A hard link present at the check: no usable handoff (no-handoff), the one steer naming the 2 links; R5 reads nothing.
  const present = put(join(base, "ok", "present.md"))
  linkSync(present, join(base, "ok", "present-2.md"))
  await refusedAtCheck("p298lp", { home }, present, `the session's metadata "handoff" is a file with 2 links, not 1 (a hard link is refused: #298)`, "a hard link at the check")
  rmSync(base, { force: true, recursive: true })
})

test("#299: a concurrent writer changing a key between the reloadFailed write and its confirming read is merged and written again (both changes kept); one that keeps changing stops at 3 writes, logged", async () => {
  const failed = { at: new Date(2000).toISOString(), cause: "no-handoff" }
  // Once, replacing the metadata whole without reloadFailed (as a writer that read it before this write).
  const id = "w299m"
  const r = await atLine({ id, failureWaitMs: 1000, meta: { note: "ours" } })
  const before = { ...metaOf(r, id) }
  const update = r.ctx.session.update
  let writes = 0
  r.ctx.session.update = async (q: any) => {
    const answer = await update(q)
    if (++writes === 1) r.sessions.get(id).metadata = { ...before, note: "theirs", extra: 1 }
    return answer
  }
  r.clock = 2000
  await r.drive(id)
  const merged = { ...before, note: "theirs", extra: 1, reloadFailed: failed }
  eq(r.updates.map((u: any) => u.metadata), [{ ...before, reloadFailed: failed }, merged], "the two writes")
  eq(metaOf(r, id), merged, "the metadata: their change and reloadFailed")
  eq([logged(r, `session ${id}: a concurrent writer changed note, extra of its metadata during the reloadFailed write; merged and written again`), logged(r, `session ${id}: reloadFailed {at: ${failed.at}, cause: no-handoff} is in its metadata`)], [1, 1], "logs " + r.logs.join(" | "))
  await r.drive(id)
  eq(r.updates.length, 2, "writes after it holds")
  // A writer that changes a key after every write (keeping reloadFailed): 3 writes, logged, kept.
  const k = "w299k"
  const p = await atLine({ id: k, failureWaitMs: 1000 })
  const pUpdate = p.ctx.session.update
  let n = 0
  p.ctx.session.update = async (q: any) => {
    const answer = await pUpdate(q)
    const s = p.sessions.get(k)
    s.metadata = { ...s.metadata, n: ++n }
    return answer
  }
  p.clock = 2000
  await p.drive(k)
  eq([p.updates.length, p.updates[2]?.metadata?.n, metaOf(p, k).reloadFailed, metaOf(p, k).n], [3, 2, failed, 3], "writes, the third's merged key and the metadata")
  eq(logged(p, `session ${k}: a concurrent writer changed n of its metadata after each of 3 reloadFailed writes`), 1, "logs " + p.logs.join(" | "))
  await p.drive(k)
  eq(p.updates.length, 3, "no further write")
  // A writer that keeps replacing it without reloadFailed: 3 writes, an error logged, written on a later drive.
  const c = "w299c"
  const q = await atLine({ id: c, failureWaitMs: 1000 })
  const base = { ...metaOf(q, c) }
  const qUpdate = q.ctx.session.update
  let m = 0
  let on = true
  q.ctx.session.update = async (x: any) => {
    const answer = await qUpdate(x)
    if (on) q.sessions.get(c).metadata = { ...base, n: ++m }
    return answer
  }
  q.clock = 2000
  await q.drive(c)
  eq([q.updates.length, metaOf(q, c).reloadFailed, q.state(c).cause, q.state(c).reloadFailed], [3, undefined, null, true], "clobbered: writes, metadata, cause and reloadFailed")
  expect(logged(q, "does not show reloadFailed after 3 writes") >= 1, "clobbered: logs " + q.logs.join(" | "))
  on = false
  q.clock = 3000
  await q.drive(c)
  eq([q.updates.length, metaOf(q, c).reloadFailed, metaOf(q, c).n], [4, failed, 3], "clobbered: the later drive's write")
})

// ---- the message read: the plugin's paged GET /api/session/<id>/message through the `server` seam ----

const json = (body: any, status = 200): Response => new Response(typeof body === "string" ? body : JSON.stringify(body), { status, headers: { "content-type": "application/json" } })
const page = (data: any[], next?: string): any => next === undefined ? { data } : { data, cursor: { next } }
const filler = (n: number, from = 0): any[] => Array.from({ length: n }, (_, i) => user("msg_f" + String(from + i).padStart(6, "0")))
const MESSAGE_PATH = "/api/session/s1/message"
const readMake = (o: Opts = {}) => make({ realMessages: true, ...o })
// #281: the check reads newest first (order=desc) and falls back to the whole asc read when that read is out of order.
// The asc cases below answer the desc ask with a message without time.created (out of order), so the whole read runs.
const DESC_PATH = MESSAGE_PATH + "?order=desc&limit=200"
const ascOnly = (serve: (path: string, signal: AbortSignal) => Promise<Response>) =>
  async (path: string, signal: AbortSignal): Promise<Response> => path.includes("order=desc") ? json(page([user("msg_d")], "d1")) : await serve(path, signal)
const fellBack = (r: any): boolean => r.logs.some((l: string) => l.includes("its newest-first message read is not in order") && l.includes("the whole history is read instead"))

test("message read: pages oldest first, 200 a page, following cursor.next; the newest finished step of all pages counts", async () => {
  const r = await readMake()
  r.orchestrator()
  r.serve = ascOnly(async (path: string) => path.includes("cursor=")
    ? json(page([assistant("msg_a2", tok(82000)), user("msg_u9")]))
    : json(page([...filler(199), assistant("msg_a1", tok(10000))], "cur/1+x")))
  await r.check()
  eq(r.paths, [DESC_PATH, MESSAGE_PATH + "?order=asc&limit=200", MESSAGE_PATH + "?cursor=" + encodeURIComponent("cur/1+x") + "&limit=200"], "paths")
  expect(fellBack(r), "the fallback's log: " + r.logs.join(" | "))
  eq([r.state().fill, r.state().cause, r.steers.length], [0.41, "line", 1], "fill, cause and steers from the second page")
  // The session id is encoded in the path.
  const q = await readMake()
  q.orchestrator("s 1/x")
  q.serve = async () => json(page([assistant("msg_b1", tok(10000))]))
  await q.check("s 1/x")
  eq(q.paths, ["/api/session/" + encodeURIComponent("s 1/x") + "/message?order=desc&limit=200", "/api/session/" + encodeURIComponent("s 1/x") + "/message?order=asc&limit=200"], "path of an id to encode")
  eq(q.state("s 1/x").fill, 0.05, "fill")
})

test("message read: an empty page or no cursor.next ends the read; at most 100 pages, a 101st is a failed read (step-read)", async () => {
  // An empty page ends the read even with a cursor.next.
  const r = await readMake()
  r.orchestrator()
  r.serve = ascOnly(async (path: string) => path.includes("cursor=c2") ? json(page([], "c3")) : path.includes("cursor=") ? json(page([assistant("msg_a1", tok(10000))], "c2")) : json(page(filler(200), "c1")))
  await r.check()
  eq(r.paths.length, 1 + 3, "requests (the desc one, then the asc ones) up to the empty page")
  eq([r.state().fill, r.state().cause], [0.05, null], "fill and cause")
  // An empty cursor.next ends it too.
  const e = await readMake()
  e.orchestrator()
  e.serve = ascOnly(async () => json(page([assistant("msg_a1", tok(10000))], "")))
  await e.check()
  eq([e.paths.length, e.state().fill], [1 + 1, 0.05], "requests and fill with an empty cursor.next")
  // Exactly 100 pages: read.
  const q = await readMake()
  q.orchestrator()
  let n = 0
  q.serve = ascOnly(async () => { n++; return n < 100 ? json(page(filler(1, n), "c" + String(n))) : json(page([assistant("msg_b1", tok(82000))])) })
  await q.check()
  eq([q.paths.length, q.state().fill, q.state().cause], [1 + 100, 0.41, "line"], "requests, fill and cause at 100 pages")
  // A cursor.next on the 100th page: the read fails (more than 100 pages), the session blocked with step-read.
  const p = await readMake()
  p.orchestrator()
  p.serve = ascOnly(async () => json(page([assistant("msg_c1", tok(10000))], "more")))
  await p.check()
  eq([p.paths.length, p.state().cause, p.steers.length], [1 + 100, "step-read", 1], "requests, cause and steers past 100 pages")
  expect(p.steers[0].text.includes("GET /api/session/<id>/message has more than 100 pages"), "steer " + p.steers[0].text)
})

test("message read: a non-2xx, no JSON, no data list or a message that is not an object fails the read (step-read); fixed, lifted", async () => {
  const variants: Array<[string, () => Response, string]> = [
    ["500", () => json({ error: "x" }, 500), "GET /api/session/<id>/message answered 500"],
    ["401", () => json({ error: "unauthorized" }, 401), "GET /api/session/<id>/message answered 401"],
    ["no json", () => json("not json"), "GET /api/session/<id>/message answered no JSON"],
    ["a list", () => json([assistant("msg_a1", tok(10000))]), "GET /api/session/<id>/message answered no data list"],
    ["data an object", () => json({ data: {} }), "GET /api/session/<id>/message answered no data list"],
    ["no data", () => json({ cursor: { next: "x" } }), "GET /api/session/<id>/message answered no data list"],
    ["a number", () => json({ data: [assistant("msg_a1", tok(10000)), 7] }), "GET /api/session/<id>/message answered a message that is not an object"],
    ["an array", () => json({ data: [[1]] }), "GET /api/session/<id>/message answered a message that is not an object"],
  ]
  // #281: each answer to the asc read (after an out-of-order desc read), and to the desc read itself: a failed desc read
  // other than out of order is no fallback (one request), named "(newest first)". "a number" lists a message without
  // time.created before the 7, so its desc read is out of order and the asc read's error is the one shown.
  const descPart = (label: string, part: string): string => label === "a number" ? part : part.replace("/message answered", "/message (newest first) answered")
  for (const desc of [false, true]) {
    for (const [label, answer, ascPart] of variants) {
      const part = desc ? descPart(label, ascPart) : ascPart
      const what = (desc ? "desc " : "asc ") + label
      const r = await readMake()
      r.orchestrator()
      r.serve = desc ? async () => answer() : ascOnly(async () => answer())
      await r.check()
      eq([r.state().cause, r.steers.length], ["step-read", 1], what + ": cause and steers")
      expect(r.steers[0].text.includes(part), what + ": steer " + r.steers[0].text)
      if (desc && label !== "a number") eq(r.paths, [DESC_PATH], what + ": no fallback read")
      await r.refused("shell", { command: "echo x" }, "(step-read)")
      r.serve = async () => json(page([assistant("msg_a1", tok(10000))]))
      await r.check()
      eq([r.state().cause, r.state().fill], [null, 0.05], what + ": cause and fill after the fix")
    }
  }
  // The server call itself throwing.
  const q = await readMake()
  q.orchestrator()
  q.serve = async () => { throw new Error("connect ECONNREFUSED") }
  await q.check()
  eq(q.state().cause, "step-read", "cause when the GET throws")
  expect(q.steers[0].text.includes("its messages cannot be read through the server (connect ECONNREFUSED)"), "steer " + q.steers[0].text)
})

test("message read: more than maxReadBytes over all pages fails the read (step-read); at the cap it is read", async () => {
  const first = JSON.stringify(page(filler(10), "c1"))
  const second = JSON.stringify(page([assistant("msg_a1", tok(10000))]))
  const total = Buffer.byteLength(first) + Buffer.byteLength(second)
  // The desc read's own page (out of order) is within each cap; the asc read has its own maxReadBytes.
  const serve = ascOnly(async (path: string) => json(path.includes("cursor=") ? second : first))
  // At the cap exactly: read.
  const r = await readMake({ maxReadBytes: total })
  r.orchestrator()
  r.serve = serve
  await r.check()
  eq([r.paths.length, r.state().fill, r.state().cause], [1 + 2, 0.05, null], "requests, fill and cause at the cap")
  // One byte below: the second page goes past what is left.
  const q = await readMake({ maxReadBytes: total - 1 })
  q.orchestrator()
  q.serve = serve
  await q.check()
  eq([q.paths.length, q.state().cause], [1 + 2, "step-read"], "requests and cause one byte past the cap")
  expect(q.steers[0].text.includes("GET /api/session/<id>/message answered more than " + String(total - 1 - Buffer.byteLength(first)) + " bytes"), "steer " + q.steers[0].text)
  // A single page past the cap.
  const p = await readMake({ maxReadBytes: 100 })
  p.orchestrator()
  p.serve = serve
  await p.check()
  eq([p.paths.length, p.state().cause], [1 + 1, "step-read"], "requests and cause with the first page past the cap")
  expect(p.steers[0].text.includes("answered more than 100 bytes"), "steer " + p.steers[0].text)
})

test("message read: the whole read is bounded by readTimeoutMs: a GET that never answers, a body that never ends, slow pages (step-read)", async () => {
  const hung: Array<[string, (signal: AbortSignal) => Promise<Response>]> = [
    ["no answer", () => new Promise<Response>(() => undefined)],
    ["no body end", async () => new Response(new ReadableStream({ start: (c) => { c.enqueue(new TextEncoder().encode("{\"data\": [")) } }), { status: 200 })],
  ]
  for (const [label, answer] of hung) {
    const r = await readMake({ readTimeoutMs: 100 })
    r.orchestrator()
    r.serve = ascOnly(async (_p: string, signal: AbortSignal) => await answer(signal))
    const started = Date.now()
    await r.check()
    expect(Date.now() - started < 5000, label + ": the check took " + String(Date.now() - started) + " ms")
    eq([r.state().cause, r.steers.length], ["step-read", 1], label + ": cause and steers")
    expect(r.steers[0].text.includes("GET /api/session/<id>/message took longer than its time"), label + ": steer " + r.steers[0].text)
    // #281: the desc read itself hanging: bounded the same, no fallback.
    const d = await readMake({ readTimeoutMs: 100 })
    d.orchestrator()
    d.serve = async (_p: string, signal: AbortSignal) => await answer(signal)
    await d.check()
    eq([d.state().cause, d.paths], ["step-read", [DESC_PATH]], label + ": desc: cause and requests")
    expect(d.steers[0].text.includes("GET /api/session/<id>/message (newest first) took longer than its time"), label + ": desc: steer " + d.steers[0].text)
  }
  // The time is for the whole read, not per page: two pages of 150 ms each pass 250 ms.
  const wait = (ms: number) => new Promise<void>((done) => { setTimeout(done, ms) })
  const slow = async (path: string) => { await wait(150); return json(path.includes("cursor=") ? page([assistant("msg_a1", tok(10000))]) : page(filler(1), "c1")) }
  const q = await readMake({ readTimeoutMs: 250 })
  q.orchestrator()
  q.serve = ascOnly(slow)
  await q.check()
  eq([q.paths.length, q.state().cause], [1 + 2, "step-read"], "requests and cause with two slow pages")
  expect(q.steers[0].text.includes("took longer than its time"), "steer " + q.steers[0].text)
  // One slow page within the time: read.
  const p = await readMake({ readTimeoutMs: 250 })
  p.orchestrator()
  p.serve = ascOnly(async () => { await wait(150); return json(page([assistant("msg_a1", tok(10000))])) })
  await p.check()
  eq([p.state().fill, p.state().cause], [0.05, null], "fill and cause with one slow page")
})

// ---- the plugin's own defaults: GET /api/model and the message read, the command, the stamps ----

const service = join(fx.home, ".config", "opencode", "service.json")
const seen: Array<{ url: string; authorization: string | undefined }> = []
let modelReply: { status: number; body: any } = { status: 200, body: limits([["acme", "m", { context: 200000 }]]) }
let messageReply: { status: number; body: any } = { status: 200, body: page([assistant("msg_a1", tok(82000))]) }
const server = createServer((req, res) => {
  seen.push({ url: String(req.url), authorization: req.headers.authorization })
  const reply = String(req.url).startsWith("/api/session/") ? messageReply : modelReply
  res.writeHead(reply.status, { "content-type": "application/json" })
  res.end(JSON.stringify(reply.body))
})
await new Promise<void>((done) => { server.listen(0, "127.0.0.1", () => done()) })
const port = (server.address() as any).port
mkdirSync(join(fx.home, ".config", "opencode"), { recursive: true })

test("GET /api/model: the plugin asks 127.0.0.1:<service.json port> for the session's location with Basic opencode:<password>", async () => {
  writeFileSync(service, JSON.stringify({ port, password: SECRET }))
  seen.length = 0
  modelReply = { status: 200, body: limits([["acme", "m", { context: 400000, input: 200000 }]]) }
  const r = await make({ realModels: true, realServer: true })
  r.orchestrator()
  await r.step(tok(82000))
  await r.check()
  eq(seen.length, 1, "requests")
  eq(seen[0].url, "/api/model?location%5Bdirectory%5D=" + encodeURIComponent(fx.worktree), "url")
  eq(seen[0].authorization, "Basic " + Buffer.from("opencode:" + SECRET, "utf8").toString("base64"), "authorization")
  eq([r.state().fill, r.state().cause], [0.41, "line"], "fill and cause")
  expect(!r.texts().includes(SECRET), "the password appears in " + r.texts())
})

test("message read: the plugin's own GET asks 127.0.0.1:<service.json port> with Basic opencode:<password>, as GET /api/model; a refused one blocks (step-read), never the password", async () => {
  writeFileSync(service, JSON.stringify({ port, password: SECRET }))
  seen.length = 0
  modelReply = { status: 200, body: limits([["acme", "m", { context: 200000 }]]) }
  messageReply = { status: 200, body: page([user("msg_u1"), assistant("msg_a1", tok(82000))]) }
  const r = await make({ realModels: true, realMessages: true, realServer: true })
  r.orchestrator()
  await r.check()
  const basic = "Basic " + Buffer.from("opencode:" + SECRET, "utf8").toString("base64")
  // #281: the desc read first; its messages have no time.created (out of order), so the asc read follows.
  eq(seen.map((s) => s.url).sort(), ["/api/model?location%5Bdirectory%5D=" + encodeURIComponent(fx.worktree), DESC_PATH, MESSAGE_PATH + "?order=asc&limit=200"].sort(), "urls")
  eq(seen.map((s) => s.authorization), [basic, basic, basic], "authorizations")
  eq([r.state().fill, r.state().cause, r.steers.length], [0.41, "line", 1], "fill, cause and steers from the served messages")
  messageReply = { status: 401, body: { error: "unauthorized" } }
  const q = await make({ realModels: true, realMessages: true, realServer: true })
  q.orchestrator()
  await q.check()
  eq(q.state().cause, "step-read", "cause on 401")
  expect(q.steers[0].text.includes("GET /api/session/<id>/message (newest first) answered 401"), "steer " + q.steers[0].text)
  expect(!(r.texts() + q.texts()).includes(SECRET), "the password appears in " + r.texts() + q.texts())
  messageReply = { status: 200, body: page([assistant("msg_a1", tok(82000))]) }
})

test("GET /api/model: a refused answer or a service.json that is no JSON blocks with a fixed text, never the password", async () => {
  writeFileSync(service, JSON.stringify({ port, password: SECRET }))
  modelReply = { status: 401, body: { error: "unauthorized" } }
  const r = await make({ realModels: true, realServer: true })
  r.orchestrator()
  await r.step(tok(10000))
  await r.check()
  eq(r.state().cause, "unknown-limit", "cause on 401")
  expect(r.steers[0].text.includes("GET /api/model answered 401"), "steer " + r.steers[0].text)
  writeFileSync(service, "{\"port\": " + String(port) + ", \"password\": \"" + SECRET)
  const q = await make({ realModels: true, realServer: true })
  q.orchestrator()
  await q.step(tok(10000))
  await q.check()
  eq(q.state().cause, "unknown-limit", "cause on a broken service.json")
  expect(q.steers[0].text.includes("the v2 home's service.json cannot be read as {port, password}"), "steer " + q.steers[0].text)
  writeFileSync(service, JSON.stringify({ port: 0, password: SECRET }))
  const p = await make({ realModels: true, realServer: true })
  p.orchestrator()
  await p.step(tok(10000))
  await p.check()
  expect(p.steers[0].text.includes("has no usable port and password"), "steer " + p.steers[0].text)
  const all = r.texts() + q.texts() + p.texts()
  expect(!all.includes(SECRET), "the password appears in " + all)
  modelReply = { status: 200, body: limits([["acme", "m", { context: 200000 }]]) }
})

test("command: the real run passes the argv to the file with no shell, without a password variable; a non-zero exit is its error line", async () => {
  const dir = join(fx.scratch, "bin")
  const config = join(fx.scratch, "config")
  mkdirSync(dir, { recursive: true })
  mkdirSync(config, { recursive: true })
  const bin = join(dir, "LeanWorker")
  const argvFile = join(fx.scratch, "argv.txt")
  const envFile = join(fx.scratch, "env.txt")
  writeFileSync(bin, "#!/bin/sh\nfor a in \"$@\"; do printf '%s\\n' \"$a\"; done > '" + argvFile + "'\n/usr/bin/env > '" + envFile + "'\n"
    + "if [ -f \"$LEAN_WORKER_CONFIG_DIR/broken\" ]; then printf '%s\\n' '{\"error\":\"context-line.json invalid: schema\"}'; exit 2; fi\n"
    + "printf '%s\\n' '{\"schema\":1,\"default\":0.4,\"resolved\":{\"model\":\"acme/m\",\"line\":0.4}}'\n")
  chmodSync(bin, 0o755)
  const env = { LEAN_WORKER_BIN: bin, LEAN_WORKER_CONFIG_DIR: config, OPENCODE_PASSWORD: SECRET, OPENCODE_SERVER_PASSWORD: SECRET, PATH: "/usr/bin:/bin" }
  const r = await make({ env, realRun: true })
  r.orchestrator()
  await r.step(tok(82000))
  await r.check()
  eq(readFileSync(argvFile, "utf8"), "context-line\n--model\nacme/m\n--json\n", "argv")
  const childEnv = readFileSync(envFile, "utf8")
  expect(!childEnv.includes(SECRET) && childEnv.includes("LEAN_WORKER_CONFIG_DIR=" + config + "\n"), "the command's env: " + childEnv)
  eq([r.state().line, r.state().cause], [0.4, "line"], "line and cause")
  writeFileSync(join(config, "broken"), "")
  const q = await make({ env, realRun: true })
  q.orchestrator()
  await q.step(tok(10000))
  await q.check()
  eq(q.state().cause, "line-file", "cause on exit 2")
  expect(q.steers[0].text.includes("context-line.json is invalid (C3): context-line.json invalid: schema"), "steer " + q.steers[0].text)
  rmSync(join(config, "broken"))
  const p = await make({ env: { ...env, LEAN_WORKER_BIN: join(dir, "missing") }, realRun: true })
  p.orchestrator()
  await p.step(tok(10000))
  await p.check()
  eq(p.state().cause, "line-file", "cause when the command does not exist")
  expect(p.steers[0].text.includes("context-line did not run"), "steer " + p.steers[0].text)
})

test("stamp: a change of size or mtime of the user's context-line.json, or of the shipped one beside the launcher, re-runs the command", async () => {
  const dir = join(fx.scratch, "stamp-bin")
  const config = join(fx.scratch, "stamp-config")
  mkdirSync(dir, { recursive: true })
  mkdirSync(config, { recursive: true })
  const bin = join(dir, "LeanWorker")
  writeFileSync(bin, "#!/bin/sh\nexit 0\n")
  chmodSync(bin, 0o755)
  const r = await make({ env: { LEAN_WORKER_BIN: bin, LEAN_WORKER_CONFIG_DIR: config }, realStamp: true })
  r.orchestrator()
  await r.step(tok(10000))
  await r.check()
  await r.check()
  eq(r.runs.length, 1, "runs with no file")
  writeFileSync(join(config, "context-line.json"), "{\"schema\":1}")
  await r.check()
  eq(r.runs.length, 2, "runs after the user's file appeared")
  await r.check()
  eq(r.runs.length, 2, "runs with the user's file unchanged")
  writeFileSync(join(config, "context-line.json"), "{\"schema\":1 }")
  await r.check()
  eq(r.runs.length, 3, "runs after the user's file grew")
  writeFileSync(join(dir, "context-line.json"), "{\"schema\":1,\"default\":0.4}")
  await r.check()
  eq(r.runs.length, 4, "runs after the shipped file appeared")
})

// ---- reload pack R2 (#291, #292, #300, #301, #302, #303, #304, #305) ----

// The registered keys of the process-wide instance counter and live mark (#291), of the succession marks (M1') and of
// the drive chain every instance shares.
const INSTANCES_KEY = Symbol.for("lean-worker-reload.instances")
const LIVE_KEY = Symbol.for("lean-worker-reload.live")
const SUCCESSIONS_KEY = Symbol.for("lean-worker-reload.successions")
const DRIVES_KEY = Symbol.for("lean-worker-reload.drives")
// #291: the number of the instance set up last, and the live mark (the highest number whose hook fired).
const newestNumber = (): number => (globalThis as any)[INSTANCES_KEY]?.last
const liveNow = (): unknown => (globalThis as any)[LIVE_KEY]?.live
// #291: a hook of `x` that does nothing else: execute.after of a session it holds no state for.
const wake = async (x: any, label: string): Promise<void> => { await x.after(label + "-none") }

test("#291: with two instances in one process, once the newer one's hook fired only the newer drives: the older one's drive does no read, its hooks still run (its check, its tool guard) and the marks stay shared (its guard adopts the newer's R4)", async () => {
  const id = "x291a"
  const r = await atLine({ id })
  wroteAndEnded(r, id)
  const q = await fresh(r)
  // The newer instance is set up after the older one and its hook fires before the older one is asked to drive.
  await wake(q, id)
  await noDrive(r, id, "the older instance")
  eq(posts(r, q).length, 0, "creates by the older instance's drive")
  const reads = r.reads.length
  await r.check(id)
  expect(r.reads.length > reads, "the older instance's check read nothing")
  eq(r.state(id).cause, "line", "the older instance's check")
  await r.refused("shell", { command: "echo x" }, "context line", id)
  await q.check(id)
  await q.drive(id)
  const next = successorIdOf("repo", id, 2)
  eq([posts(q).length, promptsTo(q, next).length], [1, 1], "the newer instance creates and prompts")
  q.clock = 1000 + 600000
  await q.drive(id)
  eq(metaOf(q, id).reloadFailed?.cause, "successor-first-step", "the newer instance's R4")
  await r.allowed("shell", { command: "echo x" }, id)
  eq([r.state(id).cause, r.state(id).reloadFailed, logged(r, adoptedLine(id, "successor-first-step", new Date(601000).toISOString()))], [null, true, 1], "the older instance's guard adopts the newer one's decision")
  eq(footprint(r)[3], 0, "sends by the older instance")
})

test("#291: the drive timer and the scan of an older instance whose hook fired keep running while a newer one is set up but silent, and clear themselves with one log line each once the newer one's first hook fired, never scheduled again", async () => {
  const r = await make({ driveIntervalMs: 10, scanFirstMs: 10, scanIntervalMs: 10 })
  r.serveSessions()
  const q = await make({ share: r })
  // The older instance's hook fires after the newer one's setup; the newer one stays silent.
  await wake(r, "x291b-r")
  const scans = r.paths.length
  await sleep(80)
  await settle()
  eq(logged(r, "stops:"), 0, "the older instance's stop lines while the newer one is silent")
  expect(r.paths.length > scans, "the older instance's scan stopped while the newer one was silent")
  await wake(q, "x291b-q")
  for (let i = 0; i < 50 && logged(r, "stops: a newer instance") < 2; i++) await sleep(10)
  await settle()
  const why = "stops: a newer instance of the plugin has taken this process's hooks"
  eq([logged(r, "the drive timer " + why), logged(r, "the scan of root sessions " + why)], [1, 1], "the older instance's lines")
  const before = [...footprint(r), r.logs.length]
  await sleep(60)
  await settle()
  eq([...footprint(r), r.logs.length], before, "the older instance after its timers stopped (not scheduled again)")
  eq(logged(q, "stops: a newer instance"), 0, "lines of the newer instance")
})

test("#291: a non-object or malformed counter under the registered key is replaced: the instance set up then is the newest and drives", async () => {
  let n = 0
  for (const bad of ["x", 7, null, [], {}, { last: "3" }, { last: -1 }, { last: 1.5 }, { last: Number.MAX_SAFE_INTEGER + 2 }] as any[]) {
    const id = "x291c" + String(++n)
    ;(globalThis as any)[INSTANCES_KEY] = bad
    const r = await atLine({ id })
    const c = (globalThis as any)[INSTANCES_KEY]
    expect(isObj(c) && c !== bad && Number.isSafeInteger(c.last) && c.last >= 1, JSON.stringify(bad) + ": the counter after the setup: " + JSON.stringify(c))
    const reads = r.reads.length
    await r.drive(id)
    expect(r.reads.length > reads, JSON.stringify(bad) + ": the new instance's drive read nothing")
  }
})

test("#291: an older instance whose hooks fire keeps driving while a newer one is set up but silent: its drive creates and prompts the successor; the newer one is not superseded either (its probe from the scan, then its drive reads)", async () => {
  const id = "x291s"
  const r = await atLine({ id })
  wroteAndEnded(r, id)
  const q = await fresh(r)
  await r.check(id)
  await r.drive(id)
  const next = successorIdOf("repo", id, 2)
  eq([posts(r).length, promptsTo(r, next).length, posts(q).length, q.steers.length], [1, 1, 0, 0], "the older instance's drive while the newer one is silent")
  eq(logged(r, "stops:"), 0, "stop lines of the older instance")
  await q.api.scan()
  await kicked()
  eq(q.state(id)?.cause, "line", "the newer instance's state from its probe")
  const before = footprint(q)
  await q.drive(id)
  expect(footprint(q).join() !== before.join(), "the newer silent instance's drive asked nothing: " + JSON.stringify(footprint(q)))
})

test("#291: a drive of the older instance queued in the shared chain runs while the newer one is silent, and returns at once (no read, no send) once the newer one's first hook fired while it waited", async () => {
  const id = "x291q"
  const r = await atLine({ id })
  wroteAndEnded(r, id)
  const q = await fresh(r)
  const drives: Map<string, Promise<void>> = (globalThis as any)[DRIVES_KEY]
  // Another drive holds the chain; the older one's drive queues behind it.
  const first = deferred<void>()
  drives.set(id, first.promise)
  const queued = footprint(r)
  const a = r.api.drive(id)
  await settle()
  eq(footprint(r), queued, "the older instance's drive while the chain is held")
  first.resolve()
  await a
  await settle()
  const next = successorIdOf("repo", id, 2)
  eq([posts(r).length, promptsTo(r, next).length], [1, 1], "the older instance's queued drive while the newer one is silent")
  const second = deferred<void>()
  drives.set(id, second.promise)
  const before = footprint(r)
  const b = r.api.drive(id)
  await settle()
  await wake(q, id)
  second.resolve()
  await b
  await settle()
  eq(footprint(r), before, "the older instance's drive queued before the newer one's first hook (reads, gets, server, sends, updates, steers)")
  await noDrive(r, id, "the older instance's next drive")
})

test("#291: the first hook of the newer instance (its check, tool guard, execute.after or compaction) supersedes the older: the live mark is the newer's number, the older's next drive does nothing, its hooks still run (its check reads), and a hook of the older after the newer's never brings it back (the mark never goes down)", async () => {
  for (const kind of ["check", "before", "after", "compaction"]) {
    const id = "x291k" + kind.slice(0, 2)
    const r = await atLine({ id })
    wroteAndEnded(r, id)
    const older = newestNumber()
    const q = await fresh(r)
    const newer = newestNumber()
    eq(liveNow(), older, kind + ": the live mark once only the older instance's hook fired")
    if (kind === "check") await q.check(id)
    else if (kind === "before") await q.call("shell", { command: "echo x" }, id).catch(() => undefined)
    else if (kind === "after") await q.after(id)
    else await q.compact({ sessionID: id })
    await kicked()
    eq(liveNow(), newer, kind + ": the live mark after the newer instance's hook")
    await noDrive(r, id, kind)
    const reads = r.reads.length
    await r.check(id)
    expect(r.reads.length > reads, kind + ": the older instance's check read nothing")
    await r.after(id)
    eq(liveNow(), newer, kind + ": the live mark after the older instance's hooks")
    await noDrive(r, id, kind + ", after the older instance's hooks")
  }
})

test("#291: before any hook fired (live 0, as right after a server start) no instance is superseded: two instances set up one after the other both run their drive timers and scans, with no stop line; a third one's first hook stops both", async () => {
  ;(globalThis as any)[LIVE_KEY] = { live: 0 }
  const r = await make({ driveIntervalMs: 10, scanFirstMs: 10, scanIntervalMs: 10 })
  r.serveSessions()
  const q = await make({ share: r, driveIntervalMs: 10, scanFirstMs: 10, scanIntervalMs: 10 })
  q.serveSessions()
  await sleep(80)
  await settle()
  eq([logged(r, "stops:"), logged(q, "stops:"), liveNow()], [0, 0, 0], "stop lines of the older and the newer instance, the live mark")
  const scans = (x: any): number => x.paths.filter((p: string) => p.startsWith("/api/session?")).length
  expect(scans(r) >= 2 && scans(q) >= 2, "scans of the older and the newer instance: " + JSON.stringify([scans(r), scans(q)]))
  const p = await make({ share: r })
  await wake(p, "x291z")
  for (let i = 0; i < 50 && logged(r, "stops: a newer instance") + logged(q, "stops: a newer instance") < 4; i++) await sleep(10)
  await settle()
  eq([logged(r, "stops: a newer instance"), logged(q, "stops: a newer instance"), logged(p, "stops:")], [2, 2, 0], "stop lines once the third instance's hook fired")
})

test("#291: a non-object or malformed live mark under its registered key is replaced by {live: 0}: the instance it superseded drives again; a malformed counter restarts at the live mark, so the instance set up then is not superseded and drives", async () => {
  let n = 0
  for (const bad of ["x", 7, null, [], {}, { live: "3" }, { live: -1 }, { live: 1.5 }, { live: Number.MAX_SAFE_INTEGER + 2 }] as any[]) {
    const id = "x291l" + String(++n)
    const what = JSON.stringify(bad)
    const r = await atLine({ id })
    wroteAndEnded(r, id)
    const q = await fresh(r)
    await wake(q, id)
    await noDrive(r, id, what + ": superseded")
    ;(globalThis as any)[LIVE_KEY] = bad
    await r.drive(id)
    const l = (globalThis as any)[LIVE_KEY]
    expect(isObj(l) && l !== bad && l.live === 0, what + ": the live mark after the drive: " + JSON.stringify(l))
    eq([posts(r).length, posts(q).length], [1, 0], what + ": creates by the older instance once the mark was replaced, by the newer")
  }
  const high = newestNumber() + 1000
  ;(globalThis as any)[LIVE_KEY] = { live: high }
  ;(globalThis as any)[INSTANCES_KEY] = { last: "x" }
  const c = await atLine({ id: "x291lc" })
  eq([newestNumber(), liveNow()], [high + 1, high + 1], "the counter restarted at the live mark, the mark after the new instance's check")
  wroteAndEnded(c, "x291lc")
  await c.drive("x291lc")
  eq(posts(c).length, 1, "creates by the instance set up after the counter was replaced")
})

test("#291: a turn-end event of a session at its line marks the instance live only when that session's hooks fired on it: not on an instance holding it from its scan's probe alone", async () => {
  const id = "x291e"
  const r = await atLine({ id })
  const older = newestNumber()
  const q = await fresh(r)
  await q.api.scan()
  await kicked()
  eq(q.state(id)?.cause, "line", "the newer instance's state from its probe")
  ;(globalThis as any)[LIVE_KEY] = { live: 0 }
  await q.end(id)
  await kicked()
  eq(liveNow(), 0, "the live mark after the end event on the instance no hook of the session fired on")
  await r.end(id)
  await kicked()
  eq(liveNow(), older, "the live mark after the end event on the instance the session's hooks fired on")
  await q.end(id)
  await kicked()
  eq(liveNow(), older, "the live mark after another end event on the newer instance")
})

// #292: an orchestrator `id` at its line whose crossing step (the first finished step over the line) lists `created` as
// its time.created (null: no time), the wait 1000.
const atLineCrossing = async (id: string, created: number | null, o: LineOpts = {}): Promise<any> => {
  const r = await make({ failureWaitMs: 1000, ...o })
  r.serveSessions()
  r.deliver = o.deliver ?? true
  r.orchestrator(id, { run: id })
  rmSync(HANDOFF, { force: true, recursive: true })
  writeFileSync(HANDOFF, CONTINUE_TEXT)
  const mid = "msg_cr" + String(++messageNumber).padStart(6, "0")
  r.message(assistant(mid, tok(82000), { sessionID: id, ...(created === null ? {} : { time: { created } }) }), id)
  await r.event(mid, tok(82000), id)
  await r.check(id)
  expect(r.state(id)?.cause === "line", "not at its line: " + JSON.stringify(r.state(id)))
  return r
}

test("#292: no-handoff's clock starts at the crossing message's time.created, so a reload before the line steer is listed does not restart it (never before the wait from the crossing); without it, the reloaded instance's line steer, else when it saw the line", async () => {
  const id = "x292c"
  const r = await atLineCrossing(id, 1000, { deliver: false })
  r.clock = 1500
  await r.drive(id)
  eq([r.state(id).cause, metaOf(r, id).reloadFailed], ["line", undefined], "the first instance before the wait")
  const q = await fresh(r, { failureWaitMs: 1000 })
  q.clock = 1800
  await q.check(id)
  eq(q.state(id)?.cause, "line", "the reloaded instance at its line")
  q.clock = 1999
  await q.drive(id)
  eq([q.state(id).cause, metaOf(q, id).reloadFailed], ["line", undefined], "a moment before the wait from the crossing")
  q.clock = 2000
  await q.drive(id)
  eq([q.state(id).cause, metaOf(q, id).reloadFailed], [null, { at: new Date(2000).toISOString(), cause: "no-handoff" }], "at the wait from the crossing")
  for (const listed of [true, false]) {
    const nid = listed ? "x292s" : "x292l"
    const p = await atLineCrossing(nid, null, { deliver: false })
    const s = await fresh(p, { failureWaitMs: 1000 })
    s.deliver = listed
    s.clock = 1800
    await s.check(nid)
    s.clock = 2799
    await s.drive(nid)
    eq([s.state(nid).cause, metaOf(s, nid).reloadFailed], ["line", undefined], nid + ": no time.created, a moment before the wait from 1800")
    s.clock = 2800
    await s.drive(nid)
    eq(metaOf(s, nid).reloadFailed, { at: new Date(2800).toISOString(), cause: "no-handoff" }, nid + ": no time.created, at the wait from 1800")
  }
})

const interruptPath = (next: string): string => `/api/session/${next}/interrupt`

test("#300: after the sweep's confirmed archive the archived successor is interrupted once (POST /api/session/<id>/interrupt, body {}); no interrupt when the archive is refused or not confirmed", async () => {
  const id = "x300a"
  const { r, next } = await prompted(id)
  r.onSend = async (method: string, path: string) => method === "POST" && path === interruptPath(next) ? json({ data: { interrupted: true } }) : undefined
  reloadFailedBy(r, id)
  await r.drive(id)
  eq(r.sent("POST", interruptPath(next)).map((s: any) => s.body), [{}], "the interrupt and its body")
  const archivedAt = r.sends.findIndex((s: any) => s.method === "PATCH" && s.path === "/api/session/" + next && s.body?.archived === true)
  const interruptAt = r.sends.findIndex((s: any) => s.path === interruptPath(next))
  expect(archivedAt >= 0 && archivedAt < interruptAt, "the interrupt is not after the archive: " + JSON.stringify(r.sends))
  eq([isArchived(r, next), logged(r, sweptLine(id, next)), logged(r, `session ${id}: its archived successor ${next} is interrupted (a turn was running)`)], [true, 1, 1], "archived, the sweep's line, the interrupt's line")
  await r.drive(id)
  eq(r.sent("POST", interruptPath(next)).length, 1, "interrupts once the sweep settled")
  for (const how of ["refused", "unconfirmed"]) {
    const pid = "x300" + how
    const p = await prompted(pid)
    p.r.onSend = async (method: string, path: string) => method === "PATCH" && path === "/api/session/" + p.next ? (how === "refused" ? json({ error: "boom" }, 500) : json({ data: {} })) : undefined
    reloadFailedBy(p.r, pid)
    await p.r.drive(pid)
    eq([p.r.sent("PATCH", "/api/session/" + p.next).length, isArchived(p.r, p.next), p.r.sent("POST", interruptPath(p.next)).length, logged(p.r, sweepFailed(pid))], [1, false, 0, 1], how + ": the archive, no interrupt")
  }
})

test("#300: an interrupt that fails or hangs (bounded) is only logged: the sweep settled, the successor archived, the predecessor unblocked and live, no second interrupt", async () => {
  for (const how of ["fails", "hangs"]) {
    const id = how === "fails" ? "x300f" : "x300h"
    const { r, next } = await prompted(id)
    r.onSend = async (method: string, path: string) => {
      if (method !== "POST" || path !== interruptPath(next)) return undefined
      return how === "fails" ? json({ error: "boom" }, 500) : await new Promise<Response>(() => undefined)
    }
    reloadFailedBy(r, id)
    const started = Date.now()
    await r.drive(id)
    const took = Date.now() - started
    expect(how === "fails" || took < 9000, how + ": the drive took " + String(took) + " ms")
    eq([r.sent("POST", interruptPath(next)).length, isArchived(r, next), logged(r, sweptLine(id, next)), logged(r, `session ${id}: its archived successor ${next} could not be interrupted (`)],
      [1, true, 1, 1], how + ": the interrupt, archived, the sweep's line, the failure's line")
    eq([r.state(id).cause, r.state(id).reloadFailed, isArchived(r, id)], [null, true, false], how + ": the predecessor unblocked and live")
    await r.drive(id)
    eq([r.sent("POST", interruptPath(next)).length, r.sent("PATCH", "/api/session/" + next).length, logged(r, sweepFailed(id))], [1, 1, 0], how + ": the next drive")
    await r.allowed("shell", { command: "echo x" }, id)
  }
})

test("#301: afterCreate, overdue's re-read and the sweep take a step by one rule: a failed idle before it or a failed step is no step (successor-first-step, the successor archived), a good step is one (no cause, the successor kept)", async () => {
  const shapes: Array<[string, boolean, (r: any, next: string) => void]> = [
    ["a failed idle before the step", false, (r, next) => { r.message({ id: "msg_idlef" + String(++messageNumber).padStart(6, "0"), type: "idle", outcome: "failed" }, next); successorStep(r, next) }],
    ["a failed step", false, (r, next) => successorStep(r, next, { finish: "error" })],
    ["a good step", true, (r, next) => successorStep(r, next)],
  ]
  let n = 0
  for (const [label, good, act] of shapes) {
    n++
    // afterCreate: the drive reads the successor's messages.
    const ida = "x301a" + String(n)
    const a = await prompted(ida, { failureWaitMs: 1000 })
    act(a.r, a.next)
    await a.r.drive(ida)
    eq([metaOf(a.r, ida).reloadFailed?.cause, isArchived(a.r, a.next), isArchived(a.r, ida)], good ? [undefined, false, true] : ["successor-first-step", true, false], label + ": afterCreate")
    // overdue: the predecessor's reads failing at the wait, the successor's messages re-read.
    const ido = "x301o" + String(n)
    const o = await prompted(ido, { failureWaitMs: 1000 })
    act(o.r, o.next)
    predecessorReads(o.r, ido, true)
    o.r.clock = 2000
    await o.r.drive(ido)
    eq([o.r.state(ido).cause, o.r.state(ido).reloadFailed], good ? ["line", false] : [null, true], label + ": overdue")
    predecessorReads(o.r, ido, false)
    o.r.clock = 2500
    await o.r.drive(ido)
    eq([isArchived(o.r, o.next), isArchived(o.r, ido)], good ? [false, true] : [true, false], label + ": after overdue, once the reads answer")
    // The sweep: another instance's R4 in the metadata.
    const ids = "x301s" + String(n)
    const s = await prompted(ids, { failureWaitMs: 1000 })
    act(s.r, s.next)
    reloadFailedBy(s.r, ids)
    await s.r.drive(ids)
    eq([isArchived(s.r, s.next), logged(s.r, sweptLine(ids, s.next)), logged(s.r, keptLine(ids, s.next))], good ? [false, 0, 1] : [true, 1, 0], label + ": the sweep")
  }
})

test("#302: after a server restart (fresh marks) two failed re-reads of the successor's messages decide nothing: successor-first-step only one wait after the first failed re-read, whose time every instance shares", async () => {
  const id = "x302"
  const { r, next } = await prompted(id, { failureWaitMs: 1000 })
  ;(globalThis as any)[SUCCESSIONS_KEY].delete(id)
  const failingNext = (x: any) => async (m: string): Promise<any> => {
    if (m === next) throw new Error("the successor's read failed")
    return (x.msgs.get(m) ?? []).map((v: any) => ({ ...v }))
  }
  const q = await fresh(r, { failureWaitMs: 1000 })
  q.readMessages = failingNext(q)
  q.clock = 5000
  await q.check(id)
  for (const at of [5000, 5999]) {
    q.clock = at
    await q.drive(id)
    eq([q.state(id).cause, q.state(id).reloadFailed, metaOf(q, id).reloadFailed], ["line", false, undefined], "the re-read failing at " + String(at))
  }
  eq(logged(q, `session ${id}: successor-first-step is not decided: whether its successor ${next} took a step could not be read`), 2, "the undecided log lines")
  // Another instance (a reload) at one wait after the first failed re-read: its own first failed re-read is now.
  const p = await fresh(r, { failureWaitMs: 1000 })
  p.readMessages = failingNext(p)
  p.clock = 6000
  await p.check(id)
  await p.drive(id)
  eq([p.state(id).cause, p.state(id).reloadFailed], [null, true], "decided one wait after the first failed re-read (the shared time)")
  eq(logged(p, `session ${id}: unblocked: the reload failed (successor-first-step`), 1, "the unblock")
})

test("#303: a predecessor read at 404 settles the pending sweep with its log line: no sweep after it, nothing archived or unblocked anew", async () => {
  const id = "x303g"
  const { r, next } = await prompted(id)
  r.onSend = async (method: string, path: string) => method === "PATCH" && path === "/api/session/" + next ? json({ error: "boom" }, 500) : undefined
  reloadFailedBy(r, id)
  await r.drive(id)
  eq([r.sent("PATCH", "/api/session/" + next).length, logged(r, sweepFailed(id))], [1, 1], "the sweep failing")
  const unblocks = logged(r, "unblocked: the reload failed")
  r.sessions.delete(id)
  r.onSend = null
  await r.drive(id)
  eq(logged(r, `session ${id}: its successor is not swept: the predecessor itself is gone`), 1, "the 404's log line")
  await r.drive(id)
  eq([r.sent("PATCH", "/api/session/" + next).length, isArchived(r, next), logged(r, sweepFailed(id)), logged(r, "unblocked: the reload failed")], [1, false, 1, unblocks], "after it: no PATCH, nothing archived, no sweep failure, no unblock")
})

test("#303: an archive of the successor that is always refused settles the sweep at twice the wait with a line naming what was open; it unblocks and archives nothing new, and a pending reloadFailed write is still retried", async () => {
  const id = "x303d"
  const { r, next } = await prompted(id, { failureWaitMs: 1000 })
  r.onSend = async (method: string, path: string) => method === "PATCH" && path === "/api/session/" + next ? json({ error: "boom" }, 500) : undefined
  reloadFailedBy(r, id)
  r.clock = 1500
  await r.drive(id)
  const tries = (): number => r.sent("PATCH", "/api/session/" + next).length
  r.clock = 3499
  await r.drive(id)
  eq([tries(), logged(r, "the sweep after reloadFailed gives up")], [2, 0], "a moment before twice the wait: retried")
  const unblocks = logged(r, "unblocked: the reload failed")
  r.clock = 3500
  await r.drive(id)
  const line = r.logs.find((l: string) => l.includes(`session ${id}: the sweep after reloadFailed gives up after `)) ?? ""
  expect(line.includes(`its successor ${next} was not settled (last: `) && line.endsWith("; it is left as it is"), "the deadline's line: " + JSON.stringify(line) + " in " + r.logs.join(" | "))
  eq([tries(), logged(r, "the sweep after reloadFailed gives up")], [2, 1], "at twice the wait: settled, no PATCH")
  r.onSend = null
  r.clock = 5000
  await r.drive(id)
  eq([tries(), isArchived(r, next), isArchived(r, id), logged(r, "unblocked: the reload failed"), logged(r, "gives up")], [2, false, false, unblocks, 1], "afterwards: nothing archived, nothing unblocked anew")
  // Its own R4 with its write failing too: the write is retried past the deadline and lands; the settled sweep archives nothing.
  const wid = "x303w"
  const w = await prompted(wid, { failureWaitMs: 1000 })
  failingWrite(w.r, wid, w.next, true)
  w.r.clock = 2000
  await w.r.drive(wid)
  eq([w.r.state(wid).reloadFailed, metaOf(w.r, wid).reloadFailed, logged(w.r, sweepFailed(wid))], [true, undefined, 1], "decided, its write and its sweep failing")
  const updates = w.r.updates.length
  w.r.clock = 4000
  await w.r.drive(wid)
  expect(w.r.updates.length > updates, "the write was not tried again at the deadline")
  w.r.updateFail = null
  w.r.onSend = null
  w.r.clock = 4100
  await w.r.drive(wid)
  eq([metaOf(w.r, wid).reloadFailed, isArchived(w.r, w.next), w.r.sent("PATCH", "/api/session/" + w.next).length, logged(w.r, `session ${wid}: the sweep after reloadFailed gives up`)], [A_FAILED, false, 1, 1], "the write lands; the sweep settled at its deadline, nothing archived")
})

test("#304: a session at its line anew after a compaction and a reload, with no successor, decided R4 or sweep in the marks: the succession's clocks start again (logged); with a successor or a decided R4 they are kept", async () => {
  // The trigger seen at 1500 with no successor (an empty handoff): successor-create's clock.
  const id = "x304"
  const r = await atLine({ id, failureWaitMs: 1000, handoff: "" })
  r.clock = 1500
  await r.after(id)
  await r.end(id)
  await r.drive(id)
  eq([posts(r).length, r.state(id).cause], [0, "line"], "the trigger without a create")
  const anew = `session ${id}: at its line anew with no succession under way, so the succession's clocks start again`
  // The compaction, then a reload: the new instance sees the session below its line, then over it again at 3000.
  r.msgs.set(id, [])
  const q = await fresh(r, { failureWaitMs: 1000 })
  q.clock = 2000
  await q.step(tok(10000), id)
  await q.check(id)
  eq(q.state(id)?.cause, null, "below its line after the compaction")
  q.clock = 3000
  await q.step(tok(82000), id)
  await q.check(id)
  eq([q.state(id)?.cause, logged(q, anew)], ["line", 1], "at its line anew: the clocks start again")
  // The former life's trigger (1500) no longer counts: a drive whose reads fail at 3000 decides no successor-create.
  stall(q, id, successorIdOf("repo", id, 2), "its messages", true)
  await stalledDrive(q, id, 3000)
  eq([q.state(id).cause, q.state(id).reloadFailed, logged(q, "(successor-create")], ["line", false, 0], "no successor-create by the former life's clock")
  // A successor in the marks: kept; the successor's clock (its create at 1000) decides at the wait.
  const kid = "x304k"
  const k = await prompted(kid, { failureWaitMs: 1000 })
  k.r.msgs.set(kid, [])
  const q2 = await fresh(k.r, { failureWaitMs: 1000 })
  q2.clock = 1500
  await q2.step(tok(10000), kid)
  await q2.check(kid)
  await q2.step(tok(82000), kid)
  await q2.check(kid)
  eq([q2.state(kid)?.cause, logged(q2, "at its line anew with no succession under way")], ["line", 0], "a successor in the marks: no reset")
  predecessorReads(q2, kid, true)
  q2.clock = 2000
  await q2.drive(kid)
  eq([q2.state(kid).cause, q2.state(kid).reloadFailed], [null, true], "successor-first-step by the kept clock")
  expect(logged(q2, `session ${kid}: unblocked: the reload failed (successor-first-step`) === 1, "the unblock: " + q2.logs.join(" | "))
  // A decided R4 in the marks: kept (the reloaded instance adopts it; no reset).
  const did = "x304d"
  const d = await decidedByA(did, false, false)
  const marks = (globalThis as any)[SUCCESSIONS_KEY].get(did)
  const clocks = [marks.triggerAt, marks.successorAt]
  d.r.msgs.set(did, [])
  const q3 = await fresh(d.r, { failureWaitMs: 1000 })
  q3.clock = 2500
  await q3.step(tok(10000), did)
  await q3.check(did)
  await q3.step(tok(82000), did)
  await q3.check(did)
  eq([q3.state(did)?.reloadFailed, logged(q3, "at its line anew with no succession under way"), [marks.triggerAt, marks.successorAt]], [true, 0, clocks], "a decided R4 in the marks: adopted, the clocks kept")
})

test("#305: a successor an outside actor archived or deleted before the straight-to-archive: no PATCH of the predecessor, successor-create decided; a failed read of the successor archives nothing, the next drive retries and archives", async () => {
  for (const how of ["archived", "deleted"]) {
    const id = "x305" + how
    const { r, next } = await prompted(id, { failureWaitMs: 1000 })
    successorStep(r, next)
    r.onSend = async (method: string, path: string) => method === "PATCH" && path === "/api/session/" + id ? json({ error: "boom" }, 500) : undefined
    await r.drive(id)
    const tries = (): number => r.sent("PATCH", "/api/session/" + id).length
    eq([tries(), r.state(id).done], [1, false], how + ": the step seen, the predecessor's archive refused")
    if (how === "archived") r.sessions.get(next).time = { ...r.sessions.get(next).time, archived: 1100 }
    else r.sessions.delete(next)
    r.onSend = null
    await r.drive(id)
    eq([tries(), isArchived(r, id), metaOf(r, id).reloadFailed?.cause, r.state(id).cause, r.state(id).reloadFailed], [1, false, "successor-create", null, true], how + ": no PATCH of the predecessor, successor-create")
    expect(logged(r, `session ${id}: unblocked: the reload failed (successor-create: the successor's confirmation before the predecessor's archive failed`) === 1, how + ": the unblock: " + r.logs.join(" | "))
    await r.allowed("shell", { command: "echo x" }, id)
  }
  const id = "x305f"
  const { r, next } = await prompted(id, { failureWaitMs: 1000 })
  successorStep(r, next)
  r.onSend = async (method: string, path: string) => method === "PATCH" && path === "/api/session/" + id ? json({ error: "boom" }, 500) : undefined
  await r.drive(id)
  const tries = (): number => r.sent("PATCH", "/api/session/" + id).length
  r.onSend = null
  r.getFails.add(next)
  await r.drive(id)
  eq([tries(), isArchived(r, id), metaOf(r, id).reloadFailed, r.state(id).cause, r.state(id).done], [1, false, undefined, "line", false], "the successor's read failing: nothing archived, no cause")
  expect(logged(r, `the successor ${next} could not be read before the predecessor's archive`) >= 1, "the failed read's line: " + r.logs.join(" | "))
  r.getFails.delete(next)
  await r.drive(id)
  eq([tries(), isArchived(r, id), r.state(id).done, isArchived(r, next)], [2, true, true, false], "the next drive archives the predecessor; the successor live")
})

// ---- reload pack R3 (#278, #280, #281, #284, #328, #329, #330) ----

test("#278: 1001 unclassified sessions' steps never drop an orchestrator's state; its next check writes it", async () => {
  const r = await make()
  r.orchestrator()
  await r.step(tok(10000))
  await r.check()
  eq(r.state().fill, 0.05, "fill before")
  // Sessions the subscriber cannot classify (no such session): their steps are kept apart, never as states.
  for (let i = 0; i <= 1000; i++) await r.event("msg_u" + String(i), tok(10000), "u" + String(i))
  eq([r.state("u0"), r.state("u1000")], [null, null], "the unclassified sessions' states")
  eq([r.state()?.fill, r.state()?.cause], [0.05, null], "the orchestrator's state kept")
  await r.step(tok(82000))
  await r.check()
  eq([r.state().fill, r.state().cause, r.steers.length], [0.41, "line", 1], "its next check")
})

test("#278: an unclassified step moves into the state when the session is classified as an orchestrator, and is dropped for any other", async () => {
  const r = await make()
  r.orchestrator("o1")
  r.sessions.set("w1", { id: "w1", location: { directory: fx.worktree }, metadata: { track: "repo", role: "worker" }, model: MODEL })
  r.getThrows = true
  await r.event("msg_o1", tok(10000), "o1")
  await r.event("msg_w1", tok(10000), "w1")
  eq([r.state("o1"), r.state("w1")], [null, null], "no state while unclassified")
  r.getThrows = false
  // o1's message list holds no step: the kept step makes the check's empty read a step-read (m1), as a state's would.
  await r.check("o1")
  eq(r.state("o1")?.cause, "step-read", "o1 classified: the kept step counts")
  await r.check("w1")
  await r.event("msg_w2", tok(10000), "w1")
  eq(r.state("w1"), null, "w1 classified as other: nothing kept")
  await r.allowed("shell", { command: "echo x" }, "w1")
})

test("#278: a state dropped during its own check gets the check's result in the session's current state", async () => {
  const r = await make()
  r.orchestrator()
  r.message(assistant("msg_a1", tok(10000)))
  const gate = deferred<void>()
  let hold = true
  r.readMessages = async (id: string) => { if (id === "s1" && hold) await gate.promise; return (r.msgs.get(id) ?? []).map((m: any) => ({ ...m })) }
  const c = r.rawCheck()
  await settle()
  const ids = Array.from({ length: 1000 }, (_, i) => "o278r" + String(i))
  for (const id of ids) r.orchestrator(id)
  await Promise.all(ids.map((id) => r.rawCheck(id)))
  await settle()
  eq(r.state(), null, "s1's state dropped by the 1000 others")
  hold = false
  gate.resolve()
  await c
  await settle()
  eq([r.state()?.fill, r.state()?.cause], [0.05, null], "the result in the current state")
  eq(logged(r, "session s1: its state was dropped during the check; the result goes into a new one"), 1, "logs")
})

// #280: the context-line answer with a resolved.window.
const windowAnswer = (window: unknown) => (_file: string, args: string[]) =>
  ({ code: 0, stdout: JSON.stringify({ schema: 1, default: 0.4, resolved: { model: args[2], line: 0.4, window, source: { line: "default (shipped)" } } }) + "\n", stderr: "", error: null })

test("#280: with no server limit the context-line window is the divisor; a server limit wins; no window and no limit, or a window not a positive integer, stays unknown-limit", async () => {
  const unlisted = limits([["acme", "other", { context: 200000 }]])
  const r = await make()
  r.orchestrator()
  r.modelsAnswer = unlisted
  r.runAnswer = windowAnswer(200000)
  await r.step(tok(82000))
  await r.check()
  eq([r.state().fill, r.state().cause, r.steers.length], [0.41, "line", 1], "the window as the divisor")
  const s = await make()
  s.orchestrator()
  s.modelsAnswer = limits([["acme", "m", { context: 400000 }]])
  s.runAnswer = windowAnswer(200000)
  await s.step(tok(82000))
  await s.check()
  eq([s.state().fill, s.state().cause], [0.205, null], "the server's limit wins over the window")
  for (const w of [undefined, null, 0, -200000, 1.5, 200000.5, "200000", Number.MAX_SAFE_INTEGER + 2, [200000], { n: 1 }]) {
    const q = await make()
    q.orchestrator()
    q.modelsAnswer = unlisted
    q.runAnswer = windowAnswer(w)
    await q.step(tok(82000))
    await q.check()
    eq([q.state().cause, q.state().fill], ["unknown-limit", null], "window " + JSON.stringify(w) + ": cause and fill")
    expect(q.steers[0].text.includes("its context-line.json entry has no window either"), "window " + JSON.stringify(w) + ": steer " + q.steers[0].text)
  }
})

// #281: a message with its time.created (the desc read's order check needs one).
const at = (m: any, t: number): any => ({ ...m, time: { created: t } })
const ASC_PATH = MESSAGE_PATH + "?order=asc&limit=200"
// Slice 6 (R9 (a)): a PARTIAL newest-first check read takes ONE more bounded GET, the pinned one-row fetch of the
// listing's oldest row (the life's anchor and the steer keys' salt); a complete read takes its first row free.
const ONE_PATH = MESSAGE_PATH + "?order=asc&limit=1"

test("#281: the check reads order=desc and stops at the page holding the newest finished step, past zero-token steps", async () => {
  const r = await readMake()
  r.orchestrator()
  r.serve = async (path: string) => path.includes("cursor=n2") ? fail("read past the step's page")
    : path.includes("cursor=n1") ? json(page([at(assistant("msg_a2", tok(10000)), 20), at(user("msg_u1"), 10)], "n2"))
      : json(page([at(user("msg_u3"), 50), at(assistant("msg_a3", ZERO), 40), at(user("msg_u2"), 30)], "n1"))
  await r.check()
  eq(r.paths, [DESC_PATH, MESSAGE_PATH + "?cursor=n1&limit=200", ONE_PATH], "paths (the partial read's pinned one-row fetch last)")
  eq([r.state().fill, r.state().cause, r.steers.length], [0.05, null, 0], "fill, cause and steers from the second page")
  // At its line the marker decides, so the whole history is read too (asc).
  const q = await readMake()
  q.orchestrator()
  const all = [at(user("msg_u1"), 10), at(assistant("msg_a2", tok(82000)), 20)]
  q.serve = async (path: string) => path.includes("order=asc") ? json(page(all)) : json(page([...all].reverse(), "n1"))
  await q.check()
  eq(q.paths, [DESC_PATH, ASC_PATH], "paths at the line")
  eq([q.state().fill, q.state().cause], [0.41, "line"], "fill and cause at the line")
})

test("#281: a desc read out of order, within a page or across pages, falls back to the whole asc read", async () => {
  const asc = [at(user("msg_u1"), 10), at(assistant("msg_a1", tok(10000)), 20)]
  const variants: Array<[string, (path: string) => Response]> = [
    ["within a page", () => json(page([at(user("msg_u2"), 10), at(assistant("msg_a1", tok(10000)), 20)], "n1"))],
    ["across pages", (path) => path.includes("cursor=n1") ? json(page([at(assistant("msg_a1", tok(10000)), 60)])) : json(page([at(user("msg_u3"), 50), at(user("msg_u2"), 40)], "n1"))],
  ]
  for (const [label, desc] of variants) {
    const r = await readMake()
    r.orchestrator()
    r.serve = async (path: string) => path.includes("order=asc") ? json(page(asc)) : desc(path)
    await r.check()
    expect(fellBack(r), label + ": the fallback's log " + r.logs.join(" | "))
    eq(r.paths[r.paths.length - 1], ASC_PATH, label + ": the last read")
    eq([r.state().fill, r.state().cause], [0.05, null], label + ": fill and cause from the asc read")
  }
})

test("#281: a history past the page cap whose newest page holds the finished step is checked (no step-read); past the cap in the fallback it stays step-read", async () => {
  const r = await readMake()
  r.orchestrator()
  // Every page has a next cursor (the whole history is longer than 100 pages).
  r.serve = async () => json(page([at(assistant("msg_a1", tok(10000)), 20), at(user("msg_u1"), 10)], "more"))
  await r.check()
  eq([r.paths.length, r.state().fill, r.state().cause, r.steers.length], [1 + 1, 0.05, null, 0], "requests (the desc page, the one-row fetch), fill, cause and steers")
  await r.allowed("shell", { command: "echo x" })
  // Out of order: the asc fallback past 100 pages blocks; checks again do not unblock it.
  const q = await readMake()
  q.orchestrator()
  q.serve = async (path: string) => path.includes("order=desc") ? json(page([at(user("msg_u2"), 10), at(assistant("msg_a1", tok(10000)), 20)], "n1")) : json(page([at(assistant("msg_a1", tok(10000)), 20)], "more"))
  await q.check()
  await q.check()
  eq([q.state().cause, q.steers.length], ["step-read", 1], "cause and steers past the cap in the fallback")
  expect(q.steers[0].text.includes("GET /api/session/<id>/message has more than 100 pages"), "steer " + q.steers[0].text)
  await q.refused("shell", { command: "echo x" }, "(step-read)")
})

test("#284: n3: a session-read block of a session with no step yet is lifted by a good first-call check", async () => {
  const r = await make()
  r.orchestrator()
  await r.check()
  eq([r.state().cause, r.state().fill], [null, null], "the first check: no step")
  r.getThrows = true
  await r.check()
  eq(r.state().cause, "session-read", "cause with the read failing")
  r.getThrows = false
  await r.check()
  eq([r.state().cause, r.state().blockedSince], [null, null], "lifted by the good read")
  await r.allowed("shell", { command: "echo x" })
})

test("#284: n5: an answer without metadata (absent or null) for an unknown session is cached as other and read once", async () => {
  for (const nullMeta of [false, true]) {
    const label = nullMeta ? "metadata null" : "no metadata"
    const r = await make()
    r.orchestrator()
    r.message(assistant("msg_a1", tok(82000)))
    // Review minor 4: a plain ctx.session.get answer counts only when GET /api/session/<id> answers plain too.
    r.serveSessions()
    plainly(r, "s1", nullMeta)
    await r.check()
    await r.check()
    await r.allowed("shell", { command: "echo x" })
    eq([r.state(), r.steers.length, r.reads.length, r.gets, r.paths.filter((p: string) => p === "/api/session/s1").length], [null, 0, 0, 1, 1], label + ": state, steers, message reads, session reads and GETs")
    expect(!r.logs.some((l: string) => l.includes("cannot be read")), label + ": logs " + r.logs.join(" | "))
  }
})

// #284 fix 1: ctx.session.get and the server's GET /api/session/<id> answer `id` plainly (no metadata, or null).
const plainly = (r: any, id: string, nullMeta: boolean): void => {
  const answer = (): any => ({ data: nullMeta ? { id, metadata: null } : { id } })
  r.getAnswer = (x: string) => {
    if (x === id) return answer()
    const s = r.sessions.get(x)
    if (s === undefined) throw new Error("no such session")
    return { data: s }
  }
  const inner = r.serve
  r.serve = async (path: string, signal: AbortSignal) => path === "/api/session/" + encodeURIComponent(id) ? json(answer()) : await inner(path, signal)
}

test("#284: fix 1: a plain answer for a known orchestrator (by role, or only by a written check) is a failed read at the check, classify, a drive, the scan and compaction; never cached as other", async () => {
  for (const nullMeta of [false, true]) {
    const label = nullMeta ? "metadata null" : "no metadata"
    // Known by role only (the subscriber classified it; no check yet): the check blocks it (session-read).
    const r = await make()
    r.serveSessions()
    r.orchestrator("k1")
    await r.step(tok(10000), "k1")
    plainly(r, "k1", nullMeta)
    // The scan probes a listed orchestrator no check has written (applied 0): its probe blocks it.
    await r.api.scan()
    eq(r.state("k1")?.cause, "session-read", label + ": the scan blocks it")
    await r.check("k1")
    eq(r.state("k1")?.cause, "session-read", label + ": by role: cause")
    await r.refused("shell", { command: "echo x" }, "(session-read)", "k1")
    const gets = r.gets
    await r.check("k1")
    expect(r.gets > gets, label + ": a later check reads the session again")
    // Compaction: no handoff added, the role not cached.
    eq(await r.compact(r5Request("k1")), r5Request("k1"), label + ": compaction's request")
    r.getAnswer = null
    await r.check("k1")
    eq([r.state("k1")?.cause, r.state("k1")?.fill], [null, 0.05], label + ": after compaction, a good read")
    // A drive of a session at its line keeps its state and block.
    const id = nullMeta ? "k284dn" : "k284da"
    const d = await atLine({ id })
    plainly(d, id, nullMeta)
    await d.drive(id)
    eq([d.state(id)?.cause, posts(d).length], ["line", 0], label + ": the drive: state, block and creates")
    await d.check(id)
    eq(d.state(id)?.cause, "line", label + ": a check after the drive")
    // Known only by a written check (its role evicted by 10000 other sessions): classify logs, remembers nothing.
    const q = await make()
    q.orchestrator("k2")
    await q.step(tok(10000), "k2")
    await q.check("k2")
    const workers = Array.from({ length: 10000 }, (_, i) => "w284" + String(i))
    for (const w of workers) q.sessions.set(w, { id: w, location: { directory: fx.worktree }, metadata: { role: "worker" } })
    await Promise.all(workers.map((w) => q.rawCheck(w)))
    await settle()
    plainly(q, "k2", nullMeta)
    await q.step(tok(10000), "k2")
    await settle()
    expect(logged(q, "session k2: its metadata cannot be read, so it is not acted on") >= 1, label + ": classify's log " + q.logs.slice(-5).join(" | "))
    await q.check("k2")
    eq(q.state("k2")?.cause, "session-read", label + ": by a written check only: cause")
  }
})

test("#328: m1: a tool call during a slow marker post waits for it, then reads the decision; a check of another instance during the post does not adopt", async () => {
  const id = "m328a"
  const r = await atLine({ id, failureWaitMs: 1000 })
  const marker = steerIdOf(id, "reloadFailed")
  const gate = deferred<void>()
  r.synthetic = async (x: any) => { if (x.id === marker) await gate.promise; return { data: { id: x.id } } }
  r.clock = 2000
  const d = r.drive(id)
  await settle()
  const c = r.call("shell", { command: "echo x" }, id)
  expect(!(await settled(c)), "the tool call did not wait for the marker post")
  gate.resolve()
  await d
  await c
  eq([r.state(id).cause, r.state(id).reloadFailed], [null, true], "unblocked after the post")
  // Another instance's check during the post.
  const b = "m328b"
  const p = await atLine({ id: b, failureWaitMs: 1000 })
  const gate2 = deferred<void>()
  p.synthetic = async (x: any) => { if (x.id === steerIdOf(b, "reloadFailed")) await gate2.promise; return { data: { id: x.id } } }
  p.clock = 2000
  const e = p.drive(b)
  await settle()
  const q = await fresh(p)
  q.clock = 2000
  await q.check(b)
  eq(q.state(b)?.reloadFailed, false, "the other instance's check during the post")
  gate2.resolve()
  await e
  await q.drive(b)
  eq([q.state(b)?.reloadFailed, q.state(b)?.cause], [true, null], "adopted after the post")
})

test("#328: m1: a tool call waits at most 5 s for a marker post that never ends", async () => {
  const id = "m328h"
  const r = await atLine({ id, failureWaitMs: 1000 })
  const marker = steerIdOf(id, "reloadFailed")
  r.synthetic = async (x: any) => { if (x.id === marker) await new Promise(() => undefined); return { data: { id: x.id } } }
  r.clock = 2000
  void r.drive(id)
  await settle()
  const started = Date.now()
  try { await r.call("shell", { command: "echo x" }, id) } catch { /* the decision read after the wait */ }
  const took = Date.now() - started
  expect(took >= 4500 && took < 9000, "the tool call took " + String(took) + " ms")
})

test("#328: m2: a marker with no metadata key and fresh marks gets reloadFailed written with the matched cause and its time.created, or the generic cause", async () => {
  // A real marker's text (no-handoff).
  const src = "m328s"
  const s = await atLine({ id: src, failureWaitMs: 1000 })
  s.clock = 2000
  await s.drive(src)
  const text = s.steers.find((x: any) => x.id === steerIdOf(src, "reloadFailed"))?.text
  expect(typeof text === "string" && text.includes("no-handoff"), "the source marker " + JSON.stringify(s.steers))
  for (const [id, markerText, cause] of [["m328m", text, "no-handoff"], ["m328g", "marker", "step-read"]] as Array<[string, string, string]>) {
    const r = await make()
    r.serveSessions()
    r.deliver = true
    r.orchestrator(id, { run: id })
    r.message(user("msg_u_first"), id)
    r.message({ id: steerIdOf(id, "reloadFailed"), type: "user", text: markerText, time: { created: 1500 } }, id)
    await r.step(tok(10000), id)
    await r.check(id)
    await r.drive(id)
    eq(metaOf(r, id).reloadFailed, { at: new Date(1500).toISOString(), cause }, id + ": the written reloadFailed")
    eq([r.state(id).reloadFailed, r.state(id).cause, posts(r).length], [true, null, 0], id + ": state and creates")
  }
})

test("#329: another process's different reloadFailed: the earlier by `at` is kept (ours written again when theirs replaced it), both logged once", async () => {
  for (const [id, theirAt, kept] of [["p329e", 1000, "theirs"], ["p329l", 5000, "ours"]] as Array<[string, number, string]>) {
    const r = await atLine({ id, failureWaitMs: 1000 })
    const theirs = { at: new Date(theirAt).toISOString(), cause: "successor-create" }
    const ours = { at: new Date(2000).toISOString(), cause: "no-handoff" }
    const inner = r.ctx.session.update
    let n = 0
    r.ctx.session.update = async (x: any) => {
      const answer = await inner(x)
      // The other process's write lands right after our first.
      if (++n === 1) r.sessions.get(id).metadata = { ...r.sessions.get(id).metadata, reloadFailed: theirs }
      return answer
    }
    r.clock = 2000
    await r.drive(id)
    eq([metaOf(r, id).reloadFailed, r.updates.length], [kept === "theirs" ? theirs : ours, kept === "theirs" ? 1 : 2], id + ": the metadata and writes")
    // Review MAJOR 1: the line now says where the value was read (the confirming read) before naming it.
    const line = `session ${id}: the confirming read shows another writer's reloadFailed`
    eq(logged(r, line), 1, id + ": logs " + r.logs.join(" | "))
    expect(r.logs.some((l: string) => l.includes(line) && l.includes(String(theirs.at)) && l.includes(ours.at) && l.includes(kept === "theirs" ? "kept: theirs" : "this one, written again")), id + ": both values logged")
  }
})

// ---- reload pack R3, fixes 2 and 3 (review MAJOR 1-2, minors 3-6, rr3r2 notes) ----

// #329: ours T2 (the drive at clock 2000, no-handoff); theirs earlier T1 and later T3.
const T1 = { at: new Date(1000).toISOString(), cause: "successor-create" }
const T2 = { at: new Date(2000).toISOString(), cause: "no-handoff" }
const T3 = { at: new Date(5000).toISOString(), cause: "successor-create" }
const jsonText = (v: any): string => JSON.stringify(v)
const plainText = (v: any): string => `{at: ${v.at}, cause: ${v.cause}}`
// Another writer acting right after the n-th metadata write: `after` returns the metadata it leaves (undefined: none).
const racing = (r: any, id: string, after: (n: number, meta: any) => any): void => {
  const inner = r.ctx.session.update
  let n = 0
  r.ctx.session.update = async (x: any) => {
    const answer = await inner(x)
    const next = after(++n, { ...r.sessions.get(id).metadata })
    if (next !== undefined) r.sessions.get(id).metadata = next
    return answer
  }
}
const writtenValues = (r: any): any[] => r.updates.map((u: any) => u.metadata?.reloadFailed)
// The first drive's reloadFailed write fails whole (ctx.session.update and the PATCH), so failedWrite stays.
const writeFails = (r: any, id: string): void => {
  r.updateFail = "update down"
  r.onSend = async (method: string, path: string) => method === "PATCH" && path === "/api/session/" + id ? json({ error: "boom" }, 500) : undefined
}
const writeWorks = (r: any): void => { r.updateFail = null; r.onSend = null }

test("#329: MAJOR 1: a confirming read that changes another key and shows an earlier reloadFailed: the next write carries theirs and their key", async () => {
  const id = "q329m"
  const r = await atLine({ id, failureWaitMs: 1000 })
  racing(r, id, (n, meta) => n === 1 ? { ...meta, other: 1, reloadFailed: T1 } : undefined)
  r.clock = 2000
  await r.drive(id)
  eq(writtenValues(r), [T2, T1], "the two writes' reloadFailed")
  eq([r.updates[1].metadata.other, metaOf(r, id).reloadFailed, metaOf(r, id).other], [1, T1, 1], "the merge carries their key; the metadata")
  eq(logged(r, `session ${id}: the confirming read shows another writer's reloadFailed ${jsonText(T1)}, not this one ${plainText(T2)}; the earlier by "at" is kept: theirs`), 1, "the compare's log " + r.logs.join(" | "))
  eq(logged(r, `session ${id}: reloadFailed ${jsonText(T1)} is in its metadata`), 1, "the last line names the value read")
  await r.drive(id)
  eq(r.updates.length, 2, "no write once it holds")
})

test("#329: MAJOR 1: a later reloadFailed on every confirming read with another key changed: the cap throws naming it, failedWrite kept, the next drive writes ours", async () => {
  const id = "q329a"
  const r = await atLine({ id, failureWaitMs: 1000 })
  let on = true
  racing(r, id, (n, meta) => on ? { ...meta, n, reloadFailed: T3 } : undefined)
  r.clock = 2000
  await r.drive(id)
  eq(writtenValues(r), [T2, T2, T2], "three writes of ours")
  eq(metaOf(r, id).reloadFailed, T3, "the metadata after the cap")
  expect(r.logs.some((l: string) => l.includes(`the metadata shows a later reloadFailed ${jsonText(T3)} after 3 writes (a concurrent writer changed n)`)), "the throw's log names the value read " + r.logs.join(" | "))
  eq(logged(r, "is in its metadata"), 0, "never logged as written")
  eq(logged(r, `session ${id}: the confirming read shows another writer's reloadFailed ${jsonText(T3)}, not this one ${plainText(T2)}; the earlier by "at" is kept: this one, written again`), 1, "the compare logged once")
  on = false
  r.clock = 3000
  await r.drive(id)
  eq([r.updates.length, metaOf(r, id).reloadFailed], [4, T2], "failedWrite kept: the next drive writes ours over the later one")
  eq(logged(r, `session ${id}: reloadFailed ${plainText(T2)} is in its metadata`), 1, "then logged as written")
})

test("#329: MAJOR 1: an earlier reloadFailed at the cap: the loop stops, the log names it, nothing written after", async () => {
  const id = "q329c"
  const r = await atLine({ id, failureWaitMs: 1000 })
  racing(r, id, (n, meta) => n === 3 ? { ...meta, n, reloadFailed: T1 } : n < 3 ? { ...meta, n } : undefined)
  r.clock = 2000
  await r.drive(id)
  eq([writtenValues(r), metaOf(r, id).reloadFailed], [[T2, T2, T2], T1], "writes and the metadata")
  eq(logged(r, `session ${id}: a concurrent writer changed n of its metadata after each of 3 reloadFailed writes; the last confirmed metadata (which shows reloadFailed ${jsonText(T1)}) is kept`), 1, "the cap's log " + r.logs.join(" | "))
  eq(logged(r, `session ${id}: reloadFailed ${jsonText(T1)} is in its metadata`), 1, "the last line names theirs")
  await r.drive(id)
  eq(r.updates.length, 3, "no write after the loop stopped")
})

test("#329: MAJOR 2: the read at entry with failedWrite set: a later reloadFailed is written over with ours, an earlier one is kept with no write, each logged once", async () => {
  for (const [id, theirs, kept] of [["q329x", T3, false], ["q329y", T1, true]] as Array<[string, any, boolean]>) {
    const r = await atLine({ id, failureWaitMs: 1000 })
    writeFails(r, id)
    r.clock = 2000
    await r.drive(id)
    eq([metaOf(r, id).reloadFailed, r.updates.length], [undefined, 1], id + ": the failed first write")
    r.sessions.get(id).metadata = { ...metaOf(r, id), reloadFailed: theirs }
    writeWorks(r)
    r.clock = 3000
    await r.drive(id)
    eq([metaOf(r, id).reloadFailed, r.updates.length], [kept ? theirs : T2, kept ? 1 : 2], id + ": the metadata and writes")
    eq(logged(r, `session ${id}: the metadata shows another writer's reloadFailed ${jsonText(theirs)}, not this one ${plainText(T2)}; the earlier by "at" is kept: ${kept ? "theirs" : "this one, written again"}`), 1, id + ": the entry's log " + r.logs.join(" | "))
    eq(logged(r, `session ${id}: reloadFailed ${kept ? jsonText(theirs) : plainText(T2)} is in its metadata`), 1, id + ": the last line names the value in the metadata")
    await r.drive(id)
    eq([r.updates.length, logged(r, "another writer's reloadFailed")], [kept ? 1 : 2, 1], id + ": a later drive writes and logs nothing")
  }
})

test("#329: equal `at`, another cause (the other instance's value): kept as read on the confirming read and at entry, no write ping-pong", async () => {
  const same = { at: T2.at, cause: "successor-create" }
  // On the confirming read.
  const id = "q329e"
  const r = await atLine({ id, failureWaitMs: 1000 })
  racing(r, id, (n, meta) => n === 1 ? { ...meta, reloadFailed: same } : undefined)
  r.clock = 2000
  await r.drive(id)
  await r.drive(id)
  eq([r.updates.length, metaOf(r, id).reloadFailed], [1, same], "confirming read: writes and the metadata")
  eq(logged(r, "kept: theirs"), 1, "confirming read: logs " + r.logs.join(" | "))
  // At entry (failedWrite pending, the other instance's equal value already there).
  const e = "q329f"
  const q = await atLine({ id: e, failureWaitMs: 1000 })
  writeFails(q, e)
  q.clock = 2000
  await q.drive(e)
  q.sessions.get(e).metadata = { ...metaOf(q, e), reloadFailed: same }
  writeWorks(q)
  await q.drive(e)
  await q.drive(e)
  eq([q.updates.length, metaOf(q, e).reloadFailed], [1, same], "entry: writes and the metadata")
})

test("#329: fix 3: T1 adopted on the first confirming read, T3 through write 3, the cap throws; the next drive writes T1, not ours T2", async () => {
  const id = "q329t"
  const r = await atLine({ id, failureWaitMs: 1000 })
  let on = true
  racing(r, id, (n, meta) => !on ? undefined : n === 1 ? { ...meta, other: 1, reloadFailed: T1 } : { ...meta, n, reloadFailed: T3 })
  r.clock = 2000
  await r.drive(id)
  eq([writtenValues(r), metaOf(r, id).reloadFailed], [[T2, T1, T1], T3], "writes and the metadata after the cap")
  expect(r.logs.some((l: string) => l.includes(`the metadata shows a later reloadFailed ${jsonText(T3)} after 3 writes`)), "the throw " + r.logs.join(" | "))
  on = false
  r.clock = 3000
  await r.drive(id)
  eq([writtenValues(r)[3], metaOf(r, id).reloadFailed, r.updates.length], [T1, T1, 4], "the next drive writes the adopted T1")
  eq(logged(r, `session ${id}: reloadFailed ${plainText(T1)} is in its metadata`), 1, "logged as written")
  await r.drive(id)
  eq(r.updates.length, 4, "failedWrite cleared")
})

test("#329: fix 3: an earlier value whose cause this plugin does not write is kept in the metadata but failedWrite stays ours: after the cap the next drive writes T2", async () => {
  const id = "q329u"
  const odd = { at: T1.at, cause: "manual" }
  const r = await atLine({ id, failureWaitMs: 1000 })
  let on = true
  racing(r, id, (n, meta) => !on ? undefined : n === 1 ? { ...meta, other: 1, reloadFailed: odd } : { ...meta, n, reloadFailed: T3 })
  r.clock = 2000
  await r.drive(id)
  eq(writtenValues(r), [T2, odd, odd], "the merge writes carry the earlier value")
  on = false
  r.clock = 3000
  await r.drive(id)
  eq([writtenValues(r)[3], metaOf(r, id).reloadFailed], [T2, T2], "the next drive writes ours")
})

// Review minor 3: the cached step names the read's message with higher tokens (crossing the line): the whole read runs.
test("#281: minor 3: a cached step of the read's message with tokens over the line triggers the whole-history read: the marker past the desc window is found", async () => {
  const r = await readMake()
  r.orchestrator()
  // R9 (a): the marker's id is salted with the oldest row, which is therefore another row (msg_u0).
  const marker = { id: saltedIdOf("s1", "reloadFailed", "msg_u0"), type: "user", text: "marker", time: { created: 5 } }
  const a1 = at(assistant("msg_a1", tok(10000)), 20)
  r.serve = async (path: string) => path.includes("order=asc") ? json(page([at(user("msg_u0"), 1), marker, at(user("msg_u1"), 10), a1]))
    : json(page([a1, at(user("msg_u1"), 10)], "n1"))
  await r.event("msg_a1", tok(82000))
  await r.check()
  eq(r.paths.filter((p: string) => p.startsWith(MESSAGE_PATH)), [DESC_PATH, ASC_PATH], "paths")
  eq([r.state().reloadFailed, r.state().cause], [true, null], "the marker counts: reloadFailed, never at its line")
  expect(!r.steers.some((s: any) => s.id === steerIdOf("s1", "line")), "no line steer " + JSON.stringify(r.steers))
})

// Review minor 6: a server whose desc pages are sorted but windowed from the oldest messages.
test("#281: minor 6: desc pages windowed from the oldest messages: with a cached step not in the read, the whole read (correct fill); without one, the documented gap (page 1 trusted)", async () => {
  const asc = [at(user("msg_u1"), 10), at(assistant("msg_a1", tok(10000)), 20), at(user("msg_u2"), 30), at(assistant("msg_a2", tok(82000)), 40)]
  const serve = async (path: string) => path.includes("order=asc") ? json(page(asc)) : json(page([asc[1], asc[0]], "n1"))
  const r = await readMake()
  r.orchestrator()
  r.serve = serve
  await r.event("msg_a2", tok(82000))
  await r.check()
  eq(r.paths, [DESC_PATH, ASC_PATH], "with a cached step: paths")
  eq([r.state().fill, r.state().cause], [0.41, "line"], "with a cached step: fill and cause from the whole read")
  eq(logged(r, "session s1: its newest-first message read does not hold its last seen step msg_a2; the whole history is read instead"), 1, "logs " + r.logs.join(" | "))
  // The gap (documented in the spec): with no cached step, page 1's window passes its order check and is trusted.
  const q = await readMake({ noEvents: true })
  q.orchestrator()
  q.serve = serve
  await q.check()
  eq(q.paths, [DESC_PATH, ONE_PATH], "the gap: paths (the desc page, the one-row fetch)")
  eq([q.state().fill, q.state().cause], [0.05, null], "the gap: today's fill from the oldest window (the newest step not seen)")
})

// Review minor 4: ctx.session.get answers s1 plainly; GET /api/session/s1 decides.
test("#284: minor 4: a plain ctx.session.get answer asks the GET: plain again is other (read once), metadata is checked, a failure or 404 is a failed read (not cached)", async () => {
  for (const nullMeta of [false, true]) {
    const label = nullMeta ? "metadata null" : "no metadata"
    const plain = (): any => ({ data: nullMeta ? { id: "s1", metadata: null } : { id: "s1" } })
    const variants: Array<[string, (r: any) => Response]> = [
      ["GET plain", () => json(plain())],
      ["GET with metadata", (r) => json({ data: r.sessions.get("s1") })],
      ["GET failing", () => json({ error: "boom" }, 500)],
      ["GET 404", () => json({ error: "not found" }, 404)],
    ]
    for (const [name, answer] of variants) {
      const what = label + ", " + name
      const r = await make()
      r.serveSessions()
      r.orchestrator()
      r.message(assistant("msg_a1", tok(82000)))
      r.getAnswer = () => plain()
      const own = r.serve
      r.serve = async (path: string, signal: AbortSignal) => path !== "/api/session/s1" ? await own(path, signal) : answer(r)
      await r.check()
      await r.check()
      const gets = r.paths.filter((p: string) => p === "/api/session/s1").length
      if (name === "GET plain") {
        await r.allowed("shell", { command: "echo x" })
        eq([r.state(), r.steers.length, r.reads.length, r.gets, gets], [null, 0, 0, 1, 1], what + ": state, steers, message reads, session reads and GETs")
      } else if (name === "GET with metadata") {
        eq([r.state()?.fill, r.state()?.cause, r.steers.length, gets], [0.41, "line", 1, 2], what + ": checked from the GET's answer")
        await r.refused("shell", { command: "echo x" }, "")
      } else {
        eq([r.state(), r.steers.length, r.reads.length, r.gets, gets], [null, 0, 0, 2, 2], what + ": a failed read each check, never cached")
        expect(logged(r, "session s1: its metadata cannot be read, so it is not checked (ctx.session.get answered without metadata; GET /api/session/<id> " + (name === "GET 404" ? "answered 404" : "failed too")) === 2, what + ": logs " + r.logs.join(" | "))
        await r.allowed("shell", { command: "echo x" })
      }
    }
  }
})

// Review minor 5: a check held at its message read (the messages seam) for s1, per call.
const heldReads = (r: any): Array<{ gate: { promise: Promise<void>; resolve: () => void }; list: any[] }> => {
  const held: Array<{ gate: any; list: any[] }> = []
  r.readMessages = async (id: string) => {
    if (id !== "s1") return (r.msgs.get(id) ?? []).map((m: any) => ({ ...m }))
    const list = (r.msgs.get(id) ?? []).map((m: any) => ({ ...m }))
    const h = { gate: deferred<void>(), list }
    held.push(h)
    await h.gate.promise
    return h.list
  }
  return held
}

test("#278: minor 5: a check held while its state is replaced and a second check starts on the new state: the older writes nothing, the newer's result counts", async () => {
  const r = await make()
  r.orchestrator()
  r.message(assistant("msg_a1", tok(82000)))
  const held = heldReads(r)
  const c1 = r.rawCheck()
  await settle()
  const ids = Array.from({ length: 1000 }, (_, i) => "o278m" + String(i))
  for (const id of ids) r.orchestrator(id)
  await Promise.all(ids.map((id) => r.rawCheck(id)))
  await settle()
  eq(r.state(), null, "s1's state dropped by the 1000 others")
  r.msgs.set("s1", [assistant("msg_a2", tok(10000))])
  const c2 = r.rawCheck()
  await settle()
  eq(held.length, 2, "both checks held at their read")
  held[0].gate.resolve()
  await c1
  await settle()
  eq([r.state()?.fill, r.state()?.cause, r.steers.length], [null, null, 0], "the older check wrote nothing")
  eq(logged(r, "session s1: its state was replaced during the check and a later check runs on or wrote the new one, so this check's result is dropped"), 1, "logs " + r.logs.join(" | "))
  held[1].gate.resolve()
  await c2
  await settle()
  eq([r.state()?.fill, r.state()?.cause, r.steers.length], [0.05, null, 0], "the newer check's result")
  await r.allowed("shell", { command: "echo x" })
})

test("#278: minor 5: a check held while the session is remembered as other (M4): no state brought back, no stuck block", async () => {
  const r = await make()
  r.orchestrator()
  r.message(assistant("msg_a1", tok(82000)))
  const held = heldReads(r)
  const c1 = r.rawCheck()
  await settle()
  eq(held.length, 1, "the check held at its read")
  r.sessions.get("s1").metadata = { ...r.sessions.get("s1").metadata, role: "worker" }
  await r.check()
  eq(r.state(), null, "dropped as other")
  held[0].gate.resolve()
  await c1
  await settle()
  eq([r.state(), r.steers.length], [null, 0], "no state brought back, no steer")
  eq(logged(r, "session s1: its state was dropped during the check and it now reads as not an orchestrator, so this check's result is dropped"), 1, "logs " + r.logs.join(" | "))
  await r.allowed("shell", { command: "echo x" })
})

test("#330: a model that is no provider/model name never appears in any steer or refusal", async () => {
  const bad = ["-rf/x", "acme/m x", "acme/m\u0007z", "a".repeat(401) + "/m", "zz:9/ä"]
  for (const model of bad) {
    const r = await make()
    r.orchestrator()
    await r.step(tok(82000))
    await r.check("s1", model)
    const refusal = await r.refused("shell", { command: "echo x" }, "(unknown-limit)")
    eq(r.state().cause, "unknown-limit", JSON.stringify(model) + ": cause")
    expect(!(JSON.stringify(r.steers) + refusal).includes(JSON.stringify(model).slice(1, -1)) && !r.steers.some((s: any) => s.text.includes(model)), JSON.stringify(model) + ": named in " + JSON.stringify(r.steers) + refusal)
  }
})

// Registered last: its instance's drive timer keeps running (unref'd) after the case, kicking any pending sweep.
test("succession review n1: the drive timer of an instance without a state drives a pending sweep: the successor another instance failed to archive is archived (confirmed)", async () => {
  const id = "n1t"
  const { r, next } = await prompted(id)
  r.onSend = async (method: string, path: string) => method === "PATCH" && path === "/api/session/" + next ? json({ error: "boom" }, 500) : undefined
  reloadFailedBy(r, id)
  await r.drive(id)
  eq([r.sent("PATCH", "/api/session/" + next).length, isArchived(r, next)], [1, false], "the first instance's failed sweep")
  const q = await fresh(r, { driveIntervalMs: 10 })
  for (let i = 0; i < 50 && !isArchived(q, next); i++) await sleep(10)
  await settle()
  eq([isArchived(q, next), logged(q, sweptLine(id, next)), q.state(id), isArchived(q, id)], [true, 1, null, false], "the timer's drive: archived, its log line, no state, the predecessor live")
})

// ---- #491 slice 6: R9's arbitration (the spawn hold, the declaration gate, the revert detection and its clearing) ----

const holdEnv = (value: string | undefined): Record<string, string | undefined> => ({
  LEAN_WORKER_BIN: BIN, LEAN_WORKER_CONFIG_DIR: CONFIG, OPENCODE_PASSWORD: SECRET, OPENCODE_SERVER_PASSWORD: SECRET, PATH: "/usr/bin:/bin",
  ...(value === undefined ? {} : { LEAN_WORKER_RELOAD_HOLD_SECONDS: value }),
})
// The fired trigger of the session: the handoff's completed write (execute.after), then the execution's end.
const fire = async (r: any, id: string): Promise<void> => { await r.after(id); await r.end(id) }
const collapsedLogged = (r: any, id: string, why: string): number => logged(r, `session ${id}: its history collapsed (${why})`)
const heldLogged = (r: any): number => logged(r, "the spawn is held")

test("R9 hold: a fired trigger spawns nothing for the hold window after the handoff write and turn end (anchored on the trigger), then spawns once; the held drives log it", async () => {
  const id = "h9a"
  const r = await atLine({ id, holdMs: 60000 })
  await fire(r, id)
  await r.drive(id)
  eq(posts(r).length, 0, "creates inside the window (the first fired drive)")
  expect(heldLogged(r) > 0 && logged(r, "the arbitration hold runs 60 s more") > 0, "logs: " + r.logs.join(" | "))
  r.clock += 59000
  await r.drive(id)
  eq(posts(r).length, 0, "creates 59 s in")
  r.clock += 2000
  await r.drive(id)
  eq(posts(r).length, 1, "creates once the window is over")
})

test("R9 hold: the no-handoff park is not decided while a FIRED drive is held (the fired drive is its own handoff evidence), the control (an unfired drive past the wait) parks", async () => {
  const id = "h9b"
  const r = await atLine({ id, holdMs: 600000, failureWaitMs: 1000 })
  await fire(r, id)
  r.clock = 1000 + 5000
  await r.drive(id)
  await r.drive(id)
  eq([posts(r).length, r.state(id).cause, r.state(id).reloadFailed, r.updates.length, metaOf(r, id).reloadFailed], [0, "line", false, 0, undefined], "held: creates, cause, reloadFailed, writes, metadata")
  const q = await atLine({ id: "h9bc", holdMs: 600000, failureWaitMs: 1000 })
  q.clock = 1000 + 5000
  await q.drive("h9bc")
  eq([posts(q).length, metaOf(q, "h9bc").reloadFailed?.cause], [0, "no-handoff"], "control (no trigger): the park is decided")
})

test("R9 hold: a boundary staged on the session row (`revert`) holds the spawn whatever the window; cleared, the next drive spawns", async () => {
  const id = "h9c"
  const r = await atLine({ id, holdMs: 0 })
  r.sessions.get(id).revert = { messageID: "msg_boundary" }
  await fire(r, id)
  await r.drive(id)
  await r.drive(id)
  eq([posts(r).length, r.state(id).reloadFailed], [0, false], "creates and reloadFailed with a boundary staged")
  expect(logged(r, "a boundary is staged on msg_boundary") > 0, "logs: " + r.logs.join(" | "))
  r.clock += 700000
  await r.drive(id)
  eq([posts(r).length, r.state(id).reloadFailed, r.updates.length], [0, false, 0], "a staged boundary decides no no-handoff park, however late")
  delete r.sessions.get(id).revert
  await r.drive(id)
  eq(posts(r).length, 1, "creates once the boundary is gone")
})

test("R9 hold: LEAN_WORKER_RELOAD_HOLD_SECONDS — unset is 90 s; below the 60 s floor is REFUSED (the default kept, logged loudly); 120 is taken; a non-number is refused", async () => {
  const run = async (value: string | undefined, id: string): Promise<{ r: any; held: number }> => {
    const r = await atLine({ id, realHold: true, env: holdEnv(value) })
    await fire(r, id)
    await r.drive(id)
    eq(posts(r).length, 0, id + ": creates in the window")
    r.clock += 89000
    await r.drive(id)
    const at89 = posts(r).length
    r.clock += 40000
    await r.drive(id)
    return { r, held: at89 }
  }
  const unset = await run(undefined, "h9d0")
  eq([unset.held, posts(unset.r).length, logged(unset.r, "LEAN_WORKER_RELOAD_HOLD_SECONDS")], [0, 1, 0], "unset: held at 89 s, spawned by 129 s, nothing logged")
  for (const [value, id] of [["30", "h9d1"], ["59", "h9d2"], ["0", "h9d3"], ["ninety", "h9d4"]] as const) {
    const x = await run(value, id)
    eq([x.held, posts(x.r).length], [0, 1], `${value}: the default 90 s kept (held at 89 s, spawned by 129 s)`)
    expect(x.r.logs.some((l: string) => l.includes("LEAN_WORKER_RELOAD_HOLD_SECONDS") && (value === "ninety" ? l.includes("is not a whole number") : l.includes("is refused: the invariant tick latency 30 s + ride-out 30 s < hold does not hold"))), `${value}: the loud log: ` + x.r.logs.join(" | "))
  }
  const id = "h9d5"
  const long = await atLine({ id, realHold: true, env: holdEnv("120") })
  await fire(long, id)
  await long.drive(id)
  long.clock += 100000
  await long.drive(id)
  eq(posts(long).length, 0, "120: still held at 100 s (the default would have spawned)")
  long.clock += 21000
  await long.drive(id)
  eq([posts(long).length, logged(long, "LEAN_WORKER_RELOAD_HOLD_SECONDS")], [1, 0], "120: spawned past 120 s, nothing refused")
})

test("R9 gate: `Succession: none`, a missing or a malformed line (and an indented one) spawns NOTHING and parks NOTHING (a fired drive is its own handoff evidence); `Succession: continue` spawns", async () => {
  const cases: Array<[string, string, boolean]> = [
    ["none", "# handoff\nSuccession: none\n", false],
    ["missing", "# handoff\nnext: go on\n", false],
    ["malformed", "# handoff\nSuccession: maybe later\n", false],
    ["indented", "# handoff\n  Succession: continue\n", false],
    ["empty value", "# handoff\nSuccession:\n", false],
    ["continue", "# handoff\nSuccession: continue — the next round\n", true],
    ["continue bare", "Succession: continue\n", true],
  ]
  for (const [label, text, spawns] of cases) {
    const id = "g9" + label.replace(/\W/g, "")
    const r = await atLine({ id, handoff: text, failureWaitMs: 1000 })
    await fire(r, id)
    await r.drive(id)
    r.clock = 1000 + 5000
    await r.drive(id)
    await r.drive(id)
    eq(posts(r).length, spawns ? 1 : 0, label + ": creates")
    if (!spawns) {
      eq([r.state(id).cause, r.state(id).reloadFailed, r.updates.length, metaOf(r, id).reloadFailed], ["line", false, 0, undefined], label + ": no park (cause, reloadFailed, writes, metadata)")
      eq(logged(r, `session ${id}: the declaration gate stands the spawn down`), 1, label + ": the gate's log, once")
    }
  }
  // A handoff that does not read back stands down too (no spawn, no park).
  const q = await atLine({ id: "g9unread", handoff: null, failureWaitMs: 1000 })
  await fire(q, "g9unread")
  q.clock = 1000 + 5000
  await q.drive("g9unread")
  eq([posts(q).length, q.updates.length], [0, 0], "an absent handoff: creates and writes")
})

test("R9 gate: a session whose gate stood down spawns once the handoff is rewritten with `Succession: continue`", async () => {
  const id = "g9re"
  const r = await atLine({ id, handoff: "# handoff\nSuccession: none\n" })
  await fire(r, id)
  await r.drive(id)
  eq(posts(r).length, 0, "creates with none")
  writeFileSync(HANDOFF, CONTINUE_TEXT)
  await r.drive(id)
  eq(posts(r).length, 1, "creates after the rewrite")
})

// Collapse: the listing the session had is gone (a revert committed on its oldest row).
const armed = async (id: string, o: LineOpts = {}): Promise<any> => {
  const r = await atLine({ id, holdMs: 60000, ...o })
  await fire(r, id)
  await r.drive(id)
  eq([r.state(id).cause, r.state(id).steered, posts(r).length], ["line", true, 0], id + ": at its line, steered, held (setup)")
  return r
}

test("R9 revert: an EMPTY listing on a drive clears the life exactly (atLine, step/fill, steer keys, hook marks, the #304 clocks), unblocks the session and rebuilds from the next read; the second exhaustion's steer goes under the regenerated key", async () => {
  const id = "c9a"
  const r = await armed(id)
  const firstSteer = r.steers.map((s: any) => s.id)
  const oldRow = firstRowOf(id)
  eq(firstSteer, [saltedIdOf(id, "line", oldRow)], "the first life's steer id is salted with its oldest row")
  r.msgs.set(id, [])
  await r.drive(id)
  eq(collapsedLogged(r, id, "the history emptied"), 1, "the collapse's log")
  eq([r.state(id).cause, r.state(id).steered, r.state(id).fill, r.state(id).reloadFailed, posts(r).length, r.updates.length], [null, false, null, false, 0, 0], "cleared: cause, steered, fill, reloadFailed, creates, writes")
  await r.allowed("read", { filePath: join(fx.worktree, "a.cs") }, id)
  // The hold clock was cleared with the life: a long time later the NEW life's fired trigger is held afresh.
  r.clock += 61000
  await r.step(tok(82000), id)
  await r.check(id)
  const newRow = firstRowOf(id)
  expect(newRow !== null && newRow !== oldRow, "the new life's oldest row differs: " + newRow)
  eq([r.state(id).cause, r.steers.length, r.steers[1]?.id], ["line", 2, saltedIdOf(id, "line", newRow)], "rebuilt at its line; the second exhaustion's steer under the regenerated key")
  expect(r.steers[1].id !== firstSteer[0], "the regenerated key is not the first life's id")
  await fire(r, id)
  await r.drive(id)
  eq(posts(r).length, 0, "the new life's fired trigger is held afresh (a kept trigger clock would have spawned)")
  r.clock += 61000
  await r.drive(id)
  eq(posts(r).length, 1, "and spawns after its own window")
})

test("R9 revert: a CHANGED oldest row (whatever its type) on a drive clears the life; the hook marks went with it (a write+end before the revert does not trigger the new life)", async () => {
  const id = "c9b"
  const r = await armed(id)
  r.msgs.set(id, [user("msg_new_oldest")])
  await r.drive(id)
  eq(collapsedLogged(r, id, "its oldest row changed (" + firstRowOfOld(r, id) + " -> msg_new_oldest)"), 1, "the collapse's log")
  eq([r.state(id).cause, r.state(id).steered], [null, false], "cleared")
  await r.step(tok(82000), id)
  await r.check(id)
  eq([r.state(id).cause, r.steers.length, r.steers[1]?.id], ["line", 2, saltedIdOf(id, "line", "msg_new_oldest")], "rebuilt; the steer salted with the user row")
  // No new write/end since the clear: the old marks are gone, so even a long wait spawns nothing.
  r.clock += 700000
  await r.drive(id)
  eq(posts(r).length, 0, "creates without a trigger in the new life")
})
const firstRowOfOld = (r: any, id: string): string => (r.logs.find((l: string) => l.includes(`session ${id}: its history collapsed`)) ?? "").match(/\(its oldest row changed \(([^ ]+) ->/)?.[1] ?? "?"

test("R9 revert: the CHECK read detects the collapse too (before any of its results land): cleared and rebuilt from the same read; unchanged oldest row is no collapse", async () => {
  const id = "c9c"
  const r = await atLine({ id })
  const row = firstRowOf(id)
  await r.check(id)
  eq([r.state(id).cause, r.steers.length, logged(r, "its history collapsed")], ["line", 1, 0], "an unchanged oldest row: no collapse")
  // Reverted onto a short life: a single small step, below the line.
  r.msgs.set(id, [assistant("msg_after_revert", tok(1000), { sessionID: id })])
  await r.check(id)
  eq(collapsedLogged(r, id, `its oldest row changed (${row} -> msg_after_revert)`), 1, "the collapse's log")
  eq([r.state(id).cause, r.state(id).steered, r.steers.length], [null, false, 1], "rebuilt below its line, unblocked, no new steer")
  await r.allowed("read", { filePath: join(fx.worktree, "a.cs") }, id)
  // An EMPTY read of the check: no step found, cleared.
  const e = await atLine({ id: "c9c2" })
  e.msgs.set("c9c2", [])
  await e.check("c9c2")
  eq([collapsedLogged(e, "c9c2", "the history emptied"), e.state("c9c2").cause], [1, null], "an empty listing on the check read clears and unblocks")
})

test("R9 revert: a FAILED read decides no collapse (the life's state stays)", async () => {
  const id = "c9d"
  const r = await atLine({ id })
  r.readMessages = async () => { throw new Error("the server is gone") }
  await r.check(id)
  await r.drive(id).catch(() => undefined)
  eq(logged(r, "its history collapsed"), 0, "no collapse logged on failed reads")
})

// The failed read of the PARTIAL check path: its pinned one-row fetch (oldestRowOf, ONE_PATH) fails while `atLine` is
// set. A failed fetch answers `undefined` — distinct from an empty listing's `null` — so NOTHING is decided: no
// collapse, no clear, the anchor stays; the next successful fetch decides against the kept anchor (the review's
// finding 1: a failed GET used to answer `null` and clear the life on one transient failure).
test("R9 revert: a FAILED one-row fetch decides no collapse (the state and the anchor stay)", async () => {
  const id = "s1"
  const r = await readMake({ noEvents: true })
  r.orchestrator()
  writeFileSync(HANDOFF, CONTINUE_TEXT)
  const u1 = at(user("msg_u1"), 10)
  const a1 = at(assistant("msg_a1", tok(82000)), 20)
  // At its line the state is built off the whole read (the anchor, the whole listing's first row, comes free).
  r.serve = async (path: string) => path.includes("order=desc")
    ? json(page([a1, u1], "n1"))
    : json(page([u1, a1]))
  await r.check(id)
  eq(r.paths, [DESC_PATH, ASC_PATH], "the first check reads the whole history")
  eq([r.state(id).cause, r.state(id).fill, r.steers.length, r.steers[0]?.id],
    ["line", 0.41, 1, saltedIdOf(id, "line", "msg_u1")], "at its line, the steer salted with the whole read's anchor")
  // A reverted window whose newest finished step carries no valid tokens: the partial read is not upgraded to the
  // whole read (a bad step does not decide the line), so the anchor's own GET runs — and fails.
  const bad = at(assistant("msg_bad", undefined), 30)
  let oneFails = true
  r.serve = async (path: string) => path === ONE_PATH ? (oneFails ? fail("the anchor's one-row fetch is down") : json(page([at(user("msg_new"), 40)])))
    : path.includes("order=asc") ? json(page([u1, a1]))
      : json(page([bad, a1, u1], "n2"))
  await r.check(id)
  eq(r.paths.slice(-2), [DESC_PATH, ONE_PATH], "the partial read's pinned one-row fetch ran")
  eq(logged(r, "its oldest row could not be read"), 1, "the failed fetch is logged")
  eq([logged(r, "its history collapsed"), r.state(id).cause, r.state(id).fill, r.steers.length],
    [0, "line", 0.41, 1], "no collapse: the life's state stays intact, no re-steer")
  // The same partial read with the fetch ANSWERING the reverted history's oldest row: the kept anchor decides.
  oneFails = false
  await r.check(id)
  eq(collapsedLogged(r, id, "its oldest row changed (msg_u1 -> msg_new)"), 1, "the kept anchor detects the changed oldest row")
  eq([r.state(id).cause, r.steers[1]?.id], ["step-read", saltedIdOf(id, "step-read", "msg_new")],
    "cleared and rebuilt under the new anchor's salt")
})

test("R9 revert: a steer IN FLIGHT during a revert does not re-mark the cleared state when it completes (the new life's steer of the same key is sent)", async () => {
  const id = "c9e"
  const r = await make()
  r.serveSessions()
  const gate = deferred<void>()
  r.synthetic = async () => { await gate.promise; return { data: { id: "x" } } }
  r.orchestrator(id, { run: id })
  rmSync(HANDOFF, { force: true, recursive: true })
  writeFileSync(HANDOFF, CONTINUE_TEXT)
  await r.step(tok(82000), id)
  await r.check(id)
  const oldRow = firstRowOf(id)
  eq([r.steers.length, r.steers[0].id, r.state(id).steered], [1, saltedIdOf(id, "line", oldRow), false], "the steer is in flight (not answered)")
  r.msgs.set(id, [])
  await r.drive(id)
  eq(collapsedLogged(r, id, "the history emptied"), 1, "the collapse's log")
  gate.resolve()
  await settle()
  eq(r.state(id).steered, false, "the late completion marked nothing")
  expect(!r.logs.some((l: string) => l.includes(`steer ${saltedIdOf(id, "line", oldRow)} (line) sent`)), "the late completion logs no 'sent': " + r.logs.join(" | "))
  r.synthetic = null
  await r.step(tok(82000), id)
  await r.check(id)
  const newRow = firstRowOf(id)
  eq([r.steers.length, r.steers[1]?.id, r.state(id).steered], [2, saltedIdOf(id, "line", newRow), true], "the new life's steer is sent under the regenerated key")
})

test("R9 keys: the line steer is salted with the oldest row (the marker's own pin is k9b), the successor's prompt (a fresh successor's life) stays unsalted", async () => {
  const id = "k9a"
  const r = await atLine({ id })
  const row = firstRowOf(id)
  eq(r.steers.map((s: any) => s.id), [saltedIdOf(id, "line", row)], "the line steer")
  expect(saltedIdOf(id, "line", row) !== idHash(id, "line"), "the salted id differs from the unsalted one")
  await fire(r, id)
  await r.drive(id)
  eq(promptsTo(r, successorIdOf("repo", id, 2)).map((s: any) => s.id), [idHash(successorIdOf("repo", id, 2), "succession")], "the prompt stays unsalted")
})

// The r2b follow-up's dedicated pin: the MARKER the plugin posts (not the re-owned one it matches) carries the
// life's salted id — the no-handoff park of an unfired drive past the wait posts it.
test("R9 keys: the reloadFailed marker is POSTED under the life's salted id (its own pin, not riding the re-owned cases)", async () => {
  const id = "k9b"
  const q = await atLine({ id, failureWaitMs: 1000 })
  const row = firstRowOf(id)
  q.clock = 1000 + 5000
  await q.drive(id)
  expect(q.steers.some((s: any) => s.sessionID === id && s.id === saltedIdOf(id, "reloadFailed", row)), "the marker under the salted id: " + q.steers.map((s: any) => s.id).join(" | "))
  expect(saltedIdOf(id, "reloadFailed", row) !== idHash(id, "reloadFailed"), "the salted marker id differs from the unsalted one")
})

// The r2b follow-up's direct pins: clearLife clears the HELD failure and the shared marks — the fields read
// directly, not only through their effects.
test("R9 revert: clearLife clears a HELD failure directly (a step-read block whose cached step the empty read collapses; unblocked, no failure again)", async () => {
  const id = "c9g"
  const r = await make()
  r.serveSessions()
  r.deliver = true
  r.orchestrator(id, { run: id })
  // A listing with no finished step: no failure yet, but the life's anchor is on the user row.
  r.msgs.set(id, [user("msg_u0")])
  await r.check(id)
  eq([r.state(id).cause, r.state(id).fill], [null, null], "no step, no failure; the anchor recorded")
  // A step event the read does not hold: a HELD step-read failure (the cached step is the event's).
  await r.event("msg_ghost", tok(82000), id)
  await r.check(id)
  eq(r.state(id).cause, "step-read", "the held failure")
  // The revert on the CHECK read: the held failure goes with the life, the state unblocks.
  r.msgs.set(id, [])
  await r.check(id)
  eq(collapsedLogged(r, id, "the history emptied"), 1, "the collapse's log")
  eq([r.state(id).cause, r.state(id).fill, r.state(id).steered], [null, null, false], "the held failure cleared with the life")
  await r.allowed("read", { filePath: join(fx.worktree, "a.cs") }, id)
})

test("R9 revert: clearLife clears the shared decided/successor marks directly (the decision only in the marks; the pending sweep and the park kept, no second cause)", async () => {
  const id = "c9h"
  const { r } = await decidedByA(id, true, false)
  const marks = (globalThis as any)[SUCCESSIONS_KEY].get(id)
  expect(marks.decided !== null && marks.triggerAt !== null && marks.successor !== null, "the decision and its clocks hold in the shared marks")
  const before = posts(r).length
  // The revert on the CHECK read (a sweeping drive would take the sweep path): the marks cleared to the field.
  r.msgs.set(id, [])
  await r.check(id)
  eq(collapsedLogged(r, id, "the history emptied"), 1, "the collapse's log")
  eq([marks.decided, marks.successor, marks.successorAt, marks.triggerAt, marks.firstStepSeen, marks.rereadFailedAt, marks.sweepSince, marks.sweepOpen], [null, null, null, null, false, null, null, null], "the shared marks cleared with the life")
  eq([marks.sweep, r.state(id).reloadFailed, r.state(id).cause], [true, true, null], "the pending sweep and the park kept (a decided R4 outlives a revert)")
  eq(posts(r).length, before, "no new succession spawned")
})

// The r2b follow-up's cross-validation (the hold vs LEAN_WORKER_RELOAD_WAIT_SECONDS): a CONFIGURED hold at or above
// the wait is refused loudly at the setup, and overdue's successor-create decision then waits one tick cadence past
// the hold — a drive that fails mid-window parks nothing (on the raw wait it parked mid-window). A wait above the
// hold is left alone; an unconfigured hold changes nothing (the R4 stall pins stay the judge of that).
test("R9 hold: a CONFIGURED hold at or above the wait is refused loudly and successor-create parks nothing mid-window; a wait above the hold is left alone", async () => {
  const id = "h9c"
  const r = await atLine({ id, holdMs: 60000, failureWaitMs: 1000 })
  expect(logged(r, "is at or above R4's wait 1 seconds") === 1, "the cross-check's loud log: " + r.logs.join(" | "))
  expect(logged(r, "its decision waits 90 seconds (the hold + one tick cadence)") === 1, "the raised patience: " + r.logs.join(" | "))
  await fire(r, id)
  await r.drive(id)
  expect(heldLogged(r) > 0, "the spawn is held")
  stall(r, id, successorIdOf("repo", id, 2), "its messages", true)
  await stalledDrive(r, id, 6000)
  eq([r.state(id).cause, r.state(id).reloadFailed, r.updates.length], ["line", false, 0], "no successor-create mid-window (5 s in: past the raw wait, inside the hold)")
  const q = await atLine({ id: "h9c2", holdMs: 60000, failureWaitMs: 91000 })
  expect(logged(q, "is at or above R4's wait") === 0, "no cross-check log above the hold: " + q.logs.join(" | "))
})

for (const [name, fn] of cases) {
  LISTS.length = 0
  try { await fn(); emit(name, true) } catch (e) { emit(name, false, String((e as any)?.stack ?? e)) }
}
server.close()
process.stdout.write(out.join("\n") + "\n", () => process.exit(0))
