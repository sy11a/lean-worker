using System.Runtime.CompilerServices;
using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// P3-03 and P3-04 (spec I4, L1, L2): a v2 launch with an owner track that passes the checks creates its worker session
/// after status.json exists (the create body holds id, metadata, location, and the worker's agent and model; no
/// directory header), confirms it with a get, puts the system notes as the session's instruction entry, records its id
/// as <c>session_id</c> in status.json, subscribes to <c>GET /api/event</c> and only then starts the run client
/// (<c>&lt;home&gt;/bin/opencode run --server ...</c>). The run's verdict, usage and turns come from the session's
/// events; the client's stdout is kept as <c>run.log</c> and never metered (a v1-style step there with a huge usage
/// changes nothing). The server is <see cref="FakeV2Server"/> through Options.ServerHandler; the folders are those of
/// <see cref="RunHardeningOpencode2Tests"/>. (Its own class: RunHardeningOpencode2Tests is at its coupling limit.)
/// </summary>
[Collection("launcher-process-state")]
[UnsupportedOSPlatform("windows")]
public sealed class Opencode2WorkerSessionTests : IDisposable
{
    private const string Track = "repo/oc2";
    private const string ModelId = "claude-haiku-4-5";

    /// <summary>
    /// The wake's I7 lookup of the owner's orchestrator session (P3-09): the first page of the root sessions not archived.
    /// </summary>
    internal static readonly string WakeList = "GET /api/session?parentID=null&archived=false&limit=" + Opencode2Api.PageSize.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// A v1 step on the client's stdout with a usage that would blow any budget if it were metered.
    /// </summary>
    private const string HugeV1Step = """{"type":"step_finish","sessionID":"s1","part":{"id":"p1","reason":"stop","tokens":{"input":999999999999,"output":999999999,"reasoning":0,"cache":{"write":0,"read":0}}}}""";

    private readonly TempDirs _dirs = new();

    public void Dispose() => _dirs.Dispose();

    /// <summary>
    /// The v2 home's global config passes V3 (update disabled, the off keys false, no plugin).
    /// </summary>
    internal static void WriteValidGlobalConfig(string home)
    {
        string configFolder = Path.Combine(home, ".config", "opencode");
        _ = Directory.CreateDirectory(configFolder);
        File.WriteAllText(Path.Combine(configFolder, "opencode.json"), V2Fixture.MinimalConfig + "\n");
    }

    /// <summary>
    /// The run client of the v2 home: <c>&lt;home&gt;/bin/opencode</c>, a link (as install writes it) to a script that
    /// reads its prompt, writes its <c>OPENCODE_PASSWORD</c> into <paramref name="marker"/> (outside the run dir), prints
    /// a v1 step with a huge usage and exits.
    /// </summary>
    private static void WriteClient(TempDirs dirs, string home, string marker)
    {
        string script = Path.Combine(dirs.Create("lw-oc2-client"), "opencode");
        File.WriteAllText(script, "#!/bin/sh\ncat >/dev/null\nprintf '%s' \"${OPENCODE_PASSWORD-}\" > '" + marker + "'\nprintf '%s\\n' '" + HugeV1Step + "'\n");
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        _ = Directory.CreateDirectory(Path.Combine(home, "bin"));
        _ = File.CreateSymbolicLink(Path.Combine(home, "bin", "opencode"), script);
    }

    /// <summary>
    /// The folder the run's worktrees go in (beside <paramref name="repo"/>, Workspace); the run removes its clean
    /// worktree when it ends, so the create body's directory is checked against this folder.
    /// </summary>
    private static string WorktreesOf(string repo) => Path.Combine(Path.GetDirectoryName(repo)!, ".worktrees", Path.GetFileName(repo));

    /// <summary>
    /// The create body: id, metadata and location.directory (a worktree of the run), then the worker's agent and
    /// model by id; the worker's metadata keys in order.
    /// </summary>
    private static void AssertCreateBody(JsonObject body, string id, string run, string runDir, string worktrees)
    {
        Assert.Equal(["id", "metadata", "location", "agent", "model", "permissions"], body.Select(kv => kv.Key), StringComparer.Ordinal);
        Assert.Equal(["directory"], body["location"]!.AsObject().Select(kv => kv.Key), StringComparer.Ordinal);
        Assert.Equal(id, body["id"]!.GetValue<string>());
        Assert.Equal(WorkerSessionBody.WorkerAgent, body["agent"]!.GetValue<string>());
        Assert.Equal(ModelId, body["model"]!["id"]!.GetValue<string>());
        Assert.Equal("anthropic", body["model"]!["providerID"]!.GetValue<string>());
        string directory = body["location"]!["directory"]!.GetValue<string>();
        Assert.StartsWith(Path.GetFullPath(worktrees) + Path.DirectorySeparatorChar, Path.GetFullPath(directory), StringComparison.Ordinal);
        JsonObject meta = body["metadata"]!.AsObject();
        Assert.Equal(["track", "role", "run", "owner", "generation", "runDir"], meta.Select(kv => kv.Key), StringComparer.Ordinal);
        Assert.Equal(Track, meta["track"]!.GetValue<string>());
        Assert.Equal("worker", meta["role"]!.GetValue<string>());
        Assert.Equal(run, meta["run"]!.GetValue<string>());
        Assert.Equal(Track, meta["owner"]!.GetValue<string>());
        Assert.Equal(1, meta["generation"]!.GetValue<int>());
        Assert.Equal(ResolvedPath.Of(runDir), ResolvedPath.Of(meta["runDir"]!.GetValue<string>()));
    }

    /// <summary>
    /// What the event stream saw when the follower subscribed.
    /// </summary>
    internal sealed class AtSubscribe
    {
        public bool ClientHadRun { get; set; }

        public string? StatusSessionId { get; set; }
    }

    /// <summary>
    /// The session's events: connected; then, once the client ran, one step of 1000 input tokens with the text DONE and
    /// the session's success (the session shows busy from the subscription and idle before its end, as 2.4.2 does). The
    /// worker's session is the one with role worker (a wake test lists an orchestrator session before it).
    /// </summary>
    private static async IAsyncEnumerable<JsonObject> SessionEventsAsync(FakeV2Server server, string records, string marker, AtSubscribe seen,
                                                                         [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        JsonObject session = server.Sessions.First(s => s["metadata"]?["role"]?.GetValue<string>() is SessionMeta.Worker);
        string id = session["id"]!.GetValue<string>();
        session["time"]!["busy"] = 1;
        seen.ClientHadRun = File.Exists(marker);
        // T6 (P3-06): a v2 run's status.json is in its record under <state>/runs/<track@>/<run>/, not in the repository.
        string status = Assert.Single(Directory.GetFiles(records, "status.json", SearchOption.AllDirectories));
        seen.StatusSessionId = JsonNode.Parse(await File.ReadAllTextAsync(status, cancellationToken))?["session_id"]?.GetValue<string>();
        yield return V2Events.Connected();
        for (int i = 0; i < 1500 && !File.Exists(marker); i++)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(20), TimeProvider.System, cancellationToken);
        }

        yield return V2Events.Started(id);
        yield return V2Events.StepStarted(id, "msg_1", ModelId);
        yield return V2Events.StepEnded(id, "msg_1", 1000);
        yield return V2Events.TextEnded(id, "msg_1", "DONE");
        session["time"]!["idle"] = 2;
        yield return V2Events.Succeeded(id);
        await Task.Delay(TimeSpan.FromMinutes(2), TimeProvider.System, cancellationToken);
    }

    /// <summary>
    /// One launch: the repository, the run dir, the session id and the exit code.
    /// </summary>
    internal sealed record Launched(string Repo, string RunDir, string Id, int Code, string State);

    /// <summary>
    /// The owner track of every launch here.
    /// </summary>
    internal const string LaunchTrack = Track;

    /// <summary>
    /// The folder a v2 run of <see cref="Track"/> keeps its record in: <c>&lt;state&gt;/runs/repo@oc2</c> (T6).
    /// </summary>
    private static string TrackRecords(string state) => Path.Combine(state, "runs", "repo@oc2");

    /// <summary>
    /// A v2 launch against <paramref name="server"/> in folders of <paramref name="dirs"/> with the client of
    /// <see cref="WriteClient"/> touching <paramref name="clientRan"/> and the v1 opencode on PATH touching
    /// <paramref name="stubRan"/>, then <paramref name="configure"/> on the options (after the fixture's seams; a wake
    /// test sets its own there).
    /// </summary>
    internal static async Task<Launched> LaunchAsync(TempDirs dirs, FakeV2Server server, string clientRan, string stubRan, AtSubscribe seen, Action<Options>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(dirs);
        ArgumentNullException.ThrowIfNull(server);
        (string repo, string root) = await RunHardeningOpencode2Tests.NewRepoAsync(dirs);
        (string config, string state, string home) = RunHardeningOpencode2Tests.Opencode2Files(dirs, RunHardeningOpencode2Tests.RuntimeJson());
        WriteValidGlobalConfig(home);
        // The run's worktree goes beside the repository (Workspace); removed with the temp folders.
        dirs.Track(WorktreesOf(repo));
        WriteClient(dirs, home, clientRan);
        server.Events = token => SessionEventsAsync(server, TrackRecords(state), clientRan, seen, token);
        (int code, string stdout) = await RunHardeningOpencode2Tests.LaunchAsync(root, "touch '" + stubRan + "'\n" + RunHardeningOpencode2Tests.OpencodeSuccess, (config, state), o =>
        {
            o.Name = "job";
            o.Worktree = "oc2-wt";
            o.WorktreeBase = "HEAD";
            o.Opencode = "v2";
            o.OwnerTrack = Track;
            V2Fixture.Launch(o, server, home);
            configure?.Invoke(o);
        });
        string runDir = RunAsyncGolden.RunDirFrom(stdout);
        return new Launched(repo, runDir, SessionMeta.SessionId(Track, Path.GetFileName(runDir)), code, state);
    }

    /// <summary>
    /// The server's calls in order: the check's info, the plugin list (D16 item 2), create, confirm, the instruction
    /// entry, the plugin list for the session's location (M1), the identity read and the event stream; the create body
    /// (with the floor, echoed on the confirm) and the instructions.
    /// </summary>
    private static void AssertCalls(FakeV2Server server, Launched run)
    {
        string[] calls = [.. server.Requests.Select(r => r.Method + " " + r.PathAndQuery)];
        string put = "PUT /api/experimental/session/" + run.Id + "/instructions/entries/" + Opencode2Runtime.InstructionKey;
        string directory = JsonNode.Parse(server.Creates[0].Body!)!["location"]!["directory"]!.GetValue<string>();
        string at = "GET /api/plugin?" + Uri.EscapeDataString("location[directory]") + "=" + Uri.EscapeDataString(directory);
        Assert.Equal(["GET /api/info", "GET /api/plugin", "POST /api/session", "GET /api/session/" + run.Id, put, at, "GET /api/info", "GET /api/event"], calls.Take(8), StringComparer.Ordinal);
        // The plugin check for the session's location is the last call of the run; the wake's one send (P3-09, no
        // orchestrator session on the track: the I7 listing, then the archived listing of #260, no retry) follows it and is
        // the very last.
        Assert.Equal([at, WakeList, WakeList.Replace("archived=false", "archived=true", StringComparison.Ordinal)], calls[^3..], StringComparer.Ordinal);
        Assert.NotNull(JsonNode.Parse(server.Creates[0].Body!)!["permissions"]);
        Assert.False(server.Creates[0].DirectoryHeader, "the x-opencode-directory header was sent");
        AssertCreateBody(JsonNode.Parse(server.Creates[0].Body!)!.AsObject(), run.Id, Path.GetFileName(run.RunDir), run.RunDir, WorktreesOf(run.Repo));
        Assert.Contains(RunAsyncGolden.Notes, Assert.Single(server.Instructions!).Value, StringComparison.Ordinal);
        Assert.Equal(run.Id, Assert.Single(server.Sessions)["id"]!.GetValue<string>());
    }

    /// <summary>
    /// <paramref name="events"/>, after noting the run's private git dir copy (and, with <paramref name="spoil"/>,
    /// writing its branch ref over).
    /// </summary>
    private static async IAsyncEnumerable<JsonObject> WithCopyAsync(FakeV2Server server, IAsyncEnumerable<JsonObject> events, bool spoil, Action copied,
                                                                    [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        string runDir = JsonNode.Parse(server.Creates[0].Body!)!["metadata"]!["runDir"]!.GetValue<string>();
        string copy = Path.Combine(runDir, "sandbox", "git");
        string head = Path.Combine(copy, "HEAD");
        if (File.Exists(head))
        {
            copied();
            if (spoil)
            {
                string branch = (await File.ReadAllTextAsync(head, cancellationToken)).Trim()["ref: ".Length..];
                await File.WriteAllTextAsync(Path.Combine(copy, branch), "not-a-commit\n", cancellationToken);
            }
        }

        await foreach (JsonObject e in events.WithCancellation(cancellationToken))
        {
            yield return e;
        }
    }

    /// <summary>
    /// #234: the run's verdict follows the import of the private git dir copy. While the "worker" works, the copy's
    /// branch is left alone (the control) or made to hold no commit; the session succeeds either way.
    /// </summary>
    [Theory]
    [InlineData(false, "success")]
    [InlineData(true, "error")]
    public async Task A_failed_import_of_the_private_git_copy_fails_the_runAsync(bool spoil, string status)
    {
        string marks = _dirs.Create("lw-oc2-mark");
        string clientRan = Path.Combine(marks, "client-ran");
        using FakeV2Server server = new() { Pid = Environment.ProcessId, Instructions = new(StringComparer.Ordinal) };
        bool copied = false;

        Launched launched = await LaunchAsync(_dirs, server, clientRan, Path.Combine(marks, "v1-stub-ran"), new AtSubscribe(), o =>
        {
            o.PermissionMode = "bypassPermissions";
            Func<CancellationToken, IAsyncEnumerable<JsonObject>> events = server.Events!;
            server.Events = token => WithCopyAsync(server, events(token), spoil, () => copied = true, token);
        });

        JsonObject summary = RunAsyncGolden.Summary(launched.RunDir);
        string notes = summary["notes"]?.ToJsonString() ?? string.Empty;
        Assert.True(copied, "the git-writing run made no private git dir copy: " + notes);
        Assert.Equal(status, summary["status"]!.GetValue<string>());
        Assert.Equal(spoil, notes.Contains("not a commit sha", StringComparison.Ordinal));
        Assert.Equal(spoil, launched.Code is not 0);
    }

    [Fact]
    public async Task A_v2_launch_creates_and_confirms_its_session_puts_the_instructions_records_the_id_follows_then_starts_the_client_and_ends_with_the_sessionAsync()
    {
        string marks = _dirs.Create("lw-oc2-mark");
        string clientRan = Path.Combine(marks, "client-ran");
        string stubRan = Path.Combine(marks, "v1-stub-ran");
        AtSubscribe seen = new();
        using FakeV2Server server = new() { Pid = Environment.ProcessId, Instructions = new(StringComparer.Ordinal) };

        Launched launched = await LaunchAsync(_dirs, server, clientRan, stubRan, seen);

        AssertCalls(server, launched);
        (string runDir, string id) = (launched.RunDir, launched.Id);

        // session_id was in status.json and the client had not run when the follower subscribed; the client ran then.
        Assert.Equal(id, seen.StatusSessionId);
        Assert.False(seen.ClientHadRun, "the run client started before the event stream was open");
        Assert.True(File.Exists(clientRan), "the run client did not run");
        Assert.False(File.Exists(stubRan), "the v1 opencode on PATH ran");

        // The end, the usage and the turns are the session's; run.log is kept and never metered (L2).
        JsonObject summary = RunAsyncGolden.Summary(runDir);
        string launcherLog = Path.Combine(runDir, "stderr.txt.launcher");
        string why = "status " + summary["status"]!.ToJsonString() + ", reason " + summary["terminal_reason"]?.ToJsonString() + ", notes " + summary["notes"]?.ToJsonString()
                     + "\n" + (File.Exists(launcherLog) ? await File.ReadAllTextAsync(launcherLog, TestContext.Current.CancellationToken) : "(no launcher log)");
        Assert.True(launched.Code is 0, why);
        Assert.Equal("success", summary["status"]!.GetValue<string>());
        Assert.Equal(1, summary["num_turns"]!.GetValue<int>());
        Assert.Equal(id, summary["session_id"]!.GetValue<string>());
        Assert.True(summary["total_cost_usd"]!.GetValue<decimal>() < 1m, summary["total_cost_usd"]!.ToJsonString());
        Assert.Contains("step_finish", await File.ReadAllTextAsync(Path.Combine(runDir, "run.log"), TestContext.Current.CancellationToken), StringComparison.Ordinal);
        JsonObject status = StatusFileAssert.Read(runDir);
        Assert.Equal(id, status["session_id"]!.GetValue<string>());
        // T6: the record is <state>/runs/<track@>/<run>/.
        Assert.Equal(ResolvedPath.Of(TrackRecords(launched.State)), ResolvedPath.Of(Path.GetDirectoryName(runDir)!));
        Assert.Equal(Track, status["owner_track"]!.GetValue<string>());
    }

    /// <summary>
    /// Spec L1 (operator decision #232): after a full v2 launch the run client got the server's password (the password
    /// file's) as <c>OPENCODE_PASSWORD</c>, and none of the launch's written files holds it: not <c>command.txt</c>,
    /// <c>stderr.txt.launcher</c>, <c>status.json</c>, <c>summary.json</c>, <c>run.log</c>, nor any other file of the
    /// runs root (the run dir, the ledger, the index).
    /// </summary>
    [Fact]
    public async Task The_server_password_reaches_the_run_client_and_none_of_the_launch_written_filesAsync()
    {
        string marks = _dirs.Create("lw-oc2-mark");
        string clientRan = Path.Combine(marks, "client-ran");
        string stubRan = Path.Combine(marks, "v1-stub-ran");
        using FakeV2Server server = new() { Pid = Environment.ProcessId, Instructions = new(StringComparer.Ordinal) };

        Launched launched = await LaunchAsync(_dirs, server, clientRan, stubRan, new AtSubscribe());

        Assert.True(launched.Code is 0, "status " + RunAsyncGolden.Summary(launched.RunDir)["status"]?.ToJsonString());
        Assert.Equal(RunHardeningOpencode2Tests.PasswordText, await File.ReadAllTextAsync(clientRan, TestContext.Current.CancellationToken));
        Assert.All((string[])["command.txt", "stderr.txt.launcher", "status.json", "summary.json", "run.log"],
            name => Assert.True(File.Exists(Path.Combine(launched.RunDir, name)), name + " was not written"));
        string root = Path.Combine(launched.Repo, ".lean-worker");
        // The state's runs folder holds the record (T6) and the index pointer; the password file beside it is the source.
        IEnumerable<string> written = Directory.GetFiles(launched.RunDir, "*", SearchOption.AllDirectories)
            .Concat(Directory.GetFiles(root, "*", SearchOption.AllDirectories))
            .Concat(Directory.GetFiles(Path.Combine(launched.State, "runs"), "*", SearchOption.AllDirectories));
        string[] files = [.. written.Select(f => Path.GetFullPath(f)).Distinct(StringComparer.Ordinal)];
        Assert.All(files, file =>
            Assert.False(File.ReadAllText(file).Contains(RunHardeningOpencode2Tests.PasswordText, StringComparison.Ordinal), file + " holds the server's password"));
    }
}
