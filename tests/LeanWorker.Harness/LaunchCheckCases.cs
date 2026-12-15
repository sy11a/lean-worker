using System.Globalization;
using System.Net.Sockets;
using System.Runtime.Versioning;
using Xunit;

namespace LeanWorker.Harness;

/// <summary>
/// The launch checks of a v2 run (spec S4, V1; plan P3-01) against the real opencode 2.4.2 server in a temp home:
/// HX-S4-server-down and HX-V1-version-refused. The launcher runs in-process (<see cref="Launcher.RunAsync"/>) with
/// <c>--opencode v2</c> in the folders of a <see cref="V2LaunchRig"/>; the process environment is changed for the
/// launch only, so the cases run alone (<see cref="LauncherInProcessDefinition"/>).
/// </summary>
[Collection(LauncherInProcessDefinition.Name)]
[UnsupportedOSPlatform("windows")]
public sealed class LaunchCheckCases : IAsyncDisposable
{
    private readonly V2LaunchRig _rig = new();

    /// <summary>
    /// Spec S4: with no server listening at runtime.json's URL the launch exits 8 with S4's exact text, starts nothing
    /// (no opencode process, so no <c>--standalone</c>, and no server on the port) and writes no run; with the 2.4.2
    /// server running and a wrong password in the password file it exits 8 as well.
    /// </summary>
    [Fact]
    public async Task HX_S4_server_downAsync()
    {
        int port = LoopbackPort.Free();
        string url = "http://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture);
        _rig.WriteRuntime(url);
        _rig.WritePassword(_rig.Home.Password);

        LaunchRefusedException down = await RefusedAsync();

        Assert.Equal(LaunchRefused.ServerDown, down.ExitCode);
        Assert.Equal("opencode 2 server at " + url + " does not answer; start " + V2LaunchRig.Unit, down.Message);
        AssertNothingStarted(port);

        OpencodeServer server = await _rig.StartServerAsync();
        _rig.WriteRuntime(server.Url.ToString());
        _rig.WritePassword(_rig.Home.Password + "-wrong");

        LaunchRefusedException refused = await RefusedAsync();

        Assert.Equal(LaunchRefused.ServerDown, refused.ExitCode);
        Assert.Equal("opencode 2 server at " + ServerProbe.Shown(server.Url) + " does not answer; start " + V2LaunchRig.Unit, refused.Message);
        Assert.Contains("refused the password (HTTP 401)", refused.Detail, StringComparison.Ordinal);
        Assert.False(server.HasExited, "the server stopped:\n" + server.Output);
        _rig.AssertNoRun();

        await _rig.FinishAsync();
    }

    /// <summary>
    /// Spec V1: the running 2.4.2 server with the right password: an in-process list that lacks the server's version
    /// (here an explicitly empty one, injected — never the shipped list, which accepts 2.4.2 since #464) refuses it with
    /// exit 9 and V1's exact text; a list given in-process that holds 2.4.2 lets the check pass, and the run (with an
    /// owner track, I5) creates its worker session (P3-03), records its id in status.json and (P3-04) drives it with the
    /// v2 home's run client, never the v1 opencode on PATH.
    /// </summary>
    [Fact]
    public async Task HX_V1_version_refusedAsync()
    {
        OpencodeServer server = await _rig.StartServerAsync();
        _rig.WriteRuntime(server.Url.ToString());
        _rig.WritePassword(_rig.Home.Password);
        string shown = ServerProbe.Shown(server.Url);

        // An empty list given in-process, never the shipped one (which has accepted 2.4.2 since #464): the version check
        // (inside ConnectAsync) runs before the owner-track resolution, so no track is needed for the exit 9.
        LaunchRefusedException refused = await RefusedAsync(OpencodeVersions.ForTest([]));

        Assert.Equal(LaunchRefused.VersionRefused, refused.ExitCode);
        Assert.Equal("opencode 2 server at " + shown + " runs version " + OpencodeBinary.Version + ", which is not accepted (opencode-versions.json accepts: none yet)", refused.Message);
        _rig.AssertNoRun();

        _rig.WriteV3Config();
        _rig.WriteClientHome(server.Url.Port);
        string id = await _rig.PassingLaunchAsync(V2LaunchRig.Track);

        (int status, string body) = await server.GetAsync("/api/session/" + id, V2LaunchRig.Cancel);
        Assert.True(status is 200, "GET /api/session/" + id + ": " + status.ToString(CultureInfo.InvariantCulture) + " " + body);
        Assert.False(server.HasExited, "the server stopped:\n" + server.Output);

        await _rig.FinishAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _rig.DisposeAsync();
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// One launch with the list of accepted versions <paramref name="accepted"/> (null: the shipped one), which must be
    /// refused (exit 8 or 9).
    /// </summary>
    private async Task<LaunchRefusedException> RefusedAsync(OpencodeVersions? accepted = null)
    {
        LaunchRefusedException ex = await Assert.ThrowsAsync<LaunchRefusedException>(async () => await _rig.LaunchAsync(accepted));
        Assert.DoesNotContain(_rig.Home.Password, ex.Message + ex.Detail, StringComparison.Ordinal);
        return ex;
    }

    /// <summary>
    /// No opencode process was started (the stub never ran, so no <c>--standalone</c> either), nothing listens on the
    /// configured port, and no run was written.
    /// </summary>
    private void AssertNothingStarted(int port)
    {
        Assert.False(File.Exists(_rig.Marker), "the launcher started opencode");
        using TcpClient client = new();
        _ = Assert.ThrowsAny<SocketException>(() => client.Connect("127.0.0.1", port));
        _rig.AssertNoRun();
    }
}
