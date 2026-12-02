namespace LeanWorker;

/// <summary>
/// One send of a wake (spec K3-K5): whether it was delivered, the route it took (<see cref="WakeSender.Opencode"/>,
/// <see cref="WakeSender.Relay"/>, or <see cref="WakeSender.NoRoute"/> when no owner was found), the target (a session
/// id or a relay name; null when none was found) and, for a failed send, why.
/// </summary>
internal sealed record WakeAttempt(bool Delivered, string Route, string? Target, string? Error);
