using System.Net;
using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// <c>LeanWorker opencode2 orchestrator</c> (<see cref="OrchestratorStartRig"/>): #354, a Claude record of the track that
/// cannot be judged (unreadable, a FIFO, no usable record, a pid that cannot be checked, another track named, a refused
/// session's file) refuses the start with exit 2 and names the file, before any server call; no file or a record whose
/// process is provably gone lets it go on. #355, a confirmation that fails after the create archives the session the
/// create answered with, then exit 2 (an archive that fails too: "archive it by hand"). #285, a server refusal (exit 8 or
/// 9) after the create keeps its exit code and detail with the archive note; the archive is read back, and a read-back
/// that shows the session not archived, finds nothing or fails says "archive it by hand".
/// </summary>
[UnsupportedOSPlatform("windows")]
public sealed class OrchestratorResidueTests : IDisposable
{
    private const string RepoName = OrchestratorStartRig.RepoName;
    private const string ListTrack = OrchestratorStartRig.ListTrack;
    private const int ClaudePid = OrchestratorStartRig.ClaudePid;

    private readonly OrchestratorStartRig _rig = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => _rig.Dispose();

    // ---- #354: a record that cannot be judged refuses the start

    /// <summary>
    /// A whole record of the track's file as the session-start hook writes it, naming <paramref name="track"/>, with
    /// <paramref name="takenBy"/> when given.
    /// </summary>
    private static JsonObject Whole(string track = RepoName, string? takenBy = null)
    {
        JsonObject o = new()
        {
            ["schema"] = 1,
            ["track"] = track,
            ["sessionId"] = "c0ffee",
            ["pid"] = ClaudePid,
            ["transcriptPath"] = null,
            ["startedAt"] = "2026-11-30T11:00:00Z",
            ["startTicks"] = OrchestratorStartRig.ClaudeTicks,
            ["bootId"] = FakeProcRoot.DefaultBoot,
        };
        if (takenBy is not null)
        {
            o["takenBy"] = takenBy;
        }

        return o;
    }

    /// <summary>
    /// The track's record file as <paramref name="how"/> says; the problem the refusal must name (null: not known
    /// exactly) and who it names (empty when the record names no one).
    /// </summary>
    private async Task<(string? Problem, string Who)> RecordAsync(string how)
    {
        string file = _rig.RecordFile;
        _ = Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        const string Holder = " (Claude session c0ffee, pid 4242)";
        if (how is "unreadable")
        {
            Assert.SkipWhen(Environment.UserName is "root", "root reads a file of mode 0000");
            await File.WriteAllTextAsync(file, Whole().ToJsonString(), Token);
            File.SetUnixFileMode(file, UnixFileMode.None);
            return (null, string.Empty);
        }

        if (how is "a FIFO")
        {
            await Fifo.MakeAsync(file);
            return (null, string.Empty);
        }

        if (how is "not JSON")
        {
            await File.WriteAllTextAsync(file, "{ not json", Token);
            return ("the record is not a JSON object", string.Empty);
        }

        if (how is "no pid")
        {
            JsonObject noPid = Whole();
            _ = noPid.Remove("pid");
            await File.WriteAllTextAsync(file, noPid.ToJsonString(), Token);
            return ("the record has no schema 1, track or pid", " (Claude session c0ffee, pid (unknown))");
        }

        if (how is "a pid that cannot be checked")
        {
            _rig.Proc.AddUnreadable(ClaudePid);
            await File.WriteAllTextAsync(file, Whole().ToJsonString(), Token);
            return ("its pid cannot be checked", Holder);
        }

        _rig.Proc.Add(ClaudePid, OrchestratorStartRig.ClaudeTicks, comm: "claude");
        if (how is "another track named")
        {
            await File.WriteAllTextAsync(file, Whole(RepoName + "/other").ToJsonString(), Token);
            return ("it names another track", Holder);
        }

        await File.WriteAllTextAsync(file, Whole(takenBy: "sess-holder").ToJsonString(), Token);
        return ("it is a refused session's file (takenBy), not a record", Holder);
    }

    [Theory]
    [InlineData("unreadable")]
    [InlineData("a FIFO")]
    [InlineData("not JSON")]
    [InlineData("no pid")]
    [InlineData("a pid that cannot be checked")]
    [InlineData("another track named")]
    [InlineData("a refused session's file")]
    public async Task A_record_of_the_track_that_cannot_be_judged_refuses_the_start_with_exit_2_and_names_the_fileAsync(string how)
    {
        string main = await _rig.NewRepoAsync();
        (string? problem, string who) = await RecordAsync(how);
        string file = _rig.RecordFile;
        EntryType type = PluginPins.Entry(file)!.Value.Type;

        (int code, string stdout, string stderr) = await OrchestratorStartRig.RunAsync(_rig.Host(main));

        Assert.Equal(2, code);
        Assert.Empty(stdout);
        string named = $"lean-worker opencode2 orchestrator: track {RepoName} has a Claude orchestrator record that cannot be judged: {file}{who}: ";
        Assert.StartsWith(named, stderr, StringComparison.Ordinal);
        if (problem is not null)
        {
            Assert.StartsWith(named + problem + " (I3); ", stderr, StringComparison.Ordinal);
        }

        Assert.Contains(" (I3); if no Claude session holds the track, remove that file and start again, or start under another track with --track <repo>/<name>", stderr, StringComparison.Ordinal);
        _ = Assert.Single(stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries));
        // Refused before the server is reached: no session created, and the file left as it was.
        Assert.Empty(_rig.Server.Requests);
        Assert.Equal(type, PluginPins.Entry(file)?.Type);
    }

    [Theory]
    [InlineData("no file")]
    [InlineData("pid gone")]
    [InlineData("pid reused")]
    public async Task No_record_file_or_a_record_whose_process_is_provably_gone_lets_the_start_go_onAsync(string how)
    {
        string main = await _rig.NewRepoAsync();
        if (how is not "no file")
        {
            if (how is "pid reused")
            {
                _rig.Proc.Add(ClaudePid, OrchestratorStartRig.ClaudeTicks + 1, comm: "claude");
            }

            _ = Directory.CreateDirectory(Path.GetDirectoryName(_rig.RecordFile)!);
            await File.WriteAllTextAsync(_rig.RecordFile, Whole().ToJsonString(), Token);
        }

        (int code, string stdout, string stderr) = await OrchestratorStartRig.RunAsync(_rig.Host(main));

        Assert.True(code is 0, stderr);
        Assert.Contains($"session {_rig.CreatedId()} ", stdout, StringComparison.Ordinal);
    }

    // ---- #355: a confirmation that fails after the create

    private static bool IsSessionGet(HttpRequestMessage request) =>
        request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.StartsWith("/api/session/", StringComparison.Ordinal);

    /// <summary>
    /// The first <c>GET /api/session/&lt;id&gt;</c> (the confirmation of the create) answered with <paramref name="status"/>;
    /// later ones (the archive's read-back) as the server has it.
    /// </summary>
    private void ConfirmAnswers(HttpStatusCode status)
    {
        int gets = 0;
        _rig.Server.Before = (request, _) => Task.FromResult<HttpResponseMessage?>(IsSessionGet(request) && ++gets is 1
            ? FakeV2Server.Answer(status, "{\"error\":\"confirm down\"}")
            : null);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task A_confirmation_that_fails_after_the_create_archives_the_session_by_the_create_answers_id_and_is_exit_2Async(HttpStatusCode status)
    {
        string main = await _rig.NewRepoAsync();
        ConfirmAnswers(status);
        _rig.Server.AnswersPatch = true;

        (int code, string stdout, string stderr) = await OrchestratorStartRig.RunAsync(_rig.Host(main));

        Assert.Equal(2, code);
        Assert.Empty(stdout);
        string id = _rig.CreatedId();
        Assert.Equal(["POST /api/session", "GET /api/session/" + id, "PATCH /api/session/" + id, "GET /api/session/" + id], _rig.Calls()[^4..], StringComparer.Ordinal);
        Assert.True(JsonNode.DeepEquals(new JsonObject { ["archived"] = true }, JsonNode.Parse(Assert.Single(_rig.Server.Requests, r => r.Method is "PATCH").Body!)));
        Assert.NotNull(_rig.Server.Find(id)!["time"]!["archived"]);
        Assert.Contains($"; the orchestrator session {id} the server answered the create with is archived, and no orchestrator was started", stderr, StringComparison.Ordinal);
        if (status is HttpStatusCode.InternalServerError)
        {
            Assert.Contains("HTTP 500", stderr, StringComparison.Ordinal);
        }

        await _rig.AssertLockFreeAsync();
    }

    [Fact]
    public async Task A_failed_confirmation_whose_archive_fails_too_says_archive_it_by_handAsync()
    {
        string main = await _rig.NewRepoAsync();
        ConfirmAnswers(HttpStatusCode.InternalServerError);
        // The PATCH is answered 404 (AnswersPatch off).

        (int code, string stdout, string stderr) = await OrchestratorStartRig.RunAsync(_rig.Host(main));

        Assert.Equal(2, code);
        Assert.Empty(stdout);
        string id = _rig.CreatedId();
        Assert.Equal(["POST /api/session", "GET /api/session/" + id, "PATCH /api/session/" + id], _rig.Calls()[^3..], StringComparer.Ordinal);
        Assert.Null(_rig.Server.Find(id)!["time"]!["archived"]);
        Assert.Contains($"; the orchestrator session {id} the server answered the create with could not be archived (", stderr, StringComparison.Ordinal);
        Assert.Contains("); archive it by hand, and no orchestrator was started", stderr, StringComparison.Ordinal);
    }

    /// <summary>
    /// m3: the create answered with another session's id (<see cref="LaunchException.NotAskedFor"/>): that session may be
    /// a live one, so it is not archived (no PATCH, no read-back) and the start is refused.
    /// </summary>
    [Fact]
    public async Task A_create_answered_with_another_session_archives_nothing_and_is_exit_2Async()
    {
        string main = await _rig.NewRepoAsync();
        string other = SessionMeta.SessionIdPrefix + new string('a', 24);
        FakeV2Server server = _rig.Server;
        server.Before = (request, _) =>
        {
            if (request.Method != HttpMethod.Post || request.RequestUri!.AbsolutePath is not "/api/session")
            {
                return Task.FromResult<HttpResponseMessage?>(null);
            }

            SessionMeta meta = SessionMeta.ForOrchestrator(RepoName, "20261130-115959-orchestrator-0badc0de", 1, "/x/handoff.md");
            JsonObject session = FakeV2Server.Session(other, main, meta.ToJson());
            server.Sessions.Add(session);
            return Task.FromResult<HttpResponseMessage?>(FakeV2Server.Answer(HttpStatusCode.OK, new JsonObject { ["data"] = session.DeepClone() }.ToJsonString()));
        };
        server.AnswersPatch = true;

        (int code, string stdout, string stderr) = await OrchestratorStartRig.RunAsync(_rig.Host(main));

        Assert.Equal(2, code);
        Assert.Empty(stdout);
        string id = _rig.CreatedId();
        Assert.NotEqual(other, id, StringComparer.Ordinal);
        // The create is the last call: no confirm GET, no PATCH of either session, no read-back.
        Assert.Equal("POST /api/session", _rig.Calls()[^1]);
        Assert.DoesNotContain(_rig.Server.Requests, r => r.Method is "PATCH");
        Assert.DoesNotContain(_rig.Calls(), c => c.EndsWith("/api/session/" + other, StringComparison.Ordinal));
        Assert.Null(server.Find(other)!["time"]!["archived"]);
        Assert.Contains($"the opencode 2 server created session {other} instead of {id}; the orchestrator session {other} the server answered the create with is not archived: whether the session asked for ({id}) is this start's own, mangled by the server, or another session's cannot be told; check it and archive it by hand, and no orchestrator was started", stderr, StringComparison.Ordinal);
        // #366: the code does not know whose session it is, so it no longer says.
        Assert.DoesNotContain("not this start's session", stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("is archived", stderr, StringComparison.Ordinal);
        await _rig.AssertLockFreeAsync();
    }

    /// <summary>
    /// m3: the create answered with the id asked for, but the confirm GET finds an existing session with that id that is
    /// not this start's (another directory: answered unchanged, <see cref="LaunchException.NotAskedFor"/>): it is not
    /// archived, and the start is refused with exit 2.
    /// </summary>
    [Fact]
    public async Task A_confirm_that_finds_an_existing_session_answered_unchanged_archives_nothing_and_is_exit_2Async()
    {
        string main = await _rig.NewRepoAsync();
        FakeV2Server server = _rig.Server;
        server.Before = (request, _) =>
        {
            if (!IsSessionGet(request))
            {
                return Task.FromResult<HttpResponseMessage?>(null);
            }

            // The session of that id as another start left it: in another directory.
            string asked = request.RequestUri!.AbsolutePath["/api/session/".Length..];
            SessionMeta meta = SessionMeta.ForOrchestrator(RepoName, "20261130-115959-orchestrator-0badc0de", 1, "/x/handoff.md");
            JsonObject existing = FakeV2Server.Session(asked, "/elsewhere", meta.ToJson());
            return Task.FromResult<HttpResponseMessage?>(FakeV2Server.Answer(HttpStatusCode.OK, new JsonObject { ["data"] = existing }.ToJsonString()));
        };
        server.AnswersPatch = true;

        (int code, string stdout, string stderr) = await OrchestratorStartRig.RunAsync(_rig.Host(main));

        Assert.Equal(2, code);
        Assert.Empty(stdout);
        string id = _rig.CreatedId();
        Assert.Equal(["POST /api/session", "GET /api/session/" + id], _rig.Calls()[^2..], StringComparer.Ordinal);
        Assert.DoesNotContain(_rig.Server.Requests, r => r.Method is "PATCH");
        Assert.Contains($"the opencode 2 session {id} is not the one the launcher asked for (", stderr, StringComparison.Ordinal);
        Assert.Contains($"; an existing session with this id is answered unchanged; the orchestrator session {id} the server answered the create with is not archived: whether the session asked for ({id}) is this start's own, mangled by the server, or another session's cannot be told; check it and archive it by hand, and no orchestrator was started", stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("not this start's session", stderr, StringComparison.Ordinal);
        await _rig.AssertLockFreeAsync();
    }

    // ---- #285: exit 8 and 9 kept after the create, and the archive read back

    private const string RefusedMessage = "the version here is refused (test)";
    private const string RefusedDetail = "the detail of the refusal (test)";

    /// <summary>
    /// The plugin list at the git root after the create (its second read) refused as <paramref name="exit"/> says: 8, the
    /// password refused (HTTP 401); 9, a version refusal thrown by the transport.
    /// </summary>
    private void PluginCheckAfterCreateRefused(int exit)
    {
        int reads = 0;
        HttpResponseMessage? Refused(HttpRequestMessage request)
        {
            if (request.Method != HttpMethod.Get || !request.RequestUri!.PathAndQuery.StartsWith("/api/plugin?", StringComparison.Ordinal) || ++reads < 2)
            {
                return null;
            }

            return exit is 8
                ? FakeV2Server.Answer(HttpStatusCode.Unauthorized, "{}")
                : throw new HttpRequestException("refused by the test", new LaunchRefusedException(LaunchRefused.VersionRefused, RefusedMessage, RefusedDetail));
        }

        _rig.Server.Before = (request, _) => Task.FromResult(Refused(request));
    }

    [Theory]
    [InlineData(8)]
    [InlineData(9)]
    public async Task A_server_refusal_in_the_check_after_the_create_keeps_its_exit_code_and_detail_with_the_archive_noteAsync(int exit)
    {
        string main = await _rig.NewRepoAsync();
        PluginCheckAfterCreateRefused(exit);
        _rig.Server.AnswersPatch = true;

        (int code, string stdout, string stderr) = await OrchestratorStartRig.RunAsync(_rig.Host(main));

        Assert.Equal(exit, code);
        Assert.Empty(stdout);
        string id = _rig.CreatedId();
        Assert.Equal(["PATCH /api/session/" + id, "GET /api/session/" + id], _rig.Calls()[^2..], StringComparer.Ordinal);
        Assert.NotNull(_rig.Server.Find(id)!["time"]!["archived"]);
        string[] lines = stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length);
        Assert.StartsWith("lean-worker opencode2 orchestrator: ", lines[0], StringComparison.Ordinal);
        Assert.StartsWith("lean-worker: ", lines[1], StringComparison.Ordinal);
        string note = $"; the new orchestrator session {id} is archived, and no orchestrator was started";
        if (exit is 9)
        {
            Assert.Equal("lean-worker opencode2 orchestrator: " + RefusedMessage, lines[0]);
            Assert.Equal("lean-worker: " + RefusedDetail + note, lines[1]);
        }
        else
        {
            Assert.Contains("the server refused the password (HTTP 401); check the password file" + note, lines[1], StringComparison.Ordinal);
            Assert.EndsWith(note, lines[1], StringComparison.Ordinal);
        }

        await _rig.AssertLockFreeAsync();
    }

    [Fact]
    public async Task A_password_refusal_of_the_list_after_the_create_keeps_exit_8_and_names_the_listAsync()
    {
        string main = await _rig.NewRepoAsync();
        int lists = 0;
        _rig.Server.Before = (request, _) => Task.FromResult<HttpResponseMessage?>(request.Method == HttpMethod.Get && request.RequestUri!.PathAndQuery.StartsWith("/api/session?", StringComparison.Ordinal) && ++lists > 1
            ? FakeV2Server.Answer(HttpStatusCode.Unauthorized, "{}")
            : null);
        _rig.Server.AnswersPatch = true;

        (int code, string stdout, string stderr) = await OrchestratorStartRig.RunAsync(_rig.Host(main));

        Assert.Equal(8, code);
        Assert.Empty(stdout);
        string id = _rig.CreatedId();
        Assert.Equal([ListTrack, "PATCH /api/session/" + id, "GET /api/session/" + id], _rig.Calls()[^3..], StringComparer.Ordinal);
        string[] lines = stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length);
        Assert.Contains("the server refused the password (HTTP 401)", lines[1], StringComparison.Ordinal);
        Assert.EndsWith($"; track {RepoName} could not be listed again after the create (I3); the new orchestrator session {id} is archived, and no orchestrator was started", lines[1], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("archives", "is archived, and no orchestrator was started")]
    [InlineData("keeps it unarchived", "is not archived (the server answered the archive, but the session reads back not archived); archive it by hand, and no orchestrator was started")]
    [InlineData("read-back finds nothing", "is not confirmed archived (the server answered the archive, but GET finds no such session); check it and archive it by hand, and no orchestrator was started")]
    [InlineData("read-back fails", "is not confirmed archived (the server answered the archive, but reading it back failed: ")]
    public async Task The_archive_is_read_back_and_only_a_session_read_back_archived_is_archivedAsync(string how, string expected)
    {
        FakeV2Server.ArchiveEffect effect = how switch
        {
            "archives" => FakeV2Server.ArchiveEffect.Archives,
            "keeps it unarchived" => FakeV2Server.ArchiveEffect.KeepsUnarchived,
            "read-back finds nothing" => FakeV2Server.ArchiveEffect.ReadBackFindsNothing,
            _ => FakeV2Server.ArchiveEffect.ReadBackFails,
        };
        string main = await _rig.NewRepoAsync();
        int lists = 0;
        _rig.Server.Before = (request, _) => Task.FromResult<HttpResponseMessage?>(request.Method == HttpMethod.Get && request.RequestUri!.PathAndQuery.StartsWith("/api/session?", StringComparison.Ordinal) && ++lists > 1
            ? FakeV2Server.Answer(HttpStatusCode.InternalServerError, "{\"error\":\"down\"}")
            : null);
        _rig.Server.AnswersPatch = true;
        _rig.Server.PatchArchive = effect;

        (int code, string stdout, string stderr) = await OrchestratorStartRig.RunAsync(_rig.Host(main));

        Assert.Equal(2, code);
        Assert.Empty(stdout);
        string id = _rig.CreatedId();
        Assert.Equal([ListTrack, "PATCH /api/session/" + id, "GET /api/session/" + id], _rig.Calls()[^3..], StringComparer.Ordinal);
        Assert.Contains($"the new orchestrator session {id} {expected}", stderr, StringComparison.Ordinal);
        if (effect is FakeV2Server.ArchiveEffect.ReadBackFails)
        {
            Assert.Contains("HTTP 500", stderr, StringComparison.Ordinal);
            Assert.Contains("); archive it by hand, and no orchestrator was started", stderr, StringComparison.Ordinal);
        }

        Assert.Equal(effect is FakeV2Server.ArchiveEffect.Archives, stderr.Contains("is archived,", StringComparison.Ordinal));
    }
}
