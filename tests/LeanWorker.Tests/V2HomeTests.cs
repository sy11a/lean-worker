using System.Runtime.Versioning;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The v2 home (spec 0.3, section 13): its environment is the five isolated variables, all inside the home, laid out as
/// the harness's temp home, plus OPENCODE_DISABLE_AUTOUPDATE=true and no password; a home that is, contains or sits
/// inside one of the real home's five v1 folders is refused, also when a symlink leads there. The real home is a fake
/// one under a temp directory: nothing here touches the user's home.
/// </summary>
[UnsupportedOSPlatform("windows")]
public sealed class V2HomeTests : IDisposable
{
    private static readonly string[] _v1Folders = [".local/share/opencode", ".local/state/opencode", ".config/opencode", ".cache/opencode", ".opencode"];

    private readonly TempDirs _dirs = new();
    private readonly string _base;
    private readonly string _fakeHome;

    public V2HomeTests()
    {
        _base = ResolvedPath.Of(_dirs.Create("lw-v2home"));
        _fakeHome = Path.Combine(_base, "realhome");
        _ = Directory.CreateDirectory(_fakeHome);
    }

    public static TheoryData<string> V1Folders => [.. _v1Folders];

    public void Dispose() => _dirs.Dispose();

    private V2Home Create(string root) => V2Home.Create(root, _fakeHome);

    private LaunchException Refused(string root)
    {
        LaunchException ex = Assert.Throws<LaunchException>(() => Create(root));
        Assert.IsNotType<LaunchRefusedException>(ex);
        return ex;
    }

    private static void SkipOnWindows() => Assert.SkipWhen(OperatingSystem.IsWindows(), "symlinks and the v1 folders are Unix paths here");

    // ---- the environment ----

    [Fact]
    public void The_environment_is_the_five_isolated_variables_and_autoupdate_off()
    {
        string root = Path.Combine(_base, "v2");
        IReadOnlyDictionary<string, string> env = Create(root).Environment();

        Assert.Equal(
            ["HOME", "OPENCODE_DISABLE_AUTOUPDATE", "XDG_CACHE_HOME", "XDG_CONFIG_HOME", "XDG_DATA_HOME", "XDG_STATE_HOME"],
            env.Keys.Order(StringComparer.Ordinal),
            StringComparer.Ordinal);
        Assert.Equal("true", env["OPENCODE_DISABLE_AUTOUPDATE"]);
        Assert.Equal(["HOME", "XDG_DATA_HOME", "XDG_STATE_HOME", "XDG_CONFIG_HOME", "XDG_CACHE_HOME"], V2Home.IsolatedVariables, StringComparer.Ordinal);
    }

    [Fact]
    public void Every_isolated_variable_is_inside_the_home()
    {
        string root = Path.Combine(_base, "v2");
        IReadOnlyDictionary<string, string> env = Create(root).Environment();

        foreach (string name in V2Home.IsolatedVariables)
        {
            string value = env[name];
            Assert.True(Path.IsPathFullyQualified(value), name + "=" + value);
            Assert.True(value == root || value.StartsWith(root + "/", StringComparison.Ordinal), name + "=" + value + " is not inside " + root);
        }
    }

    [Fact]
    public void The_environment_has_no_password_variable()
    {
        IReadOnlyDictionary<string, string> env = Create(Path.Combine(_base, "v2")).Environment();

        Assert.DoesNotContain(env.Keys, k => k.Contains("PASSWORD", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain("OPENCODE_SERVER_PASSWORD", env.Keys, StringComparer.Ordinal);
        Assert.DoesNotContain("OPENCODE_PASSWORD", env.Keys, StringComparer.Ordinal);
    }

    /// <summary>
    /// The layout of the harness's HarnessHome (tests/LeanWorker.Harness/HarnessHome.cs), copied here: HOME and the
    /// four XDG folders under it.
    /// </summary>
    [Fact]
    public void The_layout_equals_the_harness_home_layout()
    {
        string root = Path.Combine(_base, "v2");
        V2Home home = Create(root);
        IReadOnlyDictionary<string, string> env = home.Environment();

        Assert.Equal(root, env["HOME"]);
        Assert.Equal(root + "/.local/share", env["XDG_DATA_HOME"]);
        Assert.Equal(root + "/.local/state", env["XDG_STATE_HOME"]);
        Assert.Equal(root + "/.config", env["XDG_CONFIG_HOME"]);
        Assert.Equal(root + "/.cache", env["XDG_CACHE_HOME"]);
        Assert.Equal(root + "/.config/opencode/opencode.json", home.ConfigFile);
        Assert.Equal(root + "/.config/opencode/service.json", home.ServiceFile);
        Assert.Equal(root + "/.local/share/opencode", home.DatabaseFolder);
        Assert.Equal(root + "/bin/opencode", home.Binary);
        Assert.Equal(root + "/plugins", home.Plugins);
        Assert.Equal(root + "/lib/2.4.2", home.Lib("2.4.2"));
        Assert.Equal(root, home.Root);
    }

    [Fact]
    public void Create_writes_nothing()
    {
        string root = Path.Combine(_base, "v2");

        _ = Create(root);

        Assert.False(Directory.Exists(root));
    }

    // ---- homes that are accepted ----

    [Fact]
    public void The_default_home_under_the_real_home_is_accepted() =>
        Assert.Equal(Path.Combine(_fakeHome, ".local/share/lean-worker/opencode2"), Create(Path.Combine(_fakeHome, ".local/share/lean-worker/opencode2")).Root);

    [Theory]
    [InlineData(".local/share/opencode2")]
    [InlineData(".local/share/opencod")]
    [InlineData(".config/opencode-v2")]
    [InlineData(".opencode2")]
    [InlineData(".local/share/lean-worker")]
    public void A_folder_whose_name_only_starts_like_a_v1_folder_is_accepted(string relative) =>
        _ = Create(Path.Combine(_fakeHome, relative));

    // ---- refusals ----

    [Theory]
    [MemberData(nameof(V1Folders))]
    public void A_home_that_is_a_v1_folder_is_refused(string folder)
    {
        string v1 = Path.Combine(_fakeHome, folder);

        LaunchException ex = Refused(v1);

        Assert.Contains("is or is inside the v1 folder " + v1, ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(V1Folders))]
    public void A_home_inside_a_v1_folder_is_refused(string folder)
    {
        string v1 = Path.Combine(_fakeHome, folder);

        LaunchException ex = Refused(Path.Combine(v1, "v2", "home"));

        Assert.Contains("is or is inside the v1 folder " + v1, ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(V1Folders))]
    public void A_home_that_contains_a_v1_folder_is_refused(string folder)
    {
        string parent = Path.GetDirectoryName(Path.Combine(_fakeHome, folder))!;

        LaunchException ex = Refused(parent);

        Assert.Contains("contains the v1 folder " + _fakeHome + "/", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_real_home_itself_is_refused() =>
        Assert.Contains("contains the v1 folder", Refused(_fakeHome).Message, StringComparison.Ordinal);

    [Fact]
    public void The_file_system_root_is_refused() =>
        Assert.Contains("contains the v1 folder", Refused("/").Message, StringComparison.Ordinal);

    [Theory]
    [MemberData(nameof(V1Folders))]
    public void A_home_that_is_a_v1_folder_through_a_symlink_is_refused(string folder)
    {
        SkipOnWindows();
        string v1 = Path.Combine(_fakeHome, folder);
        _ = Directory.CreateDirectory(v1);
        string link = Path.Combine(_base, "link");
        _ = Directory.CreateSymbolicLink(link, v1);

        Assert.Contains("is or is inside the v1 folder " + v1, Refused(link).Message, StringComparison.Ordinal);
        Assert.Contains("is or is inside the v1 folder " + v1, Refused(Path.Combine(link, "v2")).Message, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(V1Folders))]
    public void A_home_that_contains_a_v1_folder_through_a_symlink_is_refused(string folder)
    {
        SkipOnWindows();
        string parent = Path.GetDirectoryName(Path.Combine(_fakeHome, folder))!;
        _ = Directory.CreateDirectory(parent);
        string link = Path.Combine(_base, "link");
        _ = Directory.CreateSymbolicLink(link, parent);

        Assert.Contains("contains the v1 folder", Refused(link).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_v1_folder_reached_through_a_symlinked_parent_of_the_real_home_is_refused()
    {
        SkipOnWindows();
        // ~/.config is a symlink to a folder elsewhere: the v1 folder's real path is there, and a home spelled with
        // that real path is refused.
        string elsewhere = Path.Combine(_base, "dotconfig");
        _ = Directory.CreateDirectory(Path.Combine(elsewhere, "opencode"));
        _ = Directory.CreateSymbolicLink(Path.Combine(_fakeHome, ".config"), elsewhere);

        LaunchException ex = Refused(Path.Combine(elsewhere, "opencode", "v2"));

        Assert.Contains("is or is inside the v1 folder " + Path.Combine(elsewhere, "opencode"), ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_real_home_reached_through_a_symlink_still_guards_its_v1_folders()
    {
        SkipOnWindows();
        string homeLink = Path.Combine(_base, "home-link");
        _ = Directory.CreateSymbolicLink(homeLink, _fakeHome);

        LaunchException ex = Assert.Throws<LaunchException>(() => V2Home.Create(Path.Combine(_fakeHome, ".config", "opencode"), homeLink));

        Assert.Contains("is or is inside the v1 folder", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_symlink_loop_in_the_home_fails_closed()
    {
        SkipOnWindows();
        string one = Path.Combine(_base, "loop-one");
        string two = Path.Combine(_base, "loop-two");
        _ = File.CreateSymbolicLink(one, two);
        _ = File.CreateSymbolicLink(two, one);

        Assert.Contains("a loop", Refused(Path.Combine(one, "v2")).Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("v2")]
    [InlineData("./v2")]
    [InlineData("~/v2")]
    public void A_relative_home_is_refused(string root) =>
        Assert.Contains("the v2 home must be an absolute path", Refused(root).Message, StringComparison.Ordinal);

    [Fact]
    public void A_relative_real_home_is_refused()
    {
        LaunchException ex = Assert.Throws<LaunchException>(() => V2Home.Create(Path.Combine(_base, "v2"), "home"));

        Assert.Contains("the home directory is not an absolute path", ex.Message, StringComparison.Ordinal);
    }
}
