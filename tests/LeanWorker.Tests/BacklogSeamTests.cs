using System.Reflection;
using System.Runtime.Versioning;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// Z20, Z22 (D31): the seam. The adapter is one interface of three operations (<see cref="IBacklog"/>: read, file, link) that
/// slice 6's <c>github</c> implements; <c>provider = "files"</c> selects <see cref="FilesBacklog"/>. The verbs
/// <c>backlog next|show|file|link</c> are slice 6's: here they are not wired into the launcher's surface.
/// </summary>
[Collection("launcher-process-state")]
[UnsupportedOSPlatform("windows")]
public sealed class BacklogSeamTests : IDisposable
{
    private readonly RepoRig _rig = RepoRig.CreateAsync().GetAwaiter().GetResult();

    public void Dispose() => _rig.Dispose();

    [Fact]
    public void The_seam_is_one_interface_of_exactly_the_three_operations_of_Z20()
    {
        Type seam = typeof(IBacklog);

        Assert.True(seam.IsInterface);
        string[] methods = [.. seam.GetMethods().Select(m => m.Name).Order(StringComparer.Ordinal)];
        Assert.Equal(["FileAsync", "LinkAsync", "ReadAsync"], methods);
        Assert.Equal(typeof(Task<BacklogTask>), seam.GetMethod("ReadAsync")!.ReturnType);
        Assert.Equal(typeof(Task<string>), seam.GetMethod("FileAsync")!.ReturnType);
        Assert.Equal(typeof(Task), seam.GetMethod("LinkAsync")!.ReturnType);
        Assert.Equal([typeof(string)], seam.GetMethod("ReadAsync")!.GetParameters().Select(p => p.ParameterType).ToArray());
        Assert.Equal([typeof(BacklogFinding)], seam.GetMethod("FileAsync")!.GetParameters().Select(p => p.ParameterType).ToArray());
        Assert.Equal([typeof(string), typeof(BacklogLink)], seam.GetMethod("LinkAsync")!.GetParameters().Select(p => p.ParameterType).ToArray());
    }

    [Fact]
    public void The_records_carry_what_Z20_says_each_operation_takes_and_gives()
    {
        Assert.Equal(["Id", "Text", "Class", "Labels", "Scope"], [.. typeof(BacklogTask).GetConstructors().Single().GetParameters().Select(p => p.Name)]);
        Assert.Equal(["Class", "Title", "Body"], [.. typeof(BacklogFinding).GetConstructors().Single().GetParameters().Select(p => p.Name)]);
        Assert.Equal(["Comment", "CloseOnMerge"], [.. typeof(BacklogLink).GetConstructors().Single().GetParameters().Select(p => p.Name)]);
    }

    [Fact]
    public async Task A_second_implementation_stands_in_for_the_adapter_which_is_how_slice_6s_github_will_plugAsync()
    {
        IBacklog stub = new StubForge();

        string id = await stub.FileAsync(new BacklogFinding("minor", "T", "b"));
        BacklogTask task = await stub.ReadAsync(id);
        await stub.LinkAsync(id, new BacklogLink("done", CloseOnMerge: true));

        Assert.Equal("#1", id);
        Assert.Equal(("#1", "text", "minor", "scope-1"), (task.Id, task.Text, task.Class, task.Scope));
        Assert.Equal(["label"], task.Labels);
        Assert.Equal(["file:minor", "read:#1", "link:#1:done:True"], ((StubForge)stub).Calls);
        Assert.False(stub is FilesBacklog);
    }

    [Fact]
    public async Task The_provider_files_selects_the_files_implementation_through_the_seamAsync()
    {
        RepoConfig config = await _rig.HonouredAsync(BacklogScene.FilesSection("\"docs/backlog\""));

        IBacklog adapter = Backlog.For(config);

        _ = Assert.IsType<FilesBacklog>(adapter);
        Assert.Equal(Path.Combine(_rig.Repo, "docs", "backlog"), ((FilesBacklog)adapter).Root);
        Assert.Equal("files", Backlog.FilesProvider);
        Assert.Equal("github", Backlog.GithubProvider);
    }

    [Fact]
    public async Task The_provider_github_does_not_select_the_files_implementation_and_is_refused_by_nameAsync()
    {
        _rig.WriteDoc("\"backlog\": {\"provider\": \"github\", \"repository\": \"sy11a/lean-worker\"}");
        RepoConfig config = await _rig.ReadUncheckedAsync();

        LaunchException ex = Assert.Throws<LaunchException>(() => Backlog.For(config));

        Assert.Contains("github", ex.Message, StringComparison.Ordinal);
        Assert.Contains("slice 6", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Each_resolution_gives_a_fresh_adapter_over_the_same_rootAsync()
    {
        RepoConfig config = await _rig.HonouredAsync(BacklogScene.FilesSection("\"docs/backlog\""));

        FilesBacklog one = Assert.IsType<FilesBacklog>(Backlog.For(config));
        FilesBacklog two = Assert.IsType<FilesBacklog>(Backlog.For(config));

        Assert.NotSame(one, two);
        Assert.Equal(one.Root, two.Root);
    }

    [Theory]
    [InlineData("next")]
    [InlineData("show")]
    [InlineData("file")]
    [InlineData("link")]
    public void The_backlog_verbs_are_not_wired_into_this_trees_surface_and_the_launcher_refuses_them_with_exit_2(string verb)
    {
        LaunchException ex = Assert.Throws<LaunchException>(() => Options.Parse(["backlog", verb]));

        Assert.Contains("unknown option 'backlog'", ex.Message, StringComparison.Ordinal);
        BacklogScene.AssertExit2(ex);
    }

    [Fact]
    public void No_type_of_the_launcher_is_a_backlog_command_or_verb_yet()
    {
        Type[] types = typeof(Program).Assembly.GetTypes();
        string[] named = [.. types.Select(t => t.Name).Where(n => n.Contains("Backlog", StringComparison.Ordinal)).Order(StringComparer.Ordinal)];

        Assert.DoesNotContain(named, n => n.Contains("Command", StringComparison.Ordinal) || n.Contains("Verb", StringComparison.Ordinal));
        Assert.Equal(["Backlog", "BacklogFinding", "BacklogLink", "BacklogSetting", "BacklogTask", "FilesBacklog", "IBacklog"], named);
    }

    [Fact]
    public void No_method_outside_the_seam_takes_or_returns_an_adapter_so_no_verb_consumes_it_yet()
    {
        MethodInfo[] callers = [.. typeof(Program).Assembly.GetTypes()
            .Where(t => t != typeof(Backlog) && t != typeof(FilesBacklog) && t != typeof(IBacklog))
            .SelectMany(t => t.GetMethods(BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            .Where(m => m.GetParameters().Any(p => p.ParameterType == typeof(IBacklog)) || m.ReturnType == typeof(IBacklog)),];

        Assert.Empty(callers);
    }

    private sealed class StubForge : IBacklog
    {
        public List<string> Calls { get; } = [];

        public Task<BacklogTask> ReadAsync(string id)
        {
            Calls.Add("read:" + id);
            return Task.FromResult(new BacklogTask(id, "text", "minor", ["label"], "scope-1"));
        }

        public Task<string> FileAsync(BacklogFinding finding)
        {
            Calls.Add("file:" + finding.Class);
            return Task.FromResult("#1");
        }

        public Task LinkAsync(string id, BacklogLink link)
        {
            Calls.Add($"link:{id}:{link.Comment}:{link.CloseOnMerge}");
            return Task.CompletedTask;
        }
    }
}
