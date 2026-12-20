// `LeanWorker opencode2 succeed --track <t> [--dry-run] [--json]` (spec R7, design §3.3-3.4; amended by #491's R9 —
// the revert-restart is the PRIMARY path): the external succession trigger the tick calls. It re-evaluates the
// six-part signal under the track's succession lock (<state>/tracks/<track@>.succession.lock, HeldFile's exclusive
// open — the dispatch lease's decision-lock pattern, the same folder, the same mechanism; it serialises two ticks
// and two verbs, and it is not the dispatch lease: a succession is not a launch and never takes or refuses on one),
// and decides:
//
//   - revert (the PRIMARY arm, spec R9): the six hold, the declaration gate passed, no successor exists, and the
//     reload plugin does NOT cover the session (R9's transition rule — the arm REFUSES on a covered session until
//     the plugin-obligations slice deploys the hold and the revert detection; the check is R1's location check,
//     fail closed). The arm persists the authoritative pending-prompt row (verified on disk, THIS attempt's ids),
//     stages the boundary on the listing's OLDEST ROW whatever its type, commits (the history empties under the
//     same session id), and prompts the same session from the handoff with the id salted with the boundary target.
//     The busy 409 is a typed outcome ridden out, bounded by the ride-out (tick latency + ride-out < hold, R9's
//     invariant); every refused rung hands over to the landed fallback ladder below with the plan's spawn plan —
//     a refused commit first clears the staged boundary and confirms `revert` null, and the handover retires the
//     row. The next tick resumes the commit-succeeded-prompt-failed rung off the authoritative row, prompt only if
//     the boundary target is gone from the listing, past the retries parking needs-attention and dropping the row.
//   - spawn (the FALLBACK, R3/R7): drives the spawn ladder (SuccessionLadder): the agent staged into the successor's
//     project scope, the successor spawned by its deterministic id, the synthetic steer carrying the handoff pointer
//     and the next round, the successor's first step waited for (#301's rule, 10 minutes), and only then the
//     predecessor archived (Q5: archive only, an interrupt for a demonstrably running turn — the #300 path).
//   - skip or refuse: nothing to act on, or the guard's refusal.
//
// Exit codes: 0 done or skipped (a skip is the done state: nothing to act on, or the plugin path got there first),
// 2 refused or failed — the decision's refuse, a usage error, a failed ladder step, or a failed revert rung whose
// reason and notice the state row carries (<state>/succession/<track@>.json). --json prints the decision object on
// stdout in every decided case and keeps the exit; the arms' plain result lines are suppressed there, their failures
// still go to stderr, and a revert arm that hands over to the fallback prints the fallback's own decision object
// (decision "spawn", the failed rung in the reason — the tick reads the last object on stdout). The decision
// vocabulary is "spawn" | "skip" | "refuse" | "revert" over the landed eight keys. The reason names the rule, never
// a file's content.

using System.Globalization;
using System.Text.Json.Nodes;

namespace LeanWorker;

internal static class SuccessionCommand
{
    public const string Usage = "usage: LeanWorker opencode2 succeed --track <repo>[/<name>] [--dry-run] [--json] (a refusal exits 2; with --json the decision object still prints)";

    /// <summary>
    /// How long a tick or verb waits for another tick or verb's succession decision; both hold the lock for the
    /// read model's calls, and the kernel frees it when a holder dies, so only a live decision is waited for (the
    /// dispatch lease's wait).
    /// </summary>
    internal static readonly TimeSpan LockWait = TrackLeases.LockWait;

    /// <summary>
    /// The suffix of the succession lock: <c>&lt;track@&gt;.<see cref="LockSuffix"/></c>, held exclusively
    /// (HeldFile) while a tick or verb re-evaluates the signal and, from slice 3 on, drives the ladder.
    /// </summary>
    public const string LockSuffix = ".succession.lock";

    /// <summary>
    /// What the verb takes from its host (the in-process seam of a test): the verified server (the checks of a v2
    /// launch: exit 2, 8 or 9), this process's environment (the state root), and the clock.
    /// </summary>
    internal sealed record Host(Func<CancellationToken, Task<(V2Connection Server, V2Home Home)>> Connect, Func<string, string?> Env, TimeProvider Clock)
    {
        /// <summary>
        /// The #298 denied places of the handoff read; this host's own when null (the passwd entry's home, $HOME,
        /// runtime.json's v2 home and password file).
        /// </summary>
        public SuccessionHandoff.Places? Places { get; init; }

        /// <summary>
        /// The read model the decision runs over when injected (the fake pattern of a unit test: it scripts the
        /// server's answers and reads no environment, registry or filesystem); null: this host's own
        /// <c>RealApi</c> — its line read, registry read and handoff read hit this machine.
        /// </summary>
        public ISuccessionApi? Read { get; init; }

        /// <summary>
        /// The ladder's waits (a rig passes shorter ones, never through the environment); null:
        /// <see cref="SuccessionLadder.Timing.Default"/>.
        /// </summary>
        public SuccessionLadder.Timing? Timing { get; init; }

        /// <summary>
        /// The revert arm's waits (the ride-out bound and its poll, the prompt retries — a rig passes shorter ones,
        /// never through the environment); null: <see cref="SuccessionRevert.Timing.Default"/>.
        /// </summary>
        public SuccessionRevert.Timing? RevertTiming { get; init; }
    }

    /// <summary>
    /// This process's host: runtime.json from the environment, this user's v1 folders, the accepted list built into
    /// the launcher, the system clock, and the real environment.
    /// </summary>
    public static Host ForHost()
    {
        return new Host(
            async token => await Opencode2Runtime.ConnectAsync(RuntimeConfig.FromEnvironment(), V2Home.ThisUsersV1Folders(), OpencodeVersions.Shipped(),
                handler: null, listener: null, token).ConfigureAwait(false),
            name => Environment.GetEnvironmentVariable(name),
            TimeProvider.System);
    }

    /// <summary>
    /// Runs the verb (after <c>succeed</c>): 0 when the decision is a dry-run's print or a skip, or when the ladder
    /// finished or skipped (the plugin path won); 2 when it refuses — the decision's refuse (with <c>--json</c> too:
    /// the object still prints), the server checks refuse, the lock cannot be had, or a ladder step failed — the
    /// reason on <paramref name="error"/>, the state row's notice and reason carrying it for the next tick. On a
    /// plain refusal the reason goes to <paramref name="error"/>; <c>--json</c> puts the decision object on
    /// <paramref name="output"/> in every decided case (the ladder's own lines are suppressed there).
    /// </summary>
    public static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error, Host? host = null)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);
        try
        {
            host ??= ForHost();
            (string track, bool dryRun, bool json) = Parse(args);
            (V2Connection server, V2Home home) = await host.Connect(CancellationToken.None).ConfigureAwait(false);
            using Opencode2Api client = new(server);
            ISuccessionApi read = host.Read ?? new RealApi(client, host, home);
            return await DecideAsync(track, dryRun, json, host, client, read, output, error).ConfigureAwait(false);
        }
        catch (LaunchRefusedException ex)
        {
            await error.WriteLineAsync($"lean-worker opencode2 succeed: {ex.Message}").ConfigureAwait(false);
            if (ex.Detail is { } detail)
            {
                await error.WriteLineAsync($"lean-worker: {detail}").ConfigureAwait(false);
            }

            return ex.ExitCode;
        }
        catch (Exception ex) when (ex is LaunchException or IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            await error.WriteLineAsync($"lean-worker opencode2 succeed: {ex.Message}").ConfigureAwait(false);
            return 2;
        }
    }

    /// <summary>
    /// The decision under the track's succession lock, then the acting on it (a print, the revert arm, or the
    /// ladder): the lock is released when both are done, and the kernel frees it when a holder dies, so a verb
    /// killed in an arm never holds a tick back. The pending-prompt rung's resume (R9 (d)) runs BEFORE the plan —
    /// on the emptied session the plan's own signal no longer holds, and the row is the state bullet's ONE
    /// authoritative exception; it branches on the listing (prompt only if the boundary target is gone), never on
    /// the row alone. A row that it drops (no boundary, a revert-named park, a gone session) lets the ordinary
    /// re-derived arms decide; a row it acts on returns the exit.
    /// </summary>
    private static async Task<int> DecideAsync(string track, bool dryRun, bool json, Host host, Opencode2Api client, ISuccessionApi read, TextWriter output, TextWriter error)
    {
        FileStream? held = null;
        try
        {
            held = await TakeLockAsync(host.Env, track, host.Clock).ConfigureAwait(false);
            string? statePath = StatusIndex.StateRoot(host.Env) is { } state ? SuccessionState.PathFor(state, track) : null;

            if (statePath is { } path && SuccessionState.ReadFile(path)?.PendingPrompt is { } pending)
            {
                int? resumed = await SuccessionRevert.ResumeAsync(
                    new SuccessionRevert.Run(client, read, Spawn: null, track, path, host.Clock,
                        host.RevertTiming ?? SuccessionRevert.Timing.Default, output, error, Json: json, DryRun: dryRun),
                    pending, CancellationToken.None).ConfigureAwait(false);
                if (resumed is { } exit)
                {
                    return exit;
                }
            }

            SuccessionDecision decision = await SuccessionPlan.DecideAsync(read, track, SuccessionGuard.Default, host.Clock, CancellationToken.None).ConfigureAwait(false);
            return await ActAsync(decision, track, dryRun, json, statePath, host, client, read, output, error).ConfigureAwait(false);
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
    /// The acting on the decision: a refusal's line (plain) and exit 2, the decision's print (--json: the tick's
    /// object; plain: a dry-run's or a skip's line), a real revert — the arm, whose result line is the run's own
    /// output and whose failed rungs exit 2 — and — a real spawn — the ladder, whose result line is the run's own
    /// output and whose failed step exits 2 with its reason. The arm's handover to the fallback (a refused triple
    /// past its rungs) prints the fallback's own decision object under --json (the tick reads the last object on
    /// stdout) and runs the landed ladder unchanged.
    /// </summary>
    private static async Task<int> ActAsync(SuccessionDecision decision, string track, bool dryRun, bool json, string? statePath, Host host, Opencode2Api client, ISuccessionApi read, TextWriter output, TextWriter error)
    {
        if (decision.Kind is SuccessionKind.Refuse && !json)
        {
            await error.WriteLineAsync($"lean-worker opencode2 succeed: refused: {decision.Reason}").ConfigureAwait(false);
            return 2;
        }

        if (json || decision.Kind is not (SuccessionKind.Spawn or SuccessionKind.Revert) || dryRun)
        {
            await output.WriteLineAsync(json ? decision.ToJson(track, dryRun).ToJsonString() : Line(track, dryRun, decision)).ConfigureAwait(false);
        }

        if (decision.Kind is SuccessionKind.Refuse)
        {
            // --json: the object is printed, and the exit still refuses (the tick's slice-4 contract reads a
            // refusal as a failure; the verb's header says a refusal exits 2).
            return 2;
        }

        if (decision.Kind is not (SuccessionKind.Spawn or SuccessionKind.Revert) || dryRun)
        {
            return 0;
        }

        if (decision.Kind is SuccessionKind.Revert)
        {
            return await RevertAsync(decision, track, json, statePath, host, client, read, output, error).ConfigureAwait(false);
        }

        // The ladder (slice 3), still under the decision's lock: the steps re-derive everything from the server, so
        // a verb killed between steps is the next tick's resume at its step.
        return await SuccessionLadder.RunAsync(new SuccessionLadder.Run(client, read, decision.Spawn!, track, host.Env, host.Clock,
            host.Timing ?? SuccessionLadder.Timing.Default, json ? TextWriter.Null : output, error), CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>
    /// The primary path's acting (R9): the arm runs the triple; a rung that hands over runs the landed fallback
    /// ladder on the plan's spawn plan, unchanged (the deterministic ids make any plugin crossing harmless on the
    /// fallback), with the fallback's own decision object printed first under --json.
    /// </summary>
    private static async Task<int> RevertAsync(SuccessionDecision decision, string track, bool json, string? statePath, Host host, Opencode2Api client, ISuccessionApi read, TextWriter output, TextWriter error)
    {
        SuccessionRevert.ArmResult arm = await SuccessionRevert.RunAsync(new SuccessionRevert.Run(client, read, decision.Spawn, track, statePath,
            host.Clock, host.RevertTiming ?? SuccessionRevert.Timing.Default, json ? TextWriter.Null : output, error),
            CancellationToken.None).ConfigureAwait(false);
        if (!arm.FellBack)
        {
            return arm.Exit;
        }

        if (json)
        {
            await output.WriteLineAsync(FallbackJson(track, decision.Spawn!, arm.Reason).ToJsonString()).ConfigureAwait(false);
        }

        return await SuccessionLadder.RunAsync(new SuccessionLadder.Run(client, read, decision.Spawn!, track, host.Env, host.Clock,
            host.Timing ?? SuccessionLadder.Timing.Default, json ? TextWriter.Null : output, error), CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>
    /// The fallback's decision object when the revert arm hands over to the ladder: decision "spawn", the failed
    /// rung in the reason (the tick reads the last object on stdout; the same eight keys).
    /// </summary>
    private static JsonObject FallbackJson(string track, SuccessionSpawn spawn, string reason)
    {
        return new JsonObject
        {
            ["track"] = track,
            ["decision"] = "spawn",
            ["reason"] = reason,
            ["predecessor"] = spawn.PredecessorId,
            ["successor"] = spawn.SuccessorId,
            ["resume"] = false,
            ["needsAttention"] = false,
            ["dryRun"] = false,
        };
    }

    /// <summary>
    /// The decision line a plain (non-json) run prints: a dry-run's would-be ladder, a skip, or a refusal's reason.
    /// A real (non-dry-run) spawn prints no decision line — the ladder's own result line is the run's one line.
    /// </summary>
    private static string Line(string track, bool dryRun, SuccessionDecision d)
    {
        string prefix = $"opencode2 succeed{(dryRun ? " (dry run)" : string.Empty)}: track {track}: ";
        return d.Kind switch
        {
            SuccessionKind.Spawn => prefix + (d.Resume
                ? string.Create(CultureInfo.InvariantCulture,
                    $"would resume the ladder of successor {d.Spawn!.SuccessorId} (generation {d.Spawn.Meta.Generation}): {d.Reason}")
                : string.Create(CultureInfo.InvariantCulture,
                    $"would spawn successor {d.Spawn!.SuccessorId} (generation {d.Spawn.Meta.Generation}) from {d.Spawn.PredecessorId} with handoff {ContextLine.Escape(d.Spawn.HandoffPath)}: {d.Reason}")),
            SuccessionKind.Revert => prefix + $"would revert session {d.Spawn!.PredecessorId} in place (R9: stage the listing's oldest row, commit, and prompt the same session from the handoff {ContextLine.Escape(d.Spawn.HandoffPath)}): {d.Reason}",
            SuccessionKind.Skip => prefix + "skip: " + d.Reason,
            _ => prefix + "refused: " + d.Reason,
        };
    }

    /// <summary>
    /// The track's succession lock (<c>&lt;state&gt;/tracks/&lt;track@&gt;.<see cref="LockSuffix"/></c>, the dispatch
    /// lease's decision-lock pattern: HeldFile's exclusive open, waited at most <see cref="LockWait"/>, the folder
    /// made 0700 and never used through a link). Null, and no lock, when no state directory is known — a dry-run is
    /// read-only, and a track no state names cannot serialise anything.
    /// </summary>
    private static async Task<FileStream?> TakeLockAsync(Func<string, string?> env, string track, TimeProvider clock)
    {
        if (StatusIndex.StateRoot(env) is not { } state)
        {
            return null;
        }

        string folder = Path.Combine(state, TrackLeases.FolderName);
        string path = Path.Combine(folder, RunRecords.TrackFolder(track) + LockSuffix);
        try
        {
            EnsureFolder(folder);
            return await HeldFile.OpenAsync(path, clock, LockWait, "the track's succession lock", " (spec R7)", CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new LaunchException(string.Create(CultureInfo.InvariantCulture,
                $"the succession lock of track {track} ({ContextLine.Escape(path)}) could not be had within {LockWait.TotalSeconds:0} s ({ContextLine.Escape(ex.Message)}): another tick or verb holds it; try again (spec R7)"));
        }
    }

    /// <summary>
    /// The tracks folder, made with mode 0700 when missing; a link there is refused before and after (the dispatch
    /// lease's rule; the opencode2 verbs run on Linux only).
    /// </summary>
    private static void EnsureFolder(string folder)
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        RefuseLink(folder);
        _ = Directory.CreateDirectory(folder, V2HomeFiles.Mode700);
        RefuseLink(folder);
    }

    private static void RefuseLink(string path)
    {
        if (!ResolvedPath.IsLink(path))
        {
            return;
        }

        throw new LaunchException($"{ContextLine.Escape(path)} is a symbolic link; the succession lock is not taken through one (spec R7)");
    }

    private static (string Track, bool DryRun, bool Json) Parse(string[] args)
    {
        string? track = null;
        bool dryRun = false;
        bool json = false;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--track" when track is null && i + 1 < args.Length && args[i + 1].Length > 0:
                    {
                        track = args[++i];
                        break;
                    }

                case "--dry-run" when !dryRun:
                    {
                        dryRun = true;
                        break;
                    }

                case "--json" when !json:
                    {
                        json = true;
                        break;
                    }

                default:
                    throw new LaunchException(Usage);
            }
        }

        if (track is null)
        {
            throw new LaunchException(Usage);
        }

        return OwnerKeys.ValidTrack(track)
            ? (track, dryRun, json)
            : throw new LaunchException(string.Create(CultureInfo.InvariantCulture,
                $"--track needs a track <repo> or <repo>/<name>, each part 1 to {OwnerKeys.TrackPartLength} characters of A-Z, a-z, 0-9 and ._-"));
    }

    /// <summary>
    /// The read model of this host: the verified connection's calls, the context line (the same reader the plugin
    /// drives through <c>context-line --model … --json</c>, unreadable failing closed to null), #298's handoff read,
    /// and the track registry (repositories.json, keyed by the track's repo part; a registry that cannot be read is
    /// an unregistered repo, and the plan refuses rather than inventing a handoff). The plugin-cover check is R1's
    /// own location check (<c>GET /api/plugin?location[directory]=&lt;directory&gt;</c>, matched against the reload
    /// plugin's pinned folder in the v2 home) — R9's transition rule reads it fail closed: a list that cannot be
    /// read counts covered, and the revert arm refuses there.
    /// </summary>
    private sealed class RealApi(Opencode2Api client, Host host, V2Home home) : ISuccessionApi
    {
        public async Task<SessionPage> ListSessionsAsync(string? cursor, CancellationToken cancellationToken) => await client.ListSessionsAsync(cursor, cancellationToken).ConfigureAwait(false);

        public async Task<SessionPage> ListArchivedSessionsAsync(string? cursor, CancellationToken cancellationToken) => await client.ListArchivedSessionsAsync(cursor, cancellationToken).ConfigureAwait(false);

        public async Task<SessionInfo?> GetSessionAsync(string id, CancellationToken cancellationToken) => await client.GetSessionAsync(id, cancellationToken).ConfigureAwait(false);

        public void Seed(string id, string? project) => client.Seed(id, project);

        public async Task<IReadOnlyList<JsonObject>> MessagesAsync(string id, CancellationToken cancellationToken) => await client.MessagesAsync(id, cancellationToken).ConfigureAwait(false);

        public async Task<bool> IsActiveAsync(string id, CancellationToken cancellationToken) => await client.IsActiveAsync(id, cancellationToken).ConfigureAwait(false);

        public async Task<JsonNode?> ModelsAsync(string directory, CancellationToken cancellationToken)
        {
            try
            {
                return await client.GetAsync(OrchestratorReads.ModelsPath(directory), "GET /api/model", cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is LaunchException or HttpRequestException or IOException or TaskCanceledException)
            {
                // A model list that cannot be read leaves the fill unknown (fail closed: not exhausted), never a refusal.
                return null;
            }
        }

        public ContextLineResolution? LineFor(string model)
        {
            try
            {
                return ContextLine.Load(ConfigDir.FromEnvironment()).Resolve(model);
            }
            catch (Exception ex) when (ex is LaunchException or IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        public SuccessionHandoffRead ReadHandoff(string path) => SuccessionHandoff.Read(path, host.Places ?? PlacesForHost(home));

        public async Task<bool> ReloadCoversAsync(string directory, CancellationToken cancellationToken)
        {
            try
            {
                JsonNode? answer = await client.GetAsync(OrchestratorReads.PluginsPath(directory), "GET /api/plugin (location)", cancellationToken).ConfigureAwait(false);
                return OrchestratorReads.ReloadProblem(answer, directory, home.Root) is null;
            }
            catch (Exception ex) when (ex is LaunchException or HttpRequestException or IOException or TaskCanceledException)
            {
                // Fail closed (R9's transition rule): a plugin list that cannot be read counts covered, and the
                // revert arm refuses there — no revert runs where the launcher cannot see the plugin.
                return true;
            }
        }

        public async Task<string?> RegisteredRootAsync(string repo, string directory)
        {
            try
            {
                if (!RepoRegistry.ForHost(RoleTable.ForHost(), VerifyPresets.ForHost()).Entries.TryGetValue(repo, out RegistryEntry? entry))
                {
                    return null;
                }

                // The registry stores only the entry's identity (its git common dir), not the root the track's
                // handoff convention lives under: that root is the session's own directory when the directory
                // belongs to the registered repo — its git identity is the entry's — so a linked worktree's root is
                // the worktree, not the common dir (Q1). A directory git cannot vouch for synthesises nothing.
                string? identity = await RepoRegistry.IdentityAsync(directory).ConfigureAwait(false);
                return identity is not null
                    && string.Equals(identity, Path.TrimEndingDirectorySeparator(entry.GitCommonDir), StringComparison.Ordinal)
                        ? Path.TrimEndingDirectorySeparator(directory)
                        : null;
            }
            catch (Exception ex) when (ex is LaunchException or IOException or UnauthorizedAccessException or InvalidOperationException
                                          or ArgumentException or NotSupportedException or System.Text.Json.JsonException)
            {
                return null;
            }
        }
    }

    /// <summary>
    /// The denied places of this host: the passwd entry's home (unknown: every handoff is refused, fail closed),
    /// $HOME, runtime.json's v2 home and the server's password file (the config already loaded once for the
    /// connection; a config that cannot be read here checks nothing for those two).
    /// </summary>
    private static SuccessionHandoff.Places PlacesForHost(V2Home home) => new(PasswdHomeOrNull(), Environment.GetEnvironmentVariable("HOME"), home.Root, PasswordFileOrNull());

    /// <summary>
    /// The passwd entry's home of this process's user; null when it cannot be read (every handoff is then refused,
    /// fail closed, as the plugin refuses).
    /// </summary>
    private static string? PasswdHomeOrNull()
    {
        try
        {
            return OperatingSystem.IsLinux() ? NativeMethods.PasswdHome() : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// The server's password file from runtime.json's opencode2 block; null when the config cannot be read (the
    /// handoff is then not checked against it, as the plugin's unknown place is).
    /// </summary>
    private static string? PasswordFileOrNull()
    {
        try
        {
            return RuntimeConfig.FromEnvironment().Opencode2?.PasswordFile;
        }
        catch (Exception ex) when (ex is LaunchException or IOException or UnauthorizedAccessException or InvalidOperationException
                                      or ArgumentException or NotSupportedException or System.Text.Json.JsonException)
        {
            return null;
        }
    }
}
