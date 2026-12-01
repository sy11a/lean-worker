// GET /api/event as the follower reads it (spec L2, L3): the stream is opened through the verified connection like
// every other call (V2Call.OpenAsync: the same exit-8 mapping for a refused password, a listener check that fails, no
// answer in time or a transport error); only the answer's headers are under the call's time limit, the stream itself
// lasts as long as the run. The SSE framing: data lines joined until a blank line; event:, id:, retry: and comments
// carry nothing the follower reads (the type is in the data). Caps: a line, and an event's data, of at most the
// caller's maxBody bytes. Each event is parsed strictly (StrictJson: no duplicate key) and must be an object with a
// string type; anything else is a LaunchException (exit 2, a metering failure for the follower).

using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LeanWorker;

internal static class V2EventStream
{
    private const string What = "GET /api/event";

    /// <summary>
    /// The events of <c>GET /api/event</c> on <paramref name="server"/>, each one strict JSON object with a type, until
    /// the stream ends (the enumeration ends) or drops (it throws).
    /// </summary>
    public static IAsyncEnumerable<JsonObject> ReadAsync(HttpClient client, V2Connection server, TimeSpan timeout, int maxBody, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(server);
        return ReadEventsAsync(client, server, timeout, maxBody, cancellationToken);
    }

    private static async IAsyncEnumerable<JsonObject> ReadEventsAsync(HttpClient client, V2Connection server, TimeSpan timeout, int maxBody,
                                                                      [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using HttpRequestMessage request = V2Call.Request(HttpMethod.Get, server.Url, "/api/event", server.Password, body: null);
        request.Headers.Accept.Clear();
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        using HttpResponseMessage response = await OpenAsync(client, request, server, timeout, cancellationToken).ConfigureAwait(false);
        Stream body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using ConfiguredAsyncDisposable bodyDisposal = body.ConfigureAwait(false);
        using StreamReader reader = new(body, Json.Utf8);
        StringBuilder data = new();
        while (await ReadLineAsync(reader, maxBody, cancellationToken).ConfigureAwait(false) is { } line)
        {
            if (Frame(data, line, maxBody) is { } complete)
            {
                yield return EventOf(complete);
            }
        }
    }

    /// <summary>
    /// The answer's headers under <paramref name="timeout"/>; any status but 200 is a <see cref="LaunchException"/>.
    /// </summary>
    private static async Task<HttpResponseMessage> OpenAsync(HttpClient client, HttpRequestMessage request, V2Connection server, TimeSpan timeout,
                                                             CancellationToken cancellationToken)
    {
        string down = ServerProbe.DownMessage(server.Url, server.Unit);
        using CancellationTokenSource headers = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        headers.CancelAfter(timeout);
        HttpResponseMessage response = await V2Call.OpenAsync(client, request, down, What + ": ", timeout, headers.Token, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.OK)
        {
            return response;
        }

        string code = V2Call.Code(response.StatusCode);
        response.Dispose();
        throw new LaunchException($"the opencode 2 server answered {What} with HTTP {code}");
    }

    /// <summary>
    /// One SSE line; a line longer than <paramref name="maxBody"/> is an error (the stream is not read into memory
    /// without end).
    /// </summary>
    private static async Task<string?> ReadLineAsync(StreamReader reader, int maxBody, CancellationToken cancellationToken)
    {
        string? line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
        return line is not null && line.Length > maxBody
            ? throw new LaunchException($"a line of {What} is larger than {maxBody.ToString(CultureInfo.InvariantCulture)} bytes")
            : line;
    }

    /// <summary>
    /// The SSE framing of one line into <paramref name="data"/>: returns an event's whole data on the blank line that
    /// ends it, else null.
    /// </summary>
    internal static string? Frame(StringBuilder data, string line, int maxBody)
    {
        ArgumentNullException.ThrowIfNull(data);
        ArgumentNullException.ThrowIfNull(line);
        if (line.Length is 0)
        {
            if (data.Length is 0)
            {
                return null;
            }

            string complete = data.ToString();
            _ = data.Clear();
            return complete;
        }

        if (!line.StartsWith("data:", StringComparison.Ordinal))
        {
            return null;
        }

        string part = line[5..];
        if (data.Length > 0)
        {
            _ = data.Append('\n');
        }

        _ = data.Append(part.StartsWith(' ') ? part[1..] : part);
        return data.Length > maxBody
            ? throw new LaunchException($"an event of {What} is larger than {maxBody.ToString(CultureInfo.InvariantCulture)} bytes")
            : null;
    }

    /// <summary>
    /// The event in one SSE data field: strict JSON (StrictJson: no duplicate key), an object with a string <c>type</c>.
    /// </summary>
    internal static JsonObject EventOf(string data)
    {
        JsonNode? node;
        try
        {
            node = StrictJson.Parse(Json.Utf8.GetBytes(data));
        }
        catch (JsonException)
        {
            throw SessionInfo.Bad(What, "an event is not JSON (or has a duplicate key)");
        }

        return node is JsonObject o && o["type"] is JsonValue t && t.TryGetValue(out string? _)
            ? o
            : throw SessionInfo.Bad(What, "an event is not an object with a type");
    }
}
