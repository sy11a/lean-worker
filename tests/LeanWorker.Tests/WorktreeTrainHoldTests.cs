using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The worktree policy (epic #326, slice 7; Z33-Z35, D32) from the launch's side: a run judged on its own delta in a
/// shared (keyed) worktree, a failed run holding the train until the next launch names it (<c>--after</c>), and the
/// train's record in the summary.
/// </summary>
[Collection("launcher-process-state")]
[UnsupportedOSPlatform("windows")]
public sealed class WorktreeTrainHoldTests : IDisposable
{
    private const string Key = "epic-1";

    private readonly TrainRig _rig = TrainRig.CreateAsync().GetAwaiter().GetResult();

    public void Dispose() => _rig.Dispose();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static JsonObject WorktreeOf(JsonObject summary) => summary["worktree"]!.AsObject();

    private static string[] Changed(JsonObject summary) =>
        summary["changed_files"] is JsonArray a ? [.. a.Select(n => n!.GetValue<string>())] : [];

    private async Task<JsonObject> ClaimStateAsync(string token)
    {
        string text = await File.ReadAllTextAsync(_rig.ClaimFile(token), Token);
        return JsonNode.Parse(text)!.AsObject();
    }

    private async Task<WorktreeRun> KeyedWorktreeAsync(string key)
    {
        WorktreeRun run = await WorktreeTrain.WorktreeAsync(_rig.Repo, key, baseRef: null, _rig.Setup, reuse: false);
        return run;
    }

    private int RunDirCount() =>
        Directory.Exists(Path.Combine(_rig.Setup, "runs")) ? Directory.GetDirectories(Path.Combine(_rig.Setup, "runs")).Length : 0;

    // ---- Z33: a run is judged on its own delta

    [Fact]
    public async Task A_run_in_a_keyed_worktree_is_judged_on_what_it_changed_not_on_the_launchers_copies_or_the_base_treeAsync()
    {
        (int code, _, JsonObject s) = await _rig.LaunchAsync(TrainRig.Success("echo made > made.txt"), o => o.WorktreeKey = Key);

        Assert.Equal(0, code);
        Assert.Equal(["made.txt"], Changed(s));
        Assert.Empty(s["out_of_scope"] is JsonArray a ? a : []);
    }

    [Fact]
    public async Task A_keyed_run_that_changes_nothing_has_an_empty_deltaAsync()
    {
        (int code, _, JsonObject s) = await _rig.LaunchAsync(TrainRig.Success(), o => o.WorktreeKey = Key);

        Assert.Equal(0, code);
        Assert.Empty(Changed(s));
    }

    [Fact]
    public async Task A_run_in_a_keyed_worktree_that_writes_outside_its_write_scope_is_reported_on_its_own_changes_onlyAsync()
    {
        (int code, _, JsonObject s) = await _rig.LaunchAsync(TrainRig.Success("echo a > src.txt; echo b > other.txt"), o =>
        {
            o.WorktreeKey = Key;
            o.WriteScope.Add("src.txt");
        });

        Assert.Equal(["other.txt", "src.txt"], Changed(s));
        Assert.Equal(["other.txt"], s["out_of_scope"]!.AsArray().Select(n => n!.GetValue<string>()), StringComparer.Ordinal);
        Assert.Equal(0, code);
    }

    [Fact]
    public async Task The_write_scopes_snapshots_separate_the_runs_changes_from_what_was_already_dirty_in_the_shared_treeAsync()
    {
        WorktreeRun wt = await KeyedWorktreeAsync(Key);
        string dir = wt.WorktreePath;
        // What the train's earlier runs left: a dirty tracked file, an untracked file, both uncommitted.
        await File.WriteAllTextAsync(Path.Combine(dir, "README.md"), "dirty before the run\n", Token);
        await File.WriteAllTextAsync(Path.Combine(dir, "left.txt"), "left by the predecessor\n", Token);
        string launcherOwn = Path.Combine(dir, ".lean-worker");

        WriteScope.Snapshot before = (await WriteScope.TakeAsync(dir, launcherOwn))!;
        await File.WriteAllTextAsync(Path.Combine(dir, "new.txt"), "this run\n", Token);
        WriteScope.Snapshot after = (await WriteScope.TakeAsync(dir, launcherOwn))!;

        Assert.Equal(["new.txt"], WriteScope.Changed(before, after));
    }

    [Fact]
    public async Task A_further_edit_of_a_file_the_tree_already_held_dirty_counts_as_the_runs_ownAsync()
    {
        WorktreeRun wt = await KeyedWorktreeAsync(Key);
        string dir = wt.WorktreePath;
        await File.WriteAllTextAsync(Path.Combine(dir, "README.md"), "dirty before the run\n", Token);
        await File.WriteAllTextAsync(Path.Combine(dir, "left.txt"), "left by the predecessor\n", Token);
        string launcherOwn = Path.Combine(dir, ".lean-worker");

        WriteScope.Snapshot before = (await WriteScope.TakeAsync(dir, launcherOwn))!;
        await File.WriteAllTextAsync(Path.Combine(dir, "README.md"), "edited again by this run\n", Token);
        File.Delete(Path.Combine(dir, "left.txt"));
        WriteScope.Snapshot after = (await WriteScope.TakeAsync(dir, launcherOwn))!;

        Assert.Equal(["README.md", "left.txt"], WriteScope.Changed(before, after));
    }

    [Fact]
    public async Task A_git_writing_runs_judgement_anchors_on_the_launch_sha_of_the_keyed_branchAsync()
    {
        WorktreeRun wt = await KeyedWorktreeAsync(Key);
        string dir = wt.WorktreePath;
        string baseSha = await TrainRig.GitAsync(dir, "rev-parse", "HEAD");

        string? anchor = await WriteScope.BaseCommitAsync(dir);

        Assert.Equal(baseSha, anchor);
        await TrainRig.CommitAsync(dir, "work.txt", "work\n", "work");
        Assert.NotEqual(baseSha, await TrainRig.GitAsync(dir, "rev-parse", "HEAD"), StringComparer.Ordinal);
        string stat = (await WriteScope.BaseDiffStatAsync((await WriteScope.TakeAsync(dir))!, baseSha)) ?? string.Empty;
        Assert.Contains("work.txt", stat, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_git_writing_run_in_a_keyed_worktree_lands_its_commit_by_swap_on_the_launch_shaAsync()
    {
        WorktreeRun wt = await KeyedWorktreeAsync(Key);
        string dir = wt.WorktreePath;
        string baseSha = await TrainRig.GitAsync(dir, "rev-parse", "HEAD");
        string runDir = ResolvedPath.Of(_rig.Dirs.Create("lw-gi-run"));
        SandboxPaths paths = new(dir, _rig.Dirs.Create("lw-gi-home"), Path.Combine(_rig.Dirs.Create("lw-gi-state"), "server.password"), runDir, NativeMethods.EffectiveUid());
        GitImport.Plan? planned = await GitImport.PlanAsync(paths);
        Assert.SkipWhen(planned is null, "the import has no plan for a linked worktree");
        GitImport.Plan plan = planned;
        Assert.Equal(baseSha, plan.BaseSha);
        Assert.Equal(Key, plan.Branch);

        string common = Path.Combine(_rig.Repo, ".git", "objects");
        Dictionary<string, string> sandboxed = new(StringComparer.Ordinal)
        {
            ["GIT_DIR"] = paths.GitCopy,
            ["GIT_WORK_TREE"] = dir,
            ["GIT_OBJECT_DIRECTORY"] = Path.Combine(paths.GitCopy, "objects"),
            ["GIT_ALTERNATE_OBJECT_DIRECTORIES"] = common,
        };
        await File.WriteAllTextAsync(Path.Combine(dir, "work.txt"), "work\n", Token);
        _ = await GitWithAsync(dir, sandboxed, "add", "work.txt");
        _ = await GitWithAsync(dir, sandboxed, "commit", "-q", "-m", "worker");
        string made = await GitWithAsync(dir, sandboxed, "rev-parse", "HEAD");

        string? refused = await GitImport.ImportAsync(plan, []);

        Assert.True(refused is null, refused);
        Assert.Equal(made, await TrainRig.GitAsync(_rig.Repo, "rev-parse", "refs/heads/" + Key));
    }

    [Fact]
    public async Task A_git_writing_run_whose_keyed_branch_moved_since_the_launch_is_refused_and_the_branch_stays_where_it_isAsync()
    {
        WorktreeRun wt = await KeyedWorktreeAsync(Key);
        string dir = wt.WorktreePath;
        string baseSha = await TrainRig.GitAsync(dir, "rev-parse", "HEAD");
        string runDir = ResolvedPath.Of(_rig.Dirs.Create("lw-gi-run"));
        SandboxPaths paths = new(dir, _rig.Dirs.Create("lw-gi-home"), Path.Combine(_rig.Dirs.Create("lw-gi-state"), "server.password"), runDir, NativeMethods.EffectiveUid());
        GitImport.Plan? planned = await GitImport.PlanAsync(paths);
        Assert.SkipWhen(planned is null, "the import has no plan for a linked worktree");
        GitImport.Plan plan = planned;

        string next = await TrainRig.GitAsync(dir, "commit-tree", "HEAD^{tree}", "-p", "HEAD", "-m", "worker");
        await File.WriteAllTextAsync(Path.Combine(paths.GitCopy, "refs", "heads", Key), next + "\n", Token);
        _ = Directory.CreateDirectory(Path.Combine(paths.GitCopy, "objects", "pack"));
        // Someone else moved the train's branch after the launch.
        await TrainRig.CommitAsync(dir, "other.txt", "other\n", "other");
        string moved = await TrainRig.GitAsync(_rig.Repo, "rev-parse", "refs/heads/" + Key);

        string? refused = await GitImport.ImportAsync(plan, []);

        Assert.NotNull(refused);
        Assert.Contains("not the launch-time " + baseSha, refused, StringComparison.Ordinal);
        Assert.Equal(moved, await TrainRig.GitAsync(_rig.Repo, "rev-parse", "refs/heads/" + Key));
    }

    private static async Task<string> GitWithAsync(string dir, Dictionary<string, string> environment, params string[] args)
    {
        System.Diagnostics.ProcessStartInfo psi = new("git") { WorkingDirectory = dir, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string arg in (string[])["-c", "user.name=T", "-c", "user.email=t@example.invalid", "-c", "commit.gpgsign=false", "-c", "core.hooksPath=/dev/null", .. args])
        {
            psi.ArgumentList.Add(arg);
        }

        foreach ((string name, string value) in environment)
        {
            psi.Environment[name] = value;
        }

        using System.Diagnostics.Process process = System.Diagnostics.Process.Start(psi)!;
        Task<string> stdout = process.StandardOutput.ReadToEndAsync(Token);
        Task<string> stderr = process.StandardError.ReadToEndAsync(Token);
        await process.WaitForExitAsync(Token);
        Assert.True(process.ExitCode is 0, "git " + string.Join(' ', args) + ": " + await stderr);
        return (await stdout).Trim();
    }

    // ---- Z34: a failed run holds the train

    [Fact]
    public async Task A_run_that_ends_success_is_recorded_in_the_claim_and_holds_nothingAsync()
    {
        (int code, _, JsonObject s) = await _rig.LaunchAsync(TrainRig.Success(), o => o.WorktreeKey = Key);

        Assert.Equal(0, code);
        JsonObject state = await ClaimStateAsync(Key);
        Assert.Equal(Key, state["key"]!.GetValue<string>());
        Assert.Equal(_rig.WorktreePath(Key), state["worktree"]!.GetValue<string>());
        Assert.Equal(Key, state["branch"]!.GetValue<string>());
        Assert.Equal(s["run_dir"]!.GetValue<string>(), state["last_run"]!.GetValue<string>());
        Assert.Equal("success", state["last_status"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_run_that_does_not_end_success_is_recorded_in_the_claim_with_the_status_it_ended_inAsync()
    {
        (int code, _, JsonObject s) = await _rig.LaunchAsync(TrainRig.Failure("echo partial > partial.txt"), o => o.WorktreeKey = Key);

        Assert.NotEqual(0, code);
        JsonObject state = await ClaimStateAsync(Key);
        Assert.Equal(s["run_dir"]!.GetValue<string>(), state["last_run"]!.GetValue<string>());
        Assert.Equal(s["status"]!.GetValue<string>(), state["last_status"]!.GetValue<string>());
        Assert.NotEqual("success", state["last_status"]!.GetValue<string>(), StringComparer.Ordinal);
    }

    [Fact]
    public async Task After_a_failed_run_the_next_launch_on_the_key_refuses_until_it_names_that_runAsync()
    {
        (_, _, JsonObject failed) = await _rig.LaunchAsync(TrainRig.Failure("echo partial > partial.txt"), o => o.WorktreeKey = Key);
        string leaf = Path.GetFileName(failed["run_dir"]!.GetValue<string>());
        int runs = RunDirCount();
        string marker = Path.Combine(_rig.Root, "worker-ran");
        string headBefore = await TrainRig.GitAsync(_rig.WorktreePath(Key), "rev-parse", "HEAD");

        LaunchException ex = await _rig.RefusedAsync(TrainRig.Success("touch '" + marker + "'"), o => o.WorktreeKey = Key);

        Assert.Contains("holds the run", ex.Message, StringComparison.Ordinal);
        Assert.Contains("--after " + leaf, ex.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(marker), "the worker must not run");
        Assert.Equal(runs, RunDirCount());
        // The launcher never resets a worktree: the predecessor's work stays, HEAD and branch as they were.
        Assert.Equal("partial", (await File.ReadAllTextAsync(Path.Combine(_rig.WorktreePath(Key), "partial.txt"), Token)).Trim());
        Assert.Equal(headBefore, await TrainRig.GitAsync(_rig.WorktreePath(Key), "rev-parse", "HEAD"));
        Assert.True(Directory.Exists(_rig.WorktreePath(Key)));
        Assert.True(await _rig.BranchExistsAsync(Key));
        Assert.False(WorktreeTrain.ClaimHeld(_rig.ClaimFile(Key)), "the refused launch gives the claim back");
        // And the hold stays until it is named: a second refusal says the same.
        LaunchException again = await _rig.RefusedAsync(TrainRig.Success(), o => o.WorktreeKey = Key);
        Assert.Contains("--after " + leaf, again.Message, StringComparison.Ordinal);
        Assert.Equal(leaf, Path.GetFileName((await ClaimStateAsync(Key))["last_run"]!.GetValue<string>()));
    }

    [Theory]
    [InlineData("some-other-run")]
    [InlineData("")]
    public async Task A_launch_that_names_another_run_than_the_failed_one_refuses_naming_bothAsync(string other)
    {
        (_, _, JsonObject failed) = await _rig.LaunchAsync(TrainRig.Failure(), o => o.WorktreeKey = Key);
        string leaf = Path.GetFileName(failed["run_dir"]!.GetValue<string>());

        LaunchException ex = await _rig.RefusedAsync(TrainRig.Success(), o =>
        {
            o.WorktreeKey = Key;
            o.AfterRun = other;
        });

        Assert.Contains(other.Length is 0 ? "--after " : other, ex.Message, StringComparison.Ordinal);
        Assert.Contains("is not the run the worktree key", ex.Message, StringComparison.Ordinal);
        Assert.Contains("--after " + leaf, ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_launch_that_names_the_failed_run_by_its_dir_or_its_folder_name_goes_on_and_records_itAsync(bool full)
    {
        (_, _, JsonObject failed) = await _rig.LaunchAsync(TrainRig.Failure("echo partial > partial.txt"), o => o.WorktreeKey = Key);
        string runDir = failed["run_dir"]!.GetValue<string>();
        string named = full ? runDir : Path.GetFileName(runDir);

        (int code, _, JsonObject s) = await _rig.LaunchAsync(TrainRig.Success("echo more > more.txt"), o =>
        {
            o.WorktreeKey = Key;
            o.AfterRun = named;
        });

        Assert.Equal(0, code);
        Assert.Equal(named, s["after_run"]!.GetValue<string>());
        Assert.True(File.Exists(Path.Combine(_rig.WorktreePath(Key), "partial.txt")), "the predecessor's work stays");
        Assert.True(File.Exists(Path.Combine(_rig.WorktreePath(Key), "more.txt")));
        Assert.Equal("success", (await ClaimStateAsync(Key))["last_status"]!.GetValue<string>());
    }

    [Fact]
    public async Task After_a_run_that_ended_success_the_next_launch_on_the_key_needs_no_afterAsync()
    {
        (int first, _, _) = await _rig.LaunchAsync(TrainRig.Success("echo one > one.txt"), o => o.WorktreeKey = Key);
        Assert.Equal(0, first);

        (int second, _, JsonObject s) = await _rig.LaunchAsync(TrainRig.Success("echo two > two.txt"), o => o.WorktreeKey = Key);

        Assert.Equal(0, second);
        Assert.False(s.ContainsKey("after_run"));
    }

    [Theory]
    [InlineData("error")]
    [InlineData("out-of-scope")]
    [InlineData("timeout")]
    [InlineData("budget")]
    public void A_predecessor_that_ended_in_any_status_but_success_holds_the_train(string status)
    {
        WorktreeTrain.State state = new(Key, "/wt", Key, "/runs/20261213-000000-job", status);

        LaunchException ex = Assert.Throws<LaunchException>(() => WorktreeTrain.RefuseHeldFailure(state, Key, after: null));

        Assert.True(Program.IsLaunchFailure(ex));
        Assert.Contains("--after 20261213-000000-job", ex.Message, StringComparison.Ordinal);
        Assert.Contains(status, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_claim_with_no_state_a_success_or_no_run_holds_nothing()
    {
        WorktreeTrain.RefuseHeldFailure(state: null, Key, after: null);
        WorktreeTrain.RefuseHeldFailure(new WorktreeTrain.State(Key, "/wt", Key, "/runs/r", "success"), Key, after: null);
        WorktreeTrain.RefuseHeldFailure(new WorktreeTrain.State(Key, "/wt", Key, LastRun: null, LastStatus: null), Key, after: null);
        WorktreeTrain.RefuseHeldFailure(new WorktreeTrain.State(Key, "/wt", Key, "/runs/r", LastStatus: null), Key, after: null);
        // A name given where nothing holds is no refusal either.
        WorktreeTrain.RefuseHeldFailure(new WorktreeTrain.State(Key, "/wt", Key, "/runs/r", "success"), Key, after: "anything");
    }

    [Fact]
    public void The_failed_run_is_named_by_its_run_dir_or_by_the_dir_s_own_name_and_nothing_else()
    {
        WorktreeTrain.State state = new(Key, "/wt", Key, "/runs/20261213-000000-job", "error");

        WorktreeTrain.RefuseHeldFailure(state, Key, "/runs/20261213-000000-job");
        WorktreeTrain.RefuseHeldFailure(state, Key, "20261213-000000-job");
        _ = Assert.Throws<LaunchException>(() => WorktreeTrain.RefuseHeldFailure(state, Key, "000000-job"));
        _ = Assert.Throws<LaunchException>(() => WorktreeTrain.RefuseHeldFailure(state, Key, "/runs/20261213-000000-other"));
        _ = Assert.Throws<LaunchException>(() => WorktreeTrain.RefuseHeldFailure(state, Key, "20261213-000000-JOB"));
    }

    [Fact]
    public void The_after_option_is_read_as_the_run_it_names()
    {
        Assert.Equal("20261213-000000-job", Options.Parse(["--after", "20261213-000000-job"]).AfterRun);
        Assert.Null(Options.Parse(["--no-gate"]).AfterRun);
    }

    [Theory]
    [InlineData("not json at all")]
    [InlineData("[1, 2]")]
    [InlineData("{\"key\": \"epic-1\"}")]
    [InlineData("{\"key\": \"other\", \"worktree\": \"/w\", \"branch\": \"b\"}")]
    public async Task A_claim_whose_state_does_not_read_as_this_keys_refuses_and_nothing_is_madeAsync(string content)
    {
        _ = Directory.CreateDirectory(_rig.ClaimsFolder);
        await File.WriteAllTextAsync(_rig.ClaimFile(Key), content, Token);

        // A text that is no JSON at all comes out as the parser's own exception (a launch failure all the same, exit 2).
        Exception ex = await Assert.ThrowsAnyAsync<Exception>(async () => await _rig.LaunchAsync(TrainRig.Success(), o => o.WorktreeKey = Key));

        Assert.True(Program.IsLaunchFailure(ex));
        await _rig.AssertNothingMadeAsync(Key);
        Assert.False(WorktreeTrain.ClaimHeld(_rig.ClaimFile(Key)));
    }

    // ---- the run's summary carries the train

    [Fact]
    public async Task A_keyed_runs_summary_carries_the_key_and_the_pull_request_unit_beside_the_usual_worktree_fieldsAsync()
    {
        (int code, string stdout, JsonObject s) = await _rig.LaunchAsync(TrainRig.Success(), o => o.WorktreeKey = Key);

        Assert.Equal(0, code);
        JsonObject wt = WorktreeOf(s);
        Assert.Equal(["path", "branch", "action", "reason", "key", "pull_request"], wt.Select(kv => kv.Key), StringComparer.Ordinal);
        Assert.Equal(_rig.WorktreePath(Key), wt["path"]!.GetValue<string>());
        Assert.Equal(Key, wt["branch"]!.GetValue<string>());
        Assert.Equal(Key, wt["key"]!.GetValue<string>());
        Assert.Equal("train", wt["pull_request"]!.GetValue<string>());
        Assert.Contains($"worktree: kept train {_rig.WorktreePath(Key)}", stdout.Split('\n'), StringComparer.Ordinal);
        Assert.Contains(RunAsyncGolden.Notes_(s), n => n.Contains("key " + Key, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("task")]
    [InlineData("train")]
    public async Task The_pull_request_unit_is_what_the_repository_says_and_train_when_it_says_nothingAsync(string unit)
    {
        _rig.WriteConfig("\"worktree\": {\"pullRequest\": \"" + unit + "\"}");

        (_, _, JsonObject s) = await _rig.LaunchAsync(TrainRig.Success(), o => o.WorktreeKey = Key);

        Assert.Equal(unit, WorktreeOf(s)["pull_request"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_keyed_run_that_left_its_tree_empty_still_keeps_it_for_the_train_and_the_run_never_removes_itAsync()
    {
        (int code, _, JsonObject s) = await _rig.LaunchAsync(TrainRig.Success(), o => o.WorktreeKey = Key);

        Assert.Equal(0, code);
        Assert.Equal("kept", WorktreeOf(s)["action"]!.GetValue<string>());
        Assert.Equal("train", WorktreeOf(s)["reason"]!.GetValue<string>());
        Assert.True(Directory.Exists(_rig.WorktreePath(Key)));
        Assert.True(await _rig.BranchExistsAsync(Key));
        Assert.Contains("- worktree: kept train " + _rig.WorktreePath(Key), TrainRig.Lines(s).Split('\n'), StringComparer.Ordinal);
    }

    [Fact]
    public async Task A_keyed_run_that_ends_in_error_keeps_the_worktree_for_the_train_toAsync()
    {
        (_, _, JsonObject s) = await _rig.LaunchAsync(TrainRig.Failure(), o => o.WorktreeKey = Key);

        Assert.Equal("kept", WorktreeOf(s)["action"]!.GetValue<string>());
        Assert.Equal("train", WorktreeOf(s)["reason"]!.GetValue<string>());
        Assert.True(Directory.Exists(_rig.WorktreePath(Key)));
    }

    [Fact]
    public async Task A_launch_that_dies_after_the_worktree_was_made_keeps_it_and_gives_the_claim_backAsync()
    {
        string bin = Path.Combine(_rig.Repo, "gatebin");
        _ = Directory.CreateDirectory(bin);
        string gate = Path.Combine(_rig.Root, "gate.sh");
        await File.WriteAllTextAsync(gate, "#!/bin/sh\nexit 0\n", Token);
        File.SetUnixFileMode(gate, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        RunAsyncGolden.WriteProfile(_rig.Setup, "test", GateLoopTests.GateProfile(gate));
        string marker = Path.Combine(_rig.Root, "worker-ran");
        string? oldPath = Environment.GetEnvironmentVariable("PATH");
        try
        {
            LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await _rig.LaunchAsync(TrainRig.Success("touch '" + marker + "'"), o =>
            {
                o.WorktreeKey = Key;
                o.Profile = "test";
                Environment.SetEnvironmentVariable("PATH", bin + Path.PathSeparator + oldPath);
            }));

            Assert.Contains("is inside the working tree", ex.Message, StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", oldPath);
        }

        Assert.False(File.Exists(marker), "the worker must not run");
        Assert.True(Directory.Exists(_rig.WorktreePath(Key)), "a train's worktree is never decided over, not even by a dying launch");
        Assert.True(await _rig.BranchExistsAsync(Key));
        Assert.False(WorktreeTrain.ClaimHeld(_rig.ClaimFile(Key)));
    }

    [Fact]
    public async Task A_run_owned_worktree_of_the_task_default_carries_no_key_and_no_unitAsync()
    {
        _rig.WriteConfig("\"worktree\": {\"default\": \"task\", \"pullRequest\": \"task\"}");

        (_, _, JsonObject s) = await _rig.LaunchAsync(TrainRig.Success("echo x > x.txt"), o => o.Name = "job");

        Assert.Equal(["path", "branch", "action", "reason"], WorktreeOf(s).Select(kv => kv.Key), StringComparer.Ordinal);
    }

    [Fact]
    public async Task A_run_without_after_has_no_after_run_in_its_summaryAsync()
    {
        (_, _, JsonObject s) = await _rig.LaunchAsync(TrainRig.Success(), o => o.WorktreeKey = Key);

        Assert.False(s.ContainsKey("after_run"));
    }

    [Fact]
    public async Task The_run_named_with_after_lands_in_the_new_runs_summary_on_a_fresh_keyAsync()
    {
        (int code, _, JsonObject s) = await _rig.LaunchAsync(TrainRig.Success(), o =>
        {
            o.WorktreeKey = Key;
            o.AfterRun = "20261213-000000-earlier";
        });

        Assert.Equal(0, code);
        Assert.Equal("20261213-000000-earlier", s["after_run"]!.GetValue<string>());
    }
}
