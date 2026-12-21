// The checks a v2 worker launch makes besides the server's (P3-05; spec P2, section 8a; plan section 9, D16 enforced,
// fail closed), each a refusal (exit 2) before any side effect:
// - D16 item 1: the working directory (and every folder up to its git root) holds no .opencode/plugin or
//   .opencode/plugins, of any type: opencode loads every .ts/.js there with no config entry (HX-M7-plugin-load);
// - N2: the repository has no submodules (no .gitmodules, no gitlink in the index or HEAD's tree): the server's own git
//   is unpinned and could recurse into a submodule's .git a tool shell rewrote (a stated limit of spec 8a);
// - the server's version entry pins lean-worker-guard (the guard is what sandboxes every tool shell, so a version
//   without it runs no worker);
// - the tool-shell sandbox: /usr/bin/bwrap (FloorV2.BwrapPath; PATH is never searched) is a regular file owned by root
//   and writable by no one else, as is every folder on its path (m7), and it runs a sandbox of the kind the guard builds
//   (a new pid namespace with its own /proc on a read-only root);
// - the kernel's Yama ptrace_scope is 1 or above (the file read; missing or lower refuses): below it a same-uid process
//   can write pid 1's memory (/proc/1/mem) with no ptrace syscall, so the sandbox's seccomp filter alone would not keep
//   a tool shell from clearing pid 1's parent-death signal (#334, the review's second route);
// - D16 item 2: GET /api/plugin lists no plugin but built-in ones and the version's pinned local folders (m4), and lists
//   the guard from its pinned folder as active. The worker step (V2Client) checks the list again for the session's own
//   location after the create (M1) and after the run (m8). Without the guard no shell runs at all (the floor's shell
//   rules are asks only the guard raises), so these checks are what tells the operator why.
// `opencode2 orchestrator` (P3-12; spec R1) reuses two of them with lean-worker-reload in the guard's place: the version
// entry pins it (RequireReloadPin), and GET /api/plugin lists it active with the same list rule (CheckPluginsAsync with a
// required name), for the default location and for the orchestrator's git root before and after its session's create
// (CheckPluginsAtAsync with a required name, review M1). A worker launch does not need the reload plugin.
// The seams (Options.SandboxProbe, the accepted list, the server handler) are in-process only.

using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;

namespace LeanWorker;

internal static class V2WorkerChecks
{
    /// <summary>
    /// The guard plugin folder every accepted version must pin (spec P2).
    /// </summary>
    public const string GuardName = "lean-worker-guard";

    /// <summary>
    /// The reload plugin folder an orchestrator start needs pinned and active (spec R1, R2; P3-12): it checks an
    /// orchestrator's fill before each model call, steers it to write its handoff at the line, and blocks its tools.
    /// </summary>
    public const string ReloadName = "lean-worker-reload";

    /// <summary>
    /// What is lost without each required plugin, for the refusal's text.
    /// </summary>
    private static readonly Dictionary<string, string> _without = new(StringComparer.Ordinal)
    {
        [GuardName] = "tool shells would run unsandboxed and no v2 worker runs (spec P2)",
        [ReloadName] = "no orchestrator session would be checked against its context line, steered to its handoff or blocked there (spec R1, R2)",
    };

    /// <summary>
    /// How long the plugin list may stay empty after the server started (2.4.2 answers <c>[]</c> until its plugins are
    /// loaded, HX-M7-plugin-load) before the launch is refused.
    /// </summary>
    public static readonly TimeSpan PluginListWait = TimeSpan.FromSeconds(10);

    private static readonly TimeSpan _bwrapTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// D16 item 1: refuses when <paramref name="directory"/> or a folder above it, up to and including the first real
    /// git root (a linked worktree's gitdir counts: its objects and refs are answered through its <c>commondir</c>),
    /// holds <c>.opencode/plugin</c> or <c>.opencode/plugins</c> (any type, a link included). A real git
    /// root (#240) is a <c>.git</c> folder holding a shaped <c>HEAD</c> (a ref or a hex sha — an empty HEAD is no
    /// root, same as for git's validate_headref), <c>objects</c> and <c>refs</c> — answered through a
    /// <c>commondir</c> file for a linked worktree's gitdir — or a gitdir file (strict <c>gitdir: </c> prefix, first
    /// line, one bounded read) naming a folder that holds them — the folder <c>git rev-parse --show-toplevel</c>
    /// answers for, worktrees included. Any other
    /// <c>.git</c> entry — an empty folder (the mount point the tool-shell sandbox's mask leaves behind,
    /// <see cref="FloorV2.IsEmptyFolder"/>), a non-empty folder or a gitdir file that is no repository, one that
    /// cannot be read — does not stop the climb: git, and so 2.4.2's project-plugin search (measured,
    /// <c>HX_V3_project_climb</c>), skips a <c>.git</c> that is no repository and climbs on, measured on to the file
    /// system root, the session's home included (2.4.2 loads <c>~/.opencode/plugin</c> for a session deep under a
    /// non-git home), so when no folder above holds a real git root every folder up to <c>/</c> is checked (fail
    /// closed: more folders checked).
    /// </summary>
    public static void RefuseProjectPlugins(string directory)
    {
        ArgumentNullException.ThrowIfNull(directory);
        string? current = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        List<string> folders = [];
        while (current is not null)
        {
            folders.Add(current);
            if (IsGitRoot(current))
            {
                break;
            }

            current = Path.GetDirectoryName(current);
        }

        foreach (string folder in folders)
        {
            foreach (string name in (string[])["plugin", "plugins"])
            {
                string path = Path.Combine(folder, ".opencode", name);
                if (PluginPins.Entry(path) is not null)
                {
                    throw new LaunchException($"{ContextLine.Escape(path)} exists: opencode 2 loads every file there into the server unpinned (D16, HX-M7-plugin-load), so no v2 run starts in {ContextLine.Escape(directory)}; remove it or run with --opencode v1");
                }
            }
        }
    }

    /// <summary>
    /// Whether <paramref name="folder"/> is a real git root for the climb (<see cref="RefuseProjectPlugins"/>, #240):
    /// its <c>.git</c> is a folder holding a shaped <c>HEAD</c>, <c>objects</c> and <c>refs</c> (the objects and refs
    /// answered through a <c>commondir</c> file for a linked worktree's gitdir), or a gitdir file naming a folder
    /// that holds them — the folder <c>git rev-parse --show-toplevel</c> answers for, worktrees included. Any other
    /// entry (a symlink, another kind, one that cannot be read) is no root: the climb continues (fail closed).
    /// </summary>
    private static bool IsGitRoot(string folder)
    {
        string dotGit = Path.Combine(folder, ".git");
        return EntryTypeOf(dotGit) switch
        {
            EntryType.Directory => HoldsRepository(dotGit),
            EntryType.Regular => GitDirFileTarget(dotGit) is { } gitDir && HoldsRepository(gitDir),
            _ => false,
        };
    }

    /// <summary>
    /// The kind of <paramref name="path"/> (lstat, no link followed), or null when it is missing or cannot be
    /// examined (<see cref="PluginPins.Entry"/> wraps the read error): no root, the climb continues (fail closed).
    /// </summary>
    private static EntryType? EntryTypeOf(string path)
    {
        try
        {
            return PluginPins.Entry(path)?.Type;
        }
        catch (LaunchException)
        {
            return null;
        }
    }

    /// <summary>
    /// The folder the gitdir file <paramref name="dotGit"/> names — <c>gitdir: &lt;path&gt;</c> on the FIRST line,
    /// git's own read_gitfile rule (the strict prefix, one bounded read: a planted multi-GB file is not read into
    /// memory, #240's review) — resolved as <see cref="FloorV2.LinkedGitDir"/> resolves it, or null when the file
    /// cannot be read or names no path: no root, the climb continues.
    /// </summary>
    private static string? GitDirFileTarget(string dotGit)
    {
        string? first = FirstLine(dotGit);
        return first?.StartsWith("gitdir: ", StringComparison.Ordinal) is true
            ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(first["gitdir: ".Length..].Trim(), Path.GetDirectoryName(dotGit)!))
            : null;
    }

    /// <summary>
    /// The path the file's first line holds (a <c>commondir</c> file: the common dir of a linked worktree's gitdir,
    /// git's own layout), or null when it cannot be read or is empty: no mark, the climb continues. One bounded read.
    /// </summary>
    private static string? CommonDirTarget(string common)
    {
        string? first = FirstLine(common);
        if (string.IsNullOrEmpty(first))
        {
            return null;
        }

        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(first.Trim(), Path.GetDirectoryName(common)!));
    }

    /// <summary>
    /// The file's first line, one bounded read (4 KiB — everything git's own parsers need), or null when the file
    /// cannot be read.
    /// </summary>
    private static string? FirstLine(string file)
    {
        try
        {
            using StreamReader reader = new(file);
            char[] buffer = new char[4096];
            return new string(buffer, 0, reader.Read(buffer, 0, buffer.Length)).Split('\n')[0].TrimEnd('\r');
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Whether <paramref name="gitDir"/> holds a repository's marks (#240, its review): <c>HEAD</c> a regular file
    /// whose first line is a ref or a hex sha (git's validate_headref shape — an empty HEAD is no mark, same as for
    /// git), and <c>objects</c> + <c>refs</c> either in the folder itself or, when a <c>commondir</c> file names a
    /// folder (a linked worktree's gitdir: HEAD and refs live there, objects in the common dir), in THAT folder —
    /// the in-process shape of a folder <c>git rev-parse --show-toplevel</c> answers for; an entry that cannot be
    /// examined is no mark (the climb continues).
    /// </summary>
    private static bool HoldsRepository(string gitDir)
    {
        if (!HeadShape(Path.Combine(gitDir, "HEAD")))
        {
            return false;
        }

        if (EntryTypeOf(Path.Combine(gitDir, "objects")) is EntryType.Directory
            && EntryTypeOf(Path.Combine(gitDir, "refs")) is EntryType.Directory)
        {
            return true;
        }

        // A linked worktree's gitdir holds HEAD and refs but its objects live in the common dir (the `commondir`
        // file names it, git's own layout — .git/worktrees/<name>): the marks are answered there.
        return EntryTypeOf(Path.Combine(gitDir, "commondir")) is EntryType.Regular
            && CommonDirTarget(Path.Combine(gitDir, "commondir")) is { } common
            && EntryTypeOf(Path.Combine(common, "objects")) is EntryType.Directory
            && EntryTypeOf(Path.Combine(common, "refs")) is EntryType.Directory;
    }

    /// <summary>
    /// Whether <paramref name="head"/>'s first line is a ref (<c>ref: refs/…</c>) or a hex sha — git's
    /// validate_headref shape; an unreadable or shapeless HEAD (empty, other text) is no mark.
    /// </summary>
    private static bool HeadShape(string head)
    {
        if (EntryTypeOf(head) is not EntryType.Regular || FirstLine(head) is not { } line)
        {
            return false;
        }

        return line.StartsWith("ref: ", StringComparison.Ordinal)
            || (line.Length is 40 or 64 && line.All(c => char.IsAsciiHexDigit(c)));
    }

    /// <summary>
    /// N2 (spec 8a, stated limits): refuses when the repository <paramref name="directory"/> lies in has submodules: a
    /// <c>.gitmodules</c> entry (any type) at its top level, or a gitlink (mode 160000) in its index or in <c>HEAD</c>'s
    /// tree. A tool shell can write a submodule's <c>.git</c> (its own config, its own filters), and the opencode 2
    /// server's own git (its snapshots) is not pinned, so it could recurse into it outside the sandbox. A directory that
    /// is not in a git work tree passes (nothing runs git there); a git answer that cannot be read refuses.
    /// </summary>
    public static async Task RefuseSubmodulesAsync(string directory)
    {
        ArgumentNullException.ThrowIfNull(directory);
        Git.Result? top = await Git.RunResultAsync(directory, "rev-parse", "--show-toplevel").ConfigureAwait(false);
        if (top is null || top.ExitCode is not 0 || top.Stdout.Trim() is not { Length: > 0 } root)
        {
            return;
        }

        string refusal = $"so no v2 run starts in {ContextLine.Escape(directory)} (spec 8a: a tool shell could rewrite a submodule's .git, which the server's unpinned git recurses into outside the sandbox); run with --opencode v1";
        string modules = Path.Combine(root, ".gitmodules");
        if (PluginPins.Entry(modules) is not null)
        {
            throw new LaunchException($"{ContextLine.Escape(modules)} exists: the repository has submodules, {refusal}");
        }

        Git.Result? index = await Git.RunResultAsync(root, "ls-files", "--stage", "-z").ConfigureAwait(false);
        if (index is null || index.ExitCode is not 0)
        {
            throw new LaunchException($"the index of {ContextLine.Escape(root)} cannot be listed, so whether it holds a submodule is not known, {refusal}");
        }

        if (Gitlink(index.Stdout) is { } staged)
        {
            throw new LaunchException($"the index of {ContextLine.Escape(root)} holds the submodule {ContextLine.Escape(staged)}, {refusal}");
        }

        Git.Result? head = await Git.RunResultAsync(root, "rev-parse", "--verify", "--quiet", "HEAD^{tree}").ConfigureAwait(false);
        if (head is null || head.ExitCode is not 0)
        {
            // No commit yet (an unborn branch): HEAD has no tree to hold a gitlink.
            return;
        }

        Git.Result? tree = await Git.RunResultAsync(root, "ls-tree", "-r", "-z", "--full-tree", head.Stdout.Trim()).ConfigureAwait(false);
        if (tree is null || tree.ExitCode is not 0)
        {
            throw new LaunchException($"HEAD's tree of {ContextLine.Escape(root)} cannot be listed, so whether it holds a submodule is not known, {refusal}");
        }

        if (Gitlink(tree.Stdout) is not { } committed)
        {
            return;
        }

        throw new LaunchException($"HEAD of {ContextLine.Escape(root)} holds the submodule {ContextLine.Escape(committed)}, {refusal}");
    }

    /// <summary>
    /// The path of the first gitlink (mode <c>160000</c>) in a NUL-separated <c>ls-files --stage</c> or <c>ls-tree</c>
    /// listing (<c>&lt;mode&gt; ...\t&lt;path&gt;</c>), or null.
    /// </summary>
    internal static string? Gitlink(string listing)
    {
        ArgumentNullException.ThrowIfNull(listing);
        foreach (string entry in listing.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            if (entry.StartsWith("160000 ", StringComparison.Ordinal))
            {
                int tab = entry.IndexOf('\t', StringComparison.Ordinal);
                return tab >= 0 ? entry[(tab + 1)..] : entry;
            }
        }

        return null;
    }

    /// <summary>
    /// Refuses a version entry that does not pin <see cref="GuardName"/>.
    /// </summary>
    public static void RequireGuardPin(OpencodeVersion entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.Plugins.ContainsKey(GuardName))
        {
            return;
        }

        throw new LaunchException($"opencode-versions.json does not pin {GuardName} for version {ContextLine.Escape(entry.Version)}: without the guard no tool shell is sandboxed, so no v2 worker runs (spec P2)");
    }

    /// <summary>
    /// Refuses a version entry that does not pin <see cref="ReloadName"/> (an orchestrator start, spec R1).
    /// </summary>
    public static void RequireReloadPin(OpencodeVersion entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.Plugins.ContainsKey(ReloadName))
        {
            return;
        }

        throw new LaunchException($"opencode-versions.json does not pin {ReloadName} for version {ContextLine.Escape(entry.Version)}: without it {_without[ReloadName]}, so no opencode 2 orchestrator starts");
    }

    /// <summary>
    /// Why the tool-shell sandbox cannot run on this machine, or null when it can (see the file's header): the kernel's
    /// Yama <c>ptrace_scope</c> (<see cref="PtraceScopeProblem"/>, #334), the bwrap checks, the folder chain and the
    /// sandbox probe.
    /// </summary>
    public static string? SandboxProblem()
    {
        const string bwrap = FloorV2.BwrapPath;
        if (!OperatingSystem.IsLinux())
        {
            return "the tool-shell sandbox (bwrap) runs on Linux only";
        }

        // #334: with ptrace_scope below 1 (or the file missing, so the answer is not known) a same-uid tool shell can
        // write pid 1's memory (/proc/1/mem) with no ptrace syscall, which no seccomp filter can deny; the launch
        // refuses (fail closed).
        if (PtraceScopeProblem() is { } yama)
        {
            return yama;
        }

        try
        {
            int fd = NativeMethods.OpenNonBlocking(bwrap, noFollow: true);
            try
            {
                (uint uid, int mode, bool regular) = NativeMethods.StatOf(fd);
                if (!regular || uid is not 0 || (mode & 0b000_010_010) is not 0)
                {
                    return $"{bwrap} is not a regular file owned by root and writable only by root (owner {uid.ToString(CultureInfo.InvariantCulture)}, mode {Convert.ToString(mode, 8)})";
                }
            }
            finally
            {
                NativeMethods.Close(fd);
            }
        }
        catch (IOException ex)
        {
            return $"{bwrap} cannot be opened ({ContextLine.Escape(ex.Message)}); install bubblewrap";
        }

        return ChainProblem(bwrap) ?? RunsSandbox(bwrap);
    }

    /// <summary>
    /// #334: reads the kernel's Yama <c>ptrace_scope</c> (<c>/proc/sys/kernel/yama/ptrace_scope</c>) and refuses
    /// (exit 2) when it cannot be read — a missing file is a refusal, not an allow — or when it is below 1: under
    /// the classic scope 0 a same-uid tool shell can open <c>/proc/1/mem</c> and write the sandbox's pid 1 (a
    /// descendant relationship is not enough, the shell is not pid 1's ancestor), clearing the parent-death signal
    /// the abort and timeout kill rests on (#343), and the seccomp filter (<see cref="FloorV2.SeccompFilter"/>)
    /// denies no syscall there to stop it. Scope 1 or above keeps every non-ancestor out, which a tool shell is.
    /// The wording keeps the sandbox-run marker the launch probe's refusals share ("cannot run a sandbox"): the
    /// sandbox cannot run a sandbox it cannot make safe.
    /// </summary>
    public static string? PtraceScopeProblem()
    {
        if (!OperatingSystem.IsLinux())
        {
            return null;
        }

        const string file = "/proc/sys/kernel/yama/ptrace_scope";
        string text;
        try
        {
            text = File.ReadAllText(file).Trim();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"the tool-shell sandbox cannot run a sandbox here: {file} cannot be read ({ContextLine.Escape(ex.Message)}), so whether a tool shell could write pid 1's memory is not known (#334); enable Yama (yama.ptrace_scope) of 1 or above";
        }

        if (!int.TryParse(text, CultureInfo.InvariantCulture, out int scope))
        {
            return $"the tool-shell sandbox cannot run a sandbox here: {file} holds {ContextLine.Escape(text)}, not a ptrace_scope number, so whether a tool shell could write pid 1's memory is not known (#334)";
        }

        return scope < 1
            ? $"the tool-shell sandbox cannot run a sandbox here: {file} is {scope.ToString(CultureInfo.InvariantCulture)}, so a same-uid tool shell can write pid 1's memory (/proc/1/mem) with no ptrace syscall and clear the parent-death signal the abort and timeout kill rests on (#334); set yama.ptrace_scope to 1 or above"
            : null;
    }

    /// <summary>
    /// m7: every folder on the path to <paramref name="file"/> (<c>/usr/bin</c>, <c>/usr</c>, <c>/</c>) is a folder,
    /// not a link, owned by root and writable by no one else (else another user could swap the binary); or why not.
    /// </summary>
    private static string? ChainProblem(string file)
    {
        for (string? folder = Path.GetDirectoryName(file); folder is not null; folder = Path.GetDirectoryName(folder))
        {
            try
            {
                if (PluginPins.Entry(folder)?.Type is not EntryType.Directory)
                {
                    return $"{folder} on the path to {file} is not a folder (a link or missing)";
                }

                int fd = NativeMethods.OpenNonBlocking(folder, noFollow: true);
                try
                {
                    (uint uid, int mode, _) = NativeMethods.StatOf(fd);
                    if (uid is not 0 || (mode & 0b000_010_010) is not 0)
                    {
                        return $"{folder} on the path to {file} is not owned by root and writable only by root (owner {uid.ToString(CultureInfo.InvariantCulture)}, mode {Convert.ToString(mode, 8)})";
                    }
                }
                finally
                {
                    NativeMethods.Close(fd);
                }
            }
            catch (IOException ex)
            {
                return $"{folder} on the path to {file} cannot be checked ({ContextLine.Escape(ex.Message)})";
            }
        }

        return null;
    }

    private static string? RunsSandbox(string bwrap)
    {
        // #343: a missing setpriv is named as such, not as a bwrap failure (the probe below would fail closed either way).
        string setpriv = FloorV2.PidOneDeathSignal[0];
        if (!File.Exists(setpriv))
        {
            return $"{setpriv} is missing (the sandbox's pid 1 starts through `setpriv --pdeathsig KILL`, util-linux 2.33 or later)";
        }

        // #334: the probe installs the seccomp filter too, so a bwrap or a host that cannot (--seccomp unsupported,
        // seccomp unavailable) refuses the launch here rather than at the first shell call.
        (string filter, string? problem) = SeccompProbeFile();
        if (problem is not null)
        {
            return problem;
        }

        try
        {
            return ProbeSandbox(bwrap, filter);
        }
        finally
        {
            try { File.Delete(filter); } catch (IOException) { }
        }
    }

    /// <summary>
    /// The seccomp filter written to a temporary file for the launch probe (<see cref="RunsSandbox"/>, which runs on
    /// Linux only: <see cref="SandboxProblem"/> refused the rest), and its refusal when the filter cannot be written
    /// (fail closed, #334); null refusal: written.
    /// </summary>
    private static (string Path, string? Refusal) SeccompProbeFile()
    {
        string file = Path.Combine(Path.GetTempPath(), "lw-sandbox-probe-" + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture) + ".bpf");
        try
        {
            File.WriteAllBytes(file, FloorV2.SeccompFilter());
            return (file, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The delete must not throw out of this catch (a stale entry it cannot remove): the refusal carries.
            try { File.Delete(file); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return (file, $"the seccomp filter cannot be written ({ContextLine.Escape(ex.Message)}), so the tool-shell sandbox cannot deny ptrace (#334)");
        }
    }

    /// <summary>
    /// The probe itself: bwrap with the sandbox's pid head, <c>--seccomp</c> and the filter on the fd the prefix's tail
    /// opens (the same bash redirection), pid 1 through <see cref="FloorV2.PidOneDeathSignal"/>; null when the sandbox
    /// ran, else why not.
    /// </summary>
    private static string? ProbeSandbox(string bwrap, string filter)
    {
        ProcessStartInfo psi = new("/bin/bash")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
        };
        // #343: pid 1 starts through FloorV2.PidOneDeathSignal, so a missing setpriv (or one without --pdeathsig) fails here.
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add($"exec {FloorV2.SeccompFd.ToString(CultureInfo.InvariantCulture)}< \"$1\" && shift && exec \"$@\"");
        psi.ArgumentList.Add("lw-probe");
        psi.ArgumentList.Add(filter);
        psi.ArgumentList.Add(bwrap);
        foreach (string arg in (string[])["--new-session", "--unshare-pid", "--as-pid-1", "--seccomp", FloorV2.SeccompFd.ToString(CultureInfo.InvariantCulture), "--ro-bind", "/", "/", "--dev", "/dev", "--proc", "/proc", "--", .. FloorV2.PidOneDeathSignal, "/bin/true"])
        {
            psi.ArgumentList.Add(arg);
        }

        try
        {
            using Process process = Process.Start(psi) ?? throw new IOException("the process did not start");
            process.StandardInput.Close();
            if (!process.WaitForExit(_bwrapTimeout))
            {
                process.Kill(entireProcessTree: true);
                return $"{bwrap} did not finish a test sandbox within {_bwrapTimeout.TotalSeconds.ToString(CultureInfo.InvariantCulture)} s";
            }

            if (process.ExitCode is 0)
            {
                return null;
            }

            // The process has exited: its short stderr is read to the end without waiting.
            string first = process.StandardError.ReadToEnd().Split('\n')[0];
            return $"{bwrap} cannot run a sandbox with a new pid namespace and the seccomp filter here (exit {process.ExitCode.ToString(CultureInfo.InvariantCulture)}: {ContextLine.Escape(first.Length > 200 ? first[..200] : first)})";
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return $"{bwrap} could not be started: {ContextLine.Escape(ex.Message)}";
        }
    }

    /// <summary>
    /// D16 item 2: <c>GET /api/plugin</c> (read again every 500 ms while it is empty, up to <see cref="PluginListWait"/>)
    /// lists no plugin of source type <c>local</c> outside <paramref name="entry"/>'s pinned folders under
    /// <paramref name="home"/>, and lists <see cref="GuardName"/> from its folder with state <c>active</c>; each pinned
    /// plugin listed must be active.
    /// </summary>
    public static async Task CheckPluginsAsync(V2Connection server, V2Home home, OpencodeVersion entry, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(home);
        ArgumentNullException.ThrowIfNull(entry);
        CheckPluginList(await DefaultListAsync(server, cancellationToken).ConfigureAwait(false), home, entry, GuardName);
    }

    /// <summary>
    /// The rule of the four-argument <c>CheckPluginsAsync</c> with <paramref name="required"/> (<see cref="GuardName"/>
    /// or <see cref="ReloadName"/>) as the plugin that must be listed active.
    /// </summary>
    public static async Task CheckPluginsAsync(V2Connection server, V2Home home, OpencodeVersion entry, string required, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(home);
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(required);
        CheckPluginList(await DefaultListAsync(server, cancellationToken).ConfigureAwait(false), home, entry, required);
    }

    /// <summary>
    /// <c>GET /api/plugin</c> for the server's default location, read again while empty.
    /// </summary>
    private static async Task<JsonArray> DefaultListAsync(V2Connection server, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(server);
        using Opencode2Api api = new(server);
        (_, JsonArray list) = await ReadUntilListedAsync(async token => (null, await api.PluginsAsync(token).ConfigureAwait(false)), cancellationToken).ConfigureAwait(false);
        return list;
    }

    /// <summary>
    /// <paramref name="read"/>, again every 500 ms while its list is empty, up to <see cref="PluginListWait"/>.
    /// </summary>
    private static async Task<(string? Location, JsonArray List)> ReadUntilListedAsync(
        Func<CancellationToken, Task<(string? Location, JsonArray List)>> read, CancellationToken cancellationToken)
    {
        (string? Location, JsonArray List) answer = await read(cancellationToken).ConfigureAwait(false);
        DateTimeOffset until = DateTimeOffset.UtcNow + PluginListWait;
        while (answer.List.Count is 0 && DateTimeOffset.UtcNow < until)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(500), TimeProvider.System, cancellationToken).ConfigureAwait(false);
            answer = await read(cancellationToken).ConfigureAwait(false);
        }

        return answer;
    }

    /// <summary>
    /// The rule of <see cref="CheckPluginsAsync(V2Connection, V2Home, OpencodeVersion, CancellationToken)"/> for the location <paramref name="directory"/> (M1, m8): the plugin
    /// list asked with the query location[directory] set to it, read again while empty, must answer for that location (its
    /// <c>location.directory</c> the same real path; a server that ignores the query answers for its default location and
    /// so refuses) and pass <see cref="CheckPluginList(JsonArray, V2Home, OpencodeVersion)"/>. Run after the worker session's create (the guard active where
    /// the session runs) and after the run (no plugin was dropped in during it).
    /// </summary>
    public static async Task CheckPluginsAtAsync(V2Connection server, V2Home home, OpencodeVersion entry, string directory, CancellationToken cancellationToken)
    {
        (string? location, JsonArray list) = await ListAtAsync(server, directory, cancellationToken).ConfigureAwait(false);
        CheckListAt(location, list, directory, home, entry, GuardName);
    }

    /// <summary>
    /// The rule of the five-argument <c>CheckPluginsAtAsync</c> with <paramref name="required"/> (<see cref="GuardName"/>
    /// or <see cref="ReloadName"/>) as the plugin that must be listed active at <paramref name="directory"/>: an
    /// opencode 2 orchestrator checks <see cref="ReloadName"/> at its git root before and after its session's create
    /// (P3-12 review M1: a project's own plugin folder or config can drop or add a plugin at that location only).
    /// </summary>
    public static async Task CheckPluginsAtAsync(V2Connection server, V2Home home, OpencodeVersion entry, string directory, string required, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(required);
        (string? location, JsonArray list) = await ListAtAsync(server, directory, cancellationToken).ConfigureAwait(false);
        CheckListAt(location, list, directory, home, entry, required);
    }

    /// <summary>
    /// The location's answer checked: answered for <paramref name="directory"/>, and <paramref name="required"/> active.
    /// </summary>
    private static void CheckListAt(string? location, JsonArray list, string directory, V2Home home, OpencodeVersion entry, string required)
    {
        CheckLocation(location, directory, required);
        CheckPluginList(list, home, entry, required);
    }

    /// <summary>
    /// <c>GET /api/plugin</c> for the location <paramref name="directory"/>, read again while empty.
    /// </summary>
    private static async Task<(string? Location, JsonArray List)> ListAtAsync(V2Connection server, string directory, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(directory);
        using Opencode2Api api = new(server);
        return await ReadUntilListedAsync(async token => await api.PluginsAtAsync(directory, token).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// #351: the sweep tick's re-check: ONE <c>GET /api/plugin?location[directory]=…</c> for the session's location
    /// (no retry loop, <see cref="PluginListWait"/>'s read-again does not apply mid-run), which must answer for that
    /// location (<see cref="CheckLocation(string, string, string)"/>: the session's directory, where this run's worker session was created and
    /// confirmed) and pass <see cref="CheckPluginList(JsonArray, V2Home, OpencodeVersion, string)"/> with
    /// <see cref="GuardName"/> active. A <see cref="LaunchException"/> is definitive (the guard no longer active, an
    /// answer for another location, a plugin outside the pinned set, a shape the launcher cannot read); a transport
    /// failure (no answer in time, the socket down) is not: the caller rides it out and the next tick reads again.
    /// </summary>
    public static async Task SweepTickAsync(V2Connection server, V2Home home, OpencodeVersion entry, string directory, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(home);
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(directory);
        using Opencode2Api api = new(server);
        (string? location, JsonArray list) = await api.PluginsAtAsync(directory, cancellationToken).ConfigureAwait(false);
        CheckListAt(location, list, directory, home, entry, GuardName);
    }

    /// <summary>
    /// Refuses a plugin list answered for another location than <paramref name="directory"/> (the seam unit tests use).
    /// </summary>
    internal static void CheckLocation(string? location, string directory) => CheckLocation(location, directory, GuardName);

    /// <summary>
    /// <see cref="CheckLocation(string?, string)"/> naming <paramref name="required"/> in the refusal.
    /// </summary>
    internal static void CheckLocation(string? location, string directory, string required)
    {
        ArgumentNullException.ThrowIfNull(directory);
        ArgumentNullException.ThrowIfNull(required);
        string asked = ResolvedPath.Of(Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)));
        if (location is not null && Path.IsPathFullyQualified(location)
            && string.Equals(ResolvedPath.Of(Path.TrimEndingDirectorySeparator(location)), asked, StringComparison.Ordinal))
        {
            return;
        }

        string where = required is GuardName ? "where the worker session runs is not known (spec P2)" : "where the orchestrator session runs is not known (spec R1)";
        throw new LaunchException($"GET /api/plugin for the location {ContextLine.Escape(directory)} answered for {(location is null ? "no location" : ContextLine.Escape(location))}, so whether {ContextLine.Escape(required)} is active {where}");
    }

    /// <summary>
    /// The rule of <see cref="CheckPluginsAsync(V2Connection, V2Home, OpencodeVersion, CancellationToken)"/> on one answer (the seam unit tests use).
    /// </summary>
    internal static void CheckPluginList(JsonArray list, V2Home home, OpencodeVersion entry) => CheckPluginList(list, home, entry, GuardName);

    /// <summary>
    /// <see cref="CheckPluginList(JsonArray, V2Home, OpencodeVersion)"/> with <paramref name="required"/> as the plugin
    /// that must be listed active from its pinned folder.
    /// </summary>
    internal static void CheckPluginList(JsonArray list, V2Home home, OpencodeVersion entry, string required)
    {
        ArgumentNullException.ThrowIfNull(list);
        ArgumentNullException.ThrowIfNull(home);
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(required);
        const string what = "GET /api/plugin";
        Dictionary<string, string> pinned = entry.Plugins.Keys.ToDictionary(
            name => name, name => Path.TrimEndingDirectorySeparator(Path.Combine(home.Plugins, name)), StringComparer.Ordinal);
        bool requiredActive = false;
        foreach (JsonNode? node in list)
        {
            if (node is not JsonObject plugin || plugin["source"] is not JsonObject source || Json.Str(source, "type") is not { } type)
            {
                throw SessionInfo.Bad(what, "a plugin has no source.type");
            }

            // m4: only the measured built-in type passes besides the pinned local folders; package, sdk or any other
            // source type refuses.
            if (type is "builtin")
            {
                continue;
            }

            if (type is not "local")
            {
                throw new LaunchException($"the opencode 2 server runs a plugin of source type {ContextLine.Escape(type)}, which is neither built in nor a pinned local folder (D16); remove it and restart the server");
            }

            string path = Json.Str(source, "path") ?? throw SessionInfo.Bad(what, "a local plugin has no source.path");
            string full = Path.IsPathFullyQualified(path) ? path : throw new LaunchException($"the opencode 2 server lists a local plugin at {ContextLine.Escape(path)}, which is not an absolute path (D16)");
            string name = pinned.FirstOrDefault(p => string.Equals(full, p.Value, StringComparison.Ordinal) || full.StartsWith(p.Value + "/", StringComparison.Ordinal)).Key
                ?? throw new LaunchException($"the opencode 2 server runs the local plugin {ContextLine.Escape(path)}, which is not a pinned plugin folder of version {ContextLine.Escape(entry.Version)} (D16); remove it and restart the server");
            string status = Json.Str(plugin["state"] as JsonObject, "status") ?? "(none)";
            if (status is not "active")
            {
                throw new LaunchException($"the pinned plugin {ContextLine.Escape(name)} is listed by the opencode 2 server with state {ContextLine.Escape(status)}, not active (D16, spec P2)");
            }

            requiredActive |= string.Equals(name, required, StringComparison.Ordinal);
        }

        if (requiredActive)
        {
            return;
        }

        throw NotActive(required);
    }

    /// <summary>
    /// The refusal of a plugin list that does not show <paramref name="required"/> active.
    /// </summary>
    private static LaunchException NotActive(string required)
    {
        if (required is GuardName)
        {
            return new LaunchException($"the opencode 2 server does not list {GuardName} as an active plugin (GET /api/plugin), so tool shells would run unsandboxed (spec P2); check the server's log and restart it");
        }

        string without = _without.TryGetValue(required, out string? text) ? text : "the launch cannot go on";
        return new LaunchException($"the opencode 2 server does not list {ContextLine.Escape(required)} as an active plugin (GET /api/plugin), so {without}; check the server's log and restart it");
    }
}
