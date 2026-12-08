// lean-worker-guard: the opencode 2 guard plugin of a lean-worker v2 run (spec P2, section 8a; plan section 9). A
// package folder (package.json `main`), installed by `LeanWorker opencode2 install` into <v2 home>/plugins/ and pinned by
// its folder hash (V3). It imports only node: modules. Every v2 worker launch refuses unless GET /api/plugin lists it
// active (V2WorkerChecks). It registers only the hooks of HOOKS, each checked against KNOWN_HOOKS first (2.4.2's
// permission and session hooks accept any name silently, HX-M7-plugin-api).
//
// Which sessions (#277, the operator's decision of 2026-12-02): every session but a root orchestrator session. First, on
// every call of every hook, before any lock or state, passThrough reads the session: a real answer of ctx.session.get
// (an object whose id is the call's session id) for a root session (no parentID) whose metadata is an object with
// role "orchestrator", an absolute string handoff and no runDir key passes untouched (execute.before takes no id or
// lock and refuses nothing, execute.after releases nothing, evaluate leaves the effect as it is); the reload plugin is
// its only constraint. Nothing of that answer is kept. Every other session, a child session (it inherits its parent's
// metadata), a session with both runDir and role "orchestrator", and any read that is not such an answer (a throw, an
// odd shape) takes the worker path below unchanged, which fails closed on what it cannot read. Who can make a session
// pass: whoever holds the server password (a create or a metadata update) or runs code in the server (a plugin); a
// worker's tool shell runs in the sandbox without either, and its server-side file tools are held to its worktree.
//
// What it reads, on every call: the session (ctx.session.get): its location.directory (the worktree), its metadata
// (runDir, blocked) and its permissions (the floor FloorV2 built). From the environment it reads only SHELL (the shell
// 2.4.2 runs a tool shell's command with): a shell call is refused unless it is bash or sh, as the guard's '\'' quoting
// is POSIX (the unit pins SHELL=/bin/bash). A session that cannot be read, or lacks any of these, refuses every tool
// (fail closed).
//
// What it does:
// 1. tool.hook("execute.before"), every tool. First the session's lock (M3): one tool call at a time per session, held
//    until execute.after (or the call's failure: a throw here, a deny in evaluate, its session.tool.failed event); a
//    call that waits longer than LOCK_WAIT_MS is refused. So no tool shell runs while a server-side file tool checks
//    and then uses its paths. N1: each acquire gets its own token, mapped to the call's (session, id); only that
//    mapping releases the lock, and the first release deletes it, so a late or second end event for the same id does
//    nothing. A call id this session used before is refused (the set is never cleared; past MAX_CALL_IDS every call is
//    refused), so no two calls ever share a mapping. That check runs before the lock is waited for (F1), and the id is
//    taken before the wait, so a duplicate never waits, never times out and never holds a token; a duplicate that
//    arrives while the first call with its id is waiting or running taints the session (its end event carries the
//    same id and may free the original's lock early): every later call of a tainted session is refused at once, and
//    evaluate denies all its shell commands. Then:
//    - while metadata.blocked is set (W2, the launcher's PATCH at the cap), or <runDir>/wrapup.json exists (W1, the
//      launcher's marker at the line; any entry of that name, and any lstat failure but ENOENT, counts): every tool but
//      a write of <runDir>/report.md is refused;
//    - a tool name outside KNOWN_TOOLS is refused (m5); list, glob and grep are not in it (M2);
//    - shell: only the input fields command, description and timeout pass (m1); the model's command must hold no
//      control character but tab and newline (m1), pass the redirect scanner shared with v1, and every simple command
//      of it must be asked by the session's own shell rules (see below); then it is rewritten into the session's
//      sandbox, `<prefix> '<command>'`, where <prefix> is the bwrap invocation the floor's shell rules carry
//      (FloorV2.SandboxPrefix, rebuilt here from the session and compared token by token, m9; it ends with the fixed
//      epilogue script WRAP_TAIL, #331), and that exact text is
//      recorded for the call id. If bwrap does not run here, the floor holds no sandbox prefix, or evaluate is not
//      registered, every shell call is refused. Every find, rg and grep piece is also parsed into argv as bash does
//      (quote removal, escapes): a piece with an expansion the parser does not model (`$`, a backtick, a substitution,
//      brace expansion, a glob that could expand to a flag) is refused, as is a NAME=value word before the tool (rg
//      reads RIPGREP_CONFIG_PATH), an rg without `--no-config` as its first option (auto-review 6: rg then reads no
//      config file whatever the environment holds; the floor's rg rules start `rg --no-config` too), any option outside
//      the tool's allow-list (SEARCH_OPTIONS, auto-review 4: a long option only by its full name, a short cluster letter
//      by letter), and a grep or rg -f/--file outside the worktree (auto-review 3; the floor's globs stay as the second
//      belt). As a second belt to --no-config, a command that names RIPGREP_CONFIG_PATH as a variable in any piece
//      (an assignment, export, declare, typeset, readonly, local, env NAME=..., unset, read) is refused;
//    - read and the writing tools (edit, write, apply_patch, patch, multiedit): each path's real path (the deepest
//      existing ancestor resolved, so a symlink in the worktree does not lead out) must lie in the worktree, and for a
//      writing tool not under a .git or .opencode folder; a writing tool whose paths cannot be read is refused. These
//      tools run inside the server, not in the sandbox, so this check, the lock and the floor are what holds them.
//    A refused shell call is rewritten into the no-op `: 'lean-worker-guard refused' '<why>'`, which the floor denies
//    (no rule but `*` matches it) and `evaluate` below denies with the reason: it reads as permission.rejected (P5's
//    deny path). Any other refusal is a throw: it reads as session.tool.failed {type: "unknown", message:
//    "lean-worker-guard: ..."} (counted by Refusals too).
// 2. tool.hook("execute.after"): releases the call's lock (its own token) and forgets its recorded text.
// 3. permission.hook("evaluate"): the floor holds no shell allow, only asks (M1). evaluate raises a shell ask to allow
//    only when the request's resources are exactly the text execute.before recorded for that call id in this process
//    (used once); every other shell resource is denied, a sandbox prefix the model typed itself included. Without the
//    guard every shell call stays an ask, which the run client rejects. It also denies (effect "deny", message
//    "lean-worker-guard: ...") when the session cannot be read, when it is blocked (but for the report write and the
//    external_directory access to the run dir that write needs), for
//    list, glob and grep, for a file action whose resources lie outside the worktree (m5, keyed by action), and
//    whenever the session's own floor, evaluated again here, says deny.
//
// Simple commands: the floor evaluates the wrapped command as one word, so it cannot split `a; b`. The guard splits the
// model's command at ; & && | || |& and newlines, and into every $( ), ` `, <( ), >( ) and ( ) (inside double quotes
// too), keeping single-quoted text whole; an unbalanced quote or bracket refuses. Each piece, and the piece without its
// leading NAME=value assignments, must be allowed by the last matching shell rule (`*` any text, `?` one character)
// in its wrapped form. Shell keywords and groups (`if`, `{`) are pieces of their own and so need an allow of their own.

import { spawnSync } from "node:child_process"
import { existsSync, lstatSync, readdirSync, readFileSync, realpathSync, statSync } from "node:fs"
import { basename, dirname, isAbsolute, join, resolve, sep } from "node:path"
import { fileURLToPath } from "node:url"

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

  // Line starts come from the scanner's own state (an unquoted, unescaped newline it consumed), never from the
  // character before `i`, which may have been quoted or escaped.
  let atLineStart = true
  while (i < n) {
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
    atLineStart = false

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

    if (c === "\n") atLineStart = true
    i++
  }
  if (heredocs.length > 0) return "<<"
  return null
}
// END shared redirect scanner

const PREFIX = "lean-worker-guard: "
const BWRAP = "/usr/bin/bwrap"
// The v2 home: this file lives in <v2 home>/plugins/lean-worker-guard/ (opencode2 install). Needed by SANDBOX_HEAD
// (#238: the cleared head names the home's .gitconfig) and by checkShape, so it is derived before both.
const V2_HOME = ((): string | null => {
  try { return dirname(dirname(dirname(fileURLToPath(import.meta.url)))) } catch { return null }
})()
// #331: the end of every sandbox prefix up to the script's name (FloorV2.ShellScript, FloorV2.ShellScriptName): bwrap
// runs a fixed outer bash script whose $1 is the model's command (still the one single-quoted word after the prefix).
// The script runs that command in a child bash, so an `exit` or `exec` in it, or a signal that kills it, ends only the
// child and the rest of the script still runs: it keeps the command's status, sends SIGKILL to every other process of
// the pid namespace (`kill -1` reaches all but pid 1 and the caller) and exits with that status. With --as-pid-1
// (SANDBOX_HEAD) the outer script is itself the namespace's pid 1: the kernel drops a SIGKILL sent to it from inside
// the namespace (`kill -KILL $PPID`, the command's own `kill -KILL -1`), so the epilogue still runs, and its exit kills
// every process left in the namespace. Before this bwrap's own pid 1 could wait on a background process a command left
// running (`(sleep 4242 &)`) after its parent bwrap was gone. A tool shell's $$ is 2 and its $PPID 1 (the guard
// refuses $$). #343: bwrap runs the outer script through PID1_DEATH_SIGNAL (FloorV2.PidOneDeathSignal):
// `setpriv --pdeathsig KILL` arms pid 1's parent-death signal against the outer bwrap and execs the script (pid 1
// stays the script), so the timeout or abort route (the outer bwrap killed) still ends the sandbox. It replaces
// --die-with-parent, which also armed the signal on the outer bwrap against the opencode-pty *thread* that spawned it:
// that short-lived thread's exit SIGKILLed a slow-starting bwrap during its setup (2.4.2: `Exit code: 137 (SIGKILL)`),
// and the command still ran. The `kill` runs with its stderr closed (`2>&-`), not sent to /dev/null: a command could
// replace /dev/null in a writable /dev with a FIFO, and opening it would block pid 1 in the epilogue. The script holds
// no `'`, `?`, `*` or backslash (the floor's wildcard reads `?` and `*`), so the floor rules match it literally;
// `${PIPESTATUS[0]}` stands for `$?` for that reason.
const SHELL_SCRIPT = "/bin/bash -c \"$1\"; s=${PIPESTATUS[0]}; kill -KILL -1 2>&-; exit $s"
const PID1_DEATH_SIGNAL = ["/usr/bin/setpriv", "--pdeathsig", "KILL"]
const WRAP_TAIL = " -- " + PID1_DEATH_SIGNAL.join(" ") + " /bin/bash -c '" + SHELL_SCRIPT + "' lean-worker-shell"
// #334: after WRAP_TAIL the prefix ends with the bash redirection that opens the seccomp filter on the fd bwrap's
// --seccomp reads: ` 35< <runDir>/sandbox/seccomp.bpf` (FloorV2.SeccompFd, FloorV2.SandboxPaths.Seccomp; the server's
// SHELL is pinned to bash). A missing filter file fails the command (closed).
const SECCOMP_FD = "35"
const seccompFileOf = (runDir: string): string => join(resolve(runDir), "sandbox", "seccomp.bpf")
const seccompTail = (runDir: string): string => ` ${SECCOMP_FD}< ${seccompFileOf(runDir)}`
const REFUSED = ": 'lean-worker-guard refused' "
// #238: the allow-list `env -i` starts the sandbox head with (FloorV2.SandboxEnvironment): everything else of the
// server's environment (the provider keys, the unit's other variables) never reaches bwrap, its pid 1 or a tool shell.
// The server's git pins (V2Home.ServerGitPins) are set back explicitly, as are GIT_CONFIG_NOSYSTEM and
// GIT_CONFIG_GLOBAL (the home's checked .gitconfig, shown read-only in the sandbox); bwrap's --setenv section adds
// HOME, TMPDIR and the XDG folders on top. #348: with this head none of bash's other start-up inputs from the
// server's environment reach either bash — no exported function (BASH_FUNC_*), no SHELLOPTS/BASHOPTS, no PS4+xtrace —
// so no --clearenv shape is needed either; the head's token-by-token check refuses a widened allow-list.
const SANDBOX_ENV_PATH = "PATH=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin"
const SANDBOX_ENV_GIT_PINS: ReadonlyArray<readonly [string, string]> = [
  ["submodule.recurse", "false"], ["diff.ignoreSubmodules", "all"], ["status.submoduleSummary", "false"],
  ["core.fsmonitor", ""], ["core.hooksPath", "/dev/null"], ["protocol.file.allow", "never"], ["core.untrackedCache", "false"],
]
const sandboxEnv = (): string[] => {
  const env = [SANDBOX_ENV_PATH, "SHELL=/bin/bash", "GIT_CONFIG_NOSYSTEM=1", "GIT_CONFIG_COUNT=" + SANDBOX_ENV_GIT_PINS.length]
  for (let n = 0; n < SANDBOX_ENV_GIT_PINS.length; n++) {
    env.push(`GIT_CONFIG_KEY_${n}=${SANDBOX_ENV_GIT_PINS[n][0]}`, `GIT_CONFIG_VALUE_${n}=${SANDBOX_ENV_GIT_PINS[n][1]}`)
  }
  env.push("GIT_CONFIG_GLOBAL=" + join(V2_HOME ?? "", ".gitconfig"))
  return env
}
// The fixed head of every sandbox prefix (FloorV2.SandboxPrefix); the rest is checked by checkShape. #238: started
// through `env -i` with the allow-list, so bwrap and its pid 1 hold none of the server's environment; #334: the
// seccomp filter's fd after --unshare-ipc. --as-pid-1 (#331): the outer script of WRAP_TAIL is the namespace's pid 1;
// checkBwrap probes with it.
const SANDBOX_HEAD = ["/usr/bin/env", "-i", ...sandboxEnv(), BWRAP, "--new-session", "--unshare-pid", "--as-pid-1",
  "--unshare-ipc", "--seccomp", SECCOMP_FD, "--ro-bind", "/", "/", "--dev", "/dev", "--proc", "/proc", "--ro-bind", "/sys", "/sys"]
const KNOWN_HOOKS = new Set(["tool:execute.before", "tool:execute.after", "permission:evaluate"])
const HOOKS: ReadonlyArray<readonly [string, string]> = [["tool", "execute.before"], ["tool", "execute.after"], ["permission", "evaluate"]]
const WRITE_TOOLS = new Set(["edit", "write", "apply_patch", "patch", "multiedit"])
const READ_TOOLS = new Set(["read"])
// Every tool the guard lets through execute.before (m5): any other name is refused. list, glob and grep walk the file
// system inside the server and may follow links (M2): the floor allows none of them, and neither does the guard.
const KNOWN_TOOLS = new Set(["shell", ...WRITE_TOOLS, ...READ_TOOLS, "webfetch", "websearch"])
const WALKING_ACTIONS = new Set(["list", "glob", "grep"])
const EDIT_ACTIONS = new Set(["edit", "write", "patch", "apply_patch", "multiedit"])
const READ_ACTIONS = new Set(["read", "list", "glob", "grep"])
const REPORT_TOOLS = new Set(["edit", "write"])
const PATH_KEYS = ["filePath", "path", "file_path", "file"]
const PATCH_KEYS = ["patchText", "patch", "input"]
const SHELL_KEYS = new Set(["command", "description", "timeout"])
const PROTECTED_DIRS = new Set([".git", ".opencode"])
const MAX_PENDING = 1000
// How long a tool call waits for the session's lock before it is refused (M3).
const LOCK_WAIT_MS = 300000
// N1: the most call ids a session may use; past it every call of the session is refused (the set is never cleared).
const MAX_CALL_IDS = 100000
// The shells whose quoting the guard's '\'' form holds in (the server's SHELL).
const POSIX_SHELLS = new Set(["bash", "sh"])
// FloorV2's git allow-list (spec 8a, N2): the own git dir's entries, then the common dir's. #234: the launcher no
// longer binds these writable; a git-writing profile writes the private git dir copy (<sandboxRoot>/git) instead, and
// these stay as the rebuild's candidates should a prefix still carry them.
const GIT_WRITABLE_OWN = ["ORIG_HEAD", "COMMIT_EDITMSG", "logs"]
const GIT_WRITABLE_COMMON = ["objects", "logs", "packed-refs"]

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

// The sandbox prefix the floor's shell rules carry: one `<prefix> '...'` form for all of them, of the expected shape
// (checkShape); null when the floor has no shell rule in that form (no shell for this session). The prefix ends at the
// script's name (`lean-worker-shell`) and then carries #334's seccomp redirection (`35< <runDir>/sandbox/seccomp.bpf`),
// which the rules carry too and checkShape takes token by token.
const sandboxPrefix = (rules: Rule[], directory: string, runDir: string): string | null => {
  const prefixes = new Set<string>()
  for (const r of rules) {
    if (r.action !== "shell" || !r.resource.startsWith(BWRAP + " ") && !r.resource.startsWith("/usr/bin/env -i ")) continue
    const at = r.resource.indexOf(WRAP_TAIL + " " + SECCOMP_FD + "< ")
    if (at < 0) throw new Error("a sandboxed shell rule of the floor has no `" + WRAP_TAIL + " " + SECCOMP_FD + "< `")
    const rest = r.resource.slice(at + WRAP_TAIL.length)
    const end = rest.indexOf(" '")
    if (end < 0) throw new Error("a sandboxed shell rule of the floor ends in no quoted pattern")
    prefixes.add(r.resource.slice(0, at + WRAP_TAIL.length) + rest.slice(0, end))
  }
  if (prefixes.size === 0) return null
  if (prefixes.size > 1) throw new Error("the floor's shell rules name more than one sandbox")
  const prefix = [...prefixes][0]
  checkShape(prefix, directory, runDir, rules)
  return prefix
}

const realOrSelf = (p: string): string => { try { return realpathSync(p) } catch { return p } }

const trimSlash = (p: string): string => p.length > 1 ? p.replace(/\/+$/, "") : p
const isDirectory = (p: string): boolean => { try { return statSync(p).isDirectory() } catch { return false } }
const isFile = (p: string): boolean => { try { return lstatSync(p).isFile() } catch { return false } }
const isEmptyFolder = (p: string): boolean => { try { return readdirSync(p).length === 0 } catch { return false } }
const unique = (items: string[]): string[] => [...new Set(items)]

// The git binds FloorV2.AddGitBinds writes for the worktree `wt` (the same rules, read from the same files; HEAD, the
// gitdir file and commondir are read-only in the sandbox, so a tool shell cannot change what is read here): `fixed`
// the masking or read-only binds, `writable` the allow-list entries in order (only those that existed at launch are in
// the prefix, so the prefix's writable binds must be a subsequence of it).
const gitShape = (wt: string, bad: (why: string) => never): { fixed: string[]; writable: string[]; common: string } => {
  const dotGit = wt + "/.git"
  let entry: { isDirectory(): boolean; isFile(): boolean } | null = null
  try { entry = lstatSync(dotGit) } catch (e) {
    if ((e as { code?: unknown })?.code !== "ENOENT") bad(dotGit + " cannot be examined")
  }
  // An empty .git folder (no entry at all; lstat a folder, not a link) counts as absent, as in FloorV2.AddGitBinds:
  // bwrap leaves the mask's mount point in the read-write worktree as such a folder after the first shell call. One
  // that cannot be listed keeps the folder's rules (fail closed).
  if (entry === null || (entry.isDirectory() && isEmptyFolder(dotGit))) return { fixed: ["--tmpfs", dotGit, "--remount-ro", dotGit], writable: [], common: wt }
  if (!entry.isDirectory() && !entry.isFile()) bad(dotGit + " is neither a folder nor a gitdir file")
  const fixed = ["--ro-bind", dotGit, dotGit]
  let gitDir = dotGit
  if (entry.isFile()) {
    const text = readFileSync(dotGit, "utf8").trim()
    if (!text.startsWith("gitdir:")) bad(dotGit + " is not a gitdir file")
    gitDir = trimSlash(resolve(wt, text.slice("gitdir:".length).trim()))
  }
  let common = gitDir
  if (isFile(gitDir + "/commondir")) common = trimSlash(resolve(gitDir, readFileSync(gitDir + "/commondir", "utf8").trim()))
  for (const d of unique([gitDir, common])) if (d !== dotGit) fixed.push("--ro-bind", d, d)
  const writable = [...GIT_WRITABLE_OWN.map((n) => gitDir + "/" + n), ...GIT_WRITABLE_COMMON.map((n) => common + "/" + n)]
  try {
    const head = readFileSync(gitDir + "/HEAD", "utf8").trim()
    const branch = head.startsWith("ref: refs/heads/") ? head.slice("ref: refs/heads/".length) : ""
    if (/^[A-Za-z0-9._/+@=,-]+$/.test(branch) && branch.split("/").every((p) => p !== "" && p !== "." && p !== "..")) {
      writable.push(common + "/refs/heads/" + branch)
    }
  } catch { /* no branch entry, as FloorV2.HeadBranch */ }
  return { fixed, writable: unique(writable), common }
}

// m9: the prefix is rebuilt from the session (its directory and runDir), the v2 home this file lives in, the password
// file the floor names, the uid and the HOME under runDir, and compared token by token with FloorV2.SandboxPrefix's
// order: the fixed head (#238: `env -i` with the allow-list before bwrap; #334: `--seccomp 35` after --unshare-ipc);
// `--bind W W` for the session's directory; the git binds (gitShape), then either the git-copy bind
// (`--bind <runDir>/sandbox/git <runDir>/sandbox/git`, #234: a git-writing profile's worker git writes the private
// copy, and the environment part then carries `--setenv GIT_DIR <copy> --setenv GIT_WORK_TREE <worktree>
// --setenv GIT_OBJECT_DIRECTORY <copy>/objects --setenv GIT_ALTERNATE_OBJECT_DIRECTORIES <real common>/objects`) or
// the git allow-list binds; W/.opencode masked;
// `--bind <runDir>/sandbox/tmp /tmp`, `--bind H H`; /run/user/<uid> masked (required when it exists now); the v2 home
// (as written and real) under a read-only tmpfs with only its .gitconfig shown; the password file's folder (as written
// and real) masked (required when it exists now); then the parts FloorV2 takes from the operator's machine, which the
// guard cannot list itself, each held to a form that cannot uncover anything: protected folders (`--ro-bind P P` or a
// masked P, P under a writable bind and neither at, under nor over a hidden path) and masked sockets
// (`--ro-bind /dev/null S`); last, exactly the environment part (#238: no --unsetenv any more, the cleared head covers
// it; the --setenv pairs, then in copy mode the four git pairs) and the tail (`setpriv`, then the epilogue script, then
// `35< <runDir>/sandbox/seccomp.bpf`, #334).
const checkShape = (prefix: string, directory: string, runDir: string, rules: Rule[]): void => {
  const bad = (why: string): never => { throw new Error("the floor's sandbox prefix is not of the expected shape: " + why) }
  const t = prefix.split(" ")
  let k = 0
  const peek = (offset = 0): string => t[k + offset] ?? ""
  const take = (expected: string, what: string): void => {
    if (t[k] !== expected) bad(`${what}: token ${k} is ${JSON.stringify(t[k] ?? "")}, not ${JSON.stringify(expected)}`)
    k++
  }
  const sameDir = (a: string, b: string): boolean => a === b || realOrSelf(a) === realOrSelf(b)
  for (const h of SANDBOX_HEAD) take(h, "the head")

  // The writable binds: the session's directory, its git binds, its .opencode masked, the run's tmp and HOME.
  take("--bind", "the worktree's bind")
  const wt = peek()
  if (!isAbsolute(wt) || wt !== trimSlash(wt) || !sameDir(wt, trimSlash(resolve(directory)))) bad("the first writable bind is not the session's directory")
  take(wt, "the worktree's bind")
  take(wt, "the worktree's bind")
  const sandboxRoot = join(resolve(runDir), "sandbox")
  const tmp = join(sandboxRoot, "tmp")
  const home = join(sandboxRoot, "home")
  const gitCopyPath = join(sandboxRoot, "git")
  const git = gitShape(wt, bad)
  for (const tok of git.fixed) take(tok, "the worktree's git binds")
  const gitWritable: string[] = []
  let gitDirEnv: string[] = []
  if (peek() === "--bind" && peek(1) === gitCopyPath && peek(2) === gitCopyPath) {
    // #234: the private git dir copy is the only writable git bind; the environment part then leads git there.
    k += 3
    gitDirEnv = ["--setenv", "GIT_DIR", gitCopyPath, "--setenv", "GIT_WORK_TREE", wt,
      "--setenv", "GIT_OBJECT_DIRECTORY", gitCopyPath + "/objects", "--setenv", "GIT_ALTERNATE_OBJECT_DIRECTORIES", git.common + "/objects"]
  } else {
    let next = 0
    while (peek() === "--bind" && peek(2) !== "/tmp") {
      const e = peek(1)
      const at = git.writable.indexOf(e, next)
      if (at < 0 || peek(2) !== e) bad("a writable bind that is not on the git allow-list: " + JSON.stringify(e))
      gitWritable.push(e)
      next = at + 1
      k += 3
    }
  }
  const opencode = wt + "/.opencode"
  for (const tok of ["--tmpfs", opencode, "--remount-ro", opencode]) take(tok, "the worktree's .opencode mask")
  for (const tok of ["--bind", tmp, "/tmp", "--bind", home, home]) take(tok, "the run's tmp and HOME")
  const writable = [wt, ...gitWritable, tmp, home]

  // The hiding mounts.
  if (V2_HOME === null) bad("the guard does not know the v2 home")
  const v2Home = V2_HOME as string
  const realHome = realOrSelf(v2Home)
  const uid = typeof process.getuid === "function" ? process.getuid() : -1
  const runtimeDir = "/run/user/" + uid
  if (peek() === "--tmpfs" && peek(1) === runtimeDir) {
    for (const tok of ["--tmpfs", runtimeDir, "--remount-ro", runtimeDir]) take(tok, "the runtime dir's mask")
  } else if (isDirectory(runtimeDir)) {
    bad(runtimeDir + " is not hidden")
  }
  const homes: string[] = []
  while (homes.length < 2 && peek() === "--tmpfs" && realOrSelf(peek(1)) === realHome && !homes.includes(peek(1))) {
    const h = peek(1)
    k += 2
    const gitConfig = h + "/.gitconfig"
    if (peek() === "--ro-bind" && peek(1) === gitConfig && peek(2) === gitConfig) k += 3
    take("--remount-ro", "the v2 home's mask")
    take(h, "the v2 home's mask")
    homes.push(h)
  }
  if (!homes.includes(realHome)) bad("the v2 home is not hidden")
  const passwordDirs = new Set<string>()
  for (const r of rules) {
    if (r.action !== "read" || r.effect !== "deny" || !isAbsolute(r.resource) || /[*?]/.test(r.resource)) continue
    if (inside(r.resource, v2Home) || inside(r.resource, realHome) || inside(realOrSelf(dirname(r.resource)), realHome)) continue
    passwordDirs.add(dirname(r.resource))
  }
  if (passwordDirs.size === 0) bad("the floor names no password file")
  const passwordForms = new Set([...passwordDirs].flatMap((d) => [d, realOrSelf(d)]))
  const passwordHidden: string[] = []
  while (peek() === "--tmpfs" && passwordForms.has(peek(1)) && peek(2) === "--remount-ro" && peek(3) === peek(1) && !passwordHidden.includes(peek(1))) {
    passwordHidden.push(peek(1))
    k += 4
  }
  for (const d of passwordDirs) {
    if (isDirectory(d) && !passwordHidden.some((h) => realOrSelf(h) === realOrSelf(d))) bad("the password file's folder " + d + " is not hidden")
  }
  const hidden = [v2Home, realHome, runtimeDir, ...passwordForms]
  const touchesHidden = (p: string): boolean => hidden.some((h) => {
    const rp = realOrSelf(p)
    const rh = realOrSelf(h)
    return inside(p, h) || inside(h, p) || inside(rp, rh) || inside(rh, rp)
  })
  const protectable = (p: string): boolean => isAbsolute(p) && p !== "/" && !touchesHidden(p) &&
    writable.some((w) => inside(p, w) || inside(realOrSelf(p), realOrSelf(w)))
  for (;;) {
    if (peek() === "--ro-bind" && peek(1) !== "/dev/null") {
      if (peek(2) !== peek(1) || !protectable(peek(1))) bad("a read-only bind that is not a protected folder over itself: " + JSON.stringify(peek(1)))
      k += 3
    } else if (peek() === "--tmpfs") {
      if (peek(2) !== "--remount-ro" || peek(3) !== peek(1) || !protectable(peek(1))) bad("a mask that is not of a protected folder: " + JSON.stringify(peek(1)))
      k += 4
    } else {
      break
    }
  }
  while (peek() === "--ro-bind" && peek(1) === "/dev/null") {
    if (!isAbsolute(peek(2)) || peek(2) === "/") bad("a masked socket at " + JSON.stringify(peek(2)))
    k += 3
  }

  // #238: the head is started from a cleared environment (`env -i`), so the --unsetenv list of the pre-#238 prefix is
  // gone; a prefix still carrying it is refused. What remains is bwrap's --setenv section, then in copy mode (#234)
  // the four git pairs.
  const env = ["--setenv", "HOME", home, "--setenv", "TMPDIR", "/tmp",
    "--setenv", "XDG_CONFIG_HOME", home + "/.config", "--setenv", "XDG_DATA_HOME", home + "/.local/share",
    "--setenv", "XDG_STATE_HOME", home + "/.local/state", "--setenv", "XDG_CACHE_HOME", home + "/.cache", ...gitDirEnv]
  for (const tok of env) take(tok, "the environment part")
  // #331, #343, #334: exactly the fixed tail (setpriv, then the epilogue script, then the seccomp filter's
  // redirection), token by token; an older end (`-- /bin/bash -c`, or the script without setpriv, or a prefix without
  // the redirection) is refused.
  for (const tok of (WRAP_TAIL + seccompTail(runDir)).trim().split(" ")) take(tok, "the shell and its epilogue")
  if (k !== t.length) bad("tokens after the shell's epilogue")
}

// Whether <runDir>/wrapup.json is there (W1: the launcher wrote it at the line). Any entry of that name counts, a link
// or a folder included, and an answer other than "no such entry" counts too (fail closed).
const wrapUpMarked = (runDir: string): boolean => {
  try {
    lstatSync(join(runDir, "wrapup.json"))
    return true
  } catch (e: any) {
    return e?.code !== "ENOENT"
  }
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
  // W2: metadata.blocked (the launcher's PATCH at the cap); W1 on v2: <runDir>/wrapup.json, the marker the launcher
  // writes at the line, blocks the same way.
  const blocked = (meta.blocked !== undefined && meta.blocked !== null && meta.blocked !== false) || wrapUpMarked(meta.runDir)
  const raw = info?.permissions
  if (!Array.isArray(raw) || raw.length === 0) throw new Error("the session has no permission floor")
  const rules: Rule[] = raw.map((r: any) => {
    if (typeof r?.action !== "string" || typeof r?.resource !== "string" || typeof r?.effect !== "string") throw new Error("a floor rule is not {action, resource, effect}")
    return { action: r.action, resource: r.resource, effect: r.effect }
  })
  return { directory, runDir: meta.runDir, blocked, rules, wrap: sandboxPrefix(rules, directory, meta.runDir) }
}

const isObject = (v: unknown): v is Record<string, any> => v !== null && typeof v === "object" && !Array.isArray(v)
const own = (o: object, key: string): boolean => Object.prototype.hasOwnProperty.call(o, key)

// #277 (the operator's decision, 2026-12-02): whether the call's session is a root opencode 2 orchestrator session,
// which the guard lets through untouched. Read on every call (never cached, so no later metadata change is outlived),
// and true only from a real answer of ctx.session.get: an object whose own id is the call's session id, with no parent
// (parentID, parentId and parent each absent or null: 2.4.2's Session.Info leaves parentID out on a root session; a
// child inherits its parent's metadata and so is never passed), whose metadata is an object with own keys role
// "orchestrator" and handoff an absolute string, and no runDir key at all, own or inherited (I4: an orchestrator carries
// handoff instead of runDir; a session with both is a worker's shape and stays guarded). Any other answer, a throw, or a missing ctx.session.get is false: the caller then goes on to the
// worker path, which fails closed on what it cannot read. Never throws.
const passThrough = async (ctx: any, sessionID: unknown): Promise<boolean> => {
  try {
    if (typeof sessionID !== "string" || sessionID === "") return false
    const api = ctx?.session
    if (typeof api?.get !== "function") return false
    let answer: any
    try { answer = await api.get({ sessionID }) } catch { answer = await api.get(sessionID) }
    const info = isObject(answer?.data) ? answer.data : answer
    if (!isObject(info) || !own(info, "id") || info.id !== sessionID) return false
    // Any non-null parent field refuses, whatever its name (parentID in 2.4.2; parentId or parent if a version renames it).
    for (const key of ["parentID", "parentId", "parent"]) if (info[key] !== undefined && info[key] !== null) return false
    const meta = info.metadata
    if (!isObject(meta)) return false
    // `in`, not an own-key check: an inherited runDir refuses too.
    if ("runDir" in meta) return false
    if (!own(meta, "role") || !own(meta, "handoff")) return false
    return meta.role === "orchestrator" && typeof meta.handoff === "string" && meta.handoff !== "" && isAbsolute(meta.handoff)
  } catch {
    return false
  }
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

// A simple command of the model's command; `nested` when a substitution or subshell was taken out of it (its text no
// longer shows what bash puts there).
type Piece = { text: string; nested: boolean }

// Splits a command into its simple commands (see the header); null when a quote or bracket does not close.
const splitCommands = (cmd: string): Piece[] | null => {
  const pieces: Piece[] = []
  const frames: { kind: "cmd" | "dq"; close: string }[] = [{ kind: "cmd", close: "" }]
  const bufs: string[] = [""]
  const nested: boolean[] = [false]
  const flush = (): void => {
    const t = bufs[bufs.length - 1].trim()
    if (t !== "") pieces.push({ text: t, nested: nested[nested.length - 1] })
    bufs[bufs.length - 1] = ""
    nested[nested.length - 1] = false
  }
  const add = (s: string): void => { bufs[bufs.length - 1] += s }
  const open = (close: string): void => {
    nested[nested.length - 1] = true
    frames.push({ kind: "cmd", close })
    bufs.push("")
    nested.push(false)
  }
  const n = cmd.length
  let i = 0
  // Auto-review 1: whether the token just consumed is an unquoted, unescaped `>` or `<` operator character, kept as
  // the tokenizer's own state; the character before `i` is never looked at (in `\>&`, the `>` is escaped and `&` is a
  // command separator, as bash reads it).
  let redirect = ""
  while (i < n) {
    const c = cmd[i]
    const top = frames[frames.length - 1]
    const lastOp = redirect
    redirect = ""
    if (top.kind === "dq") {
      if (c === "\\" && i + 1 < n) { add(cmd.slice(i, i + 2)); i += 2; continue }
      if (c === '"') { frames.pop(); add(c); i++; continue }
      if (c === "$" && cmd[i + 1] === "(") { add("$"); open(")"); i += 2; continue }
      if (c === "`") { open("`"); i++; continue }
      add(c); i++; continue
    }
    if (top.close !== "" && c === top.close) { flush(); bufs.pop(); nested.pop(); frames.pop(); i++; continue }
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
    // `>&`, `<&`, `&>` and `>|` are redirections, not separators; the character after an operator character is read
    // raw, as bash does (an escape or a quote there ends the operator).
    if (c === "&" && (lastOp === ">" || lastOp === "<" || cmd[i + 1] === ">")) { add(c); i++; continue }
    if (c === "|" && lastOp === ">") { add(c); i++; continue }
    if (c === ";" || c === "&" || c === "|" || c === "\n") { flush(); i++; continue }
    if (c === ">" || c === "<") redirect = c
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
    const r = spawnSync(BWRAP, ["--new-session", "--unshare-pid", "--as-pid-1", "--ro-bind", "/", "/", "--dev", "/dev", "--proc", "/proc", "--", ...PID1_DEATH_SIGNAL, "/bin/true"],
      { timeout: 10000, stdio: "ignore", env: {} })
    return r.status === 0
  } catch {
    return false
  }
}

// Auto-review 3 and 4: the search commands a profile's Glob and Grep allow, by the name bash runs, and a positive
// allow-list of each one's options (by how many values each takes; "opt" a long option whose value comes only after
// `=`). Any other option is refused, however it was quoted or escaped: a long option only by its full name (no
// abbreviation, so no prefix can expand to an option outside the list), a short cluster letter by letter (a letter
// that takes a value ends the cluster; the value is the rest, or the next argument). find takes no abbreviation: its
// primaries match exactly. What is on none of the lists (find's -exec, -execdir, -ok, -okdir, -delete, -fprint*, -fls,
// -H/-L/-P/-D/-O; rg's --pre, --pre-glob, -z/--search-zip, --hostname-bin, --ignore-file, --type-add, every
// abbreviation; grep's --exclude-from, every abbreviation) is refused.
const SEARCH_TOOLS: Record<string, string> = { find: "find", rg: "rg", grep: "grep", egrep: "grep", fgrep: "grep" }
type Arity = 0 | 1 | "opt"
type OptionSet = { shorts: Record<string, Arity>; longs: Record<string, Arity> }
const arities = (none: string[], one: string[], opt: string[] = []): Record<string, Arity> => {
  const r: Record<string, Arity> = Object.create(null)
  for (const k of none) r[k] = 0
  for (const k of one) r[k] = 1
  for (const k of opt) r[k] = "opt"
  return r
}
const FIND_PRIMARIES = arities(
  ["-print", "-print0", "-ls", "-true", "-false", "-empty", "-readable", "-writable", "-executable", "-prune", "-quit",
    "-not", "-and", "-or", "-a", "-o", "-depth", "-mount", "-xdev", "-noleaf", "-daystart", "-nouser", "-nogroup"],
  ["-name", "-iname", "-path", "-ipath", "-wholename", "-iwholename", "-regex", "-iregex", "-regextype", "-lname",
    "-ilname", "-type", "-xtype", "-size", "-mtime", "-mmin", "-atime", "-amin", "-ctime", "-cmin", "-used", "-newer",
    "-anewer", "-cnewer", "-maxdepth", "-mindepth", "-perm", "-user", "-group", "-uid", "-gid", "-links", "-inum",
    "-samefile", "-fstype", "-printf"])
const SEARCH_OPTIONS: Record<string, OptionSet> = {
  rg: {
    shorts: arities([..."isSFPwxvclnNHIoULaqu0.bhV"], [..."egtTABCmdfEMjr"]),
    longs: arities(
      ["--ignore-case", "--case-sensitive", "--smart-case", "--fixed-strings", "--pcre2", "--word-regexp",
        "--line-regexp", "--invert-match", "--count", "--count-matches", "--files-with-matches", "--files-without-match",
        "--files", "--line-number", "--no-line-number", "--with-filename", "--no-filename", "--only-matching",
        "--multiline", "--multiline-dotall", "--follow", "--text", "--quiet", "--hidden", "--no-hidden", "--no-ignore",
        "--no-ignore-vcs", "--no-ignore-dot", "--no-ignore-parent", "--no-ignore-global", "--no-ignore-exclude",
        "--no-ignore-files", "--unrestricted", "--heading", "--no-heading", "--column", "--no-column", "--null",
        "--json", "--trim", "--vimgrep", "--no-messages", "--type-list", "--byte-offset", "--crlf", "--no-config",
        "--stats", "--one-file-system", "--help", "--version"],
      ["--regexp", "--file", "--glob", "--iglob", "--type", "--type-not", "--after-context", "--before-context",
        "--context", "--max-count", "--max-depth", "--max-filesize", "--encoding", "--max-columns", "--threads",
        "--replace", "--sort", "--sortr", "--color", "--engine", "--context-separator", "--path-separator"]),
  },
  grep: {
    shorts: arities([..."iywxvclLnhHoqsFEGPrRaIZzTbUV0123456789"], [..."efABCmdD"]),
    longs: arities(
      ["--ignore-case", "--no-ignore-case", "--word-regexp", "--line-regexp", "--invert-match", "--count",
        "--files-with-matches", "--files-without-match", "--line-number", "--no-filename", "--with-filename",
        "--only-matching", "--quiet", "--silent", "--no-messages", "--fixed-strings", "--extended-regexp",
        "--basic-regexp", "--perl-regexp", "--recursive", "--dereference-recursive", "--text", "--null", "--null-data",
        "--initial-tab", "--byte-offset", "--binary", "--line-buffered", "--help", "--version"],
      ["--regexp", "--file", "--after-context", "--before-context", "--context", "--max-count", "--include",
        "--exclude", "--exclude-dir", "--label", "--binary-files", "--devices", "--directories"],
      ["--color", "--colour"]),
  },
}
const ASSIGNMENT_WORD = /^[A-Za-z_][A-Za-z0-9_]*=/
// Auto-review 6: RIPGREP_CONFIG_PATH as a word (export, unset, read, declare -x NAME, a `-v NAME` value) or an
// assignment (`NAME=`, `NAME+=`, also as an argument of export/declare/typeset/readonly/local/env), and in the raw text
// any assignment of it.
const RIPGREP_ENV_WORD = /^RIPGREP_CONFIG_PATH(?:\+?=|$)/
const RIPGREP_ENV_TEXT = /RIPGREP_CONFIG_PATH\s*\+?=/
const GLOB_CHARS = new Set(["*", "?", "["])

// `piece` as bash splits it into words (quote removal, escapes, a redirection and its target dropped, a comment ended),
// with the first construct the parser does not model: `$` (any expansion, $'..' and $".." included) or a backtick
// outside single quotes, an unquoted `{` in a word (brace expansion), a word whose unquoted glob could expand to a flag
// (its text before the glob is empty or starts with `-`: write ./*.c, not *.c), a heredoc or here-string, an unquoted
// operator character the splitter should have taken, an unterminated quote.
const argvOf = (piece: string): { words: string[]; problem: string | null } => {
  const words: string[] = []
  let problem: string | null = null
  const note = (why: string): void => { if (problem === null) problem = why }
  let cur = ""
  let inWord = false
  let allDigits = true
  let brace = false
  let globPrefix: string | null = null
  let dropNext = false
  const end = (): void => {
    if (!inWord) return
    if (brace && cur !== "{") note("brace expansion")
    if (globPrefix !== null && (globPrefix === "" || globPrefix.startsWith("-"))) {
      note(`the glob ${JSON.stringify(cur)} could expand to a flag (start it with ./)`)
    }
    if (dropNext) dropNext = false
    else words.push(cur)
    cur = ""
    inWord = false
    allDigits = true
    brace = false
    globPrefix = null
  }
  const literal = (s: string, quoted: boolean): void => {
    inWord = true
    if (quoted || !/^[0-9]$/.test(s)) allDigits = false
    cur += s
  }
  const n = piece.length
  let i = 0
  while (i < n) {
    const c = piece[i]
    if (c === " " || c === "\t" || c === "\n") { end(); i++; continue }
    if (c === "#" && !inWord) break
    if (c === "'") {
      const j = piece.indexOf("'", i + 1)
      if (j < 0) { note("an unterminated quote"); break }
      literal(piece.slice(i + 1, j), true)
      if (j === i + 1) inWord = true
      i = j + 1
      continue
    }
    if (c === '"') {
      let j = i + 1
      let text = ""
      while (j < n && piece[j] !== '"') {
        if (piece[j] === "\\" && j + 1 < n) {
          const e = piece[j + 1]
          if (e === "$" || e === "`" || e === '"' || e === "\\") text += e
          else if (e !== "\n") text += "\\" + e
          j += 2
          continue
        }
        if (piece[j] === "$" || piece[j] === "`") note("an expansion in double quotes")
        text += piece[j]
        j++
      }
      if (j >= n) { note("an unterminated quote"); break }
      literal(text, true)
      inWord = true
      i = j + 1
      continue
    }
    if (c === "\\") {
      if (i + 1 >= n) { note("a trailing backslash"); break }
      if (piece[i + 1] !== "\n") literal(piece[i + 1], true)
      i += 2
      continue
    }
    if (c === "$" || c === "`") { note(c === "$" ? "`$` (an expansion)" : "a backtick"); literal(c, false); i++; continue }
    if (c === "<" || c === ">" || (c === "&" && piece[i + 1] === ">")) {
      // A redirection: a word of digits right before it is its fd; the operator, then its target word, are dropped.
      if (inWord && allDigits) { cur = ""; inWord = false; allDigits = true; brace = false; globPrefix = null } else end()
      let j = i
      while (j < n && (piece[j] === "<" || piece[j] === ">" || piece[j] === "&" || piece[j] === "|")) j++
      const op = piece.slice(i, j)
      if (op.includes("<<")) note("a heredoc or here-string")
      if (op.includes("|") && op !== ">|") note("an operator " + JSON.stringify(op))
      dropNext = true
      i = j
      while (i < n && (piece[i] === " " || piece[i] === "\t")) i++
      if (i >= n) note("a redirection without a target")
      continue
    }
    if (c === "&" || c === "|" || c === ";" || c === "(" || c === ")") { note("an operator " + JSON.stringify(c)); literal(c, false); i++; continue }
    if (c === "{") brace = true
    if (GLOB_CHARS.has(c) && globPrefix === null) globPrefix = cur
    literal(c, false)
    i++
  }
  end()
  return { words, problem }
}

// Auto-review 3 and 4: why a find, rg or grep in `piece` is refused (see SEARCH_OPTIONS and argvOf), or null. Every word whose
// name is a search tool's is checked, with the words after it, so a wrapper before it (`time`, `nice`, `xargs`) does
// not hide it. A -f/--file pattern file of grep or rg must lie in the worktree; a relative one only when no piece of
// the command changes the directory.
const searchRefusal = (piece: Piece, session: Session, changesDir: boolean): string | null => {
  const { words, problem } = argvOf(piece.text)
  const at: Array<[number, string]> = []
  words.forEach((w, k) => { const tool = SEARCH_TOOLS[basename(w)]; if (tool !== undefined) at.push([k, tool]) })
  if (at.length === 0) return null
  const name = words[at[0][0]]
  if (piece.nested) return `${name} with a command or process substitution in it is refused (the guard cannot see the arguments it would get)`
  if (problem !== null) return `${name} with ${problem} is refused (the guard parses search commands as bash does and does not model that)`
  const patternFile = (p: string): string | null => {
    if (p === "-") return null
    if (changesDir && !isAbsolute(p)) return `a relative ${name} -f pattern file in a command that changes the directory is refused`
    const outside = pathsRefusal(false, [p], session)
    return outside === null ? null : `${name} -f ${outside}`
  }
  const outside = (a: string, tool: string): string =>
    `${JSON.stringify(a)} is not an option a search command may use here (${tool} takes only the options on the guard's allow-list, each by its full name)`
  for (const [k, tool] of at) {
    // An assignment in the same simple command configures the tool outside its argv (rg reads RIPGREP_CONFIG_PATH).
    const assignment = words.slice(0, k).find((w) => ASSIGNMENT_WORD.test(w))
    if (assignment !== undefined) return `${JSON.stringify(assignment)} before ${tool} is refused (an environment variable can give a search command options the guard does not see)`
    const args = words.slice(k + 1)
    // Auto-review 6: rg reads a config file named by RIPGREP_CONFIG_PATH, which an earlier piece, `export`, `declare`
    // or the server's own environment may set; `--no-config` as its first option makes it read none, whatever the
    // environment holds. The model's text must carry it (the floor's rg rules start `rg --no-config`, so both agree).
    if (tool === "rg" && args[0] !== "--no-config") {
      return `${words[k]} without --no-config as its first option is refused (write \`rg --no-config …\`: rg would otherwise read options from RIPGREP_CONFIG_PATH)`
    }
    if (tool === "find") {
      // find's expression: every word starting with `-` is a primary (or a leading option), matched exactly; the
      // values a primary takes are skipped; paths and ( ) ! , pass.
      for (let j = 0; j < args.length; j++) {
        const a = args[j]
        if (!a.startsWith("-")) continue
        const arity = FIND_PRIMARIES[a]
        if (arity === undefined) return outside(a, tool)
        if (arity === 1) j++
      }
      continue
    }
    const set = SEARCH_OPTIONS[tool]
    for (let j = 0; j < args.length; j++) {
      const a = args[j]
      if (a === "--") break
      if (!a.startsWith("-") || a === "-") continue
      if (a.startsWith("--")) {
        const eq = a.indexOf("=")
        const name = eq < 0 ? a : a.slice(0, eq)
        const arity = set.longs[name]
        if (arity === undefined || (arity === 0 && eq >= 0)) return outside(a, tool)
        let value: string | null = null
        if (eq >= 0) value = a.slice(eq + 1)
        else if (arity === 1) { value = args[j + 1] ?? ""; j++ }
        if (name === "--file" && value !== null) {
          const why = patternFile(value)
          if (why !== null) return why
        }
        continue
      }
      for (let m = 1; m < a.length; m++) {
        const ch = a[m]
        const arity = set.shorts[ch]
        if (arity === undefined) return outside(`-${ch}`, tool) + ` (in ${JSON.stringify(a)})`
        if (arity === 0) continue
        let value: string
        if (m + 1 < a.length) value = a.slice(m + 1)
        else { value = args[j + 1] ?? ""; j++ }
        if (ch === "f") {
          const why = patternFile(value)
          if (why !== null) return why
        }
        break
      }
    }
  }
  return null
}

// The server's SHELL must be bash or sh (the guard's '\'' quoting is POSIX); null when it is.
const shellEnvRefusal = (): string | null => {
  const shell = process.env.SHELL
  if (typeof shell !== "string" || !isAbsolute(shell)) return "the server's SHELL is not an absolute path, so the guard's quoting cannot be relied on (the unit sets SHELL=/bin/bash)"
  if (!POSIX_SHELLS.has(basename(shell))) return `the server's SHELL is ${shell}, not bash or sh, so the guard's quoting cannot be relied on (the unit sets SHELL=/bin/bash)`
  return null
}

// Why the model's shell command is refused, or null.
const shellRefusal = (command: string, session: Session): string | null => {
  if (!bwrapRuns) return "the tool-shell sandbox (" + BWRAP + ") does not run on this machine, so no shell command runs"
  if (session.wrap === null) return "this run's floor allows no shell command"
  const shellEnv = shellEnvRefusal()
  if (shellEnv !== null) return shellEnv
  // m1: no C0 control character but tab and newline, no DEL, no C1 (a terminal in line mode could edit the prefix).
  if (/[\u0000-\u0008\u000b-\u001f\u007f-\u009f]/.test(command)) return "the command holds a control character"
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
    for (const form of new Set([piece.text, piece.text.replace(ASSIGNMENTS, "")])) {
      if (form === "") continue
      // The floor gives every allowed pattern as an ask (M1): only an ask here is allowed, a deny or no match is not.
      if (effectOf(session.rules, "shell", session.wrap + " " + quote(form)) !== "ask") {
        return `${JSON.stringify(form)} is not allowed by this run's profile`
      }
    }
  }
  // Auto-review 6, the second belt (the first is rg's required --no-config): RIPGREP_CONFIG_PATH may not be named as a
  // variable anywhere in the command, in any piece: a plain or `+=` assignment, `export`, `declare`, `typeset`,
  // `readonly`, `local`, `env NAME=...`, `unset`, `read`. Checked on the raw text and on every piece's words after
  // quote removal (`RIPGREP_"CONFIG"_PATH=x`).
  if (RIPGREP_ENV_TEXT.test(command)) return "naming RIPGREP_CONFIG_PATH as a variable is refused (it would give rg options the guard does not see)"
  for (const piece of pieces) {
    const named = argvOf(piece.text).words.find((w) => RIPGREP_ENV_WORD.test(w))
    if (named !== undefined) return `${JSON.stringify(named)} is refused (RIPGREP_CONFIG_PATH would give rg options the guard does not see)`
  }
  // Auto-review 3: the search commands' runner flags, parsed as bash parses them (the floor's globs read only the text).
  const changesDir = pieces.some((p) => argvOf(p.text).words.some((w) => w === "cd" || w === "pushd" || w === "popd"))
  for (const piece of pieces) {
    const why = searchRefusal(piece, session, changesDir)
    if (why !== null) return why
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
  return pathsRefusal(write, paths, session)
}

// Each path, as written and as its real path, must lie in the worktree; a write's not in a .git or .opencode folder.
const pathsRefusal = (write: boolean, paths: string[], session: Session): string | null => {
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

// W2: an external_directory resource the report write needs while blocked (the run dir lies outside the worktree): the
// run dir itself, its "<dir>/*" or "<dir>/**" pattern, or the report, each compared by real path; nothing else.
const reportFolder = (resource: string, runDir: string, report: string): boolean => {
  if (!isAbsolute(resource)) return false
  const bare = resource.endsWith("/**") ? resource.slice(0, -3) : resource.endsWith("/*") ? resource.slice(0, -2) : resource
  if (bare.includes("*") || bare.includes("?")) return false
  const real = realOf(bare)
  return real === report || real === realOf(runDir)
}

const isReportWrite = (tool: string, input: any, session: Session): boolean => {
  if (!REPORT_TOOLS.has(tool)) return false
  const paths = pathsOf(tool, input)
  const report = realOf(join(session.runDir, "report.md"))
  return paths.length === 1 && realOf(resolve(session.directory, paths[0])) === report
}

// M3: one tool call at a time per session. execute.before takes the session's lock and execute.after releases it, as
// does every failure path the guard sees (a throw in before, a deny in evaluate for a call it knows, the call's
// session.tool.failed/success event); a call that cannot take the lock within LOCK_WAIT_MS is refused. So no tool shell
// runs while a server-side file tool checks and uses its paths (the prefix's epilogue kills whatever a shell left
// running when its command ends, and its exit as the namespace's pid 1, --as-pid-1, then tears the namespace down;
// #331, WRAP_TAIL).
// N1: the lock is held by a token (a guard-wide counter), never by a call id, so only the release of that token frees it.
type Lock = { holder: number | null; waiters: Array<() => boolean> }

const makeLocks = () => {
  const locks = new Map<string, Lock>()
  let counter = 0
  // The token the lock was taken with, or null when the wait timed out.
  const acquire = (sessionID: string): Promise<number | null> => new Promise<number | null>((done) => {
    const token = ++counter
    let lock = locks.get(sessionID)
    if (lock === undefined) { lock = { holder: null, waiters: [] }; locks.set(sessionID, lock) }
    const l = lock
    if (l.holder === null) { l.holder = token; return done(token) }
    let settled = false
    const wake = (): boolean => {
      if (settled || l.holder !== null) return false
      settled = true
      l.holder = token
      clearTimeout(timer)
      done(token)
      return true
    }
    const timer = setTimeout(() => {
      if (settled) return
      settled = true
      l.waiters = l.waiters.filter((w) => w !== wake)
      done(null)
    }, LOCK_WAIT_MS)
    l.waiters.push(wake)
  })
  const release = (sessionID: string, token: number): void => {
    const l = locks.get(sessionID)
    if (l === undefined || l.holder !== token) return
    l.holder = null
    while (l.waiters.length > 0) { const w = l.waiters.shift() as () => boolean; if (w()) break }
  }
  return { acquire, release }
}

// The key of a call in the guard's maps: its session and its id.
const callKey = (sessionID: string, callID: string): string => sessionID + "\u0000" + callID

// The call id of a hook's argument: execute.before's `id` (HX-M7-plugin-api a); null when there is none.
const callIdOf = (call: any): string | null => {
  for (const v of [call?.id, call?.callID, call?.toolCallID]) if (typeof v === "string" && v !== "") return v
  return null
}

// The call ids an evaluate request may carry: its source's string fields and callID-like fields (which one 2.4.2 sets
// is not measured; only an exact match with a text the guard issued for that id raises an ask, so a wrong one refuses).
const requestCallIds = (request: any): string[] => {
  const ids: string[] = []
  const source = request?.source
  if (typeof source === "string") ids.push(source)
  else if (source !== null && typeof source === "object") for (const v of Object.values(source)) if (typeof v === "string") ids.push(v)
  for (const v of [request?.callID, request?.toolCallID]) if (typeof v === "string") ids.push(v)
  return ids
}

const setup = async (ctx: any) => {
  bwrapRuns = checkBwrap()
  let evaluateActive = false
  const pending = new Map<string, string>()
  // M1: the exact wrapped text execute.before produced for a call (by callKey), used once by evaluate, and deleted on
  // the call's first release as well (N1).
  const issued = new Map<string, string>()
  const locks = makeLocks()
  // N1: the lock token each call holds (by callKey), deleted on its first release; and every call id each session used.
  const held = new Map<string, number>()
  const used = new Map<string, Set<string>>()
  // Review round 3, F1: the calls (by callKey) whose execute.before is waiting for the lock, and the sessions in which a
  // call id came again while its first call was waiting or running. A tainted session refuses every later call at
  // once and evaluate denies all its shell resources: the duplicate's own end event (which carries the same id) may
  // release the original's lock early, and nothing may then run beside the original.
  const waiting = new Set<string>()
  const tainted = new Set<string>()

  // The call's end (execute.after, its end event, a deny in evaluate, a throw in before): its own token is released and
  // its mapping and recorded text deleted, once; a second release of the same call finds nothing.
  const releaseCall = (sessionID: string, callID: string): void => {
    const key = callKey(sessionID, callID)
    issued.delete(key)
    const token = held.get(key)
    if (token === undefined) return
    held.delete(key)
    locks.release(sessionID, token)
  }

  const before = async (call: any): Promise<void> => {
    // #277: a root orchestrator session passes untouched: no id taken, no lock, no check, no rewrite.
    if (await passThrough(ctx, call?.sessionID)) return
    const tool = String(call?.tool ?? "")
    const sessionID = String(call?.sessionID ?? "")
    const callID = callIdOf(call)
    if (callID === null) throw new Error(PREFIX + "the call carries no id, so the guard cannot follow it")
    const key = callKey(sessionID, callID)
    // F1: every check that refuses a call for its id or its session runs before the lock is waited for, so a refused
    // call never waits, never times out and never holds a token. Its end event (same id) can only reach the token of
    // the original call with that id; when that call is still waiting or running, the session is tainted first.
    if (tainted.has(sessionID)) {
      throw new Error(PREFIX + "a call id of this session came again while its first call was in flight; every further tool call of the session is refused")
    }
    let ids = used.get(sessionID)
    if (ids === undefined) { ids = new Set<string>(); used.set(sessionID, ids) }
    if (ids.has(callID)) {
      if (held.has(key) || waiting.has(key)) tainted.add(sessionID)
      throw new Error(PREFIX + `the call id ${JSON.stringify(callID)} was used before in this session; the guard follows calls by id, so a reused one is refused`)
    }
    if (ids.size >= MAX_CALL_IDS) {
      throw new Error(PREFIX + `this session has made ${MAX_CALL_IDS} tool calls, the most the guard follows; every further call is refused`)
    }
    // The id is taken before the wait, so a second call with it, arriving while this one waits, is refused at once.
    ids.add(callID)
    waiting.add(key)
    let token: number | null
    try { token = await locks.acquire(sessionID) } finally { waiting.delete(key) }
    // A timed-out wait holds no token and sets no mapping: its end event finds nothing to release (the lock's holder is
    // matched by token in locks.release, never by id).
    if (token === null) {
      throw new Error(PREFIX + `another tool call of this session held it for ${LOCK_WAIT_MS / 1000} s; tool calls run one at a time`)
    }
    if (tainted.has(sessionID)) {
      locks.release(sessionID, token)
      throw new Error(PREFIX + "a call id of this session came again while its first call was in flight; every further tool call of the session is refused")
    }
    held.set(key, token)
    try {
      await checkCall(tool, sessionID, callID, call)
    } catch (e) {
      releaseCall(sessionID, callID)
      throw e
    }
  }

  const checkCall = async (tool: string, sessionID: string, callID: string, call: any): Promise<void> => {
    let session: Session
    try { session = await readSession(ctx, sessionID) } catch (e) {
      throw new Error(PREFIX + "the session cannot be read, so every tool is refused (" + message(e) + ")")
    }
    const input = call?.input ?? {}
    if (session.blocked) {
      if (isReportWrite(tool, input, session)) return
      throw new Error(PREFIX + "the run is blocked: only <runDir>/report.md may be written")
    }
    if (!KNOWN_TOOLS.has(tool)) throw new Error(PREFIX + `the tool ${JSON.stringify(tool)} is not one the guard knows, so it is refused`)
    if (tool === "shell") {
      if (typeof input.command !== "string") throw new Error(PREFIX + "the shell call has no command")
      const extra = Object.keys(input).filter((k) => !SHELL_KEYS.has(k))
      if (!evaluateActive) throw new Error(PREFIX + "the guard's evaluate hook is not registered, so no shell command can be allowed")
      const refusal = extra.length > 0 ? `the shell call has fields the guard does not know (${extra.join(", ")})` : shellRefusal(input.command, session)
      const kept: Record<string, unknown> = {}
      if (typeof input.description === "string") kept.description = input.description
      if (typeof input.timeout === "number") kept.timeout = input.timeout
      if (refusal === null) {
        const text = session.wrap + " " + quote(input.command)
        if (issued.size >= MAX_PENDING) throw new Error(PREFIX + "too many shell calls are waiting for their evaluation")
        issued.set(callKey(sessionID, callID), text)
        call.input = { ...kept, command: text }
        return
      }
      const marker = REFUSED + quote(refusal)
      if (pending.size >= MAX_PENDING) pending.clear()
      pending.set(marker, refusal)
      call.input = { ...kept, command: marker }
      return
    }
    if (WRITE_TOOLS.has(tool) || READ_TOOLS.has(tool)) {
      const refusal = pathRefusal(tool, input, session)
      if (refusal !== null) throw new Error(PREFIX + refusal)
    }
  }

  const after = async (call: any): Promise<void> => {
    // #277: nothing to release or forget for a pass-through session (its execute.before took nothing). Should its
    // metadata change while a guarded call runs, the lock it holds stays taken: a later guarded call then waits and is
    // refused (closed), and the call's end event still releases it.
    if (await passThrough(ctx, call?.sessionID)) return
    const callID = callIdOf(call)
    if (callID === null) return
    releaseCall(String(call?.sessionID ?? ""), callID)
  }

  const evaluate = async (request: any): Promise<void> => {
    // #277: a root orchestrator session's request keeps the effect the server gave it (no allow, no deny).
    if (await passThrough(ctx, request?.sessionID)) return
    const sessionID = String(request?.sessionID ?? "")
    const ids = requestCallIds(request)
    const deny = (why: string): void => {
      request.effect = "deny"
      request.message = PREFIX + why
      // The call will fail: release the lock taken by the call this request names (its own token only, once).
      for (const id of ids) if (held.has(callKey(sessionID, id))) releaseCall(sessionID, id)
    }
    // F1: a tainted session runs no further shell command, an in-flight one's request included.
    if (tainted.has(sessionID) && String(request?.action ?? "") === "shell") {
      return deny("a call id of this session came again while its first call was in flight; every shell command of the session is refused")
    }
    let session: Session
    try { session = await readSession(ctx, sessionID) } catch (e) {
      return deny("the session cannot be read, so every tool is refused (" + message(e) + ")")
    }
    const action = String(request?.action ?? "")
    const resources: string[] = Array.isArray(request?.resources) ? request.resources.map(String) : []
    if (session.blocked) {
      const report = realOf(join(session.runDir, "report.md"))
      const ok = (REPORT_TOOLS.has(action) && resources.length > 0 && resources.every((r) => realOf(resolve(session.directory, r)) === report))
        || (action === "external_directory" && resources.length > 0 && resources.every((r) => reportFolder(r, session.runDir, report)))
      if (!ok) deny("the run is blocked: only <runDir>/report.md may be written")
      return
    }
    if (WALKING_ACTIONS.has(action)) return deny(`${action} walks the file system outside the sandbox and is never allowed; search with a shell command`)
    if (action === "shell") {
      for (const r of resources) {
        if (r.startsWith(REFUSED)) {
          const why = pending.get(r)
          pending.delete(r)
          return deny(why ?? "the guard refused this command")
        }
      }
    }
    for (const r of resources) {
      if (effectOf(session.rules, action, r) === "deny") return deny(`the floor denies ${action} ${r}`)
    }
    if (action === "shell") {
      // M1: raise the floor's ask to allow only for the exact text this process issued for this call, once.
      const id = ids.find((k) => issued.has(callKey(sessionID, k)))
      const text = id === undefined ? undefined : issued.get(callKey(sessionID, id))
      if (id !== undefined) issued.delete(callKey(sessionID, id))
      if (text === undefined || resources.length === 0 || resources.some((r) => r !== text)) {
        return deny("a shell command the guard did not issue for this call is refused (only the guard's own sandboxed text runs)")
      }
      if (effectOf(session.rules, "shell", text) !== "ask") return deny("the floor does not allow this command")
      request.effect = "allow"
      return
    }
    // m5: a file action's resources, keyed by action whatever the tool's name, must lie in the worktree (real path too).
    if (EDIT_ACTIONS.has(action) || READ_ACTIONS.has(action)) {
      const refusal = pathsRefusal(EDIT_ACTIONS.has(action), resources, session)
      if (refusal !== null) return deny(refusal)
    }
  }

  // The lock's release on a call's end event too (execute.after may not run for a call that failed before it).
  const follow = async (): Promise<void> => {
    const subscribe = ctx?.event?.subscribe
    if (typeof subscribe !== "function") return
    try {
      for await (const event of subscribe.call(ctx.event, {})) {
        const type = String(event?.type ?? "")
        if (type !== "session.tool.failed" && type !== "session.tool.success") continue
        const data = event?.data ?? event?.properties ?? event
        const id = typeof data?.id === "string" ? data.id : null
        const sessionID = typeof data?.sessionID === "string" ? data.sessionID : null
        if (id === null || sessionID === null) continue
        releaseCall(sessionID, id)
      }
    } catch {
      // The stream ended: execute.after and the lock's timeout remain.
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
      register.call(target, name, name === "execute.after" ? after : before)
    }
  }
  void follow()
  return {}
}

export default { id: "lean-worker-guard", setup }
