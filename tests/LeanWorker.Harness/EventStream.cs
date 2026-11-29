using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LeanWorker.Harness;

/// <summary>
/// <c>GET /api/event</c> of an <see cref="OpencodeServer"/> (spec L1, H3), read in the background: the data of every
/// server-sent event is kept, in arrival order, until the stream is disposed, and parsed when it is read.
/// </summary>
internal sealed class EventStream : IAsyncDisposable
{
    private readonly HttpClient _client = new() { Timeout = Timeout.InfiniteTimeSpan };
    private readonly CancellationTokenSource _stop = new();
    private readonly List<string> _data = [];
    private readonly TaskCompletionSource<string?> _opened = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _lastArrival = TimeProvider.System.GetTimestamp();

    private EventStream()
    {
    }

    /// <summary>
    /// The events seen so far that are JSON objects.
    /// </summary>
    public IReadOnlyList<JsonObject> Events => [.. Data().Select(data => Parse(data)).OfType<JsonObject>()];

    /// <summary>
    /// The data of the events seen so far that are not a JSON object, one per line.
    /// </summary>
    public string Unparsed => string.Join('\n', Data().Where(data => Parse(data) is null));

    /// <summary>
    /// The type of an event: its <c>type</c>, else the <c>type</c> of its <c>payload</c>; null when it has neither.
    /// </summary>
    public static string? TypeOf(JsonObject e)
    {
        ArgumentNullException.ThrowIfNull(e);
        return StringOf(e["type"]) ?? StringOf((e["payload"] as JsonObject)?["type"]);
    }

    /// <summary>
    /// Opens the stream of <paramref name="server"/>; it throws when the server does not answer 200 within 15 s.
    /// </summary>
    public static async Task<EventStream> OpenAsync(OpencodeServer server, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(server);
        EventStream stream = new();
        _ = stream.ReadAsync(new Uri(server.Url, "/api/event"), server.Authorization);
        string? failure = await stream._opened.Task.WaitAsync(TimeSpan.FromSeconds(15), TimeProvider.System, cancel);
        if (failure is not null)
        {
            await stream.DisposeAsync();
            throw new InvalidOperationException("GET /api/event failed: " + failure);
        }

        return stream;
    }

    /// <summary>
    /// Waits until no event arrived for <paramref name="quiet"/>, or <paramref name="limit"/> passed.
    /// </summary>
    public async Task WaitQuietAsync(TimeSpan quiet, TimeSpan limit, CancellationToken cancel)
    {
        long start = TimeProvider.System.GetTimestamp();
        while (TimeProvider.System.GetElapsedTime(Interlocked.Read(ref _lastArrival)) < quiet && TimeProvider.System.GetElapsedTime(start) < limit)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(100), TimeProvider.System, cancel);
        }
    }

    /// <summary>
    /// Stops reading: the read ends with the cancelled request.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _client.Dispose();
        _stop.Dispose();
    }

    private static string? StringOf(JsonNode? node) => node is JsonValue value && value.TryGetValue(out string? text) ? text : null;

    private static JsonObject? Parse(string data)
    {
        try
        {
            return JsonNode.Parse(data) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private string[] Data()
    {
        lock (_data)
        {
            return [.. _data];
        }
    }

    private async Task ReadAsync(Uri url, AuthenticationHeaderValue authorization)
    {
        try
        {
            using HttpRequestMessage request = new(HttpMethod.Get, url);
            request.Headers.Authorization = authorization;
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
            using HttpResponseMessage response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, _stop.Token);
            if (!response.IsSuccessStatusCode)
            {
                _ = _opened.TrySetResult("status " + ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture) + ": " + await response.Content.ReadAsStringAsync(_stop.Token));
                return;
            }

            _ = _opened.TrySetResult(null);
            using StreamReader reader = new(await response.Content.ReadAsStreamAsync(_stop.Token), Encoding.UTF8);
            StringBuilder data = new();
            while (await reader.ReadLineAsync(_stop.Token) is string line)
            {
                if (line.Length is 0)
                {
                    Keep(data.ToString());
                    _ = data.Clear();
                }
                else if (line.StartsWith("data:", StringComparison.Ordinal))
                {
                    _ = data.Append(data.Length > 0 ? "\n" : string.Empty).Append(line.AsSpan(5).TrimStart(' '));
                }
            }

            Keep(data.ToString());
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or HttpRequestException or ObjectDisposedException)
        {
            _ = _opened.TrySetResult(ex.Message);
        }
    }

    private void Keep(string data)
    {
        if (data.Length is 0)
        {
            return;
        }

        lock (_data)
        {
            _data.Add(data);
        }

        _ = Interlocked.Exchange(ref _lastArrival, TimeProvider.System.GetTimestamp());
    }
}
