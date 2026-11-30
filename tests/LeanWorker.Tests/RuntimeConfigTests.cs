using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// runtime.json (spec 0.4, S2, section 13): a missing file is v1 with no server; strict JSON, schema 1, no unknown or
/// duplicate key; opencodeDefault v1 or v2; the server URL a loopback http URL with its port; <c>~</c> expanded only in
/// <c>home</c> and <c>passwordFile</c>; the defaults of the paths and the unit. Parsed from text with a fixed home and
/// environment (no process environment); the missing-file cases load from a temp config directory.
/// </summary>
public sealed class RuntimeConfigTests : IDisposable
{
    private const string Home = "/home/tester";
    private const string ConfigFile = "/cfg/runtime.json";
    private const string Url = "http://127.0.0.1:4296";

    private readonly TempDirs _dirs = new();

    public void Dispose() => _dirs.Dispose();

    private static RuntimeConfig Parse(string json, params (string Name, string Value)[] env)
    {
        Dictionary<string, string> vars = env.ToDictionary(e => e.Name, e => e.Value, StringComparer.Ordinal);
        return RuntimeConfig.Parse(json, ConfigFile, name => vars.GetValueOrDefault(name), Home);
    }

    private static LaunchException Refused(string json)
    {
        LaunchException ex = Assert.Throws<LaunchException>(() => Parse(json));
        Assert.IsNotType<LaunchRefusedException>(ex);
        Assert.StartsWith(ConfigFile, ex.Message, StringComparison.Ordinal);
        return ex;
    }

    /// <summary>
    /// A document whose opencode2 block is <paramref name="block"/> (the inside of the braces).
    /// </summary>
    private static string WithServer(string block) => "{\"schema\":1,\"opencode2\":{" + block + "}}";

    private static Opencode2Config Server(string block, params (string Name, string Value)[] env) => Parse(WithServer(block), env).Opencode2!;

    // ---- the file is missing ----

    [Fact]
    public void A_missing_file_is_v1_with_no_server()
    {
        ConfigDir dir = new(_dirs.Create("lw-rt"));

        RuntimeConfig config = RuntimeConfig.Load(dir, _ => null, Home);

        Assert.False(config.Present);
        Assert.Equal(RuntimeConfig.V1, config.OpencodeDefault);
        Assert.Null(config.Opencode2);
        Assert.Equal(dir.File(RuntimeConfig.FileName), config.File);
    }

    [Fact]
    public void A_missing_config_directory_is_v1_with_no_server()
    {
        ConfigDir dir = new(Path.Combine(_dirs.Create("lw-rt"), "absent"));

        RuntimeConfig config = RuntimeConfig.Load(dir, _ => null, Home);

        Assert.False(config.Present);
        Assert.Equal(RuntimeConfig.V1, config.OpencodeDefault);
        Assert.Null(config.Opencode2);
    }

    [Fact]
    public void A_file_on_disk_is_loaded_from_the_config_directory()
    {
        ConfigDir dir = new(_dirs.Create("lw-rt"));
        File.WriteAllText(dir.File(RuntimeConfig.FileName), "{\"schema\":1,\"opencodeDefault\":\"v2\",\"opencode2\":{\"url\":\"" + Url + "\"}}");

        RuntimeConfig config = RuntimeConfig.Load(dir, _ => null, Home);

        Assert.True(config.Present);
        Assert.Equal(RuntimeConfig.V2, config.OpencodeDefault);
        Assert.Equal(new Uri(Url), config.Opencode2!.Url);
    }

    [Fact]
    public void A_file_that_is_not_json_on_disk_is_refused_naming_the_file()
    {
        ConfigDir dir = new(_dirs.Create("lw-rt"));
        File.WriteAllText(dir.File(RuntimeConfig.FileName), "not json");

        LaunchException ex = Assert.Throws<LaunchException>(() => RuntimeConfig.Load(dir, _ => null, Home));

        Assert.Contains(dir.File(RuntimeConfig.FileName), ex.Message, StringComparison.Ordinal);
    }

    // ---- schema, unknown and duplicate keys ----

    [Fact]
    public void The_minimal_file_is_v1_with_no_server()
    {
        RuntimeConfig config = Parse("{\"schema\":1}");

        Assert.True(config.Present);
        Assert.Equal(RuntimeConfig.V1, config.OpencodeDefault);
        Assert.Null(config.Opencode2);
    }

    [Theory]
    [InlineData("{\"schema\":2}")]
    [InlineData("{\"schema\":\"1\"}")]
    [InlineData("{\"schema\":1.5}")]
    public void A_schema_other_than_1_is_refused(string json) =>
        Assert.Contains("schema must be the number 1", Refused(json).Message, StringComparison.Ordinal);

    [Fact]
    public void A_missing_schema_is_refused() =>
        Assert.Contains("schema is required and must be 1", Refused("{\"opencodeDefault\":\"v1\"}").Message, StringComparison.Ordinal);

    [Fact]
    public void An_unknown_top_level_key_is_refused() =>
        Assert.Contains("unknown key \"port\" at top level", Refused("{\"schema\":1,\"port\":4296}").Message, StringComparison.Ordinal);

    [Fact]
    public void An_unknown_key_in_opencode2_is_refused() =>
        Assert.Contains("unknown key \"password\" at opencode2", Refused(WithServer("\"url\":\"" + Url + "\",\"password\":\"x\"")).Message, StringComparison.Ordinal);

    [Theory]
    [InlineData("{\"schema\":1,\"opencodeDefault\":\"v1\",\"opencodeDefault\":\"v2\"}", "opencodeDefault")]
    [InlineData("{\"schema\":1,\"opencode2\":{\"url\":\"http://127.0.0.1:4296\",\"url\":\"http://127.0.0.1:4297\"}}", "url")]
    public void A_duplicate_key_at_any_depth_is_refused(string json, string key) =>
        Assert.Contains($"duplicate key \"{key}\"", Refused(json).Message, StringComparison.Ordinal);

    [Theory]
    [InlineData("[1]")]
    [InlineData("{\"schema\":1,}")]
    [InlineData("")]
    public void A_document_that_is_not_a_json_object_is_refused(string json) => _ = Refused(json);

    [Fact]
    public void An_opencode2_that_is_not_an_object_is_refused() =>
        Assert.Contains("opencode2 must be an object", Refused("{\"schema\":1,\"opencode2\":\"" + Url + "\"}").Message, StringComparison.Ordinal);

    // ---- opencodeDefault ----

    [Theory]
    [InlineData("v1")]
    [InlineData("v2")]
    public void OpencodeDefault_v1_and_v2_are_taken(string value) =>
        Assert.Equal(value, Parse("{\"schema\":1,\"opencodeDefault\":\"" + value + "\"}").OpencodeDefault);

    [Theory]
    [InlineData("\"v3\"")]
    [InlineData("\"V2\"")]
    [InlineData("\"2\"")]
    [InlineData("\" v2\"")]
    public void Another_opencodeDefault_is_refused(string value) =>
        Assert.Contains("opencodeDefault must be \"v1\" or \"v2\"", Refused("{\"schema\":1,\"opencodeDefault\":" + value + "}").Message, StringComparison.Ordinal);

    [Theory]
    [InlineData("2")]
    [InlineData("null")]
    [InlineData("\"\"")]
    public void An_opencodeDefault_that_is_not_a_non_empty_string_is_refused(string value) =>
        Assert.Contains("opencodeDefault must", Refused("{\"schema\":1,\"opencodeDefault\":" + value + "}").Message, StringComparison.Ordinal);

    [Fact]
    public void OpencodeDefault_v2_without_a_server_block_has_no_server()
    {
        RuntimeConfig config = Parse("{\"schema\":1,\"opencodeDefault\":\"v2\"}");

        Assert.Equal(RuntimeConfig.V2, config.OpencodeDefault);
        Assert.Null(config.Opencode2);
    }

    // ---- the server URL ----

    [Theory]
    [InlineData("http://127.0.0.1:4296", 4296)]
    [InlineData("http://127.0.0.1:4296/", 4296)]
    [InlineData("http://127.0.0.2:5000", 5000)]
    [InlineData("http://127.255.255.254:1", 1)]
    [InlineData("http://[::1]:4296", 4296)]
    [InlineData("http://127.0.0.1:49373", 49373)]
    [InlineData("http://127.0.0.1:49375", 49375)]
    public void A_loopback_http_url_with_its_port_is_taken(string address, int port)
    {
        Opencode2Config server = Server("\"url\":\"" + address + "\"");

        Assert.Equal(Uri.UriSchemeHttp, server.Url.Scheme);
        Assert.Equal(port, server.Url.Port);
    }

    [Theory]
    [InlineData("https://127.0.0.1:4296", "the scheme must be http")]
    [InlineData("ftp://127.0.0.1:4296", "the scheme must be http")]
    [InlineData("127.0.0.1:4296", "the scheme must be http")]
    [InlineData("/api", "the scheme must be http")]
    [InlineData("http://localhost:4296", "the host must be a loopback IP address")]
    [InlineData("http://example.com:4296", "the host must be a loopback IP address")]
    [InlineData("http://10.0.0.1:4296", "the host must be a loopback IP address")]
    [InlineData("http://192.168.1.2:4296", "the host must be a loopback IP address")]
    [InlineData("http://0.0.0.0:4296", "the host must be a loopback IP address")]
    [InlineData("http://[::]:4296", "the host must be a loopback IP address")]
    [InlineData("http://[::2]:4296", "the host must be a loopback IP address")]
    [InlineData("http://127.0.0.1", "it must name its port, and not 80")]
    [InlineData("http://127.0.0.1:80", "it must name its port, and not 80")]
    [InlineData("http://127.0.0.1:49374", "49374 is the machine's managed opencode service")]
    [InlineData("http://user@127.0.0.1:4296", "no user, path, query or fragment")]
    [InlineData("http://user:pw@127.0.0.1:4296", "no user, path, query or fragment")]
    [InlineData("http://127.0.0.1:4296/api", "no user, path, query or fragment")]
    [InlineData("http://127.0.0.1:4296/api/info", "no user, path, query or fragment")]
    [InlineData("http://127.0.0.1:4296/?x=1", "no user, path, query or fragment")]
    [InlineData("http://127.0.0.1:4296/#top", "no user, path, query or fragment")]
    public void A_url_that_is_not_a_plain_loopback_http_url_with_its_port_is_refused(string address, string why)
    {
        LaunchException ex = Refused(WithServer("\"url\":\"" + address + "\""));

        Assert.Contains("opencode2.url must be a loopback http URL", ex.Message, StringComparison.Ordinal);
        Assert.Contains(why, ex.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// Review m5: the port is 1 to 65535; 0 and anything above 65535 are refused, and the reason names the range.
    /// </summary>
    [Theory]
    [InlineData("http://127.0.0.1:0")]
    [InlineData("http://[::1]:0")]
    [InlineData("http://127.0.0.1:65536")]
    [InlineData("http://127.0.0.1:99999")]
    public void A_port_outside_1_to_65535_is_refused_with_the_range(string address)
    {
        LaunchException ex = Refused(WithServer("\"url\":\"" + address + "\""));

        Assert.Contains("opencode2.url must be a loopback http URL like http://127.0.0.1:4296, got \"" + address + "\"", ex.Message, StringComparison.Ordinal);
        Assert.True(ex.Message.Contains("(the port must be 1 to 65535, and not 0)", StringComparison.Ordinal), "the reason does not name the range: " + ex.Message);
    }

    [Theory]
    [InlineData("http://127.0.0.1:1", 1)]
    [InlineData("http://127.0.0.1:65535", 65535)]
    public void The_ports_1_and_65535_are_taken(string address, int port) =>
        Assert.Equal(port, Server("\"url\":\"" + address + "\"").Url.Port);

    [Fact]
    public void A_server_block_without_a_url_is_refused_and_no_port_is_guessed() =>
        Assert.Contains("opencode2.url is required", Refused(WithServer("\"home\":\"/srv/v2\"")).Message, StringComparison.Ordinal);

    [Theory]
    [InlineData("4296")]
    [InlineData("null")]
    [InlineData("\"\"")]
    public void A_url_that_is_not_a_non_empty_string_is_refused(string value) =>
        Assert.Contains("opencode2.url must", Refused(WithServer("\"url\":" + value)).Message, StringComparison.Ordinal);

    // ---- ~ expansion ----

    [Theory]
    [InlineData("~", Home)]
    [InlineData("~/", Home + "/")]
    [InlineData("~/v2", Home + "/v2")]
    [InlineData("~/.local/share/lean-worker/opencode2", Home + "/.local/share/lean-worker/opencode2")]
    [InlineData("/srv/v2", "/srv/v2")]
    public void Home_expands_a_leading_tilde_to_the_home(string value, string expected) =>
        Assert.Equal(expected, Server("\"url\":\"" + Url + "\",\"home\":\"" + value + "\"").Home);

    [Theory]
    [InlineData("~/pw", Home + "/pw")]
    [InlineData("~/.local/state/lean-worker/opencode2/server.password", Home + "/.local/state/lean-worker/opencode2/server.password")]
    [InlineData("/etc/oc2/server.password", "/etc/oc2/server.password")]
    public void PasswordFile_expands_a_leading_tilde_to_the_home(string value, string expected) =>
        Assert.Equal(expected, Server("\"url\":\"" + Url + "\",\"passwordFile\":\"" + value + "\"").PasswordFile);

    [Theory]
    [InlineData("home", "~bob")]
    [InlineData("home", "~bob/v2")]
    [InlineData("passwordFile", "~root/pw")]
    public void A_tilde_user_is_refused(string key, string value) =>
        Assert.Contains("no ~user", Refused(WithServer("\"url\":\"" + Url + "\",\"" + key + "\":\"" + value + "\"")).Message, StringComparison.Ordinal);

    [Theory]
    [InlineData("home", "v2")]
    [InlineData("home", "./v2")]
    [InlineData("passwordFile", "pw")]
    [InlineData("passwordFile", "$HOME/pw")]
    public void A_relative_path_is_refused(string key, string value) =>
        Assert.Contains($"opencode2.{key} must be an absolute path", Refused(WithServer("\"url\":\"" + Url + "\",\"" + key + "\":\"" + value + "\"")).Message, StringComparison.Ordinal);

    [Theory]
    [InlineData("home", "/srv/../v2")]
    [InlineData("home", "~/a/../b")]
    [InlineData("passwordFile", "/srv//pw")]
    [InlineData("passwordFile", "/srv/./pw")]
    public void A_path_with_a_dot_part_or_a_doubled_separator_is_refused(string key, string value) =>
        Assert.Contains("must be a plain absolute path", Refused(WithServer("\"url\":\"" + Url + "\",\"" + key + "\":\"" + value + "\"")).Message, StringComparison.Ordinal);

    [Fact]
    public void A_tilde_is_not_expanded_in_the_url()
    {
        LaunchException ex = Refused(WithServer("\"url\":\"~/x\""));

        Assert.Contains("opencode2.url must be a loopback http URL", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(Home, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_tilde_is_not_expanded_in_the_unit() =>
        Assert.Contains("opencode2.unit must be a systemd service name", Refused(WithServer("\"url\":\"" + Url + "\",\"unit\":\"~/x.service\"")).Message, StringComparison.Ordinal);

    [Fact]
    public void A_control_character_in_a_path_is_refused() =>
        Assert.Contains("is not allowed", Refused(WithServer("\"url\":\"" + Url + "\",\"home\":\"/srv/v2\\u0007\"")).Message, StringComparison.Ordinal);

    // ---- defaults ----

    [Fact]
    public void The_defaults_are_the_home_under_local_share_the_password_under_the_state_directory_and_the_unit()
    {
        Opencode2Config server = Server("\"url\":\"" + Url + "\"");

        Assert.Equal(Home + "/.local/share/lean-worker/opencode2", server.Home);
        Assert.Equal(Home + "/.local/state/lean-worker/opencode2/server.password", server.PasswordFile);
        Assert.Equal("lean-worker-opencode2.service", server.Unit);
        Assert.Equal(RuntimeConfig.DefaultUnit, server.Unit);
    }

    [Fact]
    public void The_default_password_file_follows_LEAN_WORKER_STATE_DIR() =>
        Assert.Equal("/state/opencode2/server.password", Server("\"url\":\"" + Url + "\"", (StatusIndex.StateDirVariable, "/state")).PasswordFile);

    [Fact]
    public void The_default_password_file_follows_XDG_STATE_HOME() =>
        Assert.Equal("/xdg/lean-worker/opencode2/server.password", Server("\"url\":\"" + Url + "\"", ("XDG_STATE_HOME", "/xdg")).PasswordFile);

    [Fact]
    public void LEAN_WORKER_STATE_DIR_wins_over_XDG_STATE_HOME_for_the_default_password_file() =>
        Assert.Equal("/state/opencode2/server.password", Server("\"url\":\"" + Url + "\"", ("XDG_STATE_HOME", "/xdg"), (StatusIndex.StateDirVariable, "/state")).PasswordFile);

    [Fact]
    public void The_default_password_file_is_outside_the_default_home()
    {
        Opencode2Config server = Server("\"url\":\"" + Url + "\"");

        Assert.False(server.PasswordFile.StartsWith(server.Home + "/", StringComparison.Ordinal), server.PasswordFile);
    }

    [Fact]
    public void A_default_home_needs_an_absolute_home_directory()
    {
        LaunchException ex = Assert.Throws<LaunchException>(() => RuntimeConfig.Parse(WithServer("\"url\":\"" + Url + "\""), ConfigFile, _ => null, "relative"));

        Assert.Contains("opencode2.home needs the home directory", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("my-oc2.service")]
    [InlineData("lean-worker-opencode2@4296.service")]
    [InlineData("a_b.c.service")]
    public void A_valid_unit_name_is_taken(string unit) =>
        Assert.Equal(unit, Server("\"url\":\"" + Url + "\",\"unit\":\"" + unit + "\"").Unit);

    [Theory]
    [InlineData("oc2")]
    [InlineData(".service")]
    [InlineData("oc2.timer")]
    [InlineData("a b.service")]
    [InlineData("a;rm.service")]
    [InlineData("a/b.service")]
    public void An_invalid_unit_name_is_refused(string unit) =>
        Assert.Contains("opencode2.unit must be a systemd service name", Refused(WithServer("\"url\":\"" + Url + "\",\"unit\":\"" + unit + "\"")).Message, StringComparison.Ordinal);
}
