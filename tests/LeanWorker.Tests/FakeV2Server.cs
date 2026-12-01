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
    /// One request as the server saw it.
    /// </summary>
    internal sealed record Seen(string Method, string PathAndQuery, string? Body, bool DirectoryHeader, string? Authorization);

    public string Version { get; set; } = "2.4.2";

    /// <summary>
    /// The sessions, in the order the list route gives them.
    /// </summary>
    public List<JsonObject> Sessions { get; } = [];

    public List<Seen> Requests { get; } = [];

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
        Requests.Add(new Seen(request.Method.Method, uri.PathAndQuery, body, request.Headers.Contains("x-opencode-directory"), request.Headers.Authorization?.ToString()));
        if (Before is not null && await Before(request, cancellationToken) is { } early)
        {
            return early;
        }

        string path = uri.AbsolutePath;
        return (request.Method.Method, path) switch
        {
            ("GET", "/api/info") => Answer(HttpStatusCode.OK, new JsonObject { ["version"] = Version }.ToJsonString()),
            ("POST", "/api/session") => Create(body),
            ("GET", "/api/session") => List(Query(uri.Query)),
            ("GET", _) when path.StartsWith("/api/session/", StringComparison.Ordinal) => Get(Uri.UnescapeDataString(path["/api/session/".Length..])),
            _ => Answer(HttpStatusCode.NotFound, "{}"),
        };
    }

    private HttpResponseMessage Create(string? body)
    {
        JsonObject asked = JsonNode.Parse(body!)!.AsObject();
        string id = asked["id"]!.GetValue<string>();
        JsonObject session = Find(id) ?? Added(Session(id, asked["location"]!["directory"]!.GetValue<string>(), asked["metadata"]?.DeepClone().AsObject()));
        return Answer(HttpStatusCode.OK, new JsonObject { ["data"] = session.DeepClone() }.ToJsonString());
    }

    private JsonObject Added(JsonObject session)
    {
        Sessions.Add(session);
        return session;
    }

    private HttpResponseMessage Get(string id)
    {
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
