using System.Text.Json.Nodes;

namespace LeanWorker;

/// <summary>
/// The calls the v2 client of a run makes besides the create (spec L1-L4): the seam of <see cref="SessionFollower"/>
/// and <see cref="V2Stop"/>. <see cref="Opencode2Api"/> is the real one (every call through the verified connection);
/// a unit test gives a fake event source and a fake API.
/// </summary>
internal interface ISessionApi
{
    /// <summary>
    /// <c>GET /api/event</c>: the server's live events, each an object with a string <c>type</c>, until the stream
    /// ends (the enumeration ends) or drops (it throws).
    /// </summary>
    IAsyncEnumerable<JsonObject> EventsAsync(CancellationToken cancellationToken);

    /// <summary>
    /// <c>GET /api/session/&lt;id&gt;</c> as the follower reads it; null when the server answers 404.
    /// </summary>
    Task<SessionState?> SessionStateAsync(string id, CancellationToken cancellationToken);

    /// <summary>
    /// <c>GET /api/session/&lt;id&gt;/message</c>, every page, oldest first (L3's re-read).
    /// </summary>
    Task<IReadOnlyList<JsonObject>> MessagesAsync(string id, CancellationToken cancellationToken);

    /// <summary>
    /// <c>GET /api/session?parentID=&lt;id&gt;</c>, every page: the ids of the direct child sessions of
    /// <paramref name="id"/> (L3's re-read walks them, so a step a child finished during a drop is counted).
    /// </summary>
    Task<IReadOnlyList<string>> ChildSessionsAsync(string id, CancellationToken cancellationToken);

    /// <summary>
    /// The server's identity: its pid (on a verified connection, the process the listener check saw holding the server
    /// side of a connection opened for <c>GET /api/info</c> alone; a <c>pid</c> in the answer that is not that process
    /// is refused, exit 8) and that process's start time from <c>/proc/&lt;pid&gt;/stat</c> (null when it cannot be
    /// read). A changed identity is a restart (S6).
    /// </summary>
    Task<ServerIdentity> ServerIdentityAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Whether <c>GET /api/session/active</c> lists <paramref name="id"/> (running).
    /// </summary>
    Task<bool> IsActiveAsync(string id, CancellationToken cancellationToken);

    /// <summary>
    /// <c>POST /api/session/&lt;id&gt;/interrupt</c> (L4): its <c>interrupted</c> flag (false: nothing was running).
    /// </summary>
    Task<bool> InterruptAsync(string id, CancellationToken cancellationToken);
}
