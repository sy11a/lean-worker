// The launcher's client of the opencode 2 server (spec I4, I7, L1): HTTP Basic (user opencode, the password file's
// password), a time limit per call, and typed reads of the shapes it uses (SessionInfo, SessionPage: a missing required
// key is an error, an unknown key is ignored). Every call goes through the connection the checks verified
// (V2Connection): ServerProbe.DirectHandler verifies the server side of each connection it opens before a byte (and so
// the password) is sent, or a unit test's fake handler replaces the socket. No proxy, redirect or cookie.
//
// Sessions are placed by the create body's location: {directory} only; 2.4.2 ignores the x-opencode-directory header
// and a location[directory] query (MEASURED.md, G2), so neither is sent.
//
// Failures: no answer in time, a connection that fails or cannot be verified, or a refused password (401, 403) is exit 8
// (LaunchRefusedException, as S4); any other HTTP error or an answer of another shape is exit 2 (LaunchException).

using System.Globalization;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LeanWorker;

internal sealed class Opencode2Api : ISessionPages, ISessionApi, IDisposable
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
    /// <c>POST /api/session</c> with <c>{id, metadata, location: {directory}}</c> and nothing else (I4); returns the
    /// session the answer holds. An existing id is answered with that session unchanged, so the caller confirms it
    /// (<see cref="CreateConfirmedAsync"/>).
    /// </summary>
    public Task<SessionInfo> CreateSessionAsync(string id, SessionMeta meta, string directory, CancellationToken cancellationToken) =>
        CreateSessionAsync(id, meta, directory, worker: null, cancellationToken);

    /// <summary>
    /// <see cref="CreateSessionAsync(string, SessionMeta, string, CancellationToken)"/> with a worker's
    /// <c>agent</c>, <c>model</c> and, once P3-05 sets it, <c>permissions</c> in the body (plan A1/A8: ids only).
    /// </summary>
    public async Task<SessionInfo> CreateSessionAsync(string id, SessionMeta meta, string directory, WorkerSessionBody? worker, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(id);
        ArgumentNullException.ThrowIfNull(meta);
        ArgumentNullException.ThrowIfNull(directory);
        JsonObject body = new()
        {
            ["id"] = id,
            ["metadata"] = meta.ToJson(),
            ["location"] = new JsonObject { ["directory"] = directory },
        };
        worker?.AddTo(body);
        const string what = "POST /api/session";
        JsonNode? answer = await SendAsync(HttpMethod.Post, "/api/session", body, what, notFoundIsNull: false, cancellationToken).ConfigureAwait(false);
        return SessionInfo.Read(Data(answer, what), what);
    }

    /// <summary>
    /// <c>GET /api/session/&lt;id&gt;</c>: the session, or null when the server answers 404.
    /// </summary>
    public async Task<SessionInfo?> GetSessionAsync(string id, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(id);
        string what = $"GET /api/session/{ContextLine.Escape(id)}";
        JsonNode? answer = await SendAsync(HttpMethod.Get, "/api/session/" + Uri.EscapeDataString(id), body: null, what, notFoundIsNull: true, cancellationToken).ConfigureAwait(false);
        return answer is null ? null : SessionInfo.Read(Data(answer, what), what);
    }

    /// <inheritdoc/>
    public async Task<SessionPage> ListSessionsAsync(string? cursor, CancellationToken cancellationToken)
    {
        // A cursor carries its page's filters and order (openapi.json), so the later pages send only it and the size.
        string limit = PageSize.ToString(CultureInfo.InvariantCulture);
        string query = cursor is null
            ? $"?parentID=null&archived=false&limit={limit}"
            : $"?cursor={Uri.EscapeDataString(cursor)}&limit={limit}";
        const string what = "GET /api/session (root sessions not archived)";
        JsonNode? answer = await SendAsync(HttpMethod.Get, "/api/session" + query, body: null, what, notFoundIsNull: false, cancellationToken).ConfigureAwait(false);
        return SessionPage.Read(answer, what);
    }

    /// <summary>
    /// Creates the session of <paramref name="meta"/> (its id: <see cref="SessionMeta.SessionId()"/>) in
    /// <paramref name="directory"/>, then confirms it with a get (L1): the session must exist under that id, not
    /// archived, with exactly this metadata and directory. A session that already had the id (the create returns it
    /// unchanged) passes only when it is this very session. Returns the confirmed session.
    /// </summary>
    public Task<SessionInfo> CreateConfirmedAsync(SessionMeta meta, string directory, CancellationToken cancellationToken) =>
        CreateConfirmedAsync(meta, directory, worker: null, cancellationToken);

    /// <summary>
    /// <see cref="CreateConfirmedAsync(SessionMeta, string, CancellationToken)"/> with a worker's agent, model and
    /// permissions in the create body (<see cref="WorkerSessionBody"/>).
    /// </summary>
    public async Task<SessionInfo> CreateConfirmedAsync(SessionMeta meta, string directory, WorkerSessionBody? worker, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(meta);
        ArgumentNullException.ThrowIfNull(directory);
        string id = meta.SessionId();
        SessionInfo created = await CreateSessionAsync(id, meta, directory, worker, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(created.Id, id, StringComparison.Ordinal))
        {
            throw new LaunchException($"the opencode 2 server created session {ContextLine.Escape(created.Id)} instead of {id}");
        }

        SessionInfo confirmed = await GetSessionAsync(id, cancellationToken).ConfigureAwait(false)
            ?? throw new LaunchException($"the opencode 2 session {id} was created but GET /api/session/{id} does not find it");
        return Mismatch(confirmed, id, meta, directory) is { } problem
            ? throw new LaunchException($"the opencode 2 session {id} is not the one the launcher asked for ({problem}); an existing session with this id is answered unchanged")
            : confirmed;
    }

    /// <inheritdoc/>
    public async Task<SessionState?> SessionStateAsync(string id, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(id);
        string what = $"GET /api/session/{ContextLine.Escape(id)}";
        JsonNode? answer = await SendAsync(HttpMethod.Get, "/api/session/" + Uri.EscapeDataString(id), body: null, what, notFoundIsNull: true, cancellationToken).ConfigureAwait(false);
        return answer is null ? null : SessionState.Read(Data(answer, what), what);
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
            JsonNode? answer = await SendAsync(HttpMethod.Get, path + query, body: null, what, notFoundIsNull: false, cancellationToken).ConfigureAwait(false);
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

    /// <inheritdoc/>
    public async Task<long> ServerPidAsync(CancellationToken cancellationToken)
    {
        const string what = "GET /api/info";
        JsonNode? answer = await SendAsync(HttpMethod.Get, "/api/info", body: null, what, notFoundIsNull: false, cancellationToken).ConfigureAwait(false);
        return answer?["pid"] is JsonValue v && v.TryGetValue(out long pid) && pid > 0
            ? pid
            : throw SessionInfo.Bad(what, "no pid");
    }

    /// <inheritdoc/>
    public async Task<bool> IsActiveAsync(string id, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(id);
        const string what = "GET /api/session/active";
        JsonNode? answer = await SendAsync(HttpMethod.Get, "/api/session/active", body: null, what, notFoundIsNull: false, cancellationToken).ConfigureAwait(false);
        return Data(answer, what) is JsonObject active
            ? active.ContainsKey(id)
            : throw SessionInfo.Bad(what, "data is not an object");
    }

    /// <inheritdoc/>
    public async Task<bool> InterruptAsync(string id, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(id);
        string what = $"POST /api/session/{ContextLine.Escape(id)}/interrupt";
        JsonNode? answer = await SendAsync(HttpMethod.Post, "/api/session/" + Uri.EscapeDataString(id) + "/interrupt", new JsonObject(), what, notFoundIsNull: false, cancellationToken).ConfigureAwait(false);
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
        string what = $"PUT /api/experimental/session/{ContextLine.Escape(id)}/instructions/entries/{ContextLine.Escape(key)}";
        _ = await SendAsync(HttpMethod.Put, "/api/experimental/session/" + Uri.EscapeDataString(id) + "/instructions/entries/" + Uri.EscapeDataString(key),
            new JsonObject { ["value"] = value }, what, notFoundIsNull: false, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async IAsyncEnumerable<JsonObject> EventsAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        // Only the answer's headers are under the call's time limit; the stream itself lasts as long as the run.
        string down = ServerProbe.DownMessage(_server.Url, _server.Unit);
        const string what = "GET /api/event";
        using HttpRequestMessage request = V2Call.Request(HttpMethod.Get, _server.Url, "/api/event", _server.Password, body: null);
        request.Headers.Accept.Clear();
        request.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("text/event-stream"));
        HttpResponseMessage response;
        using (CancellationTokenSource headers = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            headers.CancelAfter(_timeout);
            try
            {
                response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headers.Token).ConfigureAwait(false);
            }
            catch (HttpRequestException ex) when (ex.InnerException is LaunchRefusedException refused)
            {
                throw new LaunchRefusedException(refused.ExitCode, refused.Message, refused.Detail);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new LaunchRefusedException(LaunchRefused.ServerDown, down, $"{what}: no answer within {_timeout.TotalSeconds.ToString(CultureInfo.InvariantCulture)} s");
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException)
            {
                throw new LaunchRefusedException(LaunchRefused.ServerDown, down, what + ": " + ContextLine.Escape(ex.Message));
            }
        }

        using (response)
        {
            if (response.StatusCode is not HttpStatusCode.OK)
            {
                throw new LaunchException($"the opencode 2 server answered {what} with HTTP {V2Call.Code(response.StatusCode)}");
            }

            Stream body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using ConfiguredAsyncDisposable bodyDisposal = body.ConfigureAwait(false);
            using StreamReader reader = new(body, Json.Utf8);
            StringBuilder data = new();
            while (true)
            {
                string? line = await ReadSseLineAsync(reader, cancellationToken).ConfigureAwait(false);
                if (line is null)
                {
                    yield break;
                }

                if (line.Length is 0)
                {
                    if (data.Length > 0)
                    {
                        JsonObject evt = EventOf(data.ToString());
                        _ = data.Clear();
                        yield return evt;
                    }

                    continue;
                }

                if (line.StartsWith("data:", StringComparison.Ordinal))
                {
                    string part = line[5..];
                    if (data.Length > 0)
                    {
                        _ = data.Append('\n');
                    }

                    _ = data.Append(part.StartsWith(' ') ? part[1..] : part);
                    if (data.Length > MaxBody)
                    {
                        throw new LaunchException($"an event of {what} is larger than {MaxBody.ToString(CultureInfo.InvariantCulture)} bytes");
                    }
                }

                // event:, id:, retry: and comments carry nothing the follower reads: the type is in the data.
            }
        }
    }

    /// <summary>
    /// One SSE line; a line longer than <see cref="MaxBody"/> is an error (the stream is not read into memory without end).
    /// </summary>
    private static async Task<string?> ReadSseLineAsync(StreamReader reader, CancellationToken cancellationToken)
    {
        string? line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
        return line is { Length: > MaxBody }
            ? throw new LaunchException($"a line of GET /api/event is larger than {MaxBody.ToString(CultureInfo.InvariantCulture)} bytes")
            : line;
    }

    /// <summary>
    /// The event in one SSE data field: strict JSON (no duplicate key), an object with a string <c>type</c>.
    /// </summary>
    internal static JsonObject EventOf(string data)
    {
        const string what = "GET /api/event";
        JsonNode? node;
        try
        {
            node = StrictJson.Parse(Json.Utf8.GetBytes(data));
        }
        catch (JsonException)
        {
            throw SessionInfo.Bad(what, "an event is not JSON (or has a duplicate key)");
        }

        return node is JsonObject o && o["type"] is JsonValue t && t.TryGetValue(out string? _)
            ? o
            : throw SessionInfo.Bad(what, "an event is not an object with a type");
    }

    /// <summary>
    /// The messages asked for per page of the L3 re-read, and the most pages read.
    /// </summary>
    public const int MessagePage = 200;

    public const int MaxMessagePages = 100;

    /// <summary>
    /// Why <paramref name="confirmed"/> is not the session asked for, or null when it is.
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

        if (confirmed.Metadata is null || SessionMeta.Read(confirmed.Metadata, id) != meta)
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
    /// One call: the parsed JSON answer of a 200, null for a 404 when <paramref name="notFoundIsNull"/>.
    /// </summary>
    private async Task<JsonNode?> SendAsync(HttpMethod method, string pathAndQuery, JsonObject? body, string what, bool notFoundIsNull, CancellationToken cancellationToken)
    {
        string down = ServerProbe.DownMessage(_server.Url, _server.Unit);
        using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(_timeout);
        using HttpRequestMessage request = V2Call.Request(method, _server.Url, pathAndQuery, _server.Password, body);
        V2Call.Answer answer = await V2Call.SendAsync(_client, request, down, what + ": ", _timeout, MaxBody, cts.Token, cancellationToken).ConfigureAwait(false);
        if ((notFoundIsNull && answer.Status is HttpStatusCode.NotFound) || answer.Status is HttpStatusCode.NoContent)
        {
            return null;
        }

        if (answer.Status is not HttpStatusCode.OK)
        {
            throw new LaunchException($"the opencode 2 server answered {what} with HTTP {V2Call.Code(answer.Status)}");
        }

        return Parse(answer.Body ?? throw new LaunchException($"the opencode 2 server's answer to {what} is larger than {MaxBody.ToString(CultureInfo.InvariantCulture)} bytes"), what);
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
