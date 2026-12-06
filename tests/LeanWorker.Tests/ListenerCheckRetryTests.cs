using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.Versioning;
using System.Text;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// #332: a transient refusal of the listener check is checked once more on a new connection, within the same deadline
/// (<c>ServerProbe.ConnectVerifiedAsync</c>); a definitive one refuses at once; a second refusal names both reasons. The
/// connections are real (a loopback listener of this process, the probe's own handler, <see cref="V2Call"/>), and
/// /proc is a script (<see cref="ScriptedProc"/>): every table it gives is written from the connection under check (its
/// client port, read from the real /proc/net/tcp) and the look the script names for that connection, so each check's
/// finding is fixed by the script, not by timing. The holders are fake processes (pid 4000 + the connection's number) in
/// a fake cgroup, so the holders recorded name the connection that passed.
/// </summary>
[UnsupportedOSPlatform("windows")]
public sealed class ListenerCheckRetryTests
{
    /// <summary>
    /// What one connection's tables show (the theories take its name).
    /// </summary>
    internal enum Look
    {
        Pass,

        // Transient (ServerSocketFinding.Transient).
        NoListener,
        TwoListeners,
        TwoEstablished,
        NoEstablished,
        SynRecv,
        Inode0,
        NotHeld,

        // Definitive.
        OtherUidListener,
        OtherUidServer,
        Garbled,
        Unreadable,
        Denied,
    }

    private const uint Euid = 1000;
    private const string Cgroup = "/lw-retry.service";
    private const string Password = "pw-retry-7d2f";
    private const string Body = "{\"version\":\"2.4.2\"}";
    private const string Again = "; checked again on a new connection: ";
    private const int HolderBase = 4000;

    private const string TcpHeader = "  sl  local_address rem_address   st tx_queue rx_queue tr tm->when retrnsmt   uid  timeout inode";
    private const string Tcp6Header = "  sl  local_address                         remote_address                        st tx_queue rx_queue tr tm->when retrnsmt   uid  timeout inode";

    private static readonly TimeSpan _bound = TimeSpan.FromSeconds(30);

    private static void SkipUnlessLinux() => Assert.SkipUnless(OperatingSystem.IsLinux(), "the client port is read from the real /proc/net/tcp (Linux only)");

    private static string Port(int port) => port.ToString(CultureInfo.InvariantCulture);

    private static string Connection(int client, int port) => "this connection (127.0.0.1:" + Port(client) + " to 127.0.0.1:" + Port(port) + ")";

    /// <summary>
    /// The reason the check gives for <paramref name="look"/> on the connection from <paramref name="client"/> (its
    /// number <paramref name="n"/>) to <paramref name="port"/>.
    /// </summary>
    private static string Reason(Look look, int n, int client, int port)
    {
        return look switch
        {
            Look.NoListener => "no listening socket for port " + Port(port) + " is in /proc/net/tcp or /proc/net/tcp6",
            Look.TwoListeners => "2 sockets listen for port " + Port(port) + " (SO_REUSEPORT sharing or a wildcard listener): which one answers is not known",
            Look.TwoEstablished => "2 established sockets claim the server side of " + Connection(client, port),
            Look.NoEstablished => "no established socket for the server side of " + Connection(client, port) + " is in /proc/net/tcp or /proc/net/tcp6",
            Look.SynRecv => "the server side of " + Connection(client, port) + " is still in SYN_RECV (deferred accept): the handshake is not complete on the server",
            Look.Inode0 => "the server side of " + Connection(client, port) + " is not accepted by a process yet (inode 0)",
            Look.NotHeld => "the server side of this connection (inode " + ScriptedProc.InodeOf(n).ToString(CultureInfo.InvariantCulture) + ") is not an open socket of a process in cgroup " + Cgroup,
            Look.OtherUidListener => "the listening socket belongs to uid 0, not to this user (uid 1000)",
            Look.OtherUidServer => "the server side of " + Connection(client, port) + " belongs to uid 1001, not to this user (uid 1000)",
            Look.Garbled => "/proc/net/tcp or /proc/net/tcp6 cannot be read: the header line is missing",
            Look.Unreadable => "/proc/net/tcp or /proc/net/tcp6 cannot be read: gone",
            Look.Denied => "/proc/net/tcp or /proc/net/tcp6 cannot be read: denied",
            _ => throw new ArgumentOutOfRangeException(nameof(look)),
        };
    }

    private static Look Named(string look) => Enum.Parse<Look>(look);

    private static Uri UrlOf(int port) => new("http://127.0.0.1:" + Port(port));

    private static ListenerIdentity Identity => ListenerIdentity.Cgroup(Cgroup);

    /// <summary>
    /// One GET /api/info through the probe's own handler (its connect timeout <paramref name="connect"/>, the call's
    /// limit <paramref name="call"/>), over <paramref name="proc"/>: the answer, or the exception it ended with; and the
    /// request's <see cref="ListenerCheck.LastFinding"/>.
    /// </summary>
    private static async Task<(V2Call.Answer? Answer, Exception? Failure, ListenerCheck.LastFinding Last)> CallAsync(Uri url, ScriptedProc proc, TimeSpan? connect = null,
                                                                                                                     TimeSpan? call = null)
    {
        CancellationToken caller = TestContext.Current.CancellationToken;
        TimeSpan limit = call ?? _bound;
        using SocketsHttpHandler handler = ServerProbe.DirectHandler(url, Identity, proc, connect ?? _bound);
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
        using HttpRequestMessage request = V2Call.Request(HttpMethod.Get, url, "/api/info", Password, body: null);
        Assert.True(request.Options.TryGetValue(ListenerCheck.LastFinding.Key, out ListenerCheck.LastFinding? last));
        using CancellationTokenSource timed = CancellationTokenSource.CreateLinkedTokenSource(caller);
        timed.CancelAfter(limit);
        try
        {
            V2Call.Answer answer = await V2Call.SendAsync(client, request, "down", prefix: string.Empty, limit, 1024, timed.Token, caller);
            return (answer, null, last);
        }
        catch (Exception ex) when (ex is LaunchException or OperationCanceledException)
        {
            return (null, ex, last);
        }
    }

    private static LaunchRefusedException Refused(Exception? failure, Uri url, string why, bool transient)
    {
        LaunchRefusedException ex = Assert.IsType<LaunchRefusedException>(failure);
        Assert.Equal(LaunchRefused.ServerDown, ex.ExitCode);
        Assert.Equal("cannot verify the process listening on " + ServerProbe.Shown(url) + ": " + why, ex.Message);
        Assert.Equal(why, ex.Detail);
        Assert.Equal(transient, ex.Transient);
        Assert.DoesNotContain(Password, ex.Message, StringComparison.Ordinal);
        return ex;
    }

    // ---- a transient finding, then a pass on the new connection ----

    public static TheoryData<string> TransientLooks() =>
        [nameof(Look.NoListener), nameof(Look.TwoListeners), nameof(Look.TwoEstablished), nameof(Look.NoEstablished), nameof(Look.SynRecv), nameof(Look.Inode0), nameof(Look.NotHeld)];

    /// <summary>
    /// One row per transient branch: the first connection's check refuses on it, the whole check runs once more on a
    /// second connection, which passes and carries the request; that connection's holders are recorded and no finding
    /// is left. (The retryable rows wait out the first check's 5 s window.)
    /// </summary>
    [Theory]
    [MemberData(nameof(TransientLooks))]
    public async Task A_transient_finding_is_checked_once_more_on_a_new_connection_whose_pass_carries_the_requestAsync(string first)
    {
        SkipUnlessLinux();
        await using LoopbackServer server = new();
        ScriptedProc proc = new(server.Port, n => n is 1 ? Named(first) : Look.Pass);

        (V2Call.Answer? answer, Exception? failure, ListenerCheck.LastFinding last) = await CallAsync(UrlOf(server.Port), proc);

        Assert.Null(failure);
        Assert.Equal(HttpStatusCode.OK, answer!.Status);
        Assert.Equal(Body, Encoding.UTF8.GetString(answer.Body!));
        proc.AssertClean();
        Assert.Equal(2, proc.Connections);
        Assert.NotEqual(proc.ClientPort(1), proc.ClientPort(2));
        Assert.Equal([HolderBase + 2], last.Holders);
        Assert.Null(last.Text);

        // The request went out on the second connection only: the first one, accepted first, read no byte.
        IReadOnlyList<int> received = await server.ReceivedAsync(2);
        Assert.Equal(0, received[0]);
        Assert.True(received[1] > 0);
    }

    // ---- refused on the second connection ----

    public static TheoryData<string, string> TransientTwice()
    {
        return new()
        {
            { nameof(Look.TwoListeners), nameof(Look.NoListener) },
            { nameof(Look.NotHeld), nameof(Look.TwoEstablished) },
            { nameof(Look.NoListener), nameof(Look.NoListener) },
            { nameof(Look.SynRecv), nameof(Look.TwoListeners) },
        };
    }

    [Theory]
    [MemberData(nameof(TransientTwice))]
    public async Task Transient_twice_is_refused_as_transient_naming_both_reasons_and_no_third_connection_is_madeAsync(string first, string second)
    {
        SkipUnlessLinux();
        await using LoopbackServer server = new();
        ScriptedProc proc = new(server.Port, n => Named(n is 1 ? first : second));
        Uri url = UrlOf(server.Port);

        (_, Exception? failure, ListenerCheck.LastFinding last) = await CallAsync(url, proc);

        proc.AssertClean();
        Assert.Equal(2, proc.Connections);
        string why = Reason(Named(first), 1, proc.ClientPort(1), server.Port) + Again + Reason(Named(second), 2, proc.ClientPort(2), server.Port);
        _ = Refused(failure, url, why, transient: true);
        Assert.Null(last.Holders);
        Assert.Equal([0, 0], await server.ReceivedAsync(2));
    }

    public static TheoryData<string> DefinitiveLooks() =>
        [nameof(Look.OtherUidListener), nameof(Look.OtherUidServer), nameof(Look.Garbled), nameof(Look.Unreadable), nameof(Look.Denied)];

    /// <summary>
    /// A transient finding, then a definitive one on the new connection: refused, not transient, both reasons named, and
    /// no third connection (two checks, one round each).
    /// </summary>
    [Theory]
    [MemberData(nameof(DefinitiveLooks))]
    public async Task Transient_then_definitive_is_refused_as_definitive_after_two_connectionsAsync(string second)
    {
        SkipUnlessLinux();
        await using LoopbackServer server = new();
        ScriptedProc proc = new(server.Port, n => n is 1 ? Look.TwoListeners : Named(second));
        Uri url = UrlOf(server.Port);

        (_, Exception? failure, ListenerCheck.LastFinding last) = await CallAsync(url, proc);

        proc.AssertClean();
        Assert.Equal(2, proc.Connections);
        Assert.Equal(2, proc.Rounds);
        string why = Reason(Look.TwoListeners, 1, proc.ClientPort(1), server.Port) + Again + Reason(Named(second), 2, proc.ClientPort(2), server.Port);
        _ = Refused(failure, url, why, transient: false);
        Assert.Null(last.Holders);
    }

    /// <summary>
    /// One row per definitive branch reachable through the /proc seam: refused at once with its reason alone, one
    /// connection, one round, no byte sent. (Not Linux and a socket without a local endpoint cannot be made through it.)
    /// </summary>
    [Theory]
    [MemberData(nameof(DefinitiveLooks))]
    public async Task A_definitive_finding_first_is_refused_on_one_connection_without_a_retryAsync(string first)
    {
        SkipUnlessLinux();
        await using LoopbackServer server = new();
        ScriptedProc proc = new(server.Port, _ => Named(first));
        Uri url = UrlOf(server.Port);

        (_, Exception? failure, ListenerCheck.LastFinding last) = await CallAsync(url, proc);

        proc.AssertClean();
        Assert.Equal(1, proc.Connections);
        Assert.Equal(1, proc.Rounds);
        _ = Refused(failure, url, Reason(Named(first), 1, proc.ClientPort(1), server.Port), transient: false);
        Assert.Null(last.Holders);
        Assert.Null(last.Text);
        Assert.Equal([0], await server.ReceivedAsync(1));
    }

    // ---- the deadline and the caller ----

    /// <summary>
    /// The connect timeout (the deadline the check runs under) is 8 s: the first check waits out its 5 s window on
    /// SYN_RECV and refuses (transient), the second shows SYN_RECV again. Had the second check a deadline of its own,
    /// it would wait out its own 5 s window and refuse; under the shared deadline it is cut at 8 s, which is the call's
    /// "no answer", naming the first reason and the second check's pending finding. The outcome, not a measured
    /// duration, shows that the wait is not longer than the single deadline (the margins are 3 s and 2 s).
    /// </summary>
    [Fact]
    public async Task A_deadline_during_the_second_check_ends_as_no_answer_naming_both_reasons_within_the_one_deadlineAsync()
    {
        SkipUnlessLinux();
        await using LoopbackServer server = new();
        ScriptedProc proc = new(server.Port, _ => Look.SynRecv);
        long start = Stopwatch.GetTimestamp();

        (_, Exception? failure, ListenerCheck.LastFinding last) = await CallAsync(UrlOf(server.Port), proc, connect: TimeSpan.FromSeconds(8));

        Assert.True(Stopwatch.GetElapsedTime(start) >= ListenerCheck.RetryWindow);
        proc.AssertClean();
        Assert.Equal(2, proc.Connections);
        string both = Reason(Look.SynRecv, 1, proc.ClientPort(1), server.Port) + Again + Reason(Look.SynRecv, 2, proc.ClientPort(2), server.Port);
        LaunchRefusedException ex = Assert.IsType<LaunchRefusedException>(failure);
        Assert.Equal(LaunchRefused.ServerDown, ex.ExitCode);
        Assert.Equal("down", ex.Message);
        Assert.Equal("no answer within 30 s; the listener check had not passed: " + both, ex.Detail);
        Assert.False(ex.Transient);
        Assert.Equal(both, last.Text);
        Assert.Null(last.Holders);
    }

    private static readonly MethodInfo _connectVerified = typeof(ServerProbe).GetMethod("ConnectVerifiedAsync", BindingFlags.NonPublic | BindingFlags.Static)
                                                          ?? throw new InvalidOperationException("ServerProbe.ConnectVerifiedAsync is not there");

    /// <summary>
    /// The connect step itself (<c>ServerProbe.ConnectVerifiedAsync</c>, by reflection) under the caller's token alone.
    /// </summary>
    private static async Task<Stream> ConnectVerifiedAsync(int port, ScriptedProc proc, ListenerCheck.LastFinding last, CancellationToken token)
    {
        IPEndPoint endpoint = new(IPAddress.Loopback, port);
        ValueTask<Stream> connect = (ValueTask<Stream>)_connectVerified.Invoke(null, [endpoint, Identity, UrlOf(port), proc, last, token])!;
        return await connect;
    }

    /// <summary>
    /// The caller cancels during the first check (SYN_RECV pending, its second round): the cancellation surfaces as
    /// <see cref="ListenerCheckCanceledException"/> with the caller's token, nothing is retried (one connection), /proc is
    /// not read after it, and the finding is left for the caller's "no answer".
    /// </summary>
    [Fact]
    public async Task A_cancellation_by_the_caller_is_not_retried_and_surfacesAsync()
    {
        SkipUnlessLinux();
        await using LoopbackServer server = new();
        using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.CancelAfter(_bound);
        ScriptedProc proc = new(server.Port, _ => Look.SynRecv)
        {
            Watched = cts.Token,
            AfterRound = round =>
            {
                if (round is not 2)
                {
                    return;
                }

                cts.Cancel();
            },
        };
        ListenerCheck.LastFinding last = new();

        ListenerCheckCanceledException ex = await Assert.ThrowsAsync<ListenerCheckCanceledException>(async () => await ConnectVerifiedAsync(server.Port, proc, last, cts.Token));

        Assert.Equal(cts.Token, ex.CancellationToken);
        string synRecv = Reason(Look.SynRecv, 1, proc.ClientPort(1), server.Port);
        Assert.Equal(synRecv, ex.Finding);
        proc.AssertClean();
        Assert.Equal(1, proc.Connections);
        Assert.Equal(2, proc.Rounds);
        Assert.Equal(0, proc.ReadsAfterCancel);
        Assert.Equal(synRecv, last.Text);
        Assert.Null(last.Holders);
    }

    /// <summary>
    /// The caller cancels right after the first check refused on a transient finding (the second connection's first
    /// round): no third connection, the cancellation surfaces, and the finding left names the first reason and the
    /// second check's pending one.
    /// </summary>
    [Fact]
    public async Task A_cancellation_by_the_caller_during_the_second_check_surfaces_naming_both_findingsAsync()
    {
        SkipUnlessLinux();
        await using LoopbackServer server = new();
        using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.CancelAfter(_bound);
        ScriptedProc proc = new(server.Port, n => n is 1 ? Look.TwoListeners : Look.SynRecv)
        {
            Watched = cts.Token,
            AfterRound = round =>
            {
                if (round is not 2)
                {
                    return;
                }

                cts.Cancel();
            },
        };
        ListenerCheck.LastFinding last = new();

        ListenerCheckCanceledException ex = await Assert.ThrowsAsync<ListenerCheckCanceledException>(async () => await ConnectVerifiedAsync(server.Port, proc, last, cts.Token));

        Assert.Equal(cts.Token, ex.CancellationToken);
        proc.AssertClean();
        Assert.Equal(2, proc.Connections);
        Assert.Equal(0, proc.ReadsAfterCancel);
        Assert.Equal(Reason(Look.SynRecv, 2, proc.ClientPort(2), server.Port), ex.Finding);
        Assert.Equal(Reason(Look.TwoListeners, 1, proc.ClientPort(1), server.Port) + Again + ex.Finding, last.Text);
    }

    // ---- LaunchRefusedException: Unverified, Again, Shown ----

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Unverified_holds_the_reason_in_the_message_and_the_detail_and_Again_keeps_the_class(bool transient)
    {
        LaunchRefusedException ex = LaunchRefusedException.Unverified(new Uri("http://127.0.0.1:4096/x"), "the reason", transient);
        LaunchRefusedException again = ex.Again();

        Assert.Equal(LaunchRefused.ServerDown, ex.ExitCode);
        Assert.Equal("cannot verify the process listening on http://127.0.0.1:4096: the reason", ex.Message);
        Assert.Equal("the reason", ex.Detail);
        Assert.Equal(transient, ex.Transient);
        Assert.Equal(ex.Message, ex.Shown);
        Assert.NotSame(ex, again);
        Assert.Equal((ex.ExitCode, ex.Message, ex.Detail, ex.Transient), (again.ExitCode, again.Message, again.Detail, again.Transient));
        Assert.False(new LaunchRefusedException(LaunchRefused.ServerDown, "down", "why").Transient);
    }

    [Fact]
    public void Shown_adds_the_detail_only_when_the_message_does_not_hold_it()
    {
        Assert.Equal("down (why)", new LaunchRefusedException(LaunchRefused.ServerDown, "down", "why").Shown);
        Assert.Equal("down", new LaunchRefusedException(LaunchRefused.ServerDown, "down").Shown);
        Assert.Equal("down", new LaunchRefusedException(LaunchRefused.ServerDown, "down", string.Empty).Shown);
        Assert.Equal("it is down here", new LaunchRefusedException(LaunchRefused.ServerDown, "it is down here", "down").Shown);
        Assert.Equal("plain", new LaunchException("plain").Shown);
        Assert.Equal("down (why)", LaunchException.ShownOf(new LaunchRefusedException(LaunchRefused.ServerDown, "down", "why")));
        Assert.Equal("io", LaunchException.ShownOf(new IOException("io")));
        _ = Assert.Throws<ArgumentNullException>(() => LaunchException.ShownOf(null!));
    }

    // ---- the server and the /proc script ----

    /// <summary>
    /// A loopback listener of this process: it takes its connections in order, one at a time, reads each to the end of
    /// a request head (or to its end), answers a head 200 with <see cref="Body"/>, and records the bytes each read.
    /// </summary>
    private sealed class LoopbackServer : IAsyncDisposable
    {
        private readonly Socket _listener = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        private readonly CancellationTokenSource _stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        private readonly List<int> _received = [];
        private readonly Task _loop;

        public LoopbackServer()
        {
            _listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            _listener.Listen(8);
            Port = ((IPEndPoint)_listener.LocalEndPoint!).Port;
            _loop = ServeAsync();
        }

        public int Port { get; }

        /// <summary>
        /// The bytes each of the first <paramref name="count"/> connections read, in the order they were taken, once that
        /// many were read to their end (bounded: 30 s).
        /// </summary>
        public async Task<IReadOnlyList<int>> ReceivedAsync(int count)
        {
            Stopwatch waited = Stopwatch.StartNew();
            while (true)
            {
                lock (_received)
                {
                    if (_received.Count >= count)
                    {
                        return [.. _received.Take(count)];
                    }
                }

                Assert.True(waited.Elapsed < _bound, "the listener took fewer than " + count.ToString(CultureInfo.InvariantCulture) + " connections within 30 s");
                await Task.Delay(TimeSpan.FromMilliseconds(10), TimeProvider.System, TestContext.Current.CancellationToken);
            }
        }

        private async Task ServeAsync()
        {
            try
            {
                while (true)
                {
                    using Socket accepted = await _listener.AcceptAsync(_stop.Token);
                    int read = await ServeOneAsync(accepted);
                    lock (_received)
                    {
                        _received.Add(read);
                    }
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                // The test is over.
            }
        }

        private async Task<int> ServeOneAsync(Socket accepted)
        {
            using CancellationTokenSource read = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            read.CancelAfter(_bound);
            byte[] buffer = new byte[16 * 1024];
            int total = 0;

            // A connection the check closed ends with its FIN (no byte was read from it, so no reset): a socket error
            // here ends the server, and the test's wait for the connections fails.
            while (total < buffer.Length && !Encoding.ASCII.GetString(buffer, 0, total).Contains("\r\n\r\n", StringComparison.Ordinal))
            {
                int n = await accepted.ReceiveAsync(buffer.AsMemory(total), SocketFlags.None, read.Token);
                if (n is 0)
                {
                    return total;
                }

                total += n;
            }

            byte[] body = Encoding.UTF8.GetBytes(Body);
            string head = "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: " + body.Length.ToString(CultureInfo.InvariantCulture) + "\r\nConnection: close\r\n\r\n";
            _ = await accepted.SendAsync((byte[])[.. Encoding.ASCII.GetBytes(head), .. body], SocketFlags.None, read.Token);
            accepted.Shutdown(SocketShutdown.Both);
            return total;
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _listener.Dispose();
            await _loop.WaitAsync(_bound, TimeProvider.System, CancellationToken.None);
            _stop.Dispose();
        }
    }

    /// <summary>
    /// The /proc seam as a script. Each round (tcp, then tcp6) finds the connection under check by its client port: the
    /// one ESTABLISHED socket of this host from 127.0.0.1 to the listener's port in the real /proc/net/tcp (a connection
    /// the check closed is in FIN_WAIT by then). The connections are numbered in the order they are first seen, and the
    /// tables are written from <paramref name="script"/>'s look for that number: the listener (inode 111), the server
    /// side of the connection (inode <see cref="InodeOf"/>), all of uid <see cref="Euid"/>. The one holder is the fake
    /// process <see cref="HolderBase"/> + the number, in <see cref="Cgroup"/>, holding the server side's inode unless the
    /// look is <see cref="Look.NotHeld"/>.
    /// </summary>
    private sealed class ScriptedProc(int port, Func<int, Look> script) : IListenerProc
    {
        private readonly string _port = port.ToString("X4", CultureInfo.InvariantCulture);
        private readonly List<int> _clients = [];
        private readonly List<string> _errors = [];
        private string _tcp6 = Tcp6Header + "\n";
        private int _current;
        private Look _look;

        public uint EffectiveUid => Euid;

        public Action<int>? AfterRound { get; init; }

        public CancellationToken Watched { get; init; }

        /// <summary>
        /// The rounds started (a round reads tcp, then tcp6).
        /// </summary>
        public int Rounds { get; private set; }

        /// <summary>
        /// The rounds that started after <see cref="Watched"/> was cancelled.
        /// </summary>
        public int ReadsAfterCancel { get; private set; }

        /// <summary>
        /// The connections checked (distinct client ports).
        /// </summary>
        public int Connections => _clients.Count;

        public static ulong InodeOf(int n) => 5000UL + (ulong)n;

        public int ClientPort(int n) => _clients[n - 1];

        public void AssertClean() => Assert.Empty(_errors);

        public string ReadNetTcp(bool ipv6)
        {
            if (ipv6)
            {
                AfterRound?.Invoke(Rounds);
                return _tcp6;
            }

            // A round starts with the tcp read (an unreadable /proc throws there, and still counts).
            Rounds++;
            ReadsAfterCancel += Watched.IsCancellationRequested ? 1 : 0;
            int? client = ClientNow();
            if (client is null)
            {
                return "garbage";
            }

            int n = _clients.IndexOf(client.Value) + 1;
            if (n is 0)
            {
                _clients.Add(client.Value);
                n = _clients.Count;
            }

            _current = n;
            _look = script(n);
            return Tables(_look, n, client.Value);
        }

        public IEnumerable<int> Pids() => [HolderBase + _current];

        public string? ReadCgroup(int pid) => "0::" + Cgroup + "\n";

        public IReadOnlyList<string> FdTargets(int pid) =>
            pid == HolderBase + _current && _look is not Look.NotHeld ? ["pipe:[9]", "socket:[" + InodeOf(_current).ToString(CultureInfo.InvariantCulture) + "]"] : [];

        /// <summary>
        /// The client port of the one live connection to the listener; a read of the real table can leave a socket out
        /// while the table changes, so it is read again (20 times at most) before the script records an error.
        /// </summary>
        private int? ClientNow()
        {
            for (int attempt = 0; attempt < 20; attempt++)
            {
                IEnumerable<int> ports = RealListenerProc.Instance.ReadNetTcp(ipv6: false).Split('\n').Select(l => l.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                    .Where(f => f.Length > 3 && f[2] == "0100007F:" + _port && f[3] is "01" && f[1].StartsWith("0100007F:", StringComparison.Ordinal))
                    .Select(f => int.Parse(f[1][9..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture));
                List<int> live = [.. ports.Distinct()];
                if (live.Count is 1)
                {
                    return live[0];
                }

                if (live.Count > 1)
                {
                    _errors.Add("more than one live connection to the listener: " + string.Join(", ", live));
                    return null;
                }
            }

            _errors.Add("no live connection to the listener in /proc/net/tcp");
            return null;
        }

        private string Tables(Look look, int n, int client)
        {
            string server = "0100007F:" + _port;
            string from = "0100007F:" + client.ToString("X4", CultureInfo.InvariantCulture);
            string listening = Line(0, server, "00000000:0000", "0A", Euid, 111);
            string established = Line(1, server, from, "01", Euid, InodeOf(n));
            // Two established entries: the second one is the IPv4-mapped form in tcp6, with an inode of its own.
            _tcp6 = Tcp6Header + "\n" + (look is Look.TwoEstablished
                ? Line(0, "0000000000000000FFFF00000100007F:" + _port, "0000000000000000FFFF0000" + from, "01", Euid, InodeOf(n) + 100) + "\n"
                : string.Empty);
            string[] lines = look switch
            {
                Look.Pass or Look.NotHeld or Look.TwoEstablished => [listening, established],
                Look.NoListener => [established],
                Look.TwoListeners => [listening, Line(2, "00000000:" + _port, "00000000:0000", "0A", Euid, 112), established],
                Look.NoEstablished => [listening],
                Look.SynRecv => [listening, Line(1, server, from, "03", Euid, 0)],
                Look.Inode0 => [listening, Line(1, server, from, "01", Euid, 0)],
                Look.OtherUidListener => [Line(0, server, "00000000:0000", "0A", 0, 111), established],
                Look.OtherUidServer => [listening, Line(1, server, from, "01", 1001, InodeOf(n))],
                Look.Garbled => ["garbage"],
                Look.Unreadable => throw new IOException("gone"),
                Look.Denied => throw new UnauthorizedAccessException("denied"),
                _ => throw new ArgumentOutOfRangeException(nameof(look)),
            };

            return look is Look.Garbled ? "garbage" : string.Join('\n', [TcpHeader, .. lines]) + "\n";
        }

        private static string Line(int sl, string local, string remote, string state, uint uid, ulong inode)
        {
            return "   " + sl.ToString(CultureInfo.InvariantCulture) + ": " + local + " " + remote + " " + state + " 00000000:00000000 00:00000000 00000000  "
                   + uid.ToString(CultureInfo.InvariantCulture) + "        0 " + inode.ToString(CultureInfo.InvariantCulture) + " 1 0000000000000000 100 0 0 10 0";
        }
    }
}
