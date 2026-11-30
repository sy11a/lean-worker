using System.Runtime.Versioning;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// Review m4: the v1 folders a launch guards (<see cref="V2Home.ThisUsersV1Folders"/>) are the five under the passwd
/// entry's home, the five under <c>$HOME</c> when that differs, and <c>$XDG_{DATA,STATE,CONFIG,CACHE}_HOME/opencode</c>
/// when set to an absolute path. HOME and the XDG variables point into temp folders here (the passwd home is only
/// listed, never touched). Process-global variables, so in the launcher-process-state collection.
/// </summary>
[Collection("launcher-process-state")]
[UnsupportedOSPlatform("windows")]
public sealed class V2HomeV1FoldersTests : IDisposable
{
    private static readonly string[] _xdg = ["XDG_DATA_HOME", "XDG_STATE_HOME", "XDG_CONFIG_HOME", "XDG_CACHE_HOME"];

    private readonly TempDirs _dirs = new();
    private readonly string _base;

    public V2HomeV1FoldersTests() => _base = ResolvedPath.Of(_dirs.Create("lw-v1folders"));

    public void Dispose() => _dirs.Dispose();

    private static string PasswdHome()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "the passwd entry is read on Linux");
        string? home = NativeMethods.PasswdHome();
        Assert.SkipWhen(home is null || !Path.IsPathFullyQualified(home), "this user has no passwd entry with an absolute home");
        return home;
    }

    private static EnvScope Env(string? home, params (string Name, string? Value)[] xdg) =>
        new([("HOME", home), .. _xdg.Select(n => (n, (string?)null)), .. xdg]);

    private static string[] Under(string home) => [.. V2Home.V1Folders.Select(f => Path.Combine(home, f))];

    [Fact]
    public void A_HOME_that_differs_from_the_passwd_home_adds_its_five_v1_folders()
    {
        string passwd = PasswdHome();
        string home = Directory.CreateDirectory(Path.Combine(_base, "env-home")).FullName;
        using EnvScope env = Env(home);

        IReadOnlyList<string> folders = V2Home.ThisUsersV1Folders();

        Assert.Equal([.. Under(passwd), .. Under(home)], folders, StringComparer.Ordinal);
    }

    [Fact]
    public void A_HOME_equal_to_the_passwd_home_lists_its_folders_once()
    {
        string passwd = PasswdHome();
        using EnvScope env = Env(passwd);

        Assert.Equal(Under(passwd), V2Home.ThisUsersV1Folders(), StringComparer.Ordinal);
    }

    [Fact]
    public void A_relative_or_missing_HOME_leaves_the_passwd_home()
    {
        string passwd = PasswdHome();
        using (EnvScope relative = Env("relative/home"))
        {
            Assert.Equal(Under(passwd), V2Home.ThisUsersV1Folders(), StringComparer.Ordinal);
        }

        using EnvScope missing = Env(home: null);
        Assert.Equal(Under(passwd), V2Home.ThisUsersV1Folders(), StringComparer.Ordinal);
    }

    [Fact]
    public void Each_absolute_XDG_home_adds_its_opencode_folder()
    {
        string passwd = PasswdHome();
        (string Name, string? Value)[] xdg = [.. _xdg.Select(n => (n, (string?)Path.Combine(_base, n.ToLowerInvariant())))];
        using EnvScope env = Env(passwd, xdg);

        IReadOnlyList<string> folders = V2Home.ThisUsersV1Folders();

        Assert.Equal([.. Under(passwd), .. xdg.Select(x => Path.Combine(x.Value!, "opencode"))], folders, StringComparer.Ordinal);
    }

    [Fact]
    public void A_relative_or_empty_XDG_home_adds_nothing()
    {
        string passwd = PasswdHome();
        using EnvScope env = Env(passwd, ("XDG_DATA_HOME", "relative/data"), ("XDG_CONFIG_HOME", string.Empty));

        Assert.Equal(Under(passwd), V2Home.ThisUsersV1Folders(), StringComparer.Ordinal);
    }

    [Fact]
    public void A_v2_home_inside_a_v1_folder_of_HOME_is_refused_when_HOME_differs_from_the_passwd_home()
    {
        _ = PasswdHome();
        string home = Directory.CreateDirectory(Path.Combine(_base, "env-home")).FullName;
        using EnvScope env = Env(home);
        string inside = Path.Combine(home, ".config", "opencode", "v2");

        LaunchException ex = Assert.Throws<LaunchException>(() => V2Home.Create(inside, V2Home.ThisUsersV1Folders()));

        Assert.Contains("is or is inside the v1 folder " + Path.Combine(home, ".config", "opencode"), ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("XDG_DATA_HOME")]
    [InlineData("XDG_STATE_HOME")]
    [InlineData("XDG_CONFIG_HOME")]
    [InlineData("XDG_CACHE_HOME")]
    public void A_v2_home_inside_an_XDG_opencode_folder_is_refused(string variable)
    {
        string passwd = PasswdHome();
        string xdg = Path.Combine(_base, "xdg");
        using EnvScope env = Env(passwd, (variable, xdg));

        LaunchException ex = Assert.Throws<LaunchException>(() => V2Home.Create(Path.Combine(xdg, "opencode", "v2"), V2Home.ThisUsersV1Folders()));

        Assert.Contains("is or is inside the v1 folder " + Path.Combine(xdg, "opencode"), ex.Message, StringComparison.Ordinal);
    }
}
