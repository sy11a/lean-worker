// `LeanWorker opencode2 orchestrator [--track <t>] [--handoff <path>]` (spec I2, I3, I6, plan G6, G7): starts an
// opencode 2 orchestrator by creating its session, never a binary. The track is --track, else the repository's name
// (I2: the main worktree's directory name, the same from a linked worktree). The checks of a v2 launch run first (the
// v2 home, the password file, the verified server, V1, V3: exit 2, 8 or 9), then R1 (P3-12): the version entry pins
// lean-worker-reload and GET /api/plugin lists it active, for the default location and for the git root the session is
// placed in (review M1; else exit 2); then I3: a live orchestrator session of the
// track (TrackSessions: role orchestrator, not archived) refuses the start (exit 2), as does a running Claude
// orchestrator record of the track (T5, <state>/orchestrators/<track@>.json, ClaudeRecordSource.TrackHolder: the reader's
// pid rule), checked before the server is reached; so does a record of the track that cannot be judged (#354: cannot be
// read, no usable record, a pid that cannot be checked; fails closed, the message names the file). Else the session is
// created with metadata {track, role: orchestrator, run, owner: track, generation: 1, handoff} in the current directory's
// git root (location.directory), confirmed with a get, the git root's plugin list checked again, and its id and the TUI
// line are printed. A failure after the create (the confirm's GET failing or finding nothing, #355; the plugin check;
// the second list) archives the start's own session, confirmed by reading it back (#285; else "archive it by hand"),
// and refuses; a confirm that finds a session not this start's archives nothing ("not this start's session"): exit
// 8 or 9 with the server check's detail when that is the failure (#285), else exit 2. 2.4.2 has no `attach`, the TUI
// is `<v2 home>/bin/opencode --server <url> -s <id>` (MEASURED.md HX-M7-attach; -s creates a session for an unknown id,
// so only the confirmed id is printed).
//
// One lock for the track (#273, #228): after the server checks and before I3 the start takes the session-start hook's
// exclusive flock on <state>/orchestrators/<track@>.lock (waited for up to Host.LockWait, else exit 2), and holds it
// across the Claude record check (again), the opencode I3 list, the create, the list after it and the plugin check
// after it; it is the only lock taken, released when the start ends or dies (the kernel drops a dead holder's flock).
// The hook holds the same lock across its own opencode check and its record, so a start and a hook, or two starts,
// cannot both pass I3. The list after the create (#228's second belt) still runs: starts with no shared lock (another
// state directory, none known, a track that names no record file, another host on the same server) are kept apart
// there, the newer session archived.

using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace LeanWorker;

internal static class OrchestratorCommand
{
    public const string Usage = "usage: LeanWorker opencode2 orchestrator [--track <repo>[/<name>]] [--handoff <path>]";

    /// <summary>
    /// The handoff file of a track when --handoff is not given, under the git root (G6).
    /// </summary>
    public static readonly string DefaultHandoff = Path.Combine(".lean-worker", "handoff.md");

    /// <summary>
    /// What the command takes from its host, the in-process seam of a test: the working directory, the checks of a v2
    /// launch (the verified server, whose fake handler then answers the session calls too, and the checked v2 home),
    /// and the clock of the run id.
    /// </summary>
    internal sealed record Host(string WorkingDirectory, Func<CancellationToken, Task<(V2Connection Server, V2Home Home)>> Connect, TimeProvider Clock)
    {
        /// <summary>
        /// The state directory holding the Claude orchestrator records (T5); null: none known, no Claude record checked.
        /// </summary>
        public string? StateRoot { get; init; }

        /// <summary>
        /// The /proc a Claude record's pid and the current boot id are read from.
        /// </summary>
        public ProcFs Proc { get; init; } = ProcFs.Host;

        /// <summary>
        /// The accepted list whose entry for the server's version must pin lean-worker-reload (spec R1); the one built
        /// into the launcher unless a test gives its own (the same list <see cref="Connect"/> checks against).
        /// </summary>
        public OpencodeVersions Versions { get; init; } = OpencodeVersions.Shipped();

        /// <summary>
        /// #273: how long the start waits for the track's lock (on <see cref="Clock"/>) before it is refused.
        /// </summary>
        public TimeSpan LockWait { get; init; } = OrchestratorFiles.StartLockWait;
    }

    /// <summary>
    /// This process's host: its working directory, runtime.json from the environment, this user's v1 folders, the
    /// accepted list built into the launcher, the system clock, the state directory and the real /proc.
    /// </summary>
    public static Host ForHost()
    {
        return new Host(Directory.GetCurrentDirectory(),
            async token => await Opencode2Runtime.ConnectAsync(RuntimeConfig.FromEnvironment(), V2Home.ThisUsersV1Folders(), OpencodeVersions.Shipped(),
                handler: null, listener: null, token).ConfigureAwait(false),
            TimeProvider.System)
        {
            StateRoot = StatusIndex.StateRoot(name => Environment.GetEnvironmentVariable(name)),
        };
    }

    /// <summary>
    /// Runs the command with <paramref name="args"/> (after <c>orchestrator</c>): 0 when the session is created, 2 on a
    /// usage error or a refusal (I3 among them), 8 or 9 when the server checks refuse (S4, V1). The reason goes to
    /// <paramref name="error"/>.
    /// </summary>
    public static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error, Host? host = null)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);
        try
        {
            host ??= ForHost();
            (string? trackOption, string? handoffOption) = Parse(args);
            string cwd = host.WorkingDirectory;
            string root = (await Git.RunAsync(cwd, "rev-parse", "--show-toplevel").ConfigureAwait(false))?.Trim() is { Length: > 0 } top
                ? Path.GetFullPath(top)
                : throw new LaunchException($"{ContextLine.Escape(cwd)} is not inside a git repository; an orchestrator session is placed in its git root");
            string track = trackOption ?? await DefaultTrackAsync(cwd).ConfigureAwait(false);
            string handoff = handoffOption is null ? Path.Combine(root, DefaultHandoff) : Path.GetFullPath(handoffOption, cwd);
            RefuseClaudeHolder(host, track);
            (V2Connection server, V2Home home) = await host.Connect(CancellationToken.None).ConfigureAwait(false);
            OpencodeVersion entry = ReloadEntry(host, server);
            await V2WorkerChecks.CheckPluginsAsync(server, home, entry, V2WorkerChecks.ReloadName, CancellationToken.None).ConfigureAwait(false);

            // M1: the plugin list at the session's own location (a project's plugin folder or config applies there only):
            // a refusal here creates no session.
            await V2WorkerChecks.CheckPluginsAtAsync(server, home, entry, root, V2WorkerChecks.ReloadName, CancellationToken.None).ConfigureAwait(false);
            using Opencode2Api api = new(server);
            SessionInfo session = await CreateHeldAsync(host, api, new Checked(server, home, entry, root), track, handoff).ConfigureAwait(false);
            await output.WriteLineAsync($"opencode2 orchestrator: session {session.Id} (track {track}, generation 1, handoff {ContextLine.Escape(handoff)}, directory {ContextLine.Escape(root)})").ConfigureAwait(false);
            await output.WriteLineAsync(TuiLine(home, server.Url, session.Id)).ConfigureAwait(false);
            return 0;
        }
        catch (LaunchRefusedException ex)
        {
            await error.WriteLineAsync($"lean-worker opencode2 orchestrator: {ex.Message}").ConfigureAwait(false);
            if (ex.Detail is { } detail)
            {
                await error.WriteLineAsync($"lean-worker: {detail}").ConfigureAwait(false);
            }

            return ex.ExitCode;
        }
        catch (Exception ex) when (ex is LaunchException or IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            await error.WriteLineAsync($"lean-worker opencode2 orchestrator: {ex.Message}").ConfigureAwait(false);
            return 2;
        }
    }

    /// <summary>
    /// What the checks before I3 gave: the verified server, the v2 home, the version's entry and the git root.
    /// </summary>
    private sealed record Checked(V2Connection Server, V2Home Home, OpencodeVersion Entry, string Root);

    /// <summary>
    /// #273, #228: under the track's lock (<see cref="TrackLockAsync"/>, the one the session-start hook holds), both I3
    /// checks, the create and the checks after it, so neither another start nor a Claude session's hook can pass I3
    /// between them. The confirmed session; a refusal throws.
    /// </summary>
    private static async Task<SessionInfo> CreateHeldAsync(Host host, Opencode2Api api, Checked at, string track, string handoff)
    {
        FileStream? held = await TrackLockAsync(host, track).ConfigureAwait(false);
        try
        {
            RefuseClaudeHolder(host, track);
            await RefuseOpencodeHolderAsync(api, track).ConfigureAwait(false);
            SessionMeta meta = SessionMeta.ForOrchestrator(track, NewRunId(host.Clock), generation: 1, handoff);
            SessionInfo created = await api.CreateSessionAsync(meta.SessionId(), meta, at.Root, CancellationToken.None).ConfigureAwait(false);
            SessionInfo session = await ConfirmOrArchiveAsync(api, created, meta, at.Root).ConfigureAwait(false);
            await CheckAfterCreateAsync(api, at.Server, at.Home, at.Entry, at.Root, session.Id).ConfigureAwait(false);
            await RefuseOlderHolderAsync(api, track, session).ConfigureAwait(false);
            return session;
        }
        finally
        {
            if (held is not null)
            {
                await held.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// I3, the opencode side: a live orchestrator session of <paramref name="track"/> refuses the start (exit 2).
    /// </summary>
    private static async Task RefuseOpencodeHolderAsync(Opencode2Api api, string track)
    {
        TrackSessions sessions = await TrackSessions.FindAsync(api, track, CancellationToken.None).ConfigureAwait(false);
        if (sessions.Live(SessionMeta.Orchestrator) is not { Count: > 0 } live)
        {
            return;
        }

        throw new LaunchException($"track {track} already has a live orchestrator session ({string.Join(", ", live.Select(s => $"{ContextLine.Escape(s.Info.Id)} generation {s.Meta.Generation.ToString(CultureInfo.InvariantCulture)}"))}) (I3); "
                                  + "open that one, archive it first, or start under another track with --track <repo>/<name>");
    }

    /// <summary>
    /// R1 (P3-12): the entry of the server's version, which must pin lean-worker-reload; RunAsync then has
    /// GET /api/plugin (the server's default location, read again while empty, as a worker launch reads it) list it
    /// active from its pinned folder, with only built-in plugins and pinned folders besides. Each refusal is exit 2: a
    /// start without the plugin would leave the orchestrator unchecked against its context line.
    /// </summary>
    private static OpencodeVersion ReloadEntry(Host host, V2Connection server)
    {
        OpencodeVersion entry = host.Versions.Entry(server.Version)
            ?? throw new LaunchException($"opencode-versions.json has no entry for the accepted version {ContextLine.Escape(server.Version)}");
        V2WorkerChecks.RequireReloadPin(entry);
        return entry;
    }

    /// <summary>
    /// M1, after the create (as a worker's step checks its session's location): lean-worker-reload still listed active
    /// at <paramref name="root"/>. A failure archives the new session (<c>PATCH {archived: true}</c>, HX-R3-succession)
    /// and refuses (<see cref="Refusal"/>: exit 2, or a server check's 8 or 9), naming the session and whether the archive
    /// went through (<see cref="ArchiveAsync"/>, read back). P3-13's watch repeats this
    /// check for each live orchestrator (a plugin file added later loads while the server runs).
    /// </summary>
    private static async Task CheckAfterCreateAsync(Opencode2Api api, V2Connection server, V2Home home, OpencodeVersion entry, string root, string sessionId)
    {
        try
        {
            await V2WorkerChecks.CheckPluginsAtAsync(server, home, entry, root, V2WorkerChecks.ReloadName, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (StepFailure(ex))
        {
            throw await ArchivedRefusalAsync(api, ex, sessionId, archived => $"the new orchestrator session {ContextLine.Escape(sessionId)} {archived}").ConfigureAwait(false);
        }
    }

    /// <summary>
    /// #355: the confirmation of the create (L1, <see cref="Opencode2Api.ConfirmAsync"/>). The server answered the
    /// create with <paramref name="created"/>; a confirmation whose GET fails or finds nothing archives that session (its
    /// id is the one the start asked for) and refuses, as the steps after it do: no orphan orchestrator session is left
    /// holding the track. A session that is not this start's (the create answered another id, or an existing session
    /// with this id unchanged: <see cref="LaunchException.NotAskedFor"/>) is not archived (it may be a live one), and the start
    /// is refused.
    /// </summary>
    private static async Task<SessionInfo> ConfirmOrArchiveAsync(Opencode2Api api, SessionInfo created, SessionMeta meta, string root)
    {
        string id = meta.SessionId();
        try
        {
            return await api.ConfirmAsync(created, id, meta, root, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (StepFailure(ex))
        {
            string session = $"the orchestrator session {ContextLine.Escape(created.Id)} the server answered the create with";
            if (ex is LaunchException { NotAskedFor: true } || !string.Equals(created.Id, id, StringComparison.Ordinal))
            {
                throw Refusal(ex, $"{session} is not archived: not this start's session, and no orchestrator was started");
            }

            throw await ArchivedRefusalAsync(api, ex, created.Id, archived => $"{session} {archived}").ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The refusal of a step after the create that failed with <paramref name="ex"/> (<see cref="Refusal"/>): the
    /// session <paramref name="sessionId"/> archived (<see cref="ArchiveAsync"/>), and the note
    /// <paramref name="note"/> gives of the archive's outcome, then "and no orchestrator was started".
    /// </summary>
    private static async Task<LaunchException> ArchivedRefusalAsync(Opencode2Api api, Exception ex, string sessionId, Func<string, string> note)
    {
        string archived = await ArchiveAsync(api, sessionId).ConfigureAwait(false);
        return Refusal(ex, $"{note(archived)}, and no orchestrator was started");
    }

    /// <summary>
    /// #285: the refusal of a step after the create, with <paramref name="note"/> (what became of the new session). A
    /// <see cref="LaunchRefusedException"/> keeps its exit code (8 or 9), its fixed message and its detail, the note added
    /// to the detail; any other failure is exit 2 with the note after its message.
    /// </summary>
    private static LaunchException Refusal(Exception ex, string note)
    {
        return ex is LaunchRefusedException refused
            ? new LaunchRefusedException(refused.ExitCode, refused.Message, refused.Detail is { } detail ? $"{detail}; {note}" : note)
            : new LaunchException($"{ex.Message}; {note}");
    }

    /// <summary>
    /// <c>PATCH {archived: true}</c> of the new session, confirmed by reading it back (#285: <c>GET /api/session/&lt;id&gt;</c>
    /// shows it archived): "is archived", or why not and that it is to be archived by hand (the PATCH failed, the read
    /// back failed, found nothing, or shows it not archived).
    /// </summary>
    private static async Task<string> ArchiveAsync(Opencode2Api api, string sessionId)
    {
        try
        {
            await api.PatchSessionAsync(sessionId, new JsonObject { ["archived"] = true }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception archive) when (StepFailure(archive))
        {
            return $"could not be archived ({archive.Message}); archive it by hand";
        }

        try
        {
            return await api.GetSessionAsync(sessionId, CancellationToken.None).ConfigureAwait(false) switch
            {
                { Archived: true } => "is archived",
                null => "is not confirmed archived (the server answered the archive, but GET finds no such session); check it and archive it by hand",
                _ => "is not archived (the server answered the archive, but the session reads back not archived); archive it by hand",
            };
        }
        catch (Exception read) when (StepFailure(read))
        {
            return $"is not confirmed archived (the server answered the archive, but reading it back failed: {read.Message}); archive it by hand";
        }
    }

    /// <summary>
    /// #273: the track's lock (<c>&lt;state&gt;/orchestrators/&lt;track@&gt;.lock</c>, <see cref="OrchestratorFiles.LockPath"/>,
    /// the session-start hook's), held exclusively, waited for up to <see cref="Host.LockWait"/> on the host's clock; not
    /// had in that time (or a link or other entry at its path, or no access), the start is refused (exit 2). Null, and no
    /// lock, when no state directory is known or the track cannot name a record file: then no Claude record of the track
    /// can exist there either, and two opencode starts are kept apart by <see cref="RefuseOlderHolderAsync"/> alone.
    /// </summary>
    private static async Task<FileStream?> TrackLockAsync(Host host, string track)
    {
        if (host.StateRoot is not { } state || ClaudeRecordSource.RecordPath(state, track) is not { } record)
        {
            return null;
        }

        string folder = Path.GetDirectoryName(record)!;
        string path = OrchestratorFiles.LockPath(folder, track);
        try
        {
            OrchestratorFiles.EnsureFolder(folder);
            return await HeldFile.OpenAsync(path, host.Clock, host.LockWait, OrchestratorFiles.What, OrchestratorFiles.Rule, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (RefusedPath(path))
            {
                // Refused at once (not waited for, held by nobody): a link or another entry at the lock's path.
                throw new LaunchException($"the lock path of track {track} ({ContextLine.Escape(path)}) is refused ({ContextLine.Escape(ex.Message)}): "
                                          + "a link or an entry other than a regular file with one link is there; remove it and try again (I3)");
            }

            throw new LaunchException(string.Create(CultureInfo.InvariantCulture,
                $"the lock of track {track} ({ContextLine.Escape(path)}) could not be had within {host.LockWait.TotalSeconds:0} s ({ContextLine.Escape(ex.Message)}): another orchestrator start or a Claude session's start holds it (I3); try again"));
        }
    }

    /// <summary>
    /// Whether the lock's <paramref name="path"/> holds what <see cref="HeldFile.RefuseOther"/> refuses; false when that
    /// cannot be told.
    /// </summary>
    private static bool RefusedPath(string path)
    {
        try
        {
            return HeldFile.IsOther(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// The failures of a server step after the create (#228) that archive the new session and refuse; the same set for
    /// the archive itself, so a failed archive never replaces the step's reason.
    /// </summary>
    private static bool StepFailure(Exception ex) =>
        ex is LaunchException or IOException or HttpRequestException or OperationCanceledException or InvalidOperationException or UnauthorizedAccessException or ArgumentException;

    /// <summary>
    /// #228, after the create and under the lock: the track listed again; another live orchestrator session created
    /// before <paramref name="own"/> (an older <c>time.created</c>; the same, and a lower id) holds the track, so the own
    /// session is archived and the start refused (exit 2). The newer of two always yields, so of two starts that both got
    /// past I3 (no shared lock: another state directory, none known, another host on the same server) one stays. A list
    /// that fails here archives the own session too: nothing is guessed.
    /// </summary>
    private static async Task RefuseOlderHolderAsync(Opencode2Api api, string track, SessionInfo own)
    {
        TrackSessions after;
        try
        {
            after = await TrackSessions.FindAsync(api, track, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (StepFailure(ex))
        {
            throw await ArchivedRefusalAsync(api, ex, own.Id,
                archived => $"track {track} could not be listed again after the create (I3); the new orchestrator session {ContextLine.Escape(own.Id)} {archived}").ConfigureAwait(false);
        }

        List<TrackSession> older = [.. after.Live(SessionMeta.Orchestrator).Where(s => Older(s.Info, own))];
        if (older.Count is 0)
        {
            return;
        }

        string holder = await ArchiveAsync(api, own.Id).ConfigureAwait(false);
        throw new LaunchException($"track {track} already has a live orchestrator session ({string.Join(", ", older.Select(s => ContextLine.Escape(s.Info.Id)))}), created before this start's (I3); "
                                  + $"the new orchestrator session {ContextLine.Escape(own.Id)} {holder}, and no orchestrator was started");
    }

    /// <summary>
    /// I3, the Claude side (plan G8): a running Claude orchestrator record of <paramref name="track"/> (the reader's pid
    /// rule) refuses the start (exit 2); so does (#354, fails closed) a record of the track that cannot be judged (cannot
    /// be read, no usable record, a pid that cannot be checked), named with what to do. No state directory known:
    /// nothing to check.
    /// </summary>
    private static void RefuseClaudeHolder(Host host, string track)
    {
        if (host.StateRoot is not { } state)
        {
            return;
        }

        (ClaudeRecordSource.Record? live, ClaudeRecordSource.Record? unjudged) = ClaudeRecordSource.TrackHolder(state, track, host.Proc, host.Proc.BootId());
        if (live is { } claude)
        {
            throw new LaunchException($"track {track} already has a live orchestrator: Claude session {ContextLine.Escape(claude.SessionId ?? "(unknown)")}, pid {claude.Pid?.ToString(CultureInfo.InvariantCulture)} (I3, {ContextLine.Escape(claude.File)}); "
                                      + "end that session first, or start under another track with --track <repo>/<name>");
        }

        if (unjudged is not { } record)
        {
            return;
        }

        string who = record.SessionId is null && record.Pid is null
            ? string.Empty
            : $" (Claude session {ContextLine.Escape(record.SessionId ?? "(unknown)")}, pid {record.Pid?.ToString(CultureInfo.InvariantCulture) ?? "(unknown)"})";
        throw new LaunchException($"track {track} has a Claude orchestrator record that cannot be judged: {ContextLine.Escape(record.File)}{who}: {ContextLine.Escape(record.Problem ?? "its state cannot be told")} (I3); "
                                  + "if no Claude session holds the track, remove that file and start again, or start under another track with --track <repo>/<name>");
    }

    /// <summary>
    /// Whether <paramref name="other"/> (not <paramref name="own"/> itself) was created before <paramref name="own"/>: an
    /// older <c>time.created</c>, or the same and a lower id (so of two, exactly one is older).
    /// </summary>
    private static bool Older(SessionInfo other, SessionInfo own)
    {
        if (string.Equals(other.Id, own.Id, StringComparison.Ordinal))
        {
            return false;
        }

        return other.Created < own.Created || (other.Created.Equals(own.Created) && string.CompareOrdinal(other.Id, own.Id) < 0);
    }

    /// <summary>
    /// I2: the name of the repository <paramref name="dir"/> is in (the main worktree's directory name, also from a
    /// linked worktree), which must be a track name; otherwise --track is needed.
    /// </summary>
    public static async Task<string> DefaultTrackAsync(string dir)
    {
        string? name = await Git.RepositoryNameAsync(dir).ConfigureAwait(false);
        return OwnerKeys.ValidTrack(name)
            ? name!
            : throw new LaunchException(name is null
                ? $"{ContextLine.Escape(dir)} is not inside a git repository, so it has no default track (I2); pass --track <repo>[/<name>]"
                : $"the repository name \"{ContextLine.Escape(name)}\" is not a track name (I1); pass --track <repo>[/<name>]");
    }

    /// <summary>
    /// The command that opens <paramref name="sessionId"/> in the TUI of the v2 home (2.4.2: no attach, G7/A4).
    /// </summary>
    public static string TuiLine(V2Home home, Uri url, string sessionId)
    {
        ArgumentNullException.ThrowIfNull(home);
        return $"{ContextLine.Escape(home.Binary)} --server {ServerProbe.Shown(url)} -s {ContextLine.Escape(sessionId)}";
    }

    /// <summary>
    /// The run of an orchestrator session (its <c>run</c> key, and with the track its session id): the start's UTC
    /// time and 8 random hex digits, so a new start never reuses an archived session's id (a create with an existing
    /// id returns that session unchanged).
    /// </summary>
    internal static string NewRunId(TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(clock);
        return string.Create(CultureInfo.InvariantCulture, $"{clock.GetUtcNow():yyyyMMdd-HHmmss}-orchestrator-{RandomNumberGenerator.GetHexString(8, lowercase: true)}");
    }

    private static (string? Track, string? Handoff) Parse(string[] args)
    {
        string? track = null;
        string? handoff = null;
        for (int i = 0; i < args.Length; i += 2)
        {
            string? value = i + 1 < args.Length && args[i + 1].Length > 0 ? args[i + 1] : null;
            switch (args[i])
            {
                case "--track" when track is null && value is not null:
                    {
                        track = OwnerKeys.ValidTrack(value)
                            ? value
                            : throw new LaunchException($"--track needs a track <repo> or <repo>/<name>, each part 1 to {OwnerKeys.TrackPartLength} characters of A-Z, a-z, 0-9 and ._-");
                        break;
                    }

                case "--handoff" when handoff is null && value is not null:
                    {
                        handoff = value;
                        break;
                    }

                default:
                    throw new LaunchException(Usage);
            }
        }

        return (track, handoff);
    }
}
