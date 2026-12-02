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
