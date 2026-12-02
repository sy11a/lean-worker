using System.Runtime.Versioning;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// Review P3-09 M4 (spec K3): where the wake's msg-relay is when runtime.json names no <c>wake.relay</c>
/// (<see cref="WakeRelayPath.Find"/>), with temp folders as PATH entries. Only absolute entries count; a hit whose spelled
/// path, real path or any link on the way lies in an excluded folder (the run's repository, worktree, run dir) is
/// refused, as is one that is not a regular file with an execute bit; the first good hit's real path is returned, and
/// none found is null.
/// </summary>
[UnsupportedOSPlatform("windows")]
public sealed class WakeRelayPathTests : IDisposable
{
    private const UnixFileMode Executable = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    private readonly TempDirs _dirs = new();

    public void Dispose() => _dirs.Dispose();

    /// <summary>
    /// A new folder holding an executable <c>msg-relay</c>; returns the folder.
    /// </summary>
    private string RelayFolder(string prefix, UnixFileMode mode = Executable)
    {
        string dir = _dirs.Create(prefix);
        string relay = Path.Combine(dir, WakeSender.RelayCommand);
        File.WriteAllText(relay, "#!/bin/sh\nexit 0\n");
        File.SetUnixFileMode(relay, mode);
        return dir;
    }

    private static string Real(string path) => ResolvedPath.Of(path);

    private static string PathOf(params string[] entries) => string.Join(Path.PathSeparator, entries);

    [Fact]
    public void M4_the_first_absolute_entry_with_an_executable_msg_relay_gives_its_real_path()
    {
        string first = RelayFolder("lw-relay-first");
        string second = RelayFolder("lw-relay-second");
        string empty = _dirs.Create("lw-relay-empty");

        string? found = WakeRelayPath.Find(PathOf(empty, first, second), []);

        Assert.Equal(Real(Path.Combine(first, WakeSender.RelayCommand)), found);
        Assert.True(Path.IsPathFullyQualified(found!), found);
    }

    [Fact]
    public void M4_a_relative_PATH_entry_is_ignored_even_when_it_holds_msg_relay()
    {
        string dir = RelayFolder("lw-relay-relative");
        string relative = Path.GetRelativePath(Directory.GetCurrentDirectory(), dir);
        string good = RelayFolder("lw-relay-good");

        Assert.False(Path.IsPathFullyQualified(relative), relative);
        Assert.Null(WakeRelayPath.Find(PathOf(relative, "."), []));
        Assert.Equal(Real(Path.Combine(good, WakeSender.RelayCommand)), WakeRelayPath.Find(PathOf(relative, ".", good), []));
    }

    [Fact]
    public void M4_a_hit_inside_an_excluded_folder_is_refused_and_the_next_good_one_is_taken()
    {
        string repo = _dirs.Create("lw-relay-repo");
        string inRepo = Path.Combine(repo, "tools", "bin");
        _ = Directory.CreateDirectory(inRepo);
        File.WriteAllText(Path.Combine(inRepo, WakeSender.RelayCommand), "#!/bin/sh\nexit 0\n");
        File.SetUnixFileMode(Path.Combine(inRepo, WakeSender.RelayCommand), Executable);
        string worktree = RelayFolder("lw-relay-worktree");
        string runDir = RelayFolder("lw-relay-rundir");
        string good = RelayFolder("lw-relay-good");

        Assert.Null(WakeRelayPath.Find(PathOf(inRepo, worktree, runDir), [repo, worktree, runDir]));
        Assert.Equal(Real(Path.Combine(good, WakeSender.RelayCommand)), WakeRelayPath.Find(PathOf(inRepo, worktree, runDir, good), [repo, worktree, runDir]));
    }

    [Fact]
    public void M4_a_PATH_entry_that_is_a_symlink_into_an_excluded_folder_is_refused()
    {
        string repo = RelayFolder("lw-relay-repo");
        string outside = _dirs.Create("lw-relay-links");
        string link = Path.Combine(outside, "bin");
        _ = Directory.CreateSymbolicLink(link, repo);

        Assert.NotNull(WakeRelayPath.Find(link, []));
        Assert.Null(WakeRelayPath.Find(link, [repo]));
    }

    [Fact]
    public void M4_a_msg_relay_that_is_a_symlink_to_a_file_in_an_excluded_folder_is_refused()
    {
        string repo = RelayFolder("lw-relay-repo");
        string outside = _dirs.Create("lw-relay-links");
        _ = File.CreateSymbolicLink(Path.Combine(outside, WakeSender.RelayCommand), Path.Combine(repo, WakeSender.RelayCommand));

        Assert.Equal(Real(Path.Combine(repo, WakeSender.RelayCommand)), WakeRelayPath.Find(outside, []));
        Assert.Null(WakeRelayPath.Find(outside, [repo]));
    }

    [Fact]
    public void M4_a_link_on_the_way_through_an_excluded_folder_is_refused_even_when_the_file_lies_outside()
    {
        // PATH entry A/msg-relay -> <repo>/hop -> B/msg-relay: the real file is outside, a link on the way is not.
        string target = RelayFolder("lw-relay-target");
        string repo = _dirs.Create("lw-relay-repo");
        string hop = Path.Combine(repo, "hop");
        _ = File.CreateSymbolicLink(hop, Path.Combine(target, WakeSender.RelayCommand));
        string entry = _dirs.Create("lw-relay-entry");
        _ = File.CreateSymbolicLink(Path.Combine(entry, WakeSender.RelayCommand), hop);

        Assert.Equal(Real(Path.Combine(target, WakeSender.RelayCommand)), WakeRelayPath.Find(entry, []));
        Assert.Null(WakeRelayPath.Find(entry, [repo]));
    }

    [Fact]
    public void M4_an_excluded_folder_spelled_through_a_symlink_still_excludes_its_real_path()
    {
        string repo = RelayFolder("lw-relay-repo");
        string outside = _dirs.Create("lw-relay-links");
        string spelled = Path.Combine(outside, "repo-link");
        _ = Directory.CreateSymbolicLink(spelled, repo);

        Assert.Null(WakeRelayPath.Find(repo, [spelled]));
    }

    [Fact]
    public void M4_a_msg_relay_without_an_execute_bit_or_that_is_not_a_regular_file_is_refused()
    {
        string plain = RelayFolder("lw-relay-plain", UnixFileMode.UserRead | UnixFileMode.UserWrite);
        string folder = _dirs.Create("lw-relay-folder");
        _ = Directory.CreateDirectory(Path.Combine(folder, WakeSender.RelayCommand));
        string dangling = _dirs.Create("lw-relay-dangling");
        _ = File.CreateSymbolicLink(Path.Combine(dangling, WakeSender.RelayCommand), Path.Combine(dangling, "absent"));
        string good = RelayFolder("lw-relay-good");

        Assert.Null(WakeRelayPath.Find(PathOf(plain, folder, dangling), []));
        Assert.Equal(Real(Path.Combine(good, WakeSender.RelayCommand)), WakeRelayPath.Find(PathOf(plain, folder, dangling, good), []));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(":::")]
    public void M4_no_PATH_or_no_entry_with_msg_relay_finds_none(string? path)
    {
        string empty = _dirs.Create("lw-relay-empty");

        Assert.Null(WakeRelayPath.Find(path, []));
        Assert.Null(WakeRelayPath.Find(path is null ? empty : path + empty, []));
    }
}
