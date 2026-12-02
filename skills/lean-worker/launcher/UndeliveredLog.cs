// The log of wakes that failed (spec K4, section 13): <state>/wakes/undelivered.jsonl, one JSON object per line. Every
// wake appends {state: "undelivered", route: "pending", error: "pending"} before its first send (write-ahead, fsynced,
// so a launcher that dies during a send or the retries leaves it; review P3-09 m1); a failed send appends another
// undelivered line, with why, before the first retry; a delivery appends {state: "delivered"} for the same id. A wake
// with an undelivered line and no delivered line is one `status` shows (T8, P3-10).
//
// Concurrency: two launchers may end at once. Every append opens the file with FileShare.None, which .NET on Unix takes
// as an exclusive flock(2) (non-blocking), so one append holds the file at a time; a held file is retried every
// LockPoll up to the lock wait, then the append fails. The line goes through the sweep's own append
// (SweepRunsCommand.Append): a torn last line (no newline, a writer that died mid-line) is closed first, so a new line
// is never glued to it, and the write is flushed to disk before the lock is let go.
//
// Never through a link: the folder (mode 0700) and the file (mode 0600, also tightened on an existing file through the
// open handle) are refused when they are a symbolic link, and on Linux the file must be a regular file with one link,
// checked before and after the open.

using System.Text.Json.Nodes;

namespace LeanWorker;

internal sealed class UndeliveredLog
{
    public const string FolderName = "wakes";
    public const string FileName = "undelivered.jsonl";
    public const string Undelivered = "undelivered";
    public const string Delivered = "delivered";

    /// <summary>
    /// How long an append waits for another launcher's append by default.
    /// </summary>
    public static readonly TimeSpan DefaultLockWait = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How often a held file is tried again.
    /// </summary>
    public static readonly TimeSpan LockPoll = TimeSpan.FromMilliseconds(25);

    /// <summary>
    /// The longest error text kept in a line.
    /// </summary>
    public const int MaxError = 300;

    private readonly TimeProvider _clock;
    private readonly TimeSpan _lockWait;

    /// <summary>
    /// The log at <paramref name="path"/> (<see cref="PathIn"/> in the launcher; a test gives its own), its lock waited
    /// for up to <paramref name="lockWait"/> (null: <see cref="DefaultLockWait"/>) on <paramref name="clock"/>.
    /// </summary>
    public UndeliveredLog(string path, TimeProvider? clock = null, TimeSpan? lockWait = null)
    {
        ArgumentNullException.ThrowIfNull(path);
        LogPath = Path.GetFullPath(path);
        _clock = clock ?? TimeProvider.System;
        _lockWait = lockWait ?? DefaultLockWait;
    }

    /// <summary>
    /// The file's path.
    /// </summary>
    public string LogPath { get; }

    /// <summary>
    /// <c>&lt;state&gt;/wakes/undelivered.jsonl</c>.
    /// </summary>
    public static string PathIn(string stateRoot) => Path.Combine(stateRoot, FolderName, FileName);

    /// <summary>
    /// The log under this process's state directory (<see cref="StatusIndex.StateRoot"/>); null when none is known.
    /// </summary>
    public static UndeliveredLog? ForHost() =>
        StatusIndex.StateRoot(name => Environment.GetEnvironmentVariable(name)) is { } state ? new UndeliveredLog(PathIn(state)) : null;

    /// <summary>
    /// K4: the wake <paramref name="wake"/> failed on <paramref name="route"/> (<c>opencode</c>, <c>msg-relay</c>,
    /// <c>none</c> when no owner was found, or <c>pending</c> for the write-ahead line before the first send) to <paramref name="target"/> (a session id, a relay name, or null) with
    /// <paramref name="error"/>. The line holds id, state (undelivered), track, run, status, exit, report, route,
    /// target, error and at, and is on disk when this returns. Returns the line written.
    /// </summary>
    public async Task<string> FailedAsync(Wake wake, string route, string? target, string error, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(wake);
        ArgumentNullException.ThrowIfNull(error);
        string kept = ContextLine.Escape(error);
        JsonObject line = Line(wake, Undelivered);
        line["status"] = wake.Status;
        line["exit"] = wake.ExitCode;
        line["report"] = wake.ReportPath;
        line["route"] = route;
        line["target"] = target;
        line["error"] = kept.Length > MaxError ? kept[..MaxError] + "..." : kept;
        string written = await AppendAsync(line, cancellationToken).ConfigureAwait(false);
        return written;
    }

    /// <summary>
    /// K4: the wake <paramref name="wake"/>, logged before, was delivered on <paramref name="route"/> to
    /// <paramref name="target"/> at send <paramref name="attempt"/> (1 is the first send). The line holds id, state
    /// (delivered), track, run, route, target, attempt and at. Returns the line written.
    /// </summary>
    public async Task<string> DeliveredAsync(Wake wake, string route, string? target, int attempt, CancellationToken cancellationToken)
    {
        JsonObject line = Line(wake, Delivered);
        line["route"] = route;
        line["target"] = target;
        line["attempt"] = attempt;
        string written = await AppendAsync(line, cancellationToken).ConfigureAwait(false);
        return written;
    }

    /// <summary>
    /// The keys every line starts with: id, state, track, run.
    /// </summary>
    private static JsonObject Line(Wake wake, string state)
    {
        ArgumentNullException.ThrowIfNull(wake);
        return new JsonObject
        {
            ["id"] = wake.Id,
            ["state"] = state,
            ["track"] = wake.Track,
            ["run"] = wake.Run,
        };
    }

    /// <summary>
    /// <paramref name="line"/> with <c>at</c> (now) appended under the file's lock and flushed to disk; returns its text.
    /// </summary>
    private async Task<string> AppendAsync(JsonObject line, CancellationToken cancellationToken)
    {
        line["at"] = RunStatus.Stamp(_clock.GetUtcNow());
        FileStream log = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using (log.ConfigureAwait(false))
        {
            Write(log, line);
        }

        return line.ToJsonString();
    }

    /// <summary>
    /// Appends <paramref name="line"/> to the held file <paramref name="log"/>, flushed to disk; the path is checked
    /// again first (still a regular file with one link) and the file's mode made 0600 through the handle.
    /// </summary>
    private void Write(FileStream log, JsonObject line)
    {
        RefuseOther(LogPath);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(log.SafeFileHandle, V2HomeFiles.Mode600);
        }

        SweepRunsCommand.Append(log, line);
    }

    /// <summary>
    /// The folder, made with mode 0700 when missing; a link there is refused before and after.
    /// </summary>
    private void EnsureFolder()
    {
        string folder = Path.GetDirectoryName(LogPath)!;
        RefuseLink(folder);
        if (OperatingSystem.IsWindows())
        {
            _ = Directory.CreateDirectory(folder);
            RefuseLink(folder);
            return;
        }

        _ = Directory.CreateDirectory(folder, V2HomeFiles.Mode700);
        RefuseLink(folder);
        File.SetUnixFileMode(folder, V2HomeFiles.Mode700);
    }

    /// <summary>
    /// The folder made (<see cref="EnsureFolder"/>), then the file opened readable and writable (made 0600 when missing)
    /// and held exclusively; tried again every <see cref="LockPoll"/> while another append holds it, up to the lock
    /// wait. Throws <see cref="IOException"/> (or <see cref="UnauthorizedAccessException"/>) when the folder or the file
    /// is refused or the lock stays held past the wait.
    /// </summary>
    private async Task<FileStream> OpenAsync(CancellationToken cancellationToken)
    {
        EnsureFolder();
        FileStreamOptions options = new() { Mode = FileMode.OpenOrCreate, Access = FileAccess.ReadWrite, Share = FileShare.None };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = V2HomeFiles.Mode600;
        }

        long started = _clock.GetTimestamp();
        while (true)
        {
            RefuseOther(LogPath);
            try
            {
                return new FileStream(LogPath, options);
            }
            catch (IOException) when (_clock.GetElapsedTime(started) < _lockWait)
            {
                // Held by another launcher's append (or a passing failure): tried again.
            }

            await Task.Delay(LockPoll, _clock, cancellationToken).ConfigureAwait(false);
        }
    }

    private static void RefuseLink(string path)
    {
        if (!StatusFile.IsLink(path))
        {
            return;
        }

        throw new IOException($"{ContextLine.Escape(path)} is a symbolic link; a wake line is not written through one (K4)");
    }

    /// <summary>
    /// Refuses a link at <paramref name="path"/>, and on Linux anything there but a regular file with one link (nothing
    /// there is fine).
    /// </summary>
    private static void RefuseOther(string path)
    {
        RefuseLink(path);
        if (!OperatingSystem.IsLinux() || NativeMethods.EntryOf(path) is not { } entry || (entry.Type is EntryType.Regular && entry.Links <= 1))
        {
            return;
        }

        throw new IOException($"{ContextLine.Escape(path)} is not a regular file with one link; a wake line is not written to it (K4)");
    }
}
