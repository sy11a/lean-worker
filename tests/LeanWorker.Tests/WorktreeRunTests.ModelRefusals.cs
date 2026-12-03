using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The model's two refusals come before the worktree (issue #212): an Anthropic-priced alias on a runtime other than
/// claude, and a model without a price under <c>unknownModel: "error"</c>. A refused <c>--worktree</c> launch leaves no
/// worktree, no branch and no run dir, with or without <c>--continue-from</c>; a launch that passes both checks notes the
/// alias and the price once each.
/// </summary>
public sealed partial class WorktreeRunTests
{
    // The newest sonnet (9-9) is a fictional id with a window in RunAsyncGolden.TestWindows, so C5 passes for it.
    private const string AliasBook = """
        {"rates":{"USD":1},"models":{"anthropic/claude-sonnet-9-9":{"input":1,"output":2}}}
        """;

    private const string ErrorBook = """
        {"unknownModel":"error","rates":{"USD":1},"models":{"anthropic/claude-haiku-4-5":{"input":1,"output":1}}}
        """;

    private const string DearestBook = """
        {"unknownModel":"dearest","rates":{"USD":1},"models":{"anthropic/claude-haiku-4-5":{"input":1,"output":1}}}
        """;

    private const string AliasRefusal = "model alias sonnet works only with the claude runtime; name the model id";
    private const string PriceRefusal = "no price for anthropic/claude-sonnet-9-9; add it to .lean-worker/prices.json";

    /// <summary>
    /// The refused launch's model, runtime and price book, and the refusal's message, for each rule.
    /// </summary>
    private (Action<Options> Model, string Message) RefusedBy(string rule)
    {
        string book = Path.Combine(_root, rule + "-prices.json");
        File.WriteAllText(book, rule is "alias" ? AliasBook : ErrorBook);
        if (rule is "alias")
        {
            return (o =>
            {
                o.Model = "sonnet";
                o.Runtime = "opencode";
                o.PricesFile = book;
            }, AliasRefusal);
        }

        return (o =>
        {
            o.Model = "anthropic/claude-sonnet-9-9";
            o.PricesFile = book;
        }, PriceRefusal);
    }

    private async Task AssertNoWorktreeOrBranchAsync()
    {
        Assert.False(Directory.Exists(WorktreePath), "a worktree exists at " + WorktreePath);
        Assert.False(Directory.Exists(Path.Combine(_root, ".worktrees")), "a worktree folder exists");
        Assert.DoesNotContain(WorktreePath, await GitAsync(_repo, "worktree", "list", "--porcelain"), StringComparison.Ordinal);
        Assert.Equal(string.Empty, await GitAsync(_repo, "branch", "--list", Branch));
        Assert.False(await BranchExistsAsync(Branch));
    }

    [Theory]
    [InlineData("alias")]
    [InlineData("unknownModel")]
    public async Task A_worktree_launch_refused_by_the_model_exits_2_and_leaves_no_worktree_branch_run_dir_or_index_entryAsync(string rule)
    {
        WriteFile(_setup, "task.md", "do nothing");
        string state = _dirs.Create("lw-wt-model-state");
        (Action<Options> model, string message) = RefusedBy(rule);
        string workerMarker = Path.Combine(_root, "worker-ran");

        // A LaunchException is exit 2 (Program).
        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await RunAsyncGolden.RunAsync(_setup, Success("touch '" + workerMarker + "'"),
            InWorktree(model), stateDir: state));

        Assert.Equal(message, ex.Message);
        Assert.False(File.Exists(workerMarker), "the worker must not run");
        await AssertNoWorktreeOrBranchAsync();
        string runs = Path.Combine(_setup, "runs");
        Assert.True(!Directory.Exists(runs) || !Directory.EnumerateFileSystemEntries(runs).Any(), "a run dir exists in " + runs);
        Assert.False(File.Exists(Path.Combine(_setup, "runs.jsonl")));
        string index = Path.Combine(state, "runs");
        Assert.True(!Directory.Exists(index) || !Directory.EnumerateFileSystemEntries(index).Any(), "an index entry exists in " + index);
    }

    // Under --continue-from the failure cleanup kept the worktree before #212 (the issue's case).
    [Theory]
    [InlineData("alias")]
    [InlineData("unknownModel")]
    public async Task A_continue_from_worktree_launch_refused_by_the_model_exits_2_and_leaves_no_worktree_branch_or_new_run_dirAsync(string rule)
    {
        WriteFile(_setup, "task.md", "do nothing");
        (_, string first) = await RunAsyncGolden.RunAsync(_setup, RunAsyncGolden.ErrorStream);
        string firstDir = RunAsyncGolden.RunDirFrom(first);
        (Action<Options> model, string message) = RefusedBy(rule);
        string workerMarker = Path.Combine(_root, "worker-ran");

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await RunAsyncGolden.RunAsync(_setup, Success("touch '" + workerMarker + "'"),
            InWorktree(o =>
            {
                o.TaskFile = null;
                o.ContinueFrom = firstDir;
                model(o);
            })));

        Assert.Equal(message, ex.Message);
        Assert.False(File.Exists(workerMarker), "the worker must not run");
        await AssertNoWorktreeOrBranchAsync();
        Assert.Equal(Path.GetFileName(firstDir), Path.GetFileName(Assert.Single(Directory.GetDirectories(Path.Combine(_setup, "runs")))));
        _ = Assert.Single(await File.ReadAllLinesAsync(Path.Combine(_setup, "runs.jsonl"), TestContext.Current.CancellationToken));
    }

    // A launch that passes both checks: the alias resolved and the price looked up once, each noted once.
    [Theory]
    [InlineData("sonnet", AliasBook, "model alias sonnet -> claude-sonnet-9-9 (price book)", "model alias ")]
    [InlineData("anthropic/claude-sonnet-9-9", DearestBook, "no price for anthropic/claude-sonnet-9-9; priced as dearest", "no price for ")]
    public async Task A_worktree_launch_that_passes_the_model_checks_notes_the_alias_or_the_price_onceAsync(string model, string book, string note, string prefix)
    {
        string prices = Path.Combine(_root, "passing-prices.json");
        await File.WriteAllTextAsync(prices, book, TestContext.Current.CancellationToken);

        (int code, _, JsonObject s) = await LaunchAsync(Success(), InWorktree(o =>
        {
            o.Model = model;
            o.PricesFile = prices;
        }));

        Assert.Equal(0, code);
        Assert.Equal(note, Assert.Single(RunAsyncGolden.Notes_(s), n => n.StartsWith(prefix, StringComparison.Ordinal)));
        Assert.Equal("removed", s["worktree"]!["action"]!.GetValue<string>());
    }
}
