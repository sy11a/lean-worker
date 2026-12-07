using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// #231 (spec V3): a provider's <c>options.baseURL</c> names a host pinned for that provider id in
/// <c>provider-origins.json</c> (the shipped file next to the launcher, the operator's file in the config directory over
/// it), through <see cref="ProviderPins.Check"/> with <c>LEAN_WORKER_CONFIG_DIR</c> on a temp folder; the shipped file's
/// own faults through <see cref="ProviderOrigins.Load"/>. Fail closed.
/// </summary>
[Collection("launcher-process-state")]
[UnsupportedOSPlatform("windows")]
public sealed class ProviderOriginsTests : IDisposable
{
    private const string File = "opencode.json";

    private const string Anthropic = "https://api.anthropic.com";

    private readonly TempDirs _dirs = new();

    private readonly string _config;

    private readonly EnvScope _env;

    public ProviderOriginsTests()
    {
        _config = _dirs.Create("lw-origins-config");
        _env = new((ConfigDir.OverrideVariable, _config));
    }

    public void Dispose()
    {
        _env.Dispose();
        _dirs.Dispose();
    }

    private string UserFile => Path.Combine(_config, ProviderOrigins.FileName);

    private static string ShippedFile => Path.Combine(AppContext.BaseDirectory, ProviderOrigins.FileName);

    private static void Check(string id, string endpoint) => ProviderPins.Check(new JsonObject { [id] = new JsonObject { ["options"] = new JsonObject { ["baseURL"] = endpoint } } }, File);

    private void WriteUser(string text) => System.IO.File.WriteAllText(UserFile, text);

    private static void AssertNotPinned(string id, string baseUrl)
    {
        LaunchException ex = Assert.Throws<LaunchException>(() => Check(id, baseUrl));

        Assert.StartsWith(File + ": provider." + id + ".options.baseURL ", ex.Message, StringComparison.Ordinal);
        Assert.Contains("which is not pinned for provider " + id + " (V3, #231", ex.Message, StringComparison.Ordinal);
    }

    // ---- the shipped defaults

    [Theory]
    [InlineData("anthropic", "https://api.anthropic.com/v1")]
    [InlineData("zai", "https://api.z.ai/api/paas/v4")]
    [InlineData("zai-coding-plan", "https://api.z.ai/api/coding/paas/v4")]
    [InlineData("deepseek", "https://api.deepseek.com")]
    [InlineData("minimax", "https://api.minimax.io/v1")]
    [InlineData("minimax-coding-plan", "https://api.minimax.io/anthropic/v1")]
    public void The_shipped_file_allows_a_known_provider_its_own_api_origin(string id, string endpoint) => Check(id, endpoint);

    [Theory]
    [InlineData("anthropic", "https://api.z.ai/v1")]
    [InlineData("zai", "https://api.anthropic.com")]
    [InlineData("deepseek", "https://api.minimax.io")]
    [InlineData("my-proxy", "https://api.anthropic.com")]
    [InlineData("Anthropic", "https://api.anthropic.com")]
    public void Another_providers_origin_or_an_id_in_neither_file_is_refused(string id, string endpoint) => AssertNotPinned(id, endpoint);

    [Theory]
    [InlineData("anthropic", "http://localhost:8080/v1")]
    [InlineData("anthropic", "http://127.0.0.1:4000")]
    [InlineData("my-proxy", "http://[::1]:4000/v1")]
    public void Loopback_http_passes_for_every_provider(string id, string endpoint) => Check(id, endpoint);

    [Fact]
    public void Https_to_a_loopback_host_needs_an_entry() => AssertNotPinned("anthropic", "https://127.0.0.1:4000");

    // ---- how a host compares

    [Theory]
    [InlineData("HTTPS://API.ANTHROPIC.COM/v1")]
    [InlineData("https://Api.Anthropic.Com")]
    [InlineData("https://api.anthropic.com:8443/any/other/path?q=1")]
    [InlineData("https://api.anthropic.com:443")]
    public void Scheme_and_host_ignore_case_and_port_and_path_are_free(string endpoint) => Check("anthropic", endpoint);

    [Theory]
    [InlineData("https://api.anthropic.com./v1")]
    [InlineData("https://api.anthropic.com.evil.example/v1")]
    [InlineData("https://xapi.anthropic.com")]
    [InlineData("https://eu.api.anthropic.com")]
    [InlineData("https://anthropic.com")]
    [InlineData("https://api.anthropic.co")]
    [InlineData("https://аpi.anthropic.com")]
    [InlineData("https://apı.anthropic.com")]
    public void A_trailing_dot_or_a_look_alike_host_is_refused(string endpoint) => AssertNotPinned("anthropic", endpoint);

    [Fact]
    public void The_refusal_names_the_origin_with_a_port_that_is_not_the_default_and_no_path()
    {
        LaunchException ex = Assert.Throws<LaunchException>(() => Check("anthropic", "https://proxy.example:8443/secret-path?token=t"));

        Assert.Contains("names https://proxy.example:8443, which is not pinned", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-path", ex.Message, StringComparison.Ordinal);
    }

    // ---- the operator's file

    [Fact]
    public void The_operators_list_replaces_a_providers_shipped_one_wholesale()
    {
        WriteUser("{\"providers\":{\"anthropic\":[\"https://proxy.example\"],\"my-proxy\":[\"https://mine.example:9/p\"]}}");

        Check("anthropic", "https://proxy.example/v1");
        AssertNotPinned("anthropic", Anthropic);
        Check("my-proxy", "https://mine.example/other");
        Check("zai", "https://api.z.ai");
    }

    [Fact]
    public void An_empty_operator_list_leaves_a_provider_no_remote_origin()
    {
        WriteUser("{\"providers\":{\"anthropic\":[]}}");

        AssertNotPinned("anthropic", Anthropic);
        Check("anthropic", "http://localhost:1");
    }

    private static void AssertEveryBaseUrlRefuses(string expected)
    {
        foreach ((string id, string baseUrl) in new[] { ("anthropic", Anthropic), ("zai", "https://api.z.ai"), ("anthropic", "http://127.0.0.1:4000") })
        {
            LaunchException ex = Assert.Throws<LaunchException>(() => Check(id, baseUrl));
            Assert.Contains(expected, ex.Message, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("{\"providers\":{\"x\":[\"http://api.example.com\"]}}", "not an https:// origin without user info")]
    [InlineData("{\"providers\":{\"x\":[\"http://127.0.0.1\"]}}", "not an https:// origin without user info")]
    [InlineData("{\"providers\":{\"x\":[\"https://user@api.example.com\"]}}", "not an https:// origin without user info")]
    [InlineData("{\"providers\":{\"x\":[\"https://u:p@api.example.com\"]}}", "not an https:// origin without user info")]
    [InlineData("{\"providers\":{\"x\":[\"api.example.com\"]}}", "not an https:// origin without user info")]
    [InlineData("{\"providers\":{\"x\":[\"ftp://api.example.com\"]}}", "not an https:// origin without user info")]
    [InlineData("{\"providers\":{\"x\":[1]}}", "must hold origin strings")]
    [InlineData("{\"providers\":{\"x\":[null]}}", "must hold origin strings")]
    [InlineData("{\"providers\":{\"x\":\"https://api.example.com\"}}", "must be an array of origin strings")]
    [InlineData("{\"providers\":{\"a b\":[]}}", "the provider id")]
    [InlineData("{\"providers\":[]}", "providers must be an object")]
    [InlineData("{}", "providers must be an object")]
    [InlineData("{\"providers\":{},\"extra\":1}", "the key \"extra\" is not allowed")]
    [InlineData("{\"providers\":", ProviderOrigins.FileName)]
    [InlineData("", ProviderOrigins.FileName)]
    public void A_malformed_operator_file_refuses_every_base_url(string text, string expected)
    {
        WriteUser(text);

        AssertEveryBaseUrlRefuses(expected);
    }

    [Theory]
    [InlineData("folder")]
    [InlineData("link")]
    [InlineData("large")]
    public void An_operator_file_that_cannot_be_taken_refuses_every_base_url(string kind)
    {
        if (kind is "folder")
        {
            _ = Directory.CreateDirectory(UserFile);
        }
        else if (kind is "link")
        {
            _ = System.IO.File.CreateSymbolicLink(UserFile, ShippedFile);
        }
        else
        {
            WriteUser("{\"providers\":{}}" + new string(' ', 64 * 1024));
        }

        AssertEveryBaseUrlRefuses(kind is "large" ? "is larger than 65536 bytes" : "is not a regular file");
    }

    [Fact]
    public void An_unreadable_operator_file_refuses_every_base_url()
    {
        Assert.SkipWhen(Environment.IsPrivilegedProcess, "root reads a mode 000 file");
        WriteUser("{\"providers\":{}}");
        System.IO.File.SetUnixFileMode(UserFile, UnixFileMode.None);

        AssertEveryBaseUrlRefuses("could not be read");
    }

    [Fact]
    public void An_unresolvable_config_directory_refuses_every_base_url()
    {
        using EnvScope relative = new((ConfigDir.OverrideVariable, "relative/config"));

        AssertEveryBaseUrlRefuses(ConfigDir.OverrideVariable);
    }

    [Fact]
    public void A_config_without_a_base_url_never_reads_the_surface()
    {
        WriteUser("not json");

        ProviderPins.Check(JsonNode.Parse("{\"anthropic\":{\"options\":{\"apiKey\":\"{env:ANTHROPIC_API_KEY}\"}}}"), File);
    }

    // ---- the shipped file's own faults (ForHost reads it next to the launcher: Load, the same call, on temp files)

    [Theory]
    [InlineData(null, "no provider-origins.json found")]
    [InlineData("{\"providers\":", ProviderOrigins.FileName)]
    [InlineData("{\"providers\":{\"x\":[\"http://api.example.com\"]}}", "not an https:// origin")]
    [InlineData("{}", "providers must be an object")]
    public void A_missing_or_malformed_shipped_file_refuses_even_with_a_good_operator_file(string? text, string expected)
    {
        string shipped = Path.Combine(_dirs.Create("lw-origins-shipped"), ProviderOrigins.FileName);
        if (text is not null)
        {
            System.IO.File.WriteAllText(shipped, text);
        }

        WriteUser("{\"providers\":{\"anthropic\":[\"https://api.anthropic.com\"]}}");

        LaunchException ex = Assert.Throws<LaunchException>(() => ProviderOrigins.Load(shipped, UserFile));

        Assert.Contains(expected, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void An_unreadable_shipped_file_refuses()
    {
        Assert.SkipWhen(Environment.IsPrivilegedProcess, "root reads a mode 000 file");
        string shipped = Path.Combine(_dirs.Create("lw-origins-shipped"), ProviderOrigins.FileName);
        System.IO.File.WriteAllText(shipped, "{\"providers\":{}}");
        System.IO.File.SetUnixFileMode(shipped, UnixFileMode.None);

        LaunchException ex = Assert.Throws<LaunchException>(() => ProviderOrigins.Load(shipped, UserFile));

        Assert.Contains("could not be read", ex.Message, StringComparison.Ordinal);
    }
}
