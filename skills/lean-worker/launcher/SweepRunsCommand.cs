// `LeanWorker sweep-runs [--older-than-days N] [--apply]` (spec T6, plan P3-06): removes the v2 run records
// (<state>/runs/<track@>/<run>/, RunRecords) that ended more than N days ago (default 30), run daily by the user timer
// `opencode2 unit --sweep-timer` prints. Without --apply it only prints what it would do.
//
// Per record: the age is summary.json's ended_at, else the record folder's own last write time. A record still live
// (status.json's phase is not done or failed and its launcher pid is alive with the start ticks status.json recorded,
// or that cannot be told) is never swept; a non-ended phase whose launcher is gone is a crashed run, swept by age with
// status "crashed" in its verdict line. Before a record is removed, one line
// {run, track, owner, status, exit, endedAt, model, cost} is appended to <state>/verdicts.jsonl and flushed to disk;
// a run (track and run id) already in that file is not appended again, so a crash between the append and the removal
// leaves both, and the next sweep removes the folder without a second line. verdicts.jsonl is held open (exclusively)
// for the whole --apply sweep, so two sweeps never append the same run.
//
// Only folders of the v2 layout are looked at: entries of <state>/runs whose name is a record folder name
// (RunRecords.TryTrackOf) and the directories in them; the index pointers beside them and the v1 layout
// (<runs-root>/runs) are never touched. A link is never followed: a track folder or a record that is a link is
// refused (reported, not removed), and a link inside a record is removed as a link.
//
// Exit codes: 0 = done; 1 = a record was refused or could not be removed (the rest was swept); 2 = a usage error, no
// state directory, <state>/runs or verdicts.jsonl is a link, or verdicts.jsonl is held by another sweep.

using System.Globalization;
using System.Text.Json.Nodes;

namespace LeanWorker;

internal static class SweepRunsCommand
{
    public const int DefaultDays = 30;

    /// <summary>
    /// The largest --older-than-days (100 years).
    /// </summary>
    public const int MaxDays = 36500;

    /// <summary>
    /// The verdict file in the state directory (kept; nothing here removes a line).
    /// </summary>
    public const string VerdictsFile = "verdicts.jsonl";

    /// <summary>
    /// The longest string a verdict line copies from a record (a longer one is cut).
    /// </summary>
    private const int FieldLimit = 256;

    private const UnixFileMode FileMode600 = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode FolderBits = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    public const string Usage = """
        Usage: LeanWorker sweep-runs [--older-than-days N] [--apply]

          Removes the opencode 2 run records under <state>/runs/<track@>/<run>/ (<state>: LEAN_WORKER_STATE_DIR, else
          $XDG_STATE_HOME/lean-worker, else ~/.local/state/lean-worker) that ended more than N days ago (default 30;
          the age is summary.json's ended_at, else the folder's last write time). Before a record is removed, one line
          {run, track, owner, status, exit, endedAt, model, cost} is appended to <state>/verdicts.jsonl (once per run).
          A live run is never swept; a record that is a symbolic link is refused, and links inside a record are removed,
          never followed. v1 and Claude run records (<runs-root>/runs) are not touched.

          --older-than-days N   0 to 36500 (default 30)
          --apply               remove; without it, only print what would be removed
        Exit: 0 done, 1 a record was refused or could not be removed, 2 usage or state error.
        """;

    /// <summary>
    /// The sweep's inputs (the test seams): the environment (the state directory), the clock and /proc.
    /// </summary>
    internal sealed record Host(Func<string, string?> Env, TimeProvider Clock, ProcFs Proc)
    {
        public static Host ForHost() => new(name => Environment.GetEnvironmentVariable(name), TimeProvider.System, ProcFs.Host);
    }

    /// <summary>
    /// The parsed command line: the age in days and whether to remove.
    /// </summary>
    internal sealed record Settings(int Days, bool Apply);

    /// <summary>
    /// One record's files as the sweep reads them: status.json and summary.json (null: absent or unusable) and why a
    /// status.json that is there cannot be used.
    /// </summary>
    private sealed record RecordFiles(JsonObject? Status, JsonObject? Summary, string? StatusProblem);

    /// <summary>
    /// What one sweep did: records removed (or that would be), kept as live, refused or failed, and younger ones.
    /// </summary>
    private sealed class Tally
    {
        public int Removed;
        public int Live;
        public int Young;
        public int Refused;
        public int Failed;
    }

    /// <summary>
    /// Runs <c>sweep-runs</c> with <paramref name="args"/> (after the command name) against <paramref name="host"/>
    /// (null: <see cref="Host.ForHost"/>); the report goes to <paramref name="output"/>, a usage or state error to
    /// <paramref name="error"/>.
    /// </summary>
    public static int Run(string[] args, TextWriter output, TextWriter error, Host? host = null)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);
        try
        {
            if (args is ["-h"] or ["--help"])
            {
                output.WriteLine(Usage);
                return 0;
            }

            return Sweep(Parse(args), host ?? Host.ForHost(), output);
        }
        catch (Exception ex) when (ex is LaunchException or IOException or UnauthorizedAccessException)
        {
            error.WriteLine($"lean-worker sweep-runs: {ex.Message}");
            return 2;
        }
    }

    /// <summary>
    /// The settings of <paramref name="args"/>; anything else is a <see cref="LaunchException"/> naming the usage.
    /// </summary>
    internal static Settings Parse(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        Settings settings = new(DefaultDays, Apply: false);
        for (int i = 0; i < args.Length; i++)
        {
            settings = args[i] switch
            {
                "--apply" => settings with { Apply = true },
                "--older-than-days" when i + 1 < args.Length => settings with { Days = Days(args[++i]) },
                _ => throw new LaunchException($"unknown or incomplete argument \"{ContextLine.Escape(args[i])}\"; usage: LeanWorker sweep-runs [--older-than-days N] [--apply]"),
            };
        }

        return settings;
    }

    private static int Days(string text)
    {
        return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int days) && days <= MaxDays
            ? days
            : throw new LaunchException($"--older-than-days needs a whole number of days from 0 to {MaxDays}, got \"{ContextLine.Escape(text)}\"");
    }

    /// <summary>
    /// The sweep of the state directory <paramref name="host"/> names (this file's header). Returns the exit code.
    /// </summary>
    internal static int Sweep(Settings settings, Host host, TextWriter output)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(output);
        string state = StatusIndex.StateRoot(host.Env)
            ?? throw new LaunchException($"no state directory: HOME, XDG_STATE_HOME and {StatusIndex.StateDirVariable} give no absolute path");
        string runs = RunRecords.RunsFolder(state);
        string verdicts = Path.Combine(state, VerdictsFile);
        RefuseLink(runs, "the records folder");
        RefuseLink(verdicts, "the verdict file");
        string mode = settings.Apply ? "apply" : "dry run";
        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"sweep-runs ({mode}): v2 run records in {ContextLine.Escape(runs)} that ended more than {settings.Days} days ago"));
        if (!Directory.Exists(runs))
        {
            output.WriteLine("sweep-runs: no records folder; nothing to sweep");
            return 0;
        }

        using FileStream? ledger = settings.Apply ? OpenLedger(verdicts) : null;
        HashSet<string> written = Written(ledger, verdicts);
        Tally tally = new();
        DateTimeOffset now = host.Clock.GetUtcNow();
        string? boot = host.Proc.BootId();
        foreach (FileSystemInfo entry in Entries(new DirectoryInfo(runs)))
        {
            SweepTrack(entry, settings, host, now, boot, ledger, written, tally, output);
        }

        string verb = settings.Apply ? "removed" : "would remove";
        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"sweep-runs: {verb} {tally.Removed}, kept {tally.Live} live and {tally.Young} younger, refused {tally.Refused}, failed {tally.Failed}"));
        return tally.Refused + tally.Failed > 0 ? 1 : 0;
    }

    private static void RefuseLink(string path, string what)
    {
        if (!StatusFile.IsLink(path))
        {
            return;
        }

        throw new LaunchException($"{what} {ContextLine.Escape(path)} is a symbolic link; the sweep does not follow it");
    }

    /// <summary>
    /// The entries of <paramref name="dir"/> by name (ordinal), so the report reads the same on every run.
    /// </summary>
    private static List<FileSystemInfo> Entries(DirectoryInfo dir) =>
        [.. dir.EnumerateFileSystemInfos().OrderBy(e => e.Name, StringComparer.Ordinal)];

    /// <summary>
    /// One entry of <c>&lt;state&gt;/runs</c>: a track folder's records are swept; a track folder that is a link is
    /// refused; anything else (the index pointers, their claim and temp files, other folders) is left alone.
    /// </summary>
    private static void SweepTrack(FileSystemInfo entry, Settings settings, Host host, DateTimeOffset now, string? boot,
        FileStream? ledger, HashSet<string> written, Tally tally, TextWriter output)
    {
        if (!RunRecords.TryTrackOf(entry.Name, out string? track))
        {
            return;
        }

        if (entry.LinkTarget is not null)
        {
            Refuse(entry.FullName, "the track folder is a symbolic link (not followed)", tally, output);
            return;
        }

        if (entry is not DirectoryInfo trackDir)
        {
            return;
        }

        foreach (FileSystemInfo record in Entries(trackDir))
        {
            if (record.LinkTarget is not null)
            {
                Refuse(record.FullName, "the record is a symbolic link (not followed)", tally, output);
            }
            else if (record is DirectoryInfo dir)
            {
                SweepRecord(dir, track, settings, host, now, boot, ledger, written, tally, output);
            }
        }
    }

    private static void Refuse(string path, string reason, Tally tally, TextWriter output)
    {
        tally.Refused++;
        output.WriteLine($"refused {ContextLine.Escape(path)}: {reason}");
    }

    /// <summary>
    /// One record: kept while younger than the age or live; otherwise its verdict line is appended (once) and the
    /// folder removed, or, without --apply, reported.
    /// </summary>
    private static void SweepRecord(DirectoryInfo dir, string? track, Settings settings, Host host, DateTimeOffset now, string? boot,
        FileStream? ledger, HashSet<string> written, Tally tally, TextWriter output)
    {
        RecordFiles files = Read(dir.FullName);
        DateTimeOffset ended = StatusReader.Time(Json.Str(files.Summary, "ended_at")) ?? new DateTimeOffset(dir.LastWriteTimeUtc, TimeSpan.Zero);
        if (now - ended <= TimeSpan.FromDays(settings.Days))
        {
            tally.Young++;
            return;
        }

        if (LiveReason(files, host.Proc, boot) is { } live)
        {
            tally.Live++;
            output.WriteLine($"kept {ContextLine.Escape(dir.FullName)}: {live}");
            return;
        }

        string age = ended.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (ledger is null)
        {
            tally.Removed++;
            output.WriteLine($"would remove {ContextLine.Escape(dir.FullName)} (ended {age})");
            return;
        }

        Remove(dir, track, files, ledger, written, tally, output, age);
    }

    private static void Remove(DirectoryInfo dir, string? track, RecordFiles files, FileStream ledger, HashSet<string> written,
        Tally tally, TextWriter output, string age)
    {
        if (written.Add(Key(track, dir.Name)))
        {
            Append(ledger, Verdict(dir.Name, track, files));
        }

        try
        {
            // Checked again right before the removal: a folder swapped for a link since it was listed would have the
            // removal land in the link's target.
            if (StatusFile.IsLink(dir.FullName) || StatusFile.IsLink(dir.Parent!.FullName) || StatusFile.IsLink(dir.Parent.Parent!.FullName))
            {
                Refuse(dir.FullName, "the record or a folder above it became a symbolic link (not followed)", tally, output);
                return;
            }

            RemoveTree(dir);
            tally.Removed++;
            output.WriteLine($"removed {ContextLine.Escape(dir.FullName)} (ended {age})");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            tally.Failed++;
            output.WriteLine($"failed {ContextLine.Escape(dir.FullName)}: {ContextLine.Escape(ex.Message)} (its verdict line is written; the next sweep removes it)");
        }
    }

    /// <summary>
    /// status.json and summary.json of the record in <paramref name="dir"/>, each read as untrusted input
    /// (<see cref="StatusFile.ReadHere"/>: a regular file reached without a link, at most 1 MiB, strict JSON).
    /// </summary>
    private static RecordFiles Read(string dir)
    {
        (JsonObject? status, string? statusProblem) = ReadObject(Path.Combine(dir, RunStatus.FileName));
        (JsonObject? summary, string? _) = ReadObject(Path.Combine(dir, "summary.json"));
        return new RecordFiles(status, summary, statusProblem);
    }

    private static (JsonObject? Doc, string? Problem) ReadObject(string path)
    {
        StatusFile.Content content = StatusFile.ReadHere(path);
        if (content.Missing)
        {
            return (null, null);
        }

        if (content.Bytes is not { } bytes)
        {
            return (null, content.Problem ?? "cannot be read");
        }

        return StatusFile.ParseObject(bytes, out string? problem) is { } doc ? (doc, null) : (null, problem ?? "is not usable JSON");
    }

    /// <summary>
    /// Why the record may belong to a live run, or null when it does not: its status.json cannot be used, or neither
    /// status.json nor summary.json is there (no end is known); or the phase is not <c>done</c> or <c>failed</c>
    /// <em>and</em> the launcher may still run: the pid it records is alive with the same start ticks (and boot id,
    /// when both are known), /proc cannot tell, or no launcher identity is recorded. A non-ended phase whose launcher
    /// is gone (dead pid, other start ticks or boot id) is a crashed run, swept by age. A record with summary.json and
    /// no status.json (the status writer was off) has ended.
    /// </summary>
    internal static string? LiveReason(JsonObject? status, JsonObject? summary, string? statusProblem, ProcFs proc, string? boot)
    {
        ArgumentNullException.ThrowIfNull(proc);
        if (statusProblem is not null)
        {
            return $"status.json {statusProblem}; the run may still be live";
        }

        if (status is null)
        {
            return summary is null ? "neither status.json nor summary.json is there; the run may still be live" : null;
        }

        if (Ended(status))
        {
            return null;
        }

        return LauncherAlive(status["launcher"] as JsonObject, proc, boot) is { } alive
            ? $"status.json's phase is {ContextLine.Escape(Clip(Json.Str(status, "phase")) ?? "missing")}, not ended, and {alive}"
            : null;
    }

    private static bool Ended(JsonObject status) => Json.Str(status, "phase") is RunPhase.Done or RunPhase.Failed;

    private static string? LiveReason(RecordFiles files, ProcFs proc, string? boot) => LiveReason(files.Status, files.Summary, files.StatusProblem, proc, boot);

    private static string? LauncherAlive(JsonObject? launcher, ProcFs proc, string? boot)
    {
        long pid = Json.Num(launcher?["pid"]);
        if (pid is <= 0 or > int.MaxValue || launcher?["start_ticks"] is not JsonValue ticksValue || !ticksValue.TryGetValue(out long ticks))
        {
            // No launcher identity to check: whether it still runs cannot be told.
            return "no launcher identity is recorded";
        }

        string? recordedBoot = Json.Str(launcher, "boot_id");
        if (recordedBoot is not null && boot is not null && !string.Equals(recordedBoot, boot, StringComparison.Ordinal))
        {
            // Recorded in an earlier boot: no process of this boot is that launcher.
            return null;
        }

        ProcProbe probe = proc.Stat((int)pid);
        return probe.Kind switch
        {
            ProbeKind.Absent => null,
            ProbeKind.Present when probe.Stat.Exited || probe.Stat.StartTicks != ticks => null,
            ProbeKind.Present => string.Create(CultureInfo.InvariantCulture, $"its launcher (pid {pid}) is alive"),
            _ => string.Create(CultureInfo.InvariantCulture, $"its launcher (pid {pid}) cannot be probed: {ContextLine.Escape(probe.Error ?? "unknown")}"),
        };
    }

    /// <summary>
    /// The verdict line of a record: <c>{run, track, owner, status, exit, endedAt, model, cost}</c>. <c>track</c> is the
    /// record folder's track (null for <c>_</c>), <c>owner</c> the first owner key of status.json, <c>status</c>
    /// summary.json's (else status.json's end, else <c>crashed</c> when status.json's phase is not ended: only a
    /// crashed run's record reaches the sweep with that phase), <c>exit</c> the launcher's exit code from status.json's end,
    /// <c>endedAt</c> summary.json's ended_at (else status.json's end time), <c>model</c> summary.json's (else
    /// status.json's spec), <c>cost</c> summary.json's total_cost_usd; null for what the record does not hold.
    /// </summary>
    internal static JsonObject Verdict(string run, string? track, JsonObject? status, JsonObject? summary)
    {
        JsonObject? end = status?["end"] as JsonObject;
        string? owner = (status?["owner"] as JsonObject)?["keys"] is JsonArray keys
            ? keys.OfType<JsonValue>().Select(v => v.TryGetValue(out string? s) ? s : null).FirstOrDefault(s => OwnerKeys.Valid(s))
            : null;
        DateTimeOffset? endedAt = StatusReader.Time(Json.Str(summary, "ended_at")) ?? StatusReader.Time(Json.Str(end, "at"));
        return new JsonObject
        {
            ["run"] = run,
            ["track"] = track,
            ["owner"] = owner,
            ["status"] = VerdictStatus(status, summary, end),
            ["exit"] = end?["exit_code"] is JsonValue exit && exit.TryGetValue(out int code) ? code : null,
            ["endedAt"] = endedAt is { } t ? RunStatus.Stamp(t) : null,
            ["model"] = Clip(Json.Str(summary, "model") ?? Json.Str(status?["spec"] as JsonObject, "model")),
            ["cost"] = Json.Dec(summary, "total_cost_usd"),
        };
    }

    private static string? VerdictStatus(JsonObject? status, JsonObject? summary, JsonObject? end) =>
        Clip(Json.Str(summary, "status") ?? Json.Str(end, "status")) ?? (status is not null && !Ended(status) ? "crashed" : null);

    private static JsonObject Verdict(string run, string? track, RecordFiles files) => Verdict(run, track, files.Status, files.Summary);

    private static string? Clip(string? text) => text is { Length: > FieldLimit } ? text[..FieldLimit] : text;

    /// <summary>
    /// The key a run has in verdicts.jsonl: its track (empty for none) and its run id.
    /// </summary>
    private static string Key(string? track, string? run) => (track ?? string.Empty) + "\n" + run;

    /// <summary>
    /// The verdict file, opened for the whole --apply sweep (made with mode 0600 when missing); held exclusively, so
    /// a second sweep is refused while this one runs.
    /// </summary>
    private static FileStream OpenLedger(string verdicts)
    {
        FileStreamOptions options = new() { Mode = FileMode.OpenOrCreate, Access = FileAccess.ReadWrite, Share = FileShare.None };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = FileMode600;
        }

        try
        {
            return new FileStream(verdicts, options);
        }
        catch (IOException ex)
        {
            throw new IOException($"{verdicts} cannot be opened (another sweep may hold it): {ex.Message}", ex);
        }
    }

    /// <summary>
    /// The keys of the runs verdicts.jsonl already holds (<see cref="Key"/>); a line that is not a JSON object with a
    /// string <c>run</c> (a torn last line) is passed over. Read through <paramref name="ledger"/> when the sweep holds
    /// it, else from <paramref name="verdicts"/> when it exists.
    /// </summary>
    private static HashSet<string> Written(FileStream? ledger, string verdicts)
    {
        HashSet<string> keys = new(StringComparer.Ordinal);
        if (ledger is null && !File.Exists(verdicts))
        {
            return keys;
        }

        using StreamReader reader = ledger is null
            ? new StreamReader(verdicts, Json.Utf8)
            : new StreamReader(ledger, Json.Utf8, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
        while (reader.ReadLine() is { } line)
        {
            if (Json.TryParseObject(line) is { } doc && Json.Str(doc, "run") is { } run)
            {
                _ = keys.Add(Key(Json.Str(doc, "track"), run));
            }
        }

        return keys;
    }

    /// <summary>
    /// Appends one line to the held verdict file and flushes it to disk; a torn last line (no newline) is closed first,
    /// so the new line is never glued to it. The caller holds the file exclusively (opened readable and writable with
    /// <see cref="FileShare.None"/>); the wakes' undelivered.jsonl (<see cref="UndeliveredLog"/>) appends through it too.
    /// </summary>
    internal static void Append(FileStream ledger, JsonObject line)
    {
        byte[] bytes = Json.Utf8.GetBytes(line.ToJsonString() + "\n");
        if (ledger.Length > 0)
        {
            _ = ledger.Seek(-1, SeekOrigin.End);
            if (ledger.ReadByte() is not '\n')
            {
                ledger.WriteByte((byte)'\n');
            }
        }

        _ = ledger.Seek(0, SeekOrigin.End);
        ledger.Write(bytes);
        ledger.Flush(flushToDisk: true);
    }

    /// <summary>
    /// Removes <paramref name="dir"/> and everything in it without following a link: a link is removed as a link
    /// (unlink), a folder is emptied first (given back the owner's read, write and search bits when it lacks them, so
    /// a folder the worker made read-only goes too), then removed.
    /// </summary>
    internal static void RemoveTree(DirectoryInfo dir)
    {
        ArgumentNullException.ThrowIfNull(dir);
        if (!OperatingSystem.IsWindows() && !dir.UnixFileMode.HasFlag(FolderBits))
        {
            dir.UnixFileMode |= FolderBits;
        }

        foreach (FileSystemInfo entry in dir.EnumerateFileSystemInfos())
        {
            if (entry.LinkTarget is not null)
            {
                File.Delete(entry.FullName);
            }
            else if (entry is DirectoryInfo sub)
            {
                RemoveTree(sub);
            }
            else
            {
                entry.Delete();
            }
        }

        dir.Delete();
    }
}
