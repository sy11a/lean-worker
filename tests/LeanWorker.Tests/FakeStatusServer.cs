using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;

namespace LeanWorker.Tests;

/// <summary>
/// An opencode 2 server as `status` sees it (the <see cref="IStatusServer"/> seam): its root sessions (one page unless a
/// route says otherwise), the active set, the open permission requests, the inbox items per session and the sessions a
/// lookup finds (a listed session or one of <see cref="Lookup"/>; any other id answers 404). A route (<see cref="Route"/>) answers a path itself, by exact path first,
/// then by the longest prefix: an answer, a throw, or a wait on the call's token. Every call is recorded; the events
/// are what <see cref="Events"/> yields; the interrupt and the steer are recorded and answered by the hooks.
/// </summary>
internal sealed class FakeStatusServer : IStatusServer
{
    private readonly ConcurrentQueue<string> _asked = new();
    private readonly ConcurrentQueue<(string Id, string InputId, string Text)> _steered = new();
    private readonly ConcurrentQueue<string> _interrupted = new();
    private readonly Dictionary<string, Func<CancellationToken, Task<JsonNode?>>> _routes = new(StringComparer.Ordinal);
    private int _disposed;

    public List<JsonObject> Sessions { get; } = [];

    public HashSet<string> Active { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Open permission requests: (request id, session id).
    /// </summary>
    public List<(string Request, string Session)> Permissions { get; } = [];

    public Dictionary<string, int> Inbox { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// The sessions <c>GET /api/session/&lt;id&gt;</c> finds besides the listed ones (archived ones, say); any other id is a 404.
    /// </summary>
    public Dictionary<string, JsonObject> Lookup { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// The event stream of one <see cref="EventsAsync"/> call (null: a stream that ends at once).
    /// </summary>
    public Func<CancellationToken, IAsyncEnumerable<JsonObject>>? Events { get; set; }

    public Func<string, CancellationToken, Task<bool>>? OnInterrupt { get; set; }

    public Func<string, string, string, CancellationToken, Task>? OnSteer { get; set; }

    public string[] Asked => [.. _asked];

    public (string Id, string InputId, string Text)[] Steered => [.. _steered];

    public string[] Interrupted => [.. _interrupted];

    public bool Disposed => Volatile.Read(ref _disposed) > 0;

    /// <summary>
    /// A root session as 2.4.2 lists it: <paramref name="metadata"/> (null: none), the outcome, and the busy and idle
    /// times (milliseconds since the epoch) when given.
    /// </summary>
    public static JsonObject Session(string id, JsonObject? metadata = null, string? outcome = "succeeded", double? busy = null, double? idle = null,
        string directory = "/work/repo", double? cost = 0.25)
    {
        JsonObject time = new() { ["created"] = 1_700_000_000_000, ["updated"] = 1_700_000_000_500 };
        if (busy is { } b)
        {
            time["busy"] = b;
        }

        if (idle is { } i)
        {
            time["idle"] = i;
        }

        JsonObject session = new()
        {
            ["id"] = id,
            ["outcome"] = outcome,
            ["cost"] = cost,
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
    /// The launcher's metadata of a session of <paramref name="track"/> in <paramref name="role"/>.
    /// </summary>
    public static JsonObject Meta(string track, string role = SessionMeta.Worker, string run = "20261202-000000-run", int generation = 1) =>
        new() { ["track"] = track, ["role"] = role, ["run"] = run, ["generation"] = generation, ["runDir"] = "/work/repo/.lean-worker/runs/" + run };

    /// <summary>
    /// Answers <paramref name="pathOrPrefix"/> with <paramref name="answer"/> (exact paths win over prefixes, a longer
    /// prefix over a shorter one).
    /// </summary>
    public void Route(string pathOrPrefix, Func<CancellationToken, Task<JsonNode?>> answer) => _routes[pathOrPrefix] = answer;

    /// <summary>
    /// <paramref name="pathOrPrefix"/> answers <paramref name="node"/> (null: a 404).
    /// </summary>
    public void Answer(string pathOrPrefix, JsonNode? node) => Route(pathOrPrefix, _ => Task.FromResult(node?.DeepClone()));

    /// <summary>
    /// <paramref name="pathOrPrefix"/> fails as an unusable answer does.
    /// </summary>
    public void Fail(string pathOrPrefix, string message = "harness: refused") => Route(pathOrPrefix, _ => throw new LaunchException(message));

    /// <summary>
    /// <paramref name="pathOrPrefix"/> never answers: it waits until the call's token is cancelled.
    /// </summary>
    public void Hang(string pathOrPrefix, TimeProvider clock)
    {
        Route(pathOrPrefix, async token =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, clock, token);
            return null;
        });
    }

    public async Task<JsonNode?> GetAsync(string pathAndQuery, string what, CancellationToken cancellationToken)
    {
        _asked.Enqueue(pathAndQuery);
        cancellationToken.ThrowIfCancellationRequested();
        if (RouteOf(pathAndQuery) is { } route)
        {
            JsonNode? routed = await route(cancellationToken);
            return routed;
        }

        return Default(pathAndQuery);
    }

    private Func<CancellationToken, Task<JsonNode?>>? RouteOf(string path)
    {
        if (_routes.TryGetValue(path, out Func<CancellationToken, Task<JsonNode?>>? exact))
        {
            return exact;
        }

        return _routes.Where(r => path.StartsWith(r.Key, StringComparison.Ordinal)).OrderByDescending(r => r.Key.Length).Select(r => r.Value).FirstOrDefault();
    }

    private JsonNode? Default(string path)
    {
        if (path.StartsWith("/api/session?", StringComparison.Ordinal))
        {
            return new JsonObject { ["data"] = new JsonArray([.. Sessions.Select(s => (JsonNode?)s.DeepClone())]), ["cursor"] = null };
        }

        if (path is "/api/session/active")
        {
            JsonObject data = [];
            foreach (string id in Active)
            {
                data[id] = new JsonObject { ["since"] = 1 };
            }

            return new JsonObject { ["data"] = data };
        }

        if (path.StartsWith("/api/permission/request", StringComparison.Ordinal))
        {
            return new JsonObject { ["data"] = new JsonArray([.. Permissions.Select(p => (JsonNode?)new JsonObject { ["id"] = p.Request, ["sessionID"] = p.Session })]) };
        }

        string[] parts = path.Split('/');
        string id1 = parts.Length > 3 ? Uri.UnescapeDataString(parts[3]) : string.Empty;
        if (parts.Length is 5 && parts[4] is "inbox")
        {
            int n = Inbox.TryGetValue(id1, out int count) ? count : 0;
            return new JsonObject
            {
                ["data"] = new JsonArray([.. Enumerable.Range(0, n).Select(i => (JsonNode?)new JsonObject { ["id"] = "in_" + i.ToString(System.Globalization.CultureInfo.InvariantCulture) })]),
            };
        }

        if (parts.Length is not 4)
        {
            return null;
        }

        // A listed session is found by its lookup too (as the server's GET /api/session/<id> finds any session it holds).
        JsonObject? listed = Sessions.LastOrDefault(s => s["id"] is JsonValue v && v.TryGetValue(out string? sid) && string.Equals(sid, id1, StringComparison.Ordinal));
        return (listed ?? (Lookup.TryGetValue(id1, out JsonObject? found) ? found : null)) is { } session ? new JsonObject { ["data"] = session.DeepClone() } : null;
    }

    /// <summary>
    /// Marks <paramref name="session"/> archived (<c>time.archived</c>, as the wire gives it).
    /// </summary>
    public static JsonObject Archived(JsonObject session)
    {
        session["time"]!["archived"] = JsonNode.Parse("1700000001000");
        return session;
    }

    public async IAsyncEnumerable<JsonObject> EventsAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (Events is not { } events)
        {
            yield break;
        }

        await foreach (JsonObject ev in events(cancellationToken).WithCancellation(cancellationToken))
        {
            yield return ev;
        }
    }

    public async Task<bool> InterruptAsync(string id, CancellationToken cancellationToken)
    {
        _interrupted.Enqueue(id);
        bool interrupted = OnInterrupt is not { } on || await on(id, cancellationToken);
        return interrupted;
    }

    public async Task SteerAsync(string id, string inputId, string text, CancellationToken cancellationToken)
    {
        _steered.Enqueue((id, inputId, text));
        if (OnSteer is not { } on)
        {
            return;
        }

        await on(id, inputId, text, cancellationToken);
    }

    public void Dispose() => _ = Interlocked.Increment(ref _disposed);
}
