// The sources of `status` besides the run index (spec T1): the opencode 2 server (when runtime.json has an opencode2
// block), the undelivered wakes (K4's log) and the Claude orchestrator records (T5), the last two under the state
// directory. The server is reached as a v2 launch reaches it, read-only: the password from runtime.json's password file
// (never argv, never an environment variable of this process, never printed), the listener check before any byte is
// sent (ServerProbe: the unit's cgroup), V1's accepted versions; then ServerSource with its deadline. A server that does
// not answer, refuses the password or gives a version not accepted is a stale source (its rows say so), never an exit
// code of `status`. Each connection also runs the launch path's v2 home, password-inside-home and V3 pin checks
// read-only (#266); a failure is a header problem (LaunchProblem), never a refusal. Without an opencode2 block, a record and an open wake the one table is not drawn: the v1 table holds.

namespace LeanWorker;

internal sealed class StatusSources
{
    private readonly Func<CancellationToken, Task<IStatusServer>>? _connect;
    private string? _launchProblem;

    /// <summary>
    /// The sources: <paramref name="connect"/> opens the server (null: no opencode 2 server is configured),
    /// <paramref name="stateRoot"/> holds the wake log and the records (null: none known), <paramref name="configProblem"/>
    /// says why runtime.json could not be read (null: it could, or it is absent).
    /// </summary>
    public StatusSources(Func<CancellationToken, Task<IStatusServer>>? connect, string? stateRoot, string? configProblem)
    {
        _connect = connect;
        StateRoot = stateRoot;
        ConfigProblem = configProblem;
    }

    /// <summary>
    /// No sources: the v1 table only (a test's environment unless it gives its own).
    /// </summary>
    public static StatusSources None { get; } = new(connect: null, stateRoot: null, configProblem: null);

    public bool ServerConfigured => _connect is not null;

    public string? StateRoot { get; }

    public string? ConfigProblem { get; }

    /// <summary>
    /// The limits of each server read (a test shortens the deadline).
    /// </summary>
    public ServerSource.Limits Limits { get; init; } = ServerSource.Limits.Default;

    /// <summary>
    /// The v2 home (runtime.json's <c>opencode2.home</c>) whose pinned reload plugin folder the orchestrators' location
    /// check matches (#295); null (not known, or a test that gives none): every live orchestrator reads "reload plugin
    /// not checked".
    /// </summary>
    public string? V2Home { get; init; }

    /// <summary>
    /// The context line of a Claude record's fill (C4): this user's <c>context-line.json</c> over the shipped one; null
    /// (no fill) when it is invalid or cannot be read. A test gives its own.
    /// </summary>
    public Func<ContextLine?> ContextLines { get; init; } = () => HostContextLine();

    private static ContextLine? HostContextLine()
    {
        try
        {
            return ContextLine.Load(ConfigDir.FromEnvironment());
        }
        catch (Exception ex) when (ex is LaunchException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// This process's sources: runtime.json from the environment and the state directory <paramref name="variable"/> names.
    /// </summary>
    public static StatusSources Host(Func<string, string?> variable)
    {
        ArgumentNullException.ThrowIfNull(variable);
        string? state = StatusIndex.StateRoot(variable);
        RuntimeConfig config;
        try
        {
            config = RuntimeConfig.FromEnvironment();
        }
        catch (LaunchException ex)
        {
            return new StatusSources(connect: null, state, TerminalText.Clean(ex.Message, 300));
        }

        if (config.Opencode2 is not { } server)
        {
            return new StatusSources(connect: null, state, configProblem: null);
        }

        StatusSources? sources = null;
        sources = new StatusSources(async token => await ConnectAsync(server, sources!, token).ConfigureAwait(false), state, configProblem: null) { V2Home = server.Home };
        return sources;
    }

    // #266: every connection of `status` also runs the launch path's password-inside-home check and, once the server's
    // version is known, the V3 pin check, read-only; what they find is a header problem (LaunchProblem), never a refusal.
    private static async Task<IStatusServer> ConnectAsync(Opencode2Config server, StatusSources sources, CancellationToken token)
    {
        V2Connection connection;
        try
        {
            connection = await ConnectVerifiedAsync(server, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ServerSource.Usable(ex, token))
        {
            // No version: only the home and password checks can run; a pin problem found before stays.
            if (LaunchCheck(server, version: null) is { } problem)
            {
                sources.NoteLaunchProblem(problem);
            }

            throw;
        }

        sources.NoteLaunchProblem(LaunchCheck(server, connection.Version));
        return new Opencode2Api(connection);
    }

    /// <summary>
    /// The read-only client of <paramref name="server"/> as `status` reaches it (also the session-start hook's I3 check):
    /// the password file, the verified listener, V1's accepted versions.
    /// </summary>
    internal static async Task<Opencode2Api> ConnectApiAsync(Opencode2Config server, CancellationToken token) =>
        new(await ConnectVerifiedAsync(server, token).ConfigureAwait(false));

    private static async Task<V2Connection> ConnectVerifiedAsync(Opencode2Config server, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(server);
        string password = ServerPassword.Read(server.PasswordFile);
        V2Connection connection = await new ServerProbe().ConnectAsync(server.Url, password, server.Unit, token).ConfigureAwait(false);
        ServerProbe.CheckVersion(connection.Version, OpencodeVersions.Shipped(), server.Url);
        return connection;
    }

    /// <summary>
    /// #266: the checks a v2 launch makes that `status`'s connection does not need, run read-only: the v2 home against
    /// this user's v1 folders (<see cref="V2Home.Create(string, IReadOnlyList{string})"/>), the password file not inside
    /// it (<see cref="Opencode2Runtime.RefusePasswordInsideHome"/>) and, with the server's <paramref name="version"/>, the
    /// home's global config against that version's V3 pins (<see cref="PluginPins.Check"/>, the compaction buffer
    /// recomputed from the host's context line, #297). The header text of the first that fails, or null when they pass.
    /// </summary>
    internal static string? LaunchCheck(Opencode2Config server, string? version)
    {
        ArgumentNullException.ThrowIfNull(server);
        try
        {
            LeanWorker.V2Home home = LeanWorker.V2Home.Create(server.Home, LeanWorker.V2Home.ThisUsersV1Folders());
            Opencode2Runtime.RefusePasswordInsideHome(server.PasswordFile, home);
            if (version is not null)
            {
                PluginPins.Check(home, OpencodeVersions.Shipped().Entry(version)
                    ?? throw new LaunchException($"opencode-versions.json has no entry for the accepted version {ContextLine.Escape(version)}"), recompute: () => CompactionBuffer.ForHost());
            }

            return null;
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
        {
            // Every non-fatal failure is header text, so nothing escapes ConnectAsync (an open connection would leak,
            // and in the connect-failure path the real connect error would be replaced).
            return LaunchProblemText(ex.Message);
        }
    }

    /// <summary>
    /// The header's text of a launch check that failed. It stays while the server is down, hence "as of the last
    /// connection".
    /// </summary>
    internal static string LaunchProblemText(string reason) =>
        "v2 launches would refuse (as of the last connection): " + TerminalText.Clean(reason, 300);

    /// <summary>
    /// #266: why a v2 launch would refuse, as the last connection's checks found it (null: they passed, or none ran yet).
    /// </summary>
    public string? LaunchProblem => Volatile.Read(ref _launchProblem);

    /// <summary>
    /// Records what a connection's launch checks found (a test's connect calls it as the host's does).
    /// </summary>
    internal void NoteLaunchProblem(string? problem) => Volatile.Write(ref _launchProblem, problem);

    /// <summary>
    /// Opens the server; null with the problem when it cannot be (no server configured: null and no problem).
    /// </summary>
    public async Task<(IStatusServer? Server, string? Problem)> OpenAsync(CancellationToken cancellationToken)
    {
        if (_connect is null)
        {
            return (null, null);
        }

        try
        {
            return (await _connect(cancellationToken).ConfigureAwait(false), null);
        }
        catch (Exception ex) when (ServerSource.Usable(ex, cancellationToken))
        {
            return (null, ServerSource.Problem(ex));
        }
    }

    /// <summary>
    /// One read of the server through <paramref name="server"/> (null: the snapshot is stale with
    /// <paramref name="problem"/>); null when no server is configured.
    /// </summary>
    public async Task<ServerSnapshot?> SnapshotAsync(IStatusServer? server, string? problem, IReadOnlyCollection<string> wanted, TimeProvider clock,
        CancellationToken cancellationToken)
    {
        if (!ServerConfigured)
        {
            return null;
        }

        return server is null
            ? ServerSnapshot.Stale(problem ?? "the opencode 2 server cannot be reached", clock.GetUtcNow())
            : await new ServerSource(server, clock, Limits, V2Home).ReadAsync(wanted, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The file sources: the open wakes and the Claude records, each under its own budget.
    /// </summary>
    public (UndeliveredWakes Wakes, List<ClaudeRecordSource.Record> Records) ReadFiles(StatusReader reader)
    {
        Files files = ReadAll(reader);
        return (files.Wakes, files.Records);
    }

    /// <summary>
    /// What one read of the file sources gave: the open wakes, the records, and what the records' read could not give
    /// (#265 m8; null when it gave all).
    /// </summary>
    internal sealed record Files(UndeliveredWakes Wakes, List<ClaudeRecordSource.Record> Records, string? RecordsProblem);

    /// <summary>
    /// The file sources with the records' problem (#265 m8): a listing of the records folder not complete in time, or
    /// cut at <see cref="ClaudeRecordSource.MaxRecords"/>. <paramref name="cache"/> is the watch's transcript cache (#275).
    /// </summary>
    internal Files ReadAll(StatusReader reader, ClaudeRecordSource.FillCache? cache = null)
    {
        ArgumentNullException.ThrowIfNull(reader);
        UndeliveredWakes wakes = UndeliveredWakes.Read(StateRoot, reader.NewBudget());
        (List<ClaudeRecordSource.Record> records, bool complete, int cut) = ClaudeRecordSource.Read(StateRoot, reader, reader.NewBudget(), ContextLines, cache);
        List<string> problems = [];
        if (!complete)
        {
            problems.Add("the Claude records folder was not fully listed in time; some records may be missing");
        }

        if (cut > 0)
        {
            problems.Add(string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"{cut} Claude records not read (at most {ClaudeRecordSource.MaxRecords})"));
        }

        return new Files(wakes, records, problems.Count > 0 ? string.Join("; ", problems) : null);
    }

    /// <summary>
    /// One read of every source for a one-shot listing: the server opened, read and closed.
    /// </summary>
    public async Task<StatusMerge.Inputs> ReadAsync(StatusReader reader, IReadOnlyCollection<string> wanted, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(reader);
        (IStatusServer? server, string? problem) = await OpenAsync(cancellationToken).ConfigureAwait(false);
        using (server)
        {
            ServerSnapshot? snapshot = await SnapshotAsync(server, problem, wanted, reader.Clock, cancellationToken).ConfigureAwait(false);
            Files files = ReadAll(reader);
            return new StatusMerge.Inputs(snapshot, files.Wakes, files.Records) { RecordsProblem = files.RecordsProblem, LaunchProblem = LaunchProblem };
        }
    }
}
