using System.Globalization;
using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Harness;

/// <summary>
/// The identity of v2 sessions (spec I3, I4, I5, I7; plan P3-03) against the real opencode 2.4.2 server in a temp home:
/// HX-I4-worker-metadata, HX-I5-no-owner and HX-I3-track-taken. The launcher (<see cref="Launcher.RunAsync"/> with
/// <c>--opencode v2</c>) and <c>opencode2 orchestrator</c> (<see cref="OrchestratorCommand.RunAsync"/>) run in-process
/// in the folders of a <see cref="V2LaunchRig"/>, with 2.4.2 in an accepted list given in-process and the server's
/// process as the listener; the process environment is changed for the call only, so the cases run alone
/// (<see cref="LauncherInProcessDefinition"/>).
/// </summary>
[Collection(LauncherInProcessDefinition.Name)]
[UnsupportedOSPlatform("windows")]
public sealed class IdentityCases : IAsyncDisposable
{
    private const string OwnerTrack = V2LaunchRig.Track;

    private readonly V2LaunchRig _rig = new();

    private static CancellationToken Cancel => V2LaunchRig.Cancel;

    /// <summary>
    /// Spec I4, I7: a worker session the launcher created on the real 2.4.2 server carries exactly the launcher's
    /// metadata (track and owner the owner track, role worker, the run, generation 1, the run dir) and is not archived.
    /// With 55 other root sessions created before the launch and 55 after it (so it is the 56th in either listing
    /// order, over 60 either way), TrackSessions pages the real list by cursor and finds it on the second page.
    /// </summary>
    [Fact]
    public async Task HX_I4_worker_metadataAsync()
    {
        OpencodeServer server = await _rig.StartPassingServerAsync();
        using OpencodeApi raw = server.Api(directory: null);
        await CreateOthersAsync(raw, 55);

        string id = await _rig.PassingLaunchAsync(OwnerTrack);

        await CreateOthersAsync(raw, 55);
        await AssertWorkerMetadataAsync(raw, id);
        List<List<string>> pages = await TrackPagesAsync(server);
        Assert.True(pages.Count >= 3, "pages read: " + pages.Count.ToString(CultureInfo.InvariantCulture));
        Assert.Equal(1, pages.FindIndex(ids => ids.Contains(id, StringComparer.Ordinal)));
        Assert.All(pages.Take(2), ids => Assert.Equal(Opencode2Api.PageSize, ids.Count));

        await _rig.FinishAsync();
    }

    /// <summary>
    /// Spec I5: a v2 launch with no owner track (no option, no track variable, no calling session) passes the server
    /// checks and then exits 2 with I5's refusal; the server's sessions are the same before and after (no session was
    /// created), and no run was written.
    /// </summary>
    [Fact]
    public async Task HX_I5_no_ownerAsync()
    {
        OpencodeServer server = await _rig.StartPassingServerAsync();
        using OpencodeApi raw = server.Api(directory: null);
        await CreateOthersAsync(raw, 2);
        IReadOnlyList<string> before = await AllSessionIdsAsync(raw);

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await _rig.LaunchAsync(_rig.Accepted, ownerTrack: null));

        Assert.Equal(OwnerKeys.NoTrackRefusal, ex.Message);
        IReadOnlyList<string> after = await AllSessionIdsAsync(raw);
        Assert.Equal(2, before.Count);
        Assert.Equal(before.Order(StringComparer.Ordinal), after.Order(StringComparer.Ordinal), StringComparer.Ordinal);
        _rig.AssertNoRun();

        await _rig.FinishAsync();
    }

    /// <summary>
    /// Spec I3: <c>opencode2 orchestrator</c> in a git repository creates the track's orchestrator session (exit 0,
    /// the id and the TUI line printed); a second start on the live track is refused (exit 2) and creates nothing;
    /// after the first session is archived (<c>PATCH /api/session/&lt;id&gt; {archived: true}</c>, as MEASURED.md's
    /// HX-R3-succession did) a new start is allowed and gets a new session. P3-12 (spec R1): an orchestrator start
    /// requires <c>lean-worker-reload</c> pinned in the version entry and listed active, so the rig pins it beside the
    /// guard and the server gets the unit's lean-worker variables (<see cref="ReloadPin.Pin"/>).
    /// </summary>
    [Fact]
    public async Task HX_I3_track_takenAsync()
    {
        ReloadPin.Pin(_rig);
        OpencodeServer server = await _rig.StartPassingServerAsync();
        await ReloadPin.WaitActiveAsync(server);
        string repo = await NewRepoAsync("hx-repo");
        using OpencodeApi raw = server.Api(directory: null);

        string id = await FirstOrchestratorAsync(server, raw, repo);
        IReadOnlyList<string> live = await AllSessionIdsAsync(raw);

        (int second, string secondOut, string secondErr) = await OrchestratorAsync(repo);

        Assert.Equal(2, second);
        Assert.Empty(secondOut);
        Assert.Contains("track hx-repo already has a live orchestrator session (" + id + " generation 1) (I3)", secondErr, StringComparison.Ordinal);
        Assert.Equal(live.Order(StringComparer.Ordinal), (await AllSessionIdsAsync(raw)).Order(StringComparer.Ordinal), StringComparer.Ordinal);

        OpencodeApi.Answer archive = await raw.SendAsync(HttpMethod.Patch, "/api/session/" + id, new JsonObject { ["archived"] = true }, Cancel);
        Assert.True(archive.Status is 204, "archive: " + archive);

        (int third, string thirdOut, string thirdErr) = await OrchestratorAsync(repo);

        Assert.True(third is 0, "the start after the archive: " + thirdErr);
        Assert.NotEqual(id, SessionIdOf(thirdOut), StringComparer.Ordinal);
        Assert.False(server.HasExited, "the server stopped:\n" + server.Output);

        await _rig.FinishAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _rig.DisposeAsync();
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// The pages a lookup read, as the session ids of each.
    /// </summary>
    private sealed class RecordingPages(ISessionPages inner) : ISessionPages
    {
        public List<List<string>> Ids { get; } = [];

        public async Task<SessionPage> ListSessionsAsync(string? cursor, CancellationToken cancellationToken)
        {
            SessionPage page = await inner.ListSessionsAsync(cursor, cancellationToken);
            Ids.Add([.. page.Sessions.Select(s => s.Id)]);
            return page;
        }
    }

    /// <summary>
    /// The launcher's session <paramref name="id"/> as the server answers it: the worker metadata of the one run, and
    /// not archived.
    /// </summary>
    private async Task AssertWorkerMetadataAsync(OpencodeApi raw, string id)
    {
        OpencodeApi.Answer answer = await raw.SendAsync(HttpMethod.Get, "/api/session/" + id, body: null, Cancel);
        Assert.True(answer.Status is 200, "GET /api/session/" + id + ": " + answer);
        JsonObject session = answer.Json!["data"]!.AsObject();
        string runDir = Path.GetDirectoryName(Assert.Single(Directory.GetFiles(_rig.Records, "status.json", SearchOption.AllDirectories)))!;
        JsonObject expected = new()
        {
            ["track"] = OwnerTrack,
            ["role"] = "worker",
            ["run"] = Path.GetFileName(runDir),
            ["owner"] = OwnerTrack,
            ["generation"] = 1,
            ["runDir"] = Path.GetFullPath(runDir),
        };
        Assert.True(JsonNode.DeepEquals(expected, session["metadata"]), "the session's metadata: " + session["metadata"]?.ToJsonString());
        Assert.Equal(SessionMeta.SessionId(OwnerTrack, Path.GetFileName(runDir)), id);
        Assert.Null(session["time"]?["archived"]);
    }

    /// <summary>
    /// TrackSessions of <see cref="OwnerTrack"/> through the launcher's client on the verified connection: it finds the
    /// one worker session; returns the ids of every page it read.
    /// </summary>
    private async Task<List<List<string>>> TrackPagesAsync(OpencodeServer server)
    {
        V2Connection connection = await new ServerProbe(listener: ListenerIdentity.Process(server.ProcessId)).ConnectAsync(server.Url, _rig.Home.Password, V2LaunchRig.Unit, Cancel);
        using Opencode2Api api = new(connection);
        RecordingPages pages = new(api);
        TrackSessions found = await TrackSessions.FindAsync(pages, OwnerTrack, Cancel);
        TrackSession only = Assert.Single(found.Sessions);
        Assert.Equal(SessionMeta.Worker, only.Meta.Role);
        Assert.Equal(pages.Ids.Count, found.Pages);
        return pages.Ids;
    }

    /// <summary>
    /// The first start on the track: exit 0, the TUI line, and the session on the server with role orchestrator and
    /// the repository's track. Returns its id.
    /// </summary>
    private async Task<string> FirstOrchestratorAsync(OpencodeServer server, OpencodeApi raw, string repo)
    {
        (int code, string stdout, string stderr) = await OrchestratorAsync(repo);
        Assert.True(code is 0, "the first start: " + stderr);
        string id = SessionIdOf(stdout);
        string[] lines = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(Path.Combine(_rig.Home.Home, "bin", "opencode") + " --server " + ServerProbe.Shown(server.Url) + " -s " + id, lines[1]);
        OpencodeApi.Answer created = await raw.SendAsync(HttpMethod.Get, "/api/session/" + id, body: null, Cancel);
        Assert.True(created.Status is 200, created.ToString());
        JsonNode metadata = created.Json!["data"]!["metadata"]!;
        Assert.Equal("orchestrator", metadata["role"]!.GetValue<string>());
        Assert.Equal("hx-repo", metadata["track"]!.GetValue<string>());
        return id;
    }

    /// <summary>
    /// <c>opencode2 orchestrator</c> in-process in <paramref name="cwd"/> with the checks of a v2 launch (runtime.json
    /// and this user's v1 folders from the launch environment, 2.4.2 accepted, the listener the server's process); the
    /// same accepted list is the one whose entry must pin <c>lean-worker-reload</c> (R1).
    /// </summary>
    private async Task<(int Code, string Stdout, string Stderr)> OrchestratorAsync(string cwd)
    {
        await using StringWriter output = new();
        await using StringWriter error = new();
        int pid = _rig.Server!.ProcessId;
        OpencodeVersions accepted = _rig.Accepted;
        OrchestratorCommand.Host host = new(cwd,
            async token => await Opencode2Runtime.ConnectAsync(RuntimeConfig.FromEnvironment(), V2Home.ThisUsersV1Folders(), accepted,
                handler: null, ListenerIdentity.Process(pid), token),
            TimeProvider.System)
        {
            Versions = accepted,
        };
        int code;
        using (_rig.LaunchEnvironment(cwd))
        {
            code = await OrchestratorCommand.RunAsync([], output, error, host);
        }

        Assert.DoesNotContain(_rig.Home.Password, output + "\n" + error, StringComparison.Ordinal);
        return (code, output.ToString(), error.ToString());
    }

    /// <summary>
    /// Creates <paramref name="count"/> root sessions that are not the launcher's (no metadata, or another track's).
    /// </summary>
    private async Task CreateOthersAsync(OpencodeApi api, int count)
    {
        for (int i = 0; i < count; i++)
        {
            JsonObject body = new() { ["id"] = MeasureRig.NewId("ses_"), ["location"] = new JsonObject { ["directory"] = _rig.Home.Work } };
            if (i % 5 is 0)
            {
                body["metadata"] = new JsonObject { ["track"] = "hx-other", ["note"] = "not the launcher's shape" };
            }

            OpencodeApi.Answer answer = await api.SendAsync(HttpMethod.Post, "/api/session", body, Cancel);
            Assert.True(answer.Status is 200, "POST /api/session: " + answer);
        }
    }

    /// <summary>
    /// The ids of every root session (archived or not), all pages.
    /// </summary>
    private static async Task<IReadOnlyList<string>> AllSessionIdsAsync(OpencodeApi api)
    {
        List<string> ids = [];
        string query = "/api/session?parentID=null&limit=50";
        for (int page = 0; page < 20; page++)
        {
            OpencodeApi.Answer answer = await api.SendAsync(HttpMethod.Get, query, body: null, Cancel);
            Assert.True(answer.Status is 200, "GET " + query + ": " + answer);
            ids.AddRange(answer.Json!["data"]!.AsArray().Select(s => s!["id"]!.GetValue<string>()));
            if (answer.Json["cursor"]?["next"] is not JsonValue next || next.GetValue<string>() is not { Length: > 0 } cursor)
            {
                return ids;
            }

            query = "/api/session?cursor=" + Uri.EscapeDataString(cursor) + "&limit=50";
        }

        Assert.Fail("more than 20 pages of sessions");
        return ids;
    }

    /// <summary>
    /// A git repository <paramref name="name"/> in the case's root with one commit.
    /// </summary>
    private async Task<string> NewRepoAsync(string name)
    {
        string repo = Directory.CreateDirectory(Path.Combine(_rig.Home.Root, name)).FullName;
        string[][] commands =
        [
            ["init", "-q", "-b", "main"],
            ["-c", "user.name=T", "-c", "user.email=t@example.com", "-c", "commit.gpgsign=false", "commit", "-q", "--allow-empty", "-m", "base"],
        ];
        foreach (string[] args in commands)
        {
            Git.Result result = await Git.RunResultAsync(repo, args) ?? throw new InvalidOperationException("git did not run");
            Assert.True(result.ExitCode is 0, "git " + string.Join(' ', args) + ": " + result.Stderr);
        }

        return repo;
    }

    /// <summary>
    /// The session id in the first line <c>opencode2 orchestrator</c> printed.
    /// </summary>
    private static string SessionIdOf(string stdout)
    {
        string first = stdout.Split('\n')[0];
        const string marker = "opencode2 orchestrator: session ";
        Assert.StartsWith(marker, first, StringComparison.Ordinal);
        return first[marker.Length..].Split(' ')[0];
    }
}
