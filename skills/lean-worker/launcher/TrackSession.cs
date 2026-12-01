// One session of a track (TrackSessions): what the server listed and the launcher's metadata read from it.

namespace LeanWorker;

internal sealed record TrackSession(SessionInfo Info, SessionMeta Meta);
