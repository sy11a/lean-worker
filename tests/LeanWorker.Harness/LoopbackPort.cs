using System.Net;
using System.Net.Sockets;

namespace LeanWorker.Harness;

/// <summary>
/// A loopback TCP port nothing listens on at the moment of the call.
/// </summary>
internal static class LoopbackPort
{
    /// <summary>
    /// Asks the kernel for a free port on 127.0.0.1 and releases it.
    /// </summary>
    public static int Free()
    {
        using TcpListener probe = new(IPAddress.Loopback, 0);
        probe.Start();
        return ((IPEndPoint)probe.LocalEndpoint).Port;
    }
}
