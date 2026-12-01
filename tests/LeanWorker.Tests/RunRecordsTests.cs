using System.Runtime.Versioning;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// Spec T6 (plan P3-06): where a v2 run's record goes (<see cref="RunRecords"/>): <c>&lt;state&gt;/runs/&lt;track@&gt;/</c>
/// with every '/' of the track written as '@' and <c>_</c> for no track; a track part that starts with '.' is refused
/// (a launch with one exits 2 before any side effect); <see cref="RunRecords.Ensure"/> makes the folders 0700 and never
/// writes through a link. (In the launcher-process-state collection: the launch sets LEAN_WORKER_STATE_DIR.)
/// </summary>
[Collection("launcher-process-state")]
[UnsupportedOSPlatform("windows")]
public sealed class RunRecordsTests : IDisposable
{
    private const UnixFileMode Mode700 = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    private readonly TempDirs _dirs = new();

    public void Dispose() => _dirs.Dispose();

    [Theory]
    [InlineData("repo", "repo")]
    [InlineData("repo/oc2", "repo@oc2")]
    [InlineData("my-repo/a.b_c", "my-repo@a.b_c")]
    [InlineData(null, "_")]
    public void A_track_s_folder_writes_each_slash_as_at_and_no_track_as_underscore(string? track, string folder)
    {
        Assert.Equal(folder, RunRecords.TrackFolder(track));
        Assert.Equal(Path.Combine("/s", "runs", folder), RunRecords.TrackRuns("/s", track));
    }

    [Theory]
    [InlineData("repo")]
    [InlineData("repo/oc2")]
    [InlineData("a.b/c-d_e")]
    [InlineData(null)]
    public void TryTrackOf_gives_back_the_track_of_its_folder(string? track)
    {
        Assert.True(RunRecords.TryTrackOf(RunRecords.TrackFolder(track), out string? back));
        Assert.Equal(track, back);
    }

    [Theory]
    [InlineData("")]
    [InlineData(".hidden")]
    [InlineData("repo@.x")]
    [InlineData("..")]
    [InlineData("repo@..")]
    [InlineData("a@b@c")]
    [InlineData("repo@")]
    [InlineData("@x")]
    [InlineData("has space")]
    [InlineData("semi;colon")]
    public void TryTrackOf_refuses_a_name_no_track_gives(string folder)
    {
        Assert.False(RunRecords.TryTrackOf(folder, out string? track));
        Assert.Null(track);
    }

    [Theory]
    [InlineData(".hidden")]
    [InlineData("repo/.x")]
    [InlineData(".repo/x")]
    [InlineData("..")]
    [InlineData("repo/..")]
    [InlineData("./x")]
    public void A_track_part_that_starts_with_a_dot_is_refused(string track)
    {
        Assert.Contains("starts with '.'", RunRecords.TrackProblem(track), StringComparison.Ordinal);
        LaunchException ex = Assert.Throws<LaunchException>(() => RunRecords.TrackFolder(track));
        Assert.IsNotType<LaunchRefusedException>(ex);
    }

    [Theory]
    [InlineData("a@b")]
    [InlineData("a/b/c")]
    [InlineData("")]
    [InlineData("has space")]
    public void A_name_that_is_no_track_is_refused(string track)
    {
        Assert.NotNull(RunRecords.TrackProblem(track));
        _ = Assert.Throws<LaunchException>(() => RunRecords.TrackFolder(track));
    }

    [Fact]
    public void TrackRuns_of_an_environment_takes_the_state_directory_and_none_is_exit_2()
    {
        Assert.Equal("/s/runs/repo@x", RunRecords.TrackRuns(StatusIndexRig.Env((StateDirScope.Variable, "/s")), "repo/x"));
        Assert.Equal("/x/lean-worker/runs/_", RunRecords.TrackRuns(StatusIndexRig.Env(("XDG_STATE_HOME", "/x")), track: null));
        LaunchException ex = Assert.Throws<LaunchException>(() => RunRecords.TrackRuns(StatusIndexRig.Env(), "repo"));
        Assert.Contains("state directory", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Ensure_makes_the_runs_and_track_folders_with_mode_0700()
    {
        string state = _dirs.Create("lw-records");
        string track = Path.Combine(state, "runs", "repo@x");

        RunRecords.Ensure(track);
        RunRecords.Ensure(track);

        Assert.Equal(Mode700, File.GetUnixFileMode(Path.Combine(state, "runs")));
        Assert.Equal(Mode700, File.GetUnixFileMode(track));
    }

    [Fact]
    public void Ensure_refuses_a_runs_folder_that_is_a_link_and_makes_nothing_in_its_target()
    {
        string state = _dirs.Create("lw-records");
        string elsewhere = _dirs.Create("lw-records-else");
        _ = Directory.CreateSymbolicLink(Path.Combine(state, "runs"), elsewhere);

        LaunchException ex = Assert.Throws<LaunchException>(() => RunRecords.Ensure(Path.Combine(state, "runs", "repo@x")));

        Assert.Contains("is a symbolic link", ex.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFileSystemEntries(elsewhere));
    }

    [Fact]
    public void Ensure_refuses_a_track_folder_that_is_a_link_and_makes_nothing_in_its_target()
    {
        string state = _dirs.Create("lw-records");
        string elsewhere = _dirs.Create("lw-records-else");
        _ = Directory.CreateDirectory(Path.Combine(state, "runs"));
        string track = Path.Combine(state, "runs", "repo@x");
        _ = Directory.CreateSymbolicLink(track, elsewhere);

        LaunchException ex = Assert.Throws<LaunchException>(() => RunRecords.Ensure(track));

        Assert.Contains(track, ex.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFileSystemEntries(elsewhere));
    }

    /// <summary>
    /// A v2 launch whose owner track has a part starting with '.' is refused with a <see cref="LaunchException"/>
    /// (exit 2, not a server refusal) before any side effect: no session, no client, no ledger line, no record or index
    /// entry in the state directory, no worktree.
    /// </summary>
    [Fact]
    public async Task A_v2_launch_with_a_dot_track_part_is_exit_2_before_any_side_effectAsync()
    {
        (string repo, string root) = await RunHardeningOpencode2Tests.NewRepoAsync(_dirs);
        (string config, string state, string home) = RunHardeningOpencode2Tests.Opencode2Files(_dirs, RunHardeningOpencode2Tests.RuntimeJson());
        Opencode2WorkerSessionTests.WriteValidGlobalConfig(home);
        string worktrees = Path.Combine(Path.GetDirectoryName(repo)!, ".worktrees", Path.GetFileName(repo));
        _dirs.Track(worktrees);
        string stubRan = Path.Combine(_dirs.Create("lw-records-mark"), "stub-ran");
        using FakeV2Server server = new() { Pid = Environment.ProcessId };

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await RunHardeningOpencode2Tests.LaunchAsync(root,
            "touch '" + stubRan + "'\n" + RunHardeningOpencode2Tests.OpencodeSuccess, (config, state), o =>
            {
                o.Name = "job";
                o.Worktree = "oc2-wt";
                o.WorktreeBase = "HEAD";
                o.Opencode = "v2";
                o.OwnerTrack = "repo/.hidden";
                V2Fixture.Launch(o, server, home);
            }));

        Assert.IsNotType<LaunchRefusedException>(ex);
        Assert.Contains("starts with '.'", ex.Message, StringComparison.Ordinal);
        Assert.Empty(server.Creates);
        Assert.False(File.Exists(stubRan), "the worker ran");
        Assert.False(File.Exists(Path.Combine(root, "runs.jsonl")), "a ledger line was written");
        Assert.Equal(["project.md", "task.md"], Directory.GetFileSystemEntries(root).Select(e => Path.GetFileName(e)).Order(StringComparer.Ordinal), StringComparer.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(state, "runs")), "the state directory got a runs folder");
        Assert.False(Directory.Exists(worktrees), "a worktree was made");
    }
}
