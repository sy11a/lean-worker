using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// How context-line.json is read (review fixes M1 and the bounded, strict reads): an unreadable user file is an error,
/// a really missing one is not; the size cap, the empty file, a FIFO and strict UTF-8.
/// </summary>
public sealed class ContextLineReadTests : IDisposable
{
    private const string Minimal = /*lang=json,strict*/ """{"schema":1}""";

    private readonly ContextLineFiles _files = new();

    public void Dispose() => _files.Dispose();

    private LaunchException Refused(Action load)
    {
        LaunchException ex = Assert.Throws<LaunchException>(load);
        Assert.Contains(_files.UserFile, ex.Message, StringComparison.Ordinal);
        return ex;
    }

    // ---- M1: unreadable is an error

    [Fact]
    public void A_user_file_that_is_a_directory_is_refused_naming_the_file()
    {
        _ = Directory.CreateDirectory(_files.UserFile);

        LaunchException ex = Refused(() => _files.Load());

        Assert.Contains("directory", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_user_file_that_is_a_symlink_to_a_directory_is_refused_naming_the_file()
    {
        string target = Directory.CreateDirectory(Path.Combine(_files.Root, "target-dir")).FullName;
        _ = File.CreateSymbolicLink(_files.UserFile, target);

        _ = Refused(() => _files.Load());
    }

    [Fact]
    public void A_dangling_symlink_at_the_user_file_is_refused_naming_the_file()
    {
        _ = File.CreateSymbolicLink(_files.UserFile, Path.Combine(_files.Root, "nowhere"));

        _ = Refused(() => _files.Load());
    }

    [Fact]
    public void A_config_dir_that_is_a_regular_file_is_refused_naming_the_file()
    {
        string notDir = Path.Combine(_files.Root, "not-a-dir");
        File.WriteAllText(notDir, "x");
        ConfigDir dir = new(notDir);

        LaunchException ex = Assert.Throws<LaunchException>(() => ContextLine.Load(dir, _files.Shipped));

        Assert.Contains(dir.File(ContextLine.FileName), ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    [UnsupportedOSPlatform("windows")]
    public void A_config_dir_without_search_permission_is_refused_naming_the_file()
    {
        Assert.SkipWhen(Environment.IsPrivilegedProcess, "running as root: chmod 000 does not stop a privileged process from reading");
        string dirPath = Directory.CreateDirectory(Path.Combine(_files.Root, "locked")).FullName;
        ConfigDir dir = new(dirPath);
        File.WriteAllText(dir.File(ContextLine.FileName), Minimal);
        File.SetUnixFileMode(dirPath, UnixFileMode.None);
        try
        {
            LaunchException ex = Assert.Throws<LaunchException>(() => ContextLine.Load(dir, _files.Shipped));

            Assert.Contains(dir.File(ContextLine.FileName), ex.Message, StringComparison.Ordinal);
        }
        finally
        {
            File.SetUnixFileMode(dirPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    // ---- missing is not an error

    [Fact]
    public void A_missing_config_dir_means_the_shipped_defaults_apply()
    {
        ContextLine line = ContextLine.Load(new ConfigDir(Path.Combine(_files.Root, "no-such-dir")), _files.Shipped);

        Assert.False(line.UserFilePresent);
        Assert.Equal(0.40, line.Default);
        Assert.Equal("default (shipped)", line.DefaultSource);
    }

    [Fact]
    public void A_missing_file_in_an_existing_config_dir_means_the_shipped_defaults_apply()
    {
        Assert.True(Directory.Exists(_files.Config.Root));

        ContextLine line = _files.Load();

        Assert.False(line.UserFilePresent);
        Assert.Equal("default (shipped)", line.DefaultSource);
    }

    // ---- size and type

    private static byte[] Padded(int size)
    {
        byte[] bytes = new byte[size];
        Array.Fill(bytes, (byte)' ');
        byte[] json = Encoding.ASCII.GetBytes(Minimal);
        json.CopyTo(bytes, 0);
        return bytes;
    }

    [Fact]
    public void A_file_over_1_MiB_is_invalid()
    {
        File.WriteAllBytes(_files.UserFile, Padded(ContextLine.MaxBytes + 1));

        LaunchException ex = Refused(() => _files.Load());

        Assert.Contains("larger than", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_file_of_exactly_1_MiB_is_not_refused_for_size()
    {
        File.WriteAllBytes(_files.UserFile, Padded(ContextLine.MaxBytes));

        ContextLine line = _files.Load();

        Assert.True(line.UserFilePresent);
    }

    [Fact]
    public void An_empty_file_is_invalid()
    {
        File.WriteAllBytes(_files.UserFile, []);

        LaunchException ex = Refused(() => _files.Load());

        Assert.Contains("not valid JSON", ex.Message, StringComparison.Ordinal);
    }

    [Fact(Timeout = 30000)]
    public async Task A_FIFO_is_refused_without_blocking_Async()
    {
        Assert.SkipUnless(MakeFifo(_files.UserFile), "mkfifo is not available");

        CancellationToken token = TestContext.Current.CancellationToken;
        Task<LaunchException> load = Task.Run(() => Assert.Throws<LaunchException>(() => _files.Load()), token);
        LaunchException ex = await load.WaitAsync(TimeSpan.FromSeconds(15), TimeProvider.System, token);

        Assert.Contains(_files.UserFile, ex.Message, StringComparison.Ordinal);
    }

    private static bool MakeFifo(string path)
    {
        try
        {
            using Process p = Process.Start(new ProcessStartInfo("mkfifo", [path]) { UseShellExecute = false })!;
            p.WaitForExit();
            return p.ExitCode is 0 && File.Exists(path);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }

    // ---- strict UTF-8

    [Fact]
    public void Invalid_UTF8_bytes_are_invalid()
    {
        byte[] head = Encoding.UTF8.GetBytes(/*lang=json,strict*/ """{"schema":1,"models":{"a/b":{"line":0.3,"reason":"x""");
        byte[] tail = Encoding.UTF8.GetBytes(/*lang=json,strict*/ """y"}}}""");
        File.WriteAllBytes(_files.UserFile, [.. head, 0xFF, 0xFE, .. tail]);

        LaunchException ex = Refused(() => _files.Load());

        Assert.Contains("UTF-8", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_UTF8_byte_order_mark_is_accepted()
    {
        File.WriteAllBytes(_files.UserFile, [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(/*lang=json,strict*/ """{"schema":1,"default":0.30}""")]);

        ContextLine line = _files.Load();

        Assert.Equal(0.30, line.Default);
        Assert.Equal("default (user)", line.DefaultSource);
    }
}
