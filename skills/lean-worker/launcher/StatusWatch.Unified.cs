// `status --watch` as the one table (spec T1, T4; plan P3-10), when an opencode 2 server is configured, a Claude record
// exists or a wake is open; the v1 watch (StatusWatch.cs) is unchanged otherwise. The sources are kept up to date by WatchFeed (the
// server's snapshots and GET /api/event, the index, the files, each on its own loop); this loop only draws and reads
// keys: it redraws when any source or the footer changed (Version), when the window was resized, and once a second for
// the TIME column, and it never awaits a source. The two actions (interrupt, message) are WatchActions'; q with one in
// flight waits for its answer up to CallWait (q again abandons it) and prints the answer, or "outcome unknown", on the
// restored terminal; a stop signal (Ctrl+C is SIGINT on Unix) with one in flight does the same (N1: the first signal
// does not end the process or cut the call, a second abandons the wait, a third ends the process). The v1 watch hands
// over to this one when an open wake or a record appears (N3). With output
// redirected: one line per change of a row's state, as the v1 line mode, from the same feed (no actions: no terminal).

using System.Runtime.CompilerServices;

namespace LeanWorker;

internal sealed partial class StatusWatch
{
    /// <summary>
    /// How often the line mode looks for a change.
    /// </summary>
    private static readonly TimeSpan _linePoll = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// Whether the watch draws the one table: a server is configured, or the state directory holds a Claude record or
    /// an open wake (M4: the wakes stay marked when runtime.json's opencode2 block is broken or removed).
    /// </summary>
    private bool UnifiedWanted()
    {
        StatusSources sources = settings.Sources;
        if (sources.ServerConfigured)
        {
            return true;
        }

        if (sources.StateRoot is null)
        {
            return false;
        }

        (UndeliveredWakes wakes, List<ClaudeRecordSource.Record> records) = sources.ReadFiles(reader);
        return records.Count > 0 || wakes.Open.Count > 0;
    }

    private async Task<int> UnifiedAsync(StatusScope.Listing first, Func<Task<StatusScope.Listing?>> read)
    {
        WatchFeed feed = new(settings.Sources, reader, first, read, settings.Interval, host.Sleep);
        ConfiguredAsyncDisposable disposal = feed.ConfigureAwait(false);
        await using (disposal)
        {
            return host.Terminal.OutputRedirected
                ? await UnifiedLinesAsync(feed).ConfigureAwait(false)
                : await UnifiedTableAsync(feed).ConfigureAwait(false);
        }
    }

    private async Task<int> UnifiedTableAsync(WatchFeed feed)
    {
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(host.Cancel);
        // N1: an action's call ends on its own deadline, or once the watch is over (its final line fixed), never on a
        // stop signal or the host's token by itself (so the final line does not race the call's cancellation).
        using CancellationTokenSource over = new();
        WatchActions actions = new(async token => await settings.Sources.OpenAsync(token).ConfigureAwait(false), over.Token);
        using IDisposable signals = host.Terminal.OnSignals(() => StopUnified(stop, actions), () => _resized = true);
        feed.Start(stop.Token);
        bool restored = false;
        try
        {
            await output.WriteAsync(Enter).ConfigureAwait(false);
            await DrawLoopAsync(feed, actions, stop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // Stopped while a frame was written: the terminal is restored below.
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
        {
            // #269 N1-a: any other end of the draw loop (an IOException on a tty gone after SIGHUP, say) still restores the
            // terminal, prints the final line and ends the call in flight; a closed output then ends the watch as the
            // line mode's does, any other failure is thrown again.
            Restore();
            restored = true;
            await FinishAsync(actions, over).ConfigureAwait(false);
            if (ex is IOException or ObjectDisposedException)
            {
                return 0;
            }

            throw;
        }
        finally
        {
            if (!restored)
            {
                Restore();
            }
        }

        await FinishAsync(actions, over).ConfigureAwait(false);
        return 0;
    }

    /// <summary>
    /// M3, N1: the answer of an action waited for at quit, or "outcome unknown" for one abandoned, on the restored
    /// terminal. An action still in flight however the loop ended (a second signal, the host's token, an exception of
    /// the draw loop) counts as abandoned at quit, so its line is printed too; then its call is ended.
    /// </summary>
    private async Task FinishAsync(WatchActions actions, CancellationTokenSource over)
    {
        if (actions.InFlight)
        {
            actions.Quitting();
        }

        string? final = actions.FinalLine();
        await over.CancelAsync().ConfigureAwait(false);
        if (final is null)
        {
            return;
        }

        try
        {
            await output.WriteLineAsync("lean-worker status: " + TerminalText.Clean(final, StatusText.ScopeLimit)).ConfigureAwait(false);
            await output.FlushAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // A closed output: nothing to print on.
        }
    }

    private async Task DrawLoopAsync(WatchFeed feed, WatchActions actions, CancellationToken stop)
    {
        long drawn = -1;
        long second = -1;
        List<StatusRow> rows = [];
        // M3: q with an action in flight waits for its answer (up to CallWait on the watch's clock; the call itself is
        // bounded by CallWait too); a second q abandons it.
        DateTimeOffset? quitBy = null;
        while (!stop.IsCancellationRequested)
        {
            DateTimeOffset now = reader.Clock.GetUtcNow();
            quitBy ??= SignalQuit(actions, now);
            if (Waited(quitBy, actions, now))
            {
                return;
            }

            long version = feed.Version + actions.Version;
            if (version != drawn || now.ToUnixTimeSeconds() != second || _resized)
            {
                _resized = false;
                drawn = version;
                second = now.ToUnixTimeSeconds();
                rows = await DrawUnifiedAsync(feed, actions, now, stop).ConfigureAwait(false);
            }

            if (host.Terminal.ReadKey() is { } key)
            {
                WatchActions.Outcome outcome = quitBy is null ? actions.Key(key, rows) : WhileQuitting(key);
                if (outcome is WatchActions.Outcome.Quit && (quitBy is not null || !actions.InFlight))
                {
                    return;
                }

                quitBy = outcome is WatchActions.Outcome.Quit ? Quitting(actions, now) : quitBy;
                drawn = outcome is WatchActions.Outcome.Acknowledge ? Acknowledged() : drawn;
                continue;
            }

            if (!await SleepAsync(_keySlice, stop).ConfigureAwait(false))
            {
                return;
            }
        }
    }

    /// <summary>
    /// A stop signal of the one table (N1). With an action in flight the first one does not end the loop: it asks it
    /// to wait for the answer as q does (and cancels the signal's default action, so the process lives on); the
    /// second one abandons the wait (the loop ends, the terminal is restored, the final line printed; during a wait q
    /// started, the first one does, #269 N1-b); a third
    /// restores the terminal and lets the default action end the process. Without an action in flight: as the v1
    /// watch (<see cref="Stop(CancellationTokenSource)"/>).
    /// </summary>
    private bool StopUnified(CancellationTokenSource stop, WatchActions actions)
    {
        int count = Interlocked.Increment(ref _signals);
        // #269 N1-b: during a wait q started, the first signal is the second ask to quit: it abandons the wait at once.
        if (count is 1 && actions.InFlight && !actions.IsQuitting)
        {
            _signalWait = true;
            return true;
        }

        return StopAt(stop, _signalWait ? count - 1 : count);
    }

    // N1: a stop signal with an action in flight quits as q does (the wait for its answer, until when); null: none came.
    private DateTimeOffset? SignalQuit(WatchActions actions, DateTimeOffset now) => _signalWait ? Quitting(actions, now) : null;

    // Quitting, and the action in flight answered or its wait is over.
    private static bool Waited(DateTimeOffset? quitBy, WatchActions actions, DateTimeOffset now) => quitBy is { } by && (!actions.InFlight || now >= by);

    // While quitting, only a second q (abandon) counts.
    private static WatchActions.Outcome WhileQuitting(ConsoleKeyInfo key) => Quits(key) ? WatchActions.Outcome.Quit : WatchActions.Outcome.None;

    // q with an action in flight: the footer says the watch waits for its answer; returns until when.
    private static DateTimeOffset Quitting(WatchActions actions, DateTimeOffset now)
    {
        actions.Quitting();
        return now + WatchActions.CallWait;
    }

    // Every ended row acknowledged; returns the version that forces a redraw.
    private long Acknowledged()
    {
        _unacknowledged.Clear();
        return -1;
    }

    /// <summary>
    /// The rows of the feed now, merged, selected by the scope's window, ordered, nested and filled; with the rows that
    /// ended while the table was open (their keys) noted.
    /// </summary>
    private (StatusScope.Listing Merged, List<StatusRow> Rows) UnifiedRows(WatchFeed feed, DateTimeOffset now)
    {
        StatusMerge.Inputs inputs = feed.Inputs();
        StatusScope.Listing merged = StatusMerge.Merge(feed.Index, inputs, settings.Scope);
        StatusListing.Shown shown = StatusListing.Select(merged, reader, now, settings.StartedAfter);
        List<(StatusRow Row, int Depth)> nested = StatusLayout.Nest(StatusText.Order(shown.Rows), shown.View.ByRunId);
        List<StatusRow> rows = StatusMerge.Fill(nested.Select(n => n.Row with { Depth = n.Depth }), inputs);
        return (merged, rows);
    }

    private async Task<List<StatusRow>> DrawUnifiedAsync(WatchFeed feed, WatchActions actions, DateTimeOffset now, CancellationToken stop)
    {
        // N5: --waits shows only the WAITS section; the run rows and their rings are not shown.
        (StatusScope.Listing merged, List<StatusRow> rows) = settings.WaitsOnly ? (feed.Index, []) : UnifiedRows(feed, now);
        HashSet<StatusRow> unacknowledged = new(ReferenceEqualityComparer.Instance);
        int rings = 0;
        if (!settings.WaitsOnly)
        {
            foreach (StatusRow row in rows)
            {
                string key = StatusListing.RowKey(row);
                rings += TrackUnified(key, row) ? 1 : 0;
                if (_unacknowledged.Contains(key))
                {
                    _ = unacknowledged.Add(row);
                }
            }
        }

        StatusTable.FrameData data = new(merged.Scope, rows, unacknowledged, settings.Color, OwnerColumn: false)
        {
            HeaderError = Joined(settings.ContextLineError, merged.Note, feed.EventsProblem),
            Unified = true,
            SelectedIndex = actions.IndexIn(rows),
            Footer = actions.Footer(),
            WaitsSection = settings.Waits || settings.WaitsOnly ? WaitsSection(now) : null,
        };
        await WriteFrameAsync(data, now, rings, stop).ConfigureAwait(false);
        return rows;
    }

    /// <summary>
    /// Records a row's state; true when it was seen live (not ended) before and has ended now. A row first seen ended
    /// is no news (a source's first read, or a row that came into the scope).
    /// </summary>
    private bool TrackUnified(string key, StatusRow row)
    {
        bool known = _seen.TryGetValue(key, out (string State, bool Ended) before);
        _seen[key] = (row.Unified?.State ?? row.State, row.Ended);
        return known && !before.Ended && row.Ended && _unacknowledged.Add(key);
    }

    private static string? Joined(params string?[] parts)
    {
        List<string> present = [.. parts.OfType<string>()];
        return present.Count > 0 ? string.Join("; ", present) : null;
    }

    /// <summary>
    /// The line mode of the one table: the rows as the first draw lists them, then one line per change of a row's
    /// state, until the token is cancelled or the output is closed.
    /// </summary>
    private async Task<int> UnifiedLinesAsync(WatchFeed feed)
    {
        feed.Start(host.Cancel);
        long written = -1;
        try
        {
            while (true)
            {
                long version = feed.Version;
                if (version != written)
                {
                    written = version;
                    foreach (string line in UnifiedChanges(feed))
                    {
                        await output.WriteLineAsync(line).ConfigureAwait(false);
                    }

                    await output.FlushAsync(host.Cancel).ConfigureAwait(false);
                }

                if (!await SleepAsync(_linePoll, host.Cancel).ConfigureAwait(false))
                {
                    return 0;
                }
            }
        }
        catch (IOException)
        {
            return 0;
        }
        catch (OperationCanceledException) when (host.Cancel.IsCancellationRequested)
        {
            return 0;
        }
    }

    private List<string> UnifiedChanges(WatchFeed feed)
    {
        DateTimeOffset now = reader.Clock.GetUtcNow();
        string stamp = now.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", _ic);
        List<string> lines = [];
        foreach (StatusRow r in UnifiedRows(feed, now).Rows)
        {
            string key = StatusListing.RowKey(r);
            string[] cells = UnifiedTable.Cells(r, now);
            if (Change(key, cells[2], r.Ended) is not { } change)
            {
                continue;
            }

            string tail = r.Attention ? "(" + cells[9] + ")" : string.Join(' ', cells[0], cells[1], cells[4], cells[7], cells[8]);
            lines.Add($"{stamp} {cells[3].TrimStart()} {change} {TerminalText.Clean(tail, StatusText.CellLimits[^1])}");
        }

        return lines;
    }
}
