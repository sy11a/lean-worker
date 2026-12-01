// The text of /proc/net/tcp and /proc/net/tcp6, parsed strictly (review M2a): a pure function over the file's text, so
// that a missing entry and garbled input are unit-testable. Anything that is not the kernel's format is a
// FormatException; the listener check then refuses the launch.

using System.Globalization;
using System.Net;

namespace LeanWorker;

internal static class ProcNetTcp
{
    public const string Listen = "0A";
    public const string Established = "01";
    public const string SynRecv = "03";

    /// <summary>
    /// The socket lines of <paramref name="text"/>, the whole text of /proc/net/tcp (<paramref name="ipv6"/> false:
    /// 8-hex-digit addresses) or /proc/net/tcp6 (true: 32 hex digits). "sl local_address rem_address st
    /// tx_queue:rx_queue tr:tm-&gt;when retrnsmt uid timeout inode ...". Throws <see cref="FormatException"/> when the
    /// header is missing or a line is not in that format (blank lines are skipped).
    /// </summary>
    public static List<ProcTcpEntry> Parse(string text, bool ipv6)
    {
        ArgumentNullException.ThrowIfNull(text);
        string[] lines = text.Split('\n');
        string header = lines[0].TrimStart();
        if (!header.StartsWith("sl ", StringComparison.Ordinal) || !header.Contains("local_address", StringComparison.Ordinal))
        {
            throw new FormatException("the header line is missing");
        }

        List<ProcTcpEntry> entries = [];
        foreach (string line in lines.Skip(1))
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            string[] f = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (f.Length < 10)
            {
                throw new FormatException("a line has fewer than 10 fields");
            }

            (IPAddress localAddress, int localPort) = Endpoint(f[1], ipv6);
            (IPAddress remoteAddress, int remotePort) = Endpoint(f[2], ipv6);
            if (f[3].Length is not 2 || !IsHex(f[3]))
            {
                throw new FormatException("a state is not 2 hex digits");
            }

            uint uid = IsDecimal(f[7]) && uint.TryParse(f[7], NumberStyles.None, CultureInfo.InvariantCulture, out uint u) ? u : throw new FormatException("a uid is not a decimal number in range");
            ulong inode = IsDecimal(f[9]) && ulong.TryParse(f[9], NumberStyles.None, CultureInfo.InvariantCulture, out ulong i) ? i : throw new FormatException("an inode is not a decimal number in range");
            entries.Add(new(localAddress, localPort, remoteAddress, remotePort, f[3].ToUpperInvariant(), uid, inode));
        }

        return entries;
    }

    private static (IPAddress Address, int Port) Endpoint(string text, bool ipv6)
    {
        string[] parts = text.Split(':');
        if (parts.Length is not 2 || parts[1].Length is not 4 || !IsHex(parts[1]))
        {
            throw new FormatException("an endpoint is not ADDRESS:PORT in hex");
        }

        return (Address(parts[0], ipv6 ? 32 : 8), int.Parse(parts[1], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// An address as /proc/net/tcp{,6} prints it: 32-bit words in hex, each in the kernel's (host) byte order.
    /// </summary>
    private static IPAddress Address(string hex, int digits)
    {
        if (hex.Length != digits || !IsHex(hex))
        {
            throw new FormatException("an address is not " + digits.ToString(CultureInfo.InvariantCulture) + " hex digits");
        }

        byte[] bytes = new byte[hex.Length / 2];
        for (int i = 0; i < hex.Length; i += 8)
        {
            uint word = uint.Parse(hex.AsSpan(i, 8), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
            BitConverter.GetBytes(word).CopyTo(bytes, i / 2);
        }

        return new IPAddress(bytes);
    }

    private static bool IsDecimal(string text) => text.Length is > 0 and <= 20 && text.All(c => char.IsAsciiDigit(c));

    private static bool IsHex(string text) => text.All(c => char.IsAsciiHexDigit(c));
}
