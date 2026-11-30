// Who listens on the opencode 2 server's port (security review M2): the probe sends no byte, and so no password, until
// this check passes on a connected socket. From /proc/net/tcp and /proc/net/tcp6: exactly one LISTEN socket that can
// take the connection; its uid is this process's effective uid; and its inode is an open socket descriptor of a
// process with the expected identity (ListenerIdentity; by default inside the systemd unit, its cgroup path ending in
// /<unit>).
//
// What this closes: another user's listener (the uid), a listener sharing the port (SO_REUSEPORT, or a wildcard
// listener next to the loopback one), and a same-user squatter that is not inside the unit. What it does not close: a
// same-user process that is not sandboxed can read the mode-600 password file itself (and so needs no squatting);
// P3-05's floor denies workers that read. Linux only: anywhere else, or with /proc missing or unreadable, the launch
// is refused.

using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace LeanWorker;

internal static class ListenerCheck
{
    private const string ListenState = "0A";

    /// <summary>
    /// Returns when the one socket listening for <paramref name="endpoint"/> belongs to this user and is held by
    /// <paramref name="expected"/>; otherwise throws <see cref="LaunchRefusedException"/> (exit 8,
    /// "cannot verify the process listening on &lt;url&gt;", the reason in its detail).
    /// </summary>
    public static void Verify(IPEndPoint endpoint, ListenerIdentity expected, Uri url)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(url);
        if (!OperatingSystem.IsLinux())
        {
            throw Refused(url, "the listening process can be checked on Linux only");
        }

        List<(uint Uid, ulong Inode)> listeners;
        try
        {
            listeners = Listeners(endpoint);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or OverflowException)
        {
            throw Refused(url, "/proc/net/tcp or /proc/net/tcp6 cannot be read: " + ContextLine.Escape(ex.Message));
        }

        string port = endpoint.Port.ToString(CultureInfo.InvariantCulture);
        if (listeners.Count is 0)
        {
            throw Refused(url, "no listening socket for port " + port + " is in /proc/net/tcp or /proc/net/tcp6");
        }

        if (listeners.Count > 1)
        {
            throw Refused(url, listeners.Count.ToString(CultureInfo.InvariantCulture) + " sockets listen for port " + port
                               + " (SO_REUSEPORT sharing or a wildcard listener): which one answers is not known");
        }

        (uint uid, ulong inode) = listeners[0];
        uint euid = NativeMethods.EffectiveUid();
        if (uid != euid)
        {
            throw Refused(url, "the listening socket belongs to uid " + uid.ToString(CultureInfo.InvariantCulture)
                               + ", not to this user (uid " + euid.ToString(CultureInfo.InvariantCulture) + ")");
        }

        if (inode is not 0 && HeldBy(inode, expected))
        {
            return;
        }

        throw Refused(url, "the listening socket (inode " + inode.ToString(CultureInfo.InvariantCulture) + ") is not an open socket of " + expected);
    }

    private static LaunchRefusedException Refused(Uri url, string why) =>
        new(LaunchRefused.ServerDown, "cannot verify the process listening on " + ServerProbe.Shown(url), why);

    /// <summary>
    /// The LISTEN entries (uid, inode) of /proc/net/tcp and /proc/net/tcp6 that could take a connection to
    /// <paramref name="endpoint"/>: on its port, bound to its address, to the wildcard address of its family, or (for an
    /// IPv4 address) to the IPv6 wildcard or the IPv4-mapped address. (An IPv6 wildcard listener that is IPv6-only
    /// counts too: /proc does not show the flag, so the count errs on the side of refusing.) Both files must be read.
    /// </summary>
    private static List<(uint Uid, ulong Inode)> Listeners(IPEndPoint endpoint)
    {
        IPAddress address = endpoint.Address;
        HashSet<IPAddress> v4 = [];
        HashSet<IPAddress> v6 = [IPAddress.IPv6Any];
        if (address.AddressFamily is AddressFamily.InterNetwork)
        {
            _ = v4.Add(address);
            _ = v4.Add(IPAddress.Any);
            _ = v6.Add(address.MapToIPv6());
        }
        else
        {
            _ = v6.Add(address);
        }

        List<(uint, ulong)> found = [];
        found.AddRange(Entries(File.ReadAllLines("/proc/net/tcp"), endpoint.Port, v4));
        found.AddRange(Entries(File.ReadAllLines("/proc/net/tcp6"), endpoint.Port, v6));
        return found;
    }

    private static List<(uint, ulong)> Entries(string[] lines, int port, HashSet<IPAddress> addresses)
    {
        // "sl local_address rem_address st tx_queue:rx_queue tr:tm->when retrnsmt uid timeout inode ..."
        List<(uint, ulong)> entries = [];
        foreach (string line in lines.Skip(1))
        {
            string[] f = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (f.Length < 10)
            {
                throw new FormatException("a line has fewer than 10 fields");
            }

            string[] local = f[1].Split(':');
            if (f[3] is not ListenState || local.Length is not 2
                || int.Parse(local[1], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture) != port
                || !addresses.Contains(Address(local[0])))
            {
                continue;
            }

            entries.Add((uint.Parse(f[7], NumberStyles.None, CultureInfo.InvariantCulture), ulong.Parse(f[9], NumberStyles.None, CultureInfo.InvariantCulture)));
        }

        return entries;
    }

    /// <summary>
    /// An address as /proc/net/tcp{,6} prints it: 32-bit words in hex, each in the kernel's (host) byte order.
    /// </summary>
    private static IPAddress Address(string hex)
    {
        if (hex.Length is not (8 or 32))
        {
            throw new FormatException("an address is not 8 or 32 hex digits");
        }

        byte[] bytes = new byte[hex.Length / 2];
        for (int i = 0; i < hex.Length; i += 8)
        {
            uint word = uint.Parse(hex.AsSpan(i, 8), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
            BitConverter.GetBytes(word).CopyTo(bytes, i / 2);
        }

        return new IPAddress(bytes);
    }

    /// <summary>
    /// Whether a process of <paramref name="expected"/> has <c>socket:[inode]</c> among its open descriptors. A process
    /// that ends, or whose cgroup or descriptors cannot be read (another user's), does not count, so the answer is
    /// false unless a holder is really seen.
    /// </summary>
    private static bool HeldBy(ulong inode, ListenerIdentity expected)
    {
        string target = "socket:[" + inode.ToString(CultureInfo.InvariantCulture) + "]";
        IEnumerable<string> pids = expected.Pid is { } pid
            ? [pid.ToString(CultureInfo.InvariantCulture)]
            : Directory.EnumerateDirectories("/proc").Select(d => Path.GetFileName(d)).Where(n => n.Length > 0 && n.All(c => char.IsAsciiDigit(c)));
        foreach (string p in pids)
        {
            try
            {
                if (expected.CgroupSuffix is { } suffix && CgroupOf(p)?.EndsWith(suffix, StringComparison.Ordinal) is not true)
                {
                    continue;
                }

                if (Directory.EnumerateFileSystemEntries(Path.Combine("/proc", p, "fd")).Any(fd => string.Equals(new FileInfo(fd).LinkTarget, target, StringComparison.Ordinal)))
                {
                    return true;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The process ended, or it is not ours to read: it does not count.
            }
        }

        return false;
    }

    /// <summary>
    /// The process's cgroup path: the unified hierarchy's (<c>0::</c>), else the systemd one's
    /// (<c>name=systemd</c>, cgroup v1); null when neither is there.
    /// </summary>
    private static string? CgroupOf(string pid)
    {
        string? systemd = null;
        foreach (string line in File.ReadAllLines(Path.Combine("/proc", pid, "cgroup")))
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
}
