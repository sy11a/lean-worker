// The paging of the root sessions that are not archived (spec I7), the seam of TrackSessions: Opencode2Api is the real
// one; a unit test gives fake pages.

namespace LeanWorker;

internal interface ISessionPages
{
    /// <summary>
    /// The first page of <c>GET /api/session?parentID=null&amp;archived=false</c> (<paramref name="cursor"/> null), or
    /// the page <paramref name="cursor"/> (a previous page's <c>cursor.next</c>) names.
    /// </summary>
    Task<SessionPage> ListSessionsAsync(string? cursor, CancellationToken cancellationToken);
}
