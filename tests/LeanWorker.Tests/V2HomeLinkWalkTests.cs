using System.Diagnostics;
using System.Runtime.Versioning;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// Review F1 and f4: <see cref="V2Home.Check"/> walks the five opencode folders and <c>plugins</c> without following a
/// link. A symlink there is allowed only when its real target exists, is at or under one of those six folders and is
/// away from the v1 folders; a hard-linked file is refused in the data, state, config and <c>.opencode</c> folders and
/// allowed in the cache and plugins; the walk is bounded (depth and entries) and fails closed; and
/// <see cref="V2Home.Environment"/> runs the check first. The real home is a fake one under a temp directory: nothing
/// here touches the user's home.
/// </summary>
[UnsupportedOSPlatform("windows")]
public sealed class V2HomeLinkWalkTests : IDisposable
{
    private static readonly string[] _v1Folders = [".local/share/opencode", ".local/state/opencode", ".config/opencode", ".cache/opencode", ".opencode"];

    private readonly TempDirs _dirs = new();
    private readonly string _base;
    private readonly string _fakeHome;
    private readonly string _root;

    public V2HomeLinkWalkTests()
    {
        _base = ResolvedPath.Of(_dirs.Create("lw-v2walk"));
        _fakeHome = Path.Combine(_base, "realhome");
        _root = Path.Combine(_base, "v2");
        foreach (string relative in _v1Folders)
        {
            _ = Directory.CreateDirectory(Path.Combine(_fakeHome, relative));
            _ = Directory.CreateDirectory(Path.Combine(_root, relative));
        }

        _ = Directory.CreateDirectory(Path.Combine(_root, "plugins"));
    }

    /// <summary>
    /// The four walked folders where a hard-linked file refuses, relative to the home.
    /// </summary>
    public static TheoryData<string> HardLinkFreeFolders => [".local/share/opencode", ".local/state/opencode", ".config/opencode", ".opencode"];

    private string Data => Path.Combine(_root, ".local", "share", "opencode");

    private string Cache => Path.Combine(_root, ".cache", "opencode");

    private string Plugins => Path.Combine(_root, "plugins");

    private string V1Data => Path.Combine(_fakeHome, ".local", "share", "opencode");

    public void Dispose() => _dirs.Dispose();

    private static void LinuxOnly() => Assert.SkipUnless(OperatingSystem.IsLinux(), "the link walk runs on Linux");

    private V2Home Create() => V2Home.Create(_root, _fakeHome);

    private LaunchException Refused()
    {
        LaunchException ex = Assert.Throws<LaunchException>(() => Create());
        Assert.IsNotType<LaunchRefusedException>(ex);
        return ex;
    }

    private static string Write(string path, string text = "x")
    {
        _ = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    /// <summary>
    /// Makes <paramref name="link"/> a second hard link to <paramref name="existing"/> (<c>ln</c> from a fixed path, an
    /// argument list, no shell).
    /// </summary>
    private static void HardLink(string existing, string link)
    {
        string ln = ((string[])["/usr/bin/ln", "/bin/ln"]).FirstOrDefault(p => File.Exists(p))
            ?? throw new InvalidOperationException("no ln at /usr/bin or /bin");
        ProcessStartInfo psi = new(ln) { UseShellExecute = false, RedirectStandardError = true };
        psi.ArgumentList.Add("--");
        psi.ArgumentList.Add(existing);
        psi.ArgumentList.Add(link);
        using Process process = Process.Start(psi)!;
        string error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode is 0, "ln failed: " + error);
    }

    private static string Outside(string link, string target) =>
        "has a symlink at " + link + " that leads to " + target + ", outside its opencode folders and plugins";

    // ---- 1: auth.json and opencode.db linked into the v1 data folder ----

    [Theory]
    [InlineData("auth.json")]
    [InlineData("opencode.db")]
    public void A_data_file_symlinked_to_the_v1_data_folder_is_refused_in_Create(string name)
    {
        LinuxOnly();
        string target = Write(Path.Combine(V1Data, name));
        string link = Path.Combine(Data, name);
        _ = File.CreateSymbolicLink(link, target);

        Assert.Contains(Outside(link, target), Refused().Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("auth.json")]
    [InlineData("opencode.db")]
    public void A_data_file_symlinked_to_the_v1_data_folder_after_Create_is_refused_by_Check_and_Environment(string name)
    {
        LinuxOnly();
        V2Home home = Create();
        _ = home.Environment();
        string target = Write(Path.Combine(V1Data, name));
        string link = Path.Combine(Data, name);
        _ = File.CreateSymbolicLink(link, target);

        LaunchException check = Assert.Throws<LaunchException>(() => home.Check());
        LaunchException env = Assert.Throws<LaunchException>(() => home.Environment());

        Assert.Contains(Outside(link, target), check.Message, StringComparison.Ordinal);
        Assert.Contains(Outside(link, target), env.Message, StringComparison.Ordinal);
    }

    // ---- 2: hard links ----

    [Fact]
    public void A_hard_linked_opencode_db_is_refused()
    {
        LinuxOnly();
        string v1Db = Write(Path.Combine(V1Data, "opencode.db"));
        string db = Path.Combine(Data, "opencode.db");
        HardLink(v1Db, db);

        Assert.Contains("has a file with 2 hard links at " + db, Refused().Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_hard_link_made_after_Create_is_refused_by_Environment()
    {
        LinuxOnly();
        V2Home home = Create();
        string v1Db = Write(Path.Combine(V1Data, "opencode.db"));
        string db = Path.Combine(Data, "opencode.db");
        HardLink(v1Db, db);

        Assert.Contains("has a file with 2 hard links at " + db, Assert.Throws<LaunchException>(() => home.Environment()).Message, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(HardLinkFreeFolders))]
    public void A_hard_linked_file_in_a_hard_link_free_folder_is_refused(string relative)
    {
        LinuxOnly();
        string store = Write(Path.Combine(_base, "store", "file"));
        string file = Path.Combine(_root, relative, "deeper", "file");
        _ = Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        HardLink(store, file);

        Assert.Contains("has a file with 2 hard links at " + file, Refused().Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Hard_linked_files_in_the_cache_and_plugins_are_allowed()
    {
        LinuxOnly();
        string store = Write(Path.Combine(_base, "store", "index.js"));
        string cacheOne = Write(Path.Combine(Cache, "node_modules", "pkg", "a.js"));
        HardLink(cacheOne, Path.Combine(Cache, "node_modules", "pkg", "b.js"));
        HardLink(store, Path.Combine(Cache, "node_modules", "pkg", "index.js"));
        HardLink(store, Path.Combine(Plugins, "index.js"));

        Create().Check();
    }

    // ---- 3: symlinks in the cache ----

    [Fact]
    public void A_symlink_in_the_cache_to_a_file_in_the_cache_is_allowed()
    {
        LinuxOnly();
        string target = Write(Path.Combine(Cache, "models.json"));
        _ = File.CreateSymbolicLink(Path.Combine(Cache, "models-link.json"), target);

        _ = Create().Environment();
    }

    [Fact]
    public void A_symlink_in_the_cache_to_another_walked_folder_is_allowed()
    {
        LinuxOnly();
        _ = Directory.CreateDirectory(Path.Combine(Plugins, "p"));
        _ = Directory.CreateSymbolicLink(Path.Combine(Cache, "plugin"), Path.Combine(Plugins, "p"));

        Create().Check();
    }

    [Theory]
    [InlineData("lib/2.4.2")]
    [InlineData("bin")]
    [InlineData(".local/share")]
    [InlineData(".cache")]
    [InlineData("")]
    public void A_symlink_in_the_cache_to_a_folder_elsewhere_in_the_home_is_refused(string relative)
    {
        LinuxOnly();
        string target = relative.Length is 0 ? _root : Path.Combine(_root, relative);
        _ = Directory.CreateDirectory(target);
        string link = Path.Combine(Cache, "elsewhere");
        _ = Directory.CreateSymbolicLink(link, target);

        Assert.Contains(Outside(link, target), Refused().Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_dangling_symlink_in_the_cache_is_refused()
    {
        LinuxOnly();
        string link = Path.Combine(Cache, "dangling");
        _ = File.CreateSymbolicLink(link, Path.Combine(Cache, "missing"));

        Assert.Contains("has a dangling symlink at " + link, Refused().Message, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(V1RelativeFolders))]
    public void A_symlink_in_the_cache_to_a_v1_folder_is_refused(string relative)
    {
        LinuxOnly();
        string target = Path.Combine(_fakeHome, relative);
        string link = Path.Combine(Cache, "v1");
        _ = Directory.CreateSymbolicLink(link, target);

        Assert.Contains(Outside(link, target), Refused().Message, StringComparison.Ordinal);
    }

    public static TheoryData<string> V1RelativeFolders => [.. _v1Folders];

    [Theory]
    [InlineData("")]
    [InlineData(".local")]
    [InlineData(".local/share")]
    [InlineData("../..")]
    public void A_symlink_in_the_cache_to_a_folder_above_a_v1_folder_is_refused(string relative)
    {
        LinuxOnly();
        string target = ResolvedPath.Of(Path.GetFullPath(Path.Combine(_fakeHome, relative)));
        string link = Path.Combine(Cache, "above");
        _ = Directory.CreateSymbolicLink(link, target);

        Assert.Contains(Outside(link, target), Refused().Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_file_inside_a_v1_folder_reached_by_a_link_in_the_cache_is_refused()
    {
        LinuxOnly();
        string target = Write(Path.Combine(_fakeHome, ".cache", "opencode", "models.json"));
        string link = Path.Combine(Cache, "models.json");
        _ = File.CreateSymbolicLink(link, target);

        Assert.Contains(Outside(link, target), Refused().Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_node_modules_tree_with_relative_links_inside_the_cache_is_allowed()
    {
        LinuxOnly();
        string modules = Path.Combine(Cache, "node_modules");
        _ = Write(Path.Combine(modules, "typescript", "bin", "tsc"));
        _ = Write(Path.Combine(modules, "@scope", "real", "index.js"));
        _ = Write(Path.Combine(modules, "@scope", "real", "bin", "cli.js"));
        _ = Directory.CreateDirectory(Path.Combine(modules, ".bin"));
        _ = File.CreateSymbolicLink(Path.Combine(modules, ".bin", "tsc"), "../typescript/bin/tsc");
        _ = File.CreateSymbolicLink(Path.Combine(modules, ".bin", "cli"), "../@scope/real/bin/cli.js");
        _ = Directory.CreateSymbolicLink(Path.Combine(modules, "@scope", "alias"), "real");
        _ = Directory.CreateSymbolicLink(Path.Combine(modules, "typescript", "self"), "..");

        V2Home home = Create();
        home.Check();
        _ = home.Environment();
    }

    [Fact]
    public void A_relative_link_that_climbs_out_of_the_cache_is_refused()
    {
        LinuxOnly();
        string modules = Path.Combine(Cache, "node_modules");
        _ = Directory.CreateDirectory(Path.Combine(modules, ".bin"));
        string link = Path.Combine(modules, ".bin", "out");
        _ = Directory.CreateSymbolicLink(link, "../../../../../realhome/.cache/opencode");

        Assert.Contains(Outside(link, Path.Combine(_fakeHome, ".cache", "opencode")), Refused().Message, StringComparison.Ordinal);
    }

    // ---- 4: plugins and the bounds ----

    [Fact]
    public void A_symlinked_plugins_folder_to_a_folder_elsewhere_in_the_home_is_refused()
    {
        LinuxOnly();
        Directory.Delete(Plugins);
        string target = Directory.CreateDirectory(Path.Combine(_root, "lib", "plugins")).FullName;
        _ = Directory.CreateSymbolicLink(Plugins, target);

        Assert.Contains(Outside(Plugins, target), Refused().Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_symlinked_plugins_folder_to_a_v1_folder_is_refused()
    {
        LinuxOnly();
        Directory.Delete(Plugins);
        string target = Path.Combine(_fakeHome, ".config", "opencode");
        _ = Directory.CreateSymbolicLink(Plugins, target);

        Assert.Contains(Outside(Plugins, target), Refused().Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_symlinked_plugins_folder_to_itself_fails_closed()
    {
        LinuxOnly();
        Directory.Delete(Plugins);
        _ = Directory.CreateSymbolicLink(Plugins, Plugins);

        Assert.Contains("a loop", Refused().Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_symlink_inside_plugins_follows_the_same_rule()
    {
        LinuxOnly();
        string target = Path.Combine(_fakeHome, ".opencode");
        string link = Path.Combine(Plugins, "p", "config");
        _ = Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        _ = Directory.CreateSymbolicLink(link, target);

        Assert.Contains(Outside(link, target), Refused().Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_tree_at_the_depth_bound_passes_and_one_level_deeper_is_refused()
    {
        LinuxOnly();
        string path = Cache;
        for (int level = 1; level <= V2Home.MaxWalkDepth; level++)
        {
            path = Path.Combine(path, "d");
        }

        _ = Write(path); // a file 32 levels below the cache folder
        Create().Check();

        File.Delete(path);
        string deeper = Path.Combine(path, "d");
        _ = Write(deeper);

        Assert.Contains("an entry more than 32 levels below " + Cache + ", so it cannot be checked for links within the bound (at " + deeper + ")", Refused().Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// No seam sets the entry bound, so this builds 100 000 empty files (one more after the passing check): a few
    /// seconds.
    /// </summary>
    [Fact]
    public void Entries_at_the_entry_bound_pass_and_one_more_is_refused()
    {
        LinuxOnly();
        string many = Directory.CreateDirectory(Path.Combine(Cache, "many")).FullName;
        for (int i = 1; i < V2Home.MaxWalkEntries; i++) // the folder "many" is entry 1
        {
            File.Create(Path.Combine(many, i.ToString(System.Globalization.CultureInfo.InvariantCulture))).Dispose();
        }

        Create().Check();

        _ = Write(Path.Combine(Plugins, "one-more"));

        Assert.Contains("have more than 100000 entries, so they cannot be checked for links within the bound", Refused().Message, StringComparison.Ordinal);
    }

    // ---- failing closed ----

    [Fact]
    public void An_unreadable_folder_in_the_walk_is_refused()
    {
        LinuxOnly();
        Assert.SkipWhen(NativeMethods.EffectiveUid() is 0, "root reads a mode 000 folder");
        string locked = Directory.CreateDirectory(Path.Combine(Data, "locked")).FullName;
        File.SetUnixFileMode(locked, UnixFileMode.None);
        try
        {
            Assert.Contains("cannot read " + locked + " in the v2 home", Refused().Message, StringComparison.Ordinal);
        }
        finally
        {
            File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public void The_empty_layout_passes_and_a_missing_layout_passes()
    {
        LinuxOnly();
        Create().Check();
        Directory.Delete(_root, recursive: true);
        Create().Check();
    }
}
