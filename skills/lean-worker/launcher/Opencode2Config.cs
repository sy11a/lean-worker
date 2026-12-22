namespace LeanWorker;

/// <summary>
/// The <c>opencode2</c> block of <c>runtime.json</c> (spec S2, section 13), validated: <paramref name="Home"/> and
/// <paramref name="PasswordFile"/> are plain absolute paths (<c>~</c> expanded), <paramref name="Url"/> is a loopback
/// <c>http</c> URL with its port, <paramref name="Unit"/> a systemd service name.
/// </summary>
internal sealed record Opencode2Config(string Home, Uri Url, string PasswordFile, string Unit)
{
    /// <summary>
    /// Whether runtime.json named <c>opencode2.home</c> explicitly (<see cref="Home"/> otherwise holds the default
    /// home, which the credential-DB key source does not read).
    /// </summary>
    public bool HomeConfigured { get; init; }
}
