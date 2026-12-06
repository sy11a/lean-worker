using System.Diagnostics;
using System.Globalization;
using System.Net;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// Deferred accept (opencode 2.4.2 listens with TCP_DEFER_ACCEPT): the server side of the connection stays in SYN_RECV
/// (03) until the server's SYN-ACK is retransmitted. <see cref="ListenerCheck.Examine"/> gives exactly one SYN_RECV entry
/// of the exact reversed 4-tuple (IPv4-mapped forms in tcp6 too) a retryable reason of its own, never accepts a SYN_RECV
/// entry or the listener's inode in place of the ESTABLISHED one; <see cref="ListenerCheck.VerifyAsync"/> over a fake
/// /proc waits it out within <see cref="ListenerCheck.RetryWindow"/>, and a caller's cancellation while a finding is
/// pending is a <see cref="ListenerCheckCanceledException"/> carrying the token and the finding, with no /proc read after
/// it (with nothing pending, a plain <see cref="OperationCanceledException"/>).
/// </summary>
public sealed class ListenerCheckDeferredAcceptTests
{
    private const uint Euid = 1000;
    private const int Holder = 11;

    private const string TcpHeader = "  sl  local_address rem_address   st tx_queue rx_queue tr tm->when retrnsmt   uid  timeout inode";
    private const string Tcp6Header = "  sl  local_address                         remote_address                        st tx_queue rx_queue tr tm->when retrnsmt   uid  timeout inode";

    // 127.0.0.1:8080, 127.0.0.1:40000 (and :40001), 0.0.0.0:0, and their tcp6 forms ([::], [::ffff:127.0.0.1]).
    private const string Server4 = "0100007F:1F90";
    private const string Client4 = "0100007F:9C40";
    private const string OtherClient4 = "0100007F:9C41";
    private const string Any4 = "00000000:0000";
    private const string Wild6 = "00000000000000000000000000000000:1F90";
    private const string Any6 = "00000000000000000000000000000000:0000";
    private const string MappedServer6 = "0000000000000000FFFF00000100007F:1F90";
    private const string MappedClient6 = "0000000000000000FFFF00000100007F:9C40";

    private const string Connection = "this connection (127.0.0.1:40000 to 127.0.0.1:8080)";
    private const string Deferred = "the server side of " + Connection + " is still in SYN_RECV (deferred accept): the handshake is not complete on the server";
    private const string NoEstablished = "no established socket for the server side of " + Connection + " is in /proc/net/tcp or /proc/net/tcp6";

    private static readonly IPEndPoint _server = new(IPAddress.Loopback, 8080);
    private static readonly IPEndPoint _client = new(IPAddress.Loopback, 40000);
    private static readonly Uri _url = new("http://127.0.0.1:8080");
    private static readonly string[] _holds222 = ["/dev/null", "socket:[111]", "socket:[222]"];

    private static string Line(int sl, string local, string remote, string state, ulong inode)
    {
        return "   " + sl.ToString(CultureInfo.InvariantCulture) + ": " + local + " " + remote + " " + state + " 00000000:00000000 00:00000000 00000000  "
               + Euid.ToString(CultureInfo.InvariantCulture) + "        0 " + inode.ToString(CultureInfo.InvariantCulture) + " 1 0000000000000000 100 0 0 10 0";
    }

    private static string Tcp(params string[] lines) => string.Join('\n', [TcpHeader, .. lines]) + "\n";

    private static string Tcp6(params string[] lines) => string.Join('\n', [Tcp6Header, .. lines]) + "\n";

    private static string Listening() => Line(0, Server4, Any4, "0A", 111);

    private static string Established() => Line(1, Server4, Client4, "01", 222);

    private static string SynRecv(int sl = 2, string remote = Client4, ulong inode = 0) => Line(sl, Server4, remote, "03", inode);

    private static ServerSocketFinding Examine(string tcp, string tcp6) => ListenerCheck.Examine(tcp, tcp6, _server, _client, Euid);

    private static void AssertRefused(ServerSocketFinding finding, string why)
    {
        Assert.Equal(why, finding.Refusal);
        Assert.True(finding.Retryable);
        Assert.True(finding.Transient);
        Assert.Equal(0UL, finding.Inode);
    }

    // ---- Examine ----

    public static TheoryData<string, string> OneSynRecv()
    {
        return new()
        {
            // The plain IPv4 entry; one with an inode (still never accepted); the IPv4-mapped forms in tcp6 under a
            // dual-mode [::] listener; the mapped SYN_RECV beside an IPv4 listener.
            { Tcp(Listening(), SynRecv()), Tcp6() },
            { Tcp(Listening(), SynRecv(inode: 999)), Tcp6() },
            { Tcp(), Tcp6(Line(0, Wild6, Any6, "0A", 111), Line(1, MappedServer6, MappedClient6, "03", 0)) },
            { Tcp(Listening()), Tcp6(Line(0, MappedServer6, MappedClient6, "03", 0)) },
        };
    }

    [Theory]
    [MemberData(nameof(OneSynRecv))]
    public void Exactly_one_SYN_RECV_entry_of_this_connection_is_deferred_accept_and_retryable(string tcp, string tcp6) =>
        AssertRefused(Examine(tcp, tcp6), Deferred);

    public static TheoryData<string, string> NotOneSynRecvOfThisConnection()
    {
        return new()
        {
            // SYN_RECV for another client port; two SYN_RECV entries (in tcp, or one in tcp and one mapped in tcp6).
            { Tcp(Listening(), SynRecv(remote: OtherClient4)), Tcp6() },
            { Tcp(Listening(), SynRecv(), SynRecv(sl: 3)), Tcp6() },
            { Tcp(Listening(), SynRecv()), Tcp6(Line(0, MappedServer6, MappedClient6, "03", 0)) },
        };
    }

    [Theory]
    [MemberData(nameof(NotOneSynRecvOfThisConnection))]
    public void A_SYN_RECV_entry_of_another_connection_or_two_of_them_is_no_established_socket(string tcp, string tcp6) =>
        AssertRefused(Examine(tcp, tcp6), NoEstablished);

    [Theory]
    [InlineData(0UL)]
    [InlineData(999UL)]
    public void SYN_RECV_beside_the_established_entry_goes_on_with_the_established_one(ulong synInode)
    {
        ServerSocketFinding before = Examine(Tcp(Listening(), SynRecv(inode: synInode), Established()), Tcp6());
        ServerSocketFinding after = Examine(Tcp(Listening(), Established(), SynRecv(inode: synInode)), Tcp6());

        Assert.Equal(ServerSocketFinding.Found(222), before);
        Assert.Equal(ServerSocketFinding.Found(222), after);
    }

    [Fact]
    public void The_listeners_inode_alone_is_never_accepted()
    {
        // Only the LISTEN entry (and our own side): its inode 111 is not the server side of this connection.
        AssertRefused(Examine(Tcp(Listening(), Line(2, Client4, Server4, "01", 333)), Tcp6()), NoEstablished);
        AssertRefused(Examine(Tcp(Listening(), Line(2, Client4, Server4, "02", 333)), Tcp6()), NoEstablished);
    }

    // ---- VerifyAsync over the fake /proc ----

    /// <summary>
    /// The check's exit-8 refusal "cannot verify the process listening on &lt;url&gt;: &lt;why&gt;" (#332), transient;
    /// the wait for it is bounded by <paramref name="bound"/> (a check that never ends fails the test, not the run).
    /// </summary>
    private static async Task<LaunchRefusedException> CannotVerifyAsync(FakeProc proc, string why, TimeSpan bound)
    {
        LaunchRefusedException ex = await Assert.ThrowsAsync<LaunchRefusedException>(async () =>
            await ListenerCheck.VerifyAsync(_server, _client, ListenerIdentity.Process(Holder), _url, proc, TestContext.Current.CancellationToken)
                .WaitAsync(bound, TimeProvider.System, TestContext.Current.CancellationToken));
        Assert.Equal(LaunchRefused.ServerDown, ex.ExitCode);
        Assert.Equal("cannot verify the process listening on http://127.0.0.1:8080: " + why, ex.Message);
        Assert.Equal(why, ex.Detail);
        Assert.True(ex.Transient);
        return ex;
    }

    [Fact]
    public async Task Verify_waits_out_SYN_RECV_and_passes_once_the_connection_is_established_and_heldAsync()
    {
        FakeProc proc = new(_holds222)
        {
            Tables = [(Tcp(Listening(), SynRecv()), Tcp6()), (Tcp(Listening(), SynRecv()), Tcp6()), (Tcp(Listening(), Established()), Tcp6())],
        };

        await ListenerCheck.VerifyAsync(_server, _client, ListenerIdentity.Process(Holder), _url, proc, TestContext.Current.CancellationToken);

        Assert.Equal(3, proc.TcpReads);
        Assert.Equal(1, proc.FdReads);
    }

    /// <summary>
    /// The pauses run on the system clock (no seam), so this takes the whole window: about 5 s. That the check stops at
    /// the window's end is read from the fake's own stamps, not from a bound on the run's duration (#237: a loaded host
    /// once stretched the pauses past such a bound): the check refuses on the first read that ends past the window, so
    /// at most one read starts at or after the window's end, counted from the first read (which comes after the check's
    /// own start, so the count can only be lower than from that start). The wait itself is bounded generously.
    /// </summary>
    [Fact]
    public async Task Verify_refuses_SYN_RECV_that_lasts_the_whole_window_with_the_deferred_accept_reasonAsync()
    {
        FakeProc proc = new(_holds222) { Tables = [(Tcp(Listening(), SynRecv()), Tcp6())] };
        long start = Stopwatch.GetTimestamp();

        LaunchRefusedException ex = await CannotVerifyAsync(proc, Deferred, ListenerCheck.RetryWindow + TimeSpan.FromSeconds(60));

        TimeSpan took = Stopwatch.GetElapsedTime(start);
        Assert.Equal(Deferred, ex.Detail);
        Assert.Equal(TimeSpan.FromSeconds(5), ListenerCheck.RetryWindow);
        string shown = "refused after " + took.ToString("c", CultureInfo.InvariantCulture) + "; reads at "
                       + string.Join(", ", proc.ReadsFromFirst().Select(t => t.TotalMilliseconds.ToString("0", CultureInfo.InvariantCulture) + " ms"));
        Assert.True(took >= ListenerCheck.RetryWindow, shown);
        Assert.False(proc.ReadsFromFirst().Where(t => t >= ListenerCheck.RetryWindow).Skip(1).Any(), shown);
        Assert.True(proc.TcpReads > 5, shown);
        Assert.Equal(0, proc.FdReads);
    }

    /// <summary>
    /// Cancelled inside the second read (SYN_RECV): the finding is pending, the pause throws at once, and /proc is not
    /// read again.
    /// </summary>
    [Fact]
    public async Task A_cancellation_while_SYN_RECV_is_pending_carries_the_token_and_the_findingAsync()
    {
        using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        FakeProc proc = new(_holds222)
        {
            Tables = [(Tcp(Listening(), SynRecv()), Tcp6())],
            Watched = cts.Token,
            AfterRead = round =>
            {
                if (round is not 2)
                {
                    return;
                }

                cts.Cancel();
            },
        };

        ListenerCheckCanceledException ex = await Assert.ThrowsAsync<ListenerCheckCanceledException>(async () =>
            await ListenerCheck.VerifyAsync(_server, _client, ListenerIdentity.Process(Holder), _url, proc, cts.Token));

        _ = Assert.IsType<OperationCanceledException>(ex, exactMatch: false);
        Assert.Equal(cts.Token, ex.CancellationToken);
        Assert.Equal(Deferred, ex.Finding);
        Assert.Equal("the listener check was cancelled; its last finding: " + Deferred, ex.Message);
        _ = Assert.IsType<OperationCanceledException>(ex.InnerException, exactMatch: false);
        Assert.Equal(2, proc.TcpReads);
        Assert.Equal(0, proc.ReadsAfterCancel);
    }

    /// <summary>
    /// Cancelled by a timer during the pauses: whenever it lands, no read starts after it.
    /// </summary>
    [Fact]
    public async Task A_timed_cancellation_during_the_pauses_reads_proc_no_moreAsync()
    {
        using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        FakeProc proc = new(_holds222) { Tables = [(Tcp(Listening(), SynRecv()), Tcp6())], Watched = cts.Token };
        cts.CancelAfter(TimeSpan.FromMilliseconds(300));

        ListenerCheckCanceledException ex = await Assert.ThrowsAsync<ListenerCheckCanceledException>(async () =>
            await ListenerCheck.VerifyAsync(_server, _client, ListenerIdentity.Process(Holder), _url, proc, cts.Token));

        Assert.Equal(cts.Token, ex.CancellationToken);
        Assert.Equal(Deferred, ex.Finding);
        Assert.True(proc.TcpReads >= 1);
        Assert.Equal(0, proc.ReadsAfterCancel);
    }

    [Fact]
    public async Task A_cancellation_before_the_first_read_is_a_plain_cancellation_with_no_readAsync()
    {
        using CancellationTokenSource cts = new();
        await cts.CancelAsync();
        FakeProc proc = new(_holds222) { Tables = [(Tcp(Listening(), SynRecv()), Tcp6())], Watched = cts.Token };

        OperationCanceledException ex = await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await ListenerCheck.VerifyAsync(_server, _client, ListenerIdentity.Process(Holder), _url, proc, cts.Token));

        Assert.Equal(cts.Token, ex.CancellationToken);
        Assert.Equal(0, proc.TcpReads);
        Assert.Equal(0, proc.ReadsAfterCancel);
    }

    /// <summary>
    /// Cancelled inside the first read, which finds the established entry: no finding is pending, so the cancellation is
    /// plain, and the holder's descriptors are not read.
    /// </summary>
    [Fact]
    public async Task A_cancellation_with_no_finding_pending_is_a_plain_cancellation_before_the_holder_is_readAsync()
    {
        using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        FakeProc proc = new(_holds222)
        {
            Tables = [(Tcp(Listening(), Established()), Tcp6())],
            Watched = cts.Token,
            AfterRead = _ => cts.Cancel(),
        };

        OperationCanceledException ex = await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await ListenerCheck.VerifyAsync(_server, _client, ListenerIdentity.Process(Holder), _url, proc, cts.Token));

        Assert.Equal(cts.Token, ex.CancellationToken);
        Assert.Equal(1, proc.TcpReads);
        Assert.Equal(0, proc.FdReads);
        Assert.Equal(0, proc.ReadsAfterCancel);
    }

    /// <summary>
    /// A fake /proc: process <see cref="Holder"/> with <paramref name="fds"/>; the tcp texts in turn (the last one
    /// repeats). <see cref="AfterRead"/> runs after each round (both files read) with its number;
    /// <see cref="ReadsAfterCancel"/> counts the rounds and descriptor reads that start after <see cref="Watched"/> is
    /// cancelled.
    /// </summary>
    private sealed class FakeProc(string[] fds) : IListenerProc
    {
        private readonly List<long> _stamps = [];

        public uint EffectiveUid => Euid;

        public (string Tcp, string Tcp6)[] Tables { get; init; } = [];

        public Action<int>? AfterRead { get; init; }

        public CancellationToken Watched { get; init; }

        public int TcpReads { get; private set; }

        public int FdReads { get; private set; }

        public int ReadsAfterCancel { get; private set; }

        /// <summary>
        /// When each round started (its tcp read), from the first round's start.
        /// </summary>
        public IReadOnlyList<TimeSpan> ReadsFromFirst() => [.. _stamps.Select(s => Stopwatch.GetElapsedTime(_stamps[0], s))];

        public string ReadNetTcp(bool ipv6)
        {
            (string tcp, string tcp6) = Tables[Math.Min(TcpReads, Tables.Length - 1)];
            if (!ipv6)
            {
                _stamps.Add(Stopwatch.GetTimestamp());
                ReadsAfterCancel += Watched.IsCancellationRequested ? 1 : 0;
                return tcp;
            }

            TcpReads++;
            AfterRead?.Invoke(TcpReads);
            return tcp6;
        }

        public IEnumerable<int> Pids() => [Holder];

        public string? ReadCgroup(int pid) => null;

        public IReadOnlyList<string> FdTargets(int pid)
        {
            ReadsAfterCancel += Watched.IsCancellationRequested ? 1 : 0;
            FdReads++;
            return pid is Holder ? fds : [];
        }
    }
}
