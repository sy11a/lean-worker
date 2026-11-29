using System.Globalization;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// `status --here` across the linked worktrees of a repository (issue #177): without --runs-root the
/// .lean-worker of every worktree is read and the header counts the extra roots; --runs-root reads
/// that root only. Real `git init` and `git worktree add` in temp directories; StatusScope.Worktrees on
/// literal `git worktree list --porcelain -z` text.
/// </summary>
public sealed class StatusHereWorktreeTests : IDisposable
{
    private readonly TempDirs _dirs = new();
    private readonly FakeProcRoot _proc = new();
    private readonly FakeClock _clock = new(StatusDocs.Now);

    public void Dispose()
    {
        _proc.Dispose();
        _dirs.Dispose();
    }

    private async Task<(int Code, string Output)> RunAsync(string cwd, params string[] args)
    {
        await using StringWriter output = new();
        int code = await StatusCommand.RunAsync(args, output, new StatusReader(_proc.Fs, _clock, FakeProcRoot.DefaultBoot), cwd);
        return (code, output.ToString());
    }

    private static async Task GitAsync(string dir, params string[] args) =>
        Assert.NotNull(await Git.RunAsync(dir, args));

    /// <summary>
    /// A repository with one commit and a linked worktree added beside it.
    /// </summary>
    private async Task<(string Main, string Linked)> NewRepoWithWorktreeAsync()
    {
        string temp = _dirs.Create("lw-here-wt");
        string main = Path.Combine(temp, "main");
        string linked = Path.Combine(temp, "linked");
        _ = Directory.CreateDirectory(main);
        await GitAsync(main, "init", "-q", "-b", "main");
        await GitAsync(main, "-c", "user.name=T", "-c", "user.email=t@example.com", "-c", "commit.gpgsign=false", "commit", "-q", "--allow-empty", "-m", "base");
        await GitAsync(main, "worktree", "add", "-q", "--detach", linked);
        return (main, linked);
    }

    private static void AddRun(string checkout, string name)
    {
        DateTimeOffset at = StatusDocs.Now - TimeSpan.FromMinutes(5);
        string id = at.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + name;
        _ = StatusDocs.WriteRun(Path.Combine(checkout, ".lean-worker"), id, StatusDocs.Make(name, phase: "done", launcherPid: 900, end: StatusDocs.End("success", at), startedAt: at.AddMinutes(-1)));
    }

    private static string Header(string output) => output.Split('\n')[0];

    private static string[] Names(string json) =>
        [.. JsonNode.Parse(json)!["runs"]!.AsArray().Select(r => (r!["run"]?["name"] ?? r["name"])!.GetValue<string>()).Order(StringComparer.Ordinal)];

    [Fact]
    public async Task Here_from_the_main_checkout_lists_a_run_of_the_linked_worktree_and_counts_it_in_the_headerAsync()
    {
        (string main, string linked) = await NewRepoWithWorktreeAsync();
        AddRun(main, "in-main");
        AddRun(linked, "in-linked");

        (int code, string output) = await RunAsync(main, "--here");
        (_, string json) = await RunAsync(main, "--here", "--json");

        Assert.Equal(0, code);
        Assert.Equal(["in-linked", "in-main"], Names(json));
        Assert.StartsWith("lean-worker status: " + Path.Combine(main, ".lean-worker") + " + 1 worktree, ", Header(output), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Here_from_a_linked_worktree_lists_a_run_of_the_main_checkoutAsync()
    {
        (string main, string linked) = await NewRepoWithWorktreeAsync();
        AddRun(main, "in-main");
        AddRun(linked, "in-linked");

        (int code, string output) = await RunAsync(linked, "--here");
        (_, string json) = await RunAsync(linked, "--here", "--json");

        Assert.Equal(0, code);
        Assert.Equal(["in-linked", "in-main"], Names(json));
        Assert.StartsWith("lean-worker status: " + Path.Combine(linked, ".lean-worker") + " + 1 worktree, ", Header(output), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Here_skips_a_worktree_whose_directory_was_deletedAsync()
    {
        (string main, string linked) = await NewRepoWithWorktreeAsync();
        AddRun(main, "in-main");
        AddRun(linked, "in-linked");
        Directory.Delete(linked, recursive: true);

        (int code, string output) = await RunAsync(main, "--here");
        (_, string json) = await RunAsync(main, "--here", "--json");

        Assert.Equal(0, code);
        Assert.Equal(["in-main"], Names(json));
        Assert.DoesNotContain(" + ", Header(output), StringComparison.Ordinal);
        Assert.DoesNotContain("in-linked", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Here_with_a_runs_root_lists_that_root_only_and_the_header_is_the_bare_pathAsync()
    {
        (string main, string linked) = await NewRepoWithWorktreeAsync();
        AddRun(main, "in-main");
        AddRun(linked, "in-linked");
        string only = Path.Combine(linked, ".lean-worker");

        (int code, string output) = await RunAsync(main, "--here", "--runs-root", only);
        (_, string json) = await RunAsync(main, "--here", "--runs-root", only, "--json");

        Assert.Equal(0, code);
        Assert.Equal(["in-linked"], Names(json));
        Assert.StartsWith("lean-worker status: " + only + ", ", Header(output), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Here_ignores_a_worktree_without_a_lean_worker_and_the_header_has_no_plusAsync()
    {
        (string main, _) = await NewRepoWithWorktreeAsync();
        AddRun(main, "in-main");

        (int code, string output) = await RunAsync(main, "--here");
        (_, string json) = await RunAsync(main, "--here", "--json");

        Assert.Equal(0, code);
        Assert.Equal(["in-main"], Names(json));
        Assert.StartsWith("lean-worker status: " + Path.Combine(main, ".lean-worker") + ", ", Header(output), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Here_outside_a_repository_reads_the_one_root_with_a_bare_headerAsync()
    {
        string plain = _dirs.Create("lw-here-plain");
        AddRun(plain, "beside-caller");

        (int code, string output) = await RunAsync(plain, "--here");
        (_, string json) = await RunAsync(plain, "--here", "--json");

        Assert.Equal(0, code);
        Assert.Equal(["beside-caller"], Names(json));
        Assert.StartsWith("lean-worker status: " + Path.Combine(plain, ".lean-worker") + ", ", Header(output), StringComparison.Ordinal);
    }

    private static string Abs(string name) => Path.Combine(Path.GetTempPath(), name);

    private static string Record(string path, params string[] more) =>
        string.Concat(new[] { "worktree " + path }.Concat(more).Select(f => f + "\0")) + "\0";

    [Fact]
    public void Worktrees_lists_every_normal_record_in_order()
    {
        string listing = Record(Abs("a"), "HEAD 1111", "branch refs/heads/main") + Record(Abs("b"), "HEAD 2222", "detached");

        Assert.Equal([Abs("a"), Abs("b")], StatusScope.Worktrees(listing));
    }

    [Fact]
    public void Worktrees_leaves_out_a_bare_record()
    {
        string listing = Record(Abs("bare"), "bare") + Record(Abs("b"), "HEAD 2222", "detached");

        Assert.Equal([Abs("b")], StatusScope.Worktrees(listing));
    }

    [Fact]
    public void Worktrees_leaves_out_a_prunable_record()
    {
        string listing = Record(Abs("a"), "HEAD 1111", "branch refs/heads/main") + Record(Abs("gone"), "HEAD 2222", "detached", "prunable gitdir file points to non-existent location");

        Assert.Equal([Abs("a")], StatusScope.Worktrees(listing));
    }

    [Fact]
    public void Worktrees_leaves_out_a_relative_path()
    {
        string listing = Record("relative/dir", "HEAD 1111") + Record(Abs("b"), "HEAD 2222");

        Assert.Equal([Abs("b")], StatusScope.Worktrees(listing));
    }

    [Fact]
    public void Worktrees_keeps_the_last_record_when_the_final_empty_field_is_missing()
    {
        string listing = Record(Abs("a"), "HEAD 1111") + "worktree " + Abs("b") + "\0HEAD 2222";

        Assert.Equal([Abs("a"), Abs("b")], StatusScope.Worktrees(listing));
    }

    [Fact]
    public void Worktrees_of_an_empty_listing_is_empty() => Assert.Empty(StatusScope.Worktrees(string.Empty));
}
