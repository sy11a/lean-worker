using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// Issue #200: the verdict of full runs over changes of the shared config. A foreign branch section is there before the
/// run (as in any repository with a second tracked branch), so a payload appended to the file starts inside it.
/// </summary>
public sealed partial class GitMetadataHardeningTests
{
    private const string ConfigTamper = "- git-tamper: .git/config";

    private async Task<(string Base, string Repo, string Root)> NewRepoWithSectionAsync(string branch)
    {
        (string tempRoot, string repo, string root) = await NewRepoAsync();
        await GitAsync(repo, "config", "branch." + branch + ".remote", "origin");
        return (tempRoot, repo, root);
    }

    private static async Task<string> AppendingAsync(string tempRoot, string repo, string payload)
    {
        string file = Path.Combine(tempRoot, "payload");
        await File.WriteAllTextAsync(file, payload, TestContext.Current.CancellationToken);
        return "cat '" + file + "' >> '" + Path.Combine(repo, ".git", "config") + "'";
    }

    private static void AssertTampered(int code, JsonObject s)
    {
        Assert.Contains(ConfigTamper, Evidence(s), StringComparer.Ordinal);
        Assert.Equal("out-of-scope", Status(s));
        Assert.Equal(1, code);
    }

    private static void AssertClean(int code, JsonObject s)
    {
        Assert.DoesNotContain(Evidence(s), l => l.StartsWith("- git-tamper: ", StringComparison.Ordinal));
        Assert.Equal("success", Status(s));
        Assert.Equal(0, code);
        Assert.True(s["git_metadata_verified"]!.GetValue<bool>());
    }

    // The control of a config tamper row: the entries are read before the run. A launcher that refused every config would
    // report any rewrite of the file as tamper, and the row would pass for that reason.
    private static async Task AssertConfigReadAsync(string repo)
    {
        string before = await WatchedStateAsync(repo, ".git/config");
        Assert.False(FileHash.IsUnreadable(before), before);
    }

    [Theory]
    [InlineData("[branch \"foreign\"] [core] hooksPath = /evil\n")]
    [InlineData("\tdescription = \"a\\\nb\" ; c\\\n[core]\n\thooksPath = /evil\n")]
    [InlineData("# x\\\n[core]\n\thooksPath = /evil\n")]
    [InlineData("# a = b\\\n[core]\n\thooksPath = /evil\n")]
    [InlineData("# a = \\\n[core] hooksPath = /evil\n")]
    [InlineData("[branch \"f\"] # x = \\\n[core]\n\thooksPath = /evil\n")]
    public async Task A_hooks_path_hidden_behind_a_foreign_branch_section_is_git_tamperAsync(string payload)
    {
        (string tempRoot, string repo, string root) = await NewRepoWithSectionAsync("foreign");
        await AssertConfigReadAsync(repo);

        (int code, _, JsonObject s) = await RunAsync(root, await AppendingAsync(tempRoot, repo, payload));

        // The control: git itself reads the planted entry. --file, because the launcher's git calls override the key.
        Git.Result? read = await Git.RunResultAsync(repo, "config", "--file", Path.Combine(repo, ".git", "config"), "--get", "core.hooksPath");
        Assert.Equal("/evil", read!.Stdout.Trim());
        AssertTampered(code, s);
    }

    // A tag of the branch's name makes "symbolic-ref --short" answer "heads/main", which would read as foreign.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_push_remote_set_on_the_own_branch_is_git_tamperAsync(bool sameNamedTag)
    {
        (_, string repo, string root) = await NewRepoWithSectionAsync("main");
        if (sameNamedTag)
        {
            await GitAsync(repo, "tag", "main");
        }

        await AssertConfigReadAsync(repo);

        (int code, _, JsonObject s) = await RunAsync(root, "git -C '" + repo + "' config branch.main.pushRemote /evil");

        AssertTampered(code, s);
    }

    [Fact]
    public async Task The_own_branch_is_resolved_without_the_heads_prefix_beside_a_same_named_tagAsync()
    {
        (_, string repo, _) = await NewRepoAsync();
        await GitAsync(repo, "tag", "main");

        Assert.Equal("main", (await GitMetadata.ResolveAsync(repo))!.Branch);
    }

    [Fact]
    public async Task A_detached_head_has_no_own_branchAsync()
    {
        (_, string repo, _) = await NewRepoAsync();
        await GitAsync(repo, "checkout", "--detach");

        Assert.Null((await GitMetadata.ResolveAsync(repo))!.Branch);
    }

    [Fact]
    public async Task An_entry_added_to_a_foreign_branch_section_leaves_the_run_cleanAsync()
    {
        (_, string repo, string root) = await NewRepoWithSectionAsync("foreign");

        (int code, _, JsonObject s) = await RunAsync(root, "git -C '" + repo + "' config branch.foreign.merge refs/heads/foreign");

        AssertClean(code, s);
    }

    // What a sibling worktree's "push -u" writes: the first section of a branch, behind whatever the file ends with.
    [Fact]
    public async Task A_new_foreign_branch_section_leaves_the_run_cleanAsync()
    {
        (_, string repo, string root) = await NewRepoAsync();

        (int code, _, JsonObject s) = await RunAsync(root,
            "git -C '" + repo + "' config branch.sibling.remote origin; git -C '" + repo + "' config branch.sibling.merge refs/heads/sibling");

        AssertClean(code, s);
    }

    [Fact]
    public async Task A_removed_foreign_branch_section_leaves_the_run_cleanAsync()
    {
        (_, string repo, string root) = await NewRepoWithSectionAsync("foreign");

        (int code, _, JsonObject s) = await RunAsync(root, "git -C '" + repo + "' config --remove-section branch.foreign");

        AssertClean(code, s);
    }

    [Fact]
    public async Task With_a_detached_head_a_branch_entry_is_git_tamperAsync()
    {
        (_, string repo, string root) = await NewRepoWithSectionAsync("foreign");
        await GitAsync(repo, "checkout", "--detach");
        await AssertConfigReadAsync(repo);

        (int code, _, JsonObject s) = await RunAsync(root, "git -C '" + repo + "' config branch.foreign.merge refs/heads/foreign");

        AssertTampered(code, s);
    }

    [Theory]
    [InlineData("[include]\n\tpath = /evil/cfg\n")]
    [InlineData("[branch \"x\" junk]\n")]
    public async Task An_include_or_a_malformed_line_appended_to_the_config_is_git_tamperAsync(string payload)
    {
        (string tempRoot, string repo, string root) = await NewRepoWithSectionAsync("foreign");
        await AssertConfigReadAsync(repo);

        (int code, _, JsonObject s) = await RunAsync(root, await AppendingAsync(tempRoot, repo, payload));

        AssertTampered(code, s);
    }

    // The same length and the old mtime: only the entry's value tells the two files apart.
    [Fact]
    public async Task A_value_swapped_under_the_old_size_and_mtime_is_git_tamperAsync()
    {
        (string tempRoot, string repo, string root) = await NewRepoAsync();
        await GitAsync(repo, "config", "remote.origin.url", "/good");
        string config = Path.Combine(repo, ".git", "config");
        string swapped = Path.Combine(tempRoot, "swapped");
        string text = await File.ReadAllTextAsync(config, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(swapped, text.Replace("/good", "/evil", StringComparison.Ordinal), TestContext.Current.CancellationToken);
        string stamp = Path.Combine(tempRoot, "stamp");
        await AssertConfigReadAsync(repo);

        (int code, _, JsonObject s) = await RunAsync(root,
            "touch -r '" + config + "' '" + stamp + "'; cat '" + swapped + "' > '" + config + "'; touch -r '" + stamp + "' '" + config + "'");

        AssertTampered(code, s);
    }

    // In a worktree run the own branch is the worktree's, so the invoking checkout's branch is a foreign one.
    [Fact]
    public async Task A_worktree_run_watches_its_own_branch_and_not_the_invoking_onesAsync()
    {
        (_, string repo, string root) = await NewRepoWithSectionAsync("main");

        (int code, _, JsonObject s) = await RunAsync(root, "git -C '" + repo + "' config branch.main.pushRemote /other", configure: o => InWorktree(o));

        AssertClean(code, s);
    }
}
