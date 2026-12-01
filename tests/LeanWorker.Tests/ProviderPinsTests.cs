using System.Collections;
using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// P3-04 (spec V3 provider rules; reviews M8, round 3 minor 9): the global config of the v2 home may hold
/// <c>provider</c>; <c>{env:</c> and <c>{file:</c> refuse anywhere in the file (keys, header names, model ids, model
/// options; either case; escaped too), but as the whole <c>options.apiKey</c> value <c>{env:&lt;ID&gt;_API_KEY}</c> of
/// that provider's own id, never a password variable nor an <c>OPENCODE_*</c> name. Also the run client's environment
/// (<see cref="Opencode2Runtime.ClientEnvironment"/>): no password variable reaches it.
/// </summary>
[UnsupportedOSPlatform("windows")]
public sealed class ProviderPinsTests : IDisposable
{
    private const string File = "opencode.json";

    private readonly Opencode2Rig _rig = new();

    public void Dispose() => _rig.Dispose();

    private static void CheckText(string text) => ProviderPins.CheckText(text, JsonNode.Parse(text)!.AsObject(), File);

    private static string Provider(string id, string entry) => "{\"update\":\"disable\",\"provider\":{\"" + id + "\":" + entry + "}}";

    // ---- the substitution check ----

    [Theory]
    [InlineData("zai-coding-plan", "{env:ZAI_CODING_PLAN_API_KEY}")]
    [InlineData("anthropic", "{env:ANTHROPIC_API_KEY}")]
    [InlineData("my_prov2", "{env:MY_PROV2_API_KEY}")]
    public void The_whole_api_key_naming_the_provider_own_variable_passes(string id, string key)
    {
        string text = Provider(id, "{\"options\":{\"apiKey\":\"" + key + "\",\"baseURL\":\"https://api.example.com/v1\"},\"models\":{\"m\":{\"limit\":{\"context\":1000}}}}");

        CheckText(text);
        ProviderPins.Check(JsonNode.Parse(text)!["provider"], File);
    }

    [Theory]
    [InlineData("{\"options\":{\"headers\":{\"{env:HOME}\":\"v\"}}}")]
    [InlineData("{\"options\":{\"headers\":{\"x-key\":\"{env:X_API_KEY}\"}}}")]
    [InlineData("{\"options\":{\"headers\":{\"x-key\":\"{file:/etc/passwd}\"}}}")]
    [InlineData("{\"options\":{\"headers\":{\"{ENV:HOME}\":\"v\"}}}")]
    [InlineData("{\"options\":{\"headers\":{\"x\":\"{File:/etc/passwd}\"}}}")]
    [InlineData("{\"options\":{\"headers\":{\"x\":\"\\u007benv:X_API_KEY}\"}}}")]
    [InlineData("{\"options\":{\"headers\":{\"\\u007benv:HOME}\":\"v\"}}}")]
    [InlineData("{\"models\":{\"{env:MODEL}\":{}}}")]
    [InlineData("{\"models\":{\"\\u007bfile:/x}\":{}}}")]
    [InlineData("{\"models\":{\"m\":{\"options\":{\"thinking\":\"{env:X}\"}}}}")]
    [InlineData("{\"models\":{\"m\":{\"options\":{\"a\":{\"b\":[\"{eNv:X}\"]}}}}}")]
    [InlineData("{\"models\":{\"m\":{\"headers\":{\"x\":\"{env:X}\"}}}}")]
    [InlineData("{\"models\":{\"m\":{\"name\":\"\\u007Benv:X}\"}}}")]
    [InlineData("{\"name\":\"{env:X}\"}")]
    [InlineData("{\"options\":{\"baseURL\":\"https://{env:HOST}/v1\"}}")]
    public void A_placeholder_outside_the_api_key_is_refused_in_any_case_and_when_escaped(string entry)
    {
        LaunchException ex = Assert.Throws<LaunchException>(() => CheckText(Provider("x", entry)));

        Assert.Contains("{env:...} or {file:...}", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("{\"update\":\"disable\",\"{env:X}\":1}")]
    [InlineData("{\"update\":\"{env:X}\"}")]
    [InlineData("{\"$schema\":\"https://opencode.ai/{file:/x}\",\"update\":\"disable\"}")]
    public void A_placeholder_anywhere_else_in_the_file_is_refused(string text) =>
        _ = Assert.Throws<LaunchException>(() => CheckText(text));

    [Theory]
    [InlineData("x", "{env:Y_API_KEY}")]
    [InlineData("x", "{env:x_API_KEY}")]
    [InlineData("x", "Bearer {env:X_API_KEY}")]
    [InlineData("x", "{env:X_API_KEY} ")]
    [InlineData("x", "{env:X_API_KEY}{env:X_API_KEY}")]
    [InlineData("x", "{file:/home/me/key}")]
    [InlineData("x", "{env:X_API_KEY}\\n")]
    [InlineData("x", "sk-literal-key")]
    [InlineData("opencode", "{env:OPENCODE_API_KEY}")]
    [InlineData("opencode-server", "{env:OPENCODE_SERVER_API_KEY}")]
    [InlineData("x", "{env:OPENCODE_SERVER_PASSWORD}")]
    [InlineData("x", "{env:OPENCODE_PASSWORD}")]
    [InlineData("a.b", "{env:A.B_API_KEY}")]
    [InlineData("a.b", "{env:A_B_API_KEY}")]
    public void An_api_key_that_is_not_exactly_the_provider_own_variable_is_refused(string id, string key)
    {
        string text = Provider(id, "{\"options\":{\"apiKey\":\"" + key + "\"}}");

        _ = Assert.Throws<LaunchException>(() =>
        {
            CheckText(text);
            ProviderPins.Check(JsonNode.Parse(text)!["provider"], File);
        });
    }

    [Theory]
    [InlineData("x", "X_API_KEY", "X_API_KEY")]
    [InlineData("zai-coding-plan", "ZAI_CODING_PLAN_API_KEY", "ZAI_CODING_PLAN_API_KEY")]
    [InlineData("x", "Y_API_KEY", null)]
    [InlineData("opencode", "OPENCODE_API_KEY", null)]
    [InlineData("a.b", "A_B_API_KEY", null)]
    public void The_api_key_name_is_bound_to_its_provider(string id, string name, string? allowed) =>
        Assert.Equal(allowed, ProviderPins.ApiKeyName("{env:" + name + "}", id));

    // ---- a model's options: nested values, each string plain (ProviderPins.Check) ----

    [Fact]
    public void A_model_options_tree_of_plain_strings_numbers_flags_and_nulls_passes()
    {
        string text = Provider("x", "{\"models\":{\"m\":{\"options\":{\"thinking\":{\"type\":\"enabled\",\"budgetTokens\":1024},"
            + "\"tags\":[\"a\",1,true,null,[\"b\",{\"c\":\"d\"}]],\"flag\":false,\"none\":null,\"plain\":\"text {env without colon\"}}}}");

        ProviderPins.Check(JsonNode.Parse(text)!["provider"], File);
    }

    [Theory]
    [InlineData("{\"thinking\":\"{env:X}\"}", "provider.x.models.m.options.thinking")]
    [InlineData("{\"a\":{\"b\":\"{file:/etc/passwd}\"}}", "provider.x.models.m.options.a.b")]
    [InlineData("{\"a\":[\"ok\",\"{env:X}\"]}", "provider.x.models.m.options.a[]")]
    [InlineData("{\"a\":[[{\"b\":\"{env:X}\"}]]}", "provider.x.models.m.options.a[][].b")]
    public void A_placeholder_at_any_depth_of_a_model_options_is_refused_naming_its_path(string options, string at)
    {
        string text = Provider("x", "{\"models\":{\"m\":{\"options\":" + options + "}}}");

        LaunchException ex = Assert.Throws<LaunchException>(() => ProviderPins.Check(JsonNode.Parse(text)!["provider"], File));

        Assert.StartsWith(File + ": " + at + " must be a plain string ({env:...} and {file:...} are substituted by opencode)", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("baseURL")]
    [InlineData("apiKey")]
    [InlineData("headers")]
    [InlineData("npm")]
    public void A_connection_key_in_a_model_options_is_refused_before_its_values_are_read(string key)
    {
        string text = Provider("x", "{\"models\":{\"m\":{\"options\":{\"ok\":\"{env:X}\",\"" + key + "\":\"v\"}}}}");

        LaunchException ex = Assert.Throws<LaunchException>(() => ProviderPins.Check(JsonNode.Parse(text)!["provider"], File));

        Assert.StartsWith(File + ": provider.x.models.m.options." + key + " is not allowed in a model's options", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_password_variables_are_never_a_provider_key()
    {
        Assert.All(Opencode2Runtime.PasswordVariables.Concat(UnitText.PasswordVariables), name =>
        {
            Assert.Null(ProviderPins.ApiKeyName("{env:" + name + "}", "x"));
            _ = Assert.Throws<LaunchException>(() => CheckText(Provider("x", "{\"options\":{\"apiKey\":\"{env:" + name + "}\"}}")));
        });
    }

    // ---- through the home's check ----

    [Fact]
    public async Task A_provider_block_in_the_home_config_passes_the_v3_checkAsync()
    {
        V2Home home = await _rig.InstalledAsync();
        await System.IO.File.WriteAllTextAsync(_rig.ConfigFile, Provider("zai-coding-plan", "{\"options\":{\"apiKey\":\"{env:ZAI_CODING_PLAN_API_KEY}\"}}"), TestContext.Current.CancellationToken);

        PluginPins.Check(home, _rig.Entry());
    }

    [Theory]
    [InlineData("{\"update\":\"disable\",\"provider\":{\"x\":{},\"x\":{}}}")]
    [InlineData("{\"update\":\"disable\",\"provider\":{\"x\":{\"options\":{\"apiKey\":\"{env:X_API_KEY}\",\"apiKey\":\"{env:X_API_KEY}\"}}}}")]
    [InlineData("{\"update\":\"disable\",\"provider\":{\"x\":{\"options\":{\"headers\":{\"h\":\"a\",\"h\":\"{env:X_API_KEY}\"}}}}}")]
    public async Task A_duplicate_key_in_a_provider_block_is_refusedAsync(string text)
    {
        V2Home home = await _rig.InstalledAsync();
        await System.IO.File.WriteAllTextAsync(_rig.ConfigFile, text, TestContext.Current.CancellationToken);

        LaunchException ex = Assert.Throws<LaunchException>(() => PluginPins.Check(home, _rig.Entry()));

        Assert.Contains("duplicate key", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_escaped_placeholder_in_the_home_config_is_refusedAsync()
    {
        V2Home home = await _rig.InstalledAsync();
        await System.IO.File.WriteAllTextAsync(_rig.ConfigFile, Provider("x", "{\"options\":{\"headers\":{\"h\":\"\\u007benv:X_API_KEY}\"}}}"), TestContext.Current.CancellationToken);

        _ = Assert.Throws<LaunchException>(() => PluginPins.Check(home, _rig.Entry()));
    }

    // ---- the run client's environment ----

    [Fact]
    public async Task No_password_variable_of_the_launcher_reaches_the_run_clientAsync()
    {
        V2Home home = await _rig.InstalledAsync();
        Hashtable launcher = new()
        {
            ["OPENCODE_SERVER_PASSWORD"] = "secret",
            ["OPENCODE_PASSWORD"] = "secret",
            ["OPENCODE_CONFIG_CONTENT"] = "{}",
            ["ANTHROPIC_API_KEY"] = "k",
            ["HOME"] = "/home/me",
            ["PATH"] = "/usr/bin:/bin",
            ["LANG"] = "C.UTF-8",
        };

        Dictionary<string, string?> env = Opencode2Runtime.ClientEnvironment(home, launcher);

        Assert.All(Opencode2Runtime.PasswordVariables, p => Assert.True(!env.TryGetValue(p, out string? v) || v is null, p));
        Assert.Null(env["OPENCODE_CONFIG_CONTENT"]);
        Assert.Null(env["ANTHROPIC_API_KEY"]);
        Assert.Equal("/usr/bin:/bin", env["PATH"]);
        Assert.Equal("C.UTF-8", env["LANG"]);
        Assert.NotEqual("/home/me", env["HOME"], StringComparer.Ordinal);
        Assert.All(home.Environment(), e =>
        {
            (string name, string value) = e;
            Assert.Equal(value, env[name]);
        });
    }
}
