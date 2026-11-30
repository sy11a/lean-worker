// The opencode 2 runtime (spec section 1, 9, 10), behind the flag: an opencode run with --opencode v2 (or
// opencodeDefault "v2" in runtime.json). Phase 3, slice P3-01 builds only the checks every v2 launch makes before
// anything else (S2, S4, V1, 0.3's home guard); a run that passes them stops at NotBuiltYet until the client lands
// (P3-04).

namespace LeanWorker;

internal static class Opencode2Runtime
{
    /// <summary>
    /// The checks before a v2 launch, in this order, each refusing the launch with nothing started or written:
    /// runtime.json has an <c>opencode2</c> block (else exit 2); the v2 home is not, does not contain and is not inside
    /// a v1 folder of <paramref name="realHome"/> (else exit 2); the password file is usable (else exit 8); the server
    /// answers <c>GET /api/info</c> with a version (else exit 8); <paramref name="accepted"/> lists that version
    /// (else exit 9). Returns the server's version.
    /// </summary>
    public static async Task<string> CheckServerAsync(RuntimeConfig config, string realHome, OpencodeVersions accepted,
                                                      HttpMessageHandler? handler, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(accepted);
        Opencode2Config server = config.Opencode2 ?? throw new LaunchException(config.Present
            ? $"an opencode 2 run needs the opencode2 block (with its url) in {config.File}"
            : $"an opencode 2 run needs {config.File} with an opencode2 block (with its url); the file does not exist");
        _ = V2Home.Create(server.Home, realHome);
        string password = ServerPassword.Read(server.PasswordFile);
        string version = await new ServerProbe(handler).VersionAsync(server.Url, password, server.Unit, cancellationToken).ConfigureAwait(false);
        ServerProbe.CheckVersion(version, accepted, server.Url);
        return version;
    }

    /// <summary>
    /// The stub a v2 run reaches after its checks until the v2 client exists (P3-04): exit 2.
    /// </summary>
    public static LaunchException NotBuiltYet(string version) =>
        new($"the opencode 2 runtime is not built yet (phase 3); the server's version {ContextLine.Escape(version)} passed the checks, run with --opencode v1 meanwhile");
}
