using System.Net;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The three revert calls of a session (#491 slice 1, spec L5/R9) on <see cref="Opencode2Api"/>: the routes, the
/// request shapes (<c>{messageID}</c> on the stage, no body on the commit and the clear), the typed outcome of every
/// answer (a returned <see cref="RevertResult"/>, never a thrown one — the busy 409 is ridden out by the arm) and the
/// session scoping (the learned project map's <c>x-opencode-project</c>, as <see cref="Opencode2ProjectScopeTests"/>
/// pins for the other session calls). The 409 rule is pinned in all three of its branches: the
/// <c>SessionBusyError</c> tag is busy, a tagless 409 is busy too (<see cref="RevertSeam.IsBusy"/> of null is
/// deliberate leniency: the body was not read), another conflict is refused.
/// </summary>
public sealed class Opencode2RevertTests : IDisposable
{
    private const string Id = "ses_rev";
    private const string Session = "/api/session/" + Id;

    private readonly FakeV2Server _server = new();

    public void Dispose() => _server.Dispose();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private Opencode2Api Api() => new(V2Connection.ForTest(new Uri(FakeV2Server.Url), "pw-revert-secret-1a", "lean-worker-opencode2.service", "2.4.2", _server));

    private FakeV2Server.Seen Last => _server.Requests[^1];

    private static HttpResponseMessage Empty204() => new(HttpStatusCode.NoContent);

    private static HttpResponseMessage Conflict(string? body) =>
        FakeV2Server.Answer(HttpStatusCode.Conflict, body ?? string.Empty);

    private static HttpResponseMessage Staged(string target) =>
        FakeV2Server.Answer(HttpStatusCode.OK, """{"data":{"messageID":"TARGET","files":[]}}""".Replace("TARGET", target, StringComparison.Ordinal));

    /// <summary>
    /// The one call of the theory: 0 stage, 1 commit, 2 clear.
    /// </summary>
    private static async Task<RevertResult> CallAsync(Opencode2Api api, int which)
    {
        return which switch
        {
            0 => await api.StageRevertAsync(Id, "msg_target", Token),
            1 => await api.CommitRevertAsync(Id, Token),
            _ => await api.ClearRevertAsync(Id, Token),
        };
    }

    // ---- the routes and the request shapes ----------------------------------------------------------------------

    [Fact]
    public async Task The_stage_posts_the_message_id_to_the_stage_route_and_reads_the_staged_boundaryAsync()
    {
        _server.Before = (_, _) => Task.FromResult<HttpResponseMessage?>(Staged("msg_target"));
        using Opencode2Api api = Api();

        RevertResult result = await api.StageRevertAsync(Id, "msg_target", Token);

        Assert.Equal(RevertCall.Done, result.Outcome);
        Assert.Equal("msg_target", result.Staged!.MessageId);
        Assert.Equal("POST", Last.Method);
        Assert.Equal(Session + "/revert/stage", Last.PathAndQuery);
        Assert.Equal("""{"messageID":"msg_target"}""", Last.Body);
    }

    [Fact]
    public async Task The_commit_posts_no_body_to_the_commit_route_and_a_204_is_doneAsync()
    {
        _server.Before = (_, _) => Task.FromResult<HttpResponseMessage?>(Empty204());
        using Opencode2Api api = Api();

        RevertResult result = await api.CommitRevertAsync(Id, Token);

        Assert.Equal(RevertCall.Done, result.Outcome);
        Assert.Null(result.Staged);
        Assert.Equal("POST", Last.Method);
        Assert.Equal(Session + "/revert/commit", Last.PathAndQuery);
        Assert.True(string.IsNullOrEmpty(Last.Body), "the commit sends no body, it sent: " + Last.Body);
    }

    [Fact]
    public async Task The_clear_deletes_the_revert_route_with_no_body_and_a_204_is_doneAsync()
    {
        _server.Before = (_, _) => Task.FromResult<HttpResponseMessage?>(Empty204());
        using Opencode2Api api = Api();

        RevertResult result = await api.ClearRevertAsync(Id, Token);

        Assert.Equal(RevertCall.Done, result.Outcome);
        Assert.Equal("DELETE", Last.Method);
        Assert.Equal(Session + "/revert", Last.PathAndQuery);
        Assert.True(string.IsNullOrEmpty(Last.Body), "the clear sends no body, it sent: " + Last.Body);
    }

    [Fact]
    public async Task A_stage_answer_with_no_boundary_message_id_is_a_shape_error_not_a_typed_outcomeAsync()
    {
        _server.Before = (_, _) => Task.FromResult<HttpResponseMessage?>(FakeV2Server.Answer(HttpStatusCode.OK, """{"data":{"files":[]}}"""));
        using Opencode2Api api = Api();

        _ = await Assert.ThrowsAsync<LaunchException>(async () => await api.StageRevertAsync(Id, "msg_target", Token));
    }

    // ---- the outcome classification -----------------------------------------------------------------------------

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task A_409_tagged_SessionBusyError_is_busyAsync(int which)
    {
        _server.Before = (_, _) => Task.FromResult<HttpResponseMessage?>(Conflict("""{"_tag":"SessionBusyError","message":"busy"}"""));
        using Opencode2Api api = Api();

        RevertResult result = await CallAsync(api, which);

        Assert.Equal(RevertCall.Busy, result.Outcome);
        Assert.Contains("busy 409", result.Reason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0, "")]
    [InlineData(1, "")]
    [InlineData(2, "")]
    [InlineData(1, "not json at all")]
    [InlineData(1, """{"message":"no tag key"}""")]
    public async Task A_tagless_409_is_busy_toAsync(int which, string body)
    {
        // RevertSeam.IsBusy(null) is true on purpose: a 409 on a revert route whose body named no tag is the busy
        // error whose body was not read.
        _server.Before = (_, _) => Task.FromResult<HttpResponseMessage?>(Conflict(body));
        using Opencode2Api api = Api();

        RevertResult result = await CallAsync(api, which);

        Assert.Equal(RevertCall.Busy, result.Outcome);
        Assert.Contains("the body named no tag", result.Reason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task A_409_naming_another_conflict_is_refusedAsync(int which)
    {
        _server.Before = (_, _) => Task.FromResult<HttpResponseMessage?>(Conflict("""{"_tag":"SyntheticInputConflict"}"""));
        using Opencode2Api api = Api();

        RevertResult result = await CallAsync(api, which);

        Assert.Equal(RevertCall.Refused, result.Outcome);
        Assert.Contains("SyntheticInputConflict", result.Reason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0, HttpStatusCode.NotFound)]
    [InlineData(0, HttpStatusCode.BadRequest)]
    [InlineData(0, HttpStatusCode.InternalServerError)]
    [InlineData(1, HttpStatusCode.NotFound)]
    [InlineData(1, HttpStatusCode.BadRequest)]
    [InlineData(1, HttpStatusCode.InternalServerError)]
    [InlineData(2, HttpStatusCode.NotFound)]
    [InlineData(2, HttpStatusCode.InternalServerError)]
    public async Task Any_other_error_status_is_refused_and_names_the_statusAsync(int which, HttpStatusCode status)
    {
        _server.Before = (_, _) => Task.FromResult<HttpResponseMessage?>(FakeV2Server.Answer(status, "{}"));
        using Opencode2Api api = Api();

        RevertResult result = await CallAsync(api, which);

        Assert.Equal(RevertCall.Refused, result.Outcome);
        Assert.Contains("HTTP " + ((int)status).ToString(System.Globalization.CultureInfo.InvariantCulture), result.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void The_seam_classifies_by_status_and_tag_alone()
    {
        Assert.True(RevertSeam.IsBusy(null));
        Assert.True(RevertSeam.IsBusy("SessionBusyError"));
        Assert.False(RevertSeam.IsBusy("SomethingElse"));
        Assert.False(RevertSeam.IsBusy("sessionbusyerror"));
        Assert.Equal(RevertCall.Busy, RevertSeam.Of(HttpStatusCode.Conflict, what: "w", tag: null).Outcome);
        Assert.Equal(RevertCall.Busy, RevertSeam.Of(HttpStatusCode.Conflict, what: "w", tag: "SessionBusyError").Outcome);
        Assert.Equal(RevertCall.Refused, RevertSeam.Of(HttpStatusCode.Conflict, what: "w", tag: "Other").Outcome);
        Assert.Equal(RevertCall.Refused, RevertSeam.Of(HttpStatusCode.BadRequest, what: "w", tag: null).Outcome);
        Assert.Equal(RevertCall.Refused, RevertSeam.Of(HttpStatusCode.NotFound, what: "w", tag: "SessionBusyError").Outcome);
    }

    // ---- the session scoping ------------------------------------------------------------------------------------

    [Fact]
    public async Task The_three_calls_carry_the_learned_project_and_go_without_it_when_nothing_was_learnedAsync()
    {
        _server.Before = (request, _) => Task.FromResult<HttpResponseMessage?>(request.Method.Method is "POST" && request.RequestUri!.AbsolutePath.EndsWith("/stage", StringComparison.Ordinal)
            ? Staged("msg_target")
            : Empty204());

        using Opencode2Api seeded = Api();
        seeded.Seed(Id, "proj_learned");
        _ = await seeded.StageRevertAsync(Id, "msg_target", Token);
        Assert.Equal("proj_learned", Last.Project);
        _ = await seeded.CommitRevertAsync(Id, Token);
        Assert.Equal("proj_learned", Last.Project);
        _ = await seeded.ClearRevertAsync(Id, Token);
        Assert.Equal("proj_learned", Last.Project);

        // The control: a fresh instance that learned nothing goes without the header (the pre-scoping shape).
        using Opencode2Api fresh = Api();
        _ = await fresh.StageRevertAsync(Id, "msg_target", Token);
        Assert.Null(Last.Project);
        _ = await fresh.CommitRevertAsync(Id, Token);
        Assert.Null(Last.Project);
        _ = await fresh.ClearRevertAsync(Id, Token);
        Assert.Null(Last.Project);
    }

    [Fact]
    public async Task The_busy_409_is_returned_never_thrown_and_leaves_the_client_usableAsync()
    {
        int calls = 0;
        _server.Before = (_, _) => Task.FromResult<HttpResponseMessage?>(++calls is 1 ? Conflict("""{"_tag":"SessionBusyError"}""") : Empty204());
        using Opencode2Api api = Api();

        RevertResult first = await api.CommitRevertAsync(Id, Token);
        RevertResult second = await api.CommitRevertAsync(Id, Token);

        Assert.Equal(RevertCall.Busy, first.Outcome);
        Assert.Equal(RevertCall.Done, second.Outcome);
    }
}
