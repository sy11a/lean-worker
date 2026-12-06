using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// #243, #358 through whole launches that wrap up on the context line (lean mode, one step over the 40 % line): git
/// failing is not "outside git". A repository git cannot read (a broken <c>gitdir:</c> file, a corrupt config) is, since
/// #376, refused at the launch (exit 2, before any worker or run), a <c>--task</c> launch and <c>--continue-from</c> alike;
/// a non-git workspace where the worker creates a (non-empty) <c>.git</c>, or makes the root a bare-style
/// repository (<c>HEAD</c>, <c>objects/</c>, <c>refs/</c>), withholds the line with a note and records false; a non-git
/// workspace with nothing of git, or only an empty <c>.git</c> folder, offers the line, leaves the field out, and its
/// continuation is accepted; a normal
/// repository is unchanged (true, the line offered). The launcher's working directory is the workspace (set in the
/// options hook, after <see cref="RunAsyncGolden.RunAsync"/> moved it), so a task anchor git cannot resolve falls back
/// to it.
/// </summary>
[Collection("launcher-process-state")]
[UnsupportedOSPlatform("windows")]
public sealed class GitPlaceLaunchTests : IDisposable
{
    private const string GitEntryAppeared = "git: a .git entry appeared in the workspace (or a folder above it) during the run; its git metadata is not verified";

    /// <summary>
    /// One main-chain step of 90,000 input tokens of claude-haiku-4-5 (over the 40 % line), then a success result.
    /// </summary>
    private const string LineStream =
        "printf '%s\\n' '{\"type\":\"assistant\",\"message\":{\"id\":\"m1\",\"model\":\"claude-haiku-4-5\",\"usage\":{\"input_tokens\":90000,\"output_tokens\":1000}}}'\n" +
        RunAsyncGolden.SuccessStream;

    private readonly TempDirs _dirs = new();

    public void Dispose() => _dirs.Dispose();

    private static async Task GitAsync(string dir, params string[] args)
    {
        Git.Result result = await Git.RunResultAsync(dir, args) ?? throw new InvalidOperationException("git did not run");
        Assert.True(result.ExitCode is 0, $"git {string.Join(' ', args)} failed: {result.Stderr}");
    }

    /// <summary>
    /// The options hook of a wrap-up run in <paramref name="workspace"/> (the launcher's working directory).
    /// </summary>
    private static Action<Options> WrapUpIn(string workspace)
    {
        return o =>
        {
            Directory.SetCurrentDirectory(workspace);
            o.Mode = "lean";
        };
    }

    /// <summary>
    /// The options hook of a continuation of <paramref name="runDir"/> run in <paramref name="workspace"/>.
    /// </summary>
    private static Action<Options> ContinuingIn(string workspace, string runDir)
    {
        return o =>
        {
            Directory.SetCurrentDirectory(workspace);
            o.TaskFile = null;
            o.ContinueFrom = runDir;
        };
    }

    /// <summary>
    /// #374 n1: the run is in the run index of the launch (its own state folder) under its runs root, so the line names
    /// its run id, not its path.
    /// </summary>
    private static string ContinueLine(string runDir) => "\ncontinue: --continue-from \"" + Path.GetFileName(Path.GetFullPath(runDir)) + "\" (fresh worker";

    private static async Task<(int Code, string Stdout, JsonObject Summary)> WrapUpAsync(string root, string workspace, string worker = "true")
    {
        (int code, string stdout) = await RunAsyncGolden.RunAsync(root, worker + "\n" + LineStream, WrapUpIn(workspace));
        JsonObject s = RunAsyncGolden.Summary(RunAsyncGolden.RunDirFrom(stdout));
        Assert.True(s["wrapped_up"]!.GetValue<bool>(), s.ToJsonString());
        return (code, stdout, s);
    }

    /// <summary>
    /// A git repository (one commit) in a temp folder, with its runs root in <c>.lean-worker</c>.
    /// </summary>
    private async Task<(string Repo, string Root)> NewRepoAsync()
    {
        string repo = Path.Combine(_dirs.Create("lw-gpl"), "repo");
        _ = Directory.CreateDirectory(repo);
        await GitAsync(repo, "init", "-b", "main");
        await File.WriteAllTextAsync(Path.Combine(repo, "README.md"), "base\n", TestContext.Current.CancellationToken);
        await GitAsync(repo, "add", "--", "README.md");
        await GitAsync(repo, "-c", "user.name=T", "-c", "user.email=t@example.com", "-c", "commit.gpgsign=false", "commit", "-m", "base");
        string root = Path.Combine(repo, ".lean-worker");
        _ = Directory.CreateDirectory(root);
        await File.WriteAllTextAsync(Path.Combine(root, "task.md"), "do nothing", TestContext.Current.CancellationToken);
        return (repo, root);
    }

    /// <summary>
    /// The repository broken so git cannot read it: its <c>.git</c> folder replaced by a <c>gitdir:</c> file that leads
    /// nowhere, or its config made unparsable. Asserts git now fails there.
    /// </summary>
    private static async Task BreakAsync(string repo, string how)
    {
        string dotGit = Path.Combine(repo, ".git");
        if (how is "a broken gitdir: file")
        {
            Directory.Delete(dotGit, recursive: true);
            await File.WriteAllTextAsync(dotGit, "gitdir: " + Path.Combine(Path.GetDirectoryName(repo)!, "nowhere", ".git") + "\n", TestContext.Current.CancellationToken);
        }
        else
        {
            await File.WriteAllTextAsync(Path.Combine(dotGit, "config"), "[core\n\tbare = \n[[[\n", TestContext.Current.CancellationToken);
        }

        Git.Result? probe = await Git.RunUntranslatedResultAsync(repo, "rev-parse", "--show-toplevel");
        Assert.NotNull(probe);
        Assert.NotEqual(0, probe.ExitCode);
    }

    /// <summary>
    /// #376: a repository git cannot read is no longer launched in as an unverified run: a <c>--task</c> launch from it is
    /// refused (exit 2, the whole message) before any worker or run, and so is the continuation of a run made there while
    /// it was readable (#373 fix round 1, Minor 2: exit 2 before the #114 check). The unknown verdict itself is
    /// <see cref="GitPlacesTests.Classify_follows_the_rule"/>'s; that a run left unverified offers no line and is not
    /// continued is <see cref="A_non_git_workspace_the_worker_makes_a_bare_style_repository_offers_no_line_records_false_and_its_continuation_is_refusedAsync"/>'s
    /// and <see cref="TaskRootLaunchTests"/>'s.
    /// </summary>
    [Theory]
    [InlineData("a broken gitdir: file")]
    [InlineData("a corrupt config")]
    public async Task A_repository_git_cannot_read_refuses_the_task_launch_and_the_continuation_before_any_workerAsync(string how)
    {
        (string repo, string root) = await NewRepoAsync();
        (_, string stdout, JsonObject s) = await WrapUpAsync(root, repo);
        string runDir = RunAsyncGolden.RunDirFrom(stdout);
        Assert.True(s["git_metadata_verified"]!.GetValue<bool>(), s.ToJsonString());
        await BreakAsync(repo, how);

        string marker = Path.Combine(_dirs.Create("lw-gpl-marker"), "worker-ran");
        LaunchException task = await Assert.ThrowsAsync<LaunchException>(async () =>
            await RunAsyncGolden.RunAsync(root, RunAsyncGolden.Worker("touch '" + marker + "'"), WrapUpIn(repo)));
        LaunchException continued = await Assert.ThrowsAsync<LaunchException>(async () =>
            await RunAsyncGolden.RunAsync(root, RunAsyncGolden.Worker("touch '" + marker + "'"), ContinuingIn(repo, runDir)));

        Assert.Equal(TaskRootTests.UnknownVerdict(TaskRootTests.CwdWhat, ResolvedPath.Of(repo)), task.Message);
        Assert.Equal(UnknownCwd(repo), continued.Message);
        Assert.False(File.Exists(marker), "the worker ran although the launch was refused");
        Assert.Equal([runDir], Directory.GetDirectories(Path.Combine(root, "runs")));
        _ = Assert.Single(await File.ReadAllLinesAsync(Path.Combine(root, "runs.jsonl"), TestContext.Current.CancellationToken));
    }

    /// <summary>
    /// #373 fix round 1: the refusal of a continuation launched from a working directory whose git verdict is unknown.
    /// </summary>
    private static string UnknownCwd(string cwd) => ContinueRootTests.UnknownVerdict("the launcher's working directory", ResolvedPath.Of(cwd));

    [Fact]
    public async Task A_non_git_workspace_where_the_worker_creates_dot_git_withholds_the_line_with_a_note_and_records_falseAsync()
    {
        string workspace = _dirs.Create("lw-gpl-ws");
        string root = _dirs.NewRoot();
        Assert.DoesNotContain(GitPlaces.Entries(workspace)!, e => e.StartsWith(workspace, StringComparison.Ordinal));

        // A non-empty .git: an empty real .git folder is no marker (see the empty-.git case below).
        (_, string stdout, JsonObject s) = await WrapUpAsync(root, workspace, "mkdir -p '" + Path.Combine(workspace, ".git", "objects") + "'");

        Assert.True(Directory.Exists(Path.Combine(workspace, ".git")), "the worker did not create .git");
        Assert.DoesNotContain("continue:", stdout, StringComparison.Ordinal);
        Assert.Contains(GitEntryAppeared, RunAsyncGolden.Notes_(s), StringComparer.Ordinal);
        Assert.False(s["git_metadata_verified"]!.GetValue<bool>(), s.ToJsonString());
    }

    /// <summary>
    /// The worker makes the workspace root a bare-style repository without any <c>.git</c> (<c>HEAD</c>, <c>objects/</c>,
    /// <c>refs/</c>): no <c>continue:</c> line, the note, <c>git_metadata_verified: false</c>, and the continuation of that
    /// run is refused before its worker starts.
    /// </summary>
    [Fact]
    public async Task A_non_git_workspace_the_worker_makes_a_bare_style_repository_offers_no_line_records_false_and_its_continuation_is_refusedAsync()
    {
        string workspace = _dirs.Create("lw-gpl-ws");
        string root = _dirs.NewRoot();
        Assert.DoesNotContain(GitPlaces.Entries(workspace)!, e => e.StartsWith(workspace, StringComparison.Ordinal));
        string worker =
            "printf 'ref: refs/heads/main\\n' > '" + Path.Combine(workspace, "HEAD") + "'\n" +
            "mkdir -p '" + Path.Combine(workspace, "objects") + "' '" + Path.Combine(workspace, "refs", "heads") + "'";

        (_, string stdout, JsonObject s) = await WrapUpAsync(root, workspace, worker);
        string runDir = RunAsyncGolden.RunDirFrom(stdout);

        Assert.True(File.Exists(Path.Combine(workspace, "HEAD")), "the worker did not write HEAD");
        Assert.True(Directory.Exists(Path.Combine(workspace, "objects")) && Directory.Exists(Path.Combine(workspace, "refs")), "the worker did not create objects/ and refs/");
        Assert.False(Path.Exists(Path.Combine(workspace, ".git")), "a .git exists: this case is about a repository without one");
        Assert.DoesNotContain("continue:", stdout, StringComparison.Ordinal);
        Assert.Contains(GitEntryAppeared, RunAsyncGolden.Notes_(s), StringComparer.Ordinal);
        Assert.False(s["git_metadata_verified"]!.GetValue<bool>(), s.ToJsonString());

        string marker = Path.Combine(_dirs.Create("lw-gpl-marker"), "worker-ran");
        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () =>
            await RunAsyncGolden.RunAsync(root, RunAsyncGolden.Worker("touch '" + marker + "'"), ContinuingIn(workspace, runDir)));

        // #373 fix round 1 (Minor 2): the working directory is now a bare-style repository, git's verdict on it unknown:
        // exit 2 before the #114 check (which refused it with exit 1 before).
        Assert.Equal(UnknownCwd(workspace), ex.Message);
        Assert.False(File.Exists(marker), "the worker ran although the continuation was refused");
        Assert.Equal([runDir], Directory.GetDirectories(Path.Combine(root, "runs")));
    }

    /// <summary>
    /// A workspace holding only an empty <c>.git</c> folder (what the v2 sandbox's mask leaves behind): it is no marker,
    /// so the run offers the line, leaves the field out, and its continuation is accepted.
    /// </summary>
    [Fact]
    public async Task A_workspace_with_only_an_empty_dot_git_folder_offers_the_line_and_is_continuedAsync()
    {
        string workspace = _dirs.Create("lw-gpl-ws");
        string root = _dirs.NewRoot();
        string dotGit = Path.Combine(workspace, ".git");
        _ = Directory.CreateDirectory(dotGit);
        Assert.Equal(GitPlace.Outside, GitPlaces.Classify(await Git.RunUntranslatedResultAsync(workspace, "rev-parse", "--show-toplevel"), GitPlaces.Entries(workspace), workspace));

        (int first, string stdout, JsonObject s) = await WrapUpAsync(root, workspace);
        string runDir = RunAsyncGolden.RunDirFrom(stdout);

        Assert.True(Directory.Exists(dotGit) && !Directory.EnumerateFileSystemEntries(dotGit).Any(), "the empty .git folder changed");
        Assert.Equal(3, first);
        Assert.Contains(ContinueLine(runDir), stdout, StringComparison.Ordinal);
        Assert.False(s.ContainsKey("git_metadata_verified"), s.ToJsonString());
        Assert.DoesNotContain(GitEntryAppeared, RunAsyncGolden.Notes_(s), StringComparer.Ordinal);

        string marker = Path.Combine(_dirs.Create("lw-gpl-marker"), "worker-ran");
        (int code, string again) = await RunAsyncGolden.RunAsync(root, RunAsyncGolden.Worker("touch '" + marker + "'"), ContinuingIn(workspace, runDir));

        Assert.DoesNotContain("continue: refused:", again, StringComparison.Ordinal);
        Assert.Equal(0, code);
        Assert.True(File.Exists(marker), "the worker did not run");
        Assert.NotNull(RunAsyncGolden.Summary(RunAsyncGolden.RunDirFrom(again))["continuesFrom"]);
    }

    [Fact]
    public async Task A_non_git_workspace_with_nothing_of_git_offers_the_line_leaves_the_field_out_and_is_continuedAsync()
    {
        string workspace = _dirs.Create("lw-gpl-ws");
        string root = _dirs.NewRoot();
        Assert.Equal(GitPlace.Outside, GitPlaces.Classify(await Git.RunUntranslatedResultAsync(workspace, "rev-parse", "--show-toplevel"), GitPlaces.Entries(workspace), workspace));

        (int first, string stdout, JsonObject s) = await WrapUpAsync(root, workspace);
        string runDir = RunAsyncGolden.RunDirFrom(stdout);

        Assert.Equal(3, first);
        Assert.Contains(ContinueLine(runDir), stdout, StringComparison.Ordinal);
        Assert.False(s.ContainsKey("git_metadata_verified"), s.ToJsonString());
        Assert.DoesNotContain(GitEntryAppeared, RunAsyncGolden.Notes_(s), StringComparer.Ordinal);

        string marker = Path.Combine(_dirs.Create("lw-gpl-marker"), "worker-ran");
        (int code, string again) = await RunAsyncGolden.RunAsync(root, RunAsyncGolden.Worker("touch '" + marker + "'"), ContinuingIn(workspace, runDir));

        Assert.DoesNotContain("continue: refused:", again, StringComparison.Ordinal);
        Assert.Equal(0, code);
        Assert.True(File.Exists(marker), "the worker did not run");
        Assert.NotNull(RunAsyncGolden.Summary(RunAsyncGolden.RunDirFrom(again))["continuesFrom"]);
    }

    // ---- #357: the escalate: line of a failed run follows the continue: line's rule ----

    private const string Haiku = "anthropic/claude-haiku-4-5";
    private const string Next = "anthropic/claude-sonnet-9-9";
    private const string NoLimit = "anthropic/claude-nolimit-0-0";

    /// <summary>
    /// A failed run (an error result) of the profile "chain" (<paramref name="chain"/>, written to
    /// <paramref name="root"/>'s profiles.json) in <paramref name="workspace"/>, the worker running
    /// <paramref name="worker"/> first.
    /// </summary>
    private static async Task<(string Stdout, string RunDir, JsonObject Summary)> FailedChainRunAsync(string root, string workspace, string[] chain, string worker = "true")
    {
        RunAsyncGolden.WriteProfile(root, "chain", new JsonObject { ["model"] = new JsonArray([.. chain.Select(m => (JsonNode)m)]) });
        (_, string stdout) = await RunAsyncGolden.RunAsync(root, worker + "\n" + RunAsyncGolden.ErrorStream, o =>
        {
            Directory.SetCurrentDirectory(workspace);
            o.Model = null;
            o.Profile = "chain";
        });
        string runDir = RunAsyncGolden.RunDirFrom(stdout);
        JsonObject s = RunAsyncGolden.Summary(runDir);
        Assert.True(s["status"]!.GetValue<string>() is not ("success" or "wrapped-up"), s.ToJsonString());
        Assert.False(s["wrapped_up"]!.GetValue<bool>(), s.ToJsonString());
        return (stdout, runDir, s);
    }

    private static string EscalateLine(string runDir, string next) =>
        "\nescalate: --continue-from \"" + Path.GetFileName(Path.GetFullPath(runDir)) + "\" --model " + next + " (next in the profile's chain";

    private static JsonObject LastLedgerRow(string root) =>
        JsonNode.Parse(File.ReadAllLines(Path.Combine(root, "runs.jsonl"))[^1])!.AsObject();

    private static void AssertNoInvitation(string stdout, JsonObject s, string root)
    {
        Assert.DoesNotContain("escalate:", stdout, StringComparison.Ordinal);
        Assert.DoesNotContain("continue:", stdout, StringComparison.Ordinal);
        Assert.Null(s["escalate_to"]);
        Assert.Null(LastLedgerRow(root)["escalate_to"]);
    }

    [Fact]
    public async Task A_failed_run_outside_git_offers_the_escalate_line_and_escalate_to_when_the_chain_has_a_next_modelAsync()
    {
        string workspace = _dirs.Create("lw-gpl-ws");
        string root = _dirs.NewRoot();
        Assert.Equal(GitPlace.Outside, GitPlaces.Classify(await Git.RunUntranslatedResultAsync(workspace, "rev-parse", "--show-toplevel"), GitPlaces.Entries(workspace), workspace));

        (string stdout, string runDir, JsonObject s) = await FailedChainRunAsync(root, workspace, [Haiku, Next]);

        Assert.False(s.ContainsKey("git_metadata_verified"), s.ToJsonString());
        Assert.Contains(EscalateLine(runDir, Next), stdout, StringComparison.Ordinal);
        Assert.DoesNotContain("continue:", stdout, StringComparison.Ordinal);
        Assert.Equal(Next, s["escalate_to"]!.GetValue<string>());
        Assert.Equal(Next, LastLedgerRow(root)["escalate_to"]!.GetValue<string>());
    }

    /// <summary>
    /// #376: a chain launch (a next model in the chain) from a repository git cannot read is refused (exit 2, the whole
    /// message) before any worker: no run, no ledger row, so nothing that could carry a <c>continue:</c> or
    /// <c>escalate:</c> line or an <c>escalate_to</c>. A failed run that does end unverified offers neither:
    /// <see cref="A_failed_run_outside_git_where_a_git_marker_appears_during_the_run_withholds_both_linesAsync"/>.
    /// </summary>
    [Theory]
    [InlineData("a broken gitdir: file")]
    [InlineData("a corrupt config")]
    public async Task A_chain_launch_whose_git_verdict_is_unknown_is_refused_before_any_run_or_invitationAsync(string how)
    {
        (string repo, string root) = await NewRepoAsync();
        await BreakAsync(repo, how);
        RunAsyncGolden.WriteProfile(root, "chain", new JsonObject { ["model"] = new JsonArray(Haiku, Next) });
        string marker = Path.Combine(_dirs.Create("lw-gpl-marker"), "worker-ran");

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () =>
            await RunAsyncGolden.RunAsync(root, "touch '" + marker + "'\n" + RunAsyncGolden.ErrorStream, o =>
            {
                Directory.SetCurrentDirectory(repo);
                o.Model = null;
                o.Profile = "chain";
            }));

        Assert.Equal(TaskRootTests.UnknownVerdict(TaskRootTests.CwdWhat, ResolvedPath.Of(repo)), ex.Message);
        Assert.False(File.Exists(marker), "the worker ran although the launch was refused");
        Assert.False(Directory.Exists(Path.Combine(root, "runs")), "a run dir was made");
        Assert.False(File.Exists(Path.Combine(root, "runs.jsonl")), "a ledger row was written");
    }

    [Fact]
    public async Task A_failed_run_outside_git_where_a_git_marker_appears_during_the_run_withholds_both_linesAsync()
    {
        string workspace = _dirs.Create("lw-gpl-ws");
        string root = _dirs.NewRoot();

        (string stdout, _, JsonObject s) = await FailedChainRunAsync(root, workspace, [Haiku, Next], "mkdir -p '" + Path.Combine(workspace, ".git", "objects") + "'");

        Assert.True(Directory.Exists(Path.Combine(workspace, ".git", "objects")), "the worker did not create .git");
        Assert.Contains(GitEntryAppeared, RunAsyncGolden.Notes_(s), StringComparer.Ordinal);
        Assert.False(s["git_metadata_verified"]!.GetValue<bool>(), s.ToJsonString());
        AssertNoInvitation(stdout, s, root);
    }

    [Fact]
    public async Task A_failed_run_in_a_clean_repository_offers_the_escalate_line_as_beforeAsync()
    {
        (string repo, string root) = await NewRepoAsync();

        (string stdout, string runDir, JsonObject s) = await FailedChainRunAsync(root, repo, [Haiku, Next]);

        Assert.True(s["git_metadata_verified"]!.GetValue<bool>(), s.ToJsonString());
        Assert.Contains(EscalateLine(runDir, Next), stdout, StringComparison.Ordinal);
        Assert.Equal(Next, s["escalate_to"]!.GetValue<string>());
    }

    /// <summary>
    /// The run's model is the last of its chain (the first, without a context limit, is skipped): no next model, so no
    /// <c>escalate:</c> line and no <c>escalate_to</c>, outside git (offered there otherwise) and inside a clean repository.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_last_model_of_the_chain_never_gets_the_escalate_lineAsync(bool insideGit)
    {
        (string workspace, string root) = insideGit ? await NewRepoAsync() : (_dirs.Create("lw-gpl-ws"), _dirs.NewRoot());

        (string stdout, _, JsonObject s) = await FailedChainRunAsync(root, workspace, [NoLimit, Haiku]);

        Assert.Equal("claude-haiku-4-5", s["model"]!.GetValue<string>());
        Assert.Equal(insideGit ? true : null, s["git_metadata_verified"]?.GetValue<bool>());
        AssertNoInvitation(stdout, s, root);
    }

    [Fact]
    public async Task A_normal_repository_is_unchanged_verified_true_and_the_line_offeredAsync()
    {
        (string repo, string root) = await NewRepoAsync();

        (int code, string stdout, JsonObject s) = await WrapUpAsync(root, repo);

        Assert.Equal(3, code);
        Assert.True(s["git_metadata_verified"]!.GetValue<bool>(), s.ToJsonString());
        Assert.Contains(ContinueLine(RunAsyncGolden.RunDirFrom(stdout)), stdout, StringComparison.Ordinal);
        Assert.DoesNotContain(GitEntryAppeared, RunAsyncGolden.Notes_(s), StringComparer.Ordinal);
    }
}
