using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// #376 fix round 1 through whole launches (<see cref="RunAsyncGolden.RunAsync"/>, the cwd set in the options hook; a
/// refusal is the <see cref="LaunchException"/> the launcher exits 2 on; every launch bounded, so a FIFO read that blocked
/// fails the test): an inbox that is a link refuses with no worker, no run, the FIFO never read; a planted nested
/// repository with a relative task or <c>--continue-from</c> path refuses naming both trees, and so does a worktree of R
/// inside R or a gitlink (fix round 2); an absolute task, an R without a <c>.lean-worker</c> or a worktree outside R
/// launches; a task file that is a link refuses (n1); a relative task naming two files refuses, the same file both ways
/// launches; at run end a link
/// to a folder or a dangling link that appeared in the state folders leaves the run unverified naming it, while a link or a
/// marker there before the run is named and not blamed.
/// </summary>
[Collection("launcher-process-state")]
[UnsupportedOSPlatform("windows")]
public sealed class TaskRootLinkLaunchTests : IDisposable
{
    private const string LineStream =
        "printf '%s\\n' '{\"type\":\"assistant\",\"message\":{\"id\":\"m1\",\"model\":\"claude-haiku-4-5\",\"usage\":{\"input_tokens\":90000,\"output_tokens\":1000}}}'\n" +
        RunAsyncGolden.SuccessStream;

    private static readonly TimeSpan _noHang = TimeSpan.FromSeconds(90);

    private readonly TempDirs _dirs = new();

    public void Dispose() => _dirs.Dispose();

    private static string Q(string s) => ContinueFromRunFilesLaunchTests.Q(s);

    /// <summary>
    /// The launch on a pool thread, bounded: a read that blocked (a FIFO opened synchronously) fails the test instead of
    /// hanging it.
    /// </summary>
    private static async Task<(int Code, string Stdout)> BoundedAsync(Func<Task<(int Code, string Stdout)>> launch)
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        (int Code, string Stdout) result = await Task.Run(launch, token).WaitAsync(_noHang, TimeProvider.System, token);
        return result;
    }

    private static Action<Options> Launching(string cwd, string taskFile)
    {
        return o =>
        {
            Directory.SetCurrentDirectory(cwd);
            o.TaskFile = taskFile;
            o.RunsRoot = null;
        };
    }

    private static async Task<(int Code, string Stdout)> LaunchAsync(string root, string cwd, string taskFile, string shell)
    {
        (int Code, string Stdout) result = await BoundedAsync(async () =>
        {
            (int Code, string Stdout) launched = await RunAsyncGolden.RunAsync(root, RunAsyncGolden.Worker(shell), Launching(cwd, taskFile));
            return launched;
        });
        return result;
    }

    private string MarkFile(string name) => Path.Combine(_dirs.Create("lw-trkl-mark"), name);

    private static async Task<string> PwdAsync(string pwd) => (await File.ReadAllTextAsync(pwd, TestContext.Current.CancellationToken)).Trim();

    private static void AssertNoRun(string runsRoot)
    {
        Assert.False(Directory.Exists(Path.Combine(runsRoot, "runs")) && Directory.EnumerateDirectories(Path.Combine(runsRoot, "runs")).Any(), "a run dir was made in " + runsRoot);
        Assert.False(File.Exists(Path.Combine(runsRoot, "runs.jsonl")), "a ledger row was written in " + runsRoot);
    }

    // ---- M1 ----

    [Theory]
    [InlineData("R/scratch/inbox")]
    [InlineData("outside R")]
    [InlineData("R/scratch/.lean-worker/inbox")]
    public async Task An_inbox_that_is_a_link_is_exit_2_naming_it_with_no_worker_no_run_and_the_fifo_never_readAsync(string target)
    {
        (string repo, string taskDir, string fifo) = await TaskRootLinkTests.InboxLinkAsync(_dirs, target);
        string state = Path.Combine(repo, ".lean-worker");
        string ran = MarkFile("worker-ran");

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await LaunchAsync(taskDir, repo, Path.Combine(taskDir, "task.md"), "touch " + Q(ran)));

        Assert.Equal(TaskRootLinkTests.LinkRefusal("--task", taskDir, Path.Combine(state, "inbox"), state), ex.Message);
        Assert.False(File.Exists(ran), "the worker ran");
        AssertNoRun(state);
        AssertNoRun(Path.GetDirectoryName(fifo)!);
        Assert.Equal(EntryType.Other, NativeMethods.IdentityOf(fifo)!.Value.Type);
    }

    // ---- links at run end ----

    private static Action<Options> WrapUp(string cwd, string taskDir)
    {
        return o =>
        {
            Directory.SetCurrentDirectory(cwd);
            o.TaskFile = Path.Combine(taskDir, "task.md");
            o.Mode = "lean";
        };
    }

    private static async Task<(string Stdout, string RunDir, JsonObject Summary)> WrapUpAsync(string root, string cwd, string taskDir, string shell)
    {
        (_, string stdout) = await BoundedAsync(async () =>
        {
            (int Code, string Stdout) launched = await RunAsyncGolden.RunAsync(root, shell + "\n" + LineStream, WrapUp(cwd, taskDir));
            return launched;
        });
        string runDir = RunAsyncGolden.RunDirFrom(stdout);
        JsonObject s = RunAsyncGolden.Summary(runDir);
        Assert.True(s["wrapped_up"]!.GetValue<bool>(), s.ToJsonString());
        return (stdout, runDir, s);
    }

    private static string LinkAppeared(string link)
    {
        return "git: a symbolic link to a folder appeared in the launcher's state folders (.lean-worker, the runs root) during the run: " + link +
               "; its git metadata is not verified, and a later launch whose path follows it is refused until it is removed";
    }

    private static string HeldBefore(string entry)
    {
        return "git: before the run the launcher's state folders already held " + entry +
               " (not made by this run; a later --task or --continue-from launch whose path crosses a git marker among them is refused, " +
               "as is one through a link below the runs root, or for --task below .lean-worker; a link that is the runs root itself " +
               "is followed while it stays inside its workspace, #373)";
    }

    private async Task<(string Repo, string Root, string TaskDir)> InRepoAsync()
    {
        string repo = await ContinueFromTrustTests.NewRepoAsync(_dirs.Create("lw-trkl-repo"));
        return (repo, Path.Combine(repo, ".lean-worker"), TaskRootTests.TaskIn(repo, ".lean-worker", "inbox", "job"));
    }

    /// <summary>
    /// The worker makes a link to a folder, or a dangling link, in the inbox: unverified, the link note naming it, not the
    /// marker note, no <c>continue:</c> line. A link to a file is not reported (verified, the line offered).
    /// </summary>
    [Theory]
    [InlineData("a link to a folder")]
    [InlineData("a dangling link")]
    [InlineData("a link to a file")]
    public async Task A_link_that_appears_in_the_state_folders_during_the_run_leaves_it_unverified_naming_itAsync(string kind)
    {
        (string repo, string root, string taskDir) = await InRepoAsync();
        string outside = ResolvedPath.Of(_dirs.Create("lw-trkl-out"));
        string file = Path.Combine(outside, "f");
        await File.WriteAllTextAsync(file, "x", TestContext.Current.CancellationToken);
        string link = Path.Combine(root, "inbox", "evil");
        string target = kind switch
        {
            "a link to a folder" => outside,
            "a dangling link" => "/nonexistent-lw-trkl/x",
            _ => file,
        };

        (string stdout, string runDir, JsonObject s) = await WrapUpAsync(root, repo, taskDir, "ln -s " + Q(target) + " " + Q(link));

        Assert.NotNull(new FileInfo(link).LinkTarget);
        string[] notes = RunAsyncGolden.Notes_(s);
        Assert.DoesNotContain(GitPlaces.MarkerAppearedNote, notes, StringComparer.Ordinal);
        if (kind is "a link to a file")
        {
            Assert.True(s["git_metadata_verified"]!.GetValue<bool>(), s.ToJsonString());
            Assert.DoesNotContain(notes, n => n.Contains("symbolic link", StringComparison.Ordinal));
            Assert.Contains("\ncontinue: --continue-from \"" + Path.GetFileName(runDir) + "\"", stdout, StringComparison.Ordinal);
            return;
        }

        Assert.False(s["git_metadata_verified"]!.GetValue<bool>(), s.ToJsonString());
        Assert.Contains(LinkAppeared(link), notes, StringComparer.Ordinal);
        Assert.DoesNotContain("continue:", stdout, StringComparison.Ordinal);
    }

    /// <summary>
    /// m3: a link to a folder, or a git marker, that was there before the run (off the task's path): named in the
    /// "before the run" note, not blamed (verified, no appeared note, the line offered).
    /// </summary>
    [Theory]
    [InlineData("a link")]
    [InlineData("a dangling link")]
    [InlineData("a marker")]
    public async Task A_link_or_marker_there_before_the_run_is_named_and_not_blamedAsync(string kind)
    {
        (string repo, string root, string taskDir) = await InRepoAsync();
        string entry;
        if (kind is "a link")
        {
            entry = Path.Combine(root, "inbox", "old");
            _ = Directory.CreateSymbolicLink(entry, ResolvedPath.Of(_dirs.Create("lw-trkl-out")));
        }
        else if (kind is "a dangling link")
        {
            entry = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "inbox")).FullName, "old");
            _ = File.CreateSymbolicLink(entry, "/nonexistent-lw-trkl/old");
        }
        else
        {
            entry = ContinueRootTests.Plant(Directory.CreateDirectory(Path.Combine(root, "inbox", "other")).FullName, "a .git folder")!;
        }

        (string stdout, string runDir, JsonObject s) = await WrapUpAsync(root, repo, taskDir, "true");
        string[] notes = RunAsyncGolden.Notes_(s);

        Assert.True(s["git_metadata_verified"]!.GetValue<bool>(), s.ToJsonString());
        Assert.Contains(HeldBefore(entry), notes, StringComparer.Ordinal);
        Assert.DoesNotContain(GitPlaces.MarkerAppearedNote, notes, StringComparer.Ordinal);
        Assert.DoesNotContain(notes, n => n.Contains("appeared", StringComparison.Ordinal));
        Assert.Contains("\ncontinue: --continue-from \"" + Path.GetFileName(runDir) + "\"", stdout, StringComparison.Ordinal);
    }

    // ---- M2 ----

    [Fact]
    public async Task A_planted_nested_repository_with_a_relative_task_is_exit_2_naming_both_trees_and_the_fifo_never_readAsync()
    {
        (string repo, string sub, string taskDir, string? fifo) = await TaskRootLinkTests.PlantAsync(_dirs);
        string ran = MarkFile("worker-ran");

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await LaunchAsync(taskDir, sub, TaskRootLinkTests.Relative, "touch " + Q(ran)));

        Assert.Equal(TaskRootLinkTests.NestedRefusal("the relative path " + TaskRootLinkTests.Relative, sub, repo, TaskRootLinkTests.RelativeWhy), ex.Message);
        Assert.False(File.Exists(ran), "the worker ran");
        AssertNoRun(Path.Combine(sub, ".lean-worker"));
        AssertNoRun(Path.Combine(repo, ".lean-worker"));
        Assert.Equal(EntryType.Other, NativeMethods.IdentityOf(fifo!)!.Value.Type);
    }

    /// <summary>
    /// #376 fix round 3: the plant <c>R/sub/.git</c> with <c>core.worktree=/</c>, a relative task launched from R/sub: exit 2
    /// as a moved root, no worker, no run, the FIFO never read.
    /// </summary>
    [Fact]
    public async Task A_planted_core_worktree_of_the_file_system_root_is_exit_2_as_a_moved_root_with_no_workerAsync()
    {
        (string repo, string sub, string taskDir, string? fifo) = await TaskRootLinkTests.PlantAsync(_dirs);
        await TaskRootTests.GitAsync(sub, "config", "core.worktree", "/");
        string ran = MarkFile("worker-ran");

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await LaunchAsync(taskDir, sub, TaskRootLinkTests.Relative, "touch " + Q(ran)));

        Assert.Equal(TaskRootWalkTests.MovedRoot("the relative path " + TaskRootLinkTests.Relative, sub, "/", sub), ex.Message);
        Assert.False(File.Exists(ran), "the worker ran");
        AssertNoRun(Path.Combine(sub, ".lean-worker"));
        AssertNoRun(Path.Combine(repo, ".lean-worker"));
        Assert.Equal(EntryType.Other, NativeMethods.IdentityOf(fifo!)!.Value.Type);
    }

    [Fact]
    public async Task A_relative_continue_from_path_from_a_planted_nested_repository_is_exit_2Async()
    {
        (string repo, string sub, string taskDir, string? fifo) = await TaskRootLinkTests.PlantAsync(_dirs);
        const string relative = ".lean-worker/runs/20261206-120000-x";
        _ = Directory.CreateDirectory(Path.Combine(sub, relative));
        string ran = MarkFile("worker-ran");

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await BoundedAsync(async () =>
        {
            (int Code, string Stdout) launched = await RunAsyncGolden.RunAsync(taskDir, RunAsyncGolden.Worker("touch " + Q(ran)), o =>
            {
                Directory.SetCurrentDirectory(sub);
                o.TaskFile = null;
                o.ContinueFrom = relative;
            });
            return launched;
        }));

        Assert.Equal(TaskRootLinkTests.NestedRefusal("the relative path " + relative, sub, repo, TaskRootLinkTests.RelativeWhy), ex.Message);
        Assert.False(File.Exists(ran), "the worker ran");
        Assert.Equal(EntryType.Other, NativeMethods.IdentityOf(fifo!)!.Value.Type);
    }

    /// <summary>
    /// The nested repository in R (R with a <c>.lean-worker</c>) as a worktree of R (<c>git worktree add</c> inside R), as a
    /// gitlink committed in R's HEAD tree, or a plain <c>git init</c>: launched from it with a relative task, exit 2 naming
    /// both trees, no worker, no run (#376 fix round 2: nothing in R's git data counts as proof); with the task given
    /// absolute: launches in it (the stated open route). An R without a <c>.lean-worker</c>: the relative task launches in
    /// the nested repository. A worktree of R added outside R: the relative task launches in the worktree.
    /// </summary>
    [Theory]
    [InlineData("a worktree", "refused")]
    [InlineData("a gitlink", "refused")]
    [InlineData("a plain repository", "an absolute task")]
    [InlineData("a plain repository in an R without .lean-worker", "launches")]
    [InlineData("an external worktree", "launches")]
    public async Task A_nested_repository_with_a_relative_task_is_exit_2_and_launches_only_with_an_absolute_task_or_no_enclosing_launcher_stateAsync(string how, string expect)
    {
        string repo = await ContinueFromTrustTests.NewRepoAsync(_dirs.Create("lw-trkl-repo"));
        if (how is not "a plain repository in an R without .lean-worker")
        {
            _ = Directory.CreateDirectory(Path.Combine(repo, ".lean-worker"));
        }

        string inner = how is "an external worktree" ? Path.Combine(ResolvedPath.Of(_dirs.Create("lw-trkl-wt")), "wt") : Path.Combine(repo, "sub");
        if (how is "a worktree" or "an external worktree")
        {
            await TaskRootTests.GitAsync(repo, "worktree", "add", "-b", "lw-trkl-wt", inner);
        }
        else
        {
            _ = Directory.CreateDirectory(inner);
            await TaskRootTests.GitAsync(inner, "init", "-b", "main");
            if (how is "a gitlink")
            {
                await TaskRootLinkTests.CommitAsync(inner, "inner");
                await TaskRootTests.GitAsync(repo, "add", "sub");
                await TaskRootLinkTests.CommitAsync(repo, "gitlink");
            }
        }

        string taskDir = TaskRootTests.TaskIn(inner, ".lean-worker", "inbox", "x");
        string pwd = MarkFile("pwd");
        string taskFile = expect is "an absolute task" ? Path.Combine(taskDir, "task.md") : TaskRootLinkTests.Relative;

        if (expect is "refused")
        {
            LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await LaunchAsync(taskDir, inner, taskFile, "pwd -P > " + Q(pwd)));
            Assert.Equal(TaskRootLinkTests.NestedRefusal("the relative path " + TaskRootLinkTests.Relative, inner, repo, TaskRootLinkTests.RelativeWhy), ex.Message);
            Assert.False(File.Exists(pwd), "the worker ran");
            AssertNoRun(Path.Combine(inner, ".lean-worker"));
            AssertNoRun(Path.Combine(repo, ".lean-worker"));
            return;
        }

        (int code, string stdout) = await LaunchAsync(taskDir, inner, taskFile, "pwd -P > " + Q(pwd));

        Assert.True(code is 0, stdout);
        Assert.Equal(inner, await PwdAsync(pwd));
    }

    /// <summary>
    /// #376 n1 through a whole launch: <c>task.md</c> a link in the cwd's own <c>.lean-worker</c> is exit 2 naming it, no
    /// worker, no run.
    /// </summary>
    [Fact]
    public async Task A_task_file_that_is_a_link_in_launcher_state_is_exit_2_naming_itAsync()
    {
        string repo = await ContinueFromTrustTests.NewRepoAsync(_dirs.Create("lw-trkl-repo"));
        string taskDir = Directory.CreateDirectory(Path.Combine(repo, ".lean-worker", "inbox", "job")).FullName;
        string target = Path.Combine(ResolvedPath.Of(_dirs.Create("lw-trkl-out")), "text.md");
        await File.WriteAllTextAsync(target, "do something else", TestContext.Current.CancellationToken);
        string file = Path.Combine(taskDir, "task.md");
        _ = File.CreateSymbolicLink(file, target);
        string ran = MarkFile("worker-ran");

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await LaunchAsync(taskDir, repo, file, "touch " + Q(ran)));

        Assert.Equal(TaskRootLinkTests.TaskFileLink(file, target), ex.Message);
        Assert.False(File.Exists(ran), "the worker ran");
        AssertNoRun(Path.Combine(repo, ".lean-worker"));
    }

    // ---- two files ----

    [Fact]
    public async Task A_relative_task_naming_two_different_files_is_exit_2_naming_bothAsync()
    {
        string repo = await ContinueFromTrustTests.NewRepoAsync(_dirs.Create("lw-trkl-repo"));
        string sub = Directory.CreateDirectory(Path.Combine(repo, "sub")).FullName;
        string here = TaskRootTests.TaskIn(sub, ".lean-worker", "inbox", "job");
        string there = TaskRootTests.TaskIn(repo, ".lean-worker", "inbox", "job");
        const string path = ".lean-worker/inbox/job/task.md";
        string ran = MarkFile("worker-ran");

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await LaunchAsync(there, sub, path, "touch " + Q(ran)));

        Assert.Equal(TaskRootLinkTests.TwoFiles(path, Path.Combine(here, "task.md"), Path.Combine(there, "task.md")), ex.Message);
        Assert.False(File.Exists(ran), "the worker ran");
        AssertNoRun(Path.Combine(repo, ".lean-worker"));
    }

    [Fact]
    public async Task A_relative_task_reaching_the_same_file_both_ways_launchesAsync()
    {
        string repo = await ContinueFromTrustTests.NewRepoAsync(_dirs.Create("lw-trkl-repo"));
        string sub = Directory.CreateDirectory(Path.Combine(repo, "sub")).FullName;
        string taskDir = TaskRootTests.TaskIn(repo, "docs", "job");
        _ = Directory.CreateSymbolicLink(Path.Combine(sub, "docs"), Path.Combine(repo, "docs"));
        string pwd = MarkFile("pwd");

        (int code, string stdout) = await LaunchAsync(taskDir, sub, "docs/job/task.md", "pwd -P > " + Q(pwd));

        Assert.True(code is 0, stdout);
        Assert.Equal(repo, await PwdAsync(pwd));
    }
}
