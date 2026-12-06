// `status --watch` (docs/research/live-status/README.md, sections 4.2 and 4.3). On a terminal: the
// table of StatusTable redrawn in place every --interval on the alternate screen until q or a stop
// signal, rows that ended while it was open in bold until `a`, the bell with --bell. With output
// redirected: one line per change of a run's state, no escape at all. The scope is read again
// every interval (new runs appear); only the first read reaps, as the one-shot call does. The
// terminal is restored on every way out: q, a stop signal, the token, an exception. When the
// state directory is known, each interval also re-runs the cheap file check (open wakes, Claude
// records): once one appears, the one table (StatusWatch.Unified) takes over from the latest
// listing (N3), so a wake that fails during the watch is marked.

using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace LeanWorker;

internal sealed partial class StatusWatch(StatusReader reader, StatusHost host, TextWriter output, StatusWatch.Settings settings)
{
    /// <summary>
    /// Alternate screen on, cursor hidden.
    /// </summary>
    internal const string Enter = "\u001b[?1049h\u001b[?25l";

    /// <summary>
    /// Attributes reset, cursor shown, alternate screen off.
    /// </summary>
    internal const string Leave = StatusTable.Reset + "\u001b[?25h\u001b[?1049l";

    private const string BeginFrame = "\u001b[?2026h\u001b[H";
    private const string EndLine = "\u001b[K";
    private const string EndFrame = "\u001b[J\u001b[?2026l";
    private const char BellChar = '\a';

    /// <summary>
    /// How often keys are looked at while the table waits for its next refresh.
    /// </summary>
    private static readonly TimeSpan _keySlice = TimeSpan.FromMilliseconds(100);

    private static readonly CultureInfo _ic = CultureInfo.InvariantCulture;

    // Per run (its key): the state text last seen and whether it had ended.
    private readonly Dictionary<string, (string State, bool Ended)> _seen = new(StringComparer.Ordinal);

    // The keys of runs that ended while the table was open, not yet acknowledged.
    private readonly HashSet<string> _unacknowledged = new(StringComparer.Ordinal);

    private int _signals;
    private volatile bool _resized;

    // N1: a stop signal came with an action in flight; the one table's draw loop waits for its answer as after q.
    private volatile bool _signalWait;

    // The last listing the v1 watch drew (#269 N3-a).
    private StatusScope.Listing? _lastShown;

    /// <summary>
    /// The options of one watch: the refresh period, --started-after, --bell, and whether STATE is
    /// coloured (NO_COLOR unset); the header's error line for an invalid context-line.json, if any.
    /// </summary>
    internal sealed record Settings(TimeSpan Interval, DateTimeOffset? StartedAfter, bool Bell, bool Color)
    {
        public string? ContextLineError { get; init; }

        /// <summary>
        /// The sources of the one table (spec T1, T4); <see cref="StatusSources.None"/>: the v1 watch.
        /// </summary>
        public StatusSources Sources { get; init; } = StatusSources.None;

        /// <summary>
        /// Which rows of the other sources the scope adds (<see cref="StatusMerge.ScopeOf"/>).
        /// </summary>
        public StatusMerge.Scope Scope { get; init; } = new(ExtraRows: false, Track: null);

        /// <summary>
        /// The WAITS section rides the frame (N1: the default machine scope of the watch, or --waits).
        /// </summary>
        public bool Waits { get; init; }

        /// <summary>
        /// --waits: only the WAITS section, no run rows (N5).
        /// </summary>
        public bool WaitsOnly { get; init; }
    }

    private enum Pause
    {
        Refresh,
        Quit,
    }

    /// <summary>
    /// The watch over the scope <paramref name="read"/> reads, from <paramref name="first"/>, the
    /// first read; 0 when it is left.
    /// </summary>
    public async Task<int> RunAsync(StatusScope.Listing first, Func<Task<StatusScope.Listing?>> read)
    {
        if (UnifiedWanted())
        {
            return await UnifiedAsync(first, read).ConfigureAwait(false);
        }

        StatusScope.Listing? handOver = host.Terminal.OutputRedirected
            ? await LinesAsync(first, read).ConfigureAwait(false)
            : await TableAsync(first, read).ConfigureAwait(false);

        // N3: an open wake or a Claude record appeared while the v1 watch ran: the one table takes over from the latest
        // listing (not after a stop signal: that ended the watch). #269 N3-a: it starts from what the last v1 listing
        // drawn showed, so a run that ended between that draw and the hand-over is news (bell and bold, or
        // `running -> failed` in line mode).
        if (handOver is null || Volatile.Read(ref _signals) > 0)
        {
            return 0;
        }

        SeedSeen(_lastShown);
        return await UnifiedAsync(handOver, read).ConfigureAwait(false);
    }

    /// <summary>
    /// #269 N3-a: <c>_seen</c> holds only the rows of the last v1 listing drawn, each under its v1 key and its one-table
    /// key (a run's row key), with the state the v1 watch saw; the unacknowledged ended rows keep their bold under both.
    /// </summary>
    private void SeedSeen(StatusScope.Listing? last)
    {
        Dictionary<string, (string State, bool Ended)> kept = new(StringComparer.Ordinal);
        if (last is not null)
        {
            StatusListing.Shown shown = StatusListing.Select(last, reader, reader.Clock.GetUtcNow(), settings.StartedAfter);
            foreach (StatusRow r in shown.Rows)
            {
                string unit = StatusListing.UnitKey(r, shown.View);
                if (!_seen.TryGetValue(unit, out (string State, bool Ended) seen))
                {
                    continue;
                }

                string row = StatusListing.RowKey(r);
                kept[unit] = seen;
                kept[row] = seen;
                if (_unacknowledged.Contains(unit))
                {
                    _ = _unacknowledged.Add(row);
                }
            }
        }

        _seen.Clear();
        foreach ((string key, (string State, bool Ended) value) in kept)
        {
            _seen[key] = value;
        }
    }

    /// <summary>
    /// N3: whether the v1 watch hands over to the one table: the cheap file check (<see cref="UnifiedWanted"/>, only the
    /// state directory's files once no server is configured) run again every interval.
    /// </summary>
    private bool HandsOver() => settings.Sources.StateRoot is not null && UnifiedWanted();

    /// <summary>
    /// The v1 table until q, a stop signal or the token (null), or until the one table is wanted (the latest listing,
    /// N3).
    /// </summary>
    private async Task<StatusScope.Listing?> TableAsync(StatusScope.Listing first, Func<Task<StatusScope.Listing?>> read)
    {
        StatusScope.Listing? handOver = null;
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(host.Cancel);
        using IDisposable signals = host.Terminal.OnSignals(() => Stop(stop), () => _resized = true);
        try
        {
            await output.WriteAsync(Enter).ConfigureAwait(false);
            StatusScope.Listing listing = first;
            bool firstFrame = true;
            while (!stop.IsCancellationRequested)
            {
                (StatusTable.FrameData data, DateTimeOffset now, int rings) = NextFrame(listing, firstFrame);
                await WriteFrameAsync(data, now, rings, stop.Token).ConfigureAwait(false);
                _lastShown = listing;
                firstFrame = false;
                if (await PauseAsync(stop.Token).ConfigureAwait(false) is Pause.Quit)
                {
                    break;
                }

                listing = await read().ConfigureAwait(false) ?? listing with { Rows = [] };
                if (!stop.IsCancellationRequested && HandsOver())
                {
                    handOver = listing;
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // Stopped while a frame was written: the terminal is restored below.
        }
        finally
        {
            Restore();
        }

        return stop.IsCancellationRequested ? null : handOver;
    }

    /// <summary>
    /// A stop signal: the first one ends the loop (and cancels the signal's default action, so the
    /// finally block restores the terminal); a second one restores the terminal at once and lets
    /// the default action end the process.
    /// </summary>
    private bool Stop(CancellationTokenSource stop) => StopAt(stop, Interlocked.Increment(ref _signals));

    // The stop signal numbered count (1: the first that counts).
    private bool StopAt(CancellationTokenSource stop, int count)
    {
        if (count > 1)
        {
            Restore();
            return false;
        }

        try
        {
            stop.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The watch is already over.
        }

        return true;
    }

    private void Restore()
    {
        try
        {
            output.Write(Leave);
            output.Flush();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // Nothing left to restore on a closed output.
        }
    }

    /// <summary>
    /// The next frame of the v1 table, with the number of rows that ended since the last one. With
    /// --waits the run rows are not shown (N5); the WAITS section (N1) rides either way.
    /// </summary>
    private (StatusTable.FrameData Data, DateTimeOffset Now, int Rings) NextFrame(StatusScope.Listing listing, bool firstFrame)
    {
        DateTimeOffset now = reader.Clock.GetUtcNow();
        StatusListing.Shown shown = StatusListing.Select(listing, reader, now, settings.StartedAfter);
        List<(StatusRow Row, int Depth)> nested = StatusLayout.Nest(StatusText.Order(shown.Rows), shown.View.ByRunId);
        HashSet<StatusRow> unacknowledged = new(ReferenceEqualityComparer.Instance);
        int rings = 0;
        List<StatusRow> rows = [];
        if (!settings.WaitsOnly)
        {
            foreach ((StatusRow head, int depth) in nested)
            {
                string key = StatusListing.UnitKey(head, shown.View);
                rings += Track(key, head, firstFrame) ? 1 : 0;
                StatusRow row = head with { Depth = depth };
                rows.Add(row);
                if (_unacknowledged.Contains(key))
                {
                    _ = unacknowledged.Add(row);
                }
            }
        }

        StatusTable.FrameData data = new(listing.Scope, rows, unacknowledged, settings.Color, listing.OwnerColumn)
        {
            HeaderError = settings.ContextLineError,
            WaitsSection = settings.Waits || settings.WaitsOnly ? WaitsSection(now) : null,
        };
        return (data, now, rings);
    }

    /// <summary>
    /// The WAITS section of this frame (N1): sessionctl's snapshot read again, never written.
    /// </summary>
    private WaitsView.Section? WaitsSection(DateTimeOffset now) => WaitsView.Read(settings.Sources.StateRoot, now);

    /// <summary>
    /// Writes one frame in place of the last, with a bell per newly ended row when asked for.
    /// </summary>
    private async Task WriteFrameAsync(StatusTable.FrameData data, DateTimeOffset now, int rings, CancellationToken stop)
    {
        StringBuilder frame = new(BeginFrame);
        _ = frame.AppendJoin(EndLine + "\r\n", StatusTable.Frame(data, now, host.Terminal.Width, host.Terminal.Height));
        _ = frame.Append(EndLine).Append(EndFrame);
        if (settings.Bell && rings > 0)
        {
            _ = frame.Append(BellChar, rings);
        }

        await output.WriteAsync(frame.ToString()).ConfigureAwait(false);
        await output.FlushAsync(stop).ConfigureAwait(false);
    }

    /// <summary>
    /// Records a run's state; true when it ended since the last frame (not on the first frame: what
    /// had ended before the table opened is no news).
    /// </summary>
    private bool Track(string key, StatusRow head, bool firstFrame)
    {
        bool known = _seen.TryGetValue(key, out (string State, bool Ended) before);
        _seen[key] = (head.State, head.Ended);
        if (!head.Ended || firstFrame || (known && before.Ended))
        {
            return false;
        }

        return _unacknowledged.Add(key);
    }

    /// <summary>
    /// Waits for the next refresh, reading keys meanwhile: q quits, a acknowledges every ended row
    /// (and redraws), a resize redraws at once; the token quits. The interval is measured on the
    /// clock's monotonic timestamp, so a step of the wall clock neither stretches nor cuts it.
    /// </summary>
    private async Task<Pause> PauseAsync(CancellationToken stop)
    {
        long start = reader.Clock.GetTimestamp();
        for (TimeSpan elapsed = TimeSpan.Zero; elapsed < settings.Interval; elapsed = reader.Clock.GetElapsedTime(start))
        {
            if (host.Terminal.ReadKey() is { } key)
            {
                if (Quits(key))
                {
                    return Pause.Quit;
                }

                if (Acknowledges(key))
                {
                    _unacknowledged.Clear();
                    return Pause.Refresh;
                }
            }

            if (_resized)
            {
                _resized = false;
                return Pause.Refresh;
            }

            if (!await SleepAsync(Min(_keySlice, settings.Interval - elapsed), stop).ConfigureAwait(false))
            {
                return Pause.Quit;
            }
        }

        return Pause.Refresh;
    }

    /// <summary>
    /// q, Q or Ctrl+C: the watch ends.
    /// </summary>
    internal static bool Quits(ConsoleKeyInfo key) =>
        key.KeyChar is 'q' or 'Q' || (key.Key is ConsoleKey.C && key.Modifiers.HasFlag(ConsoleModifiers.Control));

    /// <summary>
    /// a or A: every ended row is acknowledged.
    /// </summary>
    internal static bool Acknowledges(ConsoleKeyInfo key) => key.KeyChar is 'a' or 'A';

    /// <summary>
    /// Records a row's state for the line mode; the text of its change (the old state and the new one, or the new one
    /// for a row seen first), or null when it did not change.
    /// </summary>
    private string? Change(string key, string state, bool ended)
    {
        bool known = _seen.TryGetValue(key, out (string State, bool Ended) before);
        _seen[key] = (state, ended);
        if (known && string.Equals(before.State, state, StringComparison.Ordinal))
        {
            return null;
        }

        return known ? TerminalText.Clean(before.State, StatusText.CellLimits[0]) + " -> " + state : state;
    }

    /// <summary>
    /// The line mode: the runs as the first read lists them, then one line per change of a run's
    /// state, until the token is cancelled (or the process is stopped) or the output is closed (null),
    /// or until the one table is wanted (the latest listing, N3).
    /// </summary>
    private async Task<StatusScope.Listing?> LinesAsync(StatusScope.Listing first, Func<Task<StatusScope.Listing?>> read)
    {
        StatusScope.Listing listing = first;
        try
        {
            while (true)
            {
                foreach (string line in Changes(listing))
                {
                    await output.WriteLineAsync(line).ConfigureAwait(false);
                }

                _lastShown = listing;

                await output.FlushAsync(host.Cancel).ConfigureAwait(false);
                if (!await SleepAsync(settings.Interval, host.Cancel).ConfigureAwait(false))
                {
                    return null;
                }

                listing = await read().ConfigureAwait(false) ?? listing with { Rows = [] };
                if (HandsOver())
                {
                    return listing;
                }
            }
        }
        catch (IOException)
        {
            // The reader of the lines went away.
            return null;
        }
        catch (OperationCanceledException) when (host.Cancel.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>
    /// The lines of one read: a run seen for the first time with its state, a run whose state
    /// changed with the old and the new one; each with its counters, or its detail when it needs
    /// attention. Every value from a file is cleaned.
    /// </summary>
    private List<string> Changes(StatusScope.Listing listing)
    {
        DateTimeOffset now = reader.Clock.GetUtcNow();
        StatusListing.Shown shown = StatusListing.Select(listing, reader, now, settings.StartedAfter);
        string stamp = now.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", _ic);
        List<string> lines = [];
        foreach (StatusRow r in StatusText.Order(shown.Rows))
        {
            string key = StatusListing.UnitKey(r, shown.View);
            string state = TerminalText.Clean(StatusText.StateText(r, r.Status?["live"] as JsonObject), StatusText.CellLimits[0]);
            if (Change(key, state, r.Ended) is { } change)
            {
                lines.Add($"{stamp} {TerminalText.Clean(r.Name, StatusText.CellLimits[1])} {change} {Tail(r, now)}");
            }
        }

        return lines;
    }

    // The counters of a run (calls, cost, elapsed), or its detail in parentheses.
    private static string Tail(StatusRow r, DateTimeOffset now)
    {
        if (r.Attention || r.Status is not { } doc)
        {
            return "(" + TerminalText.Clean(r.Detail, StatusText.CellLimits[^1]) + ")";
        }

        JsonObject? live = doc["live"] as JsonObject;
        string calls = Json.Num(live?["api_calls"]).ToString(_ic) + " calls";
        string cost = StatusText.Money(Json.Dec(live, "cost_usd"));
        return TerminalText.Clean($"{calls} {cost} {StatusText.Duration(StatusText.Elapsed(r, doc, live, now))}", StatusText.CellLimits[^1]);
    }

    /// <summary>
    /// Sleeps; false when the token ended the sleep.
    /// </summary>
    private async Task<bool> SleepAsync(TimeSpan pause, CancellationToken token)
    {
        if (token.IsCancellationRequested)
        {
            return false;
        }

        try
        {
            if (pause > TimeSpan.Zero)
            {
                await host.Sleep(pause, token).ConfigureAwait(false);
            }

            return !token.IsCancellationRequested;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;
}
