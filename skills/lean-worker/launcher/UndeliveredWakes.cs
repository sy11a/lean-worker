// The read side of K4's log for `status` (spec K4, T8): the wakes of <state>/wakes/undelivered.jsonl with an undelivered
// line and no delivered line for the same id. Read-only and lock-free on purpose: the writers (UndeliveredLog) hold the
// file exclusively only for one append, and a reader that took a lock could make a launcher's append wait. A reader
// may therefore see a last line half written: a line that does not parse is skipped (the next read sees it whole). The
// write-ahead line of a wake being sent right now is an undelivered line too; the merge does not mark a row whose
// status.json says the wake is pending while its launcher lives (StatusMerge).
//
// The file is the launcher's but in the user's state directory, so it is read like a run's file: not through a link,
// a regular seekable file only, the last ReadLimit bytes at most (the log is never swept; its tail holds the newest
// wakes, and a delivered line always follows its undelivered one), each step under the scan's budget. On Linux the
// regular file is told before the open (an lstat, #341): a FIFO at the path would block the open until a writer
// comes, and the watch would leak one blocked thread per refresh. A tail cut at
// ReadLimit, or open wakes dropped past MaxOpen, is a header problem (#265 m6); an open refused while an append holds
// the file is tried again up to OpenRetries times, 25 ms apart (#265 m7).

using System.Text.Json;
using System.Text.Json.Nodes;

namespace LeanWorker;

internal sealed record UndeliveredWakes(IReadOnlyList<UndeliveredWakes.Wake> Open, string? Problem)
{
    /// <summary>
    /// The most bytes read from the end of the file.
    /// </summary>
    public const int ReadLimit = 1024 * 1024;

    /// <summary>
    /// The most open wakes kept (the newest).
    /// </summary>
    public const int MaxOpen = 1000;

    /// <summary>
    /// One wake not delivered: its id, owner track, run id, the run's status, when its last line was written, and the
    /// report path its last undelivered line names (the run dir's report.md; null when none).
    /// </summary>
    internal sealed record Wake(string Id, string Track, string Run, string? Status, DateTimeOffset? At, string? Report = null);

    public static UndeliveredWakes None { get; } = new([], Problem: null);

    /// <summary>
    /// Whether <paramref name="track"/>'s run <paramref name="run"/> has an open wake.
    /// </summary>
    public bool Has(string? track, string run) =>
        Open.Any(w => string.Equals(w.Run, run, StringComparison.Ordinal) && (track is null || string.Equals(w.Track, track, StringComparison.Ordinal)));

    /// <summary>
    /// The open wakes of the log under <paramref name="stateRoot"/> (none without one or without the file); a file that
    /// cannot be read gives a problem for the header, never an exception.
    /// </summary>
    public static UndeliveredWakes Read(string? stateRoot, ReadBudget budget)
    {
        ArgumentNullException.ThrowIfNull(budget);
        if (stateRoot is null)
        {
            return None;
        }

        string path = UndeliveredLog.PathIn(stateRoot);
        try
        {
            return budget.Run(() => ReadHere(path), out UndeliveredWakes? wakes) && wakes is not null
                ? wakes
                : new UndeliveredWakes([], "undelivered.jsonl did not answer in time") { Failed = true };
        }
        catch (IOException)
        {
            return new UndeliveredWakes([], "undelivered.jsonl cannot be read") { Failed = true };
        }
    }

    /// <summary>
    /// The read itself failed (the file did not answer in time or could not be opened or read): <see cref="Open"/> is
    /// empty because nothing was read, not because no wake is open (the watch keeps its last good set, #265 m7).
    /// </summary>
    public bool Failed { get; init; }

    /// <summary>
    /// This failed read shown with the wakes of <paramref name="lastGood"/> (the watch's last good read, #265 m7): the
    /// problem stays in the header, the marks stay on their rows.
    /// </summary>
    public UndeliveredWakes KeepingLast(UndeliveredWakes lastGood)
    {
        ArgumentNullException.ThrowIfNull(lastGood);
        return Failed && lastGood.Open.Count > 0 ? this with { Open = lastGood.Open, Problem = Problem + "; its last good read shown" } : this;
    }

    private static UndeliveredWakes ReadHere(string path)
    {
        string folder = Path.GetDirectoryName(path)!;
        if (StatusFile.Exists(path) is not true)
        {
            return None;
        }

        if (StatusFile.IsLink(folder) || StatusFile.IsLink(path))
        {
            return new UndeliveredWakes([], "undelivered.jsonl (or its folder) is a symbolic link; not read");
        }

        // #341: the type is told before the open (the lstat of StatusFile.IsRegularFile), so a FIFO at the
        // path is refused without opening it — the open would block until a writer comes, the budget would
        // give up on the read and the thread would stay blocked, one more per `status --watch` refresh.
        // Off Linux the type cannot be told this way and the open's own check below stays the backstop.
        if (OperatingSystem.IsLinux() && StatusFile.IsRegularFile(path) is not true)
        {
            return new UndeliveredWakes([], "undelivered.jsonl is not a regular file; not read");
        }

        using FileStream fs = OpenLog(path);
        if (!fs.CanSeek || StatusFile.IsLink(path))
        {
            return new UndeliveredWakes([], "undelivered.jsonl is not a regular file; not read");
        }

        long start = Math.Max(0, fs.Length - ReadLimit);
        fs.Position = start;
        byte[] buffer = new byte[(int)(fs.Length - start)];
        int read = StreamRead.ReadFully(fs, buffer);
        string text = Json.Utf8.GetString(buffer, 0, read);
        // A tail that starts inside a line drops that partial line.
        int first = start > 0 ? text.IndexOf('\n', StringComparison.Ordinal) + 1 : 0;
        List<Wake> open = OpenIn(text[first..].Split('\n'), out int dropped);
        // #265 m6: a cut tail or dropped open wakes are said in the header, never silent.
        List<string> problems = [];
        if (start > 0)
        {
            problems.Add("undelivered.jsonl is over 1 MiB: only its last 1 MiB read, older open wakes may be missing");
        }

        if (dropped > 0)
        {
            problems.Add(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{dropped} older open wakes of undelivered.jsonl not shown (at most {MaxOpen})"));
        }

        return new UndeliveredWakes(Reconciled(open), problems.Count > 0 ? string.Join("; ", problems) : null);
    }

    /// <summary>
    /// How many times the open is tried again when it fails (#265 m7: an append holds the file exclusively for a moment).
    /// </summary>
    internal const int OpenRetries = 3;

    /// <summary>
    /// The pause between two opens (#265 m7).
    /// </summary>
    internal static readonly TimeSpan OpenRetryPause = TimeSpan.FromMilliseconds(25);

    // #265 m7: an open refused while a writer holds the file (its lock for one append) is tried again up to OpenRetries
    // times, OpenRetryPause apart; a missing file or folder is not. Runs on the caller's budgeted thread.
    private static FileStream OpenLog(string path)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 0);
            }
            catch (IOException ex) when (attempt < OpenRetries && ex is not (FileNotFoundException or DirectoryNotFoundException))
            {
                Thread.Sleep(OpenRetryPause);
            }
        }
    }

    /// <summary>
    /// #258: <paramref name="open"/> without the wakes whose run's status.json says <c>wake: delivered</c> (the
    /// delivered line could not be appended, so the log keeps only undelivered ones). The run's status.json is found next
    /// to the report path the line names (an absolute path whose folder is named as the run, else it is not looked
    /// at), read as a run's file (<see cref="StatusFile.ReadHere"/>: not through a link, a regular file, capped); one that
    /// cannot be read keeps the wake open. Runs on the caller's budgeted thread.
    /// </summary>
    internal static List<Wake> Reconciled(List<Wake> open) => [.. open.Where(w => !DeliveredPerStatus(w))];

    private static bool DeliveredPerStatus(Wake w)
    {
        if (w.Report is not { } report || !Path.IsPathFullyQualified(report))
        {
            return false;
        }

        string? runDir = Path.GetDirectoryName(report);
        if (runDir is null || !string.Equals(Path.GetFileName(runDir), w.Run, StringComparison.Ordinal))
        {
            return false;
        }

        StatusFile.Content content = StatusFile.ReadHere(Path.Combine(runDir, "status.json"));
        return content.Bytes is { } bytes
               && StatusFile.ParseObject(bytes, out _) is { } status
               && Json.Str(status, "wake") is UndeliveredLog.Delivered;
    }

    /// <summary>
    /// The wakes of <paramref name="lines"/> with an undelivered line and no later delivered one, newest last.
    /// </summary>
    internal static List<Wake> OpenIn(IEnumerable<string> lines) => OpenIn(lines, out _);

    /// <summary>
    /// <see cref="OpenIn(IEnumerable{string})"/>, with how many older open wakes past <see cref="MaxOpen"/> were dropped.
    /// </summary>
    internal static List<Wake> OpenIn(IEnumerable<string> lines, out int dropped)
    {
        Dictionary<string, Wake> open = new(StringComparer.Ordinal);
        foreach (string line in lines)
        {
            if (Line(line) is not { } o || ServerSession.Str(o, "id", 64) is not { } id || !id.StartsWith(SessionMeta.MessageIdPrefix, StringComparison.Ordinal))
            {
                continue;
            }

            string? state = ServerSession.Str(o, "state", 16);
            if (state is UndeliveredLog.Delivered)
            {
                _ = open.Remove(id);
            }
            else if (state is UndeliveredLog.Undelivered && ServerSession.Str(o, "track", 200) is { } track && OwnerKeys.RunId(ServerSession.Str(o, "run", 200)) is { } run)
            {
                open[id] = new Wake(id, track, run, ServerSession.Str(o, "status", 64), StatusReader.Time(ServerSession.Str(o, "at", 64)),
                    ServerSession.Str(o, "report", 4096));
            }
        }

        dropped = Math.Max(0, open.Count - MaxOpen);
        return [.. open.Values.OrderBy(w => w.At ?? DateTimeOffset.MinValue).TakeLast(MaxOpen)];
    }

    private static JsonObject? Line(string line)
    {
        if (line.Length is 0 or > 64 * 1024)
        {
            return null;
        }

        try
        {
            return StrictJson.Parse(Json.Utf8.GetBytes(line)) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
