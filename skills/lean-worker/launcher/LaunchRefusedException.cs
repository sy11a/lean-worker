// A v2 launch refused by the server checks (spec S4, V1, W6): exit 8 when the opencode 2 server cannot be reached,
// refuses the password or gives no version; exit 9 when its version is not in opencode-versions.json (the codes are in
// LaunchRefused). Program maps it to its code (plan G19); a gate chain passes it through unchanged, because no gate
// ran. (The plan's "LaunchRefused" type; the analyzers require the Exception suffix on an exception.)
//
// The listener check's refusal (#332) carries its reason in the message itself ("cannot verify the process listening
// on <url>: <reason>"), not only in Detail: a caller that shows the message alone (a test's failure, a status line, a
// follower's drop note) still names the branch. Transient marks a finding that a check on a new connection may not
// repeat (the socket table read while it moves, a server side not accepted yet): the connection is checked once more
// (ServerProbe.ConnectVerifiedAsync); every other refusal is definitive.

namespace LeanWorker;

/// <summary>
/// A <see cref="LaunchException"/> with its own exit code (<see cref="LaunchRefused.ServerDown"/> or
/// <see cref="LaunchRefused.VersionRefused"/>). <see cref="Detail"/> is why, for the error stream: the message itself
/// is the spec's fixed text, except for the listener check's refusal (<see cref="Unverified"/>), whose message ends
/// with the reason.
/// </summary>
internal sealed class LaunchRefusedException : LaunchException
{
    /// <summary>
    /// The start of the listener check's refusal message (<see cref="Unverified"/>).
    /// </summary>
    public const string UnverifiedText = "cannot verify the process listening on ";

    public LaunchRefusedException(int exitCode, string message, string? detail = null) : base(message)
    {
        if (exitCode is not (LaunchRefused.ServerDown or LaunchRefused.VersionRefused))
        {
            throw new ArgumentOutOfRangeException(nameof(exitCode), exitCode, "a refusal exits 8 or 9");
        }

        ExitCode = exitCode;
        Detail = detail;
    }

    public int ExitCode { get; }

    public string? Detail { get; }

    /// <summary>
    /// Whether the listener check refused on a finding that a check of a new connection may not repeat (#332): the
    /// socket table read while it changed, the server side of the connection not yet established or accepted, or not
    /// yet among the holder's descriptors. False for every other refusal (definitive).
    /// </summary>
    public bool Transient { get; private init; }

    /// <summary>
    /// The listener check's refusal: exit 8, "cannot verify the process listening on &lt;url&gt;: &lt;why&gt;", the
    /// reason also as <see cref="Detail"/>; <paramref name="transient"/> as <see cref="Transient"/>.
    /// </summary>
    public static LaunchRefusedException Unverified(Uri url, string why, bool transient = false)
    {
        ArgumentNullException.ThrowIfNull(url);
        ArgumentNullException.ThrowIfNull(why);
        return new(LaunchRefused.ServerDown, UnverifiedText + ServerProbe.Shown(url) + ": " + why, why) { Transient = transient };
    }

    /// <summary>
    /// A new instance with the same code, message, detail and class (a refusal thrown again from another place).
    /// </summary>
    public LaunchRefusedException Again() => new(ExitCode, Message, Detail) { Transient = Transient };

    /// <summary>
    /// The message with the detail when the message does not already hold it: what a note, a status line or a log
    /// shows of a refusal.
    /// </summary>
    public override string Shown => Detail is { Length: > 0 } detail && !Message.Contains(detail, StringComparison.Ordinal) ? $"{Message} ({detail})" : Message;
}
