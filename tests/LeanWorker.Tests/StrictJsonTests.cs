using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The strict reader pass for every opencode 2 answer: an object that repeats a key, at any depth, is refused with a
/// <see cref="JsonException"/> (names compared after unescaping, ordinal); the same name in sibling objects or at
/// other levels is allowed; anything that is not one JSON document is refused; <see cref="StrictJson.Parse"/> builds
/// the same node as <c>JsonNode.Parse</c>; the message escapes the key.
/// </summary>
public sealed class StrictJsonTests
{
    private static byte[] Utf8(string json) => Encoding.UTF8.GetBytes(json);

    private static JsonException Refused(string json)
    {
        JsonException check = Assert.ThrowsAny<JsonException>(() => StrictJson.Check(Utf8(json)));
        _ = Assert.ThrowsAny<JsonException>(() => StrictJson.Parse(Utf8(json)));
        return check;
    }

    // ---- duplicate keys ----

    [Theory]
    [InlineData("{\"a\":1,\"a\":2}")]
    [InlineData("{\"a\":1,\"b\":2,\"a\":1}")]
    [InlineData("{\"a\":{\"b\":1,\"b\":2}}")]
    [InlineData("[{\"a\":1},{\"b\":1,\"b\":1}]")]
    [InlineData("{\"list\":[{\"id\":\"x\",\"id\":\"y\"}]}")]
    [InlineData("{\"a\":[[{\"b\":{\"c\":[{\"d\":{\"e\":1,\"e\":null}}]}}]]}")]
    [InlineData("{\"a\":{},\"a\":[]}")]
    public void A_duplicate_key_at_any_depth_is_refused(string json)
    {
        JsonException ex = Refused(json);

        Assert.StartsWith("duplicate key ", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_duplicate_key_after_a_closed_nested_object_is_refused()
    {
        JsonException ex = Refused("{\"a\":{\"x\":1},\"b\":2,\"a\":3}");

        Assert.Equal("duplicate key a", ex.Message);
    }

    [Fact]
    public void An_escaped_duplicate_is_refused()
    {
        JsonException ex = Refused("{\"a\":1,\"\\u0061\":2}");

        Assert.Equal("duplicate key a", ex.Message);
    }

    [Theory]
    [InlineData("{\"a\":{\"a\":{\"a\":1}}}")]
    [InlineData("{\"x\":{\"a\":1},\"y\":{\"a\":2}}")]
    [InlineData("[{\"a\":1},{\"a\":2},{\"a\":3}]")]
    [InlineData("{\"data\":[{\"id\":\"x\"},{\"id\":\"y\"}],\"cursor\":{\"id\":\"z\"}}")]
    [InlineData("{\"a\":1,\"A\":2}")]
    [InlineData("{\"id\":1,\"ID\":2,\"Id\":3}")]
    [InlineData("{\"a\":[\"a\",\"a\"]}")]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("1")]
    [InlineData("null")]
    public void The_same_name_in_other_objects_or_another_case_is_allowed(string json)
    {
        StrictJson.Check(Utf8(json));

        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(json), StrictJson.Parse(Utf8(json))));
    }

    // ---- not one JSON document ----

    [Theory]
    [InlineData("not json")]
    [InlineData("<html>ok</html>")]
    [InlineData("{a:1}")]
    [InlineData("{\"a\":1,}")]
    [InlineData("{} {}")]
    [InlineData("{\"a\":1}x")]
    [InlineData("[1] 2")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("{\"a\":1")]
    [InlineData("{\"a\":")]
    [InlineData("[{\"a\":1}")]
    [InlineData("{\"a\":\"x")]
    public void Not_json_trailing_content_an_empty_input_or_a_truncated_document_is_refused(string json) =>
        _ = Refused(json);

    // ---- Parse ----

    [Theory]
    [InlineData("{\"data\":[{\"id\":\"ses_x\",\"location\":{\"directory\":\"/w\"}}],\"cursor\":{\"next\":null}}")]
    [InlineData("{\"version\":\"2.4.2\",\"a\":{\"a\":[1,2.5,true,false,null,\"\\u00e9\"]}}")]
    [InlineData("[1,\"two\",{\"three\":3}]")]
    [InlineData("\"text\"")]
    public void Parse_returns_the_same_node_as_JsonNode_Parse(string json)
    {
        JsonNode? strict = StrictJson.Parse(Utf8(json));
        JsonNode? plain = JsonNode.Parse(Utf8(json));

        Assert.True(JsonNode.DeepEquals(plain, strict));
        Assert.Equal(plain!.ToJsonString(), strict!.ToJsonString());
    }

    [Fact]
    public void Parse_of_null_is_null_as_JsonNode_Parse() =>
        Assert.Null(StrictJson.Parse(Utf8("null")));

    // ---- the message ----

    [Theory]
    [InlineData("{\"a\\nb\":1,\"a\\nb\":2}", "duplicate key a\\u000Ab")]
    [InlineData("{\"\\u0001\":1,\"\\u0001\":2}", "duplicate key \\u0001")]
    [InlineData("{\"x\\u001by\":1,\"x\\u001by\":2}", "duplicate key x\\u001By")]
    [InlineData("{\"r\\u202ek\":1,\"r\\u202ek\":2}", "duplicate key r\\u202Ek")]
    [InlineData("{\"l\\u2028s\":1,\"l\\u2028s\":2}", "duplicate key l\\u2028s")]
    public void The_message_escapes_a_hostile_key(string json, string message)
    {
        JsonException ex = Refused(json);

        Assert.Equal(message, ex.Message);
        Assert.DoesNotContain(ex.Message, c => ContextLine.Refused(c));
    }
}
