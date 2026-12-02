using System.Diagnostics;
using System.Runtime.Versioning;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// install.sh's runtime default (spec 0.4, section 13): <c>runtime.json</c> =
/// <c>{"schema": 1, "opencodeDefault": "v1"}</c>, written with noclobber (<c>set -C</c>) and only when nothing (a symlink included) is at the path; a
/// relative <c>XDG_CONFIG_HOME</c> counts as unset. The block is cut out of install.sh by its comment markers and run
/// with <c>sh</c> in a temp HOME (stub <c>step</c>/<c>ok</c>/<c>die</c>), so nothing else of the script runs.
/// </summary>
[UnsupportedOSPlatform("windows")]
public sealed class InstallScriptRuntimeTests : IDisposable
{
    private const string Start = "# The runtime default";
    private const string End = "# Appends the delegation rule";
    private const string Written = "{\"schema\": 1, \"opencodeDefault\": \"v1\"}\n";

    // Every command of section 6 that writes under ~/.claude: the folder, the new {}, the backup and the jq result.
    private static readonly string[] _settingsWrites =
        ["cp \"$user_settings\" \"$backup\"", "echo '{}' > \"$user_settings\"", "mv \"$tmp\" \"$user_settings\"", "mkdir -p \"$HOME/.claude\""];

    private readonly TempDirs _dirs = new();
    private readonly string _base;
    private readonly string _home;

    public InstallScriptRuntimeTests()
    {
        _base = ResolvedPath.Of(_dirs.Create("lw-install-sh"));
        _home = Directory.CreateDirectory(Path.Combine(_base, "home")).FullName;
    }

    public void Dispose() => _dirs.Dispose();

    private static string Script()
    {
        DirectoryInfo? d = new(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "install.sh")))
        {
            d = d.Parent;
        }

        Assert.NotNull(d);
        return File.ReadAllText(Path.Combine(d.FullName, "install.sh"));
    }

    private static string Block()
    {
        string script = Script();
        int start = script.IndexOf(Start, StringComparison.Ordinal);
        int end = script.IndexOf(End, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start, "install.sh has no runtime default block between its markers");
        return script[start..end];
    }

    private string DefaultFile => Path.Combine(_home, ".config", "lean-worker", "runtime.json");

    /// <summary>
    /// Runs the block with <c>sh</c> in <c>_base/cwd</c>, HOME the temp home and XDG_CONFIG_HOME
    /// <paramref name="xdg"/> (unset when null); returns the exit code and the output.
    /// </summary>
    private async Task<(int Code, string Output)> RunAsync(string? xdg)
    {
        string scriptFile = Path.Combine(_base, "block.sh");
        await File.WriteAllTextAsync(scriptFile, "step() { :; }\nok() { printf 'ok: %s\\n' \"$*\"; }\ndie() { printf 'die: %s\\n' \"$*\"; exit 1; }\n" + Block(), TestContext.Current.CancellationToken);
        string cwd = Directory.CreateDirectory(Path.Combine(_base, "cwd")).FullName;
        ProcessStartInfo psi = new("sh") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = cwd };
        psi.ArgumentList.Add(scriptFile);
        psi.Environment["HOME"] = _home;
        _ = psi.Environment.Remove("XDG_CONFIG_HOME");
        if (xdg is not null)
        {
            psi.Environment["XDG_CONFIG_HOME"] = xdg;
        }

        using Process process = Process.Start(psi)!;
        Task<string> stdout = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        Task<string> stderr = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);
        return (process.ExitCode, await stdout + await stderr);
    }

    // ---- the text ----

    [Fact]
    public void The_block_writes_with_noclobber_only_when_absent()
    {
        string block = Block();

        Assert.Contains("( set -C; printf '{\"schema\": 1, \"opencodeDefault\": \"v1\"}\\n' > \"$runtime_json\" )", block, StringComparison.Ordinal);
        Assert.Contains("if [ -e \"$runtime_json\" ] || [ -L \"$runtime_json\" ]; then ok", block, StringComparison.Ordinal);
        Assert.Contains("case \"${XDG_CONFIG_HOME:-}\" in", block, StringComparison.Ordinal);
        Assert.Contains("/*) lw_config=\"$XDG_CONFIG_HOME/lean-worker\" ;;", block, StringComparison.Ordinal);
        Assert.Contains("*) lw_config=\"$HOME/.config/lean-worker\" ;;", block, StringComparison.Ordinal);
        // No v2 install and no unit: no command line of the block names opencode2 or systemctl.
        string[] commands = [.. block.Split('\n').Where(l => !l.TrimStart().StartsWith('#'))];
        Assert.DoesNotContain(commands, l => l.Contains("opencode2", StringComparison.Ordinal) || l.Contains("systemctl", StringComparison.Ordinal));
    }

    [Fact]
    public void The_help_range_is_the_whole_comment_header()
    {
        string[] lines = Script().Split('\n');

        Assert.Contains("sed -n '2,26p' \"$0\"", Script(), StringComparison.Ordinal);
        Assert.All(lines[1..26], l => Assert.StartsWith("#", l, StringComparison.Ordinal));
        Assert.False(lines[26].StartsWith('#'), lines[26]);
    }

    // ---- section 6: the Claude Code SessionStart hook (spec T5) ----

    private static string HookBlock()
    {
        string script = Script();
        int start = script.IndexOf("# ---------- 6. Claude Code SessionStart hook ----------", StringComparison.Ordinal);
        int end = script.IndexOf("# ---------- next steps ----------", StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start, "install.sh has no section 6 before its next steps");
        return script[start..end];
    }

    private static int At(string text, string part)
    {
        int at = text.IndexOf(part, StringComparison.Ordinal);
        Assert.True(at >= 0, "missing: " + part);
        Assert.Equal(-1, text.IndexOf(part, at + 1, StringComparison.Ordinal));
        return at;
    }

    [Fact]
    public void The_flag_is_parsed_and_shown_in_the_help()
    {
        string script = Script();

        Assert.Contains("add_session_hook=0", script, StringComparison.Ordinal);
        Assert.Contains("--add-session-hook) add_session_hook=1; shift ;;", script, StringComparison.Ordinal);
        string[] help = script.Split('\n')[1..26];
        Assert.Contains(help, l => l.Contains("[--add-session-hook]", StringComparison.Ordinal));
        Assert.Contains(help, l => l.Contains("--add-session-hook adds it to ~/.claude/settings.json", StringComparison.Ordinal));
    }

    [Fact]
    public void Section_6_prints_the_entry_always_and_writes_the_settings_only_with_the_flag()
    {
        string block = HookBlock();
        int print = At(block, "echo \"     $hook_entry\"");
        int flag = At(block, "\n    if [ \"$add_session_hook\" = 1 ]; then");
        int notAdded = At(block, "ok \"not added (re-run with --add-session-hook to add it)\"");

        Assert.Contains("hook_cmd=\"\\\"$launcher/bin/Release/net8.0/LeanWorker\\\" hook session-start\"", block, StringComparison.Ordinal);
        Assert.True(print < flag, "the entry is printed inside the flag's branch");
        // Every write to the settings file (the backup copy, the new {} and the jq result moved over it) is in the flag's branch.
        Assert.All(_settingsWrites, w => Assert.InRange(At(block, w), flag, notAdded));
        // Before the flag's branch nothing is written: only the two echo lines of the entry.
        Assert.DoesNotContain(">", block[..flag].Replace(">/dev/null", string.Empty, StringComparison.Ordinal), StringComparison.Ordinal);
    }

    [Fact]
    public void Section_6_backs_up_first_needs_jq_adds_once_and_leaves_a_symlink_alone()
    {
        string block = HookBlock();
        int jq = At(block, "if ! command -v jq >/dev/null; then warn");
        int link = At(block, "elif [ -L \"$user_settings\" ]; then warn \"$user_settings is a symlink: add the entry above to it yourself\"");
        int create = At(block, "mkdir -p \"$HOME/.claude\"");
        int present = At(block, "ok \"SessionStart hook already present\"");
        int backup = At(block, "backup=\"$user_settings.bak-$(date +%Y%m%d-%H%M%S)\"");
        int copy = At(block, "cp \"$user_settings\" \"$backup\"");
        int write = At(block, "mv \"$tmp\" \"$user_settings\"");

        // jq, then the symlink, are checked before anything is made or written; a symlink stops at its warning.
        Assert.True(jq < link && link < create, "jq and the symlink are not checked first");
        Assert.True(present < backup && backup < copy && copy < write, "the backup is not taken before the write, or not only when the hook is added");
        Assert.Contains("[.hooks.SessionStart[]?.hooks[]?.command] | index($c)", block, StringComparison.Ordinal);
        Assert.Contains("'.hooks.SessionStart = ((.hooks.SessionStart // []) + [{\"hooks\": [{\"type\": \"command\", \"command\": $c}]}])'", block, StringComparison.Ordinal);
        Assert.Contains("jq empty \"$user_settings\" 2>/dev/null || die", block, StringComparison.Ordinal);
        // A settings file made by this run ({}) needs no backup.
        Assert.Contains("[ -f \"$user_settings\" ] || { echo '{}' > \"$user_settings\"; hook_existed=0; }", block, StringComparison.Ordinal);
        Assert.Contains("if [ \"$hook_existed\" = 1 ]; then", block, StringComparison.Ordinal);
    }

    [Fact]
    public void Section_6_runs_only_for_a_claude_orchestrator_and_says_when_the_flag_is_skipped()
    {
        string block = HookBlock();

        Assert.True(At(block, "if uses claude; then") < At(block, "elif [ \"$add_session_hook\" = 1 ]; then warn \"--add-session-hook skipped: Claude Code does not orchestrate here (--orchestrator)\""));
    }

    [Fact]
    public void The_written_text_is_a_runtime_json_the_launcher_accepts()
    {
        RuntimeConfig config = RuntimeConfig.Parse(Written, "runtime.json", _ => null, _base);

        Assert.True(config.Present);
        Assert.Equal("v1", config.OpencodeDefault);
        Assert.Null(config.Opencode2);
    }

    // ---- the block run with sh ----

    [Fact]
    public async Task An_absent_runtime_json_is_writtenAsync()
    {
        (int code, string output) = await RunAsync(xdg: null);

        Assert.Equal(0, code);
        Assert.Contains("ok: runtime.json created", output, StringComparison.Ordinal);
        Assert.Equal(Written, await File.ReadAllTextAsync(DefaultFile, TestContext.Current.CancellationToken));
        Assert.Equal("v1", RuntimeConfig.Parse(await File.ReadAllTextAsync(DefaultFile, TestContext.Current.CancellationToken), DefaultFile, _ => null, _home).OpencodeDefault);
    }

    [Fact]
    public async Task An_existing_runtime_json_is_left_unchangedAsync()
    {
        _ = Directory.CreateDirectory(Path.GetDirectoryName(DefaultFile)!);
        const string Mine = "{\"schema\":1,\"opencodeDefault\":\"v2\",\"opencode2\":{\"url\":\"http://127.0.0.1:4296\"}}";
        await File.WriteAllTextAsync(DefaultFile, Mine, TestContext.Current.CancellationToken);

        (int code, string output) = await RunAsync(xdg: null);

        Assert.Equal(0, code);
        Assert.Contains("ok: runtime.json exists, left unchanged", output, StringComparison.Ordinal);
        Assert.Equal(Mine, await File.ReadAllTextAsync(DefaultFile, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_dangling_symlink_at_runtime_json_is_not_written_throughAsync()
    {
        _ = Directory.CreateDirectory(Path.GetDirectoryName(DefaultFile)!);
        string target = Path.Combine(_base, "elsewhere.json");
        _ = File.CreateSymbolicLink(DefaultFile, target);

        (int code, string output) = await RunAsync(xdg: null);

        Assert.Equal(0, code);
        Assert.Contains("left unchanged", output, StringComparison.Ordinal);
        Assert.False(File.Exists(target));
        Assert.Equal(EntryType.Symlink, PluginPins.Entry(DefaultFile)!.Value.Type);
    }

    [Fact]
    public async Task A_relative_xdg_config_home_counts_as_unsetAsync()
    {
        (int code, _) = await RunAsync(xdg: "relative/config");

        Assert.Equal(0, code);
        Assert.Equal(Written, await File.ReadAllTextAsync(DefaultFile, TestContext.Current.CancellationToken));
        Assert.False(Directory.Exists(Path.Combine(_base, "cwd", "relative")));
    }

    [Fact]
    public async Task An_absolute_xdg_config_home_is_usedAsync()
    {
        string xdg = Path.Combine(_base, "xdg");

        (int code, _) = await RunAsync(xdg);

        Assert.Equal(0, code);
        Assert.Equal(Written, await File.ReadAllTextAsync(Path.Combine(xdg, "lean-worker", "runtime.json"), TestContext.Current.CancellationToken));
        Assert.False(File.Exists(DefaultFile));
    }

    [Fact]
    public async Task An_empty_xdg_config_home_counts_as_unsetAsync()
    {
        (int code, _) = await RunAsync(xdg: string.Empty);

        Assert.Equal(0, code);
        Assert.True(File.Exists(DefaultFile));
    }
}
