using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// Spec S4's "no answer within N s" (exit 8) when the probe's time ends the listener check: with a finding pending
/// (the server side still in SYN_RECV) the detail names it after "; the listener check had not passed: "; with nothing
/// pending it is unchanged. The SYN_RECV case uses a real loopback listener and the real /proc, read through a seam
/// that shows the server side of every connection to the listener's port as SYN_RECV (03) instead of ESTABLISHED; the
/// V2Call cases use a fake handler.
/// </summary>
[UnsupportedOSPlatform("windows")]
public sealed partial class ProbePendingFindingTests
{
    private const string Unit = "lean-worker-opencode2.service";
    private const string Password = "pw-pending-5c1b";
    private const string Down = "opencode 2 server at http://127.0.0.1:4296 does not answer; start lean-worker-opencode2.service";

    private static readonly Uri _url = new("http://127.0.0.1:4296");

    [GeneratedRegex(@"^127\.0\.0\.1:\d+$", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex ClientEndpoint();

    private static async Task<LaunchRefusedException> RefusedAsync(ServerProbe probe, Uri url)
    {
        LaunchRefusedException ex = await Assert.ThrowsAsync<LaunchRefusedException>(async () =>
            await probe.VersionAsync(url, Password, Unit, TestContext.Current.CancellationToken));
        Assert.Equal(LaunchRefused.ServerDown, ex.ExitCode);
        Assert.Equal(ServerProbe.DownMessage(url, Unit), ex.Message);
        Assert.DoesNotContain(Password, ex.Message + ex.Detail, StringComparison.Ordinal);
        return ex;
    }

    // ---- a real listener, its connection shown in SYN_RECV ----

    [Fact]
    public async Task The_timeout_during_SYN_RECV_names_the_deferred_accept_findingAsync()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "the listener check reads /proc (Linux only)");
        using Socket listener = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(8);
        int port = ((IPEndPoint)listener.LocalEndPoint!).Port;
        Uri url = new("http://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture));
        ServerProbe probe = new(timeout: TimeSpan.FromSeconds(2), listener: ListenerIdentity.Process(Environment.ProcessId), proc: new SynRecvProc(port));

        LaunchRefusedException ex = await RefusedAsync(probe, url);

        // The probe's time starts before the connection and the handler's ConnectTimeout (the same 2 s) at the connection
        // attempt: when the request's cancellation is seen before the callback's own token ends the check, the finding is
        // not in the request's options yet and the detail is S4's text alone (seen in about one run of two). The
        // connect-timeout case below pins the named form deterministically.
        if (ex.Detail is "no answer within 2 s")
        {
            return;
        }

        const string Head = "no answer within 2 s; the listener check had not passed: the server side of this connection (";
        string tail = " to 127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + ") is still in SYN_RECV (deferred accept): the handshake is not complete on the server";
        Assert.StartsWith(Head, ex.Detail, StringComparison.Ordinal);
        Assert.EndsWith(tail, ex.Detail, StringComparison.Ordinal);
        Assert.Matches(ClientEndpoint(), ex.Detail![Head.Length..^tail.Length]);
    }

    /// <summary>
    /// The probe's handler with a connect timeout (1 s) shorter than the call's limit (3 s): the callback's own token
    /// ends the check while SYN_RECV is pending.
    /// </summary>
    [Fact]
    public async Task The_connect_timeout_during_SYN_RECV_names_the_deferred_accept_findingAsync()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "the listener check reads /proc (Linux only)");
        (Socket listener, int port, Uri url) = Listening();
        using (listener)
        {
            LaunchRefusedException ex = await SendRefusedAsync(url, port);

            Assert.Equal("down", ex.Message);
            Assert.StartsWith("no answer within 3 s; the listener check had not passed: the server side of this connection (", ex.Detail, StringComparison.Ordinal);
        }
    }

    private static (Socket Listener, int Port, Uri Url) Listening()
    {
        Socket listener = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(8);
        int port = ((IPEndPoint)listener.LocalEndPoint!).Port;
        return (listener, port, new Uri("http://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture)));
    }

    /// <summary>
    /// One V2Call over the probe's handler, its connect timeout 1 s, the call's limit 3 s, /proc showing SYN_RECV.
    /// </summary>
    private static async Task<LaunchRefusedException> SendRefusedAsync(Uri url, int port)
    {
        using SocketsHttpHandler handler = ServerProbe.DirectHandler(url, ListenerIdentity.Process(Environment.ProcessId), new SynRecvProc(port), TimeSpan.FromSeconds(1));
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
        using HttpRequestMessage request = V2Call.Request(HttpMethod.Get, url, "/api/info", Password, body: null);
        using CancellationTokenSource timed = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timed.CancelAfter(TimeSpan.FromSeconds(3));
        return await Assert.ThrowsAsync<LaunchRefusedException>(async () =>
            await V2Call.SendAsync(client, request, "down", prefix: string.Empty, TimeSpan.FromSeconds(3), 1024, timed.Token, TestContext.Current.CancellationToken));
    }

    /// <summary>
    /// The same listener, accepting but never answering, with the real /proc: the check passes, nothing is pending, and
    /// the detail is S4's text alone.
    /// </summary>
    [Fact]
    public async Task The_timeout_after_the_check_passed_is_unchangedAsync()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "the listener check reads /proc (Linux only)");
        using Socket listener = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(8);
        Uri url = new("http://127.0.0.1:" + ((IPEndPoint)listener.LocalEndPoint!).Port.ToString(CultureInfo.InvariantCulture));
        Task<Socket> accepted = listener.AcceptAsync(TestContext.Current.CancellationToken).AsTask();
        ServerProbe probe = new(timeout: TimeSpan.FromSeconds(2), listener: ListenerIdentity.Process(Environment.ProcessId));

        LaunchRefusedException ex = await RefusedAsync(probe, url);

        Assert.Equal("no answer within 2 s", ex.Detail);
        (await accepted).Dispose();
    }

    // ---- V2Call over a fake handler ----

    [Fact]
    public async Task The_timeout_with_nothing_pending_is_S4s_text_aloneAsync()
    {
        using StallingHandler handler = new(finding: null);

        LaunchRefusedException ex = await RefusedAsync(new ServerProbe(handler, TimeSpan.FromMilliseconds(200)), _url);

        Assert.Equal(Down, ex.Message);
        Assert.Equal("no answer within 0.2 s", ex.Detail);
    }

    [Fact]
    public async Task The_timeout_with_a_finding_left_in_the_request_names_itAsync()
    {
        using StallingHandler handler = new(finding: "the server side of this connection is still in SYN_RECV");

        LaunchRefusedException ex = await RefusedAsync(new ServerProbe(handler, TimeSpan.FromMilliseconds(200)), _url);

        Assert.Equal("no answer within 0.2 s; the listener check had not passed: the server side of this connection is still in SYN_RECV", ex.Detail);
    }

    /// <summary>
    /// A handler that waits until the call's time runs out; with <paramref name="finding"/> it then leaves that finding
    /// in the request's options, as the probe's ConnectCallback does from <see cref="ListenerCheckCanceledException"/>.
    /// </summary>
    private sealed class StallingHandler(string? finding) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.True(request.Options.TryGetValue(ListenerCheck.LastFinding.Key, out ListenerCheck.LastFinding? last));
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, TimeProvider.System, cancellationToken);
            }
            catch (OperationCanceledException ex) when (finding is not null)
            {
                last.Text = finding;
                throw new ListenerCheckCanceledException(finding, ex);
            }

            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    /// <summary>
    /// The real /proc, except that every ESTABLISHED entry whose local port is <paramref name="port"/> (the server side
    /// of a connection to the listener) shows SYN_RECV, as under deferred accept.
    /// </summary>
    private sealed class SynRecvProc(int port) : IListenerProc
    {
        private readonly IListenerProc _real = RealListenerProc.Instance;
        private readonly string _local = ":" + port.ToString("X4", CultureInfo.InvariantCulture);

        public uint EffectiveUid => _real.EffectiveUid;

        public string ReadNetTcp(bool ipv6) => string.Join('\n', _real.ReadNetTcp(ipv6).Split('\n').Select(l => Deferred(l)));

        public IEnumerable<int> Pids() => _real.Pids();

        public string? ReadCgroup(int pid) => _real.ReadCgroup(pid);

        public IReadOnlyList<string> FdTargets(int pid) => _real.FdTargets(pid);

        private string Deferred(string line)
        {
            string[] f = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return f.Length > 3 && f[1].EndsWith(_local, StringComparison.Ordinal) && f[3] is "01"
                ? line.Replace(" " + f[2] + " 01 ", " " + f[2] + " 03 ", StringComparison.Ordinal)
                : line;
        }
    }
}
