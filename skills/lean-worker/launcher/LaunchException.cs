namespace LeanWorker;

/// <summary>
/// A launch that cannot go on: <see cref="Program"/> prints the message and exits 2. <see cref="LaunchRefusedException"/> is
/// the one kind with its own exit code.
/// </summary>
internal class LaunchException(string message) : Exception(message)
{
    /// <summary>
    /// The HTTP status of an opencode 2 answer with a status other than the one the call expects, else null. The
    /// follower reads such a failure as a drop it retries within its reconnect window (L3: a 5xx while the service
    /// restarts), not as a metering failure; an answer of the wrong shape stays one.
    /// </summary>
    public int? HttpStatus { get; init; }

    /// <summary>
    /// The <c>_tag</c> of such an answer's body when it is a 409 that names one (<c>ConflictError</c>: a synthetic input
    /// id already on another session, MEASURED.md HX-K5 c; issue #259), else null.
    /// </summary>
    public string? Tag { get; init; }
}
