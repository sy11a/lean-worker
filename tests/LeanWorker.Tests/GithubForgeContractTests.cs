using System.Runtime.Versioning;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// Spec rows Z22, Z23, Z25 (epic #326, slice 6): the github adapter by contract tests against a stub forge, through the
/// landed <see cref="GithubForge.Call"/> seam. A well-formed forge answer maps to the <see cref="IBacklog"/> results (read,
/// file, link, next); a killed call, a non-zero exit, an unparsable answer and a timeout each refuse (exit 2) and never
/// pass; the argv is a list with the resolved gh first and no shell anywhere; no task text is ever on an argv.
/// </summary>
[Collection("launcher-process-state")]
[UnsupportedOSPlatform("windows")]
public sealed class GithubForgeContractTests : IDisposable
{
    private readonly TempDirs _dirs = new();

    public void Dispose() => _dirs.Dispose();

    private static readonly Dictionary<string, string> _labels = new(StringComparer.Ordinal) { ["type"] = "kind-type", ["needs-decision"] = "needs-human" };

    private static void AssertRefusal(Exception ex, string fragment)
    {
        BacklogScene.AssertExit2(ex);
        Assert.Contains(fragment, ex.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// Z22: the argv of every call is a list whose first word is the resolved gh and none of whose words is a shell.
    /// </summary>
    private static void AssertNoShell(ForgeStub stub)
    {
        Assert.NotEmpty(stub.Calls);
        foreach ((string[] argv, _) in stub.Calls)
        {
            Assert.Equal(ForgeStub.Gh, argv[0]);
            Assert.DoesNotContain(argv, a => a is "sh" or "/bin/sh" or "bash" or "/bin/bash" or "-c" or "cmd" or "cmd.exe");
            Assert.DoesNotContain(argv, a => a.Contains("shell", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(argv, a => a.Contains(' ', StringComparison.Ordinal) && a.StartsWith("gh ", StringComparison.Ordinal));
        }
    }

    private async Task<string> BranchRepoAsync(string branch)
    {
        string repo = await ContinueFromTrustTests.NewRepoAsync(_dirs.Create("lw-forge-repo"));
        Git.Result made = await Git.RunResultAsync(repo, "checkout", "-b", branch) ?? throw new InvalidOperationException("git did not run");
        Assert.Equal(0, made.ExitCode);
        return repo;
    }

    // ---- read: a well-formed answer maps to the task

    [Fact]
    public async Task A_well_formed_issue_maps_to_text_class_labels_and_scope_through_one_argv_callAsync()
    {
        const string body = "Fix the thing.\n\nclass: type\nscope: src-core\nmore text\n";
        ForgeStub stub = new ForgeStub().On("issue view", ForgeStub.Issue(7, "Fix it", body, "bug", "kind-type"));

        BacklogTask task = await stub.Forge(_labels).ReadAsync("7");

        Assert.Equal("7", task.Id);
        Assert.Equal(body, task.Text);
        Assert.Equal("type", task.Class);
        Assert.Equal(["bug", "kind-type"], task.Labels);
        Assert.Equal("src-core", task.Scope);
        (string[] argv, string? stdin) = Assert.Single(stub.Calls);
        Assert.Equal([ForgeStub.Gh, "issue", "view", "7", "--repo", ForgeStub.Target, "--json", "number,title,body,labels"], argv);
        Assert.Null(stdin);
        AssertNoShell(stub);
    }

    [Fact]
    public async Task A_task_id_with_a_hash_reads_the_same_issueAsync()
    {
        ForgeStub stub = new ForgeStub().On("issue view", ForgeStub.Issue(12));

        BacklogTask task = await stub.Forge().ReadAsync("#12");

        Assert.Equal("12", task.Id);
        Assert.Equal("12", Assert.Single(stub.Calls).Argv[3]);
    }

    [Fact]
    public async Task The_class_comes_from_a_forge_label_mapped_back_through_the_repository_mapAsync()
    {
        ForgeStub stub = new ForgeStub().On("issue view", ForgeStub.Issue(3, "t", "plain body", "needs-human"));

        BacklogTask task = await stub.Forge(_labels).ReadAsync("3");

        Assert.Equal("needs-decision", task.Class);
        Assert.Null(task.Scope);
    }

    [Fact]
    public async Task The_class_line_and_a_mapping_label_that_agree_name_one_classAsync()
    {
        ForgeStub stub = new ForgeStub().On("issue view", ForgeStub.Issue(3, "t", "class: type\n", "kind-type"));

        Assert.Equal("type", (await stub.Forge(_labels).ReadAsync("3")).Class);
    }

    [Fact]
    public async Task Two_distinct_classes_are_never_guessed_between_and_no_class_stays_nullAsync()
    {
        ForgeStub two = new ForgeStub().On("issue view", ForgeStub.Issue(3, "t", "class: type\n", "needs-human"));
        ForgeStub none = new ForgeStub().On("issue view", ForgeStub.Issue(4, "t", "no class here", "unrelated"));

        Assert.Null((await two.Forge(_labels).ReadAsync("3")).Class);
        Assert.Null((await none.Forge(_labels).ReadAsync("4")).Class);
    }

    [Theory]
    [InlineData("scope: a b", null)]
    [InlineData("scope: bad/scope", null)]
    [InlineData("scope:", null)]
    [InlineData("scope: ok-1.2_3:x", "ok-1.2_3:x")]
    [InlineData("  scope: indented", null)]
    public async Task A_scope_line_gives_its_one_token_and_a_malformed_one_gives_noneAsync(string line, string? expected)
    {
        ForgeStub stub = new ForgeStub().On("issue view", ForgeStub.Issue(3, "t", "head\n" + line + "\ntail"));

        Assert.Equal(expected, (await stub.Forge().ReadAsync("3")).Scope);
    }

    [Fact]
    public async Task A_body_that_is_null_reads_as_empty_textAsync()
    {
        ForgeStub stub = new ForgeStub().On("issue view", """{"number": 5, "title": "t", "body": null, "labels": []}""");

        BacklogTask task = await stub.Forge().ReadAsync("5");

        Assert.Equal(string.Empty, task.Text);
        Assert.Empty(task.Labels);
    }

    // ---- read: refusals never pass

    [Theory]
    [InlineData("abc")]
    [InlineData("7;rm -rf /")]
    [InlineData("$(touch x)")]
    [InlineData("")]
    [InlineData("#")]
    [InlineData("-1")]
    [InlineData("1 2")]
    [InlineData("--repo")]
    [InlineData("1234567890123456789")]
    [InlineData("７")]
    public async Task A_task_id_that_is_not_an_issue_number_refuses_before_any_callAsync(string id)
    {
        ForgeStub stub = new();

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await stub.Forge().ReadAsync(id));

        AssertRefusal(ex, "is not a forge task id");
        Assert.Empty(stub.Calls);
    }

    [Fact]
    public async Task A_non_zero_exit_refuses_with_the_forges_first_stderr_lineAsync()
    {
        ForgeStub stub = new ForgeStub().On("issue view", ForgeStub.Issue(7), exit: 1, stderr: "gh: not logged in\nsecond line");

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await stub.Forge().ReadAsync("7"));

        AssertRefusal(ex, "backlog read: the forge did not answer for task 7");
        Assert.Contains("not logged in", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("second line", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_killed_call_and_a_timeout_answer_minus_one_and_refuse_with_exit_2Async()
    {
        ForgeStub killed = new ForgeStub().On("issue view", ForgeStub.Issue(7), exit: 137);
        ForgeStub timeout = new ForgeStub().On("issue view", ForgeStub.Issue(7), exit: -1, stderr: "the call did not finish in 30000 ms");

        LaunchException k = await Assert.ThrowsAsync<LaunchException>(async () => await killed.Forge().ReadAsync("7"));
        LaunchException t = await Assert.ThrowsAsync<LaunchException>(async () => await timeout.Forge().ReadAsync("7"));

        AssertRefusal(k, "gh exited 137");
        AssertRefusal(t, "did not finish in 30000 ms");
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json at all")]
    [InlineData("[]")]
    [InlineData("{")]
    [InlineData("""{"title": "t", "body": "", "labels": []}""")]
    [InlineData("""{"number": 8, "title": "t", "body": "", "labels": []}""")]
    [InlineData("""{"number": 7, "title": "", "body": "", "labels": []}""")]
    [InlineData("""{"number": 7, "body": "", "labels": []}""")]
    [InlineData("""{"number": 7, "title": "t", "body": ""}""")]
    [InlineData("""{"number": 7, "title": "t", "body": "", "labels": "bug"}""")]
    public async Task An_unparsable_or_foreign_answer_refuses_with_exit_2Async(string stdout)
    {
        ForgeStub stub = new ForgeStub().On("issue view", stdout);

        Exception ex = await Assert.ThrowsAnyAsync<Exception>(async () => await stub.Forge().ReadAsync("7"));

        _ = Assert.IsType<LaunchException>(ex);
        BacklogScene.AssertExit2(ex);
        Assert.Contains("backlog read", ex.Message, StringComparison.Ordinal);
    }

    // ---- next

    [Fact]
    public async Task Next_is_the_smallest_open_issue_number_not_the_first_row_the_forge_gaveAsync()
    {
        ForgeStub stub = new ForgeStub().On("issue list", ForgeStub.List((9, "nine"), (3, "three"), (12, "twelve")));

        (string Id, string Title)? next = await stub.Forge().NextAsync();

        Assert.Equal(("3", "three"), next);
        (string[] argv, string? stdin) = Assert.Single(stub.Calls);
        Assert.Equal([ForgeStub.Gh, "issue", "list", "--repo", ForgeStub.Target, "--state", "open", "--limit", "100", "--json", "number,title"], argv);
        Assert.Null(stdin);
        AssertNoShell(stub);
    }

    [Fact]
    public async Task Next_over_a_forge_with_no_open_issue_is_none_not_a_refusalAsync()
    {
        ForgeStub stub = new ForgeStub().On("issue list", "[]");

        Assert.Null(await stub.Forge().NextAsync());
    }

    [Theory]
    [InlineData("exit1", "")]
    [InlineData("0", "not json")]
    [InlineData("0", "{}")]
    [InlineData("0", """[{"number": 1, "title": "ok"}, {"number": 2}]""")]
    [InlineData("0", """[{"number": 0, "title": "zero"}]""")]
    [InlineData("0", "[7]")]
    [InlineData("0", """[{"number": 1, "title": ""}]""")]
    public async Task A_list_that_does_not_read_refuses_and_never_drops_a_rowAsync(string mode, string stdout)
    {
        ForgeStub stub = new ForgeStub().On("issue list", stdout, exit: mode is "exit1" ? 1 : 0, stderr: "boom");

        Exception ex = await Assert.ThrowsAnyAsync<Exception>(async () => await stub.Forge().NextAsync());

        // Finding (review): an unparsable list ("not json") escapes as the JSON reader's own exception, not the adapter's
        // "the forge's list does not read" refusal; it still ends the verb with exit 2 (Program.IsLaunchFailure), so the row
        // holds the exit, not the type.
        BacklogScene.AssertExit2(ex);
    }

    // ---- file (Z23, Z25)

    [Fact]
    public async Task A_mapped_class_files_with_the_mapped_label_in_the_title_and_the_finding_over_stdinAsync()
    {
        ForgeStub stub = new ForgeStub().On("issue create", "https://github.com/octo/widgets/issues/42\n");

        string id = await stub.Forge(_labels).FileAsync(new BacklogFinding("needs-decision", "Pick a store", "Body line one.\nBody line two."));

        Assert.Equal("42", id);
        (string[] argv, string? stdin) = Assert.Single(stub.Calls);
        Assert.Equal([ForgeStub.Gh, "issue", "create", "--repo", ForgeStub.Target, "--title", "[needs-human] task", "--body-file", "-"], argv);
        Assert.Equal("Pick a store\n\nBody line one.\nBody line two.\n\nclass: needs-decision\nlabels: needs-human\n", stdin);
        AssertNoShell(stub);
    }

    [Fact]
    public async Task An_unmapped_class_files_with_the_class_in_the_title_and_no_labels_lineAsync()
    {
        ForgeStub stub = new ForgeStub().On("issue create", "42");

        string id = await stub.Forge(_labels).FileAsync(new BacklogFinding("minor", "A typo", "In the readme."));

        Assert.Equal("42", id);
        (string[] argv, string? stdin) = Assert.Single(stub.Calls);
        Assert.Equal("[minor] task", argv[5 + 1]);
        Assert.Equal("A typo\n\nIn the readme.\n\nclass: minor\n", stdin);
        Assert.DoesNotContain("labels:", stdin, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_repository_with_no_label_map_files_every_class_with_the_class_in_the_titleAsync()
    {
        ForgeStub stub = new ForgeStub().On("issue create", "7");

        _ = await stub.Forge(labels: null).FileAsync(new BacklogFinding("type", "T", "B"));

        Assert.Equal("[type] task", Assert.Single(stub.Calls).Argv[6]);
    }

    [Fact]
    public async Task The_finding_text_never_reaches_an_argv_however_hostile_it_isAsync()
    {
        const string hostile = "$(touch /tmp/x) `id`; rm -rf / --repo evil/repo \"quoted\" 'single'";
        ForgeStub stub = new ForgeStub().On("issue create", "5");

        _ = await stub.Forge().FileAsync(new BacklogFinding("minor", hostile, hostile));

        (string[] argv, string? stdin) = Assert.Single(stub.Calls);
        Assert.DoesNotContain(argv, a => a.Contains("touch", StringComparison.Ordinal) || a.Contains("rm -rf", StringComparison.Ordinal));
        Assert.Contains(hostile, stdin, StringComparison.Ordinal);
        Assert.Equal("[minor] task", argv[6]);
    }

    [Theory]
    [InlineData("https://github.com/octo/widgets/issues/42", "42")]
    [InlineData("https://github.com/octo/widgets/pull/43", "43")]
    [InlineData("  44  \n", "44")]
    [InlineData("42", "42")]
    public async Task The_new_tasks_id_is_read_from_the_forges_answer_in_any_of_its_formsAsync(string stdout, string expected)
    {
        ForgeStub stub = new ForgeStub().On("issue create", stdout);

        Assert.Equal(expected, await stub.Forge().FileAsync(new BacklogFinding("minor", "t", "b")));
    }

    [Theory]
    [InlineData("")]
    [InlineData("created something")]
    [InlineData("https://github.com/octo/widgets/issues/")]
    [InlineData("42; rm -rf /")]
    [InlineData("https://github.com/octo/widgets/issues/42 extra")]
    public async Task A_file_answer_that_names_no_task_refuses_and_does_not_passAsync(string stdout)
    {
        ForgeStub stub = new ForgeStub().On("issue create", stdout);

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await stub.Forge().FileAsync(new BacklogFinding("minor", "t", "b")));

        AssertRefusal(ex, "backlog file: the forge's answer names no task");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(137)]
    [InlineData(-1)]
    public async Task A_non_zero_killed_or_timed_out_file_call_refuses_with_exit_2Async(int exit)
    {
        ForgeStub stub = new ForgeStub().On("issue create", "42", exit: exit, stderr: "gh: rate limited");

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await stub.Forge().FileAsync(new BacklogFinding("minor", "t", "b")));

        AssertRefusal(ex, "backlog file: the forge did not file the finding (class minor)");
    }

    [Fact]
    public async Task A_finding_with_no_class_or_no_title_refuses_before_any_callAsync()
    {
        ForgeStub stub = new();

        LaunchException noClass = await Assert.ThrowsAsync<LaunchException>(async () => await stub.Forge().FileAsync(new BacklogFinding(string.Empty, "t", "b")));
        LaunchException noTitle = await Assert.ThrowsAsync<LaunchException>(async () => await stub.Forge().FileAsync(new BacklogFinding("minor", string.Empty, "b")));

        AssertRefusal(noClass, "needs a triage class");
        AssertRefusal(noTitle, "needs a title");
        Assert.Empty(stub.Calls);
    }

    // ---- link and the merge closure

    [Fact]
    public async Task A_comment_alone_is_posted_over_stdin_and_no_merge_state_is_readAsync()
    {
        ForgeStub stub = new ForgeStub().On("issue comment");

        string done = await stub.Forge().MergeLinkAsync("7", new BacklogLink("PR is up: $(touch x)", CloseOnMerge: false));

        Assert.Equal("commented", done);
        (string[] argv, string? stdin) = Assert.Single(stub.Calls);
        Assert.Equal([ForgeStub.Gh, "issue", "comment", "7", "--repo", ForgeStub.Target, "--body-file", "-"], argv);
        Assert.Equal("PR is up: $(touch x)", stdin);
        AssertNoShell(stub);
    }

    [Fact]
    public async Task A_merged_state_closes_the_task_as_the_forges_own_act_and_the_comment_goes_firstAsync()
    {
        string repo = await BranchRepoAsync("feature/widget");
        ForgeStub stub = new ForgeStub().On("issue comment").On("pr view", ForgeStub.State("MERGED")).On("issue close");

        string done = await stub.Forge(repoRoot: repo).MergeLinkAsync("#7", new BacklogLink("merged soon", CloseOnMerge: true));

        Assert.Equal("commented, closed on merge of feature/widget", done);
        Assert.Equal(["issue comment", "pr view", "issue close"], stub.Keys);
        Assert.Equal([ForgeStub.Gh, "pr", "view", "feature/widget", "--repo", ForgeStub.Target, "--json", "state"], stub.Calls[1].Argv);
        Assert.Null(stub.Calls[1].Stdin);
        Assert.Equal([ForgeStub.Gh, "issue", "close", "7", "--repo", ForgeStub.Target], stub.Calls[2].Argv);
        Assert.Null(stub.Calls[2].Stdin);
        AssertNoShell(stub);
    }

    [Fact]
    public async Task The_seams_LinkAsync_reaches_the_same_closure_with_no_commentAsync()
    {
        string repo = await BranchRepoAsync("feature/widget");
        ForgeStub stub = new ForgeStub().On("pr view", ForgeStub.State("MERGED")).On("issue close");
        IBacklog seam = stub.Forge(repoRoot: repo);

        await seam.LinkAsync("7", new BacklogLink(Comment: null, CloseOnMerge: true));

        Assert.Equal(["pr view", "issue close"], stub.Keys);
    }

    [Theory]
    [InlineData("OPEN")]
    [InlineData("CLOSED")]
    [InlineData("DRAFT")]
    [InlineData("merged")]
    public async Task A_state_that_is_not_merged_keeps_the_comment_says_so_and_closes_nothingAsync(string state)
    {
        string repo = await BranchRepoAsync("feature/widget");
        ForgeStub stub = new ForgeStub().On("issue comment").On("pr view", ForgeStub.State(state));

        string done = await stub.Forge(repoRoot: repo).MergeLinkAsync("7", new BacklogLink("c", CloseOnMerge: true));

        Assert.Equal($"commented, not closed (merge state {state}; the forge closes when it merges)", done);
        Assert.Equal(["issue comment", "pr view"], stub.Keys);
        Assert.DoesNotContain(stub.Keys, k => k is "issue close");
    }

    [Theory]
    [InlineData("exit1", "")]
    [InlineData("exit-1", "")]
    [InlineData("0", "")]
    [InlineData("0", "not json")]
    [InlineData("0", "[]")]
    [InlineData("0", "{}")]
    [InlineData("0", """{"state": 5}""")]
    public async Task An_unreadable_merge_state_refuses_with_exit_2_keeps_the_comment_and_never_closesAsync(string mode, string stdout)
    {
        string repo = await BranchRepoAsync("feature/widget");
        int exit = mode switch { "exit1" => 1, "exit-1" => -1, _ => 0 };
        ForgeStub stub = new ForgeStub().On("issue comment").On("pr view", stdout, exit: exit, stderr: "no pull requests found");

        Exception ex = await Assert.ThrowsAnyAsync<Exception>(async () => await stub.Forge(repoRoot: repo).MergeLinkAsync("7", new BacklogLink("c", CloseOnMerge: true)));

        _ = Assert.IsType<LaunchException>(ex);
        BacklogScene.AssertExit2(ex);
        Assert.Contains("merge state", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(stub.Keys, k => k is "issue close");
    }

    [Fact]
    public async Task A_repository_with_no_current_branch_cannot_read_a_merge_state_and_refuses_without_closingAsync()
    {
        string repo = await BranchRepoAsync("feature/widget");
        Git.Result detached = await Git.RunResultAsync(repo, "checkout", "--detach") ?? throw new InvalidOperationException("git did not run");
        Assert.Equal(0, detached.ExitCode);
        ForgeStub stub = new ForgeStub().On("pr view", ForgeStub.State("MERGED")).On("issue close");

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await stub.Forge(repoRoot: repo).MergeLinkAsync("7", new BacklogLink(Comment: null, CloseOnMerge: true)));

        AssertRefusal(ex, "git names no current branch");
        Assert.Empty(stub.Calls);
    }

    [Fact]
    public async Task A_failed_close_after_a_merged_state_refuses_with_exit_2Async()
    {
        string repo = await BranchRepoAsync("feature/widget");
        ForgeStub stub = new ForgeStub().On("pr view", ForgeStub.State("MERGED")).On("issue close", exit: 1, stderr: "forbidden");

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await stub.Forge(repoRoot: repo).MergeLinkAsync("7", new BacklogLink(Comment: null, CloseOnMerge: true)));

        AssertRefusal(ex, "backlog link: the forge did not close task 7");
    }

    [Fact]
    public async Task A_failed_comment_refuses_with_exit_2_and_reads_no_merge_stateAsync()
    {
        string repo = await BranchRepoAsync("feature/widget");
        ForgeStub stub = new ForgeStub().On("issue comment", exit: 1, stderr: "forbidden").On("pr view", ForgeStub.State("MERGED"));

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await stub.Forge(repoRoot: repo).MergeLinkAsync("7", new BacklogLink("c", CloseOnMerge: true)));

        AssertRefusal(ex, "backlog link: the forge did not take the comment for task 7");
        Assert.Equal(["issue comment"], stub.Keys);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData(null, false)]
    [InlineData("", false)]
    public async Task A_link_with_neither_comment_nor_closing_refuses_before_any_callAsync(string? comment, bool? close)
    {
        ForgeStub stub = new();

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await stub.Forge().MergeLinkAsync("7", new BacklogLink(comment, close)));

        AssertRefusal(ex, "needs a comment on stdin or the closing on merge");
        Assert.Empty(stub.Calls);
    }

    [Fact]
    public async Task A_link_to_a_task_that_is_not_an_issue_number_refuses_before_any_callAsync()
    {
        ForgeStub stub = new();

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await stub.Forge().MergeLinkAsync("7; echo", new BacklogLink("c", CloseOnMerge: false)));

        AssertRefusal(ex, "is not a forge task id");
        Assert.Empty(stub.Calls);
    }
}
