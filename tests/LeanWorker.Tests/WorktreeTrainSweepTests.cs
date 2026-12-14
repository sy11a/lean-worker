using System.Runtime.Versioning;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The sweep law of the worktree policy (epic #326, slice 7; Z35, D32): "sweep-worktrees" removes a keyed worktree —
/// one with a claim file beside it in the layout — when its branch is merged and no run holds its claim, never by age
/// while the train is open; the claim file goes with the worktree; every other worktree keeps the ordinary rule. Real
/// git repositories in temp folders (the <see cref="TrainRig"/> scene).
/// </summary>
[Collection("launcher-process-state")]
[UnsupportedOSPlatform("windows")]
public sealed class WorktreeTrainSweepTests : IDisposable
{
    // A worktree younger than this many days is "young" to the ordinary rule; the keyed rule has no age.
    private const string TenYears = "3650";

    private readonly TrainRig _rig = TrainRig.CreateAsync().GetAwaiter().GetResult();

    public void Dispose() => _rig.Dispose();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static async Task<(int Code, string[] Lines, string Output)> RunSweepAsync(params string[] args)
    {
        TextWriter oldOut = Console.Out;
        await using StringWriter captured = new();
        Console.SetOut(captured);
        try
        {
            int code = await WorktreeSweep.RunAsync(args);
            string output = captured.ToString();
            return (code, output.Split('\n', StringSplitOptions.RemoveEmptyEntries), output);
        }
        finally
        {
            Console.SetOut(oldOut);
        }
    }

    private async Task<string[]> SweepAsync(string olderThanDays, bool apply)
    {
        string[] args = apply ? ["--repo", _rig.Repo, "--older-than-days", olderThanDays, "--apply"] : ["--repo", _rig.Repo, "--older-than-days", olderThanDays];
        (int code, string[] lines, _) = await RunSweepAsync(args);
        Assert.Equal(0, code);
        return lines;
    }

    private static string LineFor(string[] lines, string path) =>
        Assert.Single(lines, l => l.EndsWith(" " + path, StringComparison.Ordinal));

    /// <summary>
    /// A keyed worktree as a launch leaves it: the worktree and branch named after the token, and the claim file beside
    /// it (free: the run that took it has ended).
    /// </summary>
    private async Task<string> KeyedAsync(string key)
    {
        string token = WorktreeTrain.Token(key);
        string path = _rig.WorktreePath(token);
        _ = Directory.CreateDirectory(_rig.WorktreesFolder);
        _ = await TrainRig.GitAsync(_rig.Repo, "worktree", "add", "-b", token, path);
        await using FileStream claim = await WorktreeTrain.TakeAsync(_rig.Repo, key, TimeProvider.System, Token);
        return path;
    }

    /// <summary>
    /// A worktree of the ordinary kind: no claim file, a branch of its own.
    /// </summary>
    private async Task<string> PlainAsync(string name)
    {
        string path = _rig.WorktreePath(name);
        _ = Directory.CreateDirectory(_rig.WorktreesFolder);
        _ = await TrainRig.GitAsync(_rig.Repo, "worktree", "add", "-b", name, path);
        return path;
    }

    private async Task LandAsync(string worktree)
    {
        await TrainRig.CommitAsync(worktree, "feature-" + Path.GetFileName(worktree) + ".txt", "feature\n", "feature");
        _ = await TrainRig.GitAsync(_rig.Repo, "merge", "--ff-only", Path.GetFileName(worktree));
        _ = await TrainRig.GitAsync(_rig.Repo, "push", "origin", "main");
    }

    [Fact]
    public async Task A_keyed_worktree_whose_branch_is_merged_goes_whatever_its_ageAsync()
    {
        string wt = await KeyedAsync("epic-1");
        await LandAsync(wt);

        string[] plan = await SweepAsync(TenYears, apply: false);

        Assert.Equal($"REMOVE merged {wt}", LineFor(plan, wt));
    }

    [Fact]
    public async Task An_ordinary_worktree_with_the_same_state_is_kept_as_young_so_the_age_rule_does_not_apply_to_keyed_onesAsync()
    {
        string keyed = await KeyedAsync("epic-1");
        await LandAsync(keyed);
        string plain = await PlainAsync("plain");
        await LandAsync(plain);

        string[] plan = await SweepAsync(TenYears, apply: false);

        Assert.Equal($"REMOVE merged {keyed}", LineFor(plan, keyed));
        Assert.Equal($"KEEP young {plain}", LineFor(plan, plain));
    }

    [Fact]
    public async Task An_ordinary_worktree_keeps_the_ordinary_rule_beside_the_claims_folderAsync()
    {
        string keyed = await KeyedAsync("epic-1");
        string old = await PlainAsync("old");
        string unmerged = await PlainAsync("unmerged");
        await LandAsync(old);
        await TrainRig.CommitAsync(unmerged, "wip.txt", "wip\n", "wip");
        await File.WriteAllTextAsync(Path.Combine(await PlainAsync("dirty"), "dirt.txt"), "dirt\n", Token);

        string[] plan = await SweepAsync("0", apply: false);

        Assert.Equal($"REMOVE merged {old}", LineFor(plan, old));
        Assert.Equal($"KEEP unmerged {unmerged}", LineFor(plan, unmerged));
        Assert.Equal($"KEEP dirty {_rig.WorktreePath("dirty")}", LineFor(plan, _rig.WorktreePath("dirty")));
        Assert.StartsWith("REMOVE ", LineFor(plan, keyed), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_claim_file_named_for_another_token_makes_no_other_worktree_keyedAsync()
    {
        _ = await KeyedAsync("epic-1");
        string plain = await PlainAsync("plain");
        await LandAsync(plain);

        string[] plan = await SweepAsync(TenYears, apply: false);

        Assert.Equal($"KEEP young {plain}", LineFor(plan, plain));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_keyed_worktree_a_run_holds_is_kept_as_train_held_whatever_the_planAsync(bool apply)
    {
        string wt = await KeyedAsync("epic-1");
        await LandAsync(wt);
        await using FileStream held = await WorktreeTrain.TakeAsync(_rig.Repo, "epic-1", TimeProvider.System, Token);

        string[] lines = await SweepAsync("0", apply);

        Assert.Equal($"KEEP train-held {wt}", LineFor(lines, wt));
        Assert.True(Directory.Exists(wt));
        Assert.True(File.Exists(_rig.ClaimFile("epic-1")));
    }

    [Fact]
    public async Task The_same_worktree_goes_once_the_claim_is_let_goAsync()
    {
        string wt = await KeyedAsync("epic-1");
        await LandAsync(wt);
        FileStream held = await WorktreeTrain.TakeAsync(_rig.Repo, "epic-1", TimeProvider.System, Token);
        Assert.Equal($"KEEP train-held {wt}", LineFor(await SweepAsync("0", apply: true), wt));

        await held.DisposeAsync();

        Assert.Equal($"REMOVE merged {wt}", LineFor(await SweepAsync("0", apply: true), wt));
        Assert.False(Directory.Exists(wt));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_keyed_worktree_whose_branch_is_not_merged_is_kept_while_the_train_is_openAsync(bool claimHeld)
    {
        string wt = await KeyedAsync("epic-1");
        await TrainRig.CommitAsync(wt, "wip.txt", "wip\n", "wip");
        await using FileStream? held = claimHeld ? await WorktreeTrain.TakeAsync(_rig.Repo, "epic-1", TimeProvider.System, Token) : null;

        string[] plan = await SweepAsync("0", apply: true);

        Assert.Equal($"KEEP unmerged {wt}", LineFor(plan, wt));
        Assert.True(Directory.Exists(wt));
        Assert.True(File.Exists(_rig.ClaimFile("epic-1")));
    }

    [Fact]
    public async Task A_keyed_worktree_that_holds_uncommitted_work_is_kept_as_dirtyAsync()
    {
        string wt = await KeyedAsync("epic-1");
        await LandAsync(wt);
        await File.WriteAllTextAsync(Path.Combine(wt, "left.txt"), "the failed run's work\n", Token);

        string[] lines = await SweepAsync("0", apply: true);

        Assert.Equal($"KEEP dirty {wt}", LineFor(lines, wt));
        Assert.Equal("the failed run's work", (await File.ReadAllTextAsync(Path.Combine(wt, "left.txt"), Token)).Trim());
    }

    [Fact]
    public async Task A_locked_keyed_worktree_is_kept_as_lockedAsync()
    {
        string wt = await KeyedAsync("epic-1");
        await LandAsync(wt);
        _ = await TrainRig.GitAsync(_rig.Repo, "worktree", "lock", wt);

        string[] lines = await SweepAsync("0", apply: true);

        Assert.Equal($"KEEP locked {wt}", LineFor(lines, wt));
    }

    [Fact]
    public async Task The_dry_run_removes_nothing_not_the_worktree_and_not_the_claimAsync()
    {
        string wt = await KeyedAsync("epic-1");
        await LandAsync(wt);

        _ = await SweepAsync("0", apply: false);

        Assert.True(Directory.Exists(wt));
        Assert.True(File.Exists(_rig.ClaimFile("epic-1")));
    }

    [Fact]
    public async Task Apply_removes_the_keyed_worktree_and_its_claim_file_with_it_and_keeps_the_branchAsync()
    {
        string wt = await KeyedAsync("epic-1");
        string other = await KeyedAsync("epic-2");
        await LandAsync(wt);
        await TrainRig.CommitAsync(other, "wip.txt", "wip\n", "wip");

        string[] lines = await SweepAsync("0", apply: true);

        Assert.Equal($"REMOVE merged {wt}", LineFor(lines, wt));
        Assert.False(Directory.Exists(wt));
        Assert.False(File.Exists(_rig.ClaimFile("epic-1")), "the claim file goes with its worktree");
        Assert.True(File.Exists(_rig.ClaimFile("epic-2")), "another train's claim stays");
        Assert.True(Directory.Exists(other));
        Assert.DoesNotContain(wt, await _rig.WorktreeListAsync(), StringComparison.Ordinal);
        Assert.True(await _rig.BranchExistsAsync("epic-1"));
    }

    [Fact]
    public async Task A_squash_landed_keyed_branch_goes_as_landedAsync()
    {
        string wt = await KeyedAsync("epic-1");
        await TrainRig.CommitAsync(wt, "feature.txt", "same\n", "on the branch");
        await TrainRig.CommitAsync(_rig.Repo, "feature.txt", "same\n", "squashed");
        _ = await TrainRig.GitAsync(_rig.Repo, "push", "origin", "main");

        string[] lines = await SweepAsync("0", apply: true);

        Assert.Equal($"REMOVE landed {wt}", LineFor(lines, wt));
        Assert.False(File.Exists(_rig.ClaimFile("epic-1")));
    }

    [Fact]
    public async Task A_removal_that_git_refuses_leaves_the_claim_fileAsync()
    {
        // Git refuses to remove a worktree with an ignored-but-present submodule or untracked work; a locked-after-plan
        // worktree is the simplest refusal: the plan says REMOVE, the removal fails, the claim must stay.
        string wt = await KeyedAsync("epic-1");
        await LandAsync(wt);
        string[] plan = await SweepAsync("0", apply: false);
        Assert.Equal($"REMOVE merged {wt}", LineFor(plan, wt));
        await File.WriteAllTextAsync(Path.Combine(wt, "late.txt"), "work that arrived after the plan\n", Token);

        string[] lines = await SweepAsync("0", apply: true);

        Assert.Equal($"KEEP dirty {wt}", LineFor(lines, wt));
        Assert.True(File.Exists(_rig.ClaimFile("epic-1")));
        Assert.True(Directory.Exists(wt));
    }

    [Fact]
    public async Task A_worktree_a_launch_made_goes_by_the_keyed_rule_once_its_branch_is_merged_and_the_run_has_endedAsync()
    {
        // The repository ignores the launcher's own folder, as a real one does: the setup files a launch copies into its
        // worktree are then no work left in the tree.
        await TrainRig.CommitAsync(_rig.Repo, ".gitignore", ".lean-worker/\n", "ignore the launcher folder");
        _ = await TrainRig.GitAsync(_rig.Repo, "push", "origin", "main");
        (int code, _, _) = await _rig.LaunchAsync(TrainRig.Success("echo made > made.txt"), o => o.WorktreeKey = "epic-1");
        Assert.Equal(0, code);
        string wt = _rig.WorktreePath("epic-1");
        _ = await TrainRig.GitAsync(wt, "add", "made.txt");
        _ = await TrainRig.GitAsync(wt, "commit", "-m", "the train's work");
        Assert.Equal($"KEEP unmerged {wt}", LineFor(await SweepAsync("0", apply: true), wt));
        _ = await TrainRig.GitAsync(_rig.Repo, "merge", "--ff-only", "epic-1");
        _ = await TrainRig.GitAsync(_rig.Repo, "push", "origin", "main");

        string[] lines = await SweepAsync("0", apply: true);

        Assert.Equal($"REMOVE merged {wt}", LineFor(lines, wt));
        Assert.False(Directory.Exists(wt));
        Assert.False(File.Exists(_rig.ClaimFile("epic-1")));
    }

    [Fact]
    public void The_usage_names_the_new_reason_and_the_keyed_rule()
    {
        Assert.Contains("train-held", WorktreeSweep.Usage, StringComparison.Ordinal);
        Assert.Contains("claim", WorktreeSweep.Usage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_claim_that_cannot_be_opened_counts_as_held_and_a_missing_one_as_freeAsync()
    {
        Assert.False(WorktreeTrain.ClaimHeld(_rig.ClaimFile("nothing")));
        _ = Directory.CreateDirectory(_rig.ClaimsFolder);
        _ = Directory.CreateDirectory(_rig.ClaimFile("folder"));
        Assert.False(WorktreeTrain.ClaimHeld(_rig.ClaimFile("folder")), "a folder is no file: not a claim at all");
        await using FileStream held = await WorktreeTrain.TakeAsync(_rig.Repo, "k", TimeProvider.System, Token);
        Assert.True(WorktreeTrain.ClaimHeld(_rig.ClaimFile("k")));
    }
}
