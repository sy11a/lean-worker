using System.Runtime.Versioning;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The accepted opencode 2 versions (spec V1, V2, section 13): the list shipped in the launcher is embedded; V2 added 2.4.2 by the battery pull request;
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
    public void The_shipped_list_accepts_exactly_2_4_2_with_its_battery_evidence()
    {
        Assert.Equal(["2.4.2"], OpencodeVersions.Shipped().Accepted);
        Assert.True(OpencodeVersions.Shipped().Accepts("2.4.2"));
        OpencodeVersion? entry = OpencodeVersions.Shipped().Entry("2.4.2");
        Assert.NotNull(entry);
        Assert.StartsWith("sha512-", entry.Integrity, StringComparison.Ordinal);
        Assert.False(string.IsNullOrWhiteSpace(entry.Battery), "the entry carries the battery run's log (V2)");
    }

    [Fact]
    public void The_shipped_list_is_an_embedded_resource_with_the_section_13_text()
    {
        using Stream? stream = typeof(OpencodeVersions).Assembly.GetManifestResourceStream(OpencodeVersions.ResourceName);
        Assert.NotNull(stream);
        using StreamReader reader = new(stream);

        Assert.StartsWith("{\"schema\":1,\"accepted\":[{\"version\":\"2.4.2\"", reader.ReadToEnd().Trim(), StringComparison.Ordinal);
    }

    /// <summary>
    /// The shipped pins file must equal the hashes of the plugin sources the launcher embeds: a text edit to a plugin
    /// without recomputing its pin in opencode-versions.json fails here (V3). The expectation is computed from the
    /// embedded files, the actual from the shipped JSON, so neither side is derived from the other.
    /// </summary>
    [Theory]
    [UnsupportedOSPlatform("windows")]
    [InlineData("lean-worker-guard")]
    [InlineData("lean-worker-reload")]
    public void The_shipped_pin_of_each_plugin_equals_the_hash_of_its_embedded_sources(string name)
    {
        OpencodeVersion entry = OpencodeVersions.Shipped().Entry("2.4.2")!;

        Assert.True(entry.Plugins.TryGetValue(name, out string? pinned), name + " is pinned in the shipped list");
        Assert.Equal(Opencode2Rig.ExpectedHash(Opencode2Install.EmbeddedPluginFiles(name)), pinned);
    }

    /// <summary>
    /// Slice 6: the shipped reload pin equals the folder hash recomputed over the plugin folder IN THE TREE
    /// (<c>skills/lean-worker/opencode2/lean-worker-reload/</c>, read from disk, not from the embedded copy) — an
    /// edit to the plugin without the recomputed pin fails here, and the embedded copy is the tree's.
    /// </summary>
    [Fact]
    [UnsupportedOSPlatform("windows")]
    public void The_shipped_reload_pin_equals_the_hash_of_the_plugin_folder_in_the_tree()
    {
        string folder = Path.Combine(GuardRig.RepoRoot(), "skills", "lean-worker", "opencode2", "lean-worker-reload");
        List<PluginFile> onDisk = [];
        foreach (string path in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
        {
            onDisk.Add(new PluginFile(Path.GetRelativePath(folder, path).Replace('\\', '/'), File.ReadAllBytes(path)));
        }
        string pinned = OpencodeVersions.Shipped().Entry("2.4.2")!.Plugins["lean-worker-reload"];

        Assert.Equal(["index.ts", "package.json"], onDisk.Select(f => f.RelativePath).Order(StringComparer.Ordinal), StringComparer.Ordinal);
        Assert.Equal(pinned, Opencode2Rig.ExpectedHash(onDisk));
        Assert.Equal(pinned, Opencode2Rig.ExpectedHash(Opencode2Install.EmbeddedPluginFiles("lean-worker-reload")));
        Assert.Contains("\"version\": \"1.2.1\"", System.Text.Encoding.UTF8.GetString(onDisk.Single(f => f.RelativePath is "package.json").Content), StringComparison.Ordinal);
    }

    [Fact]
    public void The_shipped_list_pins_exactly_the_two_shipped_plugins() =>
        Assert.Equal(["lean-worker-guard", "lean-worker-reload"], OpencodeVersions.Shipped().Entry("2.4.2")!.Plugins.Keys.Order(StringComparer.Ordinal), StringComparer.Ordinal);

    /// <summary>
    /// Slice 6 (#491, R9's arbitration): the reload plugin's behavior change bumped its version 1.1.0 -> 1.2.0 (the pin
    /// moved with it); the r2b follow-ups bumped it again 1.2.0 -> 1.2.1 (the hold-vs-wait cross-validation and the
    /// header docs pass, the pin recomputed in the same round); the embedded package.json and the steer text
    /// (slice 5's) are the shipped ones.
    /// </summary>
    [Fact]
    public void The_embedded_reload_plugin_is_version_1_2_1_and_its_steer_asks_the_succession_line()
    {
        IReadOnlyList<PluginFile> files = Opencode2Install.EmbeddedPluginFiles("lean-worker-reload");
        string package = System.Text.Encoding.UTF8.GetString(files.Single(f => f.RelativePath is "package.json").Content);
        string index = System.Text.Encoding.UTF8.GetString(files.Single(f => f.RelativePath is "index.ts").Content);

        Assert.Contains("\"version\": \"1.2.1\"", package, StringComparison.Ordinal);
        Assert.DoesNotContain("1.1.0", package, StringComparison.Ordinal);
        Assert.DoesNotContain("1.2.0", package, StringComparison.Ordinal);
        Assert.Contains("`Succession: continue — <one line: the next round>` or `Succession: none`", index, StringComparison.Ordinal);
        Assert.Contains("as a first-level line whether mintable work remains", index, StringComparison.Ordinal);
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

    /// <summary>
    /// A valid integrity: <c>sha512-</c> and the base64 of 64 bytes.
    /// </summary>
    private static readonly string _integrity = "sha512-" + Convert.ToBase64String(Enumerable.Range(0, 64).Select(i => (byte)i).ToArray());

    /// <summary>
    /// A valid plugin folder hash: <c>sha256-</c> and the base64 of 32 bytes.
    /// </summary>
    private static readonly string _pluginHash = "sha256-" + Convert.ToBase64String(Enumerable.Range(0, 32).Select(i => (byte)(i + 1)).ToArray());

    /// <summary>
    /// One full entry (section 13 shape) of <paramref name="version"/>, its <c>plugins</c> object <paramref name="plugins"/>.
    /// </summary>
    private static string EntryJson(string version, string plugins = "{}") =>
        "{\"version\":\"" + version + "\",\"integrity\":\"" + _integrity + "\",\"battery\":\"https://example.invalid/run/1\",\"added\":\"2026-11-30\",\"plugins\":" + plugins + "}";

    private static string FileJson(params string[] entries) => "{\"schema\":1,\"accepted\":[" + string.Join(',', entries) + "]}";

    [Fact]
    public void A_file_with_full_entries_is_read_in_order()
    {
        OpencodeVersions list = OpencodeVersions.Parse(FileJson(EntryJson("2.4.2", "{\"lean-worker\":\"" + _pluginHash + "\"}"), EntryJson("2.5.0")), Source);

        Assert.Equal(["2.4.2", "2.5.0"], list.Accepted, StringComparer.Ordinal);
        OpencodeVersion entry = list.Entry("2.4.2")!;
        Assert.Equal(_integrity, entry.Integrity);
        Assert.Equal("https://example.invalid/run/1", entry.Battery);
        Assert.Equal("2026-11-30", entry.Added);
        Assert.Equal(_pluginHash, entry.Plugins["lean-worker"]);
        Assert.Empty(list.Entry("2.5.0")!.Plugins);
        Assert.Null(list.Entry("2.4.3"));
    }

    [Fact]
    public void A_version_listed_twice_is_refused()
    {
        LaunchException ex = Refused(FileJson(EntryJson("2.4.2"), EntryJson("2.4.2")));

        Assert.Contains("accepted[1].version \"2.4.2\" is listed twice", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Two_versions_differing_in_case_are_not_a_duplicate() =>
        Assert.Equal(2, OpencodeVersions.Parse(FileJson(EntryJson("2.4.2-rc"), EntryJson("2.4.2-RC")), Source).Accepted.Count);

    // ---- the entry shape (section 13) ----

    [Theory]
    [InlineData("integrity")]
    [InlineData("battery")]
    [InlineData("added")]
    public void An_entry_missing_a_required_text_key_is_refused(string key)
    {
        System.Text.Json.Nodes.JsonObject entry = System.Text.Json.Nodes.JsonNode.Parse(EntryJson("2.4.2"))!.AsObject();
        _ = entry.Remove(key);

        LaunchException ex = Refused(FileJson(entry.ToJsonString()));

        Assert.Contains("accepted[0]." + key + " must be a non-empty string, got nothing (it is required)", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void An_entry_missing_plugins_is_refused()
    {
        System.Text.Json.Nodes.JsonObject entry = System.Text.Json.Nodes.JsonNode.Parse(EntryJson("2.4.2"))!.AsObject();
        _ = entry.Remove("plugins");

        LaunchException ex = Refused(FileJson(entry.ToJsonString()));

        Assert.Contains("accepted[0].plugins must be an object (possibly empty), got nothing (it is required)", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("\"none\"")]
    [InlineData("null")]
    public void Plugins_that_is_not_an_object_is_refused(string plugins) =>
        Assert.Contains("accepted[0].plugins must be an object", Refused(FileJson(EntryJson("2.4.2", plugins))).Message, StringComparison.Ordinal);

    [Theory]
    [InlineData("integrity")]
    [InlineData("battery")]
    [InlineData("added")]
    public void An_empty_text_key_is_refused(string key)
    {
        System.Text.Json.Nodes.JsonObject entry = System.Text.Json.Nodes.JsonNode.Parse(EntryJson("2.4.2"))!.AsObject();
        entry[key] = string.Empty;

        Assert.Contains("accepted[0]." + key + " must be a non-empty string", Refused(FileJson(entry.ToJsonString())).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void An_unknown_key_next_to_full_entry_keys_is_refused()
    {
        System.Text.Json.Nodes.JsonObject entry = System.Text.Json.Nodes.JsonNode.Parse(EntryJson("2.4.2"))!.AsObject();
        entry["npm"] = "@opencode/cli";

        Assert.Contains("unknown key \"npm\" at accepted[0]", Refused(FileJson(entry.ToJsonString())).Message, StringComparison.Ordinal);
    }

    public static TheoryData<string> BadIntegrities()
    {
        return
        [
            "sha512-x",
            "sha256-" + Convert.ToBase64String(new byte[64]),
            "sha1-" + Convert.ToBase64String(new byte[64]),
            Convert.ToBase64String(new byte[64]),
            "sha512-" + Convert.ToBase64String(new byte[32]),
            "sha512-" + Convert.ToBase64String(new byte[64]).TrimEnd('='),
            "SHA512-" + Convert.ToBase64String(new byte[64]),
            "sha512-" + Convert.ToBase64String(new byte[64]) + " ",
        ];
    }

    [Theory]
    [MemberData(nameof(BadIntegrities))]
    public void An_integrity_that_is_not_sha512_of_64_bytes_is_refused(string integrity)
    {
        System.Text.Json.Nodes.JsonObject entry = System.Text.Json.Nodes.JsonNode.Parse(EntryJson("2.4.2"))!.AsObject();
        entry["integrity"] = integrity;

        Assert.Contains("accepted[0].integrity must be \"sha512-\"", Refused(FileJson(entry.ToJsonString())).Message, StringComparison.Ordinal);
    }

    public static TheoryData<string> BadPluginHashes()
    {
        return
        [
            "\"sha512-" + Convert.ToBase64String(new byte[64]) + "\"",
            "\"sha256-" + Convert.ToBase64String(new byte[31]) + "\"",
            "\"sha256-x\"",
            "\"" + Convert.ToBase64String(new byte[32]) + "\"",
            "\"\"",
            "32",
            "null",
            "{}",
        ];
    }

    [Theory]
    [MemberData(nameof(BadPluginHashes))]
    public void A_plugin_hash_that_is_not_sha256_of_32_bytes_is_refused(string value)
    {
        LaunchException ex = Refused(FileJson(EntryJson("2.4.2", "{\"lean-worker\":" + value + "}")));

        Assert.Contains("accepted[0].plugins.lean-worker must be \"sha256-\"", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Lean")]
    [InlineData("-x")]
    [InlineData("a/b")]
    [InlineData("node_modules")]
    [InlineData("package.json")]
    public void A_plugin_name_that_is_not_a_folder_name_is_refused(string name)
    {
        LaunchException ex = Refused(FileJson(EntryJson("2.4.2", "{\"" + name + "\":\"" + _pluginHash + "\"}")));

        Assert.Contains("is not a plugin folder name", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_test_list_of_entries_keeps_integrity_and_plugins()
    {
        OpencodeVersion entry = new("2.4.2", _integrity, "b", "a", new Dictionary<string, string>(StringComparer.Ordinal) { ["p"] = _pluginHash });
        OpencodeVersions list = OpencodeVersions.ForTestEntries([entry]);

        Assert.True(list.Accepts("2.4.2"));
        Assert.Same(entry, list.Entry("2.4.2"));
        Assert.Empty(OpencodeVersions.ForTest(["2.4.2"]).Entry("2.4.2")!.Integrity);
    }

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
