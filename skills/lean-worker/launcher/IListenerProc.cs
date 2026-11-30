namespace LeanWorker;

/// <summary>
/// What <see cref="ListenerCheck"/> reads from /proc (review M2, the seam): the real one is
/// <see cref="RealListenerProc"/>; a unit test gives its own texts.
/// </summary>
internal interface IListenerProc
{
    /// <summary>
    /// This process's effective uid.
    /// </summary>
    uint EffectiveUid { get; }

    /// <summary>
    /// The whole text of /proc/net/tcp (<paramref name="ipv6"/> false) or /proc/net/tcp6; throws
    /// <see cref="IOException"/> or <see cref="UnauthorizedAccessException"/> when it cannot be read.
    /// </summary>
    string ReadNetTcp(bool ipv6);

    /// <summary>
    /// The ids of the running processes.
    /// </summary>
    IEnumerable<int> Pids();

    /// <summary>
    /// The text of /proc/&lt;pid&gt;/cgroup; null when the process ended or it cannot be read.
    /// </summary>
    string? ReadCgroup(int pid);

    /// <summary>
    /// The link targets of /proc/&lt;pid&gt;/fd/* (like <c>socket:[123]</c>); empty when the process ended or its
    /// descriptors cannot be read (another user's).
    /// </summary>
    IReadOnlyList<string> FdTargets(int pid);
}
