// `lw run` — tier 1, the door of background work (docs/spec/lw-runs-waits.md, section 1, U1-U6):
// one transient systemd user service, stamped write-ahead (U2), launched with one `systemd-run
// --user` call (U4) that returns at once. The unit's end is an edge (O2) that wakes the owner; the
// verb itself waits for nothing and records nothing in runs.jsonl, status.json or the run index
// (U6). Preconditions in order (U5): the store, its config, the edge hook outside the caller's
// repository, worktree and run dir, the state directory pin of the unit (#382), no name collision,
// the stamp created. Exit 0 launched, 2
// refused with the reason on stderr.

using System.Globalization;
using System.Text.Json.Nodes;

namespace LeanWorker;

internal static class RunCommand
{
    public const string Usage = "run [--track <t>] [--owner-track <o>] [--run <id>] [--deadline <dur>] [--note <text>] -- <command> [args…]";

    /// <summary>
    /// The unit-name alphabet of systemd (U3): every character of <c>lw-&lt;track@&gt;.&lt;run&gt;.service</c> is one of these.
    /// </summary>
    internal static bool InUnitAlphabet(char c) =>
        c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '.' or '_' or '@' or '-';

    /// <summary>
    /// The verb with its inputs: the clock, the environment and the repository name (lookups, so a
    /// test drives the track chain), the caller's directory, the worktree root around it (the folder
    /// the edge hook may not sit in, U5; the repository root is git's own read) and the systemd
    /// contact points (<see cref="SystemdRun"/>). The process's own is <see cref="Host.For"/>.
    /// </summary>
    internal sealed record Host(TimeProvider Clock, Func<string, string?> Env, string Cwd,
        Func<string, Task<string?>> RepositoryName, Func<string, Task<string?>> WorktreeRoot, SystemdRun Systemd)
    {
        public static Host For()
        {
            return new Host(TimeProvider.System,
                name => Environment.GetEnvironmentVariable(name),
                Directory.GetCurrentDirectory(),
                async dir => await Git.RepositoryNameAsync(dir).ConfigureAwait(false),
                async dir => (await Git.RunAsync(dir, "rev-parse", "--show-toplevel").ConfigureAwait(false))?.Trim(),
                SystemdRun.ForHost());
        }
    }

    /// <summary>
    /// The parsed arguments: the two tracks, the run id, the deadline, the note, and the command
    /// behind `--` with its arguments.
    /// </summary>
    internal sealed record Args(string? Track, string? OwnerTrack, string? RunId, TimeSpan? Deadline, string? Note,
        string Command, IReadOnlyList<string> CommandArgs);

    /// <summary>
    /// The verb's work (U1-U6): builds the verb's host — the clock, the environment, the caller's
    /// directory, the repository and worktree roots around it and the systemd contact points — then
    /// gives the pipeline that parses, launches and returns the one stdout line (U6).
    /// </summary>
    internal static Func<Task<string>> Work(string[] args)
    {
        Host host = Host.For();
        return async () => await LaunchAsync(args, host, Console.Error).ConfigureAwait(false);
    }

    /// <summary>
    /// The verb's pipeline (U1-U6): parses the arguments and launches, then gives the one stdout
    /// line (U6) — 0 launched, 2 refused with the reason on <paramref name="errors"/>.
    /// </summary>
    private static async Task<string> LaunchAsync(string[] args, Host host, TextWriter errors)
    {
        Args a = Parse(args);

        // U2: the owner track of the stamp, per the I5 chain; tier 1 has no ownerless launch (none is a refusal, not a
        // warning downgrade, D6). The stamp's track is --track, else the owner track's chain value.
        string owner = (await OwnerKeys.TrackAtLaunchAsync(option: a.OwnerTrack, ownerOption: null, host.Cwd, OwnerKeys.EnvOf(host.Env),
            host.RepositoryName, errors, required: true).ConfigureAwait(false)) ?? throw new LaunchException(OwnerKeys.NoTrackRefusal);
        string track = a.Track ?? owner;
        RefuseDotPart(track, "the track");
        RefuseDotPart(owner, "the owner track");

        // U5, in order: the store and its real folders, its config, the edge hook, the unit's state pin, the collision
        // probe, the stamp.
        string root = SessionCtl.RequireRoot(host.Env);
        SessionCtl.CheckStore(root, SessionCtl.LaunchesName, SessionCtl.WaitsName, SessionCtl.OutboxName, SessionCtl.BinName);
        TimeSpan waitsDefault = SessionCtl.LoadWaitsDefault(root, errors);
        string edge = await EdgeAsync(root, host).ConfigureAwait(false);
        string? pinnedState = PinnedStateDir(host.Env);
        (string unit, string runId, DateTimeOffset deadline) = await ProbeAsync(host, a, track, waitsDefault).ConfigureAwait(false);
        string stampPath = WriteStamp(root, host, a, track, owner, unit, runId, deadline);

        // U4: the launch is one systemd-run --user call, and a failed launch deletes its stamp again, so no stamp for a
        // unit that never started haunts the tick's reconciliation (G3).
        await SystemdLaunchAsync(host.Systemd, edge, pinnedState, a, track, unit, runId, stampPath).ConfigureAwait(false);

        // U6: one line on stdout, and nothing recorded anywhere else (a unit run is not a worker run, D15).
        return $"launched {unit} (track {track}, run {runId}, deadline {RunStatus.Stamp(deadline)}); the unit's end wakes {owner}; register the wait with lw wait";
    }

    /// <summary>
    /// The unit and run id of the launch, and its deadline (U2: --deadline, else the store's waits
    /// default); U3's probe: a unit of that name already loaded is a collision, exit 2 naming the unit.
    /// </summary>
    private static async Task<(string Unit, string RunId, DateTimeOffset Deadline)> ProbeAsync(Host host, Args a, string track, TimeSpan waitsDefault)
    {
        string runId = a.RunId ?? NewRunId(host.Clock.GetLocalNow());
        string unit = UnitName(track, runId);
        IReadOnlyList<string> loaded = await host.Systemd.LoadedUnits(CancellationToken.None).ConfigureAwait(false);
        if (loaded.Contains(unit, StringComparer.Ordinal))
        {
            throw new LaunchException($"{unit} is already loaded (a unit of that name is a collision, U3); pass --run <id> to pick another name");
        }

        return (unit, runId, host.Clock.GetUtcNow() + (a.Deadline ?? waitsDefault));
    }

    /// <summary>
    /// The write-ahead launch stamp (U2), before the launch: UTF-8 JSON, mode 0600, exclusive
    /// create — EEXIST loses the race and the verb refuses (the name is taken).
    /// </summary>
    private static string WriteStamp(string root, Host host, Args a, string track, string owner, string unit, string runId, DateTimeOffset deadline)
    {
        JsonObject stamp = new()
        {
            ["schema"] = 1,
            ["unit"] = unit,
            ["track"] = track,
            ["owner"] = owner,
            ["run"] = runId,
        };
        SessionCtl.AddRecordTail(stamp, deadline, a.Note, host.Clock.GetUtcNow());
        stamp["callerKey"] = OwnerKeys.CallerOf(host.Env, ProcFs.Host).Key;
        string folder = Path.Combine(root, SessionCtl.LaunchesName);
        if (!SessionCtl.WriteNew(folder, unit + ".json", stamp))
        {
            throw new LaunchException($"{unit} is already stamped (its launch name is taken, U2); pass --run <id> to pick another name");
        }

        return Path.Combine(folder, unit + ".json");
    }

    /// <summary>
    /// The one `systemd-run --user` call (U4): argv, no shell, `--collect`, the edge hook in
    /// ExecStopPost, the state directory pinned in Environment when the caller set it (#382: the
    /// hook's ExecStopPost inherits the unit's env, not the caller's session, so without the pin a
    /// store at a non-default LEAN_WORKER_STATE_DIR loses every edge wake to the hook's default-store
    /// resolution), the deadline never passed to systemd (0.4). A failed launch deletes its stamp
    /// again (U4), so no stamp for a unit that never started haunts the tick's reconciliation (G3).
    /// </summary>
    private static async Task SystemdLaunchAsync(SystemdRun systemd, string edge, string? pinnedState, Args a, string track, string unit, string runId, string stampPath)
    {
        List<string> argv =
        [
            "--user",
            "--unit=" + unit,
            "--collect",
            "-p",
            $"Description=lw {track} {runId}",
            "-p",
            $"ExecStopPost={edge} {unit}",
            .. StateDirPin(pinnedState),
            "--",
            a.Command,
            .. a.CommandArgs,
        ];
        try
        {
            string program = SystemdRun.SystemdRunPath();
            (int exit, string error) = await systemd.Run(program, argv, CancellationToken.None).ConfigureAwait(false);
            if (exit is not 0)
            {
                throw new LaunchException(string.Create(CultureInfo.InvariantCulture,
                    $"systemd-run failed (exit {exit}): {SystemdRun.FirstLine(error)}"));
            }
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
        {
            SessionCtl.DeleteQuiet(stampPath);
            throw;
        }
    }

    /// <summary>
    /// The state directory the unit pins (#382): <see cref="StatusIndex.StateDirVariable"/> when the caller set it
    /// to an absolute path (the only form the resolution takes; a relative value is passed over and nothing is
    /// pinned — the hook then resolves the same default store the verb did). The value must be a plain absolute
    /// path a unit line carries unquoted (the sweep timer's rule, <see cref="SweepTimerText.PlainPath"/>), so
    /// anything wilder is refused here, after the edge hook's own path check, before the stamp.
    /// </summary>
    private static string? PinnedStateDir(Func<string, string?> env)
    {
        if (env(StatusIndex.StateDirVariable) is not { Length: > 0 } value || !Path.IsPathFullyQualified(value))
        {
            return null;
        }

        return SweepTimerText.PlainPath(value, StatusIndex.StateDirVariable);
    }

    /// <summary>
    /// The `-p Environment=LEAN_WORKER_STATE_DIR=&lt;state&gt;` pair of U4's argv; empty when no state directory is
    /// pinned (the unit stays as the default-store deployments know it).
    /// </summary>
    private static IReadOnlyList<string> StateDirPin(string? pinnedState) =>
        pinnedState is null ? [] : ["-p", $"Environment={StatusIndex.StateDirVariable}={pinnedState}"];

    /// <summary>
    /// The arguments of the verb (U1). Every argument containing `$` is refused (U4: systemd unescapes
    /// `$$` in unit commands, so a shell variable would reach the unit corrupted); `--` ends the
    /// options, and a command is required.
    /// </summary>
    internal static Args Parse(string[] args)
    {
        RefuseDollar(args);
        int split = EndOfOptions(args);
        string[] command = split < 0 ? [] : args[(split + 1)..];
        if (command.Length is 0)
        {
            throw new LaunchException($"a command is required after --; usage: {Usage}");
        }

        string? track = null;
        string? ownerTrack = null;
        string? run = null;
        TimeSpan? deadline = null;
        string? note = null;
        ArgReader.Read(split < 0 ? args : args[..split], (arg, next) =>
        {
            switch (arg)
            {
                case "--track":
                    {
                        track = CheckTrack(next(), "--track");
                        return true;
                    }

                case "--owner-track":
                    {
                        ownerTrack = CheckTrack(next(), "--owner-track");
                        return true;
                    }

                case "--run":
                    {
                        run = OwnerKeys.RunId(next()) ?? throw new LaunchException(string.Create(CultureInfo.InvariantCulture,
                            $"--run needs a run id of 1 to {OwnerKeys.MaxLength - OwnerKeys.RunPrefix.Length} characters of A-Z, a-z, 0-9, '.', '_' and '-', not '.' or '..'"));
                        return true;
                    }

                case "--deadline":
                    {
                        deadline = StatusOptions.ParseDuration(next(), "--deadline");
                        return true;
                    }

                case "--note":
                    {
                        note = next();
                        return true;
                    }

                default:
                    return false;
            }
        });

        return new Args(track, ownerTrack, run, deadline, note, command[0], command[1..]);
    }

    /// <summary>
    /// U4's hard rule, checked before anything runs: a shell variable in any argument would reach the
    /// unit corrupted (systemd unescapes $$ in unit commands).
    /// </summary>
    private static void RefuseDollar(string[] args)
    {
        foreach (string raw in args)
        {
            if (raw.Contains('$', StringComparison.Ordinal))
            {
                throw new LaunchException($"an argument containing $ is refused (systemd unescapes $$ in unit commands, U4): {ContextLine.Escape(raw)}");
            }
        }
    }

    /// <summary>
    /// The index of the first bare `--` (every option of this verb takes a value, so a `--` never
    /// stands for one); -1 when there is none. The separator itself is an option boundary, never
    /// an option: the verb's options end before it, the unit's command begins after it.
    /// </summary>
    private static int EndOfOptions(string[] args)
    {
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] is "--")
            {
                return i;
            }
        }

        return -1;
    }

    private static string CheckTrack(string value, string option)
    {
        return OwnerKeys.ValidTrack(value) ? value : throw new LaunchException(
            $"{option} needs a track <repo> or <repo>/<name>, each part 1 to {OwnerKeys.TrackPartLength} characters of A-Z, a-z, 0-9 and ._-");
    }

    private static void RefuseDotPart(string track, string what)
    {
        if (!track.Split('/').Any(part => part.StartsWith('.')))
        {
            return;
        }

        throw new LaunchException($"{what} {ContextLine.Escape(track)} has a part that starts with '.'; that is refused before the stamp (T6's rule, U3)");
    }

    /// <summary>
    /// The run id of a stamp without --run (U2): r, the local-time stamp of the second and four hex
    /// digits (bare second-resolution stamps collided under S3's 4-unit bursts).
    /// </summary>
    internal static string NewRunId(DateTimeOffset localNow) => SessionCtl.RecordId('r', localNow);

    /// <summary>
    /// The unit name (U3): lw-, the track with every / written as @, a dot, the run id, .service;
    /// every character inside systemd's unit-name alphabet.
    /// </summary>
    internal static string UnitName(string track, string runId)
    {
        string unit = $"lw-{track.Replace('/', '@')}.{runId}.service";
        if (!unit.All(c => InUnitAlphabet(c)) || unit.Length > 255)
        {
            throw new LaunchException($"the unit name {ContextLine.Escape(unit)} is not inside systemd's unit-name alphabet (A-Z a-z 0-9 . _ @ -)");
        }

        return unit;
    }

    /// <summary>
    /// The edge hook the unit names in ExecStopPost (U5): bin/lw-edge under the store, a regular
    /// file with an execute bit, whose real path and every link on the way lie outside the caller's
    /// repository, worktree and run dir — the msg-relay discipline. Its real path is what the unit
    /// runs; lean-worker never runs it. A path systemd could not parse as one ExecStopPost command
    /// (a space, a specifier or a control character in it) is refused.
    /// </summary>
    private static async Task<string> EdgeAsync(string root, Host host)
    {
        string path = Path.Combine(root, SessionCtl.BinName, SessionCtl.EdgeName);
        if (StatusFile.IsLink(path))
        {
            throw new LaunchException($"{path} is a link; the edge hook must be a regular file (O1's no-links rule)");
        }

        if (!Runnable(path))
        {
            throw new LaunchException($"{path} is missing or is not a regular executable file; install or enable sessionctl");
        }

        List<string> roots = await ExcludedRootsAsync(host).ConfigureAwait(false);
        string real = ResolvedPath.OfWithLinks(path, out IReadOnlyList<string> links);
        string? inside = roots.Find(root_ => ResolvedPath.IsAtOrUnder(real, root_)
                                             || links.Any(link => ResolvedPath.IsAtOrUnder(link, root_)));
        if (inside is not null)
        {
            throw new LaunchException($"{path} (real path {ContextLine.Escape(real)}) lies in {ContextLine.Escape(inside)}; "
                                      + "the edge hook must sit outside the caller's repository, worktree and run dir (U5)");
        }

        if (real.Any(c => c is ' ' or '$' or '%' || char.IsControl(c)))
        {
            throw new LaunchException($"{ContextLine.Escape(real)} cannot be named in ExecStopPost (a space, a specifier or a control character in the path)");
        }

        return real;
    }

    /// <summary>
    /// The folders the edge hook may not sit in (U5), each as it is spelled and as its real path:
    /// the caller's worktree, its repository, and its run dir when one can be told.
    /// </summary>
    private static async Task<List<string>> ExcludedRootsAsync(Host host)
    {
        List<string> excluded = [];
        string? worktree = (await host.WorktreeRoot(host.Cwd).ConfigureAwait(false))?.Trim();
        if (worktree is { Length: > 0 })
        {
            excluded.Add(worktree);
        }

        string? repository = await RepositoryRootAsync(host).ConfigureAwait(false);
        if (repository is { Length: > 0 })
        {
            excluded.Add(repository);
        }

        excluded.AddRange(RunDirs(host));
        List<string> roots = [.. excluded.Where(e => e.Length > 0 && Path.IsPathFullyQualified(e))
            .Select(e => Path.TrimEndingDirectorySeparator(Path.GetFullPath(e)))
            .SelectMany(e => ResolvedPath.Spellings(e)),];
        return roots;
    }

    /// <summary>
    /// The main repository of the caller's directory: the parent of the common git dir (the same
    /// walk <see cref="Git.RepositoryNameAsync"/> makes); null when git does not give one.
    /// </summary>
    private static async Task<string?> RepositoryRootAsync(Host host)
    {
        string? common = (await Git.RunAsync(host.Cwd, "rev-parse", "--git-common-dir").ConfigureAwait(false))?.Trim();
        if (string.IsNullOrEmpty(common))
        {
            return null;
        }

        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(host.Cwd, common)));
        string name = Path.GetFileName(full);
        if (name is ".git")
        {
            return Path.GetDirectoryName(full);
        }

        return name.EndsWith(".git", StringComparison.Ordinal) ? Path.GetDirectoryName(full) : full;
    }

    /// <summary>
    /// The caller's lean-worker run dir when one can be told (LEAN_WORKER_RUN_ID, U5's "run dir"):
    /// the v1 runs root beside the caller, else the state index's track layout. Only folders that
    /// exist are excluded; finding none narrows nothing.
    /// </summary>
    private static List<string> RunDirs(Host host)
    {
        List<string> dirs = [];
        string? runId = OwnerKeys.RunId(host.Env(OwnerKeys.RunIdVariable));
        if (runId is null)
        {
            return dirs;
        }

        string beside = Path.Combine(host.Cwd, ".lean-worker", "runs", runId);
        if (Directory.Exists(beside) && !StatusFile.IsLink(beside))
        {
            dirs.Add(beside);
        }

        string? state = StatusIndex.StateRoot(host.Env);
        string? track = host.Env(OwnerKeys.TrackVariable);
        if (state is null || !OwnerKeys.ValidTrack(track))
        {
            return dirs;
        }

        string v2 = Path.Combine(state, "runs", track!.Replace('/', '@'), runId);
        if (Directory.Exists(v2) && !StatusFile.IsLink(v2))
        {
            dirs.Add(v2);
        }

        return dirs;
    }

    /// <summary>
    /// Whether <paramref name="path"/> is a regular file with an execute bit (as WakeRelayPath judges
    /// msg-relay).
    /// </summary>
    private static bool Runnable(string path)
    {
        if (OperatingSystem.IsLinux())
        {
            return NativeMethods.EntryOf(path) is { } entry && entry.Type is EntryType.Regular && Executable(path);
        }

        return File.Exists(path) && Executable(path);
    }

    private static bool Executable(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            return true;
        }

        const UnixFileMode Execute = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
        return (File.GetUnixFileMode(path) & Execute) is not UnixFileMode.None;
    }
}
