using System.Runtime.Versioning;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// #243, #358: <see cref="GitPlaces.Classify"/> as a table over git's answer and the <c>.git</c> entries along the path
/// (inside: git exited 0 and named a root; outside: no <c>.git</c> entry on the path, or exit 128 with "not a git
/// repository (or any" and none in the workspace itself; unknown: everything else), and <see cref="GitPlaces.Entries"/>
/// and <see cref="GitPlaces.Appeared"/> over real folders.
/// </summary>
[UnsupportedOSPlatform("windows")]
public sealed class GitPlacesTests : IDisposable
{
    private const string Workspace = "/w/ws";
    private const string NoRepository = "fatal: not a git repository (or any of the parent directories): .git\n";
    private const string NoRepositoryToMount = "fatal: not a git repository (or any parent up to mount point /w)\nStopping at filesystem boundary (GIT_DISCOVERY_ACROSS_FILESYSTEM not set).\n";
    private const string Dubious = "fatal: detected dubious ownership in repository at '/w/ws'\nTo add an exception for this directory, call:\n";
    private const string BadConfig = "fatal: bad config line 1 in file .git/config\n";
    private const string BrokenGitdir = "fatal: not a git repository: /nowhere/.git/worktrees/x\n";

    private readonly TempDirs _dirs = new();

    public void Dispose() => _dirs.Dispose();

    /// <summary>
    /// One row: git's exit code (null: no result, git not started or timed out), its stdout and stderr, the entries
    /// ("null": the path could not be listed; else a comma-separated list, empty for none), the workspace and the place.
    /// </summary>
    [Theory]
    // Inside: git exited 0 and named a root, whatever the entries say.
    [InlineData(0, "/w/ws\n", "", "/w/ws/.git", Workspace, "Inside")]
    [InlineData(0, "/w\n", "", "/w/.git", Workspace, "Inside")]
    [InlineData(0, "/w/ws\n", "", "null", Workspace, "Inside")]
    [InlineData(0, "/w/ws\n", "", "", Workspace, "Inside")]
    // Outside: no .git entry anywhere on the path, whatever git said.
    [InlineData(128, "", NoRepository, "", Workspace, "Outside")]
    [InlineData(null, "", "", "", Workspace, "Outside")]
    [InlineData(128, "", Dubious, "", Workspace, "Outside")]
    [InlineData(0, "", "", "", Workspace, "Outside")]
    // Outside: exit 128 with "not a git repository (or any" and no .git entry in the workspace itself (one above that
    // git did not take).
    [InlineData(128, "", NoRepository, "/w/.git", Workspace, "Outside")]
    [InlineData(128, "", NoRepositoryToMount, "/w/.git", Workspace, "Outside")]
    [InlineData(128, "", NoRepository, "/.git,/w/.git", Workspace, "Outside")]
    // Unknown: git not started, or a timeout (no result), with a .git entry on the path.
    [InlineData(null, "", "", "/w/ws/.git", Workspace, "Unknown")]
    [InlineData(null, "", "", "/w/.git", Workspace, "Unknown")]
    // Unknown: a dubious-ownership refusal, a corrupt config, a broken gitdir: file.
    [InlineData(128, "", Dubious, "/w/ws/.git", Workspace, "Unknown")]
    [InlineData(128, "", BadConfig, "/w/ws/.git", Workspace, "Unknown")]
    [InlineData(128, "", BadConfig, "/w/.git", Workspace, "Unknown")]
    [InlineData(128, "", BrokenGitdir, "/w/ws/.git", Workspace, "Unknown")]
    [InlineData(128, "", BrokenGitdir, "/w/.git", Workspace, "Unknown")]
    // Unknown: a folder of the path that cannot be listed, even when git said "no repository".
    [InlineData(128, "", NoRepository, "null", Workspace, "Unknown")]
    [InlineData(null, "", "", "null", Workspace, "Unknown")]
    // Unknown: a .git entry in the workspace that git did not take (the workspace given with a trailing separator too).
    [InlineData(128, "", NoRepository, "/w/ws/.git", Workspace, "Unknown")]
    [InlineData(128, "", NoRepository, "/w/.git,/w/ws/.git", Workspace, "Unknown")]
    [InlineData(128, "", NoRepository, "/w/ws/.git", Workspace + "/", "Unknown")]
    // Unknown: the message on another exit code, or a translated message (git's messages are read untranslated).
    [InlineData(1, "", NoRepository, "/w/.git", Workspace, "Unknown")]
    [InlineData(128, "", "fatal: ni repozytorium git (ani żadnego z katalogów nadrzędnych): .git\n", "/w/.git", Workspace, "Unknown")]
    // Unknown: exit 0 that named no root, with a .git entry on the path.
    [InlineData(0, "  \n", "", "/w/ws/.git", Workspace, "Unknown")]
    public void Classify_follows_the_rule(int? exit, string stdout, string stderr, string entries, string workspace, string expected)
    {
        Git.Result? result = exit is { } code ? new Git.Result(code, stdout, stderr) : null;
        IReadOnlyList<string>? listed = entries is "null" ? null : entries.Split(',', StringSplitOptions.RemoveEmptyEntries);

        GitPlace place = GitPlaces.Classify(result, listed, workspace);

        Assert.Equal(Enum.Parse<GitPlace>(expected), place);
    }

    // ---- Entries and Appeared over real folders ----

    /// <summary>
    /// A workspace two folders below a temp folder of the test: returns the temp folder, the middle folder and the
    /// workspace, and the entries above the temp folder (the machine's own, whatever they are).
    /// </summary>
    private (string Top, string Middle, string Workspace, IReadOnlyList<string> Above) Nested()
    {
        string top = Path.GetFullPath(_dirs.Create("lw-gp"));
        string middle = Path.Combine(top, "middle");
        string workspace = Path.Combine(middle, "ws");
        _ = Directory.CreateDirectory(workspace);
        IReadOnlyList<string> above = GitPlaces.Entries(Path.GetDirectoryName(top)!) ?? throw new InvalidOperationException("the temp folder cannot be listed");
        return (top, middle, workspace, above);
    }

    [Fact]
    public void Entries_is_empty_of_the_test_folders_when_none_has_a_git_entry()
    {
        (_, _, string workspace, IReadOnlyList<string> above) = Nested();

        Assert.Equal(above, GitPlaces.Entries(workspace));
    }

    [Fact]
    public void Entries_lists_a_folder_a_file_and_a_dangling_link_as_full_paths_up_the_path()
    {
        (string top, string middle, string workspace, IReadOnlyList<string> above) = Nested();
        _ = Directory.CreateDirectory(Path.Combine(workspace, ".git"));
        File.WriteAllText(Path.Combine(middle, ".git"), "gitdir: /nowhere\n");
        _ = File.CreateSymbolicLink(Path.Combine(top, ".git"), Path.Combine(top, "missing"));
        // Not on the path: a sibling's and a child's .git.
        _ = Directory.CreateDirectory(Path.Combine(middle, "sibling", ".git"));
        _ = Directory.CreateDirectory(Path.Combine(workspace, "child", ".git"));

        IReadOnlyList<string>? entries = GitPlaces.Entries(workspace);

        Assert.NotNull(entries);
        Assert.Equal([Path.Combine(workspace, ".git"), Path.Combine(middle, ".git"), Path.Combine(top, ".git"), .. above], entries);
    }

    [Fact]
    public void Entries_is_null_when_a_folder_of_the_path_cannot_be_listed()
    {
        Assert.SkipWhen(Environment.IsPrivilegedProcess, "needs a non-root POSIX user (chmod has no effect for root)");
        (_, string middle, string workspace, _) = Nested();
        // Search and write, no read: the workspace below can be listed, the middle folder itself cannot.
        File.SetUnixFileMode(middle, UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        try
        {
            Assert.Null(GitPlaces.Entries(workspace));
            Assert.True(GitPlaces.Appeared([], workspace));
        }
        finally
        {
            File.SetUnixFileMode(middle, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public void Appeared_is_false_with_nothing_new_and_true_for_a_new_entry_in_the_workspace_or_above()
    {
        (string top, _, string workspace, _) = Nested();
        IReadOnlyList<string> before = GitPlaces.Entries(workspace)!;

        Assert.False(GitPlaces.Appeared(before, workspace));

        _ = Directory.CreateDirectory(Path.Combine(workspace, ".git"));
        Assert.True(GitPlaces.Appeared(before, workspace));

        IReadOnlyList<string> withOwn = GitPlaces.Entries(workspace)!;
        Assert.False(GitPlaces.Appeared(withOwn, workspace));
        File.WriteAllText(Path.Combine(top, ".git"), "gitdir: /nowhere\n");
        Assert.True(GitPlaces.Appeared(withOwn, workspace));
    }

    [Fact]
    public void Appeared_is_false_when_an_entry_only_went_away_and_true_when_before_could_not_be_listed()
    {
        (_, string middle, string workspace, _) = Nested();
        _ = Directory.CreateDirectory(Path.Combine(middle, ".git"));
        IReadOnlyList<string> before = GitPlaces.Entries(workspace)!;
        Directory.Delete(Path.Combine(middle, ".git"));

        Assert.False(GitPlaces.Appeared(before, workspace));
        Assert.True(GitPlaces.Appeared(before: null, workspace));
    }
}
