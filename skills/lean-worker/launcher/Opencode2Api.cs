// The launcher's client of the opencode 2 server (spec I4, I7, L1): HTTP Basic (user opencode, the password file's
// password), a time limit per call, and typed reads of the shapes it uses (SessionInfo, SessionPage: a missing required
// key is an error, an unknown key is ignored). Every call goes through the connection the checks verified
// (V2Connection): ServerProbe.DirectHandler verifies the server side of each connection it opens before a byte (and so
// the password) is sent, or a unit test's fake handler replaces the socket. No proxy, redirect or cookie.
//
// Sessions are placed by the create body's location: {directory} only; 2.4.2 ignores the x-opencode-directory header
// and a location[directory] query (MEASURED.md, G2), so neither is sent.
//
// Session-scoped reads are project-scoped (measured live on the fleet 2.4.2, 2026-12-20): a by-id read without the
// project context answers a scaffold row with null metadata, null location and no permissions, which the confirm and
// the guard rightly refuse. Every answer that names a session's projectID (the create, the get, the confirm, the
// state read, the session lists and their rows) teaches the map (_projects), and every session-scoped call (the
// by-id get, the session calls, the message pages, the interrupt) sends x-opencode-project with what it learned; a
// call on a session of no known project goes without the header, the pre-scoping shape. The create and the list
// endpoints need no project context and send none. The map belongs to one instance, so a session learned or held
// elsewhere is seeded here (Seed) — the create confirmed on another instance (the worker run's follower, stop and
// final turn), a watch action's fresh connection (its target row), the succession's candidate — and the raw by-id
// read carries the map's entry for the path's session.
//
// Failures: no answer in time, a connection that fails or cannot be verified, or a refused password (401, 403) is exit 8
// (LaunchRefusedException, as S4); any other HTTP error or an answer of another shape is exit 2 (LaunchException).

using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LeanWorker;

internal sealed class Opencode2Api : ISessionPages, ISessionApi, ISessionControl, IWakeSessions, IStatusServer
{
    /// <summary>
    /// The longest one call may take, a new connection's listener check included (up to
    /// <see cref="ListenerCheck.RetryWindow"/>, 5 s, when the server defers accept), which it exceeds.
    /// </summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The largest answer read, in bytes (a page of 50 sessions with their permission rules fits many times over).
    /// </summary>
    public const int MaxBody = 4 * 1024 * 1024;

    /// <summary>
    /// The sessions asked for per page (I7).
    /// </summary>
    public const int PageSize = 50;

    private readonly V2Connection _server;
    private readonly TimeSpan _timeout;
    private readonly SocketsHttpHandler? _own;
    private readonly HttpClient _client;
    private readonly Dictionary<string, string> _projects = new(StringComparer.Ordinal);

    /// <summary>
    /// A client of <paramref name="server"/> with <paramref name="timeout"/> per call (null: <see cref="DefaultTimeout"/>).
    /// </summary>
    public Opencode2Api(V2Connection server, TimeSpan? timeout = null)
    {
        ArgumentNullException.ThrowIfNull(server);
        _server = server;
        _timeout = timeout ?? DefaultTimeout;
        if (server.IsVerified)
        {
            _own = ServerProbe.DirectHandler(server.Url, server.Listener, server.Proc, _timeout);
            _client = new HttpClient(_own, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
        }
        else
        {
            _client = new HttpClient(server.Handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
        }
    }

    public void Dispose()
    {
        _client.Dispose();
        _own?.Dispose();
    }

    /// <summary>
    /// The project context of <paramref name="id"/> as learned from the answers (null when none was seen for it: a
    /// session-scoped call then goes without the header, the pre-scoping shape).
    /// </summary>
    private string? ProjectOf(string id) => _projects.TryGetValue(id, out string? project) ? project : null;

    /// <summary>
    /// Teaches the map what another instance knows (<see cref="SessionInfo.ProjectId"/> of a session created and
    /// confirmed elsewhere) or what the caller holds (a watch action's target row, the succession's candidate): the
    /// session-scoped calls on this instance carry it from the first one on, so a fresh instance's reads of a
    /// session it never saw are scoped like the creating instance's (the worker run's create+confirm live on one
    /// instance, the follower, the stop and the final turn on another; the watch actions open a fresh connection per
    /// action). A project the caller holds fills only a gap in the map — what an answer taught stays (the answer is
    /// the fresher word) — and a session that names no project seeds nothing.
    /// </summary>
    public void Seed(string id, string? project)
    {
        if (project is not { Length: > 0 } || _projects.ContainsKey(id))
        {
            return;
        }

        _projects[id] = project;
    }

    /// <summary>
    /// The map's lesson from a read session: its answer names its project, and the session-scoped calls later send it.
    /// </summary>
    private void Learn(SessionInfo session)
    {
        if (session.ProjectId is not { Length: > 0 } project)
        {
            return;
        }

        _projects[session.Id] = project;
    }

    /// <summary>
    /// The lenient lesson of an answer's data the launcher reads in no stricter shape (the state read, a raw by-id
    /// answer): the Session.Info shape's id and projectID, when both are strings, teach the map.
    /// </summary>
    private void Learn(JsonNode? data)
    {
        if (data is not JsonObject o || Json.Str(o, "id") is not { Length: > 0 } id || Json.Str(o, "projectID") is not { Length: > 0 } project)
        {
            return;
        }

        _projects[id] = project;
    }

    /// <summary>
    /// The rows of a listing teach the map (the children of <see cref="ChildSessionsAsync"/> included: their message
    /// reads are session-scoped too).
    /// </summary>
    private void Learn(SessionPage page)
    {
        foreach (SessionInfo session in page.Sessions)
        {
            Learn(session);
        }
    }

    /// <summary>
    /// <see cref="SessionInfo.Read"/> that remembers the answer's project (<see cref="SessionInfo.ProjectId"/>):
    /// every session the launcher reads from any answer teaches the map a session-scoped call later sends.
    /// </summary>
    private SessionInfo ReadSession(JsonNode? node, string what)
    {
        SessionInfo session = SessionInfo.Read(node, what);
        Learn(session);
        return session;
    }

    /// <summary>
    /// <c>POST /api/session</c> with <c>{id, metadata, location: {directory}}</c> and nothing else (I4); returns the
    /// session the answer holds. An existing id is answered with that session unchanged, so the caller confirms it
    /// (<see cref="ConfirmAsync"/>).
    /// </summary>
    public async Task<SessionInfo> CreateSessionAsync(string id, SessionMeta meta, string directory, CancellationToken cancellationToken)
    {
        JsonNode? data = await PostSessionAsync(id, meta, directory, worker: null, agent: null, provider: null, model: null, cancellationToken).ConfigureAwait(false);
        return ReadSession(data, CreateWhat);
    }

    /// <summary>
    /// <see cref="CreateSessionAsync(string, SessionMeta, string, CancellationToken)"/> with the successor's
    /// <c>agent</c> name and <c>model</c> reference — the create body the succession ladder sends (spec R7:
    /// <c>{id, metadata, location, model, agent}</c>). The agent is the staged file-form agent's name
    /// (<see cref="V2AgentFile.Name"/>), the model the body's <c>model</c> object <c>{id, providerID}</c> of
    /// R3's rule (Q8); a null part sends no key (the server's default stands), as a worker body's null floor does.
    /// </summary>
    public async Task<SessionInfo> CreateSessionAsync(string id, SessionMeta meta, string directory, string? agent, string? provider, string? model, CancellationToken cancellationToken)
    {
        JsonNode? data = await PostSessionAsync(id, meta, directory, worker: null, agent, provider, model, cancellationToken).ConfigureAwait(false);
        return ReadSession(data, CreateWhat);
    }

    /// <summary>
    /// <see cref="CreateSessionAsync(string, SessionMeta, string, CancellationToken)"/> with a worker's
    /// <c>agent</c>, <c>model</c> and <c>permissions</c> (the floor, spec P1) in the body (plan A1/A8: ids only).
    /// </summary>
    public async Task<SessionInfo> CreateSessionAsync(string id, SessionMeta meta, string directory, WorkerSessionBody? worker, CancellationToken cancellationToken)
    {
        JsonNode? data = await PostSessionAsync(id, meta, directory, worker, agent: null, provider: null, model: null, cancellationToken).ConfigureAwait(false);
        return ReadSession(data, CreateWhat);
    }

    private const string CreateWhat = "POST /api/session";

    /// <summary>
    /// The create call; returns the answer's data.
    /// </summary>
    private async Task<JsonNode?> PostSessionAsync(string id, SessionMeta meta, string directory, WorkerSessionBody? worker, string? agent, string? provider, string? model, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(id);
        ArgumentNullException.ThrowIfNull(meta);
        ArgumentNullException.ThrowIfNull(directory);
        if (worker is not null && (agent is not null || model is not null))
        {
            throw new ArgumentException("a create body carries a worker's part or the succession's agent and model, never both", nameof(worker));
        }

        JsonObject body = new()
        {
            ["id"] = id,
            ["metadata"] = meta.ToJson(),
            ["location"] = new JsonObject { ["directory"] = directory },
        };
        worker?.AddTo(body);
        if (agent is not null)
        {
            body["agent"] = agent;
        }

        if (provider is { Length: > 0 } && model is { Length: > 0 })
        {
            body["model"] = new JsonObject { ["id"] = model, ["providerID"] = provider };
        }

        JsonNode? answer = await SendAsync(HttpMethod.Post, "/api/session", body, CreateWhat, notFoundIsNull: false, cancellationToken: cancellationToken).ConfigureAwait(false);
        return Data(answer, CreateWhat);
    }

    /// <summary>
    /// <c>GET /api/session/&lt;id&gt;</c>: the session, or null when the server answers 404.
    /// </summary>
    public async Task<SessionInfo?> GetSessionAsync(string id, CancellationToken cancellationToken)
    {
        (bool found, JsonNode? data, string what) = await SessionDataAsync(id, cancellationToken).ConfigureAwait(false);
        return found ? ReadSession(data, what) : null;
    }

    /// <summary>
    /// <c>GET /api/session/&lt;id&gt;</c>: whether the session was found (not a 404), the answer's data, and the call
    /// as messages name it.
    /// </summary>
    private async Task<(bool Found, JsonNode? Data, string What)> SessionDataAsync(string id, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(id);
        string what = $"GET /api/session/{ContextLine.Escape(id)}";
        JsonNode? answer = await SendAsync(HttpMethod.Get, "/api/session/" + Uri.EscapeDataString(id), body: null, what, notFoundIsNull: true, project: ProjectOf(id), cancellationToken: cancellationToken).ConfigureAwait(false);
        return answer is null ? (false, null, what) : (true, Data(answer, what), what);
    }

    /// <inheritdoc/>
    public async Task<JsonNode?> GetAsync(string pathAndQuery, string what, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pathAndQuery);
        ArgumentNullException.ThrowIfNull(what);
        return await SendAsync(HttpMethod.Get, pathAndQuery, body: null, what, notFoundIsNull: true, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The session id a raw by-id path names (<c>/api/session/&lt;id&gt;</c>, its escaped form undone, taken before
    /// its subpaths), when it is a session id ("ses..."), else null: the <c>/api/session/active</c> route and every
    /// other raw path name no session and go without the project context.
    /// </summary>
    private static string? SessionOfRawPath(string pathAndQuery)
    {
        const string Prefix = "/api/session/";
        string path = pathAndQuery;
        int query = path.IndexOf('?', StringComparison.Ordinal);
        if (query >= 0)
        {
            path = path[..query];
        }

        if (!path.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return null;
        }

        string rest = Uri.UnescapeDataString(path[Prefix.Length..]);
        int slash = rest.IndexOf('/', StringComparison.Ordinal);
        string id = slash >= 0 ? rest[..slash] : rest;
        return id.StartsWith("ses", StringComparison.Ordinal) ? id : null;
    }

    /// <inheritdoc/>
    public async Task<SessionPage> ListSessionsAsync(string? cursor, CancellationToken cancellationToken)
    {
        SessionPage page = await RootPageAsync(cursor, archived: false, cancellationToken).ConfigureAwait(false);
        return page;
    }

    /// <inheritdoc/>
    public async Task<SessionPage> ListArchivedSessionsAsync(string? cursor, CancellationToken cancellationToken)
    {
        // The archived=true listing of MEASURED.md HX-K5 (it lists a succession's predecessor), paged as above.
        SessionPage page = await RootPageAsync(cursor, archived: true, cancellationToken).ConfigureAwait(false);
        return page;
    }

    private async Task<SessionPage> RootPageAsync(string? cursor, bool archived, CancellationToken cancellationToken)
    {
        // A cursor carries its page's filters and order (openapi.json), so the later pages send only it and the size.
        string limit = PageSize.ToString(CultureInfo.InvariantCulture);
        string query = cursor is null
            ? $"?parentID=null&archived={(archived ? "true" : "false")}&limit={limit}"
            : $"?cursor={Uri.EscapeDataString(cursor)}&limit={limit}";
        string what = archived ? "GET /api/session (archived root sessions)" : "GET /api/session (root sessions not archived)";
        JsonNode? answer = await SendAsync(HttpMethod.Get, "/api/session" + query, body: null, what, notFoundIsNull: false, cancellationToken: cancellationToken).ConfigureAwait(false);
        SessionPage page = SessionPage.Read(answer, what);
        Learn(page);
        return page;
    }

    /// <summary>
    /// The confirmation of a create (L1): the session created under <paramref name="id"/>, found by a get, and the
    /// one asked for: it must exist under that id, not archived, with exactly this metadata and directory (a session
    /// that already had the id — the create returns it unchanged — passes only when it is this very session). With
    /// <paramref name="floor"/> (a worker's permission floor, spec P1), the session's
    /// <c>permissions</c> must equal it exactly: an existing session with this id and another floor is refused. #355:
    /// also called on its own after <see cref="CreateSessionAsync(string, SessionMeta, string, CancellationToken)"/>, so
    /// the caller knows the create answer's id when the confirmation fails. A session that is not this create's (another
    /// id, an existing one answered unchanged, or one whose metadata the launcher cannot read) throws a
    /// <see cref="LaunchException"/> with <see cref="LaunchException.NotAskedFor"/> set.
    /// </summary>
    internal async Task<SessionInfo> ConfirmAsync(SessionInfo created, string id, SessionMeta meta, string directory, CancellationToken cancellationToken,
                                                  JsonArray? floor = null)
    {
        ArgumentNullException.ThrowIfNull(created);
        ArgumentNullException.ThrowIfNull(id);
        ArgumentNullException.ThrowIfNull(meta);
        ArgumentNullException.ThrowIfNull(directory);
        if (!string.Equals(created.Id, id, StringComparison.Ordinal))
        {
            throw new LaunchException($"the opencode 2 server created session {ContextLine.Escape(created.Id)} instead of {id}") { NotAskedFor = true };
        }

        (bool found, JsonNode? data, string what) = await SessionDataAsync(id, cancellationToken).ConfigureAwait(false);
        SessionInfo confirmed = found
            ? ReadSession(data, what)
            : throw new LaunchException($"the opencode 2 session {id} was created but GET /api/session/{id} does not find it");
        string? problem = Mismatch(confirmed, id, meta, directory)
            ?? (floor is not null && !SameRules(data?["permissions"], floor) ? "its permissions are not the floor sent (spec P1)" : null);
        return problem is not null
            ? throw new LaunchException($"the opencode 2 session {id} is not the one the launcher asked for ({problem}); an existing session with this id is answered unchanged") { NotAskedFor = true }
            : confirmed;
    }

    /// <summary>
    /// Whether <paramref name="got"/> is the ruleset <paramref name="sent"/>: as many rules, in the same order, each
    /// with the same action, resource and effect strings.
    /// </summary>
    internal static bool SameRules(JsonNode? got, JsonArray sent)
    {
        ArgumentNullException.ThrowIfNull(sent);
        if (got is not JsonArray rules || rules.Count != sent.Count)
        {
            return false;
        }

        for (int i = 0; i < sent.Count; i++)
        {
            if (rules[i] is not JsonObject g || sent[i] is not JsonObject s)
            {
                return false;
            }

            foreach (string key in (string[])["action", "resource", "effect"])
            {
                if (Json.Str(g, key) is not { } value || !string.Equals(value, Json.Str(s, key), StringComparison.Ordinal))
                {
                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>
    /// <c>GET /api/plugin</c>: the server's plugin list (the answer's <c>data</c> array; HX-M7-plugin-load).
    /// </summary>
    public async Task<JsonArray> PluginsAsync(CancellationToken cancellationToken)
    {
        const string what = "GET /api/plugin";
        JsonNode? answer = await SendAsync(HttpMethod.Get, "/api/plugin", body: null, what, notFoundIsNull: false, cancellationToken: cancellationToken).ConfigureAwait(false);
        return Data(answer, what) as JsonArray ?? throw SessionInfo.Bad(what, "data is not an array");
    }

    /// <summary>
    /// <c>GET /api/plugin?location[directory]=&lt;directory&gt;</c> (the openapi's deepObject query): the answer's
    /// <c>location.directory</c> (null when absent) and its <c>data</c> array.
    /// </summary>
    public async Task<(string? Location, JsonArray Plugins)> PluginsAtAsync(string directory, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(directory);
        const string what = "GET /api/plugin (location)";
        string path = "/api/plugin?" + Uri.EscapeDataString("location[directory]") + "=" + Uri.EscapeDataString(directory);
        JsonNode? answer = await SendAsync(HttpMethod.Get, path, body: null, what, notFoundIsNull: false, cancellationToken: cancellationToken).ConfigureAwait(false);
        JsonArray plugins = Data(answer, what) as JsonArray ?? throw SessionInfo.Bad(what, "data is not an array");
        string? location = answer is JsonObject o && o["location"] is JsonObject l ? Json.Str(l, "directory") : null;
        return (location, plugins);
    }

    /// <inheritdoc/>
    public async Task<SessionState?> SessionStateAsync(string id, CancellationToken cancellationToken)
    {
        // The same GET as GetSessionAsync, read for the follower's fields (outcome, time.busy, time.idle); the
        // answer is the Session.Info shape, so its projectID is learned like the other reads' (SessionState.Read
        // checks the shape strictly; this reads the two keys off it again, leniently).
        (bool Found, JsonNode? Data, string What) answer = await SessionDataAsync(id, cancellationToken).ConfigureAwait(false);
        if (!answer.Found)
        {
            return null;
        }

        SessionState state = SessionState.Read(answer.Data, answer.What);
        Learn(answer.Data);
        return state;
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<JsonObject>> MessagesAsync(string id, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(id);
        string what = $"GET /api/session/{ContextLine.Escape(id)}/message";
        string limit = MessagePage.ToString(CultureInfo.InvariantCulture);
        string path = "/api/session/" + Uri.EscapeDataString(id) + "/message";
        List<JsonObject> messages = [];
        string query = $"?order=asc&limit={limit}";
        for (int page = 0; page < MaxMessagePages; page++)
        {
            JsonNode? answer = await SendAsync(HttpMethod.Get, path + query, body: null, what, notFoundIsNull: false, project: ProjectOf(id), cancellationToken: cancellationToken).ConfigureAwait(false);
            if (Data(answer, what) is not JsonArray items)
            {
                throw SessionInfo.Bad(what, "data is not an array");
            }

            foreach (JsonNode? item in items)
            {
                messages.Add(item as JsonObject ?? throw SessionInfo.Bad(what, "a message is not a JSON object"));
            }

            if (answer?["cursor"]?["next"] is not JsonValue next || !next.TryGetValue(out string? cursor) || cursor.Length is 0 || items.Count is 0)
            {
                return messages;
            }

            query = $"?cursor={Uri.EscapeDataString(cursor)}&limit={limit}";
        }

        throw new LaunchException($"the opencode 2 server's answer to {what} has more than {MaxMessagePages.ToString(CultureInfo.InvariantCulture)} pages");
    }

    /// <summary>
    /// The server's pid from <c>GET /api/info</c>; an answer without a positive pid is an error.
    /// </summary>
    public async Task<long> ServerPidAsync(CancellationToken cancellationToken)
    {
        JsonNode? answer = await SendAsync(HttpMethod.Get, "/api/info", body: null, InfoWhat, notFoundIsNull: false, cancellationToken: cancellationToken).ConfigureAwait(false);
        return PidOf(answer);
    }

    private const string InfoWhat = "GET /api/info";

    private static long PidOf(JsonNode? answer)
    {
        return answer?["pid"] is JsonValue v && v.TryGetValue(out long pid) && pid > 0
            ? pid
            : throw SessionInfo.Bad(InfoWhat, "no pid");
    }

    /// <summary>
    /// The server's pid (S6) on a verified connection: <c>GET /api/info</c> over a connection opened for it alone, and
    /// the pid taken from that connection's listener check (the process holding its server side), not from what the
    /// server says. A pid the server gives that is not one of those holders (another pid namespace, say) is refused
    /// (exit 8), and so is an answer whose connection was not checked for it.
    /// </summary>
    private async Task<long> HolderPidAsync(HttpClient fresh, CancellationToken cancellationToken)
    {
        (JsonNode? answer, IReadOnlyList<int>? holders) = await SendOnAsync(fresh, HttpMethod.Get, "/api/info", body: null, InfoWhat, notFoundIsNull: false, project: null, cancellationToken: cancellationToken).ConfigureAwait(false);
        long said = PidOf(answer);

        // Both refusals are definitive (the message names the reason, #332): the connection's own check passed.
        if (holders is not { Count: > 0 })
        {
            throw LaunchRefusedException.Unverified(_server.Url, $"{InfoWhat}: the connection it came on was not checked for it, so which process answered is not known");
        }

        return holders.Any(h => h == said)
            ? said
            : throw LaunchRefusedException.Unverified(_server.Url,
                $"{InfoWhat}: the server gives pid {said.ToString(CultureInfo.InvariantCulture)}, but the server side of the verified connection is held by "
                + string.Join(", ", holders.Select(p => p.ToString(CultureInfo.InvariantCulture))));
    }

    /// <summary>
    /// The identity read (S6) on a handler and client of its own (verified: <see cref="ServerProbe.DirectHandler"/>; one
    /// connection at most), disposed after the call: the only connection that handler ever opens is the one that
    /// answered, so the holders recorded are always those of that connection (minor F), never of a connection opened
    /// for another request and pooled.
    /// </summary>
    private async Task<long> FreshHolderPidAsync(ListenerIdentity listener, CancellationToken cancellationToken)
    {
        using SocketsHttpHandler handler = ServerProbe.DirectHandler(_server.Url, listener, _server.Proc, _timeout);
        handler.MaxConnectionsPerServer = 1;
        handler.PooledConnectionLifetime = TimeSpan.Zero;
        using HttpClient fresh = new(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
        return await HolderPidAsync(fresh, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<ServerIdentity> ServerIdentityAsync(CancellationToken cancellationToken)
    {
        V2Connection server = _server;
        long pid = server.IsVerified
            ? await FreshHolderPidAsync(server.Listener, cancellationToken).ConfigureAwait(false)
            : await ServerPidAsync(cancellationToken).ConfigureAwait(false);
        ProcProbe probe = pid <= int.MaxValue ? ProcFs.Host.Stat((int)pid) : ProcProbe.Failed("pid out of range");
        return new ServerIdentity(pid, probe.Kind is ProbeKind.Present && !probe.Stat.Exited ? probe.Stat.StartTicks : null);
    }

    /// <inheritdoc/>
    public async Task<bool> IsActiveAsync(string id, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(id);
        const string what = "GET /api/session/active";
        JsonNode? answer = await SendAsync(HttpMethod.Get, "/api/session/active", body: null, what, notFoundIsNull: false, cancellationToken: cancellationToken).ConfigureAwait(false);
        return Data(answer, what) is JsonObject active
            ? active.ContainsKey(id)
            : throw SessionInfo.Bad(what, "data is not an object");
    }

    /// <inheritdoc/>
    public async Task<bool> InterruptAsync(string id, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(id);
        string what = $"POST /api/session/{ContextLine.Escape(id)}/interrupt";
        JsonNode? answer = await SendAsync(HttpMethod.Post, "/api/session/" + Uri.EscapeDataString(id) + "/interrupt", [], what, notFoundIsNull: false, project: ProjectOf(id), cancellationToken: cancellationToken).ConfigureAwait(false);
        return answer?["interrupted"] is JsonValue v && v.TryGetValue(out bool interrupted)
            ? interrupted
            : throw SessionInfo.Bad(what, "no interrupted flag");
    }

    /// <summary>
    /// <c>PUT /api/experimental/session/&lt;id&gt;/instructions/entries/&lt;key&gt;</c> with <c>{value}</c> (plan
    /// A1/G1: the instructions the v1 path puts into its config; 2.4.2 has no instructions field on create).
    /// </summary>
    public async Task PutInstructionAsync(string id, string key, string value, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(id);
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(value);
        _ = await SessionCallAsync(HttpMethod.Put, "/api/experimental/session/", id, ("/instructions/entries/" + Uri.EscapeDataString(key), "/instructions/entries/" + ContextLine.Escape(key)),
            new JsonObject { ["value"] = value }, expectNoContent: false, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task PatchSessionAsync(string id, JsonObject body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        _ = await SessionCallAsync(HttpMethod.Patch, "/api/session/", id, (string.Empty, string.Empty), body, expectNoContent: false, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task SteerAsync(string id, string inputId, string text, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(inputId);
        ArgumentNullException.ThrowIfNull(text);
        _ = await SessionCallAsync(HttpMethod.Post, "/api/session/", id, ("/synthetic", "/synthetic"),
            new JsonObject { ["id"] = inputId, ["text"] = text, ["delivery"] = "steer" }, expectNoContent: false, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// <c>POST /api/session/&lt;id&gt;/model</c> with <c>{model: {id, providerID}}</c> (#490, 2.4.2's
    /// <c>session.switchModel</c>): the model the session uses from its next model call on. 2.4.2 answers 204 — the
    /// one POST whose 204 is expected (the caller's <c>expectNoContent</c> rule); any other status (a 404, a 400) is
    /// the usual refusal with the endpoint named. The <c>variant</c> key is not sent.
    /// </summary>
    public async Task SwitchModelAsync(string id, string provider, string model, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(id);
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(model);
        _ = await SessionCallAsync(HttpMethod.Post, "/api/session/", id, ("/model", "/model"),
            new JsonObject { ["model"] = new JsonObject { ["id"] = model, ["providerID"] = provider } }, expectNoContent: true, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// <c>POST /api/session/&lt;id&gt;/revert/stage</c> with <c>{messageID}</c> (spec R9, L5 — the #491 revert seam):
    /// stages (or moves) the session's reversible boundary at the message <paramref name="messageId"/> names, so the
    /// boundary drops from that message INCLUSIVE on a commit. 2.4.2 answers 200 with <c>{data: Session.Revert}</c>
    /// — the staged boundary, read (<see cref="SessionRevert"/>). The busy 409 (<c>SessionBusyError</c>, a turn in
    /// flight) and every other HTTP error are TYPED outcomes (<see cref="RevertResult"/>) the verb's arm branches on
    /// and rides out — not exceptions; a refusal of the connection (exit 8) propagates as always. A refused stage
    /// leaves nothing to clean (no staged boundary was created, the row's <c>revert</c> stays null — measured).
    /// </summary>
    public async Task<RevertResult> StageRevertAsync(string id, string messageId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(id);
        ArgumentNullException.ThrowIfNull(messageId);
        const string ShownSuffix = "/revert/stage";
        string what = $"POST /api/session/{ContextLine.Escape(id)}{ShownSuffix}";
        try
        {
            JsonNode? answer = await SessionCallAsync(HttpMethod.Post, "/api/session/", id, (ShownSuffix, ShownSuffix),
                new JsonObject { ["messageID"] = messageId }, expectNoContent: false, cancellationToken).ConfigureAwait(false);
            return RevertResult.Done(staged: SessionRevert.Read(Data(answer, what), what));
        }
        catch (LaunchException ex) when (ex is not LaunchRefusedException && ex.HttpStatus is not null)
        {
            return RevertSeam.Of((HttpStatusCode)ex.HttpStatus, what, ex.Tag);
        }
    }

    /// <summary>
    /// <c>POST /api/session/&lt;id&gt;/revert/commit</c>: commits the staged boundary — the history drops from the
    /// boundary's target INCLUSIVE (a commit on the listing's oldest row empties the history under the SAME session
    /// id, measured), and the commit itself clears the row's <c>revert</c> to null (no separate clear after a
    /// success — measured). Answers 204 through the <c>expectNoContent</c> rule (L5; the one POST-family 204 besides
    /// the model switch). The busy 409 and other errors are typed outcomes, as the stage's are.
    /// </summary>
    public async Task<RevertResult> CommitRevertAsync(string id, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(id);
        const string ShownSuffix = "/revert/commit";
        string what = $"POST /api/session/{ContextLine.Escape(id)}{ShownSuffix}";
        try
        {
            _ = await SessionCallAsync(HttpMethod.Post, "/api/session/", id, (ShownSuffix, ShownSuffix),
                body: null, expectNoContent: true, cancellationToken).ConfigureAwait(false);
            return RevertResult.Done();
        }
        catch (LaunchException ex) when (ex is not LaunchRefusedException && ex.HttpStatus is not null)
        {
            return RevertSeam.Of((HttpStatusCode)ex.HttpStatus, what, ex.Tag);
        }
    }

    /// <summary>
    /// <c>DELETE /api/session/&lt;id&gt;/revert</c>: the clear of a staged boundary (L5: 204) — the refused-commit
    /// rung's cleanup before the fallback handover, so a boundary never stands over a spawn (a staged boundary
    /// withholds children's finish replies). The clear appends the synthetic turn-end <c>idle</c> row to the listing
    /// (measured). The 204 passes through <c>expectNoContent</c> like the commit's; the outcome is typed the same
    /// way so a caller can ride a clear out and retry it (a clear that fails is retried before any fallback step).
    /// </summary>
    public async Task<RevertResult> ClearRevertAsync(string id, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(id);
        const string ShownSuffix = "/revert";
        string what = $"DELETE /api/session/{ContextLine.Escape(id)}{ShownSuffix}";
        try
        {
            _ = await SessionCallAsync(HttpMethod.Delete, "/api/session/", id, (ShownSuffix, ShownSuffix),
                body: null, expectNoContent: true, cancellationToken).ConfigureAwait(false);
            return RevertResult.Done();
        }
        catch (LaunchException ex) when (ex is not LaunchRefusedException && ex.HttpStatus is not null)
        {
            return RevertSeam.Of((HttpStatusCode)ex.HttpStatus, what, ex.Tag);
        }
    }

    /// <summary>
    /// One call on session <paramref name="id"/> under <paramref name="prefix"/>, then <paramref name="suffix"/> (its
    /// path form, escaped for the URL, and its form in messages), with <paramref name="body"/> (null sends no body —
    /// the revert commit and clear, measured 204 with an empty body on the #491 probe); returns its answer.
    /// <paramref name="expectNoContent"/> lets a 204 pass (as null) for the session-scoped calls whose 2.4.2 answer is
    /// a 204 (the model switch of <see cref="SwitchModelAsync"/>, the revert commit and clear of R9); the PUT and the
    /// PATCH get their 204 allowance from SendOnAsync's own method rule without passing it.
    /// </summary>
    private async Task<JsonNode?> SessionCallAsync(HttpMethod method, string prefix, string id, (string Path, string Shown) suffix, JsonObject? body, bool expectNoContent, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(id);
        string what = $"{method.Method} {prefix}{ContextLine.Escape(id)}{suffix.Shown}";
        JsonNode? answer = await SendAsync(method, prefix + Uri.EscapeDataString(id) + suffix.Path, body, what, notFoundIsNull: false, project: ProjectOf(id), expectNoContent, cancellationToken).ConfigureAwait(false);
        return answer;
    }

    /// <inheritdoc/>
    public IAsyncEnumerable<JsonObject> EventsAsync(CancellationToken cancellationToken)
    {
        // The SSE framing and reading, and the strict parse of each event: V2EventStream, on this verified connection.
        return V2EventStream.ReadAsync(_client, _server, _timeout, MaxBody, cancellationToken);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<string>> ChildSessionsAsync(string id, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(id);
        string what = $"GET /api/session?parentID={ContextLine.Escape(id)}";
        string limit = PageSize.ToString(CultureInfo.InvariantCulture);
        string query = $"?parentID={Uri.EscapeDataString(id)}&limit={limit}";
        List<string> children = [];
        for (int page = 0; page < MaxMessagePages; page++)
        {
            JsonNode? answer = await SendAsync(HttpMethod.Get, "/api/session" + query, body: null, what, notFoundIsNull: false, cancellationToken: cancellationToken).ConfigureAwait(false);
            SessionPage sessions = SessionPage.Read(answer, what);
            Learn(sessions);
            children.AddRange(sessions.Sessions.Select(s => s.Id));
            if (sessions.Next is not { } next || sessions.Sessions.Count is 0)
            {
                return children;
            }

            query = $"?cursor={Uri.EscapeDataString(next)}&limit={limit}";
        }

        throw new LaunchException($"the opencode 2 server's answer to {what} has more than {MaxMessagePages.ToString(CultureInfo.InvariantCulture)} pages");
    }

    /// <summary>
    /// The messages asked for per page of the L3 re-read, and the most pages read.
    /// </summary>
    public const int MessagePage = 200;

    public const int MaxMessagePages = 100;

    /// <summary>
    /// Why <paramref name="confirmed"/> is not the session asked for, or null when it is. Metadata the launcher cannot
    /// read is a mismatch too (#364: the refusal it feeds carries <see cref="LaunchException.NotAskedFor"/> — a session
    /// the launcher cannot parse is not proven to be this create's own).
    /// </summary>
    private static string? Mismatch(SessionInfo confirmed, string id, SessionMeta meta, string directory)
    {
        if (!string.Equals(confirmed.Id, id, StringComparison.Ordinal))
        {
            return $"the get answered session {ContextLine.Escape(confirmed.Id)}";
        }

        if (confirmed.Archived)
        {
            return "it is archived";
        }

        if (confirmed.Metadata is null)
        {
            return "its metadata is not the one sent";
        }

        SessionMeta read;
        try
        {
            read = SessionMeta.Read(confirmed.Metadata, id);
        }
        catch (LaunchException ex)
        {
            return $"its metadata is not the one sent ({ex.Message})";
        }

        if (read != meta)
        {
            return "its metadata is not the one sent";
        }

        return SameDirectory(confirmed.Directory, directory)
            ? null
            : $"its directory is {ContextLine.Escape(confirmed.Directory)}, not {ContextLine.Escape(directory)}";
    }

    private static bool SameDirectory(string a, string b)
    {
        return string.Equals(a, b, StringComparison.Ordinal)
               || string.Equals(Path.TrimEndingDirectorySeparator(ResolvedPath.Of(a)), Path.TrimEndingDirectorySeparator(ResolvedPath.Of(b)), StringComparison.Ordinal);
    }

    private static JsonNode? Data(JsonNode? answer, string what) =>
        answer is JsonObject o && o.TryGetPropertyValue("data", out JsonNode? data) ? data : throw SessionInfo.Bad(what, "the answer has no data");

    /// <summary>
    /// One call: the parsed JSON answer of a 200, null for a 404 when <paramref name="notFoundIsNull"/>, and null for a
    /// 204 only on a PUT or a PATCH (the calls whose 2.4.2 answer is 204: the instruction entry, the session PATCH of
    /// HX-M7-session-config) or when the caller expects the 204 (<paramref name="expectNoContent"/>, #490's model
    /// switch, <c>session.switchModel</c>; to any other call a 204 is an error, so a get never reads it as "not
    /// found"); any other
    /// status is a <see cref="LaunchException"/> with its <see cref="LaunchException.HttpStatus"/>.
    /// </summary>
    private async Task<JsonNode?> SendAsync(HttpMethod method, string pathAndQuery, JsonObject? body, string what, bool notFoundIsNull, string? project = null, bool expectNoContent = false, CancellationToken cancellationToken = default) =>
        (await SendOnAsync(_client, method, pathAndQuery, body, what, notFoundIsNull, project, expectNoContent, cancellationToken).ConfigureAwait(false)).Answer;

    /// <summary>
    /// <see cref="SendAsync"/> on <paramref name="client"/>, with the holders the listener check saw when it opened a
    /// connection for this request (null when none was opened for it).
    /// </summary>
    private async Task<(JsonNode? Answer, IReadOnlyList<int>? Holders)> SendOnAsync(HttpClient client, HttpMethod method, string pathAndQuery, JsonObject? body, string what,
                                                                                   bool notFoundIsNull, string? project, bool expectNoContent = false, CancellationToken cancellationToken = default)
    {
        string down = ServerProbe.DownMessage(_server.Url, _server.Unit);
        using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(_timeout);
        // The project the caller gave wins (the session-scoped calls pass it); a raw by-id read (/api/session/<id>,
        // M2's watch re-check after the caller's Seed) takes the map's entry for the path's session; every other
        // call goes without the header.
        using HttpRequestMessage request = V2Call.Request(method, _server.Url, pathAndQuery, _server.Password, body, project ?? ProjectOf(SessionOfRawPath(pathAndQuery) ?? string.Empty));
        V2Call.Answer answer = await V2Call.SendAsync(client, request, down, what + ": ", _timeout, MaxBody, cts.Token, cancellationToken).ConfigureAwait(false);
        IReadOnlyList<int>? holders = request.Options.TryGetValue(ListenerCheck.LastFinding.Key, out ListenerCheck.LastFinding? last) ? last.Holders : null;
        bool noContent = expectNoContent || method == HttpMethod.Put || method == HttpMethod.Patch;
        if ((notFoundIsNull && answer.Status is HttpStatusCode.NotFound) || (noContent && answer.Status is HttpStatusCode.NoContent))
        {
            return (null, holders);
        }

        if (answer.Status is not HttpStatusCode.OK)
        {
            string tagged = answer.Tag is { } t ? $" ({ContextLine.Escape(t.Length > 64 ? t[..64] + "..." : t)})" : string.Empty;
            throw new LaunchException($"the opencode 2 server answered {what} with HTTP {V2Call.Code(answer.Status)}{tagged}") { HttpStatus = (int)answer.Status, Tag = answer.Tag };
        }

        return (Parse(answer.Body ?? throw new LaunchException($"the opencode 2 server's answer to {what} is larger than {MaxBody.ToString(CultureInfo.InvariantCulture)} bytes"), what), holders);
    }

    private static JsonNode? Parse(byte[] bytes, string what)
    {
        try
        {
            return StrictJson.Parse(bytes);
        }
        catch (JsonException)
        {
            throw SessionInfo.Bad(what, "the answer is not JSON (or has a duplicate key)");
        }
    }
}
