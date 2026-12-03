namespace LeanWorker;

/// <summary>
/// The calls a wake makes to the opencode 2 server (spec K3, K5): the I7 paging (<see cref="ISessionPages"/>), the
/// read of one session and the synthetic post. <see cref="Opencode2Api"/> is the real one; a unit test gives a fake.
/// </summary>
internal interface IWakeSessions : ISessionPages
{
    /// <summary>
    /// <c>GET /api/session/&lt;id&gt;</c>: the session, or null when the server answers 404.
    /// </summary>
    Task<SessionInfo?> GetSessionAsync(string id, CancellationToken cancellationToken);

    /// <summary>
    /// <c>POST /api/session/&lt;id&gt;/synthetic</c> <c>{id, text, delivery: "steer"}</c>; any answer but 200 throws a
    /// <see cref="LaunchException"/> whose <see cref="LaunchException.HttpStatus"/> is the answer's (409: the input id
    /// is already on another session, K2).
    /// </summary>
    Task SteerAsync(string id, string inputId, string text, CancellationToken cancellationToken);

    /// <summary>
    /// The first page of <c>GET /api/session?parentID=null&amp;archived=true</c> (<paramref name="cursor"/> null), or the
    /// page <paramref name="cursor"/> names (issue #260: whether the track had an orchestrator session that is archived
    /// now). <see cref="Opencode2Api"/> asks the server; this default (a fake that models no archived session) is one
    /// empty last page.
    /// </summary>
    Task<SessionPage> ListArchivedSessionsAsync(string? cursor, CancellationToken cancellationToken) =>
        Task.FromResult(new SessionPage([], Next: null));
}
