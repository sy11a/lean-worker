using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// #364: a v2 worker session whose confirmation fails after the create (Opencode2Runtime.CreateWorkerSessionAsync)
/// is archived (PATCH {archived: true}, read back) and the failure surfaces with the confirm's reason first, the
/// archive's outcome after it; a session that is not this create's is left alone. A server refusal stays exit 8 (the
/// note in its detail), any other failure is exit 2.
/// </summary>
public sealed class Opencode2WorkerLeakTests : IDisposable
{
    private const string Track = "repo/name";
    private const string Password = "pw-worker-secret-19c4";
    private const string WorkDir = "/work/repo";
    private const string RunDir = "/work/repo/.lean-worker/runs/20261130-120000-job";
    private const string Down = "opencode 2 server at http://127.0.0.1:4296 does not answer; start lean-worker-opencode2.service";
    private const string NotStarted = ", and no worker session was started";

    private static readonly SessionMeta _meta = Opencode2Runtime.WorkerMeta(Track, RunDir);

    private readonly FakeV2Server _server = new() { AnswersPatch = true, Instructions = new Dictionary<string, string>(StringComparer.Ordinal) };

    public void Dispose() => _server.Dispose();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static string Id => _meta.SessionId();

    private static string Answered(string id) => $"the worker session {id} the server answered the create with";

    private async Task<string> CreateAsync(WorkerSessionBody? worker = null, CancellationToken? cancel = null)
    {
        V2Connection connection = V2Connection.ForTest(new Uri(FakeV2Server.Url), Password, "lean-worker-opencode2.service", "2.4.2", _server);
        string id = await Opencode2Runtime.CreateWorkerSessionAsync(connection, Track, RunDir, WorkDir, worker, instructions: "notes", cancellationToken: cancel ?? Token);
        return id;
    }

    /// <summary>
    /// The first GET (the confirm's) gets <paramref name="confirm"/>, a PATCH gets <paramref name="patch"/> when given;
    /// everything else, the archive's read-back included, reaches the routes.
    /// </summary>
    private void FailTheConfirm(Func<HttpResponseMessage> confirm, HttpStatusCode? patch = null)
    {
        int gets = 0;
        _server.Before = (request, _) =>
        {
            HttpResponseMessage? answer = null;
            if (request.Method == HttpMethod.Get && ++gets is 1)
            {
                answer = confirm();
            }
            else if (request.Method == HttpMethod.Patch && patch is { } status)
            {
                answer = Status(status);
            }

            return Task.FromResult(answer);
        };
    }

    private static HttpResponseMessage OtherSession()
    {
        JsonObject answer = new() { ["data"] = FakeV2Server.Session("ses_other", WorkDir, _meta.ToJson()) };
        return FakeV2Server.Answer(HttpStatusCode.OK, answer.ToJsonString());
    }

    private static HttpResponseMessage Status(HttpStatusCode status) => FakeV2Server.Answer(status, "{}");

    private IEnumerable<string> Calls => _server.Requests.Select(r => r.Method + " " + r.PathAndQuery);

    private void AssertArchivedAndReadBack()
    {
        string session = "/api/session/" + Id;
        Assert.Equal(["POST /api/session", "GET " + session, "PATCH " + session, "GET " + session], Calls, StringComparer.Ordinal);
        string body = _server.Requests[2].Body!;
        Assert.True(JsonNode.DeepEquals(new JsonObject { ["archived"] = true }, JsonNode.Parse(body)), body);
        Assert.Equal(FakeV2Server.ArchivedAt, _server.Find(Id)!["time"]!["archived"]!.GetValue<long>());
        Assert.Empty(_server.Instructions!);
    }

    [Fact]
    public async Task A_confirmed_worker_session_is_not_archivedAsync()
    {
        Assert.Equal(Id, await CreateAsync());

        Assert.DoesNotContain(_server.Requests, r => r.Method is "PATCH");
        Assert.Equal("notes", Assert.Single(_server.Instructions!).Value);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.BadRequest)]
    public async Task A_confirm_answered_with_another_status_archives_the_session_and_is_exit_2Async(HttpStatusCode status)
    {
        FailTheConfirm(() => Status(status));

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await CreateAsync());

        Assert.StartsWith("the opencode 2 server answered GET /api/session/" + Id, ex.Message, StringComparison.Ordinal);
        Assert.EndsWith($" with HTTP {((int)status).ToString(CultureInfo.InvariantCulture)}; {Answered(Id)} is archived{NotStarted}", ex.Message, StringComparison.Ordinal);
        AssertArchivedAndReadBack();
    }

    [Fact]
    public async Task A_confirm_that_finds_nothing_archives_the_session_and_is_exit_2Async()
    {
        FailTheConfirm(() => Status(HttpStatusCode.NotFound));

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await CreateAsync());

        Assert.Equal($"the opencode 2 session {Id} was created but GET /api/session/{Id} does not find it; {Answered(Id)} is archived{NotStarted}", ex.Message);
        AssertArchivedAndReadBack();
    }

    [Fact]
    public async Task A_confirm_answer_of_another_shape_archives_the_session_and_is_exit_2Async()
    {
        FailTheConfirm(() => FakeV2Server.Answer(HttpStatusCode.OK, "not json"));

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await CreateAsync());

        Assert.StartsWith("the opencode 2 server's answer to ", ex.Message, StringComparison.Ordinal);
        Assert.EndsWith($"; {Answered(Id)} is archived{NotStarted}", ex.Message, StringComparison.Ordinal);
        AssertArchivedAndReadBack();
    }

    [Theory]
    [InlineData("401", "the server refused the password (HTTP 401)")]
    [InlineData("403", "the server refused the password (HTTP 403)")]
    [InlineData("timeout", "no answer within 10 s")]
    public async Task A_refused_or_unanswered_confirm_archives_the_session_and_stays_exit_8Async(string how, string reason)
    {
        // The timeout: the cancellation HttpClient raises when its own limit passes, without waiting for it.
        FailTheConfirm(() => how switch
        {
            "401" => Status(HttpStatusCode.Unauthorized),
            "403" => Status(HttpStatusCode.Forbidden),
            _ => throw new TaskCanceledException(),
        });

        LaunchRefusedException ex = await Assert.ThrowsAsync<LaunchRefusedException>(async () => await CreateAsync());

        Assert.Equal(LaunchRefused.ServerDown, ex.ExitCode);
        Assert.Equal(Down, ex.Message);
        Assert.Contains(reason, ex.Detail, StringComparison.Ordinal);
        Assert.EndsWith($"; {Answered(Id)} is archived{NotStarted}", ex.Detail, StringComparison.Ordinal);
        Assert.DoesNotContain(Password, ex + ex.Detail, StringComparison.Ordinal);
        AssertArchivedAndReadBack();
    }

    [Fact]
    public async Task A_caller_cancelled_during_the_confirm_still_archives_the_sessionAsync()
    {
        using CancellationTokenSource cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        FailTheConfirm(() =>
        {
            cancel.Cancel();
            throw new OperationCanceledException(cancel.Token);
        });

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await CreateAsync(cancel: cancel.Token));

        Assert.EndsWith($"; {Answered(Id)} is archived{NotStarted}", ex.Message, StringComparison.Ordinal);
        AssertArchivedAndReadBack();
    }

    [Theory]
    [InlineData("the PATCH fails", "could not be archived (", "with HTTP 502); archive it by hand")]
    [InlineData("the read-back fails", "is not confirmed archived (the server answered the archive, but reading it back failed: ", "with HTTP 500); archive it by hand")]
    [InlineData("the read-back finds nothing", "is not confirmed archived (the server answered the archive, but GET finds no such session)", "; check it and archive it by hand")]
    [InlineData("the session stays unarchived", "is not archived (the server answered the archive, but the session reads back not archived)", "; archive it by hand")]
    public async Task A_failed_archive_keeps_the_confirm_reason_first_and_says_to_archive_by_handAsync(string how, string outcome, string end)
    {
        _server.PatchArchive = how switch
        {
            "the read-back fails" => FakeV2Server.ArchiveEffect.ReadBackFails,
            "the read-back finds nothing" => FakeV2Server.ArchiveEffect.ReadBackFindsNothing,
            _ => FakeV2Server.ArchiveEffect.KeepsUnarchived,
        };
        FailTheConfirm(() => Status(HttpStatusCode.ServiceUnavailable), how is "the PATCH fails" ? HttpStatusCode.BadGateway : null);

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await CreateAsync());

        Assert.StartsWith("the opencode 2 server answered GET /api/session/" + Id, ex.Message, StringComparison.Ordinal);
        Assert.Contains($" with HTTP 503; {Answered(Id)} {outcome}", ex.Message, StringComparison.Ordinal);
        Assert.EndsWith(end + NotStarted, ex.Message, StringComparison.Ordinal);
        _ = Assert.Single(_server.Requests, r => r.Method is "PATCH");
    }

    [Fact]
    public async Task A_refused_confirm_whose_archive_fails_stays_exit_8_with_the_archive_reason_in_the_detailAsync()
    {
        FailTheConfirm(() => Status(HttpStatusCode.Unauthorized), HttpStatusCode.BadGateway);

        LaunchRefusedException ex = await Assert.ThrowsAsync<LaunchRefusedException>(async () => await CreateAsync());

        Assert.Equal(LaunchRefused.ServerDown, ex.ExitCode);
        Assert.Equal(Down, ex.Message);
        Assert.Contains("the server refused the password (HTTP 401)", ex.Detail, StringComparison.Ordinal);
        Assert.Contains($"; {Answered(Id)} could not be archived (", ex.Detail, StringComparison.Ordinal);
        Assert.EndsWith("with HTTP 502); archive it by hand" + NotStarted, ex.Detail, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("the create answers another id")]
    [InlineData("the get answers another id")]
    [InlineData("an existing archived session")]
    [InlineData("an existing session in another directory")]
    [InlineData("an existing session with no metadata")]
    [InlineData("an existing session of another run dir")]
    [InlineData("an existing session without the floor")]
    [InlineData("an existing session with unknown-key metadata")]
    public async Task A_session_that_is_not_this_creates_is_not_archivedAsync(string how)
    {
        WorkerSessionBody? worker = null;
        if (how is "the create answers another id")
        {
            _server.Before = (request, _) => Task.FromResult(request.Method == HttpMethod.Post ? OtherSession() : null);
        }
        else if (how is "the get answers another id")
        {
            FailTheConfirm(() => OtherSession());
        }
        else if (how is "an existing session without the floor")
        {
            _server.Sessions.Add(FakeV2Server.Session(Id, WorkDir, _meta.ToJson()));
            JsonArray floor = [new JsonObject { ["action"] = "edit", ["resource"] = "*", ["effect"] = "deny" }];
            worker = new WorkerSessionBody(WorkerSessionBody.WorkerAgent, "provider", "model", Variant: null, floor);
        }
        else
        {
            _server.Sessions.Add(how switch
            {
                "an existing archived session" => FakeV2Server.Session(Id, WorkDir, _meta.ToJson(), archived: true),
                "an existing session in another directory" => FakeV2Server.Session(Id, "/work/other", _meta.ToJson()),
                "an existing session of another run dir" => FakeV2Server.Session(Id, WorkDir, Opencode2Runtime.WorkerMeta(Track, "/elsewhere/20261130-120000-job").ToJson()),
                "an existing session with unknown-key metadata" => FakeV2Server.Session(Id, WorkDir, new JsonObject { ["track"] = Track, ["mine"] = true }),
                _ => FakeV2Server.Session(Id, WorkDir, metadata: null),
            });
        }

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await CreateAsync(worker));

        string answered = how is "the create answers another id" ? "ses_other" : Id;
        Assert.EndsWith($"; {Answered(answered)} is not archived: not this run's session{NotStarted}", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(_server.Requests, r => r.Method is "PATCH");
        Assert.Empty(_server.Instructions!);
    }
}
