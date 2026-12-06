namespace LeanWorker;

/// <summary>
/// One send of a wake (spec K3-K5): whether it was delivered, the route it took (<see cref="WakeSender.Opencode"/>,
/// <see cref="WakeSender.Relay"/>, or <see cref="WakeSender.NoRoute"/> when no owner was found), the target (a session
/// id or a relay name; null when none was found) and, for a failed send, why. <paramref name="Final"/>: a failed send
/// that is not sent again (the post landed on a session archived right after it, #255; a msg-relay killed on its time
/// limit, or one that exited with a code that may follow a delivery, whose delivery is unknown, #256, #311).
/// <paramref name="Unknown"/>: whether it was delivered cannot be told (#256, #311).
/// <paramref name="Detail"/>: a note for the launcher log (a delivered post whose session could not be read again,
/// <c>archived_after: unknown</c>, #255; a 409 whose earlier target could not be read again, or a 409 on the first post,
/// #310). <paramref name="Posted"/> (#316 m1): the opencode post request was sent in this send, whatever its answer
/// (also a failed or lost one); false when the target was only tried (archived or gone before any post, its read
/// failed, or it was not reached) and on the other routes. Only a posted target can hold the wake (#310's re-read).
/// #319 m6: on a 409 that ends archived after the post (#310), <paramref name="Posted"/> is about the session the post
/// went to (the one that answered the 409), while <paramref name="Target"/> names the archived earlier holder; the attempt
/// is final and never read again, so the two are not compared.
/// </summary>
internal sealed record WakeAttempt(bool Delivered, string Route, string? Target, string? Error, bool Final = false, bool Unknown = false, string? Detail = null, bool Posted = false);
