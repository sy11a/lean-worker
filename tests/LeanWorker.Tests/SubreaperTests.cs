using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.Versioning;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// #116: the sweep of the worker's orphaned descendants, over real processes (a sh "worker" that leaves a sleep behind).
/// The sweep signals children of this test process, so the class runs alone ("launcher-process-state").
/// </summary>
[Collection("launcher-process-state")]
[UnsupportedOSPlatform("windows")]
public sealed class SubreaperTests : IDisposable
{
    private static readonly TimeSpan _bound = TimeSpan.FromSeconds(20);

    private readonly TempDirs _dirs = new();
    private readonly List<int> _left = [];

    public void Dispose()
    {
        foreach (int pid in _left.Where(p => !Dead(p)))
        {
            _ = NativeMethods.Signal(pid, NativeMethods.SigKill);
        }

        _dirs.Dispose();
    }

    private static void SkipUnlessSubreaper() =>
        Assert.SkipUnless(OperatingSystem.IsLinux() && Subreaper.Arm(), "needs Linux with PR_SET_CHILD_SUBREAPER");

    private static bool Dead(int pid)
    {
        ProcProbe probe = ProcFs.Host.Stat(pid);
        return probe.Kind is ProbeKind.Absent || (probe.Kind is ProbeKind.Present && probe.Stat.Exited);
    }

    private static async Task UntilAsync(Func<bool> condition, string what)
    {
        Stopwatch clock = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(clock.Elapsed < _bound, what);
            await Task.Delay(TimeSpan.FromMilliseconds(20), TimeProvider.System, TestContext.Current.CancellationToken);
        }
    }

    // Runs the "worker" to its end; it prints the pid of what it leaves behind, which is then this process's child.
    private async Task<(int Worker, int Orphan)> OrphanOfAsync(string executable, string script)
    {
        ProcessStartInfo psi = new(executable) { UseShellExecute = false, RedirectStandardOutput = true };
        foreach (string arg in executable is "setsid" ? new[] { "sh", "-c", script } : ["-c", script])
        {
            psi.ArgumentList.Add(arg);
        }

        using Process worker = Process.Start(psi)!;
        string? line = await worker.StandardOutput.ReadLineAsync(TestContext.Current.CancellationToken);
        await worker.WaitForExitAsync(TestContext.Current.CancellationToken);
        int orphan = int.Parse(line!, CultureInfo.InvariantCulture);
        _left.Add(orphan);
        await UntilAsync(() => ProcFs.Host.ParentOf(orphan)?.Ppid == Environment.ProcessId, "the orphan was not reparented to this process");
        return (worker.Id, orphan);
    }

    [Theory]
    // its own session (setsid)
    [InlineData("sh", "setsid sleep 60 >/dev/null 2>&1 & echo $!")]
    // the worker's session (the worker is a session leader, as a launched worker is)
    [InlineData("setsid", "sleep 60 >/dev/null 2>&1 & echo $!")]
    // a session whose leader is dead (a double fork's intermediate)
    [InlineData("sh", "setsid -w sh -c 'sleep 60 >/dev/null 2>&1 & echo $!'; true")]
    public async Task An_orphan_pinned_on_the_worker_by_its_session_is_killedAsync(string executable, string script)
    {
        SkipUnlessSubreaper();
        IReadOnlySet<int> before = Subreaper.Children();
        (int worker, int orphan) = await OrphanOfAsync(executable, script);
        // setsid may not have run yet in the background child: the sweep reads the session it ends in.
        if (script.StartsWith("setsid sleep", StringComparison.Ordinal))
        {
            await UntilAsync(() => ProcFs.Host.Stat(orphan).Stat.Session == orphan, "the orphan did not make its session");
        }

        int killed = Subreaper.Sweep(before, worker);

        Assert.True(killed >= 1, "nothing was signalled");
        await UntilAsync(() => Dead(orphan), "the orphan survived the sweep");
    }

    [Fact]
    public async Task A_child_of_an_unrelated_session_with_a_living_leader_is_sparedAsync()
    {
        SkipUnlessSubreaper();
        string pidFile = Path.Combine(_dirs.Create("lw-sub"), "pid");
        IReadOnlySet<int> before = Subreaper.Children();
        // Another program's session, its leader alive, in which a child orphans a sleep.
        ProcessStartInfo psi = new("setsid") { UseShellExecute = false };
        foreach (string arg in new[] { "sh", "-c", "sh -c 'sleep 60 & echo $! > \"$0\"' \"$0\"; sleep 60", pidFile })
        {
            psi.ArgumentList.Add(arg);
        }

        using Process leader = Process.Start(psi)!;
        try
        {
            await UntilAsync(() => File.Exists(pidFile) && new FileInfo(pidFile).Length > 1, "no pid was written");
            int orphan = int.Parse((await File.ReadAllTextAsync(pidFile, TestContext.Current.CancellationToken)).Trim(), CultureInfo.InvariantCulture);
            _left.Add(orphan);
            await UntilAsync(() => ProcFs.Host.ParentOf(orphan)?.Ppid == Environment.ProcessId, "the orphan was not reparented to this process");

            // The leader itself is in the snapshot's place: a direct child with its own session, as the v2 server is.
            _ = Subreaper.Sweep(new HashSet<int>(before) { leader.Id }, workerPid: int.MaxValue);

            Assert.False(Dead(orphan), "a process of a living unrelated session was killed");
            Assert.False(leader.HasExited, "a child of the snapshot was killed");
        }
        finally
        {
            leader.Kill(entireProcessTree: true);
            await leader.WaitForExitAsync(TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task A_child_from_before_the_worker_is_never_sweptAsync()
    {
        SkipUnlessSubreaper();
        // The v2 server's shape: the launcher's own child in a session of its own, which would count as an escapee.
        ProcessStartInfo psi = new("setsid") { UseShellExecute = false };
        psi.ArgumentList.Add("sleep");
        psi.ArgumentList.Add("60");
        using Process server = Process.Start(psi)!;
        try
        {
            await UntilAsync(() => ProcFs.Host.Stat(server.Id).Stat.Session == server.Id, "the server did not make its session");
            IReadOnlySet<int> before = Subreaper.Children();
            Assert.Contains(server.Id, before);

            _ = Subreaper.Sweep(before, workerPid: int.MaxValue);
            await Task.Delay(TimeSpan.FromMilliseconds(200), TimeProvider.System, TestContext.Current.CancellationToken);

            Assert.False(server.HasExited, "the launcher's own child was swept");
        }
        finally
        {
            server.Kill();
            await server.WaitForExitAsync(TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task A_launch_kills_what_its_worker_left_outside_the_groupAsync()
    {
        SkipUnlessSubreaper();
        string pidFile = Path.Combine(_dirs.Create("lw-sub"), "pid");
        string root = _dirs.NewRoot();

        (int code, _) = await RunAsyncGolden.RunAsync(root,
            RunAsyncGolden.Worker("setsid sleep 60 </dev/null >/dev/null 2>&1 & echo $! > " + ContinueFromRunFilesLaunchTests.Q(pidFile)));

        int orphan = int.Parse((await File.ReadAllTextAsync(pidFile, TestContext.Current.CancellationToken)).Trim(), CultureInfo.InvariantCulture);
        _left.Add(orphan);
        Assert.Equal(0, code);
        await UntilAsync(() => Dead(orphan), "the worker's escaped child outlived the launch");
    }

    // Arm() false hands the worker's end a null snapshot. Linux has no seam to make prctl fail, so that path is
    // entered directly: the group is finished as before and nothing is swept.
    [Fact]
    public async Task Without_the_subreaper_the_workers_end_sweeps_nothingAsync()
    {
        SkipUnlessSubreaper();
        (int worker, int orphan) = await OrphanOfAsync("sh", "setsid sleep 60 >/dev/null 2>&1 & echo $!");
        Prepared prep = new(Executable: "echo", Args: [], Env: [], CommandText: "echo", ScratchDirectory: null, WorkingDirectory: Path.GetTempPath());
        MethodInfo end = typeof(Launcher).Assembly.GetType("LeanWorker.WorkerProcess", throwOnError: true)!
            .GetMethod("FinishWorkerEndAsync", BindingFlags.NonPublic | BindingFlags.Static)!;

        await (Task)end.Invoke(obj: null, [prep, null, worker])!;

        Assert.False(Dead(orphan), "the orphan was swept without a snapshot");
    }
}
