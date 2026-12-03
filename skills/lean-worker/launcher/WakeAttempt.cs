namespace LeanWorker;

/// <summary>
/// One send of a wake (spec K3-K5): whether it was delivered, the route it took (<see cref="WakeSender.Opencode"/>,
/// <see cref="WakeSender.Relay"/>, or <see cref="WakeSender.NoRoute"/> when no owner was found), the target (a session
/// id or a relay name; null when none was found) and, for a failed send, why. <paramref name="Final"/>: a failed send
/// that is not sent again (the post landed on a session archived right after it, #255; a msg-relay killed on its time
/// limit, whose delivery is unknown, #256). <paramref name="Unknown"/>: whether it was delivered cannot be told (#256).
/// <paramref name="Detail"/>: a note for the launcher log (a delivered post whose session could not be read again,
/// <c>archived_after: unknown</c>, #255; a 409 whose earlier target could not be read again, or a 409 on the first post,
/// #310).
/// </summary>
internal sealed record WakeAttempt(bool Delivered, string Route, string? Target, string? Error, bool Final = false, bool Unknown = false, string? Detail = null);
