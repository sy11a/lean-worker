// The exit codes of a v2 launch refused by the server checks (spec S4, V1, W6; plan G19). The refusal itself is a
// LaunchRefusedException carrying one of them.

namespace LeanWorker;

internal static class LaunchRefused
{
    /// <summary>
    /// The server does not answer, refuses the password, or gives no version (S4); also the password file cannot be
    /// used.
    /// </summary>
    public const int ServerDown = 8;

    /// <summary>
    /// The server's version is not accepted (V1).
    /// </summary>
    public const int VersionRefused = 9;
}
