// The sources of `status` besides the run index (spec T1): the opencode 2 server (when runtime.json has an opencode2
// block), the undelivered wakes (K4's log) and the Claude orchestrator records (T5), the last two under the state
// directory. The server is reached as a v2 launch reaches it, read-only: the password from runtime.json's password file
// (never argv, never an environment variable of this process, never printed), the listener check before any byte is
// sent (ServerProbe: the unit's cgroup), V1's accepted versions; then ServerSource with its deadline. A server that does
// not answer, refuses the password or gives a version not accepted is a stale source (its rows say so), never an exit
// code of `status`. Without an opencode2 block, a record and an open wake the one table is not drawn: the v1 table holds.

namespace LeanWorker;

internal sealed class StatusSources
{
    private readonly Func<CancellationToken, Task<IStatusServer>>? _connect;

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

        return new StatusSources(async token => await ConnectAsync(server, token).ConfigureAwait(false), state, configProblem: null) { V2Home = server.Home };
    }

    private static async Task<IStatusServer> ConnectAsync(Opencode2Config server, CancellationToken token) =>
        await ConnectApiAsync(server, token).ConfigureAwait(false);

    /// <summary>
    /// The read-only client of <paramref name="server"/> as `status` reaches it (also the session-start hook's I3 check):
    /// the password file, the verified listener, V1's accepted versions.
    /// </summary>
    internal static async Task<Opencode2Api> ConnectApiAsync(Opencode2Config server, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(server);
        string password = ServerPassword.Read(server.PasswordFile);
        V2Connection connection = await new ServerProbe().ConnectAsync(server.Url, password, server.Unit, token).ConfigureAwait(false);
        ServerProbe.CheckVersion(connection.Version, OpencodeVersions.Shipped(), server.Url);
        return new Opencode2Api(connection);
    }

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
        ArgumentNullException.ThrowIfNull(reader);
        UndeliveredWakes wakes = UndeliveredWakes.Read(StateRoot, reader.NewBudget());
        (List<ClaudeRecordSource.Record> records, _) = ClaudeRecordSource.Read(StateRoot, reader, reader.NewBudget(), ContextLines);
        return (wakes, records);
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
            (UndeliveredWakes wakes, List<ClaudeRecordSource.Record> records) = ReadFiles(reader);
            return new StatusMerge.Inputs(snapshot, wakes, records);
        }
    }
}
