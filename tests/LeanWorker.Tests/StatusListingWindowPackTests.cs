using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The listing's window and the server's lookup order (#264): m1, a stale row and a row whose liveness cannot be told
/// are kept whatever their age, while an old legacy row (no status file, no other source) keeps the age rule; m12, the
/// session ids the lookups take come live runs first, then the rows the window shows, then the rest.
/// </summary>
public sealed class StatusListingWindowPackTests
{
    private static readonly DateTimeOffset _now = StatusDocs.Now;

    private static readonly TimeSpan _old = TimeSpan.FromDays(3);

    private static string[] Shown(params StatusRow[] rows)
    {
        using FakeProcRoot proc = new();
        StatusReader reader = new(proc.Fs, new FakeClock(_now), FakeProcRoot.DefaultBoot);
        StatusListing.Shown shown = StatusListing.Select(StatusMergeTests.Listing(TimeSpan.FromHours(1), rows), reader, _now, startedAfter: null);
        return [.. shown.Rows.Select(r => r.Name)];
    }

    [Fact]
    public void An_old_stale_row_and_an_old_row_of_unknown_liveness_stay_in_the_window()
    {
        StatusRow stale = StatusMergeTests.Run("run-stale", state: StatusStates.Stale, endedAgo: _old);
        StatusRow unknown = StatusMergeTests.Run("run-unknown", state: "success", endedAgo: _old) with { Liveness = Liveness.Unknown };
        StatusRow plain = StatusMergeTests.Run("run-plain", state: "success", endedAgo: _old);

        string[] names = Shown(stale, unknown, plain);

        Assert.Equal(["run-stale", "run-unknown"], names.Order(StringComparer.Ordinal), StringComparer.Ordinal);
    }

    [Fact]
    public void An_old_legacy_row_of_unknown_liveness_keeps_the_age_rule()
    {
        StatusRow legacy = StatusMergeTests.Run("run-legacy", state: "success", endedAgo: _old) with { Liveness = Liveness.Unknown, Status = null };
        StatusRow recent = StatusMergeTests.Run("run-recent", state: "success", endedAgo: TimeSpan.FromMinutes(5)) with { Liveness = Liveness.Unknown, Status = null };

        Assert.Equal(["run-recent"], Shown(legacy, recent), StringComparer.Ordinal);
    }

    [Fact]
    public void The_lookups_take_the_live_runs_then_the_window_then_the_rest()
    {
        using FakeProcRoot proc = new();
        StatusReader reader = new(proc.Fs, new FakeClock(_now), FakeProcRoot.DefaultBoot);
        // In the listing's order the old ones come first; they would use up the lookups of the rows on screen.
        StatusScope.Listing listing = StatusMergeTests.Listing(TimeSpan.FromHours(1),
            StatusMergeTests.Run("run-old2", "ses_old2", "success", endedAgo: _old),
            StatusMergeTests.Run("run-old1", "ses_old1", "success", endedAgo: _old),
            StatusMergeTests.Run("run-new", "ses_new", "success", endedAgo: TimeSpan.FromMinutes(5)),
            StatusMergeTests.Run("run-live", "ses_live"),
            StatusMergeTests.Run("run-none"));

        List<string> wanted = StatusListing.Wanted(listing, reader, _now, startedAfter: null);

        Assert.Equal(["ses_live", "ses_new", "ses_old2", "ses_old1"], wanted, StringComparer.Ordinal);
    }

    [Fact]
    public void Without_a_window_every_run_is_on_screen_and_only_the_live_ones_come_first()
    {
        using FakeProcRoot proc = new();
        StatusReader reader = new(proc.Fs, new FakeClock(_now), FakeProcRoot.DefaultBoot);
        StatusScope.Listing listing = StatusMergeTests.Listing(since: null,
            StatusMergeTests.Run("run-old", "ses_old", "success", endedAgo: _old),
            StatusMergeTests.Run("run-live", "ses_live"),
            StatusMergeTests.Run("run-twice", "ses_old", "success", endedAgo: _old));

        List<string> wanted = StatusListing.Wanted(listing, reader, _now, startedAfter: null);

        Assert.Equal(["ses_live", "ses_old"], wanted, StringComparer.Ordinal);
    }
}
