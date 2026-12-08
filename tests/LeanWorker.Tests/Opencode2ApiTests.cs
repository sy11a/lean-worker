using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The launcher's client of the opencode 2 server (Opencode2Api, spec I4, I7, L1) against <see cref="FakeV2Server"/>
/// through <see cref="V2Connection.ForTest"/>: the create body (id, metadata, location and nothing else, no directory
/// header), the confirm of a create, a get's 404, the list's query (the filters on the first page, the cursor alone
/// after), the failures (401, 403, no answer in time and a transport error: exit 8; any other status or shape: exit 2),
/// the 4 MiB answer cap, and the password in no exception message.
/// </summary>
public sealed class Opencode2ApiTests : IDisposable
{
    private const string Password = "pw-api-secret-7f3a";
    private const string Unit = "lean-worker-opencode2.service";
    private const string WorkDir = "/work/repo";
    private const string Down = "opencode 2 server at http://127.0.0.1:4296 does not answer; start lean-worker-opencode2.service";

    private static readonly SessionMeta _meta = SessionMeta.ForWorker("repo/name", "20261130-120000-job", 1, "/work/repo/.lean-worker/runs/20261130-120000-job");

    private readonly FakeV2Server _server = new();
    private readonly Opencode2Api _api;

    public Opencode2ApiTests() => _api = Api(_server);

    public void Dispose()
    {
        _api.Dispose();
        _server.Dispose();
    }

    private static Opencode2Api Api(FakeV2Server server, TimeSpan? timeout = null) =>
        new(V2Connection.ForTest(new Uri(FakeV2Server.Url), Password, Unit, "2.4.2", server), timeout);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static string Id => _meta.SessionId();

    /// <summary>
    /// The three calls by name.
    /// </summary>
    public static TheoryData<string> Calls => ["create", "get", "list"];

    /// <summary>
    /// Metadata of an existing session with our id that is not ours: none (""), another generation, another run dir.
    /// </summary>
    public static TheoryData<string> OtherMetadata
    {
        get
        {
            return
            [
                string.Empty,
                SessionMeta.ForWorker("repo/name", "20261130-120000-job", 2, "/work/repo/.lean-worker/runs/20261130-120000-job").ToJson().ToJsonString(),
                SessionMeta.ForWorker("repo/name", "20261130-120000-job", 1, "/elsewhere/20261130-120000-job").ToJson().ToJsonString(),
            ];
        }
    }

    /// <summary>
    /// The server answers every request with <paramref name="status"/> and <paramref name="body"/>.
    /// </summary>
    private void AnswerAll(HttpStatusCode status, string body) => _server.Before = (_, _) => Task.FromResult<HttpResponseMessage?>(FakeV2Server.Answer(status, body));

    /// <summary>
    /// The server answers the requests of <paramref name="method"/> with what <paramref name="answer"/> makes.
    /// </summary>
    private void Answer(HttpMethod method, Func<HttpResponseMessage> answer) =>
        _server.Before = (request, _) => Task.FromResult<HttpResponseMessage?>(request.Method == method ? answer() : null);

    /// <summary>
    /// The server never answers (until the call's own limit cancels it).
    /// </summary>
    private void Hang()
    {
        _server.Before = async (_, token) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, TimeProvider.System, token);
            return null;
        };
    }

    private static HttpResponseMessage SessionAnswer(string id) =>
        FakeV2Server.Answer(HttpStatusCode.OK, new JsonObject { ["data"] = FakeV2Server.Session(id, WorkDir, _meta.ToJson()) }.ToJsonString());

    /// <summary>
    /// The two steps the production callers take (#355, #364): the create, then the confirm of its answer.
    /// </summary>
    private async Task<SessionInfo> CreateThenConfirmAsync()
    {
        SessionInfo created = await _api.CreateSessionAsync(Id, _meta, WorkDir, Token);
        return await _api.ConfirmAsync(created, Id, _meta, WorkDir, Token);
    }

    private static async Task<object?> CallAsync(Opencode2Api api, string call)
    {
        return call switch
        {
            "create" => await api.CreateSessionAsync(Id, _meta, WorkDir, Token),
            "get" => await api.GetSessionAsync(Id, Token),
            _ => await api.ListSessionsAsync(cursor: null, Token),
        };
    }

    /// <summary>
    /// <paramref name="call"/> fails with exactly a <typeparamref name="T"/>, whose message and detail hold no password.
    /// </summary>
    private static async Task<T> FailsAsync<T>(Func<Task> call)
        where T : LaunchException
    {
        T ex = await Assert.ThrowsAsync<T>(call);
        string detail = ex is LaunchRefusedException refused ? refused.Detail ?? string.Empty : string.Empty;
        Assert.DoesNotContain(Password, ex.Message + detail + ex, StringComparison.Ordinal);
        return ex;
    }

    // ---- create

    [Fact]
    public async Task Create_sends_only_id_metadata_and_location_with_basic_auth_and_no_directory_headerAsync()
    {
        SessionInfo created = await _api.CreateSessionAsync(Id, _meta, WorkDir, Token);

        FakeV2Server.Seen post = Assert.Single(_server.Requests);
        Assert.Equal("POST", post.Method);
        Assert.Equal("/api/session", post.PathAndQuery);
        JsonObject body = JsonNode.Parse(post.Body!)!.AsObject();
        Assert.Equal(["id", "metadata", "location"], body.Select(kv => kv.Key), StringComparer.Ordinal);
        Assert.Equal(Id, body["id"]!.GetValue<string>());
        Assert.True(JsonNode.DeepEquals(_meta.ToJson(), body["metadata"]), body.ToJsonString());
        Assert.True(JsonNode.DeepEquals(new JsonObject { ["directory"] = WorkDir }, body["location"]), body.ToJsonString());
        Assert.False(post.DirectoryHeader, "the x-opencode-directory header was sent");
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("opencode:" + Password)), post.Authorization);
        Assert.Equal(Id, created.Id);
        Assert.Equal(WorkDir, created.Directory);
    }

    [Fact]
    public async Task CreateConfirmed_creates_then_gets_and_returns_the_confirmed_sessionAsync()
    {
        SessionInfo confirmed = await CreateThenConfirmAsync();

        Assert.Equal(["POST /api/session", "GET /api/session/" + Id], _server.Requests.Select(r => r.Method + " " + r.PathAndQuery), StringComparer.Ordinal);
        Assert.Equal(Id, confirmed.Id);
        Assert.Equal(_meta, SessionMeta.Read(confirmed.Metadata!, Id));
    }

    [Fact]
    public async Task CreateConfirmed_accepts_an_existing_session_that_is_this_very_oneAsync()
    {
        _server.Sessions.Add(FakeV2Server.Session(Id, WorkDir, _meta.ToJson()));

        SessionInfo confirmed = await CreateThenConfirmAsync();

        Assert.Equal(Id, confirmed.Id);
        _ = Assert.Single(_server.Sessions);
    }

    [Fact]
    public async Task CreateConfirmed_refuses_a_create_that_answers_another_idAsync()
    {
        Answer(HttpMethod.Post, () => SessionAnswer("ses_other"));

        LaunchException ex = await FailsAsync<LaunchException>(async () => await CreateThenConfirmAsync());

        Assert.Equal($"the opencode 2 server created session ses_other instead of {Id}", ex.Message);
    }

    [Fact]
    public async Task CreateConfirmed_refuses_a_get_that_answers_another_idAsync()
    {
        Answer(HttpMethod.Get, () => SessionAnswer("ses_other"));

        LaunchException ex = await FailsAsync<LaunchException>(async () => await CreateThenConfirmAsync());

        Assert.Contains("(the get answered session ses_other)", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CreateConfirmed_refuses_a_session_the_get_does_not_findAsync()
    {
        Answer(HttpMethod.Get, () => FakeV2Server.Answer(HttpStatusCode.NotFound, "{}"));

        LaunchException ex = await FailsAsync<LaunchException>(async () => await CreateThenConfirmAsync());

        Assert.Equal($"the opencode 2 session {Id} was created but GET /api/session/{Id} does not find it", ex.Message);
    }

    [Fact]
    public async Task CreateConfirmed_refuses_an_existing_archived_sessionAsync()
    {
        _server.Sessions.Add(FakeV2Server.Session(Id, WorkDir, _meta.ToJson(), archived: true));

        LaunchException ex = await FailsAsync<LaunchException>(async () => await CreateThenConfirmAsync());

        Assert.Equal($"the opencode 2 session {Id} is not the one the launcher asked for (it is archived); an existing session with this id is answered unchanged", ex.Message);
    }

    [Theory]
    [MemberData(nameof(OtherMetadata))]
    public async Task CreateConfirmed_refuses_an_existing_session_with_other_or_no_metadataAsync(string metadata)
    {
        _server.Sessions.Add(FakeV2Server.Session(Id, WorkDir, metadata.Length is 0 ? null : JsonNode.Parse(metadata)!.AsObject()));

        LaunchException ex = await FailsAsync<LaunchException>(async () => await CreateThenConfirmAsync());

        Assert.Contains("(its metadata is not the one sent)", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CreateConfirmed_refuses_an_existing_session_with_foreign_metadataAsync()
    {
        _server.Sessions.Add(FakeV2Server.Session(Id, WorkDir, new JsonObject { ["track"] = "repo/name", ["mine"] = true }));

        LaunchException ex = await FailsAsync<LaunchException>(async () => await CreateThenConfirmAsync());

        Assert.Contains("has the unknown key \"mine\"", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CreateConfirmed_refuses_an_existing_session_in_another_directoryAsync()
    {
        _server.Sessions.Add(FakeV2Server.Session(Id, "/work/other", _meta.ToJson()));

        LaunchException ex = await FailsAsync<LaunchException>(async () => await CreateThenConfirmAsync());

        Assert.Contains("(its directory is /work/other, not /work/repo)", ex.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// #355 (m3): a confirmation that finds a session not this create's (the create answered another id; an existing
    /// session with this id answered unchanged) sets <see cref="LaunchException.NotAskedFor"/>; one whose GET fails or
    /// finds nothing does not (the session asked for may still be this create's).
    /// </summary>
    [Theory]
    [InlineData("the create answers another id", true)]
    [InlineData("the get answers another id", true)]
    [InlineData("an existing archived session", true)]
    [InlineData("an existing session in another directory", true)]
    [InlineData("an existing session with no metadata", true)]
    [InlineData("an existing session with unknown-key metadata", true)]
    [InlineData("the get fails", false)]
    [InlineData("the get finds nothing", false)]
    public async Task CreateConfirmed_sets_NotAskedFor_only_for_a_session_that_is_not_this_createsAsync(string how, bool notAskedFor)
    {
        if (how is "the create answers another id")
        {
            Answer(HttpMethod.Post, () => SessionAnswer("ses_other"));
        }
        else if (how is "the get answers another id")
        {
            Answer(HttpMethod.Get, () => SessionAnswer("ses_other"));
        }
        else if (how is "the get fails")
        {
            Answer(HttpMethod.Get, () => FakeV2Server.Answer(HttpStatusCode.InternalServerError, "{\"error\":\"down\"}"));
        }
        else if (how is "the get finds nothing")
        {
            Answer(HttpMethod.Get, () => FakeV2Server.Answer(HttpStatusCode.NotFound, "{}"));
        }
        else
        {
            _server.Sessions.Add(how switch
            {
                "an existing archived session" => FakeV2Server.Session(Id, WorkDir, _meta.ToJson(), archived: true),
                "an existing session in another directory" => FakeV2Server.Session(Id, "/work/other", _meta.ToJson()),
                "an existing session with unknown-key metadata" => FakeV2Server.Session(Id, WorkDir, new JsonObject { ["track"] = "repo/name", ["mine"] = true }),
                _ => FakeV2Server.Session(Id, WorkDir, metadata: null),
            });
        }

        LaunchException ex = await Assert.ThrowsAnyAsync<LaunchException>(async () => await CreateThenConfirmAsync());

        Assert.Equal(notAskedFor, ex.NotAskedFor);
        Assert.Equal(typeof(LaunchException), ex.GetType());
        string expected = how switch
        {
            "the create answers another id" => $"the opencode 2 server created session ses_other instead of {Id}",
            "the get fails" => "HTTP 500",
            "the get finds nothing" => $"the opencode 2 session {Id} was created but GET /api/session/{Id} does not find it",
            "an existing session with unknown-key metadata" => $"the opencode 2 session {Id} is not the one the launcher asked for (its metadata is not the one sent (the metadata of session {Id} has the unknown key \"mine\")",
            _ => $"the opencode 2 session {Id} is not the one the launcher asked for (",
        };
        Assert.Contains(expected, ex.Message, StringComparison.Ordinal);
    }

    // ---- get and list

    [Fact]
    public async Task Get_of_an_unknown_session_is_null_and_of_a_known_one_the_sessionAsync()
    {
        _server.Sessions.Add(FakeV2Server.Session("ses_known", WorkDir, metadata: null));

        Assert.Null(await _api.GetSessionAsync("ses_unknown", Token));
        Assert.Equal("ses_known", (await _api.GetSessionAsync("ses_known", Token))!.Id);
    }

    [Fact]
    public async Task The_first_list_page_sends_the_filters_and_the_later_pages_only_the_cursorAsync()
    {
        for (int i = 0; i < 60; i++)
        {
            _server.Sessions.Add(FakeV2Server.Session("ses_n" + i.ToString(CultureInfo.InvariantCulture), WorkDir, metadata: null));
        }

        SessionMeta mine = SessionMeta.ForOrchestrator("repo", "20261130-120000-orchestrator-0a1b2c3d", 1, "/work/repo/.lean-worker/handoff.md");
        _server.Sessions.Insert(55, FakeV2Server.Session(mine.SessionId(), WorkDir, mine.ToJson()));
        _server.Sessions.Insert(10, FakeV2Server.Session("ses_gone", WorkDir, mine.ToJson(), archived: true));

        TrackSessions found = await TrackSessions.FindAsync(_api, "repo", Token);

        Assert.Equal(2, found.Pages);
        Assert.Equal(mine.SessionId(), Assert.Single(found.Sessions).Info.Id);
        Assert.Equal(2, _server.Lists.Count);
        Assert.Equal("/api/session?parentID=null&archived=false&limit=50", _server.Lists[0].PathAndQuery);
        string later = _server.Lists[1].PathAndQuery;
        Assert.StartsWith("/api/session?cursor=", later, StringComparison.Ordinal);
        Assert.EndsWith("&limit=50", later, StringComparison.Ordinal);
        Assert.DoesNotContain("parentID", later, StringComparison.Ordinal);
        Assert.DoesNotContain("archived", later, StringComparison.Ordinal);
    }

    // ---- failures: exit 8

    [Theory]
    [MemberData(nameof(Calls))]
    public async Task A_refused_password_is_exit_8_for_every_callAsync(string call)
    {
        foreach (HttpStatusCode status in new[] { HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden })
        {
            AnswerAll(status, "{}");

            LaunchRefusedException ex = await FailsAsync<LaunchRefusedException>(async () => await CallAsync(_api, call));

            Assert.Equal(LaunchRefused.ServerDown, ex.ExitCode);
            Assert.Equal(Down, ex.Message);
            Assert.Contains("the server refused the password (HTTP " + ((int)status).ToString(CultureInfo.InvariantCulture) + ")", ex.Detail, StringComparison.Ordinal);
        }
    }

    [Theory]
    [MemberData(nameof(Calls))]
    public async Task No_answer_in_time_is_exit_8Async(string call)
    {
        Hang();
        using Opencode2Api slow = Api(_server, TimeSpan.FromMilliseconds(200));

        LaunchRefusedException ex = await FailsAsync<LaunchRefusedException>(async () => await CallAsync(slow, call));

        Assert.Equal(LaunchRefused.ServerDown, ex.ExitCode);
        Assert.Equal(Down, ex.Message);
        Assert.EndsWith("no answer within 0.2 s", ex.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_transport_error_is_exit_8Async()
    {
        _server.Before = (_, _) => throw new HttpRequestException("connection reset by peer");

        LaunchRefusedException ex = await FailsAsync<LaunchRefusedException>(async () => await _api.GetSessionAsync(Id, Token));

        Assert.Equal(LaunchRefused.ServerDown, ex.ExitCode);
        Assert.Contains("connection reset by peer", ex.Detail, StringComparison.Ordinal);
    }

    // ---- failures: exit 2

    [Theory]
    [InlineData("create", HttpStatusCode.InternalServerError, "POST /api/session")]
    [InlineData("create", HttpStatusCode.NotFound, "POST /api/session")]
    [InlineData("create", HttpStatusCode.Created, "POST /api/session")]
    [InlineData("get", HttpStatusCode.BadRequest, "GET /api/session/")]
    [InlineData("list", HttpStatusCode.NotFound, "GET /api/session (root sessions not archived)")]
    [InlineData("list", HttpStatusCode.ServiceUnavailable, "GET /api/session (root sessions not archived)")]
    public async Task Another_status_is_exit_2_naming_the_call_and_the_statusAsync(string call, HttpStatusCode status, string what)
    {
        AnswerAll(status, "{}");

        LaunchException ex = await FailsAsync<LaunchException>(async () => await CallAsync(_api, call));

        Assert.StartsWith("the opencode 2 server answered " + what, ex.Message, StringComparison.Ordinal);
        Assert.EndsWith(" with HTTP " + ((int)status).ToString(CultureInfo.InvariantCulture), ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("create", "not json", "the answer is not JSON (or has a duplicate key)")]
    [InlineData("get", "{\"data\":{},\"data\":{}}", "the answer is not JSON (or has a duplicate key)")]
    [InlineData("create", "{\"data\":{\"id\":\"ses_x\",\"metadata\":{\"lean-worker\":{\"run\":\"a\",\"run\":\"b\"}}}}", "the answer is not JSON (or has a duplicate key)")]
    [InlineData("create", "{\"data\":{\"id\":\"ses_x\",\"location\":{\"directory\":\"/w\",\"directory\":\"/x\"}}}", "the answer is not JSON (or has a duplicate key)")]
    [InlineData("list", "{\"data\":[{\"id\":\"a\"},{\"id\":\"b\",\"location\":{\"directory\":\"/w\",\"directory\":\"/x\"}}],\"cursor\":{}}", "the answer is not JSON (or has a duplicate key)")]
    [InlineData("list", "{\"data\":[{\"id\":\"a\",\"metadata\":{\"x\":[{\"k\":1,\"k\":2}]}}],\"cursor\":{}}", "the answer is not JSON (or has a duplicate key)")]
    [InlineData("list", "{\"data\":[],\"cursor\":{\"next\":\"c\",\"next\":\"d\"}}", "the answer is not JSON (or has a duplicate key)")]
    [InlineData("create", "{\"session\":{}}", "the answer has no data")]
    [InlineData("get", "[1]", "the answer has no data")]
    [InlineData("create", "{\"data\":{\"id\":\"ses_x\"}}", "session ses_x has no location.directory")]
    [InlineData("get", "{\"data\":null}", "a session is not a JSON object")]
    [InlineData("list", "{\"data\":[]}", "the page is not an object with a data array and a cursor object")]
    [InlineData("list", "null", "the page is not an object with a data array and a cursor object")]
    public async Task An_answer_of_another_shape_is_exit_2Async(string call, string body, string problem)
    {
        AnswerAll(HttpStatusCode.OK, body);

        LaunchException ex = await FailsAsync<LaunchException>(async () => await CallAsync(_api, call));

        Assert.StartsWith("the opencode 2 server's answer to ", ex.Message, StringComparison.Ordinal);
        Assert.EndsWith(problem, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_answer_of_4_MiB_is_read_and_one_byte_more_is_exit_2Async()
    {
        string session = new JsonObject { ["data"] = FakeV2Server.Session(Id, WorkDir, metadata: null) }.ToJsonString();
        string exactly = session + new string(' ', Opencode2Api.MaxBody - Encoding.UTF8.GetByteCount(session));
        AnswerAll(HttpStatusCode.OK, exactly);

        SessionInfo? read = await _api.GetSessionAsync(Id, Token);

        Assert.Equal(4 * 1024 * 1024, Opencode2Api.MaxBody);
        Assert.Equal(Id, read!.Id);
        AnswerAll(HttpStatusCode.OK, exactly + " ");
        LaunchException ex = await FailsAsync<LaunchException>(async () => await _api.GetSessionAsync(Id, Token));
        Assert.Equal($"the opencode 2 server's answer to GET /api/session/{Id} is larger than 4194304 bytes", ex.Message);
    }

    [Fact]
    public async Task A_cancelled_caller_is_passed_on_not_turned_into_exit_8Async()
    {
        Hang();
        using CancellationTokenSource cancel = new();
        await cancel.CancelAsync();

        _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await _api.GetSessionAsync(Id, cancel.Token));
    }
}
