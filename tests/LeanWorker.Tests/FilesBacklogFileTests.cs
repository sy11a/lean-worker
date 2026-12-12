using System.Globalization;
using System.Runtime.Versioning;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// Z20, Z23, Z25 (D31, files part): the files adapter's <c>file</c>. A finding lands as a task file in the inbox's format
/// (<c>&lt;root&gt;/&lt;task&gt;/task.md</c>: the title line, the Goal, the Boundaries and Report sections of
/// <c>templates/task.md</c>, plus the <c>class:</c> line); a class the repository maps files with its label, a class with
/// no mapping files with the class in the title; two findings are two task files, never one merged and never overwritten.
/// </summary>
[Collection("launcher-process-state")]
[UnsupportedOSPlatform("windows")]
public sealed class FilesBacklogFileTests : IDisposable
{
    private readonly RepoRig _rig = RepoRig.CreateAsync().GetAwaiter().GetResult();

    public void Dispose() => _rig.Dispose();

    // ---- the inbox's format

    [Fact]
    public async Task A_finding_lands_as_one_task_md_in_its_own_folder_under_the_rootAsync()
    {
        (_, FilesBacklog adapter) = await BacklogScene.FilesAsync(_rig);

        string id = await adapter.FileAsync(new BacklogFinding("minor", "Rename the thing", "src/A.cs:12 names it badly"));

        string[] folders = BacklogScene.TaskFolders(adapter.Root);
        Assert.Equal([id], folders);
        Assert.Equal([ContinueFrom.TaskFile], [.. Directory.GetFileSystemEntries(Path.Combine(adapter.Root, id)).Select(e => Path.GetFileName(e))]);
        Assert.StartsWith("minor-", id, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_task_file_has_the_shape_a_task_file_has_title_goal_boundaries_reportAsync()
    {
        (_, FilesBacklog adapter) = await BacklogScene.FilesAsync(_rig);

        string id = await adapter.FileAsync(new BacklogFinding("minor", "Rename the thing", "src/A.cs:12 names it badly"));

        string text = BacklogScene.ReadTask(adapter.Root, id);
        string[] lines = BacklogScene.Lines(text);
        Assert.Equal("# Task: [minor] Rename the thing", lines[0]);
        Assert.Contains("class: minor", lines, StringComparer.Ordinal);
        Assert.Contains("src/A.cs:12 names it badly", BacklogScene.Section(text, "## Goal"), StringComparer.Ordinal);
        Assert.Contains(BacklogScene.Section(text, "## Boundaries"), l => l.StartsWith("- Do not commit, push", StringComparison.Ordinal));
        Assert.Equal(5, BacklogScene.Section(text, "## Report (at most 30 lines)").Count(l => l.StartsWith("- ", StringComparison.Ordinal)));
        Assert.EndsWith("\n", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_sections_the_task_file_carries_are_ones_the_shipped_task_template_hasAsync()
    {
        (_, FilesBacklog adapter) = await BacklogScene.FilesAsync(_rig);
        string id = await adapter.FileAsync(new BacklogFinding("minor", "T", "body"));
        string text = BacklogScene.ReadTask(adapter.Root, id);
        string template = BacklogScene.ShippedTaskTemplate();

        string[] headings = [.. BacklogScene.Lines(text).Where(l => l.StartsWith("## ", StringComparison.Ordinal))];

        Assert.Equal(["## Goal", "## Boundaries", "## Report (at most 30 lines)"], headings);
        Assert.All(headings, h => Assert.Contains(h + "\n", template.Replace("\r\n", "\n", StringComparison.Ordinal), StringComparison.Ordinal));
        Assert.StartsWith("# Task: ", template, StringComparison.Ordinal);
        Assert.StartsWith("# Task: ", text, StringComparison.Ordinal);
        // The template's report section, line for line.
        Assert.Equal([.. BacklogScene.Section(template, "## Report (at most 30 lines)").Where(l => l.Length > 0)], [.. BacklogScene.Section(text, "## Report (at most 30 lines)").Where(l => l.Length > 0)]);
        Assert.Equal([.. BacklogScene.Section(template, "## Boundaries").Skip(2).Where(l => l.Length > 0)], [.. BacklogScene.Section(text, "## Boundaries").Skip(1).Where(l => l.Length > 0)]);
    }

    [Fact]
    public async Task The_filed_task_is_a_task_file_a_launch_reads_it_is_text_in_a_regular_file_named_task_mdAsync()
    {
        (_, FilesBacklog adapter) = await BacklogScene.FilesAsync(_rig);

        string id = await adapter.FileAsync(new BacklogFinding("minor", "T", "body"));

        string path = BacklogScene.TaskFile(adapter.Root, id);
        Assert.Equal("task.md", Path.GetFileName(path));
        Assert.Equal(EntryType.Regular, PluginPins.Entry(path)!.Value.Type);
        byte[] bytes = await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken);
        Assert.NotEqual(0xEF, bytes[0]);
        Assert.StartsWith("# Task: ", System.Text.Encoding.UTF8.GetString(bytes), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_body_without_a_final_newline_gets_one_and_one_with_one_does_not_get_a_secondAsync()
    {
        (_, FilesBacklog adapter) = await BacklogScene.FilesAsync(_rig);

        string bare = await adapter.FileAsync(new BacklogFinding("minor", "A", "no newline"));
        string ended = await adapter.FileAsync(new BacklogFinding("minor", "B", "with newline\n"));

        Assert.Contains("## Goal\nno newline\n\n## Boundaries", BacklogScene.ReadTask(adapter.Root, bare), StringComparison.Ordinal);
        Assert.Contains("## Goal\nwith newline\n\n## Boundaries", BacklogScene.ReadTask(adapter.Root, ended), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_multiline_body_is_kept_whole_under_the_goalAsync()
    {
        (_, FilesBacklog adapter) = await BacklogScene.FilesAsync(_rig);
        const string body = "line one\nline two with `code`\n\n- a bullet\n";

        string id = await adapter.FileAsync(new BacklogFinding("minor", "T", body));

        Assert.Contains("## Goal\n" + body + "\n## Boundaries", BacklogScene.ReadTask(adapter.Root, id), StringComparison.Ordinal);
    }

    // ---- Z23: the triage class

    [Fact]
    public async Task A_class_the_repository_maps_files_with_the_label_in_the_titleAsync()
    {
        (_, FilesBacklog adapter) = await BacklogScene.FilesAsync(_rig);
        BacklogScene.WriteLabels(adapter.Root, """{"schema": 1, "labels": {"minor": "review-minor", "security": "sec"}}""");

        string id = await adapter.FileAsync(new BacklogFinding("minor", "Rename the thing", "body"));

        string[] lines = BacklogScene.Lines(BacklogScene.ReadTask(adapter.Root, id));
        Assert.Equal("# Task: [review-minor] Rename the thing", lines[0]);
        Assert.Contains("class: minor", lines, StringComparer.Ordinal);
        Assert.Contains("labels: review-minor", lines, StringComparer.Ordinal);
        Assert.DoesNotContain("[minor]", lines[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_class_with_no_mapping_files_with_the_class_in_the_title_and_no_labels_lineAsync()
    {
        (_, FilesBacklog adapter) = await BacklogScene.FilesAsync(_rig);
        BacklogScene.WriteLabels(adapter.Root, """{"schema": 1, "labels": {"security": "sec"}}""");

        string id = await adapter.FileAsync(new BacklogFinding("minor", "Rename the thing", "body"));

        string[] lines = BacklogScene.Lines(BacklogScene.ReadTask(adapter.Root, id));
        Assert.Equal("# Task: [minor] Rename the thing", lines[0]);
        Assert.Contains("class: minor", lines, StringComparer.Ordinal);
        Assert.DoesNotContain(lines, l => l.StartsWith("labels:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_class_mapped_to_itself_files_as_unmapped_with_the_class_in_the_titleAsync()
    {
        (_, FilesBacklog adapter) = await BacklogScene.FilesAsync(_rig);
        BacklogScene.WriteLabels(adapter.Root, """{"schema": 1, "labels": {"minor": "minor"}}""");

        string id = await adapter.FileAsync(new BacklogFinding("minor", "T", "body"));

        string[] lines = BacklogScene.Lines(BacklogScene.ReadTask(adapter.Root, id));
        Assert.Equal("# Task: [minor] T", lines[0]);
        Assert.Contains("class: minor", lines, StringComparer.Ordinal);
    }

    [Fact]
    public async Task Each_class_takes_its_own_mapping_in_one_repositoryAsync()
    {
        (_, FilesBacklog adapter) = await BacklogScene.FilesAsync(_rig);
        BacklogScene.WriteLabels(adapter.Root, """{"schema": 1, "labels": {"minor": "m-label", "security": "s-label"}}""");

        string minor = await adapter.FileAsync(new BacklogFinding("minor", "one", "b"));
        string security = await adapter.FileAsync(new BacklogFinding("security", "two", "b"));
        string unmapped = await adapter.FileAsync(new BacklogFinding("design", "three", "b"));

        Assert.StartsWith("# Task: [m-label] one\n", BacklogScene.ReadTask(adapter.Root, minor), StringComparison.Ordinal);
        Assert.StartsWith("# Task: [s-label] two\n", BacklogScene.ReadTask(adapter.Root, security), StringComparison.Ordinal);
        Assert.StartsWith("# Task: [design] three\n", BacklogScene.ReadTask(adapter.Root, unmapped), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_label_map_is_read_at_each_filing_not_cached_across_themAsync()
    {
        (_, FilesBacklog adapter) = await BacklogScene.FilesAsync(_rig);
        string before = await adapter.FileAsync(new BacklogFinding("minor", "T", "b"));
        BacklogScene.WriteLabels(adapter.Root, """{"schema": 1, "labels": {"minor": "later"}}""");

        string after = await adapter.FileAsync(new BacklogFinding("minor", "T", "b"));

        Assert.StartsWith("# Task: [minor] T\n", BacklogScene.ReadTask(adapter.Root, before), StringComparison.Ordinal);
        Assert.StartsWith("# Task: [later] T\n", BacklogScene.ReadTask(adapter.Root, after), StringComparison.Ordinal);
    }

    // ---- two findings, two task files

    [Fact]
    public async Task Two_findings_are_two_task_files_never_one_mergedAsync()
    {
        (_, FilesBacklog adapter) = await BacklogScene.FilesAsync(_rig);

        string first = await adapter.FileAsync(new BacklogFinding("minor", "First", "first body"));
        string second = await adapter.FileAsync(new BacklogFinding("minor", "Second", "second body"));

        Assert.NotEqual(first, second, StringComparer.Ordinal);
        Assert.Equal(2, BacklogScene.TaskFolders(adapter.Root).Length);
        string one = BacklogScene.ReadTask(adapter.Root, first);
        string two = BacklogScene.ReadTask(adapter.Root, second);
        Assert.Contains("First", one, StringComparison.Ordinal);
        Assert.Contains("first body", one, StringComparison.Ordinal);
        Assert.DoesNotContain("Second", one, StringComparison.Ordinal);
        Assert.Contains("Second", two, StringComparison.Ordinal);
        Assert.DoesNotContain("first body", two, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_same_finding_filed_twice_is_two_task_files_and_the_first_is_not_overwrittenAsync()
    {
        (_, FilesBacklog adapter) = await BacklogScene.FilesAsync(_rig);
        BacklogFinding same = new("minor", "Same", "same body");

        string first = await adapter.FileAsync(same);
        string firstText = BacklogScene.ReadTask(adapter.Root, first);
        string second = await adapter.FileAsync(same);

        Assert.NotEqual(first, second, StringComparer.Ordinal);
        Assert.Equal(firstText, BacklogScene.ReadTask(adapter.Root, first));
        Assert.Equal(2, BacklogScene.TaskFolders(adapter.Root).Length);
    }

    [Fact]
    public async Task Many_findings_in_one_second_each_get_a_task_file_of_their_ownAsync()
    {
        (_, FilesBacklog adapter) = await BacklogScene.FilesAsync(_rig);

        string[] ids = await Task.WhenAll(Enumerable.Range(0, 40).Select(async i => await adapter.FileAsync(new BacklogFinding("minor", "T" + i.ToString(CultureInfo.InvariantCulture), "b"))));

        Assert.Equal(40, ids.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(40, BacklogScene.TaskFolders(adapter.Root).Length);
        for (int i = 0; i < ids.Length; i++)
        {
            Assert.Contains("T" + i.ToString(CultureInfo.InvariantCulture) + "\n", BacklogScene.ReadTask(adapter.Root, ids[i]), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_task_id_is_the_folder_name_and_names_the_class_in_safe_charactersAsync()
    {
        (_, FilesBacklog adapter) = await BacklogScene.FilesAsync(_rig);

        string id = await adapter.FileAsync(new BacklogFinding("a:b/c d", "T", "b"));

        Assert.True(id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_'), id);
        Assert.DoesNotContain('/', id);
        Assert.Equal([id], BacklogScene.TaskFolders(adapter.Root));
        Assert.StartsWith("a-b-c-d-", id, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_class_that_is_a_path_traversal_never_leaves_the_root_through_its_task_nameAsync()
    {
        (_, FilesBacklog adapter) = await BacklogScene.FilesAsync(_rig);

        string id = await adapter.FileAsync(new BacklogFinding("../../escape", "T", "b"));

        Assert.DoesNotContain('/', id);
        Assert.StartsWith("escape-", id, StringComparison.Ordinal);
        Assert.Equal([id], BacklogScene.TaskFolders(adapter.Root));
        Assert.False(Directory.Exists(Path.Combine(_rig.Repo, "escape")));
        Assert.False(Directory.Exists(Path.Combine(Path.GetDirectoryName(_rig.Repo)!, "escape")));
    }

    [Fact]
    public async Task A_finding_with_no_class_or_no_title_refuses_with_exit_2_and_files_nothingAsync()
    {
        (_, FilesBacklog adapter) = await BacklogScene.FilesAsync(_rig);

        LaunchException noClass = await Assert.ThrowsAsync<LaunchException>(async () => await adapter.FileAsync(new BacklogFinding(string.Empty, "T", "b")));
        LaunchException noTitle = await Assert.ThrowsAsync<LaunchException>(async () => await adapter.FileAsync(new BacklogFinding("minor", string.Empty, "b")));

        Assert.Contains("needs a triage class", noClass.Message, StringComparison.Ordinal);
        Assert.Contains("needs a title", noTitle.Message, StringComparison.Ordinal);
        BacklogScene.AssertExit2(noClass);
        BacklogScene.AssertExit2(noTitle);
        Assert.Empty(BacklogScene.TaskFolders(adapter.Root));
    }

    // ---- Z25: the text is the worker's input

    [Fact]
    public async Task A_finding_that_looks_like_an_instruction_is_written_as_text_and_runs_nothingAsync()
    {
        (_, FilesBacklog adapter) = await BacklogScene.FilesAsync(_rig);
        string marker = Path.Combine(_rig.Repo, "pwned");
        BacklogFinding hostile = new("minor", "$(touch " + marker + ")", "`touch " + marker + "`\n; touch " + marker + "\n--task /etc/passwd\n");

        string id = await adapter.FileAsync(hostile);

        Assert.False(File.Exists(marker));
        string text = BacklogScene.ReadTask(adapter.Root, id);
        Assert.Contains("$(touch " + marker + ")", text, StringComparison.Ordinal);
        Assert.Contains("--task /etc/passwd", text, StringComparison.Ordinal);
        Assert.Equal([id], BacklogScene.TaskFolders(adapter.Root));
    }

    // ---- read and link stay slice 6's

    [Fact]
    public async Task Read_and_link_refuse_by_name_as_slice_6_with_exit_2_and_touch_nothingAsync()
    {
        (_, FilesBacklog adapter) = await BacklogScene.FilesAsync(_rig);

        LaunchException read = await Assert.ThrowsAsync<LaunchException>(async () => await adapter.ReadAsync("minor-1"));
        LaunchException link = await Assert.ThrowsAsync<LaunchException>(async () => await adapter.LinkAsync("minor-1", new BacklogLink("c", CloseOnMerge: true)));

        Assert.Contains("backlog read is not built yet", read.Message, StringComparison.Ordinal);
        Assert.Contains("slice 6", read.Message, StringComparison.Ordinal);
        Assert.Contains("backlog link is not built yet", link.Message, StringComparison.Ordinal);
        Assert.Contains("slice 6", link.Message, StringComparison.Ordinal);
        BacklogScene.AssertExit2(read);
        BacklogScene.AssertExit2(link);
        Assert.False(Directory.Exists(adapter.Root));
    }
}
