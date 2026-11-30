// The opencode 2 server's password, as a client reads it (operator ruling G2, plan section 9): from the password
// file runtime.json names (default <state>/opencode2/server.password, written by `opencode2 install` next to the
// service.json the server reads), never from an environment variable. The file must be a regular file no one but its
// owner can read or write; it is read once through one opened handle, with a size limit. Every failure refuses the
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
    /// regular file, readable or writable by the group or others, larger than <see cref="MaxBytes"/>, not UTF-8, or
    /// holds an empty password or a control character, and on any other read error.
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
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException
                                       or DecoderFallbackException or LaunchException or InvalidOperationException)
        {
            throw Refused(file, ContextLine.Escape(ex.Message));
        }
    }

    private static string ReadChecked(string file)
    {
        RefuseBeforeOpen(file);
        using FileStream stream = new(file, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (!stream.CanSeek)
        {
            throw Refused(file, "it is not a regular file");
        }

        RefuseShared(stream, file);
        byte[] buffer = new byte[MaxBytes + 1];
        int n = StreamRead.ReadFully(stream, buffer);
        if (n > MaxBytes)
        {
            throw Refused(file, $"it is larger than {MaxBytes.ToString(CultureInfo.InvariantCulture)} bytes");
        }

        return Password(new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(buffer, 0, n), file);
    }

    /// <summary>
    /// Refuses, before it is opened, a path that is a directory, missing (a broken symlink included), empty or not a
    /// regular file: a FIFO, a device or a socket reports a size of 0, so opening one never blocks.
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
    /// Refuses the opened file when its group or others have any access to it, checked on the handle: the mode of the
    /// file that is read, not of a path swapped after a check.
    /// </summary>
    private static void RefuseShared(FileStream stream, string file)
    {
        if (OperatingSystem.IsWindows())
        {
            throw Refused(file, "its mode cannot be checked on Windows");
        }

        UnixFileMode mode = File.GetUnixFileMode(stream.SafeFileHandle);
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
