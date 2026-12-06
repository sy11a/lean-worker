namespace LeanWorker;

/// <summary>
/// What <see cref="ListenerCheck.Examine"/> found in /proc/net/tcp{,6} for one connection: the inode of the server's
/// side of it (<see cref="Refusal"/> null), or why the launch is refused, and whether reading again may change that
/// (<see cref="Retryable"/>: the accepted socket is not listed yet, or not yet held by a process). <see cref="Transient"/>
/// (always set with <see cref="Retryable"/>) is whether a check of a new connection may not find it again (#332): the
/// listing read while it changed (a socket left out or listed twice) as well as the retryable findings.
/// </summary>
internal sealed record ServerSocketFinding(ulong Inode, string? Refusal, bool Retryable, bool Transient)
{
    public static ServerSocketFinding Found(ulong inode) => new(inode, Refusal: null, Retryable: false, Transient: false);

    public static ServerSocketFinding Refuse(string why, bool retryable = false, bool transient = false) => new(0, why, retryable, retryable || transient);
}
