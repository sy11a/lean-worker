using System.Runtime.Versioning;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// Spec row Z70 (epic #326, slice 5, D36): a change's class is the union of the task's labels (mapped back through the files
/// backlog's <c>labels.json</c>, inverted), a <c>class:</c> line in the task file, and the run's paths against the effective
/// <c>review.classes</c> globs — any one source alone puts the class in. The operator's minimum classes cannot be <c>none</c> (the
/// repository's read refuses), and the operator's override fixes a repository's globs (the per-class lookup wins).
/// </summary>
[Collection("launcher-process-state")]
[UnsupportedOSPlatform("windows")]
public sealed class ReviewRowsZ70Tests : IDisposable
{
    private readonly RepoRig _rig = RepoRig.CreateAsync().GetAwaiter().GetResult();

    public void Dispose() => _rig.Dispose();

    private const string Classes = "\"review\": {\"classes\": {\"security\": [\"src/auth/**\"], \"docs\": [\"docs/**\", \"*.md\"]}}";

    private async Task<RepoConfig> FilesConfigAsync(string labels = """{"schema": 1, "labels": {"security": "sec", "docs": "documentation"}}""")
    {
        RepoConfig config = await _rig.HonouredAsync(BacklogScene.FilesSection("\"docs/backlog\"") + ", " + Classes);
        if (labels.Length > 0)
        {
            BacklogScene.WriteLabels(Path.Combine(_rig.Repo, "docs", "backlog"), labels);
        }

        return config;
    }

    // ---- any one source alone puts the class in

    [Fact]
    public async Task The_tasks_label_alone_puts_the_class_in_through_the_inverted_mapAsync()
    {
        RepoConfig config = await FilesConfigAsync();

        Assert.Equal(["security"], ReviewPolicy.RequiredClasses(config, "# Task\nlabels: sec\n", deltaPaths: []));
        Assert.Equal(["docs", "security"], ReviewPolicy.RequiredClasses(config, "labels: sec, documentation\n", deltaPaths: null));
    }

    [Fact]
    public async Task A_label_the_map_does_not_know_and_a_task_with_no_labels_line_put_nothing_inAsync()
    {
        RepoConfig config = await FilesConfigAsync();

        Assert.Empty(ReviewPolicy.RequiredClasses(config, "labels: nosuch\n", deltaPaths: []));
        Assert.Empty(ReviewPolicy.RequiredClasses(config, "# Task\n\nsec documentation\n", deltaPaths: []));
        Assert.Empty(ReviewPolicy.RequiredClasses(config, taskText: null, deltaPaths: []));
    }

    [Fact]
    public async Task A_class_name_is_not_a_label_the_map_inverts_it_not_the_other_wayAsync()
    {
        RepoConfig config = await FilesConfigAsync();

        // `security` is the class; the label is `sec`. A labels line naming the class's own name maps to nothing.
        Assert.Empty(ReviewPolicy.RequiredClasses(config, "labels: security\n", deltaPaths: []));
    }

    [Fact]
    public async Task A_labels_line_with_no_files_backlog_contributes_nothingAsync()
    {
        RepoConfig config = await _rig.HonouredAsync(Classes);

        Assert.Empty(ReviewPolicy.LabelMap(config));
        Assert.Empty(ReviewPolicy.RequiredClasses(config, "labels: sec\n", deltaPaths: []));
    }

    [Fact]
    public async Task A_class_line_alone_puts_the_class_in_with_or_without_a_mapAsync()
    {
        RepoConfig files = await FilesConfigAsync();
        RepoConfig plain = await _rig.HonouredAsync(Classes);

        Assert.Equal(["security"], ReviewPolicy.RequiredClasses(files, "class: security\n", deltaPaths: []));
        Assert.Equal(["security"], ReviewPolicy.RequiredClasses(plain, "# Task\nclass: security\n", deltaPaths: []));
        Assert.Equal(["a", "b"], ReviewPolicy.RequiredClasses(plain, "class: b, a\r\n", deltaPaths: []));
        // A token that is not a class name (a space, a slash) is not read as one.
        Assert.Empty(ReviewPolicy.RequiredClasses(plain, "class: not a class\nclass: a/b\n", deltaPaths: []));
    }

    [Fact]
    public async Task The_run_s_paths_alone_put_the_class_in_by_the_effective_globsAsync()
    {
        RepoConfig config = await _rig.HonouredAsync(Classes);

        Assert.Equal(["security"], ReviewPolicy.RequiredClasses(config, taskText: null, ["src/auth/login.cs", "README"]));
        Assert.Equal(["docs"], ReviewPolicy.RequiredClasses(config, taskText: null, ["docs/a/b.txt"]));
        Assert.Equal(["docs"], ReviewPolicy.RequiredClasses(config, taskText: null, ["CHANGELOG.md"]));
        Assert.Empty(ReviewPolicy.RequiredClasses(config, taskText: null, ["src/app/main.cs"]));
        Assert.Empty(ReviewPolicy.RequiredClasses(config, taskText: null, []));
    }

    [Fact]
    public async Task No_delta_is_no_paths_never_a_guessAsync()
    {
        RepoConfig config = await _rig.HonouredAsync(Classes);

        Assert.Empty(ReviewPolicy.RequiredClasses(config, taskText: null, deltaPaths: null));
    }

    [Fact]
    public async Task A_class_with_no_globs_is_required_by_the_task_sources_alone_never_by_pathsAsync()
    {
        RepoConfig config = await _rig.HonouredAsync("\"review\": {\"classes\": {\"perf\": []}}");

        Assert.Empty(ReviewPolicy.RequiredClasses(config, taskText: null, ["anything/at/all.cs"]));
        Assert.Equal(["perf"], ReviewPolicy.RequiredClasses(config, "class: perf\n", ["x"]));
    }

    // ---- the union

    [Fact]
    public async Task The_three_sources_are_one_union_each_class_once_in_name_orderAsync()
    {
        RepoConfig config = await FilesConfigAsync();

        IReadOnlyList<string> required = ReviewPolicy.RequiredClasses(config, "class: perf\nlabels: documentation\n", ["src/auth/x.cs"]);

        Assert.Equal(["docs", "perf", "security"], required);
    }

    [Fact]
    public async Task Two_sources_naming_the_same_class_do_not_repeat_itAsync()
    {
        RepoConfig config = await FilesConfigAsync();

        Assert.Equal(["security"], ReviewPolicy.RequiredClasses(config, "class: security\nlabels: sec\n", ["src/auth/x.cs"]));
    }

    // ---- an ambiguous label refuses

    [Fact]
    public async Task A_label_two_classes_map_refuses_naming_the_label_and_the_classes_and_the_union_is_not_guessedAsync()
    {
        RepoConfig config = await FilesConfigAsync("""{"schema": 1, "labels": {"security": "x", "docs": "x"}}""");

        LaunchException ex = Assert.Throws<LaunchException>(() => ReviewPolicy.LabelMap(config));
        Assert.Contains("maps two classes", ex.Message, StringComparison.Ordinal);
        Assert.Contains("\"x\"", ex.Message, StringComparison.Ordinal);
        Assert.Contains("docs", ex.Message, StringComparison.Ordinal);
        Assert.Contains("security", ex.Message, StringComparison.Ordinal);
        Assert.True(Program.IsLaunchFailure(ex));
        Assert.Equal(2, Program.ExitCodeOf(ex));
        LaunchException union = Assert.Throws<LaunchException>(() => ReviewPolicy.RequiredClasses(config, "labels: x\n", deltaPaths: []));
        Assert.Contains("maps two classes", union.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_map_that_does_not_read_refuses_rather_than_narrowing_the_union_silentlyAsync()
    {
        RepoConfig config = await FilesConfigAsync("""{"schema": 2, "labels": {}}""");

        _ = Assert.Throws<LaunchException>(() => ReviewPolicy.RequiredClasses(config, "labels: sec\n", deltaPaths: []));
    }

    [Fact]
    public async Task Distinct_labels_for_distinct_classes_are_not_ambiguousAsync()
    {
        RepoConfig config = await FilesConfigAsync();

        IReadOnlyDictionary<string, string> map = ReviewPolicy.LabelMap(config);

        Assert.Equal(2, map.Count);
        Assert.Equal("security", map["sec"]);
        Assert.Equal("docs", map["documentation"]);
    }

    // ---- the operator's minimum classes

    private const string Machine = "{\"review\": {\"classes\": {\"security\": [\"src/auth/**\"]}}}";

    [Fact]
    public async Task A_repository_answering_a_minimum_class_with_none_refuses_at_the_read_naming_the_classAsync()
    {
        await _rig.RegisterAsync(defaultsJson: Machine);
        _rig.WriteDoc("\"review\": {\"classes\": {\"security\": []}}");

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await _rig.ReadAsync());

        Assert.Contains("review.classes.security is none", ex.Message, StringComparison.Ordinal);
        Assert.Contains("minimum", ex.Message, StringComparison.Ordinal);
        Assert.True(Program.IsLaunchFailure(ex));
        Assert.Equal(2, Program.ExitCodeOf(ex));
    }

    [Fact]
    public async Task A_repository_may_add_globs_to_a_minimum_class_and_answer_other_classes_with_noneAsync()
    {
        await _rig.RegisterAsync(defaultsJson: Machine);

        RepoConfig config = await _rig.HonouredAsync("\"review\": {\"classes\": {\"security\": [\"lib/**\"], \"perf\": []}}");

        Assert.Equal(["security"], config.MinimumClasses());
        Assert.Equal(["lib/**"], config.ReviewClasses()["security"]);
        Assert.Empty(config.ReviewClasses()["perf"]);
    }

    [Fact]
    public async Task A_minimum_class_is_required_whatever_the_change_carriesAsync()
    {
        await _rig.RegisterAsync(defaultsJson: Machine);
        RepoConfig config = await _rig.HonouredAsync("\"worktree\": {\"default\": \"checkout\"}");

        Assert.Equal(["security"], ReviewPolicy.RequiredClasses(config, taskText: null, []));
        Assert.Equal(["security"], ReviewPolicy.RequiredClasses(config, taskText: null, deltaPaths: null));
        Assert.Equal(["perf", "security"], ReviewPolicy.RequiredClasses(config, "class: perf\n", ["src/app/main.cs"]));
    }

    [Fact]
    public async Task Without_an_operator_minimum_nothing_is_required_of_a_change_that_matches_nothingAsync()
    {
        RepoConfig config = await _rig.HonouredAsync(Classes);

        Assert.Empty(config.MinimumClasses());
        Assert.Empty(ReviewPolicy.RequiredClasses(config, taskText: null, ["src/other.cs"]));
    }

    // ---- the operator's override fixes a repository's globs

    [Fact]
    public async Task The_operators_override_fixes_the_globs_of_the_class_it_names_and_the_repository_keeps_the_restAsync()
    {
        await _rig.RegisterAsync(overrideJson: "{\"review\": {\"classes\": {\"security\": [\"crypto/**\"]}}}");

        RepoConfig config = await _rig.HonouredAsync(Classes);

        IReadOnlyDictionary<string, IReadOnlyList<string>> classes = config.ReviewClasses();
        Assert.Equal(["crypto/**"], classes["security"]);
        Assert.Equal(["docs/**", "*.md"], classes["docs"]);
        Assert.Contains("security", ReviewPolicy.RequiredClasses(config, taskText: null, ["crypto/a.cs"]), StringComparer.Ordinal);
    }

    [Fact]
    public async Task The_override_s_glob_replaces_the_repository_s_for_the_path_union_of_a_non_minimum_class_tooAsync()
    {
        // The machine defaults hold the class `docs`' globs; the override fixes them; the repository's own are not consulted.
        await _rig.RegisterAsync(overrideJson: "{\"review\": {\"classes\": {\"docs\": [\"manual/**\"]}}}");
        RepoConfig config = await _rig.HonouredAsync("\"review\": {\"classes\": {\"docs\": [\"docs/**\"]}}");

        Assert.Equal(["manual/**"], config.ReviewClasses()["docs"]);
        Assert.Equal(["docs"], ReviewPolicy.RequiredClasses(config, taskText: null, ["manual/x.md"]));
        // `docs` is the override's class, so it is required of every change; the repository's globs add nothing the override did not.
        Assert.Equal(["docs"], ReviewPolicy.RequiredClasses(config, taskText: null, ["docs/x.md"]));
    }

    [Fact]
    public async Task The_effective_classes_are_empty_without_any_tier_naming_oneAsync()
    {
        RepoConfig config = await _rig.HonouredAsync("\"worktree\": {\"default\": \"checkout\"}");

        Assert.Empty(config.ReviewClasses());
        Assert.Empty(config.MinimumClasses());
    }
}
