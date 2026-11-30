// The opencode 2 unit's cgroup (security review M2b): the default listener identity is the unit's exact ControlGroup,
// read once per launch with `systemctl --user show -p ControlGroup --value <unit>` (an argument list, no shell, the
// already validated unit name, bounded by the probe's time). An empty answer means the unit is not loaded (or not
// running): exit 8 naming the unit. Matching the exact path, not a "/<unit>" suffix, keeps a same-user process in
// another cgroup that happens to end that way from passing.

using System.Diagnostics;
using System.Globalization;

namespace LeanWorker;

internal static class UnitCgroup
{
    private static readonly string[] _fixedPaths = ["/usr/bin/systemctl", "/bin/systemctl"];

    /// <summary>
    /// The cgroup path of the systemd user unit <paramref name="unit"/>. Throws <see cref="LaunchRefusedException"/>
    /// (exit 8) when systemctl is missing, fails, does not finish before <paramref name="cancellationToken"/> fires, or
    /// answers nothing (the unit is not loaded: S4's text naming the unit) or not a cgroup path.
    /// </summary>
    public static async Task<string> ReadAsync(string unit, Uri url, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(unit);
        ArgumentNullException.ThrowIfNull(url);
        string command = "systemctl --user show -p ControlGroup --value " + unit;
        using Process process = Start(unit, url, command);
        process.StandardInput.Close();
        string output;
        string error;
        try
        {
            Task<string> stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
            Task<string> stderr = process.StandardError.ReadToEndAsync(cancellationToken);
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            output = await stdout.ConfigureAwait(false);
            error = await stderr.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Kill(process);
            throw Refused(url, command + " did not finish within the probe's time");
        }

        if (process.ExitCode is not 0)
        {
            string first = error.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty;
            throw Refused(url, command + " failed (exit " + process.ExitCode.ToString(CultureInfo.InvariantCulture) + "): " + ContextLine.Escape(first.Length > 200 ? first[..200] : first));
        }

        string? path;
        try
        {
            path = Parse(output);
        }
        catch (FormatException ex)
        {
            throw Refused(url, command + " gave no cgroup path: " + ex.Message);
        }

        return path ?? throw new LaunchRefusedException(LaunchRefused.ServerDown, ServerProbe.DownMessage(url, unit),
            command + " gave no cgroup: " + unit + " is not loaded (or not running)");
    }

    /// <summary>
    /// The cgroup path in systemctl's answer: null for an empty answer (the unit is not loaded); otherwise one line
    /// that starts with <c>/</c> and has no control character, else <see cref="FormatException"/>.
    /// </summary>
    public static string? Parse(string output)
    {
        ArgumentNullException.ThrowIfNull(output);
        string text = output.EndsWith('\n') ? output[..^1] : output;
        if (text.Length is 0)
        {
            return null;
        }

        return text.StartsWith('/') && !text.Any(c => char.IsControl(c))
            ? text
            : throw new FormatException("the answer is not one line starting with /");
    }

    private static Process Start(string unit, Uri url, string command)
    {
        string systemctl = _fixedPaths.FirstOrDefault(p => File.Exists(p)) ?? Launcher.FindOnPath("systemctl")
            ?? throw Refused(url, "systemctl is not found, so the cgroup of " + unit + " cannot be read");
        ProcessStartInfo psi = new(systemctl)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (string a in (string[])["--user", "show", "-p", "ControlGroup", "--value", "--", unit])
        {
            psi.ArgumentList.Add(a);
        }

        try
        {
            return Process.Start(psi) ?? throw Refused(url, command + " could not be started");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException)
        {
            throw Refused(url, command + " could not be started: " + ContextLine.Escape(ex.Message));
        }
    }

    private static LaunchRefusedException Refused(Uri url, string why) =>
        new(LaunchRefused.ServerDown, "cannot verify the process listening on " + ServerProbe.Shown(url), why);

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
