using System.Globalization;
using System.IO.Compression;
using System.Runtime.Versioning;
using System.Text;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The launcher's own unpacking of the opencode 2 platform package (spec 0.5, <see cref="PackageTarball"/>): a gzip
/// ustar archive with pax and GNU long names unpacks into folders and regular files only; an absolute name, a <c>..</c>
/// or <c>.</c> component, a link, a device, a FIFO, a file written twice, a bad header checksum, a truncated archive, a
/// base-256 number, invalid UTF-8 and the entry, size and metadata limits all refuse; file modes lose setuid, setgid
/// and group/other write. Every tarball is built in memory (<see cref="TarBall"/>).
/// </summary>
[UnsupportedOSPlatform("windows")]
public sealed class PackageTarballTests : IDisposable
{
    private const UnixFileMode Forbidden = UnixFileMode.SetUser | UnixFileMode.SetGroup | UnixFileMode.StickyBit | UnixFileMode.GroupWrite | UnixFileMode.OtherWrite;

    private readonly TempDirs _dirs = new();
    private readonly string _target;

    public PackageTarballTests() => _target = Path.Combine(ResolvedPath.Of(_dirs.Create("lw-tar")), "out");

    public void Dispose() => _dirs.Dispose();

    private void Unpack(byte[] tgz)
    {
        _ = Directory.CreateDirectory(_target);
        using MemoryStream stream = new(tgz);
        PackageTarball.Unpack(stream, _target);
    }

    private LaunchException Refused(byte[] tgz)
    {
        LaunchException ex = Assert.Throws<LaunchException>(() => Unpack(tgz));
        Assert.IsNotType<LaunchRefusedException>(ex);
        return ex;
    }

    private string Read(string relative) => File.ReadAllText(Path.Combine(_target, relative));

    // ---- what unpacks ----

    [Fact]
    public void A_normal_ustar_package_unpacks_into_folders_and_regular_files()
    {
        Unpack(TarBall.Package().Gzip());

        Assert.Equal(["package", "package/bin", "package/bin/opencode", "package/package.json"], Opencode2Rig.Tree(_target), StringComparer.Ordinal);
        Assert.Equal("#!/bin/sh\necho 2.4.2\n", Read("package/bin/opencode"));
        Assert.Contains("@opencode/cli-linux-x64", Read("package/package.json"), StringComparison.Ordinal);
        Assert.True(File.GetUnixFileMode(Path.Combine(_target, "package/bin/opencode")).HasFlag(UnixFileMode.UserExecute));
    }

    [Fact]
    public void A_file_without_its_folder_entries_gets_its_folders()
    {
        Unpack(new TarBall().File("package/lib/deep/x.txt", "x"u8.ToArray()).Gzip());

        Assert.Equal("x", Read("package/lib/deep/x.txt"));
    }

    [Fact]
    public void A_file_larger_than_a_block_unpacks_whole()
    {
        byte[] content = [.. Enumerable.Range(0, 3000).Select(i => (byte)(i % 251))];

        Unpack(new TarBall().File("package/big.bin", content).File("package/after.txt", "after"u8.ToArray()).Gzip());

        Assert.Equal(content, File.ReadAllBytes(Path.Combine(_target, "package/big.bin")));
        Assert.Equal("after", Read("package/after.txt"));
    }

    [Theory]
    [InlineData('0')]
    [InlineData('\0')]
    [InlineData('7')]
    public void Each_regular_file_type_unpacks(char type)
    {
        Unpack(new TarBall().Entry("package/f.txt", type, "f"u8.ToArray()).Gzip());

        Assert.Equal("f", Read("package/f.txt"));
    }

    [Fact]
    public void The_ustar_prefix_field_is_joined_to_the_name()
    {
        byte[] header = TarBall.Header("opencode"u8.ToArray(), '0', 2, edit: h => "package/bin"u8.CopyTo(h.AsSpan(345)));

        Unpack(TarBall.GzipBytes([.. new TarBall().Raw(header, "ok"u8.ToArray()).Tar()]));

        Assert.Equal("ok", Read("package/bin/opencode"));
    }

    [Fact]
    public void A_pax_path_longer_than_the_name_field_names_the_next_entry()
    {
        string longName = "package/" + new string('a', 150) + "/file.txt";

        Unpack(new TarBall().Pax(("path", longName), ("mtime", "1700000000.5")).File("package/short", "pax"u8.ToArray()).Gzip());

        Assert.Equal("pax", Read(longName));
        Assert.False(File.Exists(Path.Combine(_target, "package/short")));
    }

    [Fact]
    public void A_pax_size_overrides_the_header_size()
    {
        // The header says 0 bytes, the pax record 5: the content is read as 5 bytes.
        byte[] header = TarBall.Header("package/sized.txt"u8.ToArray(), '0', 0);

        Unpack(TarBall.GzipBytes(new TarBall().Pax(("size", "5")).Raw(header, "sized"u8.ToArray()).Tar()));

        Assert.Equal("sized", Read("package/sized.txt"));
    }

    [Fact]
    public void A_gnu_long_name_names_the_next_entry()
    {
        string longName = "package/" + new string('b', 200) + ".txt";

        Unpack(new TarBall().LongName(longName).File("package/short", "gnu"u8.ToArray()).Gzip());

        Assert.Equal("gnu", Read(longName));
    }

    [Fact]
    public void A_global_pax_header_is_skipped()
    {
        Unpack(new TarBall().Entry("pax_global_header", 'g', Encoding.UTF8.GetBytes(TarBall.PaxRecord("comment", "x"))).File("package/a.txt", "a"u8.ToArray()).Gzip());

        Assert.Equal(["package", "package/a.txt"], Opencode2Rig.Tree(_target), StringComparer.Ordinal);
    }

    [Fact]
    public void A_utf8_name_unpacks()
    {
        Unpack(new TarBall().File("package/café.txt", "c"u8.ToArray()).Gzip());

        Assert.Equal("c", Read("package/café.txt"));
    }

    // ---- modes ----

    [Fact]
    public void Setuid_setgid_sticky_and_group_or_other_write_are_stripped()
    {
        Unpack(new TarBall().File("package/s", "s"u8.ToArray(), Convert.ToInt32("7777", 8)).File("package/w", "w"u8.ToArray(), Convert.ToInt32("666", 8)).Gzip());

        UnixFileMode s = File.GetUnixFileMode(Path.Combine(_target, "package/s"));
        UnixFileMode w = File.GetUnixFileMode(Path.Combine(_target, "package/w"));
        Assert.Equal(UnixFileMode.None, s & Forbidden);
        Assert.Equal(UnixFileMode.None, w & Forbidden);
        Assert.True(s.HasFlag(UnixFileMode.UserExecute | UnixFileMode.UserRead | UnixFileMode.UserWrite), s.ToString());
    }

    [Fact]
    public void A_file_with_no_owner_bits_is_still_readable_and_writable_by_the_owner()
    {
        Unpack(new TarBall().File("package/none", "n"u8.ToArray(), 0).Gzip());

        UnixFileMode mode = File.GetUnixFileMode(Path.Combine(_target, "package/none"));
        Assert.True(mode.HasFlag(UnixFileMode.UserRead | UnixFileMode.UserWrite), mode.ToString());
    }

    // ---- refusals: names ----

    [Theory]
    [InlineData("/etc/x")]
    [InlineData("/package/bin/opencode")]
    [InlineData("../x")]
    [InlineData("package/../../x")]
    [InlineData("package/./x")]
    [InlineData("package//x")]
    [InlineData("./package/x")]
    [InlineData("package\\x")]
    [InlineData("package/x\ny")]
    public void A_name_that_is_not_a_plain_relative_path_is_refused(string name)
    {
        LaunchException ex = Refused(new TarBall().File(name, "x"u8.ToArray()).Gzip());

        Assert.Contains("is not a plain relative path", ex.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(_target)!, "x")));
    }

    [Fact]
    public void A_folder_named_dot_dot_is_refused() =>
        Assert.Contains("is not a plain relative path", Refused(new TarBall().Folder("package/../../escape/").Gzip()).Message, StringComparison.Ordinal);

    [Fact]
    public void A_pax_path_with_dot_dot_is_refused() =>
        Assert.Contains("is not a plain relative path", Refused(new TarBall().Pax(("path", "../escape")).File("package/ok", "x"u8.ToArray()).Gzip()).Message, StringComparison.Ordinal);

    [Fact]
    public void A_gnu_long_name_that_is_absolute_is_refused() =>
        Assert.Contains("is not a plain relative path", Refused(new TarBall().LongName("/tmp/escape").File("package/ok", "x"u8.ToArray()).Gzip()).Message, StringComparison.Ordinal);

    // ---- refusals: entry types ----

    [Theory]
    [InlineData('2')]
    [InlineData('1')]
    [InlineData('K')]
    public void A_link_is_refused(char type)
    {
        LaunchException ex = Refused(new TarBall().Entry("package/bin/opencode", type, [], edit: h => "/bin/sh"u8.CopyTo(h.AsSpan(157))).Gzip());

        Assert.Contains("holds a link (package/bin/opencode)", ex.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(_target, "package/bin/opencode")));
    }

    [Theory]
    [InlineData('3', 51)]
    [InlineData('4', 52)]
    [InlineData('6', 54)]
    [InlineData('S', 83)]
    [InlineData('V', 86)]
    public void A_device_fifo_or_other_type_is_refused(char type, int code)
    {
        LaunchException ex = Refused(new TarBall().Entry("package/dev", type, []).Gzip());

        Assert.Contains("an entry of type byte " + code.ToString(CultureInfo.InvariantCulture) + " (package/dev)", ex.Message, StringComparison.Ordinal);
        Assert.False(Path.Exists(Path.Combine(_target, "package/dev")));
    }

    // ---- refusals: duplicates, damaged and truncated archives ----

    [Fact]
    public void A_file_written_twice_is_refused_and_keeps_the_first_content()
    {
        byte[] tgz = new TarBall().File("package/a.txt", "first"u8.ToArray()).File("package/a.txt", "second"u8.ToArray()).Gzip();

        // An IOException (the file exists; opened CreateNew): opencode2 install turns it into a refusal (Opencode2InstallTests).
        _ = Assert.ThrowsAny<IOException>(() => Unpack(tgz));
        Assert.Equal("first", Read("package/a.txt"));
    }

    [Fact]
    public void A_header_with_a_bad_checksum_is_refused()
    {
        byte[] header = TarBall.Header("package/a.txt"u8.ToArray(), '0', 1);
        header[0] = (byte)'q';

        Assert.Contains("a bad checksum", Refused(TarBall.GzipBytes(new TarBall().Raw(header, "a"u8.ToArray()).Tar())).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_checksum_that_is_not_octal_is_refused()
    {
        byte[] header = TarBall.Header("package/a.txt"u8.ToArray(), '0', 1);
        header[148] = (byte)'9';

        Assert.Contains("checksum is not an octal number", Refused(TarBall.GzipBytes(new TarBall().Raw(header, "a"u8.ToArray()).Tar())).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void An_archive_cut_inside_a_header_is_refused()
    {
        byte[] tgz = new TarBall().Folder("package/").File("package/a.txt", "a"u8.ToArray()).Gzip(TarBall.Block + 100);

        Assert.Contains("ends inside a tar header", Refused(tgz).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void An_archive_cut_inside_a_file_is_refused()
    {
        byte[] content = new byte[2000];
        byte[] tgz = new TarBall().File("package/a.bin", content).Gzip(TarBall.Block + 700);

        // EndOfStreamException, an IOException that opencode2 install turns into a refusal.
        _ = Assert.ThrowsAny<IOException>(() => Unpack(tgz));
    }

    [Fact]
    public void A_file_that_is_not_gzip_is_refused()
    {
        Exception ex = Assert.ThrowsAny<Exception>(() => Unpack(TarBall.Package().Tar()));

        Assert.True(ex is LaunchException or IOException or InvalidDataException, ex.GetType().Name + ": " + ex.Message);
    }

    // ---- refusals: numbers and text ----

    [Fact]
    public void A_base_256_size_is_refused()
    {
        byte[] header = TarBall.Header("package/a.txt"u8.ToArray(), '0', 0, edit: h =>
        {
            Array.Clear(h, 124, 12);
            h[124] = 0x80;
            h[135] = 1;
        });

        Assert.Contains("size is not an octal number", Refused(TarBall.GzipBytes(new TarBall().Raw(header, []).Tar())).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_base_256_mode_is_refused()
    {
        byte[] header = TarBall.Header("package/a.txt"u8.ToArray(), '0', 1, edit: h =>
        {
            Array.Clear(h, 100, 8);
            h[100] = 0x80;
        });

        Assert.Contains("mode is not an octal number", Refused(TarBall.GzipBytes(new TarBall().Raw(header, "a"u8.ToArray()).Tar())).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_pax_size_out_of_range_is_refused()
    {
        // The 12-byte octal size field cannot overflow a long; a pax size can hold more digits than a long.
        LaunchException ex = Refused(new TarBall().Pax(("size", "99999999999999999999999")).File("package/a.txt", "a"u8.ToArray()).Gzip());

        Assert.Contains("pax size that is not a number", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Invalid_utf8_in_a_header_name_is_a_clean_refusal()
    {
        byte[] header = TarBall.Header([.. "package/"u8, 0xff, 0xfe, .. "x"u8], '0', 1);

        LaunchException ex = Refused(TarBall.GzipBytes(new TarBall().Raw(header, "a"u8.ToArray()).Tar()));

        Assert.Contains("the package is malformed", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Invalid_utf8_in_a_pax_record_is_a_clean_refusal()
    {
        byte[] record = [.. "19 path=package/"u8, 0xc3, 0x28, (byte)'\n'];
        Assert.Equal(19, record.Length);

        LaunchException ex = Refused(TarBall.GzipBytes(new TarBall().Raw(TarBall.Header("PaxHeader/x"u8.ToArray(), 'x', record.Length), record).File("package/a", "a"u8.ToArray()).Tar()));

        Assert.Contains("the package is malformed", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Invalid_utf8_in_a_gnu_long_name_is_a_clean_refusal()
    {
        byte[] name = [.. "package/"u8, 0xff, 0];

        LaunchException ex = Refused(TarBall.GzipBytes(new TarBall().Raw(TarBall.Header("././@LongLink"u8.ToArray(), 'L', name.Length), name).File("package/a", "a"u8.ToArray()).Tar()));

        Assert.Contains("the package is malformed", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("5 x\n")]
    [InlineData("abc path=x\n")]
    [InlineData("99 path=x\n")]
    [InlineData("10 pathx\n\n")]
    public void A_malformed_pax_record_is_refused(string records) =>
        Assert.Contains("malformed pax", Refused(new TarBall().Entry("PaxHeader/x", 'x', Encoding.ASCII.GetBytes(records)).File("package/a", "a"u8.ToArray()).Gzip()).Message, StringComparison.Ordinal);

    // ---- refusals: limits ----

    [Fact]
    public void A_file_above_the_unpacked_size_limit_is_refused_before_its_content_is_read()
    {
        // The header alone claims more than MaxUnpackedBytes; no content follows, and none is needed for the refusal.
        byte[] header = TarBall.Header("package/huge.bin"u8.ToArray(), '0', PackageTarball.MaxUnpackedBytes + 1);

        LaunchException ex = Refused(TarBall.GzipBytes([.. header, .. new byte[1024]]));

        Assert.Contains("unpacks to more than " + PackageTarball.MaxUnpackedBytes.ToString(CultureInfo.InvariantCulture), ex.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(_target, "package/huge.bin")));
    }

    [Fact]
    public void A_pax_header_above_the_metadata_limit_is_refused()
    {
        byte[] header = TarBall.Header("PaxHeader/x"u8.ToArray(), 'x', PackageTarball.MaxMetadataBytes + 1);

        LaunchException ex = Refused(TarBall.GzipBytes([.. header, .. new byte[PackageTarball.MaxMetadataBytes + 1024]]));

        Assert.Contains("above " + PackageTarball.MaxMetadataBytes.ToString(CultureInfo.InvariantCulture) + " bytes", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void More_entries_than_the_limit_are_refused()
    {
        // MaxEntries + 1 global pax headers of no content: one block each, nothing written to disk, so the real limit
        // is reached without a seam.
        byte[] header = TarBall.Header("pax_global_header"u8.ToArray(), 'g', 0);
        using MemoryStream output = new();
        using (GZipStream gzip = new(output, CompressionLevel.Fastest, leaveOpen: true))
        {
            for (int i = 0; i <= PackageTarball.MaxEntries; i++)
            {
                gzip.Write(header);
            }
        }

        LaunchException ex = Refused(output.ToArray());

        Assert.Contains("more than " + PackageTarball.MaxEntries.ToString(CultureInfo.InvariantCulture) + " entries", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Exactly_the_entry_limit_is_accepted()
    {
        byte[] header = TarBall.Header("pax_global_header"u8.ToArray(), 'g', 0);
        using MemoryStream output = new();
        using (GZipStream gzip = new(output, CompressionLevel.Fastest, leaveOpen: true))
        {
            for (int i = 0; i < PackageTarball.MaxEntries; i++)
            {
                gzip.Write(header);
            }

            gzip.Write(new byte[2 * TarBall.Block]);
        }

        Unpack(output.ToArray());

        Assert.Empty(Opencode2Rig.Tree(_target));
    }
}
