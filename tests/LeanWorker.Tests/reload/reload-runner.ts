// The unit cases of lean-worker-reload (P3-12; spec R1, R2, C1-C5), run by one xUnit test (ReloadPluginTests):
//   node --experimental-strip-types reload-runner.ts <fixture.json>
// The plugin is loaded as opencode 2 loads it, `default.setup(ctx)`, from a copy installed in <home>/plugins/ (it takes
// the v2 home from its own folder), with a fake ctx (session.get, session.synthetic, session.hook, tool.hook,
// event.subscribe) and the plugin's in-process seams under Symbol.for("lean-worker-reload.seams") (env, now, log, run,
// stamp, models, steerWaitMs, ready). A few cases leave a seam out to run the plugin's own default: GET /api/model against
// a loopback server of this runner (service.json in the fixture's v2 home), the context-line command as a real script,
// and the line files' real stamps. Every case prints one JSON line {name, ok, message}; the process exits 0 unless the
// runner itself broke.

import { mock } from "node:test"
import { createServer } from "node:http"
import { chmodSync, mkdirSync, readFileSync, rmSync, symlinkSync, writeFileSync } from "node:fs"
import { join } from "node:path"
import { pathToFileURL } from "node:url"

const fx: any = JSON.parse(readFileSync(process.argv[2], "utf8"))
const PREFIX = "lean-worker-reload: "
const SEAMS = Symbol.for("lean-worker-reload.seams")
const SECRET = "pw-reload-secret-7f3c"
const STEP = "session.step.ended"
const HANDOFF = join(fx.worktree, ".lean-worker", "handoff.md")
const MODEL = { providerID: "acme", id: "m" }
const BIN = "/opt/lw/LeanWorker"
const CONFIG = "/opt/lw-config"
const plugin: any = (await import(pathToFileURL(fx.plugin).href)).default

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

// One step's tokens summing to `sum`, spread over the five fields.
const tok = (sum: number): any => ({ input: sum - 4000, output: 1000, reasoning: 1000, cache: { read: 1000, write: 1000 } })
const limits = (entries: Array<[string, string, any]>): any => ({ data: entries.map(([p, m, limit]) => ({ providerID: p, modelID: m, limit })) })
const lineAnswer = (model: string, line: number) => ({ code: 0, stdout: JSON.stringify({ schema: 1, default: 0.4, resolved: { model, line, source: { line: "default (shipped)" } } }) + "\n", stderr: "", error: null })

type Opts = {
  env?: Record<string, string | undefined>
  noSessionHook?: boolean
  noToolHook?: boolean
  noEvents?: boolean
  realModels?: boolean
  realRun?: boolean
  realStamp?: boolean
  steerWaitMs?: number
  stream?: () => any
}

let callNumber = 0

const make = async (o: Opts = {}) => {
  const hooks = new Map<string, any>()
  const sessions = new Map<string, any>()
  const events = channel()
  const r: any = {
    hooks, sessions, events, steers: [] as any[], delivered: [] as any[], logs: [] as string[], runs: [] as any[], modelCalls: [] as string[],
    gets: 0, clock: 1000, stamp: "stamp-1", line: 0.4, subscribes: 0, getThrows: false, hangGet: new Set<string>(),
    modelsAnswer: limits([["acme", "m", { context: 200000 }], ["acme", "n", { context: 100000 }]]), modelsFail: null as string | null,
    synthetic: null as ((m: any) => Promise<any>) | null, api: null as any, stampPaths: null as string[] | null,
  }
  r.runAnswer = (_file: string, args: string[]) => lineAnswer(args[2], r.line)
  const seams: any = {
    env: o.env ?? { LEAN_WORKER_BIN: BIN, LEAN_WORKER_CONFIG_DIR: CONFIG, OPENCODE_PASSWORD: SECRET, OPENCODE_SERVER_PASSWORD: SECRET, PATH: "/usr/bin:/bin" },
    now: () => r.clock,
    log: (l: string) => { r.logs.push(l) },
    steerWaitMs: o.steerWaitMs ?? 5000,
    ready: (api: any) => { r.api = api },
  }
  if (!o.realRun) seams.run = async (file: string, args: string[], env: Record<string, string>) => { r.runs.push({ file, args: [...args], env: { ...env } }); return await r.runAnswer(file, args, env) }
  if (!o.realStamp) seams.stamp = (paths: string[]) => { r.stampPaths = [...paths]; return r.stamp }
  if (!o.realModels) {
    seams.models = async (directory: string) => {
      r.modelCalls.push(directory)
      if (r.modelsFail !== null) throw new Error(r.modelsFail)
      return r.modelsAnswer
    }
  }
  const ctx: any = {
    session: {
      get: async (q: any) => {
        r.gets++
        const id = typeof q === "string" ? q : q?.sessionID
        if (r.hangGet.has(id)) return await new Promise(() => undefined)
        if (r.getThrows) throw new Error("the server is gone")
        const s = sessions.get(id)
        if (s === undefined) throw new Error("no such session")
        return { data: s }
      },
      synthetic: async (m: any) => {
        r.steers.push({ ...m })
        if (r.synthetic !== null) {
          const answer = await r.synthetic(m)
          r.delivered.push({ ...m })
          return answer
        }
        r.delivered.push({ ...m })
        return { data: { id: m.id, type: "synthetic" } }
      },
    },
    [SEAMS]: seams,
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
  r.step = async (tokens: any, id = "s1") => { events.push({ type: STEP, data: { sessionID: id, tokens } }); await settle() }
  r.check = (id = "s1", model: any = MODEL) => hooks.get("session:context")({ sessionID: id, model, agent: "build", system: [], messages: [] })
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
  return r
}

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

test("load: setup registers only session.context and tool.execute.before, returns no hook object and hands state()", async () => {
  const r = await make()
  eq([...r.hooks.keys()].sort(), ["session:context", "tool:execute.before"], "hooks")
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

test("load: without ctx.event.subscribe no step is recorded, so no session is checked, and a log line says so", async () => {
  const r = await make({ noEvents: true })
  r.orchestrator()
  await r.check()
  eq(r.runs.length + r.modelCalls.length + r.steers.length, 0, "runs, limit asks and steers")
  expect(r.logs.some((l: string) => l.includes("ctx.event.subscribe is missing")), "logs: " + r.logs.join(" | "))
})

// ---- which sessions ----

test("scope: a worker root session far past any line is never checked, steered or refused", async () => {
  const r = await make()
  r.sessions.set("w1", { id: "w1", location: { directory: fx.worktree }, metadata: { track: "repo", role: "worker", runDir: "/x/run", handoff: HANDOFF }, model: MODEL })
  await r.step(tok(190000), "w1")
  await r.check("w1")
  await r.check("w1")
  eq([r.runs.length, r.modelCalls.length, r.steers.length], [0, 0, 0], "runs, limit asks, steers")
  await r.allowed("shell", { command: "rm -rf /" }, "w1")
  eq(r.state("w1"), null, "the worker's state")
  eq(r.gets, 1, "session gets (the role is remembered after the first)")
})

test("scope: a child session whose metadata says orchestrator is untouched", async () => {
  const r = await make()
  r.orchestrator("c1", {}, { parentID: "ses_parent" })
  await r.step(tok(190000), "c1")
  await r.check("c1")
  eq([r.runs.length, r.modelCalls.length, r.steers.length], [0, 0, 0], "runs, limit asks, steers")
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
  eq([r.runs.length, r.modelCalls.length, r.steers.length], [0, 0, 0], "runs, limit asks, steers")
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
    await q.step(tokens)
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

test("C1: no step recorded yet = no check; a step without tokens or with none positive is not recorded (C6)", async () => {
  const r = await make()
  r.orchestrator()
  await r.check()
  eq([r.runs.length, r.modelCalls.length, r.state()], [0, 0, null], "runs, limit asks, state before a step")
  r.events.push({ type: STEP, data: { sessionID: "s1" } })
  r.events.push({ type: STEP, data: { sessionID: "s1", tokens: { input: 0, output: -5, cache: { read: 0 } } } })
  r.events.push({ type: STEP, data: { sessionID: "s1", tokens: "82000" } })
  await settle()
  await r.check()
  eq([r.runs.length, r.modelCalls.length], [0, 0], "runs, limit asks after empty steps")
  await r.step(tok(78000))
  await r.check()
  eq(r.state().fill, 0.39, "fill after a real step")
  // A later step without a positive field keeps the last fill.
  await r.step({ input: 0, output: 0 })
  await r.check()
  eq(r.state().fill, 0.39, "fill after a step without tokens")
})

test("C1: a field is read as StepTokens reads it: not a number 0, negative 0, a fraction below 1 as 1", async () => {
  const r = await make()
  r.orchestrator()
  await r.step({ input: 80000, output: "9", reasoning: -40000, cache: { read: 0.2, write: Number.NaN } })
  await r.check()
  eq(r.state().fill, 80001 / 200000, "fill")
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
  eq(r.state(), { fill: 0.39, line: 0.4, steered: false, blockedSince: null, cause: null }, "state")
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
  expect(/context is at 4[01]\.\d % of acme\/m's limit, at or above its line of (39\.9|40\.0) %/.test(s.text), "the text does not give fill, line and model: " + s.text)
  eq(r.state(), { fill: 0.41, line: 0.4, steered: true, blockedSince: 1000, cause: "line" }, "state")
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
  // A later break is a new episode: steered again (the file changed, so its stamp did).
  r.stamp = "stamp-2"
  r.runAnswer = () => ({ code: 2, stdout: "", stderr: "lean-worker: context-line.json invalid: models.x: line must be a number\n", error: null })
  await r.check()
  eq(r.steers.length, 2, "steers after a second break")
  expect(r.steers[1].text.includes("models.x: line must be a number") && r.steers[1].id !== r.steers[0].id, "second steer " + JSON.stringify(r.steers[1]))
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
    ["option-like model", (r) => { r.checkModel = "-rf/x" }, "\"-rf/x\" is not a provider/model name"],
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

test("concurrency: a steer in flight past the wait lets the check return; no second steer is sent meanwhile", async () => {
  const r = await make({ steerWaitMs: 30 })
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
  // A session whose lookup never answers does not hold up the next event.
  r.hangGet.add("s9")
  await r.step(tok(90000), "s9")
  await r.step(tok(82000), "s1")
  await r.check()
  eq([r.state().fill, r.steers.length], [0.41, 1], "s1 was recorded behind a hanging lookup")
  // The step event's payload may sit in properties too.
  const q = await make()
  q.orchestrator()
  q.events.push({ type: STEP, properties: { sessionID: "s1", tokens: tok(82000) } })
  await settle()
  await q.check()
  eq(q.state().fill, 0.41, "fill from properties")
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
    await r.step(tok(82000))
    await r.check()
    eq(r.state().fill, 0.41, "a step on the new stream")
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
    r.events.push({ type: STEP, data: { sessionID: "x" + i, tokens: tok(1000) } })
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

// ---- the plugin's own defaults: GET /api/model, the command, the stamps ----

const service = join(fx.home, ".config", "opencode", "service.json")
const seen: Array<{ url: string; authorization: string | undefined }> = []
let modelReply: { status: number; body: any } = { status: 200, body: limits([["acme", "m", { context: 200000 }]]) }
const server = createServer((req, res) => {
  seen.push({ url: String(req.url), authorization: req.headers.authorization })
  res.writeHead(modelReply.status, { "content-type": "application/json" })
  res.end(JSON.stringify(modelReply.body))
})
await new Promise<void>((done) => { server.listen(0, "127.0.0.1", () => done()) })
const port = (server.address() as any).port
mkdirSync(join(fx.home, ".config", "opencode"), { recursive: true })

test("GET /api/model: the plugin asks 127.0.0.1:<service.json port> for the session's location with Basic opencode:<password>", async () => {
  writeFileSync(service, JSON.stringify({ port, password: SECRET }))
  seen.length = 0
  modelReply = { status: 200, body: limits([["acme", "m", { context: 400000, input: 200000 }]]) }
  const r = await make({ realModels: true })
  r.orchestrator()
  await r.step(tok(82000))
  await r.check()
  eq(seen.length, 1, "requests")
  eq(seen[0].url, "/api/model?location%5Bdirectory%5D=" + encodeURIComponent(fx.worktree), "url")
  eq(seen[0].authorization, "Basic " + Buffer.from("opencode:" + SECRET, "utf8").toString("base64"), "authorization")
  eq([r.state().fill, r.state().cause], [0.41, "line"], "fill and cause")
  expect(!r.texts().includes(SECRET), "the password appears in " + r.texts())
})

test("GET /api/model: a refused answer or a service.json that is no JSON blocks with a fixed text, never the password", async () => {
  writeFileSync(service, JSON.stringify({ port, password: SECRET }))
  modelReply = { status: 401, body: { error: "unauthorized" } }
  const r = await make({ realModels: true })
  r.orchestrator()
  await r.step(tok(10000))
  await r.check()
  eq(r.state().cause, "unknown-limit", "cause on 401")
  expect(r.steers[0].text.includes("GET /api/model answered 401"), "steer " + r.steers[0].text)
  writeFileSync(service, "{\"port\": " + String(port) + ", \"password\": \"" + SECRET)
  const q = await make({ realModels: true })
  q.orchestrator()
  await q.step(tok(10000))
  await q.check()
  eq(q.state().cause, "unknown-limit", "cause on a broken service.json")
  expect(q.steers[0].text.includes("the v2 home's service.json cannot be read as {port, password}"), "steer " + q.steers[0].text)
  writeFileSync(service, JSON.stringify({ port: 0, password: SECRET }))
  const p = await make({ realModels: true })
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

for (const [name, fn] of cases) {
  try { await fn(); emit(name, true) } catch (e) { emit(name, false, String((e as any)?.stack ?? e)) }
}
server.close()
process.stdout.write(out.join("\n") + "\n", () => process.exit(0))
