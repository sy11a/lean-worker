using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// Options.Parse over every text option and every flag: each sets its own field and nothing else fails.
/// </summary>
public class OptionsParseTests
{
    [Fact]
    public void Every_text_option_sets_its_field_from_the_next_argument()
    {
        Options o = Options.Parse([
            "--task", "task.md", "--continue-from", "run-dir", "--profile", "code", "--system", "notes.md",
            "--name", "n1", "--runtime", "opencode", "--model", "zai/glm-5.3", "--effort", "high",
            "--variant", "fast", "--mcp-config", "mcp.json", "--prices", "p.json", "--permission-mode", "dontAsk",
            "--runs-root", "rr", "--claude-settings", "s.json", "--mode", "bare", "--cache-ttl", "1h",
        ]);

        Assert.Equal("task.md", o.TaskFile);
        Assert.Equal("run-dir", o.ContinueFrom);
        Assert.Equal("code", o.Profile);
        Assert.Equal("notes.md", o.SystemFile);
        Assert.Equal("n1", o.Name);
        Assert.Equal("opencode", o.Runtime);
        Assert.Equal("zai/glm-5.3", o.Model);
        Assert.Equal("high", o.Effort);
        Assert.Equal("fast", o.Variant);
        Assert.Equal("mcp.json", o.McpConfig);
        Assert.Equal("p.json", o.PricesFile);
        Assert.Equal("dontAsk", o.PermissionMode);
        Assert.Equal("rr", o.RunsRoot);
        Assert.Equal("s.json", o.ClaudeSettings);
        Assert.Equal("bare", o.Mode);
        Assert.Equal("1h", o.CacheTtl);
    }

    [Fact]
    public void Text_options_are_unset_and_mode_is_auto_without_arguments()
    {
        Options o = Options.Parse([]);

        Assert.Null(o.TaskFile);
        Assert.Null(o.Model);
        Assert.Equal("auto", o.Mode);
        Assert.False(o.Help);
    }

    [Theory]
    [InlineData("--task")]
    [InlineData("--model")]
    [InlineData("--cache-ttl")]
    public void A_text_option_without_a_value_fails(string option)
    {
        LaunchException ex = Assert.Throws<LaunchException>(() => Options.Parse([option]));

        Assert.Equal($"{option} needs a value", ex.Message);
    }

    [Fact]
    public void Every_flag_sets_its_field()
    {
        Options o = Options.Parse([
            "--no-project-notes", "--replace-system-prompt", "--keep-claude-md", "--keep-memory", "--keep-hooks",
            "--no-user-env", "--no-hooks", "--no-gate", "--help",
        ]);

        Assert.True(o.NoProjectNotes);
        Assert.True(o.ReplaceSystemPrompt);
        Assert.True(o.KeepClaudeMd);
        Assert.True(o.KeepMemory);
        Assert.True(o.KeepHooks);
        Assert.True(o.NoUserEnv);
        Assert.True(o.NoGate);
        Assert.True(o.Help);
    }

    [Fact]
    public void Short_help_flag_sets_help() => Assert.True(Options.Parse(["-h"]).Help);

    [Fact]
    public void No_bare_is_an_alias_for_lean_mode() => Assert.Equal("lean", Options.Parse(["--no-bare"]).Mode);

    [Fact]
    public void Flags_and_text_options_mix_in_any_order()
    {
        Options o = Options.Parse(["--no-gate", "--task", "t.md", "--timeout-minutes", "5", "--keep-memory"]);

        Assert.True(o.NoGate);
        Assert.Equal("t.md", o.TaskFile);
        Assert.Equal(5, o.TimeoutMinutes);
        Assert.True(o.KeepMemory);
    }

    // ---- --opencode (spec 0.4) ----

    [Theory]
    [InlineData("v1")]
    [InlineData("v2")]
    public void Opencode_takes_v1_or_v2(string value) => Assert.Equal(value, Options.Parse(["--opencode", value]).Opencode);

    [Fact]
    public void Opencode_is_unset_without_the_flag()
    {
        Options o = Options.Parse(["--runtime", "opencode"]);

        Assert.Null(o.Opencode);
        Assert.Null(o.AcceptedVersions);
        Assert.Null(o.ServerHandler);
    }

    [Theory]
    [InlineData("v3")]
    [InlineData("V2")]
    [InlineData("2")]
    [InlineData("")]
    [InlineData("v2 ")]
    [InlineData("--runtime")]
    public void Another_opencode_value_is_a_usage_error(string value)
    {
        LaunchException ex = Assert.Throws<LaunchException>(() => Options.Parse(["--opencode", value]));

        Assert.Equal($"invalid --opencode '{value}' (v1 | v2)", ex.Message);
    }

    [Fact]
    public void An_opencode_value_with_a_control_character_is_escaped_in_the_usage_error() =>
        Assert.Equal("invalid --opencode 'v2\\u001B[0m' (v1 | v2)", Assert.Throws<LaunchException>(() => Options.Parse(["--opencode", "v2\u001b[0m"])).Message);

    [Fact]
    public void Opencode_without_a_value_fails() =>
        Assert.Equal("--opencode needs a value", Assert.Throws<LaunchException>(() => Options.Parse(["--opencode"])).Message);

    [Fact]
    public void Opencode_mixes_with_other_options()
    {
        Options o = Options.Parse(["--runtime", "opencode", "--opencode", "v2", "--task", "t.md"]);

        Assert.Equal("opencode", o.Runtime);
        Assert.Equal("v2", o.Opencode);
        Assert.Equal("t.md", o.TaskFile);
    }

    [Fact]
    public void The_usage_text_names_the_flag_and_exit_codes_8_and_9()
    {
        Assert.Contains("--opencode <v1|v2>", Options.Usage, StringComparison.Ordinal);
        Assert.Contains("8 = the opencode 2 server does not answer", Options.Usage, StringComparison.Ordinal);
        Assert.Contains("9 = the opencode 2 server's version is not accepted", Options.Usage, StringComparison.Ordinal);
    }

    // ---- --wrap-up-at (W1 removed it; G11: refused on v2, warned about elsewhere) ----

    [Theory]
    [InlineData("0")]
    [InlineData("0.3")]
    [InlineData("1")]
    public void Wrap_up_at_is_still_parsed_so_the_launch_can_refuse_or_warn_about_it(string value)
    {
        Options o = Options.Parse(["--wrap-up-at", value, "--task", "t.md"]);

        _ = Assert.NotNull(o.WrapUpAt);
        Assert.Equal("t.md", o.TaskFile);
    }

    [Fact]
    public void Wrap_up_at_is_unset_without_the_flag() => Assert.Null(Options.Parse(["--task", "t.md"]).WrapUpAt);

    [Fact]
    public void The_usage_text_says_wrap_up_at_is_removed_refused_on_v2_and_warned_about_elsewhere()
    {
        Assert.Contains("--wrap-up-at <share>       removed (W1): the run wraps up when its context fill reaches the model's line", Options.Usage, StringComparison.Ordinal);
        Assert.Contains("refused on an opencode v2 run (exit 2)", Options.Usage, StringComparison.Ordinal);
    }

    [Fact]
    public void The_G11_refusal_and_warning_texts_name_their_source_and_the_line_file()
    {
        Assert.Equal(
            "wrapUpAt is removed (W1), and --wrap-up-at names it: an opencode v2 run is refused with it. " +
            "Remove it; the run wraps up when its context fill reaches the model's line (context-line.json).",
            Options.WrapUpAtRefusal("--wrap-up-at"));
        Assert.Equal(
            "WARNING: wrapUpAt is removed (W1): the profile 'p' (key \"wrapUpAt\") is ignored; the run wraps up when its context fill reaches the model's line (context-line.json)",
            Options.WrapUpAtWarning("the profile 'p' (key \"wrapUpAt\")"));
        Assert.StartsWith(Options.WrapUpAtWarningStart, Options.WrapUpAtWarning("x"), StringComparison.Ordinal);
    }

    [Fact]
    public void An_unknown_option_fails_with_a_pointer_to_help()
    {
        LaunchException ex = Assert.Throws<LaunchException>(() => Options.Parse(["--bogus"]));

        Assert.Equal("unknown option '--bogus' (see --help)", ex.Message);
    }
}
