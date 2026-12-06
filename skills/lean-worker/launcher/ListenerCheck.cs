// Who is on the other end of the opencode 2 server connection (security review M2, M2a): the probe sends no byte, and
// so no password, until this check passes on the connected socket. From /proc/net/tcp and /proc/net/tcp6: exactly one
// LISTEN socket that can take the connection, owned by this process's effective uid; and exactly one ESTABLISHED
// socket that is the server's side of this very connection (its local address the server endpoint, its remote address
// our socket's local endpoint), owned by this uid, whose inode is an open socket descriptor of a process with the
// expected identity (ListenerIdentity; by default inside the systemd unit: its cgroup is the unit's exact ControlGroup
// or below it). Checking the accepted connection, not only the listener, closes the window in which the port is
// re-bound between the connect and the check.
//
// What this closes: another user's listener (the uid), a listener sharing the port (SO_REUSEPORT, or a wildcard
// listener next to the loopback one). Against a same-user process (review f2) the cgroup check holds only if that
// process cannot get into the unit or at the server: it must not reach the user bus ($XDG_RUNTIME_DIR/bus or
// $XDG_RUNTIME_DIR/systemd/private: AttachProcessesToUnit), must not write under /sys/fs/cgroup (its own pid into the
// delegated user@UID.service subtree's cgroup.procs) or under ~/.config/systemd (a unit of its own), and must not
// ptrace the server (pidfd_getfd, its memory). For a v2 worker's tool shells the sandbox of spec section 8a denies all
// four (FloorV2.SandboxPrefix: /run/user/<uid> hidden, a read-only root and /sys, a pid namespace of its own), and it
// hides the password file and the v2 home's service.json; the floor (spec P1) denies the server-side file tools those
// reads. Any other unsandboxed same-user process still passes: this check does not hold against one, which can also
// read the mode-600 password file itself (and so needs no squatting). Linux only: anywhere else, or with /proc missing,
// unreadable or garbled, the launch is refused.

using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace LeanWorker;

internal static class ListenerCheck
{
    /// <summary>
    /// How long the check reads /proc again while the server's side of the connection is not listed yet, still in
    /// SYN_RECV, or not yet accepted (inode 0); then it refuses. The opencode 2.4.2 server (Bun) listens with
    /// TCP_DEFER_ACCEPT (measured: TcpExtTCPDeferAcceptDrop rises, the server side stays SYN_RECV): as no byte is sent
    /// before this check, the kernel drops our bare ACK and the server side completes the handshake only when the
    /// server's SYN-ACK is retransmitted, about 1 s after the SYN and again about 3 s after it. 5 s covers both with
    /// margin; the client's per-call timeout (10 s) exceeds it, and the probe's 5 s (spec S4) cuts it short, which is
    /// S4's "no answer within 5 s" (exit 8), naming the check's last finding (<see cref="LastFinding"/>). (An inode not
    /// among the holder's descriptors is read again twice at most.)
    /// </summary>
    public static readonly TimeSpan RetryWindow = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The longest pause between two reads of /proc (the backoff doubles from 10 ms up to this).
    /// </summary>
    private const int MaxDelayMs = 160;

    /// <summary>
    /// The check's last finding when the caller's time ran out during it, kept for the request whose connection it
    /// checked (in the request's options under <see cref="Key"/>, set by <see cref="V2Call.Request"/>; filled by the
    /// probe's ConnectCallback from <see cref="ListenerCheckCanceledException"/>): <see cref="V2Call.SendAsync"/>'s
    /// "no answer" names it.
    /// </summary>
    internal sealed class LastFinding
    {
        /// <summary>
        /// The request option that carries it.
        /// </summary>
        public static readonly HttpRequestOptionsKey<LastFinding> Key = new("LeanWorker.ListenerCheck.LastFinding");

        private string? _text;
        private IReadOnlyList<int>? _holders;

        /// <summary>
        /// The last finding, or null.
        /// </summary>
        public string? Text
        {
            get => Volatile.Read(ref _text);
            set => Volatile.Write(ref _text, value);
        }

        /// <summary>
        /// The processes the check saw holding the server side of the connection it passed for this request, or null
        /// when no connection was opened (and so checked) for it.
        /// </summary>
        public IReadOnlyList<int>? Holders
        {
            get => Volatile.Read(ref _holders);
            set => Volatile.Write(ref _holders, value);
        }
    }

    /// <summary>
    /// Returns when the connection from <paramref name="client"/> (our socket's local endpoint) to
    /// <paramref name="server"/> is accepted by a socket of this user held by <paramref name="expected"/>, and the one
    /// socket listening for <paramref name="server"/> is this user's; otherwise throws
    /// <see cref="LaunchRefusedException"/> (exit 8, "cannot verify the process listening on &lt;url&gt;: &lt;reason&gt;",
    /// the reason also its detail, <see cref="LaunchRefusedException.Transient"/> from the finding's
    /// <see cref="ServerSocketFinding.Transient"/>). <paramref name="proc"/> is the /proc seam (null: the real one). A cancellation of
    /// <paramref name="cancellationToken"/> ends the check with <see cref="OperationCanceledException"/>: a
    /// <see cref="ListenerCheckCanceledException"/> naming the last finding when one was pending.
    /// </summary>
    public static async Task VerifyAsync(IPEndPoint server, IPEndPoint client, ListenerIdentity expected, Uri url, IListenerProc? proc = null,
                                         CancellationToken cancellationToken = default) =>
        _ = await HoldersAsync(server, client, expected, url, proc, cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// <see cref="VerifyAsync"/>, returning the processes of <paramref name="expected"/> seen holding the server side
    /// of this connection (never empty: the check passes only when one is seen). The server's identity (S6) is taken
    /// from these, not from what the server says about itself.
    /// </summary>
    public static async Task<IReadOnlyList<int>> HoldersAsync(IPEndPoint server, IPEndPoint client, ListenerIdentity expected, Uri url, IListenerProc? proc = null,
                                                              CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(url);
        if (proc is null && !OperatingSystem.IsLinux())
        {
            throw LaunchRefusedException.Unverified(url, "the listening process can be checked on Linux only");
        }

        proc ??= RealListenerProc.Instance;
        uint euid = proc.EffectiveUid;
        long start = Stopwatch.GetTimestamp();
        int delay = 10;
        int notHeld = 0;
        string? pending = null;
        try
        {
            while (true)
            {
                ServerSocketFinding finding = Once((server, client, euid), expected, url, proc, ref notHeld, out IReadOnlyList<int> holders, cancellationToken);
                if (finding.Refusal is null)
                {
                    return holders;
                }

                TimeSpan left = RetryWindow - Stopwatch.GetElapsedTime(start);
                if (!finding.Retryable || left <= TimeSpan.Zero)
                {
                    throw LaunchRefusedException.Unverified(url, finding.Refusal, finding.Transient);
                }

                // The pause never runs past the window: the last read comes at its end, not after it.
                pending = finding.Refusal;
                TimeSpan pause = TimeSpan.FromTicks(Math.Min(TimeSpan.FromMilliseconds(delay).Ticks, left.Ticks));
                await Task.Delay(pause, TimeProvider.System, cancellationToken).ConfigureAwait(false);
                delay = Math.Min(delay * 2, MaxDelayMs);
            }
        }
        catch (OperationCanceledException ex) when (pending is not null)
        {
            throw new ListenerCheckCanceledException(pending, ex);
        }
    }

    /// <summary>
    /// One look at /proc: a finding with no refusal when the server side of the connection is held by
    /// <paramref name="expected"/>; otherwise the refusal (an inode not among the holder's descriptors counts in
    /// <paramref name="notHeld"/>, retryable twice). The reads cannot be cancelled, so a cancellation is honoured
    /// before them.
    /// </summary>
    private static ServerSocketFinding Once((IPEndPoint Server, IPEndPoint Client, uint Euid) connection, ListenerIdentity expected, Uri url, IListenerProc proc,
                                            ref int notHeld, out IReadOnlyList<int> holders, CancellationToken cancellationToken)
    {
        holders = [];
        cancellationToken.ThrowIfCancellationRequested();
        string tcp;
        string tcp6;
        try
        {
            tcp = proc.ReadNetTcp(ipv6: false);
            tcp6 = proc.ReadNetTcp(ipv6: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw LaunchRefusedException.Unverified(url, "/proc/net/tcp or /proc/net/tcp6 cannot be read: " + ContextLine.Escape(ex.Message));
        }

        ServerSocketFinding finding = Examine(tcp, tcp6, connection.Server, connection.Client, connection.Euid);
        if (finding.Refusal is not null)
        {
            return finding;
        }

        cancellationToken.ThrowIfCancellationRequested();
        holders = Holders(finding.Inode, expected, proc);
        if (holders.Count > 0)
        {
            return finding;
        }

        // accept() names the socket's inode just before it installs the descriptor: two more reads cover that gap; a
        // holder that is still not seen is not the expected one on this connection. It stays transient (#332): a server
        // thread pre-empted inside accept() under load can take longer than the two reads, and the check cannot tell
        // that from another holder, so a new connection is checked once more (which refuses such a holder again).
        notHeld++;
        return ServerSocketFinding.Refuse("the server side of this connection (inode " + finding.Inode.ToString(CultureInfo.InvariantCulture)
                                          + ") is not an open socket of " + expected, retryable: notHeld <= 2, transient: true);
    }

    /// <summary>
    /// The pure part of the check, over the texts of /proc/net/tcp and /proc/net/tcp6: exactly one LISTEN entry that
    /// could take a connection to <paramref name="server"/> (on its port, bound to its address, to the wildcard address
    /// of its family, or for an IPv4 address to the IPv6 wildcard or the IPv4-mapped address; an IPv6 wildcard that is
    /// IPv6-only counts too, as /proc does not show the flag), owned by <paramref name="euid"/>; then exactly one
    /// ESTABLISHED entry whose local endpoint is <paramref name="server"/> and whose remote endpoint is
    /// <paramref name="client"/> (an IPv4 address also as its IPv4-mapped form), owned by <paramref name="euid"/> and
    /// with a non-zero inode: that inode. A missing ESTABLISHED entry (with a reason of its own when exactly one
    /// SYN_RECV entry for the same 4-tuple is there: deferred accept, the handshake not complete on the server) or
    /// inode 0 (not accepted yet) is retryable; garbled input and everything else is not. A SYN_RECV entry is never
    /// accepted in place of the ESTABLISHED one. A wrong count of listeners or of established entries is transient
    /// (#332): a listing larger than one read is read in pieces while the kernel's tables change (seq_file resumes at a
    /// bucket and an offset in it), so an entry can be left out or listed twice; never accepted, but checked once more
    /// on a new connection. A uid is read with its own line: definitive.
    /// </summary>
    public static ServerSocketFinding Examine(string tcp, string tcp6, IPEndPoint server, IPEndPoint client, uint euid)
    {
        ArgumentNullException.ThrowIfNull(tcp);
        ArgumentNullException.ThrowIfNull(tcp6);
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(client);
        List<ProcTcpEntry> entries;
        try
        {
            entries = [.. ProcNetTcp.Parse(tcp, ipv6: false), .. ProcNetTcp.Parse(tcp6, ipv6: true)];
        }
        catch (Exception ex) when (ex is FormatException or OverflowException)
        {
            return ServerSocketFinding.Refuse("/proc/net/tcp or /proc/net/tcp6 cannot be read: " + ContextLine.Escape(ex.Message));
        }

        string port = server.Port.ToString(CultureInfo.InvariantCulture);
        HashSet<IPAddress> listenAddresses = ListenAddresses(server.Address);
        List<ProcTcpEntry> listeners = [.. entries.Where(e => e.State is ProcNetTcp.Listen && e.LocalPort == server.Port && listenAddresses.Contains(e.LocalAddress))];
        if (listeners.Count is 0)
        {
            return ServerSocketFinding.Refuse("no listening socket for port " + port + " is in /proc/net/tcp or /proc/net/tcp6", transient: true);
        }

        if (listeners.Count > 1)
        {
            return ServerSocketFinding.Refuse(listeners.Count.ToString(CultureInfo.InvariantCulture) + " sockets listen for port " + port
                                              + " (SO_REUSEPORT sharing or a wildcard listener): which one answers is not known", transient: true);
        }

        if (listeners[0].Uid != euid)
        {
            return ServerSocketFinding.Refuse("the listening socket belongs to uid " + listeners[0].Uid.ToString(CultureInfo.InvariantCulture)
                                              + ", not to this user (uid " + euid.ToString(CultureInfo.InvariantCulture) + ")");
        }

        HashSet<IPAddress> serverAddresses = Forms(server.Address);
        HashSet<IPAddress> clientAddresses = Forms(client.Address);
        List<ProcTcpEntry> serverSide = [.. entries.Where(e => e.LocalPort == server.Port && serverAddresses.Contains(e.LocalAddress) && e.RemotePort == client.Port && clientAddresses.Contains(e.RemoteAddress))];
        List<ProcTcpEntry> accepted = [.. serverSide.Where(e => e.State is ProcNetTcp.Established)];
        string connection = "this connection (" + client + " to " + server + ")";
        if (accepted.Count is 0)
        {
            return NotEstablished(serverSide, connection);
        }

        if (accepted.Count > 1)
        {
            return ServerSocketFinding.Refuse(accepted.Count.ToString(CultureInfo.InvariantCulture) + " established sockets claim the server side of " + connection, transient: true);
        }

        if (accepted[0].Uid != euid)
        {
            return ServerSocketFinding.Refuse("the server side of " + connection + " belongs to uid " + accepted[0].Uid.ToString(CultureInfo.InvariantCulture)
                                              + ", not to this user (uid " + euid.ToString(CultureInfo.InvariantCulture) + ")");
        }

        return accepted[0].Inode is 0
            ? ServerSocketFinding.Refuse("the server side of " + connection + " is not accepted by a process yet (inode 0)", retryable: true)
            : ServerSocketFinding.Found(accepted[0].Inode);
    }

    /// <summary>
    /// Whether a process of <paramref name="expected"/> has <c>socket:[inode]</c> among its open descriptors, read
    /// through <paramref name="proc"/>. A process that ends, or whose cgroup or descriptors cannot be read (another
    /// user's), does not count, so the answer is false unless a holder is really seen.
    /// </summary>
    public static bool HeldBy(ulong inode, ListenerIdentity expected, IListenerProc proc) => Holders(inode, expected, proc).Count > 0;

    /// <summary>
    /// The processes of <paramref name="expected"/> that have <c>socket:[inode]</c> among their open descriptors (the
    /// same reads as <see cref="HeldBy"/>); empty when none is seen.
    /// </summary>
    public static IReadOnlyList<int> Holders(ulong inode, ListenerIdentity expected, IListenerProc proc)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(proc);
        if (inode is 0)
        {
            return [];
        }

        string target = "socket:[" + inode.ToString(CultureInfo.InvariantCulture) + "]";
        IEnumerable<int> pids = expected.Pid is { } pid ? [pid] : proc.Pids();
        List<int> holders = [];
        foreach (int p in pids)
        {
            if (expected.CgroupPath is not null && (proc.ReadCgroup(p) is not { } text || !expected.Contains(CgroupOf(text))))
            {
                continue;
            }

            if (proc.FdTargets(p).Contains(target, StringComparer.Ordinal))
            {
                holders.Add(p);
            }
        }

        return holders;
    }

    /// <summary>
    /// The cgroup path in the text of /proc/&lt;pid&gt;/cgroup: the unified hierarchy's (<c>0::</c>), else the systemd
    /// one's (<c>name=systemd</c>, cgroup v1); null when neither is there.
    /// </summary>
    public static string? CgroupOf(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        string? systemd = null;
        foreach (string line in text.Split('\n'))
        {
            string[] parts = line.Split(':', 3);
            if (parts.Length is not 3)
            {
                continue;
            }

            if (parts[0] is "0" && parts[1].Length is 0)
            {
                return parts[2];
            }

            if (parts[1] is "name=systemd")
            {
                systemd = parts[2];
            }
        }

        return systemd;
    }

    /// <summary>
    /// The retryable refusal when no ESTABLISHED entry is the server side of <paramref name="connection"/>:
    /// <paramref name="serverSide"/> holds the entries of its exact reversed 4-tuple in any state. Exactly one in
    /// SYN_RECV is deferred accept (the handshake not complete on the server yet); anything else is "no established
    /// socket".
    /// </summary>
    private static ServerSocketFinding NotEstablished(List<ProcTcpEntry> serverSide, string connection)
    {
        return serverSide.Count(e => e.State is ProcNetTcp.SynRecv) is 1
            ? ServerSocketFinding.Refuse("the server side of " + connection + " is still in SYN_RECV (deferred accept): the handshake is not complete on the server", retryable: true)
            : ServerSocketFinding.Refuse("no established socket for the server side of " + connection + " is in /proc/net/tcp or /proc/net/tcp6", retryable: true);
    }

    private static HashSet<IPAddress> ListenAddresses(IPAddress address)
    {
        HashSet<IPAddress> set = [IPAddress.IPv6Any, .. Forms(address)];
        if (Unmapped(address).AddressFamily is AddressFamily.InterNetwork)
        {
            _ = set.Add(IPAddress.Any);
        }

        return set;
    }

    /// <summary>
    /// The address as /proc can show it: itself, and for an IPv4 address its IPv4-mapped IPv6 form (an IPv4
    /// connection accepted by a dual-mode IPv6 socket is listed in tcp6 that way).
    /// </summary>
    private static HashSet<IPAddress> Forms(IPAddress address)
    {
        IPAddress plain = Unmapped(address);
        return plain.AddressFamily is AddressFamily.InterNetwork ? [plain, plain.MapToIPv6()] : [plain];
    }

    private static IPAddress Unmapped(IPAddress address) => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
}
