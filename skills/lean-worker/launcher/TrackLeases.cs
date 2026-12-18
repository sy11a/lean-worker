// The per-track dispatch lease (defect 2, #20-class): <state>/tracks/<track@>.lease.json, schema
// lean-worker.lease/1 — {schema, track, run_dir, run_id, pid, start_ticks, boot_id, started_at}, mode 0600, written
// atomically. One launch (one launcher process; a gate chain's rounds included — each round rewrites the file with
// its own run dir) holds its owner track's lease from just after the owner track resolved and this round's run dir
// is claimed until the whole chain ends: a second launch on the same track refuses (exit 2) while the holder is
// provably alive and its run dir's status.json shows no end — the 2026-12-17/18 train dispatched two production
// writers into the same tree within a minute, twice. The refusal names the in-flight run and the `--after <run>`
// escape; a launch that names the holder itself (--after, or --continue-from of the same run) takes the lease over.
// A holder that is provably gone (another boot, no such pid, other start ticks, exited — the orchestrator records'
// pid liveness, T5 issue #268) is stolen from, so a killed launcher's lease never holds the track; a holder that
// cannot be judged is refused, fail closed (#354's rule), naming the lease file. Runs on other tracks hold leases
// of their own and never see each other. The decision runs under the track's lock (<track@>.lease.lock, HeldFile's
// exclusive open, waited at most <see cref="LockWait"/>), so two launches cannot both steal one dead holder's
// lease; the lock dies with its holder's process, the file is what liveness is judged on. Off Linux, and where no
// state directory is known, a launch holds no lease at all (a v2 launch always has one); on Linux a lease whose own
// identity cannot be read refuses the launch instead of writing one no other launch could ever prove dead.

using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace LeanWorker;

internal static class TrackLeases
{
    public const string Schema = "lean-worker.lease/1";

    /// <summary>
    /// The folder of the lease and lock files under the state root (T6's <c>&lt;state&gt;</c>).
    /// </summary>
    public const string FolderName = "tracks";

    /// <summary>
    /// The suffix of a lease file: <c>&lt;track@&gt;.lease.json</c> (the track with every '/' as '@',
    /// <see cref="RunRecords.TrackFolder"/>).
    /// </summary>
    public const string LeaseSuffix = ".lease.json";

    /// <summary>
    /// The suffix of the decision lock: <c>&lt;track@&gt;.lease.lock</c>, held exclusively (HeldFile) while a launch
    /// judges, takes, steals or releases the track's lease.
    /// </summary>
    public const string LockSuffix = ".lease.lock";

    /// <summary>
    /// How long a launch waits for another launch's take or release decision; both hold the lock for milliseconds,
    /// and the kernel frees it when a holder's process dies, so only a live decision is waited for.
    /// </summary>
    internal static readonly TimeSpan LockWait = TimeSpan.FromSeconds(5);

    private const string What = "the track's lease";
    private const string Rule = " (#20)";

    /// <summary>
    /// The lease a launch holds: its owner track, the run dir of its current round and the lease file's path.
    /// </summary>
    internal sealed record Held(string Track, string RunDir, string File)
    {
        /// <summary>
        /// The run id the lease names: the run dir's own name.
        /// </summary>
        public string RunId => Path.GetFileName(Path.TrimEndingDirectorySeparator(RunDir));
    }

    /// <summary>
    /// The lease file of <paramref name="track"/> under the state root <paramref name="stateRoot"/>.
    /// </summary>
    public static string LeasePath(string stateRoot, string track) =>
        Path.Combine(stateRoot, FolderName, RunRecords.TrackFolder(track) + LeaseSuffix);

    /// <summary>
    /// The decision lock of <paramref name="track"/> under the state root <paramref name="stateRoot"/>.
    /// </summary>
    public static string LockPath(string stateRoot, string track) =>
        Path.Combine(stateRoot, FolderName, RunRecords.TrackFolder(track) + LockSuffix);

    /// <summary>
    /// Takes or renews the launch's lease of <paramref name="track"/> (null when the platform cannot judge a
    /// holder's liveness, or no state directory is known — the launch then holds none): under the track's lock, a
    /// missing file is created with this launcher's identity; a file holding this launcher's own identity (a
    /// previous round's) is rewritten with <paramref name="runDir"/>; a file naming <paramref name="continuesFrom"/>
    /// or <paramref name="afterRun"/> (the escapes: a launch that follows the holder takes the lease over) and a
    /// provably dead holder's file likewise; a provably live holder whose run dir's status.json records an end is
    /// stolen from the same way. Anything else refuses: a live holder with no end recorded is in flight (the
    /// refusal names the run and the <c>--after</c> escape), and a holder that cannot be judged is never taken from
    /// unverified. A lease whose own identity (pid, start ticks, boot id) cannot be read refuses the launch instead
    /// of writing one no other launch could ever prove dead.
    /// </summary>
    public static async Task<Held?> HoldAsync(string track, string runDir, string? continuesFrom, string? afterRun,
        Func<string, string?> env, ProcFs proc, string? bootId, TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(track);
        ArgumentNullException.ThrowIfNull(runDir);
        ArgumentNullException.ThrowIfNull(env);
        ArgumentNullException.ThrowIfNull(proc);
        if (!OperatingSystem.IsLinux())
        {
            // The pid liveness needs /proc; elsewhere the launch holds no lease (nothing changes for its runs).
            return null;
        }

        try
        {
            return await HoldGuardedAsync(track, runDir, continuesFrom, afterRun, env, proc, bootId, clock).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // An I/O failure on the way to a lease decision is a refused launch (exit 2), never an unhandled one:
            // the launch does not start on a track whose lease it cannot judge.
            throw Failed(ex);
        }
    }

    /// <summary>
    /// <see cref="HoldAsync"/> with its platform and state checks passed: everything under the track's decision lock.
    /// </summary>
    private static async Task<Held?> HoldGuardedAsync(string track, string runDir, string? continuesFrom, string? afterRun,
        Func<string, string?> env, ProcFs proc, string? bootId, TimeProvider clock)
    {
        string? state = StatusIndex.StateRoot(env);
        if (state is null)
        {
            return null;
        }

        string file = LeasePath(state, track);
        EnsureFolder(Path.GetDirectoryName(file)!);
        (int Pid, long Ticks, string Boot) self = Self(proc, bootId);
        FileStream decision = await HeldFile.OpenAsync(LockPath(state, track), clock, LockWait, What + " lock", Rule, CancellationToken.None).ConfigureAwait(false);
        await using (decision)
        {
            return Decide(track, runDir, continuesFrom, afterRun, self, file, proc, bootId);
        }
    }

    /// <summary>
    /// The lease decision for one launch, under the decision lock: the file is missing, this launcher's own (a
    /// previous round's), names the run this launch follows (<paramref name="continuesFrom"/>/
    /// <paramref name="afterRun"/>: the escapes), or belongs to another launcher — whose liveness and end decide
    /// between taking the lease over and refusing (in flight, or unjudgeable: fail closed).
    /// </summary>
    private static Held? Decide(string track, string runDir, string? continuesFrom, string? afterRun,
        (int Pid, long Ticks, string Boot) self, string file, ProcFs proc, string? bootId)
    {
        StatusFile.Content content = StatusFile.Read(file);
        if (content.Bytes is null)
        {
            return content.Missing
                ? Take(track, runDir, self, file)
                : throw RefuseUnjudgeable(file, content.Problem ?? "the file cannot be read");
        }

        if (StatusFile.ParseObject(content.Bytes, out string? parseProblem) is not { } doc)
        {
            throw RefuseUnjudgeable(file, parseProblem ?? "the file does not hold a JSON object");
        }

        LeaseRecord holder = RecordOf(doc)
            ?? throw RefuseUnjudgeable(file, "the record has no schema " + Schema + ", track, run_dir or usable pid");
        if (IsSelf(holder, proc, bootId)
            || (holder.RunId is { } holderRun && (holderRun == continuesFrom || holderRun == afterRun)))
        {
            // This launcher's own lease, or one whose run this launch names itself (--after, or --continue-from of
            // the same run): the lease is rewritten with this launch's run dir whatever the holder's liveness says.
            return Take(track, runDir, self, file);
        }

        return Judge(holder, proc, bootId) switch
        {
            Liveness.Gone => Take(track, runDir, self, file),
            Liveness.Alive when Ended(holder.RunDir) is true => Take(track, runDir, self, file),
            Liveness.Alive => throw RefuseInFlight(track, holder, file),
            _ => throw RefuseUnjudgeable(file, InFlightProblem(holder)),
        };
    }

    /// <summary>
    /// Releases the launch's lease (best effort, never throws): under the track's lock the file is removed only
    /// when it still holds this launcher's identity — a stolen file is the thief's, not ours to remove. A decision
    /// lock that cannot be taken within <see cref="LockWait"/> leaves the file in place, where the pid liveness
    /// makes it stealable. True: the file was removed.
    /// </summary>
    public static async Task<bool> ReleaseAsync(Held held, ProcFs proc, string? bootId, TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(held);
        try
        {
            string lockPath = Path.Combine(Path.GetDirectoryName(held.File)!,
                Path.GetFileName(held.File)[..^LeaseSuffix.Length] + LockSuffix);
            await using (await HeldFile.OpenAsync(lockPath, clock, LockWait, What + " lock", Rule, CancellationToken.None).ConfigureAwait(false))
            {
                StatusFile.Content content = StatusFile.Read(held.File);
                if (content.Bytes is not { } bytes || StatusFile.ParseObject(bytes, out _) is not { } doc)
                {
                    return false;
                }

                LeaseRecord? holder = RecordOf(doc);
                if (holder is not null && IsSelf(holder, proc, bootId) && !StatusFile.IsLink(held.File))
                {
                    File.Delete(held.File);
                    return true;
                }

                return false;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or LaunchException)
        {
            // The file stays; the pid liveness makes it stealable.
            return false;
        }
    }

    /// <summary>
    /// The launcher's own identity for a lease: its pid, its stat line's start ticks and the current boot id. A
    /// launcher that cannot read its own start ticks or the boot id cannot hold a lease another launch could ever
    /// prove dead: the launch refuses instead (exit 2).
    /// </summary>
    private static (int Pid, long Ticks, string Boot) Self(ProcFs proc, string? bootId)
    {
        int pid = Environment.ProcessId;
        ProcProbe probe = proc.Stat(pid);
        string? boot = bootId ?? proc.BootId();
        return probe.Kind is ProbeKind.Present && !probe.Stat.Exited && probe.Stat.StartTicks >= 0 && boot is not null
            ? (pid, probe.Stat.StartTicks, boot)
            : throw new LaunchException($"the track lease cannot read this launcher's identity (pid {pid.ToString(CultureInfo.InvariantCulture)}, start ticks {ShownTicks(probe)}, boot id {boot ?? "none"}), so a killed launch's lease could never be proven dead; no run starts (#20)");
    }

    private static string ShownTicks(ProcProbe probe) =>
        probe.Kind is ProbeKind.Present ? probe.Stat.StartTicks.ToString(CultureInfo.InvariantCulture) : "none";

    /// <summary>
    /// An I/O failure on the way to a lease decision is a refused launch (exit 2), never an unhandled one: the
    /// launch does not start on a track whose lease it cannot judge.
    /// </summary>
    private static LaunchException Failed(Exception ex) =>
        new($"{What} cannot be used: {ContextLine.Escape(ex.Message)}; no run starts (#20)");

    /// <summary>
    /// The lease the file's object holds, or null when it is not one (the caller refuses, never guesses).
    /// </summary>
    private static LeaseRecord? RecordOf(JsonObject doc)
    {
        if (!string.Equals(Json.Str(doc, "schema"), Schema, StringComparison.Ordinal)
            || Json.Str(doc, "track") is not { Length: > 0 } track
            || Json.Str(doc, "run_dir") is not { Length: > 0 } runDir)
        {
            return null;
        }

        // A missing pid is not a usable one; Json.Num gives 0 for every non-number, which fails the range.
        long pid = Json.Num(doc["pid"]);
        return pid is >= 1 and <= int.MaxValue
            ? new LeaseRecord(track, runDir, (int)pid, TicksOf(doc), Json.Str(doc, "boot_id"))
            : null;
    }

    /// <summary>
    /// The lease's start ticks, or null when the record does not hold a usable one (never judged alive).
    /// </summary>
    private static long? TicksOf(JsonObject doc)
    {
        if (!doc.ContainsKey("start_ticks") || Json.Num(doc["start_ticks"]) < 0)
        {
            return null;
        }

        return Json.Num(doc["start_ticks"]);
    }

    /// <summary>
    /// One lease as the file holds it: the holder's track, run dir and launcher identity (the start ticks and boot
    /// id null in a record written before they could be read — never judged alive).
    /// </summary>
    private sealed record LeaseRecord(string Track, string RunDir, int Pid, long? StartTicks, string? BootId)
    {
        /// <summary>
        /// The run id the lease names: the run dir's own name.
        /// </summary>
        public string? RunId => Path.GetFileName(Path.TrimEndingDirectorySeparator(RunDir));
    }

    /// <summary>
    /// Whether the record is this launcher's own lease (the pid, its stat line's start ticks and the boot id agree).
    /// </summary>
    private static bool IsSelf(LeaseRecord holder, ProcFs proc, string? bootId)
    {
        if (holder.Pid != Environment.ProcessId || holder.StartTicks is not { } ticks
            || bootId is null || !string.Equals(holder.BootId, bootId, StringComparison.Ordinal))
        {
            return false;
        }

        ProcProbe probe = proc.Stat(holder.Pid);
        return probe.Kind is ProbeKind.Present && probe.Stat.StartTicks == ticks;
    }

    /// <summary>
    /// The holder's liveness, the orchestrator records' rule (T5, #268): another boot, no such pid, other start
    /// ticks or an exited process is provably gone; a live pid whose stat line's start ticks agree is alive;
    /// anything else cannot be judged.
    /// </summary>
    private static string Judge(LeaseRecord holder, ProcFs proc, string? currentBoot)
    {
        if (holder.BootId is not { Length: > 0 } || holder.StartTicks is null || currentBoot is null)
        {
            return Liveness.Unknown;
        }

        if (!string.Equals(holder.BootId, currentBoot, StringComparison.Ordinal))
        {
            return Liveness.Gone;
        }

        ProcProbe probe = proc.Stat(holder.Pid);
        return probe.Kind switch
        {
            ProbeKind.Failed => Liveness.Unknown,
            ProbeKind.Present when probe.Stat.StartTicks == holder.StartTicks && !probe.Stat.Exited => Liveness.Alive,
            _ => Liveness.Gone,
        };
    }

    /// <summary>
    /// Whether the holder's run dir has an end recorded: true (status.json's <c>end</c> is there), false (the run
    /// has not ended) or null (no readable status.json — the run cannot be told ended from in flight).
    /// </summary>
    private static bool? Ended(string runDir)
    {
        StatusFile.Content content = StatusFile.Read(Path.Combine(runDir, RunStatus.FileName));
        if (content.Bytes is not { } bytes || StatusFile.ParseObject(bytes, out _) is not { } doc)
        {
            return null;
        }

        return doc["end"] is not null;
    }

    private static string InFlightProblem(LeaseRecord holder)
    {
        if (Ended(holder.RunDir) is null)
        {
            return $"its run dir {holder.RunDir} gives no readable status.json";
        }

        return "the holder cannot be told from a live one";
    }

    private static LaunchException RefuseInFlight(string track, LeaseRecord holder, string file)
    {
        string run = holder.RunId ?? "(no run id)";
        return new LaunchException($"the owner track \"{ContextLine.Escape(track)}\" already has a launch in flight: {holder.RunDir} (run {run}, launcher pid {holder.Pid.ToString(CultureInfo.InvariantCulture)} alive and its status.json records no end); a second launch on one owner track refuses (#20). Re-launch with --after {run} to follow it, --continue-from {run} to continue it once it wrapped up, or remove {file} once nothing of the track runs");
    }

    private static LaunchException RefuseUnjudgeable(string file, string why) =>
        new($"the track lease {file} cannot be judged ({why}), so no launch takes it from a holder it cannot tell from a live one (fail closed); remove the file once no run of the track is in flight, or re-launch with --after <run> naming the run it holds");

    /// <summary>
    /// Writes this launcher's lease (<paramref name="track"/>, <paramref name="runDir"/>, its identity) to
    /// <paramref name="file"/> and holds it. Under the decision lock, over a missing, a dead holder's, an
    /// escaped-to (named by --after or --continue-from) or this launcher's own earlier file.
    /// </summary>
    private static Held Take(string track, string runDir, (int Pid, long Ticks, string Boot) self, string file)
    {
        string full = Path.GetFullPath(runDir);
        JsonObject doc = new()
        {
            ["schema"] = Schema,
            ["track"] = track,
            ["run_dir"] = full,
            ["run_id"] = Path.GetFileName(Path.TrimEndingDirectorySeparator(full)),
            ["pid"] = self.Pid,
            ["start_ticks"] = self.Ticks,
            ["boot_id"] = self.Boot,
            ["started_at"] = RunStatus.Stamp(DateTimeOffset.Now),
        };
        WriteAtomic(Path.GetDirectoryName(file)!, file, doc);
        return new Held(track, full, file);
    }

    /// <summary>
    /// The tracks folder, made with mode 0700 when missing; a link there is refused before and after. Linux only
    /// (the modes are Unix ones; every caller checks first).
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

    /// <summary>
    /// <paramref name="content"/> written to <paramref name="file"/> atomically: a temporary file in
    /// <paramref name="folder"/> (0600, flushed to disk) renamed over it; a link at the folder or the file is
    /// refused. The temporary file never stays behind.
    /// </summary>
    private static void WriteAtomic(string folder, string file, JsonObject content)
    {
        RefuseLink(folder);
        RefuseLink(file);
        string temp = Path.Combine(folder, "." + Path.GetFileName(file) + "." + RandomNumberGenerator.GetHexString(8, lowercase: true) + ".tmp");
        FileStreamOptions options = new() { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = V2HomeFiles.Mode600;
        }

        try
        {
            using (FileStream stream = new(temp, options))
            {
                stream.Write(Json.Utf8.GetBytes(content.ToJsonString() + "\n"));
                stream.Flush(flushToDisk: true);
            }

            RefuseLink(folder);
            RefuseLink(file);
            File.Move(temp, file, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try
            {
                File.Delete(temp);
            }
            catch (Exception inner) when (inner is IOException or UnauthorizedAccessException)
            {
                // A leftover dot file no reader lists.
            }

            throw new LaunchException($"{ContextLine.Escape(file)} cannot be written: {ContextLine.Escape(ex.Message)}; the launch holds no track lease (#20)");
        }
    }

    private static void RefuseLink(string path)
    {
        if (!StatusFile.IsLink(path))
        {
            return;
        }

        throw new LaunchException($"{ContextLine.Escape(path)} is a symbolic link; {What} is not written through one{Rule}");
    }
}
