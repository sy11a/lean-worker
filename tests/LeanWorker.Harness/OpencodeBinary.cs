using Xunit;

namespace LeanWorker.Harness;

/// <summary>
/// The fetched opencode platform binary of one version (spec H1, 0.5), in
/// <c>~/.cache/lean-worker/harness/opencode/&lt;version&gt;/pkg/package/bin/opencode</c>: the <c>binary</c> path of
/// every entry of <c>tests/harness/opencode-binaries.json</c> (2.4.2 from <c>@opencode/cli-linux-x64</c>, 1.19.6 from
/// <c>opencode-linux-x64</c>). A missing binary fails the case with the fetch command; it is never a silent skip.
/// </summary>
internal static class OpencodeBinary
{
    /// <summary>
    /// The version the cases of this pull request run against.
    /// </summary>
    public const string Version = "2.4.2";

    /// <summary>
    /// Where the fetch script unpacks <paramref name="version"/> for the real home's user.
    /// </summary>
    public static string PathOf(string version) => PathOf(version, HarnessHome.RealHomeOf());

    /// <summary>
    /// Where the fetch script unpacks <paramref name="version"/> under <paramref name="realHome"/> (a real home read
    /// before any case changed HOME, e.g. <see cref="HarnessHome.RealHome"/>).
    /// </summary>
    public static string PathOf(string version, string realHome) => Path.Combine(realHome, ".cache/lean-worker/harness/opencode", version, "pkg/package/bin/opencode");

    /// <summary>
    /// The binary of <paramref name="version"/>; fails the case when it was not fetched.
    /// </summary>
    public static string Require(string version) => Require(version, HarnessHome.RealHomeOf());

    /// <summary>
    /// The binary of <paramref name="version"/> under <paramref name="realHome"/>; fails the case when it was not fetched.
    /// Reads no variable, so it is safe while a launch environment has HOME pointing elsewhere.
    /// </summary>
    public static string Require(string version, string realHome)
    {
        string path = PathOf(version, realHome);
        if (!File.Exists(path))
        {
            Assert.Fail("opencode " + version + " is not fetched (" + path + " is missing); run: sh tests/harness/fetch-opencode.sh " + version);
        }

        return path;
    }
}
