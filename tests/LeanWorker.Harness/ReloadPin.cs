using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Harness;

/// <summary>
/// P3-12 (spec R1): a <see cref="V2LaunchRig"/> whose server loads the shipped <c>lean-worker-reload</c>, as an
/// <c>opencode2 orchestrator</c> start requires it (pinned in the version entry, listed active by <c>GET /api/plugin</c>):
/// <see cref="ReloadCases"/> and HX-I3-track-taken.
/// </summary>
[UnsupportedOSPlatform("windows")]
internal static class ReloadPin
{
    /// <summary>
    /// Pins the shipped <c>lean-worker-reload</c> in <paramref name="rig"/> (<see cref="V2LaunchRig.PinPlugin"/>) and gives
    /// the server the unit's two lean-worker variables: <c>LEAN_WORKER_BIN</c> = the launcher beside the harness binary,
    /// <c>LEAN_WORKER_CONFIG_DIR</c> = an empty folder (so the context line is the shipped one), and <c>DOTNET_ROOT</c>
    /// when the harness has one. Call before the server starts.
    /// </summary>
    public static void Pin(V2LaunchRig rig)
    {
        ArgumentNullException.ThrowIfNull(rig);
        rig.PinPlugin(V2WorkerChecks.ReloadName, Opencode2Install.EmbeddedPluginFiles(V2WorkerChecks.ReloadName));
        rig.ServerVariables["LEAN_WORKER_BIN"] = Path.Combine(AppContext.BaseDirectory, "LeanWorker");
        rig.ServerVariables["LEAN_WORKER_CONFIG_DIR"] = Directory.CreateDirectory(Path.Combine(rig.Home.Root, "lw-reload-config")).FullName;
        if (Environment.GetEnvironmentVariable("DOTNET_ROOT") is not { Length: > 0 } dotnet)
        {
            return;
        }

        rig.ServerVariables["DOTNET_ROOT"] = dotnet;
    }

    /// <summary>
    /// Waits (up to 30 s) until <paramref name="server"/> lists the plugin folder <paramref name="name"/> (by default
    /// <c>lean-worker-reload</c>; #277 also waits for the guard) active in <c>GET /api/plugin</c>; fails the case otherwise.
    /// </summary>
    public static async Task WaitActiveAsync(OpencodeServer server, string name = V2WorkerChecks.ReloadName)
    {
        ArgumentNullException.ThrowIfNull(server);
        long start = TimeProvider.System.GetTimestamp();
        string body = string.Empty;
        while (TimeProvider.System.GetElapsedTime(start) < TimeSpan.FromSeconds(30))
        {
            (int status, body) = await server.GetAsync("/api/plugin", V2LaunchRig.Cancel);
            if (status is 200 && (JsonNode.Parse(body)?["data"] as JsonArray ?? []).Any(p => HookLog.Text(p?["source"]?["path"])?.EndsWith("/" + name, StringComparison.Ordinal) is true
                    && HookLog.Text(p?["state"]?["status"]) is "active"))
            {
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(500), TimeProvider.System, V2LaunchRig.Cancel);
        }

        Assert.Fail("the server did not list " + name + " active within 30 s: " + body);
    }
}
