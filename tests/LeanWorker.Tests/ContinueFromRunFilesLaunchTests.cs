using System.Runtime.Versioning;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// #359 through whole launches: <c>--continue-from</c> reads the previous run's summary.json and task.md through the run
/// dir pinned at the validation (#245), once each. The folder is swapped, or task.md rewritten, inside the launch by a
/// <c>git</c> wrapper put first on PATH: its probe of the launcher's working directory (<see cref="AtCwdProbe"/>: the
/// first git call of <see cref="ContinueRoot.PlaceAsync"/>, right after the run dir was validated and before summary.json
/// is read; since #373 fix round 1 git no longer runs on the run dir's path) runs one action, the next git call (after
/// summary.json and task.md were read, before the new run's task.md is written) another; then it runs the real git.
/// A folder swapped at that git call is refused, exit 2, by the #373 pin check after it ("not the folder that was
/// validated"), whichever of the two summaries would allow; a link, a FIFO (bounded wait) or a file over 1 MiB at summary.json or task.md is exit 2 with
/// the reason; a missing one keeps its message; a tampered summary read through the pin still refuses (exit 1), and a tampered run whose task.md the rule
/// refuses exits 2 with the refusal naming the tamper (#374 n4); the new
/// task carries the bytes of task.md as it was read, not a later rewrite.
/// </summary>
[Collection("launcher-process-state")]
[UnsupportedOSPlatform("windows")]
public sealed class ContinueFromRunFilesLaunchTests : IDisposable
{
    private const string NotValidated = "is not the folder that was validated";

    // Run dirs are keyed by a second-resolution timestamp.
    private static readonly TimeSpan _nextSecond = TimeSpan.FromMilliseconds(1100);

    // A FIFO read that blocked would never return: every launch is bounded.
    private static readonly TimeSpan _noHang = TimeSpan.FromSeconds(90);

    private readonly TempDirs _dirs = new();

    public void Dispose() => _dirs.Dispose();

    private static void SkipUnlessLinux() => Assert.SkipUnless(OperatingSystem.IsLinux(), "the run dir is pinned on Linux only");

    /// <summary>
    /// The real git, the first one on PATH.
    /// </summary>
    internal static string RealGit()
    {
        foreach (string dir in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            string candidate = Path.Combine(dir, "git");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new InvalidOperationException("no git on PATH");
    }

    internal static string Q(string s) => "'" + s.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    /// <summary>
    /// The shell test that a git call is <see cref="RepoToken.ProbeAsync"/> of the launcher's working directory (the
    /// cwd's verdict <see cref="ContinueRoot.PlaceAsync"/> takes first, after the validation): <c>-C</c> the process's
    /// own directory, untranslated (<c>LC_ALL=C</c>, <c>LANGUAGE</c> set and empty: <see cref="Git.RunUntranslatedResultAsync"/>,
    /// which nothing before it in a launch uses), <c>rev-parse --show-toplevel</c>. Since #373 fix round 1 git no longer
    /// runs on the run dir's path; this is the first git call between the validation and the first read of a run file.
    /// </summary>
    internal const string AtCwdProbe =
        "[ \"$1\" = \"-C\" ] && [ \"$2\" = \"$(pwd -P)\" ] && [ \"$LC_ALL\" = C ] && [ \"${LANGUAGE-unset}\" = \"\" ] && " +
        "case \" $* \" in *\" rev-parse --show-toplevel \"*) true ;; *) false ;; esac";

    /// <summary>
    /// A folder with a <c>git</c> wrapper (see the class summary): <paramref name="atAnchor"/> runs at the cwd's probe
    /// (<see cref="AtCwdProbe"/>), <paramref name="afterLoad"/> at the next call; the flag files <c>anchored</c> and
    /// <c>after</c> in the returned folder say they ran.
    /// </summary>
    private string GitWrapper(string atAnchor, string afterLoad)
    {
        string dir = _dirs.Create("lw-cfrl-git");
        string state = Q(dir);
        string script =
            "#!/bin/sh\n" +
            "if [ ! -e " + state + "/anchored ] && " + AtCwdProbe + "; then\n" +
            "  : > " + state + "/anchored\n" +
            "  " + atAnchor + "\n" +
            "elif [ -e " + state + "/anchored ] && [ ! -e " + state + "/after ]; then\n" +
            "  : > " + state + "/after\n" +
            "  " + afterLoad + "\n" +
            "fi\n" +
            "exec " + Q(RealGit()) + " \"$@\"\n";
        string path = Path.Combine(dir, "git");
        File.WriteAllText(path, script);
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return dir;
    }

    /// <summary>
    /// The options hook of a continuation of <paramref name="value"/> (a run dir or a run id), with
    /// <paramref name="gitDir"/> (a <see cref="GitWrapper"/>) first on PATH when given (RunAsync restores PATH).
    /// </summary>
    private static Action<Options> Continuing(string value, string? gitDir = null)
    {
        return o =>
        {
            o.TaskFile = null;
            o.ContinueFrom = value;
            if (gitDir is null)
            {
                return;
            }

            Environment.SetEnvironmentVariable("PATH", gitDir + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH"));
        };
    }

    /// <summary>
    /// A finished first run (an error result) recorded in the run index of <paramref name="state"/>; returns its run dir.
    /// </summary>
    private static async Task<string> FirstRunAsync(string root, string state)
    {
        (_, string first) = await RunAsyncGolden.RunAsync(root, RunAsyncGolden.ErrorStream, stateDir: state);
        string firstDir = RunAsyncGolden.RunDirFrom(first);
        await Task.Delay(_nextSecond, TimeProvider.System, TestContext.Current.CancellationToken);
        return firstDir;
    }

    private static string Tampered(string summaryText)
    {
        JsonObject s = JsonNode.Parse(summaryText)!.AsObject();
        s["git_tamper"] = new JsonArray("config");
        return s.ToJsonString();
    }

    private static void AssertNothingOfTheNewRun(string root, string marker)
    {
        Assert.False(File.Exists(marker), "the worker ran");
        _ = Assert.Single(Directory.GetDirectories(Path.Combine(root, "runs")));
        Assert.False(Directory.Exists(Path.Combine(root, "inbox")), "an inbox was made");
        _ = Assert.Single(File.ReadAllLines(Path.Combine(root, "runs.jsonl")));
    }

    // ---- the folder swapped between the validation and the summary.json read ----

    /// <summary>
    /// The #373 refusal of a pinned run dir that is no longer the validated folder after git found the workspace root,
    /// whole but for the reason in the middle (<c>ReadPinned</c>'s).
    /// </summary>
    internal const string AfterGit = "--continue-from: after git found the workspace root, the run dir ";

    internal const string RootEnding = " (#373: the workspace root must be proven to hold the run dir that was validated); look at that run dir and launch again";

    /// <summary>
    /// The validated run dir is moved away and a look-alike (a copy: status.json naming the run, report.md, task.md) put
    /// at its path, after the validation, during the git call that finds the workspace root (the cwd's probe,
    /// <see cref="AtCwdProbe"/>; before summary.json is read). One row: the look-alike's summary would allow and the real one refuses (git tamper); the other: the
    /// look-alike's refuses and the real one allows. Either way the launch is refused, exit 2, by the #373 check after
    /// git (before any run file is read), naming the run dir and "not the folder that was validated": the look-alike's
    /// summary decides nothing, and its task never reaches a new run. (No git call is left between that check and the
    /// summary.json read: the read's own pin check is ContinueFromPinnedTests.RunFileText_of_a_run_dir_swapped_for_a_look_alike_….)
    /// </summary>
    [Theory]
    [InlineData("the look-alike allows, the real one refuses")]
    [InlineData("the look-alike refuses, the real one allows")]
    public async Task A_folder_swapped_while_git_finds_the_workspace_root_is_refused_after_git_and_the_swapped_in_summary_never_decidesAsync(string row)
    {
        SkipUnlessLinux();
        string root = _dirs.NewRoot();
        string state = _dirs.Create("lw-cfrl-state");
        string firstDir = await FirstRunAsync(root, state);
        string scratch = _dirs.Create("lw-cfrl-scratch");
        string summaryPath = Path.Combine(firstDir, ContinueFrom.SummaryFile);
        string clean = await File.ReadAllTextAsync(summaryPath, TestContext.Current.CancellationToken);
        bool lookAlikeAllows = row.StartsWith("the look-alike allows", StringComparison.Ordinal);
        string lookAlikeSummary = Path.Combine(scratch, "look-alike-summary.json");
        await File.WriteAllTextAsync(lookAlikeSummary, lookAlikeAllows ? clean : Tampered(clean), TestContext.Current.CancellationToken);
        string lookAlikeTask = Path.Combine(scratch, "look-alike-task.md");
        await File.WriteAllTextAsync(lookAlikeTask, "the swapped-in task", TestContext.Current.CancellationToken);
        if (lookAlikeAllows)
        {
            await File.WriteAllTextAsync(summaryPath, Tampered(clean), TestContext.Current.CancellationToken);
        }

        string away = Path.Combine(scratch, "away");
        string swap = "mv " + Q(firstDir) + " " + Q(away) + " && cp -R " + Q(away) + " " + Q(firstDir) + " && cp " + Q(lookAlikeSummary) + " " +
                      Q(summaryPath) + " && cp " + Q(lookAlikeTask) + " " + Q(Path.Combine(firstDir, ContinueFrom.TaskFile));
        string git = GitWrapper(swap, ":");
        string marker = Path.Combine(_dirs.Create("lw-cfrl-mark"), "worker-ran");

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () =>
            await RunAsyncGolden.RunAsync(root, RunAsyncGolden.Worker("touch '" + marker + "'"), Continuing(Path.GetFileName(firstDir), git), stateDir: state)
                .WaitAsync(_noHang, TimeProvider.System, TestContext.Current.CancellationToken));

        Assert.True(File.Exists(Path.Combine(git, "anchored")), "the swap did not run");
        Assert.True(Directory.Exists(away), "the validated folder was not moved away");
        Assert.StartsWith(AfterGit + firstDir + " ", ex.Message, StringComparison.Ordinal);
        Assert.Contains(NotValidated, ex.Message, StringComparison.Ordinal);
        Assert.EndsWith(RootEnding, ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("report.md", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(ContinueFrom.SummaryFile, ex.Message, StringComparison.Ordinal);
        AssertNothingOfTheNewRun(root, marker);
    }

    // ---- summary.json or task.md the rule refuses ----

    /// <summary>
    /// Makes <paramref name="file"/> in <paramref name="runDir"/> a link to a copy of itself in <paramref name="scratch"/>,
    /// a FIFO, or one byte over <see cref="ContinueFrom.ReportLimit"/>; returns the reason the refusal names.
    /// </summary>
    private static async Task<string> SpoilAsync(string runDir, string file, string kind, string scratch)
    {
        string path = Path.Combine(runDir, file);
        if (kind is "link")
        {
            string target = Path.Combine(scratch, "elsewhere-" + file);
            File.Copy(path, target);
            File.Delete(path);
            _ = File.CreateSymbolicLink(path, target);
            return "is a symbolic link";
        }

        File.Delete(path);
        if (kind is "fifo")
        {
            await Fifo.MakeAsync(path);
            return "is not a regular file";
        }

        // Over the cap: the bytes of a valid file, padded with spaces past the limit (still valid JSON / text).
        await File.WriteAllBytesAsync(path, [.. "{}"u8, .. Enumerable.Repeat((byte)' ', ContinueFrom.ReportLimit)], TestContext.Current.CancellationToken);
        return "is larger than 1 MiB";
    }

    [Theory]
    [InlineData("summary.json", "link", false)]
    [InlineData("summary.json", "link", true)]
    [InlineData("summary.json", "fifo", false)]
    [InlineData("summary.json", "fifo", true)]
    [InlineData("summary.json", "over the cap", false)]
    [InlineData("summary.json", "over the cap", true)]
    [InlineData("task.md", "link", false)]
    [InlineData("task.md", "link", true)]
    [InlineData("task.md", "fifo", false)]
    [InlineData("task.md", "fifo", true)]
    [InlineData("task.md", "over the cap", false)]
    [InlineData("task.md", "over the cap", true)]
    public async Task A_summary_json_or_task_md_the_rule_refuses_is_exit_2_with_the_reason_before_the_new_run_existsAsync(string file, string kind, bool byRunId)
    {
        SkipUnlessLinux();
        string root = _dirs.NewRoot();
        string state = _dirs.Create("lw-cfrl-state");
        string firstDir = await FirstRunAsync(root, state);
        string reason = await SpoilAsync(firstDir, file, kind, _dirs.Create("lw-cfrl-scratch"));
        string marker = Path.Combine(_dirs.Create("lw-cfrl-mark"), "worker-ran");

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () =>
            await RunAsyncGolden.RunAsync(root, RunAsyncGolden.Worker("touch '" + marker + "'"), Continuing(byRunId ? Path.GetFileName(firstDir) : firstDir), stateDir: state)
                .WaitAsync(_noHang, TimeProvider.System, TestContext.Current.CancellationToken));

        Assert.StartsWith("--continue-from: the previous run's " + Path.Combine(firstDir, file) + " " + reason + " (#359: ", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("git tamper", ex.Message, StringComparison.Ordinal);
        AssertNothingOfTheNewRun(root, marker);
    }

    [Theory]
    [InlineData("summary.json", false)]
    [InlineData("summary.json", true)]
    [InlineData("task.md", false)]
    [InlineData("task.md", true)]
    public async Task A_missing_summary_json_or_task_md_is_the_finished_run_dir_error_as_beforeAsync(string file, bool byRunId)
    {
        string root = _dirs.NewRoot();
        string state = _dirs.Create("lw-cfrl-state");
        string firstDir = await FirstRunAsync(root, state);
        File.Delete(Path.Combine(firstDir, file));
        string marker = Path.Combine(_dirs.Create("lw-cfrl-mark"), "worker-ran");

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () =>
            await RunAsyncGolden.RunAsync(root, RunAsyncGolden.Worker("touch '" + marker + "'"), Continuing(byRunId ? Path.GetFileName(firstDir) : firstDir), stateDir: state)
                .WaitAsync(_noHang, TimeProvider.System, TestContext.Current.CancellationToken));

        Assert.Equal("--continue-from needs a finished run dir (summary.json + task.md): " + firstDir, ex.Message);
        AssertNothingOfTheNewRun(root, marker);
    }

    /// <summary>
    /// #374 n4: a run whose summary records git tamper and whose task.md the rule refuses (a FIFO, a link) still exits 2
    /// with the task.md refusal — but the refusal names the tamper too (#114: the hint is never lost to the task's own
    /// refusal). Nothing of a new run exists.
    /// </summary>
    [Theory]
    [InlineData("fifo", "is not a regular file")]
    [InlineData("link", "is a symbolic link")]
    public async Task A_tampered_run_whose_task_md_the_rule_refuses_names_the_tamper_in_the_exit_2_refusalAsync(string kind, string reason)
    {
        SkipUnlessLinux();
        string root = _dirs.NewRoot();
        string state = _dirs.Create("lw-cfrl-state");
        string firstDir = await FirstRunAsync(root, state);
        string summaryPath = Path.Combine(firstDir, ContinueFrom.SummaryFile);
        await File.WriteAllTextAsync(summaryPath, Tampered(await File.ReadAllTextAsync(summaryPath, TestContext.Current.CancellationToken)), TestContext.Current.CancellationToken);
        string taskReason = await SpoilAsync(firstDir, ContinueFrom.TaskFile, kind, _dirs.Create("lw-cfrl-scratch"));
        Assert.Equal(reason, taskReason);
        string marker = Path.Combine(_dirs.Create("lw-cfrl-mark"), "worker-ran");

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () =>
            await RunAsyncGolden.RunAsync(root, RunAsyncGolden.Worker("touch '" + marker + "'"), Continuing(Path.GetFileName(firstDir)), stateDir: state)
                .WaitAsync(_noHang, TimeProvider.System, TestContext.Current.CancellationToken));

        Assert.StartsWith("--continue-from: the previous run's " + Path.Combine(firstDir, ContinueFrom.TaskFile) + " " + reason + " (#359: ", ex.Message, StringComparison.Ordinal);
        Assert.Contains("the run's summary also records git tamper", ex.Message, StringComparison.Ordinal);
        Assert.Contains("changed the repository's own git metadata (git tamper)", ex.Message, StringComparison.Ordinal);
        AssertNothingOfTheNewRun(root, marker);
    }

    [Fact]
    public async Task An_unparseable_summary_with_a_refused_task_md_plain_refuses_without_a_tamper_claimAsync()
    {
        // #374's review: the TamperProbe-null path end to end — a summary that does not parse records nothing, so
        // the refused task.md's own refusal stands alone and NO tamper claim is invented.
        SkipUnlessLinux();
        string root = _dirs.NewRoot();
        string state = _dirs.Create("lw-cfrl-state");
        string firstDir = await FirstRunAsync(root, state);
        await File.WriteAllTextAsync(Path.Combine(firstDir, ContinueFrom.SummaryFile), "{not json", TestContext.Current.CancellationToken);
        string taskReason = await SpoilAsync(firstDir, ContinueFrom.TaskFile, "fifo", _dirs.Create("lw-cfrl-scratch"));
        string marker = Path.Combine(_dirs.Create("lw-cfrl-mark"), "worker-ran");

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () =>
            await RunAsyncGolden.RunAsync(root, RunAsyncGolden.Worker("touch '" + marker + "'"), Continuing(Path.GetFileName(firstDir)), stateDir: state)
                .WaitAsync(_noHang, TimeProvider.System, TestContext.Current.CancellationToken));

        Assert.Contains(taskReason + " (#359: ", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("git tamper", ex.Message, StringComparison.Ordinal);
        AssertNothingOfTheNewRun(root, marker);
    }

    // ---- the verdict and the task through the pin ----

    [Fact]
    public async Task A_tampered_summary_read_through_the_pin_still_refuses_with_exit_1Async()
    {
        SkipUnlessLinux();
        string root = _dirs.NewRoot();
        string state = _dirs.Create("lw-cfrl-state");
        string firstDir = await FirstRunAsync(root, state);
        string summaryPath = Path.Combine(firstDir, ContinueFrom.SummaryFile);
        await File.WriteAllTextAsync(summaryPath, Tampered(await File.ReadAllTextAsync(summaryPath, TestContext.Current.CancellationToken)), TestContext.Current.CancellationToken);
        string marker = Path.Combine(_dirs.Create("lw-cfrl-mark"), "worker-ran");

        (int code, string stdout) = await RunAsyncGolden.RunAsync(root, RunAsyncGolden.Worker("touch '" + marker + "'"), Continuing(Path.GetFileName(firstDir)), stateDir: state)
            .WaitAsync(_noHang, TimeProvider.System, TestContext.Current.CancellationToken);

        Assert.Equal(1, code);
        Assert.Contains("continue: refused:", stdout, StringComparison.Ordinal);
        Assert.Contains("git tamper", stdout, StringComparison.Ordinal);
        Assert.False(File.Exists(marker), "the worker ran although the continuation was refused");
    }

    /// <summary>
    /// The previous run's task.md is written once with known bytes (non-ASCII, no trailing blank, no section heading); a
    /// git call after summary.json and task.md were read rewrites it in place (same folder, the pin still holds). The
    /// new run's task.md starts with exactly the bytes that were read, then the continuation heading; the rewrite never
    /// reaches it.
    /// </summary>
    [Fact]
    public async Task The_new_task_carries_the_task_md_bytes_read_through_the_pin_not_a_later_rewriteAsync()
    {
        SkipUnlessLinux();
        string root = _dirs.NewRoot();
        string state = _dirs.Create("lw-cfrl-state");
        string firstDir = await FirstRunAsync(root, state);
        const string Original = "pinned task: grüße ✓\nsecond line, kept as read";
        const string Rewrite = "a task rewritten after the read";
        string taskPath = Path.Combine(firstDir, ContinueFrom.TaskFile);
        await File.WriteAllBytesAsync(taskPath, Encoding.UTF8.GetBytes(Original), TestContext.Current.CancellationToken);
        string rewrite = Path.Combine(_dirs.Create("lw-cfrl-scratch"), "rewrite.md");
        await File.WriteAllTextAsync(rewrite, Rewrite, TestContext.Current.CancellationToken);
        string git = GitWrapper(":", "cp " + Q(rewrite) + " " + Q(taskPath));

        (int code, string stdout) = await RunAsyncGolden.RunAsync(root, RunAsyncGolden.SuccessStream, Continuing(Path.GetFileName(firstDir), git), stateDir: state)
            .WaitAsync(_noHang, TimeProvider.System, TestContext.Current.CancellationToken);

        Assert.True(File.Exists(Path.Combine(git, "after")), "the rewrite did not run");
        Assert.Equal(Rewrite, await File.ReadAllTextAsync(taskPath, TestContext.Current.CancellationToken));
        Assert.Equal(0, code);
        byte[] newTask = await File.ReadAllBytesAsync(Path.Combine(RunAsyncGolden.RunDirFrom(stdout), "task.md"), TestContext.Current.CancellationToken);
        byte[] expected = Encoding.UTF8.GetBytes(Original + Environment.NewLine + Environment.NewLine + Launcher.ContinuationHeading);
        Assert.True(newTask.AsSpan().StartsWith(expected), "the new task does not start with the bytes read: " + Encoding.UTF8.GetString(newTask));
        Assert.DoesNotContain(Rewrite, Encoding.UTF8.GetString(newTask), StringComparison.Ordinal);
    }
}
