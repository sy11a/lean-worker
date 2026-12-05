using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// Spec W4 (P3-07, fix round 3): <see cref="ContinueFrom.ReadByPath"/>, the report read by path used where the
/// one-descriptor read is not available, called directly so it is covered on Linux too. A missing report, or one
/// whose parent is a regular file, is <c>(null, null)</c>; a link is "is a symbolic link" whatever it leads to; a
/// folder is "is not a regular file"; a report of exactly <see cref="ContinueFrom.ReportLimit"/> bytes is read byte for
/// byte and one byte more is "is larger than 1 MiB". #246: every zero-length entry is refused as
/// "is empty or not a regular file" — an empty regular file, and a FIFO or a device (which report a length of 0 and no
/// device flag on Unix), the latter without being opened (no hang).
/// </summary>
public sealed class ContinueFromReadByPathTests : IDisposable
{
    private static readonly TimeSpan _noHang = TimeSpan.FromSeconds(30);

    private readonly TempDirs _dirs = new();

    public void Dispose() => _dirs.Dispose();

    private string Report() => Path.Combine(_dirs.Create("lw-cfrp"), ContinueFrom.ReportFile);

    [Fact]
    public void A_missing_report_is_null_without_a_reason()
    {
        (byte[]? bytes, string? reason) = ContinueFrom.ReadByPath(Report());

        Assert.Null(bytes);
        Assert.Null(reason);
    }

    [Fact]
    public void A_report_whose_parent_is_a_regular_file_is_null_without_a_reason()
    {
        string file = Path.Combine(_dirs.Create("lw-cfrp"), "a-file");
        File.WriteAllText(file, "not a folder");

        (byte[]? bytes, string? reason) = ContinueFrom.ReadByPath(Path.Combine(file, ContinueFrom.ReportFile));

        Assert.Null(bytes);
        Assert.Null(reason);
    }

    [Fact]
    public void An_empty_regular_file_is_refused_as_empty_or_not_a_regular_file()
    {
        string path = Report();
        File.WriteAllBytes(path, []);

        (byte[]? bytes, string? reason) = ContinueFrom.ReadByPath(path);

        // #246: the fallback cannot tell an empty regular file from a FIFO or a device, so it refuses every one.
        Assert.Null(bytes);
        Assert.Equal(StatusFile.EmptyProblem, reason);
        Assert.Equal("is empty or not a regular file", reason);
    }

    [Fact]
    public void A_small_regular_file_is_read_as_its_bytes()
    {
        string path = Report();
        byte[] content = "# report\nsmall\n"u8.ToArray();
        File.WriteAllBytes(path, content);

        (byte[]? bytes, string? reason) = ContinueFrom.ReadByPath(path);

        Assert.Equal(content, bytes);
        Assert.Null(reason);
    }

    [Fact]
    public void A_report_of_exactly_the_limit_is_read_byte_for_byte()
    {
        string path = Report();
        byte[] content = new byte[ContinueFrom.ReportLimit];
        for (int i = 0; i < content.Length; i++)
        {
            content[i] = (byte)((i * 13) + 1);
        }

        File.WriteAllBytes(path, content);

        (byte[]? bytes, string? reason) = ContinueFrom.ReadByPath(path);

        Assert.Equal(content, bytes);
        Assert.Null(reason);
    }

    [Fact]
    public void A_report_one_byte_over_the_limit_is_refused_as_larger_than_one_MiB()
    {
        string path = Report();
        File.WriteAllBytes(path, new byte[ContinueFrom.ReportLimit + 1]);

        (byte[]? bytes, string? reason) = ContinueFrom.ReadByPath(path);

        Assert.Null(bytes);
        Assert.Equal("is larger than 1 MiB", reason);
    }

    [Theory]
    [InlineData("a regular file with content")]
    [InlineData("an empty regular file")]
    [InlineData("nothing")]
    public void A_link_is_refused_as_a_symbolic_link_whatever_it_leads_to(string target)
    {
        string to = Path.Combine(_dirs.Create("lw-cfrp-scratch"), "elsewhere.md");
        if (target is "a regular file with content")
        {
            File.WriteAllText(to, "a report from elsewhere");
        }
        else if (target is "an empty regular file")
        {
            File.WriteAllBytes(to, []);
        }

        string path = Report();
        _ = File.CreateSymbolicLink(path, to);

        (byte[]? bytes, string? reason) = ContinueFrom.ReadByPath(path);

        Assert.Null(bytes);
        Assert.Equal("is a symbolic link", reason);
    }

    [Fact]
    public void A_folder_is_refused_as_not_a_regular_file()
    {
        string path = Report();
        _ = Directory.CreateDirectory(path);

        (byte[]? bytes, string? reason) = ContinueFrom.ReadByPath(path);

        Assert.Null(bytes);
        Assert.Equal("is not a regular file", reason);
    }

    [Fact]
    public async Task A_fifo_is_refused_as_empty_or_not_a_regular_file_without_hangingAsync()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux() || OperatingSystem.IsMacOS(), "a FIFO is made with mkfifo");
        string path = Report();
        await Fifo.MakeAsync(path);

        (byte[]? bytes, string? reason) = await Task.Run(() => ContinueFrom.ReadByPath(path), TestContext.Current.CancellationToken)
            .WaitAsync(_noHang, TimeProvider.System, TestContext.Current.CancellationToken);

        Assert.Null(bytes);
        Assert.Equal("is empty or not a regular file", reason);
    }

    [Fact]
    public async Task A_device_is_refused_as_empty_or_not_a_regular_file_without_hangingAsync()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux() || OperatingSystem.IsMacOS(), "/dev/null is a Unix device");

        (byte[]? bytes, string? reason) = await Task.Run(() => ContinueFrom.ReadByPath("/dev/null"), TestContext.Current.CancellationToken)
            .WaitAsync(_noHang, TimeProvider.System, TestContext.Current.CancellationToken);

        Assert.Null(bytes);
        Assert.Equal("is empty or not a regular file", reason);
    }
}
