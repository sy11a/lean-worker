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

        Assert.Contains("sed -n '2,24p' \"$0\"", Script(), StringComparison.Ordinal);
        Assert.All(lines[1..24], l => Assert.StartsWith("#", l, StringComparison.Ordinal));
        Assert.False(lines[24].StartsWith('#'), lines[24]);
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
