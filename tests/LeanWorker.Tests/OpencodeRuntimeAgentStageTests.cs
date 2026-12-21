using System.Runtime.Versioning;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The opencode 2 server resolves the file-form agent per project: <see cref="OpencodeRuntime.Prepare"/> stages
/// <c>&lt;workspace&gt;/.opencode/agent/lean-worker.md</c> with the run's <c>provider/model</c> at launch prep (a missing,
/// absent or unwritable root is a refusal; the file outlives the run), and still restages
/// <c>&lt;v2 home&gt;/.config/opencode/agent/lean-worker.md</c> in the home the launch verified
/// (<see cref="RunSpec.StageV2Home"/>; runtime.json is not read again) for home-scoped runs: nothing there without one,
/// and a failure to stage in a carried home is a refusal. The v2 home and every variable are the test's own.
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

    private RunSpec Spec(string runDir, V2Home? home, string provider = "anthropic", string model = "claude-haiku-4-5", string? workspace = null)
    {
        return new(
            RunDir: runDir, Provider: provider, Model: model,
            Effort: "medium", Variant: null, Tools: ["Read"], Allowed: [], Denied: [], Budget: 2m, WrapUp: false, PermissionMode: "acceptEdits",
            McpConfig: null, SystemFile: null, ReplaceSystemPrompt: false, Mode: "bare", CacheTtl: "5m",
            KeepClaudeMd: true, KeepMemory: true, KeepHooks: false, KeepUserEnv: false, ClaudeSettings: null,
            ProviderInfo: new Provider(provider, o: null), WorkspaceRoot: workspace ?? Workspace)
        { StageV2Home = home };
    }

    private string? _workspace;

    // The run's workspace root: a fresh folder per test (the launch stages <root>/.opencode/agent/lean-worker.md there).
    private string Workspace
    {
        get
        {
            if (_workspace is null)
            {
                _workspace = Directory.CreateTempSubdirectory("lw-workspace").FullName;
                _cleanup.Add(_workspace);
            }

            return _workspace;
        }
    }

    private string WorkspaceAgentFile => Path.Combine(Workspace, ".opencode", "agent", "lean-worker.md");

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
    public async Task A_launch_stages_the_agent_file_in_the_workspace_root_and_the_carried_v2_home_with_the_runs_modelAsync()
    {
        V2Home home = await _rig.InstalledAsync();
        string seeded = await File.ReadAllTextAsync(AgentFile, TestContext.Current.CancellationToken);
        Assert.DoesNotContain("model:", seeded, StringComparison.Ordinal);
        Assert.False(Path.Exists(Path.Combine(Workspace, ".opencode")));
        using FakeOnPath path = new("opencode");

        Prepared p = new OpencodeRuntime().Prepare(Spec(RunDir(), home));
        try
        {
            string staged = await File.ReadAllTextAsync(WorkspaceAgentFile, TestContext.Current.CancellationToken);
            Assert.Contains("\nmode: primary\n", staged, StringComparison.Ordinal);
            Assert.Contains("\nmodel: anthropic/claude-haiku-4-5\n", staged, StringComparison.Ordinal);
            Assert.Equal(["lean-worker.md"], Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(WorkspaceAgentFile)!).Select(f => Path.GetFileName(f)).ToArray(), StringComparer.Ordinal);
            Assert.Equal(p.WorkingDirectory, Workspace);

            // The home-side restage still serves home-scoped runs: the same text, owner-only.
            string text = await File.ReadAllTextAsync(AgentFile, TestContext.Current.CancellationToken);
            Assert.Equal(staged, text);
            Assert.Equal(V2HomeFiles.Mode600, File.GetUnixFileMode(AgentFile));
            Assert.Equal(["lean-worker.md"], Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(AgentFile)!).Select(f => Path.GetFileName(f)).ToArray(), StringComparer.Ordinal);

            // The server does not read the scratch XDG's agent folder: it is no longer written.
            string xdg = p.ScratchDirectory!;
            Assert.False(Path.Exists(Path.Combine(xdg, "opencode", "agent")));
            Assert.False(Path.Exists(Path.Combine(xdg, "agent")));
        }
        finally
        {
            Discard(p);
        }
    }

    [Fact]
    public async Task With_no_carried_home_the_workspace_is_staged_and_the_v2_home_stays_untouchedAsync()
    {
        _ = await _rig.RunAsync();
        string agentDir = Path.GetDirectoryName(AgentFile)!;
        Directory.Delete(agentDir, recursive: true);
        using FakeOnPath path = new("opencode");

        Prepared p = new OpencodeRuntime().Prepare(Spec(RunDir(), home: null));
        try
        {
            Assert.False(Path.Exists(agentDir));
            Assert.Contains("\nmodel: anthropic/claude-haiku-4-5\n", await File.ReadAllTextAsync(WorkspaceAgentFile, TestContext.Current.CancellationToken), StringComparison.Ordinal);
        }
        finally
        {
            Discard(p);
        }
    }

    [Fact]
    public async Task The_next_launch_overwrites_the_file_with_its_own_model_and_the_file_outlives_the_runAsync()
    {
        V2Home home = await _rig.InstalledAsync();
        using FakeOnPath path = new("opencode");

        Prepared first = new OpencodeRuntime().Prepare(Spec(RunDir(), home));
        Discard(first);
        Assert.True(File.Exists(WorkspaceAgentFile));
        Prepared second = new OpencodeRuntime().Prepare(Spec(RunDir(), home, "anthropic", "claude-sonnet-4-5"));
        try
        {
            foreach (string file in (string[])[WorkspaceAgentFile, AgentFile])
            {
                string text = await File.ReadAllTextAsync(file, TestContext.Current.CancellationToken);
                Assert.Contains("\nmodel: anthropic/claude-sonnet-4-5\n", text, StringComparison.Ordinal);
                Assert.DoesNotContain("claude-haiku-4-5", text, StringComparison.Ordinal);
            }
        }
        finally
        {
            Discard(second);
        }
    }

    [Fact]
    public void A_run_with_no_workspace_root_is_refused_and_nothing_is_staged()
    {
        using FakeOnPath path = new("opencode");
        RunSpec spec = Spec(RunDir(), home: null) with { WorkspaceRoot = null };

        LaunchException ex = Assert.Throws<LaunchException>(() => new OpencodeRuntime().Prepare(spec));

        Assert.Contains("has no workspace root, so the agent file cannot be staged", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_workspace_root_that_does_not_exist_is_refused_and_not_created()
    {
        using FakeOnPath path = new("opencode");
        string missing = Path.Combine(Workspace, "no-such-root");

        LaunchException ex = Assert.Throws<LaunchException>(() => new OpencodeRuntime().Prepare(Spec(RunDir(), home: null, workspace: missing)));

        Assert.Contains("does not exist, so the agent file cannot be staged", ex.Message, StringComparison.Ordinal);
        Assert.False(Path.Exists(missing));
    }

    [Fact]
    public void A_regular_file_at_the_workspace_opencode_folder_is_refused_before_anything_is_created()
    {
        using FakeOnPath path = new("opencode");
        // A regular file where the .opencode folder belongs: refused by the staging pin's own check, not by the write.
        string blocker = Path.Combine(Workspace, ".opencode");
        File.WriteAllText(blocker, "not a folder");

        LaunchException ex = Assert.Throws<LaunchException>(() => new OpencodeRuntime().Prepare(Spec(RunDir(), home: null)));

        Assert.Contains("is a regular file where the agent folder belongs", ex.Message, StringComparison.Ordinal);
        Assert.Contains(".opencode", ex.Message, StringComparison.Ordinal);
        Assert.Equal("not a folder", File.ReadAllText(blocker));
    }

    [Fact]
    public void The_v2_options_set_the_stage_home_in_the_spec_and_any_other_run_carries_none()
    {
        RunSpec spec = Spec(RunDir(), home: null);
        Assert.Null(spec.StageV2Home);
        V2Home home = V2Home.Create(_rig.Home, _rig.V1Folders);
        using FakeV2Server server = new();
        Options v2 = new()
        {
            Opencode2Server = V2Connection.ForTest(new Uri(FakeV2Server.Url), "pw", "lean-worker-opencode2.service", "2.4.2", server),
            Opencode2Home = home,
        };

        RunSpec staged = v2.WithAgentStage(spec);

        Assert.Equal(home.Root, staged.StageV2Home!.Root);

        // A run with no v2 server (v1, Claude, a test rig) is returned as it is: no stage home, the same spec.
        Options plain = new();
        Assert.Null(plain.WithAgentStage(spec).StageV2Home);
        Assert.True(ReferenceEquals(spec, plain.WithAgentStage(spec)), "a non-v2 run's spec is returned as it is");
    }

    [Fact]
    public void A_model_outside_the_line_charset_writes_nothing_into_the_workspace()
    {
        using FakeOnPath path = new("opencode");

        _ = Assert.Throws<LaunchException>(() => new OpencodeRuntime().Prepare(Spec(RunDir(), home: null, "anthropic", "claude\nmode: subagent")));

        Assert.False(Path.Exists(WorkspaceAgentFile));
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
