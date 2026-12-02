using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// Spec W4 (P3-07) through whole launches: <c>--continue-from</c> by run id (the run index of the launch's state
/// directory resolves it to the run dir), the generation counting up along a chain of continuations, and a previous run
/// without report.md refused (a LaunchException, exit 2) before anything of the new run exists.
/// </summary>
[Collection("launcher-process-state")]
public sealed class ContinueFromLaunchTests : IDisposable
{
    private readonly TempDirs _dirs = new();

    public void Dispose() => _dirs.Dispose();

    // Run dirs are keyed by a second-resolution timestamp.
    private static readonly TimeSpan _nextSecond = TimeSpan.FromMilliseconds(1100);

    private static Action<Options> Continuing(string value)
    {
        return o =>
        {
            o.TaskFile = null;
            o.ContinueFrom = value;
        };
    }

    [Fact]
    public async Task A_run_id_is_resolved_through_the_index_and_each_continuation_counts_one_generation_upAsync()
    {
        string root = _dirs.NewRoot();
        string state = _dirs.Create("lw-cfl-state");
        (_, string first) = await RunAsyncGolden.RunAsync(root, RunAsyncGolden.ErrorStream, stateDir: state);
        string firstDir = RunAsyncGolden.RunDirFrom(first);
        await Task.Delay(_nextSecond, TimeProvider.System, TestContext.Current.CancellationToken);

        (int secondCode, string second) = await RunAsyncGolden.RunAsync(root, RunAsyncGolden.ErrorStream, Continuing(Path.GetFileName(firstDir)), stateDir: state);
        string secondDir = RunAsyncGolden.RunDirFrom(second);
        await Task.Delay(_nextSecond, TimeProvider.System, TestContext.Current.CancellationToken);
        (int thirdCode, string third) = await RunAsyncGolden.RunAsync(root, RunAsyncGolden.SuccessStream, Continuing(Path.GetFileName(secondDir)), stateDir: state);

        Assert.Equal(1, secondCode);
        Assert.Equal(0, thirdCode);
        JsonObject s2 = RunAsyncGolden.Summary(secondDir);
        Assert.Equal(Path.GetFullPath(firstDir), s2["continued_from"]!.GetValue<string>());
        Assert.Equal(Path.GetFileName(firstDir), s2["continuesFrom"]!.GetValue<string>());
        Assert.Equal(2, s2["generation"]!.GetValue<int>());
        JsonObject s3 = RunAsyncGolden.Summary(RunAsyncGolden.RunDirFrom(third));
        Assert.Equal(Path.GetFileName(secondDir), s3["continuesFrom"]!.GetValue<string>());
        Assert.Equal(3, s3["generation"]!.GetValue<int>());
        Assert.Equal(3, StatusFileAssert.Read(RunAsyncGolden.RunDirFrom(third))["run"]!["generation"]!.GetValue<int>());
        // The first run continues nothing: generation 1, continuesFrom null.
        JsonObject s1 = RunAsyncGolden.Summary(firstDir);
        Assert.Null(s1["continuesFrom"]);
        Assert.Equal(1, s1["generation"]!.GetValue<int>());
        Assert.Contains("(generation 3)", third, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_previous_run_without_report_md_is_refused_before_the_new_run_existsAsync()
    {
        string root = _dirs.NewRoot();
        (_, string first) = await RunAsyncGolden.RunAsync(root, RunAsyncGolden.ErrorStream);
        string firstDir = RunAsyncGolden.RunDirFrom(first);
        File.Delete(Path.Combine(firstDir, "report.md"));
        string marker = Path.Combine(_dirs.Create("lw-cfl-mark"), "worker-ran");
        await Task.Delay(_nextSecond, TimeProvider.System, TestContext.Current.CancellationToken);

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () =>
            await RunAsyncGolden.RunAsync(root, RunAsyncGolden.Worker("touch '" + marker + "'"), Continuing(firstDir)));

        Assert.Equal(ContinueFrom.MissingReport(firstDir), ex.Message);
        Assert.False(File.Exists(marker), "the worker ran");
        _ = Assert.Single(Directory.GetDirectories(Path.Combine(root, "runs")));
        Assert.False(Directory.Exists(Path.Combine(root, "inbox")), "an inbox was made");
        _ = Assert.Single(await File.ReadAllLinesAsync(Path.Combine(root, "runs.jsonl"), TestContext.Current.CancellationToken));
    }

    /// <summary>
    /// W4: a previous run whose report.md is a link, a folder or over the 1 MiB cap is refused with the reason (a
    /// LaunchException, exit 2) before anything of the new run exists, whether the run dir is given or reached by run id.
    /// </summary>
    [Theory]
    [InlineData("link", false)]
    [InlineData("link", true)]
    [InlineData("folder", false)]
    [InlineData("folder", true)]
    [InlineData("over the cap", false)]
    [InlineData("over the cap", true)]
    public async Task A_previous_report_md_the_rule_refuses_is_refused_with_the_reason_before_the_new_run_existsAsync(string kind, bool byRunId)
    {
        string root = _dirs.NewRoot();
        string state = _dirs.Create("lw-cfl-state");
        (_, string first) = await RunAsyncGolden.RunAsync(root, RunAsyncGolden.ErrorStream, stateDir: state);
        string firstDir = RunAsyncGolden.RunDirFrom(first);
        string reason = ContinueFromTests.SpoilReport(firstDir, kind, _dirs.Create("lw-cfl-scratch"));
        string marker = Path.Combine(_dirs.Create("lw-cfl-mark"), "worker-ran");
        await Task.Delay(_nextSecond, TimeProvider.System, TestContext.Current.CancellationToken);

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () =>
            await RunAsyncGolden.RunAsync(root, RunAsyncGolden.Worker("touch '" + marker + "'"),
                Continuing(byRunId ? Path.GetFileName(firstDir) : firstDir), stateDir: state));

        Assert.StartsWith("--continue-from: the previous run's ", ex.Message, StringComparison.Ordinal);
        Assert.Contains(Path.Combine(Path.GetFileName(firstDir), "report.md") + " " + reason + " (W4: ", ex.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(marker), "the worker ran");
        _ = Assert.Single(Directory.GetDirectories(Path.Combine(root, "runs")));
        Assert.False(Directory.Exists(Path.Combine(root, "inbox")), "an inbox was made");
        _ = Assert.Single(await File.ReadAllLinesAsync(Path.Combine(root, "runs.jsonl"), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_run_id_no_pointer_names_is_the_not_found_errorAsync()
    {
        string root = _dirs.NewRoot();

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () =>
            await RunAsyncGolden.RunAsync(root, RunAsyncGolden.SuccessStream, Continuing("20261201-000000-nobody"), stateDir: _dirs.Create("lw-cfl-state")));

        Assert.StartsWith("--continue-from needs a finished run dir (summary.json + task.md): ", ex.Message, StringComparison.Ordinal);
        Assert.Contains("20261201-000000-nobody", ex.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(root, "runs")), "a run dir was made");
    }
}
