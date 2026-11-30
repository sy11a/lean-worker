using System.Net;

namespace LeanWorker;

/// <summary>
/// One socket line of /proc/net/tcp or /proc/net/tcp6 (<see cref="ProcNetTcp.Parse"/>): its local and remote address
/// and port, its state (two upper-case hex digits: <c>0A</c> LISTEN, <c>01</c> ESTABLISHED), its owner's uid and its
/// inode (0 while no process holds it, as for a connection not yet accepted).
/// </summary>
internal sealed record ProcTcpEntry(IPAddress LocalAddress, int LocalPort, IPAddress RemoteAddress, int RemotePort, string State, uint Uid, ulong Inode);
