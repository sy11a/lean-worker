namespace LeanWorker;

/// <summary>
/// The <c>opencode2</c> block of <c>runtime.json</c> (spec S2, section 13), validated: <paramref name="Home"/> and
/// <paramref name="PasswordFile"/> are plain absolute paths (<c>~</c> expanded), <paramref name="Url"/> is a loopback
/// <c>http</c> URL with its port, <paramref name="Unit"/> a systemd service name.
/// </summary>
internal sealed record Opencode2Config(string Home, Uri Url, string PasswordFile, string Unit);
