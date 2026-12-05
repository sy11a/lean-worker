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
// `{edit, [<the worktree's path relative to the location>]}` (HX-239-worktree-remove), the same action and resource
// shape as a file edit. The floor cannot tell a worktree removal from an edit, so a profile that allows `edit` lets the
// floor allow it: the guard's execute.before refusal of a tool it does not know is the only refusal, and the launcher
// runs a worker only after GET /api/plugin lists the guard active for the session's location (V2WorkerChecks,
// V2Client.RunAsync). WorktreeActions is a redundant belt: the `*` deny already denies those names, and 2.4.2 uses none.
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
    /// #239, a redundant belt that changes no decision: action names guessed for 2.4.2's worktree tools before the key
    /// was measured, each denied for every resource after every allow. 2.4.2 uses none of them: its
    /// <c>opencode_worktree_remove</c> asks <c>edit</c> on the worktree's path relative to the location
    /// (HX-239-worktree-remove), so these denies match nothing. No allow or ask names any of them either, so the floor's
    /// first rule <c>{*, *, deny}</c> already denies them. The floor cannot refuse a worktree removal without refusing
    /// file edits too (same action, a path resource). The only refusal is the guard's <c>execute.before</c> refusal of a
    /// tool it does not know (<c>KNOWN_TOOLS</c> in lean-worker-guard/index.ts).
    /// </summary>
    public static readonly string[] WorktreeActions = ["worktree", "worktree*", "opencode_worktree_remove", "opencode_worktree*"];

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
    // or a bypass profile, makes the git allow-list writable in the sandbox.
    private static readonly string[] _readOnlyGit = ["git diff", "git status", "git log", "git show", "git blame", "git rev-parse", "git ls-files", "git grep"];

    // The git dir entries a sandbox that writes git may write (spec 8a): the per-worktree ones in the git dir, the shared
    // ones in the common dir; refs/heads/<run branch> is added from HEAD. Nothing else in either folder is writable. HEAD
    // and index are not on it (N2): a crafted index (written in place, keeping the inode) or HEAD could add a gitlink that
    // git outside the sandbox recurses into; git's own writes to them replace the file by rename, which a bind of the
    // file never allowed anyway (deviation 2), so nothing is lost.
    private static readonly string[] _gitWritableOwn = ["ORIG_HEAD", "COMMIT_EDITMSG", "logs"];

    /// <summary>
    /// The folders of the git allow-list (spec 8a): the git dir's <c>logs</c> and the common dir's <c>objects</c> and
    /// <c>logs</c>. A symlink under them is a launch-level error after the run (git outside the sandbox follows it when it
    /// writes a reflog line or a loose object), and the git-status pass is skipped (LaunchRun).
    /// </summary>
    public static readonly string[] GitWritableFolders = ["logs", "objects"];
    private static readonly string[] _gitWritableCommon = ["objects", "logs", "packed-refs"];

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
        // WorktreeActions: redundant with the first rule, kept as a belt (#239: 2.4.2's worktree removal asks `edit`).
        foreach (string action in WalkingActions.Concat(WorktreeActions))
        {
            rules.Add(Rule(action, "*", "deny"));
        }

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
    /// A floor rule's resource for the shell pattern <paramref name="pattern"/> under <paramref name="prefix"/>: the
    /// wrapped form the guard writes, <c>&lt;prefix&gt; '&lt;pattern&gt;'</c> with each <c>'</c> written <c>'\''</c>.
    /// </summary>
    public static string Wrapped(string prefix, string pattern) => prefix + " " + Quote(pattern);

    /// <summary>
    /// <paramref name="text"/> as one single-quoted shell word.
    /// </summary>
    public static string Quote(string text) => "'" + text.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    /// <summary>
    /// Whether the sandbox makes the git allow-list writable: in bypass mode, or when the profile allows a git command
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
    /// #331; <see cref="PidOneDeathSignal"/>, #343) (spec section 8a), in this order: a new session, a new pid namespace
    /// with its own /proc (no other process's environ, cmdline or mem, nothing outside to ptrace or pidfd_getfd) whose
    /// pid 1 is the outer script (<c>--as-pid-1</c>, #331) and dies with the outer bwrap (no <c>--die-with-parent</c>,
    /// #343), and a new IPC namespace; a
    /// read-only root and /sys; then the writable binds: the worktree (its <c>.git</c> read-only, or an empty read-only
    /// folder when absent; its git dir and common dir read-only but for the allow-list when <see cref="GitWritable"/>;
    /// its <c>.opencode</c> an empty read-only tmpfs), the per-run /tmp and the per-run HOME; then, after every writable
    /// bind so none can uncover them: <c>/run/user/&lt;uid&gt;</c> hidden, the v2 home hidden under an empty read-only
    /// tmpfs (only its <c>.gitconfig</c> identity shown, read-only), the password file's folder hidden likewise, the
    /// protected user folders a writable bind holds bound read-only again, and the known sockets masked; the password
    /// variables, the user bus's, and <c>BASH_ENV</c> and <c>ENV</c> (#335: a file a non-interactive bash would source)
    /// unset. The server's git pins (<c>GIT_CONFIG_COUNT</c>, <c>GIT_CONFIG_KEY_n</c>/<c>GIT_CONFIG_VALUE_n</c>,
    /// V2Home.ServerGitPins) are kept, not cleared: worker git then recurses into no nested repository and runs no
    /// fsmonitor or hook, as the server's git does (a repository's own hooks do not run for a worker commit).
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
        string runtimeDir = "/run/user/" + paths.Uid.ToString(CultureInfo.InvariantCulture);
        List<string> a =
        [
            BwrapPath, "--new-session", "--unshare-pid", "--as-pid-1", "--unshare-ipc",
            "--ro-bind", "/", "/", "--dev", "/dev", "--proc", "/proc", "--ro-bind", "/sys", "/sys",
        ];

        // The writable binds (each one is checked against every hidden or protected path below).
        List<string> writable = [worktree, tmp, shellHome];
        a.AddRange(["--bind", worktree, worktree]);
        AddGitBinds(worktree, GitWritable(spec), a, writable);
        string opencode = Path.Combine(worktree, ".opencode");
        a.AddRange(["--tmpfs", opencode, "--remount-ro", opencode]);
        a.AddRange(["--bind", tmp, "/tmp", "--bind", shellHome, shellHome]);

        List<string> hidden = [.. Distinct(home, ResolvedPath.Of(home)), .. Distinct(passwordDir, ResolvedPath.Of(passwordDir)), runtimeDir];
        List<string> protectedFolders = ProtectedFolders();
        RefuseOverlaps(worktree, writable, hidden, protectedFolders);
        AddHiding(a, home, passwordDir, runtimeDir, protectedFolders, writable);
        a.AddRange(["--unsetenv", "OPENCODE_PASSWORD", "--unsetenv", "OPENCODE_SERVER_PASSWORD", "--unsetenv", "XDG_RUNTIME_DIR"]);
        // #335: a non-interactive bash (pid 1's outer script and the inner `bash -c "$1"`) sources the file BASH_ENV (ENV
        // in sh mode) names; the server's environment must not lead every tool shell to one. The guard requires both.
        a.AddRange(["--unsetenv", "DBUS_SESSION_BUS_ADDRESS", "--unsetenv", "BASH_ENV", "--unsetenv", "ENV"]);
        a.AddRange(["--setenv", "HOME", shellHome, "--setenv", "TMPDIR", "/tmp"]);
        a.AddRange(["--setenv", "XDG_CONFIG_HOME", shellHome + "/.config", "--setenv", "XDG_DATA_HOME", shellHome + "/.local/share"]);
        a.AddRange(["--setenv", "XDG_STATE_HOME", shellHome + "/.local/state", "--setenv", "XDG_CACHE_HOME", shellHome + "/.cache"]);
        a.Add("--");
        a.AddRange(PidOneDeathSignal);
        a.AddRange([InnerShell, "-c", Quote(ShellScript), ShellScriptName]);
        return string.Join(' ', a);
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
    /// that bwrap binds; they must exist before the first shell call.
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
    /// The git dir and the common dir are bound read-only too (they may lie under a writable bind). Only when
    /// <paramref name="writable"/>, the allow-list is bound writable over them, each entry only when it exists as a
    /// folder or a regular file: in the git dir <c>ORIG_HEAD</c>, <c>COMMIT_EDITMSG</c>, <c>logs</c>; in the common dir
    /// <c>objects</c>, <c>logs</c>, <c>packed-refs</c> and <c>refs/heads/&lt;branch&gt;</c> of the branch HEAD names.
    /// <c>HEAD</c>, <c>index</c> (N2), <c>config</c>, <c>config.worktree</c>, <c>hooks</c>, <c>info</c>, <c>commondir</c>,
    /// <c>gitdir</c>, <c>worktrees/</c>, <c>modules/</c> and every other ref stay read-only, and an absent one cannot be
    /// created, as its folder is read-only. A <c>.git</c> deeper in the worktree is writable: no launcher git call
    /// recurses into one (Git.NoRecursion), a v2 run refuses a repository with submodules (V2WorkerChecks), the server
    /// runs no snapshot git (V3 requires <c>"snapshots": false</c>; a git that runs <c>add</c> over the worktree would
    /// stage a nested <c>.git</c> as an embedded repository and recurse into it), and any other git the server runs is
    /// pinned by the unit's environment pairs (V2Home.ServerGitPins: no recursion, no fsmonitor, no hooks). The tool
    /// shell keeps those pairs (bwrap passes the server's environment on, and the prefix neither sets nor unsets them),
    /// so worker git in the sandbox behaves as the server's does; a worker that unsets them affects only its own
    /// sandboxed git.
    /// </summary>
    private static void AddGitBinds(string worktree, bool writable, List<string> a, List<string> writableBinds)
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

        if (!writable)
        {
            return;
        }

        List<string> entries = [.. _gitWritableOwn.Select(n => Path.Combine(gitDir, n)), .. _gitWritableCommon.Select(n => Path.Combine(common, n))];
        if (HeadBranch(gitDir) is { } branch)
        {
            entries.Add(Path.Combine(common, "refs", "heads", branch));
        }

        foreach (string entry in entries.Distinct(StringComparer.Ordinal))
        {
            if (PluginPins.Entry(entry)?.Type is not (EntryType.Directory or EntryType.Regular))
            {
                continue;
            }

            string bound = Checked(entry, "a git allow-list entry");
            a.AddRange(["--bind", bound, bound]);
            writableBinds.Add(bound);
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
    /// m3: every writable bind (the worktree, the git allow-list, the per-run tmp and HOME) is checked against every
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
