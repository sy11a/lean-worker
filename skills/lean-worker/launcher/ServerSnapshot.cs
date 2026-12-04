namespace LeanWorker;

/// <summary>
/// One read of the opencode 2 server for `status` (<see cref="ServerSource"/>): whether it answered (no: every row of the
/// source is <c>stale</c>, never <c>lost</c>; <see cref="Problem"/> says why), the root sessions not archived and the
/// sessions looked up by id (<see cref="Sessions"/>), the ids the server provably does not know (404,
/// <see cref="Unknown"/>), the running ones (<see cref="Active"/>), the open permission requests (their ids) and the
/// undelivered inbox items per session, and a note for the header (a listing cut at its bound, sub-reads that failed).
/// Immutable: a watch swaps whole snapshots.
/// </summary>
internal sealed record ServerSnapshot(
    bool Answered,
    string? Problem,
    IReadOnlyDictionary<string, ServerSession> Sessions,
    IReadOnlySet<string> Unknown,
    IReadOnlySet<string> Active,
    IReadOnlyDictionary<string, IReadOnlySet<string>> Permissions,
    IReadOnlyDictionary<string, int> Inbox,
    string? Note,
    DateTimeOffset At)
{
    private static readonly IReadOnlySet<string> _none = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>
    /// The sessions whose open permission requests were not read (a location past the read's bound, or a failed read).
    /// </summary>
    public IReadOnlySet<string> PermissionsUnchecked { get; init; } = _none;

    /// <summary>
    /// The sessions whose inbox was not read (past the read's bound, a failed read, or running at the read: a running
    /// session's inbox is not read; it counts once an event says the session stopped, m-a).
    /// </summary>
    public IReadOnlySet<string> InboxUnchecked { get; init; } = _none;

    /// <summary>
    /// C1 of the live opencode orchestrator sessions (P3-13): the newest finished assistant step's five fields over the
    /// model's divisor (as the reload plugin computes it), per session; a session missing here shows <c>-</c>.
    /// </summary>
    public IReadOnlyDictionary<string, double> Fills { get; init; } = new Dictionary<string, double>(StringComparer.Ordinal);

    /// <summary>
    /// The live orchestrator sessions whose location's plugin list (R1's location check, P3-13's watch) failed: the
    /// reload plugin is not shown active where they run (T8 mark). A check that did not run is not here
    /// (<see cref="ReloadUnchecked"/>).
    /// </summary>
    public IReadOnlySet<string> ReloadInactive { get; init; } = _none;

    /// <summary>
    /// The live orchestrator sessions whose location check did not run (#295): their directory past the read's bound,
    /// the read cut by the deadline or the connection or its answer not readable, no directory, or the v2 home not
    /// known (T8 mark <see cref="OrchestratorReads.ReloadUncheckedMark"/>). Never in <see cref="ReloadInactive"/> too; a
    /// live orchestrator in neither was checked and the plugin is active where it runs.
    /// </summary>
    public IReadOnlySet<string> ReloadUnchecked { get; init; } = _none;

    /// <summary>
    /// #265 m2: the sessions left busy without idle and not active whose second look (a lookup after the active read,
    /// then the active set read again) did not run or did not answer: a restart cut cannot be told from a turn that ended
    /// between the reads, so they read <c>stale</c>, never <c>failed</c>.
    /// </summary>
    public IReadOnlySet<string> CutUnchecked { get; init; } = _none;

    /// <summary>
    /// Whether session <paramref name="id"/> could be waiting unseen: its permission read is missing, or it is not
    /// running (<paramref name="active"/>) and its inbox read is missing. Such a session is never called idle or
    /// running with confidence.
    /// </summary>
    public bool WaitingUnchecked(string id, bool active) =>
        Answered && (PermissionsUnchecked.Contains(id) || (!active && InboxUnchecked.Contains(id)));

    /// <summary>
    /// How many sessions of this read could be waiting unseen (the header's count).
    /// </summary>
    public int UncheckedCount => Answered ? Sessions.Keys.Count(id => WaitingUnchecked(id, Active.Contains(id))) : 0;

    /// <summary>
    /// A server that did not answer: no sessions, every row of it <c>stale</c>.
    /// </summary>
    public static ServerSnapshot Stale(string problem, DateTimeOffset at)
    {
        return new ServerSnapshot(Answered: false, problem, new Dictionary<string, ServerSession>(StringComparer.Ordinal), new HashSet<string>(StringComparer.Ordinal),
            new HashSet<string>(StringComparer.Ordinal), new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal),
            new Dictionary<string, int>(StringComparer.Ordinal), Note: null, at);
    }

    /// <summary>
    /// The ids of the open permission requests of <paramref name="id"/> (empty when none or unknown).
    /// </summary>
    public IReadOnlySet<string> PermissionsOf(string id) => Permissions.TryGetValue(id, out IReadOnlySet<string>? set) ? set : _none;

    /// <summary>
    /// The undelivered inbox items of <paramref name="id"/> (0 when none or unknown).
    /// </summary>
    public int InboxOf(string id) => Inbox.TryGetValue(id, out int n) ? n : 0;
}
