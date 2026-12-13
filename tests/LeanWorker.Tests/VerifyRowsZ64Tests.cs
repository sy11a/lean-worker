using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// Spec row Z64 (epic #326, slice 4): where a stack has no affected-test tool, a repository may give a path-to-unit map
/// (<c>verify.units</c>: changed-path globs to the argv pieces that select the unit); it narrows the fast tier only. The
/// full tier runs everything. The change set is the diff against <c>--base</c> (plus untracked files) or the work tree's
/// uncommitted delta; where there is no git work tree nothing narrows (whole steps, the safe superset).
/// </summary>
[Collection("launcher-process-state")]
[UnsupportedOSPlatform("windows")]
public sealed class VerifyRowsZ64Tests : IDisposable
{
    // probe-test has no affected-only form (the units map narrows it); probe-fmt has one and asks it.
    private const string Units = "\"verify\": {\"stacks\": [\"probe\"], \"steps\": [{\"preset\": \"probe-fmt\", \"affected\": true}], "
        + "\"units\": {\"probe-test\": {\"src/a/**\": [\"--filter\", \"A\"], \"src/b/**\": [\"--filter\", \"B\"], \"docs/*.md\": [\"--docs\"]}}}";

    private readonly VerifyPipelineRig _rig = VerifyPipelineRig.CreateAsync().GetAwaiter().GetResult();

    public void Dispose() => _rig.Dispose();

    /// <summary>
    /// A repository whose base commit holds src/a/one.txt and src/b/two.txt (both tracked, clean).
    /// </summary>
    private async Task SeedAsync()
    {
        _rig.WriteFile("src/a/one.txt");
        _rig.WriteFile("src/b/two.txt");
        await _rig.CommitAllAsync("seed");
        await _rig.GitAsync("rev-parse", "--verify", "HEAD~1");
    }

    private static JsonObject StepOf(JsonObject report, string step) => report["steps"]!.AsArray().Single(s => string.Equals(s!["step"]!.GetValue<string>(), step, StringComparison.Ordinal))!.AsObject();

    private static string Outcome(JsonObject report, string step) => StepOf(report, step)["outcome"]!.GetValue<string>();

    private static string[] Paths(JsonObject report) => [.. report["changes"]!["paths"]!.AsArray().Select(p => p!.GetValue<string>())];

    // ---- the fast tier: the preset's argv + the matched pieces

    [Fact]
    public async Task The_fast_tier_runs_the_presets_argv_and_the_pieces_of_the_unit_the_changed_path_matchesAsync()
    {
        await SeedAsync();
        _rig.WriteFile("src/a/new-a.txt");
        RepoConfig config = await _rig.ReadAsync(Units);

        VerifyResult run = await _rig.RunAsync(config, "fast");

        Assert.Equal(0, run.Code);
        Assert.Equal(["--filter", "A"], _rig.Args("probe-test"));
        Assert.Equal(["src/a/new-a.txt"], Paths(run.Report!));
        Assert.Equal("uncommitted", run.Report!["changes"]!["source"]!.GetValue<string>());
    }

    [Fact]
    public async Task Two_units_matched_give_both_in_the_maps_order_whatever_the_order_of_the_changesAsync()
    {
        await SeedAsync();
        _rig.WriteFile("src/b/new-b.txt");
        _rig.WriteFile("src/a/new-a.txt");
        RepoConfig config = await _rig.ReadAsync(Units);

        _ = await _rig.RunAsync(config, "fast");

        Assert.Equal(["--filter", "A", "--filter", "B"], _rig.Args("probe-test"));
    }

    [Fact]
    public async Task Two_globs_of_one_unit_both_matching_give_its_pieces_onceAsync()
    {
        await SeedAsync();
        _rig.WriteFile("src/a/new-a.txt");
        _rig.WriteFile("src/a/new-c.txt");
        RepoConfig config = await _rig.ReadAsync("\"verify\": {\"stacks\": [\"probe\"], \"units\": {\"probe-test\": {\"src/a/new-a.*\": [\"--filter\", \"A\"], \"src/a/new-c.*\": [\"--filter\", \"A\"]}}}");

        _ = await _rig.RunAsync(config, "fast");

        Assert.Equal(["--filter", "A"], _rig.Args("probe-test"));
    }

    [Fact]
    public async Task Two_different_units_that_share_a_flag_each_keep_their_own_piecesAsync()
    {
        // Z64: "the argv pieces that select the unit" — a second unit's `--filter` is its own piece, not a duplicate of the first's.
        await SeedAsync();
        _rig.WriteFile("src/a/new-a.txt");
        _rig.WriteFile("src/b/new-b.txt");
        RepoConfig config = await _rig.ReadAsync(Units);

        _ = await _rig.RunAsync(config, "fast");

        string[] args = _rig.Args("probe-test");
        Assert.Equal(1, args.Count(a => a is "A"));
        Assert.Equal(2, args.Count(a => a is "--filter"));
    }

    [Fact]
    public async Task A_step_with_an_affected_only_form_gets_the_changed_paths_in_place_of_the_placeholderAsync()
    {
        await SeedAsync();
        _rig.WriteFile("src/b/new-b.txt");
        _rig.WriteFile("src/a/new-a.txt");
        RepoConfig config = await _rig.ReadAsync(Units);

        _ = await _rig.RunAsync(config, "fast");

        Assert.Equal(["--only", "src/a/new-a.txt", "src/b/new-b.txt"], _rig.Args("probe-fmt"));
    }

    // ---- no match skips with a note

    [Fact]
    public async Task No_unit_matching_skips_the_mapped_step_with_a_note_and_it_is_not_a_findingAsync()
    {
        await SeedAsync();
        _rig.WriteFile("extra.txt");
        RepoConfig config = await _rig.ReadAsync(Units);

        VerifyResult run = await _rig.RunAsync(config, "fast");

        Assert.Equal(0, run.Code);
        Assert.False(_rig.Ran("probe-test"));
        Assert.Equal("skipped", Outcome(run.Report!, "probe-test"));
        Assert.Contains("no unit of the map matches", StepOf(run.Report!, "probe-test")["note"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Empty(run.Report!["findings"]!.AsArray());
        Assert.Contains(run.Lines, l => l.StartsWith("verify: probe-test skipped: ", StringComparison.Ordinal));
        Assert.Contains(run.Lines, l => l.Contains("note: probe-test skipped", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_clean_tree_skips_every_narrowed_step_with_a_noteAsync()
    {
        await SeedAsync();
        RepoConfig config = await _rig.ReadAsync(Units);

        VerifyResult run = await _rig.RunAsync(config, "fast");

        Assert.Equal(0, run.Code);
        Assert.False(_rig.Ran("probe-test"));
        Assert.False(_rig.Ran("probe-fmt"));
        Assert.Equal("skipped", Outcome(run.Report!, "probe-test"));
        Assert.Equal("skipped", Outcome(run.Report!, "probe-fmt"));
    }

    [Fact]
    public async Task A_step_the_map_does_not_name_runs_whole_in_the_fast_tierAsync()
    {
        await SeedAsync();
        _rig.WriteFile("src/a/new-a.txt");
        RepoConfig config = await _rig.ReadAsync("\"verify\": {\"stacks\": [\"probe\"], \"steps\": [{\"preset\": \"probe-ok\"}]}");

        _ = await _rig.RunAsync(config, "fast");

        Assert.Empty(_rig.Args("probe-test"));
        Assert.Equal(["--whole"], _rig.Args("probe-fmt"));
        Assert.Equal(["fine"], _rig.Args("probe-ok"));
    }

    // ---- the full tier never narrows

    [Fact]
    public async Task The_full_tier_runs_the_presets_own_argv_whatever_changed_and_whatever_the_map_saysAsync()
    {
        await SeedAsync();
        _rig.WriteFile("src/a/new-a.txt");
        RepoConfig config = await _rig.ReadAsync(Units);

        VerifyResult run = await _rig.RunAsync(config, "full");

        Assert.Equal(0, run.Code);
        Assert.Empty(_rig.Args("probe-test"));
        Assert.Equal(["--whole"], _rig.Args("probe-fmt"));
        Assert.Equal("full", run.Report!["tier"]!.GetValue<string>());
    }

    [Fact]
    public async Task The_full_tier_runs_even_when_nothing_changed_where_the_fast_tier_skipsAsync()
    {
        await SeedAsync();
        RepoConfig config = await _rig.ReadAsync(Units);

        _ = await _rig.RunAsync(config, "full");

        Assert.Empty(_rig.Args("probe-test"));
        Assert.Equal(["--whole"], _rig.Args("probe-fmt"));
    }

    [Fact]
    public async Task A_step_of_the_full_tier_alone_skips_in_the_fast_tier_and_runs_in_the_fullAsync()
    {
        await SeedAsync();
        RepoConfig config = await _rig.ReadAsync("\"verify\": {\"steps\": [{\"preset\": \"probe-full-only\"}]}");

        VerifyResult fast = await _rig.RunAsync(config, "fast");
        Assert.False(_rig.Ran("probe-full-only"));
        Assert.Equal("skipped", Outcome(fast.Report!, "probe-full-only"));

        _ = await _rig.RunAsync(config, "full");
        Assert.Equal(["full"], _rig.Args("probe-full-only"));
    }

    // ---- the change set: --base (diff + untracked) and the uncommitted delta

    [Fact]
    public async Task A_base_ref_drives_the_narrowing_with_the_diff_against_it_where_the_uncommitted_delta_is_emptyAsync()
    {
        await SeedAsync();
        _rig.WriteFile("src/a/one.txt", "committed change\n");
        await _rig.CommitAllAsync("second");
        RepoConfig config = await _rig.ReadAsync(Units);

        VerifyResult without = await _rig.RunAsync(config, "fast");
        Assert.Equal("skipped", Outcome(without.Report!, "probe-test"));
        Assert.False(_rig.Ran("probe-test"));

        VerifyResult with = await _rig.RunAsync(config, "fast", baseRef: "HEAD~1");
        Assert.Equal(["--filter", "A"], _rig.Args("probe-test"));
        Assert.Equal(["src/a/one.txt"], Paths(with.Report!));
        Assert.Equal("diff HEAD~1 + untracked", with.Report!["changes"]!["source"]!.GetValue<string>());
        Assert.Equal("HEAD~1", with.Report["base"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_base_ref_adds_the_uncommitted_and_untracked_files_to_the_diffAsync()
    {
        await SeedAsync();
        _rig.WriteFile("src/a/one.txt", "committed change\n");
        await _rig.CommitAllAsync("second");
        _rig.WriteFile("src/b/untracked.txt");
        RepoConfig config = await _rig.ReadAsync(Units);

        VerifyResult run = await _rig.RunAsync(config, "fast", baseRef: "HEAD~1");

        Assert.Equal(["src/a/one.txt", "src/b/untracked.txt"], Paths(run.Report!));
        Assert.Equal(["--filter", "A", "--filter", "B"], _rig.Args("probe-test"));
    }

    [Fact]
    public async Task A_tracked_file_modified_in_the_work_tree_is_a_changed_path_by_its_full_nameAsync()
    {
        // The commonest uncommitted change: ` M src/a/one.txt` in `git status --porcelain`.
        await SeedAsync();
        _rig.WriteFile("src/a/one.txt", "changed\n");
        RepoConfig config = await _rig.ReadAsync(Units);

        VerifyResult run = await _rig.RunAsync(config, "fast");

        Assert.Equal(["src/a/one.txt"], Paths(run.Report!));
        Assert.Equal(["--filter", "A"], _rig.Args("probe-test"));
    }

    [Fact]
    public async Task A_staged_change_and_a_staged_new_file_are_changed_paths_by_their_full_namesAsync()
    {
        await SeedAsync();
        _rig.WriteFile("src/a/one.txt", "changed\n");
        _rig.WriteFile("src/b/staged.txt");
        await _rig.GitAsync("add", "--", "src/a/one.txt", "src/b/staged.txt");
        RepoConfig config = await _rig.ReadAsync(Units);

        VerifyResult run = await _rig.RunAsync(config, "fast");

        Assert.Equal(["src/a/one.txt", "src/b/staged.txt"], Paths(run.Report!));
    }

    [Fact]
    public async Task A_deleted_and_a_renamed_file_are_changed_paths_by_their_full_namesAsync()
    {
        await SeedAsync();
        File.Delete(Path.Combine(_rig.Repo, "src", "a", "one.txt"));
        await _rig.GitAsync("mv", "src/b/two.txt", "src/b/moved.txt");
        RepoConfig config = await _rig.ReadAsync(Units);

        VerifyResult run = await _rig.RunAsync(config, "fast");

        Assert.Equal(["src/a/one.txt", "src/b/moved.txt", "src/b/two.txt"], Paths(run.Report!));
    }

    [Fact]
    public async Task An_untracked_file_in_a_new_folder_narrows_by_its_own_pathAsync()
    {
        // Z64: "a --base change set (diff + untracked)" — a file in a folder git has not seen is still a changed path.
        await SeedAsync();
        _rig.WriteFile("docs/new.md");
        RepoConfig config = await _rig.ReadAsync(Units);

        VerifyResult run = await _rig.RunAsync(config, "fast");

        Assert.Equal(["docs/new.md"], Paths(run.Report!));
        Assert.Equal(["--docs"], _rig.Args("probe-test"));
    }

    [Fact]
    public async Task A_base_ref_git_refuses_is_a_refusal_not_a_whole_runAsync()
    {
        await SeedAsync();
        RepoConfig config = await _rig.ReadAsync(Units);

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await _rig.RunAsync(config, "fast", baseRef: "no-such-ref"));

        Assert.Contains("no-such-ref", ex.Message, StringComparison.Ordinal);
        Assert.False(_rig.Ran("probe-test"));
    }

    // ---- not a git work tree: nothing narrows

    private async Task<RepoConfig> PlainConfigAsync(string plain)
    {
        _ = Directory.CreateDirectory(Path.Combine(plain, ".lean-worker"));
        await File.WriteAllTextAsync(Path.Combine(plain, ".lean-worker", "config.json"), RepoRig.Doc(Units), TestContext.Current.CancellationToken);
        return await RepoConfig.ReadAsync(plain, _rig.Rig.Roles, _rig.Presets, _rig.Registry(), checkClasses: false) ?? throw new InvalidOperationException();
    }

    [Theory]
    [InlineData("fast")]
    [InlineData("full")]
    public async Task Outside_a_git_work_tree_nothing_narrows_and_the_steps_run_wholeAsync(string tier)
    {
        string plain = _rig.Rig.Dirs.Create("lw-plain");
        RepoConfig config = await PlainConfigAsync(plain);

        VerifyResult run = await _rig.RunAsync(config, tier, root: plain);

        Assert.Equal(0, run.Code);
        Assert.Empty(_rig.Args("probe-test"));
        Assert.Equal(["--whole"], _rig.Args("probe-fmt"));
        Assert.Equal("none", run.Report!["changes"]!["source"]!.GetValue<string>());
        Assert.Empty(run.Report["changes"]!["paths"]!.AsArray());
        Assert.Contains(run.Report["warnings"]!.AsArray(), w => w!.GetValue<string>().Contains("not a git work tree", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Outside_a_git_work_tree_a_named_base_ref_refusesAsync()
    {
        string plain = _rig.Rig.Dirs.Create("lw-plain");
        RepoConfig config = await PlainConfigAsync(plain);

        _ = await Assert.ThrowsAsync<LaunchException>(async () => await _rig.RunAsync(config, "fast", baseRef: "HEAD", root: plain));
    }

    // ---- the map's own shape (the repository's file only; an affected-only preset takes none)

    [Theory]
    [InlineData("\"verify\": {\"units\": {\"probe-fmt\": {\"src/**\": [\"x\"]}}}", "affected-only form")]
    [InlineData("\"verify\": {\"units\": {}}", "empty")]
    [InlineData("\"verify\": {\"units\": {\"probe-test\": {}}}", "0 globs")]
    [InlineData("\"verify\": {\"units\": {\"probe-test\": {\"/abs/**\": [\"x\"]}}}", "/abs/**")]
    [InlineData("\"verify\": {\"units\": {\"probe-test\": {\"../up/**\": [\"x\"]}}}", "../up/**")]
    [InlineData("\"verify\": {\"units\": {\"probe-test\": {\"src/**\": \"x\"}}}", "src/**")]
    [InlineData("\"verify\": {\"units\": [\"probe-test\"]}", "verify.units")]
    public async Task A_map_outside_its_shape_refuses_exit_2Async(string body, string wording)
    {
        _rig.Rig.WriteDoc(body);

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await RepoConfig.ReadAsync(_rig.Repo, _rig.Rig.Roles, _rig.Presets, _rig.Registry()));

        Assert.True(Program.IsLaunchFailure(ex));
        Assert.Contains(wording, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_operator_cannot_give_a_units_map_it_is_the_repositorys_file_onlyAsync()
    {
        _rig.Rig.WriteDoc("\"verify\": {\"stacks\": [\"probe\"]}");
        await _rig.Rig.RegisterAsync(overrideJson: "{\"verify\": {\"units\": {\"probe-test\": {\"src/**\": [\"x\"]}}}}");

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await RepoConfig.ReadAsync(_rig.Repo, _rig.Rig.Roles, _rig.Presets, _rig.Registry()));

        Assert.Contains("units", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_valid_map_reads_back_as_the_repository_gave_itAsync()
    {
        RepoConfig config = await _rig.ReadAsync(Units);

        UnitMap map = Assert.Single(config.Units()!);
        Assert.Equal("probe-test", map.Preset);
        Assert.Equal(["src/a/**", "src/b/**", "docs/*.md"], map.Entries.Select(e => e.Glob), StringComparer.Ordinal);
        Assert.Equal(["--filter", "A"], map.Entries[0].Pieces);
        Assert.Null((await _rig.ReadAsync("\"verify\": {\"stacks\": [\"probe\"]}")).Units());
    }
}
