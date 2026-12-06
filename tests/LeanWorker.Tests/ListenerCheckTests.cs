using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text;
using System.Text.RegularExpressions;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// Review M2: the real probe (no fake handler) verifies who listens on the server's port before it writes a byte
/// (ListenerCheck): exactly one LISTEN socket that can take the connection, this user's, held by the expected process.
/// These cases use real loopback sockets of this process and the real /proc: the success path (the request goes out
/// with the Basic header), a holder that does not match (exit 8 "cannot verify the process listening on &lt;url&gt;:
/// &lt;reason&gt;", a transient reason followed by the new connection's, #332, and
/// the listener reads no byte), two sockets on the port (SO_REUSEPORT), a wildcard listener beside the loopback one,
/// and another uid's listener when the machine has one on loopback. The pure decisions over /proc texts ("no LISTEN
/// entry", the ESTABLISHED entry, garbled input) and the holder lookup are in <see cref="ListenerCheckSeamTests"/>.
/// </summary>
[UnsupportedOSPlatform("windows")]
public sealed class ListenerCheckTests
{
    private const string Unit = "lean-worker-opencode2.service";
    private const string Password = "pw-listener-3a7e";
    private const string Body = "{\"version\":\"2.4.2\"}";

    private static readonly string _basic = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("opencode:" + Password));

    private static void SkipUnlessLinux() => Assert.SkipUnless(OperatingSystem.IsLinux(), "the listener check reads /proc (Linux only)");

    private static Uri UrlOf(IPAddress address, int port)
    {
        string host = address.ToString();
        return new("http://" + (address.AddressFamily is AddressFamily.InterNetworkV6 ? "[" + host + "]" : host) + ":" + port.ToString(CultureInfo.InvariantCulture));
    }

    private static string Shown(Uri url) => ServerProbe.Shown(url);

    /// <summary>
    /// A listening socket of this process on <paramref name="address"/>:<paramref name="port"/> (0: any free port).
    /// </summary>
    private static Socket Listen(IPAddress address, int port = 0, bool reusePort = false, bool v6Only = false)
    {
        Socket socket = new(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            if (reusePort)
            {
                // SOL_SOCKET (1), SO_REUSEPORT (15) on Linux.
                socket.SetRawSocketOption(1, 15, BitConverter.GetBytes(1));
            }

            if (address.AddressFamily is AddressFamily.InterNetworkV6)
            {
                socket.DualMode = !v6Only;
            }

            socket.Bind(new IPEndPoint(address, port));
            socket.Listen(8);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static int PortOf(Socket listener) => ((IPEndPoint)listener.LocalEndPoint!).Port;

    /// <summary>
    /// Accepts one connection on <paramref name="listener"/>, reads the request head and answers 200 with
    /// <see cref="Body"/>; returns the head.
    /// </summary>
    private static async Task<string> ServeOnceAsync(Socket listener)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using Socket client = await listener.AcceptAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(30), TimeProvider.System, ct);
        byte[] buffer = new byte[16 * 1024];
        int total = 0;
        while (total < buffer.Length && !Encoding.ASCII.GetString(buffer, 0, total).Contains("\r\n\r\n", StringComparison.Ordinal))
        {
            int n = await client.ReceiveAsync(buffer.AsMemory(total), SocketFlags.None, ct);
            if (n is 0)
            {
                break;
            }

            total += n;
        }

        byte[] body = Encoding.UTF8.GetBytes(Body);
        string head = "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: " + body.Length.ToString(CultureInfo.InvariantCulture) + "\r\nConnection: close\r\n\r\n";
        _ = await client.SendAsync((byte[])[.. Encoding.ASCII.GetBytes(head), .. body], SocketFlags.None, ct);
        client.Shutdown(SocketShutdown.Both);
        return Encoding.ASCII.GetString(buffer, 0, total);
    }

    /// <summary>
    /// The bytes written to <paramref name="listener"/>'s pending connection, read to its end; 0 when no connection
    /// arrives within <paramref name="wait"/> (a port shared by two sockets: the other one got it).
    /// </summary>
    private static async Task<int> ReceivedBytesAsync(Socket listener, TimeSpan wait)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Socket accepted;
        using (CancellationTokenSource accept = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            accept.CancelAfter(wait);
            try
            {
                accepted = await listener.AcceptAsync(accept.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return 0;
            }
        }

        using (accepted)
        {
            byte[] buffer = new byte[4096];
            int total = 0;
            try
            {
                using CancellationTokenSource read = CancellationTokenSource.CreateLinkedTokenSource(ct);
                read.CancelAfter(TimeSpan.FromSeconds(10));
                int n;
                while ((n = await accepted.ReceiveAsync(buffer, SocketFlags.None, read.Token)) > 0)
                {
                    total += n;
                }
            }
            catch (SocketException)
            {
                // A reset ends the connection too; what was read before it counts.
            }

            return total;
        }
    }

    private static async Task<string> ProbeAsync(Uri url, ListenerIdentity? identity, string unit = Unit)
    {
        string version = await new ServerProbe(listener: identity).VersionAsync(url, Password, unit, TestContext.Current.CancellationToken);
        Assert.NotEmpty(version);
        return version;
    }

    /// <summary>
    /// Serves one request on <paramref name="listener"/> while the probe of <paramref name="url"/> runs: the version the
    /// probe read and the request head the listener got.
    /// </summary>
    private static async Task<(string Version, string Head)> ServeAndProbeAsync(Socket listener, Uri url, ListenerIdentity identity)
    {
        Task<string> served = ServeOnceAsync(listener);
        string version = await ProbeAsync(url, identity);
        return (version, await served);
    }

    /// <summary>
    /// The probe's exit-8 refusal "cannot verify the process listening on &lt;url&gt;: &lt;why&gt;" (#332: the reason in
    /// the message, and as the detail), <paramref name="transient"/> as its class.
    /// </summary>
    private static async Task<LaunchRefusedException> CannotVerifyAsync(Uri url, ListenerIdentity? identity, string why, bool transient)
    {
        LaunchRefusedException ex = await Assert.ThrowsAsync<LaunchRefusedException>(async () => await ProbeAsync(url, identity));
        Assert.Equal(LaunchRefused.ServerDown, ex.ExitCode);
        Assert.Equal("cannot verify the process listening on " + Shown(url) + ": " + why, ex.Message);
        Assert.Equal(why, ex.Detail);
        Assert.Equal(transient, ex.Transient);
        Assert.DoesNotContain(Password, ex.Message + ex.Detail, StringComparison.Ordinal);
        return ex;
    }

    /// <summary>
    /// A transient finding seen on the first connection and again on the new one (#332): both reasons, in order.
    /// </summary>
    private static string Twice(string why) => why + "; checked again on a new connection: " + why;

    private static string TwoListening(int port) =>
        "2 sockets listen for port " + port.ToString(CultureInfo.InvariantCulture) + " (SO_REUSEPORT sharing or a wildcard listener): which one answers is not known";

    /// <summary>
    /// Probes <paramref name="url"/> with <paramref name="identity"/> while <paramref name="listener"/> accepts the
    /// connection (so the check reaches the holder): the exit-8 refusal and the bytes the accepted connection read.
    /// </summary>
    private static async Task<(LaunchRefusedException Refused, int Received)> WrongHolderAsync(Socket listener, Uri url, ListenerIdentity identity)
    {
        Task<int> received = ReceivedBytesAsync(listener, TimeSpan.FromSeconds(10));
        LaunchRefusedException ex = await Assert.ThrowsAsync<LaunchRefusedException>(async () => await ProbeAsync(url, identity));
        Assert.Equal(LaunchRefused.ServerDown, ex.ExitCode);
        Assert.DoesNotContain(Password, ex.Message + ex.Detail, StringComparison.Ordinal);
        return (ex, await received);
    }

    /// <summary>
    /// The check's refusal (its detail containing <paramref name="notHeld"/>) or, under heavy load, the probe's own
    /// timeout (S4's text, "no answer within 5 s").
    /// </summary>
    private static void AssertNotHeldOrTimedOut(LaunchRefusedException ex, Uri url, string notHeld)
    {
        if (ex.Message == ServerProbe.DownMessage(url, Unit))
        {
            // The timeout may name the check's pending finding after it ("; the listener check had not passed: ...").
            Assert.StartsWith("no answer within 5 s", ex.Detail, StringComparison.Ordinal);
            return;
        }

        // Not held is transient (#332): a refusal names the first connection's finding and the new connection's.
        Assert.Equal("cannot verify the process listening on " + Shown(url) + ": " + ex.Detail, ex.Message);
        Assert.Matches(@"^the server side of this connection \(inode [0-9]+\) " + Regex.Escape(notHeld) + Regex.Escape("; checked again on a new connection: ") + ".+$", ex.Detail);
    }

    private static string? OwnCgroup()
    {
        return File.ReadLines("/proc/self/cgroup").Select(l => l.Split(':', 3))
            .Where(p => p.Length is 3 && p[0] is "0" && p[1].Length is 0).Select(p => p[2]).FirstOrDefault();
    }

    // ---- the success path ----

    [Fact]
    public async Task A_listener_held_by_the_expected_process_gets_the_request_with_the_basic_headerAsync()
    {
        SkipUnlessLinux();
        using Socket listener = Listen(IPAddress.Loopback);
        Uri url = UrlOf(IPAddress.Loopback, PortOf(listener));
        (string version, string head) = await ServeAndProbeAsync(listener, url, ListenerIdentity.Process(Environment.ProcessId));

        Assert.Equal("2.4.2", version);
        Assert.StartsWith("GET /api/info HTTP/1.1\r\n", head, StringComparison.Ordinal);
        Assert.Contains("Authorization: " + _basic, head.Split("\r\n"), StringComparer.Ordinal);
    }

    [Fact]
    public async Task A_listener_in_the_expected_cgroup_passesAsync()
    {
        SkipUnlessLinux();
        string? cgroup = OwnCgroup();
        Assert.SkipWhen(cgroup?.StartsWith('/') is not true, "this process has no unified-hierarchy cgroup path");
        using Socket listener = Listen(IPAddress.Loopback);
        Uri url = UrlOf(IPAddress.Loopback, PortOf(listener));
        (string version, string head) = await ServeAndProbeAsync(listener, url, ListenerIdentity.Cgroup(cgroup));

        Assert.Equal("2.4.2", version);
        Assert.Contains("Authorization: " + _basic, head.Split("\r\n"), StringComparer.Ordinal);
    }

    [Fact]
    public async Task An_ipv6_loopback_listener_held_by_the_expected_process_passesAsync()
    {
        SkipUnlessLinux();
        Assert.SkipUnless(Socket.OSSupportsIPv6, "no IPv6 here");
        using Socket listener = Listen(IPAddress.IPv6Loopback, v6Only: true);
        Uri url = UrlOf(IPAddress.IPv6Loopback, PortOf(listener));
        (string version, string head) = await ServeAndProbeAsync(listener, url, ListenerIdentity.Process(Environment.ProcessId));

        Assert.Equal("2.4.2", version);
        Assert.Contains("Authorization: " + _basic, head.Split("\r\n"), StringComparer.Ordinal);
    }

    // ---- a holder that does not match: exit 8, no byte sent ----

    /// <summary>
    /// The default identity (no listener given) reads the unit's cgroup with systemctl first: for a unit that is not
    /// loaded that is S4's "does not answer; start &lt;unit&gt;" refusal, before any connection. Under heavy load the
    /// systemctl call may run out of the probe's time instead ("cannot verify", "did not finish"); exit 8 either way,
    /// and the listener sees no connection.
    /// </summary>
    [Fact]
    public async Task The_default_identity_with_a_unit_that_is_not_loaded_is_refused_with_S4s_text_and_connects_nowhereAsync()
    {
        SkipUnlessLinux();
        using Socket listener = Listen(IPAddress.Loopback);
        Uri url = UrlOf(IPAddress.Loopback, PortOf(listener));
        string unit = "lw-test-no-such-" + Guid.NewGuid().ToString("N") + ".service";

        LaunchRefusedException ex = await Assert.ThrowsAsync<LaunchRefusedException>(async () => await ProbeAsync(url, identity: null, unit));

        Assert.Equal(LaunchRefused.ServerDown, ex.ExitCode);
        Assert.DoesNotContain(Password, ex.Message + ex.Detail, StringComparison.Ordinal);
        if (ex.Message == ServerProbe.DownMessage(url, unit))
        {
            Assert.Equal("systemctl --user show -p ControlGroup --value " + unit + " gave no cgroup: " + unit + " is not loaded (or not running)", ex.Detail);
        }
        else
        {
            string why = "systemctl --user show -p ControlGroup --value " + unit + " did not finish within the probe's time";
            Assert.Equal("cannot verify the process listening on " + Shown(url) + ": " + why, ex.Message);
            Assert.Equal(why, ex.Detail);
            Assert.False(ex.Transient);
        }

        Assert.Equal(0, await ReceivedBytesAsync(listener, TimeSpan.FromSeconds(2)));
    }

    /// <summary>
    /// The listener accepts the connection (so the server side of it has an inode, held by this process), but the
    /// identity names another cgroup: "is not an open socket of a process in cgroup &lt;path&gt;", and the accepted
    /// connection reads no byte. Under heavy load the check may run out of the probe's 5 s instead (S4's text, "no
    /// answer within 5 s"); exit 8 and no byte either way.
    /// </summary>
    [Fact]
    public async Task Another_cgroup_is_refused_and_no_byte_is_sentAsync()
    {
        SkipUnlessLinux();
        using Socket listener = Listen(IPAddress.Loopback);
        Uri url = UrlOf(IPAddress.Loopback, PortOf(listener));
        string other = "/lw-test-" + Guid.NewGuid().ToString("N") + ".scope";

        (LaunchRefusedException ex, int received) = await WrongHolderAsync(listener, url, ListenerIdentity.Cgroup(other));

        AssertNotHeldOrTimedOut(ex, url, "is not an open socket of a process in cgroup " + other);
        Assert.Equal(0, received);
    }

    /// <summary>
    /// A process of this user that is alive and readable but does not hold the socket (a child: .NET sockets are
    /// close-on-exec, so the child does not inherit the listener). The listener accepts, so the check reaches the
    /// holder: "is not an open socket of process N", and no byte is read.
    /// </summary>
    [Fact]
    public async Task Another_process_of_this_user_is_refused_and_no_byte_is_sentAsync()
    {
        SkipUnlessLinux();
        using Socket listener = Listen(IPAddress.Loopback);
        Uri url = UrlOf(IPAddress.Loopback, PortOf(listener));
        using Process sleeper = Process.Start(new ProcessStartInfo("sleep", "60") { UseShellExecute = false })!;
        try
        {
            (LaunchRefusedException ex, int received) = await WrongHolderAsync(listener, url, ListenerIdentity.Process(sleeper.Id));

            AssertNotHeldOrTimedOut(ex, url, "is not an open socket of process " + sleeper.Id.ToString(CultureInfo.InvariantCulture));
            Assert.Equal(0, received);
        }
        finally
        {
            sleeper.Kill();
            await sleeper.WaitForExitAsync(TestContext.Current.CancellationToken);
        }
    }

    // ---- more than one socket can take the connection ----

    [Fact]
    public async Task Two_sockets_sharing_the_port_with_SO_REUSEPORT_are_refused_and_neither_gets_a_byteAsync()
    {
        SkipUnlessLinux();
        using Socket first = Listen(IPAddress.Loopback, reusePort: true);
        int port = PortOf(first);
        using Socket second = Listen(IPAddress.Loopback, port, reusePort: true);
        Uri url = UrlOf(IPAddress.Loopback, port);

        // Two listeners is transient (#332: a listing read while it changes can list one twice): the new connection
        // finds the same two, so both reasons are named.
        LaunchRefusedException ex = await CannotVerifyAsync(url, ListenerIdentity.Process(Environment.ProcessId), Twice(TwoListening(port)), transient: true);

        Assert.Equal(Twice(TwoListening(port)), ex.Detail);
        Assert.Equal(0, await ReceivedBytesAsync(first, TimeSpan.FromSeconds(2)) + await ReceivedBytesAsync(second, TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public async Task A_wildcard_listener_beside_the_loopback_one_is_refused_and_no_byte_is_sentAsync()
    {
        SkipUnlessLinux();
        Assert.SkipUnless(Socket.OSSupportsIPv6, "no IPv6 here for the [::] listener");
        using Socket loopback = Listen(IPAddress.Loopback);
        int port = PortOf(loopback);
        // An IPv6-only [::] socket binds beside 127.0.0.1 on the same port; /proc does not show the flag, so it counts.
        using Socket wildcard = Listen(IPAddress.IPv6Any, port, v6Only: true);
        Uri url = UrlOf(IPAddress.Loopback, port);

        LaunchRefusedException ex = await CannotVerifyAsync(url, ListenerIdentity.Process(Environment.ProcessId), Twice(TwoListening(port)), transient: true);

        Assert.Equal(Twice(TwoListening(port)), ex.Detail);
        Assert.Equal(0, await ReceivedBytesAsync(loopback, TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public async Task A_v4_wildcard_and_a_loopback_socket_on_one_port_are_refusedAsync()
    {
        SkipUnlessLinux();
        using Socket loopback = Listen(IPAddress.Loopback, reusePort: true);
        int port = PortOf(loopback);
        using Socket wildcard = Listen(IPAddress.Any, port, reusePort: true);
        Uri url = UrlOf(IPAddress.Loopback, port);

        LaunchRefusedException ex = await CannotVerifyAsync(url, ListenerIdentity.Process(Environment.ProcessId), Twice(TwoListening(port)), transient: true);

        Assert.Equal(Twice(TwoListening(port)), ex.Detail);
        Assert.Equal(0, await ReceivedBytesAsync(loopback, TimeSpan.FromSeconds(2)) + await ReceivedBytesAsync(wildcard, TimeSpan.FromSeconds(2)));
    }

    // ---- another uid ----

    /// <summary>
    /// Another uid's listener needs one to exist: making one needs root, so this uses one the machine already has on
    /// loopback or the IPv4 wildcard (a system service), the only socket on its port in /proc/net/tcp and tcp6. The
    /// probe connects, finds the uid is not this user's and stops before writing (the service sees a connection that
    /// closes with no data).
    /// </summary>
    [Fact]
    public async Task Another_uids_listener_is_refusedAsync()
    {
        SkipUnlessLinux();
        uint euid = NativeMethods.EffectiveUid();
        (int Port, uint Uid)? found = ForeignLoopbackListener(euid);
        Assert.SkipWhen(found is null, "no listener of another uid on loopback is alone on its port here (making one needs root)");
        (int port, uint uid) = found.Value;
        Uri url = UrlOf(IPAddress.Loopback, port);
        Assert.SkipUnless(Connects(port), "the other uid's listener on port " + port.ToString(CultureInfo.InvariantCulture) + " does not accept a connection on 127.0.0.1");

        string why = "the listening socket belongs to uid " + uid.ToString(CultureInfo.InvariantCulture) + ", not to this user (uid " + euid.ToString(CultureInfo.InvariantCulture) + ")";
        LaunchRefusedException ex = await CannotVerifyAsync(url, ListenerIdentity.Process(Environment.ProcessId), why, transient: false);

        Assert.Equal(why, ex.Detail);
    }

    /// <summary>
    /// A LISTEN entry of /proc/net/tcp on 127.0.0.1 or 0.0.0.0 owned by a uid other than <paramref name="euid"/>,
    /// whose port no other LISTEN entry of tcp or tcp6 uses; null when there is none.
    /// </summary>
    private static (int Port, uint Uid)? ForeignLoopbackListener(uint euid)
    {
        List<(string Address, int Port, uint Uid)> v4 = ListenEntries("/proc/net/tcp");
        List<(string Address, int Port, uint Uid)> all = [.. v4, .. ListenEntries("/proc/net/tcp6")];
        return v4.Where(e => e.Uid != euid && e.Address is "0100007F" or "00000000" && all.Count(a => a.Port == e.Port) is 1)
            .Select(e => ((int Port, uint Uid)?)(e.Port, e.Uid)).FirstOrDefault();
    }

    private static bool Connects(int port)
    {
        try
        {
            using TcpClient client = new();
            client.Connect(IPAddress.Loopback, port);
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    private static List<(string Address, int Port, uint Uid)> ListenEntries(string file)
    {
        List<(string, int, uint)> entries = [];
        foreach (string line in File.ReadLines(file).Skip(1))
        {
            string[] f = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            string[] local = f.Length > 7 ? f[1].Split(':') : [];
            if (local.Length is 2 && f[3] is "0A")
            {
                entries.Add((local[0], int.Parse(local[1], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture), uint.Parse(f[7], CultureInfo.InvariantCulture)));
            }
        }

        return entries;
    }
}
