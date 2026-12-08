using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// `status --lanes` (#344) over a real temp repository (<see cref="LaneRig"/>): the JSON shape, which lane a run,
/// an owner and a claim belong to, the census of the owner's directory, and that the view writes nothing.
/// </summary>
public sealed class LaneViewTests : IAsyncLifetime
{
    private static readonly TimeSpan _hour = TimeSpan.FromHours(1);

    private LaneRig _rig = null!;

    public async ValueTask InitializeAsync() => _rig = await LaneRig.CreateAsync();

    public ValueTask DisposeAsync()
    {
        _rig.Dispose();
        return ValueTask.CompletedTask;
    }

    private static string[] Keys(JsonNode? node) => [.. node!.AsObject().Select(p => p.Key)];

    private static string?[] Paths(JsonObject document) => [.. LaneRig.Lanes(document).Select(lane => (string?)lane["path"])];

    [Fact]
    public async Task The_document_is_a_status_list_of_scope_lanes_without_decisions_unless_askedAsync()
    {
        JsonObject doc = await _rig.DocumentAsync();

        Assert.Equal(["schema", "generated_at", "scope", "lanes"], Keys(doc));
        Assert.Equal("lean-worker.status-list/1", (string?)doc["schema"]);
        Assert.Equal(StatusDocs.Stamp(StatusDocs.Now), (string?)doc["generated_at"]);
        Assert.Equal("lanes", (string?)doc["scope"]);
        _ = Assert.Single(LaneRig.Lanes(doc));
    }

    private static JsonObject Run(JsonObject lane, string name) =>
        Assert.Single(LaneRig.Lanes(new JsonObject { ["lanes"] = lane["runs"]!.DeepClone() }), run => string.Equals((string?)run["name"], name, StringComparison.Ordinal));

    [Fact]
    public async Task A_lane_row_carries_its_checkout_and_run_countsAsync()
    {
        string worktree = await _rig.WorktreeAsync("feat", "feature/x");
        _ = _rig.Run("live", worktree);
        _ = _rig.Run("done", worktree, startedAgo: TimeSpan.FromHours(3), endedAgo: TimeSpan.FromHours(2));

        JsonObject lane = LaneRig.Lane(await _rig.DocumentAsync(), worktree);

        Assert.Equal(["repo", "repo_root", "lane", "path", "main", "branch", "live_runs", "ended_runs", "runs", "owner", "claim", "flags"], Keys(lane));
        Assert.Equal("repo", (string?)lane["repo"]);
        Assert.Equal(_rig.Main, (string?)lane["repo_root"]);
        Assert.Equal("feat", (string?)lane["lane"]);
        Assert.False((bool)lane["main"]!);
        Assert.Equal("feature/x", (string?)lane["branch"]);
        Assert.Equal(1, (int)lane["live_runs"]!);
        Assert.Equal(1, (int)lane["ended_runs"]!);
        Assert.Equal([LaneFlags.NoClaim], LaneRig.Flags(lane));
    }

    [Fact]
    public async Task The_run_rows_of_a_lane_carry_identity_state_and_timesAsync()
    {
        string worktree = await _rig.WorktreeAsync("feat", "feature/x");
        string live = _rig.Run("live", worktree);
        _ = _rig.Run("done", worktree, startedAgo: TimeSpan.FromHours(3), endedAgo: TimeSpan.FromHours(2));

        JsonObject lane = LaneRig.Lane(await _rig.DocumentAsync(), worktree);

        JsonObject run = Run(lane, "live");
        Assert.Equal(["id", "name", "dir", "chain_id", "round", "state", "liveness", "started_at", "ended_at"], Keys(run));
        Assert.Equal(Path.GetFileName(live), (string?)run["id"]);
        Assert.Equal(live, (string?)run["dir"]);
        Assert.Equal(Path.GetFileName(live), (string?)run["chain_id"]);
        Assert.Equal(1, (int)run["round"]!);
        Assert.Equal("alive", (string?)run["liveness"]);
        Assert.Equal(StatusDocs.Stamp(StatusDocs.Now.AddMinutes(-5)), (string?)run["started_at"]);
        Assert.Null(run["ended_at"]);
        JsonObject done = Run(lane, "done");
        Assert.Equal("gone", (string?)done["liveness"]);
        Assert.Equal(StatusDocs.Stamp(StatusDocs.Now.AddHours(-2)), (string?)done["ended_at"]);
    }

    [Fact]
    public async Task The_owner_and_claim_of_a_lane_carry_their_fieldsAsync()
    {
        string worktree = await _rig.WorktreeAsync("feat", "feature/x");
        string claim = LaneRig.Handoff(_rig.Main, "next.md", _hour, "# The claim\n\n## Next steps\n\nfirst\nsecond\nthird\n");
        _rig.Record("repo/feat", "session-1", 4001, TimeSpan.FromHours(2), running: true, cwd: worktree);

        JsonObject lane = LaneRig.Lane(await _rig.DocumentAsync(), worktree);

        JsonObject owner = lane["owner"]!.AsObject();
        Assert.Equal(["track", "session_id", "pid", "state", "cwd", "cwd_match", "started_at"], Keys(owner));
        Assert.Equal("repo/feat", (string?)owner["track"]);
        Assert.Equal("session-1", (string?)owner["session_id"]);
        Assert.Equal(4001, (int)owner["pid"]!);
        Assert.Equal("running", (string?)owner["state"]);
        Assert.Equal(worktree, (string?)owner["cwd"]);
        Assert.True((bool)owner["cwd_match"]!);
        Assert.Equal(StatusDocs.Stamp(StatusDocs.Now.AddHours(-2)), (string?)owner["started_at"]);

        JsonObject read = lane["claim"]!.AsObject();
        Assert.Equal(["path", "mtime", "title", "steps"], Keys(read));
        Assert.Equal(claim, (string?)read["path"]);
        Assert.Equal(StatusDocs.Stamp(StatusDocs.Now - _hour), (string?)read["mtime"]);
        Assert.Equal("The claim", (string?)read["title"]);
        Assert.Equal("""["first","second"]""", read["steps"]!.ToJsonString());
    }

    [Fact]
    public async Task An_empty_lane_has_null_owner_and_claim_and_empty_runs_and_flagsAsync()
    {
        JsonObject lane = LaneRig.Lane(await _rig.DocumentAsync(), _rig.Main);

        Assert.Equal("main", (string?)lane["lane"]);
        Assert.True((bool)lane["main"]!);
        Assert.Equal("main", (string?)lane["branch"]);
        Assert.Null(lane["owner"]);
        Assert.Null(lane["claim"]);
        Assert.Empty(lane["runs"]!.AsArray());
        Assert.Empty(lane["flags"]!.AsArray());
    }

    [Theory]
    [InlineData("repo/feat", true)]
    [InlineData("repo", false)]
    public async Task The_flags_reach_the_rows_and_the_plain_headerAsync(string track, bool collides)
    {
        string worktree = await _rig.WorktreeAsync("feat", "feature/x");
        _ = LaneRig.Handoff(_rig.Main, "next.md", _hour);
        _ = _rig.Run("live", worktree);
        _rig.Record(track, "dead", 4002, TimeSpan.FromHours(2), running: false);

        JsonObject doc = await _rig.DocumentAsync();
        (int code, string plain) = await _rig.CallAsync(cwd: null, "--lanes");

        Assert.Equal(collides ? [LaneFlags.Collision] : [], LaneRig.Flags(LaneRig.Lane(doc, worktree)));
        Assert.Empty(LaneRig.Flags(LaneRig.Lane(doc, _rig.Main)));
        Assert.Equal(0, code);
        string flagged = collides ? "1" : "0";
        Assert.StartsWith($"lean-worker status: lanes, 2 lanes, 1 with live runs, {flagged} flagged\n", plain, StringComparison.Ordinal);
        Assert.Equal(collides, plain.Contains(LaneFlags.Collision, StringComparison.Ordinal));
        Assert.Contains("docs/handoff/next.md", plain, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("repo", "main")]
    [InlineData("repo/feat", "feat")]
    [InlineData("repo/no-such-lane", null)]
    [InlineData("other/feat", null)]
    public async Task A_record_owns_and_can_collide_on_the_same_lane_its_track_namesAsync(string track, string? named)
    {
        string feat = await _rig.WorktreeAsync("feat", "feature/x");
        string beside = await _rig.WorktreeAsync("beside", "feature/y");
        _ = LaneRig.Handoff(_rig.Main, "next.md", _hour);
        _ = _rig.Run("on-main", runsRoot: Path.Combine(_rig.Main, ".lean-worker"));
        _ = _rig.Run("on-feat", feat);
        _ = _rig.Run("on-beside", beside);
        _rig.Record(track, "dead", 4002, TimeSpan.FromHours(2), running: false);

        List<JsonObject> lanes = LaneRig.Lanes(await _rig.DocumentAsync());

        string[] expected = named is null ? [] : [named];
        string[] owned = [.. lanes.Where(lane => lane["owner"] is not null).Select(lane => (string)lane["lane"]!)];
        string[] collided = [.. lanes.Where(lane => LaneRig.Flags(lane).Contains(LaneFlags.Collision, StringComparer.Ordinal)).Select(lane => (string)lane["lane"]!)];
        Assert.Equal(expected, owned);
        Assert.Equal(expected, collided);
    }

    [Fact]
    public async Task The_main_lane_comes_first_and_the_branches_are_toldAsync()
    {
        string named = await _rig.WorktreeAsync("b-named", "feature/b");
        string detached = await _rig.WorktreeAsync("a-detached", branch: null);
        string plain = _rig.Folder(".worktrees", "repo", "c-plain");

        JsonObject doc = await _rig.DocumentAsync();

        Assert.Equal([_rig.Main, detached, named, plain], Paths(doc));
        Assert.Equal("detached", (string?)LaneRig.Lane(doc, detached)["branch"]);
        Assert.Equal("feature/b", (string?)LaneRig.Lane(doc, named)["branch"]);
    }

    [Fact]
    public async Task A_caller_in_a_worktree_sees_the_main_checkout_and_the_worktrees_beside_itAsync()
    {
        string one = await _rig.WorktreeAsync("one", "feature/one");
        string two = await _rig.WorktreeAsync("two", "feature/two");

        Assert.Equal([_rig.Main, one, two], Paths(await _rig.DocumentAsync(one)));
    }

    [Fact]
    public async Task A_run_goes_to_the_lane_of_the_worktree_it_recorded_whatever_else_it_saysAsync()
    {
        string worktree = await _rig.WorktreeAsync("feat", "feature/x");
        _ = _rig.Run("wt", worktree, track: "repo", runsRoot: Path.Combine(_rig.Main, ".lean-worker"));

        JsonObject doc = await _rig.DocumentAsync();

        Assert.Equal(["wt"], LaneRig.RunNames(LaneRig.Lane(doc, worktree)));
        Assert.Empty(LaneRig.RunNames(LaneRig.Lane(doc, _rig.Main)));
    }

    [Fact]
    public async Task A_run_without_a_worktree_goes_to_the_main_lane_by_its_run_dir_or_trackAsync()
    {
        _ = _rig.Run("by-dir", runsRoot: Path.Combine(_rig.Main, ".lean-worker"));
        _ = _rig.Run("by-track", track: "repo/some-name");
        _ = _rig.Run("by-key", keys: ["track:repo"]);
        _ = _rig.Run("unplaced");
        _ = _rig.Run("other-track", track: "elsewhere", keys: ["track:elsewhere"]);
        _ = _rig.Run("look-alike", runsRoot: Path.Combine(_rig.Main, ".lean-worker-old"));

        JsonObject doc = await _rig.DocumentAsync();

        // A run nothing places is in no lane at all.
        JsonObject lane = Assert.Single(LaneRig.Lanes(doc));
        Assert.Equal(["by-dir", "by-key", "by-track"], LaneRig.RunNames(lane));
    }

    [Fact]
    public async Task The_runs_no_lane_takes_are_counted_in_the_header_and_listed_as_unplacedAsync()
    {
        _ = LaneRig.Handoff(_rig.Main, "next.md", _hour);
        _ = _rig.Run("placed", track: "repo");
        string lost = _rig.Run("lost");
        _ = _rig.Run("other-track", endedAgo: TimeSpan.FromMinutes(1), track: "elsewhere", keys: ["track:elsewhere"]);

        JsonObject doc = await _rig.DocumentAsync();
        (int code, string plain) = await _rig.CallAsync(cwd: null, "--lanes");

        Assert.Equal(0, code);
        Assert.StartsWith("lean-worker status: lanes, 1 lanes, 1 with live runs, 0 flagged, 2 runs in no lane\n", plain, StringComparison.Ordinal);
        Assert.Equal(["schema", "generated_at", "scope", "lanes", "unplaced"], Keys(doc));
        Assert.Equal(["placed"], LaneRig.RunNames(Assert.Single(LaneRig.Lanes(doc))));
        JsonObject unplaced = doc["unplaced"]!.AsObject();
        Assert.Equal(["count", "runs"], Keys(unplaced));
        Assert.Equal(2, (int)unplaced["count"]!);
        Assert.Equal(["lost", "other-track"], LaneRig.RunNames(unplaced));
        JsonObject row = Run(unplaced, "lost");
        Assert.Equal(["id", "name", "dir", "chain_id", "round", "state", "liveness", "started_at", "ended_at"], Keys(row));
        Assert.Equal(lost, (string?)row["dir"]);
    }

    [Fact]
    public async Task With_every_run_placed_neither_the_header_nor_the_document_speaks_of_unplaced_onesAsync()
    {
        _ = _rig.Run("placed", track: "repo");
        _ = LaneRig.Handoff(_rig.Main, "next.md", _hour);

        JsonObject doc = await _rig.DocumentAsync();
        (_, string plain) = await _rig.CallAsync(cwd: null, "--lanes");

        Assert.Equal(["schema", "generated_at", "scope", "lanes"], Keys(doc));
        Assert.StartsWith("lean-worker status: lanes, 1 lanes, 1 with live runs, 0 flagged\n", plain, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_run_names_a_lane_of_another_repository_and_that_repositorys_main_checkoutAsync()
    {
        string main = Path.Combine(_rig.Base, "other");
        await LaneRig.InitAsync(main);
        string worktree = _rig.Folder(".worktrees", "other", "w");
        _ = _rig.Run("there", worktree);

        JsonObject doc = await _rig.DocumentAsync();

        Assert.Equal([main, worktree, _rig.Main], Paths(doc));
        Assert.Equal(["there"], LaneRig.RunNames(LaneRig.Lane(doc, worktree)));
        Assert.Equal("other", (string?)LaneRig.Lane(doc, worktree)["repo"]);
    }

    [Fact]
    public async Task A_worktree_whose_main_checkout_is_gone_is_a_lane_aloneAsync()
    {
        string worktree = _rig.WorktreePath("w", "gone");
        _ = _rig.Run("orphan", worktree, endedAgo: _hour);

        JsonObject doc = await _rig.DocumentAsync();
        JsonObject lane = LaneRig.Lane(doc, worktree);

        Assert.Equal(2, LaneRig.Lanes(doc).Count);
        Assert.Equal("gone", (string?)lane["repo"]);
        Assert.Equal(Path.Combine(_rig.Base, "gone"), (string?)lane["repo_root"]);
        Assert.Null(lane["branch"]);
        Assert.Equal(["orphan"], LaneRig.RunNames(lane));
    }

    [Fact]
    public async Task A_run_in_a_tree_outside_the_layout_gets_a_lane_of_no_repository_listed_lastAsync()
    {
        string tree = _rig.Folder("aaa-loose");
        _ = _rig.Run("loose", tree);

        JsonObject doc = await _rig.DocumentAsync();
        JsonObject lane = LaneRig.Lanes(doc)[^1];

        Assert.Equal(tree, (string?)lane["path"]);
        Assert.Null(lane["repo"]);
        Assert.Null(lane["repo_root"]);
        Assert.False((bool)lane["main"]!);
        Assert.Equal("aaa-loose", (string?)lane["lane"]);
        Assert.Equal(["loose"], LaneRig.RunNames(lane));
        Assert.Equal([LaneFlags.NoClaim], LaneRig.Flags(lane));
    }

    [Fact]
    public async Task An_owner_track_names_its_lane_and_the_newest_record_winsAsync()
    {
        string worktree = await _rig.WorktreeAsync("feat", "feature/x");
        _rig.Record("repo", "main-old", 4001, TimeSpan.FromHours(3), running: false);
        _rig.Record("repo", "main-new", 4002, TimeSpan.FromHours(2), running: false);
        _rig.Record("repo", "main-refused", 4003, TimeSpan.FromMinutes(1), running: false, takenBy: "main-new");
        _rig.Record("repo/feat", "feat", 4004, TimeSpan.FromHours(1), running: false);
        _rig.Record("repo/no-such-lane", "nowhere", 4005, TimeSpan.FromMinutes(2), running: false);

        JsonObject doc = await _rig.DocumentAsync();

        Assert.Equal("main-new", (string?)LaneRig.Lane(doc, _rig.Main)["owner"]!["session_id"]);
        Assert.Equal("feat", (string?)LaneRig.Lane(doc, worktree)["owner"]!["session_id"]);
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("/", true)]
    [InlineData("/sub", false)]
    [InlineData("-elsewhere", false)]
    public async Task The_owners_directory_matches_only_the_lane_itselfAsync(string suffix, bool match)
    {
        string cwd = _rig.Main + suffix;
        _rig.Record("repo", "s", 4001, _hour, running: true, cwd: cwd);

        JsonNode owner = LaneRig.Lane(await _rig.DocumentAsync(), _rig.Main)["owner"]!;
        (_, string plain) = await _rig.CallAsync(cwd: null, "--lanes");

        Assert.Equal(cwd, (string?)owner["cwd"]);
        Assert.Equal(match, (bool)owner["cwd_match"]!);
        Assert.Equal(!match, plain.Contains("(cwd elsewhere)", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_running_owner_whose_directory_cannot_be_read_has_no_cwd_verdictAsync()
    {
        _rig.Record("repo", "s", 4001, _hour, running: true);

        JsonNode owner = LaneRig.Lane(await _rig.DocumentAsync(), _rig.Main)["owner"]!;

        Assert.Equal("running", (string?)owner["state"]);
        Assert.Null(owner["cwd"]);
        Assert.Null(owner["cwd_match"]);
    }

    [Fact]
    public async Task A_lost_owner_gets_no_census_even_when_its_pid_has_a_directoryAsync()
    {
        _rig.Record("repo", "s", 4001, _hour, running: false);
        _rig.Proc.Add(4001, startTicks: 1);
        _rig.Cwd(4001, _rig.Main);

        JsonNode owner = LaneRig.Lane(await _rig.DocumentAsync(), _rig.Main)["owner"]!;

        Assert.Equal("lost", (string?)owner["state"]);
        Assert.Null(owner["cwd"]);
        Assert.Null(owner["cwd_match"]);
    }

    [Fact]
    public async Task The_claim_is_the_newest_markdown_of_the_main_checkouts_handoff_folder_by_write_timeAsync()
    {
        string worktree = await _rig.WorktreeAsync("feat", "feature/x");
        string newest = LaneRig.Handoff(_rig.Main, "a-first-by-name.md", _hour, "no heading\n## Queue\nqueued\n");
        _ = LaneRig.Handoff(_rig.Main, "z-last-by-name.md", TimeSpan.FromHours(2));
        _ = LaneRig.Handoff(_rig.Main, "notes.txt", TimeSpan.FromMinutes(1));
        _ = LaneRig.Handoff(worktree, "own.md", TimeSpan.FromMinutes(1));

        JsonObject doc = await _rig.DocumentAsync();

        foreach (JsonObject lane in LaneRig.Lanes(doc))
        {
            Assert.Equal(newest, (string?)lane["claim"]!["path"]);
            Assert.Null(lane["claim"]!["title"]);
            Assert.Equal("""["queued"]""", lane["claim"]!["steps"]!.ToJsonString());
        }
    }

    [Fact]
    public async Task The_view_writes_nothing_and_reaps_no_pointerAsync()
    {
        _ = _rig.Run("ancient", startedAgo: TimeSpan.FromDays(31), endedAgo: TimeSpan.FromDays(30), track: "repo");
        _ = LaneRig.Handoff(_rig.Main, "next.md", _hour);
        string[] before = StatusIndexRig.Snapshot(_rig.State, Path.Combine(_rig.Main, "docs"), Path.Combine(_rig.Base, "elsewhere"));

        _ = await _rig.DocumentAsync();

        Assert.Equal(before, StatusIndexRig.Snapshot(_rig.State, Path.Combine(_rig.Main, "docs"), Path.Combine(_rig.Base, "elsewhere")));
    }
}
