// The server and version checks before every v2 launch (spec S3, S4, V1): GET /api/info on the server's loopback URL
// with HTTP Basic (user opencode, the password file's password), 5 s for the whole call. No answer, a refused
// password, any other HTTP error or an answer without a version: exit 8. A version that opencode-versions.json does
// not list: exit 9. The probe never starts the unit and never falls back to another server. Before the request is
// written, the listening socket is verified (ListenerCheck: one listener, this user's, held by the unit); otherwise
// exit 8 with the password unsent.

using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace LeanWorker;

internal sealed class ServerProbe
{
    /// <summary>
    /// The longest the whole call may take (S4).
    /// </summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The largest /api/info answer read, in bytes.
    /// </summary>
    public const int MaxBody = 64 * 1024;

    /// <summary>
    /// The longest server version shown in a message.
    /// </summary>
    private const int MaxShownVersion = 64;

    private readonly HttpMessageHandler? _handler;
    private readonly TimeSpan _timeout;
    private readonly ListenerIdentity? _listener;

    /// <summary>
    /// A probe over <paramref name="handler"/> (a unit test's fake, which skips the listener check as it opens no
    /// socket; null: a direct socket handler with no proxy, no redirect and no cookies, which verifies the listener
    /// before sending a byte) with <paramref name="timeout"/> (null: <see cref="DefaultTimeout"/>).
    /// <paramref name="listener"/> is who must hold the listening socket (null: a process inside the unit given to
    /// <see cref="VersionAsync"/>); the harness, whose server is not a unit, gives its server's cgroup or pid.
    /// </summary>
    public ServerProbe(HttpMessageHandler? handler = null, TimeSpan? timeout = null, ListenerIdentity? listener = null)
    {
        _handler = handler;
        _timeout = timeout ?? DefaultTimeout;
        _listener = listener;
    }

    /// <summary>
    /// The URL as messages show it: scheme, host and port, no trailing slash.
    /// </summary>
    public static string Shown(Uri url)
    {
        ArgumentNullException.ThrowIfNull(url);
        return url.GetLeftPart(UriPartial.Authority);
    }

    /// <summary>
    /// S4's refusal text (Program prefixes <c>LEAN-WORKER LAUNCH FAILED: </c>).
    /// </summary>
    public static string DownMessage(Uri url, string unit) => $"opencode 2 server at {Shown(url)} does not answer; start {unit}";

    /// <summary>
    /// The server's version from <c>GET /api/info</c>. Throws <see cref="LaunchRefusedException"/> with exit 8 when there is no
    /// answer within the timeout, the connection fails, the listener cannot be verified (<see cref="ListenerCheck"/>:
    /// the password is then never sent), the password is refused (401, 403), the answer is another HTTP error, larger
    /// than <see cref="MaxBody"/> or has no non-empty string <c>version</c>.
    /// </summary>
    public async Task<string> VersionAsync(Uri url, string password, string unit, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(url);
        ArgumentNullException.ThrowIfNull(password);
        string down = DownMessage(url, unit);
        using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(_timeout);
        using SocketsHttpHandler? own = _handler is null ? DirectHandler(url, _listener ?? ListenerIdentity.Unit(unit)) : null;
        using HttpClient client = new(_handler ?? own!, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
        using HttpRequestMessage request = new(HttpMethod.Get, new Uri(url, "/api/info"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes("opencode:" + password)));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        byte[] body;
        try
        {
            using HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                throw new LaunchRefusedException(LaunchRefused.ServerDown, down, $"the server refused the password (HTTP {Code(response.StatusCode)}); check the password file");
            }

            if (response.StatusCode is not HttpStatusCode.OK)
            {
                throw new LaunchRefusedException(LaunchRefused.ServerDown, down, $"GET /api/info answered HTTP {Code(response.StatusCode)}");
            }

            body = await ReadCappedAsync(response, cts.Token).ConfigureAwait(false)
                ?? throw new LaunchRefusedException(LaunchRefused.ServerDown, down, $"the /api/info answer is larger than {MaxBody.ToString(CultureInfo.InvariantCulture)} bytes");
        }
        catch (HttpRequestException ex) when (ex.InnerException is LaunchRefusedException refused)
        {
            // The listener check in ConnectCallback refused; the handler wraps what the callback throws.
            throw new LaunchRefusedException(refused.ExitCode, refused.Message, refused.Detail);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new LaunchRefusedException(LaunchRefused.ServerDown, down, $"no answer within {_timeout.TotalSeconds.ToString(CultureInfo.InvariantCulture)} s");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException)
        {
            throw new LaunchRefusedException(LaunchRefused.ServerDown, down, ContextLine.Escape(ex.Message));
        }

        return VersionOf(body) ?? throw new LaunchRefusedException(LaunchRefused.ServerDown,
            $"opencode 2 server at {Shown(url)} gave no version on /api/info; check that {unit} runs opencode 2",
            "the answer is not a JSON object with a non-empty string \"version\"");
    }

    /// <summary>
    /// V1: throws <see cref="LaunchRefusedException"/> with exit 9 unless <paramref name="accepted"/> lists
    /// <paramref name="version"/> exactly.
    /// </summary>
    public static void CheckVersion(string version, OpencodeVersions accepted, Uri url)
    {
        ArgumentNullException.ThrowIfNull(version);
        ArgumentNullException.ThrowIfNull(accepted);
        if (accepted.Accepts(version))
        {
            return;
        }

        string shown = ContextLine.Escape(version.Length > MaxShownVersion ? version[..MaxShownVersion] + "..." : version);
        string list = accepted.Accepted.Count is 0 ? "none yet" : string.Join(", ", accepted.Accepted);
        throw new LaunchRefusedException(LaunchRefused.VersionRefused,
            $"opencode 2 server at {Shown(url)} runs version {shown}, which is not accepted (opencode-versions.json accepts: {list})");
    }

    /// <summary>
    /// The handler of a real probe: straight to the loopback socket (no proxy from the environment, no redirect that
    /// could carry the request elsewhere, no cookies). Its ConnectCallback connects to <paramref name="url"/>'s own
    /// address and port, then runs <see cref="ListenerCheck.Verify"/> on the connected socket before handing it to the
    /// handler: until that passes, no byte of the request (and so no password) is written.
    /// </summary>
    private SocketsHttpHandler DirectHandler(Uri url, ListenerIdentity listener)
    {
        IPEndPoint endpoint = new(IPAddress.Parse(url.DnsSafeHost), url.Port);
        return new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            UseCookies = false,
            ConnectTimeout = _timeout,
            ConnectCallback = async (_, token) => await ConnectVerifiedAsync(endpoint, listener, url, token).ConfigureAwait(false),
        };
    }

    private static async ValueTask<Stream> ConnectVerifiedAsync(IPEndPoint endpoint, ListenerIdentity listener, Uri url, CancellationToken cancellationToken)
    {
        Socket? socket = new(endpoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            socket.NoDelay = true;
            await socket.ConnectAsync(endpoint, cancellationToken).ConfigureAwait(false);
            ListenerCheck.Verify(endpoint, listener, url);
            NetworkStream stream = new(socket, ownsSocket: true);
            socket = null;
            return stream;
        }
        finally
        {
            socket?.Dispose();
        }
    }

    private static async Task<byte[]?> ReadCappedAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using (stream.ConfigureAwait(false))
        {
            byte[] buffer = new byte[MaxBody + 1];
            int total = 0;
            while (total < buffer.Length)
            {
                int n = await stream.ReadAsync(buffer.AsMemory(total), cancellationToken).ConfigureAwait(false);
                if (n is 0)
                {
                    break;
                }

                total += n;
            }

            if (total > MaxBody)
            {
                return null;
            }

            Array.Resize(ref buffer, total);
            return buffer;
        }
    }

    private static string? VersionOf(byte[] body)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(body);
            return doc.RootElement.ValueKind is JsonValueKind.Object
                   && doc.RootElement.TryGetProperty("version", out JsonElement v)
                   && v.ValueKind is JsonValueKind.String
                   && v.GetString() is { Length: > 0 } version
                ? version
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string Code(HttpStatusCode status) => ((int)status).ToString(CultureInfo.InvariantCulture);
}
