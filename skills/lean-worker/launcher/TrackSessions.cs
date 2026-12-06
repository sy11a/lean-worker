// The opencode 2 sessions of one track (spec I7): GET /api/session?parentID=null&archived=false paged 50 at a time by
// cursor.next, matching metadata.track in the client (the list route has no metadata filter). A session whose metadata
// does not name the track is someone else's and skipped; one that names it must hold the launcher's metadata shape
// (SessionMeta.Read), else the lookup fails rather than guess. At most MaxPages pages are read: a server with more root
// sessions that are not archived is refused (exit 2), as is a cursor that repeats.
//
// Live (I3, the opencode side): a root session of the track with role orchestrator that is not archived. 2.4.2 has no
// "lost" state (SessionInfo), so not archived is the whole test. A Claude record (T5) also holds a track in I3: that is
// ClaudeRecordSource.TrackHolder's check (OrchestratorCommand), and the session-start hook (SessionStartHook) uses this one
// for the opencode side; this class covers opencode sessions only.

using System.Globalization;

namespace LeanWorker;

internal sealed class TrackSessions
{
    /// <summary>
    /// The most pages read (50 sessions each).
    /// </summary>
    public const int MaxPages = 100;

    private TrackSessions(string track, IReadOnlyList<TrackSession> sessions, int pages)
    {
        Track = track;
        Sessions = sessions;
        Pages = pages;
    }

    /// <summary>
    /// The track looked up.
    /// </summary>
    public string Track { get; }

    /// <summary>
    /// The root sessions of the track that are not archived, in the order the server listed them.
    /// </summary>
    public IReadOnlyList<TrackSession> Sessions { get; }

    /// <summary>
    /// The pages read.
    /// </summary>
    public int Pages { get; }

    /// <summary>
    /// Pages through <paramref name="pages"/> and keeps the sessions of <paramref name="track"/>.
    /// </summary>
    public static async Task<TrackSessions> FindAsync(ISessionPages pages, string track, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pages);
        if (!OwnerKeys.ValidTrack(track))
        {
            throw new LaunchException($"\"{ContextLine.Escape(track ?? string.Empty)}\" is not a track name <repo> or <repo>/<name> (I1)");
        }

        List<TrackSession> found = [];
        HashSet<string> cursors = new(StringComparer.Ordinal);
        string? cursor = null;
        int read = 0;
        do
        {
            if (read == MaxPages)
            {
                throw new LaunchException($"the opencode 2 server lists more than {MaxPages * Opencode2Api.PageSize} root sessions that are not archived ({MaxPages} pages read); archive old sessions before looking up track {track} (I7)");
            }

            SessionPage page = await pages.ListSessionsAsync(cursor, cancellationToken).ConfigureAwait(false);
            read++;
            foreach (SessionInfo session in page.Sessions)
            {
                if (session.Archived || !string.Equals(session.MetadataTrack, track, StringComparison.Ordinal))
                {
                    continue;
                }

                found.Add(new TrackSession(session, SessionMeta.Read(session.Metadata!, session.Id)));
            }

            cursor = page.Next;
            if (cursor is not null && !cursors.Add(cursor))
            {
                throw new LaunchException($"the opencode 2 server gave the same session cursor twice while listing track {track} (I7)");
            }
        }
        while (cursor is not null);

        return new TrackSessions(track, found, read);
    }

    /// <summary>
    /// Issue #260: whether <paramref name="track"/> has an archived root session of <paramref name="role"/> (the
    /// predecessor of a succession), paging <paramref name="list"/> (the <c>archived=true</c> listing) as
    /// <see cref="FindAsync"/> pages, at most <see cref="MaxPages"/> pages, ending at the first one found. A session
    /// that names the track must hold the launcher's metadata shape; more pages than the bound, a cursor that repeats or a
    /// failed page is a <see cref="LaunchException"/> (nothing is guessed).
    /// </summary>
    public static async Task<bool> AnyArchivedAsync(Func<string?, CancellationToken, Task<SessionPage>> list, string track, string role, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(list);
        HashSet<string> cursors = new(StringComparer.Ordinal);
        string? cursor = null;
        int read = 0;
        do
        {
            if (read == MaxPages)
            {
                throw new LaunchException($"the opencode 2 server lists more than {MaxPages * Opencode2Api.PageSize} archived root sessions ({MaxPages} pages read) and none of them is an {role} session of track {track}; archive listing not finished (I7)");
            }

            SessionPage page = await list(cursor, cancellationToken).ConfigureAwait(false);
            read++;
            foreach (SessionInfo session in page.Sessions)
            {
                if (session.Archived && string.Equals(session.MetadataTrack, track, StringComparison.Ordinal)
                    && string.Equals(SessionMeta.Read(session.Metadata!, session.Id).Role, role, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            cursor = page.Next;
            if (cursor is not null && !cursors.Add(cursor))
            {
                throw new LaunchException($"the opencode 2 server gave the same session cursor twice while listing the archived sessions of track {track} (I7)");
            }
        }
        while (cursor is not null);

        return false;
    }

    /// <summary>
    /// The live sessions of <paramref name="role"/> (I3 for <see cref="SessionMeta.Orchestrator"/>).
    /// </summary>
    public IReadOnlyList<TrackSession> Live(string role) =>
        [.. Sessions.Where(s => !s.Info.Archived && string.Equals(s.Meta.Role, role, StringComparison.Ordinal))];

    /// <summary>
    /// The session of <paramref name="role"/> with the highest generation that is not archived (I7, K3), or null when
    /// there is none; two with that generation are an error (the track's succession is broken).
    /// </summary>
    public TrackSession? Current(string role)
    {
        IReadOnlyList<TrackSession> live = Live(role);
        if (live.Count is 0)
        {
            return null;
        }

        int highest = live.Max(s => s.Meta.Generation);
        List<TrackSession> top = [.. live.Where(s => s.Meta.Generation == highest)];
        return top.Count is 1
            ? top[0]
            : throw new LaunchException(string.Create(CultureInfo.InvariantCulture,
                $"track {Track} has {top.Count} {role} sessions of generation {highest} that are not archived ({string.Join(", ", top.Select(s => ContextLine.Escape(s.Info.Id)))})"));
    }
}
