namespace LeanWorker;

/// <summary>
/// What <see cref="ListenerCheck.Examine"/> found in /proc/net/tcp{,6} for one connection: the inode of the server's
/// side of it (<see cref="Refusal"/> null), or why the launch is refused, and whether reading again may change that
/// (<see cref="Retryable"/>: the accepted socket is not listed yet, or not yet held by a process).
/// </summary>
internal sealed record ServerSocketFinding(ulong Inode, string? Refusal, bool Retryable)
{
    public static ServerSocketFinding Found(ulong inode) => new(inode, Refusal: null, Retryable: false);

    public static ServerSocketFinding Refuse(string why, bool retryable = false) => new(0, why, retryable);
}
