using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// <c>LeanWorker opencode2 check --home &lt;dir&gt;</c> (V3, S1: the unit's <c>ExecStartPre=</c>) through its seam, on a home
/// <c>opencode2 install</c> filled (<see cref="Opencode2Rig"/>): exit 0 on a good home with the version the
/// <c>bin/opencode</c> link leads to, exit 2 on each refusal; the link must lead exactly to an accepted
/// <c>lib/&lt;version&gt;/package/bin/opencode</c> with no symlink on the way.
/// </summary>
[UnsupportedOSPlatform("windows")]
public sealed class Opencode2CheckTests : IDisposable
{
    private readonly Opencode2Rig _rig = new Opencode2Rig().WithProbePlugin();

    public void Dispose() => _rig.Dispose();

    private OpencodeVersions Versions() => OpencodeVersions.ForTestEntries([_rig.Entry(), _rig.Entry("2.5.0"), _rig.Entry("2.4.1")]);

    private async Task<(int Code, string Output, string Error)> CheckAsync(OpencodeVersions? versions = null, params string[] args)
    {
        await using StringWriter output = new();
        await using StringWriter error = new();
        OpencodeVersions list = versions ?? Versions();
        int code = await Opencode2Command.RunAsync(args.Length is 0 ? ["check", "--home", _rig.Home] : args, output, error,
            check: home => Opencode2Runtime.CheckInstalled(V2Home.Create(home, _rig.V1Folders), list));
        return (code, output.ToString(), error.ToString());
    }

    private string Version(string version)
    {
        OpencodeVersions list = OpencodeVersions.ForTestEntries([_rig.Entry(version)]);
        return Opencode2Runtime.InstalledVersion(V2Home.Create(_rig.Home, _rig.V1Folders), list);
    }

    private LaunchException VersionRefused()
    {
        V2Home home = V2Home.Create(_rig.Home, _rig.V1Folders);
        return Assert.Throws<LaunchException>(() => Opencode2Runtime.InstalledVersion(home, Versions()));
    }

    private static void Relink(string link, string target)
    {
        File.Delete(link);
        _ = File.CreateSymbolicLink(link, target);
    }

    [Fact]
    public async Task A_good_home_exits_0_with_the_version_of_the_linkAsync()
    {
        _ = await _rig.RunAsync(versions: Versions());

        (int code, string output, string error) = await CheckAsync();

        Assert.Equal(0, code);
        Assert.Equal("opencode2 check: the v2 home and its global config pass for version 2.4.2 (V3)\n", output);
        Assert.Empty(error);
    }

    [Fact]
    public async Task The_version_is_read_from_the_link_not_from_the_lib_folderAsync()
    {
        _ = await _rig.RunAsync(versions: Versions());
        _ = await _rig.RunAsync("2.5.0", Versions());

        Assert.True(Directory.Exists(_rig.LibFolder));
        Assert.Equal(Path.Combine(_rig.Home, "lib", "2.5.0", "package", "bin", "opencode"), new FileInfo(_rig.BinaryLink).LinkTarget);
        Assert.Contains("pass for version 2.5.0", (await CheckAsync()).Output, StringComparison.Ordinal);
    }

    public static TheoryData<string> Refusals()
    {
        return
        [
            "npm plugin", "bunfig.toml", ".cache/bun", "leftover", "update enabled", "plugin changed", "no config", "link missing",
            "link elsewhere", "link relative", "link to a missing version", "link to a version not accepted", "lib package/bin a link",
            "binary a link", "dot opencode", "node_modules above", "automations on", "automations absent",
        ];
    }

    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task Each_refusal_exits_2_with_the_reason_on_stderrAsync(string refusal)
    {
        _ = await _rig.RunAsync(versions: Versions());
        Break(refusal);

        (int code, string output, string error) = await CheckAsync();

        Assert.Equal(2, code);
        Assert.Empty(output);
        Assert.StartsWith("lean-worker opencode2 check: ", error, StringComparison.Ordinal);
    }

    private void Break(string refusal)
    {
        Dictionary<string, Action> breaks = new(StringComparer.Ordinal);
        foreach ((string name, Action change) in ContentBreaks().Concat(LinkBreaks()))
        {
            breaks[name] = change;
        }

        breaks[refusal]();
    }

    /// <summary>
    /// The changes of the home's content each refusal makes.
    /// </summary>
    private Dictionary<string, Action> ContentBreaks()
    {
        return new(StringComparer.Ordinal)
        {
            ["npm plugin"] = () => File.WriteAllText(_rig.ConfigFile, "{\"update\":\"disable\",\"plugins\":[\"x@^1\"]}"),
            ["bunfig.toml"] = () => File.WriteAllText(Path.Combine(_rig.Home, "bunfig.toml"), "preload = [\"./x.js\"]\n"),
            [".cache/bun"] = () => _ = Directory.CreateDirectory(Path.Combine(_rig.Home, ".cache", "bun")),
            ["leftover"] = () => _ = Directory.CreateDirectory(Path.Combine(_rig.Home, "lib", ".unpack-0123456789abcdef")),
            ["update enabled"] = () => File.WriteAllText(_rig.ConfigFile, "{\"update\":true}"),
            // #466: the fourth off key. Both reach the automations refusal (update, the plugin list and the other off
            // keys pass first) and exit 2 naming the key: a v2 home without the key runs automations default-on.
            ["automations on"] = () => File.WriteAllText(_rig.ConfigFile, OffKeyConfig(value: true)),
            ["automations absent"] = () => File.WriteAllText(_rig.ConfigFile, OffKeyConfig(value: null)),
            ["plugin changed"] = () => File.AppendAllText(Path.Combine(_rig.ProbeFolder, "index.js"), "\n"),
            ["no config"] = () => File.Delete(_rig.ConfigFile),
            ["dot opencode"] = () => _ = Directory.CreateDirectory(Path.Combine(_rig.Home, ".opencode", "plugin")),
            ["node_modules above"] = () => _ = Directory.CreateDirectory(Path.Combine(_rig.Base, "node_modules")),
        };
    }

    /// <summary>
    /// The installed home's config with the other V3 keys as install writes them and <c>automations</c> as
    /// <paramref name="value"/> (null: the key absent): everything before the automations check passes.
    /// </summary>
    private string OffKeyConfig(bool? value)
    {
        JsonObject config = new()
        {
            ["update"] = "disable",
            ["formatter"] = false,
            ["lsp"] = false,
            ["snapshots"] = false,
            ["plugins"] = new JsonArray([_rig.ProbeFolder]),
        };
        if (value is { } automations)
        {
            config["automations"] = automations;
        }

        return config.ToJsonString();
    }

    /// <summary>
    /// The changes of the bin/opencode link and the package each refusal makes.
    /// </summary>
    private Dictionary<string, Action> LinkBreaks()
    {
        string bin = Path.Combine(_rig.LibFolder, "package", "bin");
        return new(StringComparer.Ordinal)
        {
            ["link missing"] = () => File.Delete(_rig.BinaryLink),
            ["link elsewhere"] = () => Relink(_rig.BinaryLink, "/bin/sh"),
            ["link relative"] = () => Relink(_rig.BinaryLink, "../lib/2.4.2/package/bin/opencode"),
            ["link to a missing version"] = () => Relink(_rig.BinaryLink, Path.Combine(_rig.Home, "lib", "2.5.0", "package", "bin", "opencode")),
            ["link to a version not accepted"] = () =>
            {
                CopyLib("2.4.3");
                Relink(_rig.BinaryLink, Path.Combine(_rig.Home, "lib", "2.4.3", "package", "bin", "opencode"));
            },
            ["lib package/bin a link"] = () =>
            {
                string copy = Path.Combine(_rig.Base, "bin-copy");
                Directory.Move(bin, copy);
                _ = Directory.CreateSymbolicLink(bin, copy);
            },
            ["binary a link"] = () =>
            {
                string copy = Path.Combine(_rig.Base, "opencode-copy");
                File.Move(Path.Combine(bin, "opencode"), copy);
                _ = File.CreateSymbolicLink(Path.Combine(bin, "opencode"), copy);
            },
        };
    }

    private void CopyLib(string version)
    {
        string bin = Directory.CreateDirectory(Path.Combine(_rig.Home, "lib", version, "package", "bin")).FullName;
        File.Copy(Path.Combine(_rig.LibFolder, "package", "bin", "opencode"), Path.Combine(bin, "opencode"));
    }

    [Theory]
    [InlineData("check")]
    [InlineData("check --home")]
    [InlineData("check --dir /x")]
    [InlineData("check --home /x extra")]
    public async Task A_usage_error_exits_2Async(string line)
    {
        (int code, _, string error) = await CheckAsync(versions: null, line.Split(' '));

        Assert.Equal(2, code);
        Assert.Contains("LeanWorker opencode2 check --home <v2 home>", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_empty_home_argument_is_a_usage_errorAsync()
    {
        (int code, _, string error) = await CheckAsync(versions: null, "check", "--home", string.Empty);

        Assert.Equal(2, code);
        Assert.Contains("Usage:", error, StringComparison.Ordinal);
    }

    // ---- the installed version (the bin/opencode link) ----

    [Fact]
    public async Task The_installed_version_is_the_link_targets_version_folderAsync()
    {
        _ = await _rig.RunAsync(versions: Versions());

        Assert.Equal("2.4.2", Version("2.4.2"));
    }

    [Fact]
    public async Task A_missing_link_is_refusedAsync()
    {
        _ = await _rig.RunAsync(versions: Versions());
        File.Delete(_rig.BinaryLink);

        Assert.Contains("is missing or not a link to lib/<version>/package/bin/opencode", VersionRefused().Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/bin/sh")]
    [InlineData("../lib/2.4.2/package/bin/opencode")]
    [InlineData("<home>/lib/2.4.2/package/bin/../bin/opencode")]
    [InlineData("<home>/lib/2.4.2/package/opencode")]
    [InlineData("<home>/lib//package/bin/opencode")]
    [InlineData("<home>/lib/a b/package/bin/opencode")]
    public async Task A_link_that_does_not_lead_exactly_to_a_lib_binary_is_refusedAsync(string target)
    {
        _ = await _rig.RunAsync(versions: Versions());
        Relink(_rig.BinaryLink, target.Replace("<home>", _rig.Home, StringComparison.Ordinal));

        Assert.Contains("(0.5); run LeanWorker opencode2 install <version>", VersionRefused().Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_link_to_a_version_not_accepted_is_refusedAsync()
    {
        _ = await _rig.RunAsync(versions: Versions());
        CopyLib("2.4.3");
        Relink(_rig.BinaryLink, Path.Combine(_rig.Home, "lib", "2.4.3", "package", "bin", "opencode"));

        Assert.Contains("leads to version 2.4.3, which opencode-versions.json does not accept (V1)", VersionRefused().Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_link_on_lib_version_package_bin_is_refusedAsync()
    {
        _ = await _rig.RunAsync(versions: Versions());
        string bin = Path.Combine(_rig.LibFolder, "package", "bin");
        string copy = Path.Combine(_rig.Base, "bin-copy");
        Directory.Move(bin, copy);
        _ = Directory.CreateSymbolicLink(bin, copy);

        Assert.Contains(bin + " is a symlink; no link may sit on this path", VersionRefused().Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_link_on_lib_version_package_is_refusedAsync()
    {
        _ = await _rig.RunAsync(versions: Versions());
        string package = Path.Combine(_rig.LibFolder, "package");
        string copy = Path.Combine(_rig.Base, "package-copy");
        Directory.Move(package, copy);
        _ = Directory.CreateSymbolicLink(package, copy);

        Assert.Contains(package + " is a symlink; no link may sit on this path", VersionRefused().Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_binary_that_is_a_folder_is_refusedAsync()
    {
        _ = await _rig.RunAsync(versions: Versions());
        string binary = Path.Combine(_rig.LibFolder, "package", "bin", "opencode");
        File.Delete(binary);
        _ = Directory.CreateDirectory(binary);

        Assert.Contains(binary + " is not a regular file", VersionRefused().Message, StringComparison.Ordinal);
    }
}
