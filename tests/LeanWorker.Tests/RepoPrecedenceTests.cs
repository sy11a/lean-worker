using System.Runtime.Versioning;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// Z10, Z11, Z12 (D28): the two orders. Lookup: the first tier that sets a value wins (command line, the operator's override
/// for the repository, the repository's file, the operator's machine-wide default, the built-in). Authority: no tier loosens
/// the tier above it (a number is the minimum, a list a subset, a chain a sub-chain, an enum the stricter value); the command
/// line is a lookup tier, not an authority (five refusals in an adopting repository, none in one without the file).
/// </summary>
[Collection("launcher-process-state")]
[UnsupportedOSPlatform("windows")]
public sealed class RepoPrecedenceTests : IDisposable
{
    private readonly RepoRig _rig = RepoRig.CreateAsync().GetAwaiter().GetResult();

    public void Dispose() => _rig.Dispose();

    private static string Role(string body, string role = "code") => $"{{\"roles\": {{\"{role}\": {{{body}}}}}}}";

    private async Task<LaunchException> RefusedWithAsync(string? machine, string? over, string fileBody)
    {
        await _rig.RegisterAsync(overrideJson: over, defaultsJson: machine);
        _rig.WriteDoc(fileBody);
        return await Assert.ThrowsAsync<LaunchException>(async () => await _rig.ReadAsync());
    }

    private async Task<RepoConfig> HonouredWithAsync(string? machine, string? over, string fileBody)
    {
        await _rig.RegisterAsync(overrideJson: over, defaultsJson: machine);
        return await _rig.HonouredAsync(fileBody);
    }

    // ---- Z10 lookup

    [Fact]
    public async Task Lookup_takes_the_first_tier_that_sets_the_value_override_then_repository_then_machineAsync()
    {
        string machine = Role("\"effort\": \"low\", \"family\": \"anthropic\"");

        RepoConfig onlyMachine = await HonouredWithAsync(machine, over: null, "\"worktree\": {\"default\": \"task\"}");
        Assert.Equal("low", onlyMachine.Role("code").Effort);
        Assert.Equal("anthropic", onlyMachine.Role("code").Family);

        RepoConfig repo = await HonouredWithAsync(machine, over: null, "\"roles\": {\"code\": {\"effort\": \"high\"}}");
        Assert.Equal("high", repo.Role("code").Effort);
        Assert.Equal("anthropic", repo.Role("code").Family);

        RepoConfig over = await HonouredWithAsync(machine, Role("\"effort\": \"medium\""), "\"roles\": {\"code\": {\"effort\": \"high\"}}");
        Assert.Equal("medium", over.Role("code").Effort);
        Assert.Equal("anthropic", over.Role("code").Family);
    }

    [Fact]
    public async Task Lookup_of_the_stacks_goes_override_repository_machine_and_none_is_none_stacksAsync()
    {
        const string machine = "{\"verify\": {\"stacks\": [\"dotnet\"]}}";

        Assert.Equal(["dotnet"], (await HonouredWithAsync(machine, over: null, "\"worktree\": {\"default\": \"task\"}")).Stacks());
        Assert.Equal(["rust"], (await HonouredWithAsync(machine, over: null, "\"verify\": {\"stacks\": [\"rust\"]}")).Stacks());
        Assert.Equal(["rust"], (await HonouredWithAsync(machine, "{\"verify\": {\"stacks\": [\"rust\"]}}", "\"verify\": {\"stacks\": [\"dotnet\"]}")).Stacks());
        Assert.Empty((await HonouredWithAsync(machine: null, over: null, "\"worktree\": {\"default\": \"task\"}")).Stacks());
    }

    [Fact]
    public async Task The_built_in_tier_is_the_role_table_and_a_role_the_file_does_not_name_is_unchangedAsync()
    {
        RepoConfig config = await _rig.HonouredAsync("\"roles\": {\"code\": {\"effort\": \"low\"}}");

        EffectiveRole review = config.Role("review");

        Assert.Equal(["Read", "Glob", "Grep", "Bash"], review.Tools);
        Assert.Equal("dontAsk", review.PermissionMode);
        Assert.Null(review.Budget);
        Assert.Equal(3m, review.Ceiling);
        Assert.Null(review.Chain);
        Assert.Null(review.Effort);
    }

    // ---- Z11 authority

    [Fact]
    public async Task A_number_is_the_minimum_of_the_tiers_and_a_file_over_the_tier_above_refusesAsync()
    {
        LaunchException repoOver = await RefusedWithAsync(machine: null, Role("\"maxBudgetUsd\": 3"), "\"roles\": {\"code\": {\"maxBudgetUsd\": 4}}");
        Assert.Contains("roles.code.maxBudgetUsd is 4, over the 3 the tiers above allow", repoOver.Message, StringComparison.Ordinal);

        LaunchException overOver = await RefusedWithAsync(Role("\"maxBudgetUsd\": 2"), Role("\"maxBudgetUsd\": 3"), "\"worktree\": {\"default\": \"task\"}");
        Assert.Contains("roles.code.maxBudgetUsd is 3, over the 2", overOver.Message, StringComparison.Ordinal);

        RepoConfig under = await HonouredWithAsync(Role("\"maxBudgetUsd\": 4"), Role("\"maxBudgetUsd\": 3"), "\"roles\": {\"code\": {\"maxBudgetUsd\": 2}}");
        Assert.Equal(2m, under.Role("code").Budget);

        RepoConfig same = await HonouredWithAsync(Role("\"maxBudgetUsd\": 4"), Role("\"maxBudgetUsd\": 3"), "\"roles\": {\"code\": {\"maxBudgetUsd\": 3}}");
        Assert.Equal(3m, same.Role("code").Budget);

        RepoConfig inherits = await HonouredWithAsync(Role("\"maxBudgetUsd\": 4"), over: null, "\"roles\": {\"code\": {\"effort\": \"low\"}}");
        Assert.Equal(4m, inherits.Role("code").Budget);
    }

    [Fact]
    public async Task A_list_is_a_subset_of_the_tiers_above_toolsAsync()
    {
        LaunchException wider = await RefusedWithAsync(machine: null, Role("\"tools\": [\"Read\", \"Grep\"]"), "\"roles\": {\"code\": {\"tools\": [\"Read\", \"Edit\"]}}");
        Assert.Contains("roles.code.tools names \"Edit\"", wider.Message, StringComparison.Ordinal);

        LaunchException builtin = await RefusedWithAsync(machine: null, over: null, "\"roles\": {\"review\": {\"tools\": [\"Read\", \"Edit\"]}}");
        Assert.Contains("roles.review.tools names \"Edit\"", builtin.Message, StringComparison.Ordinal);

        LaunchException overWider = await RefusedWithAsync(Role("\"tools\": [\"Read\"]"), Role("\"tools\": [\"Read\", \"Grep\"]"), "\"worktree\": {\"default\": \"task\"}");
        Assert.Contains("roles.code.tools names \"Grep\"", overWider.Message, StringComparison.Ordinal);

        RepoConfig narrower = await HonouredWithAsync(machine: null, Role("\"tools\": [\"Read\", \"Grep\"]"), "\"roles\": {\"code\": {\"tools\": [\"grep\"]}}");
        Assert.Equal(["grep"], narrower.Role("code").Tools);
    }

    [Fact]
    public async Task A_chain_is_a_sub_chain_of_the_models_the_tiers_above_allowAsync()
    {
        string over = Role($"\"chain\": [\"{RepoRig.Haiku}\", \"{RepoRig.Sonnet99}\"]");

        LaunchException extra = await RefusedWithAsync(machine: null, over, $"\"roles\": {{\"code\": {{\"chain\": [\"{RepoRig.Haiku}\", \"anthropic/claude-other-1\"]}}}}");
        Assert.Contains("roles.code.chain names \"anthropic/claude-other-1\"", extra.Message, StringComparison.Ordinal);

        RepoConfig sub = await HonouredWithAsync(machine: null, over, $"\"roles\": {{\"code\": {{\"chain\": [\"{RepoRig.Sonnet99}\"]}}}}");
        Assert.Equal([new ChainEntry(Runtime: null, Model: RepoRig.Sonnet99)], sub.Role("code").Chain);

        RepoConfig free = await HonouredWithAsync(machine: null, over: null, $"\"roles\": {{\"code\": {{\"chain\": [\"{RepoRig.Haiku}\", \"anthropic/claude-other-1\"]}}}}");
        Assert.Equal(2, free.Role("code").Chain!.Count);
    }

    [Fact]
    public async Task An_enum_takes_the_stricter_value_permission_mode_cross_family_and_rounds_of_a_major_reviewAsync()
    {
        LaunchException mode = await RefusedWithAsync(Role("\"permissionMode\": \"dontAsk\""), Role("\"permissionMode\": \"auto\""), "\"worktree\": {\"default\": \"task\"}");
        Assert.Contains("permissionMode auto is looser than dontAsk", mode.Message, StringComparison.Ordinal);

        RepoConfig stricter = await HonouredWithAsync(Role("\"permissionMode\": \"dontAsk\""), Role("\"permissionMode\": \"plan\""), "\"worktree\": {\"default\": \"task\"}");
        Assert.Equal("plan", stricter.Role("code").PermissionMode);

        RepoConfig keeps = await HonouredWithAsync(Role("\"permissionMode\": \"dontAsk\""), over: null, "\"worktree\": {\"default\": \"task\"}");
        Assert.Equal("dontAsk", keeps.Role("code").PermissionMode);

        LaunchException cross = await RefusedWithAsync("{\"review\": {\"crossFamily\": true}}", over: null, "\"review\": {\"crossFamily\": false}");
        Assert.Contains("review.crossFamily is false, but the operator requires it", cross.Message, StringComparison.Ordinal);
        _ = await HonouredWithAsync("{\"review\": {\"crossFamily\": true}}", over: null, "\"review\": {\"crossFamily\": true}");
        _ = await HonouredWithAsync("{\"review\": {\"crossFamily\": false}}", over: null, "\"review\": {\"crossFamily\": true}");

        LaunchException rounds = await RefusedWithAsync(machine: null, "{\"review\": {\"rounds\": {\"major\": 1}}}", "\"review\": {\"rounds\": {\"major\": 2}}");
        Assert.Contains("review.rounds.major is 2, over the 1 the operator allows", rounds.Message, StringComparison.Ordinal);
        _ = await HonouredWithAsync(machine: null, "{\"review\": {\"rounds\": {\"major\": 2}}}", "\"review\": {\"rounds\": {\"major\": 2}}");
        _ = await HonouredWithAsync(machine: null, "{\"review\": {\"rounds\": {\"major\": 3}}}", "\"review\": {\"rounds\": {\"major\": 1}}");
    }

    [Fact]
    public async Task No_tier_below_the_operator_widens_the_built_in_not_even_the_operators_own_overrideAsync()
    {
        LaunchException budget = await RefusedWithAsync(machine: null, Role("\"maxBudgetUsd\": 6"), "\"worktree\": {\"default\": \"task\"}");
        Assert.Contains("roles.code.maxBudgetUsd is 6, over the 5 the tiers above allow", budget.Message, StringComparison.Ordinal);

        LaunchException mode = await RefusedWithAsync(machine: null, Role("\"permissionMode\": \"bypassPermissions\""), "\"worktree\": {\"default\": \"task\"}");
        Assert.Contains("permissionMode bypassPermissions is looser than acceptEdits", mode.Message, StringComparison.Ordinal);

        LaunchException tools = await RefusedWithAsync(machine: null, Role("\"tools\": [\"Read\", \"WebFetch\"]"), "\"worktree\": {\"default\": \"task\"}");
        Assert.Contains("roles.code.tools names \"WebFetch\"", tools.Message, StringComparison.Ordinal);

        LaunchException file = await RefusedWithAsync(machine: null, over: null, "\"roles\": {\"code\": {\"tools\": [\"Read\", \"WebFetch\"]}}");
        Assert.Contains("roles.code.tools names \"WebFetch\"", file.Message, StringComparison.Ordinal);
    }

    // ---- Z12 the command line

    [Fact]
    public async Task A_budget_over_the_ceiling_refuses_and_one_under_it_is_a_lookup_tier_that_winsAsync()
    {
        RepoConfig plain = await _rig.HonouredAsync("\"worktree\": {\"default\": \"task\"}");
        RepoConfig narrowed = await HonouredWithAsync(machine: null, over: null, "\"roles\": {\"code\": {\"maxBudgetUsd\": 2}}");

        LaunchException over = Assert.Throws<LaunchException>(() => plain.CheckCli(RepoRig.Cli(budget: 5.01m), "code"));
        Assert.Contains("--max-budget-usd 5.01 is over the ceiling 5", over.Message, StringComparison.Ordinal);
        LaunchException file = Assert.Throws<LaunchException>(() => narrowed.CheckCli(RepoRig.Cli(budget: 3m), "code"));
        Assert.Contains("over the ceiling 2", file.Message, StringComparison.Ordinal);

        plain.CheckCli(RepoRig.Cli(budget: 5m), "code");
        narrowed.CheckCli(RepoRig.Cli(budget: 2m), "code");
        narrowed.CheckCli(RepoRig.Cli(budget: 0.1m), "code");
    }

    [Fact]
    public async Task An_allow_the_effective_allowlist_lacks_refuses_one_it_has_is_allowedAsync()
    {
        RepoConfig plain = await _rig.HonouredAsync("\"worktree\": {\"default\": \"task\"}");

        LaunchException lacks = Assert.Throws<LaunchException>(() => plain.CheckCli(RepoRig.Cli(allow: ["Bash(git diff:*)", "Bash(rm:*)"]), "code"));
        Assert.Contains("--allow \"Bash(rm:*)\" is not in the effective allowlist", lacks.Message, StringComparison.Ordinal);
        _ = Assert.Throws<LaunchException>(() => plain.CheckCli(RepoRig.Cli(allow: ["Bash(git diff:* )"]), "code"));
        _ = Assert.Throws<LaunchException>(() => plain.CheckCli(RepoRig.Cli(allow: ["Bash(dotnet build:*)"]), "code"));

        plain.CheckCli(RepoRig.Cli(allow: ["Bash(git diff:*)", "Bash(git log:*)"]), "code");
    }

    [Fact]
    public async Task The_pipelines_implied_patterns_and_a_pinned_explicit_pattern_are_in_the_allowlist_toAsync()
    {
        RepoConfig stacks = await _rig.HonouredAsync("\"verify\": {\"stacks\": [\"dotnet\"]}");
        stacks.CheckCli(RepoRig.Cli(allow: ["Bash(dotnet build:*)", "Bash(dotnet test:*)"]), "code");
        _ = Assert.Throws<LaunchException>(() => stacks.CheckCli(RepoRig.Cli(allow: ["Bash(cargo test:*)"]), "code"));

        _rig.WriteDoc("\"roles\": {\"code\": {\"commands\": [\"Bash(make:*)\"]}}");
        RepoConfig pending = await _rig.ReadUncheckedAsync();
        await _rig.RegisterAsync(digest: pending.CodeDigest);
        RepoConfig pinned = await _rig.ReadAsync() ?? throw new InvalidOperationException("no config");

        pinned.CheckCli(RepoRig.Cli(allow: ["Bash(make:*)"]), "code");
        _ = Assert.Throws<LaunchException>(() => pinned.CheckCli(RepoRig.Cli(allow: ["Bash(make install:*)"]), "code"));
    }

    [Fact]
    public async Task Tools_wider_than_the_roles_refuse_and_a_subset_is_allowedAsync()
    {
        RepoConfig config = await _rig.HonouredAsync("\"worktree\": {\"default\": \"task\"}");

        LaunchException wider = Assert.Throws<LaunchException>(() => config.CheckCli(RepoRig.Cli(tools: ["Read", "Edit"]), "review"));
        Assert.Contains("--tools names Edit, wider than the tools of role review", wider.Message, StringComparison.Ordinal);
        _ = Assert.Throws<LaunchException>(() => config.CheckCli(RepoRig.Cli(tools: ["WebFetch"]), "code"));

        config.CheckCli(RepoRig.Cli(tools: ["Read", "Glob"]), "review");
        config.CheckCli(RepoRig.Cli(tools: ["Read", "Edit", "Write", "Glob", "Grep", "Bash"]), "code");
        config.CheckCli(RepoRig.Cli(), "review");
    }

    [Fact]
    public async Task Bypass_permissions_and_a_mode_looser_than_the_roles_refuse_a_stricter_one_is_allowedAsync()
    {
        RepoConfig config = await _rig.HonouredAsync("\"worktree\": {\"default\": \"task\"}");

        LaunchException bypass = Assert.Throws<LaunchException>(() => config.CheckCli(RepoRig.Cli(mode: "bypassPermissions"), "code"));
        Assert.Contains("bypassPermissions is refused in a repository that configures roles", bypass.Message, StringComparison.Ordinal);
        LaunchException looser = Assert.Throws<LaunchException>(() => config.CheckCli(RepoRig.Cli(mode: "auto"), "code"));
        Assert.Contains("--permission-mode auto is looser than acceptEdits", looser.Message, StringComparison.Ordinal);
        _ = Assert.Throws<LaunchException>(() => config.CheckCli(RepoRig.Cli(mode: "acceptEdits"), "review"));

        config.CheckCli(RepoRig.Cli(mode: "plan"), "code");
        config.CheckCli(RepoRig.Cli(mode: "acceptEdits"), "code");
        config.CheckCli(RepoRig.Cli(mode: "dontAsk"), "review");
    }

    [Fact]
    public async Task No_gate_refuses_where_steps_are_required_and_only_the_operators_waiver_lets_it_throughAsync()
    {
        RepoConfig none = await _rig.HonouredAsync("\"worktree\": {\"default\": \"task\"}");
        none.CheckCli(RepoRig.Cli(noGate: true), "code");

        RepoConfig required = await _rig.HonouredAsync("\"verify\": {\"stacks\": [\"dotnet\"]}");
        LaunchException ex = Assert.Throws<LaunchException>(() => required.CheckCli(RepoRig.Cli(noGate: true), "code"));
        Assert.Contains("--no-gate is refused", ex.Message, StringComparison.Ordinal);
        Assert.Contains("dotnet-build", ex.Message, StringComparison.Ordinal);
        required.CheckCli(RepoRig.Cli(), "code");

        RepoConfig step = await _rig.HonouredAsync("\"verify\": {\"steps\": [{\"preset\": \"rust-fmt\"}]}");
        _ = Assert.Throws<LaunchException>(() => step.CheckCli(RepoRig.Cli(noGate: true), "code"));

        const string waive = "{\"verify\": {\"waive\": [{\"step\": \"dotnet-build\", \"reason\": \"r\"}, {\"step\": \"dotnet-test\", \"reason\": \"r\"}, {\"step\": \"dotnet-format\", \"reason\": \"r\"}]}}";
        RepoConfig waived = await HonouredWithAsync(machine: null, waive, "\"verify\": {\"stacks\": [\"dotnet\"]}");
        Assert.Empty(waived.PipelineSteps());
        waived.CheckCli(RepoRig.Cli(noGate: true), "code");
    }

    [Fact]
    public async Task A_waiver_removes_only_the_step_it_names_and_a_repository_steps_are_added_to_the_stacks_requiredAsync()
    {
        const string waive = "{\"verify\": {\"waive\": [{\"step\": \"dotnet-format\", \"reason\": \"formatter pinned elsewhere\"}]}}";

        RepoConfig config = await HonouredWithAsync(machine: null, waive, "\"verify\": {\"stacks\": [\"dotnet\"], \"steps\": [{\"preset\": \"rust-deny\"}]}");

        Assert.Equal(["dotnet-build", "dotnet-test", "rust-deny"], config.PipelineSteps());
        Assert.DoesNotContain("Bash(dotnet format:*)", config.ImpliedPatterns(), StringComparer.Ordinal);
        Assert.Contains("Bash(cargo deny:*)", config.ImpliedPatterns(), StringComparer.Ordinal);
    }
}
