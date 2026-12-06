using System.Diagnostics;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// U5 of `lw run`: the preconditions in their order, each a refusal (exit 2) naming its path and saying to install or
/// enable sessionctl — the store root and its four folders as real directories (never links, never created), the
/// config by the config-layer rules, the edge hook a regular executable whose real path and every link on the way are
/// outside the caller's repository, worktree and run dir, the collision probe, the stamp.
/// </summary>
public sealed partial class RunCommandTests
{
    private static async Task GitInitAsync(string dir)
    {
        using Process git = Process.Start(new ProcessStartInfo("git")
        {
            ArgumentList = { "init", "-q", dir },
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        await git.WaitForExitAsync(TestContext.Current.CancellationToken);
        Assert.Equal(0, git.ExitCode);
    }

    private static async Task<SessionVerbRig.Outcome> RefusedOnceAsync(SessionVerbRig rig, FakeSystemd? systemd = null)
    {
        SessionVerbRig.Outcome o = await rig.RunAsync(Cmd("true"), systemd ?? new FakeSystemd());
        Assert.Equal(2, o.Code);
        return o;
    }

    [Fact]
    public async Task U5_a_missing_store_root_is_refused_naming_the_path_and_nothing_is_createdAsync()
    {
        using SessionVerbRig bare = new(store: false);
        string[] before = bare.Tree();

        SessionVerbRig.Outcome o = await RefusedOnceAsync(bare);

        Assert.Contains(bare.Root + " is missing", o.Refusal, StringComparison.Ordinal);
        Assert.Contains("install or enable sessionctl", o.Refusal, StringComparison.Ordinal);
        Assert.Equal(before, bare.Tree());
    }

    [Fact]
    public async Task U5_a_store_root_that_is_a_link_is_refused_even_over_a_real_storeAsync()
    {
        using SessionVerbRig rig = new();
        string real = Path.Combine(rig.Base, "real-store");
        Directory.Move(rig.Root, real);
        Fs.DirLink(rig.Root, real);

        SessionVerbRig.Outcome o = await RefusedOnceAsync(rig);

        Assert.Contains(rig.Root + " is a link", o.Refusal, StringComparison.Ordinal);
        Assert.Contains("install or enable sessionctl", o.Refusal, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("launches", false)]
    [InlineData("waits", false)]
    [InlineData("outbox", false)]
    [InlineData("bin", false)]
    [InlineData("launches", true)]
    [InlineData("waits", true)]
    [InlineData("outbox", true)]
    [InlineData("bin", true)]
    public async Task U5_each_store_folder_must_exist_as_a_real_directory_never_a_linkAsync(string folder, bool asLink)
    {
        using SessionVerbRig rig = new();
        FakeSystemd systemd = new();
        if (asLink)
        {
            rig.LinkFolder(folder);
        }
        else
        {
            Directory.Delete(Path.Combine(rig.Root, folder), recursive: true);
        }

        SessionVerbRig.Outcome o = await RefusedOnceAsync(rig, systemd);

        string path = Path.Combine(rig.Root, folder);
        Assert.Contains(path + (asLink ? " is a link" : " is missing"), o.Refusal, StringComparison.Ordinal);
        Assert.Contains("install or enable sessionctl", o.Refusal, StringComparison.Ordinal);
        Assert.Empty(systemd.Calls);
        Assert.Equal(asLink, new DirectoryInfo(path).LinkTarget is not null);
        Assert.Equal(asLink, Directory.Exists(path));
    }

    [Fact]
    public async Task U5_the_order_is_track_then_store_then_config_then_edge_then_collision_then_stampAsync()
    {
        // No owner track outranks a missing store.
        using (SessionVerbRig noTrack = new(track: null, store: false))
        {
            SessionVerbRig.Outcome o = await RefusedOnceAsync(noTrack);
            Assert.Contains(OwnerKeys.NoTrackRefusal, o.Refusal, StringComparison.Ordinal);
        }

        // A missing store folder outranks a config that is a link.
        using (SessionVerbRig rig = new())
        {
            Directory.Delete(Path.Combine(rig.Root, "outbox"));
            Fs.Write(Path.Combine(rig.Base, "c.json"), "{}");
            Fs.FileLink(rig.Config, Path.Combine(rig.Base, "c.json"));
            SessionVerbRig.Outcome o = await RefusedOnceAsync(rig);
            Assert.Contains("outbox", o.Refusal, StringComparison.Ordinal);
            Assert.DoesNotContain("config.json", o.Refusal, StringComparison.Ordinal);
        }

        // A config that is a link outranks a missing edge hook.
        using (SessionVerbRig rig = new())
        {
            File.Delete(rig.Edge);
            Fs.Write(Path.Combine(rig.Base, "c.json"), "{}");
            Fs.FileLink(rig.Config, Path.Combine(rig.Base, "c.json"));
            SessionVerbRig.Outcome o = await RefusedOnceAsync(rig);
            Assert.Contains("config.json is a link", o.Refusal, StringComparison.Ordinal);
        }

        // A missing edge hook outranks a collision (the probe never runs).
        using (SessionVerbRig rig = new())
        {
            File.Delete(rig.Edge);
            FakeSystemd systemd = new();
            systemd.Loaded.Add(Unit);
            SessionVerbRig.Outcome o = await RefusedOnceAsync(rig, systemd);
            Assert.Contains("lw-edge is missing or is not a regular executable file", o.Refusal, StringComparison.Ordinal);
            Assert.Equal(0, systemd.Probes);
        }

        // A collision outranks the stamp: a loaded unit and a taken stamp name the collision first.
        using (SessionVerbRig rig = new())
        {
            Fs.Write(rig.Stamp(Unit), "ORIGINAL");
            FakeSystemd systemd = new();
            systemd.Loaded.Add(Unit);
            SessionVerbRig.Outcome o = await RefusedOnceAsync(rig, systemd);
            Assert.Contains("already loaded", o.Refusal, StringComparison.Ordinal);
            Assert.Equal("ORIGINAL", Fs.Read(rig.Stamp(Unit)));
        }
    }

    // ---------- the edge hook ----------

    [Theory]
    [InlineData("missing")]
    [InlineData("not-executable")]
    [InlineData("directory")]
    public async Task U5_the_edge_hook_must_be_a_regular_executable_fileAsync(string kind)
    {
        using SessionVerbRig rig = new();
        if (kind is "not-executable")
        {
            Fs.SetExecutable(rig.Edge, executable: false);
        }
        else
        {
            File.Delete(rig.Edge);
            if (kind is "directory")
            {
                Fs.MakeDir(rig.Edge);
            }
        }

        FakeSystemd systemd = new();
        SessionVerbRig.Outcome o = await RefusedOnceAsync(rig, systemd);

        Assert.Contains("is missing or is not a regular executable file; install or enable sessionctl", o.Refusal, StringComparison.Ordinal);
        Assert.Empty(systemd.Calls);
        Assert.Equal(0, systemd.Probes);
    }

    [Fact]
    public async Task U5_the_edge_hook_that_is_itself_a_link_is_refusedAsync()
    {
        using SessionVerbRig rig = new();
        string real = Path.Combine(rig.Base, "real-edge");
        File.Move(rig.Edge, real);
        Fs.FileLink(rig.Edge, real);

        SessionVerbRig.Outcome o = await RefusedOnceAsync(rig);

        Assert.Contains(rig.Edge + " is a link", o.Refusal, StringComparison.Ordinal);
    }

    [Fact]
    public async Task U5_an_edge_hook_inside_the_callers_worktree_is_refusedAsync()
    {
        using SessionVerbRig rig = new(stateName: "work/st");
        FakeSystemd systemd = new();

        SessionVerbRig.Outcome o = await RefusedOnceAsync(rig, systemd);

        Assert.Contains("lies in", o.Refusal, StringComparison.Ordinal);
        Assert.Contains("outside the caller's repository, worktree and run dir", o.Refusal, StringComparison.Ordinal);
        Assert.Empty(systemd.Calls);
        Assert.Empty(Directory.GetFileSystemEntries(rig.Launches));
    }

    [Fact]
    public async Task U5_an_edge_hook_inside_the_callers_run_dir_is_refusedAsync()
    {
        using SessionVerbRig rig = new(stateName: "cwd/.lean-worker/runs/run1/st");
        rig.HostVariables["LEAN_WORKER_RUN_ID"] = "run1";

        SessionVerbRig.Outcome o = await RefusedOnceAsync(rig);

        Assert.Contains("lies in", o.Refusal, StringComparison.Ordinal);
        Assert.Contains("run1", o.Refusal, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFileSystemEntries(rig.Launches));
    }

    [Fact]
    public async Task U5_an_edge_hook_inside_the_callers_repository_is_refusedAsync()
    {
        using SessionVerbRig rig = new(stateName: "cwd/st");
        await GitInitAsync(rig.Cwd);

        SessionVerbRig.Outcome o = await RefusedOnceAsync(rig);

        Assert.Contains("lies in", o.Refusal, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFileSystemEntries(rig.Launches));
    }

    [Fact]
    public async Task U5_a_link_on_the_way_to_the_edge_hook_that_sits_in_the_worktree_is_refused_though_the_real_path_is_outsideAsync()
    {
        using SessionVerbRig rig = new();
        string via = Path.Combine(rig.Worktree, "lnk");
        Fs.DirLink(via, rig.State);
        rig.HostVariables[StateDirScope.Variable] = via;

        SessionVerbRig.Outcome o = await RefusedOnceAsync(rig);

        Assert.Contains("lies in", o.Refusal, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFileSystemEntries(rig.Launches));
    }

    [Fact]
    public async Task U5_the_edge_hook_that_passes_is_named_by_its_real_pathAsync()
    {
        using SessionVerbRig rig = new();
        string via = Path.Combine(rig.Base, "elsewhere-link");
        Fs.DirLink(via, rig.State);
        rig.HostVariables[StateDirScope.Variable] = via;
        FakeSystemd systemd = new();
        FakeSystemd.RequireLaunchProgram();

        SessionVerbRig.Outcome o = await rig.RunAsync(Cmd("true"), systemd);

        Assert.Equal(0, o.Code);
        string[] argv = Assert.Single(systemd.Calls).Argv;
        Assert.Equal($"ExecStopPost={ResolvedPath.Of(rig.Edge)} {Unit}", argv[6]);
        Assert.DoesNotContain("elsewhere-link", argv[6], StringComparison.Ordinal);
    }

    [Fact]
    public async Task U5_an_edge_path_systemd_could_not_parse_as_one_command_is_refusedAsync()
    {
        using SessionVerbRig rig = new(stateName: "a b");

        SessionVerbRig.Outcome o = await RefusedOnceAsync(rig);

        Assert.Contains("cannot be named in ExecStopPost", o.Refusal, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFileSystemEntries(rig.Launches));
    }
}
