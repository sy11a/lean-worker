namespace LeanWorker;

/// <summary>
/// The states the status reader derives (never written to a file) besides the ledger's statuses; and the states of
/// the one table of spec T3 (running, waiting, idle, interrupted, failed, lost, stale; P3-10).
/// </summary>
internal static class StatusStates
{
    public const string Starting = "starting";
    public const string Running = "running";
    public const string WrapUp = "wrap-up";
    public const string Gate = "gate";
    public const string Finishing = "finishing";
    public const string Ending = "ending";
    public const string Failed = "failed";
    public const string Orphaned = "orphaned";
    public const string Lost = "lost";
    public const string Unknown = "unknown";
    public const string Unreadable = "unreadable";
    public const string Legacy = "legacy";

    /// <summary>
    /// A run whose pointer names a run dir (or a status.json) that is no longer there.
    /// </summary>
    public const string Gone = "gone";

    /// <summary>
    /// A run whose pointer names the same run dir as another pointer: shown, never trusted.
    /// </summary>
    public const string SharedDir = "shared-dir";

    /// <summary>
    /// T3: a session with an open permission request, or one not running with an undelivered inbox item.
    /// </summary>
    public const string Waiting = "waiting";

    /// <summary>
    /// T3: a session that is not running and has nothing waiting.
    /// </summary>
    public const string Idle = "idle";

    /// <summary>
    /// T3: a session whose last execution was interrupted.
    /// </summary>
    public const string Interrupted = "interrupted";

    /// <summary>
    /// T3: a row whose source stopped answering (never derived from a file's age).
    /// </summary>
    public const string Stale = "stale";
}
