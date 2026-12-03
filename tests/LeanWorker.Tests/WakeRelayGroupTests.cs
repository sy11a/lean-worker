using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// #313: a relay that exits at once, before its process group could be read, still has what it left in that group
/// finished after its normal exit (the real runner, on the real /proc); the group is finished only while every member
/// left started not later than the moment of the exit (<see cref="ProcessGroup.LeftBehind"/>), and that moment is read
/// from <c>uptime</c> in clock ticks (<see cref="ProcFs.UptimeTicks"/>). Every process a test starts is killed at its end.
/// </summary>
[UnsupportedOSPlatform("windows")]
public sealed class WakeRelayGroupTests : IDisposable
{
    private readonly TempDirs _dirs = new();

    public void Dispose() => _dirs.Dispose();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>
    /// The real runner: a relay that starts <c>sleep 300 &amp;</c> and exits at once (often before its group can be
    /// read) is delivered and its background sleep is finished after the normal exit. Repeated 20 times, since the old
    /// runner missed the group about one run in three. Linux only, bounded.
    /// </summary>
    [Fact]
    public async Task Issue_313_the_real_runner_finishes_what_a_relay_that_exited_at_once_left_in_its_groupAsync()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux() && ProcessGroup.Available, "needs Linux with setsid and /proc");
        string dir = _dirs.Create("lw-wake-relay");
        string script = Path.Combine(dir, "msg-relay");
        // The pid file is the text argument ($4), so each run writes its own.
        await File.WriteAllTextAsync(script, "#!/bin/sh\nsleep 300 &\necho $! > \"$4\"\nexit 0\n", Token);
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        List<int> started = [];
        try
        {
            for (int i = 0; i < 20; i++)
            {
                string run = i.ToString(CultureInfo.InvariantCulture);
                string file = Path.Combine(dir, "background" + run);
                RelayRun end = await new WakeRelay().RunAsync(script, ["send", "n", "--text", file], TimeSpan.FromSeconds(20), Token);

                Assert.Equal(RelayRun.Exited(0), end);
                Assert.True(File.Exists(file), "run " + run + ": the relay did not write its background pid");
                int background = int.Parse((await File.ReadAllTextAsync(file, Token)).Trim(), CultureInfo.InvariantCulture);
                started.Add(background);
                Assert.True(await GoneAsync(background), "run " + run + ": the background sleep outlived the relay's fast exit");
            }
        }
        finally
        {
            started.ForEach(pid => KillLeft(pid));
        }
    }

    /// <summary>
    /// The check on the real /proc: a group whose leader (setsid in place) exited with a member left is finished only
    /// when every member started not later than the moment given; a member started later, no member, a live process
    /// holding the id itself, or the ids 0 and 1 finish nothing.
    /// </summary>
    [Fact]
    public async Task Issue_313_a_group_left_by_a_gone_leader_is_finished_only_while_every_member_started_by_the_moment_of_the_exitAsync()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux() && ProcessGroup.Available, "needs Linux with setsid and /proc");
        string dir = _dirs.Create("lw-wake-group");
        string pidFile = Path.Combine(dir, "background");
        string script = Path.Combine(dir, "leader");
        await File.WriteAllTextAsync(script, "#!/bin/sh\nsleep 300 &\necho $! > '" + pidFile + "'\nexit 0\n", Token);
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        int background = 0;
        int leader = 0;
        try
        {
            int group;
            using (Process gone = Start(ProcessGroup.SetsidPath, "--wait", script))
            {
                group = gone.Id;
                await gone.WaitForExitAsync(Token);
            }

            background = int.Parse((await File.ReadAllTextAsync(pidFile, Token)).Trim(), CultureInfo.InvariantCulture);
            ProcProbe probe = ProcFs.Host.Stat(background);
            Assert.Equal((ProbeKind.Present, group), (probe.Kind, probe.Stat.Pgrp));
            long start = probe.Stat.StartTicks;

            // A member started after the moment of the exit (as one a reused id's new group would hold) stops the finish.
            Assert.False(ProcessGroup.LeftBehind(group, start - 1), "a member started after the moment of the exit was signalled");
            Assert.True(ProcessGroup.LeftBehind(group, start));
            Assert.False(ProcessGroup.LeftBehind(0, long.MaxValue));
            Assert.False(ProcessGroup.LeftBehind(1, long.MaxValue));

            KillLeft(background);
            Assert.True(await GoneAsync(background));
            Assert.False(ProcessGroup.LeftBehind(group, long.MaxValue), "a group with no member left was finished");

            // A live process with the id itself (here the leader, alive): the id was not left behind.
            using Process live = Start(ProcessGroup.SetsidPath, "--wait", "/bin/sleep", "300");
            leader = live.Id;
            // setsid calls setsid() in place, then execs sleep: wait (bounded) until the group is the leader's own.
            for (int i = 0; i < 100 && ProcFs.Host.Stat(leader).Stat.Pgrp != leader; i++)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(20), TimeProvider.System, Token);
            }

            Assert.Equal(leader, ProcFs.Host.Stat(leader).Stat.Pgrp);
            Assert.False(ProcessGroup.LeftBehind(leader, long.MaxValue), "a group whose id a live process holds was finished");
        }
        finally
        {
            KillLeft(background);
            KillLeft(leader);
        }
    }

    [Theory]
    [InlineData("12345.67 999.00\n", 100L, 1234567L)]
    [InlineData("0.01 0.00", 100L, 1L)]
    [InlineData("0.019 0.00", 100L, 1L)]
    [InlineData("garbage 1.0", 100L, null)]
    [InlineData("-5.00 1.0", 100L, null)]
    [InlineData(null, 100L, null)]
    [InlineData("12345.67 999.00", null, null)]
    public void Issue_313_the_uptime_in_clock_ticks_is_read_from_the_uptime_file_rounded_down_else_null(string? uptime, long? hz, long? ticks)
    {
        string root = _dirs.Create("lw-fake-proc");
        if (uptime is not null)
        {
            File.WriteAllText(Path.Combine(root, "uptime"), uptime);
        }

        Assert.Equal(ticks, new ProcFs(root) { TicksPerSecond = hz }.UptimeTicks());
    }

    private static Process Start(string file, params string[] arguments)
    {
        ProcessStartInfo info = new(file) { UseShellExecute = false };
        arguments.ToList().ForEach(a => info.ArgumentList.Add(a));
        return Process.Start(info) ?? throw new InvalidOperationException(file + " was not started");
    }

    /// <summary>
    /// Whether <paramref name="pid"/> is a running process (a zombie is not).
    /// </summary>
    private static bool Alive(int pid) =>
        ProcFs.Host.Stat(pid) is { Kind: ProbeKind.Present } probe && probe.Stat.State is not ('Z' or 'X');

    /// <summary>
    /// Whether <paramref name="pid"/> stops running within five seconds.
    /// </summary>
    private static async Task<bool> GoneAsync(int pid)
    {
        for (int i = 0; i < 100 && Alive(pid); i++)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(50), TimeProvider.System, Token);
        }

        return !Alive(pid);
    }

    /// <summary>
    /// Kills <paramref name="pid"/> when a test left it running (0: none).
    /// </summary>
    private static void KillLeft(int pid)
    {
        if (pid <= 0 || !Alive(pid))
        {
            return;
        }

        try
        {
            using Process left = Process.GetProcessById(pid);
            left.Kill();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Gone already.
        }
    }
}
