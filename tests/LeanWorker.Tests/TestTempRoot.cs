using System.Runtime.CompilerServices;

namespace LeanWorker.Tests;

/// <summary>
/// Chooses where the tests' temp folders go (issues #383 and #208). The rigs make their folders under
/// <see cref="Path.GetTempPath"/>. Before any test runs, that path is replaced for this process (and the processes it
/// starts) by a fresh private folder under /var/tmp, deleted at exit, in two cases:
/// <list type="bullet">
/// <item>TMPDIR is unset or blank, so the caller made no choice. The temp path would then be the shared /tmp, a tmpfs
/// with a per-user quota that other tracks' tests fill; the suite must not depend on it having room.</item>
/// <item>TMPDIR is at or under the passwd home, where a worker's writable tmp bind lies in the real home and the floor
/// refuses it before the check a case is about.</item>
/// </list>
/// Any other TMPDIR the caller set, /tmp included, is honored. Only Linux is redirected.
/// </summary>
internal static class TestTempRoot
{
    private const string Variable = "TMPDIR";
    private const string Fallback = "/var/tmp";

    /// <summary>
    /// TMPDIR as the caller left it, read before any redirect.
    /// </summary>
    internal static string? CallerValue { get; private set; }

    /// <summary>
    /// The private folder this process was redirected to, or null when the caller's TMPDIR was honored.
    /// </summary>
    internal static string? PrivateRoot { get; private set; }

    /// <summary>
    /// Whether <paramref name="path"/> is, by its real path, at or under the passwd entry's home.
    /// </summary>
    internal static bool IsInHome(string path) => OperatingSystem.IsLinux() && IsAtOrUnderHome(path, NativeMethods.PasswdHome());

    /// <summary>
    /// Whether a process whose raw TMPDIR is <paramref name="tmpdir"/> and whose passwd home is
    /// <paramref name="home"/> must move its temp folders to a private root.
    /// </summary>
    internal static bool NeedsPrivateRoot(string? tmpdir, string? home) => string.IsNullOrWhiteSpace(tmpdir) || IsAtOrUnderHome(tmpdir, home);

    private static bool IsAtOrUnderHome(string path, string? home)
    {
        return home is not null && Path.IsPathFullyQualified(home)
            && ResolvedPath.IsAtOrUnder(ResolvedPath.Of(Path.TrimEndingDirectorySeparator(path)), ResolvedPath.Of(home));
    }

    [ModuleInitializer]
    internal static void Enter()
    {
        CallerValue = Environment.GetEnvironmentVariable(Variable);
        if (!OperatingSystem.IsLinux() || !NeedsPrivateRoot(CallerValue, NativeMethods.PasswdHome()))
        {
            return;
        }

        Environment.SetEnvironmentVariable(Variable, Fallback);
        string root = Directory.CreateTempSubdirectory("lw-tests-").FullName;
        Environment.SetEnvironmentVariable(Variable, root);
        PrivateRoot = root;
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Delete(root);
    }

    private static void Delete(string root)
    {
        try
        {
            Directory.Delete(root, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A leftover temp folder must not fail a run that already finished.
        }
    }
}
