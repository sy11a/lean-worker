using System.Security.Cryptography;
using System.Text;

namespace LeanWorker.Harness;

/// <summary>
/// Spec 0.2 / H2, issues #181 and #203: the hard check that protects the real home's v1 opencode files. Other v1
/// sessions on the machine write the shared v1 database all the time, so a stat of it cannot tell who wrote; what the
/// harness relies on instead is that <c>tests/harness/run.sh</c> mounts the v1 folders read-only for the harness's
/// process tree (creating a missing one as an empty folder first, and refusing a list entry that is a symlink or not a
/// folder). Before any start each v1 folder must exist, refuse a new file and sit on a read-only mount; when one does
/// not, nothing is started. This side resolves symlinks itself (<see cref="RealPath"/>) before it reads the mounts.
/// </summary>
internal static class V1ReadOnlyBelt
{
    /// <summary>
    /// errno of a write to a read-only file system (Linux).
    /// </summary>
    public const int Erofs = 30;

    /// <summary>
    /// The name prefix of a probe file.
    /// </summary>
    public const string ProbePrefix = ".lw-harness-probe-";

    /// <summary>
    /// The mount table of this process.
    /// </summary>
    public const string MountInfoFile = "/proc/self/mountinfo";

    /// <summary>
    /// The real home's v1 folders run.sh mounts read-only, relative to the home. The list in tests/harness/run.sh must
    /// match this one, in the same order.
    /// </summary>
    public static readonly string[] Folders = [".local/share/opencode", ".local/state/opencode", ".config/opencode", ".cache/opencode", ".opencode"];

    /// <summary>
    /// Throws <see cref="InvalidOperationException"/> (fail closed) when a v1 folder of <paramref name="realHome"/>
    /// does not exist, is writable to this process, is not on a read-only mount of <see cref="MountInfoFile"/>, when a
    /// probe fails for any reason other than a read-only refusal, or when the mount table cannot be read. A missing
    /// folder is refused like a writable one: run.sh creates and mounts every one of them.
    /// </summary>
    public static void Require(string realHome) => Require(realHome, path => CreateProbe(path));

    /// <summary>
    /// <see cref="Require(string)"/> with the probe file created by <paramref name="createProbe"/> (a test seam); the
    /// mounts are read from <see cref="MountInfoFile"/>.
    /// </summary>
    public static void Require(string realHome, Func<string, Stream> createProbe) => Require(realHome, createProbe, () => ReadMountInfo(MountInfoFile));

    /// <summary>
    /// <see cref="Require(string)"/> with the probe file created by <paramref name="createProbe"/> and the mount table
    /// (the text of a mountinfo file) given by <paramref name="mountInfo"/>, asked once and only when a folder exists
    /// (test seams). The checks run in this order: every existing folder is on a read-only mount, every existing folder
    /// refuses a probe, no folder is missing. A folder is probed only once the mount table puts it on a read-only mount,
    /// so the harness itself never writes a probe into a real v1 folder outside run.sh.
    /// </summary>
    public static void Require(string realHome, Func<string, Stream> createProbe, Func<string> mountInfo)
    {
        ArgumentNullException.ThrowIfNull(mountInfo);
        string[] dirs = [.. Folders.Select(folder => Path.GetFullPath(Path.Combine(realHome, folder)))];
        string[] missing = [.. dirs.Where(dir => !Directory.Exists(dir))];
        string[] existing = [.. dirs.Except(missing, StringComparer.Ordinal)];
        string mounts = existing.Length is 0 ? string.Empty : mountInfo();
        string? notReadOnlyMount = existing.FirstOrDefault(dir => !IsOnReadOnlyMount(RealPath.Resolve(dir), mounts));
        if (notReadOnlyMount is not null)
        {
            throw new InvalidOperationException("harness guard: " + notReadOnlyMount + " is not on a read-only mount: run the harness through tests/harness/run.sh; nothing is started");
        }

        foreach (string dir in existing)
        {
            if (!IsReadOnly(dir, createProbe))
            {
                throw new InvalidOperationException("harness guard: " + dir + " is writable: run the harness through tests/harness/run.sh; nothing is started");
            }
        }

        if (missing.Length is 0)
        {
            return;
        }

        throw new InvalidOperationException("harness guard: " + string.Join(", ", missing) + " does not exist (or is not a folder): run the harness through tests/harness/run.sh; nothing is started");
    }

    /// <summary>
    /// True when <paramref name="dir"/> refuses a new file; false when it accepted the probe (which is deleted again).
    /// Throws <see cref="InvalidOperationException"/> when the probe failed for another reason.
    /// </summary>
    public static bool IsReadOnly(string dir) => IsReadOnly(dir, path => CreateProbe(path));

    /// <summary>
    /// <see cref="IsReadOnly(string)"/> with the probe file created by <paramref name="createProbe"/>.
    /// </summary>
    public static bool IsReadOnly(string dir, Func<string, Stream> createProbe)
    {
        ArgumentNullException.ThrowIfNull(createProbe);
        string probe = Path.Combine(dir, ProbePrefix + Convert.ToHexString(RandomNumberGenerator.GetBytes(8)));
        Stream created;
        try
        {
            created = createProbe(probe);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (IsReadOnlyRefusal(ex))
            {
                return true;
            }

            throw new InvalidOperationException("harness guard: the probe of " + dir + " failed (" + ex.GetType().Name + ": " + ex.Message + "); nothing is started", ex);
        }

        created.Dispose();
        File.Delete(probe);
        return false;
    }

    /// <summary>
    /// True for the refusals a read-only folder gives: an <see cref="IOException"/> with errno EROFS, or an
    /// <see cref="UnauthorizedAccessException"/>. A refusal alone does not prove the mount;
    /// <see cref="IsOnReadOnlyMount"/> does.
    /// </summary>
    public static bool IsReadOnlyRefusal(Exception ex) =>
        ex is UnauthorizedAccessException || (ex is IOException io && io.HResult == Erofs);

    /// <summary>
    /// True when the mount of <paramref name="dir"/> (an absolute real path) in <paramref name="mountInfo"/> (the text
    /// of a mountinfo file) is read-only. The lines are read in order and a line counts when its mount point (field 5,
    /// octal escapes such as <c>\040</c> decoded) is <paramref name="dir"/> or a parent of it. A later counting line is
    /// on top of the current best match and replaces it: a mount at the same point or a deeper parent covers it, and a
    /// mount at a strict parent of the best match hides the earlier, deeper mount (in <c>/a/b ro</c> then <c>/a rw</c>,
    /// <c>/a/b/c</c> is reached through the rw mount). So the last counting line decides, and its per-mount options
    /// (field 6) must contain <c>ro</c>. False when no line matches.
    /// </summary>
    public static bool IsOnReadOnlyMount(string dir, string mountInfo)
    {
        ArgumentNullException.ThrowIfNull(dir);
        ArgumentNullException.ThrowIfNull(mountInfo);
        string target = Path.TrimEndingDirectorySeparator(dir);
        bool readOnly = false;
        foreach (string line in mountInfo.Split('\n'))
        {
            string[] fields = line.Split(' ');
            if (fields.Length < 6)
            {
                continue;
            }

            // Every later line that contains the folder is on top of the best match so far: at the same point or a
            // deeper parent it covers it, at a strict parent of it it hides it.
            string mountPoint = Path.TrimEndingDirectorySeparator(Unescape(fields[4]));
            if (!Contains(mountPoint, target))
            {
                continue;
            }

            readOnly = fields[5].Split(',').Contains("ro", StringComparer.Ordinal);
        }

        return readOnly;
    }

    /// <summary>
    /// The text of the mountinfo file <paramref name="file"/>; throws <see cref="InvalidOperationException"/> (fail
    /// closed) when it cannot be read.
    /// </summary>
    public static string ReadMountInfo(string file)
    {
        try
        {
            return File.ReadAllText(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException("harness guard: cannot read " + file + " (" + ex.GetType().Name + ": " + ex.Message + "); nothing is started", ex);
        }
    }

    private static bool Contains(string mountPoint, string dir)
    {
        return string.Equals(mountPoint, dir, StringComparison.Ordinal)
            || mountPoint is "/"
            || dir.StartsWith(mountPoint + "/", StringComparison.Ordinal);
    }

    private static string Unescape(string field)
    {
        StringBuilder text = new(field.Length);
        for (int i = 0; i < field.Length; i++)
        {
            if (field[i] == '\\' && i + 3 < field.Length && IsOctalDigit(field[i + 1]) && IsOctalDigit(field[i + 2]) && IsOctalDigit(field[i + 3]))
            {
                _ = text.Append((char)(((field[i + 1] - '0') * 64) + ((field[i + 2] - '0') * 8) + (field[i + 3] - '0')));
                i += 3;
            }
            else
            {
                _ = text.Append(field[i]);
            }
        }

        return text.ToString();
    }

    private static bool IsOctalDigit(char c) => c is >= '0' and <= '7';

    private static FileStream CreateProbe(string path) => new(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
}
