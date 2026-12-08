using System.Runtime.CompilerServices;

namespace LeanWorker.Tests;

/// <summary>
/// Keeps the tests' temp folders out of the passwd home, wherever the caller's TMPDIR points (issue #383). The rigs
/// make their folders under <see cref="Path.GetTempPath"/>; when that is at or under the home, a worker's writable tmp
/// bind lies in the real home and the floor refuses it before the check a case is about. Before any test runs, such a
/// temp path is replaced for this process (and the processes it starts) by a fresh folder under /var/tmp, deleted at
/// exit.
/// </summary>
internal static class TestTempRoot
{
    private const string Variable = "TMPDIR";
    private const string Fallback = "/var/tmp";

    /// <summary>
    /// Whether <paramref name="path"/> is, by its real path, at or under the passwd entry's home.
    /// </summary>
    internal static bool IsInHome(string path)
    {
        return OperatingSystem.IsLinux() && NativeMethods.PasswdHome() is { } home && Path.IsPathFullyQualified(home)
            && ResolvedPath.IsAtOrUnder(ResolvedPath.Of(Path.TrimEndingDirectorySeparator(path)), ResolvedPath.Of(home));
    }

    [ModuleInitializer]
    internal static void LeaveHome()
    {
        if (!IsInHome(Path.GetTempPath()))
        {
            return;
        }

        Environment.SetEnvironmentVariable(Variable, Fallback);
        string root = Directory.CreateTempSubdirectory("lw-tests-").FullName;
        Environment.SetEnvironmentVariable(Variable, root);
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
