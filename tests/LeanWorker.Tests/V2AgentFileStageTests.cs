using System.Runtime.Versioning;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The shared seam of the run's launch prep and the succeed verb (spec R7 slice 2):
/// <see cref="V2AgentFile.StageInWorkspace"/> writes <c>&lt;root&gt;/.opencode/agent/lean-worker.md</c> with the
/// run's <c>provider/model</c> into a project scope — the write the opencode 2 server's per-project agent
/// registration reads. Fail loud: a root that is missing or cannot hold the file is a refusal naming the path and
/// nothing is created or written, and a model outside the line charset refuses before anything exists; the file
/// outlives the stage and an existing one is overwritten with the next model. The launch-prep pins that go through
/// <see cref="OpencodeRuntime"/>'s stage stay in <see cref="OpencodeRuntimeAgentStageTests"/>, unchanged.
/// </summary>
[UnsupportedOSPlatform("windows")]
public sealed class V2AgentFileStageTests : IDisposable
{
    private string? _workspace;

    private readonly List<string> _cleanup = [];

    // The workspace: one fresh folder per test, made at the first use and reused (the launch stages
    // <root>/.opencode/agent/lean-worker.md there).
    private string Workspace
    {
        get
        {
            if (_workspace is null)
            {
                _workspace = Directory.CreateTempSubdirectory("lw-stage-workspace").FullName;
                _cleanup.Add(_workspace);
            }

            return _workspace;
        }
    }

    private string AgentFile => Path.Combine(Workspace, ".opencode", "agent", "lean-worker.md");

    public void Dispose()
    {
        foreach (string dir in _cleanup.Where(d => Directory.Exists(d)))
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Stages_the_agent_file_with_the_model_and_leaves_only_it_in_the_folder()
    {
        string workspace = Workspace;

        string staged = V2AgentFile.StageInWorkspace(workspace, "anthropic", "claude-haiku-4-5");

        Assert.Equal(Path.Combine(workspace, ".opencode", "agent", "lean-worker.md"), staged);
        string text = File.ReadAllText(AgentFile);
        Assert.Contains("\nmode: primary\n", text, StringComparison.Ordinal);
        Assert.Contains("\nmodel: anthropic/claude-haiku-4-5\n", text, StringComparison.Ordinal);
        Assert.Equal(["lean-worker.md"], Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(AgentFile)!).Select(f => Path.GetFileName(f)).ToArray(), StringComparer.Ordinal);
    }

    [Fact]
    public void Overwrites_an_existing_file_with_the_next_model_and_returns_the_path()
    {
        string workspace = Workspace;
        _ = V2AgentFile.StageInWorkspace(workspace, "anthropic", "claude-haiku-4-5");

        string staged = V2AgentFile.StageInWorkspace(workspace, "anthropic", "claude-sonnet-4-5");

        Assert.Equal(Path.Combine(workspace, ".opencode", "agent", "lean-worker.md"), staged);
        string text = File.ReadAllText(AgentFile);
        Assert.Contains("\nmodel: anthropic/claude-sonnet-4-5\n", text, StringComparison.Ordinal);
        Assert.DoesNotContain("claude-haiku-4-5", text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_workspace_without_a_model_stages_the_text_without_a_model_line()
    {
        string text = File.ReadAllText(V2AgentFile.StageInWorkspace(Workspace, provider: null, model: null));

        Assert.DoesNotContain("model:", text, StringComparison.Ordinal);
        Assert.Contains("\nmode: primary\n", text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_missing_root_is_refused_and_not_created()
    {
        string missing = Path.Combine(Workspace, "no-such-root");

        LaunchException ex = Assert.Throws<LaunchException>(() => V2AgentFile.StageInWorkspace(missing, "anthropic", "claude-haiku-4-5"));

        Assert.Contains("does not exist, so the agent file cannot be staged", ex.Message, StringComparison.Ordinal);
        Assert.False(Path.Exists(missing));
    }

    [Fact]
    public void An_empty_root_is_refused()
    {
        LaunchException ex = Assert.Throws<LaunchException>(() => V2AgentFile.StageInWorkspace(string.Empty, "anthropic", "claude-haiku-4-5"));

        Assert.Contains("the workspace root is empty", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_whitespace_root_is_refused_like_an_empty_one()
    {
        LaunchException ex = Assert.Throws<LaunchException>(() => V2AgentFile.StageInWorkspace("   ", "anthropic", "claude-haiku-4-5"));

        Assert.Contains("the workspace root is empty", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Staging_the_same_model_twice_is_idempotent_and_the_file_text_is_the_shared_text()
    {
        _ = V2AgentFile.StageInWorkspace(Workspace, "anthropic", "claude-haiku-4-5");
        string first = File.ReadAllText(AgentFile);

        _ = V2AgentFile.StageInWorkspace(Workspace, "anthropic", "claude-haiku-4-5");

        Assert.Equal(first, File.ReadAllText(AgentFile));
        Assert.Equal(V2AgentFile.Text("anthropic", "claude-haiku-4-5"), first);
    }

    [Fact]
    public void A_root_that_cannot_hold_the_file_is_refused_naming_the_path()
    {
        string workspace = Workspace;
        // A regular file where the .opencode folder belongs: the folder cannot be made, whoever runs the test.
        string blocker = Path.Combine(workspace, ".opencode");
        File.WriteAllText(blocker, "not a folder");

        LaunchException ex = Assert.Throws<LaunchException>(() => V2AgentFile.StageInWorkspace(workspace, "anthropic", "claude-haiku-4-5"));

        Assert.Contains("could not be staged in the workspace root", ex.Message, StringComparison.Ordinal);
        Assert.Contains(".opencode", ex.Message, StringComparison.Ordinal);
        Assert.Equal("not a folder", File.ReadAllText(blocker));
    }

    [Fact]
    public void A_model_outside_the_line_charset_writes_nothing_into_the_workspace()
    {
        string workspace = Workspace;

        _ = Assert.Throws<LaunchException>(() => V2AgentFile.StageInWorkspace(workspace, "anthropic", "claude\nmode: subagent"));

        Assert.False(Path.Exists(AgentFile));
        Assert.False(Path.Exists(Path.Combine(workspace, ".opencode")));
    }
}
