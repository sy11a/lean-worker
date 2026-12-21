using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The per-track dispatch lease (defect 2, #20-class) over a fake /proc: a launch takes its track's lease; a second
/// launch on the track refuses while the holder is provably alive and its run recorded no end, naming the run and
/// the <c>--after</c> escape; a provably dead holder (no such pid, a reused pid, another boot) and a live holder
/// whose run recorded its end are taken over; <c>--after</c> and <c>--continue-from</c> of the holder's run take the
/// lease over; a holder that cannot be judged refuses, fail closed, and so does a lease file that cannot be read;
/// a launch renews its own lease across rounds, releases only its own, and never sees another track's lease.
/// </summary>
[UnsupportedOSPlatform("windows")]
public sealed class TrackLeaseTests : IDisposable
{
    private const int HolderPid = 4242;

    private const string Boot = FakeProcRoot.DefaultBoot;

    private static readonly DateTimeOffset _boot = new(2026, 12, 18, 10, 0, 0, TimeSpan.Zero);

    private static readonly DateTimeOffset _holderStart = _boot + TimeSpan.FromMinutes(1);

    private static readonly DateTimeOffset _selfStart = _boot + TimeSpan.FromMinutes(2);

    private readonly TempDirs _dirs = new();

    private readonly FakeProcRoot _proc = new();

    private readonly string _state;

    private readonly string _holderRunDir;

    public TrackLeaseTests()
    {
        _state = _dirs.Create("lw-state");
        _holderRunDir = Path.Combine(_state, "runs", "repo", "r20261218-100100-task");
        _ = Directory.CreateDirectory(_holderRunDir);
        // The test process's own identity, as the fake /proc sees it (the lease records it), and the holder's.
        _proc.Add(Environment.ProcessId, FakeProcRoot.TicksAt(_boot, _selfStart));
        _proc.Add(HolderPid, FakeProcRoot.TicksAt(_boot, _holderStart));
    }

    public void Dispose()
    {
        _proc.Dispose();
        _dirs.Dispose();
    }

    private string Lease => TrackLeases.LeasePath(_state, "repo");

    private Func<string, string?> Env => name => name is StatusIndex.StateDirVariable ? _state : null;

    private async Task<TrackLeases.Held?> HoldAsync(string runDir, string? continuesFrom = null, string? afterRun = null)
    {
        TrackLeases.Held? held = await TrackLeases.HoldAsync("repo", runDir, continuesFrom, afterRun, Env, _proc.Fs, Boot, TimeProvider.System);
        return held;
    }

    /// <summary>
    /// The holder's lease, as the holder's launcher would have written it.
    /// </summary>
    private void WriteHolderLease(int pid = HolderPid, long? ticks = null, string? boot = Boot, string? runDir = null) =>
        WriteLeaseObject(pid, ticks, boot, runDir ?? _holderRunDir);

    private void WriteLeaseObject(int pid, long? ticks, string? boot, string runDir)
    {
        // The holder's launcher makes the tracks folder (mode 0700) when it writes its lease (TrackLeases's folder
        // step); the direct write below simulates that holder, so the folder is made the same way first.
        _ = Directory.CreateDirectory(Path.GetDirectoryName(Lease)!, V2HomeFiles.Mode700);
        File.WriteAllText(Lease, new JsonObject
        {
            ["schema"] = TrackLeases.Schema,
            ["track"] = "repo",
            ["run_dir"] = runDir,
            ["run_id"] = Path.GetFileName(runDir),
            ["pid"] = pid,
            ["start_ticks"] = ticks ?? FakeProcRoot.TicksAt(_boot, _holderStart),
            ["boot_id"] = boot,
            ["started_at"] = "2026-12-18T10:01:00.000+00:00",
        }.ToJsonString() + "\n");
    }

    private void WriteRawLease(string text)
    {
        // The same holder-side folder the object helper makes (the production makes it lazily, mode 0700): a raw
        // write simulates a holder's lease file in an EXISTING tracks folder, not the folder's absence.
        _ = Directory.CreateDirectory(Path.GetDirectoryName(Lease)!, V2HomeFiles.Mode700);
        File.WriteAllText(Lease, text);
    }

    private void StartHolderRun() => File.WriteAllText(Path.Combine(_holderRunDir, "status.json"), "{\"phase\":\"running\",\"launcher\":{\"pid\":4242}}");

    private void EndHolderRun() => File.WriteAllText(Path.Combine(_holderRunDir, "status.json"), "{\"phase\":\"done\",\"end\":{\"status\":\"success\"}}");

    private static JsonObject ReadLease(string file) =>
        StatusFile.ParseObject(File.ReadAllBytes(file), out _) ?? throw new InvalidOperationException(file + " does not parse");

    // ---- taking and holding ----

    [Fact]
    public async Task A_launch_takes_its_tracks_lease_with_its_identityAsync()
    {
        TrackLeases.Held? held = await HoldAsync(_holderRunDir);

        Assert.NotNull(held);
        Assert.Equal("repo", held.Track);
        Assert.Equal(_holderRunDir, held.RunDir);
        Assert.Equal(Lease, held.File);
        Assert.Equal(V2HomeFiles.Mode600, File.GetUnixFileMode(Lease));
        JsonObject doc = ReadLease(Lease);
        Assert.Equal(TrackLeases.Schema, (string?)doc["schema"]);
        Assert.Equal("repo", (string?)doc["track"]);
        Assert.Equal(_holderRunDir, (string?)doc["run_dir"]);
        Assert.Equal(Environment.ProcessId, (int?)doc["pid"]);
        Assert.Equal(FakeProcRoot.TicksAt(_boot, _selfStart), (long?)doc["start_ticks"]);
        Assert.Equal(Boot, (string?)doc["boot_id"]);
        Assert.True(File.Exists(TrackLeases.LockPath(_state, "repo")), "the decision lock is left in place for the next decision");
    }

    [Fact]
    public async Task The_tracks_folder_and_file_are_named_after_the_trackAsync()
    {
        _ = await TrackLeases.HoldAsync("repo/name", _holderRunDir, continuesFrom: null, afterRun: null, Env, _proc.Fs, Boot, TimeProvider.System);

        string file = Path.Combine(_state, TrackLeases.FolderName, "repo@name.lease.json");
        Assert.True(File.Exists(file));
        Assert.Equal("repo/name", (string?)ReadLease(file)["track"]);
    }

    [Fact]
    public async Task A_launch_without_a_state_directory_holds_no_leaseAsync()
    {
        TrackLeases.Held? held = await TrackLeases.HoldAsync("repo", _holderRunDir, continuesFrom: null, afterRun: null, _ => null, _proc.Fs, Boot, TimeProvider.System);

        Assert.Null(held);
        Assert.False(Directory.Exists(Path.Combine(_state, TrackLeases.FolderName)));
    }

    [Fact]
    public async Task A_launch_renews_its_own_lease_across_roundsAsync()
    {
        string round2 = Path.Combine(_state, "runs", "repo", "r20261218-100200-task-gate2");
        _ = Directory.CreateDirectory(round2);
        _ = await HoldAsync(_holderRunDir);

        TrackLeases.Held? renewed = await HoldAsync(round2);

        Assert.NotNull(renewed);
        Assert.Equal(round2, renewed.RunDir);
        Assert.Equal(round2, (string?)ReadLease(Lease)["run_dir"]);
        Assert.Equal("r20261218-100200-task-gate2", (string?)ReadLease(Lease)["run_id"]);
    }

    // ---- the busy refusal ----

    [Fact]
    public async Task A_second_launch_refuses_while_the_holder_is_alive_and_unfinishedAsync()
    {
        WriteHolderLease();
        StartHolderRun();

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await HoldAsync(_holderRunDir + "-second"));

        Assert.Contains(_holderRunDir, ex.Message, StringComparison.Ordinal);
        Assert.Contains("in flight", ex.Message, StringComparison.Ordinal);
        Assert.Contains("--after", ex.Message, StringComparison.Ordinal);
        Assert.Contains(Lease, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_refusal_names_the_holders_run_idAsync()
    {
        WriteHolderLease();
        StartHolderRun();

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await HoldAsync(_holderRunDir + "-second"));

        Assert.Contains("r20261218-100100-task", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_live_holder_whose_status_is_unreadable_refusesAsync()
    {
        WriteHolderLease();
        _ = Directory.CreateDirectory(Path.Combine(_state, "elsewhere"));
        _ = File.CreateSymbolicLink(Path.Combine(_holderRunDir, "status.json"), Path.Combine(_state, "elsewhere"));

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await HoldAsync(_holderRunDir + "-second"));

        Assert.Contains("no readable status.json", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_holder_that_cannot_be_judged_refusesAsync()
    {
        WriteHolderLease(boot: null);
        StartHolderRun();

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await HoldAsync(_holderRunDir + "-second"));

        Assert.Contains("cannot be judged", ex.Message, StringComparison.Ordinal);
        Assert.Contains(Lease, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_lease_file_that_cannot_be_read_refusesAsync()
    {
        WriteRawLease("neither json nor a lease");

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await HoldAsync(_holderRunDir + "-second"));

        Assert.Contains(Lease, ex.Message, StringComparison.Ordinal);
        Assert.Contains("cannot be judged", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_lease_that_is_a_symlink_refusesAsync()
    {
        _ = Directory.CreateDirectory(Path.Combine(_state, "tracks"));
        _ = File.CreateSymbolicLink(Lease, Path.Combine(_state, "elsewhere-lease"));

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await HoldAsync(_holderRunDir + "-second"));

        Assert.Contains("cannot be judged", ex.Message, StringComparison.Ordinal);
    }

    // ---- taking over ----

    [Fact]
    public async Task A_dead_holders_lease_is_taken_overAsync()
    {
        WriteHolderLease(pid: 999999);

        TrackLeases.Held? held = await HoldAsync(_holderRunDir + "-second");

        Assert.NotNull(held);
        Assert.Equal(Environment.ProcessId, (int?)ReadLease(Lease)["pid"]);
    }

    [Fact]
    public async Task A_reused_pid_is_taken_overAsync()
    {
        WriteHolderLease(ticks: FakeProcRoot.TicksAt(_boot, _holderStart) + 5_000);

        TrackLeases.Held? held = await HoldAsync(_holderRunDir + "-second");

        Assert.NotNull(held);
        Assert.Equal(Environment.ProcessId, (int?)ReadLease(Lease)["pid"]);
    }

    [Fact]
    public async Task A_holder_of_another_boot_is_taken_overAsync()
    {
        WriteHolderLease(boot: "boot-B");

        TrackLeases.Held? held = await HoldAsync(_holderRunDir + "-second");

        Assert.NotNull(held);
    }

    [Fact]
    public async Task A_live_holder_whose_run_ended_is_taken_overAsync()
    {
        WriteHolderLease();
        EndHolderRun();

        TrackLeases.Held? held = await HoldAsync(_holderRunDir + "-second");

        Assert.NotNull(held);
        Assert.Equal(Environment.ProcessId, (int?)ReadLease(Lease)["pid"]);
    }

    [Fact]
    public async Task Continue_from_the_holders_run_takes_the_lease_overAsync()
    {
        WriteHolderLease();
        StartHolderRun();

        TrackLeases.Held? held = await HoldAsync(_holderRunDir + "-second", continuesFrom: "r20261218-100100-task");

        Assert.NotNull(held);
    }

    [Fact]
    public async Task After_the_holders_run_takes_the_lease_overAsync()
    {
        WriteHolderLease();
        StartHolderRun();

        TrackLeases.Held? held = await HoldAsync(_holderRunDir + "-second", afterRun: "r20261218-100100-task");

        Assert.NotNull(held);
    }

    [Fact]
    public async Task An_unjudgeable_holder_named_by_after_is_taken_overAsync()
    {
        WriteHolderLease(boot: null);

        TrackLeases.Held? held = await HoldAsync(_holderRunDir + "-second", afterRun: "r20261218-100100-task");

        Assert.NotNull(held);
    }

    // ---- losing the lease ----

    [Fact]
    public async Task A_launch_whose_lease_was_stolen_refuses_on_its_next_roundAsync()
    {
        _ = await HoldAsync(_holderRunDir);
        // Another launcher takes the track over (this one provably dead in its eyes, say): the file is theirs now.
        _proc.Add(5000, FakeProcRoot.TicksAt(_boot, _holderStart));
        WriteLeaseObject(5000, FakeProcRoot.TicksAt(_boot, _holderStart), Boot, _holderRunDir);
        StartHolderRun();

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await HoldAsync(_holderRunDir + "-gate2"));

        Assert.Contains("in flight", ex.Message, StringComparison.Ordinal);
    }

    // ---- release ----

    [Fact]
    public async Task Release_removes_the_launchs_own_leaseAsync()
    {
        TrackLeases.Held held = (await HoldAsync(_holderRunDir))!;

        _ = await TrackLeases.ReleaseAsync(held, _proc.Fs, Boot, TimeProvider.System);

        Assert.False(File.Exists(Lease));
    }

    [Fact]
    public async Task Releasing_twice_is_quietAsync()
    {
        TrackLeases.Held held = (await HoldAsync(_holderRunDir))!;
        _ = await TrackLeases.ReleaseAsync(held, _proc.Fs, Boot, TimeProvider.System);

        _ = await TrackLeases.ReleaseAsync(held, _proc.Fs, Boot, TimeProvider.System);

        Assert.False(File.Exists(Lease));
    }

    [Fact]
    public async Task Release_leaves_a_lease_that_is_no_longer_oursAsync()
    {
        TrackLeases.Held held = (await HoldAsync(_holderRunDir))!;
        WriteHolderLease();

        _ = await TrackLeases.ReleaseAsync(held, _proc.Fs, Boot, TimeProvider.System);

        Assert.True(File.Exists(Lease));
        Assert.Equal(HolderPid, (int?)ReadLease(Lease)["pid"]);
    }

    // ---- other tracks ----

    [Fact]
    public async Task Another_tracks_lease_is_never_seenAsync()
    {
        WriteHolderLease();
        StartHolderRun();
        // The repo track is busy: its own launch refuses...
        _ = await Assert.ThrowsAsync<LaunchException>(async () => await HoldAsync(_holderRunDir + "-second"));

        // ...but the other track's launch never sees the repo lease.
        TrackLeases.Held? other = await TrackLeases.HoldAsync("other", _holderRunDir, continuesFrom: null, afterRun: null, Env, _proc.Fs, Boot, TimeProvider.System);

        Assert.NotNull(other);
        Assert.Equal(Environment.ProcessId, (int?)ReadLease(TrackLeases.LeasePath(_state, "other"))["pid"]);
    }
}
