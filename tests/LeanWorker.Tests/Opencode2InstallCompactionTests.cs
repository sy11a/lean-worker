using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// R5 (P3-13, plan G17): <c>opencode2 install</c> writes <c>compaction.buffer</c> from the highest context line in use
/// (<see cref="CompactionBuffer"/>, through the install's seam <see cref="Opencode2Rig.Compaction"/>), returns it and
/// prints it with what it was computed from; a reinstall recomputes it; an invalid context-line.json refuses the install
/// before any write; the home written passes V3.
/// </summary>
[UnsupportedOSPlatform("windows")]
public sealed class Opencode2InstallCompactionTests : IDisposable
{
    private readonly Opencode2Rig _rig = new();
    private readonly ContextLineFiles _files = new();

    public Opencode2InstallCompactionTests() => _rig.Compaction = () => CompactionBuffer.For(_files.Load());

    public void Dispose()
    {
        _rig.Dispose();
        _files.Dispose();
    }

    private async Task<string> CompactionAsync() =>
        JsonNode.Parse(await File.ReadAllTextAsync(_rig.ConfigFile, TestContext.Current.CancellationToken))!["compaction"]!.ToJsonString();

    [Fact]
    public async Task The_buffer_from_the_highest_context_line_is_written_returned_and_printedAsync()
    {
        _ = _files.WriteUser("{\"schema\":1,\"models\":{\"a/b\":{\"line\":0.45,\"reason\":\"big\",\"signedBy\":\"operator\",\"date\":\"2026-12-01\"}}}");
        await using StringWriter output = new();
        await using StringWriter error = new();

        int code = await Opencode2Command.RunAsync(["install", Opencode2Rig.Version], output, error, install: () => _rig.Install());

        Assert.Equal(0, code);
        Assert.Empty(error.ToString());
        Assert.Equal("{\"buffer\":\"50%\"}", await CompactionAsync());
        Assert.Contains("  compact   compaction.buffer \"50%\": native compaction starts at 50 % of the context window, 5 points above the highest line in use (45 %)", output.ToString(), StringComparison.Ordinal);
        Opencode2InstallResult result = await _rig.RunAsync();
        Assert.Equal("50%", result.Compaction!.Value);
        Assert.Equal(0.45, result.Compaction.Highest);
        // The installed home passes V3 with it.
        PluginPins.Check(V2Home.Create(_rig.Home, _rig.V1Folders), _rig.Entry());
    }

    [Fact]
    public async Task A_reinstall_after_a_line_changed_writes_the_new_bufferAsync()
    {
        _ = await _rig.RunAsync();
        Assert.Equal("{\"buffer\":\"55%\"}", await CompactionAsync());
        _ = _files.WriteUser("{\"schema\":1,\"default\":0.30,\"models\":{}}");

        _ = await _rig.RunAsync();

        Assert.Equal("{\"buffer\":\"65%\"}", await CompactionAsync());
    }

    [Fact]
    public async Task An_invalid_context_line_file_refuses_the_install_before_any_writeAsync()
    {
        _ = _files.WriteUser("{\"schema\":1,\"models\":{\"a/b\":{\"line\":0.45}}}");

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await _rig.RunAsync());

        Assert.Contains("needs a non-empty \"reason\"", ex.Message, StringComparison.Ordinal);
        Assert.Empty(Opencode2Rig.Files(_rig.Home));
        Assert.False(Path.Exists(_rig.PasswordFile));
        Assert.Empty(_rig.Downloads);
    }
}
