using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The flag rules of `status --lanes` (#344): each rule with the case that fires it and the near misses that must
/// not. A collision needs a provably dead holder record that was running when the claim was written.
/// </summary>
public sealed class LaneFlagsTests
{
    private const string Root = "/r/repo";

    /// <summary>
    /// When the claim of these cases was written.
    /// </summary>
    private static readonly DateTimeOffset _written = StatusDocs.Now.AddHours(-1);

    private static LaneBuilder Lane(bool main = true, bool claimed = true, string repo = "repo", string root = Root, params StatusRow[] runs)
    {
        LaneBuilder lane = new(main ? root : root + "-wt", root, repo, main)
        {
            Claim = claimed ? new LaneClaim(root + "/docs/handoff/next.md", _written, Title: null, []) : null,
        };
        lane.Runs.AddRange(runs);
        return lane;
    }

    private static StatusRow Row(string liveness, DateTimeOffset? started, DateTimeOffset? ended = null) =>
        new("/r/runs/x", "x", "state", liveness, Status: null, string.Empty, started, ended, Attention: false, Quiet: null);

    /// <summary>
    /// A live run started <paramref name="after"/> minutes after the claim was written.
    /// </summary>
    private static StatusRow Live(int after = 30) => Row(Liveness.Alive, _written.AddMinutes(after));

    /// <summary>
    /// A run that ended <paramref name="after"/> minutes after the claim was written.
    /// </summary>
    private static StatusRow Done(int after) => Row(Liveness.Gone, _written.AddMinutes(after - 1), _written.AddMinutes(after));

    /// <summary>
    /// A holder record started <paramref name="after"/> minutes after the claim was written (negative: before).
    /// </summary>
    private static ClaudeRecordSource.Record Holder(int after, string state = StatusStates.Lost, string? track = "repo", string? takenBy = null) =>
        new("/s/o.json", track, "session", 42, _written.AddMinutes(after), state, Problem: null) { TakenBy = takenBy };

    private static List<string> Attach(LaneBuilder lane, params ClaudeRecordSource.Record[] records)
    {
        LaneFlags.Attach([lane], [.. records]);
        return lane.Flags;
    }

    [Fact]
    public void The_flag_texts_are_fixed()
    {
        Assert.Equal("stale-claim (collision)", LaneFlags.Collision);
        Assert.Equal("stale-claim (idle)", LaneFlags.Idle);
        Assert.Equal("no-claim", LaneFlags.NoClaim);
    }

    [Theory]
    [InlineData(true, "repo")]
    [InlineData(false, "repo/repo-wt")]
    public void A_dead_holder_of_the_lanes_own_track_from_before_the_claim_and_a_live_run_after_it_collide(bool main, string track) =>
        Assert.Equal([LaneFlags.Collision], Attach(Lane(main: main, runs: Live()), Holder(-60, track: track)));

    [Theory]
    [InlineData(true, "repo/feat")]
    [InlineData(true, "repo/repo-wt")]
    [InlineData(true, "repo/repo")]
    [InlineData(false, "repo")]
    [InlineData(false, "repo/feat")]
    [InlineData(false, "other/repo-wt")]
    [InlineData(false, "a/repo/repo-wt")]
    [InlineData(false, null)]
    public void A_dead_record_of_a_track_that_does_not_name_the_lane_does_not_collide(bool main, string? track) =>
        Assert.Empty(Attach(Lane(main: main, runs: Live()), Holder(-60, track: track)));

    [Fact]
    public void A_newer_record_of_a_foreign_track_does_not_mask_the_lanes_own_dead_holder()
    {
        ClaudeRecordSource.Record foreign = Holder(-10, StatusStates.Running, track: "repo/repo-wt");

        Assert.Equal([LaneFlags.Collision], Attach(Lane(runs: Live()), Holder(-60), foreign));
    }

    [Fact]
    public void A_holder_started_at_the_very_time_of_the_claim_is_a_holder() =>
        Assert.Equal([LaneFlags.Collision], Attach(Lane(runs: Live()), Holder(0)));

    [Fact]
    public void No_record_at_all_is_no_proof_of_death() => Assert.Empty(Attach(Lane(runs: Live())));

    [Fact]
    public void A_dead_session_that_started_after_the_claim_is_an_heir_not_the_holder() =>
        Assert.Empty(Attach(Lane(runs: Live()), Holder(1)));

    [Theory]
    [InlineData(StatusStates.Running)]
    [InlineData(StatusStates.Stale)]
    public void A_holder_that_is_not_provably_dead_does_not_collide(string state) =>
        Assert.Empty(Attach(Lane(runs: Live()), Holder(-60, state)));

    [Fact]
    public void The_newest_holder_from_before_the_claim_is_the_one_judged()
    {
        Assert.Empty(Attach(Lane(runs: Live()), Holder(-60), Holder(-10, StatusStates.Running)));
        Assert.Empty(Attach(Lane(runs: Live()), Holder(-10, StatusStates.Running), Holder(-60)));
        Assert.Equal([LaneFlags.Collision], Attach(Lane(runs: Live()), Holder(-60, StatusStates.Running), Holder(-10)));
    }

    [Fact]
    public void A_running_session_started_after_the_claim_does_not_revive_the_dead_holder() =>
        Assert.Equal([LaneFlags.Collision], Attach(Lane(runs: Live()), Holder(-60), Holder(10, StatusStates.Running)));

    [Fact]
    public void A_refused_sessions_taken_file_is_no_holder() =>
        Assert.Empty(Attach(Lane(runs: Live()), Holder(-60, takenBy: "other")));

    [Theory]
    [InlineData("other")]
    [InlineData("repo2/feat")]
    [InlineData("a/b/c")]
    [InlineData(null)]
    public void A_record_of_another_or_no_repository_is_no_holder(string? track) =>
        Assert.Empty(Attach(Lane(runs: Live()), Holder(-60, track: track)));

    [Theory]
    [InlineData(true, "repo")]
    [InlineData(false, "repo/repo-wt")]
    public void A_holder_without_a_start_time_proves_nothing(bool main, string track) =>
        Assert.Empty(Attach(Lane(main: main, runs: Live()), Holder(-60, track: track) with { StartedAt = null }));

    [Theory]
    [InlineData(-5)]
    [InlineData(0)]
    public void A_live_run_not_started_after_the_claim_does_not_collide(int after) =>
        Assert.Empty(Attach(Lane(runs: Live(after)), Holder(-60)));

    [Theory]
    [InlineData(true, "repo")]
    [InlineData(false, "repo/repo-wt")]
    public void A_lane_of_an_unnamed_repository_never_collides(bool main, string track) =>
        Assert.Empty(Attach(Lane(main: main, repo: string.Empty, runs: Live()), Holder(-60, track: track)));

    [Fact]
    public void Only_the_lane_with_the_run_started_after_the_claim_collides()
    {
        LaneBuilder main = Lane(runs: Live(-5));
        LaneBuilder worktree = Lane(main: false, runs: Live());

        LaneFlags.Attach([main, worktree], [Holder(-60), Holder(-60, track: "repo/repo-wt")]);

        Assert.Empty(main.Flags);
        Assert.Equal([LaneFlags.Collision], worktree.Flags);
    }

    [Theory]
    [InlineData("repo", true)]
    [InlineData("repo/repo-wt", false)]
    public void A_dead_record_fires_only_the_lane_of_its_own_track_among_live_lanes(string track, bool onMain)
    {
        LaneBuilder main = Lane(runs: Live());
        LaneBuilder worktree = Lane(main: false, runs: Live());

        LaneFlags.Attach([main, worktree], [Holder(-60, track: track)]);

        Assert.Equal(onMain ? [LaneFlags.Collision] : [], main.Flags);
        Assert.Equal(onMain ? [] : [LaneFlags.Collision], worktree.Flags);
    }

    [Fact]
    public void A_dead_main_track_record_does_not_fire_the_worktree_with_the_only_run_after_the_claim()
    {
        LaneBuilder main = Lane(runs: Live(-5));
        LaneBuilder worktree = Lane(main: false, runs: Live());

        LaneFlags.Attach([main, worktree], [Holder(-60)]);

        Assert.Empty(main.Flags);
        Assert.Empty(worktree.Flags);
    }

    [Fact]
    public void A_claim_older_than_the_newest_finished_run_with_nothing_live_is_idle() =>
        Assert.Equal([LaneFlags.Idle], Attach(Lane(runs: [Done(-30), Done(30)])));

    [Theory]
    [InlineData(-30)]
    [InlineData(0)]
    public void A_claim_not_older_than_the_newest_finished_run_is_not_idle(int ended) =>
        Assert.Empty(Attach(Lane(runs: Done(ended))));

    [Fact]
    public void A_claim_with_no_finished_run_is_not_idle() => Assert.Empty(Attach(Lane()));

    [Fact]
    public void An_ended_run_without_an_end_time_counts_by_its_start()
    {
        Assert.Equal([LaneFlags.Idle], Attach(Lane(runs: Row(Liveness.Gone, _written.AddMinutes(5)))));
        Assert.Empty(Attach(Lane(runs: Row(Liveness.Gone, _written.AddMinutes(-5)))));
        Assert.Empty(Attach(Lane(runs: Row(Liveness.Gone, started: null))));
    }

    [Theory]
    [InlineData(Liveness.Alive)]
    [InlineData(Liveness.Unknown)]
    public void A_live_or_unjudged_run_anywhere_in_the_repository_holds_idle_back(string liveness)
    {
        LaneBuilder main = Lane(runs: Done(30));
        LaneBuilder worktree = Lane(main: false, runs: Row(liveness, _written.AddMinutes(-90)));

        LaneFlags.Attach([main, worktree], []);

        Assert.Empty(main.Flags);
        Assert.Empty(worktree.Flags);
    }

    [Fact]
    public void Idle_sits_on_the_main_lane_even_when_a_worktree_ran_the_finished_run()
    {
        LaneBuilder worktree = Lane(main: false, runs: Done(30));
        LaneBuilder main = Lane();

        LaneFlags.Attach([worktree, main], []);

        Assert.Equal([LaneFlags.Idle], main.Flags);
        Assert.Empty(worktree.Flags);
    }

    [Fact]
    public void Without_a_main_lane_idle_sits_on_the_first_lane_of_the_repository() =>
        Assert.Equal([LaneFlags.Idle], Attach(Lane(main: false, runs: Done(30))));

    [Fact]
    public void Repositories_are_judged_apart()
    {
        LaneBuilder done = Lane(runs: Done(30));
        LaneBuilder busy = Lane(repo: "other", root: "/r/other", runs: Live());

        LaneFlags.Attach([done, busy], []);

        Assert.Equal([LaneFlags.Idle], done.Flags);
        Assert.Empty(busy.Flags);
    }

    [Fact]
    public void A_live_lane_without_a_claim_is_flagged() =>
        Assert.Equal([LaneFlags.NoClaim], Attach(Lane(claimed: false, runs: Live())));

    [Fact]
    public void A_live_lane_with_a_claim_has_no_flag() => Assert.Empty(Attach(Lane(runs: Live())));

    [Theory]
    [InlineData(Liveness.Gone)]
    [InlineData(Liveness.Unknown)]
    public void A_lane_without_a_claim_and_without_a_live_run_has_no_flag(string liveness) =>
        Assert.Empty(Attach(Lane(claimed: false, runs: Row(liveness, _written, _written))));

    [Fact]
    public void No_claim_marks_only_the_lane_that_is_live()
    {
        LaneBuilder main = Lane(claimed: false);
        LaneBuilder worktree = Lane(main: false, claimed: false, runs: Live());

        LaneFlags.Attach([main, worktree], []);

        Assert.Empty(main.Flags);
        Assert.Equal([LaneFlags.NoClaim], worktree.Flags);
    }

    [Fact]
    public void The_newest_record_owns_a_lane_and_one_without_a_start_time_never_replaces_it()
    {
        LaneBuilder lane = Lane();
        ClaudeRecordSource.Record newest = Holder(-10);

        lane.Own(Holder(-60) with { StartedAt = null });
        lane.Own(newest);
        lane.Own(Holder(-60));
        lane.Own(Holder(-60) with { StartedAt = null });

        Assert.Same(newest, lane.Built().Owner);
    }
}
