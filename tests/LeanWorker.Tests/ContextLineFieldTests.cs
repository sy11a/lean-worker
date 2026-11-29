using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The review fixes to what context-line.json may say: refused characters, a lone surrogate, entry rules and the
/// strict ConfigDir.
/// </summary>
public sealed class ContextLineFieldTests : IDisposable
{
    private static readonly int[] _refusedCodes =
        [0x01, 0x09, 0x0A, 0x1F, 0x7F, 0x80, 0x85, 0x9F, 0x2028, 0x2029, 0x202A, 0x202E, 0x2066, 0x2069];

    private static readonly string[] _fields = ["model key", "reason", "signedBy", "date"];

    private readonly ContextLineFiles _files = new();

    public void Dispose() => _files.Dispose();

    public static TheoryData<int, string> RefusedInFields()
    {
        TheoryData<int, string> data = [];
        foreach (string field in _fields)
        {
            foreach (int code in _refusedCodes)
            {
                data.Add(code, field);
            }
        }

        return data;
    }

    private static string UserJson(string field, int code)
    {
        string c = $"\\u{code:X4}";
        return field is "model key"
            ? Doc("a" + c + "b", "{\"line\":0.3}")
            : Doc("a/b", "{\"line\":0.3,\"" + field + "\":\"x" + c + "y\"}");
    }

    private static string Doc(string key, string entry) => "{\"schema\":1,\"models\":{\"" + key + "\":" + entry + "}}";

    private LaunchException Invalid(string json) => Assert.Throws<LaunchException>(() => _files.WriteUser(json).Load());

    [Theory]
    [MemberData(nameof(RefusedInFields))]
    public void A_refused_character_is_refused_naming_the_field_and_shown_as_an_escape(int code, string field)
    {
        LaunchException ex = Invalid(UserJson(field, code));

        Assert.Contains(field, ex.Message, StringComparison.Ordinal);
        Assert.Contains($"\\u{code:X4}", ex.Message, StringComparison.Ordinal);
        Assert.Contains(_files.UserFile, ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(ex.Message, c => ContextLine.Refused(c));
    }

    [Fact]
    public void A_lone_surrogate_in_reason_is_a_launch_failure() =>
        Invalid(/*lang=json,strict*/ """{"schema":1,"models":{"a/b":{"line":0.3,"reason":"\ud800"}}}""");

    // ---- entries

    [Theory]
    [InlineData("reason", "\"why\"")]
    [InlineData("signedBy", "\"operator\"")]
    [InlineData("date", "\"2026-11-01\"")]
    public void A_reason_signedBy_or_date_without_a_line_is_invalid(string key, string value)
    {
        LaunchException ex = Invalid(Doc("a/b", "{\"window\":1000,\"" + key + "\":" + value + "}"));

        Assert.Contains($"\"{key}\"", ex.Message, StringComparison.Ordinal);
        Assert.Contains("no \"line\"", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("2026-02-30")]
    [InlineData("2026-1-5")]
    [InlineData("20261105")]
    public void A_date_that_is_not_a_real_YYYY_MM_DD_is_invalid(string date)
    {
        LaunchException ex = Invalid(Doc("a/b", "{\"line\":0.3,\"date\":\"" + date + "\"}"));

        Assert.Contains("date", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_real_date_is_valid()
    {
        _ = _files.WriteUser(/*lang=json,strict*/ """{"schema":1,"models":{"a/b":{"line":0.3,"date":"2026-11-29"}}}""");

        Assert.Equal("2026-11-29", _files.Load().Models["a/b"].Entry.Date);
    }

    [Theory]
    [InlineData("\\u200b")]
    [InlineData("---")]
    public void A_reason_without_a_letter_or_digit_is_invalid(string reason)
    {
        LaunchException ex = Invalid(Doc("a/b", "{\"line\":0.3,\"reason\":\"" + reason + "\"}"));

        Assert.Contains("reason", ex.Message, StringComparison.Ordinal);
        Assert.Contains("letter or digit", ex.Message, StringComparison.Ordinal);
    }

    // ---- ConfigDir

    private static Func<string, string?> Env(params (string Name, string? Value)[] vars) =>
        name => vars.FirstOrDefault(v => v.Name == name).Value;

    [Fact]
    public void A_relative_XDG_CONFIG_HOME_is_ignored()
    {
        ConfigDir dir = ConfigDir.Resolve(Env(("XDG_CONFIG_HOME", "rel/cfg")), "/home/u");

        Assert.Equal(Path.Combine("/home/u", ".config", "lean-worker"), dir.Root);
    }

    [Fact]
    public void A_relative_LEAN_WORKER_CONFIG_DIR_throws()
    {
        LaunchException ex = Assert.Throws<LaunchException>(() => ConfigDir.Resolve(Env(("LEAN_WORKER_CONFIG_DIR", "rel/cfg")), "/home/u"));

        Assert.Contains("LEAN_WORKER_CONFIG_DIR", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void An_empty_home_throws_when_it_is_needed_and_not_otherwise()
    {
        _ = Assert.Throws<LaunchException>(() => ConfigDir.Resolve(Env(), string.Empty));
        _ = Assert.Throws<LaunchException>(() => ConfigDir.Resolve(Env(("XDG_CONFIG_HOME", "rel")), string.Empty));
        Assert.Equal("/over/ride", ConfigDir.Resolve(Env(("LEAN_WORKER_CONFIG_DIR", "/over/ride")), string.Empty).Root);
        Assert.Equal(Path.Combine("/xdg", "lean-worker"), ConfigDir.Resolve(Env(("XDG_CONFIG_HOME", "/xdg")), string.Empty).Root);
    }
}
