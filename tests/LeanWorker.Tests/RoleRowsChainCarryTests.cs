using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// Slice 3 fix round 2 (s3fr2 N1, N2, and the two M1-adjacent minors). N1 (Z53 + Z54, D34): a gate round after round 1
/// pins round 1's pick for the pick, yet the role's whole chain still answers <see cref="RoleLaunch.Next"/> (the
/// <c>escalate:</c> line) and round 1's fallback text rides the <see cref="GateContext"/> (the wake's and the result
/// block's <c>fallback:</c> note). N2 (T6): the v2 flip after the pick moves the records folder. Unit seams and
/// refusal paths only — no worker is started.
/// </summary>
[Collection("launcher-process-state")]
[UnsupportedOSPlatform("windows")]
public sealed class RoleRowsChainCarryTests : IDisposable
{
    private const string Haiku = RepoRig.Haiku;
    private const string Sonnet = RepoRig.Sonnet99;
    private const string Third = "anthropic/claude-opus-9-9";
    private const string Fallback = $"fallback: {Haiku} -> {Sonnet}: no key";

    private readonly RepoRig _rig = RepoRig.CreateAsync().GetAwaiter().GetResult();
    private readonly EnvScope _env;

    public RoleRowsChainCarryTests() => _env = new EnvScope((ConfigDir.OverrideVariable, _rig.Config));

    public void Dispose()
    {
        _env.Dispose();
        _rig.Dispose();
    }

    private async Task<RoleLaunch> RoleAsync(string chainJson, Options? o = null)
    {
        _rig.WriteDoc($"\"roles\": {{\"code\": {{\"chain\": {chainJson}}}}}");
        o ??= new Options();
        LaunchConfig config = new();
        await config.ReadAsync(o, _rig.Repo, []);
        return await RoleLaunch.ForAsync(o, config, prevSummary: null, []);
    }

    private static GateContext Round2() =>
        GateCommandScripts.RoundTwoContext([], "findings");

    [Fact]
    public async Task A_later_round_picks_round_ones_entry_but_next_still_reads_the_whole_chain_and_the_fallback_survivesAsync()
    {
        string chain = $"[\"{Haiku}\", \"{Sonnet}\", \"{Third}\"]";
        RoleLaunch round1 = await RoleAsync(chain);
        round1.ResolveChain(modelOption: null, profile: null);
        round1.RecordPick("anthropic", "claude-sonnet-9-9", "claude"); // round 1 fell back: the first entry was skipped
        GateContext ctx = round1.Carry(Round2(), current: null, Fallback);

        RoleLaunch round2 = await RoleAsync(chain);
        round2.ResolveChain(modelOption: null, profile: null, ctx);

        _ = Assert.Single(round2.Chain);
        Assert.Equal(Sonnet, round2.Chain[0].Model);
        Assert.Equal(3, round2.FullChain.Count);
        Assert.Equal(Third, round2.Next(capped: false, "anthropic", "claude-sonnet-9-9")); // the escalate line, D34
        Assert.Equal(Fallback, ctx.Fallback);
        // The next round carries round 1's fallback on, whatever its own pick said.
        Assert.Equal(Fallback, round2.Carry(Round2(), ctx, fallback: string.Empty).Fallback);
        Assert.Equal(Sonnet, round2.Carry(Round2(), ctx, fallback: string.Empty).Picked!.Model);
    }

    [Fact]
    public async Task A_profile_chain_round_that_re_picks_the_first_entry_reports_no_stale_fallbackAsync()
    {
        // N3: no repo config, so no role is active and the chain is the profile's, picked afresh each round. Round 1
        // skipped the first entry (fallback text); round 2's quota is back, so it picks the first entry itself.
        Options o = new();
        LaunchConfig config = new();
        await config.ReadAsync(o, _rig.Repo, []);
        JsonObject profile = new() { ["model"] = new JsonArray(Haiku, Sonnet) };
        RoleLaunch round1 = await RoleLaunch.ForAsync(o, config, prevSummary: null, []);
        round1.ResolveChain(modelOption: null, profile);
        round1.RecordPick("anthropic", "claude-sonnet-9-9", "claude");
        GateContext ctx = round1.Carry(Round2(), current: null, Fallback);
        Assert.False(round1.Active);
        Assert.Equal(Fallback, ctx.Fallback); // round 1's own text rides the context

        RoleLaunch round2 = await RoleLaunch.ForAsync(o, config, prevSummary: null, []);
        round2.ResolveChain(modelOption: null, profile, ctx);
        round2.RecordPick("anthropic", "claude-haiku-4-5", "claude"); // the first entry again

        Assert.Equal(2, round2.Chain.Count); // no pin: the whole profile chain
        Assert.Equal(string.Empty, round2.Fallback(ctx, own: string.Empty)); // what LaunchRun.SelectModel reports
        Assert.Equal(string.Empty, round2.Carry(Round2(), ctx, fallback: string.Empty).Fallback); // and round 3 inherits
    }

    [Fact]
    public async Task A_cap_classified_next_also_reads_the_whole_chain_on_a_later_roundAsync()
    {
        string chain = $"[\"{Haiku}\", \"{Sonnet}\", \"mmx/m1\"]";
        RoleLaunch round1 = await RoleAsync(chain);
        round1.ResolveChain(modelOption: null, profile: null);
        round1.RecordPick("anthropic", "claude-haiku-4-5", "claude");
        GateContext ctx = round1.Carry(Round2(), current: null, string.Empty);

        RoleLaunch round2 = await RoleAsync(chain);
        round2.ResolveChain(modelOption: null, profile: null, ctx);

        Assert.Equal("mmx/m1", round2.Next(capped: true, "anthropic", "claude-haiku-4-5"));
    }

    [Fact]
    public async Task A_continuation_pin_keeps_the_runtime_the_previous_run_recordedAsync()
    {
        _rig.WriteDoc($"\"roles\": {{\"code\": {{\"chain\": [\"{Haiku}\", \"{Sonnet}\"]}}}}");
        Options o = new() { ContinueFrom = _rig.Repo };
        LaunchConfig config = new();
        await config.ReadAsync(o, _rig.Repo, []);
        JsonObject summary = new() { ["provider"] = "anthropic", ["model"] = "claude-sonnet-9-9", ["runtime"] = "opencode", ["role"] = "code" };

        RoleLaunch role = await RoleLaunch.ForAsync(o, config, summary, []);

        Assert.Equal("opencode", role.Continued!.Runtime);
        Assert.Equal(Sonnet, role.Continued.Model);
    }

    [Fact]
    public void The_pin_is_the_entry_that_ran_not_a_skipped_same_model_entry_of_another_runtime()
    {
        List<ChainEntry> chain = [new(Runtime: "opencode", Model: Haiku), new(Runtime: "claude", Model: Haiku)];

        ChainEntry ran = RoleLaunch.Pinned(chain, "anthropic", "claude-haiku-4-5", "claude");

        Assert.Same(chain[1], ran);
        // A same-model entry with no runtime is tier 2: the pin takes it and leaves the runtime to the policy,
        // rather than building the plain runtime-named entry (tier 3). Null vs "claude" is what tells them apart.
        Assert.Null(RoleLaunch.Pinned([new(Runtime: null, Model: Haiku)], "anthropic", "claude-haiku-4-5", "claude").Runtime);
    }

    [Fact]
    public void The_records_folder_follows_the_v2_state_the_post_pick_check_leaves()
    {
        string runsRoot = Path.Combine(_rig.Repo, ".lean-worker");
        Options o = new() { OwnerTrack = "repo/n2" };
        string before = o.RecordsFolder(runsRoot);
        using FakeV2Server server = new();
        o.Opencode2Server = V2Connection.ForTest(new Uri(FakeV2Server.Url), "pw", "lean-worker-opencode2.service", "2.4.2", server);

        string after = o.RecordsFolder(runsRoot);

        Assert.Equal(Path.Combine(runsRoot, "runs"), before);
        Assert.NotEqual(before, after, StringComparer.Ordinal); // so LaunchRun.CheckRuntimeAsync(afterPick) must recompute it (N2)
    }
}
