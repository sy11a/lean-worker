using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LeanWorker.Harness;

/// <summary>
/// HTTP calls to an opencode 2 server's API (HTTP Basic, user <c>opencode</c>), every one with a time limit, and the
/// project directory in the <c>x-opencode-directory</c> header. Answers are kept raw: a case pins what it saw.
/// </summary>
internal sealed class OpencodeApi : IDisposable
{
    private static readonly TimeSpan _callLimit = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan _promptLimit = TimeSpan.FromSeconds(60);

    private readonly HttpClient _client;

    /// <summary>
    /// A client of the server at <paramref name="url"/> with <paramref name="password"/>, for the project
    /// <paramref name="directory"/> (no <c>x-opencode-directory</c> header when it is null).
    /// </summary>
    public OpencodeApi(Uri url, string password, string? directory)
    {
        _client = new HttpClient { BaseAddress = url, Timeout = Timeout.InfiniteTimeSpan };
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(OpencodeServer.User + ":" + password)));
        if (directory is null)
        {
            return;
        }

        _client.DefaultRequestHeaders.Add("x-opencode-directory", directory);
    }

    /// <summary>
    /// One answer: the HTTP status (0 when the server did not answer) and the body, parsed when it is JSON.
    /// </summary>
    internal sealed record Answer(int Status, string Body)
    {
        /// <summary>
        /// The body as JSON; null when it is not JSON.
        /// </summary>
        public JsonNode? Json
        {
            get
            {
                try
                {
                    return Body.Length is 0 ? null : JsonNode.Parse(Body);
                }
                catch (JsonException)
                {
                    return null;
                }
            }
        }

        /// <summary>
        /// Status and body for a failure message.
        /// </summary>
        public override string ToString() => Status.ToString(CultureInfo.InvariantCulture) + " " + Body;
    }

    /// <summary>
    /// <paramref name="method"/> <paramref name="path"/> with an optional JSON body; at most 15 s, and 60 s for a
    /// prompt POST, so that a load spike on the host does not fail a case (issue #377). Nothing is sent again: a prompt
    /// the server did take would then run twice.
    /// </summary>
    public async Task<Answer> SendAsync(HttpMethod method, string path, JsonNode? body, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(path);
        TimeSpan callLimit = method == HttpMethod.Post && path.EndsWith("/prompt", StringComparison.Ordinal) ? _promptLimit : _callLimit;
        using CancellationTokenSource limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limit.CancelAfter(callLimit);
        using HttpRequestMessage request = new(method, path);
        if (body is not null)
        {
            request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        }

        try
        {
            using HttpResponseMessage response = await _client.SendAsync(request, limit.Token);
            return new Answer((int)response.StatusCode, await response.Content.ReadAsStringAsync(limit.Token));
        }
        catch (HttpRequestException ex)
        {
            return new Answer(0, ex.Message);
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
            return new Answer(0, "no answer within " + callLimit.TotalSeconds.ToString(CultureInfo.InvariantCulture) + " s");
        }
    }

    /// <summary>
    /// GET <paramref name="path"/> as a stream and returns its lines read until <paramref name="until"/> holds for
    /// one of them, the stream ends, or <paramref name="limit"/> passes; the status is that of the response.
    /// </summary>
    public async Task<(int Status, IReadOnlyList<string> Lines)> ReadLinesAsync(string path, Func<string, bool> until, TimeSpan limit, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(until);
        List<string> lines = [];
        using CancellationTokenSource timer = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timer.CancelAfter(limit);
        int status = 0;
        try
        {
            using HttpRequestMessage request = new(HttpMethod.Get, path);
            using HttpResponseMessage response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timer.Token);
            status = (int)response.StatusCode;
            await using Stream stream = await response.Content.ReadAsStreamAsync(timer.Token);
            using StreamReader reader = new(stream, Encoding.UTF8);
            while (await reader.ReadLineAsync(timer.Token) is { } line)
            {
                if (line.Length is 0)
                {
                    continue;
                }

                lines.Add(line);
                if (until(line))
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
            // The limit passed: what was read so far is the answer.
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            lines.Add("(stream error: " + ex.Message + ")");
        }

        return (status, lines);
    }

    /// <summary>
    /// Disposes the HTTP client.
    /// </summary>
    public void Dispose() => _client.Dispose();
}
