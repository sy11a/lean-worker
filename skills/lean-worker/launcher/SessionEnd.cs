namespace LeanWorker;

/// <summary>
/// How a v2 run's session ended (<see cref="SessionFollower.Ended"/>): its <c>outcome</c> (<c>succeeded</c>,
/// <c>failed</c>, <c>interrupted</c>), or <see cref="Crashed"/> when the follower ended it (a session a plain serve
/// restart cut, S6; the server lost), with the note that says why.
/// </summary>
internal sealed record SessionEnd(string Outcome, string? Note)
{
    public const string Crashed = "crashed";
}
