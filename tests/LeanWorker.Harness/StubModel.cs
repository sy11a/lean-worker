using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LeanWorker.Harness;

/// <summary>
/// An OpenAI-compatible model inside the test process (spec H1): <c>POST /v1/chat/completions</c> on a free loopback
/// port, streaming or not, spending no tokens. Its behaviour comes from the <see cref="StubMarkers"/> of the last user
/// message: the usage it reports, a delay, one tool call (then text once the tool result is back), no usage, no
/// answer until the stub is disposed, or a provider failure (an HTTP status, a body and a Retry-After header, for the
/// first n requests of the same message). It counts the calls and keeps every request body and its arrival time.
/// </summary>
internal sealed class StubModel : IAsyncDisposable
{
    /// <summary>
    /// The text of every answer that is not a tool call.
    /// </summary>
    public const string AnswerText = "stub answer";

    /// <summary>
    /// The completion tokens every answer reports.
    /// </summary>
    public const int CompletionTokens = 5;

    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly object _gate = new();
    private readonly List<string> _bodies = [];
    private readonly List<DateTimeOffset> _arrivals = [];
    private readonly Dictionary<string, int> _failed = new(StringComparer.Ordinal);
    private int _disposed;

    private StubModel(int port)
    {
        Port = port;
        _listener.Prefixes.Add("http://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/");
        _listener.Start();
        _ = AcceptAsync();
    }

    /// <summary>
    /// The loopback port the stub listens on.
    /// </summary>
    public int Port { get; }

    /// <summary>
    /// The base URL a provider config points at (ends in /v1).
    /// </summary>
    public Uri BaseUrl => new("http://127.0.0.1:" + Port.ToString(CultureInfo.InvariantCulture) + "/v1");

    /// <summary>
    /// The number of chat completion requests seen so far.
    /// </summary>
    public int Calls
    {
        get
        {
            lock (_gate)
            {
                return _bodies.Count;
            }
        }
    }

    /// <summary>
    /// The body of every chat completion request, in arrival order.
    /// </summary>
    public IReadOnlyList<string> Bodies
    {
        get
        {
            lock (_gate)
            {
                return [.. _bodies];
            }
        }
    }

    /// <summary>
    /// When each chat completion request arrived, in the order of <see cref="Bodies"/>.
    /// </summary>
    public IReadOnlyList<DateTimeOffset> Arrivals
    {
        get
        {
            lock (_gate)
            {
                return [.. _arrivals];
            }
        }
    }

    /// <summary>
    /// The number of requests answered with a FAIL_STATUS failure so far.
    /// </summary>
    public int Failures
    {
        get
        {
            lock (_gate)
            {
                return _failed.Values.Sum();
            }
        }
    }

    /// <summary>
    /// The requests that carried a non-empty tools list: the agent's own turns, as opposed to side calls such as a
    /// title request.
    /// </summary>
    public IReadOnlyList<string> AgentBodies => [.. Bodies.Where(body => HasTools(body))];

    /// <summary>
    /// Starts the stub on a free loopback port.
    /// </summary>
    public static StubModel Start() => new(LoopbackPort.Free());

    /// <summary>
    /// Stops listening; a hanging or running request ends with an aborted response. Idempotent: a second call does
    /// nothing.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) is not 0)
        {
            return;
        }

        // On Linux the managed listener re-resolves its endpoint when it stops or closes and throws
        // HttpListenerException ("Address already in use") when another listener has meanwhile bound the port: the
        // listener is already closed then, so that exception is not a failure of the case that used the stub.
        try
        {
            await _stop.CancelAsync();
        }
        finally
        {
            try
            {
                _listener.Stop();
            }
            catch (HttpListenerException)
            {
                // Already closed: the endpoint was released and the port taken by another listener.
            }

            try
            {
                _listener.Close();
            }
            catch (HttpListenerException)
            {
                // Already closed: the endpoint was released and the port taken by another listener.
            }

            _stop.Dispose();
        }
    }

    private static bool HasTools(string body)
    {
        try
        {
            return JsonNode.Parse(body)?["tools"] is JsonArray { Count: > 0 };
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static async Task WriteEventAsync(Stream stream, string data, CancellationToken cancel)
    {
        byte[] bytes = Encoding.UTF8.GetBytes("data: " + data + "\n\n");
        await stream.WriteAsync(bytes, cancel);
        await stream.FlushAsync(cancel);
    }

    private static async Task WriteJsonAsync(HttpListenerResponse response, StubRequest request, CancellationToken cancel)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(request.Completion().ToJsonString());
        response.ContentType = "application/json";
        response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes, cancel);
    }

    private static async Task WriteStreamAsync(HttpListenerResponse response, StubRequest request, CancellationToken cancel)
    {
        response.ContentType = "text/event-stream";
        response.SendChunked = true;
        Stream output = response.OutputStream;
        foreach (JsonObject chunk in request.Chunks())
        {
            await WriteEventAsync(output, chunk.ToJsonString(), cancel);
        }

        await WriteEventAsync(output, "[DONE]", cancel);
    }

    /// <summary>
    /// Waits for one request, starts waiting for the next one, then answers this one (no loop: each accepted request
    /// starts the next accept, until the listener stops).
    /// </summary>
    private async Task AcceptAsync()
    {
        HttpListenerContext context;
        try
        {
            context = await _listener.GetContextAsync();
        }
        catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException)
        {
            return;
        }

        _ = AcceptAsync();
        await HandleAsync(context);
    }

    private async Task HandleAsync(HttpListenerContext context)
    {
        HttpListenerResponse response = context.Response;
        try
        {
            if (context.Request.HttpMethod is not "POST" || context.Request.Url?.AbsolutePath is not "/v1/chat/completions")
            {
                response.StatusCode = 404;
                response.Close();
                return;
            }

            string body;
            using (StreamReader reader = new(context.Request.InputStream, Encoding.UTF8))
            {
                body = await reader.ReadToEndAsync(_stop.Token);
            }

            int call;
            lock (_gate)
            {
                _bodies.Add(body);
                _arrivals.Add(TimeProvider.System.GetUtcNow());
                call = _bodies.Count;
            }

            await AnswerAsync(body, call, response, _stop.Token);
            response.Close();
        }
        catch (Exception ex) when (ex is OperationCanceledException or HttpListenerException or IOException or ObjectDisposedException)
        {
            response.Abort();
        }
    }

    private static async Task WriteFailureAsync(HttpListenerResponse response, StubMarkers markers, CancellationToken cancel)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(markers.FailBody ?? StubMarkers.DefaultFailBody);
        response.StatusCode = markers.FailStatus ?? 500;
        response.ContentType = "application/json";
        if (markers.RetryAfterSeconds is int seconds)
        {
            response.AddHeader("Retry-After", seconds.ToString(CultureInfo.InvariantCulture));
        }

        response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes, cancel);
    }

    /// <summary>
    /// Whether this request is to fail: FAIL_STATUS is set and FAIL_TIMES (per <see cref="StubRequest.FailureKey"/>) is
    /// not used up; a failing request is counted.
    /// </summary>
    private bool TakeFailure(StubRequest request)
    {
        lock (_gate)
        {
            int before = _failed.GetValueOrDefault(request.FailureKey);
            if (!request.Markers.FailsAfter(before))
            {
                return false;
            }

            _failed[request.FailureKey] = before + 1;
            return true;
        }
    }

    private async Task AnswerAsync(string body, int call, HttpListenerResponse response, CancellationToken cancel)
    {
        StubRequest? request = StubRequest.Parse(body, call);
        if (request is null)
        {
            response.StatusCode = 400;
            return;
        }

        if (TakeFailure(request))
        {
            await WriteFailureAsync(response, request.Markers, cancel);
            return;
        }

        if (request.Markers.Hang)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, TimeProvider.System, cancel);
        }

        if (request.Markers.SlowSeconds > 0)
        {
            await Task.Delay(TimeSpan.FromSeconds(request.Markers.SlowSeconds), TimeProvider.System, cancel);
        }

        await (request.Stream ? WriteStreamAsync(response, request, cancel) : WriteJsonAsync(response, request, cancel));
    }
}
