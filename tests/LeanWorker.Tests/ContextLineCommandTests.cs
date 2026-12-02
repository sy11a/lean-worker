using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The "context-line" subcommand: plain and --json output, an invalid file exiting 2, an unknown option.
/// </summary>
public sealed class ContextLineCommandTests : IDisposable
{
    private readonly ContextLineFiles _files = new();

    public void Dispose() => _files.Dispose();

    private (int Code, string Out, string Err) Run(params string[] args)
    {
        using StringWriter stdout = new();
        using StringWriter stderr = new();
        int code = Commands.ContextLineCommand(args, stdout, stderr, _files.Config, _files.Shipped);
        return (code, stdout.ToString(), stderr.ToString());
    }

    // The Func<ConfigDir> overload is private, so it is reached by reflection.
    private static (int Code, string Out, string Err) RunWith(Func<ConfigDir> configDir, string shipped, params string[] args)
    {
        using StringWriter stdout = new();
        using StringWriter stderr = new();
        System.Reflection.MethodInfo method = typeof(Commands).GetMethod(
            "ContextLineCommand",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static,
            [typeof(string[]), typeof(TextWriter), typeof(TextWriter), typeof(Func<ConfigDir>), typeof(string)])!;
        int code = (int)method.Invoke(null, [args, stdout, stderr, configDir, shipped])!;
        return (code, stdout.ToString(), stderr.ToString());
    }

    [Fact]
    public void Json_reports_a_config_dir_that_cannot_be_resolved_as_an_error_and_exits_2()
    {
        (int code, string output, string err) = RunWith(() => throw new LaunchException("LEAN_WORKER_CONFIG_DIR must be plain"), _files.Shipped, "--json");

        Assert.Equal(2, code);
        Assert.Equal(string.Empty, err);
        JsonNode? node = JsonNode.Parse(output);
        Assert.Contains("LEAN_WORKER_CONFIG_DIR", node!["error"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public void Plain_reports_a_config_dir_that_cannot_be_resolved_on_stderr_and_exits_2()
    {
        (int code, string output, string err) = RunWith(() => throw new LaunchException("LEAN_WORKER_CONFIG_DIR must be plain"), _files.Shipped);

        Assert.Equal(2, code);
        Assert.Equal(string.Empty, output);
        Assert.Contains("LEAN_WORKER_CONFIG_DIR", err, StringComparison.Ordinal);
    }

    private ContextLineCommandTests WithModels()
    {
        _ = _files.WriteShipped(/*lang=json,strict*/ """{"schema":1,"default":0.40,"models":{"acme/m":{"line":0.30,"window":200000}}}""");
        _ = _files.WriteUser(/*lang=json,strict*/ """{"schema":1,"models":{"acme/m":{"line":0.35},"acme/n":{"line":0.45,"reason":"long","signedBy":"operator","date":"2026-11-01"}}}""");
        return this;
    }

    [Fact]
    public void Plain_output_lists_the_files_the_default_and_the_models_and_exits_0()
    {
        (int code, string output, string err) = WithModels().Run();

        Assert.Equal(0, code);
        Assert.Equal(string.Empty, err);
        string[] lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Contains($"shipped: {Path.GetFullPath(_files.Shipped)}", lines, StringComparer.Ordinal);
        Assert.Contains($"user:    {Path.GetFullPath(_files.UserFile)}", lines, StringComparer.Ordinal);
        Assert.Contains("default line: 0.40 (default (shipped))", lines, StringComparer.Ordinal);
        Assert.Contains("models:", lines, StringComparer.Ordinal);
        Assert.Contains(lines, l => l.Contains("acme/m", StringComparison.Ordinal) && l.Contains("line 0.35 (user)", StringComparison.Ordinal)
            && l.Contains("window 200,000 tokens (shipped)", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.Contains("acme/n", StringComparison.Ordinal) && l.Contains("signed by operator on 2026-11-01: long", StringComparison.Ordinal));
    }

    [Fact]
    public void Plain_output_with_no_user_file_and_no_models_says_so()
    {
        (int code, string output, _) = Run();

        Assert.Equal(0, code);
        Assert.Contains("(none)", output, StringComparison.Ordinal);
        Assert.Contains("models: none", output, StringComparison.Ordinal);
    }

    [Fact]
    public void Plain_output_with_model_adds_its_resolution()
    {
        (int code, string output, _) = WithModels().Run("--model", "acme/m");

        Assert.Equal(0, code);
        Assert.Contains("acme/m: line 0.35 (user), window 200,000 tokens (shipped)", output, StringComparison.Ordinal);
    }

    [Fact]
    public void Plain_output_with_an_unlisted_model_names_the_default_and_no_window()
    {
        (_, string output, _) = Run("--model", "acme/zzz");

        Assert.Contains("acme/zzz: line 0.40 (default (shipped)), window none", output, StringComparison.Ordinal);
    }

    [Fact]
    public void Json_without_model_has_schema_default_and_models_but_no_resolved()
    {
        (int code, string output, string err) = WithModels().Run("--json");

        Assert.Equal(0, code);
        Assert.Equal(string.Empty, err);
        JsonObject doc = JsonNode.Parse(output)!.AsObject();
        Assert.False(doc.ContainsKey("resolved"));
        Assert.Equal(1, (int)doc["schema"]!);
        Assert.Equal(0.40, (double)doc["default"]!);
        JsonObject models = doc["models"]!.AsObject();
        Assert.Equal(["acme/m", "acme/n"], models.Select(kv => kv.Key), StringComparer.Ordinal);
        Assert.Equal(0.35, (double)models["acme/m"]!["line"]!);
        Assert.Equal(200000, (long)models["acme/m"]!["window"]!);
        Assert.Equal("operator", (string)models["acme/n"]!["signedBy"]!);
        Assert.Equal("long", (string)models["acme/n"]!["reason"]!);
    }

    [Fact]
    public void Json_with_model_adds_resolved_with_sources()
    {
        (int code, string output, _) = WithModels().Run("--json", "--model", "acme/m");

        Assert.Equal(0, code);
        JsonObject resolved = JsonNode.Parse(output)!["resolved"]!.AsObject();
        Assert.Equal("acme/m", (string)resolved["model"]!);
        Assert.Equal(0.35, (double)resolved["line"]!);
        Assert.Equal(200000, (long)resolved["window"]!);
        Assert.Equal("user", (string)resolved["source"]!["line"]!);
        Assert.Equal("shipped", (string)resolved["source"]!["window"]!);
    }

    [Fact]
    public void Json_with_an_unlisted_model_has_a_null_window_and_null_window_source()
    {
        (_, string output, _) = Run("--model", "acme/zzz", "--json");

        JsonObject resolved = JsonNode.Parse(output)!["resolved"]!.AsObject();
        Assert.Equal(0.40, (double)resolved["line"]!);
        Assert.Null(resolved["window"]);
        Assert.Equal("default (shipped)", (string)resolved["source"]!["line"]!);
        Assert.Null(resolved["source"]!["window"]);
    }

    [Fact]
    public void An_invalid_user_file_exits_2_with_the_message_on_stderr_without_json()
    {
        _ = _files.WriteUser(/*lang=json,strict*/ """{"schema":2}""");

        (int code, string output, string err) = Run();

        Assert.Equal(2, code);
        Assert.Equal(string.Empty, output);
        Assert.Contains("context-line.json invalid", err, StringComparison.Ordinal);
        Assert.Contains(_files.UserFile, err, StringComparison.Ordinal);
        Assert.Contains("schema must be the number 1", err, StringComparison.Ordinal);
    }

    [Fact]
    public void An_invalid_user_file_exits_2_with_an_error_object_on_stdout_under_json()
    {
        _ = _files.WriteUser(/*lang=json,strict*/ """{"schema":1,"models":{"a/b":{"line":0.45}}}""");

        (int code, string output, string err) = Run("--json", "--model", "a/b");

        Assert.Equal(2, code);
        Assert.Equal(string.Empty, err);
        JsonObject doc = JsonNode.Parse(output)!.AsObject();
        Assert.Equal(["error"], doc.Select(kv => kv.Key), StringComparer.Ordinal);
        string message = (string)doc["error"]!;
        Assert.Contains(_files.UserFile, message, StringComparison.Ordinal);
        Assert.Contains("needs a non-empty \"reason\"", message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_missing_shipped_file_exits_2()
    {
        File.Delete(_files.Shipped);

        (int code, string output, string err) = Run("--json");

        Assert.Equal(2, code);
        Assert.Equal(string.Empty, err);
        Assert.Contains("error", JsonNode.Parse(output)!.AsObject().Select(kv => kv.Key), StringComparer.Ordinal);
    }

    private static void NoRawControl(string text) =>
        Assert.DoesNotContain(text, c => c is not ('\n' or '\r') && ContextLine.Refused(c));

    [Fact]
    public void A_lone_surrogate_in_reason_under_json_prints_an_error_object_and_exits_2()
    {
        _ = _files.WriteUser(/*lang=json,strict*/ """{"schema":1,"models":{"a/b":{"line":0.3,"reason":"\ud800"}}}""");

        (int code, string output, string err) = Run("--json");

        Assert.Equal(2, code);
        Assert.Equal(string.Empty, err);
        JsonObject doc = JsonNode.Parse(output)!.AsObject();
        Assert.Equal(["error"], doc.Select(kv => kv.Key), StringComparer.Ordinal);
        Assert.Contains(_files.UserFile, (string)doc["error"]!, StringComparison.Ordinal);
    }

    [Fact]
    public void A_refused_character_in_the_file_gives_an_escaped_error_on_stderr()
    {
        _ = _files.WriteUser(/*lang=json,strict*/ """{"schema":1,"models":{"a/b":{"line":0.3,"reason":"x\u001b[31my"}}}""");

        (int code, string output, string err) = Run();

        Assert.Equal(2, code);
        Assert.Equal(string.Empty, output);
        Assert.Contains("\\u001B", err, StringComparison.Ordinal);
        NoRawControl(err);
    }

    [Fact]
    public void A_model_name_with_control_characters_is_escaped_in_plain_output()
    {
        (int code, string output, string err) = Run("--model", "a\u0007b" + (char)0x202E + "c\u0085");

        Assert.Equal(0, code);
        Assert.Contains("a\\u0007b\\u202Ec\\u0085", output, StringComparison.Ordinal);
        NoRawControl(output);
        NoRawControl(err);
    }

    [Fact]
    public void A_signed_line_just_above_040_prints_as_is()
    {
        _ = _files.WriteUser(/*lang=json,strict*/ """{"schema":1,"models":{"a/b":{"line":0.4000000001,"reason":"r","signedBy":"operator","date":"2026-11-01"}}}""");

        (int code, string output, _) = Run("--model", "a/b");

        Assert.Equal(0, code);
        Assert.Contains("line 0.4000000001 (user)", output, StringComparison.Ordinal);
        Assert.Contains("a/b: line 0.4000000001 (user)", output, StringComparison.Ordinal);
        NoRawControl(output);
    }

    [Fact]
    public void A_line_of_04_prints_as_040()
    {
        _ = _files.WriteUser(/*lang=json,strict*/ """{"schema":1,"models":{"a/b":{"line":0.4}}}""");

        (_, string output, _) = Run("--model", "a/b");

        Assert.Contains("a/b: line 0.40 (user)", output, StringComparison.Ordinal);
    }

    [Fact]
    public void A_user_file_that_is_a_directory_exits_2_naming_the_file()
    {
        _ = Directory.CreateDirectory(_files.UserFile);

        (int code, _, string err) = Run();

        Assert.Equal(2, code);
        Assert.Contains(_files.UserFile, err, StringComparison.Ordinal);
    }

    [Fact]
    public void An_unknown_option_is_a_launch_failure_which_the_program_reports_as_exit_2()
    {
        LaunchException ex = Assert.Throws<LaunchException>(() => Run("--bogus", "x"));

        Assert.Contains("unknown option '--bogus'", ex.Message, StringComparison.Ordinal);
    }

    // ---- P3-12: the reload plugin's call (lean-worker-reload runs `$LEAN_WORKER_BIN context-line --model <m> --json`)

    /// <summary>
    /// The argv the reload plugin passes after the launcher's path, the model in its third place.
    /// </summary>
    private static string[] PluginArgv(string model) => ["context-line", "--model", model, "--json"];

    [Fact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void The_reload_plugin_calls_the_command_with_exactly_this_argv()
    {
        string source = File.ReadAllText(Path.Combine(GuardRig.RepoRoot(), "skills", "lean-worker", "opencode2", "lean-worker-reload", "index.ts"));

        Assert.Contains("run(bin, [\"context-line\", \"--model\", model, \"--json\"], childEnv)", source, StringComparison.Ordinal);
        Assert.Equal(1, source.Split("\"context-line\"").Length - 1);
    }

    [Theory]
    [InlineData("acme/m", 0.35)]
    [InlineData("acme/n", 0.45)]
    [InlineData("acme/unlisted", 0.40)]
    public void The_plugins_argv_answers_exit_0_with_the_resolved_line_on_stdout(string model, double line)
    {
        string[] argv = PluginArgv(model);
        Assert.Equal("context-line", argv[0]);

        (int code, string output, string err) = WithModels().Run(argv[1..]);

        Assert.Equal(0, code);
        Assert.Equal(string.Empty, err);
        JsonObject resolved = JsonNode.Parse(output)!["resolved"]!.AsObject();
        Assert.Equal(model, (string)resolved["model"]!);
        Assert.Equal(line, (double)resolved["line"]!);
        Assert.True((double)resolved["line"]! is > 0 and <= 1);
    }

    [Fact]
    public void The_plugins_argv_on_an_invalid_user_file_answers_a_non_zero_exit_and_only_the_error_line()
    {
        _ = _files.WriteUser(/*lang=json,strict*/ """{"schema":1,"models":{"acme/m":{"line":0.45}}}""");

        (int code, string output, string err) = Run(PluginArgv("acme/m")[1..]);

        Assert.NotEqual(0, code);
        Assert.Equal(string.Empty, err);
        JsonObject doc = JsonNode.Parse(output)!.AsObject();
        Assert.Equal(["error"], doc.Select(kv => kv.Key), StringComparer.Ordinal);
        Assert.Contains("needs a non-empty \"reason\"", (string)doc["error"]!, StringComparison.Ordinal);
        _ = Assert.Single(output.TrimEnd('\n').Split('\n'));
    }

    [Fact]
    public void An_empty_model_is_a_launch_failure()
    {
        LaunchException ex = Assert.Throws<LaunchException>(() => Run("--model", string.Empty));

        Assert.Contains("--model needs a provider/model", ex.Message, StringComparison.Ordinal);
    }
}
