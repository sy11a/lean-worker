using System.Runtime.Versioning;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// <c>LeanWorker opencode2 install &lt;version&gt;</c> (spec 0.5, S1, V3, section 13; operator ruling G2), run in-process
/// through its seams (<see cref="Opencode2Rig"/>): the tarball from memory, the accepted list with the tarball's real
/// sha512, the git identity and the plugin sources from the test. A bad integrity or a version not accepted writes
/// nothing; a good install gives lib/&lt;v&gt;, the bin/opencode link, opencode.json, service.json, the password file
/// and .gitconfig; a reinstall keeps the password and swaps lib/&lt;v&gt; freshly; links at written targets, a bad git
/// identity, unlisted config entries and plugin hash mismatches refuse; nothing is written outside the home but the
/// password file, and the password is never printed.
/// </summary>
[UnsupportedOSPlatform("windows")]
public sealed class Opencode2InstallTests : IDisposable
{
    private readonly Opencode2Rig _rig = new();

    public void Dispose() => _rig.Dispose();

    private async Task<LaunchException> RefusedAsync(string version = Opencode2Rig.Version, OpencodeVersions? versions = null)
    {
        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await _rig.RunAsync(version, versions));
        Assert.IsNotType<LaunchRefusedException>(ex);
        return ex;
    }

    /// <summary>
    /// No file anywhere in the home and no password file: the refusal came before the first file was written.
    /// </summary>
    private void AssertNoFileWritten()
    {
        Assert.Empty(Opencode2Rig.Files(_rig.Home));
        Assert.False(Path.Exists(_rig.PasswordFile));
        Assert.Empty(_rig.Downloads);
    }

    private static UnixFileMode Mode(string path) => File.GetUnixFileMode(path);

    private static string PasswordOf(string serviceFile) => JsonNode.Parse(File.ReadAllText(serviceFile))!["password"]!.GetValue<string>();

    // ---- a good install ----

    [Fact]
    public async Task A_good_install_unpacks_the_package_and_links_its_binaryAsync()
    {
        _ = _rig.WithProbePlugin();

        Opencode2InstallResult result = await _rig.RunAsync();

        // The package, unpacked from the fetched tarball, its binary executable.
        Assert.Equal([Opencode2Install.PackageUrl(Opencode2Rig.Version)], _rig.Downloads);
        Assert.Equal("https://registry.npmjs.org/@opencode/cli-linux-x64/-/cli-linux-x64-2.4.2.tgz", _rig.Downloads[0].ToString());
        string binary = Path.Combine(_rig.LibFolder, "package", "bin", "opencode");
        Assert.Equal("#!/bin/sh\necho 2.4.2\n", await File.ReadAllTextAsync(binary, TestContext.Current.CancellationToken));
        Assert.True(Mode(binary).HasFlag(UnixFileMode.UserExecute));

        // bin/opencode: a symlink to that binary.
        Assert.Equal(EntryType.Symlink, PluginPins.Entry(_rig.BinaryLink)!.Value.Type);
        Assert.Equal(binary, new FileInfo(_rig.BinaryLink).LinkTarget);

        // The result names what was done.
        Assert.Equal(Opencode2Rig.Version, result.Version);
        Assert.Equal(_rig.LibFolder, result.Lib);
        Assert.Equal(binary, result.BinaryTarget);
        Assert.False(result.PasswordKept);
        Assert.Equal([(Opencode2Rig.ProbeName, _rig.ProbeFolder, Opencode2Rig.ExpectedHash(Opencode2Rig.ProbeFiles()))], result.Plugins);

        // The installed home passes opencode2 check's own logic.
        Assert.Equal(Opencode2Rig.Version, Opencode2Runtime.CheckInstalled(V2Home.Create(_rig.Home, _rig.V1Folders), OpencodeVersions.ForTestEntries([_rig.Entry()])));
    }

    [Fact]
    public async Task A_good_install_writes_the_settings_and_the_git_identityAsync()
    {
        _ = _rig.WithProbePlugin();

        _ = await _rig.RunAsync();

        // opencode.json: update disabled, formatter, lsp, snapshots and automations exactly false (P3-05: M5, F2;
        // automations the fourth off key, #466), the plugin folders listed, mode 600.
        JsonObject config = JsonNode.Parse(await File.ReadAllTextAsync(_rig.ConfigFile, TestContext.Current.CancellationToken))!.AsObject();
        // P3-13 (R5): compaction.buffer last, from the host's context lines. The off keys sit in PluginPins.OffKeys'
        // order, the new one appended (#466), so the written shape reads: the switches, then the lists.
        Assert.Equal(["update", "formatter", "lsp", "snapshots", "automations", "plugins", "compaction"], config.Select(kv => kv.Key), StringComparer.Ordinal);
        Assert.Matches("^\\{\"buffer\":\"[1-9][0-9]?%\"\\}$", config["compaction"]!.ToJsonString());
        Assert.Equal("disable", config["update"]!.GetValue<string>());
        Assert.All(PluginPins.OffKeys, k => Assert.Equal(System.Text.Json.JsonValueKind.False, config[k]!.GetValueKind()));
        Assert.Equal([_rig.ProbeFolder], config["plugins"]!.AsArray().Select(n => n!.GetValue<string>()), StringComparer.Ordinal);
        Assert.Equal(V2HomeFiles.Mode600, Mode(_rig.ConfigFile));

        // service.json and the password file: mode 600, the same password, the port from runtime.json's url.
        JsonObject service = JsonNode.Parse(await File.ReadAllTextAsync(_rig.ServiceFile, TestContext.Current.CancellationToken))!.AsObject();
        Assert.Equal(["port", "password"], service.Select(kv => kv.Key), StringComparer.Ordinal);
        Assert.Equal(Opencode2Rig.Port, service["port"]!.GetValue<int>());
        string password = service["password"]!.GetValue<string>();
        Assert.Equal(43, password.Length);
        Assert.True(password.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'), password.Length.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(password + "\n", await File.ReadAllTextAsync(_rig.PasswordFile, TestContext.Current.CancellationToken));
        Assert.Equal(V2HomeFiles.Mode600, Mode(_rig.ServiceFile));
        Assert.Equal(V2HomeFiles.Mode600, Mode(_rig.PasswordFile));
        Assert.Equal(V2HomeFiles.Mode700, Mode(Path.GetDirectoryName(_rig.PasswordFile)!));

        // .gitconfig: only user.name and user.email.
        Assert.Equal("[user]\n\tname = \"" + Opencode2Rig.GitName + "\"\n\temail = \"" + Opencode2Rig.GitEmail + "\"\n",
            await File.ReadAllTextAsync(_rig.GitConfigFile, TestContext.Current.CancellationToken));
        Assert.Equal(V2HomeFiles.Mode600, Mode(_rig.GitConfigFile));
    }

    [Fact]
    public async Task A_good_install_leaves_no_temp_entry_behindAsync()
    {
        _ = _rig.WithProbePlugin();

        _ = await _rig.RunAsync();

        Assert.DoesNotContain(Opencode2Rig.Tree(_rig.Home), p => Path.GetFileName(p).StartsWith('.') && Path.GetFileName(p) is not (".config" or ".local" or ".cache" or ".gitconfig"));
        Assert.Equal([Opencode2Rig.Version], Names(Path.Combine(_rig.Home, "lib")), StringComparer.Ordinal);
        Assert.Equal(["opencode"], Names(Path.Combine(_rig.Home, "bin")), StringComparer.Ordinal);
        Assert.Equal(["agent", "opencode.json", "service.json"], Names(_rig.ConfigFolder), StringComparer.Ordinal);
    }

    // ---- the seeded agent file (#484): the server reads <home>/.config/opencode/agent/lean-worker.md ----

    [Fact]
    public async Task A_good_install_seeds_the_agent_file_with_no_model_line_and_mode_600Async()
    {
        _ = await _rig.RunAsync();

        string path = Path.Combine(_rig.ConfigFolder, "agent", "lean-worker.md");
        Assert.Equal(["lean-worker.md"], Names(Path.GetDirectoryName(path)!), StringComparer.Ordinal);
        string text = await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken);
        Assert.StartsWith("---\n", text, StringComparison.Ordinal);
        Assert.Contains("\nmode: primary\n", text, StringComparison.Ordinal);
        Assert.DoesNotContain("model:", text, StringComparison.Ordinal);
        Assert.Equal(V2HomeFiles.Mode600, Mode(path));
        Assert.Equal(V2HomeFiles.Mode700, Mode(Path.GetDirectoryName(path)!));
    }

    [Fact]
    public async Task A_second_install_keeps_one_agent_file_and_replaces_a_staged_modelAsync()
    {
        _ = await _rig.RunAsync();
        string path = Path.Combine(_rig.ConfigFolder, "agent", "lean-worker.md");
        await File.WriteAllTextAsync(path, "---\nmode: primary\nmodel: p/m\n---\n", TestContext.Current.CancellationToken);

        _ = await _rig.RunAsync();

        Assert.Equal(["lean-worker.md"], Names(Path.GetDirectoryName(path)!), StringComparer.Ordinal);
        Assert.DoesNotContain("model:", await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_existing_empty_agent_folder_is_tolerated_and_seededAsync()
    {
        _ = Directory.CreateDirectory(Path.Combine(_rig.ConfigFolder, "agent"));

        _ = await _rig.RunAsync();

        Assert.True(File.Exists(Path.Combine(_rig.ConfigFolder, "agent", "lean-worker.md")));
    }

    [Fact]
    public async Task A_file_named_agent_in_the_config_folder_refuses_before_the_first_writeAsync()
    {
        string path = Path.Combine(_rig.ConfigFolder, "agent");
        _ = Directory.CreateDirectory(_rig.ConfigFolder);
        await File.WriteAllTextAsync(path, "x", TestContext.Current.CancellationToken);

        LaunchException ex = await RefusedAsync();

        Assert.Contains(path + " is a symlink or not a folder", ex.Message, StringComparison.Ordinal);
        Assert.Contains("the install is refused", ex.Message, StringComparison.Ordinal);
        Assert.False(Path.Exists(Path.Combine(_rig.Home, "lib")));
        Assert.Empty(_rig.Downloads);
    }

    [Fact]
    public async Task A_symlink_named_agent_in_the_config_folder_refuses_and_is_not_written_throughAsync()
    {
        string target = Directory.CreateDirectory(Path.Combine(_rig.Base, "agent-elsewhere")).FullName;
        string link = Path.Combine(_rig.ConfigFolder, "agent");
        _ = Directory.CreateDirectory(_rig.ConfigFolder);
        _ = Directory.CreateSymbolicLink(link, target);

        LaunchException ex = await RefusedAsync();

        // The install's own symlink walk of the home refuses first (before the config-folder allow-list).
        Assert.Contains("the v2 home has a symlink at ", ex.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFileSystemEntries(target));
        Assert.Empty(_rig.Downloads);
    }

    /// <summary>
    /// The names in <paramref name="folder"/>, in ordinal order.
    /// </summary>
    private static string[] Names(string folder) =>
        [.. Directory.EnumerateFileSystemEntries(folder).Select(p => Path.GetFileName(p)).Order(StringComparer.Ordinal)];

    [Fact]
    public async Task An_install_with_no_plugin_lists_an_empty_plugins_arrayAsync()
    {
        Opencode2InstallResult result = await _rig.RunAsync();

        Assert.Empty(result.Plugins);
        Assert.Empty(JsonNode.Parse(await File.ReadAllTextAsync(_rig.ConfigFile, TestContext.Current.CancellationToken))!["plugins"]!.AsArray());
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(_rig.Home, "plugins")));
    }

    [Fact]
    public async Task Nothing_is_written_outside_the_home_except_the_password_fileAsync()
    {
        _ = _rig.WithProbePlugin();
        SortedSet<string> before = Opencode2Rig.Tree(_rig.Base);

        _ = await _rig.RunAsync();

        SortedSet<string> added = Opencode2Rig.Tree(_rig.Base);
        added.ExceptWith(before);
        _ = added.RemoveWhere(p => p is "v2" || p.StartsWith("v2/", StringComparison.Ordinal));
        Assert.Equal(["state", "state/opencode2", "state/opencode2/server.password"], added, StringComparer.Ordinal);
    }

    // ---- a second install ----

    [Fact]
    public async Task A_second_install_keeps_the_password_and_swaps_the_package_in_freshlyAsync()
    {
        _ = await _rig.RunAsync();
        string password = PasswordOf(_rig.ServiceFile);
        string stray = Path.Combine(_rig.LibFolder, "package", "stray.txt");
        await File.WriteAllTextAsync(stray, "not from the package", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(_rig.LibFolder, "package", "bin", "opencode"), "tampered", TestContext.Current.CancellationToken);

        Opencode2InstallResult second = await _rig.RunAsync();

        Assert.True(second.PasswordKept);
        Assert.Equal(password, PasswordOf(_rig.ServiceFile));
        Assert.Equal(password + "\n", await File.ReadAllTextAsync(_rig.PasswordFile, TestContext.Current.CancellationToken));
        Assert.False(File.Exists(stray));
        Assert.Equal("#!/bin/sh\necho 2.4.2\n", await File.ReadAllTextAsync(Path.Combine(_rig.LibFolder, "package", "bin", "opencode"), TestContext.Current.CancellationToken));
        Assert.Equal([Opencode2Rig.Version], Names(Path.Combine(_rig.Home, "lib")), StringComparer.Ordinal);
        Assert.Equal(2, _rig.Downloads.Count);
    }

    [Fact]
    public async Task A_service_file_others_can_read_gets_a_new_passwordAsync()
    {
        _ = await _rig.RunAsync();
        string password = PasswordOf(_rig.ServiceFile);
        File.SetUnixFileMode(_rig.ServiceFile, V2HomeFiles.Mode644);

        Opencode2InstallResult second = await _rig.RunAsync();

        Assert.False(second.PasswordKept);
        Assert.NotEqual(password, PasswordOf(_rig.ServiceFile), StringComparer.Ordinal);
        Assert.Equal(PasswordOf(_rig.ServiceFile) + "\n", await File.ReadAllTextAsync(_rig.PasswordFile, TestContext.Current.CancellationToken));
        Assert.Equal(V2HomeFiles.Mode600, Mode(_rig.ServiceFile));
    }

    [Theory]
    [InlineData("{\"port\":1,\"password\":\"short\"}")]
    [InlineData("{\"port\":1,\"password\":\"has space has space has space has space has space\"}")]
    [InlineData("{\"port\":1}")]
    [InlineData("not json")]
    public async Task A_service_file_without_a_valid_password_gets_a_new_oneAsync(string text)
    {
        _ = await _rig.RunAsync();
        await File.WriteAllTextAsync(_rig.ServiceFile, text, TestContext.Current.CancellationToken);

        Opencode2InstallResult second = await _rig.RunAsync();

        Assert.False(second.PasswordKept);
        Assert.Equal(43, PasswordOf(_rig.ServiceFile).Length);
    }

    // ---- what refuses before any write ----

    [Fact]
    public async Task A_bad_sha512_unpacks_nothing_and_writes_nothingAsync()
    {
        string other = Opencode2Rig.Integrity(TarBall.Package("2.4.3").Gzip());

        LaunchException ex = await RefusedAsync(versions: OpencodeVersions.ForTestEntries([_rig.Entry(integrity: other)]));

        Assert.Contains("nothing was unpacked", ex.Message, StringComparison.Ordinal);
        Assert.Contains("not the " + other, ex.Message, StringComparison.Ordinal);
        Assert.False(Path.Exists(_rig.LibFolder));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(_rig.Home, "lib")));
        Assert.Empty(Opencode2Rig.Files(_rig.Home));
        Assert.False(Path.Exists(_rig.PasswordFile));
        Assert.False(Path.Exists(_rig.BinaryLink));
    }

    [Fact]
    public async Task A_bad_sha512_on_a_reinstall_keeps_the_installed_packageAsync()
    {
        _ = await _rig.RunAsync();
        string password = PasswordOf(_rig.ServiceFile);
        _rig.Tarball = TarBall.Package("evil").Gzip();

        _ = await RefusedAsync(versions: OpencodeVersions.ForTestEntries([_rig.Entry(integrity: Opencode2Rig.Integrity(TarBall.Package().Gzip()))]));

        Assert.Equal("#!/bin/sh\necho 2.4.2\n", await File.ReadAllTextAsync(Path.Combine(_rig.LibFolder, "package", "bin", "opencode"), TestContext.Current.CancellationToken));
        Assert.Equal(password, PasswordOf(_rig.ServiceFile));
        Assert.Equal([Opencode2Rig.Version], Names(Path.Combine(_rig.Home, "lib")), StringComparer.Ordinal);
    }

    [Theory]
    [InlineData("2.4.3")]
    [InlineData("2.4")]
    [InlineData("v2.4.2")]
    [InlineData("latest")]
    public async Task A_version_not_accepted_is_refused_naming_the_list_and_writes_nothingAsync(string version)
    {
        LaunchException ex = await RefusedAsync(version);

        Assert.Contains("is not accepted (opencode-versions.json accepts: 2.4.2)", ex.Message, StringComparison.Ordinal);
        Assert.False(Path.Exists(_rig.Home));
        AssertNoFileWritten();
    }

    [Fact]
    public async Task With_the_shipped_list_only_2_4_2_is_acceptedAsync() =>
        Assert.Contains("accepts: 2.4.2", (await RefusedAsync("2.4.3", OpencodeVersions.Shipped())).Message, StringComparison.Ordinal);

    [Fact]
    public async Task An_accepted_version_with_no_valid_integrity_is_refused_before_any_downloadAsync()
    {
        LaunchException ex = await RefusedAsync(versions: OpencodeVersions.ForTest([Opencode2Rig.Version]));

        Assert.Contains("no valid integrity", ex.Message, StringComparison.Ordinal);
        AssertNoFileWritten();
    }

    [Theory]
    [InlineData("user.name", null)]
    [InlineData("user.email", null)]
    [InlineData("user.name", "")]
    [InlineData("user.email", "   ")]
    [InlineData("user.name", "Two\nLines")]
    [InlineData("user.name", "Carriage\rReturn")]
    [InlineData("user.name", "A \"quoted\" name")]
    [InlineData("user.email", "back\\slash@example.com")]
    [InlineData("user.email", "tab\t@example.com")]
    public async Task A_missing_or_unsafe_git_identity_is_refused_before_any_writeAsync(string key, string? value)
    {
        _rig.Git[key] = value;

        LaunchException ex = await RefusedAsync();

        Assert.Contains(key, ex.Message, StringComparison.Ordinal);
        Assert.Contains("plan G2", ex.Message, StringComparison.Ordinal);
        Assert.False(Path.Exists(Path.Combine(_rig.Home, "lib")));
        AssertNoFileWritten();
    }

    [Fact]
    public async Task A_git_identity_with_hash_and_semicolon_is_written_quotedAsync()
    {
        _rig.Git["user.name"] = "Ops #1; team";

        _ = await _rig.RunAsync();

        Assert.Contains("\tname = \"Ops #1; team\"\n", await File.ReadAllTextAsync(_rig.GitConfigFile, TestContext.Current.CancellationToken), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("plugin", true)]
    [InlineData("plugins", true)]
    [InlineData("command", true)]
    [InlineData("opencode.jsonc", false)]
    [InlineData("config.json", false)]
    [InlineData("package.json", false)]
    [InlineData("bun.lock", false)]
    [InlineData("node_modules", true)]
    [InlineData(".gitignore", false)]
    public async Task An_unlisted_entry_in_the_config_folder_refuses_before_the_first_writeAsync(string name, bool folder)
    {
        string path = Path.Combine(_rig.ConfigFolder, name);
        if (folder)
        {
            _ = Directory.CreateDirectory(path);
        }
        else
        {
            _ = Directory.CreateDirectory(_rig.ConfigFolder);
            await File.WriteAllTextAsync(path, "{}", TestContext.Current.CancellationToken);
        }

        LaunchException ex = await RefusedAsync();

        Assert.Contains(path + " exists", ex.Message, StringComparison.Ordinal);
        Assert.Contains("the install is refused", ex.Message, StringComparison.Ordinal);
        Assert.False(Path.Exists(Path.Combine(_rig.Home, "lib")));
        Assert.Empty(_rig.Downloads);
        Assert.False(Path.Exists(_rig.PasswordFile));
    }

    [Fact]
    public async Task Something_in_dot_opencode_refuses_before_the_first_writeAsync()
    {
        string inside = Path.Combine(_rig.Home, ".opencode", "plugin");
        _ = Directory.CreateDirectory(inside);

        LaunchException ex = await RefusedAsync();

        Assert.Contains(inside + " exists", ex.Message, StringComparison.Ordinal);
        Assert.False(Path.Exists(Path.Combine(_rig.Home, "lib")));
        Assert.Empty(_rig.Downloads);
    }

    [Fact]
    public async Task A_password_file_inside_the_home_is_refused_before_any_writeAsync()
    {
        Opencode2Install install = _rig.Install();
        Opencode2Install inside = new()
        {
            Config = RuntimeConfig.Parse(
                "{\"schema\":1,\"opencode2\":{\"url\":\"http://127.0.0.1:4296\",\"home\":\"" + _rig.Home + "\",\"passwordFile\":\"" + _rig.Home + "/server.password\"}}",
                "runtime.json", _ => null, _rig.RealHome),
            Versions = install.Versions,
            V1Folders = install.V1Folders,
            Download = install.Download,
            GitConfig = install.GitConfig,
            PluginFiles = install.PluginFiles,
        };

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await inside.RunAsync(Opencode2Rig.Version, TestContext.Current.CancellationToken));

        Assert.Contains("is inside the v2 home", ex.Message, StringComparison.Ordinal);
        Assert.False(Path.Exists(Path.Combine(_rig.Home, "lib")));
    }

    [Fact]
    public async Task A_runtime_json_without_an_opencode2_block_is_refusedAsync()
    {
        Opencode2Install install = _rig.Install();
        Opencode2Install bare = new()
        {
            Config = RuntimeConfig.Parse("{\"schema\":1}", "runtime.json", _ => null, _rig.RealHome),
            Versions = install.Versions,
            V1Folders = install.V1Folders,
            Download = install.Download,
            GitConfig = install.GitConfig,
            PluginFiles = install.PluginFiles,
        };

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await bare.RunAsync(Opencode2Rig.Version, TestContext.Current.CancellationToken));

        Assert.Contains("needs the opencode2 block", ex.Message, StringComparison.Ordinal);
        AssertNoFileWritten();
    }

    [Fact]
    public async Task A_home_inside_a_v1_folder_is_refusedAsync()
    {
        Opencode2Install install = _rig.Install();
        string v1Home = Path.Combine(_rig.RealHome, ".config", "opencode", "v2");
        Opencode2Install wrong = new()
        {
            Config = RuntimeConfig.Parse("{\"schema\":1,\"opencode2\":{\"url\":\"http://127.0.0.1:4296\",\"home\":\"" + v1Home + "\",\"passwordFile\":\"" + _rig.PasswordFile + "\"}}", "runtime.json", _ => null, _rig.RealHome),
            Versions = install.Versions,
            V1Folders = install.V1Folders,
            Download = install.Download,
            GitConfig = install.GitConfig,
            PluginFiles = install.PluginFiles,
        };

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await wrong.RunAsync(Opencode2Rig.Version, TestContext.Current.CancellationToken));

        Assert.Contains("is or is inside the v1 folder", ex.Message, StringComparison.Ordinal);
        Assert.False(Path.Exists(v1Home));
    }

    // ---- links at the written targets ----

    /// <summary>
    /// A file outside the home a planted link points at; it must stay as it is.
    /// </summary>
    private string Victim()
    {
        string victim = Path.Combine(_rig.Base, "victim.txt");
        File.WriteAllText(victim, "victim");
        return victim;
    }

    /// <summary>
    /// A file inside the home's data folder, where the 0.3 link walk lets a symlink in the config folder lead (a link
    /// out of the home is refused by <see cref="V2Home.Check"/> already), so the write step's own refusal is reached.
    /// </summary>
    private string VictimInHome()
    {
        string folder = Directory.CreateDirectory(Path.Combine(_rig.Home, ".local", "share", "opencode")).FullName;
        string victim = Path.Combine(folder, "victim.txt");
        File.WriteAllText(victim, "victim");
        return victim;
    }

    private static void AssertVictimUntouched(string victim) => Assert.Equal("victim", File.ReadAllText(victim));

    [Theory]
    [InlineData("opencode.json")]
    [InlineData("service.json")]
    public async Task A_symlink_at_a_config_file_refuses_and_is_not_written_throughAsync(string name)
    {
        string victim = VictimInHome();
        string link = Path.Combine(_rig.ConfigFolder, name);
        _ = Directory.CreateDirectory(_rig.ConfigFolder);
        _ = File.CreateSymbolicLink(link, victim);

        LaunchException ex = await RefusedAsync();

        Assert.Contains(link + " is a symlink, not a regular file", ex.Message, StringComparison.Ordinal);
        AssertVictimUntouched(victim);
        Assert.False(Path.Exists(_rig.PasswordFile));
    }

    [Fact]
    public async Task A_symlink_at_a_config_file_leading_out_of_the_home_refuses_before_any_writeAsync()
    {
        string victim = Victim();
        _ = Directory.CreateDirectory(_rig.ConfigFolder);
        _ = File.CreateSymbolicLink(_rig.ConfigFile, victim);

        _ = await RefusedAsync();

        AssertVictimUntouched(victim);
        Assert.Empty(_rig.Downloads);
    }

    [Fact]
    public async Task A_symlink_at_the_password_file_refuses_and_is_not_written_throughAsync()
    {
        string victim = Victim();
        _ = Directory.CreateDirectory(Path.GetDirectoryName(_rig.PasswordFile)!);
        _ = File.CreateSymbolicLink(_rig.PasswordFile, victim);

        LaunchException ex = await RefusedAsync();

        Assert.Contains(_rig.PasswordFile + " is a symlink, not a regular file", ex.Message, StringComparison.Ordinal);
        AssertVictimUntouched(victim);
    }

    [Fact]
    public async Task A_symlink_at_gitconfig_refuses_before_any_writeAsync()
    {
        string victim = Victim();
        _ = Directory.CreateDirectory(_rig.Home);
        _ = File.CreateSymbolicLink(_rig.GitConfigFile, victim);

        LaunchException ex = await RefusedAsync();

        Assert.Contains(_rig.GitConfigFile + " is a symlink or not a regular file", ex.Message, StringComparison.Ordinal);
        AssertVictimUntouched(victim);
        Assert.Empty(_rig.Downloads);
    }

    [Fact]
    public async Task A_symlink_at_lib_version_refuses_before_any_writeAsync()
    {
        string elsewhere = Directory.CreateDirectory(Path.Combine(_rig.Base, "elsewhere")).FullName;
        _ = Directory.CreateDirectory(Path.Combine(_rig.Home, "lib"));
        _ = Directory.CreateSymbolicLink(_rig.LibFolder, elsewhere);

        LaunchException ex = await RefusedAsync();

        Assert.Contains(_rig.LibFolder + " exists", ex.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFileSystemEntries(elsewhere));
        Assert.Empty(_rig.Downloads);
    }

    [Theory]
    [InlineData("lib")]
    [InlineData("bin")]
    [InlineData("plugins")]
    public async Task A_symlink_at_a_home_folder_refuses_before_any_writeAsync(string folder)
    {
        string elsewhere = Directory.CreateDirectory(Path.Combine(_rig.Base, "elsewhere")).FullName;
        _ = Directory.CreateDirectory(_rig.Home);
        _ = Directory.CreateSymbolicLink(Path.Combine(_rig.Home, folder), elsewhere);

        _ = await RefusedAsync();

        Assert.Empty(Directory.EnumerateFileSystemEntries(elsewhere));
        Assert.Empty(_rig.Downloads);
    }

    [Fact]
    public async Task A_folder_at_bin_opencode_refuses_before_any_writeAsync()
    {
        _ = Directory.CreateDirectory(_rig.BinaryLink);

        LaunchException ex = await RefusedAsync();

        Assert.Contains(_rig.BinaryLink + " exists", ex.Message, StringComparison.Ordinal);
        Assert.Empty(_rig.Downloads);
    }

    [Fact]
    public async Task An_old_link_at_bin_opencode_is_replaced_not_followedAsync()
    {
        string victim = Victim();
        _ = Directory.CreateDirectory(Path.GetDirectoryName(_rig.BinaryLink)!);
        _ = File.CreateSymbolicLink(_rig.BinaryLink, victim);

        _ = await _rig.RunAsync();

        Assert.Equal(Path.Combine(_rig.LibFolder, "package", "bin", "opencode"), new FileInfo(_rig.BinaryLink).LinkTarget);
        AssertVictimUntouched(victim);
    }

    // ---- the package's content ----

    [Fact]
    public async Task A_package_without_its_binary_is_refused_and_leaves_no_lib_folderAsync()
    {
        _rig.Tarball = new TarBall().Folder("package/").File("package/package.json", "{}"u8.ToArray()).Gzip();

        LaunchException ex = await RefusedAsync();

        Assert.Contains("has no regular file package/bin/opencode", ex.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(_rig.Home, "lib")));
        Assert.False(Path.Exists(_rig.PasswordFile));
    }

    [Fact]
    public async Task A_package_whose_binary_is_a_folder_is_refusedAsync()
    {
        _rig.Tarball = new TarBall().Folder("package/").Folder("package/bin/opencode/").Gzip();

        Assert.Contains("has no regular file package/bin/opencode", (await RefusedAsync()).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_package_with_a_link_is_refused_and_leaves_no_temp_entryAsync()
    {
        _rig.Tarball = new TarBall().Folder("package/").Entry("package/bin/opencode", '2', [], edit: h => "/bin/sh"u8.CopyTo(h.AsSpan(157))).Gzip();

        LaunchException ex = await RefusedAsync();

        Assert.Contains("holds a link", ex.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(_rig.Home, "lib")));
    }

    [Fact]
    public async Task A_package_with_a_file_written_twice_is_a_clean_refusalAsync()
    {
        _rig.Tarball = TarBall.Package().File("package/package.json", "{}"u8.ToArray()).Gzip();

        LaunchException ex = await RefusedAsync();

        Assert.StartsWith("cannot install the package https://registry.npmjs.org/", ex.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(_rig.Home, "lib")));
    }

    [Fact]
    public async Task A_truncated_package_is_a_clean_refusalAsync()
    {
        _rig.Tarball = new TarBall().Folder("package/").File("package/bin/opencode", new byte[3000]).Gzip(TarBall.Block * 3);

        _ = await RefusedAsync();

        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(_rig.Home, "lib")));
    }

    [Fact]
    public async Task A_package_that_is_not_gzip_is_a_clean_refusalAsync()
    {
        _rig.Tarball = TarBall.Package().Tar();

        Assert.StartsWith("cannot install the package", (await RefusedAsync()).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_package_with_invalid_utf8_is_a_clean_refusalAsync()
    {
        _rig.Tarball = TarBall.GzipBytes(new TarBall().Raw(TarBall.Header([.. "package/"u8, 0xff], '0', 1), "a"u8.ToArray()).Tar());

        Assert.Contains("malformed", (await RefusedAsync()).Message, StringComparison.Ordinal);
    }

    // ---- plugins ----

    [Fact]
    public async Task The_plugin_folders_are_copied_from_the_plugin_files_seamAsync()
    {
        _rig.PluginSources[Opencode2Rig.ProbeName] =
        [
            new("package.json", Encoding.UTF8.GetBytes("{\"name\":\"probe\",\"main\":\"lib/main.js\"}")),
            new("lib/main.js", Encoding.UTF8.GetBytes("export const P = async () => ({})\n")),
        ];

        _ = await _rig.RunAsync();

        Assert.Equal(["lib", "lib/main.js", "package.json"], Opencode2Rig.Tree(_rig.ProbeFolder), StringComparer.Ordinal);
        Assert.Equal("export const P = async () => ({})\n", await File.ReadAllTextAsync(Path.Combine(_rig.ProbeFolder, "lib", "main.js"), TestContext.Current.CancellationToken));
        Assert.Equal(Opencode2Rig.ExpectedHash(_rig.PluginSources[Opencode2Rig.ProbeName]), PluginPins.FolderHash(_rig.ProbeFolder));
    }

    /// <summary>
    /// P3-12: an entry pinning both shipped plugins (the guard and the reload plugin, their real embedded files) installs
    /// both folders, hashes each to its pin, lists both in the config and passes V3.
    /// </summary>
    [Fact]
    public async Task An_entry_pinning_the_guard_and_the_reload_plugin_installs_hashes_and_lists_bothAsync()
    {
        foreach (string name in (string[])[V2WorkerChecks.GuardName, V2WorkerChecks.ReloadName])
        {
            _rig.PluginSources[name] = Opencode2Install.EmbeddedPluginFiles(name);
        }

        Opencode2InstallResult result = await _rig.RunAsync();

        string guard = Path.Combine(_rig.Home, "plugins", V2WorkerChecks.GuardName);
        string reload = Path.Combine(_rig.Home, "plugins", V2WorkerChecks.ReloadName);
        Assert.Equal([(V2WorkerChecks.GuardName, guard, V2Fixture.GuardHash), (V2WorkerChecks.ReloadName, reload, V2Fixture.ReloadHash)],
            result.Plugins.OrderBy(p => p.Name, StringComparer.Ordinal));
        Assert.Equal(["index.ts", "package.json"], Opencode2Rig.Tree(reload), StringComparer.Ordinal);
        Assert.Equal(V2Fixture.ReloadHash, PluginPins.FolderHash(reload));
        Assert.Equal(V2Fixture.GuardHash, PluginPins.FolderHash(guard));
        JsonObject config = JsonNode.Parse(await File.ReadAllTextAsync(_rig.ConfigFile, TestContext.Current.CancellationToken))!.AsObject();
        Assert.Equal([guard, reload], config["plugins"]!.AsArray().Select(n => n!.GetValue<string>()).Order(StringComparer.Ordinal), StringComparer.Ordinal);
    }

    [Fact]
    public async Task A_plugin_whose_files_do_not_match_the_pinned_hash_is_refusedAsync()
    {
        _ = _rig.WithProbePlugin();
        OpencodeVersion entry = _rig.Entry(plugins: new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [Opencode2Rig.ProbeName] = Opencode2Rig.ExpectedHash(Opencode2Rig.ProbeFiles("export const Other = 1\n")),
        });

        LaunchException ex = await RefusedAsync(versions: OpencodeVersions.ForTestEntries([entry]));

        Assert.Contains("the plugin folder probe this launcher ships hashes to", ex.Message, StringComparison.Ordinal);
        Assert.False(Path.Exists(_rig.ProbeFolder));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(_rig.Home, "plugins")));
        Assert.False(Path.Exists(_rig.ConfigFile));
    }

    [Fact]
    public async Task A_pinned_plugin_the_launcher_does_not_ship_is_refused_before_any_writeAsync()
    {
        OpencodeVersion entry = _rig.Entry(plugins: new Dictionary<string, string>(StringComparer.Ordinal) { ["missing"] = Opencode2Rig.ExpectedHash(Opencode2Rig.ProbeFiles()) });

        LaunchException ex = await RefusedAsync(versions: OpencodeVersions.ForTestEntries([entry]));

        Assert.Contains("ships no such plugin", ex.Message, StringComparison.Ordinal);
        AssertNoFileWritten();
    }

    [Theory]
    [InlineData("../escape.js")]
    [InlineData("/abs.js")]
    [InlineData("a/./b.js")]
    public async Task A_plugin_source_with_an_unsafe_path_is_refused_before_any_writeAsync(string relative)
    {
        _rig.PluginSources[Opencode2Rig.ProbeName] = [.. Opencode2Rig.ProbeFiles(), new PluginFile(relative, "x"u8.ToArray())];

        LaunchException ex = await RefusedAsync();

        Assert.Contains("is not a plain relative path", ex.Message, StringComparison.Ordinal);
        AssertNoFileWritten();
    }

    [Fact]
    public async Task A_reinstall_replaces_a_tampered_plugin_folderAsync()
    {
        _ = _rig.WithProbePlugin();
        _ = await _rig.RunAsync();
        await File.WriteAllTextAsync(Path.Combine(_rig.ProbeFolder, "index.js"), "tampered", TestContext.Current.CancellationToken);

        _ = await _rig.RunAsync();

        Assert.Equal(Opencode2Rig.ExpectedHash(Opencode2Rig.ProbeFiles()), PluginPins.FolderHash(_rig.ProbeFolder));
    }

    // ---- the command: what it prints ----

    /// <summary>
    /// Runs <c>opencode2 &lt;args&gt;</c> with <paramref name="install"/> as the install seam.
    /// </summary>
    private static async Task<(int Code, string Output, string Error)> CommandAsync(Func<Opencode2Install> install, params string[] args)
    {
        await using StringWriter output = new();
        await using StringWriter error = new();
        int code = await Opencode2Command.RunAsync(args, output, error, install: install);
        return (code, output.ToString(), error.ToString());
    }

    [Fact]
    public async Task The_command_prints_what_it_did_and_never_the_passwordAsync()
    {
        _ = _rig.WithProbePlugin();

        (int code, string output, string error) = await CommandAsync(() => _rig.Install(), "install", Opencode2Rig.Version);

        Assert.Equal(0, code);
        string password = PasswordOf(_rig.ServiceFile);
        Assert.DoesNotContain(password, output, StringComparison.Ordinal);
        Assert.Empty(error);
        Assert.Contains("opencode2 install 2.4.2: done", output, StringComparison.Ordinal);
        Assert.Contains("password created", output, StringComparison.Ordinal);
        Assert.Contains(_rig.PasswordFile, output, StringComparison.Ordinal);

        // A reinstall (password kept) and a refusal print it neither.
        (int code2, string output2, string error2) = await CommandAsync(() => _rig.Install(), "install", Opencode2Rig.Version);
        Assert.Equal(0, code2);
        Assert.Contains("password kept", output2, StringComparison.Ordinal);
        Assert.DoesNotContain(password, output2 + error2, StringComparison.Ordinal);

        _rig.Tarball = TarBall.Package("x").Gzip();
        OpencodeVersions versions = OpencodeVersions.ForTestEntries([_rig.Entry(integrity: Opencode2Rig.Integrity(TarBall.Package().Gzip()))]);
        (int code3, string output3, string error3) = await CommandAsync(() => _rig.Install(versions), "install", Opencode2Rig.Version);
        Assert.Equal(2, code3);
        Assert.DoesNotContain(password, output3 + error3, StringComparison.Ordinal);
        Assert.StartsWith("lean-worker opencode2 install: ", error3, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("install")]
    [InlineData("install --force")]
    [InlineData("install 2.4.2 extra")]
    [InlineData("uninstall 2.4.2")]
    public async Task A_usage_error_exits_2_with_the_usageAsync(string line)
    {
        (int code, _, string error) = await CommandAsync(() => _rig.Install(), line.Split(' ', StringSplitOptions.RemoveEmptyEntries));

        Assert.Equal(2, code);
        Assert.Contains("Usage: LeanWorker opencode2 install <version>", error, StringComparison.Ordinal);
        Assert.Empty(_rig.Downloads);
    }
}
