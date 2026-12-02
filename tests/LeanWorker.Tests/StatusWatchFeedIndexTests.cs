using System.Globalization;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The watch feed's index loop when a read fails (P3-10 review M6): the last rows are kept, the failure and the time
/// of the first failure since the last good read are recorded for the header, the live rows read stale while reads
/// fail, and a good read clears both. The feed has no server (its sleeps take 5 ms of real time).
/// </summary>
public sealed class StatusWatchFeedIndexTests : IDisposable
{
    private const string Failure = "the index folder cannot be listed";

    private static readonly StatusMerge.Scope _all = new(ExtraRows: true, Track: null);

    private readonly FakeProcRoot _proc = new();
    private readonly FakeClock _clock = new(StatusDocs.Now);
    private readonly StatusScope.Listing _listing =
        StatusMergeTests.Listing(since: null, StatusMergeTests.Run("run-live"), StatusMergeTests.Run("run-ended", state: "error", endedAgo: TimeSpan.FromMinutes(2)));

    private int _failing = 1;
    private int _reads;

    public void Dispose() => _proc.Dispose();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private async Task<StatusScope.Listing?> ReadIndexAsync()
    {
        await Task.Yield();
        _ = Interlocked.Increment(ref _reads);
        return Volatile.Read(ref _failing) is 1 ? throw new IOException(Failure) : _listing;
    }

    private WatchFeed NewFeed()
    {
        StatusReader reader = new(_proc.Fs, _clock, FakeProcRoot.DefaultBoot);
        return new WatchFeed(StatusSources.None, reader, _listing, async () => await ReadIndexAsync(), TimeSpan.FromSeconds(7),
            async (_, t) => await Task.Delay(TimeSpan.FromMilliseconds(5), TimeProvider.System, t));
    }

    // The table states of the rows of `listing` merged with `inputs`.
    private static string[] States(StatusScope.Listing listing, StatusMerge.Inputs inputs) =>
        [.. StatusMerge.Fill(StatusMerge.Merge(listing, inputs, _all).Rows, inputs).Select(r => r.Unified!.State)];

    [Fact]
    public async Task A_failed_index_read_keeps_the_last_rows_names_the_failure_and_its_time_and_a_good_read_clears_itAsync()
    {
        StatusMerge.Inputs failed;
        StatusMerge.Inputs later;
        StatusMerge.Inputs recovered;
        StatusScope.Listing kept;
        WatchFeed feed = NewFeed();
        await using (feed)
        {
            feed.Start(Token);
            await RealTime.UntilAsync(() => feed.Inputs().IndexProblem is not null, "the failed index read");
            failed = feed.Inputs();
            kept = feed.Index;
            // Later failures keep the first one's time.
            _clock.Advance(TimeSpan.FromMinutes(3));
            int seen = Volatile.Read(ref _reads);
            await RealTime.UntilAsync(() => Volatile.Read(ref _reads) > seen + 1, "more failed reads");
            later = feed.Inputs();
            Volatile.Write(ref _failing, 0);
            await RealTime.UntilAsync(() => feed.Inputs().IndexProblem is null, "a good index read");
            recovered = feed.Inputs();
        }

        string at = StatusDocs.Now.ToString("HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        Assert.Equal("run index reads failing since " + at + " (" + Failure + "); its runs are shown as last read, live ones stale", failed.IndexProblem);
        Assert.Equal(failed.IndexProblem, later.IndexProblem);
        Assert.Equal(["run-live", "run-ended"], kept.Rows.Select(r => r.Name), StringComparer.Ordinal);
        Assert.Contains(failed.IndexProblem!, StatusMerge.Merge(kept, failed, _all).Note, StringComparison.Ordinal);
        Assert.Equal([StatusStates.Stale, "failed"], States(kept, failed), StringComparer.Ordinal);
        Assert.Equal([StatusStates.Running, "failed"], States(kept, recovered), StringComparer.Ordinal);
    }
}
