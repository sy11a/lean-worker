using Xunit;

namespace LeanWorker.Harness;

/// <summary>
/// The fetched opencode platform binary of one version (spec H1, 0.5), in
/// <c>~/.cache/lean-worker/harness/opencode/&lt;version&gt;/pkg/package/bin/opencode</c>. A missing binary fails the case
/// with the fetch command; it is never a silent skip.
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
    public static string PathOf(string version) => Path.Combine(HarnessHome.RealHomeOf(), ".cache/lean-worker/harness/opencode", version, "pkg/package/bin/opencode");

    /// <summary>
    /// The binary of <paramref name="version"/>; fails the case when it was not fetched.
    /// </summary>
    public static string Require(string version)
    {
        string path = PathOf(version);
        if (!File.Exists(path))
        {
            Assert.Fail("opencode " + version + " is not fetched (" + path + " is missing); run: sh tests/harness/fetch-opencode.sh " + version);
        }

        return path;
    }
}
