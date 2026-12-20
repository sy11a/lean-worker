// The opencode 2 server as a source of `status` rows (spec T1, T3; plan P3-10): one read gives one ServerSnapshot.
//   - the root sessions not archived, paged as I7 pages them (GET /api/session?parentID=null&archived=false, 50 a page,
//     a later page sends only its cursor; at most TrackSessions.MaxPages pages, a repeated cursor ends the listing), all
//     tracks (the default scope is the whole machine);
//   - GET /api/session/active (running);
//   - the open permission requests (GET /api/permission/request for the server's default location and for each
//     distinct session directory, at most MaxLocations; deduplicated by request id), and the undelivered inbox items of
//     the sessions that are not running (GET /api/session/<id>/inbox, at most MaxProbes): together, waiting. The slots
//     go first to the running sessions, then the launcher's (a track in their metadata) and the joined runs', then the
//     other tools'; a session whose read was skipped by a bound or failed is recorded (PermissionsUnchecked,
//     InboxUnchecked), so the table never calls it idle or running with confidence (StatusMerge: stale, "waiting not
//     checked"). A running session's inbox is not read, and it is recorded as unchecked too: when an event says it
//     stopped, it is stale until the next snapshot reads its inbox (m-a). A permission read cut at MaxItems does not
//     count its location as read (m-b);
//   - the sessions a run of the index names but the listing does not hold (archived, or unknown: a 404 is lost),
//     looked up one by one (GET /api/session/<id>, at most MaxProbes), before the waiting reads, which cover them too;
//   - for each live orchestrator session (role orchestrator, not archived, with a directory; P3-13): its fill (C1,
//     OrchestratorReads: the newest finished assistant step over its model's divisor from GET /api/model for its
//     directory, one model read per directory; at most MaxProbes sessions, one past the bound shows "-") and its
//     location's plugin list (R1's location check: lean-worker-reload active there from its pinned folder in the v2
//     home, the constructor's v2Home; at most MaxLocations directories). A check that fails (an answer without the
//     plugin active from that folder, for another location, or an error status) marks the sessions there
//     (ReloadInactive); a live orchestrator whose check did not run (its directory past MaxLocations, the read cut by
//     the deadline or the connection or its answer not readable, no directory, no v2 home) is marked not checked
//     (ReloadUnchecked; the cut read is also counted as failed). A session is never in both; one in neither was
//     checked and the plugin is active there (#295);
//   - #265 m2: the sessions left busy without idle and not active (a restart cut, S6) looked at again: each looked up once
//     more (at most MaxProbes) and then the active set read again; one that the second look shows ended, or running, is
//     not a cut; one it could not settle is recorded (CutUnchecked) and reads stale, never failed.
// Every answer is untrusted input: bounded in size by Opencode2Api (MaxBody), parsed strictly (no duplicate key), then
// checked per field (ServerSession); an answer of the wrong shape for the listing or the active set makes the whole
// source stale, a wrong item or a failed sub-read only drops that item (counted in the note). The whole read has one
// deadline (Limits.Deadline): what has not answered by then is not waited for, so a slow server costs a table at most
// that long, and its rows are stale, never lost. Nothing here throws but a cancellation of the caller's token.

using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;

namespace LeanWorker;

/// <summary>
/// The source; <paramref name="v2Home"/> is the v2 home (runtime.json's <c>opencode2.home</c>) whose
/// <c>plugins/lean-worker-reload</c> folder the location check matches; null (not known) leaves every live
/// orchestrator's check not run (<see cref="ServerSnapshot.ReloadUnchecked"/>).
/// </summary>
internal sealed class ServerSource(IStatusServer server, TimeProvider clock, ServerSource.Limits? limits = null, string? v2Home = null)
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
            await ReadActiveAsync(server, active, token.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (Usable(ex, cancellationToken))
        {
            return ServerSnapshot.Stale(deadline.IsCancellationRequested ? "the opencode 2 server did not answer in time" : Problem(ex), clock.GetUtcNow());
        }

        Probes probes = new(_limits, server, v2Home, token.Token);
        await probes.RunAsync(sessions, active, wanted).ConfigureAwait(false);
        HashSet<string> cutUnchecked = await probes.ConfirmCutsAsync(sessions, active, [.. wanted]).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (probes.Failed > 0)
        {
            notes.Add(string.Create(CultureInfo.InvariantCulture, $"{probes.Failed} server reads failed or did not answer in time"));
        }

        if (cutUnchecked.Count > 0)
        {
            notes.Add(string.Create(CultureInfo.InvariantCulture, $"{cutUnchecked.Count} sessions left busy could not be checked again (shown stale)"));
        }

        foreach ((string id, ServerSession s) in probes.Found)
        {
            _ = sessions.TryAdd(id, s);
        }

        return new ServerSnapshot(Answered: true, Problem: null, sessions, probes.Unknown, active, probes.Permissions, probes.Inbox,
            notes.Count > 0 ? string.Join("; ", notes) : null, clock.GetUtcNow())
        {
            PermissionsUnchecked = probes.PermissionsUnchecked,
            InboxUnchecked = probes.InboxUnchecked,
            Fills = probes.Fills,
            ReloadInactive = probes.ReloadInactive,
            ReloadUnchecked = probes.ReloadUnchecked,
            CutUnchecked = cutUnchecked,
        };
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

    private static async Task ReadActiveAsync(IStatusServer server, HashSet<string> active, CancellationToken token)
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
    private sealed class Probes(Limits limits, IStatusServer server, string? home, CancellationToken token)
    {
        private readonly object _gate = new();
        private readonly Dictionary<string, HashSet<string>> _permissions = new(StringComparer.Ordinal);
        private readonly HashSet<string> _locationsRead = new(StringComparer.Ordinal);
        private readonly HashSet<string> _inboxRead = new(StringComparer.Ordinal);
        private readonly HashSet<string> _reloadRead = new(StringComparer.Ordinal);
        private bool _defaultRead;
        private int _failed;

        public Dictionary<string, ServerSession> Found { get; } = new(StringComparer.Ordinal);

        public HashSet<string> Unknown { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, int> Inbox { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, IReadOnlySet<string>> Permissions { get; } = new(StringComparer.Ordinal);

        /// <summary>
        /// The fills of the live orchestrator sessions (P3-13).
        /// </summary>
        public Dictionary<string, double> Fills { get; } = new(StringComparer.Ordinal);

        /// <summary>
        /// The live orchestrator sessions whose location does not show the reload plugin active (P3-13).
        /// </summary>
        public HashSet<string> ReloadInactive { get; } = new(StringComparer.Ordinal);

        /// <summary>
        /// The live orchestrator sessions whose location check did not run (P3-13, #295): their directory past
        /// <see cref="Limits.MaxLocations"/>, the read cut by the deadline or the connection or its answer not readable,
        /// no directory, or the v2 home not known. Never in <see cref="ReloadInactive"/> too.
        /// </summary>
        public HashSet<string> ReloadUnchecked { get; } = new(StringComparer.Ordinal);

        private readonly Dictionary<string, Task<JsonNode?>> _models = new(StringComparer.Ordinal);

        public int Failed => Volatile.Read(ref _failed);

        /// <summary>
        /// The sessions whose open permission requests were not read (their location's read skipped by
        /// <see cref="Limits.MaxLocations"/>, or failed).
        /// </summary>
        public HashSet<string> PermissionsUnchecked { get; } = new(StringComparer.Ordinal);

        /// <summary>
        /// The sessions whose inbox was not read (skipped by <see cref="Limits.MaxProbes"/>, or failed), the running ones
        /// included: their inbox is not read (an inbox item makes only a session that is not running wait), and
        /// <see cref="ServerSnapshot.WaitingUnchecked"/> looks at this set only once the session is not running (an
        /// event ended its execution, m-a).
        /// </summary>
        public HashSet<string> InboxUnchecked { get; } = new(StringComparer.Ordinal);

        /// <summary>
        /// The reads in two rounds: first the lookups of the wanted ids the listing lacks (so a joined run's archived
        /// session gets its waiting reads too), then the permission locations and the inboxes, their slots given first
        /// to the running sessions, then the launcher's (a track in their metadata) and the joined runs', then the rest;
        /// orchestrators first within each. <paramref name="sessions"/> gets the sessions found by the lookups.
        /// </summary>
        public async Task RunAsync(Dictionary<string, ServerSession> sessions, HashSet<string> active, IReadOnlyCollection<string> wanted)
        {
            HashSet<string> joined = new(wanted, StringComparer.Ordinal);
            IEnumerable<string> missing = wanted.Where(id => !sessions.ContainsKey(id)).Distinct(StringComparer.Ordinal).Take(limits.MaxProbes);
            await Task.WhenAll(Workers([.. missing.Select(id => (Func<Task>)(async () => await LookupAsync(id).ConfigureAwait(false)))])).ConfigureAwait(false);
            foreach ((string id, ServerSession s) in Found)
            {
                _ = sessions.TryAdd(id, s);
            }

            IOrderedEnumerable<ServerSession> order = sessions.Values.OrderBy(s => Rank(s, active, joined)).ThenBy(s => s.Role is SessionMeta.Orchestrator ? 0 : 1);
            List<ServerSession> ranked = [.. order.ThenBy(s => s.Id, StringComparer.Ordinal)];
            List<string> locations = [.. ranked.Select(s => s.Directory).OfType<string>().Distinct(StringComparer.Ordinal).Take(limits.MaxLocations)];
            List<string> inboxes = [.. ranked.Where(s => !active.Contains(s.Id)).Select(s => s.Id).Take(limits.MaxProbes)];
            List<Func<Task>> reads = [async () => await PermissionsAsync(directory: null).ConfigureAwait(false)];
            reads.AddRange(locations.Select(dir => (Func<Task>)(async () => await PermissionsAsync(dir).ConfigureAwait(false))));
            reads.AddRange(inboxes.Select(id => (Func<Task>)(async () => { server.Seed(id, sessions.TryGetValue(id, out ServerSession? row) ? row.Project : null); await InboxAsync(id).ConfigureAwait(false); })));

            // P3-13: each live orchestrator's fill (at most MaxProbes; one past the bound has no fill, "-") and its
            // location's reload plugin check (at most MaxLocations directories; none without the v2 home), after the
            // waiting reads in the same workers. A live orchestrator whose check did not run is marked not checked.
            List<ServerSession> live = [.. ranked.Where(s => s.Role is SessionMeta.Orchestrator && !s.Archived)];
            List<ServerSession> orchestrators = [.. live.Where(s => s.Directory is not null)];
            reads.AddRange(orchestrators.Take(limits.MaxProbes).Select(s => (Func<Task>)(async () => await FillAsync(s).ConfigureAwait(false))));
            if (home is not null)
            {
                reads.AddRange(orchestrators.Select(s => s.Directory!).Distinct(StringComparer.Ordinal).Take(limits.MaxLocations)
                    .Select(dir => (Func<Task>)(async () => await ReloadAsync(dir, home, orchestrators).ConfigureAwait(false))));
            }

            await Task.WhenAll(Workers(reads)).ConfigureAwait(false);
            lock (_gate)
            {
                foreach (ServerSession s in live)
                {
                    // ReloadInactive holds only sessions of a read directory, so a session is never in both sets.
                    if (s.Directory is not { } dir || !_reloadRead.Contains(dir))
                    {
                        _ = ReloadUnchecked.Add(s.Id);
                    }
                }

                foreach ((string id, HashSet<string> requests) in _permissions)
                {
                    Permissions[id] = requests;
                }

                foreach (ServerSession s in sessions.Values)
                {
                    // A session without a location is covered by the server's default location's read.
                    if (s.Directory is { } dir ? !_locationsRead.Contains(dir) : !_defaultRead)
                    {
                        _ = PermissionsUnchecked.Add(s.Id);
                    }

                    if (!_inboxRead.Contains(s.Id))
                    {
                        _ = InboxUnchecked.Add(s.Id);
                    }
                }
            }
        }

        /// <summary>
        /// The workers of one round of reads: at most <see cref="Limits.Parallel"/>, each taking the next read until none
        /// is left.
        /// </summary>
        private List<Task> Workers(List<Func<Task>> reads)
        {
            StrongBox<int> next = new(-1);
            int workers = Math.Clamp(limits.Parallel, 1, Math.Max(1, reads.Count));
            return [.. Enumerable.Range(0, workers).Select(async _ => await WorkerAsync(reads, () => Interlocked.Increment(ref next.Value)).ConfigureAwait(false))];
        }

        /// <summary>
        /// The order of the waiting reads' slots: running sessions, then the launcher's and the joined runs', then the rest.
        /// </summary>
        private static int Rank(ServerSession s, HashSet<string> active, HashSet<string> joined)
        {
            if (active.Contains(s.Id))
            {
                return 0;
            }

            return s.Track is not null || joined.Contains(s.Id) ? 1 : 2;
        }

        /// <summary>
        /// One worker: the next read not taken yet, until none is left; any failure of a read (the deadline included)
        /// is counted, never thrown.
        /// </summary>
        private async Task WorkerAsync(List<Func<Task>> reads, Func<int> take)
        {
            int at;
            while ((at = take()) < reads.Count)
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

            if (data.Count > MaxItems)
            {
                // m-b: the requests past the cut were not read; the sessions behind them are not checked.
                return;
            }

            lock (_gate)
            {
                if (directory is null)
                {
                    _defaultRead = true;
                }
                else
                {
                    _ = _locationsRead.Add(directory);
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
                // A 404: the session is gone since the listing; nothing waits in it.
                lock (_gate)
                {
                    _ = _inboxRead.Add(id);
                }

                return;
            }

            if (answer["data"] is not JsonArray data)
            {
                throw SessionInfo.Bad("GET /api/session/<id>/inbox", "data is not an array");
            }

            lock (_gate)
            {
                Inbox[id] = Math.Min(data.Count, MaxItems);
                _ = _inboxRead.Add(id);
            }
        }

        /// <summary>
        /// C1 of a live orchestrator session (<see cref="OrchestratorReads.NewestStep"/> over its model's divisor in its
        /// directory, the model list read once per directory in this snapshot); nothing found leaves it out of
        /// <see cref="Fills"/> (its cell <c>-</c>).
        /// </summary>
        private async Task FillAsync(ServerSession s)
        {
            server.Seed(s.Id, s.Project);
            JsonNode? answer = await server.GetAsync(OrchestratorReads.MessagesPath(s.Id), "GET /api/session/<id>/message", token).ConfigureAwait(false);
            if (OrchestratorReads.NewestStep(answer) is not { } step)
            {
                return;
            }

            Task<JsonNode?> models;
            lock (_gate)
            {
                if (_models.TryGetValue(s.Directory!, out Task<JsonNode?>? cached))
                {
                    models = cached;
                }
                else
                {
                    models = server.GetAsync(OrchestratorReads.ModelsPath(s.Directory!), "GET /api/model", token);
                    _models[s.Directory!] = models;
                }
            }

            if (OrchestratorReads.Share(step.Tokens, ModelLimits.FromApiModel(await models.ConfigureAwait(false), step.Model)) is not { } share)
            {
                return;
            }

            lock (_gate)
            {
                Fills[s.Id] = share;
            }
        }

        /// <summary>
        /// R1's location check for <paramref name="directory"/> (<see cref="OrchestratorReads.ReloadProblem"/>, the pinned
        /// folder in <paramref name="v2Home"/>): an answer that fails it, or an error answer of the server, marks every
        /// live orchestrator there (<see cref="ReloadInactive"/>); a check that ran either way records its directory as
        /// read. A read cut by the deadline or the connection, or an answer that could not be read, throws (counted as
        /// failed by the worker) and leaves the directory unread: its orchestrators are marked not checked
        /// (<see cref="ReloadUnchecked"/>, in <see cref="RunAsync"/>).
        /// </summary>
        private async Task ReloadAsync(string directory, string v2Home, List<ServerSession> orchestrators)
        {
            string? problem;
            try
            {
                problem = OrchestratorReads.ReloadProblem(
                    await server.GetAsync(OrchestratorReads.PluginsPath(directory), "GET /api/plugin (location)", token).ConfigureAwait(false), directory, v2Home);
            }
            catch (LaunchException ex) when (ex.HttpStatus is not null)
            {
                problem = "the plugin list answered an error";
            }

            lock (_gate)
            {
                _ = _reloadRead.Add(directory);
            }

            if (problem is null)
            {
                return;
            }

            lock (_gate)
            {
                foreach (ServerSession s in orchestrators.Where(s => string.Equals(s.Directory, directory, StringComparison.Ordinal)))
                {
                    _ = ReloadInactive.Add(s.Id);
                }
            }
        }

        /// <summary>
        /// #265 m2: a session left busy without idle and not in <paramref name="active"/> is a restart cut only when a
        /// second look agrees (the listing is read before the active set, so a turn that ended between the two looks the
        /// same): each is looked up again (at most <see cref="Limits.MaxProbes"/>; the fresh session replaces the listed
        /// one), then the active set is read once more (a turn begun since is running). Returns the ones the second look
        /// could not settle (past the bound, a lookup that failed or answered 404, a failed active read): they read stale.
        /// </summary>
        public async Task<HashSet<string>> ConfirmCutsAsync(Dictionary<string, ServerSession> sessions, HashSet<string> active, IReadOnlyList<string> wanted)
        {
            List<string> cuts = CutCandidates(sessions, active, wanted);
            Dictionary<string, double?> listedBusy = cuts.ToDictionary(id => id, id => sessions[id].Busy, StringComparer.Ordinal);
            HashSet<string> unsettled = new(cuts.Skip(limits.MaxProbes), StringComparer.Ordinal);
            if (cuts.Count is 0)
            {
                return unsettled;
            }

            List<string> looked = [.. cuts.Take(limits.MaxProbes)];
            Dictionary<string, ServerSession> again = new(StringComparer.Ordinal);
            await Task.WhenAll(Workers([.. looked.Select(id => (Func<Task>)(async () => { server.Seed(id, sessions.TryGetValue(id, out ServerSession? row) ? row.Project : null); await LookAgainAsync(id, again).ConfigureAwait(false); }))])).ConfigureAwait(false);
            HashSet<string> activeAgain = new(StringComparer.Ordinal);
            bool activeRead = false;
            try
            {
                token.ThrowIfCancellationRequested();
                await ReadActiveAsync(server, activeAgain, token).ConfigureAwait(false);
                activeRead = true;
            }
            catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
            {
                _ = Interlocked.Increment(ref _failed);
            }

            foreach (string id in looked)
            {
                ServerSession? fresh;
                lock (_gate)
                {
                    _ = again.TryGetValue(id, out fresh);
                }

                if (fresh is not null)
                {
                    sessions[id] = fresh;
                }

                if (activeRead && activeAgain.Contains(id))
                {
                    _ = active.Add(id);
                }
                else if (!Settled(fresh, listedBusy[id], activeRead))
                {
                    _ = unsettled.Add(id);
                }
            }

            return unsettled;
        }

        /// <summary>
        /// A cut the second look settles, not running in the second active read: <paramref name="fresh"/> (null: the
        /// lookup failed or answered 404) shows the turn ended, or shows the listed one still busy after a good active
        /// read (a cut, failed). A fresh Busy other than <paramref name="listedBusy"/> is a turn begun since the listing
        /// (it may have ended before the second active read): not the cut the listing showed, so unsettled (stale).
        /// </summary>
        private static bool Settled(ServerSession? fresh, double? listedBusy, bool activeRead) =>
            fresh is not null && (!fresh.BusyWithoutIdle || (activeRead && fresh.Busy == listedBusy));

        /// <summary>
        /// The cuts to look up again: only the sessions a row shows (the launcher's, or one the run index wants), in the
        /// waiting reads' order (Rank, then the <paramref name="wanted"/> order, orchestrators first). A cut of another
        /// session reads failed and is hidden either way, and an old cut that stays busy for good never pushes a shown one
        /// past the bound.
        /// </summary>
        private static List<string> CutCandidates(Dictionary<string, ServerSession> sessions, HashSet<string> active, IReadOnlyList<string> wanted)
        {
            HashSet<string> joined = new(wanted, StringComparer.Ordinal);
            Dictionary<string, int> place = new(StringComparer.Ordinal);
            for (int i = 0; i < wanted.Count; i++)
            {
                _ = place.TryAdd(wanted[i], i);
            }

            return [.. sessions.Values
                .Where(s => s.BusyWithoutIdle && !active.Contains(s.Id) && (s.Track is not null || joined.Contains(s.Id)))
                .OrderBy(s => Rank(s, active, joined))
                .ThenBy(s => place.TryGetValue(s.Id, out int p) ? p : int.MaxValue)
                .ThenBy(s => s.Role is SessionMeta.Orchestrator ? 0 : 1)
                .ThenBy(s => s.Id, StringComparer.Ordinal)
                .Select(s => s.Id),
            ];
        }

        private async Task LookAgainAsync(string id, Dictionary<string, ServerSession> again)
        {
            JsonNode? answer = await server.GetAsync("/api/session/" + Uri.EscapeDataString(id), "GET /api/session/<id>", token).ConfigureAwait(false);
            if (answer is null)
            {
                // Gone since the listing: not settled either way.
                return;
            }

            if (ServerSession.Read(answer["data"]) is { } s && string.Equals(s.Id, id, StringComparison.Ordinal))
            {
                lock (_gate)
                {
                    again[id] = s;
                }

                return;
            }

            _ = Interlocked.Increment(ref _failed);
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
