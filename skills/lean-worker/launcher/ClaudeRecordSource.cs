// The Claude Code orchestrator records as a `status` source (spec T1, T5; D8): <state>/orchestrators/<track@>.json =
// {schema: 1, track, sessionId, pid, transcriptPath, startedAt, startTicks, bootId}, written by the session-start hook
// (SessionStartHook), and the refused sessions' <track@>+taken.<8 hex>.json (the same fields plus takenBy, plan G8; #352:
// <track@>.taken.<8 hex>.json before, still read). This
// reader never writes or removes one. Each file is read like a run's file (StatusFile: no link, a regular file of at most
// 1 MiB, strict JSON) under the scan's budget, every field checked on its own; a file that cannot be used is one row that
// says so.
//
// Liveness is the pid (T5, issue #268), one rule for `status`, the hook's I3 and `opencode2 orchestrator`'s I3 (Check):
//   - a record with startTicks and bootId: another boot than the current one is lost; the same boot with a live pid
//     whose /proc/<pid>/stat starttime is the recorded one is running, other ticks are a reused pid (lost); a pid that
//     is gone or exited is lost; /proc that cannot tell, or a current boot id that cannot be read, is stale. Nothing
//     here reads a clock, so a wall-clock step does not move the result;
//   - an older record without them keeps the P3-10 check: running only when the live pid's process started no later
//     than the record's startedAt (/proc/<pid>/stat starttime plus the boot time, 2 s slack); a later start is lost;
//     no startedAt or a start that cannot be read is stale;
//   - any record off Linux is stale (never running unverified).
// The fill (C4) of a running record is ClaudeTranscriptFill over its transcriptPath, read under the scan's budget: a path
// that is not a regular file (a link, a FIFO, a folder) or cannot be read, a transcript with no call since its last
// compaction, a model without a context-line.json window or an invalid context-line.json give no fill ("-"), never an
// error row. No step or tool is shown (T5). In --watch the transcript's read is kept per (path, size, mtime) in the
// feed's FillCache (#275), so an unchanged transcript is not read again on every refresh.

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LeanWorker;

internal static class ClaudeRecordSource
{
    public const string FolderName = "orchestrators";

    /// <summary>
    /// The part of a refused session's file name between its track and its id hash (plan G8). #352: the <c>+</c> is no
    /// track character (I1), so <c>&lt;track@&gt;+taken.&lt;8 hex&gt;.json</c> is never the record name of a track.
    /// </summary>
    public const string TakenInfix = "+taken.";

    /// <summary>
    /// #352: the infix of the files written before <see cref="TakenInfix"/> (<c>&lt;track@&gt;.taken.&lt;8 hex&gt;.json</c>,
    /// also the record name of the track <c>&lt;track&gt;.taken.&lt;8 hex&gt;</c>); still read, hidden when lost and
    /// removed by the hook as before (with the <c>&lt;name&gt;.lock</c> guard of #271), never written.
    /// </summary>
    public const string LegacyTakenInfix = ".taken.";

    /// <summary>
    /// The most record files read.
    /// </summary>
    public const int MaxRecords = 200;

    /// <summary>
    /// The longest boot id kept (the kernel's is a 36-character UUID).
    /// </summary>
    public const int MaxBootId = 64;

    /// <summary>
    /// How much later than the record's <c>startedAt</c> its process may seem to have started and still be its own (an
    /// old record without start ticks only).
    /// </summary>
    internal static readonly TimeSpan StartSlack = TimeSpan.FromSeconds(2);

    /// <summary>
    /// One record: its file, track, Claude session id and pid (each null when the file does not hold a usable one), when
    /// it started, its state (running, lost, stale) and why a file could not be used; the start ticks, boot id and
    /// transcript it recorded, the holder's session id of a refused session's file (<see cref="TakenBy"/>), and the fill
    /// text of a running one.
    /// </summary>
    internal sealed record Record(string File, string? Track, string? SessionId, int? Pid, DateTimeOffset? StartedAt, string State, string? Problem)
    {
        /// <summary>
        /// The pid's /proc/&lt;pid&gt;/stat starttime (clock ticks since boot) when the record was written; null in an old record.
        /// </summary>
        public long? StartTicks { get; init; }

        /// <summary>
        /// The boot id when the record was written; null in an old record.
        /// </summary>
        public string? BootId { get; init; }

        /// <summary>
        /// The session's transcript (an absolute path), when recorded.
        /// </summary>
        public string? TranscriptPath { get; init; }

        /// <summary>
        /// For a refused session's <c>.taken.</c> file: the session id of the track's holder; null for a record.
        /// </summary>
        public string? TakenBy { get; init; }

        /// <summary>
        /// #271: the file was read but holds no usable record (not a JSON object; no schema 1, track or pid; empty or over
        /// 1 MiB as the reader saw it): its content is known and names no holder. Never set for a file that could not be
        /// read at all (<see cref="ReadFailed"/>; or missing): its content is unknown and may be a live holder's whole
        /// record. An empty file and a FIFO read alike, so a caller that acts on this checks the entry's type itself.
        /// </summary>
        public bool Unparseable { get; init; }

        /// <summary>
        /// #354: the file is there but its content could not be read (no access, an I/O error, no answer in time, changed
        /// while read, a link or a folder): nothing is known of it, so it may be a live holder's record. Never set with
        /// <see cref="Unparseable"/>, nor for a file that was gone by the time it was read. Both false and no
        /// <see cref="Pid"/>: the file was missing.
        /// </summary>
        public bool ReadFailed { get; init; }

        /// <summary>
        /// The fill cell of a running record ("23%", "41%!" at or above the line); null when there is none.
        /// </summary>
        public string? Fill { get; init; }
    }

    /// <summary>
    /// <c>&lt;state&gt;/orchestrators/&lt;track@&gt;.json</c>; null when <paramref name="track"/> cannot name a record
    /// file (<see cref="RunRecords.TrackProblem"/>).
    /// </summary>
    public static string? RecordPath(string stateRoot, string track)
    {
        ArgumentNullException.ThrowIfNull(stateRoot);
        ArgumentNullException.ThrowIfNull(track);
        return RunRecords.TrackProblem(track) is null ? Path.Combine(stateRoot, FolderName, RunRecords.TrackFolder(track) + ".json") : null;
    }

    /// <summary>
    /// The records under <paramref name="stateRoot"/> (none without a state directory or a records folder), whether
    /// the listing finished in time, and how many files past <see cref="MaxRecords"/> were not read (#265 m8).
    /// <paramref name="lines"/> gives the context line of the fill (null, or null from it: no fill); it is asked once, and
    /// only when a running record has a transcript. <paramref name="cache"/> (the watch's, #275) keeps each transcript's
    /// read per (path, size, mtime), so an unchanged transcript is not read again.
    /// </summary>
    public static (List<Record> Records, bool Complete, int Cut) Read(string? stateRoot, StatusReader reader, ReadBudget budget, Func<ContextLine?>? lines = null,
        FillCache? cache = null)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(budget);
        if (stateRoot is null)
        {
            return ([], true, 0);
        }

        string folder = Path.Combine(stateRoot, FolderName);
        (List<string> files, bool complete) = budget.List(add => Collect(folder, add));
        Lazy<ContextLine?> line = new(() => lines?.Invoke(), LazyThreadSafetyMode.None);
        IEnumerable<Record> read = files.Order(StringComparer.Ordinal).Take(MaxRecords).Select(f => One(f, reader.Proc, reader.BootId, budget));
        List<Record> records = [.. read.Select(r => r.State is StatusStates.Running && r.TranscriptPath is { } path ? r with { Fill = FillOf(path, budget, line, cache) } : r)];
        return (records, complete, Math.Max(0, files.Count - MaxRecords));
    }

    /// <summary>
    /// #275: the transcript reads of a watch, per path with the size and modification time they were read at; a read
    /// whose file still has both is used again. At most <see cref="MaxRecords"/> paths (the oldest entry goes first).
    /// Thread-safe: a read left running by its budget may finish while the next one runs.
    /// </summary>
    internal sealed class FillCache
    {
        private readonly object _gate = new();
        private readonly Dictionary<string, (long Size, DateTime Mtime, TranscriptFill? Fill, long Used)> _entries = new(StringComparer.Ordinal);
        private long _clock;

        public int Count
        {
            get
            {
                lock (_gate)
                {
                    return _entries.Count;
                }
            }
        }

        public bool TryGet(string path, long size, DateTime mtime, out TranscriptFill? fill)
        {
            lock (_gate)
            {
                if (_entries.TryGetValue(path, out (long Size, DateTime Mtime, TranscriptFill? Fill, long Used) e) && e.Size == size && e.Mtime == mtime)
                {
                    _entries[path] = e with { Used = ++_clock };
                    fill = e.Fill;
                    return true;
                }

                fill = null;
                return false;
            }
        }

        public void Put(string path, long size, DateTime mtime, TranscriptFill? fill)
        {
            lock (_gate)
            {
                if (!_entries.ContainsKey(path) && _entries.Count >= MaxRecords)
                {
                    _ = _entries.Remove(_entries.MinBy(p => p.Value.Used).Key);
                }

                _entries[path] = (size, mtime, fill, ++_clock);
            }
        }
    }

    /// <summary>
    /// The record file <paramref name="file"/> with its liveness (<see cref="Check"/>), without a fill; a missing file is
    /// a stale record whose problem says so.
    /// </summary>
    internal static Record ReadFile(string file, ProcFs proc, string? currentBoot, ReadBudget budget) => One(file, proc, currentBoot, budget);

    /// <summary>
    /// I3 (the opencode side, plan G8): the Claude record of <paramref name="track"/> under <paramref name="stateRoot"/>
    /// as a holder. <c>Live</c>: the record is running by <see cref="Check"/>, of this track and no <c>.taken.</c> file.
    /// <c>Unjudged</c> (#354, fails closed): a record is there but cannot be judged: it cannot be read (no access, a FIFO,
    /// no answer in time), is no usable record, its pid cannot be checked (stale), or it is running but names another
    /// track or a holder (<c>takenBy</c>); its <see cref="Record.Problem"/> says why when the reader knows. Both null: no
    /// record file (none there, or gone by the time it was read), no record path for the track, or a record whose pid
    /// is provably not live (lost).
    /// </summary>
    public static (Record? Live, Record? Unjudged) TrackHolder(string stateRoot, string track, ProcFs proc, string? currentBoot)
    {
        if (RecordPath(stateRoot, track) is not { } file || StatusFile.Exists(file) is false)
        {
            return (null, null);
        }

        Record rec = One(file, proc, currentBoot, ReadBudget.Default());
        if (rec.State is StatusStates.Lost)
        {
            return (null, null);
        }

        if (rec.State is StatusStates.Running && rec.TakenBy is null && string.Equals(rec.Track, track, StringComparison.Ordinal))
        {
            return (rec, null);
        }

        // Removed between the check and the read: nothing holds the track there (provably no entry now).
        if (rec.State is not StatusStates.Running && StatusFile.Exists(file) is false)
        {
            return (null, null);
        }

        string? problem = rec.Problem;
        if (rec.State is StatusStates.Running)
        {
            problem = rec.TakenBy is not null ? "it is a refused session's file (takenBy), not a record" : "it names another track";
        }

        return (null, rec with { Problem = problem ?? "its state cannot be told" });
    }

    private static void Collect(string folder, Action<string> add)
    {
        if (!Directory.Exists(folder) || StatusFile.IsLink(folder))
        {
            return;
        }

        foreach (FileSystemInfo e in new DirectoryInfo(folder).EnumerateFileSystemInfos("*.json"))
        {
            add(e.FullName);
        }
    }

    private static Record One(string file, ProcFs proc, string? currentBoot, ReadBudget budget)
    {
        StatusFile.Content content = StatusFile.Read(file, budget);
        if (content.Bytes is not { } bytes || StatusFile.ParseObject(bytes, out _) is not { } o)
        {
            bool unparseable = content.Bytes is not null || content.Problem is StatusFile.EmptyProblem or StatusFile.LargeProblem;
            return new Record(file, Track: null, SessionId: null, Pid: null, StartedAt: null, StatusStates.Stale,
                "the record " + (content.Problem ?? (content.Missing ? "is not there" : "is not a JSON object")))
            {
                Unparseable = unparseable,
                ReadFailed = !unparseable && !content.Missing,
            };
        }

        Record fields = Fields(file, o);
        if (fields.Pid is null || fields.Track is null || !Schema(o))
        {
            return fields with { Problem = "the record has no schema 1, track or pid", Unparseable = true };
        }

        return Check(fields, proc, currentBoot);
    }

    /// <summary>
    /// The liveness of a record with a pid (the rule in the header): its state and, when it is not running, why.
    /// </summary>
    internal static Record Check(Record fields, ProcFs proc, string? currentBoot)
    {
        ArgumentNullException.ThrowIfNull(fields);
        ArgumentNullException.ThrowIfNull(proc);
        if (fields.Pid is not { } pid)
        {
            return fields with { State = StatusStates.Stale, Problem = "the record has no pid" };
        }

        if (fields.StartTicks is { } ticks && fields.BootId is { } boot)
        {
            return Ticked(fields, pid, ticks, boot, proc, currentBoot);
        }

        ProcProbe probe = proc.Stat(pid);
        return probe.Kind switch
        {
            ProbeKind.Present when !probe.Stat.Exited => Verified(fields, probe.Stat, proc),
            ProbeKind.Absent or ProbeKind.Present => fields with { State = StatusStates.Lost, Problem = null },
            _ => fields with { State = StatusStates.Stale, Problem = "its pid cannot be checked" },
        };
    }

    /// <summary>
    /// A record with start ticks and a boot id (#268): compared directly, no clock involved.
    /// </summary>
    private static Record Ticked(Record fields, int pid, long ticks, string boot, ProcFs proc, string? currentBoot)
    {
        if (!OperatingSystem.IsLinux())
        {
            return fields with { State = StatusStates.Stale, Problem = "its pid cannot be told from a reused one off Linux" };
        }

        if (currentBoot is null)
        {
            return fields with { State = StatusStates.Stale, Problem = "the current boot id cannot be read" };
        }

        if (!string.Equals(boot, currentBoot, StringComparison.Ordinal))
        {
            return fields with { State = StatusStates.Lost, Problem = "the record is from an earlier boot" };
        }

        ProcProbe probe = proc.Stat(pid);
        return probe.Kind switch
        {
            ProbeKind.Present when !probe.Stat.Exited && probe.Stat.StartTicks == ticks => fields with { State = StatusStates.Running, Problem = null },
            ProbeKind.Present when !probe.Stat.Exited => fields with { State = StatusStates.Lost, Problem = "its pid now belongs to another process (pid reused)" },
            ProbeKind.Absent or ProbeKind.Present => fields with { State = StatusStates.Lost, Problem = null },
            _ => fields with { State = StatusStates.Stale, Problem = "its pid cannot be checked" },
        };
    }

    /// <summary>
    /// An old record (no start ticks or boot id) whose pid is a live process: running only when that process started no
    /// later than the record's <c>startedAt</c> (the record is written after its process started; a reused pid always
    /// starts later: lost). Without <c>startedAt</c>, off Linux, or when the start cannot be read: stale, never running
    /// unverified.
    /// </summary>
    private static Record Verified(Record fields, ProcStat stat, ProcFs proc)
    {
        if (!OperatingSystem.IsLinux())
        {
            return fields with { State = StatusStates.Stale, Problem = "its pid cannot be told from a reused one off Linux" };
        }

        if (fields.StartedAt is not { } startedAt)
        {
            return fields with { State = StatusStates.Stale, Problem = "the record has no startedAt; its pid cannot be told from a reused one" };
        }

        if (proc.StartOf(stat) is not { } start)
        {
            return fields with { State = StatusStates.Stale, Problem = "its process's start time cannot be read" };
        }

        // The boot time is whole seconds (the start reads up to 1 s early, never late); the slack covers clock steps.
        return start > startedAt + StartSlack
            ? fields with { State = StatusStates.Lost, Problem = "its pid now belongs to a process started after the record (pid reused)" }
            : fields with { State = StatusStates.Running, Problem = null };
    }

    /// <summary>
    /// The record's fields, each checked on its own (null when it does not fit); stale until its pid is checked.
    /// </summary>
    private static Record Fields(string file, JsonObject o)
    {
        int? pid = o["pid"] is JsonValue p && p.GetValueKind() is JsonValueKind.Number && p.TryGetValue(out int n) && n > 0 ? n : null;
        string? track = ServerSession.Str(o, "track", 200) is { } t && OwnerKeys.ValidTrack(t) ? t : null;
        long? ticks = o["startTicks"] is JsonValue s && s.GetValueKind() is JsonValueKind.Number && s.TryGetValue(out long k) && k >= 0 ? k : null;
        string? boot = ServerSession.Str(o, "bootId", MaxBootId) is { } b && SessionStartInput.PlainId(b) ? b : null;
        string? transcript = ServerSession.Str(o, "transcriptPath", ServerSession.MaxPath) is { } tp && SessionStartInput.PlainPath(tp) ? tp : null;
        string? takenBy = ServerSession.Str(o, "takenBy", ServerSession.MaxId);
        return new Record(file, track, ServerSession.Str(o, "sessionId", ServerSession.MaxId), pid,
            StatusReader.Time(ServerSession.Str(o, "startedAt", 64)), StatusStates.Stale, Problem: null)
        {
            StartTicks = ticks,
            BootId = boot,
            TranscriptPath = transcript,
            TakenBy = takenBy,
        };
    }

    private static bool Schema(JsonObject o) => o["schema"] is JsonValue s && s.TryGetValue(out int version) && version is 1;

    /// <summary>
    /// The fill cell of the transcript at <paramref name="path"/> (C4, as the run rows show theirs: a whole percent, "!"
    /// at or above the line); null when there is none.
    /// </summary>
    private static string? FillOf(string path, ReadBudget budget, Lazy<ContextLine?> lines, FillCache? cache)
    {
        TranscriptFill? read;
        try
        {
            if (!budget.Run(() => Transcript(path, cache), out read))
            {
                return null;
            }
        }
        catch (IOException)
        {
            return null;
        }

        if (read?.Tokens is not { } tokens || read.Model is not { Length: > 0 } model || lines.Value is not { } line)
        {
            return null;
        }

        ContextLineResolution resolved = line.Resolve(FillGauge.Key("anthropic", model));
        if (ModelLimits.Resolve(runtime: null, resolved).Divisor is not { } window || window <= 0)
        {
            return null;
        }

        double share = (double)tokens.Sum / window;
        if (share is < 0 or > 9.99)
        {
            return null;
        }

        string text = Math.Round(share * 100, 0, MidpointRounding.AwayFromZero).ToString(CultureInfo.InvariantCulture) + "%";
        return resolved.Line > 0 && share >= resolved.Line ? text + "!" : text;
    }

    /// <summary>
    /// The transcript read once (<see cref="ClaudeTranscriptFill.Read"/>), only when it is a regular file reached without
    /// a link; null when it is not or cannot be read. On Linux the type is told before the open
    /// (<see cref="StatusFile.IsRegularFile"/>, the same helper the wake log reads through, #341): a FIFO at the path
    /// would block the open until a writer comes, one leaked thread per `status --watch` refresh. Off Linux only a
    /// missing file is refused here and the open's own check stays the backstop.
    /// </summary>
    private static TranscriptFill? Transcript(string path, FillCache? cache)
    {
        try
        {
            if (StatusFile.IsLink(path))
            {
                return null;
            }

            if (OperatingSystem.IsLinux() ? StatusFile.IsRegularFile(path) is not true : !File.Exists(path))
            {
                return null;
            }

            using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
            if (!stream.CanSeek)
            {
                return null;
            }

            // #275: the size and mtime of the opened file (its handle, not the path) key the watch's cache.
            long size = stream.Length;
            DateTime mtime = File.GetLastWriteTimeUtc(stream.SafeFileHandle);
            if (cache is not null && cache.TryGet(path, size, mtime, out TranscriptFill? kept))
            {
                return kept;
            }

            using StreamReader reader = new(stream, Json.Utf8, detectEncodingFromByteOrderMarks: true);
            TranscriptFill? fill = ClaudeTranscriptFill.Read(reader);
            cache?.Put(path, size, mtime, fill);
            return fill;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return null;
        }
    }
}
