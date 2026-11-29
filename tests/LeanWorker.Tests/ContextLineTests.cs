using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// ConfigDir resolution and the context-line.json reader (spec C2, C3, section 13): the shipped file, the per-field
/// user overlay, Resolve and every validation rule.
/// </summary>
public sealed class ContextLineTests : IDisposable
{
    private readonly ContextLineFiles _files = new();

    public void Dispose() => _files.Dispose();

    // ---- ConfigDir

    private static Func<string, string?> Env(params (string Name, string? Value)[] vars) =>
        name => vars.FirstOrDefault(v => v.Name == name).Value;

    [Fact]
    public void ConfigDir_override_variable_wins_over_xdg_and_home()
    {
        ConfigDir dir = ConfigDir.Resolve(Env(("LEAN_WORKER_CONFIG_DIR", "/over/ride"), ("XDG_CONFIG_HOME", "/xdg")), "/home/u");
        Assert.Equal("/over/ride", dir.Root);
        Assert.Equal(Path.Combine("/over/ride", "context-line.json"), dir.File("context-line.json"));
    }

    [Fact]
    public void ConfigDir_xdg_config_home_is_next_when_no_override()
    {
        ConfigDir dir = ConfigDir.Resolve(Env(("XDG_CONFIG_HOME", "/xdg")), "/home/u");
        Assert.Equal(Path.Combine("/xdg", "lean-worker"), dir.Root);
    }

    [Fact]
    public void ConfigDir_falls_back_to_dot_config_under_home()
    {
        ConfigDir dir = ConfigDir.Resolve(Env(), "/home/u");
        Assert.Equal(Path.Combine("/home/u", ".config", "lean-worker"), dir.Root);
    }

    [Fact]
    public void ConfigDir_empty_variables_count_as_unset()
    {
        Assert.Equal(Path.Combine("/xdg", "lean-worker"),
            ConfigDir.Resolve(Env(("LEAN_WORKER_CONFIG_DIR", string.Empty), ("XDG_CONFIG_HOME", "/xdg")), "/home/u").Root);
        Assert.Equal(Path.Combine("/home/u", ".config", "lean-worker"),
            ConfigDir.Resolve(Env(("LEAN_WORKER_CONFIG_DIR", string.Empty), ("XDG_CONFIG_HOME", string.Empty)), "/home/u").Root);
    }

    // ---- the shipped file alone

    [Fact]
    public void The_real_shipped_file_alone_defaults_to_040_with_windows_and_no_lines()
    {
        ContextLine line = ContextLine.Load(_files.Config, ContextLine.ShippedPath());

        Assert.Equal(0.40, line.Default);
        Assert.NotEmpty(line.Models);
        Assert.All(line.Models.Values, m => Assert.Null(m.Entry.Line));
        Assert.All(line.Models.Values, m => Assert.NotNull(m.Entry.Window));
        Assert.False(line.UserFilePresent);
        Assert.Equal("default (shipped)", line.DefaultSource);
    }

    [Fact]
    public void A_shipped_file_alone_resolves_any_model_to_the_default_with_no_window()
    {
        ContextLineResolution r = _files.Load().Resolve("acme/one");

        Assert.Equal(new ContextLineResolution("acme/one", 0.40, Window: null, "default (shipped)", WindowSource: null), r);
    }

    [Fact]
    public void Without_a_default_anywhere_the_built_in_040_applies()
    {
        _ = _files.WriteShipped(/*lang=json,strict*/ """{"schema":1}""");

        ContextLine line = _files.Load();

        Assert.Equal(0.40, line.Default);
        Assert.Equal("default (built-in)", line.DefaultSource);
        Assert.Equal("default (built-in)", line.Resolve("acme/one").LineSource);
    }

    [Fact]
    public void A_user_default_overrides_the_shipped_one()
    {
        _ = _files.WriteUser(/*lang=json,strict*/ """{"schema":1,"default":0.30}""");

        ContextLine line = _files.Load();

        Assert.True(line.UserFilePresent);
        Assert.Equal(0.30, line.Default);
        Assert.Equal("default (user)", line.DefaultSource);
        Assert.Equal(_files.UserFile, line.UserFile);
    }

    // ---- overlay and Resolve

    private ContextLineFiles Overlay(string shippedEntry, string userEntry)
    {
        _ = _files.WriteShipped($$$"""{"schema":1,"default":0.40,"models":{"acme/m":{{{shippedEntry}}}}}""");
        return _files.WriteUser($$$"""{"schema":1,"models":{"acme/m":{{{userEntry}}}}}""");
    }

    [Fact]
    public void A_user_line_keeps_the_shipped_window()
    {
        ContextLineResolution r = Overlay("""{"line":0.30,"window":200000}""", """{"line":0.35}""").Load().Resolve("acme/m");

        Assert.Equal(new ContextLineResolution("acme/m", 0.35, 200000, "user", "shipped"), r);
    }

    [Fact]
    public void A_user_window_keeps_the_shipped_line()
    {
        ContextLineResolution r = Overlay("""{"line":0.30,"window":200000}""", """{"window":1000000}""").Load().Resolve("acme/m");

        Assert.Equal(new ContextLineResolution("acme/m", 0.30, 1000000, "shipped", "user"), r);
    }

    [Fact]
    public void A_user_line_and_window_replace_both()
    {
        ContextLineResolution r = Overlay("""{"line":0.30,"window":200000}""", """{"line":0.25,"window":50000}""").Load().Resolve("acme/m");

        Assert.Equal(new ContextLineResolution("acme/m", 0.25, 50000, "user", "user"), r);
    }

    [Fact]
    public void A_user_window_keeps_the_shipped_reason_and_signature_of_the_line()
    {
        ContextLine line = Overlay("""{"line":0.45,"reason":"big tasks","signedBy":"operator","date":"2026-01-01"}""", """{"window":1000}""").Load();

        ContextLineEntry e = line.Models["acme/m"].Entry;
        Assert.Equal((0.45, 1000L, "big tasks", "operator", "2026-01-01"), (e.Line, e.Window, e.Reason, e.SignedBy, e.Date));
        Assert.Equal("shipped", line.Models["acme/m"].LineSource);
        Assert.Equal("user", line.Models["acme/m"].WindowSource);
    }

    [Fact]
    public void A_user_line_brings_its_own_reason_and_drops_the_shipped_one()
    {
        ContextLine line = Overlay("""{"line":0.45,"reason":"big tasks","signedBy":"operator"}""", """{"line":0.30}""").Load();

        ContextLineEntry e = line.Models["acme/m"].Entry;
        Assert.Equal(0.30, e.Line);
        Assert.Null(e.Reason);
        Assert.Null(e.SignedBy);
    }

    [Fact]
    public void A_model_only_in_the_user_file_is_sourced_user()
    {
        _ = _files.WriteUser(/*lang=json,strict*/ """{"schema":1,"models":{"acme/u":{"line":0.2,"window":10}}}""");

        Assert.Equal(new ContextLineResolution("acme/u", 0.2, 10, "user", "user"), _files.Load().Resolve("acme/u"));
    }

    [Fact]
    public void A_model_only_in_the_shipped_file_is_sourced_shipped()
    {
        _ = _files.WriteShipped(/*lang=json,strict*/ """{"schema":1,"models":{"acme/s":{"line":0.2,"window":10}}}""");

        Assert.Equal(new ContextLineResolution("acme/s", 0.2, 10, "shipped", "shipped"), _files.Load().Resolve("acme/s"));
    }

    [Fact]
    public void An_entry_with_only_a_window_uses_the_default_line_and_names_its_source()
    {
        _ = _files.WriteUser(/*lang=json,strict*/ """{"schema":1,"default":0.35,"models":{"acme/w":{"window":500}}}""");

        Assert.Equal(new ContextLineResolution("acme/w", 0.35, 500, "default (user)", "user"), _files.Load().Resolve("acme/w"));
    }

    [Fact]
    public void A_model_without_an_entry_gets_the_default_line_and_a_null_window()
    {
        _ = _files.WriteUser(/*lang=json,strict*/ """{"schema":1,"default":0.35,"models":{"acme/a":{"line":0.2}}}""");

        Assert.Equal(new ContextLineResolution("acme/other", 0.35, Window: null, "default (user)", WindowSource: null), _files.Load().Resolve("acme/other"));
    }

    [Fact]
    public void Resolve_matches_the_key_exactly()
    {
        _ = _files.WriteUser(/*lang=json,strict*/ """{"schema":1,"models":{"acme/a":{"line":0.2}}}""");

        ContextLine line = _files.Load();

        Assert.Equal(0.2, line.Resolve("acme/a").Line);
        Assert.Equal(0.40, line.Resolve("ACME/A").Line);
        Assert.Equal(0.40, line.Resolve("acme/a-20260101").Line);
    }

    // ---- validation

    public static TheoryData<string, string> Rejected()
    {
        return new TheoryData<string, string>
        {
        // unknown keys
        { /*lang=json,strict*/ """{"schema":1,"extra":1}""", "unknown key \"extra\" at top level" },
        { /*lang=json,strict*/ """{"schema":1,"models":{"a/b":{"line":0.3,"bogus":true}}}""", "unknown key \"bogus\" at models[\"a/b\"]" },
        // schema
        { /*lang=json,strict*/ """{"models":{}}""", "schema is required" },
        { /*lang=json,strict*/ """{"schema":2}""", "schema must be the number 1" },
        { /*lang=json,strict*/ """{"schema":"1"}""", "schema must be the number 1" },
        // line
        { /*lang=json,strict*/ """{"schema":1,"models":{"a/b":{"line":0}}}""", "models[\"a/b\"].line must be above 0 and below 1" },
        { /*lang=json,strict*/ """{"schema":1,"models":{"a/b":{"line":1}}}""", "models[\"a/b\"].line must be above 0 and below 1" },
        { /*lang=json,strict*/ """{"schema":1,"models":{"a/b":{"line":-0.1}}}""", "models[\"a/b\"].line must be above 0 and below 1" },
        { /*lang=json,strict*/ """{"schema":1,"models":{"a/b":{"line":"0.3"}}}""", "models[\"a/b\"].line must be a number" },
        { /*lang=json,strict*/ """{"schema":1,"models":{"a/b":{"line":null}}}""", "models[\"a/b\"].line must be a number" },
        { /*lang=json,strict*/ """{"schema":1,"default":0}""", "default must be above 0 and below 1" },
        { /*lang=json,strict*/ """{"schema":1,"default":"0.3"}""", "default must be a number" },
        // window
        { /*lang=json,strict*/ """{"schema":1,"models":{"a/b":{"window":0}}}""", "models[\"a/b\"].window must be a positive integer" },
        { /*lang=json,strict*/ """{"schema":1,"models":{"a/b":{"window":-5}}}""", "models[\"a/b\"].window must be a positive integer" },
        { /*lang=json,strict*/ """{"schema":1,"models":{"a/b":{"window":1.5}}}""", "models[\"a/b\"].window must be a positive integer" },
        { /*lang=json,strict*/ """{"schema":1,"models":{"a/b":{"window":"100"}}}""", "models[\"a/b\"].window must be a positive integer" },
        // default above 0.40
        { /*lang=json,strict*/ """{"schema":1,"default":0.45}""", "default is 0.45, above 0.40" },
        { /*lang=json,strict*/ """{"schema":1,"default":0.45,"reason":"because"}""", "unknown key \"reason\" at top level" },
        // signing
        { /*lang=json,strict*/ """{"schema":1,"models":{"a/b":{"line":0.45}}}""", "models[\"a/b\"].line is 0.45, above 0.40, and needs a non-empty \"reason\"" },
        { /*lang=json,strict*/ """{"schema":1,"models":{"a/b":{"line":0.45,"signedBy":"operator"}}}""", "needs a non-empty \"reason\"" },
        { /*lang=json,strict*/ """{"schema":1,"models":{"a/b":{"line":0.45,"reason":"r"}}}""", "needs \"signedBy\": \"operator\" (got none)" },
        { /*lang=json,strict*/ """{"schema":1,"models":{"a/b":{"line":0.45,"reason":"r","signedBy":"agent"}}}""", "needs \"signedBy\": \"operator\" (got \"agent\")" },
        { /*lang=json,strict*/ """{"schema":1,"models":{"a/b":{"line":0.45,"reason":"r","signedBy":"Operator"}}}""", "needs \"signedBy\": \"operator\" (got \"Operator\")" },
        // structure
        { /*lang=json,strict*/ """{"schema":1,"schema":1}""", "is not valid JSON" },
        { /*lang=json,strict*/ """{"schema":1,"models":{"a/b":{"line":0.3},"a/b":{"line":0.2}}}""", "is not valid JSON" },
        { /*lang=json,strict*/ """{"schema":1,"models":{"a/b":{"line":0.3,"line":0.2}}}""", "is not valid JSON" },
        { """{"schema":1,}""", "is not valid JSON" },
        { """{"schema":1,"models":{"a/b":{"line":0.3,}}}""", "is not valid JSON" },
        { "{\"schema\":1, // note\n\"models\":{}}", "is not valid JSON" },
        { "{\"schema\":1, /* note */ \"models\":{}}", "is not valid JSON" },
        { /*lang=json,strict*/ """{"schema":1,"models":{"":{"line":0.3}}}""", "a model key must not be empty" },
        { """{"schema":1,""", "is not valid JSON" },
        { "not json", "is not valid JSON" },
        { string.Empty, "is not valid JSON" },
        { /*lang=json,strict*/ "[1]", "the document must be a JSON object" },
        };
    }

    [Theory]
    [MemberData(nameof(Rejected))]
    public void A_user_file_that_breaks_a_rule_is_rejected_naming_the_file_and_the_rule(string json, string rule)
    {
        _ = _files.WriteUser(json);

        LaunchException ex = Assert.Throws<LaunchException>(() => _files.Load());

        Assert.Contains(_files.UserFile, ex.Message, StringComparison.Ordinal);
        Assert.Contains(rule, ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(Rejected))]
    public void A_shipped_file_that_breaks_a_rule_is_rejected_naming_the_file_and_the_rule(string json, string rule)
    {
        _ = _files.WriteShipped(json);

        LaunchException ex = Assert.Throws<LaunchException>(() => _files.Load());

        Assert.Contains(_files.Shipped, ex.Message, StringComparison.Ordinal);
        Assert.Contains(rule, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_missing_shipped_file_throws_naming_it()
    {
        File.Delete(_files.Shipped);

        LaunchException ex = Assert.Throws<LaunchException>(() => _files.Load());

        Assert.Contains(_files.Shipped, ex.Message, StringComparison.Ordinal);
        Assert.Contains("context-line.json", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void An_entry_at_045_with_a_reason_signed_by_the_operator_is_valid()
    {
        _ = _files.WriteUser(/*lang=json,strict*/ """{"schema":1,"models":{"a/b":{"line":0.45,"reason":"long refactors","signedBy":"operator","date":"2026-11-01"}}}""");

        ContextLineResolution r = _files.Load().Resolve("a/b");

        Assert.Equal(0.45, r.Line);
        Assert.Equal("user", r.LineSource);
    }

    [Fact]
    public void An_entry_at_exactly_040_needs_no_signature()
    {
        _ = _files.WriteUser(/*lang=json,strict*/ """{"schema":1,"default":0.40,"models":{"a/b":{"line":0.40}}}""");

        ContextLine line = _files.Load();

        Assert.Equal(0.40, line.Resolve("a/b").Line);
        Assert.Equal(0.40, line.Default);
    }

    [Fact]
    public void A_blank_reason_does_not_satisfy_the_signing_rule()
    {
        _ = _files.WriteUser(/*lang=json,strict*/ """{"schema":1,"models":{"a/b":{"line":0.45,"reason":"  ","signedBy":"operator"}}}""");

        LaunchException ex = Assert.Throws<LaunchException>(() => _files.Load());

        Assert.Contains("non-empty \"reason\"", ex.Message, StringComparison.Ordinal);
    }
}
