using System.Runtime.Versioning;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// #243, #358: <see cref="GitPlaces.Classify"/> as a table over git's answer and the git markers along the path (a
/// <c>.git</c> that is not an empty real folder, a <c>HEAD</c>, a <c>commondir</c>; inside: git exited 0 and named a
/// root; outside: no marker on the path, or exit 128 with "not a git repository (or any" and none in the workspace
/// itself; unknown: everything else), and <see cref="GitPlaces.Entries"/> and <see cref="GitPlaces.Appeared"/> over real
/// folders.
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
    private const string NotWorkTree = "fatal: this operation must be run in a work tree\n";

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
    // Unknown: a HEAD or commondir in the workspace itself (an implicit bare repository, or a plain file of that name),
    // whatever git said: the no-repository message, "must be run in a work tree", no result, a dubious-ownership refusal.
    [InlineData(128, "", NoRepository, "/w/ws/HEAD", Workspace, "Unknown")]
    [InlineData(128, "", NoRepository, "/w/ws/commondir", Workspace, "Unknown")]
    [InlineData(128, "", NoRepository, "/w/ws/HEAD", Workspace + "/", "Unknown")]
    [InlineData(128, "", NoRepository, "/w/HEAD,/w/ws/commondir", Workspace, "Unknown")]
    [InlineData(128, "", NotWorkTree, "/w/ws/HEAD", Workspace, "Unknown")]
    [InlineData(null, "", "", "/w/ws/HEAD", Workspace, "Unknown")]
    [InlineData(null, "", "", "/w/ws/commondir", Workspace, "Unknown")]
    [InlineData(128, "", Dubious, "/w/ws/commondir", Workspace, "Unknown")]
    // Outside: a HEAD or commondir only above the workspace, with git's no-repository message (git looked there and did
    // not take it).
    [InlineData(128, "", NoRepository, "/w/HEAD", Workspace, "Outside")]
    [InlineData(128, "", NoRepository, "/w/commondir", Workspace, "Outside")]
    [InlineData(128, "", NoRepositoryToMount, "/w/HEAD", Workspace, "Outside")]
    [InlineData(128, "", NoRepository, "/HEAD,/w/commondir", Workspace, "Outside")]
    // Unknown: a HEAD or commondir above the workspace without that message (no result, another failure, another exit
    // code, a translated message).
    [InlineData(null, "", "", "/w/HEAD", Workspace, "Unknown")]
    [InlineData(null, "", "", "/w/commondir", Workspace, "Unknown")]
    [InlineData(128, "", Dubious, "/w/HEAD", Workspace, "Unknown")]
    [InlineData(128, "", BadConfig, "/w/commondir", Workspace, "Unknown")]
    [InlineData(128, "", NotWorkTree, "/w/HEAD", Workspace, "Unknown")]
    [InlineData(1, "", NoRepository, "/w/HEAD", Workspace, "Unknown")]
    [InlineData(128, "", "fatal: ni repozytorium git (ani żadnego z katalogów nadrzędnych): .git\n", "/w/commondir", Workspace, "Unknown")]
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
        // A non-empty folder: an empty real .git folder is no marker (see Entries_leaves_out_an_empty_dot_git_folder...).
        _ = Directory.CreateDirectory(Path.Combine(workspace, ".git", "objects"));
        File.WriteAllText(Path.Combine(middle, ".git"), "gitdir: /nowhere\n");
        _ = File.CreateSymbolicLink(Path.Combine(top, ".git"), Path.Combine(top, "missing"));
        // Not on the path: a sibling's and a child's .git.
        _ = Directory.CreateDirectory(Path.Combine(middle, "sibling", ".git"));
        _ = Directory.CreateDirectory(Path.Combine(workspace, "child", ".git"));

        IReadOnlyList<string>? entries = GitPlaces.Entries(workspace);

        Assert.NotNull(entries);
        Assert.Equal([Path.Combine(workspace, ".git"), Path.Combine(middle, ".git"), Path.Combine(top, ".git"), .. above], entries);
    }

    /// <summary>
    /// Each name is checked with an lstat, which needs search permission only. A middle folder that can be entered but
    /// not read (<c>0300</c>, search and write) gives the list, not null.
    /// </summary>
    [Fact]
    public void Entries_is_a_list_when_a_folder_of_the_path_can_be_entered_but_not_listed()
    {
        Assert.SkipWhen(Environment.IsPrivilegedProcess, "needs a non-root POSIX user (chmod has no effect for root)");
        Assert.SkipUnless(OperatingSystem.IsLinux(), "the per-name lstat is Linux only; elsewhere the folder is listed");
        (_, string middle, string workspace, IReadOnlyList<string> above) = Nested();
        // Search and write, no read: the middle folder itself cannot be listed, its names can still be checked.
        File.SetUnixFileMode(middle, UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        try
        {
            IReadOnlyList<string>? entries = GitPlaces.Entries(workspace);
            Assert.NotNull(entries);
            Assert.Equal(above, entries);
            Assert.False(GitPlaces.Appeared(entries, workspace));
        }
        finally
        {
            File.SetUnixFileMode(middle, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    /// <summary>
    /// A middle folder that cannot be entered (<c>0600</c>, read and write, no search): the lstat of its names (and of the
    /// workspace's below it) fails with "permission denied", not "does not exist", so the path cannot be judged: null,
    /// and Appeared is true.
    /// </summary>
    [Fact]
    public void Entries_is_null_when_a_name_of_the_path_cannot_be_judged()
    {
        Assert.SkipWhen(Environment.IsPrivilegedProcess, "needs a non-root POSIX user (chmod has no effect for root)");
        Assert.SkipUnless(OperatingSystem.IsLinux(), "the per-name lstat is Linux only");
        (_, string middle, string workspace, _) = Nested();
        File.SetUnixFileMode(middle, UnixFileMode.UserRead | UnixFileMode.UserWrite);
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

    /// <summary>
    /// A middle folder of mode <c>0311</c> (owner write and search, group and others search, no read for anyone) holding a
    /// <c>HEAD</c>: the list is not null and names that <c>HEAD</c>.
    /// </summary>
    [Fact]
    public void Entries_names_a_marker_in_a_0311_middle_folder()
    {
        Assert.SkipWhen(Environment.IsPrivilegedProcess, "needs a non-root POSIX user (chmod has no effect for root)");
        Assert.SkipUnless(OperatingSystem.IsLinux(), "the per-name lstat is Linux only; elsewhere the folder is listed");
        (_, string middle, string workspace, IReadOnlyList<string> above) = Nested();
        File.WriteAllText(Path.Combine(middle, "HEAD"), "ref: refs/heads/main\n");
        File.SetUnixFileMode(middle, UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
        try
        {
            IReadOnlyList<string>? entries = GitPlaces.Entries(workspace);
            Assert.NotNull(entries);
            Assert.Equal([Path.Combine(middle, "HEAD"), .. above], entries);
        }
        finally
        {
            File.SetUnixFileMode(middle, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public void Entries_lists_HEAD_and_commondir_after_dot_git_per_folder_up_the_path()
    {
        (string top, string middle, string workspace, IReadOnlyList<string> above) = Nested();
        File.WriteAllText(Path.Combine(workspace, "commondir"), "..\n");
        File.WriteAllText(Path.Combine(workspace, "HEAD"), "ref: refs/heads/main\n");
        _ = Directory.CreateDirectory(Path.Combine(workspace, ".git", "objects"));
        _ = Directory.CreateDirectory(Path.Combine(middle, "HEAD")); // a folder named HEAD counts too
        _ = File.CreateSymbolicLink(Path.Combine(top, "commondir"), Path.Combine(top, "missing"));
        // Not markers: other names, and a HEAD in a child.
        File.WriteAllText(Path.Combine(workspace, "ORIG_HEAD"), "x\n");
        File.WriteAllText(Path.Combine(workspace, "commondir.bak"), "x\n");
        _ = Directory.CreateDirectory(Path.Combine(workspace, "child"));
        File.WriteAllText(Path.Combine(workspace, "child", "HEAD"), "x\n");

        IReadOnlyList<string>? entries = GitPlaces.Entries(workspace);

        Assert.NotNull(entries);
        Assert.Equal(
            [Path.Combine(workspace, ".git"), Path.Combine(workspace, "HEAD"), Path.Combine(workspace, "commondir"), Path.Combine(middle, "HEAD"), Path.Combine(top, "commondir"), .. above],
            entries);
    }

    [Theory]
    [InlineData("HEAD", "workspace")]
    [InlineData("commondir", "workspace")]
    [InlineData("HEAD", "top")]
    [InlineData("commondir", "top")]
    public void Appeared_is_true_for_a_new_HEAD_or_commondir_in_the_workspace_or_above(string name, string where)
    {
        (string top, _, string workspace, _) = Nested();
        IReadOnlyList<string> before = GitPlaces.Entries(workspace)!;
        Assert.False(GitPlaces.Appeared(before, workspace));

        File.WriteAllText(Path.Combine(where is "top" ? top : workspace, name), "x\n");

        Assert.True(GitPlaces.Appeared(before, workspace));
        IReadOnlyList<string>? now = GitPlaces.Entries(workspace);
        Assert.NotNull(now);
        Assert.False(GitPlaces.Appeared(now, workspace));
    }

    [Fact]
    public void Entries_leaves_out_an_empty_dot_git_folder_and_filling_it_counts_as_appeared()
    {
        (_, string middle, string workspace, IReadOnlyList<string> above) = Nested();
        _ = Directory.CreateDirectory(Path.Combine(workspace, ".git"));
        _ = Directory.CreateDirectory(Path.Combine(middle, ".git"));

        IReadOnlyList<string> before = GitPlaces.Entries(workspace)!;

        Assert.Equal(above, before);

        _ = Directory.CreateDirectory(Path.Combine(workspace, ".git", "objects"));
        Assert.True(GitPlaces.Appeared(before, workspace));
        Assert.Equal([Path.Combine(workspace, ".git"), .. above], GitPlaces.Entries(workspace));

        Directory.Delete(Path.Combine(workspace, ".git", "objects"));
        File.WriteAllText(Path.Combine(middle, ".git", "HEAD"), "ref: refs/heads/main\n");
        Assert.True(GitPlaces.Appeared(before, workspace));
        Assert.Equal([Path.Combine(middle, ".git"), .. above], GitPlaces.Entries(workspace));
    }

    /// <summary>
    /// An empty <c>.git</c> folder that cannot be listed (mode <c>0000</c>): whether it is empty cannot be told, so it is
    /// present.
    /// </summary>
    [Fact]
    public void Entries_lists_a_dot_git_folder_that_cannot_be_listed()
    {
        Assert.SkipWhen(Environment.IsPrivilegedProcess, "needs a non-root POSIX user (chmod has no effect for root)");
        (_, _, string workspace, IReadOnlyList<string> above) = Nested();
        string dotGit = Path.Combine(workspace, ".git");
        _ = Directory.CreateDirectory(dotGit);
        File.SetUnixFileMode(dotGit, UnixFileMode.None);
        try
        {
            Assert.Equal([dotGit, .. above], GitPlaces.Entries(workspace));
        }
        finally
        {
            File.SetUnixFileMode(dotGit, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    /// <summary>
    /// A <c>.git</c> that is a link to an empty folder is present: only an empty real folder is left out.
    /// </summary>
    [Fact]
    public void Entries_lists_a_dot_git_link_to_an_empty_folder()
    {
        (string top, _, string workspace, IReadOnlyList<string> above) = Nested();
        string empty = Path.Combine(top, "empty");
        _ = Directory.CreateDirectory(empty);
        string dotGit = Path.Combine(workspace, ".git");
        _ = Directory.CreateSymbolicLink(dotGit, empty);
        Assert.Empty(Directory.EnumerateFileSystemEntries(dotGit));

        Assert.Equal([dotGit, .. above], GitPlaces.Entries(workspace));
    }

    [Fact]
    public void Appeared_is_false_with_nothing_new_and_true_for_a_new_entry_in_the_workspace_or_above()
    {
        (string top, _, string workspace, _) = Nested();
        IReadOnlyList<string> before = GitPlaces.Entries(workspace)!;

        Assert.False(GitPlaces.Appeared(before, workspace));

        // A non-empty folder: an empty real .git folder is no marker (filling one is its own case above).
        _ = Directory.CreateDirectory(Path.Combine(workspace, ".git", "objects"));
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
        // A non-empty folder, so it is a marker before it goes (an empty real .git folder is none).
        _ = Directory.CreateDirectory(Path.Combine(middle, ".git", "objects"));
        IReadOnlyList<string> before = GitPlaces.Entries(workspace)!;
        Assert.Contains(Path.Combine(middle, ".git"), before, StringComparer.Ordinal);
        Directory.Delete(Path.Combine(middle, ".git"), recursive: true);

        Assert.False(GitPlaces.Appeared(before, workspace));
        Assert.True(GitPlaces.Appeared(before: null, workspace));
    }
}
