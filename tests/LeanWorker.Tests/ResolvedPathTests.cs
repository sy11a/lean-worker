using System.Runtime.Versioning;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The launcher's real-path resolver (issue #203), the same cases as the harness's RealPath tests
/// (tests/LeanWorker.Harness/HarnessBeltSelfTests.cs): a symlink in the middle or last component, a relative target, a
/// missing tail, and a loop or a relative path failing closed with a <see cref="LaunchException"/>. Every case works in
/// a fresh temp directory.
/// </summary>
[UnsupportedOSPlatform("windows")]
public sealed class ResolvedPathTests : IDisposable
{
    private readonly TempDirs _dirs = new();

    /// <summary>
    /// The real path of the temp directory, so expected values are spelled the way the resolver gives them.
    /// </summary>
    private readonly string _real;

    public ResolvedPathTests() => _real = ResolvedPath.Of(_dirs.Create("lw-resolved"));

    public void Dispose() => _dirs.Dispose();

    [Fact]
    public void A_plain_path_resolves_to_itself_with_dots_and_doubled_separators_normalised()
    {
        string b = Path.Combine(_real, "a", "b");
        _ = Directory.CreateDirectory(b);

        Assert.Equal(b, ResolvedPath.Of(b));
        Assert.Equal(b, ResolvedPath.Of(Path.Combine(_real, "a", ".", "b", "..", "b") + "/"));
        Assert.Equal(b, ResolvedPath.Of(_real + "/a//b"));
    }

    [Fact]
    public void A_symlink_in_the_last_component_resolves_to_its_target()
    {
        string b = Path.Combine(_real, "a", "b");
        _ = Directory.CreateDirectory(b);
        string absolute = Path.Combine(_real, "abs-link");
        _ = Directory.CreateSymbolicLink(absolute, b);
        string relative = Path.Combine(_real, "a", "rel-link");
        _ = Directory.CreateSymbolicLink(relative, "b");

        Assert.Equal(b, ResolvedPath.Of(absolute));
        Assert.Equal(b, ResolvedPath.Of(relative));
    }

    [Fact]
    public void A_symlink_in_a_middle_component_resolves_and_a_later_dot_dot_follows_the_real_tree()
    {
        string b = Path.Combine(_real, "a", "b");
        _ = Directory.CreateDirectory(Path.Combine(b, "c"));
        string mid = Path.Combine(_real, "mid");
        _ = Directory.CreateSymbolicLink(mid, b);

        Assert.Equal(Path.Combine(b, "c"), ResolvedPath.Of(Path.Combine(mid, "c")));
        Assert.Equal(Path.Combine(_real, "a"), ResolvedPath.Of(Path.Combine(mid, "..")));
    }

    [Fact]
    public void A_relative_link_target_resolves_from_the_link_folder_and_chained_links_are_followed()
    {
        string target = Path.Combine(_real, "target");
        _ = Directory.CreateDirectory(target);
        _ = Directory.CreateDirectory(Path.Combine(_real, "x"));
        string up = Path.Combine(_real, "x", "up");
        _ = Directory.CreateSymbolicLink(up, Path.Combine("..", "target"));
        string chained = Path.Combine(_real, "chained");
        _ = Directory.CreateSymbolicLink(chained, Path.Combine("x", "up"));

        Assert.Equal(target, ResolvedPath.Of(up));
        Assert.Equal(Path.Combine(target, "file"), ResolvedPath.Of(Path.Combine(chained, "file")));
    }

    [Fact]
    public void A_relative_target_with_dot_dot_in_the_middle_resolves_from_the_link_folder()
    {
        string b = Path.Combine(_real, "a", "b");
        _ = Directory.CreateDirectory(b);
        string deep = Path.Combine(_real, "p", "q");
        _ = Directory.CreateDirectory(deep);
        string link = Path.Combine(deep, "link");
        _ = Directory.CreateSymbolicLink(link, "../../a/./x/../b");
        string viaLink = Path.Combine(_real, "via");
        _ = Directory.CreateSymbolicLink(viaLink, b);
        string through = Path.Combine(deep, "through");
        _ = Directory.CreateSymbolicLink(through, "../../via/../a/b");

        Assert.Equal(b, ResolvedPath.Of(link));
        Assert.Equal(Path.Combine(b, "c"), ResolvedPath.Of(Path.Combine(link, "c")));
        Assert.Equal(Path.Combine(_real, "a", "a", "b"), ResolvedPath.Of(through));
    }

    [Fact]
    public void A_missing_tail_under_an_existing_prefix_is_appended_as_written()
    {
        string a = Path.Combine(_real, "a");
        _ = Directory.CreateDirectory(a);
        string mid = Path.Combine(_real, "mid");
        _ = Directory.CreateSymbolicLink(mid, a);

        Assert.Equal(Path.Combine(a, "missing", "deeper"), ResolvedPath.Of(Path.Combine(mid, "missing", "deeper")));
        Assert.Equal(Path.Combine(_real, "nothing", "here"), ResolvedPath.Of(Path.Combine(_real, "nothing", "here")));
    }

    [Fact]
    public void Dot_dot_after_a_link_goes_to_the_target_parent()
    {
        string b = Path.Combine(_real, "a", "b");
        _ = Directory.CreateDirectory(b);
        _ = Directory.CreateDirectory(Path.Combine(_real, "x"));
        string link = Path.Combine(_real, "x", "link");
        _ = Directory.CreateSymbolicLink(link, b);

        Assert.Equal(Path.Combine(_real, "a"), ResolvedPath.Of(link + "/.."));
        Assert.Equal(Path.Combine(_real, "a", "sibling"), ResolvedPath.Of(link + "/../sibling"));
        Assert.Equal(_real, ResolvedPath.Of(link + "/../.."));
    }

    [Fact]
    public void A_trailing_separator_is_dropped()
    {
        string b = Path.Combine(_real, "a", "b");
        _ = Directory.CreateDirectory(b);
        string link = Path.Combine(_real, "link");
        _ = Directory.CreateSymbolicLink(link, b);

        Assert.Equal(b, ResolvedPath.Of(link + "/"));
        Assert.Equal(b, ResolvedPath.Of(link + "//"));
        Assert.Equal(b, ResolvedPath.Of(b + "/"));
        Assert.Equal(Path.Combine(b, "missing"), ResolvedPath.Of(Path.Combine(link, "missing") + "/"));
    }

    [Fact]
    public void Components_under_a_regular_file_count_as_missing()
    {
        string a = Path.Combine(_real, "a");
        _ = Directory.CreateDirectory(a);
        string file = Path.Combine(a, "file");
        File.WriteAllText(file, "x");
        string fileLink = Path.Combine(_real, "file-link");
        _ = File.CreateSymbolicLink(fileLink, file);

        Assert.Equal(Path.Combine(file, "x"), ResolvedPath.Of(Path.Combine(file, "x")));
        Assert.Equal(Path.Combine(file, "x", "y"), ResolvedPath.Of(Path.Combine(file, "x", "y")));
        Assert.Equal(Path.Combine(file, "x"), ResolvedPath.Of(Path.Combine(fileLink, "x")));
        Assert.Equal(file, ResolvedPath.Of(Path.Combine(file, "x", "..")));
    }

    [Fact]
    public void A_loop_fails_closed()
    {
        string one = Path.Combine(_real, "loop-one");
        string two = Path.Combine(_real, "loop-two");
        _ = File.CreateSymbolicLink(one, two);
        _ = File.CreateSymbolicLink(two, one);
        string self = Path.Combine(_real, "self");
        _ = File.CreateSymbolicLink(self, self);

        foreach (string path in new[] { one, Path.Combine(two, "x"), self })
        {
            LaunchException ex = Assert.Throws<LaunchException>(() => ResolvedPath.Of(path));
            Assert.Contains("a loop", ex.Message, StringComparison.Ordinal);
            Assert.Contains(path, ex.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void A_chain_of_exactly_the_link_limit_resolves_and_one_more_fails_closed()
    {
        string target = Path.Combine(_real, "target");
        _ = Directory.CreateDirectory(target);
        string previous = target;
        for (int i = 1; i <= ResolvedPath.MaxLinks + 1; i++)
        {
            string link = Path.Combine(_real, "l" + i.ToString(System.Globalization.CultureInfo.InvariantCulture));
            _ = Directory.CreateSymbolicLink(link, previous);
            previous = link;
        }

        Assert.Equal(target, ResolvedPath.Of(Path.Combine(_real, "l" + ResolvedPath.MaxLinks.ToString(System.Globalization.CultureInfo.InvariantCulture))));
        Assert.Contains("a loop", Assert.Throws<LaunchException>(() => ResolvedPath.Of(previous)).Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("relative/path")]
    [InlineData("./x")]
    [InlineData("~/x")]
    [InlineData("")]
    public void A_relative_path_fails_closed(string path) =>
        Assert.Contains("is not an absolute path", Assert.Throws<LaunchException>(() => ResolvedPath.Of(path)).Message, StringComparison.Ordinal);

    [Theory]
    [InlineData("/a/b", "/a", true)]
    [InlineData("/a", "/a", true)]
    [InlineData("/a", "/a/", true)]
    [InlineData("/a/b/c", "/a", true)]
    [InlineData("/ab", "/a", false)]
    [InlineData("/a", "/a/b", false)]
    [InlineData("/", "/a", false)]
    [InlineData("/anything", "/", true)]
    [InlineData("/", "/", true)]
    public void IsAtOrUnder_compares_whole_components(string path, string dir, bool expected) =>
        Assert.Equal(expected, ResolvedPath.IsAtOrUnder(path, dir));
}
