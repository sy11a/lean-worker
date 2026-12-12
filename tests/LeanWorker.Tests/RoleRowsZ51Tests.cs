using System.Runtime.Versioning;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// Spec row Z51 (epic #326, slice 3): a chain entry is <c>provider/model</c> (the runtime by today's policy) or
/// <c>{runtime, model}</c>; every entry is a model the machine knows with a known limit (C5), any other is unavailable,
/// and a chain with no available entry refuses (exit 2). No chain is built in (D34).
/// </summary>
[Collection("launcher-process-state")]
[UnsupportedOSPlatform("windows")]
public sealed class RoleRowsZ51Tests : IDisposable
{
    private const string NoLimit = "anthropic/claude-sonnet-9-8";
    private const string Unknown = "anthropic/claude-nonesuch-0";

    private readonly RepoRig _rig = RepoRig.CreateAsync().GetAwaiter().GetResult();

    public void Dispose() => _rig.Dispose();

    private static string RolesWith(string codeChain) => $"\"roles\": {{\"code\": {{\"chain\": {codeChain}}}}}";

    private static ChainEntry E(string model) => new(Runtime: null, Model: model);

    private static ChainEntry E(string runtime, string model) => new(Runtime: runtime, Model: model);

    private (ModelChain Models, PriceBook Prices) Machine() =>
        (ModelChain.Load(runtimeOption: null, profile: null), PriceBook.Load(_rig.Folder, explicitFile: null, adopting: true));

    private (ModelChain Models, List<string> Notes) Pick(params ChainEntry[] entries)
    {
        (ModelChain models, PriceBook prices) = Machine();
        List<string> notes = [];
        models.Pick(entries, prices, hasKey: true, notes, nameAll: true);
        return (models, notes);
    }

    private LaunchException PickRefused(params ChainEntry[] entries)
    {
        (ModelChain models, PriceBook prices) = Machine();
        return Assert.Throws<LaunchException>(() => models.Pick(entries, prices, hasKey: true, [], nameAll: true));
    }

    // ---- both entry shapes are accepted

    [Fact]
    public async Task A_provider_model_string_entry_is_accepted_with_no_runtime_of_its_ownAsync()
    {
        RepoConfig config = await _rig.HonouredAsync(RolesWith($"[\"{RepoRig.Haiku}\"]"));

        ChainEntry entry = Assert.Single(config.Role("code").Chain!);
        Assert.Null(entry.Runtime);
        Assert.Equal(RepoRig.Haiku, entry.Model);
    }

    [Fact]
    public async Task A_runtime_model_object_entry_is_accepted_and_keeps_its_runtimeAsync()
    {
        RepoConfig config = await _rig.HonouredAsync(RolesWith($"[{{\"runtime\": \"claude\", \"model\": \"{RepoRig.Haiku}\"}}]"));

        ChainEntry entry = Assert.Single(config.Role("code").Chain!);
        Assert.Equal("claude", entry.Runtime);
        Assert.Equal(RepoRig.Haiku, entry.Model);
    }

    [Fact]
    public async Task Both_shapes_may_be_mixed_in_one_chain_in_orderAsync()
    {
        RepoConfig config = await _rig.HonouredAsync(RolesWith($"[\"{RepoRig.Sonnet99}\", {{\"runtime\": \"claude\", \"model\": \"{RepoRig.Haiku}\"}}]"));

        IReadOnlyList<ChainEntry> chain = config.Role("code").Chain!;
        Assert.Equal([E(RepoRig.Sonnet99), E("claude", RepoRig.Haiku)], chain);
    }

    [Fact]
    public void Both_shapes_pick_when_the_model_is_known()
    {
        (ModelChain plain, _) = Pick(E(RepoRig.Haiku));
        Assert.Equal(RepoRig.Haiku, $"{plain.Provider}/{plain.Model}");

        (ModelChain models, _) = Pick(E("claude", RepoRig.Haiku));
        Assert.Equal("claude", models.RuntimeName);
        Assert.Equal("claude-haiku-4-5", models.Model);
    }

    [Theory]
    [InlineData("[\"\"]")]
    [InlineData("[7]")]
    [InlineData("[{\"runtime\": \"claude\"}]")]
    [InlineData("\"anthropic/claude-haiku-4-5\"")]
    public async Task A_chain_that_is_neither_an_array_of_models_nor_runtime_model_objects_refusesAsync(string chain)
    {
        _rig.WriteDoc(RolesWith(chain));

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await _rig.ReadAsync());

        Assert.True(Program.IsLaunchFailure(ex));
        Assert.Contains("chain", ex.Message, StringComparison.Ordinal);
    }

    // ---- unavailable entries

    [Fact]
    public void An_unknown_model_is_unavailable_and_the_next_entry_is_picked()
    {
        (ModelChain models, List<string> notes) = Pick(E(Unknown), E(RepoRig.Haiku));

        Assert.Equal("claude-haiku-4-5", models.Model);
        Assert.Contains(notes, n => n.StartsWith($"skipped {Unknown}:", StringComparison.Ordinal));
    }

    [Fact]
    public void An_entry_with_no_known_limit_is_unavailable_and_says_so()
    {
        (ModelChain models, List<string> notes) = Pick(E(NoLimit), E(RepoRig.Sonnet99));

        Assert.Equal("claude-sonnet-9-9", models.Model);
        Assert.Contains(notes, n => n.Contains(NoLimit, StringComparison.Ordinal) && n.Contains("no context limit", StringComparison.Ordinal));
    }

    [Fact]
    public void An_unknown_runtime_is_unavailable_never_picked()
    {
        (ModelChain models, PriceBook prices) = Machine();
        ChainEntry[] chain = [E("nonesuch-runtime", RepoRig.Haiku), E(RepoRig.Sonnet99)];
        List<string> notes = [];

        Exception? thrown = Record.Exception(() => models.Pick(chain, prices, hasKey: true, notes, nameAll: true));

        if (thrown is null)
        {
            Assert.Equal("claude-sonnet-9-9", models.Model);
            Assert.NotEqual("nonesuch-runtime", models.RuntimeName, StringComparer.Ordinal);
            Assert.Contains(notes, n => n.Contains("nonesuch-runtime", StringComparison.Ordinal));
        }
        else
        {
            // Acceptable only as a refusal (exit 2) naming the runtime; any other crash is a finding.
            LaunchException ex = Assert.IsType<LaunchException>(thrown);
            Assert.Contains("nonesuch-runtime", ex.Message, StringComparison.Ordinal);
        }
    }

    // ---- all unavailable refuses exit 2, naming the entries and the reasons

    [Fact]
    public void A_chain_whose_every_entry_is_unavailable_refuses_naming_each_entry_and_its_reason()
    {
        LaunchException ex = PickRefused(E(Unknown), E(NoLimit));

        Assert.True(Program.IsLaunchFailure(ex));
        Assert.Contains(Unknown, ex.Message, StringComparison.Ordinal);
        Assert.Contains(NoLimit, ex.Message, StringComparison.Ordinal);
        Assert.Equal(2, CountOccurrences(ex.Message, "no context limit"));
        Assert.Contains("(Z51)", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_runtime_model_entry_is_named_with_its_runtime_in_the_refusal()
    {
        LaunchException ex = PickRefused(E("claude", Unknown), E(NoLimit));

        Assert.Contains($"claude:{Unknown}", ex.Message, StringComparison.Ordinal);
        Assert.Contains(NoLimit, ex.Message, StringComparison.Ordinal);
    }

    // Dropped (s3f3, review M4): the launch-level "no available entry" row could not be made airtight — a provider
    // that names no keyEnv (mmx) is never "no key", so the pick ran a real paid opencode worker. The refusal
    // itself (naming every entry and its reason) is held by the Pick-level rows above.

    [Fact]
    public async Task A_launch_whose_role_chain_names_an_unknown_model_refuses_at_config_time_naming_it_and_the_fileAsync()
    {
        _rig.WriteDoc(RolesWith($"[\"{Unknown}\", \"{NoLimit}\"]"));
        string marker = Path.Combine(_rig.Home, "ran");

        string stdout = await RefusedLaunchAsync($"touch {marker}");

        Assert.Contains("roles.code.chain", stdout, StringComparison.Ordinal);
        Assert.Contains(Unknown, stdout, StringComparison.Ordinal);
        Assert.Contains("does not know with a context limit", stdout, StringComparison.Ordinal);
        Assert.False(File.Exists(marker));
    }

    // ---- no chain refuses with the way to set it; none is built in

    [Fact]
    public async Task A_role_with_no_chain_refuses_naming_the_key_and_the_file_to_set_it_in_and_runs_nothingAsync()
    {
        _rig.WriteDoc("\"roles\": {\"research\": {\"maxBudgetUsd\": 1}}");
        string marker = Path.Combine(_rig.Home, "ran");

        string stdout = await RefusedLaunchAsync($"touch {marker}", o => o.Role = "research");

        Assert.Contains("research", stdout, StringComparison.Ordinal);
        Assert.Contains("roles.research.chain", stdout, StringComparison.Ordinal);
        Assert.Contains(RepoConfig.FileName, stdout, StringComparison.Ordinal);
        Assert.False(File.Exists(marker));
    }

    [Fact]
    public async Task A_repository_that_adopts_the_roles_model_without_any_chain_refuses_the_default_role_not_a_silent_defaultAsync()
    {
        _rig.WriteDoc();
        string marker = Path.Combine(_rig.Home, "ran");

        string stdout = await RefusedLaunchAsync($"touch {marker}");

        Assert.Contains("role code has no chain", stdout, StringComparison.Ordinal);
        Assert.Contains("roles.code.chain", stdout, StringComparison.Ordinal);
        Assert.False(File.Exists(marker));
    }

    [Theory]
    [InlineData("code")]
    [InlineData("tests")]
    [InlineData("review")]
    [InlineData("research")]
    public async Task Each_built_in_role_with_no_chain_in_any_tier_refusesAsync(string role)
    {
        _rig.WriteDoc();

        string stdout = await RefusedLaunchAsync(configure: o => o.Role = role);

        Assert.Contains($"role {role} has no chain", stdout, StringComparison.Ordinal);
    }

    /// <summary>
    /// A launch the launcher refuses (exit 2, the LAUNCH FAILED line on stdout; or thrown before the run starts).
    /// </summary>
    private async Task<string> RefusedLaunchAsync(string worker = "true", Action<Options>? configure = null)
    {
        try
        {
            // The golden rig passes --model, the first lookup tier and a chain of one; clear it so the role's chain is what runs.
            (int code, string stdout) = await _rig.LaunchAsync(worker, o =>
            {
                o.Model = null;
                configure?.Invoke(o);
            });
            Assert.True(code is 2, $"exit {code.ToString(System.Globalization.CultureInfo.InvariantCulture)}, wanted a refusal (2); stdout: {stdout}");
            Assert.Contains("LAUNCH FAILED", stdout, StringComparison.Ordinal);
            return stdout;
        }
        catch (LaunchException ex)
        {
            Assert.True(Program.IsLaunchFailure(ex));
            return ex.Message;
        }
    }

    [Fact]
    public void The_shipped_role_table_builds_in_no_chain()
    {
        string shipped = File.ReadAllText(RepoRig.Shipped("roles.json"));

        Assert.DoesNotContain("chain", shipped, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("model", shipped, StringComparison.OrdinalIgnoreCase);
        foreach (string name in _rig.Roles.Names)
        {
            Assert.Null(_rig.Roles.Get(name).GetType().GetProperty("Chain"));
        }
    }

    [Fact]
    public async Task The_roles_the_tiers_leave_carry_no_chain_unless_a_tier_set_oneAsync()
    {
        RepoConfig config = await _rig.HonouredAsync("\"roles\": {\"tests\": {\"maxBudgetUsd\": 1}}");

        foreach (string name in config.RoleNamesAll())
        {
            Assert.True(config.Role(name).Chain is null or { Count: 0 }, name);
        }
    }

    private static int CountOccurrences(string text, string what)
    {
        int count = 0;
        for (int at = text.IndexOf(what, StringComparison.Ordinal); at >= 0; at = text.IndexOf(what, at + what.Length, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
    }
}
