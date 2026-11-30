// The opencode 2 server's password, as a client reads it (operator ruling G2, plan section 9): from the password
// file runtime.json names (default <state>/opencode2/server.password, written by `opencode2 install` next to the
// service.json the server reads), never from an environment variable. The file must be a regular file owned by this
// process's effective uid that no one else can read or write, checked on the one handle it is read through (opened
// non-blocking, so a FIFO cannot hang the launch), with a size limit. Every failure refuses the
// launch with exit 8 (fail closed) and says why; the password itself is never printed.

using System.Globalization;
using System.Text;

namespace LeanWorker;

internal static class ServerPassword
{
    /// <summary>
    /// The largest password file read, in bytes.
    /// </summary>
    public const int MaxBytes = 4096;

    /// <summary>
    /// The mode bits that refuse the file: any access for the group or for others.
    /// </summary>
    public const UnixFileMode GroupOrOther = UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
                                            | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;

    /// <summary>
    /// The password in <paramref name="file"/>: its text with one trailing line break removed. Throws
    /// <see cref="LaunchRefusedException"/> (exit 8) when the file is missing, a symlink to nothing, a directory, empty or not a
    /// regular file, not owned by this process's effective uid, readable or writable by the group or others, larger
    /// than <see cref="MaxBytes"/>, not UTF-8 (a fixed text: no byte or index of the password is shown), or holds an
    /// empty password or a control character, and on any other read error. Linux only (refused elsewhere).
    /// </summary>
    public static string Read(string file)
    {
        ArgumentNullException.ThrowIfNull(file);
        try
        {
            return ReadChecked(file);
        }
        catch (LaunchRefusedException)
        {
            throw;
        }
        catch (DecoderFallbackException)
        {
            // Its message names the invalid bytes and their index: bytes of the password and a hint of its length.
            throw Refused(file, "it is not valid UTF-8");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException
                                       or LaunchException or InvalidOperationException)
        {
            throw Refused(file, ContextLine.Escape(ex.Message));
        }
    }

    private static string ReadChecked(string file)
    {
        if (!OperatingSystem.IsLinux())
        {
            throw Refused(file, "its owner and mode can be checked on Linux only");
        }

        RefuseBeforeOpen(file);

        // O_NONBLOCK: a FIFO swapped in after RefuseBeforeOpen cannot block the open; the handle's type, owner and
        // mode are then checked on the file that was opened, not on a path that may have changed.
        byte[] buffer = new byte[MaxBytes + 1];
        int n;
        int fd = NativeMethods.OpenNonBlocking(file);
        try
        {
            (uint owner, int mode, bool regular) = NativeMethods.StatOf(fd);
            if (!regular)
            {
                throw Refused(file, "it is not a regular file");
            }

            uint euid = NativeMethods.EffectiveUid();
            if (owner != euid)
            {
                throw Refused(file, $"it is owned by uid {owner.ToString(CultureInfo.InvariantCulture)}, not by this user (uid {euid.ToString(CultureInfo.InvariantCulture)})");
            }

            RefuseShared((UnixFileMode)mode, file);
            n = NativeMethods.ReadFully(fd, buffer);
        }
        finally
        {
            NativeMethods.Close(fd);
        }

        if (n > MaxBytes)
        {
            throw Refused(file, $"it is larger than {MaxBytes.ToString(CultureInfo.InvariantCulture)} bytes");
        }

        return Password(new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(buffer, 0, n), file);
    }

    /// <summary>
    /// Refuses, before it is opened, a path that is a directory, missing (a broken symlink included), empty or not a
    /// regular file: a FIFO, a device or a socket reports a size of 0. (A path swapped after this is caught on the
    /// handle: the open does not block, and the type is checked there again.)
    /// </summary>
    private static void RefuseBeforeOpen(string file)
    {
        if (Directory.Exists(file))
        {
            throw Refused(file, "it is a directory");
        }

        FileInfo info = new(file);
        FileSystemInfo target = info.LinkTarget is null ? info : info.ResolveLinkTarget(returnFinalTarget: true) ?? info;
        if (!target.Exists)
        {
            throw Refused(file, info.LinkTarget is { } link
                ? $"it is a symlink to {ContextLine.Escape(link)}, which does not exist"
                : "it does not exist (opencode2 install writes it)");
        }

        if (target is FileInfo { Length: > 0 })
        {
            return;
        }

        throw Refused(file, "it is empty, or not a regular file");
    }

    /// <summary>
    /// Refuses the opened file when its group or others have any access to it, given the mode read on the handle: the
    /// mode of the file that is read, not of a path swapped after a check.
    /// </summary>
    private static void RefuseShared(UnixFileMode mode, string file)
    {
        if ((mode & GroupOrOther) is UnixFileMode.None)
        {
            return;
        }

        string octal = Convert.ToString((int)mode & 0x1FF, 8).PadLeft(3, '0');
        throw Refused(file, $"its mode is {octal}: the group or others can access it (it must be 600 or 400; chmod 600 it, and change the password if others may have read it)");
    }

    /// <summary>
    /// The password in the file's text: one trailing line break removed; empty, or holding a control, line-break or
    /// bidi character, refused.
    /// </summary>
    private static string Password(string text, string file)
    {
        string password = text;
        if (text.EndsWith("\r\n", StringComparison.Ordinal))
        {
            password = text[..^2];
        }
        else if (text.EndsWith('\n'))
        {
            password = text[..^1];
        }

        if (password.Length is 0)
        {
            throw Refused(file, "it holds an empty password");
        }

        return password.Any(c => char.IsControl(c) || ContextLine.Refused(c))
            ? throw Refused(file, "the password holds a control, line-break or bidi character")
            : password;
    }

    private static LaunchRefusedException Refused(string file, string why) =>
        new(LaunchRefused.ServerDown, $"the opencode 2 password file {ContextLine.Escape(file)} cannot be used: {why}");
}
