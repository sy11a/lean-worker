using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The unit seams of the ContinueFrom trust pack. #372: a value spelled as a run id (<see cref="ContinueFrom.RunIdForm"/>)
/// is looked up in the run index only, a folder of that name (<c>./&lt;run-id&gt;/</c>, <c>&lt;repo&gt;/&lt;run-id&gt;/</c>) is never
/// taken for it, and a bare run id is never read unpinned (RunFileText, MissingReport, ReportText, CopyReport). #373: the
/// workspace root of a pinned run is the workspace owning its runs root (fix round 1; the rule's own cases are
/// <see cref="ContinueRootTests"/>), accepted only when it holds the validated real path and the pin still holds
/// (<see cref="ContinueFrom.RootRefusal"/>, <see cref="ContinueFrom.WorkspaceRootAsync"/>). #374 n1: the value the
/// continue: and escalate: lines print (<see cref="ContinueFrom.ContinueValueAsync"/>). In the process-state collection:
/// some cases move the process's working directory (a relative path is resolved against it).
/// </summary>
[Collection("launcher-process-state")]
[UnsupportedOSPlatform("windows")]
public sealed class ContinueFromTrustTests : IDisposable
{
    private const string RunId = "20261201-120000-job";
    private const string ForgedTask = "the forged task";

    private static readonly DateTimeOffset _started = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly TempDirs _dirs = new();
    private readonly string _oldCwd = Directory.GetCurrentDirectory();

    public void Dispose()
    {
        Directory.SetCurrentDirectory(_oldCwd);
        _dirs.Dispose();
    }

    private static Func<string, string?> EnvOf(string state) =>
        name => name == StatusIndex.StateDirVariable ? state : null;

    private static void SkipUnlessLinux() => Assert.SkipUnless(OperatingSystem.IsLinux(), "the run dir is pinned on Linux only");

    internal static void Point(string state, string runDir, int round = 1)
    {
        string folder = StatusIndex.Folder(EnvOf(state))!;
        JsonObject pointer = StatusIndex.Pointer(_started, runDir, "chain-1", parentRun: null, ["claude-session:s1"],
            new JsonObject { ["pid"] = 41233, ["start_ticks"] = 7432110, ["boot_id"] = "b" });
        _ = StatusIndex.Write(folder, StatusIndex.FileName(_started, 41233, round), pointer);
    }

    /// <summary>
    /// A finished-looking run dir at <paramref name="parts"/>: status.json naming <paramref name="id"/>, a clean
    /// summary.json, task.md holding <paramref name="task"/> and a report.md.
    /// </summary>
    internal static string Forge(string id, string task, params string[] parts)
    {
        string dir = Path.Combine(parts);
        _ = Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, RunStatus.FileName), new JsonObject { ["run"] = new JsonObject { ["id"] = id } }.ToJsonString());
        File.WriteAllText(Path.Combine(dir, ContinueFrom.SummaryFile), """{"status":"success","generation":1}""");
        File.WriteAllText(Path.Combine(dir, ContinueFrom.TaskFile), task);
        File.WriteAllText(Path.Combine(dir, ContinueFrom.ReportFile), "a report");
        return dir;
    }

    /// <summary>
    /// A git repository with one commit at <c>&lt;parent&gt;/repo</c>.
    /// </summary>
    internal static async Task<string> NewRepoAsync(string parent)
    {
        string repo = Path.Combine(parent, "repo");
        _ = Directory.CreateDirectory(repo);
        await GitAsync(repo, "init", "-b", "main");
        await File.WriteAllTextAsync(Path.Combine(repo, "README.md"), "base\n", TestContext.Current.CancellationToken);
        await GitAsync(repo, "add", "--", "README.md");
        await GitAsync(repo, "-c", "user.name=T", "-c", "user.email=t@example.com", "-c", "commit.gpgsign=false", "commit", "-m", "base");
        // git answers real paths: so does this.
        return ResolvedPath.Of(repo);
    }

    private static async Task GitAsync(string dir, params string[] args)
    {
        Git.Result result = await Git.RunResultAsync(dir, args) ?? throw new InvalidOperationException("git did not run");
        Assert.True(result.ExitCode is 0, $"git {string.Join(' ', args)} failed: {result.Stderr}");
    }

    // ---- #372: RunIdForm, the spelling alone decides

    [Theory]
    [InlineData(RunId, RunId)]
    [InlineData("a.b_c-D9", "a.b_c-D9")]
    [InlineData("./" + RunId, null)]
    [InlineData(RunId + "/", null)]
    [InlineData("/abs/" + RunId, null)]
    [InlineData("a/b", null)]
    [InlineData(".", null)]
    [InlineData("..", null)]
    [InlineData("a b", null)]
    [InlineData("a:b", null)]
    [InlineData("run+1", null)]
    [InlineData("grüße", null)]
    [InlineData("", null)]
    public void RunIdForm_is_the_run_id_only_for_a_value_spelled_as_one_without_a_separator(string value, string? expected) =>
        Assert.Equal(expected, ContinueFrom.RunIdForm(value));

    [Fact]
    public void RunIdForm_takes_196_characters_and_not_197()
    {
        string longest = new('a', 196);

        Assert.Equal(longest, ContinueFrom.RunIdForm(longest));
        Assert.Null(ContinueFrom.RunIdForm(longest + "a"));
        Assert.Null(ContinueFrom.RunIdForm(new string('a', 195) + "/"));
    }

    /// <summary>
    /// A path form of the run id comes back from ResolveRun unchanged and unpinned, though the index holds an accepted
    /// pointer for the run id: the spelling decides, not the index.
    /// </summary>
    [Theory]
    [InlineData("./" + RunId)]
    [InlineData(RunId + "/")]
    public void A_path_spelling_of_a_run_id_is_a_path_and_the_index_is_not_used(string value)
    {
        string state = _dirs.Create("lw-cft-state");
        string root = _dirs.Create("lw-cft-root");
        Point(state, Forge(RunId, "indexed", root, "runs", RunId));

        ContinueFrom.ValidatedRun run = ContinueFrom.ResolveRun(value, EnvOf(state), [root]);

        Assert.Equal(value, run.Path);
        Assert.Null(run.Folder);
    }

    // ---- #372: a folder named like the run id is never taken for it

    /// <summary>
    /// A clean look-alike at <c>./&lt;run-id&gt;/</c> (the working directory outside git) or at <c>&lt;repo&gt;/&lt;run-id&gt;/</c>
    /// (the working directory a subfolder of the repository, where a relative path is retried against the git root).
    /// With a real run of that id in the index, the index's run dir comes back (pinned on Linux); without one, the
    /// #372 refusal, whole.
    /// </summary>
    [Theory]
    [InlineData("./<run-id>", true)]
    [InlineData("./<run-id>", false)]
    [InlineData("<repo>/<run-id>", true)]
    [InlineData("<repo>/<run-id>", false)]
    public async Task A_folder_named_like_the_run_id_is_never_taken_for_itAsync(string where, bool indexed)
    {
        string state = _dirs.Create("lw-cft-state");
        string root = _dirs.Create("lw-cft-root");
        string? real = indexed ? Forge(RunId, "the indexed task", root, "runs", RunId) : null;
        if (real is not null)
        {
            Point(state, real);
        }

        string cwd;
        string forged;
        if (where is "./<run-id>")
        {
            cwd = _dirs.Create("lw-cft-cwd");
            forged = Forge(RunId, ForgedTask, cwd, RunId);
        }
        else
        {
            string repo = await NewRepoAsync(_dirs.Create("lw-cft-repo"));
            cwd = Directory.CreateDirectory(Path.Combine(repo, "sub")).FullName;
            forged = Forge(RunId, ForgedTask, repo, RunId);
            // The retry against the git root would find it (what took it before #372).
            Assert.Equal(forged, await Workspace.ResolveRelativeAsync(RunId, cwd));
        }

        Directory.SetCurrentDirectory(cwd);

        if (real is null)
        {
            LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await ContinueFrom.ResolveGivenAsync(RunId, root, cwd, EnvOf(state)));
            Assert.Equal(ContinueFromTests.NotIndexed(RunId), ex.Message);
            return;
        }

        ContinueFrom.ValidatedRun run = await ContinueFrom.ResolveGivenAsync(RunId, root, cwd, EnvOf(state));

        Assert.Equal(real, run.Path);
        Assert.NotEqual(forged, run.Path, StringComparer.Ordinal);
        if (OperatingSystem.IsLinux())
        {
            _ = Assert.NotNull(run.Folder);
        }

        Assert.Equal("the indexed task", ContinueFrom.RunFileText(run.Path, run, ContinueFrom.TaskFile));
    }

    /// <summary>
    /// The same folder given as a path (<c>./&lt;run-id&gt;</c>, <c>&lt;run-id&gt;/</c>) is still a path, unpinned, beside an
    /// indexed run of that id; a relative path missing under the working directory is still retried against the git root.
    /// </summary>
    [Theory]
    [InlineData("./" + RunId, false)]
    [InlineData(RunId + "/", false)]
    [InlineData(RunId + "/", true)]
    public async Task A_run_id_given_as_a_path_is_still_taken_as_that_pathAsync(string value, bool fromSubfolder)
    {
        string state = _dirs.Create("lw-cft-state");
        string root = _dirs.Create("lw-cft-root");
        Point(state, Forge(RunId, "the indexed task", root, "runs", RunId));
        string repo = await NewRepoAsync(_dirs.Create("lw-cft-repo"));
        string folder = Forge(RunId, ForgedTask, repo, RunId);
        string cwd = fromSubfolder ? Directory.CreateDirectory(Path.Combine(repo, "sub")).FullName : repo;
        Directory.SetCurrentDirectory(cwd);

        ContinueFrom.ValidatedRun run = await ContinueFrom.ResolveGivenAsync(value, root, cwd, EnvOf(state));

        Assert.Equal(fromSubfolder ? Path.Combine(repo, value) : value, run.Path);
        Assert.Null(run.Folder);
        Assert.Equal(Path.GetFullPath(folder), Path.TrimEndingDirectorySeparator(Path.GetFullPath(run.Path)));
        Assert.Equal(ForgedTask, ContinueFrom.RunFileText(run.Path, pinned: null, ContinueFrom.TaskFile));
    }

    /// <summary>
    /// #372, defence in depth: a bare run id read with nothing pinned is refused before any read, though a readable
    /// folder of that name lies in the working directory; its path spelling still reads it.
    /// </summary>
    [Fact]
    public void A_bare_run_id_with_nothing_pinned_is_refused_by_every_read_before_reading()
    {
        string cwd = _dirs.Create("lw-cft-cwd");
        _ = Forge(RunId, ForgedTask, cwd, RunId);
        string inbox = Path.Combine(_dirs.Create("lw-cft-inbox"), "inbox", "job");
        Directory.SetCurrentDirectory(cwd);
        string refusal = ContinueFromTests.UnpinnedRead(RunId);

        Assert.Equal(refusal, Assert.Throws<LaunchException>(() => ContinueFrom.RunFileText(RunId, pinned: null, ContinueFrom.SummaryFile)).Message);
        Assert.Equal(refusal, Assert.Throws<LaunchException>(() => ContinueFrom.RunFileText(RunId, pinned: null, ContinueFrom.TaskFile)).Message);
        Assert.Equal(refusal, ContinueFrom.MissingReport(RunId, pinned: null));
        Assert.Equal(refusal, ContinueFrom.MissingReport(RunId));
        Assert.Equal(refusal, Assert.Throws<LaunchException>(() => ContinueFrom.ReportText(RunId, pinned: null)).Message);
        Assert.Equal(refusal, Assert.Throws<LaunchException>(() => ContinueFrom.CopyReport(RunId, inbox, pinned: null)).Message);
        Assert.False(Directory.Exists(inbox), "an inbox was made");

        Assert.Equal(ForgedTask, ContinueFrom.RunFileText("./" + RunId, pinned: null, ContinueFrom.TaskFile));
        Assert.Null(ContinueFrom.MissingReport("./" + RunId, pinned: null));
    }

    // ---- #373: the workspace root must hold the validated run dir, the pin checked again after git

    /// <summary>
    /// A run dir under <c>&lt;repo&gt;/.lean-worker/runs/</c>, pointed at by the index of a state folder of its own and
    /// resolved by run id (pinned on Linux).
    /// </summary>
    private async Task<(string Repo, ContinueFrom.ValidatedRun Run)> PinnedInRepoAsync()
    {
        string repo = await NewRepoAsync(_dirs.Create("lw-cft-repo"));
        string state = _dirs.Create("lw-cft-state");
        string root = Path.Combine(repo, ".lean-worker");
        Point(state, Forge(RunId, "the task", root, "runs", RunId));
        ContinueFrom.ValidatedRun run = ContinueFrom.ResolveRun(RunId, EnvOf(state), [root]);
        _ = Assert.NotNull(run.Folder);
        return (repo, run);
    }

    /// <summary>
    /// #373 fix round 1: the root no longer comes from git on the run dir's path, so the refusal names the workspace root
    /// that does not hold the run dir (ContinueFrom.RootRefusal).
    /// </summary>
    internal static string DoesNotHold(string runDir, string root)
    {
        return "--continue-from: the workspace root " + root + " does not hold the run dir " + runDir + " (a folder changed while it was checked)" +
               ContinueFromRunFilesLaunchTests.RootEnding;
    }

    [Fact]
    public async Task RootRefusal_accepts_the_runs_own_repository_and_no_rootAsync()
    {
        SkipUnlessLinux();
        (string repo, ContinueFrom.ValidatedRun run) = await PinnedInRepoAsync();

        Assert.Null(ContinueFrom.RootRefusal(run, repo));
        Assert.Null(ContinueFrom.RootRefusal(run, await RepoToken.RootAsync(run.Path)));
        Assert.Null(ContinueFrom.RootRefusal(run, run.Path));
        Assert.Null(ContinueFrom.RootRefusal(run, root: null));
    }

    [Theory]
    [InlineData("another repository")]
    [InlineData("a subfolder of its own repository beside the run dir")]
    public async Task RootRefusal_refuses_a_root_that_does_not_hold_the_validated_run_dirAsync(string which)
    {
        SkipUnlessLinux();
        (string repo, ContinueFrom.ValidatedRun run) = await PinnedInRepoAsync();
        string root = which is "another repository"
            ? await NewRepoAsync(_dirs.Create("lw-cft-foreign"))
            : Directory.CreateDirectory(Path.Combine(repo, ".lean-worker", "runs-other")).FullName;

        Assert.Equal(DoesNotHold(run.Path, root), ContinueFrom.RootRefusal(run, root));
    }

    /// <summary>
    /// The pin broken after the validation (the folder replaced by a look-alike naming the run, or by a link to the
    /// validated folder): refused after git, naming the run dir and why, under its own repository's root too.
    /// </summary>
    [Theory]
    [InlineData("a look-alike", "is not the folder that was validated")]
    [InlineData("a link to the validated folder", "is a symbolic link")]
    public async Task RootRefusal_refuses_a_run_dir_whose_pin_no_longer_holdsAsync(string replacedBy, string why)
    {
        SkipUnlessLinux();
        (string repo, ContinueFrom.ValidatedRun run) = await PinnedInRepoAsync();
        string away = run.Path + "-away";
        Directory.Move(run.Path, away);
        if (replacedBy is "a look-alike")
        {
            _ = Forge(RunId, ForgedTask, run.Path);
        }
        else
        {
            _ = Directory.CreateSymbolicLink(run.Path, away);
        }

        string? refusal = ContinueFrom.RootRefusal(run, repo);

        Assert.NotNull(refusal);
        Assert.StartsWith(ContinueFromRunFilesLaunchTests.AfterGit + run.Path + " ", refusal, StringComparison.Ordinal);
        Assert.Contains(why, refusal, StringComparison.Ordinal);
        Assert.EndsWith(ContinueFromRunFilesLaunchTests.RootEnding, refusal, StringComparison.Ordinal);
        Assert.Equal(refusal, ContinueFrom.RootRefusal(run, root: null));
        // #373 fix round 1: launched from its repository (the default runs root .lean-worker known from there), the run is
        // placed in that repository and the broken pin is the refusal, whole.
        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await ContinueFrom.WorkspaceRootAsync(run.Path, run, repo));
        Assert.Equal(refusal, ex.Message);
        // From a working directory that knows no runs root holding it, the run is not placed at all.
        string cwd = ResolvedPath.Of(_dirs.Create("lw-cft-cwd"));
        LaunchException unplaced = await Assert.ThrowsAsync<LaunchException>(async () => await ContinueFrom.WorkspaceRootAsync(run.Path, run, cwd));
        Assert.Equal(ContinueRootTests.Unplaced(run.Path, cwd), unplaced.Message);
    }

    /// <summary>
    /// #373 fix round 1: a pinned run in <c>&lt;repo&gt;/.lean-worker/runs/</c> continued from its repository is placed in
    /// that repository; given as a path from a working directory outside it (no known runs root holds it) git's root of
    /// the path is still taken; a pinned run under a runs root outside git, given as <c>--runs-root</c> from a working
    /// directory outside git, is placed in that working directory.
    /// </summary>
    [Fact]
    public async Task WorkspaceRootAsync_is_the_repository_of_a_pinned_run_and_the_cwd_outside_gitAsync()
    {
        SkipUnlessLinux();
        (string repo, ContinueFrom.ValidatedRun run) = await PinnedInRepoAsync();
        string cwd = ResolvedPath.Of(_dirs.Create("lw-cft-cwd"));

        Assert.Equal(await RepoToken.RootAsync(repo), await ContinueFrom.WorkspaceRootAsync(run.Path, run, repo));
        Assert.Equal(await RepoToken.RootAsync(repo), await ContinueFrom.WorkspaceRootAsync(run.Path, run, Directory.CreateDirectory(Path.Combine(repo, "sub")).FullName));
        Assert.Equal(await RepoToken.RootAsync(repo), await ContinueFrom.WorkspaceRootAsync(run.Path, pinned: null, cwd));

        string state = _dirs.Create("lw-cft-state");
        string root = _dirs.Create("lw-cft-root");
        Assert.Null(await RepoToken.RootAsync(root));
        Point(state, Forge(RunId, "the task", root, "runs", RunId));
        ContinueFrom.ValidatedRun outside = ContinueFrom.ResolveRun(RunId, EnvOf(state), [root]);
        _ = Assert.NotNull(outside.Folder);

        Assert.Equal(cwd, (await ContinueRoot.PlaceAsync(outside.Path, outside, root, cwd, EnvOf(state))).Root);
    }

    // ---- #374 n1: the value the continue: and escalate: lines print

    /// <summary>
    /// The run id when the index, looked up from the working directory with the runs root, resolves it to this very run
    /// dir; else the absolute path.
    /// </summary>
    [Theory]
    [InlineData("its own pointer", true)]
    [InlineData("its own pointer, given relative", true)]
    [InlineData("no state directory", false)]
    [InlineData("no pointer", false)]
    [InlineData("a pointer naming another run dir of that run id", false)]
    [InlineData("its own pointer and one naming another run dir", false)]
    [InlineData("its own pointer, its runs root unknown", false)]
    [InlineData("a run dir named as no run id", false)]
    public async Task ContinueValueAsync_is_the_run_id_only_when_the_index_resolves_it_to_this_run_dirAsync(string how, bool byId)
    {
        string state = _dirs.Create("lw-cft-state");
        string root = _dirs.Create("lw-cft-root");
        string cwd = _dirs.Create("lw-cft-cwd");
        string name = how is "a run dir named as no run id" ? "a run" : RunId;
        string runDir = Forge(name, "the task", root, "runs", name);
        string other = Forge(RunId, "another task", state, "runs", "repo@oc2", RunId);
        if (how is not ("no pointer" or "a pointer naming another run dir of that run id"))
        {
            Point(state, runDir, round: 1);
        }

        if (how is "a pointer naming another run dir of that run id" or "its own pointer and one naming another run dir")
        {
            Point(state, other, round: 2);
        }

        Func<string, string?> env = how is "no state directory" ? _ => null : EnvOf(state);
        string? runsRoot = how is "its own pointer, its runs root unknown" ? null : root;
        string given = runDir;
        if (how is "its own pointer, given relative")
        {
            Directory.SetCurrentDirectory(root);
            given = Path.Combine("runs", name);
        }

        string value = await ContinueFrom.ContinueValueAsync(given, runsRoot, cwd, env);

        Assert.Equal(byId ? RunId : Path.GetFullPath(runDir), value);
    }
}
