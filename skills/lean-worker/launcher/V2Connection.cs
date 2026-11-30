// The opencode 2 server as the checks of a v2 launch left it (spec S2-S4, V1): its URL, the password from the password
// file, the version it gave, and who must hold the server side of every connection (the unit's cgroup, read once). Every
// later call to the server (Opencode2Api) goes through ServerProbe.DirectHandler with this identity, so no byte (and so
// no password) is sent before the connection is verified; a unit test's fake handler replaces the socket. A class, not a
// record: a record's ToString would print the password.

namespace LeanWorker;

internal sealed class V2Connection
{
    /// <summary>
    /// A verified server: <paramref name="handler"/> is a unit test's fake (then <paramref name="listener"/> may be
    /// null), else <paramref name="listener"/> must be given.
    /// </summary>
    public V2Connection(Uri url, string password, string unit, string version, ListenerIdentity? listener, HttpMessageHandler? handler, IListenerProc? proc)
    {
        ArgumentNullException.ThrowIfNull(url);
        ArgumentNullException.ThrowIfNull(password);
        ArgumentNullException.ThrowIfNull(unit);
        ArgumentNullException.ThrowIfNull(version);
        if (listener is null && handler is null)
        {
            throw new ArgumentException("a connection without a fake handler needs the listener identity it was verified against", nameof(listener));
        }

        Url = url;
        Password = password;
        Unit = unit;
        Version = version;
        Listener = listener;
        Handler = handler;
        Proc = proc;
    }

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
