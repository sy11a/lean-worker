using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// <see cref="TestTempRoot"/> (issue #383).
/// </summary>
public sealed class TestTempRootTests
{
    [Fact]
    public void The_tests_temp_path_is_outside_the_passwd_home() => Assert.False(TestTempRoot.IsInHome(Path.GetTempPath()), Path.GetTempPath());
}
