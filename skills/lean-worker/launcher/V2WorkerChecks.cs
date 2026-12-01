// The checks a v2 worker launch makes besides the server's (P3-05; spec P2, section 8a; plan section 9, D16 enforced,
// fail closed), each a refusal (exit 2) before any side effect:
// - D16 item 1: the working directory (and every folder up to its git root) holds no .opencode/plugin or
//   .opencode/plugins, of any type: opencode loads every .ts/.js there with no config entry (HX-M7-plugin-load);
// - the server's version entry pins lean-worker-guard (the guard is what sandboxes every tool shell, so a version
//   without it runs no worker);
// - the tool-shell sandbox: /usr/bin/bwrap (FloorV2.BwrapPath; PATH is never searched) is a regular file owned by root
//   and writable by no one else, as is every folder on its path (m7), and it runs a sandbox of the kind the guard builds
//   (a new pid namespace with its own /proc on a read-only root);
// - D16 item 2: GET /api/plugin lists no plugin but built-in ones and the version's pinned local folders (m4), and lists
//   the guard from its pinned folder as active. The worker step (V2Client) checks the list again for the session's own
//   location after the create (M1) and after the run (m8). Without the guard no shell runs at all (the floor's shell
//   rules are asks only the guard raises), so these checks are what tells the operator why.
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
    /// How long the plugin list may stay empty after the server started (2.4.2 answers <c>[]</c> until its plugins are
    /// loaded, HX-M7-plugin-load) before the launch is refused.
    /// </summary>
    public static readonly TimeSpan PluginListWait = TimeSpan.FromSeconds(10);

    private static readonly TimeSpan _bwrapTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// D16 item 1: refuses when <paramref name="directory"/> or a folder above it, up to and including the first that
    /// holds <c>.git</c> (its git root; without one, only <paramref name="directory"/>), holds
    /// <c>.opencode/plugin</c> or <c>.opencode/plugins</c> (any type, a link included).
    /// </summary>
    public static void RefuseProjectPlugins(string directory)
    {
        ArgumentNullException.ThrowIfNull(directory);
        string? current = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        List<string> folders = [];
        while (current is not null)
        {
            folders.Add(current);
            if (PluginPins.Entry(Path.Combine(current, ".git")) is not null)
            {
                break;
            }

            current = Path.GetDirectoryName(current);
        }

        if (current is null)
        {
            folders = [folders[0]];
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
    /// Why the tool-shell sandbox cannot run on this machine, or null when it can (see the file's header).
    /// </summary>
    public static string? SandboxProblem()
    {
        const string bwrap = FloorV2.BwrapPath;
        if (!OperatingSystem.IsLinux())
        {
            return "the tool-shell sandbox (bwrap) runs on Linux only";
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
        ProcessStartInfo psi = new(bwrap)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
        };
        foreach (string arg in (string[])["--die-with-parent", "--new-session", "--unshare-pid", "--ro-bind", "/", "/", "--dev", "/dev", "--proc", "/proc", "--", "/bin/true"])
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
            return $"{bwrap} cannot run a sandbox with a new pid namespace here (exit {process.ExitCode.ToString(CultureInfo.InvariantCulture)}: {ContextLine.Escape(first.Length > 200 ? first[..200] : first)})";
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
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(home);
        ArgumentNullException.ThrowIfNull(entry);
        using Opencode2Api api = new(server);
        (_, JsonArray list) = await ReadUntilListedAsync(async token => (null, await api.PluginsAsync(token).ConfigureAwait(false)), cancellationToken).ConfigureAwait(false);
        CheckPluginList(list, home, entry);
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
    /// The rule of <see cref="CheckPluginsAsync"/> for the location <paramref name="directory"/> (M1, m8): the plugin
    /// list asked with the query location[directory] set to it, read again while empty, must answer for that location (its
    /// <c>location.directory</c> the same real path; a server that ignores the query answers for its default location and
    /// so refuses) and pass <see cref="CheckPluginList"/>. Run after the worker session's create (the guard active where
    /// the session runs) and after the run (no plugin was dropped in during it).
    /// </summary>
    public static async Task CheckPluginsAtAsync(V2Connection server, V2Home home, OpencodeVersion entry, string directory, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(home);
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(directory);
        using Opencode2Api api = new(server);
        (string? location, JsonArray list) = await ReadUntilListedAsync(async token => await api.PluginsAtAsync(directory, token).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
        CheckLocation(location, directory);
        CheckPluginList(list, home, entry);
    }

    /// <summary>
    /// Refuses a plugin list answered for another location than <paramref name="directory"/> (the seam unit tests use).
    /// </summary>
    internal static void CheckLocation(string? location, string directory)
    {
        ArgumentNullException.ThrowIfNull(directory);
        string asked = ResolvedPath.Of(Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)));
        if (location is not null && Path.IsPathFullyQualified(location)
            && string.Equals(ResolvedPath.Of(Path.TrimEndingDirectorySeparator(location)), asked, StringComparison.Ordinal))
        {
            return;
        }

        throw new LaunchException($"GET /api/plugin for the location {ContextLine.Escape(directory)} answered for {(location is null ? "no location" : ContextLine.Escape(location))}, so whether {GuardName} is active where the worker session runs is not known (spec P2)");
    }

    /// <summary>
    /// The rule of <see cref="CheckPluginsAsync"/> on one answer (the seam unit tests use).
    /// </summary>
    internal static void CheckPluginList(JsonArray list, V2Home home, OpencodeVersion entry)
    {
        ArgumentNullException.ThrowIfNull(list);
        ArgumentNullException.ThrowIfNull(home);
        ArgumentNullException.ThrowIfNull(entry);
        const string what = "GET /api/plugin";
        Dictionary<string, string> pinned = entry.Plugins.Keys.ToDictionary(
            name => name, name => Path.TrimEndingDirectorySeparator(Path.Combine(home.Plugins, name)), StringComparer.Ordinal);
        bool guardActive = false;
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

            guardActive |= name is GuardName;
        }

        if (guardActive)
        {
            return;
        }

        throw new LaunchException($"the opencode 2 server does not list {GuardName} as an active plugin (GET /api/plugin), so tool shells would run unsandboxed (spec P2); check the server's log and restart it");
    }
}
