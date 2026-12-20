// One HTTP call to the opencode 2 server, shared by the server probe (ServerProbe, S3/S4) and the launcher's client
// (Opencode2Api): the request with HTTP Basic (user opencode) and its JSON body, and the send with the failures that
// mean "the server does not answer" mapped to exit 8 (LaunchRefusedException, S4): a refused password (401, 403), the
// listener check of the verified connection (ConnectCallback), no answer in time (naming the listener check's last
// finding when the time ran out during it: ListenerCheck.LastFinding, carried in the request's options), or a
// transport error. What another
// status or a body means is left to the caller.

using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

namespace LeanWorker;

internal static class V2Call
{
    /// <summary>
    /// What a call gave: its status, and for a 200 the body (null when it is larger than the cap; always null for any
    /// other status).
    /// </summary>
    internal sealed record Answer(HttpStatusCode Status, byte[]? Body)
    {
        /// <summary>
        /// The <c>_tag</c> of a 409's JSON body (2.4.2: <c>ConflictError</c> for a synthetic input id already on another
        /// session, MEASURED.md HX-K5 c); null for any other status, or a 409 whose body has none or could not be read.
        /// </summary>
        public string? Tag { get; init; }
    }

    /// <summary>
    /// The most bytes of a 409's body read for its <c>_tag</c>.
    /// </summary>
    public const int MaxErrorBody = 64 * 1024;

    /// <summary>
    /// A request to <paramref name="pathAndQuery"/> on <paramref name="url"/> with the password (Basic) and, when
    /// <paramref name="body"/> is given, its JSON; no header beyond the project context <paramref name="project"/>
    /// gives (<c>x-opencode-project</c>, the header a session-scoped read needs; 2.4.2 ignores
    /// <c>x-opencode-directory</c>, so that one is never sent).
    /// </summary>
    public static HttpRequestMessage Request(HttpMethod method, Uri url, string pathAndQuery, string password, JsonObject? body, string? project = null)
    {
        HttpRequestMessage request = new(method, new Uri(url, pathAndQuery));
        request.Options.Set(ListenerCheck.LastFinding.Key, new ListenerCheck.LastFinding());
        request.Headers.Authorization = ServerProbe.Basic(password);
        if (!string.IsNullOrEmpty(project))
        {
            // The project context a session-scoped read needs (measured live 2026-12-20: without it the by-id reads
            // answer a scaffold row with null metadata/location/permissions; the create and the session lists do not
            // need it, and their answers are where the launcher learns a session's projectID from).
            request.Headers.Add("x-opencode-project", project);
        }
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null)
        {
            request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        }

        return request;
    }

    /// <summary>
    /// Sends <paramref name="request"/> under <paramref name="timed"/> (the caller's token with the call's time limit,
    /// <paramref name="timeout"/>, as messages show it). Every failure that means the server does not answer is a
    /// <see cref="LaunchRefusedException"/> with exit 8, message <paramref name="down"/> and a detail that starts with
    /// <paramref name="prefix"/>; a cancellation of <paramref name="caller"/> itself is passed on.
    /// </summary>
    public static async Task<Answer> SendAsync(HttpClient client, HttpRequestMessage request, string down, string prefix, TimeSpan timeout, int maxBody,
                                               CancellationToken timed, CancellationToken caller)
    {
        ArgumentNullException.ThrowIfNull(client);
        using HttpResponseMessage response = await OpenAsync(client, request, down, prefix, timeout, timed, caller).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.Conflict)
        {
            // Issue #259: the body says which conflict it is; only its _tag is kept (read under the same time limit).
            return new Answer(response.StatusCode, Body: null) { Tag = await ErrorTagAsync(response, timed, caller).ConfigureAwait(false) };
        }

        if (response.StatusCode is not HttpStatusCode.OK)
        {
            return new Answer(response.StatusCode, Body: null);
        }

        try
        {
            return new Answer(response.StatusCode, await ServerProbe.ReadCappedAsync(response, maxBody, timed).ConfigureAwait(false));
        }
        catch (Exception ex) when (MeansDown(ex, caller))
        {
            throw Refusal(ex, request, down, prefix, timeout);
        }
    }

    /// <summary>
    /// The <c>_tag</c> string of the JSON object <paramref name="response"/>'s body holds (at most
    /// <see cref="MaxErrorBody"/> bytes, read under <paramref name="timed"/>); null when there is none or the body cannot
    /// be read or parsed. Only a cancellation of <paramref name="caller"/> itself is thrown.
    /// </summary>
    private static async Task<string?> ErrorTagAsync(HttpResponseMessage response, CancellationToken timed, CancellationToken caller)
    {
        try
        {
            byte[]? body = await ServerProbe.ReadCappedAsync(response, MaxErrorBody, timed).ConfigureAwait(false);
            return body is not null && StrictJson.Parse(body) is JsonObject o && o["_tag"] is JsonValue v && v.TryGetValue(out string? tag) ? tag : null;
        }
        catch (OperationCanceledException) when (caller.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
        {
            return null;
        }
    }

    /// <summary>
    /// Sends <paramref name="request"/> and returns the answer once its headers are read (the caller reads and disposes
    /// the body: <see cref="SendAsync"/> under the same time limit, the event stream of <see cref="V2EventStream"/>
    /// for as long as the run lasts). A refused password (401, 403) and every failure that means the server does not
    /// answer are mapped as in <see cref="SendAsync"/>.
    /// </summary>
    public static async Task<HttpResponseMessage> OpenAsync(HttpClient client, HttpRequestMessage request, string down, string prefix, TimeSpan timeout,
                                                            CancellationToken timed, CancellationToken caller)
    {
        ArgumentNullException.ThrowIfNull(client);
        HttpResponseMessage response;
        try
        {
            response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timed).ConfigureAwait(false);
        }
        catch (Exception ex) when (MeansDown(ex, caller))
        {
            throw Refusal(ex, request, down, prefix, timeout);
        }

        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            string code = Code(response.StatusCode);
            response.Dispose();
            throw new LaunchRefusedException(LaunchRefused.ServerDown, down, $"{prefix}the server refused the password (HTTP {code}); check the password file");
        }

        return response;
    }

    /// <summary>
    /// Whether a failure of a call means the server does not answer (exit 8): a transport failure (the listener check
    /// in ConnectCallback refusing is one, wrapped by the handler) or no answer in time. An InvalidOperationException (a
    /// programming error, such as a reused request) and a cancellation of <paramref name="caller"/> itself are not
    /// "server down" and reach the caller's handlers.
    /// </summary>
    private static bool MeansDown(Exception ex, CancellationToken caller) =>
        ex is HttpRequestException or IOException || (ex is OperationCanceledException && !caller.IsCancellationRequested);

    /// <summary>
    /// The exit-8 refusal of a failure <see cref="MeansDown"/> accepted: the listener check's own refusal; no answer in
    /// time (naming a listener check still pending, for example the server side still in SYN_RECV); a transport failure.
    /// </summary>
    private static LaunchRefusedException Refusal(Exception ex, HttpRequestMessage request, string down, string prefix, TimeSpan timeout)
    {
        if (ex is HttpRequestException { InnerException: LaunchRefusedException refused })
        {
            return refused.Again();
        }

        if (ex is not OperationCanceledException)
        {
            return new LaunchRefusedException(LaunchRefused.ServerDown, down, prefix + ContextLine.Escape(ex.Message));
        }

        string pending = request.Options.TryGetValue(ListenerCheck.LastFinding.Key, out ListenerCheck.LastFinding? last) && last.Text is { } finding
            ? "; the listener check had not passed: " + finding
            : string.Empty;
        return new LaunchRefusedException(LaunchRefused.ServerDown, down, $"{prefix}no answer within {timeout.TotalSeconds.ToString(CultureInfo.InvariantCulture)} s{pending}");
    }

    /// <summary>
    /// An HTTP status as a number.
    /// </summary>
    public static string Code(HttpStatusCode status) => ((int)status).ToString(CultureInfo.InvariantCulture);
}
