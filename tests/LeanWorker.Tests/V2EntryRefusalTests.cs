using System.Runtime.Versioning;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// #350: <c>V2Client.RunAsync</c>'s guard-active check before the run client starts, with and without the opencode 2
/// version entry it needs. Both runs end at that check: no client is started.
/// </summary>
[UnsupportedOSPlatform("windows")]
public sealed class V2EntryRefusalTests : IDisposable
{
    private const string NoEntry = "has no opencode 2 version entry";

    private readonly TempDirs _dirs = new();

    public void Dispose() => _dirs.Dispose();

    private async Task<(LaunchException Refusal, string Work)> RefusedRunAsync(FakeV2Server server, OpencodeVersion? entry)
    {
        string home = ResolvedPath.Of(_dirs.Create("lw-entry-home"));
        string work = ResolvedPath.Of(_dirs.Create("lw-entry-wt"));
        string runDir = ResolvedPath.Of(_dirs.Create("lw-entry-run"));
        Options o = new()
        {
            Opencode2Server = V2Connection.ForTest(new Uri(FakeV2Server.Url), "pw", "lean-worker-opencode2.service", "2.4.2", server),
            OwnerTrack = "repo/entry",
            Opencode2Home = V2Home.Create(home, []),
            Opencode2Entry = entry,
            Opencode2PasswordFile = Path.Combine(home, "server.password"),
        };
        RunSpec spec = new(
            RunDir: runDir, Provider: "anthropic", Model: "claude-haiku-4-5", Effort: "medium", Variant: null, Tools: ["Read"],
            Allowed: [], Denied: [], Budget: 2m, WrapUp: false, PermissionMode: "acceptEdits",
            McpConfig: null, SystemFile: null, ReplaceSystemPrompt: false, Mode: "bare", CacheTtl: "5m", KeepClaudeMd: true,
            KeepMemory: true, KeepHooks: false, KeepUserEnv: false, ClaudeSettings: null, ProviderInfo: new Provider("anthropic", o: null));
        V2Client client = V2Client.For(o, spec, work, Path.Combine(runDir, "stderr.txt"))!;

        LaunchException refusal = await Assert.ThrowsAsync<LaunchException>(async () => await client.RunAsync(
            "task", Path.Combine(runDir, "stream.jsonl"), Path.Combine(runDir, "stderr.txt"), 1, meter: null!, new Outcome(), live: null, []));
        return (refusal, work);
    }

    [Fact]
    public async Task A_run_without_a_version_entry_is_refused_naming_the_unchecked_directoryAsync()
    {
        using FakeV2Server server = new();

        (LaunchException refusal, string work) = await RefusedRunAsync(server, entry: null);

        Assert.Equal("the guard-active check before the run client starts has no opencode 2 version entry, so whether the guard is active for " + work + " cannot be checked (M1, spec P2)", refusal.Message);
        _ = Assert.Single(server.Creates);
        Assert.DoesNotContain(server.Requests, r => r.PathAndQuery.StartsWith("/api/plugin", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_run_with_a_version_entry_goes_on_to_the_plugin_check_and_is_not_refused_for_the_entryAsync()
    {
        // No plugin listed, so the check itself refuses and the run ends there.
        using FakeV2Server server = new() { Plugins = _ => [] };
        OpencodeVersion entry = new("2.4.2", string.Empty, string.Empty, string.Empty, new Dictionary<string, string>(StringComparer.Ordinal) { [V2WorkerChecks.GuardName] = "sha256-x" });

        (LaunchException refusal, _) = await RefusedRunAsync(server, entry);

        Assert.DoesNotContain(NoEntry, refusal.Message, StringComparison.Ordinal);
        Assert.Contains(server.Requests, r => r.PathAndQuery.StartsWith("/api/plugin", StringComparison.Ordinal));
    }
}
