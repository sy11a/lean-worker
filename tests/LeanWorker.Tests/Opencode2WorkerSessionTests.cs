using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// P3-03 (spec I4, L1): a v2 launch with an owner track that passes the checks creates its worker session after
/// status.json exists (the create body holds id, metadata and location only; no directory header), confirms it with a
/// get, records its id as <c>session_id</c> in status.json, and then stops at the "not built yet" stub (exit 2) without
/// starting the worker. The server is <see cref="FakeV2Server"/> through Options.ServerHandler; the folders are those
/// of <see cref="RunHardeningOpencode2Tests"/>. (Its own class: RunHardeningOpencode2Tests is at its coupling limit.)
/// </summary>
[Collection("launcher-process-state")]
[UnsupportedOSPlatform("windows")]
public sealed class Opencode2WorkerSessionTests : IDisposable
{
    private const string NotBuiltYet = "the opencode 2 runtime is not built yet (phase 3)";
    private const string Track = "repo/oc2";

    private readonly TempDirs _dirs = new();

    public void Dispose() => _dirs.Dispose();

    /// <summary>
    /// The v2 home's global config passes V3 (update disabled, no plugin).
    /// </summary>
    internal static void WriteValidGlobalConfig(string home)
    {
        string configFolder = Path.Combine(home, ".config", "opencode");
        _ = Directory.CreateDirectory(configFolder);
        File.WriteAllText(Path.Combine(configFolder, "opencode.json"), "{\"update\":\"disable\"}\n");
    }

    /// <summary>
    /// The worktree the run made (the one of <paramref name="repo"/> that is not the repository itself).
    /// </summary>
    private static async Task<string> RunWorktreeAsync(string repo)
    {
        Git.Result list = await Git.RunResultAsync(repo, "worktree", "list", "--porcelain") ?? throw new InvalidOperationException("git did not run");
        return Assert.Single(list.Stdout.Split('\n').Where(l => l.StartsWith("worktree ", StringComparison.Ordinal)).Select(l => l["worktree ".Length..]),
            p => !string.Equals(ResolvedPath.Of(p), ResolvedPath.Of(repo), StringComparison.Ordinal));
    }

    /// <summary>
    /// The create body: exactly id, metadata and location.directory; the worker's metadata keys in order.
    /// </summary>
    private static void AssertCreateBody(JsonObject body, string id, string run, string runDir, string worktree)
    {
        Assert.Equal(["id", "metadata", "location"], body.Select(kv => kv.Key), StringComparer.Ordinal);
        Assert.Equal(["directory"], body["location"]!.AsObject().Select(kv => kv.Key), StringComparer.Ordinal);
        Assert.Equal(id, body["id"]!.GetValue<string>());
        Assert.Equal(ResolvedPath.Of(worktree), ResolvedPath.Of(body["location"]!["directory"]!.GetValue<string>()));
        JsonObject meta = body["metadata"]!.AsObject();
        Assert.Equal(["track", "role", "run", "owner", "generation", "runDir"], meta.Select(kv => kv.Key), StringComparer.Ordinal);
        Assert.Equal(Track, meta["track"]!.GetValue<string>());
        Assert.Equal("worker", meta["role"]!.GetValue<string>());
        Assert.Equal(run, meta["run"]!.GetValue<string>());
        Assert.Equal(Track, meta["owner"]!.GetValue<string>());
        Assert.Equal(1, meta["generation"]!.GetValue<int>());
        Assert.Equal(ResolvedPath.Of(runDir), ResolvedPath.Of(meta["runDir"]!.GetValue<string>()));
    }

    [Fact]
    public async Task A_v2_launch_that_passes_the_checks_creates_its_worker_session_records_it_and_stops_at_the_stubAsync()
    {
        (string repo, string root) = await RunHardeningOpencode2Tests.NewRepoAsync(_dirs);
        (string config, string state, string home) = RunHardeningOpencode2Tests.Opencode2Files(_dirs, RunHardeningOpencode2Tests.RuntimeJson());
        WriteValidGlobalConfig(home);
        // The run's worktree goes beside the repository (Workspace); removed with the temp folders.
        _dirs.Track(Path.Combine(Path.GetDirectoryName(repo)!, ".worktrees", Path.GetFileName(repo)));
        string marker = Path.Combine(_dirs.Create("lw-oc2-mark"), "worker-ran");
        using FakeV2Server server = new();

        // A LaunchException that is not a refusal: exit 2 (Program).
        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await RunHardeningOpencode2Tests.LaunchAsync(root,
            "touch '" + marker + "'\n" + RunHardeningOpencode2Tests.OpencodeSuccess, (config, state), o =>
            {
                o.Name = "job";
                o.Worktree = "oc2-wt";
                o.WorktreeBase = "HEAD";
                o.Opencode = "v2";
                o.OwnerTrack = Track;
                o.ServerHandler = server;
                o.AcceptedVersions = OpencodeVersions.ForTest(["2.4.2"]);
            }));

        Assert.StartsWith(NotBuiltYet, ex.Message, StringComparison.Ordinal);
        Assert.Contains("2.4.2", ex.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(marker), "the worker ran");
        string runDir = Path.GetDirectoryName(Assert.Single(Directory.GetFiles(root, "status.json", SearchOption.AllDirectories)))!;
        string run = Path.GetFileName(runDir);
        string id = SessionMeta.SessionId(Track, run);
        Assert.Equal(["GET /api/info", "POST /api/session", "GET /api/session/" + id], server.Requests.Select(r => r.Method + " " + r.PathAndQuery), StringComparer.Ordinal);
        Assert.False(server.Creates[0].DirectoryHeader, "the x-opencode-directory header was sent");
        AssertCreateBody(JsonNode.Parse(server.Creates[0].Body!)!.AsObject(), id, run, runDir, await RunWorktreeAsync(repo));
        JsonObject status = StatusFileAssert.Read(runDir);
        Assert.Equal(id, status["session_id"]!.GetValue<string>());
        Assert.Equal(Track, status["owner_track"]!.GetValue<string>());
        Assert.Equal(id, Assert.Single(server.Sessions)["id"]!.GetValue<string>());
    }
}
