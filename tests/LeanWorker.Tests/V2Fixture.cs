using System.Runtime.Versioning;
using System.Text.Json.Nodes;

namespace LeanWorker.Tests;

/// <summary>
/// The shared seams every v2 test fixture needs since P3-05: the V3 off keys of a test <c>opencode.json</c>
/// (<c>formatter</c>, <c>lsp</c> and <c>snapshots</c> exactly <c>false</c>, <see cref="PluginPins.OffKeys"/>), and for a
/// v2 launch that must pass the launch checks: an accepted entry that pins <c>lean-worker-guard</c> with its real
/// folder hash, the sandbox probe answering "runs", and a fake server listing the guard active
/// (<see cref="FakeV2Server.PluginHome"/>; the create's <c>permissions</c> echoed on the confirm).
/// </summary>
[UnsupportedOSPlatform("windows")]
internal static class V2Fixture
{
    /// <summary>
    /// The off keys as JSON members, in <see cref="PluginPins.OffKeys"/>' order.
    /// </summary>
    public const string OffMembers = "\"formatter\":false,\"lsp\":false,\"snapshots\":false";

    /// <summary>
    /// The smallest global config that passes V3: update disabled, the off keys, no plugin.
    /// </summary>
    public const string MinimalConfig = "{\"update\":\"disable\"," + OffMembers + "}";

    /// <summary>
    /// The folder hash of the shipped guard (<see cref="Opencode2Install.EmbeddedPluginFiles"/>), by the definition of
    /// spec V3 (<see cref="Opencode2Rig.ExpectedHash"/>).
    /// </summary>
    public static string GuardHash { get; } = Opencode2Rig.ExpectedHash(Opencode2Install.EmbeddedPluginFiles(V2WorkerChecks.GuardName));

    /// <summary>
    /// <paramref name="json"/> with <see cref="OffMembers"/> as the first members of its first object (the text after
    /// its first <c>{</c>), so a test's config keeps its own keys, order and faults and only gains the off keys.
    /// </summary>
    public static string WithOffKeys(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        int open = json.IndexOf('{', StringComparison.Ordinal);
        if (open < 0)
        {
            return json;
        }

        string rest = json[(open + 1)..];
        string separator = rest.TrimStart().StartsWith('}') ? string.Empty : ",";
        return json[..(open + 1)] + OffMembers + separator + rest;
    }

    /// <summary>
    /// <paramref name="config"/> with the off keys set to <c>false</c> (for a config built as a <see cref="JsonObject"/>).
    /// </summary>
    public static JsonObject WithOffKeys(JsonObject config)
    {
        ArgumentNullException.ThrowIfNull(config);
        foreach (string key in PluginPins.OffKeys)
        {
            config[key] = false;
        }

        return config;
    }

    /// <summary>
    /// The accepted list of a v2 launch test: <paramref name="version"/> pinning the guard (and nothing else).
    /// </summary>
    public static OpencodeVersions Accepted(string version = "2.4.2")
    {
        Dictionary<string, string> plugins = new(StringComparer.Ordinal) { [V2WorkerChecks.GuardName] = GuardHash };
        return OpencodeVersions.ForTestEntries([new OpencodeVersion(version, string.Empty, string.Empty, string.Empty, plugins)]);
    }

    /// <summary>
    /// The seams of a v2 launch that must pass the P3-05 checks: <paramref name="server"/> as the server (listing the
    /// guard of <paramref name="home"/> active), the guard-pinning accepted list, the sandbox probe answering "runs";
    /// and the run's wake (P3-09, spec K4) sent once, without the 3 retries 20 s apart, never through a real msg-relay
    /// (<see cref="WakeSeams.NoWait"/>). A wake test sets its own retries after this.
    /// </summary>
    public static void Launch(Options o, FakeV2Server server, string home)
    {
        ArgumentNullException.ThrowIfNull(o);
        ArgumentNullException.ThrowIfNull(server);
        server.PluginHome ??= home;
        o.ServerHandler = server;
        o.AcceptedVersions = Accepted(server.Version);
        o.SandboxProbe = () => null;
        WakeSeams.NoWait(o);
    }
}
