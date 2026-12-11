using System.Globalization;
using System.Runtime.Versioning;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// Z23 (D31, files part): the repository's class-to-label map. <c>labels.json</c> in the files root is read when present
/// (strict JSON, <c>schema</c> 1, <c>labels.&lt;class&gt;</c> a non-empty label); absent, every class is filed with the class
/// in the title. The implemented choice for a malformed map (s-files-f's <c>ReadLabels</c>) is to REFUSE (exit 2, naming the
/// file and the path), never to ignore it and never to file with a half-read map; a refused map files nothing.
/// </summary>
[Collection("launcher-process-state")]
[UnsupportedOSPlatform("windows")]
public sealed class FilesBacklogLabelsTests : IDisposable
{
    private readonly RepoRig _rig = RepoRig.CreateAsync().GetAwaiter().GetResult();

    public void Dispose() => _rig.Dispose();

    private async Task<FilesBacklog> AdapterAsync() => (await BacklogScene.FilesAsync(_rig)).Adapter;

    // ---- present and absent

    [Fact]
    public async Task The_map_in_the_root_is_read_when_presentAsync()
    {
        FilesBacklog adapter = await AdapterAsync();
        BacklogScene.WriteLabels(adapter.Root, """{"schema": 1, "labels": {"minor": "review-minor", "security": "sec", "a.b_c-d:e": "x y"}}""");

        IReadOnlyDictionary<string, string> map = adapter.ReadLabels();

        Assert.Equal(3, map.Count);
        Assert.Equal("review-minor", map["minor"]);
        Assert.Equal("sec", map["security"]);
        Assert.Equal("x y", map["a.b_c-d:e"]);
    }

    [Fact]
    public async Task An_absent_map_is_an_empty_map_and_the_class_goes_in_the_titleAsync()
    {
        FilesBacklog adapter = await AdapterAsync();
        Assert.False(File.Exists(Path.Combine(adapter.Root, FilesBacklog.LabelsFile)));

        Assert.Empty(adapter.ReadLabels());
        string id = await adapter.FileAsync(new BacklogFinding("minor", "T", "b"));

        Assert.StartsWith("# Task: [minor] T\n", BacklogScene.ReadTask(adapter.Root, id), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_empty_labels_object_is_a_map_that_maps_nothingAsync()
    {
        FilesBacklog adapter = await AdapterAsync();
        BacklogScene.WriteLabels(adapter.Root, """{"schema": 1, "labels": {}}""");

        Assert.Empty(adapter.ReadLabels());
    }

    [Fact]
    public async Task The_map_lives_in_the_files_root_and_nowhere_elseAsync()
    {
        FilesBacklog adapter = await AdapterAsync();
        Assert.Equal("labels.json", FilesBacklog.LabelsFile);
        BacklogScene.WriteLabels(_rig.Repo, """{"schema": 1, "labels": {"minor": "elsewhere"}}""");
        BacklogScene.WriteLabels(Path.Combine(_rig.Repo, ".lean-worker"), """{"schema": 1, "labels": {"minor": "elsewhere"}}""");

        Assert.Empty(adapter.ReadLabels());
    }

    [Fact]
    public async Task The_config_files_labels_section_is_not_the_class_to_label_mapAsync()
    {
        _rig.WriteDoc("\"backlog\": {\"provider\": \"files\", \"root\": \"docs/backlog\", \"labels\": {\"backlog\": \"todo\"}}");
        RepoConfig config = await _rig.ReadAsync() ?? throw new InvalidOperationException("no config");
        FilesBacklog adapter = Assert.IsType<FilesBacklog>(Backlog.For(config));

        Assert.Empty(adapter.ReadLabels());
        string id = await adapter.FileAsync(new BacklogFinding("backlog", "T", "b"));
        Assert.StartsWith("# Task: [backlog] T\n", BacklogScene.ReadTask(adapter.Root, id), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_map_file_is_not_a_task_folder_and_a_filing_leaves_it_as_it_isAsync()
    {
        FilesBacklog adapter = await AdapterAsync();
        const string text = """{"schema": 1, "labels": {"minor": "m"}}""";
        BacklogScene.WriteLabels(adapter.Root, text);

        string id = await adapter.FileAsync(new BacklogFinding("minor", "T", "b"));

        Assert.Equal(text, await File.ReadAllTextAsync(Path.Combine(adapter.Root, FilesBacklog.LabelsFile), TestContext.Current.CancellationToken));
        Assert.Equal([id], BacklogScene.TaskFolders(adapter.Root));
    }

    // ---- malformed: the chosen behaviour is to refuse, naming the file and the key

    public static TheoryData<string, string> Malformed { get; } = new()
    {
        { """{"schema": 1, "labels": {"minor": "a",}}""", "not valid strict JSON" },
        { "{\"schema\": 1, // no\n \"labels\": {}}", "not valid strict JSON" },
        { """{"schema": 1, "labels": {"minor": "a", "minor": "b"}}""", "not valid strict JSON" },
        { """{"schema": 1, "labels": {"minor": "a"}""", "not valid strict JSON" },
        { string.Empty, "not valid strict JSON" },
        { "not json", "not valid strict JSON" },
        { "[1]", "the document must be a JSON object" },
        { """{"labels": {"minor": "a"}}""", "schema is required and must be the number 1" },
        { """{"schema": 2, "labels": {"minor": "a"}}""", "schema is required and must be the number 1" },
        { """{"schema": "1", "labels": {"minor": "a"}}""", "schema is required and must be the number 1" },
        { """{"schema": 1, "labels": {"minor": "a"}, "extra": 1}""", "unknown key extra" },
        { """{"schema": 1}""", "labels must be an object of class to label" },
        { """{"schema": 1, "labels": []}""", "labels must be an object" },
        { """{"schema": 1, "labels": "minor"}""", "labels must be an object" },
        { """{"schema": 1, "labels": {"minor": ""}}""", "labels.minor must be a non-empty string" },
        { """{"schema": 1, "labels": {"minor": 7}}""", "labels.minor must be a non-empty string" },
        { """{"schema": 1, "labels": {"minor": null}}""", "labels.minor must be a non-empty string" },
        { """{"schema": 1, "labels": {"minor": ["a"]}}""", "labels.minor must be a non-empty string" },
        { """{"schema": 1, "labels": {"minor": "a\nb"}}""", "labels.minor must be a non-empty string" },
        { """{"schema": 1, "labels": {"a b": "x"}}""", "is \"a b\", which is not a triage class" },
        { """{"schema": 1, "labels": {"": "x"}}""", "which is not a triage class" },
        { """{"schema": 1, "labels": {"a/b": "x"}}""", "which is not a triage class" },
    };

    [Theory]
    [MemberData(nameof(Malformed))]
    public async Task A_malformed_map_refuses_with_exit_2_naming_the_file_and_filing_nothingAsync(string text, string fragment)
    {
        FilesBacklog adapter = await AdapterAsync();
        BacklogScene.WriteLabels(adapter.Root, text);

        LaunchException read = Assert.Throws<LaunchException>(() => adapter.ReadLabels());
        LaunchException filing = await Assert.ThrowsAsync<LaunchException>(async () => await adapter.FileAsync(new BacklogFinding("minor", "T", "b")));

        Assert.Contains(fragment, read.Message, StringComparison.Ordinal);
        Assert.Contains(Path.Combine(adapter.Root, FilesBacklog.LabelsFile), read.Message, StringComparison.Ordinal);
        Assert.Equal(read.Message, filing.Message);
        BacklogScene.AssertExit2(read);
        BacklogScene.AssertExit2(filing);
        Assert.Empty(BacklogScene.TaskFolders(adapter.Root));
    }

    [Fact]
    public async Task A_map_over_the_entry_limit_refuses_with_exit_2Async()
    {
        FilesBacklog adapter = await AdapterAsync();
        string entries = Entries(33);
        BacklogScene.WriteLabels(adapter.Root, "{\"schema\": 1, \"labels\": {" + entries + "}}");

        LaunchException ex = Assert.Throws<LaunchException>(() => adapter.ReadLabels());

        Assert.Contains("holds 33 entries, over 32", ex.Message, StringComparison.Ordinal);
        BacklogScene.AssertExit2(ex);
    }

    [Fact]
    public async Task A_map_at_the_entry_limit_is_readAsync()
    {
        FilesBacklog adapter = await AdapterAsync();
        string entries = Entries(32);
        BacklogScene.WriteLabels(adapter.Root, "{\"schema\": 1, \"labels\": {" + entries + "}}");

        Assert.Equal(32, adapter.ReadLabels().Count);
    }

    private static string Entries(int count) =>
        string.Join(", ", Enumerable.Range(0, count).Select(i => "\"c" + i.ToString(CultureInfo.InvariantCulture) + "\": \"l" + i.ToString(CultureInfo.InvariantCulture) + "\""));

    [Fact]
    public async Task A_class_name_over_the_length_limit_refuses_and_one_at_it_is_readAsync()
    {
        FilesBacklog adapter = await AdapterAsync();
        BacklogScene.WriteLabels(adapter.Root, "{\"schema\": 1, \"labels\": {\"" + new string('a', 64) + "\": \"x\"}}");
        _ = Assert.Single(adapter.ReadLabels());

        BacklogScene.WriteLabels(adapter.Root, "{\"schema\": 1, \"labels\": {\"" + new string('a', 65) + "\": \"x\"}}");
        LaunchException ex = Assert.Throws<LaunchException>(() => adapter.ReadLabels());

        Assert.Contains("which is not a triage class", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_map_over_the_file_size_limit_refuses_with_exit_2Async()
    {
        FilesBacklog adapter = await AdapterAsync();
        BacklogScene.WriteLabels(adapter.Root, """{"schema": 1, "labels": {}}""" + new string(' ', (int)ConfigShape.MaxBytes));

        LaunchException ex = Assert.Throws<LaunchException>(() => adapter.ReadLabels());

        Assert.Contains("larger than", ex.Message, StringComparison.Ordinal);
        BacklogScene.AssertExit2(ex);
    }

    [Fact]
    public async Task A_folder_or_a_link_where_the_map_belongs_refuses_and_is_not_read_throughAsync()
    {
        FilesBacklog adapter = await AdapterAsync();
        string map = Path.Combine(adapter.Root, FilesBacklog.LabelsFile);
        Fs.MakeDir(map);
        LaunchException folder = Assert.Throws<LaunchException>(() => adapter.ReadLabels());
        Assert.Contains("is not a regular file", folder.Message, StringComparison.Ordinal);
        Directory.Delete(map);

        string target = Path.Combine(_rig.Dirs.Create("lw-target"), "labels.json");
        await File.WriteAllTextAsync(target, """{"schema": 1, "labels": {"minor": "through-a-link"}}""", TestContext.Current.CancellationToken);
        Fs.FileLink(map, target);
        LaunchException link = Assert.Throws<LaunchException>(() => adapter.ReadLabels());

        Assert.Contains("is not a regular file", link.Message, StringComparison.Ordinal);
        BacklogScene.AssertExit2(link);
        Assert.Empty(BacklogScene.TaskFolders(adapter.Root));
    }

    [Fact]
    public async Task A_repaired_map_is_read_at_the_next_filingAsync()
    {
        FilesBacklog adapter = await AdapterAsync();
        BacklogScene.WriteLabels(adapter.Root, "broken");
        _ = await Assert.ThrowsAsync<LaunchException>(async () => await adapter.FileAsync(new BacklogFinding("minor", "T", "b")));

        BacklogScene.WriteLabels(adapter.Root, """{"schema": 1, "labels": {"minor": "fixed"}}""");
        string id = await adapter.FileAsync(new BacklogFinding("minor", "T", "b"));

        Assert.StartsWith("# Task: [fixed] T\n", BacklogScene.ReadTask(adapter.Root, id), StringComparison.Ordinal);
    }
}
