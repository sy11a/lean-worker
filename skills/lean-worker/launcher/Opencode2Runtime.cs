// The opencode 2 runtime (spec section 1, 9, 10), behind the flag: an opencode run with --opencode v2 (or
// opencodeDefault "v2" in runtime.json). Phase 3, slice P3-01 builds only the checks every v2 launch makes before
// anything else (S2, S4, V1, 0.3's home guard; P3-02 adds V3's plugin pins); P3-03 creates and confirms the worker
// session (I4, L1) through the verified connection; P3-04 drives it: the create body's agent and model, the system
// notes as an instruction entry, and the run client (ClientCommand), followed by SessionFollower and stopped by V2Stop.
// P3-05 adds the explicit floor (PermissionFloor: FloorV2, spec P1) and the worker launch checks of V2WorkerChecks
// (D16, the guard and its sandbox, spec P2 and section 8a).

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
    /// version's entry (else exit 2), and its <c>compaction.buffer</c>, when present, is what the host's context line
    /// computes now (else exit 2, #297: raising a line needs a reinstall). Returns the server's version. <paramref name="handler"/> and <paramref name="listener"/> are the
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
        PluginPins.Check(home, accepted.Entry(version) ?? throw new LaunchException($"opencode-versions.json has no entry for the accepted version {ContextLine.Escape(version)}"), recompute: () => CompactionBuffer.ForHost());
        return (connection, home);
    }

    /// <summary>
    /// The worker session of a v2 run (I4, L1): created with the launcher's id (<see cref="SessionMeta.SessionId()"/>)
    /// and metadata <c>{track: owner, role: worker, run, owner, generation, runDir}</c> in <paramref name="worktree"/>
    /// (<c>location.directory</c>; the run's worktree, or its workspace without one), then confirmed with a get. Returns
    /// the confirmed session — its <see cref="SessionInfo.ProjectId"/> seeds the run's fresh
    /// <see cref="Opencode2Api"/> instances (the 2026-12-20 review's MAJOR; the create and the confirm live on the
    /// instance built here, the follower, the stop and the final turn on their own). The generation is the run's (<paramref name="generation"/>: W4, a continuation's is the
    /// previous run's + 1; 1 otherwise). The create body holds the worker's
    /// agent, model and permission floor (<paramref name="worker"/>, plan A1/A8); then, once the
    /// session is confirmed, <paramref name="instructions"/> (the text the v1 path puts into its config's
    /// <c>instructions</c>) as the session's instruction entry <see cref="InstructionKey"/> (A1/G1). Nothing goes
    /// through the client's <c>OPENCODE_CONFIG_CONTENT</c> (ignored under <c>--server</c>).
    /// <para>#364: the create and the confirm are two steps (<see cref="Opencode2Api.ConfirmAsync"/>); a confirm that
    /// fails after the server created the session archives it by the create answer's id
    /// (<see cref="SessionSteps.ArchiveAsync"/>, the orchestrator start's #355 shape) and the failure surfaces with the
    /// archive's outcome noted after the reason (a refusal's detail, #285), so no leftover worker session stays on the
    /// server. A session that is not this create's (<see cref="LaunchException.NotAskedFor"/>: the create answered
    /// another id, or an existing one answered unchanged) is not archived (it may be a live session).</para>
    /// </summary>
    public static async Task<SessionInfo> CreateConfirmedWorkerSessionAsync(V2Connection server, string ownerTrack, string runDir, string worktree,
                                                                              WorkerSessionBody? worker, string? instructions, int generation = ContinueFrom.FirstGeneration,
                                                                              CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(server);
        SessionMeta meta = WorkerMeta(ownerTrack, runDir, generation);
        using Opencode2Api api = new(server);
        string id = meta.SessionId();
        string directory = Path.GetFullPath(worktree);
        SessionInfo created = await api.CreateSessionAsync(id, meta, directory, worker, cancellationToken).ConfigureAwait(false);
        SessionInfo session = await SessionSteps.ConfirmOrArchiveAsync(api, created, id, meta, directory,
            "not this run's session", "and no worker session was started", cancellationToken, worker?.Permissions).ConfigureAwait(false);

        if (instructions is { Length: > 0 })
        {
            await api.PutInstructionAsync(session.Id, InstructionKey, instructions, cancellationToken).ConfigureAwait(false);
        }

        return session;
    }

    /// <summary>
    /// <see cref="CreateConfirmedWorkerSessionAsync"/>'s session id — the id-only shape the callers before the
    /// project scoping took (the 2026-12-20 review's MAJOR).
    /// </summary>
    public static async Task<string> CreateWorkerSessionAsync(V2Connection server, string ownerTrack, string runDir, string worktree,
                                                               WorkerSessionBody? worker, string? instructions, int generation = ContinueFrom.FirstGeneration,
                                                               CancellationToken cancellationToken = default) =>
        (await CreateConfirmedWorkerSessionAsync(server, ownerTrack, runDir, worktree, worker, instructions, generation, cancellationToken).ConfigureAwait(false)).Id;

    /// <summary>
    /// The metadata of the worker session of the run in <paramref name="runDir"/> (of <paramref name="generation"/>,
    /// W4), and so its id (<see cref="SessionMeta.SessionId()"/>: track and run only), known before the session is
    /// created.
    /// </summary>
    public static SessionMeta WorkerMeta(string ownerTrack, string runDir, int generation = ContinueFrom.FirstGeneration)
    {
        ArgumentNullException.ThrowIfNull(runDir);
        string full = Path.GetFullPath(runDir);
        string run = OwnerKeys.RunId(Path.GetFileName(Path.TrimEndingDirectorySeparator(full)))
            ?? throw new LaunchException($"the run dir name of {ContextLine.Escape(full)} is not a run id, so it cannot name an opencode 2 session");
        return SessionMeta.ForWorker(ownerTrack, run, generation, full);
    }

    /// <summary>
    /// The instruction entry key of a worker session's system notes (project notes and the task's system file).
    /// </summary>
    public const string InstructionKey = "lean-worker";

    /// <summary>
    /// The worker's part of the create body: the <c>build</c> agent and the run's model by id (A8), and the
    /// permission floor of <see cref="PermissionFloor"/>.
    /// </summary>
    public static WorkerSessionBody WorkerBody(RunSpec spec, SandboxPaths paths)
    {
        ArgumentNullException.ThrowIfNull(spec);
        return new WorkerSessionBody(WorkerSessionBody.WorkerAgent, spec.Provider, spec.Model, spec.Variant, PermissionFloor(spec, paths));
    }

    /// <summary>
    /// The create body's <c>permissions</c> ruleset (spec P1, plan A1/G1, section 9): <see cref="FloorV2.Build"/> of
    /// the run's profile inputs and <paramref name="paths"/>, never null, so every worker session carries the explicit
    /// floor and no default is relied on.
    /// </summary>
    public static System.Text.Json.Nodes.JsonArray PermissionFloor(RunSpec spec, SandboxPaths paths) => FloorV2.Build(spec, paths);

    /// <summary>
    /// Spec P3: the flags that would let a v2 run skip the floor. <see cref="ClientCommand"/> never passes any of them;
    /// it refuses (an <see cref="InvalidOperationException"/>) an argument list that holds one.
    /// </summary>
    public static readonly string[] ForbiddenFlags = ["--auto", "--yolo", "--dangerously-skip-permissions"];

    /// <summary>
    /// The run client of a v2 run (spec L1, L2): <c>&lt;home&gt;/bin/opencode run --server &lt;url&gt; -s &lt;id&gt; --format json</c>,
    /// the task on stdin as v1 delivers it, no <c>--agent</c> or <c>-m</c> (set on create, A8). Its environment is
    /// <see cref="ClientEnvironment"/> of the launcher's own and <paramref name="server"/>'s password. Its stdout is kept
    /// as <c>run.log</c>, never metered (L2). The password is only in <see cref="Prepared.Env"/>: never in the argv nor
    /// in <see cref="Prepared.CommandText"/> (<c>command.txt</c>), and nothing logs or shows <see cref="Prepared.Env"/>.
    /// </summary>
    public static Prepared ClientCommand(V2Home home, V2Connection server, string sessionId, string workingDirectory)
    {
        ArgumentNullException.ThrowIfNull(home);
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(sessionId);
        Dictionary<string, string?> env = ClientEnvironment(home, server, System.Environment.GetEnvironmentVariables());
        string url = server.Url.ToString().TrimEnd('/');
        List<string> args = ["run", "--server", url, "-s", sessionId, "--format", "json"];
        if (args.Exists(a => ForbiddenFlags.Contains(a, StringComparer.Ordinal)))
        {
            throw new InvalidOperationException("the run client's arguments hold a flag that skips the permission floor (spec P3)");
        }

        return new Prepared(home.Binary, args, env, home.Binary + " " + string.Join(' ', args.Select(a => Runtimes.Quote(a))),
            ScratchDirectory: null, WorkingDirectory: workingDirectory);
    }

    /// <summary>
    /// The password variables a client could take the server's password from. The launcher's own values of both are
    /// removed from the run client's environment; the run client then gets exactly <see cref="ClientPasswordVariable"/>,
    /// set to the server's password, and never <c>OPENCODE_SERVER_PASSWORD</c>.
    /// </summary>
    public static readonly string[] PasswordVariables = ["OPENCODE_SERVER_PASSWORD", "OPENCODE_PASSWORD"];

    /// <summary>
    /// The one password variable the run client gets (spec L1, operator decision #232): 2.4.2's <c>run --server</c>
    /// does not read <c>service.json</c> and, with no password variable, exits 1 ("requires a password; set
    /// OPENCODE_PASSWORD"; harness case HX-L1-client).
    /// </summary>
    public const string ClientPasswordVariable = "OPENCODE_PASSWORD";

    /// <summary>
    /// The run client's environment as changes to <paramref name="launcher"/> (the launcher's own environment; a
    /// harness passes one of its own, for example with a password variable set, to observe what the client gets): every
    /// variable of <paramref name="launcher"/> removed (null), then <see cref="V2Home.Environment"/>, then PATH and LANG
    /// from <paramref name="launcher"/>, then <see cref="ClientPasswordVariable"/> set to <paramref name="server"/>'s
    /// password (read from the password file and verified with the connection, S2-S4). So none of
    /// <see cref="V2Home.ClearedVariables"/>, no config content, no password taken from <paramref name="launcher"/>,
    /// and no <c>OPENCODE_SERVER_PASSWORD</c> (that would be an <see cref="InvalidOperationException"/>). Only the v2
    /// run client gets this environment: gates, hooks and the v1 worker never see the server's password.
    /// </summary>
    internal static Dictionary<string, string?> ClientEnvironment(V2Home home, V2Connection server, System.Collections.IDictionary launcher)
    {
        ArgumentNullException.ThrowIfNull(home);
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(launcher);
        Dictionary<string, string?> env = new(StringComparer.Ordinal);
        foreach (string name in launcher.Keys.OfType<string>())
        {
            env[name] = null;
        }

        foreach ((string name, string value) in home.Environment())
        {
            env[name] = value;
        }

        foreach (string name in (string[])["PATH", "LANG"])
        {
            if (launcher[name] is string { Length: > 0 } value)
            {
                env[name] = value;
            }
        }

        if (PasswordVariables.Any(p => env.TryGetValue(p, out string? v) && v is not null))
        {
            throw new InvalidOperationException("the run client's environment would carry a password variable of the launcher or the v2 home");
        }

        env[ClientPasswordVariable] = server.Password;
        return env;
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
