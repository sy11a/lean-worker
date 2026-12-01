// The explicit permission floor of an opencode 2 worker session (spec P1, P2, section 8a; plan section 9) and the
// tool-shell sandbox it pins. The floor is the create body's ordered `permissions` array of {action, resource, effect}
// (Permission.Ruleset of 2.4.2, later rules win), built from the same profile inputs as v1's
// OpencodeRuntime.Permissions: first a `*` deny, then the allows, then the denies. No default is relied on.
//
// Shell: a tool shell runs under the server (HX-M7-tool-env), so the guard (lean-worker-guard) rewrites every shell
// command into `<Sandbox prefix> '<the model's command>'` in execute.before, and 2.4.2 evaluates the floor on that
// rewritten text (HX-M7-plugin-api b2). The floor's shell rules are therefore written in that wrapped form: each allow
// and deny pattern of the profile becomes `<prefix> '<pattern>'`, so a command the floor allows is always one that runs
// inside the sandbox, and a raw (unwrapped) command never matches an allow. The floor sees the whole command as one
// quoted word, so it cannot split a compound command; the guard does that on the model's command itself, evaluating
// each simple command against these same rules (see lean-worker-guard/index.ts). Every v1 shell deny is also kept in
// its raw form, as its twin.
//
// Files: the read, edit and write tools run inside the server, not in the sandbox, so the floor covers them as a class:
// every edit-like action is denied .git, .opencode (its plugin folders included), the whole v2 home; every read-like and
// edit-like action is denied both service.json files and the password file; external_directory is denied outright.
// Patterns are given relative (v1's form) and absolute (as written and as the real path), since which form 2.4.2 hands
// the evaluation is not measured; a deny on an action name 2.4.2 does not use is inert, so every candidate name is
// denied. The guard adds a real-path check on every file tool's path (a symlink in the worktree cannot lead a server-side
// edit or read out of it).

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
    /// The shell bwrap runs the model's command with (<c>-- /bin/bash -c '&lt;command&gt;'</c>).
    /// </summary>
    public const string InnerShell = "/bin/bash";

    /// <summary>
    /// 2.4.2's shell action (HX-M7-session-config).
    /// </summary>
    public const string ShellAction = "shell";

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

    // Claude Code tool names (the profile vocabulary) -> opencode 2 actions; v1's map with bash -> shell, and the write
    // tool's own name besides edit.
    private static readonly Dictionary<string, string[]> _toolActions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Read"] = ["read", "list"],
        ["Edit"] = ["edit", "apply_patch"],
        ["Write"] = ["edit", "write"],
        ["Glob"] = ["glob"],
        ["Grep"] = ["grep"],
        ["Bash"] = [ShellAction],
        ["WebFetch"] = ["webfetch"],
        ["WebSearch"] = ["websearch"],
    };

    // git subcommands that do not write the repository (v1's profiles allow only these); any other allowed git command,
    // or a bypass profile, makes the worktree's git dir writable in the sandbox.
    private static readonly string[] _readOnlyGit = ["git diff", "git status", "git log", "git show", "git blame", "git rev-parse", "git ls-files", "git grep"];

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
        foreach (string tool in spec.Tools)
        {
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
            AddShellAllows(spec, prefix, rules);
        }

        rules.Add(Rule(ExternalDirectory, "*", "deny"));
        AddShellDenies(spec.Denied, prefix, rules);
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
    /// Whether the sandbox makes the worktree's git dir writable: in bypass mode, or when the profile allows a git
    /// command other than the read-only ones (<see cref="_readOnlyGit"/>).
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
    /// The bwrap invocation every tool shell of the session runs in, up to and including <c>-- /bin/bash -c</c>
    /// (spec section 8a): a new pid namespace with its own /proc (no other process's environ, cmdline or mem, nothing
    /// outside to ptrace or pidfd_getfd), die-with-parent and a new session; a read-only root and /sys; the v2 home
    /// hidden under an empty read-only tmpfs (only its <c>.gitconfig</c> identity shown, read-only); the password file
    /// hidden under /dev/null; <c>/run/user/&lt;uid&gt;</c> hidden (no user bus, no systemd/private); writable only the
    /// worktree (its <c>.git</c> read-only unless <see cref="GitWritable"/>, its <c>.opencode</c> an empty read-only
    /// tmpfs), the per-run /tmp and the per-run HOME; the password variables unset.
    /// </summary>
    public static string SandboxPrefix(RunSpec spec, SandboxPaths paths)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(paths);
        string worktree = Checked(Path.TrimEndingDirectorySeparator(Path.GetFullPath(paths.Worktree)), "the worktree");
        string home = Checked(Path.TrimEndingDirectorySeparator(Path.GetFullPath(paths.V2Home)), "the v2 home");
        RefuseOverlaps(worktree, home, paths);
        List<string> a =
        [
            BwrapPath, "--die-with-parent", "--new-session", "--unshare-pid", "--unshare-ipc",
            "--ro-bind", "/", "/", "--dev", "/dev", "--proc", "/proc", "--ro-bind", "/sys", "/sys",
        ];
        string runtimeDir = "/run/user/" + paths.Uid.ToString(CultureInfo.InvariantCulture);
        if (Directory.Exists(runtimeDir))
        {
            a.AddRange(["--tmpfs", runtimeDir, "--remount-ro", runtimeDir]);
        }

        foreach (string hidden in Distinct(home, ResolvedPath.Of(home)))
        {
            string gitConfig = Path.Combine(hidden, PluginPins.GitConfigName);
            a.AddRange(["--tmpfs", Checked(hidden, "the v2 home")]);
            if (File.Exists(gitConfig))
            {
                a.AddRange(["--ro-bind", gitConfig, gitConfig]);
            }

            a.AddRange(["--remount-ro", hidden]);
        }

        foreach (string file in Distinct(Path.GetFullPath(paths.PasswordFile), ResolvedPath.Of(paths.PasswordFile)))
        {
            a.AddRange(["--ro-bind", "/dev/null", Checked(file, "the password file")]);
        }

        a.AddRange(["--bind", worktree, worktree]);
        AddGitBinds(worktree, GitWritable(spec), a);
        string opencode = Path.Combine(worktree, ".opencode");
        a.AddRange(["--tmpfs", opencode, "--remount-ro", opencode]);
        string tmp = Checked(paths.Tmp, "the run's sandbox tmp");
        string shellHome = Checked(paths.Home, "the run's sandbox HOME");
        a.AddRange(["--bind", tmp, "/tmp", "--bind", shellHome, shellHome]);
        a.AddRange(["--unsetenv", "OPENCODE_PASSWORD", "--unsetenv", "OPENCODE_SERVER_PASSWORD", "--unsetenv", "XDG_RUNTIME_DIR"]);
        a.AddRange(["--unsetenv", "DBUS_SESSION_BUS_ADDRESS", "--setenv", "HOME", shellHome, "--setenv", "TMPDIR", "/tmp"]);
        a.AddRange(["--setenv", "XDG_CONFIG_HOME", shellHome + "/.config", "--setenv", "XDG_DATA_HOME", shellHome + "/.local/share"]);
        a.AddRange(["--setenv", "XDG_STATE_HOME", shellHome + "/.local/state", "--setenv", "XDG_CACHE_HOME", shellHome + "/.cache"]);
        a.AddRange(["--", InnerShell, "-c"]);
        return string.Join(' ', a);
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

    private static void AddShellAllows(RunSpec spec, string prefix, JsonArray rules)
    {
        if (spec.PermissionMode is "bypassPermissions")
        {
            rules.Add(Rule(ShellAction, Wrapped(prefix, "*"), "allow"));
            return;
        }

        foreach (string inner in spec.Allowed.Select(p => Inner(p)).OfType<string>())
        {
            // v1's split: an inner pattern ending in ":*" is the bare command and "<command> *"; any other ":*" is "*".
            string[] patterns = inner.EndsWith(":*", StringComparison.Ordinal)
                ? [inner[..^2], inner[..^2] + " *"]
                : [inner.Replace(":*", "*", StringComparison.Ordinal)];
            foreach (string pattern in patterns)
            {
                rules.Add(Rule(ShellAction, Wrapped(prefix, pattern), "allow"));
            }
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
    /// The git binds: the worktree's <c>.git</c> (a folder, or a linked worktree's <c>gitdir:</c> file) is bound over
    /// itself, so it cannot be replaced; read-only unless <paramref name="writable"/>. When writable, a linked
    /// worktree's git dir and common dir are bound writable too, and the config files and hooks stay read-only (they
    /// would run code in the launcher's and the operator's later git calls).
    /// </summary>
    private static void AddGitBinds(string worktree, bool writable, List<string> a)
    {
        string dotGit = Path.Combine(worktree, ".git");
        EntryType? type = PluginPins.Entry(dotGit)?.Type;
        if (type is null)
        {
            return;
        }

        if (type is not (EntryType.Directory or EntryType.Regular))
        {
            throw new LaunchException($"{ContextLine.Escape(dotGit)} is neither a folder nor a gitdir file, so the tool-shell sandbox cannot protect it");
        }

        if (!writable)
        {
            a.AddRange(["--ro-bind", dotGit, dotGit]);
            return;
        }

        List<string> gitDirs = [];
        if (type is EntryType.Directory)
        {
            a.AddRange(["--bind", dotGit, dotGit]);
            gitDirs.Add(dotGit);
        }
        else
        {
            a.AddRange(["--ro-bind", dotGit, dotGit]);
            string gitDir = Checked(LinkedGitDir(dotGit), "the worktree's git dir");
            a.AddRange(["--bind", gitDir, gitDir]);
            gitDirs.Add(gitDir);
            string commonFile = Path.Combine(gitDir, "commondir");
            if (File.Exists(commonFile))
            {
                string common = Checked(Path.TrimEndingDirectorySeparator(Path.GetFullPath(File.ReadAllText(commonFile).Trim(), gitDir)), "the common git dir");
                a.AddRange(["--bind", common, common]);
                gitDirs.Add(common);
            }
        }

        foreach (string dir in gitDirs)
        {
            foreach (string name in (string[])["config", "config.worktree", "hooks"])
            {
                string path = Path.Combine(dir, name);
                if (PluginPins.Entry(path) is not null)
                {
                    a.AddRange(["--ro-bind", path, path]);
                }
            }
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
    /// The worktree must not hold or lie in the v2 home, hold the password file or the user's home (whose
    /// <c>.config/systemd</c> and v1 folders would then be writable).
    /// </summary>
    private static void RefuseOverlaps(string worktree, string home, SandboxPaths paths)
    {
        string realWorktree = ResolvedPath.Of(worktree);
        string realHome = ResolvedPath.Of(home);
        string userHome = NativeMethods.PasswdHome() ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        List<string> why = [];
        if (ResolvedPath.IsAtOrUnder(realWorktree, realHome) || ResolvedPath.IsAtOrUnder(realHome, realWorktree))
        {
            why.Add("overlaps the v2 home");
        }

        if (ResolvedPath.IsAtOrUnder(ResolvedPath.Of(paths.PasswordFile), realWorktree))
        {
            why.Add("holds the opencode 2 password file");
        }

        if (userHome.Length > 0 && ResolvedPath.IsAtOrUnder(ResolvedPath.Of(userHome), realWorktree))
        {
            why.Add("holds the user's home");
        }

        if (why.Count is 0)
        {
            return;
        }

        throw new LaunchException($"the run's working directory {ContextLine.Escape(worktree)} {string.Join(" and ", why)}, so the tool-shell sandbox cannot keep tool shells out of it (spec P2)");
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
