using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The worktree policy (epic #326, slice 7; Z30-Z32, D32) through whole launches against the stub worker and through the
/// claim's own door: the key (<c>--worktree-key</c>, the task's <c>scope:</c> line), the policy's default without a key,
/// the base order, the claim (one run at a time, taken before anything is made, released at the end) and the train being
/// its key and nothing else.
/// </summary>
[Collection("launcher-process-state")]
[UnsupportedOSPlatform("windows")]
public sealed class WorktreeTrainTests : IDisposable
{
    private const string Key = "epic-1";

    private readonly TrainRig _rig = TrainRig.CreateAsync().GetAwaiter().GetResult();

    public void Dispose() => _rig.Dispose();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static JsonObject WorktreeOf(JsonObject summary) => summary["worktree"]!.AsObject();

    private async Task<FileStream> TakeAsync(string key)
    {
        FileStream claim = await WorktreeTrain.TakeAsync(_rig.Repo, key, TimeProvider.System, Token);
        return claim;
    }

    // ---- Z30: the key

    [Theory]
    [InlineData("")]
    [InlineData("a b")]
    [InlineData("a/b/c")]
    [InlineData("a/")]
    [InlineData("/a")]
    [InlineData("a;b")]
    [InlineData("a:b")]
    [InlineData("a*")]
    [InlineData("é")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData("a/aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    public void A_key_that_breaks_the_character_rule_refuses_when_the_options_are_read_before_anything_is_made(string key)
    {
        LaunchException ex = Assert.Throws<LaunchException>(() => Options.Parse(["--worktree-key", key]));

        Assert.True(Program.IsLaunchFailure(ex));
        Assert.Contains("--worktree-key", ex.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(_rig.Root, ".worktrees")));
    }

    [Theory]
    [InlineData("epic")]
    [InlineData("repo/epic-1")]
    [InlineData("a.b_c-d")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa/bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb")]
    public void A_key_in_I1s_form_is_read_and_kept_as_given(string key)
    {
        Options o = Options.Parse(["--worktree-key", key]);

        Assert.Equal(key, o.WorktreeKey);
        Assert.True(WorktreeTrain.ValidKey(key));
    }

    [Theory]
    [InlineData(".")]
    [InlineData("..")]
    public async Task A_key_whose_folder_would_be_a_dot_entry_refuses_before_any_claim_or_worktree_is_madeAsync(string key)
    {
        LaunchException ex = await _rig.RefusedAsync(TrainRig.Success(), o => o.WorktreeKey = key);

        Assert.Contains("cannot name a worktree folder", ex.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(_rig.Root, ".worktrees")));
    }

    [Fact]
    public async Task A_launch_on_a_key_works_in_a_worktree_the_key_names_and_the_summary_names_the_keyAsync()
    {
        (int code, _, JsonObject s) = await _rig.LaunchAsync(TrainRig.Success("echo made > made.txt"), o => o.WorktreeKey = Key);

        Assert.Equal(0, code);
        Assert.Equal(_rig.WorktreePath(Key), WorktreeOf(s)["path"]!.GetValue<string>());
        Assert.Equal(Key, WorktreeOf(s)["branch"]!.GetValue<string>());
        Assert.Equal(Key, WorktreeOf(s)["key"]!.GetValue<string>());
        Assert.True(File.Exists(Path.Combine(_rig.WorktreePath(Key), "made.txt")), "the worker worked in the keyed worktree");
        Assert.False(File.Exists(Path.Combine(_rig.Repo, "made.txt")), "and not in the invoking checkout");
        Assert.True(await _rig.BranchExistsAsync(Key));
    }

    [Fact]
    public async Task A_key_with_a_slash_names_its_worktree_and_branch_after_the_path_safe_formAsync()
    {
        (int code, _, JsonObject s) = await _rig.LaunchAsync(TrainRig.Success(), o => o.WorktreeKey = "repo/epic-2");

        Assert.Equal(0, code);
        Assert.Equal("repo/epic-2", WorktreeOf(s)["key"]!.GetValue<string>());
        Assert.Equal("repo-epic-2", WorktreeOf(s)["branch"]!.GetValue<string>());
        Assert.Equal(_rig.WorktreePath("repo-epic-2"), WorktreeOf(s)["path"]!.GetValue<string>());
        Assert.True(Directory.Exists(_rig.WorktreePath("repo-epic-2")));
        Assert.True(File.Exists(_rig.ClaimFile("repo-epic-2")));
    }

    [Fact]
    public async Task The_scope_line_of_the_task_names_the_keyAsync()
    {
        (int code, _, JsonObject s) = await _rig.LaunchAsync(TrainRig.Success(), task: "do the thing\nscope: epic-7\nmore text\n");

        Assert.Equal(0, code);
        Assert.Equal("epic-7", WorktreeOf(s)["key"]!.GetValue<string>());
        Assert.Equal(_rig.WorktreePath("epic-7"), WorktreeOf(s)["path"]!.GetValue<string>());
        Assert.True(await _rig.BranchExistsAsync("epic-7"));
    }

    [Fact]
    public async Task The_explicit_key_wins_over_the_scope_line_and_the_scope_is_not_madeAsync()
    {
        (int code, _, JsonObject s) = await _rig.LaunchAsync(TrainRig.Success(), o => o.WorktreeKey = "other", task: "scope: epic-7\n");

        Assert.Equal(0, code);
        Assert.Equal("other", WorktreeOf(s)["key"]!.GetValue<string>());
        Assert.False(Directory.Exists(_rig.WorktreePath("epic-7")));
        Assert.False(File.Exists(_rig.ClaimFile("epic-7")));
    }

    [Fact]
    public async Task A_scope_line_that_fails_the_key_rule_refuses_and_nothing_is_madeAsync()
    {
        // The scope token's own regex admits a colon (a backlog scope may read "area:x"); a key does not.
        LaunchException ex = await _rig.RefusedAsync(TrainRig.Success("touch '" + Path.Combine(_rig.Root, "worker-ran") + "'"), task: "scope: area:x\n");

        Assert.Contains("not a worktree key", ex.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(_rig.Root, "worker-ran")), "the worker must not run");
        Assert.False(Directory.Exists(Path.Combine(_rig.Root, ".worktrees")));
    }

    [Theory]
    [InlineData("scope:")]
    [InlineData("scope:   ")]
    [InlineData("  scope: epic-9")]
    [InlineData("Scope: epic-9")]
    [InlineData("see scope: epic-9")]
    public async Task A_line_that_is_not_a_scope_declaration_names_no_keyAsync(string line)
    {
        (int code, _, JsonObject s) = await _rig.LaunchAsync(TrainRig.Success(), task: "task\n" + line + "\n");

        Assert.Equal(0, code);
        Assert.Null(s["worktree"]);
        Assert.False(Directory.Exists(Path.Combine(_rig.Root, ".worktrees")));
    }

    [Fact]
    public void The_declared_scope_is_the_one_parse_the_forge_adapter_shares()
    {
        Assert.Equal("epic-7", WorktreeTrain.DeclaredScope("a\r\nscope: epic-7\r\nb"));
        Assert.Equal("epic-7", WorktreeTrain.DeclaredScope("scope: nope again\nscope: epic-7"));
        Assert.Null(WorktreeTrain.DeclaredScope(taskText: null));
        Assert.Null(WorktreeTrain.DeclaredScope("no declaration"));
        Assert.Null(WorktreeTrain.DeclaredScope("scope: " + new string('a', 65)));
    }

    [Fact]
    public async Task Without_a_key_and_without_a_policy_the_workspace_is_kept_as_it_isAsync()
    {
        (int code, _, JsonObject s) = await _rig.LaunchAsync(TrainRig.Success("echo made > made.txt"));

        Assert.Equal(0, code);
        Assert.Null(s["worktree"]);
        Assert.True(File.Exists(Path.Combine(_rig.Repo, "made.txt")));
        Assert.False(Directory.Exists(Path.Combine(_rig.Root, ".worktrees")));
    }

    [Fact]
    public async Task The_checkout_default_keeps_the_workspace_as_it_isAsync()
    {
        _rig.WriteConfig("\"worktree\": {\"default\": \"checkout\"}");

        (int code, _, JsonObject s) = await _rig.LaunchAsync(TrainRig.Success("echo made > made.txt"));

        Assert.Equal(0, code);
        Assert.Null(s["worktree"]);
        Assert.True(File.Exists(Path.Combine(_rig.Repo, "made.txt")));
        Assert.False(Directory.Exists(Path.Combine(_rig.Root, ".worktrees")));
    }

    [Fact]
    public async Task The_task_default_gives_the_run_a_worktree_of_its_own_that_goes_when_it_is_left_emptyAsync()
    {
        _rig.WriteConfig("\"worktree\": {\"default\": \"task\"}");

        (int code, string stdout, JsonObject s) = await _rig.LaunchAsync(TrainRig.Success(), o => o.Name = "job");

        Assert.Equal(0, code);
        JsonObject wt = WorktreeOf(s);
        Assert.Equal(_rig.WorktreePath("job"), wt["path"]!.GetValue<string>());
        Assert.Equal("job", wt["branch"]!.GetValue<string>());
        Assert.Equal("removed", wt["action"]!.GetValue<string>());
        Assert.Equal("empty", wt["reason"]!.GetValue<string>());
        Assert.False(wt.ContainsKey("key"), "a run-owned worktree is no train");
        Assert.Contains("worktree: removed empty " + _rig.WorktreePath("job"), stdout.Split('\n'), StringComparer.Ordinal);
        Assert.False(Directory.Exists(_rig.WorktreePath("job")));
        Assert.False(await _rig.BranchExistsAsync("job"));
        Assert.False(File.Exists(_rig.ClaimFile("job")), "a run-owned worktree takes no claim");
    }

    [Fact]
    public async Task The_task_default_keeps_the_worktree_when_the_worker_left_a_fileAsync()
    {
        _rig.WriteConfig("\"worktree\": {\"default\": \"task\"}");

        (int code, _, JsonObject s) = await _rig.LaunchAsync(TrainRig.Success("echo made > made.txt"), o => o.Name = "job");

        Assert.Equal(0, code);
        Assert.Equal("kept", WorktreeOf(s)["action"]!.GetValue<string>());
        Assert.True(File.Exists(Path.Combine(_rig.WorktreePath("job"), "made.txt")));
    }

    [Fact]
    public async Task A_key_beats_the_task_defaultAsync()
    {
        _rig.WriteConfig("\"worktree\": {\"default\": \"task\"}");

        (int code, _, JsonObject s) = await _rig.LaunchAsync(TrainRig.Success(), o => o.WorktreeKey = Key);

        Assert.Equal(0, code);
        Assert.Equal(Key, WorktreeOf(s)["key"]!.GetValue<string>());
        Assert.Equal("kept", WorktreeOf(s)["action"]!.GetValue<string>());
        Assert.Equal("train", WorktreeOf(s)["reason"]!.GetValue<string>());
        Assert.False(Directory.Exists(_rig.WorktreePath("run1")), "no run-owned worktree beside the train's");
    }

    [Fact]
    public async Task The_task_default_with_a_run_named_only_by_the_standard_task_folder_refuses_and_nothing_is_madeAsync()
    {
        // No --name: the name falls to the task file's folder, here ".lean-worker", which is no branch name. (The literal
        // missing-name refusal needs a launch with no name and no task folder, which no launch has: not reached.)
        _rig.WriteConfig("\"worktree\": {\"default\": \"task\"}");
        string marker = Path.Combine(_rig.Root, "worker-ran");

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await _rig.LaunchAsync(TrainRig.Success("touch '" + marker + "'"), o => o.Name = null));

        Assert.True(Program.IsLaunchFailure(ex));
        Assert.False(File.Exists(marker));
        Assert.False(Directory.Exists(_rig.WorktreesFolder));
    }

    [Fact]
    public async Task The_task_default_refuses_a_name_that_is_not_a_branch_name_and_nothing_is_madeAsync()
    {
        _rig.WriteConfig("\"worktree\": {\"default\": \"task\"}");

        LaunchException ex = await _rig.RefusedAsync(TrainRig.Success(), o => o.Name = "..");

        Assert.True(Program.IsLaunchFailure(ex));
        Assert.False(Directory.Exists(_rig.WorktreesFolder));
    }

    // ---- Z30: the base order

    /// <summary>
    /// The scene of the base order: origin's default branch at A, branches "cfgbase" at B and "explicit" at C, the local
    /// main one commit ahead of origin at D.
    /// </summary>
    private async Task<(string A, string B, string C, string D)> BasesAsync()
    {
        string a = await TrainRig.GitAsync(_rig.Repo, "rev-parse", "HEAD");
        _ = await TrainRig.GitAsync(_rig.Repo, "checkout", "-q", "-b", "cfgbase");
        await TrainRig.CommitAsync(_rig.Repo, "b.txt", "b\n", "b");
        string b = await TrainRig.GitAsync(_rig.Repo, "rev-parse", "HEAD");
        _ = await TrainRig.GitAsync(_rig.Repo, "checkout", "-q", "-b", "explicit", "main");
        await TrainRig.CommitAsync(_rig.Repo, "c.txt", "c\n", "c");
        string c = await TrainRig.GitAsync(_rig.Repo, "rev-parse", "HEAD");
        _ = await TrainRig.GitAsync(_rig.Repo, "checkout", "-q", "main");
        await TrainRig.CommitAsync(_rig.Repo, "d.txt", "d\n", "d");
        string d = await TrainRig.GitAsync(_rig.Repo, "rev-parse", "HEAD");
        return (a, b, c, d);
    }

    private async Task<string> WorktreeHeadAsync(string token)
    {
        string head = await TrainRig.GitAsync(_rig.WorktreePath(token), "rev-parse", "HEAD");
        return head;
    }

    [Fact]
    public async Task The_base_without_a_flag_or_a_config_is_the_default_branch_of_origin_not_the_local_headAsync()
    {
        (string a, _, _, string d) = await BasesAsync();

        (int code, _, _) = await _rig.LaunchAsync(TrainRig.Success(), o => o.WorktreeKey = Key);

        Assert.Equal(0, code);
        Assert.NotEqual(a, d, StringComparer.Ordinal);
        Assert.Equal(a, await WorktreeHeadAsync(Key));
    }

    [Fact]
    public async Task The_config_base_beats_the_default_branchAsync()
    {
        (_, string b, _, _) = await BasesAsync();
        _rig.WriteConfig("\"worktree\": {\"base\": \"cfgbase\"}");

        (int code, _, _) = await _rig.LaunchAsync(TrainRig.Success(), o => o.WorktreeKey = Key);

        Assert.Equal(0, code);
        Assert.Equal(b, await WorktreeHeadAsync(Key));
    }

    [Fact]
    public async Task The_explicit_base_beats_the_config_baseAsync()
    {
        (_, _, string c, _) = await BasesAsync();
        _rig.WriteConfig("\"worktree\": {\"base\": \"cfgbase\"}");

        (int code, _, _) = await _rig.LaunchAsync(TrainRig.Success(), o =>
        {
            o.WorktreeKey = Key;
            o.WorktreeBase = "explicit";
        });

        Assert.Equal(0, code);
        Assert.Equal(c, await WorktreeHeadAsync(Key));
    }

    [Fact]
    public async Task The_same_base_order_holds_for_the_task_defaultAsync()
    {
        (string a, string b, string c, _) = await BasesAsync();
        _rig.WriteConfig("\"worktree\": {\"default\": \"task\"}");
        (_, _, _) = await _rig.LaunchAsync(TrainRig.Success("echo x > x.txt"), o => o.Name = "t-origin");
        _rig.WriteConfig("\"worktree\": {\"default\": \"task\", \"base\": \"cfgbase\"}");
        (_, _, _) = await _rig.LaunchAsync(TrainRig.Success("echo x > x.txt"), o => o.Name = "t-config");
        (_, _, _) = await _rig.LaunchAsync(TrainRig.Success("echo x > x.txt"), o =>
        {
            o.Name = "t-flag";
            o.WorktreeBase = "explicit";
        });

        Assert.Equal(a, await WorktreeHeadAsync("t-origin"));
        Assert.Equal(b, await WorktreeHeadAsync("t-config"));
        Assert.Equal(c, await WorktreeHeadAsync("t-flag"));
    }

    [Fact]
    public async Task Without_an_origin_the_task_default_branches_from_the_workspaces_commitAsync()
    {
        (_, _, _, string d) = await BasesAsync();
        _ = await TrainRig.GitAsync(_rig.Repo, "remote", "remove", "origin");
        _rig.WriteConfig("\"worktree\": {\"default\": \"task\"}");

        (int code, _, _) = await _rig.LaunchAsync(TrainRig.Success("echo x > x.txt"), o => o.Name = "job");

        Assert.Equal(0, code);
        Assert.Equal(d, await WorktreeHeadAsync("job"));
    }

    [Fact]
    public async Task An_unborn_head_with_no_origin_refuses_the_policy_baseAsync()
    {
        string empty = _rig.Dirs.Create("lw-unborn");
        _ = await TrainRig.GitAsync(empty, "init", "-q", "-b", "main");

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await WorktreeRun.PolicyBaseRefAsync(empty, baseRef: null));

        Assert.Contains("no commit", ex.Message, StringComparison.Ordinal);
        Assert.Equal("named", await WorktreeRun.PolicyBaseRefAsync(empty, "named"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_base_that_does_not_resolve_refuses_creates_nothing_and_frees_the_claimAsync(bool keyed)
    {
        if (!keyed)
        {
            _rig.WriteConfig("\"worktree\": {\"default\": \"task\"}");
        }

        string marker = Path.Combine(_rig.Root, "worker-ran");
        LaunchException ex = await _rig.RefusedAsync(TrainRig.Success("touch '" + marker + "'"), o =>
        {
            o.Name = "job";
            o.WorktreeKey = keyed ? Key : null;
            o.WorktreeBase = "no-such-ref";
        });

        Assert.Contains("no-such-ref", ex.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(marker));
        await _rig.AssertNothingMadeAsync(keyed ? Key : "job");
        Assert.False(WorktreeTrain.ClaimHeld(_rig.ClaimFile(Key)), "a refused launch gives its claim back");
        await using FileStream again = await TakeAsync(Key);
        Assert.True(again.CanWrite);
    }

    [Fact]
    public async Task A_config_base_that_does_not_resolve_refuses_the_keyed_launchAsync()
    {
        _rig.WriteConfig("\"worktree\": {\"base\": \"no-such-ref\"}");

        LaunchException ex = await _rig.RefusedAsync(TrainRig.Success(), o => o.WorktreeKey = Key);

        Assert.Contains("no-such-ref", ex.Message, StringComparison.Ordinal);
        await _rig.AssertNothingMadeAsync(Key);
    }

    [Fact]
    public async Task A_keyed_launch_in_a_repository_with_no_origin_and_no_named_base_refuses_naming_the_flagAsync()
    {
        // Observed, not specified: the keyed path resolves its base through WorktreeRun.BaseRefAsync, which has no
        // workspace-commit fallback (the task default's PolicyBaseRefAsync has one). The report lists it.
        _ = await TrainRig.GitAsync(_rig.Repo, "remote", "remove", "origin");

        LaunchException ex = await _rig.RefusedAsync(TrainRig.Success(), o => o.WorktreeKey = Key);

        Assert.Contains("--worktree-base", ex.Message, StringComparison.Ordinal);
        await _rig.AssertNothingMadeAsync(Key);
    }

    [Fact]
    public async Task The_worktree_flag_with_a_key_refuses_and_nothing_is_madeAsync()
    {
        string marker = Path.Combine(_rig.Root, "worker-ran");
        LaunchException ex = await _rig.RefusedAsync(TrainRig.Success("touch '" + marker + "'"), o =>
        {
            o.Name = "job";
            o.Worktree = "wt-branch";
            o.WorktreeKey = Key;
        });

        Assert.Contains("--worktree cannot be combined with a worktree key", ex.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(marker));
        Assert.False(Directory.Exists(Path.Combine(_rig.Root, ".worktrees")));
        Assert.False(await _rig.BranchExistsAsync("wt-branch"));
    }

    [Fact]
    public async Task The_worktree_flag_with_a_scope_declared_key_refuses_tooAsync()
    {
        LaunchException ex = await _rig.RefusedAsync(TrainRig.Success(), o =>
        {
            o.Name = "job";
            o.Worktree = "wt-branch";
        }, task: "scope: epic-7\n");

        Assert.Contains("--worktree cannot be combined with a worktree key", ex.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(_rig.Root, ".worktrees")));
    }

    [Fact]
    public async Task The_worktree_flag_alone_is_todays_run_owned_worktree_and_no_claim_is_takenAsync()
    {
        (int code, _, JsonObject s) = await _rig.LaunchAsync(TrainRig.Success("echo x > x.txt"), o =>
        {
            o.Name = "job";
            o.Worktree = "wt-branch";
        });

        Assert.Equal(0, code);
        Assert.Equal(["path", "branch", "action", "reason"], WorktreeOf(s).Select(kv => kv.Key), StringComparer.Ordinal);
        Assert.False(Directory.Exists(_rig.ClaimsFolder));
    }

    // ---- Z31: the claim

    [Fact]
    public async Task A_second_launch_on_a_held_key_refuses_busy_and_creates_nothingAsync()
    {
        await using FileStream held = await TakeAsync(Key);
        string marker = Path.Combine(_rig.Root, "worker-ran");

        LaunchException ex = await _rig.RefusedAsync(TrainRig.Success("touch '" + marker + "'"), o => o.WorktreeKey = Key);

        Assert.Contains("is busy: another run holds its claim", ex.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(marker), "the worker must not run");
        await _rig.AssertNothingMadeAsync(Key);
        Assert.False(Directory.Exists(Path.Combine(_rig.Setup, "runs")) && Directory.GetDirectories(Path.Combine(_rig.Setup, "runs")).Length > 0, "no run dir was made");
        Assert.True(WorktreeTrain.ClaimHeld(_rig.ClaimFile(Key)), "the refused launch left the holder's claim as it was");
    }

    [Fact]
    public async Task The_claim_is_taken_before_the_base_is_resolved_so_a_busy_key_wins_over_a_bad_baseAsync()
    {
        await using FileStream held = await TakeAsync(Key);

        LaunchException ex = await _rig.RefusedAsync(TrainRig.Success(), o =>
        {
            o.WorktreeKey = Key;
            o.WorktreeBase = "no-such-ref";
        });

        Assert.Contains("is busy", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("no-such-ref", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_claim_is_taken_before_a_failed_predecessors_hold_is_readAsync()
    {
        // The state is read from the claim only once the claim is held: a held key is busy whatever its file says.
        await using (FileStream seed = await TakeAsync(Key))
        {
            await WorktreeTrain.WriteStateAsync(seed, new WorktreeTrain.State(Key, _rig.WorktreePath(Key), Key, "/runs/old", "error"));
        }

        await using FileStream held = await TakeAsync(Key);

        LaunchException ex = await _rig.RefusedAsync(TrainRig.Success(), o => o.WorktreeKey = Key);

        Assert.Contains("is busy", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("--after", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_launch_on_another_key_goes_on_while_a_key_is_heldAsync()
    {
        await using FileStream held = await TakeAsync(Key);

        (int code, _, JsonObject s) = await _rig.LaunchAsync(TrainRig.Success(), o => o.WorktreeKey = "epic-2");

        Assert.Equal(0, code);
        Assert.Equal("epic-2", WorktreeOf(s)["key"]!.GetValue<string>());
        Assert.True(WorktreeTrain.ClaimHeld(_rig.ClaimFile(Key)));
    }

    [Fact]
    public async Task The_claim_is_an_exclusive_lock_one_holder_at_a_time_taken_again_once_let_goAsync()
    {
        string claim = _rig.ClaimFile(Key);
        Assert.Equal(WorktreeTrain.ClaimPath(_rig.Repo, Key), claim);

        await using (FileStream first = await TakeAsync(Key))
        {
            Assert.Equal(EntryType.Regular, NativeMethods.EntryOf(claim)?.Type);
            Assert.Equal(V2HomeFiles.Mode600, File.GetUnixFileMode(claim));
            Assert.True(WorktreeTrain.ClaimHeld(claim));

            LaunchException busy = await Assert.ThrowsAsync<LaunchException>(async () => await TakeAsync(Key));
            Assert.Contains("is busy", busy.Message, StringComparison.Ordinal);
            Assert.True(Program.IsLaunchFailure(busy));
        }

        Assert.False(WorktreeTrain.ClaimHeld(claim));
        await using FileStream third = await TakeAsync(Key);
        Assert.True(third.CanWrite);
        Assert.True(File.Exists(claim), "the file stays; only the lock is let go");
    }

    [Fact]
    public async Task A_claim_that_is_a_symbolic_link_refuses_and_writes_nothing_through_itAsync()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "the held open is Linux only");
        string target = Path.Combine(_rig.Root, "target");
        _ = Directory.CreateDirectory(_rig.ClaimsFolder);
        _ = File.CreateSymbolicLink(_rig.ClaimFile(Key), target);

        _ = await Assert.ThrowsAnyAsync<Exception>(async () => await TakeAsync(Key));

        Assert.False(File.Exists(target));
        Assert.True(WorktreeTrain.ClaimHeld(_rig.ClaimFile(Key)), "an entry that cannot be opened counts as held");
    }

    [Fact]
    public async Task A_claims_folder_that_is_a_symbolic_link_refusesAsync()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "symbolic links");
        string elsewhere = _rig.Dirs.Create("lw-elsewhere");
        _ = Directory.CreateDirectory(_rig.WorktreesFolder);
        _ = Directory.CreateSymbolicLink(_rig.ClaimsFolder, elsewhere);

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await TakeAsync(Key));

        Assert.Contains("symbolic link", ex.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFileSystemEntries(elsewhere));
    }

    [Fact]
    public async Task The_claim_is_released_when_the_run_endsAsync()
    {
        (int code, _, _) = await _rig.LaunchAsync(TrainRig.Success(), o => o.WorktreeKey = Key);

        Assert.Equal(0, code);
        Assert.True(File.Exists(_rig.ClaimFile(Key)));
        Assert.False(WorktreeTrain.ClaimHeld(_rig.ClaimFile(Key)));
        await using FileStream again = await TakeAsync(Key);
        Assert.True(again.CanWrite);
    }

    [Fact]
    public async Task The_claim_is_released_when_the_run_ends_in_errorAsync()
    {
        (int code, _, JsonObject s) = await _rig.LaunchAsync(TrainRig.Failure(), o => o.WorktreeKey = Key);

        Assert.NotEqual(0, code);
        Assert.NotEqual("success", s["status"]!.GetValue<string>(), StringComparer.Ordinal);
        Assert.False(WorktreeTrain.ClaimHeld(_rig.ClaimFile(Key)));
    }

    [Fact]
    public async Task The_claim_is_held_while_the_worker_runsAsync()
    {
        string probe = Path.Combine(_rig.Root, "claim-probe");
        // The worker's own shell tries the lock the way the sweep does (flock(1) is not assumed): it lists the claim file.
        (int code, _, _) = await _rig.LaunchAsync(TrainRig.Success("ls '" + _rig.ClaimsFolder + "' > '" + probe + "'"), o => o.WorktreeKey = Key);

        Assert.Equal(0, code);
        Assert.Equal(Key + ".lock", (await File.ReadAllTextAsync(probe, Token)).Trim());
    }

    [Fact]
    public async Task A_key_and_its_folder_holding_twin_share_one_claimAsync()
    {
        Assert.Equal(WorktreeTrain.Token("repo/a"), WorktreeTrain.Token("repo-a"));
        await using FileStream held = await TakeAsync("repo/a");

        LaunchException twin = await Assert.ThrowsAsync<LaunchException>(async () => await TakeAsync("repo-a"));

        Assert.Contains("is busy", twin.Message, StringComparison.Ordinal);
        Assert.Equal(WorktreeTrain.ClaimPath(_rig.Repo, WorktreeTrain.Token("repo/a")), WorktreeTrain.ClaimPath(_rig.Repo, WorktreeTrain.Token("repo-a")));
        Assert.True(WorktreeTrain.ClaimHeld(_rig.ClaimFile("repo-a")));
    }

    [Fact]
    public async Task A_launch_on_the_twin_of_a_held_key_refuses_busy_Async()
    {
        await using FileStream held = await TakeAsync("repo/a");

        LaunchException ex = await _rig.RefusedAsync(TrainRig.Success(), o => o.WorktreeKey = "repo-a");

        Assert.Contains("is busy", ex.Message, StringComparison.Ordinal);
        await _rig.AssertNothingMadeAsync("repo-a");
    }

    [Fact]
    public async Task The_twin_of_a_keyed_worktree_that_exists_refuses_and_leaves_the_first_treeAsync()
    {
        (int first, _, _) = await _rig.LaunchAsync(TrainRig.Success("echo mine > mine.txt"), o => o.WorktreeKey = "repo/a");
        Assert.Equal(0, first);

        _ = await _rig.RefusedAsync(TrainRig.Success(), o => o.WorktreeKey = "repo-a");

        Assert.Equal("mine", (await File.ReadAllTextAsync(Path.Combine(_rig.WorktreePath("repo-a"), "mine.txt"), Token)).Trim());
        _ = Assert.Single(Directory.GetFiles(_rig.ClaimsFolder));
    }

    // ---- the keyed worktree is reused on the next launch (D32: "created ... on first use and reused after")

    [Fact]
    public async Task A_second_launch_on_the_same_key_continues_in_the_keyed_worktree_it_madeAsync()
    {
        (int first, _, _) = await _rig.LaunchAsync(TrainRig.Success("echo one > one.txt"), o => o.WorktreeKey = Key);
        Assert.Equal(0, first);

        (int second, _, JsonObject s) = await _rig.LaunchAsync(TrainRig.Success("echo two > two.txt"), o => o.WorktreeKey = Key);

        Assert.Equal(0, second);
        Assert.Equal(_rig.WorktreePath(Key), WorktreeOf(s)["path"]!.GetValue<string>());
        Assert.True(File.Exists(Path.Combine(_rig.WorktreePath(Key), "one.txt")), "the predecessor's work stays");
        Assert.True(File.Exists(Path.Combine(_rig.WorktreePath(Key), "two.txt")));
    }

    // ---- Z32: a train is its key

    [Fact]
    public async Task A_task_that_names_other_tasks_in_a_dependency_graph_infers_no_trainAsync()
    {
        const string text = "task\ndepends on: #12\nblocked-by: epic-9\nafter: epic-8\nneeds: epic-7\nparent: #5\nrefs #6\n";

        (int code, _, JsonObject s) = await _rig.LaunchAsync(TrainRig.Success(), task: text);

        Assert.Equal(0, code);
        Assert.Null(s["worktree"]);
        Assert.False(Directory.Exists(Path.Combine(_rig.Root, ".worktrees")));
    }

    [Fact]
    public async Task A_key_with_no_other_declaration_stands_alone_and_makes_only_its_own_worktree_and_claimAsync()
    {
        const string text = "task\ndepends on: #12\nblocked-by: epic-9\nafter: epic-8\n";

        (int code, _, JsonObject s) = await _rig.LaunchAsync(TrainRig.Success(), o => o.WorktreeKey = Key, text);

        Assert.Equal(0, code);
        Assert.Equal(Key, WorktreeOf(s)["key"]!.GetValue<string>());
        Assert.Equal([_rig.WorktreePath(Key)], [.. Directory.GetDirectories(_rig.WorktreesFolder).Where(d => !d.EndsWith(".claims", StringComparison.Ordinal))]);
        Assert.Equal([_rig.ClaimFile(Key)], Directory.GetFiles(_rig.ClaimsFolder));
        Assert.Equal(2, (await _rig.WorktreeListAsync()).Split('\n').Count(l => l.StartsWith("worktree ", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Two_keys_are_two_trains_the_one_does_not_hold_the_otherAsync()
    {
        (int a, _, _) = await _rig.LaunchAsync(TrainRig.Failure(), o => o.WorktreeKey = "epic-a");
        Assert.NotEqual(0, a);

        (int b, _, JsonObject s) = await _rig.LaunchAsync(TrainRig.Success(), o => o.WorktreeKey = "epic-b");

        Assert.Equal(0, b);
        Assert.Equal("epic-b", WorktreeOf(s)["key"]!.GetValue<string>());
    }
}
