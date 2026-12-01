using System.Text;
using System.Text.Json;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The strict pass decodes every property name and string value: a lone surrogate escape or bytes that are not UTF-8,
/// in a name or a value, at the top or nested, make <see cref="StrictJson.Check"/>, <see cref="StrictJson.Parse"/> and
/// <see cref="StrictJson.ParseDocument"/> throw a <see cref="JsonException"/> and nothing else. The three agree on the
/// shared options: depth 64 is read and 65 refused, comments, trailing commas and a byte order mark are refused.
/// </summary>
public sealed class StrictJsonDecodeTests
{
    /// <summary>
    /// Where a template puts the bad string content.
    /// </summary>
    internal const char Slot = '~';

    /// <summary>
    /// String contents that do not decode: lone surrogate escapes (high, low, high before a non-surrogate) and bytes
    /// that are not UTF-8 (0xFF, a lead byte before ASCII, an encoded surrogate, a truncated sequence).
    /// </summary>
    internal static readonly (string Name, byte[] Bytes)[] BadContents =
    [
        ("high surrogate escape", Encoding.ASCII.GetBytes("\\ud800")),
        ("low surrogate escape", Encoding.ASCII.GetBytes("x\\udc00y")),
        ("high escape before A", Encoding.ASCII.GetBytes("\\ud800\\u0041")),
        ("0xFF", [0xFF]),
        ("C3 28", [0xC3, 0x28]),
        ("encoded surrogate ED A0 80", [0xED, 0xA0, 0x80]),
        ("truncated E2 82", [(byte)'a', 0xE2, 0x82]),
    ];

    /// <summary>
    /// <paramref name="template"/> (ASCII) with each <see cref="Slot"/> replaced by <paramref name="bad"/>.
    /// </summary>
    internal static byte[] With(string template, byte[] bad)
    {
        List<byte> bytes = [];
        foreach (char c in template)
        {
            Assert.True(c < 128, "the template is ASCII");
            if (c is Slot)
            {
                bytes.AddRange(bad);
            }
            else
            {
                bytes.Add((byte)c);
            }
        }

        return [.. bytes];
    }

    private static readonly string[] _templates =
    [
        "{\"~\":1}",
        "{\"a\":\"~\"}",
        "{\"a\":[{\"b\":{\"~\":null}}]}",
        "{\"a\":[1,{\"b\":[\"x\",\"~\"]}]}",
        "[\"~\"]",
        "\"~\"",
    ];

    public static TheoryData<string, string> Undecodable()
    {
        TheoryData<string, string> data = [];
        foreach (string template in _templates)
        {
            foreach ((string name, _) in BadContents)
            {
                data.Add(template, name);
            }
        }

        return data;
    }

    private static byte[] Case(string template, string bad) => With(template, BadContents.Single(b => b.Name == bad).Bytes);

    [Theory]
    [MemberData(nameof(Undecodable))]
    public void A_string_that_does_not_decode_is_a_JsonException_from_all_three(string template, string bad)
    {
        byte[] utf8 = Case(template, bad);

        _ = Assert.ThrowsAny<JsonException>(() => StrictJson.Check(utf8));
        _ = Assert.ThrowsAny<JsonException>(() => StrictJson.Parse(utf8));
        _ = Assert.ThrowsAny<JsonException>(() => StrictJson.ParseDocument(utf8).Dispose());
    }

    [Fact]
    public void A_lone_surrogate_in_a_name_is_reported_as_invalid_text()
    {
        JsonException ex = Assert.Throws<JsonException>(() => StrictJson.Check(Case("{\"~\":1}", "high surrogate escape")));

        Assert.Equal("invalid UTF-8 or UTF-16 in a string", ex.Message);
        _ = Assert.IsType<InvalidOperationException>(ex.InnerException, exactMatch: false);
    }

    [Theory]
    [InlineData("{\"a\":\"\\ud83d\\ude00\"}")]
    [InlineData("{\"\\ud83d\\ude00\":\"\\u00e9\"}")]
    [InlineData("{\"a\":\"\u00e9\u20ac\U0001F600\"}")]
    public void Valid_surrogate_pairs_and_multibyte_UTF8_are_read(string json)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(json);

        StrictJson.Check(utf8);
        Assert.NotNull(StrictJson.Parse(utf8));
        using JsonDocument doc = StrictJson.ParseDocument(utf8);
        Assert.Equal(JsonValueKind.Object, doc.RootElement.ValueKind);
    }

    // ---- the shared options ----

    private static string Arrays(int depth) => new string('[', depth) + new string(']', depth);

    private static string Objects(int depth) => string.Concat(Enumerable.Repeat("{\"a\":", depth - 1)) + "{}" + new string('}', depth - 1);

    /// <summary>
    /// Whether each of the three accepts <paramref name="utf8"/>; a refusal must be a <see cref="JsonException"/>.
    /// </summary>
    private static (bool Check, bool Parse, bool Document) Outcomes(byte[] utf8)
    {
        return (Accepts(() => StrictJson.Check(utf8)), Accepts(() => _ = StrictJson.Parse(utf8)), Accepts(() => StrictJson.ParseDocument(utf8).Dispose()));

        static bool Accepts(Action read)
        {
            try
            {
                read();
                return true;
            }
            catch (JsonException)
            {
                return false;
            }
        }
    }

    [Fact]
    public void Depth_64_is_read_by_all_three()
    {
        Assert.Equal((true, true, true), Outcomes(Encoding.UTF8.GetBytes(Arrays(64))));
        Assert.Equal((true, true, true), Outcomes(Encoding.UTF8.GetBytes(Objects(64))));
    }

    [Fact]
    public void Depth_65_is_refused_by_all_three()
    {
        Assert.Equal((false, false, false), Outcomes(Encoding.UTF8.GetBytes(Arrays(65))));
        Assert.Equal((false, false, false), Outcomes(Encoding.UTF8.GetBytes(Objects(65))));
    }

    [Theory]
    [InlineData("/* c */{}")]
    [InlineData("{} // c")]
    [InlineData("{\"a\":/* c */1}")]
    [InlineData("[1,// c\n2]")]
    [InlineData("[1,]")]
    [InlineData("{\"a\":1,}")]
    [InlineData("{\"a\":[1,],\"b\":2}")]
    public void Comments_and_trailing_commas_are_refused_by_all_three(string json) =>
        Assert.Equal((false, false, false), Outcomes(Encoding.UTF8.GetBytes(json)));

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"version\":\"2.4.2\"}")]
    public void A_byte_order_mark_is_refused_by_all_three(string json) =>
        Assert.Equal((false, false, false), Outcomes([0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(json)]));
}
