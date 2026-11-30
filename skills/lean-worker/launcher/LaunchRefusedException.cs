// A v2 launch refused by the server checks (spec S4, V1, W6): exit 8 when the opencode 2 server cannot be reached,
// refuses the password or gives no version; exit 9 when its version is not in opencode-versions.json (the codes are in
// LaunchRefused). Program maps it to its code (plan G19); a gate chain passes it through unchanged, because no gate
// ran. (The plan's "LaunchRefused" type; the analyzers require the Exception suffix on an exception.)

namespace LeanWorker;

/// <summary>
/// A <see cref="LaunchException"/> with its own exit code (<see cref="LaunchRefused.ServerDown"/> or
/// <see cref="LaunchRefused.VersionRefused"/>). <see cref="Detail"/> is why, for the error stream: the message itself
/// is the spec's fixed text.
/// </summary>
internal sealed class LaunchRefusedException : LaunchException
{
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
}
