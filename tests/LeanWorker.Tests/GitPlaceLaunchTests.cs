using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// #243, #358 through whole launches that wrap up on the context line (lean mode, one step over the 40 % line): git
/// failing is not "outside git". A repository git cannot read (a broken <c>gitdir:</c> file, a corrupt config) records
/// <c>git_metadata_verified: false</c>, offers no <c>continue:</c> line, and <c>--continue-from</c> of that run is
/// refused; a non-git workspace where the worker creates a (non-empty) <c>.git</c>, or makes the root a bare-style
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

    private static string ContinueLine(string runDir) => "\ncontinue: --continue-from \"" + Path.GetFullPath(runDir) + "\" (fresh worker";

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

    [Theory]
    [InlineData("a broken gitdir: file")]
    [InlineData("a corrupt config")]
    public async Task A_repository_git_cannot_read_is_unverified_offers_no_continue_line_and_its_continuation_is_refusedAsync(string how)
    {
        (string repo, string root) = await NewRepoAsync();
        await BreakAsync(repo, how);

        (_, string stdout, JsonObject s) = await WrapUpAsync(root, repo);
        string runDir = RunAsyncGolden.RunDirFrom(stdout);

        Assert.False(s["git_metadata_verified"]!.GetValue<bool>(), s.ToJsonString());
        Assert.DoesNotContain("continue:", stdout, StringComparison.Ordinal);

        string marker = Path.Combine(_dirs.Create("lw-gpl-marker"), "worker-ran");
        (int code, string again) = await RunAsyncGolden.RunAsync(root, RunAsyncGolden.Worker("touch '" + marker + "'"), ContinuingIn(repo, runDir));

        Assert.Equal(1, code);
        Assert.Contains("continue: refused:", again, StringComparison.Ordinal);
        Assert.Contains("git metadata not verified", again, StringComparison.Ordinal);
        Assert.False(File.Exists(marker), "the worker ran although the continuation was refused");
    }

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
        (int code, string again) = await RunAsyncGolden.RunAsync(root, RunAsyncGolden.Worker("touch '" + marker + "'"), ContinuingIn(workspace, runDir));

        Assert.Equal(1, code);
        Assert.Contains("continue: refused:", again, StringComparison.Ordinal);
        Assert.Contains("git metadata not verified", again, StringComparison.Ordinal);
        Assert.False(File.Exists(marker), "the worker ran although the continuation was refused");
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
