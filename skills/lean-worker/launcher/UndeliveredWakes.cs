// The read side of K4's log for `status` (spec K4, T8): the wakes of <state>/wakes/undelivered.jsonl with an undelivered
// line and no delivered line for the same id. Read-only and lock-free on purpose: the writers (UndeliveredLog) hold the
// file exclusively only for one append, and a reader that took a lock could make a launcher's append wait. A reader
// may therefore see a last line half written: a line that does not parse is skipped (the next read sees it whole). The
// write-ahead line of a wake being sent right now is an undelivered line too; the merge does not mark a row whose
// status.json says the wake is pending while its launcher lives (StatusMerge).
//
// The file is the launcher's but in the user's state directory, so it is read like a run's file: not through a link,
// a regular seekable file only, the last ReadLimit bytes at most (the log is never swept; its tail holds the newest
// wakes, and a delivered line always follows its undelivered one), each step under the scan's budget.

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
    /// One wake not delivered: its id, owner track, run id, the run's status and when its last line was written.
    /// </summary>
    internal sealed record Wake(string Id, string Track, string Run, string? Status, DateTimeOffset? At);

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
                : new UndeliveredWakes([], "undelivered.jsonl did not answer in time");
        }
        catch (IOException)
        {
            return new UndeliveredWakes([], "undelivered.jsonl cannot be read");
        }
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

        using FileStream fs = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 0);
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
        return new UndeliveredWakes(OpenIn(text[first..].Split('\n')), Problem: null);
    }

    /// <summary>
    /// The wakes of <paramref name="lines"/> with an undelivered line and no later delivered one, newest last.
    /// </summary>
    internal static List<Wake> OpenIn(IEnumerable<string> lines)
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
                open[id] = new Wake(id, track, run, ServerSession.Str(o, "status", 64), StatusReader.Time(ServerSession.Str(o, "at", 64)));
            }
        }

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
