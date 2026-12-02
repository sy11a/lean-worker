// The Claude Code orchestrator records as a `status` source (spec T1, T5; D8): <state>/orchestrators/<track@>.json =
// {schema: 1, track, sessionId, pid, transcriptPath, startedAt}, written by P3-11's session-start hook. This slice only
// reads them when they are there, never writes or removes one. Each file is read like a run's file (StatusFile: no
// link, a regular file of at most 1 MiB, strict JSON) under the scan's budget, every field checked on its own; a file
// that cannot be used is one row that says so. Liveness is the pid (T5): a live pid whose process started no later than
// the record's startedAt (/proc/<pid>/stat starttime plus the boot time) is running, one started after it is a reused
// pid (lost), a pid that is gone is lost, a pid /proc cannot tell, a record without startedAt, or any record off Linux is
// stale (never running unverified; P3-11 adds start ticks and the boot id to the record); no step or tool is shown
// (T5), and the fill (C4) is P3-11's.

using System.Text.Json;
using System.Text.Json.Nodes;

namespace LeanWorker;

internal static class ClaudeRecordSource
{
    public const string FolderName = "orchestrators";

    /// <summary>
    /// The most record files read.
    /// </summary>
    public const int MaxRecords = 200;

    /// <summary>
    /// How much later than the record's <c>startedAt</c> its process may seem to have started and still be its own.
    /// </summary>
    internal static readonly TimeSpan StartSlack = TimeSpan.FromSeconds(2);

    /// <summary>
    /// One record: its file, track, Claude session id and pid (each null when the file does not hold a usable one), when
    /// it started, its state (running, lost, stale) and why a file could not be used.
    /// </summary>
    internal sealed record Record(string File, string? Track, string? SessionId, int? Pid, DateTimeOffset? StartedAt, string State, string? Problem);

    /// <summary>
    /// The records under <paramref name="stateRoot"/> (none without a state directory or a records folder), and whether
    /// the listing finished in time.
    /// </summary>
    public static (List<Record> Records, bool Complete) Read(string? stateRoot, StatusReader reader, ReadBudget budget)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(budget);
        if (stateRoot is null)
        {
            return ([], true);
        }

        string folder = Path.Combine(stateRoot, FolderName);
        (List<string> files, bool complete) = budget.List(add => Collect(folder, add));
        return ([.. files.Order(StringComparer.Ordinal).Take(MaxRecords).Select(f => One(f, reader, budget))], complete);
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

    private static Record One(string file, StatusReader reader, ReadBudget budget)
    {
        StatusFile.Content content = StatusFile.Read(file, budget);
        if (content.Bytes is not { } bytes || StatusFile.ParseObject(bytes, out _) is not { } o)
        {
            return new Record(file, Track: null, SessionId: null, Pid: null, StartedAt: null, StatusStates.Stale, "the record " + (content.Problem ?? "is not a JSON object"));
        }

        Record fields = Fields(file, o);
        if (fields.Pid is not { } pid || fields.Track is null || !Schema(o))
        {
            return fields with { Problem = "the record has no schema 1, track or pid" };
        }

        ProcProbe probe = reader.Proc.Stat(pid);
        return probe.Kind switch
        {
            ProbeKind.Present when !probe.Stat.Exited => Verified(fields, probe.Stat, reader.Proc),
            ProbeKind.Absent or ProbeKind.Present => fields with { State = StatusStates.Lost, Problem = null },
            _ => fields with { State = StatusStates.Stale, Problem = "its pid cannot be checked" },
        };
    }

    /// <summary>
    /// A record whose pid is a live process: running only when that process started no later than the record's
    /// <c>startedAt</c> (the record is written after its process started; a reused pid always starts later: lost).
    /// Without <c>startedAt</c>, off Linux, or when the start cannot be read: stale, never running unverified.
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
        return new Record(file, track, ServerSession.Str(o, "sessionId", ServerSession.MaxId), pid,
            StatusReader.Time(ServerSession.Str(o, "startedAt", 64)), StatusStates.Stale, Problem: null);
    }

    private static bool Schema(JsonObject o) => o["schema"] is JsonValue s && s.TryGetValue(out int version) && version is 1;
}
