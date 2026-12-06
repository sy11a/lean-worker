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

    /// <summary>
    /// #355 (review m3): a create's confirmation (<see cref="Opencode2Api.ConfirmAsync"/>) found a session that is not
    /// this create's: the server answered the create with another id, or an existing session with this id unchanged.
    /// `opencode2 orchestrator` then archives nothing (it may be a live session) and refuses.
    /// </summary>
    public bool NotAskedFor { get; init; }

    /// <summary>
    /// What a note, a status line or a log shows of this failure: the message (a refusal adds its detail when the
    /// message does not hold it, <see cref="LaunchRefusedException.Shown"/>; #332).
    /// </summary>
    public virtual string Shown => Message;

    /// <summary>
    /// <see cref="Shown"/> for a <see cref="LaunchException"/>; the message for any other exception.
    /// </summary>
    public static string ShownOf(Exception ex)
    {
        ArgumentNullException.ThrowIfNull(ex);
        return ex is LaunchException launch ? launch.Shown : ex.Message;
    }
}
