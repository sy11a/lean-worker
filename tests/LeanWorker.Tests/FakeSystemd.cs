using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The systemd contact points of <c>lw run</c> as a test drives them: the units the probe lists and what the
/// <c>systemd-run</c> call answers, with every call recorded.
/// </summary>
internal sealed class FakeSystemd
{
    public List<string> Loaded { get; } = [];

    public List<(string Program, string[] Argv)> Calls { get; } = [];

    public int Probes { get; private set; }

    public int Exit { get; set; }

    public string Error { get; set; } = string.Empty;

    public Exception? RunThrows { get; set; }

    public Exception? ProbeThrows { get; set; }

    public SystemdRun Seam => new(_ => Task.FromResult(Probe()), (program, argv, _) => Task.FromResult(Run(program, argv)));

    /// <summary>
    /// Whether the <c>systemd-run</c> program the verb names is on this machine (the path is fixed, not a seam): the
    /// tests that get as far as the launch skip where it is not.
    /// </summary>
    public static void RequireLaunchProgram()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "the verbs run on Linux only");
        Assert.SkipUnless(File.Exists("/usr/bin/systemd-run") || File.Exists("/bin/systemd-run"), "systemd-run is not installed here (its path is fixed, not a seam)");
    }

    private IReadOnlyList<string> Probe()
    {
        Probes++;
        if (ProbeThrows is { } ex)
        {
            throw ex;
        }

        return [.. Loaded];
    }

    private (int Exit, string Error) Run(string program, IReadOnlyList<string> argv)
    {
        lock (Calls)
        {
            Calls.Add((program, [.. argv]));
        }

        if (RunThrows is { } ex)
        {
            throw ex;
        }

        return (Exit, Error);
    }
}
