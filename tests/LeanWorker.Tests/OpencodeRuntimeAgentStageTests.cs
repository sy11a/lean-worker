using System.Runtime.Versioning;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The opencode 2 server reads the file-form agent from <c>&lt;v2 home&gt;/.config/opencode/agent/lean-worker.md</c>
/// (#484): <see cref="OpencodeRuntime.Prepare"/> stages it there with the run's <c>provider/model</c> in the home the
/// launch verified (<see cref="RunSpec.StageV2Home"/>; runtime.json is not read again), stages nothing without one, and
/// a failure to stage in a carried home is a refusal. The v2 home and every variable are the test's own.
/// </summary>
[Collection("launcher-process-state")]
[UnsupportedOSPlatform("windows")]
public sealed class OpencodeRuntimeAgentStageTests : IDisposable
{
    private readonly Opencode2Rig _rig = new();

    public void Dispose()
    {
        foreach (string dir in _cleanup.Where(d => Directory.Exists(d)))
        {
            Directory.Delete(dir, recursive: true);
        }

        _rig.Dispose();
    }

    private static RunSpec Spec(string runDir, V2Home? home, string provider = "anthropic", string model = "claude-haiku-4-5")
    {
        return new(
            RunDir: runDir, Provider: provider, Model: model,
            Effort: "medium", Variant: null, Tools: ["Read"], Allowed: [], Denied: [], Budget: 2m, WrapUp: false, PermissionMode: "acceptEdits",
            McpConfig: null, SystemFile: null, ReplaceSystemPrompt: false, Mode: "bare", CacheTtl: "5m",
            KeepClaudeMd: true, KeepMemory: true, KeepHooks: false, KeepUserEnv: false, ClaudeSettings: null,
            ProviderInfo: new Provider(provider, o: null))
        { StageV2Home = home };
    }

    private string AgentFile => Path.Combine(_rig.ConfigFolder, "agent", "lean-worker.md");

    private static void Discard(Prepared p) => Directory.Delete(p.ScratchDirectory!, recursive: true);

    private string RunDir()
    {
        string dir = Directory.CreateTempSubdirectory("lw-rundir").FullName;
        _cleanup.Add(dir);
        return dir;
    }

    private readonly List<string> _cleanup = [];

    [Fact]
    public async Task A_launch_stages_the_agent_file_in_the_carried_v2_home_with_the_runs_modelAsync()
    {
        V2Home home = await _rig.InstalledAsync();
        string seeded = await File.ReadAllTextAsync(AgentFile, TestContext.Current.CancellationToken);
        Assert.DoesNotContain("model:", seeded, StringComparison.Ordinal);
        using FakeOnPath path = new("opencode");

        Prepared p = new OpencodeRuntime().Prepare(Spec(RunDir(), home));
        try
        {
            string text = await File.ReadAllTextAsync(AgentFile, TestContext.Current.CancellationToken);
            Assert.Contains("\nmode: primary\n", text, StringComparison.Ordinal);
            Assert.Contains("\nmodel: anthropic/claude-haiku-4-5\n", text, StringComparison.Ordinal);
            Assert.Equal(V2HomeFiles.Mode600, File.GetUnixFileMode(AgentFile));
            Assert.Equal(["lean-worker.md"], Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(AgentFile)!).Select(f => Path.GetFileName(f)).ToArray(), StringComparer.Ordinal);
            string xdg = p.ScratchDirectory!;
            string scratchFile = Path.Combine(xdg, "opencode", "agent", "lean-worker.md");
            Assert.Equal(text, await File.ReadAllTextAsync(scratchFile, TestContext.Current.CancellationToken));
            Assert.False(Path.Exists(Path.Combine(xdg, "agent")));
        }
        finally
        {
            Discard(p);
        }
    }

    [Fact]
    public async Task With_no_carried_home_the_v2_home_stays_untouched_and_the_scratch_still_gets_the_fileAsync()
    {
        _ = await _rig.RunAsync();
        string agentDir = Path.GetDirectoryName(AgentFile)!;
        Directory.Delete(agentDir, recursive: true);
        using FakeOnPath path = new("opencode");

        Prepared p = new OpencodeRuntime().Prepare(Spec(RunDir(), home: null));
        try
        {
            Assert.False(Path.Exists(agentDir));
            Assert.True(File.Exists(Path.Combine(p.ScratchDirectory!, "opencode", "agent", "lean-worker.md")));
        }
        finally
        {
            Discard(p);
        }
    }

    [Fact]
    public async Task The_next_launch_restages_the_file_with_its_own_modelAsync()
    {
        V2Home home = await _rig.InstalledAsync();
        using FakeOnPath path = new("opencode");

        Prepared first = new OpencodeRuntime().Prepare(Spec(RunDir(), home));
        Prepared second = new OpencodeRuntime().Prepare(Spec(RunDir(), home, "anthropic", "claude-sonnet-4-5"));
        try
        {
            string text = await File.ReadAllTextAsync(AgentFile, TestContext.Current.CancellationToken);
            Assert.Contains("\nmodel: anthropic/claude-sonnet-4-5\n", text, StringComparison.Ordinal);
            Assert.DoesNotContain("claude-haiku-4-5", text, StringComparison.Ordinal);
        }
        finally
        {
            Discard(first);
            Discard(second);
        }
    }

    [Fact]
    public void A_carried_home_with_no_config_folder_is_refused_not_skipped()
    {
        _ = Directory.CreateDirectory(_rig.Home);
        V2Home home = V2Home.Create(_rig.Home, _rig.V1Folders);
        using FakeOnPath path = new("opencode");

        LaunchException ex = Assert.Throws<LaunchException>(() => new OpencodeRuntime().Prepare(Spec(RunDir(), home)));

        Assert.Contains("has no config folder, so the agent file cannot be staged", ex.Message, StringComparison.Ordinal);
        Assert.False(Path.Exists(Path.Combine(_rig.Home, ".config")));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("broken")]
    public async Task The_carried_home_is_staged_whatever_runtime_json_says_nowAsync(string state)
    {
        V2Home home = await _rig.InstalledAsync();
        using FakeOnPath path = new("opencode");
        string runtimeJson = Path.Combine(_rig.ConfigDirectory, RuntimeConfig.FileName);
        if (state is "broken")
        {
            await File.WriteAllTextAsync(runtimeJson, "{ not json", TestContext.Current.CancellationToken);
        }
        else
        {
            File.Delete(runtimeJson);
        }

        using EnvScope scope = new((ConfigDir.OverrideVariable, _rig.ConfigDirectory));

        Prepared p = new OpencodeRuntime().Prepare(Spec(RunDir(), home));
        try
        {
            Assert.Contains("\nmodel: anthropic/claude-haiku-4-5\n", await File.ReadAllTextAsync(AgentFile, TestContext.Current.CancellationToken), StringComparison.Ordinal);
        }
        finally
        {
            Discard(p);
        }
    }

    [Fact]
    public async Task A_staging_failure_in_the_carried_home_is_a_refusal_even_when_runtime_json_does_not_loadAsync()
    {
        V2Home home = await _rig.InstalledAsync();
        await File.WriteAllTextAsync(Path.Combine(_rig.ConfigDirectory, RuntimeConfig.FileName), "{ not json", TestContext.Current.CancellationToken);
        string victim = Directory.CreateDirectory(Path.Combine(_rig.Base, "victim")).FullName;
        Directory.Delete(Path.GetDirectoryName(AgentFile)!, recursive: true);
        _ = Directory.CreateSymbolicLink(Path.GetDirectoryName(AgentFile)!, victim);
        using FakeOnPath path = new("opencode");
        using EnvScope scope = new((ConfigDir.OverrideVariable, _rig.ConfigDirectory));

        _ = Assert.Throws<LaunchException>(() => new OpencodeRuntime().Prepare(Spec(RunDir(), home)));

        Assert.Empty(Directory.EnumerateFileSystemEntries(victim));
    }

    [Fact]
    public async Task A_link_named_agent_in_the_v2_home_is_not_written_through_and_the_launch_is_refusedAsync()
    {
        V2Home home = await _rig.InstalledAsync();
        string victim = Directory.CreateDirectory(Path.Combine(_rig.Base, "victim")).FullName;
        Directory.Delete(Path.GetDirectoryName(AgentFile)!, recursive: true);
        _ = Directory.CreateSymbolicLink(Path.GetDirectoryName(AgentFile)!, victim);
        using FakeOnPath path = new("opencode");

        _ = Assert.Throws<LaunchException>(() => new OpencodeRuntime().Prepare(Spec(RunDir(), home)));

        Assert.Empty(Directory.EnumerateFileSystemEntries(victim));
    }

    [Theory]
    [InlineData("anthropic", "claude\nmode: subagent")]
    [InlineData("anthropic", "x\n---\nevil")]
    [InlineData("anth ropic", "claude")]
    [InlineData("anthropic", "a---b")]
    [InlineData("anthropic", "a$b")]
    public async Task A_model_outside_the_line_charset_is_refused_and_nothing_is_writtenAsync(string provider, string model)
    {
        V2Home home = await _rig.InstalledAsync();
        string before = await File.ReadAllTextAsync(AgentFile, TestContext.Current.CancellationToken);
        using FakeOnPath path = new("opencode");

        _ = Assert.Throws<LaunchException>(() => new OpencodeRuntime().Prepare(Spec(RunDir(), home, provider, model)));

        Assert.Equal(before, await File.ReadAllTextAsync(AgentFile, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void The_one_agent_text_serves_the_install_the_launch_and_the_scratch()
    {
        string text = V2AgentFile.Text("zai", "glm-4.6");

        Assert.Contains("\nmodel: zai/glm-4.6\n", text, StringComparison.Ordinal);
        Assert.Contains("model: openai/qwen:7b", V2AgentFile.Text("openai", "qwen:7b"), StringComparison.Ordinal);
        Assert.DoesNotContain("model:", V2AgentFile.Text(provider: null, model: null), StringComparison.Ordinal);
    }
}
