using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// Issue #200: a watched file that neither pass could read, over a state that agrees, is no finding and no clean watch
/// either: the run is noted as unverified and <c>git_metadata_verified</c> is false. The rows use watched files git
/// itself does not need, because a repository whose config git refuses never gets a watch (the first row).
/// </summary>
public sealed partial class GitMetadataHardeningTests
{
    private const string UnverifiedChangedNote = "changed-files: skipped, the git metadata could not be verified";

    private static void AssertUnverified(int code, JsonObject s, string label)
    {
        Assert.Contains("unverified: " + label, RunAsyncGolden.Notes_(s), StringComparer.Ordinal);
        Assert.False(s["git_metadata_verified"]!.GetValue<bool>());
        Assert.Contains(UnverifiedChangedNote, RunAsyncGolden.Notes_(s), StringComparer.Ordinal);
        Assert.Null(s["changed_files"]);
        Assert.DoesNotContain(Evidence(s), l => l.StartsWith("- git-tamper: ", StringComparison.Ordinal));
        Assert.Equal("success", Status(s));
        Assert.Equal(0, code);
    }

    private static async Task<string> WatchedStateAsync(string repo, string label)
    {
        GitMetadata.Dirs dirs = (await GitMetadata.ResolveAsync(repo))!;
        return (await GitMetadata.HashAsync(dirs, repo, repo))![label];
    }

    // git's own rev-parse refuses such a repository, so the launch is refused before any worker runs: there is no run
    // that could be reported as verified.
    [Fact]
    public async Task A_config_refused_before_the_run_refuses_the_launchAsync()
    {
        (string tempRoot, string repo, string root) = await NewRepoAsync();
        await File.AppendAllTextAsync(Path.Combine(repo, ".git", "config"), "[branch \"x\" junk]\n", TestContext.Current.CancellationToken);
        string marker = Path.Combine(tempRoot, "worker-ran");

        LaunchException refused = await Assert.ThrowsAsync<LaunchException>(async () => await RunAsync(root, "touch '" + marker + "'"));

        Assert.Contains("git could not tell", refused.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(marker), "the worker ran over a config git refuses");
        Assert.Null(await GitMetadata.ResolveAsync(repo));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_hook_unreadable_in_both_passes_is_unverified_not_cleanAsync(bool inWorktree)
    {
        SkipUnlessChmodWorks();
        (_, string repo, string root) = await NewRepoAsync();
        string hook = Path.Combine(repo, ".git", "hooks", "pre-commit");
        _ = Directory.CreateDirectory(Path.GetDirectoryName(hook)!);
        await File.WriteAllTextAsync(hook, "#!/bin/sh\nexit 0\n", TestContext.Current.CancellationToken);
        File.SetUnixFileMode(hook, UnixFileMode.None);
        try
        {
            (int code, _, JsonObject s) = await RunAsync(root, "true", configure: inWorktree ? o => InWorktree(o) : null);

            AssertUnverified(code, s, ".git/hooks/pre-commit");
            if (inWorktree)
            {
                Assert.Equal("unverified", WorktreeReason(s));
                Assert.True(Directory.Exists(WorktreeRun.PathFor(repo, RunName)), "the worktree was removed");
            }
        }
        finally
        {
            File.SetUnixFileMode(hook, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    // A folder that can be listed and not searched: not even the size or the mtime of its file can be told.
    [Fact]
    public async Task A_bare_marker_in_both_passes_is_unverified_not_cleanAsync()
    {
        SkipUnlessChmodWorks();
        (_, string repo, string root) = await NewRepoAsync();
        string folder = Path.Combine(repo, ".git", "hooks", "sub");
        _ = Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, "hook"), "#!/bin/sh\nexit 0\n", TestContext.Current.CancellationToken);
        File.SetUnixFileMode(folder, UnixFileMode.UserRead);
        try
        {
            Assert.Equal("?", await WatchedStateAsync(repo, ".git/hooks/sub/hook"));

            (int code, _, JsonObject s) = await RunAsync(root, "true");

            AssertUnverified(code, s, ".git/hooks/sub/hook");
        }
        finally
        {
            File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }
}
