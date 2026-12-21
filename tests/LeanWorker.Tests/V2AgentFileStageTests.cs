using System.Runtime.Versioning;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The shared seam of the run's launch prep and the succeed verb (spec R7 slice 2):
/// <see cref="V2AgentFile.StageInWorkspace"/> writes <c>&lt;root&gt;/.opencode/agent/lean-worker.md</c> with the
/// run's <c>provider/model</c> into a project scope — the write the opencode 2 server's per-project agent
/// registration reads. Fail loud: a root that is missing or cannot hold the file is a refusal naming the path and
/// nothing is created or written, a model outside the line charset refuses before anything exists (a leading
/// <c>@</c> and a trailing <c>:</c> with it: YAML cannot parse either), and nothing is written through a link —
/// a symlink pre-planted at <c>.opencode/</c>, <c>.opencode/agent/</c> or the agent file itself refuses with its
/// target untouched (the workspace is worker-writable and outlives the run); the write itself is atomic, mode 600.
/// The file outlives the stage and an existing one is overwritten with the next model. The launch-prep pins that go
/// through <see cref="OpencodeRuntime"/>'s stage stay in <see cref="OpencodeRuntimeAgentStageTests"/>, unchanged.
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
    public void A_regular_file_at_the_opencode_folder_is_refused_before_anything_is_created()
    {
        string workspace = Workspace;
        // A regular file where the .opencode folder belongs: refused by the pin's own check, not by the write.
        string blocker = Path.Combine(workspace, ".opencode");
        File.WriteAllText(blocker, "not a folder");

        LaunchException ex = Assert.Throws<LaunchException>(() => V2AgentFile.StageInWorkspace(workspace, "anthropic", "claude-haiku-4-5"));

        Assert.Contains("is a regular file where the agent folder belongs", ex.Message, StringComparison.Ordinal);
        Assert.Contains(".opencode", ex.Message, StringComparison.Ordinal);
        Assert.Contains("nothing is written through a link", ex.Message, StringComparison.Ordinal);
        Assert.Equal("not a folder", File.ReadAllText(blocker));
    }

    [Fact]
    public void A_symlink_at_the_opencode_folder_is_refused_and_nothing_is_created_through_it()
    {
        string workspace = Workspace;
        string outside = Directory.CreateTempSubdirectory("lw-stage-outside").FullName;
        _cleanup.Add(outside);
        _ = Directory.CreateSymbolicLink(Path.Combine(workspace, ".opencode"), outside);

        LaunchException ex = Assert.Throws<LaunchException>(() => V2AgentFile.StageInWorkspace(workspace, "anthropic", "claude-haiku-4-5"));

        Assert.Contains("is a symlink where the agent folder belongs", ex.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(outside, "agent")), "nothing is created through the link");
    }

    [Fact]
    public void A_symlink_at_the_agent_folder_is_refused_and_its_target_stays_untouched()
    {
        string workspace = Workspace;
        string outside = Directory.CreateTempSubdirectory("lw-stage-outside").FullName;
        _cleanup.Add(outside);
        _ = Directory.CreateDirectory(Path.Combine(workspace, ".opencode"));
        _ = Directory.CreateSymbolicLink(Path.Combine(workspace, ".opencode", "agent"), outside);

        LaunchException ex = Assert.Throws<LaunchException>(() => V2AgentFile.StageInWorkspace(workspace, "anthropic", "claude-haiku-4-5"));

        Assert.Contains(Path.Combine(workspace, ".opencode", "agent") + " is a symlink where the agent folder belongs", ex.Message, StringComparison.Ordinal);
        Assert.False(Path.Exists(Path.Combine(outside, "lean-worker.md")), "the link's target holds no agent file");
    }

    [Fact]
    public void A_symlink_at_the_agent_file_itself_is_refused_and_its_target_stays_untouched()
    {
        string workspace = Workspace;
        string outside = Directory.CreateTempSubdirectory("lw-stage-outside").FullName;
        _cleanup.Add(outside);
        string target = Path.Combine(outside, "victim.txt");
        File.WriteAllText(target, "keep");
        _ = Directory.CreateDirectory(Path.Combine(workspace, ".opencode", "agent"));
        _ = File.CreateSymbolicLink(AgentFile, target);

        LaunchException ex = Assert.Throws<LaunchException>(() => V2AgentFile.StageInWorkspace(workspace, "anthropic", "claude-haiku-4-5"));

        Assert.Contains("is a symlink, not a regular file", ex.Message, StringComparison.Ordinal);
        Assert.Equal("keep", File.ReadAllText(target));
        Assert.Equal(["lean-worker.md"], Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(AgentFile)!).Select(f => Path.GetFileName(f)).ToArray(), StringComparer.Ordinal);
    }

    [Fact]
    public void The_staged_file_is_owner_only_and_the_only_entry_of_its_folder()
    {
        _ = V2AgentFile.StageInWorkspace(Workspace, "anthropic", "claude-haiku-4-5");

        Assert.Equal(V2HomeFiles.Mode600, File.GetUnixFileMode(AgentFile));
        Assert.Equal(["lean-worker.md"], Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(AgentFile)!).Select(f => Path.GetFileName(f)).ToArray(), StringComparer.Ordinal);
    }

    [Theory]
    [InlineData("@anthropic", "claude-haiku-4-5")]
    [InlineData("anthropic", "claude-haiku-4-5:")]
    public void A_leading_at_or_a_trailing_colon_is_refused_and_writes_nothing(string provider, string model)
    {
        string workspace = Workspace;

        LaunchException ex = Assert.Throws<LaunchException>(() => V2AgentFile.StageInWorkspace(workspace, provider, model));

        Assert.Contains("the agent file's model line cannot take", ex.Message, StringComparison.Ordinal);
        Assert.Contains("no leading @ or trailing :", ex.Message, StringComparison.Ordinal);
        Assert.False(Path.Exists(AgentFile));
        Assert.False(Path.Exists(Path.Combine(workspace, ".opencode")));
    }

    [Fact]
    public void An_interior_colon_of_the_model_tag_still_takes_the_model_line()
    {
        string text = File.ReadAllText(V2AgentFile.StageInWorkspace(Workspace, "acme", "qwen:7b"));

        Assert.Contains("\nmodel: acme/qwen:7b\n", text, StringComparison.Ordinal);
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
