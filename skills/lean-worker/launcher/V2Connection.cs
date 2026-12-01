// The opencode 2 server as the checks of a v2 launch left it (spec S2-S4, V1): its URL, the password from the password
// file, the version it gave, and who must hold the server side of every connection (the unit's cgroup, read once). Every
// later call to the server (Opencode2Api) goes through ServerProbe.DirectHandler with this identity, so no byte (and so
// no password) is sent before the connection is verified; a unit test's fake handler replaces the socket. Built only by
// its two factories: Verified (every production path: a listener identity, no handler) and ForTest (a fake handler, no
// listener), so a connection with neither, or with both, cannot exist; a grep for ForTest( in the launcher shows any
// production use of the test seam. A class, not a record: a record's ToString would print the password.

using System.Diagnostics.CodeAnalysis;

namespace LeanWorker;

internal sealed class V2Connection
{
    private V2Connection(Uri url, string password, string unit, string version, ListenerIdentity? listener, HttpMessageHandler? handler, IListenerProc? proc)
    {
        ArgumentNullException.ThrowIfNull(url);
        ArgumentNullException.ThrowIfNull(password);
        ArgumentNullException.ThrowIfNull(unit);
        ArgumentNullException.ThrowIfNull(version);
        Url = url;
        Password = password;
        Unit = unit;
        Version = version;
        Listener = listener;
        Handler = handler;
        Proc = proc;
        IsVerified = listener is not null;
    }

    /// <summary>
    /// A server whose connection was verified against <paramref name="listener"/>: every later connection to it is
    /// verified again against the same identity (<paramref name="proc"/>: the /proc seam of <see cref="ListenerCheck"/>,
    /// null: the real /proc).
    /// </summary>
    public static V2Connection Verified(Uri url, string password, string unit, string version, ListenerIdentity listener, IListenerProc? proc)
    {
        ArgumentNullException.ThrowIfNull(listener);
        return new V2Connection(url, password, unit, version, listener, handler: null, proc);
    }

    /// <summary>
    /// A unit test's server behind the fake <paramref name="handler"/> (it opens no socket, so no listener check runs).
    /// Never used by a production path.
    /// </summary>
    public static V2Connection ForTest(Uri url, string password, string unit, string version, HttpMessageHandler handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return new V2Connection(url, password, unit, version, listener: null, handler, proc: null);
    }

    /// <summary>
    /// Built by <see cref="Verified"/>: <see cref="Listener"/> is set and <see cref="Handler"/> is null; false: built by
    /// <see cref="ForTest"/>, the other way round.
    /// </summary>
    [MemberNotNullWhen(true, nameof(Listener))]
    [MemberNotNullWhen(false, nameof(Handler))]
    public bool IsVerified { get; }

    public Uri Url { get; }

    public string Password { get; }

    public string Unit { get; }

    /// <summary>
    /// The version <c>GET /api/info</c> gave (accepted by V1).
    /// </summary>
    public string Version { get; }

    /// <summary>
    /// Who must hold the server side of each connection (null only with a fake <see cref="Handler"/>).
    /// </summary>
    public ListenerIdentity? Listener { get; }

    /// <summary>
    /// A unit test's fake handler (it opens no socket, so no listener check runs); null: a direct, verified socket.
    /// </summary>
    public HttpMessageHandler? Handler { get; }

    /// <summary>
    /// The /proc seam of <see cref="ListenerCheck"/> (null: the real /proc).
    /// </summary>
    public IListenerProc? Proc { get; }

    public override string ToString() => $"opencode 2 server {ServerProbe.Shown(Url)} (version {Version})";
}
