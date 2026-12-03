// The log of wakes that failed (spec K4, section 13): <state>/wakes/undelivered.jsonl, one JSON object per line. Every
// wake appends {state: "undelivered", route: "pending", error: "pending"} before its first send (write-ahead, fsynced,
// so a launcher that dies during a send or the retries leaves it; review P3-09 m1); a failed send appends another
// undelivered line, with why, before the first retry; a delivery appends {state: "delivered"} for the same id. A wake
// with an undelivered line and no delivered line is one `status` shows (T8, P3-10).
//
// Concurrency: two launchers may end at once. Every append opens the file with FileShare.None, which .NET on Unix takes
// as an exclusive flock(2) (non-blocking), so one append holds the file at a time; a held file is retried every
// LockPoll up to the lock wait, then the append fails (HeldFile, shared with the orchestrator records' lock). The line goes through the sweep's own append
// (SweepRunsCommand.Append): a torn last line (no newline, a writer that died mid-line) is closed first, so a new line
// is never glued to it, and the write is flushed to disk before the lock is let go.
//
// Never through a link: the folder (mode 0700) and the file (mode 0600, also tightened on an existing file through the
// open handle) are refused when they are a symbolic link, and on Linux the file must be a regular file with one link,
// checked before and after the open; after the open the handle itself must be the file at the path (#257: its device and
// inode equal an lstat's, one link), so a path swapped between the check and the open is refused. The append that
// creates the file fsyncs its folder (and the folder's parent when it made the folder too), best effort.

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
    public static readonly TimeSpan LockPoll = HeldFile.Poll;

    private const string What = "a wake line";
    private const string Rule = " (K4)";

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
    public async Task<string> FailedAsync(Wake wake, string route, string? target, string error, CancellationToken cancellationToken, bool unknown = false)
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
        if (unknown)
        {
            // #256: a send that may have delivered (a msg-relay killed at its time limit); never sent again.
            line["unknown"] = true;
        }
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
        // The folder made, then the file opened readable and writable (made 0600 when missing) and held exclusively;
        // tried again every LockPoll while another append holds it, up to the lock wait. An IOException (or
        // UnauthorizedAccessException) when the folder or the file is refused or the lock stays held past the wait.
        bool folderMade = EnsureFolder();
        // #257: whether this append creates the file (then its folder entry is fsynced once the line is on disk).
        bool created = OperatingSystem.IsLinux() && NativeMethods.EntryOf(LogPath) is null;
        FileStream log = await HeldFile.OpenAsync(LogPath, _clock, _lockWait, What, Rule, cancellationToken).ConfigureAwait(false);
        await using (log.ConfigureAwait(false))
        {
            Write(log, line);
        }

        if (created)
        {
            // Best effort: the line itself is on disk already, so a folder that cannot be synced does not fail it.
            string folder = Path.GetDirectoryName(LogPath)!;
            _ = NativeMethods.SyncFolder(folder);
            if (folderMade)
            {
                _ = NativeMethods.SyncFolder(Path.GetDirectoryName(folder)!);
            }
        }

        return line.ToJsonString();
    }

    /// <summary>
    /// Appends <paramref name="line"/> to the held file <paramref name="log"/>, flushed to disk; the path is checked
    /// again first (still a regular file with one link), on Linux the open file itself is the one at the path (#257:
    /// the same device and inode as an lstat of the path, a regular file with one link), and the file's mode made 0600
    /// through the handle.
    /// </summary>
    private void Write(FileStream log, JsonObject line)
    {
        HeldFile.RefuseOther(LogPath, What, Rule);
        if (OperatingSystem.IsLinux())
        {
            RefuseSwapped(log);
        }

        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(log.SafeFileHandle, V2HomeFiles.Mode600);
        }

        SweepRunsCommand.Append(log, line);
    }

    /// <summary>
    /// #257: refuses (an <see cref="IOException"/>) a handle that is not the file now at the path: an lstat of the path
    /// that is not a regular file with one link, or whose device and inode differ from the handle's (the path was
    /// swapped between the check and the open, or the open followed a link); also a handle with more than one link.
    /// </summary>
    private void RefuseSwapped(FileStream log)
    {
        bool added = false;
        try
        {
            log.SafeFileHandle.DangerousAddRef(ref added);
            NativeMethods.FileIdentity opened = NativeMethods.IdentityOf((int)log.SafeFileHandle.DangerousGetHandle());
            NativeMethods.FileIdentity? here = NativeMethods.IdentityOf(LogPath);
            if (here is not { } at || at.Type is not EntryType.Regular || at.Links > 1 || opened.Links > 1
                || at.DevMajor != opened.DevMajor || at.DevMinor != opened.DevMinor || at.Inode != opened.Inode)
            {
                throw new IOException($"{ContextLine.Escape(LogPath)} is not the file that was opened (swapped, a link, or more than one link); {What} is not written to it{Rule}");
            }
        }
        finally
        {
            if (added)
            {
                log.SafeFileHandle.DangerousRelease();
            }
        }
    }

    /// <summary>
    /// The folder, made with mode 0700 when missing; a link there is refused before and after. True when this call made
    /// it (as far as can be told: it was not there before).
    /// </summary>
    private bool EnsureFolder()
    {
        string folder = Path.GetDirectoryName(LogPath)!;
        HeldFile.RefuseLink(folder, What, Rule);
        bool missing = !Directory.Exists(folder);
        if (OperatingSystem.IsWindows())
        {
            _ = Directory.CreateDirectory(folder);
            HeldFile.RefuseLink(folder, What, Rule);
            return missing;
        }

        _ = Directory.CreateDirectory(folder, V2HomeFiles.Mode700);
        HeldFile.RefuseLink(folder, What, Rule);
        File.SetUnixFileMode(folder, V2HomeFiles.Mode700);
        return missing;
    }

}
