// The opencode 2 runtime (spec section 1, 9, 10), behind the flag: an opencode run with --opencode v2 (or
// opencodeDefault "v2" in runtime.json). Phase 3, slice P3-01 builds only the checks every v2 launch makes before
// anything else (S2, S4, V1, 0.3's home guard; P3-02 adds V3's plugin pins); a run that passes them stops at NotBuiltYet until the client lands
// (P3-04).

namespace LeanWorker;

internal static class Opencode2Runtime
{
    /// <summary>
    /// The checks before a v2 launch, in this order; they write nothing themselves, and LaunchRun runs them right
    /// after the price book and model chain are resolved, before the model is picked (a quota adapter can call the
    /// provider and write its cache) and before the worktree, so a refusal leaves no run behind: runtime.json has an
    /// <c>opencode2</c> block (else exit 2); the v2 home passes <see cref="V2Home.Check"/> against
    /// <paramref name="v1Folders"/> (else exit 2); the password file is not at or under the v2 home's real path (else
    /// exit 2) and is usable (else exit 8); the process listening on the server's URL is verified and the server
    /// answers <c>GET /api/info</c> with a version (else exit 8); <paramref name="accepted"/> lists that version (else
    /// exit 9); the v2 home's global config passes the V3 plugin pins (<see cref="PluginPins.Check"/>) of that
    /// version's entry (else exit 2). Returns the server's version. <paramref name="handler"/> and <paramref name="listener"/> are the
    /// in-process seams of <see cref="ServerProbe"/>.
    /// </summary>
    public static async Task<string> CheckServerAsync(RuntimeConfig config, IReadOnlyList<string> v1Folders, OpencodeVersions accepted,
                                                      HttpMessageHandler? handler, ListenerIdentity? listener, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(accepted);
        Opencode2Config server = config.Opencode2 ?? throw new LaunchException(config.Present
            ? $"an opencode 2 run needs the opencode2 block (with its url) in {config.File}"
            : $"an opencode 2 run needs {config.File} with an opencode2 block (with its url); the file does not exist");
        V2Home home = V2Home.Create(server.Home, v1Folders);
        RefusePasswordInsideHome(server.PasswordFile, home);
        string password = ServerPassword.Read(server.PasswordFile);
        string version = await new ServerProbe(handler, listener: listener).VersionAsync(server.Url, password, server.Unit, cancellationToken).ConfigureAwait(false);
        ServerProbe.CheckVersion(version, accepted, server.Url);
        PluginPins.Check(home, accepted.Entry(version) ?? throw new LaunchException($"opencode-versions.json has no entry for the accepted version {ContextLine.Escape(version)}"));
        return version;
    }

    /// <summary>
    /// The stub a v2 run reaches after its checks until the v2 client exists (P3-04): exit 2.
    /// </summary>
    public static LaunchException NotBuiltYet(string version) =>
        new($"the opencode 2 runtime is not built yet (phase 3); the server's version {ContextLine.Escape(version)} passed the checks, run with --opencode v1 meanwhile");

    /// <summary>
    /// Operator ruling G2: a tool shell runs with <c>HOME</c> set to the v2 home, so a password file at or under the
    /// home's real path is refused (exit 2).
    /// </summary>
    internal static void RefusePasswordInsideHome(string passwordFile, V2Home home)
    {
        string realFile = ResolvedPath.Of(passwordFile);
        string realHome = ResolvedPath.Of(home.Root);
        if (!ResolvedPath.IsAtOrUnder(realFile, realHome))
        {
            return;
        }

        throw new LaunchException($"the opencode 2 password file {ContextLine.Escape(passwordFile)} (real path {ContextLine.Escape(realFile)}) is inside the v2 home {ContextLine.Escape(home.Root)} (real path {ContextLine.Escape(realHome)}), where a tool shell whose HOME is the v2 home finds it (plan G2); keep it outside, like the default <state>/opencode2/server.password");
    }
}
