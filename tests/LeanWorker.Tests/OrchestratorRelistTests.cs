using System.Net;
using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// #228: after the create (and the checks after it) <c>LeanWorker opencode2 orchestrator</c> lists the track again; another
/// live orchestrator session created before its own (an older <c>time.created</c>; the same, and a lower id) holds the
/// track, so the own session is archived and the start refused (exit 2); a newer one does not. That list failing archives
/// and refuses too. With no state directory there is no lock, and this list still runs.
/// </summary>
[UnsupportedOSPlatform("windows")]
public sealed class OrchestratorRelistTests : IDisposable
{
    private const string RepoName = OrchestratorStartRig.RepoName;
    private const string ListTrack = OrchestratorStartRig.ListTrack;
    private const long CreatedAt = OrchestratorStartRig.CreatedAt;

    private static readonly string _lowestId = SessionMeta.SessionIdPrefix + new string('0', 24);
    private static readonly string _highestId = SessionMeta.SessionIdPrefix + new string('f', 24);

    private readonly OrchestratorStartRig _rig = new();

    public void Dispose() => _rig.Dispose();

    /// <summary>
    /// A live orchestrator session of the track with id <paramref name="id"/> and creation time <paramref name="created"/>.
    /// </summary>
    private static JsonObject Competitor(string id, long created, string directory)
    {
        SessionMeta meta = SessionMeta.ForOrchestrator(RepoName, "20261130-115959-orchestrator-0badc0de", 1, "/x/handoff.md");
        JsonObject session = FakeV2Server.Session(id, directory, meta.ToJson());
        session["time"]!["created"] = created;
        return session;
    }

    /// <summary>
    /// <paramref name="session"/> put on the server as the start's create arrives (after its I3 list, before the list after
    /// the create): another start's that got past I3 without the lock.
    /// </summary>
    private void AppearsAtCreate(JsonObject session)
    {
        FakeV2Server server = _rig.Server;
        server.Before = (request, _) =>
        {
            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath is "/api/session" && !server.Sessions.Contains(session))
            {
                server.Sessions.Add(session);
            }

            return Task.FromResult<HttpResponseMessage?>(null);
        };
    }

    public static TheoryData<string, bool> Competitors
    {
        get
        {
            return new()
            {
                { "older, higher id", true },
                { "same time, lower id", true },
                { "same time, higher id", false },
                { "newer, lower id", false },
            };
        }
    }

    [Theory]
    [MemberData(nameof(Competitors))]
    public async Task An_older_live_orchestrator_in_the_list_after_the_create_archives_the_own_session_and_refusesAsync(string how, bool refused)
    {
        string main = await _rig.NewRepoAsync();
        JsonObject other = how switch
        {
            "older, higher id" => Competitor(_highestId, CreatedAt - 1_000, main),
            "same time, lower id" => Competitor(_lowestId, CreatedAt, main),
            "same time, higher id" => Competitor(_highestId, CreatedAt, main),
            _ => Competitor(_lowestId, CreatedAt + 1_000, main),
        };
        AppearsAtCreate(other);
        _rig.Server.AnswersPatch = true;
        string otherId = other["id"]!.GetValue<string>();

        (int code, string stdout, string stderr) = await OrchestratorStartRig.RunAsync(_rig.Host(main));

        string id = _rig.CreatedId();
        Assert.NotEqual(otherId, id, StringComparer.Ordinal);
        Assert.Equal(2, _rig.Server.Lists.Count);
        // #285: a refusal ends with the archive and its read-back.
        // #490: a start that goes on ends with the model switch, after the list; a refused one never switches.
        Assert.Equal(ListTrack, _rig.Calls()[^(refused ? 3 : 2)]);
        Assert.Equal(refused ? 0 : 1, _rig.Calls().Count(c => c.EndsWith("/model", StringComparison.Ordinal)));
        await _rig.AssertLockFreeAsync();
        if (!refused)
        {
            Assert.True(code is 0, stderr);
            Assert.DoesNotContain(_rig.Server.Requests, r => r.Method is "PATCH");
            Assert.Contains($"session {id} ", stdout, StringComparison.Ordinal);
            return;
        }

        Assert.Equal(2, code);
        Assert.Empty(stdout);
        Assert.Equal(["PATCH /api/session/" + id, "GET /api/session/" + id], _rig.Calls()[^2..], StringComparer.Ordinal);
        Assert.True(JsonNode.DeepEquals(new JsonObject { ["archived"] = true }, JsonNode.Parse(Assert.Single(_rig.Server.Requests, r => r.Method is "PATCH").Body!)));
        Assert.NotNull(_rig.Server.Find(id)!["time"]!["archived"]);
        Assert.Contains($"track {RepoName} already has a live orchestrator session ({otherId}), created before this start's (I3); the new orchestrator session {id} is archived, and no orchestrator was started", stderr, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_list_after_the_create_that_fails_archives_the_own_session_and_refusesAsync(bool archiveAnswers)
    {
        string main = await _rig.NewRepoAsync();
        int lists = 0;
        _rig.Server.Before = (request, _) => Task.FromResult<HttpResponseMessage?>(request.Method == HttpMethod.Get && request.RequestUri!.PathAndQuery.StartsWith("/api/session?", StringComparison.Ordinal) && ++lists > 1
            ? FakeV2Server.Answer(HttpStatusCode.InternalServerError, "{\"error\":\"down\"}")
            : null);
        _rig.Server.AnswersPatch = archiveAnswers;

        (int code, string stdout, string stderr) = await OrchestratorStartRig.RunAsync(_rig.Host(main));

        Assert.Equal(2, code);
        Assert.Empty(stdout);
        string id = _rig.CreatedId();
        // #285: an answered archive is read back; a refused one (404) is not.
        string[] tail = archiveAnswers ? [ListTrack, "PATCH /api/session/" + id, "GET /api/session/" + id] : [ListTrack, "PATCH /api/session/" + id];
        Assert.Equal(tail, _rig.Calls()[^tail.Length..], StringComparer.Ordinal);
        Assert.Equal(archiveAnswers, _rig.Server.Find(id)!["time"]!["archived"] is not null);
        // m6: the list's failure, then "; track … (I3); the new orchestrator session …" (one helper for every archive-then-refuse).
        Assert.StartsWith("lean-worker opencode2 orchestrator: the opencode 2 ", stderr, StringComparison.Ordinal);
        Assert.Contains("HTTP 500", stderr, StringComparison.Ordinal);
        Assert.Contains($"; track {RepoName} could not be listed again after the create (I3); the new orchestrator session {id} " + (archiveAnswers ? "is archived" : "could not be archived ("), stderr, StringComparison.Ordinal);
        Assert.Contains((archiveAnswers ? "is archived" : "archive it by hand") + ", and no orchestrator was started", stderr, StringComparison.Ordinal);
    }

    private const string RelistFails = "the re-list failed here";
    private const string ArchiveFails = "the archive failed here";

    private static Exception Thrown(string kind, string message) =>
        kind is "UnauthorizedAccessException" ? new UnauthorizedAccessException(message) : new ArgumentException(message, nameof(message));

    /// <summary>
    /// m7: a re-list that throws <see cref="UnauthorizedAccessException"/> or <see cref="ArgumentException"/> (from the
    /// transport, not mapped to a refusal) archives the own session and refuses; an archive that throws one of them too
    /// keeps the re-list's reason in the message.
    /// </summary>
    [Theory]
    [InlineData("UnauthorizedAccessException", false)]
    [InlineData("ArgumentException", false)]
    [InlineData("UnauthorizedAccessException", true)]
    [InlineData("ArgumentException", true)]
    public async Task A_list_after_the_create_that_throws_access_or_argument_archives_the_own_session_and_refusesAsync(string kind, bool archiveThrows)
    {
        string main = await _rig.NewRepoAsync();
        int lists = 0;
        _rig.Server.Before = (request, _) =>
        {
            if (request.Method == HttpMethod.Get && request.RequestUri!.PathAndQuery.StartsWith("/api/session?", StringComparison.Ordinal) && ++lists > 1)
            {
                throw Thrown(kind, RelistFails);
            }

            if (archiveThrows && request.Method == HttpMethod.Patch)
            {
                throw Thrown(kind, ArchiveFails);
            }

            return Task.FromResult<HttpResponseMessage?>(null);
        };
        _rig.Server.AnswersPatch = true;

        (int code, string stdout, string stderr) = await OrchestratorStartRig.RunAsync(_rig.Host(main));

        Assert.Equal(2, code);
        Assert.Empty(stdout);
        string id = _rig.CreatedId();
        // #285: an archive that went through is read back; one that threw is not.
        string[] tail = archiveThrows ? [ListTrack, "PATCH /api/session/" + id] : [ListTrack, "PATCH /api/session/" + id, "GET /api/session/" + id];
        Assert.Equal(tail, _rig.Calls()[^tail.Length..], StringComparer.Ordinal);
        Assert.Equal(!archiveThrows, _rig.Server.Find(id)!["time"]!["archived"] is not null);
        // m6: the re-list's reason first, then "; track … (I3); the new orchestrator session …".
        Assert.Contains($"{Thrown(kind, RelistFails).Message}; track {RepoName} could not be listed again after the create (I3); the new orchestrator session {id} ", stderr, StringComparison.Ordinal);
        if (archiveThrows)
        {
            Assert.Contains($"could not be archived ({Thrown(kind, ArchiveFails).Message}); archive it by hand, and no orchestrator was started", stderr, StringComparison.Ordinal);
        }
        else
        {
            Assert.Contains($"the new orchestrator session {id} is archived, and no orchestrator was started", stderr, StringComparison.Ordinal);
        }

        await _rig.AssertLockFreeAsync();
    }

    [Fact]
    public async Task Without_a_state_directory_no_lock_is_taken_and_the_list_after_the_create_still_runsAsync()
    {
        string main = await _rig.NewRepoAsync();
        // The lock where it would be: a start that took it would be refused at once.
        await using FileStream held = await _rig.HoldAsync();
        AppearsAtCreate(Competitor(_lowestId, CreatedAt - 1_000, main));
        _rig.Server.AnswersPatch = true;

        (int code, string stdout, string stderr) = await OrchestratorStartRig.RunAsync(_rig.Host(main) with { StateRoot = null, LockWait = TimeSpan.Zero });

        Assert.Equal(2, code);
        Assert.Empty(stdout);
        Assert.DoesNotContain("the lock of track", stderr, StringComparison.Ordinal);
        string id = _rig.CreatedId();
        Assert.Contains($"track {RepoName} already has a live orchestrator session ({_lowestId}), created before this start's (I3); the new orchestrator session {id} is archived", stderr, StringComparison.Ordinal);
        Assert.Equal([ListTrack, "PATCH /api/session/" + id, "GET /api/session/" + id], _rig.Calls()[^3..], StringComparer.Ordinal);
        Assert.NotNull(_rig.Server.Find(id)!["time"]!["archived"]);
    }
}
