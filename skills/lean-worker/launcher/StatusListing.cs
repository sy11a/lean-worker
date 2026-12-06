// The one-shot listing of `status` (docs/research/live-status/README.md, section 4.2): one row per
// gate chain, --since hides old ended rows, --started-after keeps the runs started at or after a
// time, and the rows are printed in display order with nested runs right after their parent
// (plain), or as the --json document with every round of a chain.

using System.Text.Json.Nodes;

namespace LeanWorker;

internal static class StatusListing
{
    /// <summary>
    /// The rows a listing shows: the chain view of the read, the chain rows kept (one per chain)
    /// and how many the --since window hid.
    /// </summary>
    internal sealed record Shown(StatusLayout.View View, List<StatusRow> Rows, int Hidden);

    /// <summary>
    /// The chain rows of <paramref name="listing"/> that are shown: a chain is hidden by --since only
    /// when every one of its rounds would be (never while one is live or needs to be seen), and
    /// with <paramref name="startedAfter"/> the chains whose first round started before it are
    /// dropped (<see cref="StartedAfter"/>; a run whose start cannot be told at all is kept).
    /// </summary>
    public static Shown Select(StatusScope.Listing listing, StatusReader reader, DateTimeOffset now, DateTimeOffset? startedAfter)
    {
        StatusLayout.View view = StatusLayout.Chains(listing.Rows, reader, now);
        List<StatusRow> inWindow = listing.Since is { } window ? [.. view.Rows.Where(r => view.Rounds[r].Exists(m => InWindow(m, now - window)))] : view.Rows;
        List<StatusRow> rows = startedAfter is { } t ? [.. inWindow.Where(r => StartedAfter(view.Rounds[r][0], t, reader))] : inWindow;
        return new Shown(view, rows, view.Rows.Count - inWindow.Count);
    }

    /// <summary>
    /// #264 m12: the session ids the runs of <paramref name="listing"/> recorded, in the order the server's lookups take
    /// them (at most <see cref="ServerSource.Limits.MaxProbes"/>): the live runs first, then the rounds of the chains the
    /// window shows, then the rest, so old archived sessions do not use up the lookups of the rows on screen.
    /// </summary>
    public static List<string> Wanted(StatusScope.Listing listing, StatusReader reader, DateTimeOffset now, DateTimeOffset? startedAfter)
    {
        ArgumentNullException.ThrowIfNull(listing);
        Shown shown = Select(listing, reader, now, startedAfter);
        HashSet<string> shownKeys = new(StringComparer.Ordinal);
        foreach (StatusRow head in shown.Rows)
        {
            List<StatusRow> rounds = shown.View.Rounds.TryGetValue(head, out List<StatusRow>? found) ? found : [head];
            shownKeys.UnionWith(rounds.Select(r => RowKey(r)));
        }

        int Rank(StatusRow r)
        {
            if (r.Live)
            {
                return 0;
            }

            return shownKeys.Contains(RowKey(r)) ? 1 : 2;
        }

        return [.. listing.Rows.OrderBy(r => Rank(r)).Select(r => StatusMerge.SessionId(r)).OfType<string>().Distinct(StringComparer.Ordinal)];
    }

    /// <summary>
    /// The key of a shown row across reads (for --wait and --watch): its first round's index
    /// pointer, else that round's run dir, so a gate chain keeps its key as rounds are added.
    /// </summary>
    public static string UnitKey(StatusRow head, StatusLayout.View view)
    {
        StatusRow first = view.Rounds.TryGetValue(head, out List<StatusRow>? rounds) && rounds.Count > 0 ? rounds[0] : head;
        return RowKey(first);
    }

    /// <summary>
    /// The key of one row across reads: its index pointer, else its run dir.
    /// </summary>
    public static string RowKey(StatusRow row) =>
        row.SourceKey ?? (row.Pointer is { } pointer ? "p:" + pointer : "d:" + Path.GetFullPath(row.Dir));

    /// <summary>
    /// Whether a run (a chain's first round) is in a --started-after scope: its start (the status
    /// file's, else its pointer's creation time, else the stamp of its run id) is at or after
    /// <paramref name="t"/>; a run with none of them is kept, so it is waited on, never dropped.
    /// </summary>
    public static bool StartedAfter(StatusRow first, DateTimeOffset t, StatusReader reader) =>
        (first.StartedAt ?? first.PointerCreatedAt ?? reader.Stamp(first.RunId)) is not { } s || s >= t;

    /// <summary>
    /// The listing: the header (with <paramref name="headerError"/> on a line of its own after it, when
    /// there is one) and one line per shown row (plain), or the --json document. When the waits
    /// section is given (N1: the default machine scope), the plain output appends it after the run
    /// lines and the --json document carries it as its <c>waits</c> array (N5).
    /// </summary>
    public static async Task PrintAsync(TextWriter output, bool json, StatusScope.Listing listing, Shown shown, DateTimeOffset now, string sinceText,
        string? headerError = null, WaitsView.Section? waits = null)
    {
        List<(StatusRow Row, int Depth)> nested = StatusLayout.Nest(StatusText.Order(shown.Rows), shown.View.ByRunId);
        StatusMerge.Inputs? unified = listing.Unified;
        if (json)
        {
            IEnumerable<StatusRow> rounds = nested.SelectMany(n => shown.View.Rounds[n.Row].Select(r => r with { Depth = n.Depth }));
            JsonObject doc = StatusText.Document(unified is null ? rounds : StatusMerge.Fill(rounds, unified), now, listing.Name, listing.Caller);
            if (listing.Note is { } jsonNote && unified is not null)
            {
                doc["note"] = jsonNote;
            }

            if (waits is not null)
            {
                doc["waits"] = WaitsView.JsonRows(waits);
            }

            await output.WriteLineAsync(doc.ToJsonString(Json.Indented)).ConfigureAwait(false);
            return;
        }

        string header = StatusText.Header(listing.Scope, shown.Rows, shown.Hidden, sinceText);
        await output.WriteLineAsync(listing.Note is { } note ? header + ", " + TerminalText.Clean(note, StatusText.ScopeLimit) : header).ConfigureAwait(false);
        if (headerError is not null)
        {
            await output.WriteLineAsync(headerError).ConfigureAwait(false);
        }

        List<StatusRow> rows = [.. nested.Select(n => n.Row with { Depth = n.Depth })];
        if (unified is not null)
        {
            foreach (string line in UnifiedTable.Lines(StatusMerge.Fill(rows, unified), now))
            {
                await output.WriteLineAsync(line).ConfigureAwait(false);
            }

            await PrintWaitsAsync(output, waits).ConfigureAwait(false);
            return;
        }

        await PrintLinesAsync(output, rows, now, listing.OwnerColumn).ConfigureAwait(false);
        await PrintWaitsAsync(output, waits).ConfigureAwait(false);
    }

    /// <summary>
    /// The waits section (N1): its header line, then the column titles and the rows.
    /// </summary>
    private static async Task PrintWaitsAsync(TextWriter output, WaitsView.Section? waits)
    {
        if (waits is null)
        {
            return;
        }

        await output.WriteLineAsync(waits.Header).ConfigureAwait(false);
        foreach (string line in WaitsView.PlainLines(waits))
        {
            await output.WriteLineAsync(line).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The run lines of rows already in display order and nested.
    /// </summary>
    public static async Task PrintLinesAsync(TextWriter output, List<StatusRow> rows, DateTimeOffset now, bool ownerColumn)
    {
        foreach (string line in StatusText.Lines(rows, now, ownerColumn))
        {
            await output.WriteLineAsync(line).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Whether a listing with a window lists a row: live, orphaned, unknown, unreadable and
    /// shared-dir rows and rows with a T8 mark always, whatever their age (they are what the operator has to see); ended
    /// rows with a final state (lost and gone included) and legacy rows when they ended (or,
    /// without an end time, started) after the cutoff, or carry no time at all.
    /// </summary>
    private static bool InWindow(StatusRow r, DateTimeOffset cutoff)
    {
        // #264 m1: a stale row (a source stopped reporting) and a row whose liveness cannot be told are kept too: an idle
        // orchestrator whose last turn began long ago reads stale while the server is stale, never disappears. A legacy
        // row (no status file, no other source) has no liveness to tell and keeps the window's age rule.
        bool unknownLiveness = r.Liveness is Liveness.Unknown && (r.Status is not null || r.SourceKey is not null);
        if (r.Live || unknownLiveness
                   || r.State is StatusStates.Orphaned or StatusStates.Unknown or StatusStates.Unreadable or StatusStates.SharedDir or StatusStates.Stale)
        {
            return true;
        }

        // T8: a marked row (an undelivered wake until a delivery is recorded, budget-exceeded, no-usage,
        // permission-denied, a failed reload) is shown whatever its age. Marks are set only by the one table's merge.
        if (r.Marks.Count > 0)
        {
            return true;
        }

        return (r.EndedAt ?? r.StartedAt) is not { } t || t >= cutoff;
    }
}
