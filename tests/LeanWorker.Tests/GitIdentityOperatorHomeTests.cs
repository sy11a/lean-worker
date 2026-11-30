using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// Where the operator's git identity is read from (plan G2): the passwd entry's home when it is absolute, else an
/// absolute <c>HOME</c>, else a <see cref="LaunchException"/>. The sources are handed in; no real passwd or git config.
/// </summary>
public sealed class GitIdentityOperatorHomeTests
{
    private static Func<string, string?> Env(string? home) => name => name is "HOME" ? home : null;

    [Fact]
    public void An_absolute_passwd_home_is_used_over_HOME() =>
        Assert.Equal("/home/operator", GitIdentity.OperatorHome(() => "/home/operator", Env("/home/other")));

    [Theory]
    [InlineData("relative/home")]
    [InlineData("")]
    [InlineData(null)]
    public void A_passwd_home_that_is_not_absolute_falls_back_to_an_absolute_HOME(string? passwd) =>
        Assert.Equal("/home/from-env", GitIdentity.OperatorHome(() => passwd, Env("/home/from-env")));

    [Theory]
    [InlineData(null, null)]
    [InlineData("relative/home", "also/relative")]
    [InlineData(null, "")]
    [InlineData("", "~")]
    public void Neither_an_absolute_passwd_home_nor_an_absolute_HOME_is_a_LaunchException(string? passwd, string? home)
    {
        LaunchException ex = Assert.Throws<LaunchException>(() => GitIdentity.OperatorHome(() => passwd, Env(home)));

        Assert.Contains("the home directory is not known", ex.Message, StringComparison.Ordinal);
    }
}
