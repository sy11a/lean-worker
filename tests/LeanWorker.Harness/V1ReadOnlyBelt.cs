using System.Security.Cryptography;

namespace LeanWorker.Harness;

/// <summary>
/// Spec 0.2 / H2, issue #181: the hard check that protects the real home's v1 opencode files. Other v1 sessions on the
/// machine write the shared v1 database all the time, so a stat of it cannot tell who wrote; what the harness relies
/// on instead is that <c>tests/harness/run.sh</c> mounts the v1 folders read-only for the harness's process tree.
/// Before any start each existing v1 folder must refuse a new file; when one accepts it, nothing is started.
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
    /// The real home's v1 folders run.sh mounts read-only, relative to the home.
    /// </summary>
    public static readonly string[] Folders = [".local/share/opencode", ".config/opencode", ".opencode"];

    /// <summary>
    /// Throws <see cref="InvalidOperationException"/> when a v1 folder of <paramref name="realHome"/> that exists is
    /// writable to this process, or when a probe fails for any reason other than a read-only refusal (fail closed).
    /// A folder that does not exist is skipped.
    /// </summary>
    public static void Require(string realHome) => Require(realHome, path => CreateProbe(path));

    /// <summary>
    /// <see cref="Require(string)"/> with the probe file created by <paramref name="createProbe"/> (a test seam).
    /// </summary>
    public static void Require(string realHome, Func<string, Stream> createProbe)
    {
        foreach (string folder in Folders)
        {
            string dir = Path.GetFullPath(Path.Combine(realHome, folder));
            if (Directory.Exists(dir) && !IsReadOnly(dir, createProbe))
            {
                throw new InvalidOperationException("harness guard: " + dir + " is writable: run the harness through tests/harness/run.sh; nothing is started");
            }
        }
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
    /// <see cref="UnauthorizedAccessException"/>.
    /// </summary>
    public static bool IsReadOnlyRefusal(Exception ex) =>
        ex is UnauthorizedAccessException || (ex is IOException io && io.HResult == Erofs);

    private static FileStream CreateProbe(string path) => new(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
}
