// The opencode 2 runtime (spec section 1, 9, 10), behind the flag: an opencode run with --opencode v2 (or
// opencodeDefault "v2" in runtime.json). Phase 3, slice P3-01 builds only the checks every v2 launch makes before
// anything else (S2, S4, V1, 0.3's home guard; P3-02 adds V3's plugin pins); P3-03 creates and confirms the worker
// session (I4, L1) through the verified connection; a run that passes them stops at NotBuiltYet after that until the
// client lands (P3-04).

namespace LeanWorker;

internal static class Opencode2Runtime
{
    /// <summary>
    /// The checks before a v2 launch, in this order; they write nothing themselves, and LaunchRun runs them right
    /// after the price book and model chain are resolved, before the model is picked (a quota adapter can call the
    /// provider and write its cache) and before the worktree, so a refusal leaves no run behind: runtime.json has an
    /// <c>opencode2</c> block (else exit 2); the v2 home passes <see cref="V2Home.Check"/> against
    /// <paramref name="v1Folders"/> (else exit 2); the password file is not at or under the v2 home's real path (else
    /// exit 2) and is usable (else exit 8); the process listening on the server's URL is verified and the server
    /// answers <c>GET /api/info</c> with a version (else exit 8); <paramref name="accepted"/> lists that version (else
    /// exit 9); the v2 home's global config passes the V3 plugin pins (<see cref="PluginPins.Check"/>) of that
    /// version's entry (else exit 2). Returns the server's version. <paramref name="handler"/> and <paramref name="listener"/> are the
    /// in-process seams of <see cref="ServerProbe"/>.
    /// </summary>
    public static async Task<string> CheckServerAsync(RuntimeConfig config, IReadOnlyList<string> v1Folders, OpencodeVersions accepted,
                                                      HttpMessageHandler? handler, ListenerIdentity? listener, CancellationToken cancellationToken = default) =>
        (await ConnectAsync(config, v1Folders, accepted, handler, listener, cancellationToken).ConfigureAwait(false)).Server.Version;

    /// <summary>
    /// <see cref="CheckServerAsync"/>, returning the verified server (every later call goes through it,
    /// <see cref="Opencode2Api"/>) and the checked v2 home (the TUI line of <c>opencode2 orchestrator</c> names its binary).
    /// </summary>
    public static async Task<(V2Connection Server, V2Home Home)> ConnectAsync(RuntimeConfig config, IReadOnlyList<string> v1Folders, OpencodeVersions accepted,
                                                                             HttpMessageHandler? handler, ListenerIdentity? listener, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(accepted);
        Opencode2Config server = config.Opencode2 ?? throw new LaunchException(config.Present
            ? $"an opencode 2 run needs the opencode2 block (with its url) in {config.File}"
            : $"an opencode 2 run needs {config.File} with an opencode2 block (with its url); the file does not exist");
        V2Home home = V2Home.Create(server.Home, v1Folders);
        RefusePasswordInsideHome(server.PasswordFile, home);
        string password = ServerPassword.Read(server.PasswordFile);
        V2Connection connection = await new ServerProbe(handler, listener: listener).ConnectAsync(server.Url, password, server.Unit, cancellationToken).ConfigureAwait(false);
        string version = connection.Version;
        ServerProbe.CheckVersion(version, accepted, server.Url);
        PluginPins.Check(home, accepted.Entry(version) ?? throw new LaunchException($"opencode-versions.json has no entry for the accepted version {ContextLine.Escape(version)}"));
        return (connection, home);
    }

    /// <summary>
    /// The worker session of a v2 run (I4, L1): created with the launcher's id (<see cref="SessionMeta.SessionId()"/>)
    /// and metadata <c>{track: owner, role: worker, run, owner, generation, runDir}</c> in <paramref name="worktree"/>
    /// (<c>location.directory</c>; the run's worktree, or its workspace without one), then confirmed with a get. Returns
    /// the session id. The continuation's generation (W4: previous + 1) comes with P3-07; until then every worker
    /// session is generation 1.
    /// </summary>
    public static async Task<string> CreateWorkerSessionAsync(V2Connection server, string ownerTrack, string runDir, string worktree, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(runDir);
        string full = Path.GetFullPath(runDir);
        string run = OwnerKeys.RunId(Path.GetFileName(Path.TrimEndingDirectorySeparator(full)))
            ?? throw new LaunchException($"the run dir name of {ContextLine.Escape(full)} is not a run id, so it cannot name an opencode 2 session");
        SessionMeta meta = SessionMeta.ForWorker(ownerTrack, run, generation: 1, full);
        using Opencode2Api api = new(server);
        SessionInfo session = await api.CreateConfirmedAsync(meta, Path.GetFullPath(worktree), cancellationToken).ConfigureAwait(false);
        return session.Id;
    }

    /// <summary>
    /// The check without a server (<c>LeanWorker opencode2 check</c>, the unit's <c>ExecStartPre=</c>; V3, S1):
    /// <paramref name="home"/> has passed <see cref="V2Home.Check"/> (<see cref="V2Home.Create(string, IReadOnlyList{string})"/>),
    /// the installed version is read from the <c>bin/opencode</c> link (<see cref="InstalledVersion"/>) and must be
    /// accepted, and the global config passes <see cref="PluginPins.Check"/> against that version's entry. Returns the
    /// version; each failure is a <see cref="LaunchException"/> (exit 2).
    /// </summary>
    public static string CheckInstalled(V2Home home, OpencodeVersions accepted)
    {
        ArgumentNullException.ThrowIfNull(home);
        ArgumentNullException.ThrowIfNull(accepted);
        string version = InstalledVersion(home, accepted);
        PluginPins.Check(home, accepted.Entry(version) ?? throw new LaunchException($"opencode-versions.json has no entry for the accepted version {ContextLine.Escape(version)}"));
        return version;
    }

    /// <summary>
    /// The version <c>&lt;home&gt;/bin/opencode</c> points at: the link (not followed) must lead exactly to
    /// <c>&lt;home&gt;/lib/&lt;version&gt;/package/bin/opencode</c>, the path <c>opencode2 install</c> writes, a regular
    /// file with no symlink on any component below the home (<see cref="PluginPins.NoLinkDown"/>), and
    /// <paramref name="accepted"/> must accept the version (V1).
    /// </summary>
    internal static string InstalledVersion(V2Home home, OpencodeVersions accepted)
    {
        ArgumentNullException.ThrowIfNull(home);
        ArgumentNullException.ThrowIfNull(accepted);
        string bin = home.Binary;
        if (PluginPins.Entry(bin) is not { Type: EntryType.Symlink })
        {
            throw new LaunchException($"{ContextLine.Escape(bin)} is missing or not a link to lib/<version>/package/bin/opencode (0.5); run LeanWorker opencode2 install <version>");
        }

        string? target;
        try { target = new FileInfo(bin).LinkTarget; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new LaunchException($"cannot read the link {ContextLine.Escape(bin)}: {ContextLine.Escape(ex.Message)}");
        }

        target ??= string.Empty;
        string lib = Path.TrimEndingDirectorySeparator(Path.Combine(home.Root, "lib")) + "/";
        const string suffix = "/" + Opencode2Install.BinaryInPackage;
        string version = target.Length > lib.Length + suffix.Length
            && target.StartsWith(lib, StringComparison.Ordinal) && target.EndsWith(suffix, StringComparison.Ordinal)
            ? target[lib.Length..^suffix.Length]
            : string.Empty;
        if (!Opencode2Install.ValidVersion(version)
            || !string.Equals(target, Path.Combine(home.Lib(version), "package", "bin", "opencode"), StringComparison.Ordinal))
        {
            throw new LaunchException($"{ContextLine.Escape(bin)} leads to {ContextLine.Escape(target)}, not to {ContextLine.Escape(lib)}<version>/{Opencode2Install.BinaryInPackage} (0.5); run LeanWorker opencode2 install <version>");
        }

        if (!accepted.Accepts(version))
        {
            throw new LaunchException($"{ContextLine.Escape(bin)} leads to version {ContextLine.Escape(version)}, which opencode-versions.json does not accept (V1)");
        }

        // No link on any component below the home: lib, lib/<version>, package or package/bin could lead to another tree.
        PluginPins.NoLinkDown(home.Root, target, EntryType.Regular,
            $"the target of {ContextLine.Escape(bin)} (0.5; run LeanWorker opencode2 install {ContextLine.Escape(version)})");
        return version;
    }

    /// <summary>
    /// The stub a v2 run reaches after its checks until the v2 client exists (P3-04): exit 2.
    /// </summary>
    public static LaunchException NotBuiltYet(string version) =>
        new($"the opencode 2 runtime is not built yet (phase 3); the server's version {ContextLine.Escape(version)} passed the checks, run with --opencode v1 meanwhile");

    /// <summary>
    /// Operator ruling G2: a tool shell runs with <c>HOME</c> set to the v2 home, so a password file at or under the
    /// home's real path is refused (exit 2).
    /// </summary>
    internal static void RefusePasswordInsideHome(string passwordFile, V2Home home)
    {
        string realFile = ResolvedPath.Of(passwordFile);
        string realHome = ResolvedPath.Of(home.Root);
        if (!ResolvedPath.IsAtOrUnder(realFile, realHome))
        {
            return;
        }

        throw new LaunchException($"the opencode 2 password file {ContextLine.Escape(passwordFile)} (real path {ContextLine.Escape(realFile)}) is inside the v2 home {ContextLine.Escape(home.Root)} (real path {ContextLine.Escape(realHome)}), where a tool shell whose HOME is the v2 home finds it (plan G2); keep it outside, like the default <state>/opencode2/server.password");
    }
}
