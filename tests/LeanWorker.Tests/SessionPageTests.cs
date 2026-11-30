using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// One page of GET /api/session (SessionPage): data and cursor are required, cursor.next is optional (absent or null on
/// the last page), every session in it is read as SessionInfo, unknown keys are ignored.
/// </summary>
public sealed class SessionPageTests
{
    private const string What = "GET /api/session";

    private static JsonObject Page(JsonNode? next, params JsonObject[] sessions) =>
        new() { ["data"] = new JsonArray([.. sessions]), ["cursor"] = new JsonObject { ["next"] = next, ["previous"] = "p" }, ["extra"] = 1 };

    private static string Refused(JsonNode? node) => Assert.Throws<LaunchException>(() => SessionPage.Read(node, What)).Message;

    [Fact]
    public void A_page_gives_its_sessions_in_order_and_its_next_cursor()
    {
        SessionPage page = SessionPage.Read(Page("c2", FakeV2Server.Session("ses_a", "/w", metadata: null), FakeV2Server.Session("ses_b", "/w", metadata: null)), What);

        Assert.Equal(["ses_a", "ses_b"], page.Sessions.Select(s => s.Id), StringComparer.Ordinal);
        Assert.Equal("c2", page.Next);
    }

    [Fact]
    public void A_null_or_absent_next_is_the_last_page()
    {
        JsonObject absent = Page(next: null);
        _ = absent["cursor"]!.AsObject().Remove("next");

        Assert.Null(SessionPage.Read(Page(next: null), What).Next);
        Assert.Null(SessionPage.Read(absent, What).Next);
        Assert.Empty(SessionPage.Read(absent, What).Sessions);
    }

    [Theory]
    [InlineData("{\"cursor\":{}}")]
    [InlineData("{\"data\":[]}")]
    [InlineData("{\"data\":{},\"cursor\":{}}")]
    [InlineData("{\"data\":[],\"cursor\":\"c\"}")]
    [InlineData("[]")]
    public void A_page_without_a_data_array_and_a_cursor_object_is_refused(string json)
    {
        Assert.Equal("the opencode 2 server's answer to GET /api/session does not have the expected shape: the page is not an object with a data array and a cursor object",
            Refused(JsonNode.Parse(json)));
    }

    [Theory]
    [InlineData("\"\"")]
    [InlineData("5")]
    [InlineData("{}")]
    public void A_next_that_is_not_a_non_empty_string_is_refused(string next) =>
        Assert.Contains("cursor.next is not a non-empty string", Refused(Page(JsonNode.Parse(next))), StringComparison.Ordinal);

    [Fact]
    public void A_session_of_the_wrong_shape_refuses_the_page()
    {
        JsonObject bad = FakeV2Server.Session("ses_b", "/w", metadata: null);
        _ = bad.Remove("location");

        Assert.Contains("session ses_b has no location.directory", Refused(Page(next: null, FakeV2Server.Session("ses_a", "/w", metadata: null), bad)), StringComparison.Ordinal);
    }
}
