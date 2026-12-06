// The systemd contact points of `lw run` (docs/spec/lw-runs-waits.md, 0.7, U3, U4): the collision
// probe `systemctl --user list-units --all 'lw-*.service'` and the one `systemd-run --user` call that
// launches the transient unit. Argument lists only, never a shell; systemd-run and systemctl are
// at their fixed paths (/usr/bin/... or /bin/..., never PATH); the process environment is built
// from scratch (XDG_RUNTIME_DIR=/run/user/<euid>, a fixed PATH, LANG=C; no DBUS_* and nothing
// else inherited), so the caller's environment cannot choose who answers — the discipline of the
// launcher's other systemd reads (UnitCgroup). The two seams are delegates, so a test drives the
// verb without a user manager.

using System.Diagnostics;
using System.Globalization;

namespace LeanWorker;

/// <summary>
/// The verb's systemd calls: <see cref="LoadedUnits"/> names the units the user manager holds of the
/// <c>lw-*.service</c> pattern (U3's probe); <see cref="Run"/> runs one program (a fixed path) with
/// an argument list (never a shell) and gives its exit code and its stderr.
/// </summary>
internal sealed record SystemdRun(
    Func<CancellationToken, Task<IReadOnlyList<string>>> LoadedUnits,
    Func<string, IReadOnlyList<string>, CancellationToken, Task<(int Exit, string Error)>> Run)
{
    private static readonly string[] _systemctlPaths = ["/usr/bin/systemctl", "/bin/systemctl"];

    private static readonly string[] _systemdRunPaths = ["/usr/bin/systemd-run", "/bin/systemd-run"];

    private const string FixedPath = "/usr/bin:/bin";

    /// <summary>
    /// This machine's contact points (Linux only).
    /// </summary>
    public static SystemdRun ForHost()
    {
        return new SystemdRun(
            async token => await LoadedUnitsAsync(token).ConfigureAwait(false),
            async (program, argv, token) => await RunProgramAsync(program, argv, token).ConfigureAwait(false));
    }

    /// <summary>
    /// The systemd-run program at its fixed path; a refusal when it is not there (PATH is never searched).
    /// </summary>
    public static string SystemdRunPath()
    {
        return _systemdRunPaths.FirstOrDefault(path => File.Exists(path))
               ?? throw new LaunchException("systemd-run is not at " + string.Join(" or ", _systemdRunPaths)
                                            + " (PATH is not searched), so the unit cannot be launched");
    }

    /// <summary>
    /// The units the user manager holds of the `lw-*.service` pattern (U3's probe), by their names.
    /// </summary>
    private static async Task<IReadOnlyList<string>> LoadedUnitsAsync(CancellationToken cancellationToken)
    {
        string systemctl = _systemctlPaths.FirstOrDefault(path => File.Exists(path))
            ?? throw new LaunchException("systemctl is not at " + string.Join(" or ", _systemctlPaths)
                                         + " (PATH is not searched), so loaded lw-*.service units cannot be probed");
        // --all: a unit that is loaded but inactive is a collision all the same (U3).
        Process process = Start(systemctl, ["--user", "list-units", "--all", "--no-legend", "--no-pager", "lw-*.service"]);
        (string stdout, string error, int exit) = await FinishAsync(process, cancellationToken).ConfigureAwait(false);
        if (exit is not 0)
        {
            throw new LaunchException(string.Create(CultureInfo.InvariantCulture,
                $"systemctl --user list-units failed (exit {exit}): {FirstLine(error)}"));
        }

        return ParseUnits(stdout);
    }

    /// <summary>
    /// The unit names in `systemctl list-units` output: the first field of each line that names an
    /// lw-*.service, the failed-unit marker `●` (a leading field of the line) dropped. systemctl
    /// never marks a name with a trailing `*`, so none is stripped here.
    /// </summary>
    public static IReadOnlyList<string> ParseUnits(string output)
    {
        List<string> units = [];
        foreach (string line in output.Split('\n'))
        {
            string[] fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length > 0 && fields[0] is "\u25CF")
            {
                fields = fields[1..];
            }

            if (fields.Length is 0 || !fields[0].EndsWith(".service", StringComparison.Ordinal)
                || !fields[0].StartsWith("lw-", StringComparison.Ordinal))
            {
                continue;
            }

            units.Add(fields[0]);
        }

        return units;
    }

    private static async Task<(int Exit, string Error)> RunProgramAsync(string program, IReadOnlyList<string> argv, CancellationToken cancellationToken)
    {
        (_, string error, int exit) = await FinishAsync(Start(program, argv), cancellationToken).ConfigureAwait(false);
        return (exit, error);
    }

    private static async Task<(string Stdout, string Error, int Exit)> FinishAsync(Process process, CancellationToken cancellationToken)
    {
        Task<string> outTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        Task<string> errTask = process.StandardError.ReadToEndAsync(cancellationToken);
        string stdout;
        string error;
        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            stdout = await outTask.ConfigureAwait(false);
            error = await errTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Kill(process);
            throw new LaunchException(programName(process) + " did not finish");
        }

        return (stdout, error, process.ExitCode);
    }

    private static string programName(Process process) =>
        process.StartInfo is { FileName: { Length: > 0 } file } ? file : "the systemd command";

    /// <summary>
    /// The first line of a tool's stderr, at most 200 characters, escaped for a message.
    /// </summary>
    public static string FirstLine(string text)
    {
        string first = text.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty;
        return ContextLine.Escape((first.Length > 200 ? first[..200] : first).Trim());
    }

    private static Process Start(string program, IReadOnlyList<string> argv)
    {
        if (!OperatingSystem.IsLinux())
        {
            throw new LaunchException("the systemd user manager is reachable on Linux only");
        }

        ProcessStartInfo psi = new(program)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        // Built from scratch (review f3, as UnitCgroup does): nothing of the caller's environment, so no DBUS_* or
        // XDG_RUNTIME_DIR of its choosing points the call at another manager.
        psi.Environment.Clear();
        psi.Environment["XDG_RUNTIME_DIR"] = "/run/user/" + NativeMethods.EffectiveUid().ToString(CultureInfo.InvariantCulture);
        psi.Environment["PATH"] = FixedPath;
        psi.Environment["LANG"] = "C";
        foreach (string a in argv)
        {
            psi.ArgumentList.Add(a);
        }

        try
        {
            return Process.Start(psi) ?? throw new LaunchException(program + " could not be started");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException)
        {
            throw new LaunchException(program + " could not be started: " + ContextLine.Escape(ex.Message));
        }
    }

    private static void Kill(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // It ended meanwhile.
        }
    }
}
