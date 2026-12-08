using System.Runtime.Versioning;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// #297 (spec V3, R5): at launch the home config's <c>compaction.buffer</c> must be what the host's context line computes
/// now. The recompute runs only where the launch passes it and only for a config that carries a buffer; a mismatch
/// refuses naming both numbers and the file; the configured value is never rewritten. The launch itself through
/// <see cref="Opencode2Runtime.ConnectAsync"/> with the context line of a temp <c>LEAN_WORKER_CONFIG_DIR</c>. (`status`'s
/// <see cref="StatusSources.LaunchCheck"/> reads the shipped version list, which accepts no version: it never reaches the
/// pins in a test.)
/// </summary>
[Collection("launcher-process-state")]
[UnsupportedOSPlatform("windows")]
public sealed class CompactionRecomputeTests : IDisposable
{
    private const string Broken = "{ not json";

    private readonly TempDirs _dirs = new();

    private readonly FakeV2Server _server = new();

    private readonly string _base;

    private readonly string _home;

    private readonly string _password;

    private readonly OpencodeVersions _versions;

    private readonly EnvScope _env;

    private readonly string _config;

    public CompactionRecomputeTests()
    {
        _base = ResolvedPath.Of(_dirs.Create("lw-recompute"));
        _home = Path.Combine(_base, "v2");
        _versions = V2Fixture.PinnedHome(_home);
        _password = Path.Combine(_base, "secret", "server.password");
        _ = Directory.CreateDirectory(Path.GetDirectoryName(_password)!);
        File.WriteAllText(_password, "pw-recompute\n");
        File.SetUnixFileMode(_password, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        _config = Directory.CreateDirectory(Path.Combine(_base, "config")).FullName;
        _env = new((ConfigDir.OverrideVariable, _config));
    }

    public void Dispose()
    {
        _env.Dispose();
        _server.Dispose();
        _dirs.Dispose();
    }

    private string ConfigFile => Path.Combine(_home, ".config", "opencode", "opencode.json");

    private void WriteBuffer(string buffer) => File.WriteAllText(ConfigFile, V2Fixture.WithOffKeys("{\"update\":\"disable\",\"compaction\":{\"buffer\":\"" + buffer + "\"}}"));

    private void BreakContextLine() => File.WriteAllText(Path.Combine(_config, ContextLine.FileName), Broken);

    private V2Home Home() => V2Home.Create(_home, [Path.Combine(_base, "realhome", ".config", "opencode")]);

    private OpencodeVersion Entry() => _versions.Entry("2.4.2")!;

    /// <summary>
    /// A buffer the host's context line does not compute now.
    /// </summary>
    private static string Stale() => CompactionBuffer.ForHost().Value is "12%" ? "13%" : "12%";

    private async Task ConnectAsync()
    {
        string json = "{\"schema\":1,\"opencodeDefault\":\"v1\",\"opencode2\":{\"url\":\"" + FakeV2Server.Url + "\",\"home\":\"" + _home + "\",\"passwordFile\":\"" + _password + "\"}}";
        RuntimeConfig config = RuntimeConfig.Parse(json, Path.Combine(_base, RuntimeConfig.FileName), _ => null, Path.Combine(_base, "realhome"));
        IReadOnlyList<string> v1 = [.. V2Home.V1Folders.Select(f => Path.Combine(_base, "realhome", f))];
        _ = await Opencode2Runtime.ConnectAsync(config, v1, _versions, _server, listener: null, TestContext.Current.CancellationToken);
    }

    // ---- the pin

    [Fact]
    public void A_config_without_compaction_never_evaluates_the_recompute() =>
        PluginPins.Check(Home(), Entry(), recompute: () => throw new InvalidOperationException("recomputed"));

    [Fact]
    public void A_matching_buffer_passes_after_one_recompute()
    {
        WriteBuffer("55%");
        int calls = 0;

        PluginPins.Check(Home(), Entry(), recompute: () =>
        {
            calls++;
            return new CompactionBuffer("55%", 0.40, Clamped: false);
        });

        Assert.Equal(1, calls);
    }

    [Fact]
    public void Without_a_recompute_only_the_form_is_checked()
    {
        WriteBuffer("12%");
        BreakContextLine();

        PluginPins.Check(Home(), Entry());
    }

    [Theory]
    [InlineData("55%", "50%")]
    [InlineData("50%", "55%")]
    [InlineData("55%", "garbage")]
    [InlineData("55%", "0%")]
    [InlineData("55%", "")]
    public void Any_other_computed_value_refuses_naming_both_and_the_file_and_rewrites_nothing(string configured, string computed)
    {
        WriteBuffer(configured);
        byte[] before = File.ReadAllBytes(ConfigFile);

        LaunchException ex = Assert.Throws<LaunchException>(() =>
            PluginPins.Check(Home(), Entry(), recompute: () => new CompactionBuffer(computed, 0.40, Clamped: false)));

        Assert.StartsWith($"{ConfigFile}: compaction.buffer \"{configured}\" does not match what the context line computes now (\"{computed}\") (V3, #297)", ex.Message, StringComparison.Ordinal);
        Assert.Equal(before, File.ReadAllBytes(ConfigFile));
    }

    // ---- the launch

    [Fact]
    public async Task A_launch_passes_the_buffer_the_context_line_computesAsync()
    {
        WriteBuffer(CompactionBuffer.ForHost().Value);
        byte[] before = await File.ReadAllBytesAsync(ConfigFile, TestContext.Current.CancellationToken);

        await ConnectAsync();

        Assert.Equal(before, await File.ReadAllBytesAsync(ConfigFile, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_launch_refuses_a_stale_buffer_and_leaves_itAsync()
    {
        string stale = Stale();
        WriteBuffer(stale);
        byte[] before = await File.ReadAllBytesAsync(ConfigFile, TestContext.Current.CancellationToken);
        string expected = $"compaction.buffer \"{stale}\" does not match what the context line computes now (\"{CompactionBuffer.ForHost().Value}\")";

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await ConnectAsync());

        Assert.Contains(ConfigFile + ": " + expected, ex.Message, StringComparison.Ordinal);
        Assert.Equal(before, await File.ReadAllBytesAsync(ConfigFile, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_broken_context_line_file_does_not_refuse_a_config_without_compactionAsync()
    {
        BreakContextLine();

        await ConnectAsync();

        Assert.DoesNotContain("compaction", await File.ReadAllTextAsync(ConfigFile, TestContext.Current.CancellationToken), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_broken_context_line_file_refuses_a_config_with_compactionAsync()
    {
        WriteBuffer("55%");
        BreakContextLine();

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await ConnectAsync());

        Assert.Contains(ContextLine.FileName, ex.Message, StringComparison.Ordinal);
    }
}
