// Spec 0.5: the opencode 2 platform package's tarball, unpacked by the launcher itself (gzip, then a strict reader of
// the ustar format with pax `path`/`size` records and GNU long names, the forms npm's tarballs use): no npm and no
// install script, folders and regular files only, every name a plain relative path inside the target, every header's
// checksum checked, bounded in entries and bytes. The caller has checked the tarball's integrity before calling
// Unpack. (The launcher's own reader: the architecture rules allow only the .NET host set, which has no tar reader.)

using System.Globalization;
using System.IO.Compression;
using System.Text;

namespace LeanWorker;

internal static class PackageTarball
{
    /// <summary>
    /// The most bytes the tarball's files may hold in all.
    /// </summary>
    public const long MaxUnpackedBytes = 2L * 1024 * 1024 * 1024;

    /// <summary>
    /// The most entries (headers) the tarball may hold.
    /// </summary>
    public const int MaxEntries = 100_000;

    /// <summary>
    /// The largest pax extended header or GNU long name read.
    /// </summary>
    public const int MaxMetadataBytes = 64 * 1024;

    private const int Block = 512;

    private static readonly UTF8Encoding _strictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>
    /// Unpacks the gzip tarball in <paramref name="tgz"/> into the empty folder <paramref name="destination"/>:
    /// folders (<c>5</c>) and regular files (<c>0</c>, NUL, <c>7</c>) only; a pax header (<c>x</c>) gives the next entry's
    /// <c>path</c> and <c>size</c>, a GNU long name (<c>L</c>) its name, a global pax header (<c>g</c>) is skipped; a
    /// symlink, hard link, device, FIFO or any other type refuses. Every name is a <see cref="SafeRelative"/> path that
    /// stays inside the folder, no file is written twice, a header with a bad checksum or a size not in octal refuses,
    /// and at most <see cref="MaxEntries"/> entries and <see cref="MaxUnpackedBytes"/> bytes are read. File modes keep
    /// only the bits of 755 (no setuid, setgid, sticky, group or other write), plus the owner's read and write; folders
    /// are created with mode 755. Each refusal is a <see cref="LaunchException"/>, invalid UTF-8 in a name or pax
    /// record and a number out of range included.
    /// </summary>
    public static void Unpack(Stream tgz, string destination)
    {
        try
        {
            UnpackEntries(tgz, destination);
        }
        catch (Exception ex) when (ex is ArgumentException or OverflowException)
        {
            throw new LaunchException($"the package is malformed (an invalid name, pax record or number): {ContextLine.Escape(ex.Message)}");
        }
    }

    private static void UnpackEntries(Stream tgz, string destination)
    {
        if (OperatingSystem.IsWindows())
        {
            throw V2HomeFiles.Unsupported();
        }

        using GZipStream gzip = new(tgz, CompressionMode.Decompress, leaveOpen: true);
        byte[] header = new byte[Block];
        string? nextName = null;
        long? nextSize = null;
        long total = 0;
        int count = 0;
        while (ReadHeader(gzip, header))
        {
            if (++count > MaxEntries)
            {
                throw new LaunchException($"the package holds more than {MaxEntries.ToString(CultureInfo.InvariantCulture)} entries");
            }

            char type = (char)header[156];
            long size = nextSize ?? Octal(header, 124, 12, "size");
            string name = nextName ?? HeaderName(header);
            nextName = null;
            nextSize = null;
            switch (type)
            {
                case 'x':
                    {
                        (nextName, nextSize) = Pax(ReadMetadata(gzip, size));
                        break;
                    }

                case 'L':
                    {
                        nextName = CString(ReadMetadata(gzip, size), 0, (int)size);
                        break;
                    }

                default:
                    {
                        total = Extract(gzip, header, name, size, destination, total);
                        break;
                    }
            }
        }
    }

    /// <summary>
    /// Extracts one entry that is not a pax header or long name (see <see cref="Unpack"/>); returns the bytes written
    /// so far, <paramref name="total"/> included.
    /// </summary>
    private static long Extract(Stream stream, byte[] header, string name, long size, string destination, long total)
    {
        if (OperatingSystem.IsWindows())
        {
            throw V2HomeFiles.Unsupported();
        }

        char type = (char)header[156];
        switch (type)
        {
            case 'g':
                {
                    Skip(stream, Padded(size));
                    return total;
                }

            case '5':
                {
                    _ = Directory.CreateDirectory(Inside(destination, name), V2HomeFiles.Mode755);
                    Skip(stream, Padded(size));
                    return total;
                }

            case '0' or '\0' or '7':
                {
                    if (total + size > MaxUnpackedBytes)
                    {
                        throw new LaunchException($"the package unpacks to more than {MaxUnpackedBytes.ToString(CultureInfo.InvariantCulture)} bytes");
                    }

                    WriteFile(stream, Inside(destination, name), size, (UnixFileMode)Octal(header, 100, 8, "mode"));
                    return total + size;
                }

            case '1' or '2' or 'K':
                throw new LaunchException($"the package holds a link ({ContextLine.Escape(name)}), which the install refuses (0.5)");
            default:
                throw new LaunchException($"the package holds an entry of type byte {((int)type).ToString(CultureInfo.InvariantCulture)} ({ContextLine.Escape(name)}), which the install refuses (0.5)");
        }
    }

    /// <summary>
    /// <paramref name="name"/> when it is a relative path of <c>/</c>-separated components, none empty, <c>.</c> or
    /// <c>..</c>, with no backslash and no control, line-break or bidi character; else a <see cref="LaunchException"/>
    /// naming <paramref name="what"/>.
    /// </summary>
    public static string SafeRelative(string name, string what)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (name.Length is 0 || name.StartsWith('/') || name.Contains('\\', StringComparison.Ordinal) || name.Any(c => ContextLine.Refused(c))
            || name.Split('/').Any(part => part is "" or "." or ".."))
        {
            throw new LaunchException($"{what} {ContextLine.Escape(name)} is not a plain relative path (no absolute name, empty, . or .. component, backslash or control character; 0.5)");
        }

        return name;
    }

    /// <summary>
    /// Reads the next header into <paramref name="header"/>; false at the end of the archive (a zero block, or the end
    /// of the stream at a block boundary). A partial block or a bad checksum refuses.
    /// </summary>
    private static bool ReadHeader(Stream stream, byte[] header)
    {
        int n = stream.ReadAtLeast(header, Block, throwOnEndOfStream: false);
        if (n is 0)
        {
            return false;
        }

        if (n < Block)
        {
            throw new LaunchException("the package ends inside a tar header");
        }

        if (Array.TrueForAll(header, b => b is 0))
        {
            return false;
        }

        long sum = 0;
        for (int i = 0; i < Block; i++)
        {
            sum += i is >= 148 and < 156 ? 0x20 : header[i];
        }

        return Octal(header, 148, 8, "checksum") == sum
            ? true
            : throw new LaunchException("the package has a tar header with a bad checksum");
    }

    /// <summary>
    /// The entry's name from its header: <c>prefix/name</c> for a POSIX ustar header with a prefix, else the name.
    /// </summary>
    private static string HeaderName(byte[] header)
    {
        string name = CString(header, 0, 100);
        bool posix = header.AsSpan(257, 6).SequenceEqual("ustar\0"u8);
        string prefix = posix ? CString(header, 345, 155) : string.Empty;
        return prefix.Length is 0 ? name : prefix + "/" + name;
    }

    /// <summary>
    /// The octal number in <paramref name="length"/> bytes at <paramref name="offset"/> (leading spaces, then digits,
    /// ended by a NUL, a space or the field's end); a base-256 or otherwise malformed field refuses.
    /// </summary>
    private static long Octal(byte[] header, int offset, int length, string field)
    {
        int i = offset;
        int end = offset + length;
        while (i < end && header[i] is (byte)' ')
        {
            i++;
        }

        long value = 0;
        int digits = 0;
        for (; i < end && header[i] is >= (byte)'0' and <= (byte)'7'; i++, digits++)
        {
            value = checked((value * 8) + (header[i] - '0'));
        }

        bool ended = i == end || header[i] is 0 or (byte)' ';
        return ended && (digits > 0 || field is not "checksum") && value >= 0
            ? value
            : throw new LaunchException($"the package has a tar header whose {field} is not an octal number");
    }

    /// <summary>
    /// The pax records' <c>path</c> and <c>size</c> (each null when absent); other keys are ignored. Records are
    /// <c>&lt;length&gt; &lt;key&gt;=&lt;value&gt;\n</c>; a malformed record refuses.
    /// </summary>
    private static (string? Path, long? Size) Pax(byte[] data)
    {
        string? path = null;
        long? size = null;
        int pos = 0;
        while (pos < data.Length)
        {
            int space = Array.IndexOf(data, (byte)' ', pos);
            if (space < 0 || !int.TryParse(Encoding.ASCII.GetString(data, pos, space - pos), NumberStyles.None, CultureInfo.InvariantCulture, out int length)
                || length <= space - pos + 1 || length > data.Length - pos || data[pos + length - 1] is not (byte)'\n')
            {
                throw new LaunchException("the package has a malformed pax header");
            }

            string record = _strictUtf8.GetString(data, space + 1, pos + length - space - 2);
            int eq = record.IndexOf('=', StringComparison.Ordinal);
            if (eq <= 0)
            {
                throw new LaunchException("the package has a malformed pax record");
            }

            string key = record[..eq];
            string value = record[(eq + 1)..];
            if (key is "path")
            {
                path = value;
            }
            else if (key is "size")
            {
                size = long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out long s)
                    ? s
                    : throw new LaunchException("the package has a pax size that is not a number");
            }

            pos += length;
        }

        return (path, size);
    }

    private static byte[] ReadMetadata(Stream stream, long size)
    {
        if (size > MaxMetadataBytes)
        {
            throw new LaunchException($"the package has a pax header or long name above {MaxMetadataBytes.ToString(CultureInfo.InvariantCulture)} bytes");
        }

        byte[] data = new byte[size];
        stream.ReadExactly(data);
        Skip(stream, Padded(size) - size);
        return data;
    }

    private static void WriteFile(Stream stream, string path, long size, UnixFileMode mode)
    {
        if (OperatingSystem.IsWindows())
        {
            throw V2HomeFiles.Unsupported();
        }

        _ = Directory.CreateDirectory(Path.GetDirectoryName(path)!, V2HomeFiles.Mode755);
        FileStreamOptions options = new() { Mode = FileMode.CreateNew, Access = FileAccess.Write, UnixCreateMode = (mode & V2HomeFiles.Mode755) | V2HomeFiles.Mode600 };
        using (FileStream file = new(path, options))
        {
            byte[] buffer = new byte[81920];
            long left = size;
            while (left > 0)
            {
                int n = (int)Math.Min(buffer.Length, left);
                stream.ReadExactly(buffer, 0, n);
                file.Write(buffer, 0, n);
                left -= n;
            }
        }

        Skip(stream, Padded(size) - size);
    }

    private static void Skip(Stream stream, long count)
    {
        byte[] buffer = new byte[Block];
        for (long left = count; left > 0; left -= Block)
        {
            stream.ReadExactly(buffer, 0, (int)Math.Min(Block, left));
        }
    }

    private static long Padded(long size) => (size + Block - 1) / Block * Block;

    private static string CString(byte[] bytes, int offset, int length)
    {
        int end = Array.IndexOf(bytes, (byte)0, offset, length);
        return _strictUtf8.GetString(bytes, offset, (end < 0 ? offset + length : end) - offset);
    }

    /// <summary>
    /// The full path of the tar entry <paramref name="name"/> under <paramref name="destination"/>, refused unless it is
    /// a <see cref="SafeRelative"/> name inside it (a folder entry's one trailing <c>/</c> allowed).
    /// </summary>
    private static string Inside(string destination, string name)
    {
        string relative = SafeRelative(name.EndsWith('/') ? name[..^1] : name, "the package entry");
        string full = Path.GetFullPath(Path.Combine(destination, relative));
        return ResolvedPath.IsAtOrUnder(full, destination) && !string.Equals(full, destination, StringComparison.Ordinal)
            ? full
            : throw new LaunchException($"the package entry {ContextLine.Escape(name)} leads outside its folder (0.5)");
    }
}
