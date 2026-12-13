using System.Runtime.Versioning;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// Spec row Z61 (epic #326, slice 4): the effective pipeline is the stacks' required set, the operator's additions and
/// the repository's steps; a repository adds, only the operator waives (with a reason); an unknown stack, preset or
/// parameter refuses (exit 2). The reader refuses a repository without a config and a pipeline without a step; a launch
/// of a repository with an empty pipeline has no gate (as today).
/// </summary>
[Collection("launcher-process-state")]
[UnsupportedOSPlatform("windows")]
public sealed class VerifyRowsZ61Tests : IDisposable
{
    private const string Haiku = "\"" + RepoRig.Haiku + "\"";

    private readonly RepoRig _rig = RepoRig.CreateAsync().GetAwaiter().GetResult();

    public void Dispose() => _rig.Dispose();

    private async Task<RepoConfig> ConfigAsync(string body)
    {
        _rig.WriteDoc(body);
        return await _rig.ReadAsync() ?? throw new InvalidOperationException("no config");
    }

    // ---- the set: stacks + operator + repository

    [Fact]
    public async Task A_stack_gives_its_required_set_and_not_its_optional_presetsAsync()
    {
        RepoConfig dotnet = await ConfigAsync("\"verify\": {\"stacks\": [\"dotnet\"]}");
        Assert.Equal(["dotnet-build", "dotnet-test", "dotnet-format"], dotnet.PipelineSteps());

        RepoConfig rust = await ConfigAsync("\"verify\": {\"stacks\": [\"rust\"]}");
        Assert.Equal(["rust-fmt", "rust-clippy", "rust-test"], rust.PipelineSteps());
        Assert.DoesNotContain("rust-deny", rust.PipelineSteps(), StringComparer.Ordinal);
    }

    [Fact]
    public async Task Two_stacks_give_the_union_of_their_required_setsAsync()
    {
        RepoConfig config = await ConfigAsync("\"verify\": {\"stacks\": [\"dotnet\", \"rust\"]}");

        Assert.Equal(["dotnet-build", "dotnet-test", "dotnet-format", "rust-fmt", "rust-clippy", "rust-test"], config.PipelineSteps());
    }

    [Fact]
    public async Task A_repository_adds_a_preset_step_to_the_stacks_set_onceAsync()
    {
        RepoConfig config = await ConfigAsync("\"verify\": {\"stacks\": [\"rust\"], \"steps\": [{\"preset\": \"rust-deny\"}, {\"preset\": \"rust-fmt\"}]}");

        Assert.Equal(["rust-fmt", "rust-clippy", "rust-test", "rust-deny"], config.PipelineSteps());
    }

    [Fact]
    public async Task A_repository_with_steps_and_no_stack_has_just_its_stepsAsync()
    {
        _rig.WriteDoc("\"verify\": {\"steps\": [{\"preset\": \"dotnet-build\"}, {\"name\": \"lint\", \"command\": [\"make\", \"lint\"]}]}");
        RepoConfig config = await _rig.ReadUncheckedAsync();

        Assert.Equal(["dotnet-build", "lint"], config.PipelineSteps());
    }

    [Fact]
    public async Task The_operators_override_and_machine_default_add_steps_to_the_repositorysAsync()
    {
        _rig.WriteDoc("\"verify\": {\"stacks\": [\"dotnet\"]}");
        await _rig.RegisterAsync(
            overrideJson: "{\"verify\": {\"steps\": [{\"preset\": \"rust-deny\"}]}}",
            defaultsJson: "{\"verify\": {\"steps\": [{\"preset\": \"rust-fmt\"}]}}");

        RepoConfig config = await _rig.ReadAsync() ?? throw new InvalidOperationException();

        Assert.Equal(["dotnet-build", "dotnet-format", "dotnet-test", "rust-deny", "rust-fmt"], config.PipelineSteps().Order(StringComparer.Ordinal), StringComparer.Ordinal);
        Assert.Equal(["dotnet-build", "dotnet-test", "dotnet-format"], config.PipelineSteps().Take(3), StringComparer.Ordinal);
    }

    // ---- a repository adds; only the operator waives, with a reason

    [Fact]
    public async Task The_operator_waives_a_step_and_the_pipeline_loses_itAsync()
    {
        _rig.WriteDoc("\"verify\": {\"stacks\": [\"dotnet\"]}");
        await _rig.RegisterAsync(overrideJson: "{\"verify\": {\"waive\": [{\"step\": \"dotnet-format\", \"reason\": \"formatting is a separate job here\"}]}}");

        RepoConfig config = await _rig.ReadAsync() ?? throw new InvalidOperationException();

        Assert.Equal(["dotnet-build", "dotnet-test"], config.PipelineSteps());
        Assert.DoesNotContain("Bash(dotnet format:*)", config.ImpliedPatterns(), StringComparer.Ordinal);
    }

    [Fact]
    public async Task The_machine_wide_default_waives_tooAsync()
    {
        _rig.WriteDoc("\"verify\": {\"stacks\": [\"rust\"]}");
        await _rig.RegisterAsync(defaultsJson: "{\"verify\": {\"waive\": [{\"step\": \"rust-clippy\", \"reason\": \"slow\"}]}}");

        RepoConfig config = await _rig.ReadAsync() ?? throw new InvalidOperationException();

        Assert.Equal(["rust-fmt", "rust-test"], config.PipelineSteps());
    }

    [Fact]
    public async Task A_repository_cannot_waive_a_step_whatever_it_writesAsync()
    {
        LaunchException ex = await _rig.RefusedAsync(RepoRig.Doc("\"verify\": {\"stacks\": [\"dotnet\"], \"waive\": [{\"step\": \"dotnet-format\", \"reason\": \"no\"}]}"));

        Assert.Contains("waive", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_waiver_without_a_reason_refusesAsync()
    {
        _rig.WriteDoc("\"verify\": {\"stacks\": [\"dotnet\"]}");
        await _rig.RegisterAsync(overrideJson: "{\"verify\": {\"waive\": [{\"step\": \"dotnet-format\"}]}}");

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await _rig.ReadAsync());

        Assert.Contains("reason", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_repository_step_cannot_remove_what_a_stack_requiresAsync()
    {
        // a repository "adding" the same preset with other tiers only changes the step, it never drops it from the set
        RepoConfig config = await ConfigAsync("\"verify\": {\"stacks\": [\"dotnet\"], \"steps\": [{\"preset\": \"dotnet-test\", \"tiers\": [\"full\"]}]}");

        Assert.Contains("dotnet-test", config.PipelineSteps(), StringComparer.Ordinal);
    }

    // ---- unknown stack, preset, parameter refuse

    [Theory]
    [InlineData("\"verify\": {\"stacks\": [\"go\"]}", "unknown stack")]
    [InlineData("\"verify\": {\"steps\": [{\"preset\": \"go-vet\"}]}", "unknown preset")]
    [InlineData("\"verify\": {\"bogus\": true}", "bogus")]
    [InlineData("\"verify\": {\"steps\": [{\"preset\": \"dotnet-build\", \"bogus\": true}]}", "bogus")]
    [InlineData("\"verify\": {\"steps\": [{\"preset\": \"dotnet-build\", \"command\": [\"x\"]}]}", "command")]
    [InlineData("\"verify\": {\"steps\": [{\"preset\": \"dotnet-build\", \"affected\": true}]}", "no affected-only form")]
    [InlineData("\"verify\": {\"steps\": [{\"preset\": \"rust-deny\", \"tiers\": [\"fast\"]}]}", "runs only in")]
    [InlineData("\"verify\": {\"steps\": [{\"preset\": \"dotnet-build\", \"tiers\": [\"nightly\"]}]}", "fast or full")]
    [InlineData("\"verify\": {\"steps\": [{\"preset\": \"dotnet-build\"}, {\"preset\": \"dotnet-build\"}]}", "repeats")]
    [InlineData("\"verify\": {\"steps\": [{\"name\": \"lint\"}]}", "preset or a command")]
    [InlineData("\"verify\": {\"units\": {\"no-such\": {\"a/**\": [\"x\"]}}}", "unknown preset")]
    public async Task An_unknown_stack_preset_or_parameter_refuses_exit_2Async(string body, string wording)
    {
        LaunchException ex = await _rig.RefusedAsync(RepoRig.Doc(body));

        Assert.Contains(wording, ex.Message, StringComparison.Ordinal);
        Assert.Equal(2, Program.LaunchFailedExitCode);
    }

    [Fact]
    public async Task An_operator_section_with_an_unknown_stack_or_preset_refuses_tooAsync()
    {
        _rig.WriteDoc("\"verify\": {\"stacks\": [\"dotnet\"]}");
        await _rig.RegisterAsync(overrideJson: "{\"verify\": {\"steps\": [{\"preset\": \"go-vet\"}]}}");

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await _rig.ReadAsync());

        Assert.Contains("go-vet", ex.Message, StringComparison.Ordinal);
    }

    // ---- the reader and the launch over an absent or empty pipeline

    [Fact]
    public async Task Verify_without_a_repository_config_refuses_exit_2Async()
    {
        using VerifyPipelineRig rig = await VerifyPipelineRig.CreateAsync();

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await rig.VerbAsync("--tier", "fast"));

        Assert.True(Program.IsLaunchFailure(ex));
        Assert.Contains("no pipeline to verify", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("fast")]
    [InlineData("full")]
    public async Task Verify_with_an_empty_effective_pipeline_refuses_exit_2_and_runs_nothingAsync(string tier)
    {
        using VerifyPipelineRig rig = await VerifyPipelineRig.CreateAsync();
        RepoConfig config = await rig.ReadAsync("\"verify\": {\"stacks\": []}");

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await rig.RunAsync(config, tier));

        Assert.True(Program.IsLaunchFailure(ex));
        Assert.Contains("effective pipeline is empty", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_pipeline_the_operator_waived_down_to_nothing_refuses_the_readerAsync()
    {
        using VerifyPipelineRig rig = await VerifyPipelineRig.CreateAsync();
        rig.Rig.WriteDoc("\"verify\": {\"stacks\": [\"probe\"]}");
        await rig.Rig.RegisterAsync(overrideJson: "{\"verify\": {\"waive\": [{\"step\": \"probe-test\", \"reason\": \"r\"}, {\"step\": \"probe-fmt\", \"reason\": \"r\"}]}}");
        RepoConfig config = await RepoConfig.ReadAsync(rig.Repo, rig.Rig.Roles, rig.Presets, rig.Registry()) ?? throw new InvalidOperationException();

        Assert.Empty(config.PipelineSteps());
        _ = await Assert.ThrowsAsync<LaunchException>(async () => await rig.RunAsync(config, "fast"));
    }

    [Fact]
    public async Task The_verb_with_a_wrong_or_missing_tier_refusesAsync()
    {
        using VerifyPipelineRig rig = await VerifyPipelineRig.CreateAsync();
        _ = await rig.ReadAsync("\"verify\": {\"stacks\": [\"probe\"]}");

        _ = await Assert.ThrowsAsync<LaunchException>(async () => await rig.VerbAsync());
        _ = await Assert.ThrowsAsync<LaunchException>(async () => await rig.VerbAsync("--tier", "nightly"));
    }

    [Fact]
    public async Task A_repository_with_an_empty_pipeline_has_no_gate_and_one_with_steps_has_the_verify_gateAsync()
    {
        _rig.WriteDoc("\"roles\": {\"code\": {\"chain\": [" + Haiku + "]}}");
        LaunchConfig empty = new();
        await empty.ReadAsync(Options.Parse(["--task", "x"]), _rig.Repo, []);
        Assert.True(empty.Active);
        Assert.Null(empty.VerifyGate(_rig.Repo, ".lean-worker"));

        _rig.WriteDoc("\"verify\": {\"stacks\": [\"dotnet\"]}");
        LaunchConfig steps = new();
        await steps.ReadAsync(Options.Parse(["--task", "x"]), _rig.Repo, []);
        Assert.Equal("verify", steps.VerifyGate(_rig.Repo, ".lean-worker")!.Name);
    }

    [Fact]
    public async Task A_launch_of_a_repository_with_an_empty_pipeline_runs_no_gateAsync()
    {
        _rig.WriteDoc("\"roles\": {\"code\": {\"chain\": [" + Haiku + "]}}");

        (int code, string stdout) = await _rig.LaunchAsync();

        Assert.Equal(0, code);
        Assert.Null(RunAsyncGolden.Summary(RunAsyncGolden.RunDirFrom(stdout))["gate"]);
    }

    [Fact]
    public async Task A_gate_max_rounds_with_an_empty_pipeline_refuses_in_a_repositoryAsync()
    {
        _rig.WriteDoc("\"roles\": {\"code\": {\"chain\": [" + Haiku + "]}}");

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await _rig.LaunchAsync(configure: o => o.GateMaxRounds = 3));

        Assert.Contains("--gate-max-rounds", ex.Message, StringComparison.Ordinal);
        Assert.Contains("pipeline is empty", ex.Message, StringComparison.Ordinal);
    }
}
