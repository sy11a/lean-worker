using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace LeanWorker.Tests;

/// <summary>
/// An opencode 2 server in memory, the fake <see cref="HttpMessageHandler"/> of a v2 test (the
/// <c>Options.ServerHandler</c> or <see cref="V2Connection.ForTest"/> seam): <c>GET /api/info</c> answers
/// <see cref="Version"/>; <c>POST /api/session</c> creates a session from the body's id, metadata and location (an
/// existing id is answered with that session unchanged, as 2.4.2 does); <c>GET /api/session/&lt;id&gt;</c> answers it
/// or 404; <c>GET /api/session</c> pages <see cref="Sessions"/> by <c>limit</c> and an opaque <c>cursor</c> that
/// carries the first page's <c>archived=false</c> filter. Every request is recorded; <see cref="Before"/> can answer
/// one first (a failure, a delay).
/// </summary>
internal sealed class FakeV2Server : HttpMessageHandler
{
    public const string Url = "http://127.0.0.1:4296";

    /// <summary>
    /// One request as the server saw it; <paramref name="Project"/> is the <c>x-opencode-project</c> header's value,
    /// null when the request sent none (the create and the session lists carry none).
    /// </summary>
    internal sealed record Seen(string Method, string PathAndQuery, string? Body, bool DirectoryHeader, string? Authorization, string? Project);

    public string Version { get; set; } = "2.4.2";

    /// <summary>
    /// The <c>pid</c> <c>GET /api/info</c> gives (P3-04's server identity); null: none.
    /// </summary>
    public long? Pid { get; set; }

    /// <summary>
    /// The instruction entries put (P3-04: <c>PUT /api/experimental/session/&lt;id&gt;/instructions/entries/&lt;key&gt;</c>
    /// answers 204 and records the path and value); null: that route answers 404, as before P3-04.
    /// </summary>
    public Dictionary<string, string>? Instructions { get; set; }

    /// <summary>
    /// The events of <c>GET /api/event</c>, framed as SSE and read as the client reads them (the stream ends when the
    /// enumeration does); with it, <c>GET /api/session/active</c> answers none active and the interrupt
    /// <c>{interrupted: false}</c>. Null: those routes answer 404.
    /// </summary>
    public Func<CancellationToken, IAsyncEnumerable<JsonObject>>? Events { get; set; }

    /// <summary>
    /// The sessions, in the order the list route gives them.
    /// </summary>
    public List<JsonObject> Sessions { get; } = [];

    public List<Seen> Requests { get; } = [];

    /// <summary>
    /// P3-05 (D16 item 2): the v2 home whose pinned <c>lean-worker-guard</c> folder <c>GET /api/plugin</c> lists as
    /// active (one local plugin; the answer's <c>location.directory</c> echoes the query's <c>location[directory]</c>,
    /// absent without one). Null: the route answers 404 unless <see cref="Plugins"/> is set.
    /// </summary>
    public string? PluginHome { get; set; }

    /// <summary>
    /// The plugin list <c>GET /api/plugin</c> answers instead of <see cref="PluginHome"/>'s guard, read per request
    /// (the query's directory, or null, given); null: the guard of <see cref="PluginHome"/>.
    /// </summary>
    public Func<string?, JsonArray>? Plugins { get; set; }

    /// <summary>
    /// The <c>location.directory</c> <c>GET /api/plugin</c> answers for the query's directory (or null); null: the query's
    /// directory itself (no location without one).
    /// </summary>
    public Func<string?, string?>? PluginLocation { get; set; }

    /// <summary>
    /// The plugin list of the guard pinned under <paramref name="home"/>, active, as 2.4.2 answers it.
    /// </summary>
    public static JsonArray GuardListed(string home, string status = "active")
    {
        return
        [
            new JsonObject
            {
                ["name"] = V2WorkerChecks.GuardName,
                ["source"] = new JsonObject { ["type"] = "local", ["path"] = Path.Combine(home, "plugins", V2WorkerChecks.GuardName) },
                ["state"] = new JsonObject { ["status"] = status },
            },
        ];
    }

    /// <summary>
    /// <c>PATCH /api/session/&lt;id&gt;</c> answers 200 <c>{data: {}}</c> (the body is kept in <see cref="Requests"/>); a
    /// body <c>{archived: true}</c> does what <see cref="PatchArchive"/> says; false: 404 like every other route the fake
    /// does not serve.
    /// </summary>
    public bool AnswersPatch { get; set; }

    /// <summary>
    /// What an answered <c>PATCH {archived: true}</c> does, as the read-back <c>GET /api/session/&lt;id&gt;</c> sees it.
    /// </summary>
    internal enum ArchiveEffect
    {
        /// <summary>
        /// The session is marked archived (<c>time.archived</c> set), as 2.4.2 does.
        /// </summary>
        Archives,

        /// <summary>
        /// The session stays as it was (not archived).
        /// </summary>
        KeepsUnarchived,

        /// <summary>
        /// The GET of the session answers 404 from then on.
        /// </summary>
        ReadBackFindsNothing,

        /// <summary>
        /// The GET of the session answers 500 from then on.
        /// </summary>
        ReadBackFails,
    }

    /// <summary>
    /// What an answered <c>PATCH {archived: true}</c> does (default: archives the session).
    /// </summary>
    public ArchiveEffect PatchArchive { get; set; } = ArchiveEffect.Archives;

    /// <summary>
    /// The time <c>time.archived</c> gets when a PATCH archives a session.
    /// </summary>
    public const long ArchivedAt = 1_700_000_009_000;

    private readonly Dictionary<string, ArchiveEffect> _patched = new(StringComparer.Ordinal);

    /// <summary>
    /// What <c>POST /api/session/&lt;id&gt;/model</c> (#490, 2.4.2's <c>session.switchModel</c>) answers (default 204;
    /// the body is kept in <see cref="Requests"/>).
    /// </summary>
    public HttpStatusCode SwitchStatus { get; set; } = HttpStatusCode.NoContent;

    /// <summary>
    /// The list route ignores the archived filter (it lists archived sessions too).
    /// </summary>
    public bool IgnoreFilters { get; set; }

    /// <summary>
    /// Answers a request before the routes when it returns a response.
    /// </summary>
    public Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage?>>? Before { get; set; }

    /// <summary>
    /// The requests to a session route (create, get, list).
    /// </summary>
    public IReadOnlyList<Seen> SessionCalls => [.. Requests.Where(r => r.PathAndQuery.StartsWith("/api/session", StringComparison.Ordinal))];

    public IReadOnlyList<Seen> Creates => [.. Requests.Where(r => r.Method is "POST" && r.PathAndQuery is "/api/session")];

    public IReadOnlyList<Seen> Lists => [.. Requests.Where(r => r.Method is "GET" && r.PathAndQuery.StartsWith("/api/session?", StringComparison.Ordinal))];

    /// <summary>
    /// A session as 2.4.2 answers it (with keys the launcher does not read).
    /// </summary>
    public static JsonObject Session(string id, string directory, JsonObject? metadata, bool archived = false)
    {
        JsonObject time = new() { ["created"] = 1_700_000_000_000, ["updated"] = 1_700_000_000_500 };
        if (archived)
        {
            time["archived"] = 1_700_000_001_000;
        }

        JsonObject session = new()
        {
            ["id"] = id,
            ["projectID"] = "global",
            ["title"] = "a session",
            ["outcome"] = "succeeded",
            ["cost"] = 0,
            ["location"] = new JsonObject { ["directory"] = directory },
            ["time"] = time,
        };
        if (metadata is not null)
        {
            session["metadata"] = metadata;
        }

        return session;
    }

    /// <summary>
    /// An answer with <paramref name="status"/> and the JSON <paramref name="body"/>.
    /// </summary>
    public static HttpResponseMessage Answer(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    /// <summary>
    /// The session the create body's id names, or null.
    /// </summary>
    public JsonObject? Find(string id) => Sessions.Find(s => s["id"]!.GetValue<string>() == id);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        string? body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        Uri uri = request.RequestUri!;
        lock (Requests)
        {
            Requests.Add(new Seen(request.Method.Method, uri.PathAndQuery, body, request.Headers.Contains("x-opencode-directory"), request.Headers.Authorization?.ToString(),
                request.Headers.TryGetValues("x-opencode-project", out IEnumerable<string>? project) ? project.FirstOrDefault() : null));
        }

        if (Before is not null && await Before(request, cancellationToken) is { } early)
        {
            return early;
        }

        string path = uri.AbsolutePath;
        return (request.Method.Method, path) switch
        {
            ("GET", "/api/info") => Answer(HttpStatusCode.OK, Info().ToJsonString()),
            ("GET", "/api/plugin") when PluginHome is not null || Plugins is not null => PluginList(Query(uri.Query)),
            ("PUT", _) when Instructions is not null && path.StartsWith("/api/experimental/session/", StringComparison.Ordinal) => Put(path, body),
            ("GET", "/api/event") when Events is not null => new HttpResponseMessage(HttpStatusCode.OK) { Content = new EventContent(Events) },
            ("GET", "/api/session/active") when Events is not null => Answer(HttpStatusCode.OK, "{\"data\":{}}"),
            ("POST", _) when Events is not null && path.EndsWith("/interrupt", StringComparison.Ordinal) => Answer(HttpStatusCode.OK, "{\"interrupted\":false}"),
            ("POST", "/api/session") => Create(body),
            ("POST", _) when path.StartsWith("/api/session/", StringComparison.Ordinal) && path.EndsWith("/model", StringComparison.Ordinal) =>
                SwitchStatus is HttpStatusCode.NoContent ? new HttpResponseMessage(SwitchStatus) : Answer(SwitchStatus, "{}"),
            ("GET", "/api/session") => List(Query(uri.Query)),
            ("GET", _) when path.StartsWith("/api/session/", StringComparison.Ordinal) => Get(Uri.UnescapeDataString(path["/api/session/".Length..])),
            ("PATCH", _) when AnswersPatch && path.StartsWith("/api/session/", StringComparison.Ordinal) => Patch(Uri.UnescapeDataString(path["/api/session/".Length..]), body),
            _ => Answer(HttpStatusCode.NotFound, "{}"),
        };
    }

    private JsonObject Info()
    {
        JsonObject info = new() { ["version"] = Version };
        if (Pid is { } pid)
        {
            info["pid"] = pid;
        }

        return info;
    }

    private HttpResponseMessage PluginList(Dictionary<string, string> query)
    {
        string? directory = query.GetValueOrDefault("location[directory]");
        JsonArray data = Plugins is { } plugins ? plugins(directory) : GuardListed(PluginHome!);
        JsonObject answer = new() { ["data"] = data };
        string? location = PluginLocation is { } at ? at(directory) : directory;
        if (location is not null)
        {
            answer["location"] = new JsonObject { ["directory"] = location };
        }

        return Answer(HttpStatusCode.OK, answer.ToJsonString());
    }

    private HttpResponseMessage Put(string path, string? body)
    {
        lock (Requests)
        {
            Instructions![Uri.UnescapeDataString(path)] = JsonNode.Parse(body!)!["value"]!.GetValue<string>();
        }

        return new HttpResponseMessage(HttpStatusCode.NoContent);
    }

    /// <summary>
    /// <c>GET /api/event</c>'s body: each event as an SSE frame, pulled from the events as the client reads.
    /// </summary>
    private sealed class EventContent(Func<CancellationToken, IAsyncEnumerable<JsonObject>> events) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context) => throw new NotSupportedException();

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }

        protected override Task<Stream> CreateContentReadStreamAsync() => Task.FromResult<Stream>(new EventStream(events));

        protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken) => Task.FromResult<Stream>(new EventStream(events));
    }

    private sealed class EventStream(Func<CancellationToken, IAsyncEnumerable<JsonObject>> events) : Stream
    {
        private IAsyncEnumerator<JsonObject>? _events;
        private byte[] _pending = [];
        private int _at;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_at == _pending.Length)
            {
                // The events run on their own; a read the client gives up on is cancelled, the events are not.
                _events ??= events(CancellationToken.None).GetAsyncEnumerator(CancellationToken.None);
                if (!await _events.MoveNextAsync().AsTask().WaitAsync(cancellationToken))
                {
                    return 0;
                }

                (_pending, _at) = (Encoding.UTF8.GetBytes("data: " + _events.Current.ToJsonString() + "\n\n"), 0);
            }

            int n = Math.Min(buffer.Length, _pending.Length - _at);
            _pending.AsMemory(_at, n).CopyTo(buffer);
            _at += n;
            return n;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private HttpResponseMessage Create(string? body)
    {
        JsonObject asked = JsonNode.Parse(body!)!.AsObject();
        string id = asked["id"]!.GetValue<string>();
        JsonObject session = Find(id) ?? Added(Created(asked, id));
        return Answer(HttpStatusCode.OK, new JsonObject { ["data"] = session.DeepClone() }.ToJsonString());
    }

    /// <summary>
    /// A new session from the create body; its <c>permissions</c> (a worker's floor, spec P1) kept as sent, as 2.4.2
    /// echoes them on the get.
    /// </summary>
    private static JsonObject Created(JsonObject asked, string id)
    {
        JsonObject session = Session(id, asked["location"]!["directory"]!.GetValue<string>(), asked["metadata"]?.DeepClone().AsObject());
        if (asked["permissions"] is { } permissions)
        {
            session["permissions"] = permissions.DeepClone();
        }

        return session;
    }

    private JsonObject Added(JsonObject session)
    {
        Sessions.Add(session);
        return session;
    }

    /// <summary>
    /// An answered PATCH: <c>{archived: true}</c> applied as <see cref="PatchArchive"/> says.
    /// </summary>
    private HttpResponseMessage Patch(string id, string? body)
    {
        if (body is not null && JsonNode.Parse(body) is JsonObject asked && asked["archived"] is JsonValue archived && archived.GetValueKind() is System.Text.Json.JsonValueKind.True)
        {
            lock (Requests)
            {
                if (PatchArchive is ArchiveEffect.Archives)
                {
                    if (Find(id) is { } session)
                    {
                        session["time"]!["archived"] = ArchivedAt;
                    }
                }
                else
                {
                    _patched[id] = PatchArchive;
                }
            }
        }

        return Answer(HttpStatusCode.OK, "{\"data\":{}}");
    }

    private HttpResponseMessage Get(string id)
    {
        ArchiveEffect? patched;
        lock (Requests)
        {
            patched = _patched.TryGetValue(id, out ArchiveEffect effect) ? effect : null;
        }

        if (patched is ArchiveEffect.ReadBackFindsNothing)
        {
            return Answer(HttpStatusCode.NotFound, "{\"error\":\"not found\"}");
        }

        if (patched is ArchiveEffect.ReadBackFails)
        {
            return Answer(HttpStatusCode.InternalServerError, "{\"error\":\"read back down\"}");
        }

        return Find(id) is { } session
            ? Answer(HttpStatusCode.OK, new JsonObject { ["data"] = session.DeepClone() }.ToJsonString())
            : Answer(HttpStatusCode.NotFound, "{\"error\":\"not found\"}");
    }

    private HttpResponseMessage List(Dictionary<string, string> query)
    {
        int limit = int.Parse(query["limit"], CultureInfo.InvariantCulture);
        bool live;
        int offset;
        if (query.TryGetValue("cursor", out string? cursor))
        {
            string[] parts = cursor.Split(':');
            offset = int.Parse(parts[0][1..], CultureInfo.InvariantCulture);
            live = parts[1] is "1";
        }
        else
        {
            offset = 0;
            live = query.TryGetValue("archived", out string? archived) && archived is "false";
        }

        List<JsonObject> listed = [.. Sessions.Where(s => IgnoreFilters || !live || s["time"]!["archived"] is null)];
        JsonArray data = new([.. listed.Skip(offset).Take(limit).Select(s => s.DeepClone())]);
        string? next = offset + limit < listed.Count ? "c" + (offset + limit).ToString(CultureInfo.InvariantCulture) + ":" + (live ? "1" : "0") : null;
        return Answer(HttpStatusCode.OK, new JsonObject { ["data"] = data, ["cursor"] = new JsonObject { ["next"] = next, ["previous"] = null } }.ToJsonString());
    }

    private static Dictionary<string, string> Query(string query)
    {
        Dictionary<string, string> values = new(StringComparer.Ordinal);
        foreach (string pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] kv = pair.Split('=', 2);
            values[Uri.UnescapeDataString(kv[0])] = kv.Length is 2 ? Uri.UnescapeDataString(kv[1]) : string.Empty;
        }

        return values;
    }
}
