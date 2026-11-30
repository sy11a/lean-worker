using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace LeanWorker.Harness;

/// <summary>
/// The platform package's tarball for <c>opencode2 install</c> in HX-V3-pins (spec 0.5), with no network: the fetched
/// <c>package.tgz</c> when the cache keeps one whose sha512 is the pinned integrity of
/// <c>tests/harness/opencode-binaries.json</c>; otherwise (tests/harness/fetch-opencode.sh keeps only the unpacked
/// <c>pkg/</c>) a ustar tarball built here from the unpacked package (folders and regular files, a pax <c>path</c> for a
/// long name), whose own sha512 is then the integrity injected in-process.
/// </summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
internal static class PackageTgz
{
    private const int Block = 512;

    /// <summary>
    /// The tarball of <paramref name="version"/>, its integrity, and a line saying where they came from.
    /// </summary>
    public static (byte[] Tarball, string Integrity, string Source) Of(string version)
    {
        // PathOf is <cache>/pkg/package/bin/opencode.
        string cache = OpencodeBinary.PathOf(version);
        for (int i = 0; i < 4; i++)
        {
            cache = Path.GetDirectoryName(cache) ?? cache;
        }

        string pinned = PinnedIntegrity(version);
        string fetched = Path.Combine(cache, "package.tgz");
        if (File.Exists(fetched))
        {
            byte[] bytes = File.ReadAllBytes(fetched);
            if (string.Equals(Integrity(bytes), pinned, StringComparison.Ordinal))
            {
                return (bytes, pinned, "the fetched " + fetched + " with the pinned integrity of opencode-binaries.json");
            }
        }

        byte[] built = Build(Path.Combine(cache, "pkg"));
        return (built, Integrity(built), "a tarball built in-process from " + Path.Combine(cache, "pkg") + " (the cache keeps no package.tgz with the pinned integrity "
            + pinned + "), so the injected integrity is the built tarball's own");
    }

    public static string Integrity(byte[] bytes) => "sha512-" + Convert.ToBase64String(SHA512.HashData(bytes));

    /// <summary>
    /// The integrity <c>tests/harness/opencode-binaries.json</c> pins for <paramref name="version"/>.
    /// </summary>
    public static string PinnedIntegrity(string version)
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "tests", "harness", "opencode-binaries.json")))
        {
            dir = dir.Parent;
        }

        string file = Path.Combine(dir?.FullName ?? throw new InvalidOperationException("tests/harness/opencode-binaries.json is not found above " + AppContext.BaseDirectory), "tests", "harness", "opencode-binaries.json");
        return MeasureRig.Text(JsonNode.Parse(File.ReadAllText(file))?["binaries"]?[version]?["integrity"])
            ?? throw new InvalidOperationException(file + " pins no integrity for " + version);
    }

    /// <summary>
    /// A gzip ustar tarball of the folder <paramref name="pkg"/> (holding <c>package/</c>), entries in ordinal order.
    /// </summary>
    public static byte[] Build(string pkg)
    {
        using MemoryStream output = new();
        using (GZipStream gzip = new(output, CompressionLevel.Fastest, leaveOpen: true))
        {
            foreach (string full in Directory.EnumerateFileSystemEntries(pkg, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
            {
                string relative = Path.GetRelativePath(pkg, full).Replace('\\', '/');
                bool folder = Directory.Exists(full) && new FileInfo(full).LinkTarget is null;
                byte[] content = folder ? [] : File.ReadAllBytes(full);
                int mode = (int)File.GetUnixFileMode(full) & Convert.ToInt32("755", 8);
                Write(gzip, folder ? relative + "/" : relative, folder ? '5' : '0', content, mode);
            }

            gzip.Write(new byte[2 * Block]);
        }

        return output.ToArray();
    }

    private static void Write(Stream tar, string name, char type, byte[] content, int mode)
    {
        byte[] nameBytes = Encoding.UTF8.GetBytes(name);
        if (nameBytes.Length > 100)
        {
            string record = Record("path", name);
            byte[] pax = Encoding.UTF8.GetBytes(record);
            tar.Write(Header("PaxHeader/x"u8.ToArray(), 'x', pax.Length, Convert.ToInt32("644", 8)));
            Padded(tar, pax);
            nameBytes = nameBytes[..100];
        }

        tar.Write(Header(nameBytes, type, content.Length, mode));
        Padded(tar, content);
    }

    private static void Padded(Stream tar, byte[] content)
    {
        tar.Write(content);
        tar.Write(new byte[(Block - (content.Length % Block)) % Block]);
    }

    private static byte[] Header(byte[] name, char type, long size, int mode)
    {
        byte[] h = new byte[Block];
        name.CopyTo(h, 0);
        Octal(h, 100, 8, mode);
        Octal(h, 108, 8, 0);
        Octal(h, 116, 8, 0);
        Octal(h, 124, 12, size);
        Octal(h, 136, 12, 0);
        h[156] = (byte)type;
        "ustar\0"u8.CopyTo(h.AsSpan(257));
        "00"u8.CopyTo(h.AsSpan(263));
        for (int i = 148; i < 156; i++)
        {
            h[i] = (byte)' ';
        }

        long sum = h.Sum(b => (long)b);
        Encoding.ASCII.GetBytes(Convert.ToString(sum, 8).PadLeft(6, '0')).CopyTo(h, 148);
        h[154] = 0;
        return h;
    }

    private static void Octal(byte[] h, int offset, int length, long value)
    {
        Encoding.ASCII.GetBytes(Convert.ToString(value, 8).PadLeft(length - 1, '0')).CopyTo(h, offset);
        h[offset + length - 1] = 0;
    }

    private static string Record(string key, string value)
    {
        int body = Encoding.UTF8.GetByteCount(" " + key + "=" + value + "\n");
        int digits = 1;
        while ((body + digits).ToString(CultureInfo.InvariantCulture).Length != digits)
        {
            digits++;
        }

        return (body + digits).ToString(CultureInfo.InvariantCulture) + " " + key + "=" + value + "\n";
    }
}
