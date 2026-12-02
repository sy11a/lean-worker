// The opencode 2 server as a source of `status` rows (spec T1, T3; plan P3-10): one read gives one ServerSnapshot.
//   - the root sessions not archived, paged as I7 pages them (GET /api/session?parentID=null&archived=false, 50 a page,
//     a later page sends only its cursor; at most TrackSessions.MaxPages pages, a repeated cursor ends the listing), all
//     tracks (the default scope is the whole machine);
//   - GET /api/session/active (running);
//   - the open permission requests (GET /api/permission/request for the server's default location and for each
//     distinct session directory, at most MaxLocations; deduplicated by request id), and the undelivered inbox items of
//     the sessions that are not running (GET /api/session/<id>/inbox, at most MaxProbes): together, waiting;
//   - the sessions a run of the index names but the listing does not hold (archived, or unknown: a 404 is lost),
//     looked up one by one (GET /api/session/<id>, at most MaxProbes).
// Every answer is untrusted input: bounded in size by Opencode2Api (MaxBody), parsed strictly (no duplicate key), then
// checked per field (ServerSession); an answer of the wrong shape for the listing or the active set makes the whole
// source stale, a wrong item or a failed sub-read only drops that item (counted in the note). The whole read has one
// deadline (Limits.Deadline): what has not answered by then is not waited for, so a slow server costs a table at most
// that long, and its rows are stale, never lost. Nothing here throws but a cancellation of the caller's token.

using System.Globalization;
using System.Text.Json.Nodes;

namespace LeanWorker;

internal sealed class ServerSource(IStatusServer server, TimeProvider clock, ServerSource.Limits? limits = null)
{
    /// <summary>
    /// The bounds of one read: its deadline, the pages listed, the per-session reads (inbox, lookups), the permission
    /// locations, and how many calls run at once.
    /// </summary>
    internal sealed record Limits(TimeSpan Deadline, int MaxPages, int MaxProbes, int MaxLocations, int Parallel)
    {
        public static Limits Default { get; } = new(TimeSpan.FromSeconds(10), TrackSessions.MaxPages, MaxProbes: 64, MaxLocations: 16, Parallel: 4);
    }

    /// <summary>
    /// The most keys of <c>/api/session/active</c> and items of a permission or inbox list read.
    /// </summary>
    internal const int MaxItems = 10_000;

    private const string ListWhat = "GET /api/session (root sessions not archived)";
    private const string ActiveWhat = "GET /api/session/active";

    private readonly Limits _limits = limits ?? Limits.Default;

    /// <summary>
    /// One read; <paramref name="wanted"/> are the session ids the run index names (looked up when the listing lacks
    /// them). Never throws but an <see cref="OperationCanceledException"/> of <paramref name="cancellationToken"/>.
    /// </summary>
    public async Task<ServerSnapshot> ReadAsync(IReadOnlyCollection<string> wanted, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(wanted);
        using CancellationTokenSource deadline = new(_limits.Deadline, clock);
        using CancellationTokenSource token = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        Dictionary<string, ServerSession> sessions = new(StringComparer.Ordinal);
        HashSet<string> active = new(StringComparer.Ordinal);
        List<string> notes = [];
        try
        {
            await ListAsync(sessions, notes, token.Token).ConfigureAwait(false);
            await ActiveAsync(active, token.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (Usable(ex, cancellationToken))
        {
            return ServerSnapshot.Stale(deadline.IsCancellationRequested ? "the opencode 2 server did not answer in time" : Problem(ex), clock.GetUtcNow());
        }

        Probes probes = new(_limits, server, token.Token);
        await probes.RunAsync(sessions, active, wanted).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (probes.Failed > 0)
        {
            notes.Add(string.Create(CultureInfo.InvariantCulture, $"{probes.Failed} server reads failed or did not answer in time"));
        }

        foreach ((string id, ServerSession s) in probes.Found)
        {
            _ = sessions.TryAdd(id, s);
        }

        return new ServerSnapshot(Answered: true, Problem: null, sessions, probes.Unknown, active, probes.Permissions, probes.Inbox,
            notes.Count > 0 ? string.Join("; ", notes) : null, clock.GetUtcNow());
    }

    /// <summary>
    /// The I7 listing into <paramref name="sessions"/>: a page that is not an object with a data array fails the read;
    /// an item without a usable id is counted; more than <see cref="Limits.MaxPages"/> pages, or a repeated cursor, ends
    /// the listing with a note.
    /// </summary>
    private async Task ListAsync(Dictionary<string, ServerSession> sessions, List<string> notes, CancellationToken token)
    {
        string limit = Opencode2Api.PageSize.ToString(CultureInfo.InvariantCulture);
        string query = $"/api/session?parentID=null&archived=false&limit={limit}";
        HashSet<string> cursors = new(StringComparer.Ordinal);
        int refused = 0;
        for (int page = 0; ; page++)
        {
            if (page == _limits.MaxPages)
            {
                notes.Add(string.Create(CultureInfo.InvariantCulture, $"the server lists more than {page * Opencode2Api.PageSize} root sessions; the first {page} pages shown"));
                break;
            }

            JsonNode? answer = await server.GetAsync(query, ListWhat, token).ConfigureAwait(false);
            if (answer is not JsonObject o || o["data"] is not JsonArray data)
            {
                throw SessionInfo.Bad(ListWhat, "the page is not an object with a data array");
            }

            foreach (JsonNode? item in data)
            {
                if (ServerSession.Read(item) is { Archived: false } s)
                {
                    _ = sessions.TryAdd(s.Id, s);
                }
                else
                {
                    refused++;
                }
            }

            if (o["cursor"] is not JsonObject cursor || ServerSession.Str(cursor, "next", 4096) is not { } next || data.Count is 0)
            {
                break;
            }

            if (!cursors.Add(next))
            {
                notes.Add("the server gave the same session cursor twice; the listing stopped there");
                break;
            }

            query = $"/api/session?cursor={Uri.EscapeDataString(next)}&limit={limit}";
        }

        if (refused is 0)
        {
            return;
        }

        notes.Add(string.Create(CultureInfo.InvariantCulture, $"{refused} listed sessions not usable"));
    }

    private async Task ActiveAsync(HashSet<string> active, CancellationToken token)
    {
        JsonNode? answer = await server.GetAsync("/api/session/active", ActiveWhat, token).ConfigureAwait(false);
        if (answer?["data"] is not JsonObject data)
        {
            throw SessionInfo.Bad(ActiveWhat, "data is not an object");
        }

        foreach ((string id, JsonNode? _) in data.Take(MaxItems))
        {
            if (id.Length <= ServerSession.MaxId && id.StartsWith("ses", StringComparison.Ordinal))
            {
                _ = active.Add(id);
            }
        }
    }

    /// <summary>
    /// Whether <paramref name="ex"/> is a failure of the server (its answer, its connection, the deadline), not the
    /// caller's own cancellation nor a fatal one.
    /// </summary>
    internal static bool Usable(Exception ex, CancellationToken caller)
    {
        return ex is not (OutOfMemoryException or StackOverflowException or AccessViolationException)
               && !(ex is OperationCanceledException && caller.IsCancellationRequested);
    }

    /// <summary>
    /// The header's text for a failed read: the launcher's own message for a <see cref="LaunchException"/> (fixed texts
    /// that name the call, never the password), a fixed one otherwise.
    /// </summary>
    internal static string Problem(Exception ex) =>
        ex is LaunchException ? TerminalText.Clean(ex.Message, 300) : "the opencode 2 server's answer could not be used";

    /// <summary>
    /// The per-session reads of one snapshot, run at most <see cref="Limits.Parallel"/> at a time: the permission
    /// locations, the inboxes of the sessions not running and the lookups of the ids the listing lacks. Each failure
    /// is counted and drops only its own item.
    /// </summary>
    private sealed class Probes(Limits limits, IStatusServer server, CancellationToken token)
    {
        private readonly object _gate = new();
        private readonly Dictionary<string, HashSet<string>> _permissions = new(StringComparer.Ordinal);
        private int _failed;
        private int _next = -1;

        public Dictionary<string, ServerSession> Found { get; } = new(StringComparer.Ordinal);

        public HashSet<string> Unknown { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, int> Inbox { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, IReadOnlySet<string>> Permissions { get; } = new(StringComparer.Ordinal);

        public int Failed => Volatile.Read(ref _failed);

        public async Task RunAsync(Dictionary<string, ServerSession> sessions, HashSet<string> active, IReadOnlyCollection<string> wanted)
        {
            List<Func<Task>> reads = [async () => await PermissionsAsync(directory: null).ConfigureAwait(false)];
            reads.AddRange(sessions.Values.Select(s => s.Directory).OfType<string>().Distinct(StringComparer.Ordinal).Take(limits.MaxLocations)
                .Select(dir => (Func<Task>)(async () => await PermissionsAsync(dir).ConfigureAwait(false))));
            // Orchestrators first: an inbox item waiting for one is what the operator acts on.
            IEnumerable<ServerSession> idle = sessions.Values.Where(s => !active.Contains(s.Id))
                .OrderBy(s => s.Role is SessionMeta.Orchestrator ? 0 : 1).Take(limits.MaxProbes);
            reads.AddRange(idle.Select(s => (Func<Task>)(async () => await InboxAsync(s.Id).ConfigureAwait(false))));
            reads.AddRange(wanted.Where(id => !sessions.ContainsKey(id)).Distinct(StringComparer.Ordinal).Take(limits.MaxProbes)
                .Select(id => (Func<Task>)(async () => await LookupAsync(id).ConfigureAwait(false))));
            // At most Parallel workers, each taking the next read until none is left.
            int workers = Math.Clamp(limits.Parallel, 1, reads.Count);
            await Task.WhenAll(Enumerable.Range(0, workers).Select(async _ => await WorkerAsync(reads).ConfigureAwait(false))).ConfigureAwait(false);
            lock (_gate)
            {
                foreach ((string id, HashSet<string> requests) in _permissions)
                {
                    Permissions[id] = requests;
                }
            }
        }

        /// <summary>
        /// One worker: the next read not taken yet, until none is left; any failure of a read (the deadline included)
        /// is counted, never thrown.
        /// </summary>
        private async Task WorkerAsync(List<Func<Task>> reads)
        {
            int at;
            while ((at = Interlocked.Increment(ref _next)) < reads.Count)
            {
                try
                {
                    token.ThrowIfCancellationRequested();
                    await reads[at]().ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
                {
                    _ = Interlocked.Increment(ref _failed);
                }
            }
        }

        private async Task PermissionsAsync(string? directory)
        {
            string query = directory is null ? string.Empty : "?location%5Bdirectory%5D=" + Uri.EscapeDataString(directory);
            JsonNode? answer = await server.GetAsync("/api/permission/request" + query, "GET /api/permission/request", token).ConfigureAwait(false);
            if (answer?["data"] is not JsonArray data)
            {
                throw SessionInfo.Bad("GET /api/permission/request", "data is not an array");
            }

            foreach (JsonObject request in data.Take(MaxItems).OfType<JsonObject>())
            {
                if (ServerSession.Str(request, "sessionID", ServerSession.MaxId) is { } session && ServerSession.Str(request, "id", ServerSession.MaxId) is { } id)
                {
                    Add(session, id);
                }
            }
        }

        private void Add(string session, string request)
        {
            lock (_gate)
            {
                if (!_permissions.TryGetValue(session, out HashSet<string>? set))
                {
                    set = new HashSet<string>(StringComparer.Ordinal);
                    _permissions[session] = set;
                }

                _ = set.Add(request);
            }
        }

        private async Task InboxAsync(string id)
        {
            JsonNode? answer = await server.GetAsync("/api/session/" + Uri.EscapeDataString(id) + "/inbox", "GET /api/session/<id>/inbox", token).ConfigureAwait(false);
            if (answer is null)
            {
                return;
            }

            if (answer["data"] is not JsonArray data)
            {
                throw SessionInfo.Bad("GET /api/session/<id>/inbox", "data is not an array");
            }

            lock (_gate)
            {
                Inbox[id] = Math.Min(data.Count, MaxItems);
            }
        }

        private async Task LookupAsync(string id)
        {
            JsonNode? answer = await server.GetAsync("/api/session/" + Uri.EscapeDataString(id), "GET /api/session/<id>", token).ConfigureAwait(false);
            lock (_gate)
            {
                if (answer is null)
                {
                    _ = Unknown.Add(id);
                }
                else if (ServerSession.Read(answer["data"]) is { } s && string.Equals(s.Id, id, StringComparison.Ordinal))
                {
                    Found[id] = s;
                }
                else
                {
                    _ = Interlocked.Increment(ref _failed);
                }
            }
        }
    }
}
