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

    private string State => Path.Combine(_root, ".local", "state", "opencode");

    private string Config => Path.Combine(_root, ".config", "opencode");

    private string DotOpencode => Path.Combine(_root, ".opencode");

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

    private static string IntoZone(string link, string target) =>
        "has a symlink at " + link + " that leads to " + target + ", inside a node_modules folder of its opencode cache folder or plugins";

    private static string ToHardLinked(string link, string target) =>
        "has a symlink at " + link + " that leads to " + target + ", a file with 2 hard links: only a link below a node_modules folder";

    private static string Through(string link, string hop) =>
        "has a symlink at " + link + " whose resolution passes through the symlink " + hop + ", outside its opencode folders and plugins";

    private static string ReachesPackageCache(string link, string target) =>
        "has a symlink at " + link + " in its data, state or config opencode folders or .opencode that leads to " + target + ", which is, is inside or contains ";

    /// <summary>
    /// <paramref name="path"/>, after creating its parent folder.
    /// </summary>
    private static string InNewFolder(string path)
    {
        _ = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        return path;
    }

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

    /// <summary>
    /// Review F1-a: in the cache and plugins a hard-linked file is allowed below a folder named exactly
    /// <c>node_modules</c> with a <c>package.json</c> beside it (issue #225), at any depth below the walked folder.
    /// </summary>
    [Fact]
    public void Hard_linked_files_in_the_cache_and_plugins_are_allowed()
    {
        LinuxOnly();
        string store = Write(Path.Combine(_base, "store", "index.js"));
        _ = Write(Path.Combine(Cache, "package.json"));
        _ = Write(Path.Combine(Cache, "sub", "package.json"));
        _ = Write(Path.Combine(Plugins, "p", "package.json"));
        _ = Write(Path.Combine(Plugins, "q", "package.json"));
        string cacheOne = Write(Path.Combine(Cache, "node_modules", "pkg", "a.js"));
        HardLink(cacheOne, Path.Combine(Cache, "node_modules", "pkg", "b.js"));
        HardLink(store, Path.Combine(Cache, "node_modules", "pkg", "index.js"));
        HardLink(store, InNewFolder(Path.Combine(Cache, "node_modules", "@scope", "pkg", "lib", "deep", "x.js")));
        HardLink(store, InNewFolder(Path.Combine(Cache, "sub", "node_modules", "pkg", "y.js")));
        HardLink(store, InNewFolder(Path.Combine(Plugins, "q", "node_modules", "plugin", "index.js")));
        HardLink(store, InNewFolder(Path.Combine(Plugins, "p", "node_modules", "dep", "index.js")));

        V2Home home = Create();
        home.Check();
        _ = home.Environment();
    }

    /// <summary>
    /// Review F1-a: a hard-linked file at the top of the cache or plugins, in a folder there not named exactly
    /// <c>node_modules</c> (<c>Node_Modules</c> included), refuses.
    /// </summary>
    [Theory]
    [InlineData(".cache/opencode/models.json")]
    [InlineData(".cache/opencode/sub/file.js")]
    [InlineData(".cache/opencode/Node_Modules/pkg/index.js")]
    [InlineData(".cache/opencode/node_modules_x/pkg/index.js")]
    [InlineData("plugins/index.js")]
    [InlineData("plugins/package.json")]
    [InlineData("plugins/p/index.js")]
    [InlineData("plugins/Node_Modules/index.js")]
    public void A_hard_linked_file_outside_node_modules_in_the_cache_or_plugins_is_refused(string relative)
    {
        LinuxOnly();
        string store = Write(Path.Combine(_base, "store", "file"));
        string file = InNewFolder(Path.Combine(_root, relative));
        HardLink(store, file);

        Assert.Contains("has a file with 2 hard links at " + file + ": inside its opencode cache folder and plugins only a file below a node_modules folder may have more than one", Refused().Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// Issue #225: a folder merely named <c>node_modules</c>, with no <c>package.json</c> file beside it, is no exempt
    /// zone. A <c>package.json</c> elsewhere (inside it, one level up, or a folder of that name) does not make it one.
    /// </summary>
    [Theory]
    [InlineData(".cache/opencode/node_modules/pkg/index.js", null)]
    [InlineData(".cache/opencode/sub/node_modules/pkg/index.js", ".cache/opencode/package.json")]
    [InlineData(".cache/opencode/node_modules/pkg/index.js", ".cache/opencode/node_modules/package.json")]
    [InlineData(".cache/opencode/node_modules/pkg/index.js", ".cache/opencode/package.json/file")]
    [InlineData("plugins/node_modules/plugin/index.js", null)]
    [InlineData("plugins/p/node_modules/dep/index.js", "plugins/package.json")]
    public void A_hard_linked_file_under_a_fake_zone_is_refused(string relative, string? elsewhere)
    {
        LinuxOnly();
        if (elsewhere is not null)
        {
            _ = Write(Path.Combine(_root, elsewhere));
        }

        string store = Write(Path.Combine(_base, "store", "file"));
        string file = InNewFolder(Path.Combine(_root, relative));
        HardLink(store, file);

        Assert.Contains("has a file with 2 hard links at " + file + ": ", Refused().Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// Issue #225: an otherwise empty planted <c>node_modules</c> holding only the second name of a file refuses.
    /// </summary>
    [Theory]
    [InlineData(".cache/opencode/node_modules/second-name")]
    [InlineData("plugins/p/node_modules/second-name")]
    public void An_empty_fake_zone_given_one_hard_link_is_refused(string relative)
    {
        LinuxOnly();
        string v1Db = Write(Path.Combine(V1Data, "opencode.db"));
        string file = InNewFolder(Path.Combine(_root, relative));
        HardLink(v1Db, file);

        Assert.Contains("has a file with 2 hard links at " + file + ": ", Refused().Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// The walked folders are always named <c>opencode</c> and <c>plugins</c> (the layout fixes them), so a walked
    /// folder itself named <c>node_modules</c> cannot be built; the nearest case is a home whose own folder is named
    /// <c>node_modules</c>: a component above the walked folder does not exempt it.
    /// </summary>
    [Fact]
    public void A_node_modules_folder_above_the_walked_folders_does_not_exempt_them()
    {
        LinuxOnly();
        string root = Path.Combine(_base, "node_modules");
        string store = Write(Path.Combine(_base, "store", "file"));
        string file = InNewFolder(Path.Combine(root, "plugins", "index.js"));
        HardLink(store, file);

        LaunchException ex = Assert.Throws<LaunchException>(() => V2Home.Create(root, _fakeHome));

        Assert.Contains("has a file with 2 hard links at " + file, ex.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// A <c>plugins</c> folder that is a link to a <c>node_modules</c> folder in the cache is not walked as a zone: the
    /// link itself sits outside every <c>node_modules</c> folder, so it may not lead into one (review M1).
    /// </summary>
    [Fact]
    public void A_plugins_folder_linked_to_a_node_modules_folder_is_refused()
    {
        LinuxOnly();
        Directory.Delete(Plugins);
        string target = Directory.CreateDirectory(Path.Combine(Cache, "node_modules", "plugins")).FullName;
        _ = Directory.CreateSymbolicLink(Plugins, target);

        Assert.Contains(IntoZone(Plugins, target), Refused().Message, StringComparison.Ordinal);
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
        _ = Write(Path.Combine(Cache, "package.json"));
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

    // ---- F1-b: every hop of a chain inside the walked folders ----

    [Theory]
    [InlineData("base")]
    [InlineData("v1")]
    [InlineData("home")]
    public void A_link_whose_chain_passes_through_a_link_outside_the_walked_folders_is_refused(string where)
    {
        LinuxOnly();
        string target = Write(Path.Combine(Data, "x"));
        string hopFolder = where switch
        {
            "base" => _base,
            "v1" => Path.Combine(_fakeHome, ".config", "opencode"),
            _ => Directory.CreateDirectory(Path.Combine(_root, "lib")).FullName,
        };
        string hop = Path.Combine(hopFolder, "hop");
        _ = File.CreateSymbolicLink(hop, target);
        string link = Path.Combine(DotOpencode, "a");
        _ = File.CreateSymbolicLink(link, hop);

        Assert.Contains(Through(link, hop), Refused().Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_cache_link_whose_chain_passes_through_a_link_outside_and_back_into_the_cache_is_refused()
    {
        LinuxOnly();
        string target = Write(Path.Combine(Cache, "models.json"));
        string hop = Path.Combine(_base, "hop");
        _ = File.CreateSymbolicLink(hop, target);
        string link = Path.Combine(Cache, "models-link.json");
        _ = File.CreateSymbolicLink(link, hop);

        Assert.Contains(Through(link, hop), Refused().Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_chain_of_links_all_inside_the_walked_folders_is_allowed()
    {
        LinuxOnly();
        string x = Write(Path.Combine(Data, "x"));
        _ = File.CreateSymbolicLink(Path.Combine(Config, "b"), x);
        _ = File.CreateSymbolicLink(Path.Combine(DotOpencode, "a"), Path.Combine(Config, "b"));
        _ = Write(Path.Combine(Config, "sub", "f"));
        _ = Directory.CreateSymbolicLink(Path.Combine(DotOpencode, "dir"), Path.Combine(Config, "sub"));
        _ = File.CreateSymbolicLink(Path.Combine(State, "y"), "../../../.opencode/dir/f");
        string models = Write(Path.Combine(Cache, "models.json"));
        _ = File.CreateSymbolicLink(Path.Combine(Plugins, "b"), models);
        _ = File.CreateSymbolicLink(Path.Combine(Cache, "a"), Path.Combine(Plugins, "b"));

        V2Home home = Create();
        home.Check();
        _ = home.Environment();
    }

    // ---- M1: a link outside node_modules may not lead into it or to a hard-linked file ----

    /// <summary>
    /// The <c>package.json</c> makes <c>node_modules</c> a real zone (issue #225), so the walk passes the hard-linked
    /// file in either enumeration order and only the link's own rule can refuse.
    /// </summary>
    [Fact]
    public void A_link_at_the_cache_top_to_a_hard_linked_file_in_node_modules_is_refused()
    {
        LinuxOnly();
        _ = Write(Path.Combine(Cache, "package.json"));
        string store = Write(Path.Combine(_base, "store", "file"));
        string target = InNewFolder(Path.Combine(Cache, "node_modules", "pkg", "f"));
        HardLink(store, target);
        string link = Path.Combine(Cache, "models.json");
        _ = File.CreateSymbolicLink(link, target);

        Assert.Contains(IntoZone(link, target), Refused().Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// Issue #225: with no <c>package.json</c> beside it, <c>node_modules</c> is no exempt zone, so the walk refuses the
    /// hard-linked file itself. The link sits in <c>plugins</c>, walked after the cache: a link in the cache would
    /// refuse on its own rule whenever the enumeration reached it first.
    /// </summary>
    [Fact]
    public void A_hard_linked_file_in_a_node_modules_without_a_package_layout_is_refused_by_the_walk_though_linked_to()
    {
        LinuxOnly();
        string store = Write(Path.Combine(_base, "store", "file"));
        string target = InNewFolder(Path.Combine(Cache, "node_modules", "pkg", "f"));
        HardLink(store, target);
        _ = File.CreateSymbolicLink(Path.Combine(Plugins, "models.json"), target);

        Assert.Contains("has a file with 2 hard links at " + target + ": ", Refused().Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(".cache/opencode/foo", ".cache/opencode/node_modules/pkg")]
    [InlineData(".cache/opencode/foo", ".cache/opencode/node_modules")]
    [InlineData(".cache/opencode/sub/foo", ".cache/opencode/sub/node_modules/pkg")]
    [InlineData("plugins/foo", ".cache/opencode/node_modules/pkg")]
    [InlineData("plugins/foo", "plugins/node_modules")]
    public void A_folder_link_outside_node_modules_into_one_is_refused(string linkRelative, string targetRelative)
    {
        LinuxOnly();
        string target = Directory.CreateDirectory(Path.Combine(_root, targetRelative)).FullName;
        string link = InNewFolder(Path.Combine(_root, linkRelative));
        _ = Directory.CreateSymbolicLink(link, target);

        Assert.Contains(IntoZone(link, target), Refused().Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_link_in_the_config_folder_to_a_file_in_the_caches_node_modules_is_refused()
    {
        LinuxOnly();
        string target = Write(Path.Combine(Cache, "node_modules", "pkg", "f"));
        string link = Path.Combine(Config, "opencode.json");
        _ = File.CreateSymbolicLink(link, target);

        Assert.Contains(ReachesPackageCache(link, target), Refused().Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// The link's folder is walked before the target's (data before state, the cache before plugins), so the link
    /// refuses on its own rule, not the target file's.
    /// </summary>
    [Theory]
    [InlineData(".local/share/opencode/l", ".local/state/opencode/f")]
    [InlineData(".cache/opencode/l", "plugins/index.js")]
    [InlineData(".cache/opencode/sub/l", "plugins/p/package.json")]
    public void A_link_outside_node_modules_to_a_hard_linked_file_elsewhere_is_refused(string linkRelative, string targetRelative)
    {
        LinuxOnly();
        string store = Write(Path.Combine(_base, "store", "file"));
        string target = InNewFolder(Path.Combine(_root, targetRelative));
        HardLink(store, target);
        string link = InNewFolder(Path.Combine(_root, linkRelative));
        _ = File.CreateSymbolicLink(link, target);

        Assert.Contains(ToHardLinked(link, target), Refused().Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Links_inside_node_modules_to_hard_linked_files_inside_node_modules_are_allowed()
    {
        LinuxOnly();
        string store = Write(Path.Combine(_base, "store", "file"));
        string modules = Path.Combine(Cache, "node_modules");
        _ = Write(Path.Combine(Cache, "package.json"));
        _ = Write(Path.Combine(Plugins, "q", "package.json"));
        string pluginModules = Path.Combine(Plugins, "q", "node_modules");
        string hardLinked = InNewFolder(Path.Combine(modules, "b", "f"));
        HardLink(store, hardLinked);
        string plain = Write(Path.Combine(modules, "b", "plain.js"));
        _ = File.CreateSymbolicLink(InNewFolder(Path.Combine(modules, "a", "l")), hardLinked);
        _ = File.CreateSymbolicLink(InNewFolder(Path.Combine(modules, "a", "p")), plain);
        _ = File.CreateSymbolicLink(InNewFolder(Path.Combine(modules, ".bin", "tool")), "../b/f");
        string pluginFile = InNewFolder(Path.Combine(pluginModules, "x", "index.js"));
        HardLink(store, pluginFile);
        _ = File.CreateSymbolicLink(Path.Combine(modules, "a", "x"), pluginFile);
        _ = Directory.CreateSymbolicLink(Path.Combine(pluginModules, "dep"), Path.Combine(modules, "b"));

        V2Home home = Create();
        home.Check();
        _ = home.Environment();
    }

    // ---- m2: a symlinked ancestor of the home ----

    /// <summary>
    /// The home and the fake real home are reached through a symlink to the test's temp base (as <c>/home</c> to
    /// <c>/var/home</c>): a link in the cache, relative or to an absolute real path, still passes.
    /// </summary>
    [Fact]
    public void A_home_under_a_symlinked_ancestor_with_allowed_cache_links_passes()
    {
        LinuxOnly();
        string alias = Path.Combine(ResolvedPath.Of(_dirs.Create("lw-v2walk-alias")), "base");
        _ = Directory.CreateSymbolicLink(alias, _base);
        _ = Write(Path.Combine(Cache, "models.json"));
        _ = File.CreateSymbolicLink(Path.Combine(Cache, "models-link.json"), "models.json");
        _ = Directory.CreateDirectory(Path.Combine(Plugins, "p"));
        _ = Directory.CreateSymbolicLink(Path.Combine(Cache, "plugin"), Path.Combine(Plugins, "p"));

        V2Home home = V2Home.Create(Path.Combine(alias, "v2"), Path.Combine(alias, "realhome"));
        home.Check();
        _ = home.Environment();
    }

    /// <summary>
    /// Pins the current behaviour: a link whose absolute target is spelled through the symlinked ancestor passes
    /// through that ancestor, a hop outside the walked folders, so it refuses (fails closed; review m2's fix covers the
    /// link's own folder only).
    /// </summary>
    [Fact]
    public void A_cache_link_spelled_through_a_symlinked_ancestor_is_refused()
    {
        LinuxOnly();
        string alias = Path.Combine(ResolvedPath.Of(_dirs.Create("lw-v2walk-alias")), "base");
        _ = Directory.CreateSymbolicLink(alias, _base);
        string root = Path.Combine(alias, "v2");
        _ = Write(Path.Combine(Cache, "models.json"));
        string link = Path.Combine(root, ".cache", "opencode", "via-alias.json");
        _ = File.CreateSymbolicLink(link, Path.Combine(root, ".cache", "opencode", "models.json"));

        LaunchException ex = Assert.Throws<LaunchException>(() => V2Home.Create(root, Path.Combine(alias, "realhome")));

        Assert.Contains(Through(link, alias), ex.Message, StringComparison.Ordinal);
    }

    // ---- b02f978: the hard-link-free folders may not reach the cache or plugins ----

    /// <summary>
    /// Each hard-link-free folder with each kind of target at, under or above the cache or plugins. A target above
    /// them (<c>.cache</c>, the home) is outside every walked folder, so the earlier rule refuses it first.
    /// </summary>
    public static TheoryData<string, string> HardLinkFreeFoldersAndPackageCacheTargets
    {
        get
        {
            TheoryData<string, string> data = [];
            foreach (string folder in (string[])[".local/share/opencode", ".local/state/opencode", ".config/opencode", ".opencode"])
            {
                foreach (string target in (string[])["cache", "cache-relative", "cache-file", "cache-sub", "plugins", "plugins-file", "above-cache", "above-plugins"])
                {
                    data.Add(folder, target);
                }
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(HardLinkFreeFoldersAndPackageCacheTargets))]
    public void A_link_in_a_hard_link_free_folder_that_reaches_the_cache_or_plugins_is_refused(string folder, string kind)
    {
        LinuxOnly();
        string from = Path.Combine(_root, folder);
        string link = Path.Combine(from, "foo");
        (string real, string spelled) = kind switch
        {
            "cache" => (Cache, Cache),
            "cache-relative" => (Cache, Path.GetRelativePath(from, Cache)),
            "cache-file" => (Write(Path.Combine(Cache, "models.json")), Path.Combine(Cache, "models.json")),
            "cache-sub" => (Directory.CreateDirectory(Path.Combine(Cache, "sub")).FullName, Path.Combine(Cache, "sub")),
            "plugins" => (Plugins, Plugins),
            "plugins-file" => (Write(Path.Combine(Plugins, "index.js")), Path.GetRelativePath(from, Path.Combine(Plugins, "index.js"))),
            "above-cache" => (Path.Combine(_root, ".cache"), Path.Combine(_root, ".cache")),
            _ => (_root, _root),
        };
        _ = File.CreateSymbolicLink(link, spelled);

        string expected = kind.StartsWith("above", StringComparison.Ordinal) ? Outside(link, real) : ReachesPackageCache(link, real);
        Assert.Contains(expected, Refused().Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Links_inside_the_cache_and_plugins_to_other_places_in_them_are_still_allowed()
    {
        LinuxOnly();
        string models = Write(Path.Combine(Cache, "models.json"));
        string sub = Directory.CreateDirectory(Path.Combine(Cache, "sub")).FullName;
        _ = Write(Path.Combine(sub, "f.js"));
        _ = File.CreateSymbolicLink(Path.Combine(Plugins, "models.json"), models);
        _ = Directory.CreateSymbolicLink(Path.Combine(Plugins, "cache"), Cache);
        _ = File.CreateSymbolicLink(Path.Combine(Cache, "f-link.js"), "sub/f.js");
        _ = Directory.CreateSymbolicLink(Path.Combine(Cache, "plugins"), Plugins);
        _ = File.CreateSymbolicLink(Path.Combine(Cache, "data-file"), Write(Path.Combine(Data, "x")));

        V2Home home = Create();
        home.Check();
        _ = home.Environment();
    }
}
