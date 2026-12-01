using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// Spec W4 (P3-07, fix round 2): on Linux the previous run's report.md is opened once without following a link,
/// checked on that descriptor and read from it. A link is refused (exit 2, "is a symbolic link"), a FIFO is refused as
/// "is not a regular file" without hanging, a report over <see cref="ContinueFrom.ReportLimit"/> is refused, one of
/// exactly the limit or empty is handed on byte for byte, and a missing report, or a run dir path through a regular
/// file, is the "does not exist" refusal. Linux only (elsewhere the layered checks by path apply).
/// </summary>
public sealed class ContinueFromReportReadTests : IDisposable
{
    private const string RunId = "20261201-120000-job";

    private static readonly TimeSpan _noHang = TimeSpan.FromSeconds(30);

    private readonly TempDirs _dirs = new();

    public void Dispose() => _dirs.Dispose();

    private static void SkipUnlessLinux() => Assert.SkipUnless(OperatingSystem.IsLinux(), "report.md is read through one descriptor on Linux only");

    private string RunDir()
    {
        string dir = Path.Combine(_dirs.Create("lw-cfo-root"), RunId);
        _ = Directory.CreateDirectory(dir);
        return dir;
    }

    private string Inbox() => Path.Combine(_dirs.Create("lw-cfo-inbox"), "inbox", "job");

    private static string Report(string runDir) => Path.Combine(runDir, ContinueFrom.ReportFile);

    private static string Refusal(string runDir, string reason)
    {
        return "--continue-from: the previous run's " + Report(runDir) + " " + reason +
               " (W4: the report is handed on only when it is a regular file, not a link, directly in the run dir, of at most 1048576 bytes); " +
               "look at that run dir, or start a fresh run with --task instead";
    }

    private static string Missing(string runDir)
    {
        return "--continue-from needs the previous run's report.md, and " + Report(runDir) +
               " does not exist (W4): that run left no report to continue from; start a fresh run with --task instead";
    }

    /// <summary>
    /// Every way the report is handed on refuses it with <paramref name="expected"/> (a LaunchException, exit 2), and no
    /// inbox is made.
    /// </summary>
    private void AssertRefused(string runDir, string expected)
    {
        string inbox = Inbox();
        Assert.Equal(expected, ContinueFrom.MissingReport(runDir));
        Assert.Equal(expected, Assert.Throws<LaunchException>(() => ContinueFrom.CopyReport(runDir, inbox)).Message);
        Assert.False(Directory.Exists(inbox), "an inbox was made");
        Options o = new() { ContinueFrom = runDir };
        Assert.Equal(expected, Assert.Throws<LaunchException>(() => o.ResolveContinuation([], firstRound: true)).Message);
        Assert.Equal(expected, Assert.Throws<LaunchException>(() => o.PreviousReportText()).Message);
    }

    [Theory]
    [InlineData("a regular file")]
    [InlineData("a folder")]
    [InlineData("nothing")]
    public void A_report_md_that_is_a_link_is_refused_as_a_symbolic_link_whatever_it_leads_to(string target)
    {
        SkipUnlessLinux();
        string runDir = RunDir();
        string scratch = _dirs.Create("lw-cfo-scratch");
        string to = Path.Combine(scratch, "elsewhere.md");
        if (target is "a regular file")
        {
            File.WriteAllText(to, "a report from elsewhere");
        }
        else if (target is "a folder")
        {
            _ = Directory.CreateDirectory(to);
        }

        _ = File.CreateSymbolicLink(Report(runDir), to);

        AssertRefused(runDir, Refusal(runDir, "is a symbolic link"));
    }

    [Fact]
    public async Task A_report_md_that_is_a_fifo_is_refused_as_not_a_regular_file_without_hangingAsync()
    {
        SkipUnlessLinux();
        string runDir = RunDir();
        await Fifo.MakeAsync(Report(runDir));

        await Task.Run(() => AssertRefused(runDir, Refusal(runDir, "is not a regular file")), TestContext.Current.CancellationToken)
            .WaitAsync(_noHang, TimeProvider.System, TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(65_536)]
    public void A_report_md_over_the_limit_is_refused_as_larger_than_one_MiB(int over)
    {
        SkipUnlessLinux();
        string runDir = RunDir();
        File.WriteAllBytes(Report(runDir), new byte[ContinueFrom.ReportLimit + over]);

        AssertRefused(runDir, Refusal(runDir, "is larger than 1 MiB"));
    }

    [Fact]
    public void A_report_md_of_exactly_the_limit_is_handed_on_byte_for_byte()
    {
        SkipUnlessLinux();
        string runDir = RunDir();
        byte[] bytes = new byte[ContinueFrom.ReportLimit];
        for (int i = 0; i < bytes.Length; i++)
        {
            bytes[i] = (byte)((i * 13) + 1);
        }

        File.WriteAllBytes(Report(runDir), bytes);

        Assert.Null(ContinueFrom.MissingReport(runDir));
        Assert.Equal(bytes, ContinueFrom.Report(runDir));
        Assert.Equal(bytes, File.ReadAllBytes(ContinueFrom.CopyReport(runDir, Inbox())));
    }

    [Fact]
    public void An_empty_report_md_is_handed_on_empty()
    {
        SkipUnlessLinux();
        string runDir = RunDir();
        File.WriteAllBytes(Report(runDir), []);

        Assert.Null(ContinueFrom.MissingReport(runDir));
        Assert.Empty(ContinueFrom.Report(runDir));
        Assert.Empty(File.ReadAllBytes(ContinueFrom.CopyReport(runDir, Inbox())));
        Assert.Equal(string.Empty, new Options { ContinueFrom = runDir }.PreviousReportText());
    }

    [Fact]
    public void A_missing_report_md_is_the_does_not_exist_refusal()
    {
        SkipUnlessLinux();
        string runDir = RunDir();

        AssertRefused(runDir, Missing(runDir));
    }

    [Fact]
    public void A_run_dir_path_through_a_regular_file_counts_as_a_report_that_does_not_exist()
    {
        SkipUnlessLinux();
        string file = Path.Combine(_dirs.Create("lw-cfo-root"), "a-file");
        File.WriteAllText(file, "not a folder");
        string runDir = Path.Combine(file, RunId);

        Assert.Equal(Missing(runDir), ContinueFrom.MissingReport(runDir));
        Assert.Equal(Missing(runDir), Assert.Throws<LaunchException>(() => ContinueFrom.CopyReport(runDir, Inbox())).Message);
        Assert.Equal(Missing(runDir), Assert.Throws<LaunchException>(() => new Options { ContinueFrom = runDir }.PreviousReportText()).Message);
    }
}
