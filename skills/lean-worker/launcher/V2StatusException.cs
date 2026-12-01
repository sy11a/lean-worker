namespace LeanWorker;

/// <summary>
/// <c>GET /api/event</c> answered with a status other than 200 (exit 2, like any <see cref="LaunchException"/>). Its
/// <see cref="LaunchException.HttpStatus"/> is set, as on every such answer of an opencode 2 call, so the follower reads
/// it as a drop it retries within its reconnect window (L3), not as a metering failure.
/// </summary>
internal sealed class V2StatusException : LaunchException
{
    public V2StatusException(string message, int status) : base(message) => HttpStatus = status;
}
