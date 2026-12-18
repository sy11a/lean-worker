// The explicit permission floor of an opencode 2 worker session (spec P1, P2, section 8a; plan section 9) and the
// tool-shell sandbox it pins. The floor is the create body's ordered `permissions` array of {action, resource, effect}
// (Permission.Ruleset of 2.4.2, later rules win), built from the same profile inputs as v1's
// OpencodeRuntime.Permissions: first a `*` deny, then the allows, then the denies. No default is relied on.
//
// Shell: a tool shell runs under the server (HX-M7-tool-env), so the guard (lean-worker-guard) rewrites every shell
// command into `<Sandbox prefix> '<the model's command>'` in execute.before, and 2.4.2 evaluates the floor on that
// rewritten text (HX-M7-plugin-api b2). The floor's shell rules are therefore written in that wrapped form, and the
// floor holds **no shell allow at all**: each allowed pattern of the profile becomes `{shell, "<prefix> '<pattern>'",
// ask}`. Only the guard's permission.hook("evaluate") raises an ask to allow, and only for the exact text its own
// execute.before produced for that call in the same process (keyed by the call id, used once). Without the guard every
// shell call is an ask, which the run client rejects; a prefix the model typed itself is never in the guard's set, so
// the belt denies it. The floor sees the whole command as one quoted word, so it cannot split a compound command; the
// guard does that on the model's command itself, evaluating each simple command against these same rules (see
// lean-worker-guard/index.ts). Every v1 shell deny is also kept in its raw form, as its twin, v1's project plugin deny
// `*.opencode/plugin*` included (#236).
//
// Worktree tools (#239): 2.4.2 offers `opencode_worktree_remove` to the model, and its permission request is
// `{edit, [<the worktree's path>]}` — the path relative to the location when the worktree sits at or under it, the
// absolute path otherwise (HX-239-worktree-remove; vt2 measured both the key and the inertness of a `tool.use` deny).
// The tool removes only a worktree in 2.4.2's own saved inventory, and the only base its tools create worktrees under
// is the loader default `<data>/worktree/<project id>` under the v2 home (a config `worktree.directory` would move it:
// V3 refuses that key, and the project config is switched off), so every worktree the model can create and remove
// (`worktree_create` names a worktree, never a directory) sits there, and the removal's out-of-location request
// carries the absolute path as its resource: the floor denies that base for every edit-like action (AddFileDenies) and
// so refuses it alone. The `{tool.use, <name>, deny}` rules the 2026-12-07 ruling added were measured inert (vt2:
// 2.4.2 never evaluates a session ruleset's `tool.use` entries against a tool call) and stay only as a harmless belt;
// WorktreeActions stays as a redundant belt. A worktree the API created at an explicit directory — a route only a
// holder of the
// server password can create, which a model does not hold — is not refusable by any rule: an in-location request is a
// plain `edit` on a path, the same shape as a file edit (HX-239-worktree-remove pins this limit). The guard's
// execute.before refusal of a tool it does not know is the second belt, and the launcher runs a worker only after
// GET /api/plugin lists the guard active for the session's location (V2WorkerChecks, V2Client.RunAsync).
//
// #238: the sandbox head is started from a cleared environment (`env -i` with SandboxEnvironment's allow-list), so
// neither a tool shell nor bwrap's pid 1 holds the provider keys or the unit's other variables; the server's git pins
// are set back explicitly. #348: with the head cleared, none of bash's other start-up inputs from the server's
// environment reach either bash of the sandbox — no exported function (BASH_FUNC_*; a BASH_FUNC_kill would otherwise
// override the epilogue's kill -KILL -1), no SHELLOPTS/BASHOPTS, no PS4+xtrace — so the issue's --clearenv shape is
// not needed; the guard's shape check pins this allow-list exactly, token by token, so a widened one is refused.
//
// #334: bwrap runs every tool shell under a seccomp-bpf filter (SandboxPaths.Seccomp, `--seccomp 35` and the tail's
// shell redirection) that checks the architecture first (anything but AUDIT_ARCH_X86_64/AUDIT_ARCH_AARCH64 gets
// EPERM, so an emulation table cannot bypass the numbers; on x86_64 the x32 numbers are denied too) and then denies
// `ptrace` and `process_vm_writev`, so a tool shell cannot clear pid 1's parent-death signal and the abort/timeout
// kill keeps working. The launch also refuses when the kernel's Yama ptrace_scope is below 1 or missing
// (V2WorkerChecks.PtraceScopeProblem): the route that writes pid 1's memory (/proc/1/mem) without any ptrace syscall.
//
// #234: a profile whose git is writable no longer binds an allow-list writable; worker git writes a private GIT_DIR
// copy under the run dir (SandboxPaths.GitCopy, CreateGitCopy), reading the real objects through
// GIT_ALTERNATE_OBJECT_DIRECTORIES, and the launcher imports the copy's objects and the branch ref after the run
// (GitImport) with the pinned config. The real git dir stays read-only in every mode.
//
// Search: 2.4.2's server-side grep, glob and list tools walk the file system inside the server, unsandboxed, and may
// follow links (v1's ripgrep calls do), so the floor allows none of them. A profile's Glob and Grep become sandboxed
// shell rules (`find`, `rg --no-config --files`; `rg --no-config`, `grep`: rg only with `--no-config` as its first
// option, so it reads no config file whatever the environment holds, auto-review 6) with the search tools' command
// runners denied (`find -exec`, `-execdir`, `-ok`, `-okdir`, `-delete`, `-fprint*`, `-fls`; `rg --pre`,
// `--hostname-bin`, `--search-zip`, and a `RIPGREP_CONFIG_PATH=` assignment). These globs read the text as written, so a quoted or escaped flag passes them:
// they are the second belt. The first is the guard, which parses every find, rg and grep piece into argv as bash does
// and allows only the options on its allow-list (auto-review 4), however they are quoted.
//
// Files: the read, edit and write tools run inside the server, not in the sandbox, so the floor covers them as a class:
// every edit-like action is denied .git, .opencode (its plugin folders included), the whole v2 home; every read-like and
// edit-like action is denied both service.json files and the password file; external_directory is denied outright.
// Patterns are given relative (v1's form) and absolute (as written and as the real path), since which form 2.4.2 hands
// the evaluation is not measured; a deny on an action name 2.4.2 does not use is inert, so every candidate name is
// denied. The guard adds a real-path check on every file action's resources and serialises a session's tool calls (a
// symlink swapped in by a parallel tool shell cannot lead a server-side edit or read out of the worktree).

using System.Globalization;
using System.Text.Json.Nodes;

namespace LeanWorker;

internal static class FloorV2
{
    /// <summary>
    /// The bubblewrap binary the guard runs every tool shell through: a fixed path, never looked up on PATH.
    /// </summary>
    public const string BwrapPath = "/usr/bin/bwrap";

    /// <summary>
    /// #238: the <c>env</c> that starts the sandbox head from a cleared environment (<c>env -i</c> with an
    /// allow-list): a fixed path, never looked up on PATH.
    /// </summary>
    public const string EnvPath = "/usr/bin/env";

    /// <summary>
    /// #334: the file descriptor number the shell opens the seccomp filter on for bwrap's <c>--seccomp</c>
    /// (<c>35&lt;&lt;runDir&gt;/sandbox/seccomp.bpf&gt;</c> in the prefix's tail; bash's redirection, the server's
    /// <c>SHELL</c> is pinned to bash).
    /// </summary>
    public const int SeccompFd = 35;

    /// <summary>
    /// #238: the allow-list <c>env -i</c> starts the sandbox head with — everything else of the server's
    /// environment (the provider keys, the unit's other variables) never reaches bwrap, its pid 1 or a tool shell:
    /// the model may run <c>env</c> or read <c>/proc/1/environ</c> and see only this list. The server's git pins
    /// (spec 8a, <see cref="V2Home.ServerGitPins"/>) are set back explicitly (<c>GIT_CONFIG_NOSYSTEM</c>, then
    /// <c>GIT_CONFIG_COUNT</c> and one <c>GIT_CONFIG_KEY_n</c>/<c>GIT_CONFIG_VALUE_n</c> pair per pin, the empty
    /// <c>core.fsmonitor</c> value included), as is <c>GIT_CONFIG_GLOBAL</c> = the v2 home's checked
    /// <c>.gitconfig</c> (shown read-only in the sandbox), and a fixed <c>PATH</c> and <c>SHELL</c>. The prefix's
    /// own <c>--setenv</c> section (<c>HOME</c>, <c>TMPDIR</c>, the XDG folders) is applied by bwrap on top.
    /// </summary>
    public static string[] SandboxEnvironment(string v2Home)
    {
        ArgumentNullException.ThrowIfNull(v2Home);
        List<string> a =
        [
            "PATH=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin",
            "SHELL=" + UnitText.ServerShell,
            "GIT_CONFIG_NOSYSTEM=1",
        ];
        a.Add("GIT_CONFIG_COUNT=" + V2Home.ServerGitPins.Count.ToString(CultureInfo.InvariantCulture));
        for (int n = 0; n < V2Home.ServerGitPins.Count; n++)
        {
            a.Add("GIT_CONFIG_KEY_" + n.ToString(CultureInfo.InvariantCulture) + "=" + V2Home.ServerGitPins[n].Key);
            a.Add("GIT_CONFIG_VALUE_" + n.ToString(CultureInfo.InvariantCulture) + "=" + V2Home.ServerGitPins[n].Value);
        }

        a.Add(V2Home.GitConfigGlobalVariable + "=" + Path.Combine(v2Home, PluginPins.GitConfigName));
        return [.. a];
    }

    /// <summary>
    /// The shell bwrap runs, after <see cref="PidOneDeathSignal"/>
    /// (<c>/bin/bash -c '&lt;ShellScript&gt;' &lt;ShellScriptName&gt; '&lt;command&gt;'</c>).
    /// </summary>
    public const string InnerShell = "/bin/bash";

    /// <summary>
    /// #343: what bwrap runs as the sandbox's pid 1 before the outer script: <c>setpriv --pdeathsig KILL</c> arms pid 1's
    /// parent-death signal against the outer bwrap (one thread for its whole life) and execs the outer script, so pid 1
    /// is still the outer script. It replaces bwrap's <c>--die-with-parent</c>, which also armed the signal on the outer
    /// bwrap against the <em>thread</em> of <c>opencode-pty</c> that spawned it: when that short-lived thread exited
    /// after bwrap had armed it (a slow start under host load), the outer bwrap was SIGKILLed during the sandbox's setup,
    /// 2.4.2 reported <c>Exit code: 137 (SIGKILL)</c> for a command that went on to run, orphaned, with nothing above it.
    /// Residual: an outer bwrap killed before setpriv arms the signal (bwrap's setup, setpriv's exec) still leaves pid 1
    /// unarmed; the window existed before and is slightly longer by setpriv's exec, and nothing here can close it.
    /// </summary>
    public static readonly string[] PidOneDeathSignal = ["/usr/bin/setpriv", "--pdeathsig", "KILL"];

    /// <summary>
    /// #334: the seccomp-bpf filter every tool shell runs under (bwrap <c>--seccomp <see cref="SeccompFd"/></c>), as
    /// bwrap expects it: the raw bytes of a classic-BPF program (an array of 8-byte <c>sock_filter</c> instructions,
    /// host endianness), which bwrap reads whole from the descriptor and installs over the sandbox's processes. The
    /// program is the canonical two-stage shape: it loads <c>seccomp_data.arch</c> (offset 4) and returns
    /// <c>ERRNO(EPERM)</c> for anything that is neither <c>AUDIT_ARCH_X86_64</c> nor <c>AUDIT_ARCH_AARCH64</c> — a
    /// syscall that arrives through an emulation table (IA32's <c>int 0x80</c>, nr 26 and 348) carries another
    /// architecture and is denied before any number is compared, so the number tables cannot be bypassed — then
    /// each stage loads the syscall number (<c>seccomp_data.nr</c>, offset 0) and denies
    /// <c>ptrace</c> (the abort/timeout route rests on pid 1's parent-death signal, which a tool shell could clear:
    /// #334) and <c>process_vm_writev</c> (the same-memory writes ptrace would allow) with <c>ERRNO(EPERM)</c> — the
    /// X64 stage also every number at or above <c>0x40000000</c> (the x32 table): 101 and 311 on X64, 117 and 271 on
    /// Arm64 (the asm-generic table) — and returns <c>ALLOW</c> for every other call of the branch's architecture.
    /// Fourteen instructions (offsets 0-13), every jump forward and in range, the program ending on a <c>ret</c>
    /// (bwrap's contract). A machine of neither architecture refuses the launch (fail closed, <see cref="SeccompMachine"/>).
    /// A host that cannot install the filter (no seccomp, an old bwrap) fails the bwrap call itself, so the launch
    /// probe (<see cref="V2WorkerChecks.RunsSandbox"/>) refuses and every tool shell fails: closed. The second route,
    /// writing pid 1's memory (<c>/proc/1/mem</c>) without a ptrace syscall, is closed by the kernel's Yama
    /// <c>ptrace_scope</c>: the launch refuses when it is below 1 or the file is missing
    /// (<see cref="V2WorkerChecks.PtraceScopeProblem"/>).
    /// </summary>
    public static byte[] SeccompFilter()
    {
        SeccompMachine();
        // AUDIT_ARCH_X86_64 and AUDIT_ARCH_AARCH64 (linux/audit.h): the elf machine id | 64BIT | LE.
        const uint x64 = 0xC000003Eu;
        const uint arm64 = 0xC00000B7u;
        const uint x32 = 0x40000000u;  // X32_SYSCALL_BIT: the x32 table's numbers begin here (X64 branch only).
        const ushort ld = 0x20;        // BPF_LD | BPF_W | BPF_ABS
        const ushort jeq = 0x15;       // BPF_JMP | BPF_JEQ | BPF_K
        const ushort jge = 0x35;       // BPF_JMP | BPF_JGE | BPF_K
        const ushort ret = 0x06;       // BPF_RET | BPF_K
        const uint allow = 0x7fff0000;
        const uint errnoEperm = 0x00050001;
        const uint x64Ptrace = 101u;
        const uint x64Writev = 311u;
        const uint arm64Ptrace = 117u;
        const uint arm64Writev = 271u;
        (ushort code, byte jt, byte jf, uint k)[] program =
        [
            // Head: the architecture decides the number table; nothing else passes. (jt/jf are relative to the
            // instruction after the jump: target = index + 1 + offset.)
            (ld, 0, 0, 4),                 // 0: A = seccomp_data.arch (offset 4)
            (jeq, 2, 0, x64),              // 1: AUDIT_ARCH_X86_64? yes -> 4 (the X64 stage), no -> 2
            (jeq, 6, 0, arm64),            // 2: AUDIT_ARCH_AARCH64? yes -> 9 (the Arm64 stage), no -> 3
            (ret, 0, 0, errnoEperm),       // 3: another architecture: EPERM (no emulation table bypasses the denies)
            // The X64 stage: the syscall number is loaded here, before it is compared.
            (ld, 0, 0, 0),                 // 4: A = seccomp_data.nr (offset 0)
            (jge, 7, 0, x32),              // 5: nr >= 0x40000000 (x32) -> 13: EPERM
            (jeq, 6, 0, x64Ptrace),        // 6: ptrace -> 13: EPERM
            (jeq, 5, 0, x64Writev),        // 7: process_vm_writev -> 13: EPERM
            (ret, 0, 0, allow),            // 8: every other call of the X64 architecture: allow
            // The Arm64 stage: its own table (the asm-generic numbers).
            (ld, 0, 0, 0),                 // 9: A = seccomp_data.nr
            (jeq, 2, 0, arm64Ptrace),      // 10: ptrace -> 13: EPERM
            (jeq, 1, 0, arm64Writev),      // 11: process_vm_writev -> 13: EPERM
            (ret, 0, 0, allow),            // 12: every other call of the Arm64 architecture: allow
            (ret, 0, 0, errnoEperm),       // 13: deny: EPERM (both stages' shared target)
        ];
        byte[] bytes = new byte[program.Length * 8];
        for (int i = 0; i < program.Length; i++)
        {
            (ushort code, byte jt, byte jf, uint k) = program[i];
            int at = i * 8;
            bytes[at] = (byte)code;
            bytes[at + 1] = (byte)(code >> 8);
            bytes[at + 2] = jt;
            bytes[at + 3] = jf;
            bytes[at + 4] = (byte)k;
            bytes[at + 5] = (byte)(k >> 8);
            bytes[at + 6] = (byte)(k >> 16);
            bytes[at + 7] = (byte)(k >> 24);
        }

        return bytes;
    }

    /// <summary>
    /// The filter is written for X64 and Arm64 sandboxes; any other machine's architecture refuses the launch (fail
    /// closed, <see cref="SeccompFilter"/>), as before.
    /// </summary>
    private static void SeccompMachine()
    {
        _ = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture switch
        {
            System.Runtime.InteropServices.Architecture.X64 or System.Runtime.InteropServices.Architecture.Arm64 => true,
            _ => throw new LaunchException($"no seccomp filter is known for {System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture}, so the tool-shell sandbox cannot deny ptrace (#334)"),
        };
    }

    /// <summary>
    /// #334: writes the seccomp filter (<see cref="SeccompFilter"/>) to <see cref="SandboxPaths.Seccomp"/> (mode
    /// 0644, overwritten at every launch), so the sandbox prefix's shell redirection
    /// <c>35&lt;</c> can hand it to bwrap. An existing entry of the path (a crashed run's, or a link planted there) is
    /// removed first, never followed. A failure refuses (exit 2).
    /// </summary>
    public static void WriteSeccompFilter(SandboxPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        string file = Checked(Path.GetFullPath(paths.Seccomp), "the seccomp filter file");
        try
        {
            Directory.CreateDirectory(paths.Root);
            if (PluginPins.Entry(file) is not null)
            {
                File.Delete(file);
            }

            File.WriteAllBytes(file, SeccompFilter());
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new LaunchException($"cannot write the seccomp filter {ContextLine.Escape(file)} (#334): {ContextLine.Escape(ex.Message)}");
        }
    }

    /// <summary>
    /// #331: the fixed outer script every tool shell runs, the model's command its <c>$1</c> (still one single-quoted
    /// word after the prefix). It runs the command in a child bash, so an <c>exit</c> or <c>exec</c> there, or a signal
    /// that kills it, ends only the child; then it keeps the command's status, sends SIGKILL to every other process of
    /// the pid namespace (<c>kill -1</c> reaches all but pid 1 and the caller) and exits with that status. With
    /// <c>--as-pid-1</c> the outer script is itself the namespace's pid 1: the kernel drops a SIGKILL sent to it from
    /// inside the namespace (<c>kill -KILL $PPID</c> or the command's own <c>kill -KILL -1</c> leave it running, the
    /// epilogue still runs), and its exit kills every process left in the namespace. So a background process a command
    /// left running no longer outlives the call. The timeout or abort route (the outer bwrap killed) rests on pid 1's
    /// parent-death signal (<see cref="PidOneDeathSignal"/>, #343). A tool shell's <c>$$</c> is 2 and its <c>$PPID</c> 1. The <c>kill</c> runs with its
    /// stderr closed (<c>2&gt;&amp;-</c>), not sent to <c>/dev/null</c>: a command could replace <c>/dev/null</c> in a
    /// writable <c>/dev</c> with a FIFO, and opening it would block pid 1 in the epilogue. The script holds no <c>'</c>,
    /// <c>?</c>, <c>*</c> or backslash, so the floor's wildcard reads it literally (<c>${PIPESTATUS[0]}</c> stands for
    /// <c>$?</c>). The guard holds the same text (WRAP_TAIL).
    /// </summary>
    public const string ShellScript = "/bin/bash -c \"$1\"; s=${PIPESTATUS[0]}; kill -KILL -1 2>&-; exit $s";

    /// <summary>
    /// The outer script's <c>$0</c>, after <see cref="ShellScript"/>.
    /// </summary>
    public const string ShellScriptName = "lean-worker-shell";

    /// <summary>
    /// 2.4.2's shell action (HX-M7-session-config).
    /// </summary>
    public const string ShellAction = "shell";

    /// <summary>
    /// The effect of every allowed shell pattern: an ask, which only the guard's <c>evaluate</c> raises to allow (for the
    /// exact text its own <c>execute.before</c> produced); without the guard the run client rejects it.
    /// </summary>
    public const string ShellEffect = "ask";

    public const string ExternalDirectory = "external_directory";

    /// <summary>
    /// Every action name a writing file tool may evaluate as (2.4.2's names other than <c>shell</c> are not measured;
    /// a deny on an unused name is inert, an allow is only given for the names of <see cref="_toolActions"/>).
    /// </summary>
    public static readonly string[] EditActions = ["edit", "write", "patch", "apply_patch", "multiedit"];

    /// <summary>
    /// Every action name a reading file tool may evaluate as.
    /// </summary>
    public static readonly string[] ReadActions = ["read", "list", "glob", "grep"];

    /// <summary>
    /// The server-side actions that walk the file system (and may follow links out of the worktree): never allowed
    /// (spec P1), until a harness case measures that 2.4.2 does not follow links.
    /// </summary>
    public static readonly string[] WalkingActions = ["list", "glob", "grep"];

    /// <summary>
    /// #239, a redundant belt that changes no decision: action names guessed for 2.4.2's worktree tools, each denied
    /// for every resource after every allow. Measured (HX-239-worktree-remove): 2.4.2's
    /// <c>opencode_worktree_remove</c> asks <c>edit</c> on the worktree's path, so these denies match nothing; no allow
    /// or ask names any of them either, so the floor's first rule <c>{*, *, deny}</c> already denies them. Kept as a
    /// belt. The floor's refusal of the removal route a model can reach is the scoped edit deny of
    /// <see cref="AddFileDenies"/> (the worktree base under the v2 home); the guard's <c>execute.before</c> refusal of
    /// a tool it does not know is the second.
    /// </summary>
    public static readonly string[] WorktreeActions = ["worktree", "worktree*", "opencode_worktree_remove", "opencode_worktree*"];

    /// <summary>
    /// #239: the worktree tools 2.4.2 offers the model, denied at the level a rule names a tool itself
    /// (<see cref="PolicyAction"/>). <b>Measured inert</b> (vt2, GuardMeasureCases.HX_239_worktree_remove_floorAsync
    /// (b), guard unloaded: the call still evaluated <c>edit</c> to <c>allow</c> and removed the worktree): 2.4.2 never
    /// evaluates a session ruleset's <c>tool.use</c> entries against a tool call, and its tool-offer filter hides a
    /// tool only when the action's rules carry no effect but <c>deny</c>, which would deny every edit. The 2026-12-07
    /// ruling added these rules as the floor's refusal; they refuse nothing and are kept only as a harmless belt (the
    /// measuring case names them). What the floor does instead is the scoped edit deny of <see cref="AddFileDenies"/>
    /// (the worktree base under the v2 home).
    /// </summary>
    public static readonly string[] WorktreeTools = ["opencode_worktree_remove", "opencode_worktree*"];

    /// <summary>
    /// #239: the policy action a rule names a tool by (the <c>policies</c> entry's <c>action: "tool.use"</c>,
    /// Config.InfoEncoded of 2.4.2's openapi.json). Measured inert against a tool call, as <see cref="WorktreeTools"/>
    /// is; the config's <c>policies</c> key refuses again since vf5 (V3).
    /// </summary>
    public const string PolicyAction = "tool.use";

    /// <summary>
    /// #236: v1's deny of every shell command naming a project plugin folder (<c>.opencode/plugin</c>, <c>plugins</c>;
    /// <see cref="OpencodeRuntime.ProjectPluginDeny"/>), kept raw and wrapped like every other shell deny, so the floor
    /// and the guard (each simple command, wrapped) refuse a tool shell's <c>sub/.opencode/plugin</c> by text. A list,
    /// not a boundary: the boundary is the server's project-config switch (#287, <c>V2Home.ProjectConfigSwitches</c>).
    /// </summary>
    public const string ProjectPluginDeny = OpencodeRuntime.ProjectPluginDeny;

    // ProjectPluginDeny as a profile deny entry, appended after the profile's own (its key holds no ":*", so it is kept
    // as written).
    private const string ProjectPluginDenyEntry = "Bash(" + ProjectPluginDeny + ")";

    // The tool sockets on disk that the read-only root would leave connectable (spec 8a, stated limits): each one that
    // exists and is not a folder or a regular file is masked with /dev/null. Paths under the user's home are relative.
    private static readonly string[] _knownSockets =
    [
        "/run/docker.sock", "/var/run/docker.sock", "/run/podman/podman.sock", "/run/containerd/containerd.sock",
        "/run/containerd/containerd.sock.ttrpc", "/run/snapd.socket", "/run/snapd-snap.socket", "/run/dbus/system_bus_socket",
        "/run/libvirt/libvirt-sock", "/run/libvirt/virtqemud-sock", "/run/libvirt/libvirt-sock-ro",
        "~/.docker/run/docker.sock", "~/.docker/desktop/docker.sock", "~/.colima/default/docker.sock", "~/.rd/docker.sock",
    ];

    // The user's folders a writable bind must never make writable (spec 8a): systemd and session start-up, opencode v1's
    // folders (ThisUsersV1Folders) and the lean-worker config directory (runtime.json, which names the v2 home and the
    // password file). Relative to the user's home.
    private static readonly string[] _protectedHomeFolders = [".config/systemd", ".config/environment.d", ".config/autostart"];

    // Claude Code tool names (the profile vocabulary) -> opencode 2 actions; v1's map with bash -> shell, and the write
    // tool's own name besides edit. Glob and Grep are not here: they become sandboxed shell rules (_searchCommands).
    private static readonly Dictionary<string, string[]> _toolActions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Read"] = ["read"],
        ["Edit"] = ["edit", "apply_patch"],
        ["Write"] = ["edit", "write"],
        ["Bash"] = [ShellAction],
        ["WebFetch"] = ["webfetch"],
        ["WebSearch"] = ["websearch"],
    };

    // A profile's search tools as shell patterns run in the sandbox (M2), and the command runners of those commands,
    // denied after every allow.
    private static readonly Dictionary<string, string[]> _searchCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Glob"] = ["find", "find *", "rg --no-config --files", "rg --no-config --files *"],
        ["Grep"] = ["rg --no-config", "rg --no-config *", "grep", "grep *"],
    };

    // Auto-review 4: the guard holds a positive allow-list of each search tool's options; a glob cannot say "only these
    // options", so the second belt denies, by text, the options outside it that run a program, write a file or read
    // options from elsewhere, as far as a glob reaches (a long name anywhere in the command; not a short cluster such as
    // rg's `-iz`, nor a quoted or escaped spelling, which only the guard sees).
    private static readonly string[] _searchDenies =
    [
        "find *-exec*", "find *-ok*", "find *-delete*", "find *-fprint*", "find *-fls*",
        "rg *--pre*", "rg *--hostname-bin*", "rg *--search-zip*",
        "RIPGREP_CONFIG_PATH=*", "* RIPGREP_CONFIG_PATH=*",
    ];

    // git subcommands that do not write the repository (v1's profiles allow only these); any other allowed git command,
    // or a bypass profile, makes git writable in the sandbox (#234: through the private git dir copy, not the allow-list).
    private static readonly string[] _readOnlyGit = ["git diff", "git status", "git log", "git show", "git blame", "git rev-parse", "git ls-files", "git grep"];

    /// <summary>
    /// The folders of the git allow-list (spec 8a): the git dir's <c>logs</c> and the common dir's <c>objects</c> and
    /// <c>logs</c>. A symlink under them is a launch-level error after the run (git outside the sandbox follows it when it
    /// writes a reflog line or a loose object), and the git-status pass is skipped (LaunchRun). #234: these folders are
    /// no longer writable binds — a git-writing profile writes the private git dir copy — and the scan over them stays
    /// as the after-run check of the read-only real dirs.
    /// </summary>
    public static readonly string[] GitWritableFolders = ["logs", "objects"];

    /// <summary>
    /// The floor of a worker session of <paramref name="spec"/> in <paramref name="paths"/> (see the file's header).
    /// A path that cannot stand in a rule or in the sandbox prefix is a <see cref="LaunchException"/> (exit 2).
    /// </summary>
    public static JsonArray Build(RunSpec spec, SandboxPaths paths)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(paths);
        JsonArray rules = [Rule("*", "*", "deny")];
        bool shell = false;
        List<string> searches = [];
        foreach (string tool in spec.Tools)
        {
            if (_searchCommands.TryGetValue(tool, out string[]? commands))
            {
                shell = true;
                searches.AddRange(commands);
                continue;
            }

            if (!_toolActions.TryGetValue(tool, out string[]? actions))
            {
                throw new LaunchException($"tool '{ContextLine.Escape(tool)}' has no opencode equivalent");
            }

            foreach (string action in actions)
            {
                shell |= action is ShellAction;
                if (action is not ShellAction && !rules.Any(r => Is(r, action, "*", "allow")))
                {
                    rules.Add(Rule(action, "*", "allow"));
                }
            }
        }

        string? prefix = shell ? SandboxPrefix(spec, paths) : null;
        if (prefix is not null)
        {
            AddShellAsks(spec, searches, prefix, rules);
        }

        rules.Add(Rule(ExternalDirectory, "*", "deny"));
        AddActionDenies(rules);

        AddShellDenies(spec.Denied.Append(ProjectPluginDenyEntry), prefix, rules);
        if (prefix is not null && searches.Count > 0)
        {
            foreach (string deny in _searchDenies)
            {
                rules.Add(Rule(ShellAction, deny, "deny"));
                rules.Add(Rule(ShellAction, Wrapped(prefix, deny), "deny"));
            }
        }

        AddFileDenies(paths, rules);
        return rules;
    }

    /// <summary>
    /// The floor's action denies, appended after every allow (later rules win): the walking server-side actions (spec
    /// P1), the worktree action names (a redundant belt, #239) and the worktree tools at the policy level
    /// (<see cref="PolicyAction"/>) — the ruling's belt, <b>measured inert</b> (vt2: 2.4.2 never evaluates a session
    /// ruleset's <c>tool.use</c> entries against a tool call) and kept as a harmless belt only; the floor's refusal of
    /// the removal route a model can reach is the scoped edit deny in <see cref="AddFileDenies"/>.
    /// </summary>
    private static void AddActionDenies(JsonArray rules)
    {
        foreach (string action in WalkingActions.Concat(WorktreeActions))
        {
            rules.Add(Rule(action, "*", "deny"));
        }

        foreach (string tool in WorktreeTools)
        {
            rules.Add(Rule(PolicyAction, tool, "deny"));
        }
    }

    /// <summary>
    /// A floor rule's resource for the shell pattern <paramref name="pattern"/> under <paramref name="prefix"/>: the
    /// wrapped form the guard writes, <c>&lt;prefix&gt; '&lt;pattern&gt;'</c> with each <c>'</c> written <c>'\''</c>.
    /// </summary>
    public static string Wrapped(string prefix, string pattern) => prefix + " " + Quote(pattern);

    /// <summary>
    /// <paramref name="text"/> as one single-quoted shell word.
    /// </summary>
    public static string Quote(string text) => "'" + text.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    /// <summary>
    /// Whether the sandbox runs git-copy mode (#234): in bypass mode, or when the profile allows a git command
    /// other than the read-only ones (<see cref="_readOnlyGit"/>).
    /// </summary>
    public static bool GitWritable(RunSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        return spec.PermissionMode is "bypassPermissions" || spec.Allowed.Select(p => Inner(p)).Any(inner => inner is not null && WritesGit(inner));
    }

    private static bool WritesGit(string inner)
    {
        bool git = inner is "git" || inner.StartsWith("git ", StringComparison.Ordinal) || inner.StartsWith("git:", StringComparison.Ordinal)
                   || inner.StartsWith("git*", StringComparison.Ordinal);
        return git && !_readOnlyGit.Any(r => string.Equals(inner, r, StringComparison.Ordinal) || inner.StartsWith(r + " ", StringComparison.Ordinal)
                                             || inner.StartsWith(r + ":", StringComparison.Ordinal));
    }

    /// <summary>
    /// The bwrap invocation every tool shell of the session runs in, up to and including
    /// <c>-- /usr/bin/setpriv --pdeathsig KILL /bin/bash -c '&lt;ShellScript&gt;' lean-worker-shell</c> (<see cref="ShellScript"/>,
    /// #331; <see cref="PidOneDeathSignal"/>, #343) (spec section 8a), in this order: #238, the head started from a
    /// cleared environment — <c>/usr/bin/env -i</c> with <see cref="SandboxEnvironment"/>'s allow-list before
    /// <see cref="BwrapPath"/>, so neither a tool shell nor bwrap's pid 1 holds the provider keys or the unit's other
    /// variables, the server's git pins set back explicitly — then a new session, a new pid namespace
    /// with its own /proc (no other process's environ, cmdline or mem, nothing outside to ptrace or pidfd_getfd) whose
    /// pid 1 is the outer script (<c>--as-pid-1</c>, #331) and dies with the outer bwrap (no <c>--die-with-parent</c>,
    /// #343), and a new IPC namespace; <c>--seccomp <see cref="SeccompFd"/></c> (#334: the filter the tail's shell
    /// redirection opens on <see cref="SandboxPaths.Seccomp"/>, the architecture check first and then
    /// <c>ptrace</c> and <c>process_vm_writev</c> denied inside the sandbox); a
    /// read-only root and /sys; then the writable binds: the worktree (its <c>.git</c> read-only, or an empty read-only
    /// folder when absent; its git dir and common dir read-only but for the git-copy bind when
    /// <see cref="GitWritable"/> and the copy was made (<see cref="GitCopySource"/>, #234); its <c>.opencode</c> an
    /// empty read-only tmpfs), the per-run /tmp and the per-run HOME; then, after every writable
    /// bind so none can uncover them: <c>/run/user/&lt;uid&gt;</c> hidden, the v2 home hidden under an empty read-only
    /// tmpfs (only its <c>.gitconfig</c> identity shown, read-only), the password file's folder hidden likewise, the
    /// protected user folders a writable bind holds bound read-only again, and the known sockets masked; the
    /// environment section (<c>HOME</c>, <c>TMPDIR</c>, the XDG folders; in git-copy mode <c>GIT_DIR</c> = the private
    /// copy, <c>GIT_WORK_TREE</c> = the worktree and <c>GIT_OBJECT_DIRECTORY</c>/<c>GIT_ALTERNATE_OBJECT_DIRECTORIES</c>
    /// the copy's objects and the real ones, so worker git writes the copy while the real git dir stays read-only);
    /// and the tail, pid 1's start and the script, then the shell redirection that opens the seccomp filter:
    /// <c>35&lt;&lt;runDir&gt;/sandbox/seccomp.bpf&gt;</c>. The launch refuses a worktree or the private git dir copy
    /// under /tmp, which the per-run /tmp bind covers after them (<see cref="RefuseTmpHidden"/>, #397).
    /// </summary>
    public static string SandboxPrefix(RunSpec spec, SandboxPaths paths)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(paths);
        string worktree = Checked(Path.TrimEndingDirectorySeparator(Path.GetFullPath(paths.Worktree)), "the worktree");
        string home = Checked(Path.TrimEndingDirectorySeparator(Path.GetFullPath(paths.V2Home)), "the v2 home");
        string passwordDir = Checked(Path.TrimEndingDirectorySeparator(Path.GetDirectoryName(Path.GetFullPath(paths.PasswordFile))!), "the password file's folder");
        string tmp = Checked(Path.TrimEndingDirectorySeparator(Path.GetFullPath(paths.Tmp)), "the run's sandbox tmp");
        string shellHome = Checked(Path.TrimEndingDirectorySeparator(Path.GetFullPath(paths.Home)), "the run's sandbox HOME");
        string seccomp = Checked(Path.GetFullPath(paths.Seccomp), "the seccomp filter file");
        string runtimeDir = "/run/user/" + paths.Uid.ToString(CultureInfo.InvariantCulture);
        GitCopySource? copy = GitWritable(spec) ? GitCopyOf(worktree) : null;
        string? gitCopy = copy is null ? null : Checked(Path.GetFullPath(paths.GitCopy), "the private git dir copy");
        RefuseTmpHidden(worktree, gitCopy);
        List<string> a =
        [
            EnvPath, "-i", .. SandboxEnvironment(home),
            BwrapPath, "--new-session", "--unshare-pid", "--as-pid-1", "--unshare-ipc",
            "--seccomp", SeccompFd.ToString(CultureInfo.InvariantCulture),
            "--ro-bind", "/", "/", "--dev", "/dev", "--proc", "/proc", "--ro-bind", "/sys", "/sys",
        ];

        // The writable binds (each one is checked against every hidden or protected path below).
        List<string> writable = [worktree, tmp, shellHome];
        a.AddRange(["--bind", worktree, worktree]);
        AddGitBinds(worktree, gitCopy, a, writable);
        string opencode = Path.Combine(worktree, ".opencode");
        a.AddRange(["--tmpfs", opencode, "--remount-ro", opencode]);
        a.AddRange(["--bind", tmp, "/tmp", "--bind", shellHome, shellHome]);

        List<string> hidden = [.. Distinct(home, ResolvedPath.Of(home)), .. Distinct(passwordDir, ResolvedPath.Of(passwordDir)), runtimeDir];
        List<string> protectedFolders = ProtectedFolders();
        RefuseOverlaps(worktree, writable, hidden, protectedFolders);
        AddHiding(a, home, passwordDir, runtimeDir, protectedFolders, writable);
        a.AddRange(["--setenv", "HOME", shellHome, "--setenv", "TMPDIR", "/tmp"]);
        a.AddRange(["--setenv", "XDG_CONFIG_HOME", shellHome + "/.config", "--setenv", "XDG_DATA_HOME", shellHome + "/.local/share"]);
        a.AddRange(["--setenv", "XDG_STATE_HOME", shellHome + "/.local/state", "--setenv", "XDG_CACHE_HOME", shellHome + "/.cache"]);
        if (copy is { } made && gitCopy is not null)
        {
            // #234: worker git writes the private copy; the real git dir stays read-only, its objects are read through
            // the alternates (the unit clears both variables for the server; they are set here on purpose). After the
            // XDG pairs, where the guard's shape check takes them.
            a.AddRange(["--setenv", "GIT_DIR", gitCopy, "--setenv", "GIT_WORK_TREE", worktree]);
            a.AddRange(["--setenv", "GIT_OBJECT_DIRECTORY", Checked(Path.Combine(gitCopy, "objects"), "the private git dir's objects"),
                "--setenv", "GIT_ALTERNATE_OBJECT_DIRECTORIES", Checked(Path.Combine(made.Common, "objects"), "the real objects dir"),]);
        }

        a.Add("--");
        a.AddRange(PidOneDeathSignal);
        a.AddRange([InnerShell, "-c", Quote(ShellScript), ShellScriptName]);
        // #334: the shell opens the seccomp filter on the fd bwrap's --seccomp reads (a bash redirection; SHELL is
        // pinned to bash). A missing filter file fails the command (closed).
        a.Add(SeccompFd.ToString(CultureInfo.InvariantCulture) + "<");
        a.Add(seccomp);
        return string.Join(' ', a);
    }

    /// <summary>
    /// #397: the per-run /tmp bind (<c>--bind &lt;runDir&gt;/sandbox/tmp /tmp</c>, after the worktree and git-copy
    /// binds) covers every bind before it whose target lies under /tmp, so a worktree or a private git dir copy there
    /// would start the tool shell in an empty folder (git: not a git repository) instead of failing the launch: each
    /// is refused, both paths named. Both spellings count (as written and as the real path: a bind through a link out
    /// of /tmp lands under /tmp inside the sandbox too).
    /// </summary>
    private static void RefuseTmpHidden(string worktree, string? gitCopy)
    {
        List<string> bound = [.. Distinct(worktree, ResolvedPath.Of(worktree))];
        if (gitCopy is not null)
        {
            bound.AddRange(Distinct(gitCopy, ResolvedPath.Of(gitCopy)));
        }

        foreach (string path in bound)
        {
            foreach (string tmp in Distinct("/tmp", ResolvedPath.Of("/tmp")))
            {
                if (ResolvedPath.IsAtOrUnder(path, tmp))
                {
                    throw new LaunchException($"{ContextLine.Escape(path)} lies under {ContextLine.Escape(tmp)}, which the sandbox's per-run /tmp bind covers after the worktree and git-copy binds, so the tool shell would start in an empty folder: no v2 run starts there (#397)");
                }
            }
        }
    }

    /// <summary>
    /// The hidden and protected paths, after every writable bind (bwrap mounts in order, a later mount on top): the
    /// runtime dir, the v2 home, the password file's folder, the protected folders a writable bind holds, the known
    /// sockets.
    /// </summary>
    private static void AddHiding(List<string> a, string home, string passwordDir, string runtimeDir, List<string> protectedFolders, List<string> writable)
    {
        if (Directory.Exists(runtimeDir))
        {
            a.AddRange(["--tmpfs", runtimeDir, "--remount-ro", runtimeDir]);
        }

        foreach (string hiddenHome in Distinct(home, ResolvedPath.Of(home)))
        {
            string gitConfig = Path.Combine(hiddenHome, PluginPins.GitConfigName);
            a.AddRange(["--tmpfs", Checked(hiddenHome, "the v2 home")]);
            if (File.Exists(gitConfig))
            {
                a.AddRange(["--ro-bind", gitConfig, gitConfig]);
            }

            a.AddRange(["--remount-ro", hiddenHome]);
        }

        // m2: the whole folder of the password copy (its temporary and backup neighbours too).
        // (An absent folder holds no password copy, and the read-only root keeps one from being made.)
        foreach (string folder in Distinct(passwordDir, ResolvedPath.Of(passwordDir)).Where(f => Directory.Exists(f)))
        {
            string hiddenFolder = Checked(folder, "the password file's folder");
            a.AddRange(["--tmpfs", hiddenFolder, "--remount-ro", hiddenFolder]);
        }

        // m3: a protected folder a writable bind holds is bound read-only again (an absent one masked with an empty
        // read-only folder, so it cannot be made); the overlap check refused every writable bind inside one.
        foreach (string folder in protectedFolders.Where(p => writable.Exists(w => ResolvedPath.IsAtOrUnder(p, w))))
        {
            string shown = Checked(folder, "a protected folder");
            if (PluginPins.Entry(folder)?.Type is EntryType.Directory or EntryType.Regular)
            {
                a.AddRange(["--ro-bind", shown, shown]);
            }
            else
            {
                a.AddRange(["--tmpfs", shown, "--remount-ro", shown]);
            }
        }

        // m6: the known sockets on disk.
        foreach (string socket in KnownSockets())
        {
            a.AddRange(["--ro-bind", "/dev/null", Checked(socket, "a masked socket")]);
        }
    }

    /// <summary>
    /// Creates the per-run sandbox folders (<see cref="SandboxPaths.Home"/>, <see cref="SandboxPaths.Tmp"/>; mode 700)
    /// that bwrap binds, writes the seccomp filter (<see cref="WriteSeccompFilter"/>, #334), and provisions the
    /// sandbox home with the host's working NuGet user config
    /// (<see cref="SandboxNuGet.Provision(LeanWorker.SandboxPaths)"/>, defect 1: mode 0600 in the per-run folder,
    /// never the v2 home, best effort) so a dotnet run inside the sandbox resolves the private feeds; they must all
    /// exist before the first shell call.
    /// </summary>
    public static void CreateSandboxFolders(SandboxPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        foreach (string folder in (string[])[paths.Root, paths.Home, paths.Tmp])
        {
            _ = OperatingSystem.IsWindows()
                ? Directory.CreateDirectory(folder)
                : Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        WriteSeccompFilter(paths);
        SandboxNuGet.Provision(paths);
    }

    private static void AddShellAsks(RunSpec spec, List<string> searches, string prefix, JsonArray rules)
    {
        List<string> patterns = [];
        if (spec.PermissionMode is "bypassPermissions")
        {
            patterns.Add("*");
        }
        else
        {
            foreach (string inner in spec.Allowed.Select(p => Inner(p)).OfType<string>())
            {
                // v1's split: an inner pattern ending in ":*" is the bare command and "<command> *"; any other ":*" is "*".
                patterns.AddRange(inner.EndsWith(":*", StringComparison.Ordinal)
                    ? [inner[..^2], inner[..^2] + " *"]
                    : [inner.Replace(":*", "*", StringComparison.Ordinal)]);
            }
        }

        patterns.AddRange(searches);
        foreach (string pattern in patterns.Distinct(StringComparer.Ordinal))
        {
            rules.Add(Rule(ShellAction, Wrapped(prefix, pattern), ShellEffect));
        }
    }

    private static void AddShellDenies(IEnumerable<string> denied, string? prefix, JsonArray rules)
    {
        foreach (string inner in denied.Select(p => Inner(p)).OfType<string>())
        {
            string key = inner.Replace(":*", "*", StringComparison.Ordinal);
            rules.Add(Rule(ShellAction, key, "deny"));
            if (prefix is not null)
            {
                rules.Add(Rule(ShellAction, Wrapped(prefix, key), "deny"));
            }
        }
    }

    private static void AddFileDenies(SandboxPaths paths, JsonArray rules)
    {
        string worktree = Path.TrimEndingDirectorySeparator(Path.GetFullPath(paths.Worktree));
        List<string> edits = [".git", ".git/**", "**/.git", "**/.git/**", ".opencode", ".opencode/**", "**/.opencode", "**/.opencode/**", "**/.opencode/plugin*/**"];
        foreach (string root in Distinct(worktree, ResolvedPath.Of(worktree)))
        {
            edits.AddRange([root + "/.git", root + "/.git/**", root + "/.opencode", root + "/.opencode/**"]);
        }

        string home = Path.TrimEndingDirectorySeparator(Path.GetFullPath(paths.V2Home));
        foreach (string root in Distinct(home, ResolvedPath.Of(home)))
        {
            edits.AddRange([root, root + "/**"]);
            // #239: the worktree base of 2.4.2's worktree tools — the loader default `<data>/worktree/<project id>`
            // under the v2 home's XDG data folder (a config `worktree.directory` would move it: V3 refuses that key,
            // and the project config is switched off). Every worktree the model can create (`worktree_create` names
            // only a worktree) sits here, and the removal tool's request for a worktree outside the session's location
            // carries this absolute path as its resource, so this scoped deny is the floor's own refusal of it.
            // Redundant with `root` + `/**`, kept explicit: it names the measured route.
            string baseFolder = Path.Combine(root, ".local", "share", "opencode", "worktree");
            edits.AddRange([baseFolder, baseFolder + "/**"]);
        }

        List<string> secrets = [];
        foreach (string file in (string[])[
            Path.Combine(home, ".config", "opencode", "service.json"),
            Path.Combine(home, ".local", "state", "opencode", "service.json"),
            Path.GetFullPath(paths.PasswordFile),
        ])
        {
            secrets.AddRange(Distinct(file, ResolvedPath.Of(file)));
        }

        foreach (string action in EditActions)
        {
            foreach (string resource in edits)
            {
                rules.Add(Rule(action, resource, "deny"));
            }
        }

        foreach (string action in ReadActions.Concat(EditActions))
        {
            foreach (string resource in secrets)
            {
                rules.Add(Rule(action, resource, "deny"));
            }
        }
    }

    /// <summary>
    /// The git binds (spec 8a; M4). The worktree's <c>.git</c> (a folder, or a linked worktree's <c>gitdir:</c> file) is
    /// bound read-only over itself, so it can be neither written nor replaced; an absent one is masked with an empty
    /// read-only folder, so no tool shell can create one (git skips an empty <c>.git</c> folder and looks further up).
    /// An empty <c>.git</c> folder (no entry at all, a folder and not a link) counts as absent and is masked the same
    /// way: bwrap leaves the mask's mount point in the read-write worktree as such a folder after the first shell call,
    /// and the guard rebuilds the prefix with the same rule (gitShape), so the prefix stays the same between calls. A
    /// <c>.git</c> folder that cannot be listed is not masked as absent: it takes the folder path, whose git dir cannot
    /// be examined (<c>commondir</c>: statx EACCES), so <c>SandboxPrefix</c> refuses the launch (fail closed).
    /// The git dir and the common dir are bound read-only too (they may lie under a writable bind). #234: the old
    /// allow-list of writable entries is gone — a profile whose git is writable (<see cref="GitWritable"/>, with a real
    /// git dir and a branch named) writes the private git dir copy instead
    /// (<paramref name="gitCopy"/>, <see cref="SandboxPaths.GitCopy"/>: the only writable bind, created at launch by
    /// <see cref="CreateGitCopy"/>), led there by the environment (<c>GIT_DIR</c>/<c>GIT_WORK_TREE</c>, its objects
    /// <c>GIT_OBJECT_DIRECTORY</c>, the real objects <c>GIT_ALTERNATE_OBJECT_DIRECTORIES</c>); the launcher imports the
    /// copy's new objects and its <c>refs/heads/&lt;branch&gt;</c> after the run (GitImport) with the pinned config.
    /// Nothing of the real git state is writable, and an absent entry cannot be created, as its folder is read-only.
    /// A <c>.git</c> deeper in the worktree is writable: no launcher git call
    /// recurses into one (Git.NoRecursion), a v2 run refuses a repository with submodules (V2WorkerChecks), the server
    /// runs no snapshot git (V3 requires <c>"snapshots": false</c>; a git that runs <c>add</c> over the worktree would
    /// stage a nested <c>.git</c> as an embedded repository and recurse into it), and any other git the server runs is
    /// pinned by the unit's environment pairs (V2Home.ServerGitPins: no recursion, no fsmonitor, no hooks). The tool
    /// shell keeps those pairs: #238 sets them back explicitly in the cleared head, so worker git in the sandbox behaves
    /// as the server's does; a worker that unsets them affects only its own sandboxed git.
    /// </summary>
    private static void AddGitBinds(string worktree, string? gitCopy, List<string> a, List<string> writableBinds)
    {
        // The real .git (or gitdir file), git dir and common dir stay read-only in every mode (#234: the allow-list
        // binds are gone; a git-writing profile writes the private copy instead).
        AddGitBinds(worktree, a);
        if (gitCopy is not { } copy)
        {
            return;
        }

        // #234, git-copy mode: the only writable bind is the private copy under the run dir; worker git is led there by
        // the environment (GIT_DIR/GIT_WORK_TREE/GIT_OBJECT_DIRECTORY/GIT_ALTERNATE_OBJECT_DIRECTORIES).
        string bound = Checked(copy, "the private git dir copy");
        a.AddRange(["--bind", bound, bound]);
        writableBinds.Add(bound);
    }

    private static void AddGitBinds(string worktree, List<string> a)
    {
        string dotGit = Path.Combine(worktree, ".git");
        EntryType? type = PluginPins.Entry(dotGit)?.Type;
        if (type is null || (type is EntryType.Directory && IsEmptyFolder(dotGit) is true))
        {
            a.AddRange(["--tmpfs", dotGit, "--remount-ro", dotGit]);
            return;
        }

        if (type is not (EntryType.Directory or EntryType.Regular))
        {
            throw new LaunchException($"{ContextLine.Escape(dotGit)} is neither a folder nor a gitdir file, so the tool-shell sandbox cannot protect it");
        }

        a.AddRange(["--ro-bind", dotGit, dotGit]);
        string gitDir = type is EntryType.Directory ? dotGit : Checked(LinkedGitDir(dotGit), "the worktree's git dir");
        string common = gitDir;
        string commonFile = Path.Combine(gitDir, "commondir");
        if (PluginPins.Entry(commonFile)?.Type is EntryType.Regular)
        {
            common = Checked(Path.TrimEndingDirectorySeparator(Path.GetFullPath(File.ReadAllText(commonFile).Trim(), gitDir)), "the common git dir");
        }

        foreach (string dir in new[] { gitDir, common }.Distinct(StringComparer.Ordinal).Where(d => !string.Equals(d, dotGit, StringComparison.Ordinal)))
        {
            a.AddRange(["--ro-bind", dir, dir]);
        }
    }

    /// <summary>
    /// #234: where the worktree's git state that a private <see cref="SandboxPaths.GitCopy"/> must carry lives, or null
    /// when there is none to copy (no real <c>.git</c>, or a <c>HEAD</c> that names no plain branch, whose commits the
    /// launcher could not land). The git dir and common dir are resolved by the same rules the binds read
    /// (<see cref="AddGitBinds(string, string, System.Collections.Generic.List{string}, System.Collections.Generic.List{string})"/>), the branch by <see cref="HeadBranch"/>.
    /// </summary>
    internal readonly record struct GitCopySource(string GitDir, string Common, string Branch);

    /// <summary>
    /// <see cref="GitCopySource"/> for <paramref name="worktree"/>; null when the worktree holds no real git dir (an
    /// absent or empty <c>.git</c> is masked instead), a <c>.git</c> of another type, or a <c>HEAD</c> that names no
    /// branch (a detached head's commits have no ref to land on, so the copy would take them and lose them).
    /// </summary>
    internal static GitCopySource? GitCopyOf(string worktree)
    {
        string dotGit = Path.Combine(worktree, ".git");
        EntryType? type = PluginPins.Entry(dotGit)?.Type;
        if (type is null || (type is EntryType.Directory && IsEmptyFolder(dotGit) is true) || type is not (EntryType.Directory or EntryType.Regular))
        {
            return null;
        }

        string gitDir = type is EntryType.Directory ? dotGit : LinkedGitDir(dotGit);
        string common = gitDir;
        string commonFile = Path.Combine(gitDir, "commondir");
        if (PluginPins.Entry(commonFile)?.Type is EntryType.Regular)
        {
            common = Path.TrimEndingDirectorySeparator(Path.GetFullPath(File.ReadAllText(commonFile).Trim(), gitDir));
        }

        return HeadBranch(gitDir) is { } branch ? new GitCopySource(gitDir, common, branch) : null;
    }

    /// <summary>
    /// #234: makes the private git dir copy (<see cref="SandboxPaths.GitCopy"/>, mode 700) the sandbox's worker git
    /// writes (<see cref="SandboxPrefix"/>'s <c>GIT_DIR</c>), and returns what it copied (null when there is nothing:
    /// no real git dir or a branchless <c>HEAD</c>, <see cref="GitCopySource"/>). Copied: <c>HEAD</c> (a regular file,
    /// whose branch made the copy), the real index (so a commit commits the staged tree, not an empty one),
    /// <c>packed-refs</c> and every regular file under both dirs' <c>refs/</c> (so the branch and its parents resolve);
    /// the launch-time <c>refs/heads/&lt;branch&gt;</c> sha is returned in <see cref="GitCopySource"/>'s caller's hands.
    /// Not copied, ever: <c>config</c>, <c>config.worktree</c>, <c>hooks</c>, <c>info</c>, <c>objects</c> (git reads
    /// the real objects through <c>GIT_ALTERNATE_OBJECT_DIRECTORIES</c>), <c>commondir</c>, <c>gitdir</c>,
    /// <c>worktrees/</c>, <c>modules/</c>. Every source entry must be a regular file or a folder (never a link,
    /// never through one); anything else, and a copy that cannot be made, refuses the launch (exit 2).
    /// </summary>
    internal static FloorV2.GitCopySource? CreateGitCopy(SandboxPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        GitCopySource? source = GitCopyOf(Path.TrimEndingDirectorySeparator(Path.GetFullPath(paths.Worktree)));
        if (source is not { } copy)
        {
            return null;
        }

        string root = Checked(Path.GetFullPath(paths.GitCopy), "the private git dir copy");
        try
        {
            Directory.CreateDirectory(paths.Root);
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }

            _ = OperatingSystem.IsWindows()
                ? Directory.CreateDirectory(root)
                : Directory.CreateDirectory(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            CopyRegularFile(Path.Combine(copy.GitDir, "HEAD"), Path.Combine(root, "HEAD"));
            CopyRegularFile(Path.Combine(copy.GitDir, "index"), Path.Combine(root, "index"));
            CopyRegularFile(Path.Combine(copy.Common, "packed-refs"), Path.Combine(root, "packed-refs"));
            CopyRefs(Path.Combine(copy.Common, "refs"), Path.Combine(root, "refs"));
            CopyRefs(Path.Combine(copy.GitDir, "refs"), Path.Combine(root, "refs"));
            _ = OperatingSystem.IsWindows()
                ? Directory.CreateDirectory(Path.Combine(root, "objects"))
                : Directory.CreateDirectory(Path.Combine(root, "objects"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            return copy;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new LaunchException($"cannot make the private git dir copy {ContextLine.Escape(root)} (#234): {ContextLine.Escape(ex.Message)}");
        }
    }

    /// <summary>
    /// Copies <paramref name="source"/> to <paramref name="target"/> when the source is a regular file, never through
    /// a link (lstat); a missing source is nothing to copy; anything else refuses. The target is opened fresh (never
    /// through a link either: the copy folder was made here).
    /// </summary>
    private static void CopyRegularFile(string source, string target)
    {
        if (PluginPins.Entry(source) is not { Type: EntryType.Regular })
        {
            if (PluginPins.Entry(source) is null)
            {
                return;
            }

            throw new LaunchException($"{ContextLine.Escape(source)} is not a regular file, so the private git dir copy refuses it (#234)");
        }

        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        using FileStream from = File.Open(source, new FileStreamOptions { Mode = FileMode.Open, Access = FileAccess.Read, Options = FileOptions.SequentialScan });
        using FileStream to = File.Open(target, new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write });
        from.CopyTo(to);
    }

    /// <summary>
    /// Copies every regular file of <paramref name="source"/>'s tree into <paramref name="target"/> (a ref file of the
    /// copy keeps its relative path); links and entries of another type refuse (<see cref="CopyRegularFile"/>). A
    /// missing source tree is nothing to copy.
    /// </summary>
    private static void CopyRefs(string source, string target)
    {
        switch (PluginPins.Entry(source)?.Type)
        {
            case null:
                return;
            case EntryType.Directory:
                break;
            default:
                throw new LaunchException($"{ContextLine.Escape(source)} is not a folder, so the private git dir copy refuses it (#234)");
        }

        foreach (string entry in Directory.EnumerateFileSystemEntries(source, "*", new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.None,
            IgnoreInaccessible = false,
        }).Order(StringComparer.Ordinal))
        {
            EntryType? type = PluginPins.Entry(entry)?.Type;
            if (type is EntryType.Directory)
            {
                continue;
            }

            CopyRegularFile(entry, Path.Combine(target, Path.GetRelativePath(source, entry)));
        }
    }

    /// <summary>
    /// The branch <c>&lt;gitDir&gt;/HEAD</c> names (<c>ref: refs/heads/&lt;branch&gt;</c>), or null (detached, unreadable,
    /// or a name with a <c>.</c>/<c>..</c> part or a character the sandbox prefix does not take).
    /// </summary>
    private static string? HeadBranch(string gitDir)
    {
        try
        {
            string head = File.ReadAllText(Path.Combine(gitDir, "HEAD")).Trim();
            const string refHead = "ref: refs/heads/";
            if (!head.StartsWith(refHead, StringComparison.Ordinal))
            {
                return null;
            }

            string branch = head[refHead.Length..];
            bool plain = branch.Length > 0 && branch.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '/' or '+' or '@' or '=' or ',' or '-')
                         && branch.Split('/').All(part => part.Length > 0 && part is not "." and not "..");
            return plain ? branch : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string LinkedGitDir(string dotGitFile)
    {
        string text = File.ReadAllText(dotGitFile).Trim();
        const string head = "gitdir:";
        return text.StartsWith(head, StringComparison.Ordinal)
            ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(text[head.Length..].Trim(), Path.GetDirectoryName(dotGitFile)!))
            : throw new LaunchException($"{ContextLine.Escape(dotGitFile)} is not a gitdir file");
    }

    /// <summary>
    /// The user's folders no writable bind may make writable (<see cref="_protectedHomeFolders"/>, the v1 folders, the
    /// lean-worker config directory), as written and as real paths.
    /// </summary>
    private static List<string> ProtectedFolders()
    {
        List<string> folders = [];
        string userHome = NativeMethods.PasswdHome() ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (Path.IsPathFullyQualified(userHome))
        {
            folders.AddRange(_protectedHomeFolders.Select(f => Path.Combine(userHome, f)));
        }

        folders.AddRange(V2Home.ThisUsersV1Folders());
        try
        {
            folders.Add(ConfigDir.FromEnvironment().Root);
        }
        catch (LaunchException)
        {
            // No config directory is known here: nothing of it to protect.
        }

        return [.. folders.Select(f => Path.TrimEndingDirectorySeparator(Path.GetFullPath(f)))
            .SelectMany(f => Distinct(f, ResolvedPath.Of(f))).Distinct(StringComparer.Ordinal),];
    }

    /// <summary>
    /// The known sockets (<see cref="_knownSockets"/>) that exist as neither a folder, a regular file nor a link.
    /// </summary>
    private static List<string> KnownSockets()
    {
        string? userHome = NativeMethods.PasswdHome();
        List<string> found = [];
        foreach (string known in _knownSockets)
        {
            string? path = known;
            if (known.StartsWith("~/", StringComparison.Ordinal))
            {
                path = userHome is { } h && Path.IsPathFullyQualified(h) ? Path.Combine(h, known[2..]) : null;
            }

            if (path is not null && SocketEntry(path)?.Type is EntryType.Other && !found.Contains(path, StringComparer.Ordinal))
            {
                found.Add(path);
            }
        }

        return found;
    }

    /// <summary>
    /// True when the folder <paramref name="path"/> holds no entry at all (hidden ones included); false when it holds
    /// one; null when it cannot be listed (each caller picks its fail-closed side: the floor does not mask the
    /// folder as absent and so refuses the launch, the D16 plugin climb goes on).
    /// </summary>
    internal static bool? IsEmptyFolder(string path)
    {
        try
        {
            using IEnumerator<string> entries = Directory.EnumerateFileSystemEntries(path, "*", new EnumerationOptions
            {
                AttributesToSkip = FileAttributes.None,
                IgnoreInaccessible = false,
                RecurseSubdirectories = false,
                MatchType = MatchType.Simple,
            }).GetEnumerator();
            return !entries.MoveNext();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// <see cref="PluginPins.Entry"/> for a known socket path, except that EACCES (a folder on the path the user cannot
    /// search, such as a root-only <c>/run/podman</c>) reads as absent: the user cannot <c>connect()</c> to it either,
    /// so it needs no mask. Every other failure refuses.
    /// </summary>
    private static (EntryType Type, uint Links)? SocketEntry(string path)
    {
        try { return NativeMethods.EntryOf(path); }
        catch (NativeCallException ex) when (ex.Errno is NativeCallException.Eacces)
        {
            return null;
        }
        catch (IOException ex)
        {
            throw new LaunchException($"cannot examine {ContextLine.Escape(path)}: {ContextLine.Escape(ex.Message)}");
        }
    }

    /// <summary>
    /// m3: every writable bind (the worktree, the per-run tmp and HOME) is checked against every
    /// hidden path (the v2 home, the password file's folder, <c>/run/user/&lt;uid&gt;</c>) and every protected folder: a
    /// writable bind at or under one, or one that holds a hidden path, refuses; a protected folder under a writable bind
    /// is bound read-only again in the prefix. The worktree must not hold the user's home either (whose start-up files no
    /// list covers).
    /// </summary>
    private static void RefuseOverlaps(string worktree, List<string> writable, List<string> hidden, List<string> protectedFolders)
    {
        string userHome = NativeMethods.PasswdHome() ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        List<string> why = [];
        foreach (string bind in writable)
        {
            string real = ResolvedPath.Of(bind);
            foreach (string path in hidden.Concat(protectedFolders))
            {
                string realPath = ResolvedPath.Of(path);
                bool inside = ResolvedPath.IsAtOrUnder(real, realPath) || ResolvedPath.IsAtOrUnder(bind, path);
                bool holdsHidden = hidden.Contains(path, StringComparer.Ordinal) && (ResolvedPath.IsAtOrUnder(realPath, real) || ResolvedPath.IsAtOrUnder(path, bind));
                if (inside || holdsHidden)
                {
                    why.Add($"the writable {ContextLine.Escape(bind)} {(inside ? "lies in" : "holds")} {ContextLine.Escape(path)}");
                }
            }
        }

        if (userHome.Length > 0 && Path.IsPathFullyQualified(userHome) && ResolvedPath.IsAtOrUnder(ResolvedPath.Of(userHome), ResolvedPath.Of(worktree)))
        {
            why.Add("the worktree holds the user's home");
        }

        if (why.Count is 0)
        {
            return;
        }

        throw new LaunchException($"the tool-shell sandbox of {ContextLine.Escape(worktree)} cannot keep tool shells out of what it must hide or protect ({string.Join("; ", why.Distinct(StringComparer.Ordinal))}), so no v2 run starts there (spec P2, 8a)");
    }

    /// <summary>
    /// <paramref name="path"/> when it can stand unquoted in the sandbox prefix and in a floor rule: absolute, and
    /// only <c>A-Z a-z 0-9 . _ / + : @ % = , -</c> (no wildcard, no quote, no space); else a
    /// <see cref="LaunchException"/>.
    /// </summary>
    private static string Checked(string path, string what)
    {
        bool plain = Path.IsPathFullyQualified(path)
                     && path.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '/' or '+' or ':' or '@' or '%' or '=' or ',' or '-');
        return plain
            ? path
            : throw new LaunchException($"{what} {ContextLine.Escape(path)} holds a character the tool-shell sandbox does not take (only A-Z a-z 0-9 . _ / + : @ % = , -), so no v2 run can start there");
    }

    private static IEnumerable<string> Distinct(string a, string b) =>
        string.Equals(a, b, StringComparison.Ordinal) ? [a] : [a, b];

    private static string? Inner(string pattern) =>
        pattern.StartsWith("Bash(", StringComparison.Ordinal) && pattern.EndsWith(')') ? pattern[5..^1] : null;

    private static JsonObject Rule(string action, string resource, string effect) =>
        new() { ["action"] = action, ["resource"] = resource, ["effect"] = effect };

    private static bool Is(JsonNode? rule, string action, string resource, string effect) =>
        rule is JsonObject o && (string?)o["action"] == action && (string?)o["resource"] == resource && (string?)o["effect"] == effect;
}
