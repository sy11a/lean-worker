using System.Runtime.Versioning;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// #273: <c>LeanWorker opencode2 orchestrator</c> takes the track's lock (the session-start hook's
/// <c>&lt;state&gt;/orchestrators/&lt;track@&gt;.lock</c>) after the server checks and holds it across the Claude record check
/// (again), the I3 list, the create and the checks after it. A lock the test holds refuses the start after
/// <see cref="OrchestratorCommand.Host.LockWait"/> on the host's clock (exit 2, no I3 list, no session); a lock released
/// within the wait lets it go on; a Claude record written after the first check is seen under the lock; the lock is free
/// again after the start.
/// </summary>
[UnsupportedOSPlatform("windows")]
public sealed class OrchestratorTrackLockTests : IDisposable
{
    private const string RepoName = OrchestratorStartRig.RepoName;

    private readonly OrchestratorStartRig _rig = new();

    public void Dispose() => _rig.Dispose();

    [Fact]
    public void The_start_waits_30_s_for_the_track_lock_by_default()
    {
        Assert.Equal(TimeSpan.FromSeconds(30), _rig.Host("/").LockWait);
        Assert.Equal(TimeSpan.FromSeconds(30), OrchestratorFiles.StartLockWait);
    }

    [Fact]
    public async Task A_start_while_the_track_lock_is_held_is_refused_with_exit_2_and_no_sessionAsync()
    {
        string main = await _rig.NewRepoAsync();
        await using FileStream held = await _rig.HoldAsync();

        (int code, string stdout, string stderr) = await OrchestratorStartRig.RunAsync(_rig.Host(main) with { LockWait = TimeSpan.Zero });

        Assert.Equal(2, code);
        Assert.Empty(stdout);
        Assert.Contains($"the lock of track {RepoName} ({_rig.LockFile}) could not be had within 0 s (", stderr, StringComparison.Ordinal);
        Assert.Contains("another orchestrator start or a Claude session's start holds it (I3); try again", stderr, StringComparison.Ordinal);
        Assert.Empty(_rig.Server.Creates);
        Assert.Empty(_rig.Server.Lists);
    }

    [Fact]
    public async Task A_held_lock_is_waited_for_up_to_the_lock_wait_on_the_hosts_clock_then_refusedAsync()
    {
        string main = await _rig.NewRepoAsync();
        await using FileStream held = await _rig.HoldAsync();
        TimerClock clock = new();
        (int Code, string Stdout, string Stderr) result = default;

        await clock.RunAsync(async () => result = await OrchestratorStartRig.RunAsync(_rig.Host(main) with { Clock = clock, LockWait = TimeSpan.FromSeconds(2) }));

        Assert.Equal(2, result.Code);
        Assert.Contains("could not be had within 2 s", result.Stderr, StringComparison.Ordinal);
        Assert.InRange(clock.Now, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2) + HeldFile.Poll);
        Assert.Empty(_rig.Server.Creates);
        Assert.Empty(_rig.Server.Lists);
    }

    [Fact]
    public async Task A_lock_released_within_the_wait_lets_the_start_create_its_sessionAsync()
    {
        string main = await _rig.NewRepoAsync();
        FileStream held = await _rig.HoldAsync();
        TimerClock inner = new();
        ReleaseAtClock clock = new(inner, TimeSpan.FromSeconds(1), () => held.Dispose());
        (int Code, string Stdout, string Stderr) result = default;

        try
        {
            await inner.RunAsync(async () => result = await OrchestratorStartRig.RunAsync(_rig.Host(main) with { Clock = clock }));
        }
        finally
        {
            await held.DisposeAsync();
        }

        Assert.True(result.Code is 0, result.Stderr);
        Assert.True(clock.Released);
        Assert.InRange(inner.Now, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1) + (2 * HeldFile.Poll));
        _ = Assert.Single(_rig.Server.Creates);
        await _rig.AssertLockFreeAsync();
    }

    [Fact]
    public async Task A_claude_record_written_after_the_first_check_is_seen_under_the_lock_and_refusesAsync()
    {
        string main = await _rig.NewRepoAsync();
        OrchestratorCommand.Host host = _rig.Host(main);
        string? file = null;
        // A Claude session's hook writes its record while the start talks to the server (after the first check).
        OrchestratorCommand.Host racing = host with
        {
            Connect = async token =>
            {
                (V2Connection Server, V2Home Home) connected = await host.Connect(token);
                file = _rig.WriteClaudeRecord();
                return connected;
            },
        };

        (int code, string stdout, string stderr) = await OrchestratorStartRig.RunAsync(racing);

        Assert.Equal(2, code);
        Assert.Empty(stdout);
        Assert.Contains($"track {RepoName} already has a live orchestrator: Claude session c0ffee, pid {OrchestratorStartRig.ClaudePid} (I3, {file}); end that session first", stderr, StringComparison.Ordinal);
        Assert.Empty(_rig.Server.Creates);
        Assert.Empty(_rig.Server.Lists);
        await _rig.AssertLockFreeAsync();
    }
}
