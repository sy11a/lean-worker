using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace LeanWorker.Harness;

/// <summary>
/// An opencode client command left running (for example <c>run --server &lt;url&gt;</c> with a held model call), so a
/// case can SIGKILL or SIGTERM it mid-run (spec L3, T3). Its process tree is killed on dispose.
/// </summary>
internal sealed class RunningClient : IDisposable
{
    private readonly Process _process;
    private readonly StringBuilder _stdout = new();
    private readonly StringBuilder _stderr = new();

    private RunningClient(Process process)
    {
        _process = process;
        _process.OutputDataReceived += (_, e) => Append(_stdout, e.Data);
        _process.ErrorDataReceived += (_, e) => Append(_stderr, e.Data);
        _process.BeginOutputReadLine();
        _process.BeginErrorReadLine();
        _process.StandardInput.Close();
    }

    /// <summary>
    /// The client's process id.
    /// </summary>
    public int ProcessId => _process.Id;

    /// <summary>
    /// Whether the client has ended.
    /// </summary>
    public bool HasExited => _process.HasExited;

    /// <summary>
    /// The exit code; null while it runs.
    /// </summary>
    public int? ExitCode => _process.HasExited ? _process.ExitCode : null;

    /// <summary>
    /// What the client printed on stdout so far.
    /// </summary>
    public string Stdout => Read(_stdout);

    /// <summary>
    /// What the client printed on stderr so far.
    /// </summary>
    public string Stderr => Read(_stderr);

    /// <summary>
    /// Starts <paramref name="binary"/> with <paramref name="args"/> in the home's work folder (through its guard).
    /// </summary>
    public static RunningClient Start(HarnessHome home, string binary, IEnumerable<string> args)
    {
        ArgumentNullException.ThrowIfNull(home);
        ProcessStartInfo psi = home.StartInfo(binary, args, home.Work);
        return new RunningClient(Process.Start(psi) ?? throw new InvalidOperationException("opencode did not start"));
    }

    /// <summary>
    /// <see cref="Start(HarnessHome, string, IEnumerable{string})"/> with <paramref name="extra"/> added to the home's
    /// environment (for example <c>OPENCODE_CONFIG_CONTENT</c>, HX-M7-session-config). PATH and the isolated variables
    /// of spec 0.3 cannot be changed this way: naming one throws and nothing is started.
    /// </summary>
    public static RunningClient Start(HarnessHome home, string binary, IEnumerable<string> args, IReadOnlyDictionary<string, string> extra)
    {
        ArgumentNullException.ThrowIfNull(home);
        ArgumentNullException.ThrowIfNull(extra);
        ProcessStartInfo psi = home.StartInfo(binary, args, home.Work);
        foreach ((string name, string value) in extra)
        {
            if (name is "PATH" || HarnessHome.IsolatedVariables.Contains(name, StringComparer.Ordinal))
            {
                throw new InvalidOperationException("harness guard: " + name + " cannot be set for one client; nothing is started");
            }

            psi.Environment[name] = value;
        }

        return new RunningClient(Process.Start(psi) ?? throw new InvalidOperationException("opencode did not start"));
    }

    /// <summary>
    /// SIGKILL of the client process alone (not its tree).
    /// </summary>
    public async Task KillHardAsync(CancellationToken cancel)
    {
        if (!_process.HasExited)
        {
            _process.Kill(entireProcessTree: false);
        }

        _ = await WaitAsync(TimeSpan.FromSeconds(10), cancel);
    }

    /// <summary>
    /// SIGTERM of the client process, then up to <paramref name="limit"/> for it to end; true when it ended.
    /// </summary>
    public async Task<bool> TerminateAsync(TimeSpan limit, CancellationToken cancel)
    {
        if (!_process.HasExited)
        {
            await Signals.SendAsync(_process.Id, "TERM", cancel);
        }

        return await WaitAsync(limit, cancel);
    }

    /// <summary>
    /// Waits up to <paramref name="limit"/> for the client to end; true when it ended.
    /// </summary>
    public async Task<bool> WaitAsync(TimeSpan limit, CancellationToken cancel)
    {
        try
        {
            await _process.WaitForExitAsync(cancel).WaitAsync(limit, TimeProvider.System, cancel);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    /// <summary>
    /// Exit code and output for a failure message.
    /// </summary>
    public string Describe() => "client exit " + (ExitCode?.ToString(CultureInfo.InvariantCulture) ?? "(running)") + "\nstdout:\n" + Stdout + "\nstderr:\n" + Stderr;

    /// <summary>
    /// Kills the client's process tree when it still runs.
    /// </summary>
    public void Dispose()
    {
        try
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
                _ = _process.WaitForExit(TimeSpan.FromSeconds(10));
            }
        }
        catch (InvalidOperationException)
        {
            // Already gone.
        }

        _process.Dispose();
    }

    private static void Append(StringBuilder sink, string? line)
    {
        if (line is null)
        {
            return;
        }

        lock (sink)
        {
            _ = sink.AppendLine(line);
        }
    }

    private static string Read(StringBuilder sink)
    {
        lock (sink)
        {
            return sink.ToString();
        }
    }
}
