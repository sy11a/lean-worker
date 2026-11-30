using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using Xunit;

namespace LeanWorker.Harness;

/// <summary>
/// Issue #203: tests of the widened v1 read-only belt (the five folders, missing ones fail closed, the mount table),
/// the symlink-resolving guard (<see cref="RealPath"/>) and run.sh's list. Every case works in a fresh temp directory
/// with a fake home; none starts opencode or bwrap.
/// </summary>
public sealed class HarnessBeltSelfTests : IDisposable
{
    private const string NothingStarted = HarnessSelfTests.NothingStarted;

    private static readonly TimeSpan _bound = TimeSpan.FromSeconds(30);

    private static readonly Func<string, Stream> _refuseProbe = _ => throw new IOException("Read-only file system", V1ReadOnlyBelt.Erofs);

    private static readonly string[] _v1Folders = [".local/share/opencode", ".local/state/opencode", ".config/opencode", ".cache/opencode", ".opencode"];

    private readonly string _base = Directory.CreateTempSubdirectory("lw-belt-").FullName;

    /// <summary>
    /// The real path of the temp directory, so expected values are spelled the way the resolver gives them.
    /// </summary>
    private readonly string _real;

    /// <summary>
    /// Resolves the temp directory once.
    /// </summary>
    public HarnessBeltSelfTests() => _real = RealPath.Resolve(_base);

    /// <summary>
    /// Every v1 folder, one theory row each.
    /// </summary>
    public static TheoryData<string> V1Folders => [.. _v1Folders];

    /// <summary>
    /// Every variable the guard checks, one theory row each.
    /// </summary>
    public static TheoryData<string> Variables => [.. HarnessHome.IsolatedVariables];

    /// <summary>
    /// Deletes the fake homes of the test.
    /// </summary>
    public void Dispose() => Directory.Delete(_base, recursive: true);

    // ---- the folder list ----

    /// <summary>
    /// The belt covers the five v1 folders, in run.sh's order.
    /// </summary>
    [Fact]
    public void Belt_folders_are_the_five_v1_folders() => Assert.Equal(_v1Folders, V1ReadOnlyBelt.Folders, StringComparer.Ordinal);

    /// <summary>
    /// run.sh's loop lists the same folders as <see cref="V1ReadOnlyBelt.Folders"/>, in the same order.
    /// </summary>
    [Fact]
    public void Run_sh_lists_the_belt_folders_in_the_same_order()
    {
        string[] loops = [.. File.ReadAllLines(RunSh()).Select(line => line.Trim()).Where(line => line.StartsWith("for f in ", StringComparison.Ordinal))];

        string loop = Assert.Single(loops);
        Assert.EndsWith("; do", loop, StringComparison.Ordinal);
        string[] listed = loop["for f in ".Length..^"; do".Length].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(V1ReadOnlyBelt.Folders, listed, StringComparer.Ordinal);
    }

    /// <summary>
    /// TMPDIR is one of the isolated variables the guard checks.
    /// </summary>
    [Fact]
    public void Isolated_variables_include_TMPDIR() => Assert.Contains("TMPDIR", HarnessHome.IsolatedVariables, StringComparer.Ordinal);

    // ---- V1ReadOnlyBelt.Require ----

    /// <summary>
    /// A home whose five folders exist, refuse a probe and sit on a read-only mount passes; the mount table is asked
    /// once.
    /// </summary>
    [Fact]
    public void Belt_passes_when_every_folder_exists_refuses_and_is_on_a_read_only_mount()
    {
        string home = FullV1Home(Path.Combine(_base, "home"));
        string mounts = ReadOnlyMountInfo(home);
        int asked = 0;

        V1ReadOnlyBelt.Require(home, _refuseProbe, () =>
        {
            asked++;
            return mounts;
        });

        Assert.Equal(1, asked);
    }

    /// <summary>
    /// One missing v1 folder fails closed even when the others are fine; the message names it and run.sh, and the
    /// belt does not create it.
    /// </summary>
    [Theory]
    [MemberData(nameof(V1Folders))]
    public void Belt_throws_for_one_missing_folder_and_does_not_create_it(string folder)
    {
        string home = FullV1Home(Path.Combine(_base, "home"));
        string dir = Path.GetFullPath(Path.Combine(home, folder));
        Directory.Delete(dir);
        string mounts = ReadOnlyMountInfo(home);

        InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() => V1ReadOnlyBelt.Require(home, _refuseProbe, () => mounts));

        Assert.Contains(dir + " does not exist", ex.Message, StringComparison.Ordinal);
        Assert.Contains("tests/harness/run.sh", ex.Message, StringComparison.Ordinal);
        Assert.Contains(NothingStarted, ex.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(dir));
    }

    /// <summary>
    /// A v1 entry that is a file, not a folder, counts as missing.
    /// </summary>
    [Fact]
    public void Belt_throws_when_a_folder_is_a_file()
    {
        string home = FullV1Home(Path.Combine(_base, "home"));
        string dir = Path.Combine(home, ".opencode");
        Directory.Delete(dir);
        File.WriteAllText(dir, "x");
        string mounts = ReadOnlyMountInfo(home);

        InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() => V1ReadOnlyBelt.Require(home, _refuseProbe, () => mounts));

        Assert.Contains(dir + " does not exist (or is not a folder)", ex.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// When no folder exists the mount table is not read; the missing folders are still refused.
    /// </summary>
    [Fact]
    public void Belt_does_not_read_the_mount_table_when_no_folder_exists()
    {
        string home = Path.Combine(_base, "bare");
        _ = Directory.CreateDirectory(home);
        int asked = 0;

        InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() => V1ReadOnlyBelt.Require(home, _refuseProbe, () =>
        {
            asked++;
            return string.Empty;
        }));

        Assert.Contains("does not exist", ex.Message, StringComparison.Ordinal);
        Assert.Equal(0, asked);
    }

    /// <summary>
    /// Folders that refuse the probe but whose mount is read-write (or that no mount line covers) are refused.
    /// </summary>
    [Fact]
    public void Belt_throws_when_a_folder_is_not_on_a_read_only_mount()
    {
        string home = FullV1Home(Path.Combine(_base, "home"));
        string realHome = RealPath.Resolve(home);
        string readWrite = "36 25 0:32 / " + realHome + " rw,relatime shared:1 - tmpfs tmpfs rw\n";
        string oneReadOnly = readWrite + "37 36 0:33 / " + Path.Combine(realHome, ".opencode") + " ro,relatime - tmpfs tmpfs rw\n";

        foreach (string mounts in new[] { readWrite, oneReadOnly, "no mount table here", string.Empty })
        {
            InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() => V1ReadOnlyBelt.Require(home, _refuseProbe, () => mounts));

            Assert.Contains("is not on a read-only mount", ex.Message, StringComparison.Ordinal);
            Assert.Contains(NothingStarted, ex.Message, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// A mount table that cannot be read fails closed.
    /// </summary>
    [Fact]
    public void Belt_throws_when_the_mount_table_cannot_be_read()
    {
        string home = FullV1Home(Path.Combine(_base, "home"));
        string missing = Path.Combine(_base, "no-mountinfo");

        InvalidOperationException direct = Assert.Throws<InvalidOperationException>(() => V1ReadOnlyBelt.ReadMountInfo(missing));
        InvalidOperationException viaRequire = Assert.Throws<InvalidOperationException>(
            () => V1ReadOnlyBelt.Require(home, _refuseProbe, () => V1ReadOnlyBelt.ReadMountInfo(missing)));

        foreach (InvalidOperationException ex in new[] { direct, viaRequire })
        {
            Assert.Contains("cannot read " + missing, ex.Message, StringComparison.Ordinal);
            Assert.Contains(NothingStarted, ex.Message, StringComparison.Ordinal);
        }
    }

    // ---- V1ReadOnlyBelt.IsOnReadOnlyMount ----

    /// <summary>
    /// The per-mount options (field 6) decide; the super options after the separator do not.
    /// </summary>
    [Fact]
    public void Mountinfo_reads_ro_and_rw_from_the_per_mount_options()
    {
        Assert.True(V1ReadOnlyBelt.IsOnReadOnlyMount("/data/x", Line("/data", "ro,nosuid")));
        Assert.True(V1ReadOnlyBelt.IsOnReadOnlyMount("/data", Line("/data", "nosuid,ro")));
        Assert.True(V1ReadOnlyBelt.IsOnReadOnlyMount("/data/", Line("/data", "ro")));
        Assert.False(V1ReadOnlyBelt.IsOnReadOnlyMount("/data/x", Line("/data", "rw,relatime")));
        Assert.False(V1ReadOnlyBelt.IsOnReadOnlyMount("/data/x", "36 25 0:32 / /data rw,relatime shared:1 - ext4 /dev/sda1 ro\n"));
        Assert.False(V1ReadOnlyBelt.IsOnReadOnlyMount("/data/x", Line("/data", "rox,nosuid")));
    }

    /// <summary>
    /// The longest mount point that is the folder or a parent of it wins, a sibling with the same prefix does not
    /// count, and of two equal mount points the later line (the one on top) wins.
    /// </summary>
    [Fact]
    public void Mountinfo_the_longest_matching_mount_point_wins()
    {
        Assert.False(V1ReadOnlyBelt.IsOnReadOnlyMount("/a/b", Line("/", "ro") + Line("/a", "rw")));
        Assert.True(V1ReadOnlyBelt.IsOnReadOnlyMount("/a/b/c", Line("/", "rw") + Line("/a/b", "ro") + Line("/a", "rw")));
        Assert.True(V1ReadOnlyBelt.IsOnReadOnlyMount("/x/y", Line("/", "ro")));
        Assert.False(V1ReadOnlyBelt.IsOnReadOnlyMount("/ab/c", Line("/", "rw") + Line("/a", "ro")));
        Assert.False(V1ReadOnlyBelt.IsOnReadOnlyMount("/a/b", Line("/a", "ro") + Line("/a", "rw")));
        Assert.True(V1ReadOnlyBelt.IsOnReadOnlyMount("/a/b", Line("/a", "rw") + Line("/a", "ro")));
        Assert.False(V1ReadOnlyBelt.IsOnReadOnlyMount("/a/b", Line("/c", "ro")));
    }

    /// <summary>
    /// Octal escapes in the mount point (<c>\040</c> for a space) are decoded before the match.
    /// </summary>
    [Fact]
    public void Mountinfo_decodes_octal_escapes()
    {
        Assert.True(V1ReadOnlyBelt.IsOnReadOnlyMount("/my home/x", Line("/", "rw") + Line(@"/my\040home", "ro")));
        Assert.True(V1ReadOnlyBelt.IsOnReadOnlyMount("/a\tb", Line("/", "rw") + Line(@"/a\011b", "ro")));
        Assert.False(V1ReadOnlyBelt.IsOnReadOnlyMount(@"/my\040home/x", Line("/", "rw") + Line(@"/my\040home", "ro")));
    }

    /// <summary>
    /// Garbled or empty input matches nothing, which means not read-only (fail closed).
    /// </summary>
    [Fact]
    public void Mountinfo_garbled_input_is_not_read_only()
    {
        Assert.False(V1ReadOnlyBelt.IsOnReadOnlyMount("/a", string.Empty));
        Assert.False(V1ReadOnlyBelt.IsOnReadOnlyMount("/a", "garbage"));
        Assert.False(V1ReadOnlyBelt.IsOnReadOnlyMount("/a", "1 2 3 4 /a\n"));
        Assert.False(V1ReadOnlyBelt.IsOnReadOnlyMount("/a", "\n\n ro ro ro ro ro\n"));
    }

    // ---- RealPath ----

    /// <summary>
    /// A path without symlinks resolves to itself, with <c>.</c>, <c>..</c> and doubled separators normalised.
    /// </summary>
    [Fact]
    public void RealPath_resolves_a_plain_path()
    {
        string b = Path.Combine(_real, "a", "b");
        _ = Directory.CreateDirectory(b);

        Assert.Equal(b, RealPath.Resolve(b));
        Assert.Equal(b, RealPath.Resolve(Path.Combine(_real, "a", ".", "b", "..", "b") + "/"));
        Assert.Equal(b, RealPath.Resolve(_real + "/a//b"));
    }

    /// <summary>
    /// A symlink in the last component, absolute or relative, resolves to its target.
    /// </summary>
    [Fact]
    public void RealPath_resolves_a_symlink_in_the_last_component()
    {
        string b = Path.Combine(_real, "a", "b");
        _ = Directory.CreateDirectory(b);
        string absolute = Path.Combine(_real, "abs-link");
        _ = Directory.CreateSymbolicLink(absolute, b);
        string relative = Path.Combine(_real, "a", "rel-link");
        _ = Directory.CreateSymbolicLink(relative, "b");

        Assert.Equal(b, RealPath.Resolve(absolute));
        Assert.Equal(b, RealPath.Resolve(relative));
    }

    /// <summary>
    /// A symlink in a middle component resolves, and a later <c>..</c> follows the real tree, not the spelling.
    /// </summary>
    [Fact]
    public void RealPath_resolves_a_symlink_in_a_middle_component()
    {
        string b = Path.Combine(_real, "a", "b");
        _ = Directory.CreateDirectory(Path.Combine(b, "c"));
        string mid = Path.Combine(_real, "mid");
        _ = Directory.CreateSymbolicLink(mid, b);

        Assert.Equal(Path.Combine(b, "c"), RealPath.Resolve(Path.Combine(mid, "c")));
        Assert.Equal(Path.Combine(_real, "a"), RealPath.Resolve(Path.Combine(mid, "..")));
    }

    /// <summary>
    /// A relative target with <c>..</c> resolves from the link's folder, and chained links are followed.
    /// </summary>
    [Fact]
    public void RealPath_resolves_a_relative_link_target()
    {
        string target = Path.Combine(_real, "target");
        _ = Directory.CreateDirectory(target);
        _ = Directory.CreateDirectory(Path.Combine(_real, "x"));
        string up = Path.Combine(_real, "x", "up");
        _ = Directory.CreateSymbolicLink(up, Path.Combine("..", "target"));
        string chained = Path.Combine(_real, "chained");
        _ = Directory.CreateSymbolicLink(chained, Path.Combine("x", "up"));

        Assert.Equal(target, RealPath.Resolve(up));
        Assert.Equal(Path.Combine(target, "file"), RealPath.Resolve(Path.Combine(chained, "file")));
    }

    /// <summary>
    /// A missing tail under an existing prefix (reached through a symlink) is appended as written.
    /// </summary>
    [Fact]
    public void RealPath_keeps_a_missing_tail_under_an_existing_prefix()
    {
        string a = Path.Combine(_real, "a");
        _ = Directory.CreateDirectory(a);
        string mid = Path.Combine(_real, "mid");
        _ = Directory.CreateSymbolicLink(mid, a);

        Assert.Equal(Path.Combine(a, "missing", "deeper"), RealPath.Resolve(Path.Combine(mid, "missing", "deeper")));
        Assert.Equal(Path.Combine(_real, "nothing", "here"), RealPath.Resolve(Path.Combine(_real, "nothing", "here")));
    }

    /// <summary>
    /// A symlink loop (two links, or one pointing at itself) and a relative path fail closed.
    /// </summary>
    [Fact]
    public void RealPath_fails_closed_on_a_loop_and_a_relative_path()
    {
        string one = Path.Combine(_real, "loop-one");
        string two = Path.Combine(_real, "loop-two");
        _ = File.CreateSymbolicLink(one, two);
        _ = File.CreateSymbolicLink(two, one);
        string self = Path.Combine(_real, "self");
        _ = File.CreateSymbolicLink(self, self);

        foreach (string path in new[] { one, Path.Combine(two, "x"), self })
        {
            InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() => RealPath.Resolve(path));
            Assert.Contains("a loop", ex.Message, StringComparison.Ordinal);
            Assert.Contains(NothingStarted, ex.Message, StringComparison.Ordinal);
        }

        InvalidOperationException relative = Assert.Throws<InvalidOperationException>(() => RealPath.Resolve("relative/path"));
        Assert.Contains(NothingStarted, relative.Message, StringComparison.Ordinal);
    }

    // ---- HarnessHome.Guard with symlinks ----

    /// <summary>
    /// A root reached through a symlink that points under the real home's .local, .config, .cache or .opencode is
    /// refused, whether the root is the link itself or a folder below it.
    /// </summary>
    [Theory]
    [InlineData(".local")]
    [InlineData(".config")]
    [InlineData(".cache")]
    [InlineData(".opencode")]
    public void Guard_refuses_a_root_reached_through_a_symlink_into_a_protected_folder(string folder)
    {
        string realHome = Path.Combine(_real, "real-home");
        string inside = Path.Combine(realHome, folder, "share");
        _ = Directory.CreateDirectory(inside);
        string link = Path.Combine(_real, "innocent");
        _ = Directory.CreateSymbolicLink(link, inside);

        foreach (string root in new[] { link, Path.Combine(link, "lw-x") })
        {
            HarnessSelfTests.AssertRefused(HarnessSelfTests.Environment(root), root, realHome, " is under ");
        }
    }

    /// <summary>
    /// An isolated variable spelled under the root but leaving it through a symlink is refused (the link as the last
    /// component, and a folder below it).
    /// </summary>
    [Theory]
    [MemberData(nameof(Variables))]
    public void Guard_refuses_a_variable_that_leaves_the_root_through_a_symlink(string name)
    {
        string root = Path.Combine(_real, "root");
        _ = Directory.CreateDirectory(Path.Combine(root, "home"));
        string outside = Path.Combine(_real, "outside");
        _ = Directory.CreateDirectory(outside);
        string escape = Path.Combine(root, "home", "escape");
        _ = Directory.CreateSymbolicLink(escape, outside);
        string realHome = Path.Combine(_real, "real-home");
        Dictionary<string, string> env = HarnessSelfTests.Environment(root);

        foreach (string value in new[] { escape, Path.Combine(escape, "x") })
        {
            env[name] = value;
            HarnessSelfTests.AssertRefused(env, root, realHome, name + "=" + value + " is not under");
        }
    }

    /// <summary>
    /// A real home given through a symlink is still recognised: a root under its protected folders, or a root that
    /// contains it, is refused; a root in it outside those folders passes.
    /// </summary>
    [Fact]
    public void Guard_recognises_a_real_home_given_through_a_symlink()
    {
        string realHome = Path.Combine(_real, "real-home");
        _ = Directory.CreateDirectory(Path.Combine(realHome, ".config"));
        string homeLink = Path.Combine(_real, "home-link");
        _ = Directory.CreateSymbolicLink(homeLink, realHome);

        string underConfig = Path.Combine(realHome, ".config", "lw-x");
        HarnessSelfTests.AssertRefused(HarnessSelfTests.Environment(underConfig), underConfig, homeLink, " is under ");

        string container = Path.Combine(_real, "container");
        _ = Directory.CreateDirectory(Path.Combine(container, "home"));
        string containedLink = Path.Combine(_real, "contained-link");
        _ = Directory.CreateSymbolicLink(containedLink, Path.Combine(container, "home"));
        HarnessSelfTests.AssertRefused(HarnessSelfTests.Environment(container), container, containedLink, "contains the real home");

        string scratch = Path.Combine(realHome, "scratch");
        HarnessHome.Guard(HarnessSelfTests.Environment(scratch), scratch, homeLink);
    }

    /// <summary>
    /// A root reached through a symlink to a harmless place passes, with the variables spelled through the link or
    /// through the real folder.
    /// </summary>
    [Fact]
    public void Guard_passes_for_a_root_through_a_harmless_symlink()
    {
        string rootReal = Path.Combine(_real, "root-real");
        _ = Directory.CreateDirectory(rootReal);
        string rootLink = Path.Combine(_real, "root-link");
        _ = Directory.CreateSymbolicLink(rootLink, rootReal);
        string realHome = Path.Combine(_real, "real-home");

        HarnessHome.Guard(HarnessSelfTests.Environment(rootLink), rootLink, realHome);
        HarnessHome.Guard(HarnessSelfTests.Environment(rootReal), rootLink, realHome);
        HarnessHome.Guard(HarnessSelfTests.Environment(rootLink), rootReal, realHome);
    }

    /// <summary>
    /// A guard path that cannot be resolved (a symlink loop) fails closed.
    /// </summary>
    [Fact]
    public void Guard_fails_closed_on_a_symlink_loop()
    {
        string root = Path.Combine(_real, "root");
        _ = Directory.CreateDirectory(Path.Combine(root, "home"));
        string loop = Path.Combine(root, "home", "loop");
        _ = File.CreateSymbolicLink(loop, loop);
        Dictionary<string, string> env = HarnessSelfTests.Environment(root);
        env["TMPDIR"] = loop;

        HarnessSelfTests.AssertRefused(env, root, Path.Combine(_real, "real-home"), "a loop");
    }

    // ---- HarnessHome.Environment ----

    /// <summary>
    /// The environment of a home cannot be cast back to a mutable dictionary, and TMPDIR is under the root. Needs
    /// <see cref="HarnessHome.Create"/>, so it runs under tests/harness/run.sh.
    /// </summary>
    [Fact]
    public void Environment_is_read_only_and_has_TMPDIR_under_the_root()
    {
        using HarnessHome home = HarnessHome.Create();

        Assert.False(home.Environment is Dictionary<string, string>);
        IDictionary<string, string> dictionary = Assert.IsType<IDictionary<string, string>>(home.Environment, exactMatch: false);
        Assert.True(dictionary.IsReadOnly);
        _ = Assert.Throws<NotSupportedException>(() => dictionary["TMPDIR"] = "/");
        _ = Assert.Throws<NotSupportedException>(() => dictionary.Remove("HOME"));
        Assert.StartsWith(home.Root + Path.DirectorySeparatorChar, home.Environment["TMPDIR"], StringComparison.Ordinal);
    }

    // ---- tests/harness/run.sh with a stub bwrap ----

    /// <summary>
    /// With a fake HOME and a stub bwrap, run.sh creates every missing v1 folder (mode 700) and binds each one
    /// read-only, in the list's order, and nothing else.
    /// </summary>
    [Fact]
    [UnsupportedOSPlatform("windows")]
    public async Task Run_sh_creates_missing_folders_and_binds_each_read_onlyAsync()
    {
        string home = Path.Combine(_real, "sh-home");
        _ = Directory.CreateDirectory(Path.Combine(home, ".config", "opencode"));

        (int exit, string error, string[]? args) = await RunShAsync(home);

        Assert.True(exit is 0, "run.sh exited " + exit.ToString(CultureInfo.InvariantCulture) + ": " + error);
        Assert.NotNull(args);
        List<string> bound = [];
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] is "--ro-bind")
            {
                Assert.Equal(args[i + 1], args[i + 2]);
                bound.Add(args[i + 1]);
            }
        }

        Assert.Equal(V1ReadOnlyBelt.Folders.Select(folder => home + "/" + folder), bound, StringComparer.Ordinal);
        foreach (string folder in V1ReadOnlyBelt.Folders.Where(folder => folder is not ".config/opencode"))
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(Path.Combine(home, folder)));
        }
    }

    /// <summary>
    /// run.sh refuses (exit 2, nothing started) a list entry that is a symlink to a folder, a dangling symlink, or a
    /// file.
    /// </summary>
    [Theory]
    [InlineData("symlink")]
    [InlineData("dangling")]
    [InlineData("file")]
    [UnsupportedOSPlatform("windows")]
    public async Task Run_sh_refuses_a_symlinked_or_non_folder_entryAsync(string kind)
    {
        string home = Path.Combine(_real, "sh-home");
        string entry = Path.Combine(home, ".cache", "opencode");
        _ = Directory.CreateDirectory(Path.Combine(home, ".cache"));
        string elsewhere = Path.Combine(_real, "elsewhere");
        if (kind is "symlink")
        {
            _ = Directory.CreateDirectory(elsewhere);
            _ = Directory.CreateSymbolicLink(entry, elsewhere);
        }
        else if (kind is "dangling")
        {
            _ = File.CreateSymbolicLink(entry, elsewhere);
        }
        else
        {
            await File.WriteAllTextAsync(entry, "x", TestContext.Current.CancellationToken);
        }

        (int exit, string error, string[]? args) = await RunShAsync(home);

        Assert.Equal(2, exit);
        Assert.Null(args);
        Assert.Contains(entry, error, StringComparison.Ordinal);
        Assert.Contains(kind is "file" ? "is not a folder" : "is a symlink", error, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(home, ".opencode")));
    }

    // ---- helpers ----

    /// <summary>
    /// Makes <paramref name="home"/> with all five v1 folders and returns it.
    /// </summary>
    internal static string FullV1Home(string home)
    {
        foreach (string folder in V1ReadOnlyBelt.Folders)
        {
            _ = Directory.CreateDirectory(Path.Combine(home, folder));
        }

        return home;
    }

    /// <summary>
    /// A mount table with a read-write root and a read-only mount at the real path of <paramref name="home"/>.
    /// </summary>
    internal static string ReadOnlyMountInfo(string home) => Line("/", "rw,relatime") + Line(RealPath.Resolve(home), "ro,relatime");

    private static string Line(string mountPoint, string options) => "36 25 0:32 / " + mountPoint + " " + options + " shared:1 - tmpfs tmpfs rw\n";

    private static string RunSh()
    {
        for (DirectoryInfo? dir = new(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            string candidate = Path.Combine(dir.FullName, "tests", "harness", "run.sh");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new InvalidOperationException("tests/harness/run.sh not found above " + AppContext.BaseDirectory);
    }

    /// <summary>
    /// Runs run.sh with HOME=<paramref name="home"/> and a stub bwrap first on PATH that writes its arguments to a
    /// file; returns the exit code, stderr and the stub's arguments (null when it did not run).
    /// </summary>
    [UnsupportedOSPlatform("windows")]
    private async Task<(int Exit, string Error, string[]? Args)> RunShAsync(string home)
    {
        string bin = Path.Combine(_real, "stub-bin");
        _ = Directory.CreateDirectory(bin);
        string stub = Path.Combine(bin, "bwrap");
        await File.WriteAllTextAsync(stub, "#!/bin/sh\nprintf '%s\\n' \"$@\" > \"$BWRAP_ARGS\"\n", TestContext.Current.CancellationToken);
        File.SetUnixFileMode(stub, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        string argsFile = Path.Combine(_real, "bwrap-args.txt");

        ProcessStartInfo psi = new("/bin/sh")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.ArgumentList.Add(RunSh());
        psi.Environment.Clear();
        psi.Environment["HOME"] = home;
        psi.Environment["PATH"] = bin + ":/usr/bin:/bin";
        psi.Environment["BWRAP_ARGS"] = argsFile;

        using CancellationTokenSource bound = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        bound.CancelAfter(_bound);
        using Process process = Process.Start(psi) ?? throw new InvalidOperationException("sh did not start");
        Task<string> output = process.StandardOutput.ReadToEndAsync(bound.Token);
        Task<string> error = process.StandardError.ReadToEndAsync(bound.Token);
        await process.WaitForExitAsync(bound.Token);
        _ = await output;
        string[]? args = File.Exists(argsFile) ? await File.ReadAllLinesAsync(argsFile, bound.Token) : null;
        return (process.ExitCode, await error, args);
    }
}
