using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// One opencode 2 session as the launcher reads it (SessionInfo): the required keys (id "ses...", location.directory,
/// time.created and time.updated), the optional ones (time.archived, metadata), unknown keys ignored, and a wrong shape
/// refused with the call it came from named.
/// </summary>
public sealed class SessionInfoTests
{
    private const string What = "GET /api/session/x";

    private static JsonObject Full() => FakeV2Server.Session("ses_one", "/work/repo", new JsonObject { ["track"] = "repo" });

    private static string Refused(JsonNode? node) => Assert.Throws<LaunchException>(() => SessionInfo.Read(node, What)).Message;

    [Fact]
    public void A_full_session_is_read_and_its_unknown_keys_are_ignored()
    {
        JsonObject json = Full();
        json["somethingNew"] = new JsonObject { ["x"] = 1 };
        json["time"]!["viewed"] = 5;

        SessionInfo info = SessionInfo.Read(json, What);

        Assert.Equal("ses_one", info.Id);
        Assert.Equal("/work/repo", info.Directory);
        Assert.False(info.Archived);
        Assert.Equal("repo", info.MetadataTrack);
    }

    [Fact]
    public void An_archived_time_makes_it_archived_and_a_null_one_does_not()
    {
        JsonObject archived = FakeV2Server.Session("ses_a", "/w", metadata: null, archived: true);
        JsonObject nullArchived = Full();
        nullArchived["time"]!["archived"] = null;

        Assert.True(SessionInfo.Read(archived, What).Archived);
        Assert.False(SessionInfo.Read(nullArchived, What).Archived);
    }

    [Fact]
    public void No_metadata_and_null_metadata_are_none()
    {
        JsonObject none = FakeV2Server.Session("ses_a", "/w", metadata: null);
        JsonObject nullMeta = Full();
        nullMeta["metadata"] = null;

        Assert.Null(SessionInfo.Read(none, What).Metadata);
        Assert.Null(SessionInfo.Read(nullMeta, What).Metadata);
        Assert.Null(SessionInfo.Read(none, What).MetadataTrack);
    }

    [Fact]
    public void A_metadata_track_that_is_not_a_string_is_no_track()
    {
        JsonObject json = Full();
        json["metadata"] = new JsonObject { ["track"] = 3 };

        Assert.Null(SessionInfo.Read(json, What).MetadataTrack);
    }

    [Fact]
    public void Not_an_object_is_refused()
    {
        Assert.Equal("the opencode 2 server's answer to GET /api/session/x does not have the expected shape: a session is not a JSON object", Refused(new JsonArray()));
        Assert.Contains("a session is not a JSON object", Refused(node: null), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("msg_one")]
    [InlineData("")]
    public void An_id_that_is_missing_or_not_ses_is_refused(string? id)
    {
        JsonObject json = Full();
        if (id is null)
        {
            _ = json.Remove("id");
        }
        else
        {
            json["id"] = id;
        }

        Assert.Contains("a session has no id \"ses...\"", Refused(json), StringComparison.Ordinal);
    }

    [Fact]
    public void An_id_of_another_type_is_refused()
    {
        JsonObject json = Full();
        json["id"] = 7;

        Assert.Contains("a session has no id \"ses...\"", Refused(json), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"directory\":\"\"}")]
    [InlineData("{\"directory\":5}")]
    [InlineData("\"/w\"")]
    public void A_missing_or_wrong_location_directory_is_refused(string location)
    {
        JsonObject json = Full();
        json["location"] = JsonNode.Parse(location);

        Assert.Contains("session ses_one has no location.directory", Refused(json), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("created")]
    [InlineData("updated")]
    public void A_missing_created_or_updated_time_is_refused(string key)
    {
        JsonObject json = Full();
        _ = json["time"]!.AsObject().Remove(key);

        Assert.Contains("session ses_one has no time.created and time.updated", Refused(json), StringComparison.Ordinal);
    }

    [Fact]
    public void A_time_that_is_not_an_object_or_a_created_that_is_not_a_number_is_refused()
    {
        JsonObject noTime = Full();
        noTime["time"] = 5;
        JsonObject textCreated = Full();
        textCreated["time"]!["created"] = "yesterday";

        Assert.Contains("has no time.created and time.updated", Refused(noTime), StringComparison.Ordinal);
        Assert.Contains("has no time.created and time.updated", Refused(textCreated), StringComparison.Ordinal);
    }

    [Fact]
    public void An_archived_time_that_is_not_a_number_is_refused()
    {
        JsonObject json = Full();
        json["time"]!["archived"] = true;

        Assert.Contains("session ses_one has a time.archived that is not a number", Refused(json), StringComparison.Ordinal);
    }

    [Fact]
    public void Metadata_that_is_not_an_object_is_refused()
    {
        JsonObject json = Full();
        json["metadata"] = new JsonArray("track");

        Assert.Contains("session ses_one has metadata that is not an object", Refused(json), StringComparison.Ordinal);
    }
}
