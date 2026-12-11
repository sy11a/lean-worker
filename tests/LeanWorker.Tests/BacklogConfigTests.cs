using System.Runtime.Versioning;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// Z24, D31 (the files part, slice 5): the <c>backlog</c> section's acceptance. A files root that is a relative, plain path is
/// accepted; an absolute, escaping, empty or non-string root, an unknown provider and a file that names no provider each
/// refuse (exit 2) naming the key; <c>github</c> parses but the adapter refuses it by name (slice 6), never silently ignored;
/// a missing section is accepted at read (the verbs' refusal, Z21, is slice 6's).
/// </summary>
[Collection("launcher-process-state")]
[UnsupportedOSPlatform("windows")]
public sealed class BacklogConfigTests : IDisposable
{
    private readonly RepoRig _rig = RepoRig.CreateAsync().GetAwaiter().GetResult();

    public void Dispose() => _rig.Dispose();

    private static async Task<(int Code, string Output)> CheckAsync(string repo)
    {
        await using StringWriter output = new();
        int code = await ConfigCommand.CheckAsync(["check", repo], output);
        return (code, output.ToString());
    }

    [Theory]
    [InlineData("docs/backlog")]
    [InlineData("backlog")]
    [InlineData("tasks/inbox/open")]
    [InlineData("a.b/c-d_e")]
    public async Task A_relative_plain_root_inside_the_repository_is_acceptedAsync(string root)
    {
        RepoConfig config = await _rig.HonouredAsync(BacklogScene.FilesSection("\"" + root + "\""));

        Assert.Equal("files", config.Repo.Backlog!.Provider);
        Assert.Equal(root, config.Repo.Backlog.Root);
        Assert.Null(config.Repo.Backlog.Repository);
    }

    [Theory]
    [InlineData("/etc/backlog")]
    [InlineData("/")]
    [InlineData("../backlog")]
    [InlineData("..")]
    [InlineData("docs/../../backlog")]
    [InlineData("docs/..")]
    [InlineData("./docs")]
    [InlineData(".")]
    [InlineData("docs//backlog")]
    [InlineData("docs/")]
    [InlineData("docs\\\\backlog")]
    [InlineData("~/backlog")]
    public async Task An_absolute_or_escaping_or_not_plain_root_refuses_with_exit_2Async(string root)
    {
        LaunchException ex = await _rig.RefusedAsync(RepoRig.Doc(BacklogScene.FilesSection("\"" + root + "\"")));

        Assert.Contains("backlog.root", ex.Message, StringComparison.Ordinal);
        Assert.Contains("not a relative, plain path", ex.Message, StringComparison.Ordinal);
        BacklogScene.AssertExit2(ex);
    }

    [Fact]
    public async Task A_root_over_the_length_limit_refuses_with_exit_2Async()
    {
        LaunchException ex = await _rig.RefusedAsync(RepoRig.Doc(BacklogScene.FilesSection("\"" + new string('a', 201) + "\"")));

        Assert.Contains("not a relative, plain path", ex.Message, StringComparison.Ordinal);
        BacklogScene.AssertExit2(ex);
    }

    [Fact]
    public async Task An_empty_root_refuses_with_exit_2Async()
    {
        LaunchException ex = await _rig.RefusedAsync(RepoRig.Doc(BacklogScene.FilesSection("\"\"")));

        Assert.Contains("backlog.root must be a non-empty string", ex.Message, StringComparison.Ordinal);
        BacklogScene.AssertExit2(ex);
    }

    [Theory]
    [InlineData("""{"path": "docs"}""")]
    [InlineData("""["docs"]""")]
    [InlineData("[]")]
    [InlineData("7")]
    [InlineData("true")]
    [InlineData("null")]
    public async Task A_root_of_a_nested_or_non_string_type_refuses_with_exit_2Async(string rootJson)
    {
        LaunchException ex = await _rig.RefusedAsync(RepoRig.Doc(BacklogScene.FilesSection(rootJson)));

        Assert.Contains("backlog.root must be a non-empty string", ex.Message, StringComparison.Ordinal);
        BacklogScene.AssertExit2(ex);
    }

    [Fact]
    public async Task The_files_provider_without_a_root_refuses_and_a_forge_target_does_not_reach_a_files_rootAsync()
    {
        LaunchException bare = await _rig.RefusedAsync(RepoRig.Doc("\"backlog\": {\"provider\": \"files\"}"));
        Assert.Contains("backlog.root is required for the files provider", bare.Message, StringComparison.Ordinal);
        BacklogScene.AssertExit2(bare);

        LaunchException mixed = await _rig.RefusedAsync(RepoRig.Doc("\"backlog\": {\"provider\": \"files\", \"root\": \"docs/b\", \"repository\": \"a/b\"}"));
        Assert.Contains("backlog.repository belongs to the github provider", mixed.Message, StringComparison.Ordinal);
        BacklogScene.AssertExit2(mixed);
    }

    [Theory]
    [InlineData("\"jira\"", "backlog.provider is \"jira\"")]
    [InlineData("\"Files\"", "backlog.provider is \"Files\"")]
    [InlineData("\"FILES\"", "backlog.provider is \"FILES\"")]
    [InlineData("\"gitlab\"", "backlog.provider is \"gitlab\"")]
    public async Task An_unknown_provider_refuses_with_exit_2_naming_what_is_supportedAsync(string providerJson, string fragment)
    {
        LaunchException ex = await _rig.RefusedAsync(RepoRig.Doc("\"backlog\": {\"provider\": " + providerJson + ", \"root\": \"docs/b\"}"));

        Assert.Contains(fragment, ex.Message, StringComparison.Ordinal);
        Assert.Contains("github", ex.Message, StringComparison.Ordinal);
        Assert.Contains("files", ex.Message, StringComparison.Ordinal);
        BacklogScene.AssertExit2(ex);
    }

    [Theory]
    [InlineData("""{"root": "docs/b"}""", "backlog.provider is required")]
    [InlineData("{}", "backlog.provider is required")]
    [InlineData("""{"provider": "", "root": "docs/b"}""", "backlog.provider must be a non-empty string")]
    [InlineData("""{"provider": 1, "root": "docs/b"}""", "backlog.provider must be a non-empty string")]
    [InlineData("""{"provider": ["files"], "root": "docs/b"}""", "backlog.provider must be a non-empty string")]
    [InlineData("[]", "backlog must be an object")]
    [InlineData("null", "backlog must be an object")]
    [InlineData("\"files\"", "backlog must be an object")]
    public async Task A_backlog_section_that_names_no_provider_is_never_silently_ignoredAsync(string section, string fragment)
    {
        LaunchException ex = await _rig.RefusedAsync(RepoRig.Doc("\"backlog\": " + section));

        Assert.Contains(fragment, ex.Message, StringComparison.Ordinal);
        BacklogScene.AssertExit2(ex);
    }

    [Fact]
    public async Task The_github_provider_parses_and_the_adapter_refuses_it_by_name_until_slice_6Async()
    {
        _rig.WriteDoc("\"backlog\": {\"provider\": \"github\", \"repository\": \"sy11a/lean-worker\"}");
        RepoConfig config = await _rig.ReadUncheckedAsync();
        Assert.Equal("github", config.Repo.Backlog!.Provider);

        LaunchException ex = Assert.Throws<LaunchException>(() => Backlog.For(config));

        Assert.Contains("github", ex.Message, StringComparison.Ordinal);
        Assert.Contains("not built yet", ex.Message, StringComparison.Ordinal);
        Assert.Contains("slice 6", ex.Message, StringComparison.Ordinal);
        Assert.Contains("files", ex.Message, StringComparison.Ordinal);
        BacklogScene.AssertExit2(ex);
    }

    [Fact]
    public async Task A_missing_backlog_key_is_accepted_at_read_and_the_adapter_refuses_saying_what_to_addAsync()
    {
        RepoConfig config = await _rig.HonouredAsync("\"worktree\": {\"default\": \"task\"}");
        Assert.Null(config.Repo.Backlog);

        LaunchException ex = Assert.Throws<LaunchException>(() => Backlog.For(config));

        Assert.Contains("has no backlog section", ex.Message, StringComparison.Ordinal);
        Assert.Contains("\"provider\": \"files\"", ex.Message, StringComparison.Ordinal);
        BacklogScene.AssertExit2(ex);
    }

    [Fact]
    public async Task A_missing_backlog_key_checks_clean_and_lists_no_sourceAsync()
    {
        _rig.WriteDoc("\"worktree\": {\"default\": \"task\"}");

        (int code, string output) = await CheckAsync(_rig.Repo);

        Assert.Equal(0, code);
        Assert.DoesNotContain("backlog.", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Config_check_lists_a_files_source_as_honoured_with_its_resolved_rootAsync()
    {
        _rig.WriteDoc(BacklogScene.FilesSection("\"docs/backlog\""));

        (int code, string output) = await CheckAsync(_rig.Repo);

        Assert.Equal(0, code);
        Assert.Contains($"backlog.source = files  [tier repository] [class free] honoured (files under {BacklogScene.AbsoluteRoot(_rig)})", output, StringComparison.Ordinal);
        Assert.Contains("backlog.root = docs/backlog  [tier repository] [class free] honoured", output, StringComparison.Ordinal);
        Assert.DoesNotContain("refused", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Config_check_lists_a_github_source_as_refused_not_built_yet_with_exit_2Async()
    {
        _rig.WriteDoc("\"backlog\": {\"provider\": \"github\", \"repository\": \"sy11a/lean-worker\"}");

        (int code, string output) = await CheckAsync(_rig.Repo);

        Assert.Equal(2, code);
        Assert.Contains("backlog.source = github  [tier repository] [class free] refused: backlog.provider github is not built yet", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Config_check_on_a_refused_files_root_exits_2_through_the_launch_refusalAsync()
    {
        _rig.WriteDoc(BacklogScene.FilesSection("\"../outside\""));

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await CheckAsync(_rig.Repo));

        Assert.Contains("backlog.root", ex.Message, StringComparison.Ordinal);
        BacklogScene.AssertExit2(ex);
    }
}
