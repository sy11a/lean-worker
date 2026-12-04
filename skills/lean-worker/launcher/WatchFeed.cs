// What `status --watch` draws from on v2 (spec T4; plan P3-10): the latest read of each source, each kept up to date by
// a loop of its own, so the draw loop never waits on any source and one slow source holds up no other.
//   - the index: read again every interval (the v1 scope read; its file reads have their own deadlines, but a blocked
//     read is never awaited by the draw loop); a read that throws keeps the last rows, records the failure and its time
//     for the header, and the rows' live states read stale until a read succeeds;
//   - the server: a snapshot every interval, or at once when the events ask for one (a new session, a dropped stream);
//     a read that fails keeps the last sessions but marks them stale (Answered false), never lost; the connection is
//     opened again on the next round;
//   - the events (GET /api/event): applied to the EventOverlay as they come, on a connection of their own; a stream that
//     drops or ends is opened again after a pause that grows from 1 s to 30 s, and asks for a snapshot (as L3 re-reads);
//   - the files (undelivered wakes, records): every interval.
// Every change bumps Version, which the draw loop compares; Inputs() and Index are consistent copies taken under one
// lock. Stop() cancels the loops and does not wait for them: an index read blocked on a file is left to finish on its
// own thread (ReadBudget), its result dropped.

namespace LeanWorker;

internal sealed class WatchFeed : IAsyncDisposable
{
    /// <summary>
    /// The longest pause before the event stream is opened again.
    /// </summary>
    public static readonly TimeSpan MaxEventPause = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long the end of a watch waits for its loops.
    /// </summary>
    public static readonly TimeSpan StopWait = TimeSpan.FromSeconds(2);

    private readonly object _gate = new();
    private readonly StatusSources _sources;
    private readonly StatusReader _reader;
    private readonly Func<Task<StatusScope.Listing?>> _readIndex;
    private readonly TimeSpan _interval;
    private readonly Func<TimeSpan, CancellationToken, Task> _sleep;
    private readonly SemaphoreSlim _refresh = new(0, 1);
    private readonly CancellationTokenSource _stop = new();
    private readonly List<Task> _loops = [];
    private CancellationTokenSource? _linked;
    private StatusScope.Listing _index;
    private ServerSnapshot? _server;
    private UndeliveredWakes _wakes = UndeliveredWakes.None;
    private UndeliveredWakes _lastGoodWakes = UndeliveredWakes.None;
    private List<ClaudeRecordSource.Record> _records = [];
    private string? _recordsProblem;
    // #275: the Claude transcripts' reads, kept per (path, size, mtime) for the whole watch.
    private readonly ClaudeRecordSource.FillCache _fills = new();
    private string? _eventsProblem;
    private string? _indexProblem;
    private DateTimeOffset? _indexFailedAt;
    private long _version;

    /// <summary>
    /// The feed of one watch: <paramref name="first"/> is the scope's first read, <paramref name="readIndex"/> reads it
    /// again, <paramref name="sleep"/> is the host's (a test's moves its clock).
    /// </summary>
    public WatchFeed(StatusSources sources, StatusReader reader, StatusScope.Listing first, Func<Task<StatusScope.Listing?>> readIndex, TimeSpan interval,
        Func<TimeSpan, CancellationToken, Task> sleep)
    {
        _sources = sources;
        _reader = reader;
        _index = first;
        _readIndex = readIndex;
        _interval = interval;
        _sleep = sleep;
        Events = new EventOverlay(reader.Clock);
    }

    public EventOverlay Events { get; }

    /// <summary>
    /// Counts every change of any source (the events' included).
    /// </summary>
    public long Version => Interlocked.Read(ref _version) + Events.Version;

    /// <summary>
    /// The index's latest read.
    /// </summary>
    public StatusScope.Listing Index
    {
        get
        {
            lock (_gate)
            {
                return _index;
            }
        }
    }

    /// <summary>
    /// Why the event stream is not open right now (null while it is).
    /// </summary>
    public string? EventsProblem
    {
        get
        {
            lock (_gate)
            {
                return _eventsProblem;
            }
        }
    }

    /// <summary>
    /// The sources' latest reads with the events since, as one consistent copy.
    /// </summary>
    public StatusMerge.Inputs Inputs()
    {
        lock (_gate)
        {
            return new StatusMerge.Inputs(_server, _wakes, _records)
            {
                Events = Events.View(),
                IndexProblem = _indexProblem,
                RecordsProblem = _recordsProblem,
                LaunchProblem = _sources.LaunchProblem,
            };
        }
    }

    /// <summary>
    /// Starts the loops (the first file read and server snapshot happen in them at once, the index's first read is
    /// the one given).
    /// </summary>
    public void Start(CancellationToken stop)
    {
        _linked = CancellationTokenSource.CreateLinkedTokenSource(stop, _stop.Token);
        CancellationToken token = _linked.Token;
        _loops.Add(Task.Run(async () => await LoopAsync(async t => await IndexAsync(t).ConfigureAwait(false), readFirst: false, token).ConfigureAwait(false), CancellationToken.None));
        _loops.Add(Task.Run(async () => await LoopAsync(async t => await FilesAsync(t).ConfigureAwait(false), readFirst: true, token).ConfigureAwait(false), CancellationToken.None));
        if (!_sources.ServerConfigured)
        {
            return;
        }

        _loops.Add(Task.Run(async () => await ServerLoopAsync(token).ConfigureAwait(false), CancellationToken.None));
        _loops.Add(Task.Run(async () => await EventLoopAsync(token).ConfigureAwait(false), CancellationToken.None));
    }

    /// <summary>
    /// Stops every loop and waits up to <see cref="StopWait"/> for them; what they hold is released only when they all
    /// ended in that time (an index read blocked on a file is never waited for longer; the process ends soon after).
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        try
        {
            await Task.WhenAll(_loops).WaitAsync(StopWait, TimeProvider.System, CancellationToken.None).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return;
        }
        catch (OperationCanceledException)
        {
            // A loop that ended by the cancellation asked for here: the stop this watch requested, not an error.
        }

        _linked?.Dispose();
        _refresh.Dispose();
        _stop.Dispose();
    }

    /// <summary>
    /// Asks the server loop for a snapshot now (a second ask while one is pending is the same ask).
    /// </summary>
    public void RequestRefresh()
    {
        try
        {
            _ = _refresh.Release();
        }
        catch (SemaphoreFullException)
        {
            // One is pending already.
        }
    }

    private async Task LoopAsync(Func<CancellationToken, Task> step, bool readFirst, CancellationToken token)
    {
        bool first = true;
        while (!token.IsCancellationRequested)
        {
            try
            {
                if (!(first && readFirst))
                {
                    await _sleep(_interval, token).ConfigureAwait(false);
                }

                first = false;
                await step(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
            {
                // A failed read leaves the last one shown; the next round tries again.
            }
        }
    }

    /// <summary>
    /// One read of the index. A read that fails is recorded with its time (the header says so, and the last rows' live
    /// states read stale, M6) until a read succeeds; it is never swallowed silently.
    /// </summary>
    private async Task IndexAsync(CancellationToken token)
    {
        StatusScope.Listing? listing;
        try
        {
            listing = await _readIndex().ConfigureAwait(false);
        }
        catch (Exception ex) when (ServerSource.Usable(ex, token))
        {
            lock (_gate)
            {
                // The time of the first failure since the last good read.
                _indexFailedAt ??= _reader.Clock.GetUtcNow();
                string at = _indexFailedAt.Value.ToString("HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture);
                _indexProblem = $"run index reads failing since {at} ({TerminalText.Clean(ex.Message, 200)}); its runs are shown as last read, live ones stale";
            }

            Bump();
            return;
        }

        token.ThrowIfCancellationRequested();
        lock (_gate)
        {
            _index = listing ?? _index with { Rows = [] };
            _indexProblem = null;
            _indexFailedAt = null;
        }

        Bump();
    }

    private Task FilesAsync(CancellationToken token)
    {
        StatusSources.Files files = _sources.ReadAll(_reader, _fills);
        token.ThrowIfCancellationRequested();
        lock (_gate)
        {
            // #265 m7: a read of the wake log that failed keeps the last good set's marks, with its problem in the header.
            _wakes = files.Wakes.KeepingLast(_lastGoodWakes);
            _lastGoodWakes = files.Wakes.Failed ? _lastGoodWakes : files.Wakes;
            _records = files.Records;
            _recordsProblem = files.RecordsProblem;
        }

        Bump();
        return Task.CompletedTask;
    }

    /// <summary>
    /// The server's snapshots: one at once, then one every interval or on a refresh request.
    /// </summary>
    private async Task ServerLoopAsync(CancellationToken token)
    {
        IStatusServer? api = null;
        try
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    api = await SnapshotAsync(api, token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ServerSource.Usable(ex, token))
                {
                    // No exception ends the loop: the round is dropped, the connection opened again on the next one,
                    // and the last snapshot reads stale (never a fresh-looking row after a failed round).
                    api?.Dispose();
                    api = null;
                    lock (_gate)
                    {
                        if (_server is { } last)
                        {
                            _server = last with { Answered = false, Problem = ServerSource.Problem(ex) };
                        }
                    }

                    Bump();
                }

                await PauseAsync(token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // The watch is over.
        }
        finally
        {
            api?.Dispose();
        }
    }

    /// <summary>
    /// One snapshot through <paramref name="api"/> (opened when null); returns the connection to keep (null after a
    /// failure, so the next round opens a new one).
    /// </summary>
    private async Task<IStatusServer?> SnapshotAsync(IStatusServer? api, CancellationToken token)
    {
        string? problem = null;
        IStatusServer? opened = null;
        if (api is null)
        {
            (api, problem) = await _sources.OpenAsync(token).ConfigureAwait(false);
            opened = api;
        }

        ServerSnapshot snapshot;
        long mark;
        try
        {
            mark = Events.Mark();
            // #264 m12: the live runs' and the window's sessions are looked up first, within the lookups' bound.
            List<string> wanted = StatusListing.Wanted(Index, _reader, _reader.Clock.GetUtcNow(), startedAfter: null);
            snapshot = (await _sources.SnapshotAsync(api, problem, wanted, _reader.Clock, token).ConfigureAwait(false))!;
            opened = null;
        }
        finally
        {
            // A connection this round opened is not the caller's to dispose when the round throws.
            opened?.Dispose();
        }
        lock (_gate)
        {
            // A source that stops answering marks its rows stale, never lost: the last sessions stay, stale.
            _server = snapshot.Answered || _server is not { Answered: true } last ? snapshot : last with { Answered = false, Problem = snapshot.Problem };
        }

        if (snapshot.Answered)
        {
            // #264 m3: a session the snapshot does not show running loses a step its events left behind.
            Events.Settle(mark, snapshot.Active);
        }
        else
        {
            api?.Dispose();
            api = null;
        }

        Bump();
        return api;
    }

    private async Task PauseAsync(CancellationToken token)
    {
        using CancellationTokenSource wait = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task asked = _refresh.WaitAsync(wait.Token);
        Task slept = _sleep(_interval, wait.Token);
        _ = await Task.WhenAny(asked, slept).ConfigureAwait(false);
        await wait.CancelAsync().ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        try
        {
            await Task.WhenAll(asked, slept).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The other one ended the pause.
        }
    }

    /// <summary>
    /// The events: one stream at a time, opened again after a pause when it drops or ends; each drop asks for a
    /// snapshot, since events may have been missed.
    /// </summary>
    private async Task EventLoopAsync(CancellationToken token)
    {
        // The waits are 1, 2, 4, 8, 16, 30, 30 s; a stream that stayed open longer than the longest wait starts again at 1 s.
        TimeSpan first = TimeSpan.FromSeconds(1);
        TimeSpan next = first;
        while (!token.IsCancellationRequested)
        {
            long opened = _reader.Clock.GetTimestamp();
            string problem;
            try
            {
                problem = await StreamAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // The watch is over: a read cancelled mid-stream (mid-chunk) is its own request, not a failure.
                return;
            }
            catch (Exception ex) when (ServerSource.Usable(ex, token))
            {
                // No exception ends the loop (an event the overlay could not apply, say): the stream is opened again.
                problem = "events: " + ServerSource.Problem(ex);
            }

            if (token.IsCancellationRequested)
            {
                return;
            }

            SetEventsProblem(problem);
            RequestRefresh();
            TimeSpan pause = _reader.Clock.GetElapsedTime(opened) > MaxEventPause ? first : next;
            next = Min(pause * 2, MaxEventPause);
            try
            {
                await _sleep(pause, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
        }
    }

    /// <summary>
    /// One stream to its end; returns why it ended.
    /// </summary>
    private async Task<string> StreamAsync(CancellationToken token)
    {
        (IStatusServer? api, string? problem) = await _sources.OpenAsync(token).ConfigureAwait(false);
        if (api is null)
        {
            return "events: " + (problem ?? "the server cannot be reached");
        }

        using (api)
        {
            try
            {
                SetEventsProblem(problem: null);
                await foreach (System.Text.Json.Nodes.JsonObject ev in api.EventsAsync(token).ConfigureAwait(false))
                {
                    if (Events.Apply(ev))
                    {
                        RequestRefresh();
                    }
                }

                return "events: the stream ended";
            }
            catch (Exception ex) when (ServerSource.Usable(ex, token))
            {
                return "events: " + ServerSource.Problem(ex);
            }
        }
    }

    private void SetEventsProblem(string? problem)
    {
        lock (_gate)
        {
            _eventsProblem = problem;
        }

        Bump();
    }

    private void Bump() => _ = Interlocked.Increment(ref _version);

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;
}
