using System.Runtime.Versioning;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The V3 check (<see cref="PluginPins"/>) on a v2 home <c>opencode2 install</c> filled (<see cref="Opencode2Rig"/>,
/// with the probe plugin): the global config is strict JSON with only <c>$schema</c>, <c>update</c> ("disable"),
/// <c>plugin</c> and <c>plugins</c>; every plugin entry is exactly a pinned local folder &lt;home&gt;/plugins/&lt;name&gt;
/// (no npm plugin of any form, no object form, no link on its path, a package.json whose main stays inside) whose
/// folder hash matches the version's entry; the allow-lists of the home root, .config, the config folder, .opencode,
/// plugins, lib, bin and .cache, the .gitconfig text, node_modules above the home and the crashed-install leftovers.
/// </summary>
[UnsupportedOSPlatform("windows")]
public sealed class PluginPinsTests : IDisposable
{
    private static readonly PluginFile[] _tree =
    [
        new("b.txt", "b"u8.ToArray()),
        new("b/c.txt", "c"u8.ToArray()),
        new("Z", []),
        new("a-z", "dash"u8.ToArray()),
        new("deep/er/still/x.js", Encoding.UTF8.GetBytes("café")),
    ];

    private readonly Opencode2Rig _rig = new Opencode2Rig().WithProbePlugin();

    public void Dispose() => _rig.Dispose();

    private string Probe => _rig.ProbeFolder;

    private async Task<(V2Home Home, OpencodeVersion Entry)> InstalledAsync() => (await _rig.InstalledAsync(), _rig.Entry());

    private static LaunchException Refused(V2Home home, OpencodeVersion entry)
    {
        LaunchException ex = Assert.Throws<LaunchException>(() => PluginPins.Check(home, entry));
        Assert.IsNotType<LaunchRefusedException>(ex);
        return ex;
    }

    private async Task<LaunchException> RefusedAfterAsync(Action change)
    {
        (V2Home home, OpencodeVersion entry) = await InstalledAsync();
        change();
        return Refused(home, entry);
    }

    /// <summary>
    /// Installs, makes <paramref name="change"/>, runs the check (which must pass) and returns the home's root.
    /// </summary>
    private async Task<string> PassesAfterAsync(Action change)
    {
        (V2Home home, OpencodeVersion entry) = await InstalledAsync();
        change();
        PluginPins.Check(home, entry);
        return home.Root;
    }

    /// <summary>
    /// Writes <paramref name="text"/> as the global config with the V3 off keys first (<see cref="V2Fixture.WithOffKeys(string)"/>).
    /// </summary>
    private void WriteConfig(string text) => File.WriteAllText(_rig.ConfigFile, V2Fixture.WithOffKeys(text));

    /// <summary>
    /// Writes <paramref name="text"/> as the global config exactly (no off key added).
    /// </summary>
    private void WriteConfigAsIs(string text) => File.WriteAllText(_rig.ConfigFile, text);

    private static string Config(string key, params JsonNode?[] entries) =>
        new JsonObject { ["update"] = "disable", [key] = new JsonArray(entries) }.ToJsonString();

    private static void Touch(string path)
    {
        _ = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "x");
    }

    /// <summary>
    /// Makes <paramref name="path"/> (its parent folders first) as a <c>file</c>, a <c>folder</c> or a symlink to
    /// <paramref name="linkTarget"/> (any other <paramref name="kind"/>).
    /// </summary>
    private static void Make(string path, string kind, string linkTarget)
    {
        if (kind is "file")
        {
            Touch(path);
            return;
        }

        _ = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        _ = kind is "folder" ? Directory.CreateDirectory(path) : Directory.CreateSymbolicLink(path, linkTarget);
    }

    // ---- the installed home ----

    [Fact]
    public async Task The_installed_home_passesAsync()
    {
        (V2Home home, OpencodeVersion entry) = await InstalledAsync();

        PluginPins.Check(home, entry);
    }

    [Fact]
    public async Task Both_list_keys_naming_the_pinned_folder_passAsync() =>
        Assert.Equal(_rig.Home, await PassesAfterAsync(() => WriteConfig("{\"$schema\":\"https://opencode.ai/config.json\",\"update\":\"disable\",\"plugin\":[\"" + Probe + "\"],\"plugins\":[\"" + Probe + "\"]}")));

    [Fact]
    public async Task A_config_with_no_plugin_list_passesAsync() => Assert.Equal(_rig.Home, await PassesAfterAsync(() => WriteConfig("{\"update\":\"disable\"}")));

    // ---- npm plugins of every form ----

    public static TheoryData<string, string> NpmEntries()
    {
        string[] entries =
        [
            "a@1.2.3", "@s/a@1.2.3-rc.1", "@s/a@1.2.3", "a@^1.2.3", "a@~1.2.3", "a@>=1.0.0", "a@1.x", "a@*", "a@latest", "a@next",
            "a", "@s/a", "opencode-plugin", "https://example.com/a.tgz", "http://example.com/a.tgz", "git+https://github.com/x/y.git",
            "git://github.com/x/y.git", "github:x/y", "x/y", "file:../plugin", "file:/abs/plugin", "npm:other@1.0.0",
            "a@npm:b@1.0.0", "./plugins/probe", "plugins/probe", "~/plugins/probe", string.Empty, "x@^1",
        ];
        TheoryData<string, string> data = [];
        foreach (string key in PluginPins.ListKeys)
        {
            foreach (string entry in entries)
            {
                data.Add(key, entry);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(NpmEntries))]
    public async Task Every_npm_style_entry_is_refusedAsync(string key, string entry)
    {
        LaunchException ex = await RefusedAfterAsync(() => WriteConfig(Config(key, JsonValue.Create(Probe), JsonValue.Create(entry))));

        Assert.Contains(key + "[1]", ex.Message, StringComparison.Ordinal);
        Assert.Contains("npm plugins are not allowed in the v2 home", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("plugin")]
    [InlineData("plugins")]
    public async Task An_object_form_entry_is_refusedAsync(string key)
    {
        LaunchException ex = await RefusedAfterAsync(() => WriteConfig(Config(key, new JsonObject { ["name"] = Probe })));

        Assert.Contains(key + "[0] must be a string naming a pinned plugin folder (V3; an object-form entry is refused), got an object", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("[{}, \"/x\"]")]
    [InlineData("[[\"nested\"]]")]
    [InlineData("[1]")]
    [InlineData("[null]")]
    [InlineData("[true]")]
    public async Task An_entry_that_is_not_a_string_is_refusedAsync(string list)
    {
        LaunchException ex = await RefusedAfterAsync(() => WriteConfig("{\"update\":\"disable\",\"plugins\":" + list + "}"));

        Assert.Contains("plugins[0] must be a string naming a pinned plugin folder", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("plugin", "\"x\"")]
    [InlineData("plugins", "{}")]
    [InlineData("plugins", "null")]
    [InlineData("plugin", "1")]
    public async Task A_list_key_that_is_not_an_array_is_refusedAsync(string key, string value)
    {
        LaunchException ex = await RefusedAfterAsync(() => WriteConfig("{\"update\":\"disable\",\"" + key + "\":" + value + "}"));

        Assert.Contains(key + " must be an array of strings", ex.Message, StringComparison.Ordinal);
    }

    // ---- the config's JSON and keys ----

    [Theory]
    [InlineData("{\"update\":\"disable\",\"update\":\"disable\"}", "duplicate key \"update\"")]
    [InlineData("{\"update\":\"disable\",\"plugins\":[],\"plugins\":[]}", "duplicate key \"plugins\"")]
    [InlineData("{\"update\":\"disable\",\"plugins\":[{\"a\":1,\"a\":2}]}", "duplicate key \"a\"")]
    public async Task A_duplicate_key_at_any_level_is_refusedAsync(string text, string why)
    {
        LaunchException ex = await RefusedAfterAsync(() => WriteConfig(text));

        Assert.Contains("is not valid JSON: " + why, ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("{\"update\":\"disable\" /* c */}")]
    [InlineData("// c\n{\"update\":\"disable\"}")]
    [InlineData("{\"update\":\"disable\",}")]
    [InlineData("{\"update\":\"disable\",\"plugins\":[\"x\",]}")]
    [InlineData("{\"update\":'disable'}")]
    [InlineData("")]
    [InlineData("[]")]
    public async Task Comments_trailing_commas_and_non_objects_are_refusedAsync(string text) =>
        Assert.Contains(_rig.ConfigFile, (await RefusedAfterAsync(() => WriteConfig(text))).Message, StringComparison.Ordinal);

    [Theory]
    [InlineData("mcp")]
    [InlineData("experimental")]
    [InlineData("agent")]
    [InlineData("permission")]
    [InlineData("instructions")]
    [InlineData("Plugins")]
    [InlineData("autoupdate")]
    [InlineData("snapshot")]
    [InlineData("Formatter")]
    public async Task A_key_outside_the_list_is_refusedAsync(string key)
    {
        LaunchException ex = await RefusedAfterAsync(() => WriteConfig("{\"update\":\"disable\",\"" + key + "\":{}}"));

        Assert.Contains("the key \"" + key + "\" is not allowed", ex.Message, StringComparison.Ordinal);
    }

    // ---- the off keys (P3-05: M5, F2) ----

    [Fact]
    public void The_off_keys_are_formatter_lsp_snapshots_and_automations_and_each_is_an_allowed_key()
    {
        Assert.Equal(["formatter", "lsp", "snapshots", "automations"], PluginPins.OffKeys, StringComparer.Ordinal);
        Assert.All(PluginPins.OffKeys, k => Assert.Contains(k, PluginPins.ConfigKeys, StringComparer.Ordinal));
    }

    public static TheoryData<string, string?> OffKeyValues()
    {
        TheoryData<string, string?> data = [];
        foreach (string key in PluginPins.OffKeys)
        {
            foreach (string? value in (string?[])[null, "true", "0", "null", "\"false\"", "\"\"", "{}", "[]", "[false]", "{\"enabled\":false}"])
            {
                data.Add(key, value);
            }
        }

        return data;
    }

    /// <summary>
    /// V3 (M5, F2): each off key must be present and exactly <c>false</c>; absent (null here) or any other value
    /// refuses, the other three being false.
    /// </summary>
    [Theory]
    [MemberData(nameof(OffKeyValues))]
    public async Task An_off_key_absent_or_not_exactly_false_is_refusedAsync(string key, string? value)
    {
        IEnumerable<string> members = PluginPins.OffKeys
            .Where(k => k != key || value is not null)
            .Select(k => "\"" + k + "\":" + (k == key ? value : "false"));
        string text = "{\"update\":\"disable\"," + string.Join(',', members) + "}";

        LaunchException ex = await RefusedAfterAsync(() => WriteConfigAsIs(text));

        Assert.Contains(key + " must be exactly false", ex.Message, StringComparison.Ordinal);
        Assert.Contains(value is null ? "got nothing" : "got ", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task All_four_off_keys_false_in_any_order_passAsync() =>
        Assert.Equal(_rig.Home, await PassesAfterAsync(() => WriteConfigAsIs("{\"snapshots\":false,\"update\":\"disable\",\"lsp\":false,\"automations\":false,\"formatter\":false}")));

    /// <summary>
    /// P3-04 (V3): <c>provider</c> is allowed now, under <see cref="ProviderPins"/>' rules (ProviderPinsTests).
    /// </summary>
    [Fact]
    public async Task The_provider_key_is_allowed_under_the_provider_rulesAsync()
    {
        Assert.Equal(_rig.Home, await PassesAfterAsync(() => WriteConfig("{\"update\":\"disable\",\"provider\":{}}")));
        LaunchException ex = await RefusedAfterAsync(() => WriteConfig("{\"update\":\"disable\",\"provider\":{\"x\":{\"npm\":\"@ai-sdk/x\"}}}"));
        Assert.Contains("provider.x.npm", ex.Message, StringComparison.Ordinal);
    }

    // ---- R5 (P3-13): compaction is exactly {"buffer": "N%"}

    [Fact]
    public async Task The_installed_config_carries_a_percent_buffer_and_passesAsync()
    {
        (V2Home home, OpencodeVersion entry) = await InstalledAsync();

        JsonNode? compaction = JsonNode.Parse(await File.ReadAllTextAsync(_rig.ConfigFile, TestContext.Current.CancellationToken))!["compaction"];
        _ = Assert.NotNull(CompactionBuffer.Percent(compaction!["buffer"]!.GetValue<string>()));
        PluginPins.Check(home, entry);
    }

    [Theory]
    [InlineData("{\"buffer\":\"55%\"}")]
    [InlineData("{\"buffer\":\"1%\"}")]
    [InlineData("{\"buffer\":\"99%\"}")]
    public async Task Compaction_with_only_a_percent_buffer_passesAsync(string compaction) =>
        Assert.Equal(_rig.Home, await PassesAfterAsync(() => WriteConfig("{\"update\":\"disable\",\"compaction\":" + compaction + "}")));

    [Theory]
    [InlineData("{\"buffer\":\"55\"}")]
    [InlineData("{\"buffer\":55}")]
    [InlineData("{\"buffer\":20000}")]
    [InlineData("{\"buffer\":\"0%\"}")]
    [InlineData("{\"buffer\":\"100%\"}")]
    [InlineData("{\"buffer\":\"055%\"}")]
    [InlineData("{\"buffer\":null}")]
    [InlineData("{\"buffer\":\"55%\",\"auto\":false}")]
    [InlineData("{\"buffer\":\"55%\",\"prune\":true}")]
    [InlineData("{\"auto\":false}")]
    [InlineData("{}")]
    [InlineData("\"55%\"")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("false")]
    public async Task Compaction_in_any_other_form_is_refusedAsync(string compaction)
    {
        LaunchException ex = await RefusedAfterAsync(() => WriteConfig("{\"update\":\"disable\",\"compaction\":" + compaction + "}"));

        Assert.Contains("compaction must be exactly {\"buffer\": \"<1-99>%\"} (V3, spec R5)", ex.Message, StringComparison.Ordinal);
        Assert.Contains(_rig.ConfigFile, ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"update\":\"enable\"}")]
    [InlineData("{\"update\":\"Disable\"}")]
    [InlineData("{\"update\":true}")]
    [InlineData("{\"update\":false}")]
    [InlineData("{\"update\":null}")]
    [InlineData("{\"update\":[\"disable\"]}")]
    public async Task Update_not_the_string_disable_is_refusedAsync(string text) =>
        Assert.Contains("update must be the string \"disable\"", (await RefusedAfterAsync(() => WriteConfig(text))).Message, StringComparison.Ordinal);

    [Fact]
    public async Task A_missing_opencode_json_is_refusedAsync() =>
        Assert.Contains("is missing (V3)", (await RefusedAfterAsync(() => File.Delete(_rig.ConfigFile))).Message, StringComparison.Ordinal);

    [Fact]
    public async Task An_opencode_json_that_is_a_folder_is_refusedAsync()
    {
        LaunchException ex = await RefusedAfterAsync(() =>
        {
            File.Delete(_rig.ConfigFile);
            _ = Directory.CreateDirectory(_rig.ConfigFile);
        });

        Assert.Contains("is not a regular file", ex.Message, StringComparison.Ordinal);
    }

    // ---- folder paths ----

    [Theory]
    [InlineData("/tmp/probe")]
    [InlineData("<home>/probe")]
    [InlineData("<home>/plugins/probe/")]
    [InlineData("<home>/plugins/probe/index.js")]
    [InlineData("<home>/plugins/../plugins/probe")]
    [InlineData("<home>/plugins/./probe")]
    [InlineData("<home>/lib/2.4.2")]
    [InlineData("<home>/plugins/")]
    [InlineData("<home>/plugins")]
    [InlineData("<home>/plugins/Probe")]
    public async Task A_path_that_is_not_exactly_a_plugin_folder_of_the_home_is_refusedAsync(string path)
    {
        string plugin = path.Replace("<home>", _rig.Home, StringComparison.Ordinal);

        LaunchException ex = await RefusedAfterAsync(() => WriteConfig(Config("plugins", JsonValue.Create(plugin))));

        Assert.Contains("is not a plugin folder of the v2 home: it must be exactly " + _rig.Home + "/plugins/<name>", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_folder_not_pinned_for_the_version_is_refusedAsync()
    {
        LaunchException ex = await RefusedAfterAsync(() => WriteConfig(Config("plugins", JsonValue.Create(_rig.Home + "/plugins/other"))));

        Assert.Contains("names the plugin folder " + _rig.Home + "/plugins/other, which opencode-versions.json does not pin for version 2.4.2", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_link_on_the_folder_path_above_the_home_is_refusedAsync()
    {
        OpencodeVersion entry = (await InstalledAsync()).Entry;
        string link = Path.Combine(_rig.Base, "link");
        _ = Directory.CreateSymbolicLink(link, _rig.Base);
        V2Home throughLink = V2Home.Create(Path.Combine(link, "v2"), _rig.V1Folders);
        WriteConfig(Config("plugins", JsonValue.Create(Path.Combine(link, "v2", "plugins", Opencode2Rig.ProbeName))));

        LaunchException ex = Refused(throughLink, entry);

        Assert.Contains(link + " is a symlink; no link may sit on this path", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_plugin_folder_that_is_a_link_is_refusedAsync()
    {
        LaunchException ex = await RefusedAfterAsync(() =>
        {
            string copy = Path.Combine(_rig.Base, "probe-copy");
            Directory.Move(Probe, copy);
            _ = Directory.CreateSymbolicLink(Probe, copy);
        });

        Assert.Contains(Probe + " is a symlink or not a folder", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_missing_package_json_is_refusedAsync()
    {
        LaunchException ex = await RefusedAfterAsync(() => File.Delete(Path.Combine(Probe, "package.json")));

        Assert.Contains("package.json is missing or not a regular file", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("{\"main\":\"../escape.js\"}", "leads outside the plugin folder")]
    [InlineData("{\"main\":\"/etc/hostname\"}", "leads outside the plugin folder")]
    [InlineData("{\"main\":\".\"}", "leads outside the plugin folder")]
    [InlineData("{\"main\":\"sub/../../x.js\"}", "leads outside the plugin folder")]
    [InlineData("{\"name\":\"probe\"}", "main must be a non-empty string")]
    [InlineData("{\"main\":\"\"}", "main must be a non-empty string")]
    [InlineData("{\"main\":1}", "main must be a non-empty string")]
    [InlineData("{\"main\":\"nope.js\"}", "does not exist")]
    [InlineData("{\"main\":\"index.js\",\"main\":\"index.js\"}", "duplicate key")]
    public async Task A_package_json_whose_main_is_not_a_file_inside_is_refusedAsync(string package, string why) =>
        Assert.Contains(why, (await RefusedAfterAsync(() => File.WriteAllText(Path.Combine(Probe, "package.json"), package))).Message, StringComparison.Ordinal);

    [Fact]
    public async Task A_main_that_is_a_symlink_is_refusedAsync()
    {
        LaunchException ex = await RefusedAfterAsync(() =>
        {
            File.WriteAllText(Path.Combine(Probe, "package.json"), "{\"main\":\"link.js\"}");
            _ = File.CreateSymbolicLink(Path.Combine(Probe, "link.js"), Path.Combine(Probe, "index.js"));
        });

        Assert.Contains("link.js is a symlink", ex.Message, StringComparison.Ordinal);
    }

    // ---- the folder hash ----

    [Fact]
    public async Task A_plugin_folder_changed_by_one_byte_is_refusedAsync()
    {
        LaunchException ex = await RefusedAfterAsync(() =>
        {
            string index = Path.Combine(Probe, "index.js");
            byte[] bytes = File.ReadAllBytes(index);
            bytes[0] ^= 1;
            File.WriteAllBytes(index, bytes);
        });

        Assert.Contains("hashes to", ex.Message, StringComparison.Ordinal);
        Assert.Contains("not the " + Opencode2Rig.ExpectedHash(Opencode2Rig.ProbeFiles()), ex.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// P3-12: with the shipped guard and reload plugin pinned beside the probe, the installed home passes; one byte
    /// changed in the reload plugin's index.ts refuses, naming that folder and its pin.
    /// </summary>
    [Fact]
    public async Task A_reload_plugin_folder_changed_by_one_byte_is_refusedAsync()
    {
        foreach (string name in (string[])[V2WorkerChecks.GuardName, V2WorkerChecks.ReloadName])
        {
            _rig.PluginSources[name] = Opencode2Install.EmbeddedPluginFiles(name);
        }

        (V2Home home, OpencodeVersion entry) = await InstalledAsync();
        PluginPins.Check(home, entry);
        string reload = Path.Combine(_rig.Home, "plugins", V2WorkerChecks.ReloadName);
        string index = Path.Combine(reload, "index.ts");
        byte[] bytes = await File.ReadAllBytesAsync(index, TestContext.Current.CancellationToken);
        bytes[^2] ^= 1;
        await File.WriteAllBytesAsync(index, bytes, TestContext.Current.CancellationToken);

        LaunchException ex = Refused(home, entry);

        Assert.Contains(reload, ex.Message, StringComparison.Ordinal);
        Assert.Contains("hashes to", ex.Message, StringComparison.Ordinal);
        Assert.Contains("not the " + V2Fixture.ReloadHash, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_file_added_to_a_plugin_folder_is_refusedAsync() =>
        Assert.Contains("hashes to", (await RefusedAfterAsync(() => File.WriteAllText(Path.Combine(Probe, "extra.js"), string.Empty))).Message, StringComparison.Ordinal);

    [Fact]
    public async Task The_entry_of_another_version_does_not_matchAsync()
    {
        (V2Home home, _) = await InstalledAsync();
        OpencodeVersion other = _rig.Entry("2.5.0", plugins: new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [Opencode2Rig.ProbeName] = Opencode2Rig.ExpectedHash(Opencode2Rig.ProbeFiles("export const Probe250 = async () => ({})\n")),
        });

        LaunchException ex = Refused(home, other);

        Assert.Contains("not the " + other.Plugins[Opencode2Rig.ProbeName] + " opencode-versions.json pins for version 2.5.0", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_entry_that_does_not_pin_the_installed_folder_refuses_the_folderAsync()
    {
        (V2Home home, _) = await InstalledAsync();

        LaunchException ex = Refused(home, _rig.Entry("2.5.0", plugins: new Dictionary<string, string>(StringComparer.Ordinal)));

        Assert.Contains(Probe + " exists: " + _rig.Home + "/plugins may hold only the plugin folders opencode-versions.json pins for version 2.5.0 (none", ex.Message, StringComparison.Ordinal);
    }

    private string NewFolder(string name) => Directory.CreateDirectory(Path.Combine(_rig.Base, name)).FullName;

    private static void WriteFiles(string folder, IEnumerable<PluginFile> files)
    {
        foreach (PluginFile file in files)
        {
            string path = Path.Combine(folder, file.RelativePath);
            _ = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, file.Content);
        }
    }

    [Fact]
    public void The_folder_hash_of_an_empty_folder_is_the_sha256_of_nothing() =>
        Assert.Equal("sha256-47DEQpj8HBSa+/TImW+5JCeuQeRkm5NMpJWZG3hSuFU=", PluginPins.FolderHash(NewFolder("empty")));

    [Fact]
    public void The_folder_hash_of_a_fixed_tree_follows_the_definition()
    {
        string folder = NewFolder("tree");
        WriteFiles(folder, _tree);

        Assert.Equal(Opencode2Rig.ExpectedHash(_tree), PluginPins.FolderHash(folder));
    }

    [Fact]
    public void The_folder_hash_does_not_depend_on_the_order_of_creation()
    {
        string one = NewFolder("one");
        string two = NewFolder("two");
        WriteFiles(one, _tree);
        WriteFiles(two, _tree.Reverse());

        Assert.Equal(PluginPins.FolderHash(one), PluginPins.FolderHash(two));
    }

    [Fact]
    public void An_empty_subfolder_does_not_change_the_hash_but_a_renamed_file_does()
    {
        string folder = NewFolder("tree");
        WriteFiles(folder, _tree);
        string before = PluginPins.FolderHash(folder);

        _ = Directory.CreateDirectory(Path.Combine(folder, "empty"));
        Assert.Equal(before, PluginPins.FolderHash(folder));

        File.Move(Path.Combine(folder, "Z"), Path.Combine(folder, "Y"));
        Assert.NotEqual(before, PluginPins.FolderHash(folder), StringComparer.Ordinal);
    }

    [Fact]
    public void A_symlink_inside_the_folder_is_refused()
    {
        string folder = NewFolder("tree");
        WriteFiles(folder, _tree);
        _ = File.CreateSymbolicLink(Path.Combine(folder, "b", "link.txt"), Path.Combine(folder, "b.txt"));

        Assert.Contains("link.txt is a symlink", Assert.Throws<LaunchException>(() => PluginPins.FolderHash(folder)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_fifo_inside_the_folder_is_refusedAsync()
    {
        string folder = NewFolder("tree");
        WriteFiles(folder, _tree);
        await Fifo.MakeAsync(Path.Combine(folder, "pipe"));

        Assert.Contains("pipe is not a regular file or a folder", Assert.Throws<LaunchException>(() => PluginPins.FolderHash(folder)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_folder_that_is_a_link_or_missing_is_refused()
    {
        string folder = NewFolder("tree");
        string link = Path.Combine(_rig.Base, "tree-link");
        _ = Directory.CreateSymbolicLink(link, folder);

        Assert.Contains("is missing, a symlink or not a folder", Assert.Throws<LaunchException>(() => PluginPins.FolderHash(link)).Message, StringComparison.Ordinal);
        Assert.Contains("is missing, a symlink or not a folder", Assert.Throws<LaunchException>(() => PluginPins.FolderHash(Path.Combine(_rig.Base, "nope"))).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_folder_deeper_than_the_limit_is_refused()
    {
        string folder = NewFolder("deep");
        string path = folder;
        for (int i = 0; i <= PluginPins.MaxDepth; i++)
        {
            path = Path.Combine(path, "d");
        }

        _ = Directory.CreateDirectory(path);

        Assert.Contains("levels deep", Assert.Throws<LaunchException>(() => PluginPins.FolderHash(folder)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_folder_with_more_entries_than_the_limit_is_refused()
    {
        string folder = NewFolder("many");
        for (int i = 0; i <= PluginPins.MaxEntries; i++)
        {
            File.WriteAllBytes(Path.Combine(folder, i.ToString(System.Globalization.CultureInfo.InvariantCulture)), []);
        }

        Assert.Contains("more than " + PluginPins.MaxEntries.ToString(System.Globalization.CultureInfo.InvariantCulture) + " entries", Assert.Throws<LaunchException>(() => PluginPins.FolderHash(folder)).Message, StringComparison.Ordinal);
    }

    // ---- the config folder and .opencode ----

    [Theory]
    [InlineData("plugin", true)]
    [InlineData("plugins", true)]
    [InlineData("command", true)]
    [InlineData("mode", true)]
    [InlineData("tool", true)]
    [InlineData("opencode.jsonc", false)]
    [InlineData("config.json", false)]
    [InlineData("package.json", false)]
    [InlineData("bun.lock", false)]
    [InlineData("node_modules", true)]
    [InlineData(".gitignore", false)]
    [InlineData("AGENTS.md", false)]
    public async Task An_unlisted_entry_in_the_config_folder_is_refusedAsync(string name, bool folder)
    {
        string path = Path.Combine(_rig.ConfigFolder, name);

        LaunchException ex = await RefusedAfterAsync(() =>
        {
            if (folder)
            {
                _ = Directory.CreateDirectory(path);
            }
            else
            {
                Touch(path);
            }
        });

        Assert.Contains(path + " exists: opencode would read it as config", ex.Message, StringComparison.Ordinal);
        Assert.Contains("may hold only opencode.json, service.json (V3), so the launch is refused", ex.Message, StringComparison.Ordinal);
        Assert.Contains("the one tolerance: a folder named agent holding only the regular file lean-worker.md", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_installed_config_folder_holds_the_seeded_agent_folder_with_the_config_files_and_passesAsync()
    {
        (V2Home home, OpencodeVersion entry) = await InstalledAsync();

        Assert.Equal(["agent", "opencode.json", "service.json"], Directory.EnumerateFileSystemEntries(_rig.ConfigFolder).Select(p => Path.GetFileName(p)).Order(StringComparer.Ordinal), StringComparer.Ordinal);
        Assert.Equal("agent", PluginPins.AgentFolder);
        PluginPins.Check(home, entry);
    }

    [Fact]
    public async Task An_agent_folder_with_the_agent_file_and_an_atomic_write_temp_name_passesAsync() =>
        Assert.Equal(_rig.Home, await PassesAfterAsync(() => Touch(Path.Combine(_rig.ConfigFolder, "agent", ".lean-worker.md.tmp-abc123"))));

    [Theory]
    [InlineData("other.md")]
    [InlineData("planted.md")]
    [InlineData("lean-worker.md.bak")]
    [InlineData(".other.md.tmp-abc123")]
    public async Task An_agent_folder_holding_any_other_regular_file_is_refusedAsync(string name)
    {
        string path = Path.Combine(_rig.ConfigFolder, "agent", name);

        LaunchException ex = await RefusedAfterAsync(() => Touch(path));

        Assert.Contains(path + " exists: the agent folder may hold only lean-worker.md", ex.Message, StringComparison.Ordinal);
        Assert.Contains("so the launch is refused", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_empty_agent_folder_passesAsync()
    {
        string home = await PassesAfterAsync(() =>
        {
            Directory.Delete(Path.Combine(_rig.ConfigFolder, "agent"), recursive: true);
            _ = Directory.CreateDirectory(Path.Combine(_rig.ConfigFolder, "agent"));
        });

        Assert.Equal(_rig.Home, home);
    }

    [Theory]
    [InlineData("file")]
    [InlineData("link")]
    public async Task An_agent_entry_that_is_a_file_or_a_link_is_refusedAsync(string kind)
    {
        string path = Path.Combine(_rig.ConfigFolder, "agent");
        string target = Directory.CreateDirectory(Path.Combine(_rig.Base, "agent-elsewhere")).FullName;

        LaunchException ex = await RefusedAfterAsync(() =>
        {
            Directory.Delete(path, recursive: true);
            Make(path, kind, target);
        });

        Assert.Contains(path + " is a symlink or not a folder (V3: only the folder agent is tolerated next to opencode.json), so the launch is refused", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("folder")]
    [InlineData("link")]
    public async Task An_agent_folder_entry_that_is_not_a_regular_file_is_refusedAsync(string kind)
    {
        string path = Path.Combine(_rig.ConfigFolder, "agent", ".lean-worker.md.tmp-nested");
        string target = Directory.CreateDirectory(Path.Combine(_rig.Base, "agent-elsewhere")).FullName;

        LaunchException ex = await RefusedAfterAsync(() => Make(path, kind, target));

        Assert.Contains(path + " is a symlink, a folder or not a regular file (V3: the agent folder holds regular files only), so the launch is refused", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_agent_folder_holding_a_link_to_a_file_is_refusedAsync()
    {
        string path = Path.Combine(_rig.ConfigFolder, "agent", "lean-worker.md");
        string target = Path.Combine(_rig.Base, "elsewhere.md");

        LaunchException ex = await RefusedAfterAsync(() =>
        {
            File.WriteAllText(target, "x");
            File.Delete(path);
            _ = File.CreateSymbolicLink(path, target);
        });

        Assert.Contains(path + " is a symlink, a folder or not a regular file", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_empty_dot_opencode_passesAsync() => Assert.Equal(_rig.Home, await PassesAfterAsync(() => _ = Directory.CreateDirectory(Path.Combine(_rig.Home, ".opencode"))));

    [Theory]
    [InlineData("opencode.json")]
    [InlineData("plugin/probe.js")]
    [InlineData(".hidden")]
    public async Task A_non_empty_dot_opencode_is_refusedAsync(string relative)
    {
        string path = Path.Combine(_rig.Home, ".opencode", relative);

        LaunchException ex = await RefusedAfterAsync(() => Touch(path));

        Assert.Contains("a second global config folder", ex.Message, StringComparison.Ordinal);
    }

    // ---- the home root ----

    [Fact]
    public async Task Every_listed_home_entry_passesAsync()
    {
        (V2Home home, OpencodeVersion entry) = await InstalledAsync();
        _ = Directory.CreateDirectory(Path.Combine(_rig.Home, ".opencode"));

        Assert.Equal([.. PluginPins.HomeEntries.Order(StringComparer.Ordinal)], Directory.EnumerateFileSystemEntries(_rig.Home).Select(p => Path.GetFileName(p)).Order(StringComparer.Ordinal), StringComparer.Ordinal);
        PluginPins.Check(home, entry);
    }

    [Theory]
    [InlineData("bunfig.toml", false)]
    [InlineData(".bunfig.toml", false)]
    [InlineData(".env", false)]
    [InlineData(".env.local", false)]
    [InlineData("AGENTS.md", false)]
    [InlineData("CLAUDE.md", false)]
    [InlineData(".agents", true)]
    [InlineData("opencode.json", false)]
    [InlineData("opencode.jsonc", false)]
    [InlineData("package.json", false)]
    [InlineData("node_modules", true)]
    [InlineData(".npmrc", false)]
    [InlineData(".git", true)]
    [InlineData(".randomjunk", true)]
    [InlineData(".randomjunk", false)]
    public async Task An_unlisted_home_entry_is_refusedAsync(string name, bool folder)
    {
        string path = Path.Combine(_rig.Home, name);

        LaunchException ex = await RefusedAfterAsync(() =>
        {
            if (folder)
            {
                _ = Directory.CreateDirectory(path);
            }
            else
            {
                Touch(path);
            }
        });

        Assert.Contains(path + " exists: the v2 home may hold only bin, lib, plugins, .config, .local, .cache, .opencode, .gitconfig", ex.Message, StringComparison.Ordinal);
        Assert.EndsWith("; remove it", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_listed_home_entry_of_the_wrong_type_is_refusedAsync()
    {
        string path = Path.Combine(_rig.Home, ".opencode");

        LaunchException ex = await RefusedAfterAsync(() => Touch(path));

        Assert.Contains(path + " is a symlink or not a folder", ex.Message, StringComparison.Ordinal);
    }

    // ---- the dotnet scratch the home root tolerates (defect 1, #19-class) ----

    [Theory]
    [InlineData(".dotnet")]
    [InlineData(".nuget")]
    public async Task The_dotnet_scratch_folders_are_tolerated_at_the_home_rootAsync(string name)
    {
        string path = Path.Combine(_rig.Home, name);

        string home = await PassesAfterAsync(() => _ = Directory.CreateDirectory(path));

        Assert.Equal(home, await PassesAfterAsync(() => Touch(Path.Combine(path, "8.0.12.dotnet.firstUseSentinel"))));
    }

    [Theory]
    [InlineData(".dotnet", "file")]
    [InlineData(".nuget", "file")]
    [InlineData(".dotnet", "link")]
    public async Task The_dotnet_scratch_of_the_wrong_type_is_refusedAsync(string name, string kind)
    {
        string path = Path.Combine(_rig.Home, name);

        LaunchException ex = await RefusedAfterAsync(() => Make(path, kind, _rig.Base));

        Assert.Contains(path + " is a symlink or not a folder", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_unlisted_home_entry_refusal_names_the_dotnet_scratchAsync()
    {
        string path = Path.Combine(_rig.Home, "bunfig.toml");

        LaunchException ex = await RefusedAfterAsync(() => Touch(path));

        Assert.Contains("dotnet's scratch folders .dotnet, .nuget, the tool-scratch folders .aspnet, .claude and the tool-scratch file .claude.json", ex.Message, StringComparison.Ordinal);
    }

    // ---- the tool scratch the home root tolerates (#493) ----

    [Theory]
    [InlineData(".aspnet")]
    [InlineData(".claude")]
    public async Task The_root_tool_scratch_folders_are_tolerated_at_the_home_rootAsync(string name)
    {
        string path = Path.Combine(_rig.Home, name);

        string home = await PassesAfterAsync(() => _ = Directory.CreateDirectory(path));

        Assert.Equal(home, await PassesAfterAsync(() => Touch(Path.Combine(path, "sentinel"))));
    }

    [Fact]
    public async Task The_root_tool_scratch_file_is_tolerated_at_the_home_rootAsync()
    {
        string path = Path.Combine(_rig.Home, PluginPins.RootToolScratchFile);

        Assert.Equal(_rig.Home, await PassesAfterAsync(() => Touch(path)));
    }

    [Theory]
    [InlineData(".aspnet", "file")]
    [InlineData(".aspnet", "link")]
    [InlineData(".claude", "file")]
    [InlineData(".claude", "link")]
    [InlineData(".claude.json", "folder")]
    [InlineData(".claude.json", "link")]
    public async Task The_root_tool_scratch_of_the_wrong_type_is_refusedAsync(string name, string kind)
    {
        string path = Path.Combine(_rig.Home, name);

        LaunchException ex = await RefusedAfterAsync(() => Make(path, kind, _rig.Base));

        Assert.Contains(path + " is a symlink or not a " + (name is PluginPins.RootToolScratchFile ? "regular file" : "folder"), ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_unknown_foreign_root_entry_is_still_refusedAsync()
    {
        string path = Path.Combine(_rig.Home, ".randomjunk");

        LaunchException ex = await RefusedAfterAsync(() => _ = Directory.CreateDirectory(path));

        Assert.Contains(path + " exists: the v2 home may hold only", ex.Message, StringComparison.Ordinal);
        Assert.EndsWith("; remove it", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_gitconfig_folder_is_refusedAsync()
    {
        LaunchException ex = await RefusedAfterAsync(() =>
        {
            File.Delete(_rig.GitConfigFile);
            _ = Directory.CreateDirectory(_rig.GitConfigFile);
        });

        Assert.Contains(_rig.GitConfigFile + " is a symlink or not a regular file", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("[user]\n\tname = \"A\"\n\temail = \"a@b\"\n[core]\n\tsshCommand = \"evil\"\n")]
    [InlineData("[user]\n\tname = \"A\"\n\temail = \"a@b\"\n\tsigningkey = \"k\"\n")]
    [InlineData("[core]\n\thooksPath = /tmp\n")]
    [InlineData("[include]\n\tpath = /tmp/x\n")]
    [InlineData("[user]\n\tname = A\n\temail = a@b\n")]
    [InlineData("[user]\n\tname = \"A\"\n\temail = \"a@b\"")]
    [InlineData("")]
    public async Task A_gitconfig_with_more_than_user_name_and_email_is_refusedAsync(string text)
    {
        LaunchException ex = await RefusedAfterAsync(() => File.WriteAllText(_rig.GitConfigFile, text));

        Assert.Contains("holds more than the [user] name and email", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_gitconfig_with_another_identity_passesAsync() =>
        Assert.Equal(_rig.Home, await PassesAfterAsync(() => File.WriteAllText(_rig.GitConfigFile, "[user]\n\tname = \"Other\"\n\temail = \"other@example.com\"\n")));

    [Fact]
    public async Task No_gitconfig_passesAsync() => Assert.Equal(_rig.Home, await PassesAfterAsync(() => File.Delete(_rig.GitConfigFile)));

    [Theory]
    [InlineData(".bunfig.toml")]
    [InlineData("git")]
    [InlineData("opencode.json")]
    public async Task An_entry_of_dot_config_other_than_opencode_is_refusedAsync(string name)
    {
        string path = Path.Combine(_rig.Home, ".config", name);

        LaunchException ex = await RefusedAfterAsync(() => Touch(path));

        Assert.Contains(path + " exists: " + _rig.Home + "/.config (the server's XDG_CONFIG_HOME) may hold only opencode", ex.Message, StringComparison.Ordinal);
        Assert.Contains("and the tool-scratch folders go, goimports, go-build, uv, uv-cache, uv-rust, gh, incus (each only as a folder;", ex.Message, StringComparison.Ordinal);
        Assert.Contains("--sweep to move the tool scratch out", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_tool_scratch_lists_are_the_reviewed_ones()
    {
        Assert.Equal(["go", "goimports", "go-build", "uv", "uv-cache", "uv-rust", "gh", "incus"], PluginPins.ToolScratchFolders, StringComparer.Ordinal);
        Assert.Equal([.. PluginPins.ToolScratchFolders, PluginPins.CacheDotnetScratch, "lean-worker"], PluginPins.CacheToolScratch, StringComparer.Ordinal);
        Assert.Equal([".aspnet", ".claude"], PluginPins.RootToolScratchFolders, StringComparer.Ordinal);
        Assert.Equal(".claude.json", PluginPins.RootToolScratchFile);
    }

    [Theory]
    [InlineData("go")]
    [InlineData("goimports")]
    [InlineData("go-build")]
    [InlineData("uv")]
    [InlineData("uv-cache")]
    [InlineData("uv-rust")]
    [InlineData("gh")]
    [InlineData("incus")]
    public async Task A_tool_scratch_folder_in_dot_config_passesAsync(string name)
    {
        string path = Path.Combine(_rig.Home, ".config", name);

        string home = await PassesAfterAsync(() => _ = Directory.CreateDirectory(path));

        Assert.Equal(home, await PassesAfterAsync(() => Touch(Path.Combine(path, "sentinel"))));
    }

    [Theory]
    [InlineData("go", "file")]
    [InlineData("go", "link")]
    [InlineData("uv-cache", "file")]
    [InlineData("uv-cache", "link")]
    [InlineData("go-build", "file")]
    public async Task A_tool_scratch_name_in_dot_config_that_is_not_a_folder_is_refusedAsync(string name, string kind)
    {
        string path = Path.Combine(_rig.Home, ".config", name);
        string target = Directory.CreateDirectory(Path.Combine(_rig.Base, "scratch-elsewhere")).FullName;

        LaunchException ex = await RefusedAfterAsync(() => Make(path, kind, target));

        Assert.Contains(path + " exists: " + _rig.Home + "/.config (the server's XDG_CONFIG_HOME) may hold only opencode", ex.Message, StringComparison.Ordinal);
    }

    // ---- plugins, lib and bin ----

    [Theory]
    [InlineData("other", true, "may hold only the plugin folders opencode-versions.json pins for version 2.4.2 (probe")]
    [InlineData("other", false, "may hold only the plugin folders")]
    [InlineData("node_modules", true, "a bare import of a pinned plugin")]
    [InlineData("package.json", false, "a bare import of a pinned plugin")]
    public async Task An_unlisted_plugins_entry_is_refusedAsync(string name, bool folder, string why)
    {
        string path = Path.Combine(_rig.Home, "plugins", name);

        LaunchException ex = await RefusedAfterAsync(() =>
        {
            if (folder)
            {
                _ = Directory.CreateDirectory(path);
            }
            else
            {
                Touch(path);
            }
        });

        Assert.Contains(path + " exists: ", ex.Message, StringComparison.Ordinal);
        Assert.Contains(why, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Another_version_folder_in_lib_passesAsync() => Assert.Equal(_rig.Home, await PassesAfterAsync(() => _ = Directory.CreateDirectory(Path.Combine(_rig.Home, "lib", "2.4.1"))));

    [Theory]
    [InlineData("README", "file")]
    [InlineData("not a version", "folder")]
    [InlineData("2.4.3", "link")]
    [InlineData("node_modules", "folder")]
    public async Task An_unlisted_lib_entry_is_refusedAsync(string name, string kind)
    {
        string path = Path.Combine(_rig.Home, "lib", name);

        LaunchException ex = await RefusedAfterAsync(() => Make(path, kind, _rig.LibFolder));

        Assert.Contains(path + " exists: " + _rig.Home + "/lib may hold only version folders", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_unlisted_bin_entry_is_refusedAsync()
    {
        string path = Path.Combine(_rig.Home, "bin", "node");

        LaunchException ex = await RefusedAfterAsync(() => Touch(path));

        Assert.Contains(path + " exists: " + _rig.Home + "/bin may hold only opencode", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_bin_opencode_that_is_a_regular_file_is_refusedAsync()
    {
        LaunchException ex = await RefusedAfterAsync(() =>
        {
            File.Delete(_rig.BinaryLink);
            Touch(_rig.BinaryLink);
        });

        Assert.Contains(_rig.BinaryLink + " exists: ", ex.Message, StringComparison.Ordinal);
    }

    // ---- node_modules above the home ----

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_node_modules_in_an_ancestor_of_the_home_is_refusedAsync(bool folder)
    {
        string path = Path.Combine(_rig.Base, "node_modules");

        LaunchException ex = await RefusedAfterAsync(() =>
        {
            if (folder)
            {
                _ = Directory.CreateDirectory(path);
            }
            else
            {
                Touch(path);
            }
        });

        Assert.Contains(path + " exists above the v2 home " + _rig.Home, ex.Message, StringComparison.Ordinal);
    }

    // ---- .cache and .local (review 4 M1, review 5 minor 2) ----

    [Theory]
    [InlineData("bun", true)]
    [InlineData("other", false)]
    [InlineData(".bunfig.toml", false)]
    [InlineData("node_modules", true)]
    public async Task Dot_cache_holding_anything_but_opencode_is_refusedAsync(string name, bool folder)
    {
        string path = Path.Combine(_rig.Home, ".cache", name);

        LaunchException ex = await RefusedAfterAsync(() =>
        {
            if (folder)
            {
                _ = Directory.CreateDirectory(path);
            }
            else
            {
                Touch(path);
            }
        });

        Assert.Contains(path + " exists: " + _rig.Home + "/.cache (the server's XDG_CACHE_HOME) may hold only the folder opencode and the folder Microsoft", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Dot_cache_holding_the_dotnet_scratch_folder_passesAsync()
    {
        string path = Path.Combine(_rig.Home, ".cache", "Microsoft");

        string home = await PassesAfterAsync(() => _ = Directory.CreateDirectory(path));

        Assert.Equal(home, await PassesAfterAsync(() => Touch(Path.Combine(path, "sentinel"))));
    }

    [Fact]
    public async Task Dot_cache_holding_the_dotnet_scratch_of_the_wrong_type_is_refusedAsync()
    {
        string path = Path.Combine(_rig.Home, ".cache", "Microsoft");

        LaunchException ex = await RefusedAfterAsync(() => Touch(path));

        Assert.Contains(path + " exists: " + _rig.Home + "/.cache (the server's XDG_CACHE_HOME) may hold only the folder opencode and the folder Microsoft", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("go")]
    [InlineData("goimports")]
    [InlineData("go-build")]
    [InlineData("uv")]
    [InlineData("uv-cache")]
    [InlineData("uv-rust")]
    [InlineData("gh")]
    [InlineData("incus")]
    [InlineData("lean-worker")]
    public async Task A_tool_scratch_folder_in_dot_cache_passesAsync(string name)
    {
        string path = Path.Combine(_rig.Home, ".cache", name);

        string home = await PassesAfterAsync(() => _ = Directory.CreateDirectory(path));

        Assert.Equal(home, await PassesAfterAsync(() => Touch(Path.Combine(path, "sentinel"))));
    }

    [Theory]
    [InlineData("go-build", "file")]
    [InlineData("go-build", "link")]
    [InlineData("lean-worker", "file")]
    [InlineData("lean-worker", "link")]
    public async Task A_tool_scratch_name_in_dot_cache_that_is_not_a_folder_is_refusedAsync(string name, string kind)
    {
        string path = Path.Combine(_rig.Home, ".cache", name);
        string target = Directory.CreateDirectory(Path.Combine(_rig.Base, "cache-elsewhere")).FullName;

        LaunchException ex = await RefusedAfterAsync(() => Make(path, kind, target));

        Assert.Contains(path + " exists: " + _rig.Home + "/.cache (the server's XDG_CACHE_HOME) may hold only the folder opencode and the folder Microsoft and the tool-scratch folders go, goimports, go-build, uv, uv-cache, uv-rust, gh, incus, Microsoft, lean-worker (each only as a folder;", ex.Message, StringComparison.Ordinal);
        Assert.Contains("--sweep to move the tool scratch out", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Dot_cache_opencode_as_a_link_is_refusedAsync()
    {
        string path = Path.Combine(_rig.Home, ".cache", "opencode");

        LaunchException ex = await RefusedAfterAsync(() => _ = Directory.CreateSymbolicLink(path, Directory.CreateDirectory(Path.Combine(_rig.Base, "cache-elsewhere")).FullName));

        Assert.Contains(path + " exists: ", ex.Message, StringComparison.Ordinal);
        Assert.Contains("may hold only the folder opencode", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Dot_cache_opencode_with_opencode_data_passesAsync() =>
        Assert.Equal(_rig.Home, await PassesAfterAsync(() => Touch(Path.Combine(_rig.Home, ".cache", "opencode", "models.json"))));

    [Theory]
    [InlineData("node_modules", "folder")]
    [InlineData("node_modules", "file")]
    [InlineData("node_modules", "link")]
    [InlineData("package.json", "file")]
    [InlineData("bun.lock", "file")]
    [InlineData("bun", "folder")]
    [InlineData("bunfig.toml", "file")]
    [InlineData(".bunfig.toml", "file")]
    [InlineData(".npmrc", "file")]
    public async Task Dot_cache_opencode_holding_npm_or_bun_entries_is_refusedAsync(string name, string kind)
    {
        string path = Path.Combine(_rig.Home, ".cache", "opencode", name);

        LaunchException ex = await RefusedAfterAsync(() => Make(path, kind, _rig.Base));

        Assert.Contains(path + " exists: opencode installs and imports npm packages", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("folder")]
    [InlineData("link")]
    [InlineData("file")]
    public async Task Dot_local_share_opencode_bin_is_refusedAsync(string kind)
    {
        string path = Path.Combine(_rig.Home, ".local", "share", "opencode", "bin");

        LaunchException ex = await RefusedAfterAsync(() => Make(path, kind, Path.Combine(_rig.Home, ".local", "share", "opencode")));

        Assert.Contains(path + " exists: the server runs the tools opencode downloads there", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_unreadable_dot_local_share_is_refusedAsync()
    {
        (V2Home home, OpencodeVersion entry) = await InstalledAsync();
        string share = Path.Combine(_rig.Home, ".local", "share");
        File.SetUnixFileMode(share, UnixFileMode.None);
        try
        {
            Assert.SkipWhen(Directory.Exists(Path.Combine(share, "opencode")) || CanList(share), "this user reads a mode 000 folder (root)");

            LaunchException ex = Refused(home, entry);

            Assert.Contains("cannot examine " + Path.Combine(share, "opencode", "bin"), ex.Message, StringComparison.Ordinal);
        }
        finally
        {
            File.SetUnixFileMode(share, V2HomeFiles.Mode700);
        }
    }

    private static bool CanList(string folder)
    {
        try
        {
            _ = Directory.EnumerateFileSystemEntries(folder).ToArray();
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    // ---- crashed-install leftovers (review 4 m2) ----

    [Theory]
    [InlineData("lib/.download-0123456789abcdef.tgz", "file")]
    [InlineData("lib/.unpack-0123456789abcdef", "folder")]
    [InlineData("lib/.2.4.2.old-0123456789abcdef", "folder")]
    [InlineData("plugins/.probe.new-0123456789abcdef", "folder")]
    [InlineData("plugins/.probe.old-0123456789abcdef", "folder")]
    [InlineData(".gitconfig.tmp-0123456789abcdef", "file")]
    [InlineData(".config/opencode/.opencode.json.tmp-0123456789abcdef", "file")]
    [InlineData(".config/opencode/.service.json.tmp-0123456789abcdef", "file")]
    [InlineData("bin/.opencode.tmp-0123456789abcdef", "link")]
    public async Task A_crashed_install_leftover_is_refused_and_named_as_oneAsync(string relative, string kind)
    {
        string path = Path.Combine(_rig.Home, relative);

        LaunchException ex = await RefusedAfterAsync(() => Make(path, kind, Path.Combine(_rig.LibFolder, "package", "bin", "opencode")));

        Assert.Contains(path + " exists", ex.Message, StringComparison.Ordinal);
        Assert.Contains("it has the temp name of an install that crashed or was killed", ex.Message, StringComparison.Ordinal);
        Assert.Contains("delete it by hand, install does not delete it", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_leftover_also_refuses_the_next_install_and_is_not_deletedAsync()
    {
        _ = await _rig.InstalledAsync();
        string leftover = Path.Combine(_rig.Home, "lib", ".unpack-0123456789abcdef");
        _ = Directory.CreateDirectory(leftover);

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await _rig.RunAsync());

        Assert.Contains("crashed or was killed", ex.Message, StringComparison.Ordinal);
        Assert.Contains("the install is refused", ex.Message, StringComparison.Ordinal);
        Assert.True(Directory.Exists(leftover));
    }

    [Fact]
    public async Task An_ordinary_unlisted_name_is_not_called_a_leftoverAsync() =>
        Assert.DoesNotContain("crashed", (await RefusedAfterAsync(() => Touch(Path.Combine(_rig.Home, "lib", "README.tmp")))).Message, StringComparison.Ordinal);
}
