// The unit cases of lean-worker-guard (P3-05; spec P2, 8a), run by one xUnit test (RedirectGuardTests, through GuardRig):
//   node --experimental-strip-types guard-runner.ts <fixture.json>
// The guard is loaded as opencode 2 loads it, `default.setup(ctx)` with a fake ctx (session.get, tool.hook,
// permission.hook, event.subscribe), from a copy installed in a v2 home of the fixture (the guard takes the v2 home from
// its own folder). Every case prints one JSON line {name, ok, message}; the process exits 0 unless the runner itself
// broke. The floors are FloorV2.Build's for the fixture's paths (see GuardRig.Fixture).

import { mock } from "node:test"
import { chmodSync, lstatSync, mkdirSync, readFileSync, rmSync, statSync, symlinkSync, writeFileSync } from "node:fs"
import { join } from "node:path"
import { pathToFileURL } from "node:url"

const fx: any = JSON.parse(readFileSync(process.argv[2], "utf8"))
const REFUSED = ": 'lean-worker-guard refused' "
const PREFIX = "lean-worker-guard: "
const guard: any = (await import(pathToFileURL(fx.guard).href)).default
const otherGuard: any = (await import(pathToFileURL(fx.otherGuard).href)).default

const emit = (name: string, ok: boolean, message?: string): void => {
  console.log(JSON.stringify({ name, ok, message }))
}
const fail = (why: string): never => { throw new Error(why) }
const expect = (cond: boolean, why: string): void => { if (!cond) fail(why) }

// Lets every pending promise callback run (no timer involved, so mocked timers do not stop it).
const settle = async (): Promise<void> => { for (let i = 0; i < 200; i++) await Promise.resolve() }
// A promise expected to reject later: marked handled now (the rejection is still seen by whoever awaits it).
const later = <T>(p: Promise<T>): Promise<T> => { p.catch(() => undefined); return p }

const cases: Array<[string, () => Promise<void>]> = []
const test = (name: string, fn: () => Promise<void>): void => { cases.push([name, fn]) }

// ---- the fake ctx ----

// answer: what ctx.session.get returns instead of {data: <the session>} (#277: a non-object or odd answer).
type Opts = { noPermission?: boolean; permissionThrows?: boolean; noTool?: boolean; getThrows?: boolean; module?: any; answer?: (q: any) => any }

const channel = () => {
  const items: any[] = []
  let wake: (() => void) | null = null
  return {
    push: (x: any): void => { items.push(x); const w = wake; wake = null; w?.() },
    iter: async function* () { for (;;) { while (items.length > 0) yield items.shift(); await new Promise<void>((r) => { wake = r }) } },
  }
}

const session = (floor: string | any[], extra: any = {}): any => ({
  id: "s1",
  location: { directory: fx.worktree },
  metadata: { runDir: fx.runDir, ...(extra.metadata ?? {}) },
  permissions: typeof floor === "string" ? fx.floors[floor] : floor,
  ...extra.top,
})

const makeGuard = async (floor: string | any[] = "bash", opts: Opts = {}, extra: any = {}) => {
  const hooks = new Map<string, any>()
  const sessions = new Map<string, any>()
  const events = channel()
  let reads = 0
  const ctx: any = {
    session: { get: async (q: any) => {
      reads++
      if (opts.getThrows) throw new Error("the server is gone")
      if (opts.answer !== undefined) return opts.answer(q)
      const s = sessions.get(typeof q === "string" ? q : q?.sessionID)
      if (s === undefined) throw new Error("no such session")
      return { data: s }
    } },
    event: { subscribe: () => events.iter() },
  }
  if (!opts.noTool) ctx.tool = { hook: (name: string, fn: any) => { hooks.set("tool:" + name, fn) } }
  if (!opts.noPermission) {
    ctx.permission = { hook: (name: string, fn: any) => { if (opts.permissionThrows) throw new Error("no"); hooks.set("permission:" + name, fn) } }
  }
  await (opts.module ?? guard).setup(ctx)
  sessions.set("s1", session(floor, extra))
  const before = hooks.get("tool:execute.before")
  const after = hooks.get("tool:execute.after")
  const evaluate = hooks.get("permission:evaluate")
  const call = async (tool: string, input: any, id: string, sessionID = "s1"): Promise<any> => {
    const c = { tool, sessionID, id, input }
    await before(c)
    return c
  }
  // A call that passes before, then ends (execute.after): its rewritten input.
  const run = async (tool: string, input: any, id: string): Promise<any> => {
    const c = await call(tool, input, id)
    await after(c)
    return c
  }
  const ev = async (req: any): Promise<any> => { const r = { sessionID: "s1", ...req }; await evaluate(r); return r }
  return { hooks, sessions, events, ctx, before, after, evaluate, call, run, ev, reads: () => reads }
}

const isRefused = (c: any): boolean => String(c.input.command).startsWith(REFUSED)
// The refusal's text: the marker's quoted word, unquoted.
const reasonOf = (c: any): string => String(c.input.command).slice(REFUSED.length).replace(/^'|'$/g, "").replaceAll("'\\''", "'")
// #331: the fixed end of every sandbox prefix (FloorV2.ShellScript, ShellScriptName; the guard's WRAP_TAIL).
// #343: pid 1 starts through setpriv (FloorV2.PidOneDeathSignal; the guard's PID1_DEATH_SIGNAL), --die-with-parent dropped.
const SHELL_SCRIPT = "/bin/bash -c \"$1\"; s=${PIPESTATUS[0]}; kill -KILL -1 2>&-; exit $s"
const SETPRIV = " /usr/bin/setpriv --pdeathsig KILL"
const WRAP_TAIL = " --" + SETPRIV + " /bin/bash -c '" + SHELL_SCRIPT + "' lean-worker-shell"
// #343: the forges of the setpriv tail and the dropped flag; each must be refused by the shape check.
const FORGES_343: Array<[string, string, string]> = [
  ["the #331 tail without setpriv", " --" + SETPRIV + " /bin/bash -c '", " -- /bin/bash -c '"],
  ["the pre-#331 tail (-- /bin/bash -c '<cmd>')", " --" + SETPRIV + " /bin/bash -c '" + SHELL_SCRIPT + "' lean-worker-shell", " -- /bin/bash -c"],
  ["setpriv before --", " --" + SETPRIV + " /bin/bash -c '", SETPRIV + " -- /bin/bash -c '"],
  ["setpriv after the shell", " --" + SETPRIV + " /bin/bash -c '", " -- /bin/bash" + SETPRIV + " -c '"],
  ["--die-with-parent back in the head", "/usr/bin/bwrap --new-session ", "/usr/bin/bwrap --die-with-parent --new-session "],
  ["--die-with-parent added to the tail", " --" + SETPRIV + " /bin/bash -c '", " --die-with-parent --" + SETPRIV + " /bin/bash -c '"],
  ["another parent-death signal", " --pdeathsig KILL ", " --pdeathsig TERM "],
  ["the signal as one --pdeathsig=KILL token", " --pdeathsig KILL ", " --pdeathsig=KILL "],
  ["another setpriv path", " -- /usr/bin/setpriv ", " -- /bin/setpriv "],
  ["an extra setpriv option", " --pdeathsig KILL ", " --pdeathsig KILL --reset-env "],
]
// #238: every sandbox prefix starts with `env -i`; #334: it ends, after the script's name, with the redirection that
// opens the seccomp filter on bwrap's --seccomp fd.
const ENV_HEAD = "/usr/bin/env -i "
const SECCOMP_TAIL = " 35< " + fx.runDir + "/sandbox/seccomp.bpf"
// The floor's sandbox prefix: its shell rule's text up to and including the seccomp redirection, before the rule's own
// quoted pattern.
const wrapOf = (floor: string): string => {
  const r = fx.floors[floor].find((x: any) => x.action === "shell" && x.resource.startsWith(ENV_HEAD))
  const end = " lean-worker-shell" + SECCOMP_TAIL
  const at = r.resource.indexOf(end + " '")
  expect(at > 0, "no sandboxed shell rule ends in " + end)
  return r.resource.slice(0, at + end.length)
}
const quote = (s: string): string => "'" + s.replace(/'/g, "'\\''") + "'"
const throws = async (fn: () => Promise<unknown>, part: string): Promise<string> => {
  try { await fn() } catch (e) {
    const m = String((e as any)?.message ?? e)
    expect(m.startsWith(PREFIX), "the refusal does not start with the guard's prefix: " + m)
    expect(m.includes(part), `the refusal ${JSON.stringify(m)} does not say ${JSON.stringify(part)}`)
    return m
  }
  return fail("no refusal, expected one saying " + JSON.stringify(part))
}
// A shell command through before (and after): refused or not, with the reason.
const shell = async (g: any, command: string, id: string): Promise<{ refused: boolean; reason: string; text: string }> => {
  const c = await g.run("shell", { command }, id)
  return { refused: isRefused(c), reason: reasonOf(c), text: String(c.input.command) }
}
const allowed = async (g: any, command: string, id: string): Promise<void> => {
  const r = await shell(g, command, id)
  expect(!r.refused, `${JSON.stringify(command)} was refused: ${r.reason}`)
}
const refused = async (g: any, command: string, id: string, part = ""): Promise<void> => {
  const r = await shell(g, command, id)
  expect(r.refused, `${JSON.stringify(command)} was not refused`)
  expect(r.reason.includes(part), `${JSON.stringify(command)} was refused for ${r.reason}, not ${JSON.stringify(part)}`)
}
// Whether `p` settles within the microtask queue.
const settled = async (p: Promise<unknown>): Promise<boolean> => {
  let done = false
  p.then(() => { done = true }, () => { done = true })
  await settle()
  return done
}

// ---- load ----

test("load: setup registers execute.before, execute.after and evaluate, and returns no hook object", async () => {
  const g = await makeGuard()
  expect([...g.hooks.keys()].sort().join(",") === "permission:evaluate,tool:execute.after,tool:execute.before", "hooks: " + [...g.hooks.keys()].join(","))
  expect(guard.id === "lean-worker-guard", "id " + guard.id)
})

test("load: without ctx.tool.hook setup refuses", async () => {
  await throws(() => makeGuard("bash", { noTool: true }), "ctx.tool.hook is missing")
})

test("load: the guard and its package import only node: modules", async () => {
  const text = readFileSync(fx.guard, "utf8")
  const imports = [...text.matchAll(/^import .* from "([^"]+)"/gm)].map((m) => m[1])
  expect(imports.length > 0 && imports.every((m) => m.startsWith("node:")), "imports: " + imports.join(", "))
})

// ---- a plain call and the ask-to-allow raise (M1) ----

test("raise: an allowed command is rewritten into the sandbox and its own text is raised to allow, once", async () => {
  const g = await makeGuard()
  const c = await g.call("shell", { command: "echo hi", description: "d", timeout: 5 }, "c1")
  const text = wrapOf("bash") + " " + quote("echo hi")
  expect(c.input.command === text, "rewritten to " + c.input.command)
  expect(c.input.description === "d" && c.input.timeout === 5, "description and timeout kept")
  const r = await g.ev({ action: "shell", resources: [text], source: { id: "c1" } })
  expect(r.effect === "allow", "effect " + r.effect)
  const again = await g.ev({ action: "shell", resources: [text], source: { id: "c1" } })
  expect(again.effect === "deny", "a second evaluate of the same text was " + again.effect)
  await g.after(c)
})

test("raise: the call id may come as source.callID or callID", async () => {
  const g = await makeGuard()
  const a = await g.call("shell", { command: "echo a" }, "c1")
  expect((await g.ev({ action: "shell", resources: [a.input.command], source: { messageID: "m", callID: "c1" } })).effect === "allow", "source.callID")
  await g.after(a)
  const b = await g.call("shell", { command: "echo b" }, "c2")
  expect((await g.ev({ action: "shell", resources: [b.input.command], callID: "c2" })).effect === "allow", "callID")
  await g.after(b)
})

test("raise: a prefix the model typed itself, another call's text, two resources or no id are denied", async () => {
  const g = await makeGuard()
  const forged = wrapOf("bash") + " " + quote("echo x")
  expect((await g.ev({ action: "shell", resources: [forged], source: { id: "nobody" } })).effect === "deny", "a forged prefix was not denied")
  const c = await g.call("shell", { command: "echo hi" }, "c1")
  expect((await g.ev({ action: "shell", resources: [c.input.command], source: { id: "c9" } })).effect === "deny", "another id")
  const two = await g.ev({ action: "shell", resources: [c.input.command, forged], source: { id: "c1" } })
  expect(two.effect === "deny", "two resources")
  const c2 = await g.call("shell", { command: "echo hi" }, "c2")
  expect((await g.ev({ action: "shell", resources: [c2.input.command] })).effect === "deny", "no id")
  await g.after(c2)
  const c3 = await g.call("shell", { command: "echo hi" }, "c3")
  expect((await g.ev({ action: "shell", resources: [], source: { id: "c3" } })).effect === "deny", "no resource")
})

test("raise: once the call ended (execute.after) its text is no longer raised", async () => {
  const g = await makeGuard()
  const c = await g.run("shell", { command: "echo hi" }, "c1")
  expect((await g.ev({ action: "shell", resources: [c.input.command], source: { id: "c1" } })).effect === "deny", "raised after the end")
})

test("raise: a refused command's marker is denied with its reason", async () => {
  const g = await makeGuard()
  const c = await g.call("shell", { command: "rm -rf x" }, "c1")
  expect(isRefused(c), "rm was not refused")
  const r = await g.ev({ action: "shell", resources: [c.input.command], source: { id: "c1" } })
  expect(r.effect === "deny" && String(r.message).startsWith(PREFIX) && String(r.message).includes("rm -rf x"), "message " + r.message)
})

// ---- profile checks per simple command; the parser differential (auto-review 1) ----

test("pieces: every simple command must be asked by the profile", async () => {
  const g = await makeGuard()
  await allowed(g, "echo a && ls -la; cat a.cs | cat", "p1")
  // A piece and the piece without its leading assignments must both be asked: `X=1 echo a` is not `echo *`.
  await refused(g, "X=1 echo a", "p2", "X=1 echo a")
  await refused(g, "echo a; rm -rf x", "p3", "rm -rf x")
  await refused(g, "echo $(rm -rf x)", "p4", "rm -rf x")
  await refused(g, "ls `rm x`", "p5", "rm x")
  await refused(g, "echo a & rm x", "p6", "rm x")
  await refused(g, "echo a\nrm x", "p7", "rm x")
  await refused(g, "echo 'a", "p8")
  await refused(g, "(echo a", "p9")
  await refused(g, "git push", "p10", "git push")
})

test("pieces: \\>& splits at & as bash does, and quoted operators do not split", async () => {
  const g = await makeGuard()
  await refused(g, "ls \\>& rm -rf x", "d1", "rm -rf x")
  await allowed(g, "echo a\\;rm x", "d1b")
  await allowed(g, "echo 'a; rm -rf x'", "d2")
  await allowed(g, "echo \"a | rm -rf x && b\"", "d3")
  await allowed(g, "echo a\\&\\& rm x", "d4")
  await refused(g, "echo \"$(rm x)\"", "d5", "rm x")
  await allowed(g, "ls 2>&1", "d6")
  await refused(g, "echo a >&2 & rm x", "d7", "rm x")
})

// ---- the redirect guard on the v2 file (HX-P2 in unit form) ----

test("redirect: a write to .git/config under an allowed echo is refused", async () => {
  const g = await makeGuard()
  await refused(g, "echo x >> .git/config", "r1", "redirect to")
  await refused(g, "echo x > /tmp/y", "r2", "redirect to")
  await allowed(g, "echo x > .lean-worker/inbox/t/out.txt", "r3")
  await allowed(g, "echo x 2>/dev/null", "r4")
})

// ---- C0/C1 and fields ----

test("control: C0 (but tab and newline), DEL and C1 characters are refused", async () => {
  const g = await makeGuard()
  let n = 0
  for (const ch of ["\u0000", "\u0007", "\u0015", "\u001b", "\u007f", "\u0085", "\u009b", "\r"]) await refused(g, "echo a" + ch + "b", "cc" + n++, "control character")
  await allowed(g, "echo a\tb", "cc-tab")
  await allowed(g, "echo a\necho b", "cc-nl")
})

test("fields: a shell call with an unknown field or no command is refused", async () => {
  const g = await makeGuard()
  const c = await g.run("shell", { command: "echo a", workdir: "/" }, "f1")
  expect(isRefused(c) && reasonOf(c).includes("workdir"), "workdir: " + c.input.command)
  expect(c.input.workdir === undefined, "the unknown field was kept")
  await throws(() => g.call("shell", { cmd: "echo a" }, "f2"), "has no command")
})

test("tools: unknown tool names and the walking tools are refused in before and denied in evaluate", async () => {
  const g = await makeGuard("bypass")
  let n = 0
  for (const t of ["list", "glob", "grep", "bash", "task", "Edit", "todowrite", ""]) await throws(() => g.call(t, { path: "a.cs" }, "t" + n++), "not one the guard knows")
  for (const a of ["list", "glob", "grep"]) {
    const r = await g.ev({ action: a, resources: ["*"] })
    expect(r.effect === "deny" && String(r.message).includes("walks the file system"), a + " " + r.effect)
  }
  await g.run("webfetch", { url: "https://example.com" }, "t-web")
})

// #239: 2.4.2's opencode_worktree_remove asks `edit` on the worktree's relative path (HX-239), which every profile floor
// that grants Edit allows; the floor cannot refuse it, so the guard's execute.before refusal is the protection. Every
// profile floor of the fixture, the tool's two parameters as 2.4.2 offers them, with and without force.
test("#239: opencode_worktree_remove is refused in before under every profile floor", async () => {
  const floors = Object.keys(fx.floors)
  expect(floors.length >= 4 && ["bash", "bypass", "search", "noshell"].every((f) => floors.includes(f)), "the profile floors: " + floors.join(", "))
  const inputs = [{ directory: fx.worktree + "/lw-239-wt/lw-239", force: true }, { directory: fx.worktree + "/lw-239-wt/lw-239" }, { directory: fx.worktree, force: true }]
  for (const f of floors) {
    const g = await makeGuard(f)
    for (const [i, input] of inputs.entries()) {
      await throws(() => g.call("opencode_worktree_remove", input, "wt-" + f + "-" + i), "the tool \"opencode_worktree_remove\" is not one the guard knows, so it is refused")
    }
  }
})

test("calls: a call without an id is refused", async () => {
  const g = await makeGuard()
  await throws(() => g.before({ tool: "shell", sessionID: "s1", input: { command: "echo a" } }), "carries no id")
})

// ---- the search allow-list (auto-review 3, 4, 6) ----

test("search: runner flags and options outside the allow-list are refused however they are spelled", async () => {
  const g = await makeGuard("bypass")
  const refusedCases: Array<[string, string]> = [
    ["find . '-exec' sh ';'", "-exec"],
    ["find . -e\\xec sh \\;", "-exec"],
    ["find . -execdir x {} +", ""],
    ["find . -delete", "-delete"],
    ["find . -fprint /tmp/x", "-fprint"],
    ["find -L . -name x", "-L"],
    ["rg --pr\"\"e=cat x", ""],
    ["rg --no-config --pr\"\"e=cat x", "--pre=cat"],
    ["rg --no-config -iz x", "-z"],
    ["rg --no-config --hostname-bin=/bin/sh x", "--hostname-bin"],
    ["rg --no-config --hostn=/bin/sh x", "--hostn"],
    ["rg --no-config --ignore-cas x", "--ignore-cas"],
    ["rg --no-config --search-zip x", "--search-zip"],
    ["grep --exclude-fr=x y .", "--exclude-fr"],
    ["grep --exclude-from=x y .", "--exclude-from"],
    ["grep -f /etc/passwd .", "outside the run's worktree"],
    ["rg --no-config -f /etc/passwd .", "outside the run's worktree"],
    ["cd /; grep -f etc/passwd x", "changes the directory"],
    ["export RIPGREP_CONFIG_PATH=x; rg --no-config y", "RIPGREP_CONFIG_PATH"],
    ["export RIPGREP_CONFIG_PATH=x; rg y", ""],
    ["RIPGREP_\"CONFIG\"_PATH=x true; rg --no-config y", "RIPGREP_CONFIG_PATH"],
    ["declare -x RIPGREP_CONFIG_PATH; rg --no-config y", "RIPGREP_CONFIG_PATH"],
    ["X=1 rg --no-config y", "before rg"],
    ["rg foo", "without --no-config"],
    ["rg -i --no-config foo", "without --no-config"],
    ["time rg foo", "without --no-config"],
    ["xargs grep --exclude-from=x y", "--exclude-from"],
    ["rg --no-config $X", "expansion"],
    ["grep *.c", "could expand to a flag"],
    ["grep -r x {a,b}", "brace expansion"],
    ["grep x <<< y", "here-string"],
    ["echo $(find . -exec x)", ""],
  ]
  let n = 0
  for (const [command, part] of refusedCases) await refused(g, command, "s" + n++, part)
})

test("search: allowed searches pass", async () => {
  const g = await makeGuard("bypass")
  let n = 0
  for (const command of [
    "find . -name '*.cs' -o -type d",
    "find . -maxdepth 2 -type f -print0",
    "rg --no-config -n -i foo",
    "rg --no-config --files",
    "rg --no-config -e -x -- -y .",
    "grep -rn foo .",
    "grep -f ./patterns.txt .",
    "grep --color=auto x ./*.cs",
    "grep 'foo$' a.cs",
  ]) await allowed(g, command, "a" + n++)
})

test("search: a Glob/Grep-only profile allows rg only under --no-config", async () => {
  const g = await makeGuard("search")
  await allowed(g, "rg --no-config foo", "g1")
  await allowed(g, "find . -name x", "g2")
  await refused(g, "rg foo", "g3")
  await refused(g, "echo a", "g4", "not allowed by this run's profile")
})

// ---- SHELL (the server's shell must be bash or sh) ----

test("shell env: a SHELL that is not an absolute bash or sh refuses every shell call", async () => {
  const g = await makeGuard()
  const saved = process.env.SHELL
  try {
    let n = 0
    for (const s of ["/usr/bin/fish", "/bin/zsh", "bash", "", undefined]) {
      if (s === undefined) delete process.env.SHELL
      else process.env.SHELL = s
      await refused(g, "echo a", "sh" + n++, "SHELL")
    }
    process.env.SHELL = "/bin/sh"
    await allowed(g, "echo a", "sh-ok")
  } finally {
    process.env.SHELL = saved
  }
})

// ---- the shape check (m9) ----

// #335/#238: BASH_ENV and ENV (and every other variable of the server) are kept out by the cleared head, so each forge
// that lets one back in, widens the allow-list or drops a git pin must be refused by the shape check.
const FORGES_335: Array<[string, string | RegExp, string]> = [
  ["BASH_ENV put on the allow-list", ENV_HEAD, ENV_HEAD + "BASH_ENV=/tmp/x "],
  ["ENV put on the allow-list", " SHELL=/bin/bash ", " SHELL=/bin/bash ENV=/tmp/x "],
  ["a provider key put on the allow-list", " /usr/bin/bwrap ", " ANTHROPIC_API_KEY=k /usr/bin/bwrap "],
  ["BASH_ENV set in bwrap's --setenv section", " --setenv TMPDIR /tmp", " --setenv TMPDIR /tmp --setenv BASH_ENV /tmp/x"],
  ["the core.hooksPath pin dropped", " GIT_CONFIG_KEY_4=core.hooksPath GIT_CONFIG_VALUE_4=/dev/null", ""],
  ["GIT_CONFIG_NOSYSTEM dropped", " GIT_CONFIG_NOSYSTEM=1", ""],
  ["the pre-#238 --unsetenv pairs back", " --setenv HOME ", " --unsetenv BASH_ENV --unsetenv ENV --setenv HOME "],
]
// #334: the seccomp filter's fd and file, token by token.
const FORGES_334: Array<[string, string, string]> = [
  ["no --seccomp", " --seccomp 35", ""],
  ["--seccomp on another fd", " --seccomp 35", " --seccomp 36"],
  ["no redirection of the filter", SECCOMP_TAIL, ""],
  ["another filter file", "/sandbox/seccomp.bpf", "/sandbox/tmp/seccomp.bpf"],
  ["the filter on another fd", " 35< ", " 36< "],
]

const forge = (floor: any[], from: string | RegExp, to: string): any[] =>
  floor.map((r: any) => ({ ...r, resource: r.resource.startsWith(ENV_HEAD) ? r.resource.replace(from, to) : r.resource }))

test("shape: the real prefix passes the token-by-token match", async () => {
  const g = await makeGuard("bash")
  await allowed(g, "true", "sh1")
})

test("shape: a forged prefix is refused (every tool, as the session cannot be read)", async () => {
  const wrap = wrapOf("bash")
  const bad: Array<[string, any[]]> = [
    ["a writable bind of / after the hiding", forge(fx.floors.bash, " --setenv HOME ", " --bind / / --setenv HOME ")],
    ["the v2 home not hidden", forge(fx.floors.bash, "--tmpfs " + fx.home + " ", "--tmpfs /nonexistent ")],
    ["a writable bind of the v2 home", forge(fx.floors.bash, "--bind " + fx.runDir + "/sandbox/tmp /tmp", "--bind " + fx.home + " " + fx.home + " --bind " + fx.runDir + "/sandbox/tmp /tmp")],
    ["no --unshare-pid", forge(fx.floors.bash, " --unshare-pid", "")],
    ["a password variable on the allow-list", forge(fx.floors.bash, ENV_HEAD, ENV_HEAD + "OPENCODE_PASSWORD=p ")],
    ...FORGES_334.map(([why, from, to]): [string, any[]] => [why, forge(fx.floors.bash, from, to)]),
    ["an extra token after -c", forge(fx.floors.bash, " KILL /bin/bash -c '", " KILL /bin/bash -c -x '")],
    // #331: the outer script as the namespace's pid 1 and its epilogue, token by token.
    ["no --as-pid-1", forge(fx.floors.bash, " --as-pid-1", "")],
    ["the tail without its script (-- setpriv ... /bin/bash -c '<cmd>')", forge(fx.floors.bash, " '" + SHELL_SCRIPT + "' lean-worker-shell", "")],
    // #343: setpriv right after --, exactly its three tokens, and no --die-with-parent.
    ...FORGES_343.map(([why, from, to]): [string, any[]] => [why, forge(fx.floors.bash, from, to)]),
    // #335/#238: the cleared head's allow-list, exactly.
    ...FORGES_335.map(([why, from, to]): [string, any[]] => [why, forge(fx.floors.bash, from, to)]),
    ["a changed script", forge(fx.floors.bash, "kill -KILL -1 2>&-; ", "")],
    ["the epilogue's stderr sent to /dev/null (the pre-review script)", forge(fx.floors.bash, "kill -KILL -1 2>&-; ", "kill -KILL -1 2>/dev/null; ")],
    ["another script name", forge(fx.floors.bash, "' lean-worker-shell", "' lw-shell")],
    ["an extra token after lean-worker-shell", forge(fx.floors.bash, "' lean-worker-shell", "' lean-worker-shell -x")],
    ["two prefixes", [...fx.floors.bash, { action: "shell", resource: wrap.replace("--new-session", "--new-session --share-net") + " 'x'", effect: "ask" }]],
  ]
  let n = 0
  for (const [why, floor] of bad) {
    const g = await makeGuard(floor)
    await throws(() => g.call("shell", { command: "echo a" }, "f" + n++), "cannot be read")
    const r = await g.ev({ action: "shell", resources: [wrap + " 'echo a'"], source: { id: "x" } })
    expect(r.effect === "deny", why + ": evaluate " + r.effect)
  }
})

test("shape (#331): the prefix has --as-pid-1 after --unshare-pid and ends with the fixed epilogue script, every forge changes it", async () => {
  const wrap = wrapOf("bash")
  const t = wrap.split(" ")
  expect(t.indexOf("--as-pid-1") === t.indexOf("--unshare-pid") + 1, "--as-pid-1 is not right after --unshare-pid: " + wrap)
  expect(wrap.endsWith(WRAP_TAIL + SECCOMP_TAIL), "the prefix does not end with the epilogue: " + wrap)
  for (const c of ["'", "?", "*", "\\"]) expect(!SHELL_SCRIPT.includes(c), "the script holds " + c)
  // Each forge of the refusal case above changes the floor (a forge that matched nothing would prove nothing).
  for (const [from, to] of [[" --as-pid-1", ""], [" '" + SHELL_SCRIPT + "' lean-worker-shell", ""], ["kill -KILL -1 2>&-; ", ""],
    ["kill -KILL -1 2>&-; ", "kill -KILL -1 2>/dev/null; "], [" KILL /bin/bash -c '", " KILL /bin/bash -c -x '"],
    ["' lean-worker-shell", "' lw-shell"], ["' lean-worker-shell", "' lean-worker-shell -x"],
    ...FORGES_343.map(([, from, to]) => [from, to]), ...FORGES_334.map(([, from, to]) => [from, to])]) {
    expect(JSON.stringify(forge(fx.floors.bash, from, to)) !== JSON.stringify(fx.floors.bash), "the forge of " + JSON.stringify(from) + " changed nothing")
  }
})

test("shape (#343): the prefix holds no --die-with-parent and its tail is exactly -- setpriv --pdeathsig KILL, then the script", async () => {
  const wrap = wrapOf("bash")
  const t = wrap.split(" ")
  expect(!wrap.includes("die-with-parent"), "the prefix holds --die-with-parent: " + wrap)
  expect(wrap.startsWith(ENV_HEAD + "PATH=") && wrap.includes(" /usr/bin/bwrap --new-session --unshare-pid --as-pid-1 --unshare-ipc --seccomp 35 "), "the head: " + wrap)
  expect(wrap.endsWith(" -- /usr/bin/setpriv --pdeathsig KILL /bin/bash -c '" + SHELL_SCRIPT + "' lean-worker-shell" + SECCOMP_TAIL), "the tail: " + wrap)
  expect(t.indexOf("/usr/bin/setpriv") === t.indexOf("--") + 1 && t.lastIndexOf("/usr/bin/setpriv") === t.indexOf("/usr/bin/setpriv"), "setpriv is not once, right after --: " + wrap)
  // The guard's own copy: its tail is the setpriv tail, its head and its bwrap probe carry no --die-with-parent.
  const text = readFileSync(fx.guard, "utf8")
  expect(text.includes("const PID1_DEATH_SIGNAL = [\"/usr/bin/setpriv\", \"--pdeathsig\", \"KILL\"]"), "PID1_DEATH_SIGNAL is not setpriv --pdeathsig KILL")
  expect(text.includes("const WRAP_TAIL = \" -- \" + PID1_DEATH_SIGNAL.join(\" \") + \" /bin/bash -c '\" + SHELL_SCRIPT + \"' lean-worker-shell\""), "WRAP_TAIL does not start with PID1_DEATH_SIGNAL")
  expect(![...text.matchAll(/^(?!\s*\/\/).*die-with-parent.*$/gm)].length, "a code line of the guard holds die-with-parent")
})

test("bwrap probe (#343): checkBwrap runs pid 1 through setpriv, with the prefix's pid head and no --die-with-parent", async () => {
  const text = readFileSync(fx.guard, "utf8")
  const probe = text.match(/const checkBwrap = [\s\S]*?spawnSync\(BWRAP, (\[[^\]]*\])/)
  expect(probe !== null, "checkBwrap's spawnSync(BWRAP, [...]) is not found")
  expect(probe![1] === "[\"--new-session\", \"--unshare-pid\", \"--as-pid-1\", \"--ro-bind\", \"/\", \"/\", \"--dev\", \"/dev\", \"--proc\", \"/proc\", \"--\", ...PID1_DEATH_SIGNAL, \"/bin/true\"]",
    "checkBwrap's probe: " + probe![1])
  // The probe's flags are the real prefix's pid head (without --unshare-ipc), so the guard accepts no bwrap the prefix cannot run.
  const t = wrapOf("bash").split(" ")
  const head = t.slice(t.indexOf("/usr/bin/bwrap") + 1).slice(0, 3)
  expect(JSON.stringify(head) === JSON.stringify(["--new-session", "--unshare-pid", "--as-pid-1"]), "the prefix's pid head: " + head.join(" "))
})

test("shape (#331): a command holding the epilogue's text is still one quoted word, and no other text is raised", async () => {
  const g = await makeGuard("bash")
  const wrap = wrapOf("bash")
  // The epilogue's words without its `$` parts (the literal script is refused before any wrap: parameter expansion).
  const cmd = "echo '/bin/bash -c; kill -KILL -1; exit 0' lean-worker-shell 'x'"
  await refused(g, "echo '" + SHELL_SCRIPT + "' lean-worker-shell x", "lit", "parameter expansion")
  const text = wrap + " " + quote(cmd)
  const others = [
    wrap + " " + quote("echo x"),
    wrap.slice(0, wrap.length - (WRAP_TAIL + SECCOMP_TAIL).length) + " -- /bin/bash -c " + quote(cmd),
    // #343: the #331 tail without setpriv, and --die-with-parent back in the head.
    wrap.slice(0, wrap.length - (WRAP_TAIL + SECCOMP_TAIL).length) + " -- /bin/bash -c '" + SHELL_SCRIPT + "' lean-worker-shell" + SECCOMP_TAIL + " " + quote(cmd),
    // #334: the same call without the filter's redirection.
    text.replace(SECCOMP_TAIL, ""),
    text.replace("/usr/bin/bwrap --new-session ", "/usr/bin/bwrap --die-with-parent --new-session "),
    text + " lean-worker-shell",
    text.replace(" --as-pid-1", ""),
    text.replace(" lean-worker-shell ", " lean-worker-shell x "),
  ]
  // A deny releases the call (M3), so each other text is tried on a call of its own, the issued text last.
  let n = 0
  for (const o of [...others, text]) {
    const c = await g.call("shell", { command: cmd }, "e" + n++)
    expect(!isRefused(c), "refused: " + reasonOf(c))
    expect(c.input.command === text, "not one quoted word after the prefix: " + c.input.command)
    const effect = (await g.ev({ action: "shell", resources: [o], source: { id: c.id } })).effect
    expect(effect === (o === text ? "allow" : "deny"), "evaluate of " + o + " was " + effect)
    await g.after(c)
  }
})

test("shape (#238): the prefix starts from a cleared environment that names no BASH_ENV or ENV, every forge changes it", async () => {
  const wrap = wrapOf("bash")
  const head = wrap.slice(0, wrap.indexOf(" /usr/bin/bwrap ")).split(" ").slice(2)
  const names = head.map((p) => p.slice(0, p.indexOf("=")))
  expect(names.every((n) => /^(PATH|SHELL|GIT_CONFIG_(NOSYSTEM|COUNT|GLOBAL|KEY_\d+|VALUE_\d+))$/.test(n)), "the allow-list: " + names.join(","))
  expect(head.includes("GIT_CONFIG_GLOBAL=" + fx.home + "/.gitconfig"), "GIT_CONFIG_GLOBAL is not the v2 home's: " + head.join(" "))
  expect(!wrap.includes("--unsetenv"), "the prefix still unsets by name: " + wrap)
  // Each forge of the refusal case above changes the floor (a forge that matched nothing would prove nothing).
  for (const [why, from, to] of FORGES_335) {
    expect(JSON.stringify(forge(fx.floors.bash, from, to)) !== JSON.stringify(fx.floors.bash), "the forge " + why + " changed nothing")
  }
})

test("shape (#234): a git-writing floor binds the private git dir copy and its forges are refused", async () => {
  const wrap = wrapOf("bypass")
  const copy = fx.runDir + "/sandbox/git"
  expect(wrap.includes(" --bind " + copy + " " + copy + " "), "no git-copy bind: " + wrap)
  expect(wrap.includes(" --setenv GIT_DIR " + copy + " --setenv GIT_WORK_TREE " + fx.worktree + " "), "no git environment: " + wrap)
  await allowed(await makeGuard("bypass"), "true", "gc0")
  const real = fx.worktree + "/.git"
  const forges: Array<[string, string, string]> = [
    ["the real objects bound writable too", " --bind " + copy + " " + copy, " --bind " + copy + " " + copy + " --bind " + real + "/objects " + real + "/objects"],
    ["the real git dir bound in the copy's place", " --bind " + copy + " " + copy, " --bind " + real + " " + real],
    ["GIT_DIR at the real git dir", " --setenv GIT_DIR " + copy, " --setenv GIT_DIR " + real],
    ["GIT_OBJECT_DIRECTORY at the real objects", " --setenv GIT_OBJECT_DIRECTORY " + copy + "/objects", " --setenv GIT_OBJECT_DIRECTORY " + real + "/objects"],
    ["no alternates", " --setenv GIT_ALTERNATE_OBJECT_DIRECTORIES " + real + "/objects", ""],
    ["the copy bound without its environment", " --setenv GIT_DIR " + copy + " --setenv GIT_WORK_TREE " + fx.worktree, ""],
  ]
  let n = 0
  for (const [why, from, to] of forges) {
    const floor = forge(fx.floors.bypass, from, to)
    expect(JSON.stringify(floor) !== JSON.stringify(fx.floors.bypass), "the forge " + why + " changed nothing")
    const g = await makeGuard(floor)
    try {
      await throws(() => g.call("shell", { command: "echo a" }, "gc" + ++n), "cannot be read")
    } catch (e) {
      fail(why + ": " + String((e as any)?.message ?? e))
    }
  }
})

test("shape (#335/#238): a prefix with a widened or weakened cleared head refuses every shell call", async () => {
  const wrap = wrapOf("bash")
  let n = 0
  for (const [why, from, to] of FORGES_335) {
    const g = await makeGuard(forge(fx.floors.bash, from, to))
    try {
      await throws(() => g.call("shell", { command: "echo a" }, "b" + n++), "cannot be read")
    } catch (e) {
      fail(why + ": " + String((e as any)?.message ?? e))
    }
    const r = await g.ev({ action: "shell", resources: [wrap + " 'echo a'"], source: { id: "x" } })
    expect(r.effect === "deny", why + ": evaluate " + r.effect)
  }
})

// ---- #236: a shell command naming a project plugin folder, by text ----

test("plugin (#236): mkdir -p sub/.opencode/plugins is refused, even where the profile asks every command", async () => {
  const g = await makeGuard("bypass")
  // The control: the same command elsewhere is asked by the profile, so the refusal below is the floor's plugin deny.
  await allowed(g, "mkdir -p sub/x", "pl0")
  await refused(g, "mkdir -p sub/.opencode/plugins", "pl1", "mkdir -p sub/.opencode/plugins")
  await refused(g, "mkdir -p sub/.opencode/plugin", "pl2", "mkdir -p sub/.opencode/plugin")
  await refused(g, "echo a && mkdir -p a/b/.opencode/plugins/x", "pl3", "mkdir -p a/b/.opencode/plugins/x")
  const c = await g.call("shell", { command: "mkdir -p sub/.opencode/plugins" }, "pl4")
  expect(isRefused(c), "not refused on a second call")
  expect((await g.ev({ action: "shell", resources: [c.input.command], source: { id: "pl4" } })).effect === "deny", "the refusal's marker was not denied")
})

test("plugin (#236): a profile's ls of .opencode/plugins is refused, its ls of .opencode is not", async () => {
  const g = await makeGuard("bash")
  await allowed(g, "ls .opencode", "pk0")
  await refused(g, "ls .opencode/plugins", "pk1", "ls .opencode/plugins")
  await refused(g, "ls sub/.opencode/plugin", "pk2", "ls sub/.opencode/plugin")
})

test("shape: a floor built for another worktree is refused", async () => {
  const g = await makeGuard("bash", {}, { top: { location: { directory: fx.runDir } } })
  await throws(() => g.call("shell", { command: "echo a" }, "w1"), "first writable bind is not the session's directory")
})

test("shape: the guard's own v2 home must be the one the floor hides", async () => {
  // #238: the cleared head names the home's .gitconfig, so another home's guard refuses there already.
  const g = await makeGuard("bash", { module: otherGuard })
  await throws(() => g.call("shell", { command: "echo a" }, "h1"), "GIT_CONFIG_GLOBAL=")
  // A floor with the right head that hides something else is still refused for the home itself.
  const forged = await makeGuard(forge(fx.floors.bash, "--tmpfs " + fx.home + " ", "--tmpfs /nonexistent "))
  await throws(() => forged.call("shell", { command: "echo a" }, "h2"), "the v2 home is not hidden")
})

test("shape: a floor without shell rules runs no shell", async () => {
  const g = await makeGuard("noshell")
  await refused(g, "echo a", "n1", "allows no shell command")
})

// ---- fail closed ----

test("fail closed: an unreadable session refuses every tool and evaluate denies", async () => {
  const g = await makeGuard("bash", { getThrows: true })
  await throws(() => g.call("shell", { command: "echo a" }, "u1"), "cannot be read")
  await throws(() => g.call("read", { filePath: "a.cs" }, "u2"), "cannot be read")
  const r = await g.ev({ action: "read", resources: ["a.cs"] })
  expect(r.effect === "deny", "evaluate " + r.effect)
})

test("fail closed: every missing or malformed session part refuses", async () => {
  const shapes: Array<[string, any]> = [
    ["no session", null],
    ["relative directory", { top: { location: { directory: "wt" } } }],
    ["no location", { top: { location: undefined } }],
    ["no metadata", { top: { metadata: null } }],
    ["relative runDir", { metadata: { runDir: "run" } }],
    ["no permissions", { top: { permissions: undefined } }],
    ["empty permissions", { top: { permissions: [] } }],
    ["a bad rule", { top: { permissions: [{ action: "*", resource: "*" }] } }],
  ]
  let n = 0
  for (const [why, extra] of shapes) {
    const g = await makeGuard("bash", {}, extra ?? {})
    if (extra === null) g.sessions.delete("s1")
    await throws(() => g.call("read", { filePath: "a.cs" }, "m" + n++), "cannot be read").catch((e) => fail(why + ": " + e.message))
  }
})

test("fail closed: without evaluate registered (or its registration failing) no shell runs", async () => {
  for (const opts of [{ noPermission: true }, { permissionThrows: true }]) {
    const g = await makeGuard("bash", opts)
    await throws(() => g.call("shell", { command: "echo a" }, "e1"), "evaluate hook is not registered")
    await g.run("read", { filePath: "a.cs" }, "e2")
  }
})

// ---- file tools: real paths (m5) ----

test("files: reads and writes must stay in the worktree, writes out of .git and .opencode, also by real path", async () => {
  const outside = join(fx.runDir, "outside")
  mkdirSync(outside, { recursive: true })
  rmSync(join(fx.worktree, "link"), { force: true })
  symlinkSync(outside, join(fx.worktree, "link"))
  const g = await makeGuard("bash")
  await g.run("read", { filePath: "a.cs" }, "r1")
  await g.run("edit", { filePath: join(fx.worktree, "b.cs"), oldString: "a", newString: "b" }, "r2")
  await throws(() => g.call("read", { filePath: "/etc/passwd" }, "r3"), "outside the run's worktree")
  await throws(() => g.call("read", { filePath: "../x" }, "r4"), "outside the run's worktree")
  await throws(() => g.call("write", { filePath: "link/x.service", content: "x" }, "r5"), "outside the run's worktree")
  await throws(() => g.call("edit", { filePath: ".git/config" }, "r6"), "in a .git or .opencode folder")
  await throws(() => g.call("write", { filePath: "sub/.opencode/plugin/x.ts" }, "r7"), "in a .git or .opencode folder")
  await throws(() => g.call("write", { content: "x" }, "r8"), "names no file")
  await throws(() => g.call("apply_patch", { patchText: "*** Begin Patch\n*** Add File: ../../x\n+a\n*** End Patch" }, "r9"), "outside the run's worktree")
  for (const [action, res] of [["edit", "/etc/x"], ["read", fx.passwordFile], ["multiedit", ".git/hooks/x"], ["write", "link/y"]]) {
    const r = await g.ev({ action, resources: [res] })
    expect(r.effect === "deny", `${action} ${res}: ${r.effect}`)
  }
  const ok = await g.ev({ action: "edit", resources: ["b.cs"] })
  expect(ok.effect === undefined, "an edit in the worktree was " + ok.effect)
})

// ---- blocked mode (W2) ----

test("blocked: only a write of <runDir>/report.md passes", async () => {
  const g = await makeGuard("bash", {}, { metadata: { blocked: true } })
  await g.run("write", { filePath: join(fx.runDir, "report.md"), content: "r" }, "b1")
  await throws(() => g.call("write", { filePath: join(fx.worktree, "x.md") }, "b2"), "the run is blocked")
  await throws(() => g.call("shell", { command: "echo a" }, "b3"), "the run is blocked")
  await throws(() => g.call("read", { filePath: "a.cs" }, "b4"), "the run is blocked")
  await throws(() => g.call("write", { filePath: join(fx.runDir, "report.md"), path: "x" }, "b5"), "the run is blocked")
  expect((await g.ev({ action: "edit", resources: [join(fx.runDir, "report.md")] })).effect === undefined, "the report edit was denied")
  expect((await g.ev({ action: "edit", resources: ["a.cs"] })).effect === "deny", "another edit was not denied")
  expect((await g.ev({ action: "shell", resources: ["x"] })).effect === "deny", "shell was not denied")
})

// ---- blocked by <runDir>/wrapup.json (W1/W2, P3-08) ----

// Runs `fn` with `make()` as <runDir>/wrapup.json (any entry of that name), then removes it so no other case is blocked.
const withMarker = async (make: (path: string) => void, fn: () => Promise<void>): Promise<void> => {
  const marker = join(fx.runDir, "wrapup.json")
  rmSync(marker, { recursive: true, force: true })
  make(marker)
  try { await fn() } finally { rmSync(marker, { recursive: true, force: true }) }
}

// The session is blocked: tools and evaluate refused but the report write.
const assertBlocked = async (g: any, why: string): Promise<void> => {
  await throws(() => g.call("read", { filePath: "a.cs" }, why + "-r"), "the run is blocked")
  await throws(() => g.call("shell", { command: "echo a" }, why + "-s"), "the run is blocked")
  await throws(() => g.call("write", { filePath: join(fx.worktree, "x.md"), content: "x" }, why + "-w"), "the run is blocked")
  expect((await g.ev({ action: "edit", resources: ["a.cs"] })).effect === "deny", why + ": an edit in the worktree was not denied")
  expect((await g.ev({ action: "shell", resources: ["echo a"] })).effect === "deny", why + ": shell was not denied")
}

test("blocked by wrapup.json: a file, an empty file, a folder, a link and a dangling link each block; the report write still passes", async () => {
  const makers: Array<[string, (p: string) => void]> = [
    ["file", (p) => writeFileSync(p, "{\"reason\":\"x\"}")],
    ["empty file", (p) => writeFileSync(p, "")],
    ["folder", (p) => mkdirSync(p)],
    ["link", (p) => symlinkSync(join(fx.worktree, "a.cs"), p)],
    ["dangling link", (p) => symlinkSync(join(fx.runDir, "no-such-target"), p)],
  ]
  let n = 0
  for (const [kind, make] of makers) {
    await withMarker(make, async () => {
      const g = await makeGuard("bash")
      await assertBlocked(g, kind)
      await g.run("write", { filePath: join(fx.runDir, "report.md"), content: "r" }, "wm" + n++)
      expect((await g.ev({ action: "write", resources: [join(fx.runDir, "report.md")] })).effect === undefined, kind + ": the report write was denied")
    })
  }
})

test("blocked by wrapup.json: without it the same session is not blocked", async () => {
  rmSync(join(fx.runDir, "wrapup.json"), { recursive: true, force: true })
  const g = await makeGuard("bash")
  await g.run("read", { filePath: "a.cs" }, "nb1")
  expect((await g.ev({ action: "edit", resources: ["a.cs"] })).effect === undefined, "an edit in the worktree was denied without the marker")
})

test("blocked by wrapup.json: an lstat failure other than ENOENT blocks (fail closed)", async () => {
  // The run dir without search permission: lstat(<runDir>/wrapup.json) fails with EACCES (the session's floor and
  // runDir stay as they are, so only the marker check sees the failure).
  rmSync(join(fx.runDir, "wrapup.json"), { recursive: true, force: true })
  const mode = statSync(fx.runDir).mode & 0o7777
  chmodSync(fx.runDir, 0o600)
  try {
    let code = ""
    try { lstatSync(join(fx.runDir, "wrapup.json")) } catch (e: any) { code = String(e?.code) }
    expect(code === "EACCES", "lstat did not fail with EACCES (running as root?): " + code)
    const g = await makeGuard("bash")
    await assertBlocked(g, "eacces")
  } finally {
    chmodSync(fx.runDir, mode)
  }
})

test("blocked: external_directory passes only for the run dir, its /* and /** and the report, by real path", async () => {
  const link = join(fx.worktree, "run-link")
  rmSync(link, { force: true })
  symlinkSync(fx.runDir, link)
  try {
    for (const blockedBy of ["metadata", "wrapup.json"]) {
      const run = async (): Promise<void> => {
        const g = await makeGuard("bash", {}, blockedBy === "metadata" ? { metadata: { blocked: "budget" } } : {})
        const report = join(fx.runDir, "report.md")
        for (const r of [fx.runDir, fx.runDir + "/", fx.runDir + "/*", fx.runDir + "/**", report, link, link + "/*", link + "/**", join(link, "report.md")]) {
          const e = await g.ev({ action: "external_directory", resources: [r] })
          expect(e.effect === undefined, `${blockedBy}: external_directory ${r} was ${e.effect}`)
        }
        const all = await g.ev({ action: "external_directory", resources: [fx.runDir, fx.runDir + "/**", report] })
        expect(all.effect === undefined, `${blockedBy}: the three together were ${all.effect}`)
        for (const resources of [
          [join(fx.runDir, "sandbox")],
          [join(fx.runDir, "sandbox") + "/*"],
          [join(fx.runDir, "other.md")],
          [fx.runDir + "/x*"],
          [fx.runDir + "/?"],
          [fx.runDir + "/*/**"],
          [join(fx.runDir, "..")],
          [join(fx.runDir, "..") + "/**"],
          [fx.worktree],
          [fx.home],
          ["/"],
          ["/*"],
          ["/**"],
          ["report.md"],
          [fx.runDir, "/etc"],
          [],
        ]) {
          const e = await g.ev({ action: "external_directory", resources })
          expect(e.effect === "deny", `${blockedBy}: external_directory ${JSON.stringify(resources)} was ${e.effect}`)
        }
        // Another action on the run dir stays refused.
        expect((await g.ev({ action: "read", resources: [report] })).effect === "deny", blockedBy + ": a read of the report was not denied")
        expect((await g.ev({ action: "edit", resources: [join(fx.runDir, "summary.json")] })).effect === "deny", blockedBy + ": an edit of another run dir file was not denied")
      }
      if (blockedBy === "metadata") await run()
      else await withMarker((p) => writeFileSync(p, "{}"), run)
    }
  } finally {
    rmSync(link, { force: true })
  }
})

// ---- the lock (M3, N1, F1) ----

test("lock: calls of a session run one at a time; another session is not held up", async () => {
  const g = await makeGuard()
  g.sessions.set("s2", session("bash"))
  const a = await g.call("read", { filePath: "a.cs" }, "l1")
  const b = g.call("read", { filePath: "a.cs" }, "l2")
  expect(!(await settled(b)), "the second call did not wait")
  const other = await g.call("read", { filePath: "a.cs" }, "l3", "s2")
  await g.after(other)
  await g.after(a)
  expect(await settled(b), "the second call did not run after the first ended")
  await g.after(await b)
})

test("lock: every release path frees the lock for the next call", async () => {
  const paths: Array<[string, (g: any, c: any) => Promise<void>]> = [
    ["execute.after", async (g, c) => { await g.after(c) }],
    ["session.tool.failed", async (g, c) => { g.events.push({ type: "session.tool.failed", data: { sessionID: "s1", id: c.id } }); await settle() }],
    ["session.tool.success", async (g, c) => { g.events.push({ type: "session.tool.success", properties: { sessionID: "s1", id: c.id } }); await settle() }],
    ["evaluate's deny", async (g, c) => { await g.ev({ action: "shell", resources: ["forged"], source: { id: c.id } }) }],
  ]
  for (const [why, release] of paths) {
    const g = await makeGuard()
    const a = await g.call("shell", { command: "echo a" }, "x1")
    const b = g.call("read", { filePath: "a.cs" }, "x2")
    expect(!(await settled(b)), why + ": did not wait")
    await release(g, a)
    expect(await settled(b), why + ": the lock was not released")
    await g.after(await b)
  }
  const g = await makeGuard()
  await throws(() => g.call("read", { filePath: "/etc/passwd" }, "y1"), "outside")
  expect(await settled(g.call("read", { filePath: "a.cs" }, "y2")), "a throw in before did not release")
})

test("lock: a foreign or stale end event never releases the holder's token (N1)", async () => {
  const g = await makeGuard()
  g.sessions.set("s2", session("bash"))
  await g.run("read", { filePath: "a.cs" }, "old")
  const holder = await g.call("read", { filePath: "a.cs" }, "h")
  const waiter = g.call("read", { filePath: "a.cs" }, "w")
  for (const e of [
    { type: "session.tool.success", data: { sessionID: "s1", id: "old" } },
    { type: "session.tool.failed", data: { sessionID: "s2", id: "h" } },
    { type: "session.tool.failed", data: { sessionID: "s1", id: "w" } },
    { type: "session.tool.failed", data: { id: "h" } },
    { type: "session.idle", data: { sessionID: "s1", id: "h" } },
  ]) g.events.push(e)
  await settle()
  expect(!(await settled(waiter)), "a foreign or stale event released the lock")
  await g.after({ tool: "read", sessionID: "s1", id: "old" })
  expect(!(await settled(waiter)), "a second execute.after of an ended call released the lock")
  await g.after(holder)
  expect(await settled(waiter), "the holder's own end did not release")
  await g.after(await waiter)
})

test("lock: a call id used before is refused at once; one reused while in flight taints the session (F1)", async () => {
  const g = await makeGuard()
  await g.run("read", { filePath: "a.cs" }, "d1")
  await throws(() => g.call("read", { filePath: "a.cs" }, "d1"), "was used before")
  await g.run("read", { filePath: "a.cs" }, "d2")
  const a = await g.call("shell", { command: "echo a" }, "d3")
  const waiting = later(g.call("read", { filePath: "a.cs" }, "d4"))
  await throws(() => g.call("shell", { command: "echo a" }, "d3"), "was used before")
  await throws(() => g.call("read", { filePath: "a.cs" }, "d5"), "came again while its first call was in flight")
  const r = await g.ev({ action: "shell", resources: [a.input.command], source: { id: "d3" } })
  expect(r.effect === "deny", "evaluate in a tainted session was " + r.effect)
  await g.after(a)
  await throws(() => waiting, "came again while its first call was in flight")
  await throws(() => g.call("read", { filePath: "a.cs" }, "d6"), "came again")
})

test("lock: a duplicate of a call that is still waiting taints the session too", async () => {
  const g = await makeGuard()
  const a = await g.call("read", { filePath: "a.cs" }, "q1")
  const b = later(g.call("read", { filePath: "a.cs" }, "q2"))
  await throws(() => g.call("read", { filePath: "a.cs" }, "q2"), "was used before")
  await g.after(a)
  await throws(() => b, "came again")
})

test("lock: a wait past 300 s is refused, holds no token, and its end event releases nothing", async () => {
  const g = await makeGuard()
  const a = await g.call("read", { filePath: "a.cs" }, "t1")
  mock.timers.enable({ apis: ["setTimeout"] })
  try {
    const b = later(g.call("read", { filePath: "a.cs" }, "t2"))
    await settle()
    mock.timers.tick(299_999)
    expect(!(await settled(b)), "refused before 300 s")
    mock.timers.tick(1)
    await throws(() => b, "held it for 300 s")
    const c = g.call("read", { filePath: "a.cs" }, "t3")
    g.events.push({ type: "session.tool.failed", data: { sessionID: "s1", id: "t2" } })
    await settle()
    expect(!(await settled(c)), "the timed-out call's end event released the holder's lock")
    await g.after(a)
    expect(await settled(c), "the holder's end did not release")
    await g.after(await c)
  } finally {
    mock.timers.reset()
  }
})

// ---- #277: root orchestrator sessions pass through (spec P2) ----

// A root opencode 2 orchestrator session as `opencode2 orchestrator` creates it (SessionMeta.ForOrchestrator: role and an
// absolute handoff, no runDir), with `meta` merged into its metadata and `top` into the answer; a key set to undefined is
// removed.
const orchestrator = (meta: any = {}, top: any = {}): any => {
  const s: any = { id: "s1", location: { directory: fx.worktree }, metadata: { role: "orchestrator", handoff: join(fx.worktree, ".lean-worker", "handoff.md"), ...meta }, ...top }
  for (const k of Object.keys(s.metadata)) if (s.metadata[k] === undefined) delete s.metadata[k]
  for (const k of Object.keys(s)) if (s[k] === undefined) delete s[k]
  return s
}

// Every hook leaves the session's calls as they are: execute.before refuses nothing (a shell call the floor would refuse,
// an unknown tool, a file outside the worktree, a call without an id), takes no lock (a second call does not wait),
// evaluate keeps whatever effect the request carries, execute.after does nothing; each hook call reads the session
// exactly once.
const assertUntouched = async (g: any, tag: string): Promise<void> => {
  const reads = g.reads()
  let hooks = 0
  const pass = async (hook: string, call: any): Promise<void> => {
    hooks++
    try { await g[hook](call) } catch (e) { fail(`${tag}: ${hook} refused ${JSON.stringify(call)}: ${(e as any)?.message ?? e}`) }
  }
  const input = { command: "rm -rf x > /etc/passwd", extra: true }
  const first = { tool: "shell", sessionID: "s1", id: tag + "-1", input }
  await pass("before", first)
  expect(first.input === input && input.command === "rm -rf x > /etc/passwd" && input.extra === true && Object.keys(input).length === 2, tag + ": the shell call was changed: " + JSON.stringify(first.input))
  const again = { tool: "shell", sessionID: "s1", id: tag + "-1", input: { command: "echo again" } }
  const second = pass("before", again)
  expect(await settled(second), tag + ": a second call of the session waited (a lock was taken)")
  await second
  expect(again.input.command === "echo again", tag + ": the second call was changed: " + JSON.stringify(again.input))
  for (const [tool, toolInput] of [["task", { prompt: "x" }], ["read", { filePath: "/etc/passwd" }], ["write", { filePath: join(fx.worktree, ".git", "config"), content: "x" }], ["glob", { pattern: "**" }]] as Array<[string, any]>) {
    const call = { tool, sessionID: "s1", id: tag + "-" + tool, input: toolInput }
    await pass("before", call)
    expect(call.input === toolInput, `${tag}: the ${tool} call was changed`)
  }
  await pass("before", { tool: "shell", sessionID: "s1", input: { command: "echo no-id" } })
  for (const effect of [undefined, "ask", "allow", "deny"]) {
    for (const [action, resources] of [["shell", ["rm -rf x"]], ["external_directory", ["/"]], ["read", [fx.passwordFile]], ["glob", ["**"]], ["edit", [join(fx.worktree, ".git", "config")]]] as Array<[string, string[]]>) {
      const r: any = { sessionID: "s1", action, resources, source: { id: tag + "-1" } }
      if (effect !== undefined) r.effect = effect
      await pass("evaluate", r)
      expect(r.effect === effect && r.message === undefined, `${tag}: evaluate ${action} with effect ${effect} became ${r.effect} (${r.message})`)
    }
  }
  await pass("after", first)
  await pass("after", again)
  await pass("after", { tool: "shell", sessionID: "s1" })
  expect(g.reads() - reads === hooks, `${tag}: ${hooks} hook calls read the session ${g.reads() - reads} times (once each expected)`)
}

// Nothing of the pass-through calls was kept: once the session reads as a worker's, a call with an id used while it passed
// is not "used before", takes the lock at once (none is held) and is rewritten into the sandbox; an id that passed has no
// issued text, so a sandboxed text named by it is denied.
const assertNothingRecorded = async (g: any, tag: string): Promise<void> => {
  const pending = g.call("shell", { command: "echo hi" }, tag + "-1")
  expect(await settled(pending), tag + ": the worker call waited (a lock outlived the pass-through)")
  const c = await pending
  expect(c.input.command === wrapOf("bash") + " " + quote("echo hi"), tag + ": not rewritten into the sandbox: " + c.input.command)
  const forged = await g.ev({ action: "shell", resources: [wrapOf("bash") + " " + quote("rm -rf x")], source: { id: tag + "-task" } })
  expect(forged.effect === "deny", tag + ": a sandboxed text named by a passed call's id was " + forged.effect)
  expect((await g.ev({ action: "shell", resources: [c.input.command], source: { id: tag + "-1" } })).effect === "allow", tag + ": the worker call's own text was not raised")
  await g.after(c)
}

test("#277 pass: a root orchestrator session passes all three hooks untouched, and nothing of it is recorded", async () => {
  const variants: Array<[string, any]> = [
    ["parentID absent", orchestrator()],
    ["parentID null", orchestrator({}, { parentID: null })],
    ["with a worker floor", orchestrator({}, { permissions: fx.floors.bash })],
    ["without location", orchestrator({}, { location: undefined })],
  ]
  for (const [why, shape] of variants) {
    const g = await makeGuard()
    g.sessions.set("s1", shape)
    await assertUntouched(g, why)
    g.sessions.set("s1", session("bash"))
    await assertNothingRecorded(g, why)
  }
  // The answer itself (not wrapped in {data}) is read the same way.
  let current: any = orchestrator()
  const g = await makeGuard("bash", { answer: () => current })
  await assertUntouched(g, "bare answer")
  current = session("bash")
  await assertNothingRecorded(g, "bare answer")
})

// Every hook is refused as for a session that cannot be read: what the worker path did before #277 for these shapes.
const assertClosed = async (g: any, why: string): Promise<void> => {
  const reason = (e: any): never => fail(why + ": " + e.message)
  await throws(() => g.call("shell", { command: "echo a" }, why + "-s"), "cannot be read").catch(reason)
  await throws(() => g.call("read", { filePath: "a.cs" }, why + "-r"), "cannot be read").catch(reason)
  await throws(() => g.before({ tool: "shell", sessionID: "s1", input: { command: "echo a" } }), "carries no id").catch(reason)
  for (const effect of [undefined, "allow"]) {
    const r: any = { sessionID: "s1", action: "read", resources: ["a.cs"] }
    if (effect !== undefined) r.effect = effect
    await g.evaluate(r)
    expect(r.effect === "deny" && String(r.message).includes("cannot be read"), `${why}: evaluate with effect ${effect} became ${r.effect} (${r.message})`)
  }
}

test("#277 negatives: a child, runDir null or \"\", another role, a bad handoff, another id, a non-object answer or a throwing get is guarded (fail closed)", async () => {
  const shapes: Array<[string, any]> = [
    ["parentID", orchestrator({}, { parentID: "ses_parent" })],
    ["parentID empty", orchestrator({}, { parentID: "" })],
    ["runDir null", orchestrator({ runDir: null })],
    ["runDir empty", orchestrator({ runDir: "" })],
    ["role worker", orchestrator({ role: "worker" })],
    ["role missing", orchestrator({ role: undefined })],
    ["role Orchestrator", orchestrator({ role: "Orchestrator" })],
    ["handoff missing", orchestrator({ handoff: undefined })],
    ["handoff relative", orchestrator({ handoff: ".lean-worker/handoff.md" })],
    ["handoff empty", orchestrator({ handoff: "" })],
    ["handoff number", orchestrator({ handoff: 42 })],
    ["handoff array", orchestrator({ handoff: [join(fx.worktree, "h.md")] })],
    ["metadata not an object", orchestrator({}, { metadata: "orchestrator" })],
    ["metadata an array", orchestrator({}, { metadata: [orchestrator().metadata] })],
    ["another id", orchestrator({}, { id: "s2" })],
    ["no id", orchestrator({}, { id: undefined })],
  ]
  for (const [why, shape] of shapes) {
    const g = await makeGuard()
    g.sessions.set("s1", shape)
    await assertClosed(g, why)
  }
  const answers: Array<[string, () => any]> = [
    ["null", () => null],
    ["a string", () => "s1"],
    ["a number", () => 42],
    ["an array", () => [orchestrator()]],
    ["data an array", () => ({ data: [orchestrator()] })],
    ["data a string", () => ({ data: "s1" })],
  ]
  for (const [why, answer] of answers) {
    await assertClosed(await makeGuard("bash", { answer }), "answer " + why)
  }
  const g = await makeGuard("bash", { getThrows: true })
  await assertClosed(g, "get throws")
})

// #277 review minor 1: an object whose own keys are `own` and whose prototype holds `inherited` (as code in the server
// polluting a prototype could make; JSON cannot).
const inheriting = (inherited: any, own: any): any => Object.assign(Object.create(inherited), own)

const minorHandoff = (): string => join(fx.worktree, ".lean-worker", "handoff.md")

// runDir inherited: the worker path reads it through the prototype and guards the session as a worker (red on HEAD~1,
// whose own-key check missed it and passed the session).
test("#277 negatives (review minor 1): an inherited runDir is guarded as a worker", async () => {
  const g = await makeGuard()
  g.sessions.set("s1", session("bash", { top: { metadata: inheriting({ runDir: fx.runDir }, { role: "orchestrator", handoff: minorHandoff() }) } }))
  await assertWorker(g, "runDir inherited")
})

// The rest carry no runDir, so the worker path finds no absolute runDir and refuses every hook (each red on HEAD~1, which
// read role, handoff and id through the prototype and took no parent key but parentID, so passed it).
const minorShapes: Array<[string, () => any]> = [
  ["role inherited", () => orchestrator({}, { metadata: inheriting({ role: "orchestrator" }, { handoff: minorHandoff() }) })],
  ["handoff inherited", () => orchestrator({}, { metadata: inheriting({ handoff: minorHandoff() }, { role: "orchestrator" }) })],
  ["role and handoff inherited", () => orchestrator({}, { metadata: inheriting({ role: "orchestrator", handoff: minorHandoff() }, {}) })],
  ["id inherited", () => inheriting({ id: "s1" }, orchestrator({}, { id: undefined }))],
  ["parentId", () => orchestrator({}, { parentId: "ses_parent" })],
  ["parentId empty", () => orchestrator({}, { parentId: "" })],
  ["parent", () => orchestrator({}, { parent: "ses_parent" })],
  ["parent an object", () => orchestrator({}, { parent: { id: "ses_parent" } })],
]
for (const [why, shape] of minorShapes) {
  test(`#277 negatives (review minor 1): ${why} is guarded (fail closed)`, async () => {
    const g = await makeGuard()
    g.sessions.set("s1", shape())
    await assertClosed(g, why)
  })
}

// Guarded exactly as a worker: a shell call rewritten into the sandbox and raised once, the lock taken, a command the
// floor does not allow refused, a read of the password file denied whatever effect it came with, no id refused.
const assertWorker = async (g: any, why: string): Promise<void> => {
  const c = await g.call("shell", { command: "echo hi" }, why + "-1")
  expect(c.input.command === wrapOf("bash") + " " + quote("echo hi"), why + ": not rewritten into the sandbox: " + c.input.command)
  const waiting = g.call("read", { filePath: "a.cs" }, why + "-2")
  expect(!(await settled(waiting)), why + ": the second call did not wait for the lock")
  expect((await g.ev({ action: "shell", resources: [c.input.command], source: { id: why + "-1" } })).effect === "allow", why + ": the sandboxed text was not raised")
  await g.after(c)
  expect(await settled(waiting), why + ": the lock was not released")
  await g.after(await waiting)
  await refused(g, "rm -rf x", why + "-3")
  expect((await g.ev({ action: "read", resources: [fx.passwordFile], effect: "allow" })).effect === "deny", why + ": a read of the password file was not denied")
  await throws(() => g.before({ tool: "shell", sessionID: "s1", input: { command: "echo a" } }), "carries no id")
}

test("#277 negatives: an orchestrator role with an absolute runDir (and a worker's floor) is guarded as a worker", async () => {
  const handoff = join(fx.worktree, ".lean-worker", "handoff.md")
  const shapes: Array<[string, any]> = [
    ["role orchestrator with runDir", session("bash", { metadata: { role: "orchestrator", handoff } })],
    ["role orchestrator with runDir, parentID", session("bash", { metadata: { role: "orchestrator", handoff }, top: { parentID: "ses_parent" } })],
    ["role orchestrator with runDir, no handoff", session("bash", { metadata: { role: "orchestrator" } })],
    ["role worker with a handoff", session("bash", { metadata: { role: "worker", handoff } })],
  ]
  for (const [why, shape] of shapes) {
    const g = await makeGuard()
    g.sessions.set("s1", shape)
    await assertWorker(g, why)
  }
})

test("#277 the decision is re-read on every call: an answer that changes between calls changes the outcome", async () => {
  const g = await makeGuard()
  const worker = session("bash")
  const orch = orchestrator()
  const read = async (fn: () => Promise<unknown>, why: string): Promise<void> => {
    const n = g.reads()
    await fn()
    expect(g.reads() > n, why + ": the session was not read")
  }
  g.sessions.set("s1", orch)
  const a = { tool: "shell", sessionID: "s1", id: "f1", input: { command: "rm -rf x" } }
  await read(() => g.before(a), "orchestrator before")
  expect(a.input.command === "rm -rf x", "the orchestrator's call was changed: " + a.input.command)
  g.sessions.set("s1", worker)
  await read(() => refused(g, "rm -rf x", "f2"), "worker before")
  g.sessions.set("s1", orch)
  const b = { tool: "shell", sessionID: "s1", id: "f3", input: { command: "rm -rf x" } }
  await read(() => g.before(b), "orchestrator before again")
  expect(b.input.command === "rm -rf x", "the orchestrator's call was changed after a worker read: " + b.input.command)
  for (const [shape, expected] of [[orch, undefined], [worker, "deny"], [orch, undefined]] as Array<[any, string | undefined]>) {
    g.sessions.set("s1", shape)
    const r: any = { sessionID: "s1", action: "shell", resources: ["rm -rf x"] }
    await read(() => g.evaluate(r), "evaluate")
    expect(r.effect === expected, `evaluate as ${shape === orch ? "orchestrator" : "worker"} was ${r.effect}`)
  }
  // A guarded call's lock outlives an execute.after that reads the session as an orchestrator's (the spec's closed side):
  // the next worker call waits until the held call's end event releases it.
  g.sessions.set("s1", worker)
  const held = await g.call("read", { filePath: "a.cs" }, "f4")
  g.sessions.set("s1", orch)
  await read(() => g.after(held), "orchestrator after")
  g.sessions.set("s1", worker)
  const next = g.call("read", { filePath: "a.cs" }, "f5")
  expect(!(await settled(next)), "an execute.after read as an orchestrator's released the worker call's lock")
  g.events.push({ type: "session.tool.success", data: { sessionID: "s1", id: "f4" } })
  await settle()
  expect(await settled(next), "the held call's end event did not release the lock")
  await g.after(await next)
})

// ---- the redirect corpus on the v2 file (GuardPluginTests passes RedirectGuardTests' cases) ----

if (Array.isArray(fx.corpus)) {
  test("corpus: the v1 redirect corpus gives the same outcome on the v2 guard", async () => {
    const g = await makeGuard("bypass")
    const wrong: string[] = []
    let n = 0
    for (const { label, command, ok } of fx.corpus) {
      const cmd = String(command).replaceAll("D/.lean-worker/inbox", fx.worktree + "/.lean-worker/inbox")
      const r = await shell(g, cmd, "k" + n++)
      const byRedirect = r.refused && /^redirect (to|check)/.test(r.reason)
      if (ok ? byRedirect : !r.refused) wrong.push(`${label}: expected ${ok ? "allowed" : "refused"}, got ${r.refused ? "refused: " + r.reason : "allowed"}`)
    }
    expect(wrong.length === 0, wrong.join("\n"))
    expect(n === fx.corpus.length && n > 0, "cases " + n)
  })
}

for (const [name, fn] of cases) {
  try { await fn(); emit(name, true) } catch (e) { emit(name, false, String((e as any)?.stack ?? e)) }
}
writeFileSync(join(fx.runDir, "guard-runner.done"), String(cases.length))
