using System.Runtime.Versioning;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// Z24 (D31, files part): the root rules at the adapter. The root the configuration names resolves to a folder inside the
/// repository; the folders under it are made as needed on the first filing; a root that is a file refuses (exit 2) rather than
/// being replaced; a resolution that leaves the repository refuses (the second check, after the parse's).
/// </summary>
[Collection("launcher-process-state")]
[UnsupportedOSPlatform("windows")]
public sealed class BacklogRootTests : IDisposable
{
    private static readonly BacklogFinding _finding = new("minor", "a finding", "src/A.cs:12 does a thing");

    private readonly RepoRig _rig = RepoRig.CreateAsync().GetAwaiter().GetResult();

    public void Dispose() => _rig.Dispose();

    [Theory]
    [InlineData("docs/backlog")]
    [InlineData("backlog")]
    [InlineData("a/b/c/d")]
    public async Task A_root_inside_the_repository_resolves_to_its_absolute_pathAsync(string root)
    {
        (_, FilesBacklog adapter) = await BacklogScene.FilesAsync(_rig, root);

        Assert.Equal(Path.Combine(_rig.Repo, root), adapter.Root);
        Assert.True(Path.IsPathFullyQualified(adapter.Root));
        Assert.StartsWith(_rig.Repo + Path.DirectorySeparatorChar, adapter.Root, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Resolving_the_root_creates_nothing_until_a_finding_is_filedAsync()
    {
        (_, FilesBacklog adapter) = await BacklogScene.FilesAsync(_rig);

        Assert.False(Directory.Exists(adapter.Root));
        Assert.False(Directory.Exists(Path.Combine(_rig.Repo, "docs")));
    }

    [Fact]
    public async Task The_first_filing_makes_the_root_and_every_folder_above_it_as_neededAsync()
    {
        (_, FilesBacklog adapter) = await BacklogScene.FilesAsync(_rig, "docs/deep/backlog");
        Assert.False(Directory.Exists(Path.Combine(_rig.Repo, "docs")));

        string id = await adapter.FileAsync(_finding);

        Assert.True(Directory.Exists(Path.Combine(_rig.Repo, "docs")));
        Assert.True(Directory.Exists(Path.Combine(_rig.Repo, "docs", "deep")));
        Assert.True(Directory.Exists(adapter.Root));
        Assert.True(File.Exists(BacklogScene.TaskFile(adapter.Root, id)));
    }

    [Fact]
    public async Task A_root_that_is_already_there_is_used_as_it_is_and_what_it_holds_is_keptAsync()
    {
        (_, FilesBacklog adapter) = await BacklogScene.FilesAsync(_rig);
        _ = Directory.CreateDirectory(adapter.Root);
        string other = Path.Combine(adapter.Root, "README.txt");
        await File.WriteAllTextAsync(other, "mine", TestContext.Current.CancellationToken);

        _ = await adapter.FileAsync(_finding);

        Assert.Equal("mine", await File.ReadAllTextAsync(other, TestContext.Current.CancellationToken));
        _ = Assert.Single(BacklogScene.TaskFolders(adapter.Root));
    }

    [Fact]
    public async Task A_file_at_the_root_is_not_created_over_nor_replaced_and_the_filing_refuses_with_exit_2Async()
    {
        (_, FilesBacklog adapter) = await BacklogScene.FilesAsync(_rig);
        _ = Directory.CreateDirectory(Path.GetDirectoryName(adapter.Root)!);
        await File.WriteAllTextAsync(adapter.Root, "not a folder", TestContext.Current.CancellationToken);

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await adapter.FileAsync(_finding));

        Assert.Contains(adapter.Root, ex.Message, StringComparison.Ordinal);
        BacklogScene.AssertExit2(ex);
        Assert.Equal("not a folder", await File.ReadAllTextAsync(adapter.Root, TestContext.Current.CancellationToken));
        Assert.False(Directory.Exists(adapter.Root));
    }

    [Fact]
    public async Task A_file_in_the_way_of_a_folder_above_the_root_refuses_with_exit_2Async()
    {
        (_, FilesBacklog adapter) = await BacklogScene.FilesAsync(_rig, "docs/backlog");
        await File.WriteAllTextAsync(Path.Combine(_rig.Repo, "docs"), "a file named docs", TestContext.Current.CancellationToken);

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await adapter.FileAsync(_finding));

        BacklogScene.AssertExit2(ex);
        Assert.Equal("a file named docs", await File.ReadAllTextAsync(Path.Combine(_rig.Repo, "docs"), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_filing_writes_only_under_the_root_and_nothing_else_in_the_repository_changesAsync()
    {
        (_, FilesBacklog adapter) = await BacklogScene.FilesAsync(_rig);
        string[] before = Entries(_rig.Repo);

        string id = await adapter.FileAsync(_finding);

        string[] added = [.. Entries(_rig.Repo).Except(before, StringComparer.Ordinal)];
        Assert.All(added, e => Assert.StartsWith("docs", e, StringComparison.Ordinal));
        Assert.Contains(Path.Combine("docs", "backlog", id, ContinueFrom.TaskFile), added, StringComparer.Ordinal);
    }

    [Fact]
    public async Task A_root_that_is_a_link_out_of_the_repository_does_not_land_a_filing_outside_itAsync()
    {
        // Z24: a files root is inside the repository, and Backlog.For "re-checks the resolved root stays inside the
        // repository". The check is lexical (Path.GetFullPath does not follow links), so a link placed in the repository at
        // the root leads out of it. The safe behaviour asserted: the resolution or the filing refuses (exit 2), or nothing
        // lands outside. RED today: the filing lands outside the repository through the link (a finding for the review).
        string outside = _rig.Dirs.Create("lw-outside");
        _ = Directory.CreateDirectory(Path.Combine(_rig.Repo, "docs"));
        Fs.DirLink(Path.Combine(_rig.Repo, "docs", "backlog"), outside);

        try
        {
            (_, FilesBacklog adapter) = await BacklogScene.FilesAsync(_rig);
            _ = await adapter.FileAsync(_finding);
        }
        catch (LaunchException ex)
        {
            BacklogScene.AssertExit2(ex);
        }

        Assert.Empty(Directory.GetFileSystemEntries(outside));
    }

    [Fact]
    public async Task The_root_is_resolved_against_the_placed_workspace_root_and_stays_inside_itAsync()
    {
        // The parse refuses every spelling of an escape, so Backlog.For's own re-check cannot be reached by a config text;
        // what is pinned here is the resolution base: the same file read at a nested placed root resolves under that root.
        string nested = Path.Combine(_rig.Repo, "sub");
        _ = Directory.CreateDirectory(Path.Combine(nested, ".lean-worker"));
        await File.WriteAllTextAsync(Path.Combine(nested, ".lean-worker", RepoConfig.FileName), RepoRig.Doc(BacklogScene.FilesSection("\"docs/backlog\"")), TestContext.Current.CancellationToken);

        RepoConfig config = await _rig.ReadAsync(nested) ?? throw new InvalidOperationException("no config");
        FilesBacklog adapter = Assert.IsType<FilesBacklog>(Backlog.For(config));

        Assert.Equal(Path.Combine(nested, "docs", "backlog"), adapter.Root);
        Assert.StartsWith(nested + Path.DirectorySeparatorChar, adapter.Root, StringComparison.Ordinal);
    }

    private static string[] Entries(string root)
    {
        return [.. Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories)
            .Select(e => Path.GetRelativePath(root, e))
            .Where(e => !e.StartsWith(".git", StringComparison.Ordinal)),];
    }
}
