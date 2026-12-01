using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// P3-04 (spec L3): the follower's re-read of a session's messages, <see cref="Opencode2Api.MessagesAsync"/>, against
/// <see cref="FakeV2Server"/> (its <c>Before</c> hook answers <c>GET /api/session/&lt;id&gt;/message</c>): the first page
/// in ascending order, the later pages by the cursor alone, the messages of every page in order, the end at a page
/// without a next cursor or without messages, the refusal of a page that is not an array of objects, and of more than
/// <see cref="Opencode2Api.MaxMessagePages"/> pages.
/// </summary>
public sealed class Opencode2ApiMessagesTests : IDisposable
{
    private const string Id = "ses_a b/c";
    private const string MessagePath = "/api/session/ses_a%20b%2Fc/message";

    private readonly FakeV2Server _server = new();
    private readonly Opencode2Api _api;

    public Opencode2ApiMessagesTests() =>
        _api = new Opencode2Api(V2Connection.ForTest(new Uri(FakeV2Server.Url), "pw-messages", "lean-worker-opencode2.service", "2.4.2", _server));

    public void Dispose()
    {
        _api.Dispose();
        _server.Dispose();
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static string Limit => Opencode2Api.MessagePage.ToString(CultureInfo.InvariantCulture);

    private static JsonObject Message(string id) => new() { ["id"] = id, ["type"] = "assistant" };

    /// <summary>
    /// The message route answers each request with the next of <paramref name="pages"/> (the last one again once they
    /// run out); the other routes are the fake server's.
    /// </summary>
    private void Pages(params Func<string>[] pages)
    {
        int next = 0;
        _server.Before = (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath != MessagePath)
            {
                return Task.FromResult<HttpResponseMessage?>(null);
            }

            string body = pages[Math.Min(next++, pages.Length - 1)]();
            return Task.FromResult<HttpResponseMessage?>(FakeV2Server.Answer(HttpStatusCode.OK, body));
        };
    }

    private static string Page(string? next, params string[] ids) =>
        new JsonObject { ["data"] = new JsonArray([.. ids.Select(i => (JsonNode)Message(i))]), ["cursor"] = new JsonObject { ["next"] = next, ["previous"] = null } }.ToJsonString();

    private string[] Asked() => [.. _server.Requests.Where(r => r.PathAndQuery.StartsWith(MessagePath, StringComparison.Ordinal)).Select(r => r.PathAndQuery[MessagePath.Length..])];

    [Fact]
    public async Task The_pages_are_read_by_cursor_and_their_messages_kept_in_orderAsync()
    {
        Pages(() => Page("c/1", "m1", "m2"), () => Page("c2", "m3"), () => Page(next: null, "m4"));

        IReadOnlyList<JsonObject> messages = await _api.MessagesAsync(Id, Token);

        Assert.Equal(["m1", "m2", "m3", "m4"], messages.Select(m => m["id"]!.GetValue<string>()), StringComparer.Ordinal);
        Assert.Equal(["?order=asc&limit=" + Limit, "?cursor=c%2F1&limit=" + Limit, "?cursor=c2&limit=" + Limit], Asked(), StringComparer.Ordinal);
        Assert.All(_server.Requests, r => Assert.Equal("GET", r.Method));
    }

    [Theory]
    [InlineData("{\"data\":[],\"cursor\":{\"next\":\"c9\"}}", 0)]
    [InlineData("{\"data\":[{\"id\":\"m1\"}],\"cursor\":{\"next\":\"\"}}", 1)]
    [InlineData("{\"data\":[{\"id\":\"m1\"}],\"cursor\":{\"next\":7}}", 1)]
    [InlineData("{\"data\":[{\"id\":\"m1\"}]}", 1)]
    public async Task A_page_without_messages_or_without_a_next_cursor_is_the_lastAsync(string page, int count)
    {
        Pages(() => page, () => throw new InvalidOperationException("a second page was asked for"));

        IReadOnlyList<JsonObject> messages = await _api.MessagesAsync(Id, Token);

        Assert.Equal(count, messages.Count);
        _ = Assert.Single(Asked());
    }

    [Theory]
    [InlineData("{\"data\":{}}", "data is not an array")]
    [InlineData("{\"data\":null}", "data is not an array")]
    [InlineData("{\"data\":[{\"id\":\"m1\"},\"m2\"]}", "a message is not a JSON object")]
    [InlineData("{\"data\":[null]}", "a message is not a JSON object")]
    [InlineData("{\"items\":[]}", "the answer has no data")]
    public async Task A_page_of_another_shape_is_refused_naming_the_callAsync(string page, string problem)
    {
        Pages(() => page);

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await _api.MessagesAsync(Id, Token));

        Assert.Equal("the opencode 2 server's answer to GET /api/session/ses_a b/c/message does not have the expected shape: " + problem, ex.Message);
    }

    [Fact]
    public async Task A_later_page_of_another_shape_is_refused_tooAsync()
    {
        Pages(() => Page("c1", "m1"), () => "{\"data\":7}");

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await _api.MessagesAsync(Id, Token));

        Assert.EndsWith("data is not an array", ex.Message, StringComparison.Ordinal);
        Assert.Equal(2, Asked().Length);
    }

    [Fact]
    public async Task More_than_the_page_limit_is_refused_after_reading_exactly_that_manyAsync()
    {
        int n = 0;
        Pages(() => Page("c" + (++n).ToString(CultureInfo.InvariantCulture), "m" + n.ToString(CultureInfo.InvariantCulture)));

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await _api.MessagesAsync(Id, Token));

        Assert.Equal("the opencode 2 server's answer to GET /api/session/ses_a b/c/message has more than 100 pages", ex.Message);
        Assert.Equal(Opencode2Api.MaxMessagePages, Asked().Length);
    }

    [Fact]
    public async Task A_status_other_than_200_is_thrown_with_its_statusAsync()
    {
        _server.Before = (_, _) => Task.FromResult<HttpResponseMessage?>(FakeV2Server.Answer(HttpStatusCode.NotFound, "{}"));

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await _api.MessagesAsync(Id, Token));

        Assert.Equal(404, ex.HttpStatus);
        Assert.Contains("GET /api/session/ses_a b/c/message", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_null_id_is_refused_before_any_requestAsync()
    {
        _ = await Assert.ThrowsAsync<ArgumentNullException>(async () => await _api.MessagesAsync(null!, Token));

        Assert.Empty(_server.Requests);
    }
}
