using System.Runtime.Versioning;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// Spec row Z22 (epic #326, slice 6): gh resolves as the wake resolves msg-relay — <see cref="WakeRelayPath.FindCommand"/>:
/// absolute PATH entries only, the real path (every symlink resolved) and every link on the way outside the repository, a
/// regular file with an execute bit. A candidate inside the repository, a relative entry, a missing binary, a non-executable
/// file each refuse (null). <see cref="WakeRelayPath.Find"/> (msg-relay) goes through the same function and stays byte-identical.
/// </summary>
[UnsupportedOSPlatform("windows")]
public sealed class GithubForgeResolutionTests : IDisposable
{
    private const UnixFileMode Executable = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    private readonly TempDirs _dirs = new();

    public void Dispose() => _dirs.Dispose();

    private string Folder(string prefix, string command = GithubForge.Command, UnixFileMode mode = Executable)
    {
        string dir = _dirs.Create(prefix);
        string file = Path.Combine(dir, command);
        File.WriteAllText(file, "#!/bin/sh\nexit 0\n");
        File.SetUnixFileMode(file, mode);
        return dir;
    }

    private static string Real(string path) => ResolvedPath.Of(path);

    private static string PathOf(params string[] entries) => string.Join(Path.PathSeparator, entries);

    private static string? Gh(string? path, params string[] excluded) => WakeRelayPath.FindCommand(path, GithubForge.Command, excluded);

    [Fact]
    public void The_command_the_adapter_resolves_is_gh() => Assert.Equal("gh", GithubForge.Command);

    [Fact]
    public void The_first_absolute_entry_with_an_executable_gh_gives_its_real_path()
    {
        string first = Folder("lw-gh-first");
        string second = Folder("lw-gh-second");
        string empty = _dirs.Create("lw-gh-empty");

        string? found = Gh(PathOf(empty, first, second));

        Assert.Equal(Real(Path.Combine(first, "gh")), found);
        Assert.True(Path.IsPathFullyQualified(found!), found);
    }

    [Fact]
    public void A_relative_PATH_entry_is_ignored_even_when_it_holds_gh()
    {
        string dir = Folder("lw-gh-relative");
        string relative = Path.GetRelativePath(Directory.GetCurrentDirectory(), dir);
        string good = Folder("lw-gh-good");

        Assert.False(Path.IsPathFullyQualified(relative), relative);
        Assert.Null(Gh(PathOf(relative, ".", "bin")));
        Assert.Equal(Real(Path.Combine(good, "gh")), Gh(PathOf(relative, ".", good)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void No_PATH_gives_no_gh(string? path) => Assert.Null(Gh(path));

    [Fact]
    public void A_PATH_with_no_gh_in_any_entry_gives_no_gh_and_never_throws()
    {
        string empty = _dirs.Create("lw-gh-none");

        Assert.Null(Gh(PathOf(empty, Path.Combine(empty, "does-not-exist"))));
    }

    [Fact]
    public void A_candidate_inside_the_repository_is_refused_and_the_next_good_one_is_taken()
    {
        string repo = _dirs.Create("lw-gh-repo");
        string inRepo = Path.Combine(repo, "tools", "bin");
        _ = Directory.CreateDirectory(inRepo);
        File.WriteAllText(Path.Combine(inRepo, "gh"), "#!/bin/sh\nexit 0\n");
        File.SetUnixFileMode(Path.Combine(inRepo, "gh"), Executable);
        string good = Folder("lw-gh-good");

        Assert.Null(Gh(PathOf(inRepo), repo));
        Assert.Equal(Real(Path.Combine(good, "gh")), Gh(PathOf(inRepo, good), repo));
        // The same entry with no exclusion is simply a gh: it is the exclusion that refuses it.
        Assert.Equal(Real(Path.Combine(inRepo, "gh")), Gh(PathOf(inRepo)));
    }

    [Fact]
    public void A_gh_outside_whose_link_points_into_the_repository_is_refused_by_its_real_path()
    {
        string repo = Folder("lw-gh-repo");
        string outside = _dirs.Create("lw-gh-outside");
        _ = File.CreateSymbolicLink(Path.Combine(outside, "gh"), Path.Combine(repo, "gh"));

        Assert.Null(Gh(PathOf(outside), repo));
    }

    [Fact]
    public void A_PATH_entry_that_is_a_symlink_into_the_repository_is_refused()
    {
        string repo = Folder("lw-gh-repo");
        string holder = _dirs.Create("lw-gh-holder");
        string entry = Path.Combine(holder, "bin");
        _ = Directory.CreateSymbolicLink(entry, repo);
        string good = Folder("lw-gh-good");

        Assert.Null(Gh(PathOf(entry), repo));
        Assert.Equal(Real(Path.Combine(good, "gh")), Gh(PathOf(entry, good), repo));
    }

    [Fact]
    public void A_chain_of_links_whose_middle_hop_is_in_the_repository_is_refused_even_when_it_ends_outside()
    {
        string repo = _dirs.Create("lw-gh-repo");
        string real = Folder("lw-gh-real");
        // repo/hop -> outside real gh; outside/gh -> repo/hop: the real path is outside, a link on the way is inside.
        _ = File.CreateSymbolicLink(Path.Combine(repo, "hop"), Path.Combine(real, "gh"));
        string outside = _dirs.Create("lw-gh-outside");
        _ = File.CreateSymbolicLink(Path.Combine(outside, "gh"), Path.Combine(repo, "hop"));

        Assert.Null(Gh(PathOf(outside), repo));
    }

    [Fact]
    public void A_gh_that_is_a_link_to_an_outside_binary_gives_the_real_path_not_the_link()
    {
        string real = Folder("lw-gh-real");
        string linkDir = _dirs.Create("lw-gh-link");
        _ = File.CreateSymbolicLink(Path.Combine(linkDir, "gh"), Path.Combine(real, "gh"));
        string repo = _dirs.Create("lw-gh-repo");

        string? found = Gh(PathOf(linkDir), repo);

        Assert.Equal(Real(Path.Combine(real, "gh")), found);
        Assert.NotEqual(Path.Combine(linkDir, "gh"), found, StringComparer.Ordinal);
    }

    [Fact]
    public void A_gh_without_an_execute_bit_is_refused_and_a_directory_called_gh_is_refused()
    {
        string plain = Folder("lw-gh-plain", mode: UnixFileMode.UserRead | UnixFileMode.UserWrite);
        string dirNamed = _dirs.Create("lw-gh-dir");
        _ = Directory.CreateDirectory(Path.Combine(dirNamed, "gh"));
        string good = Folder("lw-gh-good");

        Assert.Null(Gh(PathOf(plain, dirNamed)));
        Assert.Equal(Real(Path.Combine(good, "gh")), Gh(PathOf(plain, dirNamed, good)));
    }

    [Fact]
    public void A_dangling_link_called_gh_is_refused_and_the_search_goes_on()
    {
        string dangling = _dirs.Create("lw-gh-dangling");
        _ = File.CreateSymbolicLink(Path.Combine(dangling, "gh"), Path.Combine(dangling, "nowhere"));
        string good = Folder("lw-gh-good");

        Assert.Null(Gh(PathOf(dangling)));
        Assert.Equal(Real(Path.Combine(good, "gh")), Gh(PathOf(dangling, good)));
    }

    // ---- msg-relay's behaviour through the same function stays byte-identical

    [Fact]
    public void Find_is_FindCommand_of_msg_relay_over_every_scenario_above()
    {
        string relayOnly = Folder("lw-gh-relay", WakeSender.RelayCommand);
        string ghOnly = Folder("lw-gh-ghonly");
        string repo = _dirs.Create("lw-gh-repo");
        string inRepo = Path.Combine(repo, "bin");
        _ = Directory.CreateDirectory(inRepo);
        File.WriteAllText(Path.Combine(inRepo, WakeSender.RelayCommand), "#!/bin/sh\n");
        File.SetUnixFileMode(Path.Combine(inRepo, WakeSender.RelayCommand), Executable);
        string noExec = Folder("lw-gh-noexec", WakeSender.RelayCommand, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        string relative = Path.GetRelativePath(Directory.GetCurrentDirectory(), relayOnly);

        foreach (string? path in new[] { null, string.Empty, PathOf(relayOnly), PathOf(ghOnly), PathOf(inRepo, relayOnly), PathOf(inRepo), PathOf(noExec, relayOnly), PathOf(relative) })
        {
            foreach (string[] excluded in (string[][])[[], [repo], [repo, string.Empty, "relative/root"]])
            {
                Assert.Equal(WakeRelayPath.FindCommand(path, WakeSender.RelayCommand, excluded), WakeRelayPath.Find(path, excluded));
            }
        }

        Assert.Equal(Real(Path.Combine(relayOnly, WakeSender.RelayCommand)), WakeRelayPath.Find(PathOf(relayOnly), []));
        Assert.Null(WakeRelayPath.Find(PathOf(ghOnly), []));
        Assert.Null(WakeRelayPath.Find(PathOf(inRepo), [repo]));
    }

    [Fact]
    public void The_two_commands_do_not_find_each_other()
    {
        string relayOnly = Folder("lw-gh-relay", WakeSender.RelayCommand);

        Assert.Null(Gh(PathOf(relayOnly)));
        Assert.NotNull(WakeRelayPath.Find(PathOf(relayOnly), []));
    }

    [Fact]
    public void A_null_exclusion_list_is_an_argument_error_as_it_was_for_Find()
    {
        _ = Assert.Throws<ArgumentNullException>(() => WakeRelayPath.FindCommand("/usr/bin", GithubForge.Command, null!));
        _ = Assert.Throws<ArgumentNullException>(() => WakeRelayPath.Find("/usr/bin", null!));
    }
}
