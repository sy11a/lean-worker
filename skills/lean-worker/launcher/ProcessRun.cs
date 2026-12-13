using System.Diagnostics;

namespace LeanWorker;

/// <summary>
/// The one shape of an external run the launcher's two argv-only runners share (the gh runner of
/// <see cref="GithubForge"/> and the verify step runner of <see cref="VerifyCommand"/>): the executable first,
/// then the arguments on ArgumentList — no shell ever — the caller's own environment (the operator's gh login,
/// the repository's build scripts as its user, Z67), both output streams captured and stdin redirected only when
/// the caller will write it (the forge's text over stdin, Z25; a step takes none). The caller reads the streams
/// and reaps the process its own way — the forge under a time limit, a step until it ends — and translates a
/// failed start into its own refusal.
/// </summary>
internal static class ProcessRun
{
    /// <summary>
    /// The started process for <paramref name="argv"/> (the executable first, then the arguments), its working
    /// directory <paramref name="workingDirectory"/> (null: the caller's own), stdin redirected when
    /// <paramref name="redirectStdin"/>. Null when none started; a start that fails throws as
    /// <see cref="Process.Start(ProcessStartInfo)"/> does.
    /// </summary>
    internal static Process? Start(IReadOnlyList<string> argv, bool redirectStdin = false, string? workingDirectory = null)
    {
        ProcessStartInfo psi = new(argv[0])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = redirectStdin,
            UseShellExecute = false,
        };
        if (workingDirectory is not null)
        {
            psi.WorkingDirectory = workingDirectory;
        }

        for (int i = 1; i < argv.Count; i++)
        {
            psi.ArgumentList.Add(argv[i]);
        }

        return Process.Start(psi);
    }
}
