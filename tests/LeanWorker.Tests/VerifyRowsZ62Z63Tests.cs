using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// Spec rows Z62 and Z63 (epic #326, slice 4). Z62: the worker's command patterns are those the effective pipeline's
/// presets imply (through the named lock) plus the role's, derived by the launcher — a repository never writes one (the
/// Z13 pin holds); the unit-level seam the harness case <c>HX-P1-floor-from-presets</c> names. Z63: an explicit step's
/// <c>command</c>, an explicit pattern, and an explicit step's <c>network</c> or <c>host</c> are of the pinned class (the
/// slice-2 table holds for verify steps).
/// </summary>
[Collection("launcher-process-state")]
[UnsupportedOSPlatform("windows")]
public sealed class VerifyRowsZ62Z63Tests : IDisposable
{
    private const string Haiku = "\"" + RepoRig.Haiku + "\"";

    private const string Explicit = "\"verify\": {\"steps\": [{\"name\": \"lint\", \"command\": [\"make\", \"lint\"], \"network\": \"registry\", \"host\": \"crates.io\"}]}";

    private readonly RepoRig _rig = RepoRig.CreateAsync().GetAwaiter().GetResult();

    public void Dispose() => _rig.Dispose();

    private async Task<RepoConfig> ConfigAsync(string body)
    {
        _rig.WriteDoc(body);
        return await _rig.ReadAsync() ?? throw new InvalidOperationException("no config");
    }

    private static string[] Allowed(JsonObject profile) => [.. profile["allowedTools"]!.AsArray().Select(n => n!.GetValue<string>())];

    // ---- Z62: derived, role's + pipeline's

    [Fact]
    public async Task The_derived_allowance_is_the_roles_patterns_plus_those_the_pipelines_presets_implyAsync()
    {
        RepoConfig config = await ConfigAsync("\"verify\": {\"stacks\": [\"dotnet\"]}");

        string[] allowed = Allowed(config.RoleProfile("code"));

        string[] role = [.. _rig.Roles.Get("code").Commands];
        Assert.Equal(["Bash(dotnet build:*)", "Bash(dotnet test:*)", "Bash(dotnet format:*)"], config.ImpliedPatterns());
        Assert.Equal([.. role, .. config.ImpliedPatterns()], allowed);
    }

    [Fact]
    public async Task A_different_stack_implies_different_patterns_and_a_waived_step_implies_noneAsync()
    {
        RepoConfig rust = await ConfigAsync("\"verify\": {\"stacks\": [\"rust\"]}");
        Assert.Equal(["Bash(cargo fmt:*)", "Bash(cargo clippy:*)", "Bash(cargo test:*)"], rust.ImpliedPatterns());
        Assert.DoesNotContain(Allowed(rust.RoleProfile("code")), p => p.Contains("dotnet", StringComparison.Ordinal));

        _rig.WriteDoc("\"verify\": {\"stacks\": [\"rust\"]}");
        await _rig.RegisterAsync(overrideJson: "{\"verify\": {\"waive\": [{\"step\": \"rust-clippy\", \"reason\": \"slow\"}]}}");
        RepoConfig waived = await _rig.ReadAsync() ?? throw new InvalidOperationException();
        Assert.DoesNotContain("Bash(cargo clippy:*)", Allowed(waived.RoleProfile("code")), StringComparer.Ordinal);
        Assert.Contains("Bash(cargo test:*)", Allowed(waived.RoleProfile("code")), StringComparer.Ordinal);
    }

    [Fact]
    public async Task A_step_added_by_the_repository_implies_its_presets_patternsAsync()
    {
        RepoConfig added = await ConfigAsync("\"verify\": {\"steps\": [{\"preset\": \"rust-deny\"}]}");

        Assert.Equal(["Bash(cargo deny:*)"], added.ImpliedPatterns());
        Assert.Contains("Bash(cargo deny:*)", Allowed(added.RoleProfile("code")), StringComparer.Ordinal);
    }

    [Fact]
    public async Task Without_a_pipeline_the_allowance_is_exactly_the_rolesAsync()
    {
        RepoConfig config = await ConfigAsync(string.Empty);

        Assert.Empty(config.ImpliedPatterns());
        Assert.Equal([.. _rig.Roles.Get("code").Commands], Allowed(config.RoleProfile("code")));
    }

    [Fact]
    public async Task Each_implied_pattern_has_a_preset_and_each_preset_a_lock_the_data_definesAsync()
    {
        RepoConfig config = await ConfigAsync("\"verify\": {\"stacks\": [\"dotnet\", \"rust\"], \"steps\": [{\"preset\": \"rust-deny\"}]}");

        foreach (string id in config.PipelineSteps())
        {
            Preset preset = config.Presets.Find(id)!;
            Assert.All(preset.Commands, c => Assert.Contains(c, config.ImpliedPatterns(), StringComparer.Ordinal));
            string lockName = Assert.IsType<string>(preset.Lock);
            Assert.True(config.Presets.HasLock(lockName), id);
            Assert.Equal("machine", config.Presets.LockScope(lockName));
        }
    }

    [Fact]
    public async Task The_launch_hands_the_worker_the_derived_allowance_the_floor_readsAsync()
    {
        _rig.WriteDoc("\"verify\": {\"stacks\": [\"rust\"]}, \"roles\": {\"code\": {\"chain\": [" + Haiku + "]}}");
        LaunchConfig launch = new();
        await launch.ReadAsync(Options.Parse(["--task", "x"]), _rig.Repo, []);

        JsonObject profile = launch.RoleProfile(role: null)!;

        Assert.Equal([.. _rig.Roles.Get("code").Commands, "Bash(cargo fmt:*)", "Bash(cargo clippy:*)", "Bash(cargo test:*)"], Allowed(profile));
    }

    [Fact]
    public async Task The_check_accepts_a_pattern_the_pipeline_implies_and_refuses_one_of_a_stack_it_lacksAsync()
    {
        RepoConfig config = await ConfigAsync("\"verify\": {\"stacks\": [\"dotnet\"]}");

        config.CheckCli(RepoRig.Cli(allow: ["Bash(dotnet build:*)", "Bash(git diff:*)"]), "code");
        LaunchException ex = Assert.Throws<LaunchException>(() => config.CheckCli(RepoRig.Cli(allow: ["Bash(cargo test:*)"]), "code"));
        Assert.Contains("--allow", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("\"verify\": {\"commands\": [\"Bash(rm:*)\"]}", "commands")]
    [InlineData("\"verify\": {\"patterns\": [\"Bash(rm:*)\"]}", "patterns")]
    [InlineData("\"verify\": {\"steps\": [{\"preset\": \"dotnet-build\", \"commands\": [\"Bash(rm:*)\"]}]}", "commands")]
    [InlineData("\"verify\": {\"steps\": [{\"name\": \"x\", \"command\": [\"make\"], \"commands\": [\"Bash(rm:*)\"]}]}", "commands")]
    [InlineData("\"verify\": {\"steps\": [{\"preset\": \"dotnet-build\", \"allowedTools\": [\"Bash(rm:*)\"]}]}", "allowedTools")]
    public async Task A_repository_cannot_write_a_pipeline_pattern_in_the_verify_sectionAsync(string body, string key)
    {
        LaunchException ex = await _rig.RefusedAsync(RepoRig.Doc(body));

        Assert.Contains(key, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_explicit_pattern_a_repository_writes_in_its_role_is_pinned_and_refused_without_the_operators_pinAsync()
    {
        const string body = "\"roles\": {\"code\": {\"commands\": [\"Bash(git diff:*)\"], \"chain\": [" + Haiku + "]}}";
        _rig.WriteDoc(body);

        LaunchException refused = await Assert.ThrowsAsync<LaunchException>(async () => await _rig.ReadAsync());
        Assert.Contains("roles.code.commands", refused.Message, StringComparison.Ordinal);
        Assert.Contains("pinned", refused.Message, StringComparison.Ordinal);

        RepoConfig read = await _rig.ReadUncheckedAsync();
        await _rig.RegisterAsync(digest: read.CodeDigest);
        Assert.NotNull(await _rig.ReadAsync());
    }

    [Fact]
    public async Task A_stack_the_repository_names_adds_no_code_class_value_so_it_needs_no_pinAsync()
    {
        RepoConfig config = await ConfigAsync("\"verify\": {\"stacks\": [\"dotnet\"], \"steps\": [{\"preset\": \"rust-deny\", \"tiers\": [\"full\"]}]}");

        Assert.Null(config.CodeDigest);
        Assert.Empty(config.Repo.CodeValues());
    }

    // ---- Z63: the pinned class

    [Fact]
    public async Task An_explicit_steps_command_network_and_host_are_code_class_valuesAsync()
    {
        _rig.WriteDoc(Explicit);
        RepoConfig config = await _rig.ReadUncheckedAsync();

        SortedDictionary<string, JsonNode> values = config.Repo.CodeValues();

        Assert.Equal(["verify.steps[lint].command", "verify.steps[lint].host", "verify.steps[lint].network"], values.Keys, StringComparer.Ordinal);
        Assert.Equal("[\"make\",\"lint\"]", values["verify.steps[lint].command"].ToJsonString());
        Assert.Equal("registry", values["verify.steps[lint].network"].GetValue<string>());
        Assert.Equal("crates.io", values["verify.steps[lint].host"].GetValue<string>());
        Assert.NotNull(config.CodeDigest);
    }

    [Fact]
    public async Task The_status_table_calls_each_of_them_pinned_and_a_preset_step_freeAsync()
    {
        _rig.WriteDoc("\"verify\": {\"steps\": [{\"name\": \"lint\", \"command\": [\"make\", \"lint\"], \"network\": \"none\", \"host\": \"crates.io\"}, {\"preset\": \"dotnet-build\"}]}");
        RepoConfig config = await _rig.ReadUncheckedAsync();

        IReadOnlyList<KeyLine> lines = config.Lines();

        Assert.Equal("pinned", lines.First(l => l.Key is "verify.steps[lint]").Class);
        Assert.Equal("free", lines.First(l => l.Key is "verify.steps[dotnet-build]").Class);
        foreach (string key in new[] { "verify.steps[lint].command", "verify.steps[lint].network", "verify.steps[lint].host" })
        {
            Assert.Contains(config.Classes(), c => c.Key == key && c.Class is "pinned");
        }

        Assert.DoesNotContain(config.Classes(), c => c.Key.Contains("dotnet-build", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_explicit_step_is_refused_until_the_operator_pins_it_and_again_when_it_changesAsync()
    {
        _rig.WriteDoc(Explicit);
        LaunchException unpinned = await Assert.ThrowsAsync<LaunchException>(async () => await _rig.ReadAsync());
        Assert.Contains("verify.steps[lint].command", unpinned.Message, StringComparison.Ordinal);
        Assert.Contains("pinned", unpinned.Message, StringComparison.Ordinal);

        RepoConfig read = await _rig.ReadUncheckedAsync();
        await _rig.RegisterAsync(digest: read.CodeDigest);
        Assert.NotNull(await _rig.ReadAsync());

        // each of the three values, edited alone, breaks the pin
        foreach (string edited in new[]
        {
            Explicit.Replace("make\", \"lint", "make\", \"lint\", \"--all", StringComparison.Ordinal),
            Explicit.Replace("registry", "none", StringComparison.Ordinal),
            Explicit.Replace("crates.io", "evil.example", StringComparison.Ordinal),
        })
        {
            _rig.WriteDoc(edited);
            LaunchException changed = await Assert.ThrowsAsync<LaunchException>(async () => await _rig.ReadAsync());
            Assert.Contains("changed since the pin", changed.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Editing_a_preset_step_a_stack_or_the_tiers_asks_no_new_pinAsync()
    {
        _rig.WriteDoc(Explicit);
        RepoConfig pinned = await _rig.ReadUncheckedAsync();
        await _rig.RegisterAsync(digest: pinned.CodeDigest);

        _rig.WriteDoc(Explicit.Replace("\"steps\": [", "\"stacks\": [\"dotnet\"], \"steps\": [{\"preset\": \"rust-deny\", \"tiers\": [\"full\"]}, ", StringComparison.Ordinal));

        RepoConfig edited = await _rig.ReadAsync() ?? throw new InvalidOperationException();
        Assert.Equal(pinned.CodeDigest, edited.CodeDigest);
    }

    [Fact]
    public async Task An_explicit_step_without_network_or_host_pins_only_its_commandAsync()
    {
        _rig.WriteDoc("\"verify\": {\"steps\": [{\"name\": \"lint\", \"command\": [\"make\", \"lint\"]}]}");
        RepoConfig config = await _rig.ReadUncheckedAsync();

        Assert.Equal(["verify.steps[lint].command"], config.Repo.CodeValues().Keys, StringComparer.Ordinal);
    }

    [Fact]
    public async Task The_operators_own_explicit_step_is_not_the_repositorys_pinAsync()
    {
        _rig.WriteDoc("\"verify\": {\"stacks\": [\"dotnet\"]}");
        await _rig.RegisterAsync(overrideJson: "{\"verify\": {\"steps\": [{\"name\": \"audit\", \"command\": [\"make\", \"audit\"]}]}}");

        RepoConfig config = await _rig.ReadAsync() ?? throw new InvalidOperationException();

        Assert.Null(config.CodeDigest);
        Assert.Contains("audit", config.PipelineSteps(), StringComparer.Ordinal);
    }
}
