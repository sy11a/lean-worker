using System.Globalization;
using System.IO.Compression;
using System.Text;

namespace LeanWorker.Tests;

/// <summary>
/// Builds a tar archive in memory, header by header (POSIX ustar, with pax and GNU long-name entries when asked), so
/// the package tests can give <see cref="PackageTarball.Unpack"/> and <c>opencode2 install</c> both well-formed and
/// hostile tarballs without a file on disk or a tar program.
/// </summary>
internal sealed class TarBall
{
    public const int Block = 512;

    private readonly List<byte> _tar = [];

    /// <summary>
    /// The package <c>opencode2 install</c> accepts: <c>package/</c>, <c>package/bin/opencode</c> (a script) and
    /// <c>package/package.json</c>.
    /// </summary>
    public static TarBall Package(string marker = "2.4.2")
    {
        return new TarBall()
            .Folder("package/")
            .Folder("package/bin/")
            .File("package/bin/opencode", Encoding.UTF8.GetBytes("#!/bin/sh\necho " + marker + "\n"), Convert.ToInt32("755", 8))
            .File("package/package.json", Encoding.UTF8.GetBytes("{\"name\":\"@opencode/cli-linux-x64\",\"version\":\"" + marker + "\"}\n"));
    }

    public TarBall Folder(string name, int mode = 493) => Entry(name, '5', [], mode);

    public TarBall File(string name, byte[] content, int mode = 420) => Entry(name, '0', content, mode);

    /// <summary>
    /// One entry: a header for <paramref name="name"/> of <paramref name="type"/> and the size of
    /// <paramref name="content"/> (edited by <paramref name="edit"/> before its checksum is set), then the content
    /// padded to a block.
    /// </summary>
    public TarBall Entry(string name, char type, byte[] content, int mode = 420, Action<byte[]>? edit = null) =>
        Raw(Header(Encoding.UTF8.GetBytes(name), type, content.Length, mode, edit), content);

    /// <summary>
    /// A header given as bytes and its content, padded to a block.
    /// </summary>
    public TarBall Raw(byte[] header, byte[] content)
    {
        _tar.AddRange(header);
        _tar.AddRange(content);
        int pad = (Block - (content.Length % Block)) % Block;
        _tar.AddRange(new byte[pad]);
        return this;
    }

    /// <summary>
    /// A pax extended header (<c>x</c>) holding <paramref name="records"/> for the next entry.
    /// </summary>
    public TarBall Pax(params (string Key, string Value)[] records)
    {
        byte[] data = Encoding.UTF8.GetBytes(string.Concat(records.Select(r => PaxRecord(r.Key, r.Value))));
        return Entry("PaxHeader/x", 'x', data);
    }

    /// <summary>
    /// A GNU long name (<c>L</c>) for the next entry.
    /// </summary>
    public TarBall LongName(string name) => Entry("././@LongLink", 'L', [.. Encoding.UTF8.GetBytes(name), 0]);

    /// <summary>
    /// The archive: the entries and the two zero blocks that end it (unless <paramref name="end"/> is false).
    /// </summary>
    public byte[] Tar(bool end = true)
    {
        byte[] body = [.. _tar];
        return end ? [.. body, .. new byte[2 * Block]] : body;
    }

    /// <summary>
    /// <see cref="Tar"/> gzipped; cut to its first <paramref name="cutTarAt"/> bytes before the gzip when given.
    /// </summary>
    public byte[] Gzip(int? cutTarAt = null)
    {
        byte[] tar = Tar(end: cutTarAt is null);
        return GzipBytes(cutTarAt is { } cut ? tar[..cut] : tar);
    }

    public static byte[] GzipBytes(byte[] data)
    {
        using MemoryStream output = new();
        using (GZipStream gzip = new(output, CompressionLevel.Fastest, leaveOpen: true))
        {
            gzip.Write(data);
        }

        return output.ToArray();
    }

    /// <summary>
    /// A ustar header: name, mode, uid/gid 0, size, mtime 0, the type, the <c>ustar\0</c> magic and version
    /// <c>00</c>; <paramref name="edit"/> runs on it before the checksum is written.
    /// </summary>
    public static byte[] Header(byte[] name, char type, long size, int mode = 420, Action<byte[]>? edit = null)
    {
        byte[] h = new byte[Block];
        name.AsSpan(0, Math.Min(name.Length, 100)).CopyTo(h);
        Octal(h, 100, 8, mode);
        Octal(h, 108, 8, 0);
        Octal(h, 116, 8, 0);
        Octal(h, 124, 12, size);
        Octal(h, 136, 12, 0);
        h[156] = (byte)type;
        "ustar\0"u8.CopyTo(h.AsSpan(257));
        "00"u8.CopyTo(h.AsSpan(263));
        edit?.Invoke(h);
        Checksum(h);
        return h;
    }

    /// <summary>
    /// Writes <paramref name="value"/> in octal into the field, zero-padded and ended by a NUL.
    /// </summary>
    public static void Octal(byte[] h, int offset, int length, long value)
    {
        string digits = Convert.ToString(value, 8).PadLeft(length - 1, '0');
        Encoding.ASCII.GetBytes(digits).CopyTo(h, offset);
        h[offset + length - 1] = 0;
    }

    /// <summary>
    /// Sets the header's checksum: the byte sum with the checksum field read as spaces, six octal digits, NUL, space.
    /// </summary>
    public static void Checksum(byte[] h)
    {
        for (int i = 148; i < 156; i++)
        {
            h[i] = (byte)' ';
        }

        long sum = h.Sum(b => (long)b);
        Encoding.ASCII.GetBytes(Convert.ToString(sum, 8).PadLeft(6, '0')).CopyTo(h, 148);
        h[154] = 0;
        h[155] = (byte)' ';
    }

    /// <summary>
    /// One pax record, <c>&lt;length&gt; &lt;key&gt;=&lt;value&gt;\n</c>, its length counting itself.
    /// </summary>
    public static string PaxRecord(string key, string value)
    {
        int body = Encoding.UTF8.GetByteCount(" " + key + "=" + value + "\n");
        for (int digits = 1; ; digits++)
        {
            int total = body + digits;
            if (total.ToString(CultureInfo.InvariantCulture).Length == digits)
            {
                return total.ToString(CultureInfo.InvariantCulture) + " " + key + "=" + value + "\n";
            }
        }
    }
}
