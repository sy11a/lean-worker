using System.Runtime.Versioning;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// Spec rows Z66 and Z67 (epic #326, slice 4). Z66: v1 runs a step as today; whether a v2 step runs inside the tool-shell
/// sandbox is measured (<c>HX-Q-gate-sandboxed</c>, ahead) and decided per preset — the shipped default is the host, and a
/// preset decided for the sandbox refuses until the measured path exists. Z67 (<c>doc</c>): the stated limit — building a
/// repository runs its build scripts as the user — is written where the pipeline is documented.
/// </summary>
[Collection("launcher-process-state")]
[UnsupportedOSPlatform("windows")]
public sealed class VerifyRowsZ66Z67Tests : IDisposable
{
    private readonly VerifyPipelineRig _rig = VerifyPipelineRig.CreateAsync().GetAwaiter().GetResult();

    public void Dispose() => _rig.Dispose();

    // ---- Z66

    [Fact]
    public void Every_shipped_preset_says_host()
    {
        VerifyPresets shipped = VerifyPresets.Load(RepoRig.Shipped(VerifyPresets.FileName), Path.Combine(_rig.Probe, "none.json"));
        List<Preset> all = [.. shipped.FamilyNames.SelectMany(f => shipped.GetFamily(f).Presets).Select(id => shipped.Find(id)!)];

        Assert.Equal(7, all.Count);
        Assert.All(all, p => Assert.False(p.Sandboxed, p.Id));
    }

    [Fact]
    public async Task A_host_step_runs_on_the_host_as_v1_doesAsync()
    {
        RepoConfig config = await _rig.ReadAsync("\"verify\": {\"steps\": [{\"preset\": \"probe-ok\"}]}");

        VerifyResult run = await _rig.RunAsync(config, "fast");

        Assert.Equal(0, run.Code);
        Assert.Equal(["fine"], _rig.Args("probe-ok"));
    }

    [Theory]
    [InlineData("fast")]
    [InlineData("full")]
    public async Task A_preset_decided_for_the_sandbox_refuses_naming_the_measurement_ahead_and_runs_nothingAsync(string tier)
    {
        RepoConfig config = await _rig.ReadAsync("\"verify\": {\"steps\": [{\"preset\": \"probe-sandboxed\"}]}");

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await _rig.RunAsync(config, tier));

        Assert.True(Program.IsLaunchFailure(ex));
        Assert.Equal(2, Program.LaunchFailedExitCode);
        Assert.Contains("probe-sandboxed", ex.Message, StringComparison.Ordinal);
        Assert.Contains("HX-Q-gate-sandboxed", ex.Message, StringComparison.Ordinal);
        Assert.Contains("ahead", ex.Message, StringComparison.Ordinal);
        Assert.False(_rig.Ran("probe-sandboxed"));
    }

    [Fact]
    public async Task The_verb_refuses_a_sandboxed_preset_exit_2_and_writes_no_reportAsync()
    {
        _ = await _rig.ReadAsync("\"verify\": {\"steps\": [{\"preset\": \"probe-sandboxed\"}]}");
        string outFile = Path.Combine(_rig.Rig.Dirs.Create("lw-verb"), "report.json");

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await _rig.VerbAsync("--tier", "fast", "--out", outFile));

        Assert.Contains("HX-Q-gate-sandboxed", ex.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(outFile));
    }

    [Fact]
    public async Task The_host_presets_beside_a_sandboxed_one_are_not_refused_on_their_ownAsync()
    {
        RepoConfig host = await _rig.ReadAsync("\"verify\": {\"steps\": [{\"preset\": \"probe-ok\"}, {\"preset\": \"probe-warn\"}]}");

        VerifyResult run = await _rig.RunAsync(host, "fast");

        Assert.Equal(0, run.Code);
    }

    // ---- Z67

    private static string Root()
    {
        DirectoryInfo? d = new(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "skills", "lean-worker", "SKILL.md")))
        {
            d = d.Parent;
        }

        return d?.FullName ?? throw new FileNotFoundException("the repository root (skills/lean-worker/SKILL.md)");
    }

    [Fact]
    public async Task The_skill_states_the_limit_inside_its_verify_pipeline_sectionAsync()
    {
        string skill = await File.ReadAllTextAsync(Path.Combine(Root(), "skills", "lean-worker", "SKILL.md"), TestContext.Current.CancellationToken);
        int section = skill.IndexOf("## Verify pipeline", StringComparison.Ordinal);
        Assert.True(section >= 0, "SKILL.md has no Verify pipeline section");
        int next = skill.IndexOf("\n## ", section + 1, StringComparison.Ordinal);

        string body = skill[section..next];
        Assert.Contains("Stated limit (Z67)", body, StringComparison.Ordinal);
        Assert.Contains("building a repository runs its build scripts as the user", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_spec_fold_states_the_limit_in_its_verify_pipeline_sectionAsync()
    {
        string spec = await File.ReadAllTextAsync(Path.Combine(Root(), "docs", "spec", "opencode-2-runtime.md"), TestContext.Current.CancellationToken);
        int section = spec.IndexOf("### 16.7 The verify pipeline", StringComparison.Ordinal);
        Assert.True(section >= 0, "the spec has no 16.7");
        int next = spec.IndexOf("\n### ", section + 1, StringComparison.Ordinal);

        string body = spec[section..next];
        Assert.Contains("**Z67**", body, StringComparison.Ordinal);
        Assert.Contains("building a repository runs its build scripts as the user", body, StringComparison.Ordinal);
        Assert.Contains("*(slice 4)*", body[body.IndexOf("**Z67**", StringComparison.Ordinal)..], StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_reader_names_the_limit_where_it_runs_a_stepAsync()
    {
        string source = await File.ReadAllTextAsync(Path.Combine(Root(), "skills", "lean-worker", "launcher", "VerifyCommand.cs"), TestContext.Current.CancellationToken);

        Assert.Contains("Z67", source, StringComparison.Ordinal);
        Assert.Contains("build scripts as the user", source, StringComparison.Ordinal);
    }
}
