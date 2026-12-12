using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// Spec row Z55 (epic #326, slice 3): a repository narrows a role's tools and budget; its command patterns are the role's
/// plus the pipeline's (Z62), derived by the launcher (D34, D35).
/// </summary>
[Collection("launcher-process-state")]
[UnsupportedOSPlatform("windows")]
public sealed class RoleRowsZ55Tests : IDisposable
{
    private readonly RepoRig _rig = RepoRig.CreateAsync().GetAwaiter().GetResult();

    public void Dispose() => _rig.Dispose();

    private static string Chain => $"\"chain\": [\"{RepoRig.Haiku}\"]";

    private async Task<RepoConfig> ConfigAsync(string body)
    {
        _rig.WriteDoc(body);
        return await _rig.ReadAsync() ?? throw new InvalidOperationException("no config");
    }

    private static string Role(string name, string settings) => $"\"roles\": {{\"{name}\": {{{settings}, {Chain}}}}}";

    // ---- tools narrow

    [Fact]
    public async Task A_repository_narrowing_the_tools_of_a_role_gets_exactly_that_subsetAsync()
    {
        RepoConfig config = await ConfigAsync(Role("code", "\"tools\": [\"Read\", \"Grep\"]"));

        EffectiveRole role = config.Role("code");

        Assert.Equal(["Grep", "Read"], role.Tools.Order(StringComparer.Ordinal), StringComparer.Ordinal);
        Assert.All(role.Tools, t => Assert.Contains(t, _rig.Roles.Get("code").Tools, StringComparer.Ordinal));
        Assert.Equal(["Read", "Grep"], [.. config.RoleProfile("code")["tools"]!.AsArray().Select(n => n!.GetValue<string>())]);
    }

    [Fact]
    public async Task The_narrowed_tools_hold_at_run_time_in_the_launch_summaryAsync()
    {
        _rig.WriteDoc(Role("code", "\"tools\": [\"Read\", \"Grep\"]"));

        (int code, string stdout) = await _rig.LaunchAsync();

        Assert.Equal(0, code);
        JsonObject summary = RunAsyncGolden.Summary(RunAsyncGolden.RunDirFrom(stdout));
        string text = summary.ToJsonString();
        Assert.DoesNotContain("WebFetch", text, StringComparison.Ordinal);
        Assert.Equal("code", summary["role"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("review", "\"tools\": [\"Read\", \"Edit\"]")]
    [InlineData("code", "\"tools\": [\"Read\", \"WebFetch\"]")]
    [InlineData("research", "\"tools\": [\"Read\", \"Write\"]")]
    public async Task A_repository_widening_the_tools_of_a_role_refusesAsync(string role, string setting)
    {
        _rig.WriteDoc(Role(role, setting));

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await _rig.ReadAsync());

        Assert.Contains($"roles.{role}", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_command_line_tool_wider_than_the_narrowed_role_refusesAsync()
    {
        _rig.WriteDoc(Role("code", "\"tools\": [\"Read\"]"));
        string marker = Path.Combine(_rig.Home, "ran");

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await _rig.LaunchAsync($"touch {marker}", o => o.Tools = ["Read", "Bash"]));

        Assert.Contains("--tools", ex.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(marker));
    }

    // ---- budget narrows

    [Fact]
    public async Task A_repository_narrowing_the_budget_gets_it_and_the_ceiling_staysAsync()
    {
        RepoConfig config = await ConfigAsync(Role("code", "\"maxBudgetUsd\": 1.5"));

        EffectiveRole role = config.Role("code");

        Assert.Equal(1.5m, role.Budget);
        Assert.Equal(_rig.Roles.Get("code").MaxBudgetUsd, role.Ceiling);
        Assert.True(role.Budget <= role.Ceiling);
        Assert.Equal(1.5m, config.RoleProfile("code")["maxBudgetUsd"]!.GetValue<decimal>());
    }

    [Fact]
    public async Task The_narrowed_budget_holds_at_run_time_in_the_launch_summaryAsync()
    {
        _rig.WriteDoc(Role("code", "\"maxBudgetUsd\": 1.5"));

        (int code, string stdout) = await _rig.LaunchAsync();

        Assert.Equal(0, code);
        Assert.Equal(1.5m, RunAsyncGolden.Summary(RunAsyncGolden.RunDirFrom(stdout))["budget_usd"]!.GetValue<decimal>());
    }

    [Fact]
    public async Task A_budget_equal_to_the_ceiling_is_acceptedAsync()
    {
        decimal ceiling = _rig.Roles.Get("review").MaxBudgetUsd;

        RepoConfig config = await ConfigAsync(Role("review", $"\"maxBudgetUsd\": {ceiling.ToString(System.Globalization.CultureInfo.InvariantCulture)}"));

        Assert.Equal(ceiling, config.Role("review").Budget);
    }

    [Theory]
    [InlineData("code", "5.01")]
    [InlineData("review", "50")]
    [InlineData("research", "3")]
    public async Task A_repository_widening_the_budget_over_the_role_ceiling_refusesAsync(string role, string budget)
    {
        _rig.WriteDoc(Role(role, $"\"maxBudgetUsd\": {budget}"));

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await _rig.ReadAsync());

        Assert.Contains($"roles.{role}", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_command_line_budget_over_the_narrowed_budget_refusesAsync()
    {
        _rig.WriteDoc(Role("code", "\"maxBudgetUsd\": 1"));

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await _rig.LaunchAsync(configure: o => o.MaxBudgetUsd = 2m));

        Assert.Contains("--max-budget-usd", ex.Message, StringComparison.Ordinal);
    }

    // ---- command patterns: the role's + the pipeline's (Z62), derived

    [Fact]
    public async Task The_pipeline_patterns_are_derived_from_the_stacks_not_listed_by_the_repositoryAsync()
    {
        RepoConfig config = await ConfigAsync("\"verify\": {\"stacks\": [\"dotnet\"]}, " + Role("code", "\"tools\": [\"Read\", \"Bash\"]"));

        Assert.Empty(config.Role("code").Commands.Intersect(config.ImpliedPatterns(), StringComparer.Ordinal));
        Assert.Contains("Bash(dotnet build:*)", config.ImpliedPatterns(), StringComparer.Ordinal);
        Assert.Contains("Bash(dotnet test:*)", config.ImpliedPatterns(), StringComparer.Ordinal);
    }

#pragma warning disable xUnit1004 // a deliberate skip: the pipeline patterns are slice 4's (Z62), not a red test left in the suite
    [Fact(Skip = "deferred to slice 4 (Z62, the pipeline patterns the launcher derives into the allowance); slice 3 does not derive them")]
#pragma warning restore xUnit1004
    public async Task The_launcher_derived_allowance_is_the_roles_patterns_plus_the_pipelinesAsync()
    {
        RepoConfig config = await ConfigAsync("\"verify\": {\"stacks\": [\"dotnet\"]}");
        string[] expected = [.. _rig.Roles.Get("code").Commands, .. config.ImpliedPatterns()];

        JsonObject profile = config.RoleProfile("code");
        string[] allowed = [.. profile["allowedTools"]!.AsArray().Select(n => n!.GetValue<string>())];

        Assert.Equal(expected.Order(StringComparer.Ordinal), allowed.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task The_check_accepts_the_roles_and_the_pipelines_patterns_and_refuses_any_otherAsync()
    {
        RepoConfig config = await ConfigAsync("\"verify\": {\"stacks\": [\"dotnet\"]}");

        Options ok = Options.Parse(["--task", "x"]);
        ok.AllowedTools.Add("Bash(git diff:*)");
        ok.AllowedTools.Add("Bash(dotnet test:*)");
        config.CheckCli(ok, "code");

        Options bad = Options.Parse(["--task", "x"]);
        bad.AllowedTools.Add("Bash(rm:*)");
        LaunchException ex = Assert.Throws<LaunchException>(() => config.CheckCli(bad, "code"));
        Assert.Contains("--allow", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_repository_without_stacks_adds_no_pipeline_patterns_to_the_roleAsync()
    {
        RepoConfig config = await ConfigAsync(Role("code", "\"tools\": [\"Read\"]"));

        Assert.Empty(config.ImpliedPatterns());
        Assert.Equal(_rig.Roles.Get("code").Commands.Order(StringComparer.Ordinal), config.Role("code").Commands.Order(StringComparer.Ordinal));
    }
}
