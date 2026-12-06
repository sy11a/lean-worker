using System.Runtime.Versioning;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The ContinueFrom trust pack through whole launches. #372: a folder named like the run id (<c>./&lt;run-id&gt;/</c>,
/// <c>&lt;repo&gt;/&lt;run-id&gt;/</c>) beside the indexed run of that id is not taken (the indexed run's git-tamper refusal
/// stands and the forged task never reaches a new run); without an indexed run it is exit 2 and nothing of it is read
/// (its files are FIFOs; every launch is bounded); <c>./&lt;run-id&gt;</c> given explicitly is still that path. #373: a
/// <c>git</c> wrapper first on PATH acts at the call that finds the continued run's workspace root (since fix round 1 the
/// probe of the working directory): a parent folder swapped for a link into another repository is refused (exit 2, no
/// new run, no worktree), as is the run dir swapped for a look-alike; the plain case uses the launcher's workspace (the
/// repository's root from inside it, else the working directory). #374 n1: the continue: and escalate: lines name the run id, which continues the run, and
/// the absolute path when the index no longer resolves the run id to the run dir.
/// </summary>
[Collection("launcher-process-state")]
[UnsupportedOSPlatform("windows")]
public sealed class ContinueFromTrustLaunchTests : IDisposable
{
    private const string ForgedTask = "the forged task: never continued";
    private const string NotValidated = "is not the folder that was validated";
    private const string Haiku = "anthropic/claude-haiku-4-5";
    private const string Next = "anthropic/claude-sonnet-9-9";

    /// <summary>
    /// One main-chain step of 90,000 input tokens of claude-haiku-4-5 (over the 40 % line of lean mode), then a success.
    /// </summary>
    private const string LineStream =
        "printf '%s\\n' '{\"type\":\"assistant\",\"message\":{\"id\":\"m1\",\"model\":\"claude-haiku-4-5\",\"usage\":{\"input_tokens\":90000,\"output_tokens\":1000}}}'\n" +
        RunAsyncGolden.SuccessStream;

    private static readonly TimeSpan _nextSecond = TimeSpan.FromMilliseconds(1100);

    // A FIFO read that blocked would never return: every launch is bounded.
    private static readonly TimeSpan _noHang = TimeSpan.FromSeconds(90);

    private readonly TempDirs _dirs = new();

    public void Dispose() => _dirs.Dispose();

    private static string Q(string s) => ContinueFromRunFilesLaunchTests.Q(s);

    private static Func<string, string?> EnvOf(string state) =>
        name => name == StatusIndex.StateDirVariable ? state : null;

    private static async Task<(int Code, string Stdout)> BoundedAsync(Task<(int Code, string Stdout)> launch)
    {
        (int Code, string Stdout) result = await launch.WaitAsync(_noHang, TimeProvider.System, TestContext.Current.CancellationToken);
        return result;
    }

    /// <summary>
    /// The options hook of a continuation of <paramref name="value"/> run in <paramref name="cwd"/>, with
    /// <paramref name="gitDir"/> first on PATH when given (RunAsync restores PATH and the working directory).
    /// </summary>
    private static Action<Options> ContinuingIn(string cwd, string value, string? gitDir = null, Action<Options>? more = null)
    {
        return o =>
        {
            Directory.SetCurrentDirectory(cwd);
            o.TaskFile = null;
            o.ContinueFrom = value;
            if (gitDir is not null)
            {
                Environment.SetEnvironmentVariable("PATH", gitDir + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH"));
            }

            more?.Invoke(o);
        };
    }

    /// <summary>
    /// A finished first run (an error result), task file in <paramref name="root"/>, recorded in the run index of
    /// <paramref name="state"/>; returns its run dir.
    /// </summary>
    private static async Task<string> FirstRunAsync(string root, string state)
    {
        (_, string first) = await RunAsyncGolden.RunAsync(root, RunAsyncGolden.ErrorStream, stateDir: state);
        string firstDir = RunAsyncGolden.RunDirFrom(first);
        await Task.Delay(_nextSecond, TimeProvider.System, TestContext.Current.CancellationToken);
        return firstDir;
    }

    private static async Task TamperAsync(string runDir)
    {
        string path = Path.Combine(runDir, ContinueFrom.SummaryFile);
        JsonObject s = JsonNode.Parse(await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken))!.AsObject();
        s["git_tamper"] = new JsonArray("config");
        await File.WriteAllTextAsync(path, s.ToJsonString(), TestContext.Current.CancellationToken);
    }

    private static void CopyDirectory(string from, string to)
    {
        _ = Directory.CreateDirectory(to);
        foreach (string file in Directory.GetFiles(from))
        {
            File.Copy(file, Path.Combine(to, Path.GetFileName(file)));
        }

        foreach (string dir in Directory.GetDirectories(from))
        {
            CopyDirectory(dir, Path.Combine(to, Path.GetFileName(dir)));
        }
    }

    /// <summary>
    /// Asserts no file under <paramref name="root"/> (the runs root: run dirs, inbox, ledger) carries the forged task.
    /// </summary>
    private static void AssertForgedTaskNowhere(string root)
    {
        foreach (string file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            Assert.DoesNotContain(ForgedTask, File.ReadAllText(file), StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// Where a forged folder for a launch from the working directory lies: <c>./&lt;run-id&gt;/</c> (the working directory
    /// outside git) or <c>&lt;repo&gt;/&lt;run-id&gt;/</c> (the working directory a subfolder of a repository). Returns the
    /// working directory and the forged folder's path.
    /// </summary>
    private async Task<(string Cwd, string Forged)> PlaceAsync(string where, string runId)
    {
        if (where is "./<run-id>")
        {
            string cwd = _dirs.Create("lw-cftl-cwd");
            return (cwd, Path.Combine(cwd, runId));
        }

        string repo = await ContinueFromTrustTests.NewRepoAsync(_dirs.Create("lw-cftl-repo"));
        return (Directory.CreateDirectory(Path.Combine(repo, "sub")).FullName, Path.Combine(repo, runId));
    }

    // ---- #372: a folder named like the run id ----

    /// <summary>
    /// The indexed run of that id carries a git-tamper mark; a clean look-alike (summary.json, task.md, report.md,
    /// status.json naming the run) lies where the run id would have found it before #372. The launch takes the indexed
    /// run: exit 1, the tamper refusal naming the indexed run dir, no worker, and the forged task is nowhere.
    /// </summary>
    [Theory]
    [InlineData("./<run-id>")]
    [InlineData("<repo>/<run-id>")]
    public async Task A_forged_folder_beside_an_indexed_tampered_run_is_not_taken_the_tamper_refusal_standsAsync(string where)
    {
        string root = _dirs.NewRoot();
        string state = _dirs.Create("lw-cftl-state");
        string firstDir = await FirstRunAsync(root, state);
        await TamperAsync(firstDir);
        string runId = Path.GetFileName(firstDir);
        (string cwd, string forged) = await PlaceAsync(where, runId);
        _ = ContinueFromTrustTests.Forge(runId, ForgedTask, forged);
        string marker = Path.Combine(_dirs.Create("lw-cftl-mark"), "worker-ran");

        (int code, string stdout) = await BoundedAsync(RunAsyncGolden.RunAsync(root, RunAsyncGolden.Worker("touch '" + marker + "'"), ContinuingIn(cwd, runId), stateDir: state));

        Assert.Equal(1, code);
        Assert.Contains("continue: refused: the run at " + firstDir + " changed the repository's own git metadata (git tamper).", stdout, StringComparison.Ordinal);
        Assert.DoesNotContain(forged, stdout, StringComparison.Ordinal);
        Assert.False(File.Exists(marker), "the worker ran");
        Assert.DoesNotContain(ForgedTask, stdout, StringComparison.Ordinal);
        AssertForgedTaskNowhere(root);
        Assert.Equal(ForgedTask, await File.ReadAllTextAsync(Path.Combine(forged, ContinueFrom.TaskFile), TestContext.Current.CancellationToken));
    }

    /// <summary>
    /// No indexed run of that id; the look-alike's files are FIFOs, so any read of them would block or be refused as
    /// "not a regular file": exit 2 with the whole #372 refusal, nothing of a new run, bounded.
    /// </summary>
    [Theory]
    [InlineData("./<run-id>")]
    [InlineData("<repo>/<run-id>")]
    public async Task A_forged_folder_without_an_indexed_run_is_exit_2_and_nothing_of_it_is_readAsync(string where)
    {
        const string RunId = "20261201-120000-forged";
        string root = _dirs.NewRoot();
        string state = _dirs.Create("lw-cftl-state");
        (string cwd, string forged) = await PlaceAsync(where, RunId);
        _ = Directory.CreateDirectory(forged);
        string[] files = [RunStatus.FileName, ContinueFrom.SummaryFile, ContinueFrom.TaskFile, ContinueFrom.ReportFile];
        foreach (string file in files)
        {
            await Fifo.MakeAsync(Path.Combine(forged, file));
        }

        string marker = Path.Combine(_dirs.Create("lw-cftl-mark"), "worker-ran");

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () =>
            await BoundedAsync(RunAsyncGolden.RunAsync(root, RunAsyncGolden.Worker("touch '" + marker + "'"), ContinuingIn(cwd, RunId), stateDir: state)));

        Assert.Equal(ContinueFromTests.NotIndexed(RunId), ex.Message);
        Assert.False(File.Exists(marker), "the worker ran");
        Assert.False(Directory.Exists(Path.Combine(root, "runs")), "a run dir was made");
        Assert.False(Directory.Exists(Path.Combine(root, "inbox")), "an inbox was made");
        // Still the FIFOs (EntryType.Other): nothing replaced them.
        Assert.All(files, file => Assert.Equal(EntryType.Other, NativeMethods.IdentityOf(Path.Combine(forged, file))!.Value.Type));
    }

    /// <summary>
    /// <c>./&lt;run-id&gt;</c> given explicitly is a path: a copy of the first run (task.md rewritten) in the working
    /// directory is continued (exit 0, its task carried on), though the indexed run of that id carries a tamper mark.
    /// </summary>
    [Fact]
    public async Task A_run_id_given_as_dot_slash_is_still_taken_as_that_pathAsync()
    {
        const string PathTask = "the task of the run given by its path";
        string root = _dirs.NewRoot();
        string state = _dirs.Create("lw-cftl-state");
        string firstDir = await FirstRunAsync(root, state);
        string runId = Path.GetFileName(firstDir);
        string cwd = _dirs.Create("lw-cftl-cwd");
        string copy = Path.Combine(cwd, runId);
        CopyDirectory(firstDir, copy);
        await File.WriteAllTextAsync(Path.Combine(copy, ContinueFrom.TaskFile), PathTask, TestContext.Current.CancellationToken);
        await TamperAsync(firstDir);

        (int code, string stdout) = await BoundedAsync(RunAsyncGolden.RunAsync(root, RunAsyncGolden.SuccessStream, ContinuingIn(cwd, "./" + runId), stateDir: state));

        Assert.Equal(0, code);
        Assert.DoesNotContain("continue: refused:", stdout, StringComparison.Ordinal);
        string newTask = await File.ReadAllTextAsync(Path.Combine(RunAsyncGolden.RunDirFrom(stdout), ContinueFrom.TaskFile), TestContext.Current.CancellationToken);
        Assert.StartsWith(PathTask, newTask, StringComparison.Ordinal);
        Assert.Equal(runId, RunAsyncGolden.Summary(RunAsyncGolden.RunDirFrom(stdout))["continuesFrom"]!.GetValue<string>());
    }

    // ---- #373: the workspace root of a pinned run ----

    /// <summary>
    /// A git wrapper (in a folder of its own, returned) that, at the git call that finds the workspace root (since #373 fix
    /// round 1 the probe of the launcher's working directory, <see cref="ContinueFromRunFilesLaunchTests.AtCwdProbe"/>;
    /// no git runs on the run dir's path any more), runs <paramref name="before"/>, the real git, then
    /// <paramref name="after"/>, and exits with git's code; every other call is the real git. The flag file
    /// <c>anchored</c> says it acted.
    /// </summary>
    internal static string GitAround(string dir, string before, string after)
    {
        string flag = Q(Path.Combine(dir, "anchored"));
        string git = Q(ContinueFromRunFilesLaunchTests.RealGit());
        string script =
            "#!/bin/sh\n" +
            "if [ ! -e " + flag + " ] && " + ContinueFromRunFilesLaunchTests.AtCwdProbe + "; then\n" +
            "  : > " + flag + "\n" +
            "  " + before + "\n" +
            "  " + git + " \"$@\"; rc=$?\n" +
            "  " + after + "\n" +
            "  exit $rc\n" +
            "fi\n" +
            "exec " + git + " \"$@\"\n";
        string path = Path.Combine(dir, "git");
        File.WriteAllText(path, script);
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return dir;
    }

    internal static async Task AssertNoBranchAsync(string repo, string branch)
    {
        Git.Result result = await Git.RunResultAsync(repo, "branch", "--list", branch) ?? throw new InvalidOperationException("git did not run");
        Assert.Equal(string.Empty, result.Stdout.Trim());
        Assert.False(Directory.Exists(Path.Combine(Path.GetDirectoryName(repo)!, ".worktrees")), "a worktree was made beside " + repo);
    }

    /// <summary>
    /// The first run lies in a repository (<c>&lt;repo&gt;/.lean-worker/runs/</c>) and is continued by run id, from a working
    /// directory outside it, with a worktree asked for. Since #373 fix round 1 the git call that finds the workspace root
    /// is the probe of the working directory, not of the run dir's path, so a parent swapped for a link and back during
    /// it steers nothing any more. One row: during that call <c>.lean-worker/runs</c> is swapped for a link into another
    /// repository (holding a folder of that name) and left so: the validated run dir no longer lies in the runs root it
    /// was validated in, refused, "lies in no runs root known" (the link is put back before the other assertions). The
    /// other: the run dir is swapped for a look-alike (left in place): refused, "not the folder that was validated".
    /// Either way exit 2, no worker, no new run, no inbox, no worktree or branch in either repository.
    /// </summary>
    [Theory]
    [InlineData("a parent swapped for a link into another repository")]
    [InlineData("the run dir swapped for a look-alike")]
    public async Task A_pin_broken_during_the_git_call_that_finds_the_root_is_exit_2_with_no_new_run_and_no_worktreeAsync(string row)
    {
        SkipUnlessLinux();
        string repo = await ContinueFromTrustTests.NewRepoAsync(_dirs.Create("lw-cftl-repo"));
        string root = Path.Combine(repo, ".lean-worker");
        _ = Directory.CreateDirectory(root);
        await File.WriteAllTextAsync(Path.Combine(root, "task.md"), "do nothing", TestContext.Current.CancellationToken);
        string state = _dirs.Create("lw-cftl-state");
        string firstDir = await FirstRunAsync(root, state);
        string runId = Path.GetFileName(firstDir);
        string foreign = await ContinueFromTrustTests.NewRepoAsync(_dirs.Create("lw-cftl-foreign"));
        _ = ContinueFromTrustTests.Forge(runId, ForgedTask, foreign, "sub", runId);
        string runs = Path.Combine(root, "runs");
        string away = Path.Combine(_dirs.Create("lw-cftl-scratch"), "away");
        bool parent = row.StartsWith("a parent", StringComparison.Ordinal);
        string git = parent
            ? GitAround(_dirs.Create("lw-cftl-git"), "mv " + Q(runs) + " " + Q(away) + " && ln -s " + Q(Path.Combine(foreign, "sub")) + " " + Q(runs), ":")
            : GitAround(_dirs.Create("lw-cftl-git"), "mv " + Q(firstDir) + " " + Q(away) + " && cp -R " + Q(away) + " " + Q(firstDir), ":");
        string marker = Path.Combine(_dirs.Create("lw-cftl-mark"), "worker-ran");
        string cwd = ResolvedPath.Of(_dirs.Create("lw-cftl-cwd"));

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () =>
            await BoundedAsync(RunAsyncGolden.RunAsync(root, RunAsyncGolden.Worker("touch '" + marker + "'"),
                ContinuingIn(cwd, runId, git, o => o.Worktree = "cft-branch"), stateDir: state)));

        Assert.True(File.Exists(Path.Combine(git, "anchored")), "the wrapper did not act");
        if (parent)
        {
            Assert.Equal(ContinueRootTests.Unplaced(firstDir, cwd), ex.Message);
            Assert.Equal(EntryType.Symlink, NativeMethods.IdentityOf(runs)!.Value.Type);
            _ = Assert.Single(Directory.GetDirectories(Path.Combine(foreign, "sub")));
            File.Delete(runs);
            Directory.Move(away, runs);
        }
        else
        {
            Assert.StartsWith(ContinueFromRunFilesLaunchTests.AfterGit + firstDir + " ", ex.Message, StringComparison.Ordinal);
            Assert.Contains(NotValidated, ex.Message, StringComparison.Ordinal);
            Assert.EndsWith(ContinueFromRunFilesLaunchTests.RootEnding, ex.Message, StringComparison.Ordinal);
        }

        Assert.False(File.Exists(marker), "the worker ran");
        _ = Assert.Single(Directory.GetDirectories(runs));
        Assert.False(Directory.Exists(Path.Combine(root, "inbox")), "an inbox was made");
        _ = Assert.Single(await File.ReadAllLinesAsync(Path.Combine(root, "runs.jsonl"), TestContext.Current.CancellationToken));
        Assert.False(Directory.Exists(Path.Combine(foreign, ".lean-worker")), "the other repository got a runs root");
        await AssertNoBranchAsync(repo, "cft-branch");
        await AssertNoBranchAsync(foreign, "cft-branch");
        AssertForgedTaskNowhere(root);
    }

    /// <summary>
    /// The plain case: a run in a repository continued by run id from that repository (its root or a subfolder) still
    /// launches, and its worker runs in the repository's root; a run outside git continued by run id runs in the working
    /// directory. #373 fix round 1 (behaviour change): a run in a repository continued by run id from a working directory
    /// outside it (its runs root given as an absolute <c>--runs-root</c>) runs in that working directory, the launcher's
    /// own workspace, no longer in the repository holding the runs root.
    /// </summary>
    [Theory]
    [InlineData("in a repository, from its root")]
    [InlineData("in a repository, from a subfolder")]
    [InlineData("in a repository, from outside it")]
    [InlineData("outside git, from outside git")]
    public async Task A_pinned_run_launches_in_its_repositorys_root_or_outside_git_in_the_working_directoryAsync(string row)
    {
        string root;
        string? repo = null;
        if (row.StartsWith("in a repository", StringComparison.Ordinal))
        {
            repo = await ContinueFromTrustTests.NewRepoAsync(_dirs.Create("lw-cftl-repo"));
            root = Path.Combine(repo, ".lean-worker");
            _ = Directory.CreateDirectory(root);
            await File.WriteAllTextAsync(Path.Combine(root, "task.md"), "do nothing", TestContext.Current.CancellationToken);
        }
        else
        {
            root = _dirs.NewRoot();
        }

        string state = _dirs.Create("lw-cftl-state");
        string firstDir = await FirstRunAsync(root, state);
        string cwd = row switch
        {
            "in a repository, from its root" => repo!,
            "in a repository, from a subfolder" => Directory.CreateDirectory(Path.Combine(repo!, "sub")).FullName,
            _ => ResolvedPath.Of(_dirs.Create("lw-cftl-cwd")),
        };
        bool fromRepo = row is "in a repository, from its root" or "in a repository, from a subfolder";
        string expected = fromRepo ? repo! : cwd;
        Assert.Equal(fromRepo ? repo : null, await RepoToken.RootAsync(cwd));
        string pwd = Path.Combine(_dirs.Create("lw-cftl-mark"), "pwd");

        (int code, string stdout) = await BoundedAsync(RunAsyncGolden.RunAsync(root, RunAsyncGolden.Worker("pwd -P > '" + pwd + "'"),
            ContinuingIn(cwd, Path.GetFileName(firstDir)), stateDir: state));

        Assert.Equal(0, code);
        Assert.Equal(expected, (await File.ReadAllTextAsync(pwd, TestContext.Current.CancellationToken)).Trim());
        Assert.Equal(Path.GetFileName(firstDir), RunAsyncGolden.Summary(RunAsyncGolden.RunDirFrom(stdout))["continuesFrom"]!.GetValue<string>());
    }

    private static void SkipUnlessLinux() => Assert.SkipUnless(OperatingSystem.IsLinux(), "the run dir is pinned on Linux only");

    // ---- #374 n1: the value on the continue: and escalate: lines ----

    /// <summary>
    /// A wrap-up run outside git (exit 3) or a failed run of a two-model chain, in <paramref name="workspace"/>, the
    /// worker running <paramref name="worker"/> first; returns stdout and the run dir.
    /// </summary>
    private static async Task<(string Stdout, string RunDir)> InvitingRunAsync(string root, string state, string workspace, bool escalate, string worker = "true")
    {
        if (escalate)
        {
            RunAsyncGolden.WriteProfile(root, "chain", new JsonObject { ["model"] = new JsonArray(Haiku, Next) });
        }

        (int code, string stdout) = await RunAsyncGolden.RunAsync(root, worker + "\n" + (escalate ? RunAsyncGolden.ErrorStream : LineStream), o =>
        {
            Directory.SetCurrentDirectory(workspace);
            if (escalate)
            {
                o.Model = null;
                o.Profile = "chain";
            }
            else
            {
                o.Mode = "lean";
            }
        }, stateDir: state);
        if (!escalate)
        {
            Assert.Equal(3, code);
        }
        return (stdout, RunAsyncGolden.RunDirFrom(stdout));
    }

    private static string Line(bool escalate, string value)
    {
        return escalate
            ? "\nescalate: --continue-from \"" + value + "\" --model " + Next + " (next in the profile's chain"
            : "\ncontinue: --continue-from \"" + value + "\" (fresh worker";
    }

    /// <summary>
    /// The line names the run id (not the path), and that very value, given to the next launch, continues the run.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_line_names_the_run_id_and_that_value_continues_the_runAsync(bool escalate)
    {
        string root = _dirs.NewRoot();
        string state = _dirs.Create("lw-cftl-state");
        string workspace = _dirs.Create("lw-cftl-ws");

        (string stdout, string runDir) = await InvitingRunAsync(root, state, workspace, escalate);

        string runId = Path.GetFileName(runDir);
        Assert.Contains(Line(escalate, runId), stdout, StringComparison.Ordinal);
        Assert.DoesNotContain(Path.GetFullPath(runDir) + "\"", stdout, StringComparison.Ordinal);
        string printed = stdout.Split('\n').Single(l => l.StartsWith(escalate ? "escalate: " : "continue: ", StringComparison.Ordinal)).Split('"')[1];
        Assert.Equal(runId, printed);
        await Task.Delay(_nextSecond, TimeProvider.System, TestContext.Current.CancellationToken);

        (int code, string again) = await BoundedAsync(RunAsyncGolden.RunAsync(root, RunAsyncGolden.SuccessStream, ContinuingIn(workspace, printed), stateDir: state));

        Assert.Equal(0, code);
        JsonObject s = RunAsyncGolden.Summary(RunAsyncGolden.RunDirFrom(again));
        Assert.Equal(runId, s["continuesFrom"]!.GetValue<string>());
        Assert.Equal(Path.GetFullPath(runDir), s["continued_from"]!.GetValue<string>());
    }

    /// <summary>
    /// The worker, during its run, removes the run's pointer from the index, or replaces it with a pointer naming another
    /// run dir of the same run id (a track folder of the state directory, its status.json naming the run): the index no
    /// longer resolves the run id to this run dir, so the line names the absolute path.
    /// </summary>
    [Theory]
    [InlineData(false, "the pointer removed")]
    [InlineData(false, "a pointer naming another run dir")]
    [InlineData(true, "the pointer removed")]
    [InlineData(true, "a pointer naming another run dir")]
    public async Task The_line_names_the_absolute_path_when_the_index_does_not_resolve_the_run_id_to_this_run_dirAsync(bool escalate, string how)
    {
        string root = _dirs.NewRoot();
        string state = _dirs.Create("lw-cftl-state");
        string workspace = _dirs.Create("lw-cftl-ws");
        string index = StatusIndex.Folder(EnvOf(state))!;
        string track = Path.Combine(index, "repo@oc2");
        StringBuilder worker = new();
        _ = worker.Append("rm -f ").Append(Q(index)).Append("/*\n");
        if (how is "a pointer naming another run dir")
        {
            string template = Path.Combine(_dirs.Create("lw-cftl-scratch"), "pointer.json");
            JsonObject pointer = StatusIndex.Pointer(new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero), Path.Combine(track, "RUNIDHOLE"), "chain-1", parentRun: null,
                ["claude-session:s1"], new JsonObject { ["pid"] = 41233, ["start_ticks"] = 7432110, ["boot_id"] = "b" });
            await File.WriteAllTextAsync(template, pointer.ToJsonString(), TestContext.Current.CancellationToken);
            string other = Q(track) + "/\"$LEAN_WORKER_RUN_ID\"";
            _ = worker.Append("mkdir -p ").Append(other).Append('\n')
                .Append("printf '{\"run\":{\"id\":\"%s\"}}' \"$LEAN_WORKER_RUN_ID\" > ").Append(other).Append("/status.json\n")
                .Append("sed \"s/RUNIDHOLE/$LEAN_WORKER_RUN_ID/g\" ").Append(Q(template)).Append(" > ")
                .Append(Q(Path.Combine(index, StatusIndex.FileName(new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero), 41233, 1)))).Append('\n');
        }

        (string stdout, string runDir) = await InvitingRunAsync(root, state, workspace, escalate, worker.ToString());

        string runId = Path.GetFileName(runDir);
        if (how is "the pointer removed")
        {
            Assert.Equal(ContinueFromTests.NotIndexed(runId), Assert.Throws<LaunchException>(() => ContinueFrom.ResolveRun(runId, EnvOf(state), [root])).Message);
        }
        else
        {
            Assert.Equal(Path.Combine(track, runId), ContinueFrom.ResolveRun(runId, EnvOf(state), [root]).Path);
        }

        Assert.Contains(Line(escalate, Path.GetFullPath(runDir)), stdout, StringComparison.Ordinal);
        Assert.DoesNotContain("\"" + runId + "\"", stdout, StringComparison.Ordinal);
    }
}
