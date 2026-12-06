// The server and version checks before every v2 launch (spec S3, S4, V1): GET /api/info on the server's loopback URL
// with HTTP Basic (user opencode, the password file's password), 5 s for the whole call. No answer, a refused
// password, any other HTTP error or an answer without a version: exit 8. A version that opencode-versions.json does
// not list: exit 9. The probe never starts the unit and never falls back to another server. Before the request is
// written, the connected socket is verified (ListenerCheck: one listener, this user's; the server side of this very
// connection this user's and held by a process in the unit's exact cgroup, read once per launch by UnitCgroup);
// otherwise exit 8 with the password unsent. The cgroup part holds against a same-user process only if it cannot reach
// the user bus, write under /sys/fs/cgroup or ~/.config/systemd, or ptrace the server: a v2 worker's tool shells are
// denied all of these by the tool-shell sandbox (spec section 8a); any other same-user process is not (see ListenerCheck).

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
    private readonly IListenerProc? _proc;

    /// <summary>
    /// A probe over <paramref name="handler"/> (a unit test's fake, which skips the listener check as it opens no
    /// socket; null: a direct socket handler with no proxy, no redirect and no cookies, which verifies the connection
    /// before sending a byte) with <paramref name="timeout"/> (null: <see cref="DefaultTimeout"/>).
    /// <paramref name="listener"/> is who must hold the server side of the connection (null: a process in the exact
    /// cgroup of the unit given to <see cref="VersionAsync"/>, read with systemctl); the harness, whose server is not a
    /// unit, gives its server's cgroup or pid. <paramref name="proc"/> is the /proc seam of
    /// <see cref="ListenerCheck"/> (null: the real /proc).
    /// </summary>
    public ServerProbe(HttpMessageHandler? handler = null, TimeSpan? timeout = null, ListenerIdentity? listener = null, IListenerProc? proc = null)
    {
        _handler = handler;
        _timeout = timeout ?? DefaultTimeout;
        _listener = listener;
        _proc = proc;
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
    /// answer within the timeout, the unit's cgroup cannot be read or the unit is not loaded (<see cref="UnitCgroup"/>,
    /// when no listener identity was given), the connection cannot be verified (<see cref="ListenerCheck"/>: the
    /// password is then never sent), the password is refused (401, 403), the answer is another HTTP error, larger than
    /// <see cref="MaxBody"/> or has no non-empty string <c>version</c>.
    /// </summary>
    public async Task<string> VersionAsync(Uri url, string password, string unit, CancellationToken cancellationToken = default) =>
        (await ConnectAsync(url, password, unit, cancellationToken).ConfigureAwait(false)).Version;

    /// <summary>
    /// <see cref="VersionAsync"/>, returning the verified server: its version and the listener identity the connection
    /// was verified against (read once here), which every later call through <see cref="Opencode2Api"/> verifies again on
    /// each connection it opens. Throws as <see cref="VersionAsync"/> does.
    /// </summary>
    public async Task<V2Connection> ConnectAsync(Uri url, string password, string unit, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(url);
        ArgumentNullException.ThrowIfNull(password);
        string down = DownMessage(url, unit);
        using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(_timeout);
        ListenerIdentity? listener = _handler is not null ? null
            : _listener ?? ListenerIdentity.Cgroup(await UnitCgroup.ReadAsync(unit, url, cts.Token).ConfigureAwait(false));
        using SocketsHttpHandler? own = listener is null ? null : DirectHandler(url, listener, _proc, _timeout);
        using HttpClient client = new(_handler ?? own!, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
        using HttpRequestMessage request = V2Call.Request(HttpMethod.Get, url, "/api/info", password, body: null);
        V2Call.Answer answer = await V2Call.SendAsync(client, request, down, prefix: string.Empty, _timeout, MaxBody, cts.Token, cancellationToken).ConfigureAwait(false);
        if (answer.Status is not HttpStatusCode.OK)
        {
            throw new LaunchRefusedException(LaunchRefused.ServerDown, down, $"GET /api/info answered HTTP {V2Call.Code(answer.Status)}");
        }

        byte[] body = answer.Body
            ?? throw new LaunchRefusedException(LaunchRefused.ServerDown, down, $"the /api/info answer is larger than {MaxBody.ToString(CultureInfo.InvariantCulture)} bytes");
        string version = VersionOf(body) ?? throw new LaunchRefusedException(LaunchRefused.ServerDown,
            $"opencode 2 server at {Shown(url)} gave no version on /api/info; check that {unit} runs opencode 2",
            "the answer is not a JSON object with a non-empty string \"version\"");
        return listener is not null
            ? V2Connection.Verified(url, password, unit, version, listener, _proc)
            : V2Connection.ForTest(url, password, unit, version, _handler!);
    }

    /// <summary>
    /// The <c>Authorization</c> header of every call to the server: HTTP Basic, user <c>opencode</c> (S3).
    /// </summary>
    internal static AuthenticationHeaderValue Basic(string password) =>
        new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes("opencode:" + password)));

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
    /// address and port, then runs <see cref="ListenerCheck.VerifyAsync"/> on this connection (the server side of it,
    /// found by our socket's local endpoint; a finding still pending when the time runs out is kept in the request's
    /// options for <see cref="V2Call.SendAsync"/>) before handing the socket to the handler: until that passes, no byte of
    /// the request (and so no password) is written; a transient refusal is checked once more on a new connection within
    /// the same time (<see cref="ConnectVerifiedAsync"/>, #332). Shared by <see cref="Opencode2Api"/>: every connection either opens
    /// is verified this way (<paramref name="proc"/>: the /proc seam, null for the real one).
    /// </summary>
    internal static SocketsHttpHandler DirectHandler(Uri url, ListenerIdentity listener, IListenerProc? proc, TimeSpan connectTimeout)
    {
        ArgumentNullException.ThrowIfNull(url);
        ArgumentNullException.ThrowIfNull(listener);
        IPEndPoint endpoint = new(IPAddress.Parse(url.DnsSafeHost), url.Port);
        return new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            UseCookies = false,
            ConnectTimeout = connectTimeout,
            ConnectCallback = async (context, token) =>
                await ConnectVerifiedAsync(endpoint, listener, url, proc, LastFindingOf(context.InitialRequestMessage), token).ConfigureAwait(false),
        };
    }

    /// <summary>
    /// Where the listener check keeps its last finding for <paramref name="request"/> (set by
    /// <see cref="V2Call.Request"/>); null for a request made otherwise.
    /// </summary>
    private static ListenerCheck.LastFinding? LastFindingOf(HttpRequestMessage request) =>
        request.Options.TryGetValue(ListenerCheck.LastFinding.Key, out ListenerCheck.LastFinding? last) ? last : null;

    /// <summary>
    /// A connection to <paramref name="endpoint"/> that passed the listener check. When the check refuses on a transient
    /// finding (<see cref="LaunchRefusedException.Transient"/>, #332), that connection is closed and the whole check runs
    /// once more on a new one, under the same <paramref name="cancellationToken"/> (the call's deadline: no longer wait);
    /// a definitive refusal is thrown at once. A second refusal, of either kind, names both reasons; a cancellation
    /// during the second check leaves both in <paramref name="last"/>. Only the connection that passed is handed on, and
    /// only its holders are recorded.
    /// </summary>
    private static async ValueTask<Stream> ConnectVerifiedAsync(IPEndPoint endpoint, ListenerIdentity listener, Uri url, IListenerProc? proc,
                                                                ListenerCheck.LastFinding? last, CancellationToken cancellationToken)
    {
        string first;
        try
        {
            return await ConnectCheckedAsync(endpoint, listener, url, proc, last, cancellationToken).ConfigureAwait(false);
        }
        catch (LaunchRefusedException ex) when (ex.Transient)
        {
            first = ex.Detail ?? ex.Message;
        }

        const string again = "; checked again on a new connection: ";
        if (last is not null)
        {
            // A cancellation before the second check finds anything still names the first one's reason.
            last.Text = first + again + "not finished";
        }

        try
        {
            Stream stream = await ConnectCheckedAsync(endpoint, listener, url, proc, last, cancellationToken).ConfigureAwait(false);
            if (last is not null)
            {
                last.Text = null;
            }

            return stream;
        }
        catch (LaunchRefusedException ex)
        {
            throw LaunchRefusedException.Unverified(url, first + again + (ex.Detail ?? ex.Message), ex.Transient);
        }
        catch (ListenerCheckCanceledException ex) when (last is not null)
        {
            last.Text = first + again + ex.Finding;
            throw;
        }
        catch (Exception ex) when (ex is SocketException or IOException)
        {
            throw LaunchRefusedException.Unverified(url, first + again + "the new connection failed: " + ContextLine.Escape(ex.Message));
        }
    }

    /// <summary>
    /// One connection and one full listener check of it (<see cref="ListenerCheck.HoldersAsync"/>); its holders are
    /// recorded in <paramref name="last"/> when it passes.
    /// </summary>
    private static async ValueTask<Stream> ConnectCheckedAsync(IPEndPoint endpoint, ListenerIdentity listener, Uri url, IListenerProc? proc,
                                                               ListenerCheck.LastFinding? last, CancellationToken cancellationToken)
    {
        Socket? socket = new(endpoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            socket.NoDelay = true;
            await socket.ConnectAsync(endpoint, cancellationToken).ConfigureAwait(false);
            IPEndPoint client = socket.LocalEndPoint as IPEndPoint
                ?? throw LaunchRefusedException.Unverified(url, "the connected socket has no local IP endpoint");
            IReadOnlyList<int> holders = await ListenerCheck.HoldersAsync(endpoint, client, listener, url, proc, cancellationToken).ConfigureAwait(false);
            if (last is not null)
            {
                // The server's identity (S6) is read from these, not from the pid the server reports about itself.
                last.Holders = holders;
            }

            NetworkStream stream = new(socket, ownsSocket: true);
            socket = null;
            return stream;
        }
        catch (ListenerCheckCanceledException ex) when (last is not null)
        {
            last.Text = ex.Finding;
            throw;
        }
        finally
        {
            socket?.Dispose();
        }
    }

    /// <summary>
    /// The body of <paramref name="response"/>, or null when it is larger than <paramref name="max"/> bytes.
    /// </summary>
    internal static async Task<byte[]?> ReadCappedAsync(HttpResponseMessage response, int max, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(response);
        Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using (stream.ConfigureAwait(false))
        {
            byte[] buffer = new byte[max + 1];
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

            if (total > max)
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
            using JsonDocument doc = StrictJson.ParseDocument(body);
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
}
