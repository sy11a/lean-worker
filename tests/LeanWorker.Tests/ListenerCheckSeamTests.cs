using System.Diagnostics;
using System.Globalization;
using System.Net;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// Review M2a, M2b: the pure seams of the listener check, on text fixtures of /proc/net/tcp and /proc/net/tcp6 and a
/// fake /proc (no real socket, process or systemctl): <see cref="ProcNetTcp.Parse"/>, <see cref="ListenerCheck.Examine"/>
/// (the LISTEN entry, then the ESTABLISHED entry of this connection; retryable or not), <see cref="ListenerCheck.HeldBy"/>
/// and <see cref="ListenerCheck.CgroupOf"/> (the exact cgroup or below it, never a shared prefix),
/// <see cref="ListenerCheck.VerifyAsync"/> over the fake, and <see cref="UnitCgroup.Parse"/>.
/// </summary>
public sealed class ListenerCheckSeamTests
{
    private const uint Euid = 1000;
    private const string Unit = "/user.slice/user-1000.slice/user@1000.service/app.slice/lean-worker-opencode2.service";

    private const string TcpHeader = "  sl  local_address rem_address   st tx_queue rx_queue tr tm->when retrnsmt   uid  timeout inode";
    private const string Tcp6Header = "  sl  local_address                         remote_address                        st tx_queue rx_queue tr tm->when retrnsmt   uid  timeout inode";

    // 127.0.0.1:8080, 127.0.0.1:40000, 0.0.0.0:0 as /proc/net/tcp prints them (32-bit words in host byte order).
    private const string Server4 = "0100007F:1F90";
    private const string Client4 = "0100007F:9C40";
    private const string Any4 = "00000000:0000";
    private const string Wild4 = "00000000:1F90";

    // [::]:8080, [::]:0, [::ffff:127.0.0.1]:8080 and :40000, [::1]:8080 and :40000 as /proc/net/tcp6 prints them.
    private const string Wild6 = "00000000000000000000000000000000:1F90";
    private const string Any6 = "00000000000000000000000000000000:0000";
    private const string MappedServer6 = "0000000000000000FFFF00000100007F:1F90";
    private const string MappedClient6 = "0000000000000000FFFF00000100007F:9C40";
    private const string Server6 = "00000000000000000000000001000000:1F90";
    private const string Client6 = "00000000000000000000000001000000:9C40";

    private const string Connection = "this connection (127.0.0.1:40000 to 127.0.0.1:8080)";

    private static readonly IPEndPoint _server = new(IPAddress.Loopback, 8080);
    private static readonly IPEndPoint _client = new(IPAddress.Loopback, 40000);
    private static readonly IPEndPoint _server6 = new(IPAddress.IPv6Loopback, 8080);
    private static readonly IPEndPoint _client6 = new(IPAddress.IPv6Loopback, 40000);
    private static readonly Uri _url = new("http://127.0.0.1:8080");
    private static readonly string[] _holds222 = ["/dev/null", "pipe:[9]", "socket:[2220]", "socket:[222]"];

    private static string Line(int sl, string local, string remote, string state, uint uid, ulong inode)
    {
        return "   " + sl.ToString(CultureInfo.InvariantCulture) + ": " + local + " " + remote + " " + state + " 00000000:00000000 00:00000000 00000000  "
               + uid.ToString(CultureInfo.InvariantCulture) + "        0 " + inode.ToString(CultureInfo.InvariantCulture) + " 1 0000000000000000 100 0 0 10 0";
    }

    private static string Tcp(params string[] lines) => string.Join('\n', [TcpHeader, .. lines]) + "\n";

    private static string Tcp6(params string[] lines) => string.Join('\n', [Tcp6Header, .. lines]) + "\n";

    private static string Listening(uint uid = Euid, ulong inode = 111) => Line(0, Server4, Any4, "0A", uid, inode);

    private static string ServerSide(uint uid = Euid, ulong inode = 222) => Line(1, Server4, Client4, "01", uid, inode);

    /// <summary>
    /// Our own side of the connection (local: the client endpoint), which the check must not take for the server's.
    /// </summary>
    private static string ClientSide() => Line(2, Client4, Server4, "01", Euid, 333);

    private static ServerSocketFinding Examine(string tcp, string tcp6) => ListenerCheck.Examine(tcp, tcp6, _server, _client, Euid);

    /// <summary>
    /// A refusal: <paramref name="retryable"/> is whether this check reads /proc again for it, <paramref name="transient"/>
    /// whether a new connection is checked once more (#332; every retryable finding is transient).
    /// </summary>
    private static void AssertRefused(ServerSocketFinding finding, string why, bool retryable, bool transient)
    {
        Assert.Equal(why, finding.Refusal);
        Assert.Equal(retryable, finding.Retryable);
        Assert.Equal(transient, finding.Transient);
        Assert.Equal(0UL, finding.Inode);
    }

    // ---- ProcNetTcp.Parse ----

    [Fact]
    public void Parse_reads_the_kernels_tcp_lines()
    {
        List<ProcTcpEntry> entries = ProcNetTcp.Parse(Tcp(Listening(), ServerSide()), ipv6: false);

        ProcTcpEntry[] expected =
        [
            new(IPAddress.Loopback, 8080, IPAddress.Any, 0, "0A", Euid, 111),
            new(IPAddress.Loopback, 8080, IPAddress.Loopback, 40000, "01", Euid, 222),
        ];
        Assert.Equal(expected, entries);
    }

    [Fact]
    public void Parse_reads_tcp6_addresses_word_by_word_in_host_order()
    {
        List<ProcTcpEntry> entries = ProcNetTcp.Parse(Tcp6(Line(0, Wild6, Any6, "0a", Euid, 1), Line(1, Server6, Client6, "01", Euid, 2), Line(2, MappedServer6, MappedClient6, "01", Euid, 3)), ipv6: true);

        Assert.Equal(3, entries.Count);
        Assert.Equal(IPAddress.IPv6Any, entries[0].LocalAddress);
        Assert.Equal("0A", entries[0].State);
        Assert.Equal(IPAddress.IPv6Loopback, entries[1].LocalAddress);
        Assert.Equal(40000, entries[1].RemotePort);
        Assert.Equal(IPAddress.Parse("::ffff:127.0.0.1"), entries[2].LocalAddress);
        Assert.Equal(IPAddress.Parse("::ffff:127.0.0.1"), entries[2].RemoteAddress);
    }

    [Fact]
    public void Parse_of_the_header_alone_or_with_blank_lines_is_empty()
    {
        Assert.Empty(ProcNetTcp.Parse(TcpHeader, ipv6: false));
        Assert.Empty(ProcNetTcp.Parse(TcpHeader + "\n\n   \n", ipv6: false));
    }

    public static TheoryData<string, bool> Garbled()
    {
        return new()
        {
            // The header is missing (empty text; socket lines only; another header).
            { string.Empty, false },
            { Line(0, Server4, Any4, "0A", Euid, 111), false },
            { "  idx local remote\n" + Line(0, Server4, Any4, "0A", Euid, 111), false },
            // A short line.
            { TcpHeader + "\n   0: 0100007F:1F90 00000000:0000 0A 00000000:00000000 00:00000000 00000000  1000", false },
            // Bad hex: in the address, the port, the state.
            { Tcp(Line(0, "0100007G:1F90", Any4, "0A", Euid, 111)), false },
            { Tcp(Line(0, "0100007F:1FZ0", Any4, "0A", Euid, 111)), false },
            { Tcp(Line(0, Server4, Any4, "0X", Euid, 111)), false },
            // Wrong lengths: a short port, a 3-digit state, no port at all, an IPv4 address in tcp6, an IPv6 one in tcp.
            { Tcp(Line(0, "0100007F:F90", Any4, "0A", Euid, 111)), false },
            { Tcp(Line(0, Server4, Any4, "0A0", Euid, 111)), false },
            { Tcp(Line(0, "0100007F", Any4, "0A", Euid, 111)), false },
            { Tcp6(Line(0, Server4, Any4, "0A", Euid, 111)), true },
            { Tcp(Line(0, Wild6, Any6, "0A", Euid, 111)), false },
            // A uid or an inode that is not a decimal number in range.
            { Tcp(Line(0, Server4, Any4, "0A", Euid, 111).Replace("  1000 ", "  -1 ", StringComparison.Ordinal)), false },
            { Tcp(Line(0, Server4, Any4, "0A", Euid, 111).Replace("  1000 ", "  4294967296 ", StringComparison.Ordinal)), false },
            { Tcp(Line(0, Server4, Any4, "0A", Euid, 111).Replace(" 111 ", " 0x6F ", StringComparison.Ordinal)), false },
        };
    }

    [Theory]
    [MemberData(nameof(Garbled))]
    public void Parse_refuses_garbled_input(string text, bool ipv6) => Assert.Throws<FormatException>(() => ProcNetTcp.Parse(text, ipv6));

    // ---- ListenerCheck.Examine ----

    [Fact]
    public void The_server_side_of_this_connection_is_found_and_our_own_side_is_not_taken_for_it()
    {
        ServerSocketFinding finding = Examine(Tcp(Listening(), ServerSide(), ClientSide()), Tcp6());

        Assert.Equal(ServerSocketFinding.Found(222), finding);
        Assert.Null(finding.Refusal);
        Assert.False(finding.Retryable);
        Assert.False(finding.Transient);
    }

    [Fact]
    public void No_listen_entry_is_refused_for_good()
    {
        // Only ESTABLISHED entries, and listeners on another port, another address, or in another state.
        string tcp = Tcp(ServerSide(), ClientSide(), Line(3, "0100007F:1F91", Any4, "0A", Euid, 1), Line(4, "0200007F:1F90", Any4, "0A", Euid, 2), Line(5, Server4, Any4, "07", Euid, 3));

        // For good within this check; transient across connections (#332: a listing read in pieces can leave it out).
        AssertRefused(Examine(tcp, Tcp6()), "no listening socket for port 8080 is in /proc/net/tcp or /proc/net/tcp6", retryable: false, transient: true);
    }

    public static TheoryData<string, string> TwoListeners()
    {
        return new()
        {
            { Tcp(Listening(), Line(3, Server4, Any4, "0A", Euid, 112), ServerSide()), Tcp6() },
            { Tcp(Listening(), Line(3, Wild4, Any4, "0A", Euid, 112), ServerSide()), Tcp6() },
            { Tcp(Listening(), ServerSide()), Tcp6(Line(0, Wild6, Any6, "0A", Euid, 112)) },
            { Tcp(Listening(), ServerSide()), Tcp6(Line(0, MappedServer6, Any6, "0A", Euid, 112)) },
        };
    }

    [Theory]
    [MemberData(nameof(TwoListeners))]
    public void Two_listen_entries_for_the_port_are_refused_for_good(string tcp, string tcp6) =>
        AssertRefused(Examine(tcp, tcp6), "2 sockets listen for port 8080 (SO_REUSEPORT sharing or a wildcard listener): which one answers is not known", retryable: false, transient: true);

    [Fact]
    public void A_listener_of_another_uid_is_refused_for_good() =>
        AssertRefused(Examine(Tcp(Listening(uid: 0), ServerSide()), Tcp6()), "the listening socket belongs to uid 0, not to this user (uid 1000)", retryable: false, transient: false);

    [Fact]
    public void No_established_entry_for_this_connection_is_retryable()
    {
        // Another connection to the server (another client port) and our own side do not count.
        string tcp = Tcp(Listening(), ClientSide(), Line(3, Server4, "0100007F:9C41", "01", Euid, 444));

        AssertRefused(Examine(tcp, Tcp6()), "no established socket for the server side of " + Connection + " is in /proc/net/tcp or /proc/net/tcp6", retryable: true, transient: true);
    }

    [Fact]
    public void An_entry_of_this_connection_in_another_state_is_not_the_established_one()
    {
        // TIME_WAIT (06) of an earlier connection on the same ports.
        AssertRefused(Examine(Tcp(Listening(), Line(1, Server4, Client4, "06", Euid, 0)), Tcp6()), "no established socket for the server side of " + Connection + " is in /proc/net/tcp or /proc/net/tcp6", retryable: true, transient: true);
    }

    [Fact]
    public void Two_established_entries_for_this_connection_are_refused_for_good()
    {
        ServerSocketFinding finding = Examine(Tcp(Listening(), ServerSide()), Tcp6(Line(0, MappedServer6, MappedClient6, "01", Euid, 555)));

        // For good within this check; transient across connections (#332: a listing read in pieces can list one twice).
        AssertRefused(finding, "2 established sockets claim the server side of " + Connection, retryable: false, transient: true);
    }

    [Fact]
    public void An_established_entry_of_another_uid_is_refused_for_good() =>
        AssertRefused(Examine(Tcp(Listening(), ServerSide(uid: 1001)), Tcp6()), "the server side of " + Connection + " belongs to uid 1001, not to this user (uid 1000)", retryable: false, transient: false);

    [Fact]
    public void Inode_0_is_not_accepted_yet_and_retryable() =>
        AssertRefused(Examine(Tcp(Listening(), ServerSide(inode: 0)), Tcp6()), "the server side of " + Connection + " is not accepted by a process yet (inode 0)", retryable: true, transient: true);

    [Fact]
    public void An_ipv4_connection_listed_in_tcp6_as_ipv4_mapped_is_found()
    {
        // A dual-mode [::] listener: the listener and the accepted connection are both in tcp6, the addresses mapped.
        ServerSocketFinding finding = Examine(Tcp(ClientSide()), Tcp6(Line(0, Wild6, Any6, "0A", Euid, 111), Line(1, MappedServer6, MappedClient6, "01", Euid, 666)));

        Assert.Equal(ServerSocketFinding.Found(666), finding);
    }

    [Fact]
    public void An_ipv6_connection_is_found_in_tcp6()
    {
        ServerSocketFinding finding = ListenerCheck.Examine(Tcp(), Tcp6(Line(0, Server6, Any6, "0A", Euid, 111), Line(1, Server6, Client6, "01", Euid, 777), Line(2, Client6, Server6, "01", Euid, 778)), _server6, _client6, Euid);

        Assert.Equal(ServerSocketFinding.Found(777), finding);
    }

    [Theory]
    [MemberData(nameof(Garbled))]
    public void Garbled_input_in_either_file_is_refused_for_good(string text, bool ipv6)
    {
        ServerSocketFinding finding = ipv6 ? Examine(Tcp(Listening(), ServerSide()), text) : Examine(text, Tcp6());

        Assert.StartsWith("/proc/net/tcp or /proc/net/tcp6 cannot be read: ", finding.Refusal, StringComparison.Ordinal);
        Assert.False(finding.Retryable);
        Assert.False(finding.Transient);
        Assert.Equal(0UL, finding.Inode);
    }

    [Fact]
    public void Garbled_tcp6_is_refused_even_when_tcp_alone_would_pass()
    {
        ServerSocketFinding finding = Examine(Tcp(Listening(), ServerSide()), "garbage\n");

        Assert.Equal("/proc/net/tcp or /proc/net/tcp6 cannot be read: the header line is missing", finding.Refusal);
    }

    // ---- ListenerCheck.HeldBy, CgroupOf ----

    private static string V2(string path) => "0::" + path + "\n";

    [Fact]
    public void A_holder_in_the_exact_cgroup_holds_the_inode()
    {
        FakeProc proc = new((10, V2("/user.slice/other.service"), ["socket:[222]"]), (11, V2(Unit), _holds222));

        Assert.True(ListenerCheck.HeldBy(222, ListenerIdentity.Cgroup(Unit), proc));
    }

    [Fact]
    public void A_holder_in_a_sub_cgroup_of_the_unit_holds_the_inode()
    {
        FakeProc proc = new((11, V2(Unit + "/worker/x"), _holds222));

        Assert.True(ListenerCheck.HeldBy(222, ListenerIdentity.Cgroup(Unit), proc));
    }

    [Theory]
    [InlineData("2")]
    [InlineData("-other.service")]
    [InlineData(".d")]
    public void A_holder_in_a_cgroup_that_only_shares_the_prefix_is_refused(string continuation)
    {
        FakeProc proc = new((11, V2(Unit + continuation), _holds222), (12, V2(Unit + continuation + "/sub"), _holds222));

        Assert.False(ListenerCheck.HeldBy(222, ListenerIdentity.Cgroup(Unit), proc));
    }

    [Fact]
    public void A_holder_in_a_parent_cgroup_or_one_that_only_ends_like_the_unit_is_refused()
    {
        FakeProc proc = new((11, V2("/user.slice/user-1000.slice/user@1000.service/app.slice"), _holds222), (12, V2("/evil.slice/lean-worker-opencode2.service"), _holds222));

        Assert.False(ListenerCheck.HeldBy(222, ListenerIdentity.Cgroup(Unit), proc));
    }

    [Fact]
    public void A_process_in_the_cgroup_without_the_inode_does_not_hold_it()
    {
        // socket:[2220] and socket:[22] share digits with 222; only the exact target counts.
        FakeProc proc = new((11, V2(Unit), ["socket:[2220]", "socket:[22]", "socket:[222"]));

        Assert.False(ListenerCheck.HeldBy(222, ListenerIdentity.Cgroup(Unit), proc));
    }

    [Fact]
    public void A_pid_that_vanished_is_skipped_and_a_later_holder_still_counts()
    {
        FakeProc proc = new((11, V2(Unit), _holds222)) { Vanished = [7, 8] };

        Assert.True(ListenerCheck.HeldBy(222, ListenerIdentity.Cgroup(Unit), proc));
    }

    [Fact]
    public void Only_vanished_pids_hold_nothing()
    {
        FakeProc proc = new() { Vanished = [7, 8] };

        Assert.False(ListenerCheck.HeldBy(222, ListenerIdentity.Cgroup(Unit), proc));
        Assert.False(ListenerCheck.HeldBy(222, ListenerIdentity.Process(7), proc));
    }

    [Fact]
    public void A_process_whose_fds_cannot_be_read_does_not_hold_the_inode()
    {
        FakeProc proc = new((11, V2(Unit), []));

        Assert.False(ListenerCheck.HeldBy(222, ListenerIdentity.Cgroup(Unit), proc));
        Assert.False(ListenerCheck.HeldBy(222, ListenerIdentity.Process(11), proc));
    }

    [Fact]
    public void A_process_whose_cgroup_cannot_be_read_does_not_count_for_a_cgroup_identity()
    {
        FakeProc proc = new((11, null, _holds222));

        Assert.False(ListenerCheck.HeldBy(222, ListenerIdentity.Cgroup(Unit), proc));
    }

    [Fact]
    public void A_process_identity_looks_at_that_pid_alone_and_ignores_the_cgroup()
    {
        FakeProc proc = new((10, V2(Unit), _holds222), (11, null, _holds222));

        Assert.True(ListenerCheck.HeldBy(222, ListenerIdentity.Process(11), proc));
        Assert.False(ListenerCheck.HeldBy(222, ListenerIdentity.Process(12), proc));
        Assert.False(proc.PidsCalled);
    }

    [Fact]
    public void Inode_0_is_never_held()
    {
        FakeProc proc = new((11, V2(Unit), ["socket:[0]"]));

        Assert.False(ListenerCheck.HeldBy(0, ListenerIdentity.Cgroup(Unit), proc));
        Assert.False(ListenerCheck.HeldBy(0, ListenerIdentity.Process(11), proc));
    }

    [Fact]
    public void A_cgroup_v1_holder_is_matched_by_its_name_systemd_line()
    {
        FakeProc proc = new((11, "12:cpu,cpuacct:/\n1:name=systemd:" + Unit + "\n", _holds222));

        Assert.True(ListenerCheck.HeldBy(222, ListenerIdentity.Cgroup(Unit), proc));
    }

    [Theory]
    [InlineData("0::/a/b\n", "/a/b")]
    [InlineData("1:name=systemd:/v1\n0::/v2\n", "/v2")]
    [InlineData("12:cpu:/x\n1:name=systemd:/v1\n", "/v1")]
    [InlineData("0::/a:b\n", "/a:b")]
    [InlineData("", null)]
    [InlineData("12:cpu:/x\n", null)]
    [InlineData("garbage", null)]
    public void CgroupOf_takes_the_unified_path_else_the_systemd_one(string text, string? expected) => Assert.Equal(expected, ListenerCheck.CgroupOf(text));

    [Fact]
    public void A_cgroup_identity_matches_the_exact_path_or_below_it_only()
    {
        ListenerIdentity identity = ListenerIdentity.Cgroup("/x.service");

        Assert.True(identity.Contains("/x.service"));
        Assert.True(identity.Contains("/x.service/sub"));
        Assert.False(identity.Contains("/x.service2"));
        Assert.False(identity.Contains("/a/x.service"));
        Assert.False(identity.Contains("/"));
        Assert.False(identity.Contains(null));
        Assert.False(ListenerIdentity.Process(5).Contains("/x.service"));
        _ = Assert.Throws<ArgumentException>(() => ListenerIdentity.Cgroup("x.service"));
    }

    // ---- ListenerCheck.VerifyAsync over the fake /proc ----

    /// <summary>
    /// The check's exit-8 refusal "cannot verify the process listening on &lt;url&gt;: &lt;why&gt;" (#332: the reason in
    /// the message, and as the detail), <paramref name="transient"/> as its class.
    /// </summary>
    private static async Task<LaunchRefusedException> CannotVerifyAsync(FakeProc proc, ListenerIdentity identity, string why, bool transient)
    {
        LaunchRefusedException ex = await Assert.ThrowsAsync<LaunchRefusedException>(async () => await ListenerCheck.VerifyAsync(_server, _client, identity, _url, proc, TestContext.Current.CancellationToken));
        Assert.Equal(LaunchRefused.ServerDown, ex.ExitCode);
        Assert.Equal("cannot verify the process listening on http://127.0.0.1:8080: " + why, ex.Message);
        Assert.Equal(why, ex.Detail);
        Assert.Equal(transient, ex.Transient);
        return ex;
    }

    [Fact]
    public async Task Verify_passes_when_the_server_side_is_held_by_the_unitAsync()
    {
        FakeProc proc = new((11, V2(Unit), _holds222)) { Tables = [(Tcp(Listening(), ServerSide()), Tcp6())] };

        await ListenerCheck.VerifyAsync(_server, _client, ListenerIdentity.Cgroup(Unit), _url, proc, TestContext.Current.CancellationToken);

        Assert.Equal(1, proc.TcpReads);
    }

    [Fact]
    public async Task Verify_reads_again_while_the_connection_is_not_listed_or_not_acceptedAsync()
    {
        FakeProc proc = new((11, V2(Unit), _holds222))
        {
            Tables = [(Tcp(Listening()), Tcp6()), (Tcp(Listening(), ServerSide(inode: 0)), Tcp6()), (Tcp(Listening(), ServerSide()), Tcp6())],
        };

        await ListenerCheck.VerifyAsync(_server, _client, ListenerIdentity.Cgroup(Unit), _url, proc, TestContext.Current.CancellationToken);

        Assert.Equal(3, proc.TcpReads);
    }

    [Fact]
    public async Task Verify_refuses_inode_0_after_the_retry_windowAsync()
    {
        FakeProc proc = new((11, V2(Unit), _holds222)) { Tables = [(Tcp(Listening(), ServerSide(inode: 0)), Tcp6())] };
        long start = Stopwatch.GetTimestamp();

        const string Why = "the server side of " + Connection + " is not accepted by a process yet (inode 0)";
        LaunchRefusedException ex = await CannotVerifyAsync(proc, ListenerIdentity.Cgroup(Unit), Why, transient: true);

        Assert.Equal(Why, ex.Detail);
        Assert.True(Stopwatch.GetElapsedTime(start) >= ListenerCheck.RetryWindow);
        Assert.True(proc.TcpReads > 1);
    }

    [Fact]
    public async Task Verify_refuses_a_holder_outside_the_cgroup_after_two_more_readsAsync()
    {
        FakeProc proc = new((11, V2(Unit + "2"), _holds222)) { Tables = [(Tcp(Listening(), ServerSide()), Tcp6())] };

        const string Why = "the server side of this connection (inode 222) is not an open socket of a process in cgroup " + Unit;
        LaunchRefusedException ex = await CannotVerifyAsync(proc, ListenerIdentity.Cgroup(Unit), Why, transient: true);

        Assert.Equal(Why, ex.Detail);
        Assert.Equal(3, proc.TcpReads);
    }

    [Fact]
    public async Task Verify_refuses_another_uids_listener_at_onceAsync()
    {
        FakeProc proc = new((11, V2(Unit), _holds222)) { Tables = [(Tcp(Listening(uid: 0), ServerSide()), Tcp6())] };

        const string Why = "the listening socket belongs to uid 0, not to this user (uid 1000)";
        LaunchRefusedException ex = await CannotVerifyAsync(proc, ListenerIdentity.Cgroup(Unit), Why, transient: false);

        Assert.Equal(Why, ex.Detail);
        Assert.Equal(1, proc.TcpReads);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Verify_refuses_when_proc_net_tcp_cannot_be_readAsync(bool denied)
    {
        FakeProc proc = new() { ReadError = denied ? new UnauthorizedAccessException("denied") : new IOException("gone") };

        string why = "/proc/net/tcp or /proc/net/tcp6 cannot be read: " + (denied ? "denied" : "gone");
        LaunchRefusedException ex = await CannotVerifyAsync(proc, ListenerIdentity.Cgroup(Unit), why, transient: false);

        Assert.Equal(why, ex.Detail);
    }

    [Fact]
    public async Task Verify_refuses_garbled_proc_at_onceAsync()
    {
        FakeProc proc = new() { Tables = [("garbage", Tcp6())] };

        const string Why = "/proc/net/tcp or /proc/net/tcp6 cannot be read: the header line is missing";
        LaunchRefusedException ex = await CannotVerifyAsync(proc, ListenerIdentity.Cgroup(Unit), Why, transient: false);

        Assert.Equal(Why, ex.Detail);
        Assert.Equal(1, proc.TcpReads);
    }

    // ---- UnitCgroup.Parse ----

    [Theory]
    [InlineData(Unit + "\n", Unit)]
    [InlineData(Unit, Unit)]
    [InlineData("/\n", "/")]
    public void UnitCgroup_takes_one_line_starting_with_a_slash(string output, string expected) => Assert.Equal(expected, UnitCgroup.Parse(output));

    [Theory]
    [InlineData("")]
    [InlineData("\n")]
    public void UnitCgroup_of_an_empty_answer_is_not_loaded(string output) => Assert.Null(UnitCgroup.Parse(output));

    [Theory]
    [InlineData("/a.service\n/b.service\n")]
    [InlineData("/a.service\n\n")]
    [InlineData("\n/a.service\n")]
    [InlineData("/a.service\r\n")]
    [InlineData("/a\tb\n")]
    [InlineData("user.slice/a.service\n")]
    [InlineData(" /a.service\n")]
    [InlineData("ControlGroup=/a.service\n")]
    public void UnitCgroup_refuses_several_lines_or_a_path_not_starting_with_a_slash(string output)
    {
        FormatException ex = Assert.Throws<FormatException>(() => UnitCgroup.Parse(output));

        Assert.Equal("the answer is not one line starting with /", ex.Message);
    }

    /// <summary>
    /// A fake /proc: the processes with their cgroup text (null: unreadable) and descriptor targets, plus pids that
    /// are listed but vanish before they are read; the tcp texts are returned in turn (the last one repeats).
    /// </summary>
    private sealed class FakeProc(params (int Pid, string? Cgroup, string[] Fds)[] processes) : IListenerProc
    {
        public uint EffectiveUid => Euid;

        public int[] Vanished { get; init; } = [];

        public (string Tcp, string Tcp6)[] Tables { get; init; } = [];

        public Exception? ReadError { get; init; }

        public bool PidsCalled { get; private set; }

        /// <summary>
        /// How many times both files were read (one check round each).
        /// </summary>
        public int TcpReads { get; private set; }

        public string ReadNetTcp(bool ipv6)
        {
            if (ReadError is not null)
            {
                throw ReadError;
            }

            (string tcp, string tcp6) = Tables[Math.Min(ipv6 ? TcpReads++ : TcpReads, Tables.Length - 1)];
            return ipv6 ? tcp6 : tcp;
        }

        public IEnumerable<int> Pids()
        {
            PidsCalled = true;
            return [.. Vanished, .. processes.Select(p => p.Pid)];
        }

        public string? ReadCgroup(int pid) => processes.FirstOrDefault(p => p.Pid == pid).Cgroup;

        public IReadOnlyList<string> FdTargets(int pid) => processes.FirstOrDefault(p => p.Pid == pid).Fds ?? [];
    }
}
