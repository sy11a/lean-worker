using System.Globalization;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// #245 (Linux): a run dir accepted from the run index is pinned (<see cref="ContinueFrom.ValidatedRun"/>: its real path
/// and the device, inode and birth time of the folder whose status.json named the run, #374 n2). Every later read of its
/// report
/// (<see cref="ContinueFrom.MissingReport(string, ContinueFrom.ValidatedRun?)"/>, <c>ReportText</c>, <c>CopyReport</c>)
/// opens the run dir again and refuses it, naming the path, unless it is that folder, at the path that was checked, its
/// status.json still names the run and report.md is a regular file directly in it. The refusals close what they open.
/// In the process-state collection (no parallel tests) so the descriptor count of the process is meaningful.
/// </summary>
[Collection("launcher-process-state")]
public sealed class ContinueFromPinnedTests : IDisposable
{
    private const string RunId = "20261201-120000-job";
    private const string Validated = "the validated report";

    private static readonly DateTimeOffset _started = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly TempDirs _dirs = new();

    public void Dispose() => _dirs.Dispose();

    private static Func<string, string?> EnvOf(string state) =>
        name => name == StatusIndex.StateDirVariable ? state : null;

    private static void SkipUnlessLinux() => Assert.SkipUnless(OperatingSystem.IsLinux(), "the run dir is pinned on Linux only");

    /// <summary>
    /// The run dir <paramref name="parts"/> names, made, with a status.json naming <paramref name="run"/> and a report.md
    /// holding <paramref name="report"/>.
    /// </summary>
    private static string Recorded(string report, string run, params string[] parts)
    {
        string dir = Path.Combine(parts);
        _ = Directory.CreateDirectory(dir);
        WriteStatus(dir, run);
        File.WriteAllText(Path.Combine(dir, ContinueFrom.ReportFile), report);
        return dir;
    }

    private static void WriteStatus(string dir, string run) =>
        File.WriteAllText(Path.Combine(dir, RunStatus.FileName), new JsonObject { ["run"] = new JsonObject { ["id"] = run } }.ToJsonString());

    /// <summary>
    /// A runs root with a recorded run dir, pointed at by the run index of a state folder of its own and resolved by run
    /// id: returns the runs root and what <see cref="ContinueFrom.ResolveRun"/> validated.
    /// </summary>
    private (string Root, ContinueFrom.ValidatedRun Run) ValidatedRun()
    {
        string state = _dirs.Create("lw-cfp-state");
        string root = ResolvedPath.Of(_dirs.Create("lw-cfp-root"));
        string runDir = Recorded(Validated, RunId, root, "runs", RunId);
        string folder = StatusIndex.Folder(EnvOf(state))!;
        JsonObject pointer = StatusIndex.Pointer(_started, runDir, "chain-1", parentRun: null, ["claude-session:s1"],
            new JsonObject { ["pid"] = 41233, ["start_ticks"] = 7432110, ["boot_id"] = "b" });
        _ = StatusIndex.Write(folder, StatusIndex.FileName(_started, 41233, 1), pointer);
        ContinueFrom.ValidatedRun run = ContinueFrom.ResolveRun(RunId, EnvOf(state), [root]);
        Assert.Equal(runDir, run.Path);
        _ = Assert.NotNull(run.Folder);
        return (root, run);
    }

    private static string Problem(ContinueFrom.ValidatedRun run) =>
        ContinueFrom.MissingReport(run.Path, run) ?? throw new InvalidOperationException("the report was accepted");

    // ---- the happy path ----

    [Fact]
    public void The_validated_run_dir_is_pinned_and_its_report_is_read_copied_and_handed_on()
    {
        SkipUnlessLinux();
        (_, ContinueFrom.ValidatedRun run) = ValidatedRun();
        NativeMethods.FileIdentity there = NativeMethods.IdentityOf(run.Path, birth: true)!.Value;
        string inbox = Path.Combine(_dirs.Create("lw-cfp-inbox"), "inbox", "job");

        Assert.Equal(ContinueFrom.FolderId.Of(there), run.Folder);
        // #374 n2: the pin carries a birth time, and the folder's own is fresh (this test made the folder).
        _ = Assert.NotNull(run.Folder);
        Assert.Equal(there.Birth!.Value, run.Folder!.Value.Birth);
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        Assert.InRange(run.Folder.Value.Birth.Sec, now - 300, now + 300);
        Assert.Null(ContinueFrom.MissingReport(run.Path, run));
        Assert.Equal(Validated, ContinueFrom.ReportText(run.Path, run));
        Assert.Equal(Validated, File.ReadAllText(ContinueFrom.CopyReport(run.Path, inbox, run)));
        Assert.Equal(Validated, new Options { ContinueFrom = run.Path, ContinueFromRun = run }.PreviousReportText());
        // The same run dir given with a trailing separator is the same path.
        Assert.Null(ContinueFrom.MissingReport(run.Path + Path.DirectorySeparatorChar, run));
    }

    [Fact]
    public void A_run_dir_given_as_a_path_is_not_pinned()
    {
        string state = _dirs.Create("lw-cfp-state");
        string runDir = Recorded(Validated, RunId, _dirs.Create("lw-cfp-root"), "runs", RunId);

        ContinueFrom.ValidatedRun run = ContinueFrom.ResolveRun(runDir, EnvOf(state), []);

        Assert.Equal(runDir, run.Path);
        Assert.Null(run.Folder);
    }

    // ---- the refusals ----

    [Fact]
    public void A_run_dir_renamed_away_and_replaced_after_the_check_is_refused_as_not_the_validated_folder()
    {
        SkipUnlessLinux();
        (_, ContinueFrom.ValidatedRun run) = ValidatedRun();
        Directory.Move(run.Path, run.Path + "-away");
        _ = Recorded("a swapped-in report", RunId, run.Path);
        string inbox = Path.Combine(_dirs.Create("lw-cfp-inbox"), "inbox", "job");

        string problem = Problem(run);

        Assert.Contains("its run dir " + run.Path + " is not the folder that was validated", problem, StringComparison.Ordinal);
        LaunchException text = Assert.Throws<LaunchException>(() => ContinueFrom.ReportText(run.Path, run));
        Assert.Equal(problem, text.Message);
        LaunchException copy = Assert.Throws<LaunchException>(() => ContinueFrom.CopyReport(run.Path, inbox, run));
        Assert.Equal(problem, copy.Message);
        Assert.False(File.Exists(Path.Combine(inbox, ContinueFrom.PreviousReportFile)), "the swapped-in report was copied");
    }

    /// <summary>
    /// #374 n2: the folder at the validated path with the same device and inode but a different birth time — exactly
    /// what a folder deleted and created again in its place carries (the inode number reclaimed, the creation's new
    /// birth time) — is refused as not the validated folder, the reason naming the birth time. Nothing on disk changes:
    /// the refusal comes from the pin alone.
    /// </summary>
    [Fact]
    public void A_folder_recreated_with_the_same_inode_and_a_new_birth_time_is_refused()
    {
        SkipUnlessLinux();
        (_, ContinueFrom.ValidatedRun run) = ValidatedRun();
        (long sec, uint nsec) = run.Folder!.Value.Birth;
        ContinueFrom.ValidatedRun recreated = run with
        {
            Folder = run.Folder.Value with { Birth = (sec + 1, nsec + 1) },
        };
        // Sanity: the folder on disk is untouched, and its identity equals the ORIGINAL pin (only the recorded birth
        // differs from the recreated one).
        Assert.Equal(run.Folder.Value, ContinueFrom.FolderId.Of(NativeMethods.IdentityOf(run.Path, birth: true)!.Value));

        string problem = Problem(recreated);
        Assert.Contains("its run dir " + run.Path + " is not the folder that was validated", problem, StringComparison.Ordinal);
        Assert.Contains("birth time", problem, StringComparison.Ordinal);
        Assert.DoesNotContain("changed while it was opened", problem, StringComparison.Ordinal);
        _ = Assert.Throws<LaunchException>(() => ContinueFrom.ReportText(run.Path, recreated));
    }

    /// <summary>
    /// #374 n2, fail closed: an identity without a birth time (a filesystem that does not report one) has no FolderId —
    /// the pin is never taken from device and inode alone.
    /// </summary>
    [Fact]
    public void FolderId_of_an_identity_without_a_birth_time_is_refused()
    {
        NativeMethods.FileIdentity withoutBirth = new(8, 12, 4213, EntryType.Directory, 1, Birth: null);
        _ = Assert.Throws<IOException>(() => ContinueFrom.FolderId.Of(withoutBirth));
    }

    [Fact]
    public void A_run_dir_other_than_the_validated_path_is_refused()
    {
        SkipUnlessLinux();
        (string root, ContinueFrom.ValidatedRun run) = ValidatedRun();
        string other = Recorded("another report", RunId, root, "runs-other", RunId);

        string? problem = ContinueFrom.MissingReport(other, run);

        Assert.NotNull(problem);
        Assert.Contains(other + " is not the run dir that was validated (" + run.Path + ")", problem, StringComparison.Ordinal);
        _ = Assert.Throws<LaunchException>(() => ContinueFrom.ReportText(other, run));
    }

    [Fact]
    public void A_status_json_rewritten_to_another_run_after_the_check_is_refused()
    {
        SkipUnlessLinux();
        (_, ContinueFrom.ValidatedRun run) = ValidatedRun();
        WriteStatus(run.Path, "20261201-120000-other");

        string problem = Problem(run);

        Assert.Contains(Path.Combine(run.Path, RunStatus.FileName) + " does not name the run " + RunId, problem, StringComparison.Ordinal);
    }

    [Fact]
    public void A_status_json_removed_after_the_check_is_refused()
    {
        SkipUnlessLinux();
        (_, ContinueFrom.ValidatedRun run) = ValidatedRun();
        File.Delete(Path.Combine(run.Path, RunStatus.FileName));

        Assert.Contains(Path.Combine(run.Path, RunStatus.FileName) + " does not exist", Problem(run), StringComparison.Ordinal);
    }

    /// <summary>
    /// The runs folder above the validated run dir is moved away and a link to it put in its place: opening the validated
    /// path reaches the same folder (same device and inode, the last part no link), but the kernel's path of the open
    /// folder (<c>/proc/self/fd</c>) is not the path that was checked.
    /// </summary>
    [Fact]
    public void A_parent_swapped_so_the_open_folder_is_elsewhere_is_refused_as_not_at_the_checked_path()
    {
        SkipUnlessLinux();
        (string root, ContinueFrom.ValidatedRun run) = ValidatedRun();
        string runs = Path.Combine(root, "runs");
        Directory.Move(runs, runs + "-moved");
        _ = Directory.CreateSymbolicLink(runs, runs + "-moved");
        Assert.Equal(ContinueFrom.FolderId.Of(NativeMethods.IdentityOf(run.Path, birth: true)!.Value), run.Folder);

        string problem = Problem(run);

        Assert.Contains("its run dir " + run.Path + " is not at the path that was checked", problem, StringComparison.Ordinal);
        _ = Assert.Throws<LaunchException>(() => ContinueFrom.ReportText(run.Path, run));
    }

    [Theory]
    [InlineData("a file elsewhere")]
    [InlineData("the run dir's own status.json")]
    public void A_link_at_report_md_is_refused_as_a_symbolic_link(string target)
    {
        SkipUnlessLinux();
        (_, ContinueFrom.ValidatedRun run) = ValidatedRun();
        string report = Path.Combine(run.Path, ContinueFrom.ReportFile);
        string to = target is "a file elsewhere" ? Path.Combine(_dirs.Create("lw-cfp-elsewhere"), "elsewhere.md") : Path.Combine(run.Path, RunStatus.FileName);
        if (target is "a file elsewhere")
        {
            File.WriteAllText(to, "a report from elsewhere");
        }

        File.Delete(report);
        _ = File.CreateSymbolicLink(report, to);

        Assert.Contains(report + " is a symbolic link", Problem(run), StringComparison.Ordinal);
    }

    /// <summary>
    /// The link leads to the validated folder itself (same device and inode), and is still refused: the run dir is opened
    /// without following its last part. Linux gives ENOTDIR, not ELOOP, for <c>O_DIRECTORY|O_NOFOLLOW</c> on a link; an
    /// lstat tells the link apart, so the reason reads "is a symbolic link", not "is not a folder".
    /// </summary>
    [Fact]
    public void A_link_at_the_run_dir_to_the_validated_folder_itself_is_refused()
    {
        SkipUnlessLinux();
        (_, ContinueFrom.ValidatedRun run) = ValidatedRun();
        Directory.Move(run.Path, run.Path + "-real");
        _ = Directory.CreateSymbolicLink(run.Path, run.Path + "-real");
        Assert.Equal(ContinueFrom.FolderId.Of(NativeMethods.IdentityOf(run.Path + "-real", birth: true)!.Value), run.Folder);

        string problem = Problem(run);

        Assert.Contains("report.md cannot be read: its run dir " + run.Path + " is a symbolic link", problem, StringComparison.Ordinal);
        Assert.DoesNotContain("is not a folder", problem, StringComparison.Ordinal);
        Assert.DoesNotContain("not the folder that was validated", problem, StringComparison.Ordinal);
        _ = Assert.Throws<LaunchException>(() => ContinueFrom.ReportText(run.Path, run));
    }

    [Fact]
    public void A_run_dir_removed_after_the_check_is_refused_as_gone()
    {
        SkipUnlessLinux();
        (_, ContinueFrom.ValidatedRun run) = ValidatedRun();
        Directory.Delete(run.Path, recursive: true);

        Assert.Contains("its run dir " + run.Path + " is gone", Problem(run), StringComparison.Ordinal);
    }

    // ---- the seam of the /proc check ----

    [Fact]
    public void OpenedPath_is_the_real_path_of_an_open_folder_and_null_for_a_descriptor_that_is_not_open()
    {
        SkipUnlessLinux();
        string real = ResolvedPath.Of(_dirs.Create("lw-cfp-open"));
        int fd = NativeMethods.OpenDirectoryNoFollow(real);
        try
        {
            Assert.Equal(real, ContinueFrom.OpenedPath(fd));
        }
        finally
        {
            NativeMethods.Close(fd);
        }

        Assert.Null(ContinueFrom.OpenedPath(-1));
    }

    // ---- no descriptor leak ----

    private static int OpenDescriptors() => Directory.GetFileSystemEntries("/proc/self/fd").Length;

    /// <summary>
    /// Each refusal after the run dir was opened (another folder, a rewritten status.json, a parent swapped, a link at
    /// report.md) and before (a link at the run dir), repeated: the process's open descriptors do not grow with them.
    /// </summary>
    [Fact]
    public void The_refusals_close_every_descriptor_they_open()
    {
        SkipUnlessLinux();
        Assert.SkipUnless(Directory.Exists("/proc/self/fd"), "needs /proc");
        List<ContinueFrom.ValidatedRun> refused = [];

        (_, ContinueFrom.ValidatedRun swapped) = ValidatedRun();
        Directory.Move(swapped.Path, swapped.Path + "-away");
        _ = Recorded("swapped in", RunId, swapped.Path);
        refused.Add(swapped);

        (_, ContinueFrom.ValidatedRun rewritten) = ValidatedRun();
        WriteStatus(rewritten.Path, "20261201-120000-other");
        refused.Add(rewritten);

        (string root, ContinueFrom.ValidatedRun parent) = ValidatedRun();
        Directory.Move(Path.Combine(root, "runs"), Path.Combine(root, "runs-moved"));
        _ = Directory.CreateSymbolicLink(Path.Combine(root, "runs"), Path.Combine(root, "runs-moved"));
        refused.Add(parent);

        (_, ContinueFrom.ValidatedRun linkedReport) = ValidatedRun();
        File.Delete(Path.Combine(linkedReport.Path, ContinueFrom.ReportFile));
        _ = File.CreateSymbolicLink(Path.Combine(linkedReport.Path, ContinueFrom.ReportFile), Path.Combine(linkedReport.Path, RunStatus.FileName));
        refused.Add(linkedReport);

        (_, ContinueFrom.ValidatedRun linkedDir) = ValidatedRun();
        Directory.Move(linkedDir.Path, linkedDir.Path + "-real");
        _ = Directory.CreateSymbolicLink(linkedDir.Path, linkedDir.Path + "-real");
        refused.Add(linkedDir);

        foreach (ContinueFrom.ValidatedRun run in refused)
        {
            _ = Problem(run); // warm up: whatever the first call opens for good (a lazily loaded library) is not a leak
        }

        const int rounds = 100;
        int before = OpenDescriptors();
        for (int i = 0; i < rounds; i++)
        {
            foreach (ContinueFrom.ValidatedRun run in refused)
            {
                _ = Problem(run);
            }
        }

        int after = OpenDescriptors();

        // A leak of one descriptor on any of the four refusals that open the run dir would add at least 100.
        Assert.True(after - before < rounds / 2,
            string.Create(CultureInfo.InvariantCulture, $"open descriptors went from {before} to {after} over {rounds} rounds of {refused.Count} refusals"));
    }

    // ---- #359: summary.json and task.md through the pin ----

    private const string Summary = """{"status":"error","name":"job"}""";
    private const string TaskText = "the validated task";

    /// <summary>
    /// <see cref="ValidatedRun()"/> with a summary.json and a task.md in the run dir as well.
    /// </summary>
    private (string Root, ContinueFrom.ValidatedRun Run) ValidatedRunWithFiles()
    {
        (string root, ContinueFrom.ValidatedRun run) = ValidatedRun();
        File.WriteAllText(Path.Combine(run.Path, ContinueFrom.SummaryFile), Summary);
        File.WriteAllText(Path.Combine(run.Path, ContinueFrom.TaskFile), TaskText);
        return (root, run);
    }

    private static string RunFileRefusal(ContinueFrom.ValidatedRun run, string file) =>
        Assert.Throws<LaunchException>(() => ContinueFrom.RunFileText(run.Path, run, file)).Message;

    [Fact]
    public void RunFileText_reads_summary_json_and_task_md_of_the_pinned_run_dir_drops_a_byte_order_mark_and_is_null_for_a_missing_file()
    {
        SkipUnlessLinux();
        (_, ContinueFrom.ValidatedRun run) = ValidatedRunWithFiles();
        Options o = new() { ContinueFrom = run.Path, ContinueFromRun = run };

        Assert.Equal(Summary, ContinueFrom.RunFileText(run.Path, run, ContinueFrom.SummaryFile));
        Assert.Equal(TaskText, ContinueFrom.RunFileText(run.Path, run, ContinueFrom.TaskFile));
        Assert.Equal(Summary, o.PreviousSummaryText());
        Assert.Equal(TaskText, o.PreviousTaskText());

        File.WriteAllBytes(Path.Combine(run.Path, ContinueFrom.TaskFile), [0xEF, 0xBB, 0xBF, .. "with a mark"u8]);
        Assert.Equal("with a mark", o.PreviousTaskText());

        File.Delete(Path.Combine(run.Path, ContinueFrom.SummaryFile));
        File.Delete(Path.Combine(run.Path, ContinueFrom.TaskFile));
        Assert.Null(o.PreviousSummaryText());
        Assert.Null(o.PreviousTaskText());
    }

    /// <summary>
    /// The validated run dir renamed away and a look-alike (status.json naming the run, a summary and a task of its own)
    /// put at its path: both reads are refused, naming the file and "not the folder that was validated"; the look-alike's
    /// text is never returned.
    /// </summary>
    [Theory]
    [InlineData("summary.json")]
    [InlineData("task.md")]
    public void RunFileText_of_a_run_dir_swapped_for_a_look_alike_is_refused_naming_the_file_and_not_the_validated_folder(string file)
    {
        SkipUnlessLinux();
        (_, ContinueFrom.ValidatedRun run) = ValidatedRunWithFiles();
        Directory.Move(run.Path, run.Path + "-away");
        _ = Recorded("a swapped-in report", RunId, run.Path);
        File.WriteAllText(Path.Combine(run.Path, ContinueFrom.SummaryFile), """{"status":"error","name":"swapped"}""");
        File.WriteAllText(Path.Combine(run.Path, ContinueFrom.TaskFile), "the swapped-in task");
        Options o = new() { ContinueFrom = run.Path, ContinueFromRun = run };

        string message = RunFileRefusal(run, file);

        Assert.StartsWith("--continue-from: the previous run's " + Path.Combine(run.Path, file) + " ", message, StringComparison.Ordinal);
        Assert.Contains("its run dir " + run.Path + " is not the folder that was validated", message, StringComparison.Ordinal);
        Assert.DoesNotContain("swapped", message, StringComparison.Ordinal);
        LaunchException viaOptions = Assert.Throws<LaunchException>(() => file is "task.md" ? o.PreviousTaskText() : o.PreviousSummaryText());
        Assert.Equal(message, viaOptions.Message);
    }

    [Theory]
    [InlineData("summary.json")]
    [InlineData("task.md")]
    public void RunFileText_with_a_run_dir_other_than_the_validated_path_is_refused(string file)
    {
        SkipUnlessLinux();
        (string root, ContinueFrom.ValidatedRun run) = ValidatedRunWithFiles();
        string other = Recorded("another report", RunId, root, "runs-other", RunId);
        File.WriteAllText(Path.Combine(other, file), "another file");

        LaunchException ex = Assert.Throws<LaunchException>(() => ContinueFrom.RunFileText(other, run, file));

        Assert.Contains(other + " is not the run dir that was validated (" + run.Path + ")", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("another file", ex.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// Makes <paramref name="file"/> of <paramref name="runDir"/> a link to a file elsewhere, a FIFO or one byte over the
    /// limit; returns the reason the refusal names.
    /// </summary>
    private async Task<string> SpoilAsync(string runDir, string file, string kind)
    {
        string path = Path.Combine(runDir, file);
        File.Delete(path);
        if (kind is "link")
        {
            string to = Path.Combine(_dirs.Create("lw-cfp-elsewhere"), file);
            await File.WriteAllTextAsync(to, "from elsewhere", TestContext.Current.CancellationToken);
            _ = File.CreateSymbolicLink(path, to);
            return "is a symbolic link";
        }

        if (kind is "fifo")
        {
            await Fifo.MakeAsync(path);
            return "is not a regular file";
        }

        await File.WriteAllBytesAsync(path, new byte[ContinueFrom.ReportLimit + 1], TestContext.Current.CancellationToken);
        return "is larger than 1 MiB";
    }

    [Theory]
    [InlineData("summary.json", "link")]
    [InlineData("summary.json", "fifo")]
    [InlineData("summary.json", "over the cap")]
    [InlineData("task.md", "link")]
    [InlineData("task.md", "fifo")]
    [InlineData("task.md", "over the cap")]
    public async Task RunFileText_of_a_link_a_fifo_or_a_file_over_the_cap_in_the_pinned_run_dir_is_refused_with_the_reason_without_hangingAsync(string file, string kind)
    {
        SkipUnlessLinux();
        (_, ContinueFrom.ValidatedRun run) = ValidatedRunWithFiles();
        string reason = await SpoilAsync(run.Path, file, kind);

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () =>
            await Task.Run(() => ContinueFrom.RunFileText(run.Path, run, file), TestContext.Current.CancellationToken)
                .WaitAsync(TimeSpan.FromSeconds(30), TimeProvider.System, TestContext.Current.CancellationToken));

        Assert.StartsWith("--continue-from: the previous run's " + Path.Combine(run.Path, file) + " " + reason + " (#359: ", ex.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// #359: the new reads (summary.json and task.md through the pin), accepted and refused (a swapped folder, a link, a
    /// FIFO, over the cap), repeated: the process's open descriptors do not grow with them.
    /// </summary>
    [Fact]
    public async Task The_summary_and_task_reads_close_every_descriptor_they_openAsync()
    {
        SkipUnlessLinux();
        Assert.SkipUnless(Directory.Exists("/proc/self/fd"), "needs /proc");
        List<(ContinueFrom.ValidatedRun Run, string File)> reads = [];

        (_, ContinueFrom.ValidatedRun accepted) = ValidatedRunWithFiles();
        reads.Add((accepted, ContinueFrom.SummaryFile));
        reads.Add((accepted, ContinueFrom.TaskFile));

        (_, ContinueFrom.ValidatedRun swapped) = ValidatedRunWithFiles();
        Directory.Move(swapped.Path, swapped.Path + "-away");
        _ = Recorded("swapped in", RunId, swapped.Path);
        await File.WriteAllTextAsync(Path.Combine(swapped.Path, ContinueFrom.SummaryFile), Summary, TestContext.Current.CancellationToken);
        reads.Add((swapped, ContinueFrom.SummaryFile));

        foreach ((string file, string kind) in new[] { ("summary.json", "link"), ("task.md", "fifo"), ("summary.json", "over the cap"), ("task.md", "link") })
        {
            (_, ContinueFrom.ValidatedRun run) = ValidatedRunWithFiles();
            _ = await SpoilAsync(run.Path, file, kind);
            reads.Add((run, file));
        }

        void ReadAll()
        {
            foreach ((ContinueFrom.ValidatedRun run, string file) in reads)
            {
                try
                {
                    _ = ContinueFrom.RunFileText(run.Path, run, file);
                }
                catch (LaunchException)
                {
                    // A refusal: what counts is what it leaves open.
                }
            }
        }

        ReadAll(); // warm up: whatever the first call opens for good (a lazily loaded library) is not a leak

        const int rounds = 100;
        int before = OpenDescriptors();
        for (int i = 0; i < rounds; i++)
        {
            ReadAll();
        }

        int after = OpenDescriptors();

        // A leak of one descriptor on any of the reads would add at least 100.
        Assert.True(after - before < rounds / 2,
            string.Create(CultureInfo.InvariantCulture, $"open descriptors went from {before} to {after} over {rounds} rounds of {reads.Count} reads"));
    }
}
