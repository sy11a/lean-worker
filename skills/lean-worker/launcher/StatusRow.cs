using System.Text.Json.Nodes;

namespace LeanWorker;

/// <summary>
/// One run as the reader sees it: its directory, the derived state and liveness, the status file's
/// content (null for legacy and unreadable rows), the detail shown at the end of the line, when the
/// run started and (for an ended run) when it ended, whether it needs attention, and the quiet age
/// of a live run that has been silent too long.
/// </summary>
internal sealed record StatusRow(
    string Dir,
    string Name,
    string State,
    string Liveness,
    JsonObject? Status,
    string Detail,
    DateTimeOffset? StartedAt,
    DateTimeOffset? EndedAt,
    bool Attention,
    TimeSpan? Quiet)
{
    /// <summary>
    /// The summary's status of a legacy row (for --json).
    /// </summary>
    public string? SummaryStatus { get; init; }

    /// <summary>
    /// The pointer file this row was read through (its name in the index); null for a scan or --run.
    /// </summary>
    public string? Pointer { get; init; }

    /// <summary>
    /// The launcher identity of the pointer this row was read through; null for a scan or --run.
    /// </summary>
    public JsonObject? PointerLauncher { get; init; }

    /// <summary>
    /// The creation time of the pointer this row was read through; null for a scan, --run or a
    /// pointer that records none.
    /// </summary>
    public DateTimeOffset? PointerCreatedAt { get; init; }

    /// <summary>
    /// The run's first owner key (status.json, else the pointer), already checked; null when unowned.
    /// </summary>
    public string? OwnerKey { get; init; }

    /// <summary>
    /// The run id of the run this one was launched inside (status.json, else the pointer), already
    /// checked; null for a top-level run.
    /// </summary>
    public string? ParentRun { get; init; }

    /// <summary>
    /// The gate chain this round belongs to (for --json): its id, this round, the rounds read and
    /// whether this is the latest; null outside a chain view.
    /// </summary>
    public JsonObject? Chain { get; init; }

    /// <summary>
    /// The nesting level of the row in the listing: 0 for a top-level run.
    /// </summary>
    public int Depth { get; init; }

    /// <summary>
    /// The opencode 2 session of a row from the server alone (no run of the index joins it); null for a run's row.
    /// </summary>
    public ServerSession? Session { get; init; }

    /// <summary>
    /// The opencode 2 session a run's row joins, as the server last showed it (set by <see cref="StatusMerge.Fill"/>);
    /// null for other rows, a run without a session, or one the server does not show.
    /// </summary>
    public ServerSession? JoinedSession { get; init; }

    /// <summary>
    /// A run's recorded session is shown by the server as another run's (its <c>metadata.run</c> is not the run id): not
    /// joined, and no action acts on it (set by <see cref="StatusMerge.Fill"/>).
    /// </summary>
    public bool SessionMismatch { get; init; }

    /// <summary>
    /// The Claude orchestrator record of a record row (spec T5); null otherwise.
    /// </summary>
    public ClaudeRecordSource.Record? Record { get; init; }

    /// <summary>
    /// The undelivered wake of a row for a run the index no longer lists (spec T8); null otherwise.
    /// </summary>
    public UndeliveredWakes.Wake? Wake { get; init; }

    /// <summary>
    /// T8: why the row needs attention in the one table without a flag (an undelivered wake, a budget-exceeded,
    /// no-usage or permission-denied run, a failed reload); empty when nothing is marked.
    /// </summary>
    public IReadOnlyList<string> Marks { get; init; } = [];

    /// <summary>
    /// The row's cells in the one table (spec T2), set by <see cref="StatusMerge.Fill"/> when the listing is drawn as
    /// one table; null in the v1 table.
    /// </summary>
    public StatusMerge.Cells? Unified { get; init; }

    /// <summary>
    /// The row's key across reads when it is not a run's: its session, record or wake; null for a run.
    /// </summary>
    public string? SourceKey
    {
        get
        {
            if (Session is { } s)
            {
                return "s:" + s.Id;
            }

            if (Record is { } r)
            {
                return "r:" + r.File;
            }

            return Wake is { } w ? "w:" + w.Id : null;
        }
    }

    public bool Live => Liveness is LeanWorker.Liveness.Alive;

    /// <summary>
    /// Whether the run has ended: its launcher is provably gone.
    /// </summary>
    public bool Ended => Liveness is LeanWorker.Liveness.Gone;

    /// <summary>
    /// The run id: the run dir's name.
    /// </summary>
    public string RunId => Path.GetFileName(Path.TrimEndingDirectorySeparator(Dir));
}
