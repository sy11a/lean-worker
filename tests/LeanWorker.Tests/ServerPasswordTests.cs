using System.Globalization;
using System.Runtime.Versioning;
using System.Text;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The opencode 2 server's password file as the launcher reads it (operator ruling G2): a regular file no one but its
/// owner can access, at most 4096 bytes of strict UTF-8 with no control or bidi character, one trailing line break
/// removed. Every refusal exits 8, names the file and why, and never shows the password.
/// </summary>
[UnsupportedOSPlatform("windows")]
public sealed class ServerPasswordTests : IDisposable
{
    private const string Secret = "TopSecret-4f9c2b";

    private readonly TempDirs _dirs = new();
    private readonly string _dir;

    public ServerPasswordTests() => _dir = _dirs.Create("lw-pw");

    public void Dispose() => _dirs.Dispose();

    private string Write(byte[] content, UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite, string name = "server.password")
    {
        string path = Path.Combine(_dir, name);
        File.WriteAllBytes(path, content);
        File.SetUnixFileMode(path, mode);
        return path;
    }

    private string Write(string content, UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite) =>
        Write(Encoding.UTF8.GetBytes(content), mode);

    private static LaunchRefusedException Refused(string path)
    {
        LaunchRefusedException ex = Assert.Throws<LaunchRefusedException>(() => ServerPassword.Read(path));
        Assert.Equal(LaunchRefused.ServerDown, ex.ExitCode);
        Assert.StartsWith($"the opencode 2 password file {path} cannot be used: ", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(Secret, ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(Secret, ex.Detail ?? string.Empty, StringComparison.Ordinal);
        return ex;
    }

    private static void SkipOnWindows() => Assert.SkipWhen(OperatingSystem.IsWindows(), "file modes are Unix only");

    // ---- accepted ----

    [Theory]
    [InlineData(UnixFileMode.UserRead | UnixFileMode.UserWrite)]
    [InlineData(UnixFileMode.UserRead)]
    [InlineData(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute)]
    public void A_file_only_its_owner_can_access_is_read(UnixFileMode mode)
    {
        SkipOnWindows();

        Assert.Equal(Secret, ServerPassword.Read(Write(Secret, mode)));
    }

    [Theory]
    [InlineData(Secret + "\n")]
    [InlineData(Secret + "\r\n")]
    [InlineData(Secret)]
    public void One_trailing_line_break_is_removed(string content)
    {
        SkipOnWindows();

        Assert.Equal(Secret, ServerPassword.Read(Write(content)));
    }

    [Fact]
    public void A_file_of_exactly_4096_bytes_is_read()
    {
        SkipOnWindows();
        string password = new('p', ServerPassword.MaxBytes);

        Assert.Equal(password, ServerPassword.Read(Write(password)));
    }

    [Fact]
    public void A_password_with_spaces_and_non_ascii_letters_is_read()
    {
        SkipOnWindows();

        string password = "pass w" + (char)0xf6 + "rd " + (char)0x43a + (char)0x43b;

        Assert.Equal(password, ServerPassword.Read(Write(password + "\n")));
    }

    [Fact]
    public void A_symlink_to_a_private_file_is_read()
    {
        SkipOnWindows();
        string target = Write(Secret);
        string link = Path.Combine(_dir, "link");
        _ = File.CreateSymbolicLink(link, target);

        Assert.Equal(Secret, ServerPassword.Read(link));
    }

    // ---- the mode ----

    [Theory]
    [InlineData(UnixFileMode.GroupRead, "640")]
    [InlineData(UnixFileMode.GroupWrite, "620")]
    [InlineData(UnixFileMode.GroupExecute, "610")]
    [InlineData(UnixFileMode.OtherRead, "604")]
    [InlineData(UnixFileMode.OtherWrite, "602")]
    [InlineData(UnixFileMode.OtherExecute, "601")]
    [InlineData(UnixFileMode.GroupRead | UnixFileMode.OtherRead, "644")]
    [InlineData(UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.OtherRead | UnixFileMode.OtherWrite, "666")]
    public void Any_group_or_other_bit_is_refused_with_the_octal_mode(UnixFileMode extra, string octal)
    {
        SkipOnWindows();
        string path = Write(Secret, UnixFileMode.UserRead | UnixFileMode.UserWrite | extra);

        LaunchRefusedException ex = Refused(path);

        Assert.Contains($"its mode is {octal}: the group or others can access it", ex.Message, StringComparison.Ordinal);
        Assert.Contains("chmod 600", ex.Message, StringComparison.Ordinal);
        Assert.Contains("change the password", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_group_readable_file_behind_a_private_symlink_is_refused()
    {
        SkipOnWindows();
        string target = Write(Secret, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);
        string link = Path.Combine(_dir, "link");
        _ = File.CreateSymbolicLink(link, target);

        Assert.Contains("its mode is 640", Refused(link).Message, StringComparison.Ordinal);
    }

    // ---- not a usable file ----

    [Fact]
    public void A_missing_file_is_refused() =>
        Assert.Contains("it does not exist", Refused(Path.Combine(_dir, "absent")).Message, StringComparison.Ordinal);

    [Fact]
    public void A_file_in_a_missing_folder_is_refused() =>
        Assert.Contains("it does not exist", Refused(Path.Combine(_dir, "nope", "server.password")).Message, StringComparison.Ordinal);

    [Fact]
    public void A_dangling_symlink_is_refused()
    {
        SkipOnWindows();
        string link = Path.Combine(_dir, "link");
        _ = File.CreateSymbolicLink(link, Path.Combine(_dir, "nowhere"));

        Assert.Contains("which does not exist", Refused(link).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_directory_is_refused()
    {
        string path = Directory.CreateDirectory(Path.Combine(_dir, "server.password")).FullName;

        Assert.Contains("it is a directory", Refused(path).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void An_empty_file_is_refused()
    {
        SkipOnWindows();

        Assert.Contains("it is empty, or not a regular file", Refused(Write(string.Empty)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_fifo_is_refused_without_blockingAsync()
    {
        string path = Path.Combine(_dir, "server.password");
        await Fifo.MakeAsync(path);
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);

        LaunchRefusedException ex = await Task.Run(() => Refused(path), TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(10), TimeProvider.System, TestContext.Current.CancellationToken);

        Assert.Contains("not a regular file", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_device_is_refused_without_blocking()
    {
        SkipOnWindows();
        Assert.SkipUnless(File.Exists("/dev/zero"), "no /dev/zero here");

        Assert.Contains("not a regular file", Refused("/dev/zero").Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_file_over_4096_bytes_is_refused()
    {
        SkipOnWindows();

        Assert.Contains("it is larger than 4096 bytes", Refused(Write(Secret + new string('p', ServerPassword.MaxBytes))).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void An_unreadable_file_is_refused()
    {
        SkipOnWindows();
        Assert.SkipWhen(Environment.IsPrivilegedProcess, "running as root: mode 000 does not stop a privileged process from reading");

        _ = Refused(Write(Secret, UnixFileMode.None));
    }

    // ---- the content ----

    [Theory]
    [InlineData(Secret + "\u0001")]
    [InlineData(Secret + "\u0000")]
    [InlineData(Secret + "\t")]
    [InlineData(Secret + "\u007f")]
    [InlineData(Secret + "\u0085")]
    [InlineData("a\n" + Secret)]
    [InlineData(Secret + "\n\n")]
    [InlineData(Secret + "\r")]
    [InlineData(Secret + "\r\n\r\n")]
    [InlineData(Secret + "\n\r")]
    public void A_control_or_line_break_character_is_refused(string content)
    {
        SkipOnWindows();

        Assert.Contains("the password holds a control, line-break or bidi character", Refused(Write(content)).Message, StringComparison.Ordinal);
    }

    // The line and paragraph separators and the bidi controls, as code points, at the end and at the start.
    [Theory]
    [InlineData(0x2028)]
    [InlineData(0x2029)]
    [InlineData(0x202a)]
    [InlineData(0x202e)]
    [InlineData(0x2066)]
    [InlineData(0x2069)]
    [InlineData(0x1b)]
    public void A_separator_or_bidi_character_is_refused(int code)
    {
        SkipOnWindows();
        char c = (char)code;

        Assert.Contains("the password holds a control, line-break or bidi character", Refused(Write(Secret + c)).Message, StringComparison.Ordinal);
        Assert.Contains("the password holds a control, line-break or bidi character", Refused(Write(c + Secret)).Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public void A_file_holding_only_a_line_break_is_an_empty_password(string content)
    {
        SkipOnWindows();

        Assert.Contains("it holds an empty password", Refused(Write(content)).Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("546f70c328")]
    [InlineData("546f70ff")]
    [InlineData("546f70e282")]
    [InlineData("eda080")]
    public void Invalid_utf8_is_refused_with_a_fixed_text_that_shows_no_byte_and_no_index(string hex)
    {
        SkipOnWindows();
        string path = Write(Convert.FromHexString(hex));

        LaunchRefusedException ex = Refused(path);

        // Review m2: the reason is the fixed text alone, so no byte of the file (no hex) and no index is in it.
        Assert.Equal($"the opencode 2 password file {path} cannot be used: it is not valid UTF-8", ex.Message);
        Assert.Null(ex.Detail);
    }

    [Fact]
    public void Invalid_utf8_after_the_password_never_shows_the_password()
    {
        SkipOnWindows();
        byte[] content = [.. Encoding.UTF8.GetBytes(Secret), 0xff];
        string path = Write(content);

        LaunchRefusedException ex = Refused(path);

        Assert.Equal($"the opencode 2 password file {path} cannot be used: it is not valid UTF-8", ex.Message);
        Assert.DoesNotContain("FF", ex.Message.Replace(path, string.Empty, StringComparison.Ordinal), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("index", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    // ---- review m3: the owner, a FIFO swapped in, the descriptor ----

    [Fact]
    public void A_file_owned_by_another_uid_is_refused()
    {
        SkipOnWindows();
        // Making a file another uid owns needs root (chown). A system file root owns and others may read stands in for
        // it: the owner is checked on the opened descriptor before the mode, so the refusal names the owner.
        const string Foreign = "/etc/passwd";
        Assert.SkipWhen(Environment.IsPrivilegedProcess, "running as root: root owns the stand-in file, and chown to another uid is not tried");
        Assert.SkipUnless(File.Exists(Foreign) && new FileInfo(Foreign).Length > 0, "no " + Foreign + " to stand in for another uid's file");
        uint owner = OwnerOf(Foreign);
        uint euid = NativeMethods.EffectiveUid();
        Assert.SkipWhen(owner == euid, Foreign + " is owned by this user");

        LaunchRefusedException ex = Assert.Throws<LaunchRefusedException>(() => ServerPassword.Read(Foreign));

        Assert.Equal(LaunchRefused.ServerDown, ex.ExitCode);
        Assert.Equal($"the opencode 2 password file {Foreign} cannot be used: it is owned by uid {owner.ToString(CultureInfo.InvariantCulture)}, not by this user (uid {euid.ToString(CultureInfo.InvariantCulture)})", ex.Message);
    }

    [Fact]
    public void A_private_symlink_to_a_file_owned_by_another_uid_is_refused()
    {
        SkipOnWindows();
        Assert.SkipWhen(Environment.IsPrivilegedProcess, "running as root: root owns the stand-in file");
        Assert.SkipUnless(File.Exists("/etc/passwd") && OwnerOf("/etc/passwd") != NativeMethods.EffectiveUid(), "no file owned by another uid to point at");
        string link = Path.Combine(_dir, "server.password");
        _ = File.CreateSymbolicLink(link, "/etc/passwd");

        Assert.Contains("it is owned by uid", Refused(link).Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// The pre-checks pass on a path while a FIFO is swapped in and out behind it: the path is a symlink whose target
    /// flips (atomic rename) between a private regular file and a FIFO no one writes to. Every read ends within the
    /// bound, with the password or with a "not a regular file" refusal; none blocks on the FIFO.
    /// </summary>
    [Fact]
    public async Task A_fifo_swapped_in_after_the_pre_checks_does_not_blockAsync()
    {
        SkipOnWindows();
        string file = Write(Encoding.UTF8.GetBytes(Secret), name: "regular");
        string fifo = Path.Combine(_dir, "fifo");
        await Fifo.MakeAsync(fifo);
        File.SetUnixFileMode(fifo, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        string path = Path.Combine(_dir, "server.password");
        _ = File.CreateSymbolicLink(path, file);
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        Task swapper = Task.Run(() =>
        {
            string next = Path.Combine(_dir, "next");
            bool toFifo = true;
            while (!stop.IsCancellationRequested)
            {
                _ = File.CreateSymbolicLink(next, toFifo ? fifo : file);
                File.Move(next, path, overwrite: true);
                toFifo = !toFifo;
            }
        }, TestContext.Current.CancellationToken);

        Task<string[]> reader = Task.Run(() => Enumerable.Range(0, 2000).Select(_ => Outcome(path)).ToArray(), TestContext.Current.CancellationToken);

        string[] outcomes;
        try
        {
            outcomes = await reader.WaitAsync(TimeSpan.FromSeconds(30), TimeProvider.System, TestContext.Current.CancellationToken);
        }
        finally
        {
            await stop.CancelAsync();
            await swapper.WaitAsync(TimeSpan.FromSeconds(10), TimeProvider.System, TestContext.Current.CancellationToken);
        }

        Assert.All(outcomes, o => Assert.True(o is "read" || o.Contains("not a regular file", StringComparison.Ordinal), o));
    }

    /// <summary>
    /// One read of <paramref name="path"/>: "read" when it gave the password, else the refusal's message.
    /// </summary>
    private static string Outcome(string path)
    {
        try
        {
            return ServerPassword.Read(path) is Secret ? "read" : "a wrong password";
        }
        catch (LaunchRefusedException ex)
        {
            return ex.Message;
        }
    }

    private static uint OwnerOf(string path)
    {
        int fd = NativeMethods.OpenNonBlocking(path);
        try
        {
            return NativeMethods.StatOf(fd).Uid;
        }
        finally
        {
            NativeMethods.Close(fd);
        }
    }
}
