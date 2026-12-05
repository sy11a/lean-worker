// The files the session-start hook (SessionStartHook, spec T5, plan G8) writes under <state>/orchestrators/: the folder
// (mode 0700), the track's lock (<track@>.lock, held exclusively as UndeliveredLog holds its log: FileShare.None, which
// .NET on Unix takes as an exclusive flock, polled), the records and the +taken. files (mode 0600, written atomically: a
// temporary dot file in the same folder, flushed to disk, renamed over the target) and the line appended to
// CLAUDE_ENV_FILE. Never through a link: a link at the folder or at a file is refused, before and after; on Linux a file
// written in place (the lock, the env file) must be a regular file with one link.

using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace LeanWorker;

internal static class OrchestratorFiles
{
    /// <summary>
    /// How long the hook waits for the track's lock (held by another hook, or by an `opencode2 orchestrator` start); past
    /// it, the hook writes nothing.
    /// </summary>
    public static readonly TimeSpan LockWait = TimeSpan.FromSeconds(5);

    /// <summary>
    /// #273: how long an `opencode2 orchestrator` start waits for the track's lock (another start holds it across its
    /// server calls, a hook for at most its server check and file work); past it, the start is refused (exit 2).
    /// </summary>
    public static readonly TimeSpan StartLockWait = TimeSpan.FromSeconds(30);

    public const string What = "an orchestrator record";
    public const string Rule = " (T5)";

    /// <summary>
    /// <c>&lt;folder&gt;/&lt;track@&gt;.lock</c>.
    /// </summary>
    public static string LockPath(string folder, string track) => Path.Combine(folder, RunRecords.TrackFolder(track) + ".lock");

    /// <summary>
    /// <c>&lt;folder&gt;/&lt;track@&gt;+taken.&lt;8 hex of SHA-256 of the session id&gt;.json</c> (#352: no track's
    /// record name, the <c>+</c> being no track character).
    /// </summary>
    public static string TakenPath(string folder, string track, string sessionId) => Taken(folder, track, sessionId, ClaudeRecordSource.TakenInfix);

    /// <summary>
    /// #352: the name <see cref="TakenPath"/> had before, <c>&lt;folder&gt;/&lt;track@&gt;.taken.&lt;8 hex&gt;.json</c>
    /// (also the record name of the track <c>&lt;track&gt;.taken.&lt;8 hex&gt;</c>); only ever removed, never written.
    /// </summary>
    public static string LegacyTakenPath(string folder, string track, string sessionId) => Taken(folder, track, sessionId, ClaudeRecordSource.LegacyTakenInfix);

    private static string Taken(string folder, string track, string sessionId, string infix)
    {
        ArgumentNullException.ThrowIfNull(sessionId);
        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sessionId)))[..8].ToLowerInvariant();
        return Path.Combine(folder, RunRecords.TrackFolder(track) + infix + hash + ".json");
    }

    /// <summary>
    /// The <c>.taken.</c> files of <paramref name="track"/> in <paramref name="folder"/>: names of exactly the shape of
    /// <see cref="TakenPath"/> or of <see cref="LegacyTakenPath"/> (#352: files written before the rename are still
    /// cleaned up); links left out.
    /// </summary>
    public static IEnumerable<string> TakenFiles(string folder, string track)
    {
        foreach (string infix in (string[])[ClaudeRecordSource.TakenInfix, ClaudeRecordSource.LegacyTakenInfix])
        {
            string prefix = RunRecords.TrackFolder(track) + infix;
            foreach (string file in Directory.EnumerateFiles(folder, prefix + "*.json"))
            {
                string rest = Path.GetFileName(file)[prefix.Length..];
                if (rest.Length is 13 && rest.EndsWith(".json", StringComparison.Ordinal) && rest[..8].All(c => char.IsAsciiHexDigitLower(c))
                    && !StatusFile.IsLink(file))
                {
                    yield return file;
                }
            }
        }
    }

    /// <summary>
    /// The records folder, made with mode 0700 when missing; a link there is refused before and after.
    /// </summary>
    public static void EnsureFolder(string folder)
    {
        RefuseLink(folder);
        _ = OperatingSystem.IsWindows() ? Directory.CreateDirectory(folder) : Directory.CreateDirectory(folder, V2HomeFiles.Mode700);
        RefuseLink(folder);
    }

    /// <summary>
    /// <paramref name="content"/> written to <paramref name="file"/> atomically: a temporary file in
    /// <paramref name="folder"/> (0600, flushed to disk) renamed over it; a link at the folder or the file is refused.
    /// </summary>
    public static void WriteAtomic(string folder, string file, JsonObject content)
    {
        ArgumentNullException.ThrowIfNull(content);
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
            Forget(temp);
            throw;
        }
    }

    /// <summary>
    /// <paramref name="line"/> appended to the regular file <paramref name="file"/> (made 0600 when missing; never through
    /// a link, only a regular file with one link), flushed to disk.
    /// </summary>
    public static void Append(string file, string line)
    {
        RefuseOther(file);
        FileStreamOptions options = new() { Mode = FileMode.Append, Access = FileAccess.Write, Share = FileShare.ReadWrite };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = V2HomeFiles.Mode600;
        }

        using FileStream stream = new(file, options);
        RefuseOther(file);
        stream.Write(Json.Utf8.GetBytes(line));
        stream.Flush(flushToDisk: true);
    }

    private static void Forget(string temp)
    {
        try
        {
            File.Delete(temp);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Left behind: a dot file the reader does not list.
        }
    }

    /// <summary>
    /// Refuses a symbolic link at <paramref name="path"/> (an <see cref="IOException"/>).
    /// </summary>
    public static void RefuseLink(string path) => HeldFile.RefuseLink(path, What, Rule);

    private static void RefuseOther(string path) => HeldFile.RefuseOther(path, What, Rule);
}
