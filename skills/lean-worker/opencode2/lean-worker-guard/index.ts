// lean-worker-guard: the opencode 2 guard plugin of a lean-worker v2 run (spec P2, section 8a; plan section 9). A
// package folder (package.json `main`), installed by `LeanWorker opencode2 install` into <v2 home>/plugins/ and pinned by
// its folder hash (V3). It imports only node: modules. Every v2 worker launch refuses unless GET /api/plugin lists it
// active (V2WorkerChecks). It registers only the hooks of HOOKS, each checked against KNOWN_HOOKS first (2.4.2's
// permission and session hooks accept any name silently, HX-M7-plugin-api).
//
// What it reads, on every call: the session (ctx.session.get): its location.directory (the worktree), its metadata
// (runDir, blocked) and its permissions (the floor FloorV2 built). Nothing comes from the environment. A session that
// cannot be read, or lacks any of these, refuses every tool (fail closed).
//
// What it does:
// 1. tool.hook("execute.before"), every tool:
//    - while metadata.blocked is set: every tool but a write of <runDir>/report.md is refused (W2);
//    - shell: the model's command is checked (the redirect scanner shared with v1; every simple command of it against
//      the session's own shell rules, see below), then rewritten into the session's sandbox: `<prefix> '<command>'`,
//      where <prefix> is the bwrap invocation the floor's shell rules carry (FloorV2.SandboxPrefix). If bwrap does not
//      run here, or the floor holds no sandbox prefix, every shell call is refused;
//    - every file tool (read, list, glob, grep, edit, write, apply_patch, patch, multiedit): each path's real path (the
//      deepest existing ancestor resolved, so a symlink in the worktree does not lead out) must lie in the worktree, and
//      for a writing tool not under a .git or .opencode folder; a writing tool whose paths cannot be read is refused.
//      These tools run inside the server, not in the sandbox, so this check and the floor are what holds them.
//    A refused shell call is rewritten into the no-op `: 'lean-worker-guard refused' '<why>'`, which the floor denies
//    (no allow matches it) and `evaluate` below denies with the reason: it reads as permission.rejected (P5's deny
//    path). Any other refusal, and a shell refusal when `evaluate` could not be registered, is a throw: it reads as
//    session.tool.failed {type: "unknown", message: "lean-worker-guard: ..."} (counted by Refusals too).
// 2. permission.hook("evaluate"), the belt: denies (effect "deny", message "lean-worker-guard: ...") when the session
//    cannot be read, when it is blocked (but for the report write), for a shell resource that is not in the session's
//    sandbox form, and whenever the session's own floor, evaluated again here, says deny.
//
// Simple commands: the floor evaluates the wrapped command as one word, so it cannot split `a; b`. The guard splits the
// model's command at ; & && | || |& and newlines, and into every $( ), ` `, <( ), >( ) and ( ) (inside double quotes
// too), keeping single-quoted text whole; an unbalanced quote or bracket refuses. Each piece, and the piece without its
// leading NAME=value assignments, must be allowed by the last matching shell rule (`*` any text, `?` one character)
// in its wrapped form. Shell keywords and groups (`if`, `{`) are pieces of their own and so need an allow of their own.

import { spawnSync } from "node:child_process"
import { existsSync, realpathSync } from "node:fs"
import { basename, dirname, isAbsolute, join, resolve, sep } from "node:path"

// BEGIN shared redirect scanner (kept text-identical in launcher/opencode-plugin.ts and opencode2/lean-worker-guard/index.ts)
const FORBIDDEN_PATH_CHARS = ["$", "`", "*", "?", "[", "{", "~", "\\"]

const isTerminator = (c: string): boolean => {
  return c === " " || c === "\t" || c === "\n" || c === ";" || c === "&" || c === "|" ||
    c === "<" || c === ">" || c === "(" || c === ")"
}

const stripQuotes = (w: string): string => {
  if (w.length >= 2 && ((w[0] === "'" && w[w.length - 1] === "'") || (w[0] === '"' && w[w.length - 1] === '"'))) {
    return w.slice(1, -1)
  }
  return w
}

const dequoteWord = (w: string): string => {
  let out = ""
  let i = 0
  while (i < w.length) {
    const c = w[i]
    if (c === "'" || c === '"') {
      const j = w.indexOf(c, i + 1)
      if (j === -1) return w
      out += w.slice(i + 1, j)
      i = j + 1
    } else {
      out += c
      i++
    }
  }
  return out
}

const isAllowedPath = (raw: string, directory: string): boolean => {
  const t = dequoteWord(raw)
  if (t === "/dev/null") return true
  const dir = directory.replace(/\/+$/, "")
  let rest = ""
  if (t === ".lean-worker/inbox/" || t.startsWith(".lean-worker/inbox/")) rest = t.slice(".lean-worker/inbox/".length)
  else if (t === "./.lean-worker/inbox/" || t.startsWith("./.lean-worker/inbox/")) rest = t.slice("./.lean-worker/inbox/".length)
  else if (dir !== "" && (t === dir + "/.lean-worker/inbox/" || t.startsWith(dir + "/.lean-worker/inbox/"))) rest = t.slice((dir + "/.lean-worker/inbox/").length)
  else return false
  for (const seg of rest.split("/")) {
    if (seg === "..") return false
    if (seg === "") return false
  }
  for (const c of FORBIDDEN_PATH_CHARS) {
    if (t.includes(c)) return false
  }
  return true
}

type Heredoc = { delim: string; stripTabs: boolean }

const findSubEnd = (s: string, i: number): number => {
  let depth = 1
  while (i < s.length) {
    const ch = s[i]
    if (ch === "'") {
      let j = i + 1
      while (j < s.length && s[j] !== "'") j++
      if (j >= s.length) return -1
      i = j + 1
      continue
    }
    if (ch === "$" && s[i + 1] === "'") {
      let j = i + 2
      while (j < s.length) {
        if (s[j] === "\\" && j + 1 < s.length) { j += 2; continue }
        if (s[j] === "'") break
        j++
      }
      if (j >= s.length) return -1
      i = j + 1
      continue
    }
    if (ch === '"') {
      let j = i + 1
      while (j < s.length) {
        if (s[j] === "\\" && j + 1 < s.length) { j += 2; continue }
        if (s[j] === '"') break
        if (s[j] === "$" && s[j + 1] === "(") {
          const e = findSubEnd(s, j + 2)
          if (e === -1) return -1
          j = e + 1
          continue
        }
        j++
      }
      if (j >= s.length) return -1
      i = j + 1
      continue
    }
    if (ch === "\\") {
      if (i + 1 >= s.length) return -1
      i += 2
      continue
    }
    if (ch === "(") { depth++; i++; continue }
    if (ch === ")") {
      depth--
      if (depth === 0) return i
      i++
      continue
    }
    i++
  }
  return -1
}

// Returns a skeleton of `cmd` with the contents of single, ANSI-C (`$'..'`) and double-quoted regions
// replaced by `_`; otherwise copies the character. Returns `cmd` itself (no masking) when `cmd` contains
// `<<` (heredocs and here-strings are not tracked), when a quote is unterminated, or when a double-quoted
// region contains `$(` or a backtick. Only the comment (`#`), backtick, arithmetic command (`((`) and case
// (`\bcase\b`) pre-checks read the skeleton; every other pre-check and the main scanner keep reading the
// raw `cmd`.
const maskQuoted = (cmd: string): string => {
  if (cmd.includes("<<")) return cmd
  const out: string[] = []
  let i = 0
  const n = cmd.length
  while (i < n) {
    const c = cmd[i]
    if (c === "\\") {
      if (i + 1 >= n) return cmd
      out.push(c)
      out.push(cmd[i + 1])
      i += 2
      continue
    }
    if (c === "$" && cmd[i + 1] === "$") {
      out.push("$")
      out.push("$")
      i += 2
      continue
    }
    if (c === "'") {
      const j = cmd.indexOf("'", i + 1)
      if (j === -1) return cmd
      out.push("'")
      for (let k = i + 1; k < j; k++) out.push("_")
      out.push("'")
      i = j + 1
      continue
    }
    if (c === "$" && cmd[i + 1] === "'") {
      out.push("$")
      out.push("'")
      let j = i + 2
      while (j < n) {
        if (cmd[j] === "\\" && j + 1 < n) {
          out.push("_")
          out.push("_")
          j += 2
          continue
        }
        if (cmd[j] === "'") break
        out.push("_")
        j++
      }
      if (j >= n) return cmd
      out.push("'")
      i = j + 1
      continue
    }
    if (c === '"' || (c === "$" && cmd[i + 1] === '"')) {
      const isLocale = c === "$"
      out.push(c)
      if (isLocale) out.push('"')
      let j = isLocale ? i + 2 : i + 1
      while (j < n) {
        if (cmd[j] === "\\" && j + 1 < n) {
          out.push("_")
          out.push("_")
          j += 2
          continue
        }
        if (cmd[j] === "$" && cmd[j + 1] === "(") return cmd
        if (cmd[j] === "`") return cmd
        if (cmd[j] === '"') break
        out.push("_")
        j++
      }
      if (j >= n) return cmd
      out.push('"')
      i = j + 1
      continue
    }
    out.push(c)
    i++
  }
  return out.join("")
}

// Returns the offending target on denial, or null when the command is allowed.
const scanCommand = (cmd: string, directory: string): string | null => {
  if (!cmd.includes(">")) return null
  const skel = maskQuoted(cmd)
  if (cmd.includes("\\\n")) return "unsupported shell syntax: line continuation"
  if (cmd.includes("$((")) return "unsupported shell syntax: arithmetic expansion"
  if (skel.includes("`")) return "unsupported shell syntax: backtick"
  if (cmd.includes("${")) return "unsupported shell syntax: parameter expansion"
  if (skel.includes("#")) return "unsupported shell syntax: comment"
  if (skel.includes("((")) return "unsupported shell syntax: arithmetic command"
  if (cmd.includes("$[")) return "unsupported shell syntax: old arithmetic"
  if (/\bcase\b/.test(skel)) return "unsupported shell syntax: case"
  if (cmd.includes("$$")) return "unsupported shell syntax: pid"
  if (/(?<!<)<<(?!<)/.test(cmd) && (cmd.includes("$(") || cmd.includes("<("))) return "unsupported shell syntax: heredoc with substitution"
  if (/(?<!<)<<(?!<)/.test(cmd) && cmd.includes("[")) return "unsupported shell syntax: heredoc with subscript"
  const n = cmd.length
  let i = 0
  const heredocs: Heredoc[] = []

  const handleWriteOperator = (start: number, op: string): { nextI: number; denied: string | null } => {
    const opEnd = start + op.length
    let k = opEnd
    while (k < n && (cmd[k] === " " || cmd[k] === "\t")) k++
    const tStart = k
    let tEnd = k
    let inSingle = false
    let inDouble = false
    while (k < n) {
      const ch = cmd[k]
      if (!inSingle && !inDouble && ch === "\\" && k + 1 < n) {
        k += 2
        tEnd = k
        continue
      }
      if (!inDouble && ch === "'") {
        inSingle = !inSingle
        k++
        tEnd = k
        continue
      }
      if (!inSingle && ch === '"') {
        inDouble = !inDouble
        k++
        tEnd = k
        continue
      }
      if (!inSingle && !inDouble && ch === "(") return { nextI: k, denied: cmd.slice(tStart, k) }
      if (!inSingle && !inDouble && isTerminator(ch)) break
      k++
      tEnd = k
    }
    const target = cmd.slice(tStart, tEnd)
    if (target === "") return { nextI: k, denied: "" }
    if (k >= n && (inSingle || inDouble)) return { nextI: k, denied: target }
    if (op === ">&") {
      const stripped = stripQuotes(target)
      if (stripped === "-" || /^[0-9]+$/.test(stripped)) return { nextI: k, denied: null }
    }
    if (!isAllowedPath(target, directory)) return { nextI: k, denied: target }
    return { nextI: k, denied: null }
  }

  while (i < n) {
    const atLineStart = i === 0 || cmd[i - 1] === "\n"
    if (atLineStart && heredocs.length > 0) {
      const top = heredocs[0]
      let j = i
      while (j < n && cmd[j] !== "\n") j++
      let line = cmd.slice(i, j)
      if (top.stripTabs) {
        let k = 0
        while (k < line.length && line[k] === "\t") k++
        line = line.slice(k)
      }
      if (line === top.delim) heredocs.shift()
      i = j < n ? j + 1 : n
      continue
    }

    const c = cmd[i]

    if (c === "$" && cmd[i + 1] === "'") {
      let j = i + 2
      while (j < n) {
        if (cmd[j] === "\\" && j + 1 < n) { j += 2; continue }
        if (cmd[j] === "'") break
        j++
      }
      if (j >= n) return "$'"
      i = j + 1
      continue
    }
    if (c === "'") {
      let j = i + 1
      while (j < n && cmd[j] !== "'") j++
      if (j >= n) return "\u0027"
      i = j + 1
      continue
    }
    if (c === '"') {
      let j = i + 1
      while (j < n) {
        if (cmd[j] === "\\" && j + 1 < n) { j += 2; continue }
        if (cmd[j] === '"') break
        if (cmd[j] === "$" && cmd[j + 1] === "(") {
          const end = findSubEnd(cmd, j + 2)
          if (end === -1) return "unsupported shell syntax: unterminated $("
          const sub = cmd.slice(j + 2, end)
          let k = 0
          let heredoc = false
          while (k < sub.length) {
            if (sub[k] === "<" && sub[k + 1] === "<") {
              if (sub[k + 2] === "<") { k += 3; continue }
              heredoc = true
              break
            }
            k++
          }
          if (heredoc) return "unsupported shell syntax: heredoc in command substitution"
          const d = scanCommand(sub, directory)
          if (d !== null) return d
          j = end + 1
          continue
        }
        j++
      }
      if (j >= n) return '"'
      i = j + 1
      continue
    }
    if (c === "\\") {
      if (i + 1 >= n) return "\\"
      i += 2
      continue
    }

    if (c === "<" && cmd[i + 1] === "<") {
      if (cmd[i + 2] === "<") { i += 3; continue }
      let j = i + 2
      let stripTabs = false
      if (cmd[j] === "-") { stripTabs = true; j++ }
      while (j < n && (cmd[j] === " " || cmd[j] === "\t")) j++
      const s = j
      const re = /^(?:([A-Za-z_][A-Za-z0-9_]*)|'([A-Za-z_][A-Za-z0-9_]*)'|"([A-Za-z_][A-Za-z0-9_]*)"|\\([A-Za-z_][A-Za-z0-9_]*))/
      const m = re.exec(cmd.slice(s))
      let delim = ""
      let mLen = 0
      if (m !== null) {
        delim = m[1] ?? m[2] ?? m[3] ?? m[4] ?? ""
        mLen = m[0].length
      }
      const after = s + mLen
      const tail = after < n ? cmd[after] : ""
      const okTail = after >= n || tail === " " || tail === "\t" || tail === "\n" ||
        tail === ";" || tail === "&" || tail === "|" || tail === "(" || tail === ")" ||
        tail === "<" || tail === ">"
      if (delim === "" || !okTail) return "unsupported shell syntax: heredoc delimiter"
      heredocs.push({ delim, stripTabs })
      i = after
      continue
    }
    if (c === "<") {
      if (cmd[i + 1] === "(") { i += 2; continue }
      if (cmd[i + 1] === "&") { i += 2; continue }
      if (cmd[i + 1] === ">") {
        const r = handleWriteOperator(i, "<>")
        if (r.denied !== null) return r.denied === "" ? "<>" : r.denied
        i = r.nextI
        continue
      }
      i++
      continue
    }

    if (c === ">") {
      if (cmd[i + 1] === "(") return ">("
      if (cmd[i + 1] === ">") {
        const r = handleWriteOperator(i, ">>")
        if (r.denied !== null) return r.denied === "" ? ">>" : r.denied
        i = r.nextI
        continue
      }
      if (cmd[i + 1] === "|") {
        const r = handleWriteOperator(i, ">|")
        if (r.denied !== null) return r.denied === "" ? ">|" : r.denied
        i = r.nextI
        continue
      }
      if (cmd[i + 1] === "&") {
        const r = handleWriteOperator(i, ">&")
        if (r.denied !== null) return r.denied === "" ? ">&" : r.denied
        i = r.nextI
        continue
      }
      const r = handleWriteOperator(i, ">")
      if (r.denied !== null) return r.denied === "" ? ">" : r.denied
      i = r.nextI
      continue
    }

    if (c === "&" && cmd[i + 1] === ">") {
      const op = cmd[i + 2] === ">" ? "&>>" : "&>"
      const r = handleWriteOperator(i, op)
      if (r.denied !== null) return r.denied === "" ? op : r.denied
      i = r.nextI
      continue
    }

    i++
  }
  if (heredocs.length > 0) return "<<"
  return null
}
// END shared redirect scanner

const PREFIX = "lean-worker-guard: "
const BWRAP = "/usr/bin/bwrap"
const WRAP_TAIL = " -- /bin/bash -c"
const REFUSED = ": 'lean-worker-guard refused' "
const REQUIRED_SANDBOX = ["--die-with-parent", "--new-session", "--unshare-pid", "--ro-bind / /", "--proc /proc", "--ro-bind /sys /sys",
  "--unsetenv OPENCODE_PASSWORD", "--unsetenv OPENCODE_SERVER_PASSWORD"]
const KNOWN_HOOKS = new Set(["tool:execute.before", "permission:evaluate"])
const HOOKS: ReadonlyArray<readonly [string, string]> = [["tool", "execute.before"], ["permission", "evaluate"]]
const WRITE_TOOLS = new Set(["edit", "write", "apply_patch", "patch", "multiedit"])
const READ_TOOLS = new Set(["read", "list", "glob", "grep"])
const REPORT_TOOLS = new Set(["edit", "write"])
const PATH_KEYS = ["filePath", "path", "file_path", "file"]
const PATCH_KEYS = ["patchText", "patch", "input"]
const PROTECTED_DIRS = new Set([".git", ".opencode"])
const MAX_PENDING = 1000

type Rule = { action: string; resource: string; effect: string }
type Session = { directory: string; runDir: string; blocked: boolean; rules: Rule[]; wrap: string | null }

const quote = (s: string): string => "'" + s.replace(/'/g, "'\\''") + "'"

const message = (e: unknown): string => String((e as { message?: unknown })?.message ?? e)

// opencode's wildcard: `*` any text, `?` one character, the whole text matched.
const wildcard = (pattern: string, text: string): boolean => {
  let re = "^"
  for (const ch of pattern) re += ch === "*" ? ".*" : ch === "?" ? "." : ch.replace(/[.+^${}()|[\]\\/]/g, "\\$&")
  return new RegExp(re + "$", "s").test(text)
}

// The last matching rule's effect; no match is a deny (the floor always starts with a `*` deny).
const effectOf = (rules: Rule[], action: string, resource: string): string => {
  let effect = "deny"
  for (const r of rules) if (wildcard(r.action, action) && wildcard(r.resource, resource)) effect = r.effect
  return effect
}

// The sandbox prefix the floor's shell rules carry: one `<prefix> '...'` form for all of them, holding the required
// flags; null when the floor has no shell rule in that form (no shell for this session).
const sandboxPrefix = (rules: Rule[]): string | null => {
  const prefixes = new Set<string>()
  for (const r of rules) {
    if (r.action !== "shell" || !r.resource.startsWith(BWRAP + " ")) continue
    const at = r.resource.indexOf(WRAP_TAIL + " '")
    if (at < 0) throw new Error("a sandboxed shell rule of the floor has no `" + WRAP_TAIL + "`")
    prefixes.add(r.resource.slice(0, at + WRAP_TAIL.length))
  }
  if (prefixes.size === 0) return null
  if (prefixes.size > 1) throw new Error("the floor's shell rules name more than one sandbox")
  const prefix = [...prefixes][0]
  for (const flag of REQUIRED_SANDBOX) {
    if (!(" " + prefix + " ").includes(" " + flag + " ")) throw new Error("the floor's sandbox lacks " + flag)
  }
  return prefix
}

const readSession = async (ctx: any, sessionID: unknown): Promise<Session> => {
  if (typeof sessionID !== "string" || sessionID === "") throw new Error("the call names no session")
  const api = ctx?.session
  if (typeof api?.get !== "function") throw new Error("ctx.session.get is missing")
  let answer: any
  try { answer = await api.get({ sessionID }) } catch { answer = await api.get(sessionID) }
  const info = answer?.data ?? answer
  const directory = info?.location?.directory
  const meta = info?.metadata
  if (typeof directory !== "string" || !isAbsolute(directory)) throw new Error("the session has no absolute location.directory")
  if (meta === null || typeof meta !== "object") throw new Error("the session has no metadata")
  if (typeof meta.runDir !== "string" || !isAbsolute(meta.runDir)) throw new Error("the session's metadata has no absolute runDir")
  const blocked = meta.blocked !== undefined && meta.blocked !== null && meta.blocked !== false
  const raw = info?.permissions
  if (!Array.isArray(raw) || raw.length === 0) throw new Error("the session has no permission floor")
  const rules: Rule[] = raw.map((r: any) => {
    if (typeof r?.action !== "string" || typeof r?.resource !== "string" || typeof r?.effect !== "string") throw new Error("a floor rule is not {action, resource, effect}")
    return { action: r.action, resource: r.resource, effect: r.effect }
  })
  return { directory, runDir: meta.runDir, blocked, rules, wrap: sandboxPrefix(rules) }
}

// The real path of `p`: its deepest existing ancestor resolved (links followed), the rest appended.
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

const inside = (p: string, dir: string): boolean => p === dir || p.startsWith(dir.endsWith(sep) ? dir : dir + sep)

// Splits a command into its simple commands (see the header); null when a quote or bracket does not close.
const splitCommands = (cmd: string): string[] | null => {
  const pieces: string[] = []
  const frames: { kind: "cmd" | "dq"; close: string }[] = [{ kind: "cmd", close: "" }]
  const bufs: string[] = [""]
  const flush = (): void => {
    const t = bufs[bufs.length - 1].trim()
    if (t !== "") pieces.push(t)
    bufs[bufs.length - 1] = ""
  }
  const add = (s: string): void => { bufs[bufs.length - 1] += s }
  const open = (close: string): void => { frames.push({ kind: "cmd", close }); bufs.push("") }
  const n = cmd.length
  let i = 0
  while (i < n) {
    const c = cmd[i]
    const top = frames[frames.length - 1]
    if (top.kind === "dq") {
      if (c === "\\" && i + 1 < n) { add(cmd.slice(i, i + 2)); i += 2; continue }
      if (c === '"') { frames.pop(); add(c); i++; continue }
      if (c === "$" && cmd[i + 1] === "(") { add("$"); open(")"); i += 2; continue }
      if (c === "`") { open("`"); i++; continue }
      add(c); i++; continue
    }
    if (top.close !== "" && c === top.close) { flush(); bufs.pop(); frames.pop(); i++; continue }
    if (c === "\\") {
      if (i + 1 >= n) return null
      if (cmd[i + 1] !== "\n") add(cmd.slice(i, i + 2))
      i += 2
      continue
    }
    if (c === "'") {
      const j = cmd.indexOf("'", i + 1)
      if (j < 0) return null
      add(cmd.slice(i, j + 1)); i = j + 1; continue
    }
    if (c === "$" && cmd[i + 1] === "'") {
      let j = i + 2
      while (j < n && cmd[j] !== "'") j += cmd[j] === "\\" ? 2 : 1
      if (j >= n) return null
      add(cmd.slice(i, j + 1)); i = j + 1; continue
    }
    if (c === '"') { frames.push({ kind: "dq", close: '"' }); add(c); i++; continue }
    if (c === "`") { open("`"); i++; continue }
    if (c === "(") { open(")"); i++; continue }
    if (c === ")") return null
    const prev = i > 0 ? cmd[i - 1] : ""
    if (c === "&" && (prev === ">" || prev === "<" || cmd[i + 1] === ">")) { add(c); i++; continue }
    if (c === "|" && prev === ">") { add(c); i++; continue }
    if (c === ";" || c === "&" || c === "|" || c === "\n") { flush(); i++; continue }
    add(c); i++
  }
  if (frames.length !== 1) return null
  flush()
  return pieces
}

const ASSIGNMENTS = /^(?:[A-Za-z_][A-Za-z0-9_]*=(?:'[^']*'|"[^"]*"|[^\s'"]*)\s+)+/

let bwrapRuns = false

const checkBwrap = (): boolean => {
  try {
    if (!existsSync(BWRAP)) return false
    const r = spawnSync(BWRAP, ["--die-with-parent", "--new-session", "--unshare-pid", "--ro-bind", "/", "/", "--dev", "/dev", "--proc", "/proc", "--", "/bin/true"],
      { timeout: 10000, stdio: "ignore", env: {} })
    return r.status === 0
  } catch {
    return false
  }
}

// Why the model's shell command is refused, or null.
const shellRefusal = (command: string, session: Session): string | null => {
  if (!bwrapRuns) return "the tool-shell sandbox (" + BWRAP + ") does not run on this machine, so no shell command runs"
  if (session.wrap === null) return "this run's floor allows no shell command"
  const redirect = scanCommand(command, session.directory)
  if (redirect !== null) {
    return redirect.startsWith("unsupported shell syntax:")
      ? `redirect check refused ${redirect}; write files with the edit tool or under .lean-worker/inbox/`
      : `redirect to ${redirect} is not allowed; write files with the edit tool or under .lean-worker/inbox/`
  }
  const pieces = splitCommands(command)
  if (pieces === null) return "the command could not be split into simple commands (a quote or bracket does not close)"
  if (pieces.length === 0) return "the command is empty"
  for (const piece of pieces) {
    for (const form of new Set([piece, piece.replace(ASSIGNMENTS, "")])) {
      if (form === "") continue
      if (effectOf(session.rules, "shell", session.wrap + " " + quote(form)) !== "allow") {
        return `${JSON.stringify(form)} is not allowed by this run's profile`
      }
    }
  }
  return null
}

// The paths a file tool's input names (path fields, and the file lines of a patch).
const pathsOf = (tool: string, input: any): string[] => {
  const paths: string[] = []
  for (const key of PATH_KEYS) if (typeof input?.[key] === "string" && input[key] !== "") paths.push(input[key])
  if (tool === "apply_patch" || tool === "patch") {
    for (const key of PATCH_KEYS) {
      if (typeof input?.[key] !== "string") continue
      for (const m of input[key].matchAll(/^\*\*\* (?:Add File|Update File|Delete File|Move to): (.+)$/gm)) paths.push(m[1].trim())
    }
  }
  return paths
}

const pathRefusal = (tool: string, input: any, session: Session): string | null => {
  const write = WRITE_TOOLS.has(tool)
  const paths = pathsOf(tool, input)
  if (write && paths.length === 0) return `the ${tool} call names no file the guard can check`
  const lexicalRoot = resolve(session.directory)
  const realRoot = realOf(session.directory)
  for (const p of paths) {
    const lexical = resolve(session.directory, p)
    for (const [candidate, root] of [[lexical, lexicalRoot], [realOf(lexical), realRoot]]) {
      if (!inside(candidate, root)) return `${p} is outside the run's worktree`
      if (write && candidate.slice(root.length).split(sep).some((part) => PROTECTED_DIRS.has(part))) return `${p} is in a .git or .opencode folder`
    }
  }
  return null
}

const isReportWrite = (tool: string, input: any, session: Session): boolean => {
  if (!REPORT_TOOLS.has(tool)) return false
  const paths = pathsOf(tool, input)
  const report = realOf(join(session.runDir, "report.md"))
  return paths.length === 1 && realOf(resolve(session.directory, paths[0])) === report
}

const setup = async (ctx: any) => {
  bwrapRuns = checkBwrap()
  let evaluateActive = false
  const pending = new Map<string, string>()

  const before = async (call: any): Promise<void> => {
    const tool = String(call?.tool ?? "")
    let session: Session
    try { session = await readSession(ctx, call?.sessionID) } catch (e) {
      throw new Error(PREFIX + "the session cannot be read, so every tool is refused (" + message(e) + ")")
    }
    const input = call?.input ?? {}
    if (session.blocked) {
      if (isReportWrite(tool, input, session)) return
      throw new Error(PREFIX + "the run is blocked: only <runDir>/report.md may be written")
    }
    if (tool === "shell") {
      if (typeof input.command !== "string") throw new Error(PREFIX + "the shell call has no command")
      const refusal = shellRefusal(input.command, session)
      if (refusal === null) {
        call.input = { ...input, command: session.wrap + " " + quote(input.command) }
        return
      }
      if (!evaluateActive) throw new Error(PREFIX + refusal)
      const marker = REFUSED + quote(refusal)
      if (pending.size >= MAX_PENDING) pending.clear()
      pending.set(marker, refusal)
      call.input = { ...input, command: marker }
      return
    }
    if (WRITE_TOOLS.has(tool) || READ_TOOLS.has(tool)) {
      const refusal = pathRefusal(tool, input, session)
      if (refusal !== null) throw new Error(PREFIX + refusal)
    }
  }

  const evaluate = async (request: any): Promise<void> => {
    const deny = (why: string): void => { request.effect = "deny"; request.message = PREFIX + why }
    let session: Session
    try { session = await readSession(ctx, request?.sessionID) } catch (e) {
      return deny("the session cannot be read, so every tool is refused (" + message(e) + ")")
    }
    const action = String(request?.action ?? "")
    const resources: string[] = Array.isArray(request?.resources) ? request.resources.map(String) : []
    if (session.blocked) {
      const report = realOf(join(session.runDir, "report.md"))
      const ok = REPORT_TOOLS.has(action) && resources.length > 0 && resources.every((r) => realOf(resolve(session.directory, r)) === report)
      if (!ok) deny("the run is blocked: only <runDir>/report.md may be written")
      return
    }
    if (action === "shell") {
      for (const r of resources) {
        if (r.startsWith(REFUSED)) {
          const why = pending.get(r)
          pending.delete(r)
          return deny(why ?? "the guard refused this command")
        }
        if (session.wrap === null || !r.startsWith(session.wrap + " ")) return deny("a shell command outside the run's sandbox is refused")
      }
    }
    for (const r of resources) {
      if (effectOf(session.rules, action, r) === "deny") return deny(`the floor denies ${action} ${r}`)
    }
  }

  for (const [member, name] of HOOKS) {
    if (!KNOWN_HOOKS.has(member + ":" + name)) throw new Error(PREFIX + "unknown hook " + member + "." + name)
    const target = ctx?.[member]
    const register = target?.hook
    if (typeof register !== "function") {
      if (member === "permission") continue
      throw new Error(PREFIX + "ctx." + member + ".hook is missing, so the guard cannot run")
    }
    if (member === "permission") {
      try { register.call(target, name, evaluate); evaluateActive = true } catch { evaluateActive = false }
    } else {
      register.call(target, name, before)
    }
  }
  return {}
}

export default { id: "lean-worker-guard", setup }
