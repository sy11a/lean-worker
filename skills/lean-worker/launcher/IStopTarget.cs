namespace LeanWorker;

/// <summary>
/// The run client as <see cref="V2Stop"/> signals it: the seam a unit test replaces with a fake process.
/// </summary>
internal interface IStopTarget
{
    bool HasExited { get; }

    /// <summary>
    /// SIGTERM to the client (2.4.2: a SIGTERMed client cancels the session's work, MEASURED.md HX-T3-states).
    /// </summary>
    void Terminate();

    /// <summary>
    /// SIGKILL to the client.
    /// </summary>
    void Kill();

    /// <summary>
    /// Completes when the client has exited.
    /// </summary>
    Task ExitedAsync(CancellationToken cancellationToken);
}
