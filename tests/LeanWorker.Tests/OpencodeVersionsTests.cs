using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The accepted opencode 2 versions (spec V1, V2, section 13): the list shipped in the launcher is embedded and empty;
/// a version is accepted by exact ordinal string equality only (no range, no prefix, no case folding); the file's
/// rules (schema 1, known keys, a version listed once).
/// </summary>
public sealed class OpencodeVersionsTests
{
    private const string Source = "test-versions.json";

    private static LaunchException Refused(string json)
    {
        LaunchException ex = Assert.Throws<LaunchException>(() => OpencodeVersions.Parse(json, Source));
        Assert.StartsWith(Source, ex.Message, StringComparison.Ordinal);
        return ex;
    }

    // ---- the shipped list ----

    [Fact]
    public void The_shipped_list_is_empty()
    {
        Assert.Empty(OpencodeVersions.Shipped().Accepted);
        Assert.False(OpencodeVersions.Shipped().Accepts("2.4.2"));
    }

    [Fact]
    public void The_shipped_list_is_an_embedded_resource_with_the_section_13_text()
    {
        using Stream? stream = typeof(OpencodeVersions).Assembly.GetManifestResourceStream(OpencodeVersions.ResourceName);
        Assert.NotNull(stream);
        using StreamReader reader = new(stream);

        Assert.Equal("{\"schema\":1,\"accepted\":[]}", reader.ReadToEnd().Trim());
    }

    [Fact]
    public void The_list_is_not_copied_next_to_the_launcher() =>
        Assert.False(File.Exists(Path.Combine(AppContext.BaseDirectory, "opencode-versions.json")), "opencode-versions.json is in the output folder, where it could be edited");

    // ---- exact compare ----

    [Fact]
    public void A_listed_version_is_accepted() => Assert.True(OpencodeVersions.ForTest(["2.4.2"]).Accepts("2.4.2"));

    [Theory]
    [InlineData("2.4")]
    [InlineData("2")]
    [InlineData("2.4.20")]
    [InlineData("2.4.2.1")]
    [InlineData("2.4.2-beta")]
    [InlineData("v2.4.2")]
    [InlineData(" 2.4.2")]
    [InlineData("2.4.2 ")]
    [InlineData("2.4.3")]
    [InlineData("")]
    public void A_version_that_is_not_exactly_listed_is_refused(string version) =>
        Assert.False(OpencodeVersions.ForTest(["2.4.2"]).Accepts(version));

    [Theory]
    [InlineData("2.4.x", "2.4.2")]
    [InlineData("^2.4.0", "2.4.2")]
    [InlineData("~2.4.0", "2.4.2")]
    [InlineData(">=2.4.0", "2.4.2")]
    [InlineData("2.4.*", "2.4.2")]
    [InlineData("*", "2.4.2")]
    [InlineData("2.4", "2.4.2")]
    [InlineData("2", "2.4.2")]
    public void A_listed_range_or_prefix_is_only_its_own_literal_text(string listed, string version)
    {
        OpencodeVersions list = OpencodeVersions.ForTest([listed]);

        Assert.False(list.Accepts(version));
        Assert.True(list.Accepts(listed));
    }

    [Theory]
    [InlineData("2.4.2-RC1", "2.4.2-rc1")]
    [InlineData("2.4.2-rc1", "2.4.2-RC1")]
    public void The_compare_is_case_sensitive(string listed, string version) =>
        Assert.False(OpencodeVersions.ForTest([listed]).Accepts(version));

    [Fact]
    public void The_compare_is_ordinal_not_culture_aware()
    {
        // A precomposed e-acute and an e followed by a combining acute accent: equal in a culture-aware compare.
        string precomposed = "2.4.2" + (char)0xe9;
        string combining = "2.4.2e" + (char)0x301;

        Assert.False(OpencodeVersions.ForTest([precomposed]).Accepts(combining));
    }

    // ---- the file ----

    [Fact]
    public void A_file_with_full_entries_is_read_in_order()
    {
        OpencodeVersions list = OpencodeVersions.Parse(
            """{"schema":1,"accepted":[{"version":"2.4.2","integrity":"sha512-x","battery":"b","added":"2026-11-30","plugins":{}},{"version":"2.5.0"}]}""",
            Source);

        Assert.Equal(["2.4.2", "2.5.0"], list.Accepted, StringComparer.Ordinal);
    }

    [Fact]
    public void A_version_listed_twice_is_refused()
    {
        LaunchException ex = Refused("""{"schema":1,"accepted":[{"version":"2.4.2"},{"version":"2.4.2"}]}""");

        Assert.Contains("accepted[1].version \"2.4.2\" is listed twice", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Two_versions_differing_in_case_are_not_a_duplicate() =>
        Assert.Equal(2, OpencodeVersions.Parse("""{"schema":1,"accepted":[{"version":"2.4.2-rc"},{"version":"2.4.2-RC"}]}""", Source).Accepted.Count);

    [Fact]
    public void A_schema_other_than_1_is_refused() =>
        Assert.Contains("schema must be the number 1", Refused("""{"schema":2,"accepted":[]}""").Message, StringComparison.Ordinal);

    [Fact]
    public void An_unknown_top_level_key_is_refused() =>
        Assert.Contains("unknown key \"ranges\" at top level", Refused("""{"schema":1,"accepted":[],"ranges":["2.x"]}""").Message, StringComparison.Ordinal);

    [Fact]
    public void An_unknown_entry_key_is_refused() =>
        Assert.Contains("unknown key \"range\" at accepted[0]", Refused("""{"schema":1,"accepted":[{"version":"2.4.2","range":"^2"}]}""").Message, StringComparison.Ordinal);

    [Fact]
    public void A_duplicate_key_is_refused() =>
        Assert.Contains("duplicate key \"version\"", Refused("""{"schema":1,"accepted":[{"version":"2.4.2","version":"2.4.3"}]}""").Message, StringComparison.Ordinal);

    [Theory]
    [InlineData("""{"schema":1}""", "accepted must be an array")]
    [InlineData("""{"schema":1,"accepted":{}}""", "accepted must be an array")]
    [InlineData("""{"schema":1,"accepted":["2.4.2"]}""", "accepted[0] must be an object")]
    [InlineData("""{"schema":1,"accepted":[{}]}""", "accepted[0].version must be a non-empty string")]
    [InlineData("""{"schema":1,"accepted":[{"version":""}]}""", "accepted[0].version must be a non-empty string")]
    [InlineData("""{"schema":1,"accepted":[{"version":2}]}""", "accepted[0].version must be a non-empty string")]
    [InlineData("""{"schema":1,"accepted":[{"version":"2.4.2\u0000"}]}""", "is not allowed")]
    public void A_malformed_list_is_refused(string json, string why) =>
        Assert.Contains(why, Refused(json).Message, StringComparison.Ordinal);
}
