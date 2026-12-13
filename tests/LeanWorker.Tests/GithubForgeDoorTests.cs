using System.Reflection;
using System.Runtime.Versioning;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// Spec rows Z20, Z23, Z24, Z25 (epic #326, slice 6): the verbs' one door over a forge source — <c>backlog next|show|file|link</c>
/// reaches the github adapter through <see cref="Backlog.For"/>; a <c>--task &lt;file&gt;</c> launch does not pass it and is not
/// refused; the title, text and comment travel on stdin and never on an argv, the issue title is the launcher's own, the class
/// is the one argv word and is validated; the filing map files a mapped class with its label and an unmapped one with the
/// class in the title; the forge's coordinates come from the registry entry and every missing / ambiguous / target-less /
/// wrong-target config refuses (exit 2) before any write; the files path is untouched; the merge closure is the forge's act.
/// A script on PATH stands in for gh and logs every call.
/// </summary>
[Collection("launcher-process-state")]
[UnsupportedOSPlatform("windows")]
public sealed class GithubForgeDoorTests : IDisposable
{
    private static readonly string[] _nextArgs = ["backlog", "next"];

    private readonly ForgeScene _scene = ForgeScene.CreateAsync().GetAwaiter().GetResult();

    public void Dispose() => _scene.Dispose();

    private RepoRig Rig => _scene.Rig;

    private async Task<ForgeScene> ConfiguredAsync()
    {
        Rig.WriteDoc(ForgeScene.Section());
        await _scene.RegisterAsync(("repo", ForgeScene.Target));
        return _scene;
    }

    // ---- Z24: the coordinates come from the registry entry

    [Fact]
    public async Task A_registered_forge_resolves_to_the_adapter_with_the_entrys_target_the_label_map_and_the_real_ghAsync()
    {
        _ = await ConfiguredAsync();
        RepoConfig config = await Rig.ReadAsync() ?? throw new InvalidOperationException("no config");

        GithubForge forge = Assert.IsType<GithubForge>(Backlog.For(config));

        Assert.Equal(ForgeScene.Target, forge.Target);
        Assert.Equal(ResolvedPath.Of(_scene.GhPath), forge.Gh);
        KeyValuePair<string, string> only = Assert.Single(forge.Labels);
        Assert.Equal(("needs-decision", "needs-human"), (only.Key, only.Value));
        Assert.Equal(config.Root, forge.RepoRoot);
        Assert.Empty(_scene.Calls);
    }

    [Fact]
    public async Task Config_check_lists_a_registered_forge_source_as_honouredAsync()
    {
        _ = await ConfiguredAsync();
        await using StringWriter output = new();

        int code = await ConfigCommand.CheckAsync(["check", Rig.Repo], output);

        Assert.Equal(0, code);
        Assert.Contains("backlog.source = github  [tier repository] [class free] honoured", output.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("unregistered", "not built yet", "is of the registered class and is refused")]
    [InlineData("ambiguous", "ambiguous", "ambiguous")]
    [InlineData("targetless", "records no write target", "records no write target")]
    [InlineData("wrong-target", "approves other/place, not octo/widgets", "approves other/place, not octo/widgets")]
    public async Task A_registry_that_cannot_give_the_coordinates_refuses_with_exit_2_before_any_writeAsync(string scenario, string fragment, string doorFragment)
    {
        Rig.WriteDoc(ForgeScene.Section());
        switch (scenario)
        {
            case "ambiguous":
                {
                    await _scene.RegisterAsync(("one", ForgeScene.Target), ("two", ForgeScene.Target));
                    break;
                }

            case "targetless":
                {
                    await _scene.RegisterAsync(("repo", null));
                    break;
                }

            case "wrong-target":
                {
                    await _scene.RegisterAsync(("repo", "other/place"));
                    break;
                }
        }

        RepoConfig config = await Rig.ReadUncheckedAsync();
        LaunchException ex = Assert.Throws<LaunchException>(() => Backlog.For(config));
        BacklogScene.AssertExit2(ex);
        Assert.Contains(fragment, ex.Message, StringComparison.Ordinal);

        // Through the verbs' door: the same refusal, exit 2 on the error stream, and gh was never started.
        (int code, string output, string error) = await _scene.DoorAsync("file", ["needs-decision"], "A title\nA body\n");

        Assert.Equal(2, code);
        Assert.Equal(string.Empty, output);
        // (An unregistered repository is refused earlier still, at the config read: the key is of the registered class.)
        Assert.Contains(doorFragment, error, StringComparison.Ordinal);
        Assert.False(File.Exists(_scene.Log));
    }

    [Fact]
    public async Task The_target_of_the_config_decides_nothing_on_its_own_a_config_naming_another_repository_refuses_every_verbAsync()
    {
        Rig.WriteDoc(ForgeScene.Section("evil/elsewhere"));
        await _scene.RegisterAsync(("repo", ForgeScene.Target));

        foreach ((string verb, string[] args, string stdin) in new (string, string[], string)[]
        {
            ("file", ["minor"], "T\nB"), ("link", ["7"], "comment"), ("link", ["7", "--close-on-merge"], string.Empty), ("show", ["7"], string.Empty), ("next", [], string.Empty),
        })
        {
            (int code, _, string error) = await _scene.DoorAsync(verb, args, stdin);

            Assert.Equal(2, code);
            Assert.Contains("approves octo/widgets, not evil/elsewhere", error, StringComparison.Ordinal);
        }

        Assert.False(File.Exists(_scene.Log));
    }

    [Fact]
    public async Task A_config_with_no_repository_for_the_github_provider_refuses_at_readAsync()
    {
        Rig.WriteDoc("\"backlog\": {\"provider\": \"github\"}");

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await Rig.ReadAsync());

        Assert.Contains("backlog.repository", ex.Message, StringComparison.Ordinal);
        BacklogScene.AssertExit2(ex);
    }

    [Fact]
    public async Task A_missing_gh_refuses_with_exit_2_and_the_wake_s_wordingAsync()
    {
        using ForgeScene bare = ForgeScene.Over(Rig, withGh: false);
        Rig.WriteDoc(ForgeScene.Section());
        await bare.RegisterAsync(("repo", ForgeScene.Target));
        RepoConfig config = await Rig.ReadAsync() ?? throw new InvalidOperationException("no config");

        LaunchException ex = Assert.Throws<LaunchException>(() => Backlog.For(config));
        (int code, _, string error) = await bare.DoorAsync("next", []);

        BacklogScene.AssertExit2(ex);
        Assert.Contains("no gh on PATH's absolute entries", ex.Message, StringComparison.Ordinal);
        Assert.Equal(2, code);
        Assert.Contains("no gh on PATH", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_gh_that_only_lives_inside_the_repository_is_refused_as_missingAsync()
    {
        using ForgeScene inRepo = ForgeScene.WithGhInTheRepository(Rig);
        Rig.WriteDoc(ForgeScene.Section());
        await inRepo.RegisterAsync(("repo", ForgeScene.Target));

        (int code, _, string error) = await inRepo.DoorAsync("file", ["minor"], "T\nB");

        Assert.Equal(2, code);
        Assert.Contains("no gh on PATH", error, StringComparison.Ordinal);
        Assert.False(File.Exists(inRepo.Log));
        Assert.True(File.Exists(Path.Combine(Rig.Repo, "tools-bin", "gh")));
    }

    [Fact]
    public async Task The_files_root_path_is_untouched_by_the_forge_rules_no_registry_no_gh_neededAsync()
    {
        using ForgeScene bare = ForgeScene.Over(Rig, withGh: false);
        Rig.WriteDoc(BacklogScene.FilesSection("\"" + BacklogScene.Root + "\""));
        // An ambiguous, target-less registry would refuse a forge; a files root does not look at it.
        await bare.RegisterAsync(("one", null), ("two", "other/place"));

        (int code, string output, string error) = await bare.DoorAsync("file", ["minor"], "A files task\nits body\n");

        Assert.Equal(0, code);
        Assert.Equal(string.Empty, error);
        Assert.StartsWith("backlog file: filed ", output, StringComparison.Ordinal);
        _ = Assert.Single(BacklogScene.TaskFolders(BacklogScene.AbsoluteRoot(Rig)));
        Assert.False(File.Exists(bare.Log));
        _ = Assert.IsType<FilesBacklog>(Backlog.For(await Rig.ReadAsync() ?? throw new InvalidOperationException("no config")));
    }

    // ---- Z20: the door

    [Fact]
    public async Task Program_dispatches_backlog_to_the_door_and_next_reads_the_forgeAsync()
    {
        ForgeScene scene = await ConfiguredAsync();
        scene.Answer("issue list", ForgeStub.List((9, "nine"), (3, "three")));
        Directory.SetCurrentDirectory(Rig.Repo);
        MethodInfo main = typeof(Program).GetMethod("Main", BindingFlags.NonPublic | BindingFlags.Static) ?? throw new InvalidOperationException("no Main");
        TextWriter oldOut = Console.Out;
        await using StringWriter output = new();
        try
        {
            Console.SetOut(output);
            int code = await (Task<int>)main.Invoke(null, [_nextArgs])!;

            Assert.Equal(0, code);
        }
        finally
        {
            Console.SetOut(oldOut);
        }

        Assert.Equal("backlog next: 3 three\n", output.ToString().Replace("\r\n", "\n", StringComparison.Ordinal));
        Assert.Equal(["issue list"], scene.Keys);
    }

    [Fact]
    public async Task Next_prints_the_smallest_open_task_or_none_and_takes_no_argumentAsync()
    {
        ForgeScene scene = await ConfiguredAsync();
        scene.Answer("issue list", ForgeStub.List((9, "nine"), (3, "three")));

        (int code, string output, _) = await scene.DoorAsync("next", []);
        scene.Answer("issue list", "[]");
        (int none, string noneOut, _) = await scene.DoorAsync("next", []);
        (int extra, _, string extraErr) = await scene.DoorAsync("next", ["3"]);

        Assert.Equal((0, "backlog next: 3 three"), (code, output.Trim()));
        Assert.Equal((0, "backlog next: none"), (none, noneOut.Trim()));
        Assert.Equal(2, extra);
        Assert.Contains("takes no arguments", extraErr, StringComparison.Ordinal);
        Assert.Equal(2, scene.Keys.Length);
    }

    [Fact]
    public async Task Show_prints_the_task_text_from_the_one_view_callAsync()
    {
        ForgeScene scene = await ConfiguredAsync();
        scene.Answer("issue view", ForgeStub.Issue(7, "Fix", "The body.\nclass: needs-decision\n", "needs-human"));

        (int code, string output, string error) = await scene.DoorAsync("show", ["#7"]);

        Assert.Equal(0, code);
        Assert.Equal(string.Empty, error);
        Assert.Equal("backlog show: 7\nThe body.\nclass: needs-decision\n\n", output.Replace("\r\n", "\n", StringComparison.Ordinal));
        Assert.Equal(["issue", "view", "7", "--repo", ForgeScene.Target, "--json", "number,title,body,labels"], Assert.Single(scene.Calls));
    }

    [Theory]
    [InlineData("7;touch /tmp/x")]
    [InlineData("$(id)")]
    [InlineData("abc")]
    [InlineData("--repo")]
    public async Task Show_of_a_name_that_is_not_an_issue_number_refuses_and_calls_nothingAsync(string id)
    {
        ForgeScene scene = await ConfiguredAsync();

        (int code, _, string error) = await scene.DoorAsync("show", [id]);
        (int none, _, _) = await scene.DoorAsync("show", []);
        (int two, _, _) = await scene.DoorAsync("show", ["1", "2"]);

        Assert.Equal((2, 2, 2), (code, none, two));
        Assert.Contains("is not a forge task id", error, StringComparison.Ordinal);
        Assert.False(File.Exists(scene.Log));
    }

    [Fact]
    public async Task A_forge_that_answers_non_zero_ends_the_verb_with_exit_2_and_a_one_line_reasonAsync()
    {
        ForgeScene scene = await ConfiguredAsync();
        scene.Answer("issue view", string.Empty, exit: 1, stderr: "gh: Could not resolve to an issue\nmore");

        (int code, string output, string error) = await scene.DoorAsync("show", ["7"]);

        Assert.Equal(2, code);
        Assert.Equal(string.Empty, output);
        Assert.Contains("Could not resolve to an issue", error, StringComparison.Ordinal);
        Assert.DoesNotContain("more", error, StringComparison.Ordinal);
        Assert.StartsWith("lean-worker show:", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_unknown_verb_a_missing_config_and_a_missing_backlog_section_each_refuse_with_exit_2Async()
    {
        (int unknown, _, string unknownErr) = await _scene.DoorAsync("frobnicate", []);
        (int noFile, _, string noFileErr) = await _scene.DoorAsync("next", []);
        Rig.WriteDoc("\"worktree\": {\"default\": \"task\"}");
        (int noSection, _, string noSectionErr) = await _scene.DoorAsync("next", []);

        Assert.Equal((2, 2, 2), (unknown, noFile, noSection));
        Assert.Contains("unknown backlog verb \"frobnicate\"", unknownErr, StringComparison.Ordinal);
        Assert.Contains("config.json", noFileErr, StringComparison.Ordinal);
        Assert.Contains("has no backlog section", noSectionErr, StringComparison.Ordinal);
        Assert.False(File.Exists(_scene.Log));
    }

    [Fact]
    public async Task A_task_launch_does_not_pass_the_door_and_is_not_refusedAsync()
    {
        ForgeScene scene = await ConfiguredAsync();
        string taskFile = Path.Combine(Rig.Repo, "task-file.md");
        await File.WriteAllTextAsync(taskFile, "do nothing", TestContext.Current.CancellationToken);

        Options parsed = Options.Parse(["--task", taskFile]);
        (int code, _) = await Rig.LaunchAsync();

        Assert.Equal(taskFile, parsed.TaskFile);
        Assert.Equal(0, code);
        // Neither the parse nor the launch of a repository that names a forge source reached the forge.
        Assert.False(File.Exists(scene.Log));
        LaunchException verb = Assert.Throws<LaunchException>(() => Options.Parse(["backlog", "next"]));
        Assert.Contains("unknown option 'backlog'", verb.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_launch_of_an_unregistered_forge_repository_is_refused_at_the_config_read_not_by_the_door_and_gh_is_never_startedAsync()
    {
        Rig.WriteDoc(ForgeScene.Section());

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await Rig.LaunchAsync());

        Assert.Contains("is of the registered class and is refused", ex.Message, StringComparison.Ordinal);
        BacklogScene.AssertExit2(ex);
        Assert.False(File.Exists(_scene.Log));
    }

    // ---- Z23, Z25: file

    [Fact]
    public async Task A_mapped_class_files_with_its_label_the_title_is_the_launchers_and_the_text_goes_over_stdinAsync()
    {
        ForgeScene scene = await ConfiguredAsync();
        scene.Answer("issue create", "https://github.com/octo/widgets/issues/42\n");

        (int code, string output, string error) = await scene.DoorAsync("file", ["needs-decision"], "Pick a store for the cache\nWe need to choose.\nSecond line.\n");

        Assert.Equal(0, code);
        Assert.Equal(string.Empty, error);
        Assert.Equal("backlog file: filed 42", output.Trim());
        Assert.Equal(["issue", "create", "--repo", ForgeScene.Target, "--title", "[needs-human] task", "--body-file", "-"], Assert.Single(scene.Calls));
        string body = Assert.Single(scene.Stdins("issue create"));
        Assert.StartsWith("Pick a store for the cache\n\nWe need to choose.\nSecond line.\n", body, StringComparison.Ordinal);
        Assert.EndsWith("\nclass: needs-decision\nlabels: needs-human\n", body.TrimEnd('\n') + "\n", StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_unmapped_class_files_with_the_class_in_the_title_and_the_body_carries_the_class_lineAsync()
    {
        ForgeScene scene = await ConfiguredAsync();
        scene.Answer("issue create", "7");

        (int code, string output, _) = await scene.DoorAsync("file", ["minor"], "A typo\nIn the readme.\n");

        Assert.Equal(0, code);
        Assert.Equal("backlog file: filed 7", output.Trim());
        Assert.Equal("[minor] task", Assert.Single(scene.Calls)[5]);
        string body = Assert.Single(scene.Stdins("issue create"));
        Assert.Contains("class: minor", body, StringComparison.Ordinal);
        Assert.DoesNotContain("labels:", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_title_only_stdin_files_with_an_empty_body_text_and_hostile_text_runs_nothingAsync()
    {
        ForgeScene scene = await ConfiguredAsync();
        scene.Answer("issue create", "8");
        string marker = Path.Combine(Rig.Home, "pwned");
        string hostile = $"$(touch {marker}) `touch {marker}`; touch {marker} --repo evil/repo";

        (int bare, _, _) = await scene.DoorAsync("file", ["minor"], "Only a title");
        (int code, _, _) = await scene.DoorAsync("file", ["minor"], hostile + "\n" + hostile + "\n");

        Assert.Equal((0, 0), (bare, code));
        Assert.False(File.Exists(marker));
        Assert.All(scene.Calls, argv =>
        {
            Assert.Equal("[minor] task", argv[5]);
            Assert.DoesNotContain(argv, w => w.Contains("touch", StringComparison.Ordinal) || w.Contains("evil", StringComparison.Ordinal));
        });
        Assert.Contains(hostile, scene.Stdins("issue create")[1], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("a b")]
    [InlineData("x;y")]
    [InlineData("$(id)")]
    [InlineData("é")]
    [InlineData("a/b")]
    [InlineData("A-class-name-that-runs-far-too-long-for-the-sixty-four-character-bound-x")]
    [InlineData("")]
    public async Task A_class_that_is_not_one_plain_word_refuses_before_any_callAsync(string cls)
    {
        ForgeScene scene = await ConfiguredAsync();

        (int code, _, string error) = await scene.DoorAsync("file", [cls], "Title\nBody\n");

        Assert.Equal(2, code);
        Assert.Contains("is not a triage class", error, StringComparison.Ordinal);
        Assert.False(File.Exists(scene.Log));
    }

    [Theory]
    [InlineData("class-1.x_y:z")]
    [InlineData("Minor")]
    [InlineData("--repo")]
    public async Task A_class_of_the_allowed_characters_is_the_one_argv_word_the_titles_tag_carriesAsync(string cls)
    {
        ForgeScene scene = await ConfiguredAsync();
        scene.Answer("issue create", "5");

        (int code, _, _) = await scene.DoorAsync("file", [cls], "T\nB");

        Assert.Equal(0, code);
        Assert.Equal($"[{cls}] task", Assert.Single(scene.Calls)[5]);
    }

    [Fact]
    public async Task File_with_no_class_extra_arguments_an_empty_stdin_or_a_blank_title_refuses_and_calls_nothingAsync()
    {
        ForgeScene scene = await ConfiguredAsync();

        (int none, _, string noneErr) = await scene.DoorAsync("file", [], "T\nB");
        (int extra, _, string extraErr) = await scene.DoorAsync("file", ["minor", "A title on the command line"], "T\nB");
        (int empty, _, string emptyErr) = await scene.DoorAsync("file", ["minor"], string.Empty);
        (int blank, _, _) = await scene.DoorAsync("file", ["minor"], "   \nbody\n");

        Assert.Equal((2, 2, 2, 2), (none, extra, empty, blank));
        Assert.Contains("no task text on a command line", noneErr, StringComparison.Ordinal);
        Assert.Contains("no task text on a command line", extraErr, StringComparison.Ordinal);
        Assert.Contains("title is stdin's first line", emptyErr, StringComparison.Ordinal);
        Assert.False(File.Exists(scene.Log));
    }

    [Fact]
    public async Task A_forge_that_will_not_file_ends_the_verb_with_exit_2_and_nothing_filedAsync()
    {
        ForgeScene scene = await ConfiguredAsync();
        scene.Answer("issue create", "https://github.com/octo/widgets/issues/9", exit: 1, stderr: "gh: rate limited");

        (int code, string output, string error) = await scene.DoorAsync("file", ["minor"], "T\nB");

        Assert.Equal(2, code);
        Assert.Equal(string.Empty, output);
        Assert.Contains("rate limited", error, StringComparison.Ordinal);
    }

    // ---- the merge closure, through the door

    [Fact]
    public async Task Link_with_a_merged_state_comments_over_stdin_then_the_forge_closes_the_task_on_the_current_branchAsync()
    {
        ForgeScene scene = await ConfiguredAsync();
        scene.Answer("pr view", ForgeStub.State("MERGED"));

        (int code, string output, string error) = await scene.DoorAsync("link", ["7", "--close-on-merge"], "Shipped in the PR $(touch x)\n");

        Assert.Equal(0, code);
        Assert.Equal(string.Empty, error);
        Assert.Equal("backlog link: commented, closed on merge of main", output.Trim());
        Assert.Equal(["issue comment", "pr view", "issue close"], scene.Keys);
        Assert.Equal(["issue", "comment", "7", "--repo", ForgeScene.Target, "--body-file", "-"], scene.Calls[0]);
        Assert.Equal("Shipped in the PR $(touch x)", Assert.Single(scene.Stdins("issue comment")).Trim('\n'));
        Assert.Equal(["pr", "view", "main", "--repo", ForgeScene.Target, "--json", "state"], scene.Calls[1]);
        Assert.Equal(["issue", "close", "7", "--repo", ForgeScene.Target], scene.Calls[2]);
    }

    [Fact]
    public async Task Link_with_a_state_that_is_not_merged_keeps_the_comment_says_so_and_does_not_close_with_exit_0Async()
    {
        ForgeScene scene = await ConfiguredAsync();
        scene.Answer("pr view", ForgeStub.State("OPEN"));

        (int code, string output, _) = await scene.DoorAsync("link", ["7", "--close-on-merge"], "in review");

        Assert.Equal(0, code);
        Assert.Equal("backlog link: commented, not closed (merge state OPEN; the forge closes when it merges)", output.Trim());
        Assert.Equal(["issue comment", "pr view"], scene.Keys);
    }

    [Theory]
    [InlineData(1, "")]
    [InlineData(0, "not json")]
    [InlineData(0, "{}")]
    public async Task Link_with_an_unreadable_merge_state_refuses_with_exit_2_and_never_closesAsync(int exit, string stdout)
    {
        ForgeScene scene = await ConfiguredAsync();
        scene.Answer("pr view", stdout, exit: exit, stderr: "no pull requests found for branch");

        (int code, string output, string error) = await scene.DoorAsync("link", ["7", "--close-on-merge"], "c");

        Assert.Equal(2, code);
        Assert.Equal(string.Empty, output);
        Assert.Contains("merge state", error, StringComparison.Ordinal);
        Assert.DoesNotContain(scene.Keys, k => k is "issue close");
    }

    [Fact]
    public async Task Link_with_a_comment_alone_posts_it_and_reads_no_merge_stateAsync()
    {
        ForgeScene scene = await ConfiguredAsync();

        (int code, string output, _) = await scene.DoorAsync("link", ["#7"], "just a note");

        Assert.Equal(0, code);
        Assert.Equal("backlog link: commented", output.Trim());
        Assert.Equal(["issue comment"], scene.Keys);
    }

    [Fact]
    public async Task Link_with_nothing_to_do_an_unknown_flag_or_a_bad_task_refuses_and_calls_nothingAsync()
    {
        ForgeScene scene = await ConfiguredAsync();

        (int nothing, _, string nothingErr) = await scene.DoorAsync("link", ["7"], string.Empty);
        (int flag, _, string flagErr) = await scene.DoorAsync("link", ["7", "--close-now"], "c");
        (int bad, _, string badErr) = await scene.DoorAsync("link", ["7;x", "--close-on-merge"], "c");

        Assert.Equal((2, 2, 2), (nothing, flag, bad));
        Assert.Contains("needs a comment on stdin or the closing on merge", nothingErr, StringComparison.Ordinal);
        Assert.Contains("unexpected argument '--close-now'", flagErr, StringComparison.Ordinal);
        Assert.Contains("is not a forge task id", badErr, StringComparison.Ordinal);
        Assert.False(File.Exists(scene.Log));
    }

    // ---- the seam law (Z20) holds with the forge in

    [Fact]
    public void No_method_outside_the_seam_and_the_forge_takes_or_returns_an_adapter_and_the_forge_has_no_path_of_its_own()
    {
        Type[] allowed = [typeof(Backlog), typeof(FilesBacklog), typeof(IBacklog), typeof(GithubForge)];
        MethodInfo[] callers = [.. typeof(Program).Assembly.GetTypes()
            .Where(t => !allowed.Contains(t) && !allowed.Contains(t.DeclaringType))
            .SelectMany(t => t.GetMethods(BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            .Where(m => m.GetParameters().Any(p => p.ParameterType == typeof(IBacklog) || p.ParameterType == typeof(GithubForge)) || m.ReturnType == typeof(IBacklog) || m.ReturnType == typeof(GithubForge)),];

        Assert.Empty(callers);
    }
}
