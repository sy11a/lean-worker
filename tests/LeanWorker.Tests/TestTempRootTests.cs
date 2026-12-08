using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// <see cref="TestTempRoot"/> (issues #383 and #208).
/// </summary>
public sealed class TestTempRootTests
{
    private const string Home = "/home/lw-no-such-user";

    [Fact]
    public void The_tests_temp_path_is_outside_the_passwd_home() => Assert.False(TestTempRoot.IsInHome(Path.GetTempPath()), Path.GetTempPath());

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void An_unset_or_blank_TMPDIR_needs_a_private_root(string? tmpdir)
    {
        Assert.True(TestTempRoot.NeedsPrivateRoot(tmpdir, Home));
        Assert.True(TestTempRoot.NeedsPrivateRoot(tmpdir, home: null));
    }

    [Theory]
    [InlineData("/tmp")]
    [InlineData("/tmp/")]
    [InlineData("/var/tmp")]
    public void An_explicit_TMPDIR_outside_the_home_is_honored(string tmpdir) => Assert.False(TestTempRoot.NeedsPrivateRoot(tmpdir, Home));

    [Theory]
    [InlineData(Home)]
    [InlineData(Home + "/")]
    [InlineData(Home + "/.cache/tmp")]
    public void An_explicit_TMPDIR_at_or_under_the_home_needs_a_private_root(string tmpdir)
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "the home rule is about POSIX paths");

        Assert.True(TestTempRoot.NeedsPrivateRoot(tmpdir, Home));
    }

    [Fact]
    public void A_run_without_TMPDIR_has_its_temp_path_in_the_private_root()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "only Linux is redirected");
        Assert.SkipUnless(string.IsNullOrWhiteSpace(TestTempRoot.CallerValue), "the caller set TMPDIR");

        string root = Assert.IsType<string>(TestTempRoot.PrivateRoot);
        Assert.StartsWith("/var/tmp/lw-tests-", root, StringComparison.Ordinal);

        // At or under, not equal: a test running beside this one may point TMPDIR at its own folder inside the root.
        Assert.StartsWith(root + "/", Path.GetTempPath(), StringComparison.Ordinal);
    }
}
