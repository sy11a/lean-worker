using System.Runtime.Versioning;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// #373 fix round 1, the root rule through its seams (<see cref="ContinueRoot.PlaceAsync"/>, <see cref="ContinueRoot.Check"/>,
/// <see cref="ContinueFrom.RunsRootOwnersAsync"/>, <see cref="Options.ContinueFromWorkspaceAsync"/>): a continued run's
/// workspace root is the workspace owning the runs root it lies in (the launcher's own workspace for the given runs root
/// and the state directory, the worktree for a worktree's <c>.lean-worker</c>), never git on the run dir's path; a git
/// marker (a non-empty <c>.git</c> folder, a <c>.git</c> file or link, a <c>HEAD</c>, a <c>commondir</c>) from just below
/// that root (or below the runs root's parent, the state directory) down to the run dir is refused, exit 2, naming it;
/// an empty <c>.git</c> folder is none; an index-resolved run in no known runs root is refused; a run dir given as a path
/// elsewhere still takes git's root of its path; an unknown git verdict (of the cwd, of such a path) is refused; a marker
/// planted after the scan is refused by the re-check of a later round, which keeps round 1's resolution and root. The
/// root and marker rules need no pin and run off Linux too, but no seam lets a test say "not Linux"
/// (<see cref="GitPlaces"/> and <see cref="ContinueFrom.RootRefusal"/> ask <see cref="OperatingSystem.IsLinux"/> directly).
/// </summary>
[Collection("launcher-process-state")]
[UnsupportedOSPlatform("windows")]
public sealed class ContinueRootTests : IDisposable
{
    private const string RunId = "20261201-120000-job";

    private readonly TempDirs _dirs = new();
    private readonly string _oldCwd = Directory.GetCurrentDirectory();

    public void Dispose()
    {
        Directory.SetCurrentDirectory(_oldCwd);
        _dirs.Dispose();
    }

    private static Func<string, string?> EnvOf(string state) =>
        name => name == StatusIndex.StateDirVariable ? state : null;

    // ---- the refusals, whole ----

    internal static string MarkerRefusal(string runDir, string root, string floor, string marker)
    {
        return "--continue-from: the run dir " + runDir + " (workspace root " + root + ") has a git marker on its path below " + floor + ": " + marker +
               " (#373: git would take that folder for a repository); look at it, remove it, and launch again";
    }

    internal static string Unplaced(string runDir, string cwd)
    {
        return "--continue-from: the run dir " + runDir + " lies in no runs root known from " + cwd + " and in no track folder of the state directory any more" +
               ContinueFromRunFilesLaunchTests.RootEnding;
    }

    internal static string UnknownVerdict(string what, string path)
    {
        return "--continue-from: git could not tell whether " + what + " " + path + " lies in a repository (#243: git failing is not outside git), " +
               "so the continued run's workspace root is unknown; look at its git markers and launch again";
    }

    internal static string Moved(string runDir, string now) => "--continue-from: the run dir " + runDir + " now resolves to " + now + ContinueFromRunFilesLaunchTests.RootEnding;

    // ---- fixtures ----

    /// <summary>
    /// Plants a git marker of <paramref name="kind"/> in <paramref name="folder"/>; returns the path the refusal names
    /// (the first marker <see cref="GitPlaces.Entries"/> lists there: <c>.git</c>, then <c>HEAD</c>), null for the empty
    /// <c>.git</c> folder, which is no marker.
    /// </summary>
    internal static string? Plant(string folder, string kind)
    {
        string dotGit = Path.Combine(folder, ".git");
        string head = Path.Combine(folder, "HEAD");
        string commondir = Path.Combine(folder, "commondir");
        if (kind is "a .git folder")
        {
            _ = Directory.CreateDirectory(Path.Combine(dotGit, "objects"));
            File.WriteAllText(Path.Combine(dotGit, "HEAD"), "ref: refs/heads/main\n");
            return dotGit;
        }

        if (kind is "a .git file")
        {
            File.WriteAllText(dotGit, "gitdir: /nonexistent-lw-cr/.git\n");
            return dotGit;
        }

        if (kind is "a dangling .git link")
        {
            _ = File.CreateSymbolicLink(dotGit, "/nonexistent-lw-cr/.git");
            return dotGit;
        }

        if (kind is "an empty .git folder")
        {
            _ = Directory.CreateDirectory(dotGit);
            return null;
        }

        if (kind is not ("HEAD and commondir" or "HEAD" or "commondir"))
        {
            throw new ArgumentException("no such plant: " + kind, nameof(kind));
        }

        if (kind is not "commondir")
        {
            File.WriteAllText(head, "ref: refs/heads/main\n");
        }

        if (kind is not "HEAD")
        {
            File.WriteAllText(commondir, "..\n");
        }

        return kind is "commondir" ? commondir : head;
    }

    /// <summary>
    /// The folder of <paramref name="place"/> for the run dir <paramref name="runDir"/> in <c>&lt;runsRoot&gt;/runs/</c>.
    /// </summary>
    internal static string PlaceOf(string place, string runsRoot, string runDir)
    {
        return place switch
        {
            "the run dir" => runDir,
            "runs/" => Path.Combine(runsRoot, "runs"),
            ".lean-worker/" => runsRoot,
            _ => throw new ArgumentException("no such place: " + place, nameof(place)),
        };
    }

    private static async Task GitAsync(string dir, params string[] args)
    {
        Git.Result result = await Git.RunResultAsync(dir, args) ?? throw new InvalidOperationException("git did not run");
        Assert.True(result.ExitCode is 0, $"git {string.Join(' ', args)} failed: {result.Stderr}");
    }

    /// <summary>
    /// A run dir at <c>&lt;runsRoot&gt;/runs/&lt;RunId&gt;</c>, pointed at by the index of <paramref name="state"/> and resolved
    /// by run id from <paramref name="known"/> (pinned on Linux).
    /// </summary>
    private static ContinueFrom.ValidatedRun Indexed(string runsRoot, string state, params string[] known)
    {
        string runDir = ContinueFromTrustTests.Forge(RunId, "the task", runsRoot, "runs", RunId);
        ContinueFromTrustTests.Point(state, runDir);
        ContinueFrom.ValidatedRun run = ContinueFrom.ResolveRun(RunId, EnvOf(state), known.Length is 0 ? [runsRoot] : known);
        Assert.Equal(runDir, run.Path);
        return run;
    }

    private async Task<(string Repo, string RunsRoot, string State, ContinueFrom.ValidatedRun Run)> InRepoAsync()
    {
        string repo = await ContinueFromTrustTests.NewRepoAsync(_dirs.Create("lw-cr-repo"));
        string runsRoot = Path.Combine(repo, ".lean-worker");
        string state = _dirs.Create("lw-cr-state");
        return (repo, runsRoot, state, Indexed(runsRoot, state));
    }

    // ---- the given runs root inside the launcher's workspace ----

    /// <summary>
    /// A pinned run in <c>&lt;repo&gt;/.lean-worker/runs/</c> continued from the repository: a marker in the run dir, in
    /// <c>runs/</c> or in <c>.lean-worker/</c> is refused, naming it, the floor the repository's root.
    /// </summary>
    [Theory]
    [InlineData("the run dir", "a .git folder")]
    [InlineData("the run dir", "a .git file")]
    [InlineData("the run dir", "a dangling .git link")]
    [InlineData("the run dir", "HEAD and commondir")]
    [InlineData("the run dir", "HEAD")]
    [InlineData("the run dir", "commondir")]
    [InlineData("runs/", "a .git folder")]
    [InlineData("runs/", "a .git file")]
    [InlineData("runs/", "a dangling .git link")]
    [InlineData("runs/", "HEAD and commondir")]
    [InlineData(".lean-worker/", "a .git folder")]
    [InlineData(".lean-worker/", "a .git file")]
    [InlineData(".lean-worker/", "a dangling .git link")]
    [InlineData(".lean-worker/", "HEAD and commondir")]
    [InlineData(".lean-worker/", "HEAD")]
    [InlineData(".lean-worker/", "commondir")]
    public async Task A_git_marker_between_the_repository_and_the_run_dir_is_refused_naming_itAsync(string place, string kind)
    {
        (string repo, string runsRoot, string state, ContinueFrom.ValidatedRun run) = await InRepoAsync();
        string marker = Plant(PlaceOf(place, runsRoot, run.Path), kind)!;

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await ContinueRoot.PlaceAsync(run.Path, run, runsRoot: null, repo, EnvOf(state)));

        Assert.Equal(MarkerRefusal(run.Path, repo, repo, marker), ex.Message);
    }

    /// <summary>
    /// An empty <c>.git</c> folder (what the v2 sandbox's mask leaves) in any of those places is no marker: the run is
    /// placed in the repository.
    /// </summary>
    [Theory]
    [InlineData("the run dir")]
    [InlineData("runs/")]
    [InlineData(".lean-worker/")]
    public async Task An_empty_dot_git_folder_on_the_path_is_acceptedAsync(string place)
    {
        (string repo, string runsRoot, string state, ContinueFrom.ValidatedRun run) = await InRepoAsync();
        Assert.Null(Plant(PlaceOf(place, runsRoot, run.Path), "an empty .git folder"));

        ContinueRoot.Placed placed = await ContinueRoot.PlaceAsync(run.Path, run, runsRoot: null, repo, EnvOf(state));

        Assert.Equal(new ContinueRoot.Placed(repo, run.Path, repo), placed);
    }

    /// <summary>
    /// From the repository's root or a subfolder, with the default runs root or the absolute one: the repository's root.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task A_run_in_the_repositorys_runs_root_is_placed_in_its_root_from_the_root_and_from_a_subfolderAsync(bool fromSubfolder, bool absoluteRunsRoot)
    {
        (string repo, string runsRoot, string state, ContinueFrom.ValidatedRun run) = await InRepoAsync();
        string cwd = fromSubfolder ? Directory.CreateDirectory(Path.Combine(repo, "sub")).FullName : repo;

        ContinueRoot.Placed placed = await ContinueRoot.PlaceAsync(run.Path, run, absoluteRunsRoot ? runsRoot : null, cwd, EnvOf(state));

        Assert.Equal(new ContinueRoot.Placed(repo, run.Path, repo), placed);
    }

    // ---- another worktree ----

    /// <summary>
    /// A run under a linked worktree's <c>.lean-worker/runs/</c>, continued from the main checkout with no runs root
    /// given: the root is that worktree (not the main checkout, not git on the run dir's path); a marker below it is
    /// refused with the worktree as the floor (its own <c>.git</c> file lies in the floor and is no refusal).
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData("the run dir")]
    [InlineData("runs/")]
    [InlineData(".lean-worker/")]
    public async Task A_run_of_another_worktree_is_placed_in_that_worktree_and_a_marker_below_it_is_refusedAsync(string? place)
    {
        string repo = await ContinueFromTrustTests.NewRepoAsync(_dirs.Create("lw-cr-repo"));
        string wt = Path.Combine(_dirs.Create("lw-cr-wt"), "wt");
        await GitAsync(repo, "worktree", "add", "-b", "lw-cr-wt", wt);
        wt = ResolvedPath.Of(wt);
        string wtRoot = Path.Combine(wt, ".lean-worker");
        string state = _dirs.Create("lw-cr-state");
        ContinueFrom.ValidatedRun run = Indexed(wtRoot, state);
        string? marker = place is null ? null : Plant(PlaceOf(place, wtRoot, run.Path), "a .git folder");

        if (marker is null)
        {
            Assert.Equal(new ContinueRoot.Placed(wt, run.Path, wt), await ContinueRoot.PlaceAsync(run.Path, run, runsRoot: null, repo, EnvOf(state)));
            return;
        }

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await ContinueRoot.PlaceAsync(run.Path, run, runsRoot: null, repo, EnvOf(state)));
        Assert.Equal(MarkerRefusal(run.Path, wt, wt, marker), ex.Message);
    }

    // ---- a v2 run under the state directory ----

    /// <summary>
    /// A v2 run (<c>&lt;state&gt;/runs/&lt;track&gt;/&lt;id&gt;</c>): the root is the launcher's workspace (the cwd's repository,
    /// or the cwd outside git); a marker in <c>&lt;state&gt;/runs</c>, the track folder or the run dir is refused with the
    /// state directory as the floor; the empty <c>.git</c> folder of the v2 sandbox's mask is accepted.
    /// </summary>
    [Theory]
    [InlineData(true, null, null)]
    [InlineData(false, null, null)]
    [InlineData(true, "<state>/runs", "a .git folder")]
    [InlineData(true, "the track folder", "a .git file")]
    [InlineData(true, "the run dir", "HEAD and commondir")]
    [InlineData(false, "the track folder", "a .git folder")]
    [InlineData(true, "the run dir", "an empty .git folder")]
    [InlineData(true, "the track folder", "an empty .git folder")]
    public async Task A_v2_run_is_placed_in_the_launchers_workspace_and_a_marker_under_the_state_directory_is_refusedAsync(bool cwdInRepo, string? place, string? kind)
    {
        string cwd = cwdInRepo ? await ContinueFromTrustTests.NewRepoAsync(_dirs.Create("lw-cr-repo")) : ResolvedPath.Of(_dirs.Create("lw-cr-cwd"));
        string state = ResolvedPath.Of(_dirs.Create("lw-cr-state"));
        string index = StatusIndex.Folder(EnvOf(state))!;
        string track = Path.Combine(index, "repo@oc2");
        string runDir = ContinueFromTrustTests.Forge(RunId, "the task", track, RunId);
        ContinueFromTrustTests.Point(state, runDir);
        ContinueFrom.ValidatedRun run = ContinueFrom.ResolveRun(RunId, EnvOf(state), [Path.Combine(cwd, ".lean-worker")]);
        Assert.Equal(runDir, run.Path);
        string? folder = place switch
        {
            "<state>/runs" => index,
            "the track folder" => track,
            "the run dir" => runDir,
            _ => null,
        };
        string? marker = folder is null ? null : Plant(folder, kind!);

        if (marker is null)
        {
            Assert.Equal(new ContinueRoot.Placed(cwd, runDir, state), await ContinueRoot.PlaceAsync(runDir, run, runsRoot: null, cwd, EnvOf(state)));
            return;
        }

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await ContinueRoot.PlaceAsync(runDir, run, runsRoot: null, cwd, EnvOf(state)));
        Assert.Equal(MarkerRefusal(runDir, cwd, state, marker), ex.Message);
    }

    // ---- an absolute --runs-root outside the cwd's repository ----

    /// <summary>
    /// A run under an absolute <c>--runs-root</c> R outside the cwd's repository: the root is the cwd's workspace (its
    /// repository, or the cwd outside git), not R's repository; R does not lie under it, so the markers that refuse are
    /// those in R, <c>R/runs</c> and the run dir (the floor R's parent).
    /// </summary>
    [Theory]
    [InlineData(true, null)]
    [InlineData(false, null)]
    [InlineData(true, ".lean-worker/")]
    [InlineData(true, "runs/")]
    [InlineData(true, "the run dir")]
    [InlineData(false, ".lean-worker/")]
    public async Task A_run_under_an_absolute_runs_root_outside_the_cwds_repository_is_placed_in_the_cwds_workspaceAsync(bool cwdInRepo, string? place)
    {
        string cwd = cwdInRepo ? await ContinueFromTrustTests.NewRepoAsync(_dirs.Create("lw-cr-repo")) : ResolvedPath.Of(_dirs.Create("lw-cr-cwd"));
        // R lies in a repository of its own: git on the run dir's path would have answered that one.
        string other = await ContinueFromTrustTests.NewRepoAsync(_dirs.Create("lw-cr-other"));
        string runsRoot = Path.Combine(other, "R");
        string state = _dirs.Create("lw-cr-state");
        ContinueFrom.ValidatedRun run = Indexed(runsRoot, state);
        string? marker = place is null ? null : Plant(PlaceOf(place, runsRoot, run.Path), "a .git file");

        if (marker is null)
        {
            Assert.Equal(new ContinueRoot.Placed(cwd, run.Path, other), await ContinueRoot.PlaceAsync(run.Path, run, runsRoot, cwd, EnvOf(state)));
            return;
        }

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await ContinueRoot.PlaceAsync(run.Path, run, runsRoot, cwd, EnvOf(state)));
        Assert.Equal(MarkerRefusal(run.Path, cwd, other, marker), ex.Message);
    }

    // ---- a run the index resolved, in no known runs root ----

    /// <summary>
    /// A run dir the index resolved (validated under its own runs root) but placed from a cwd and a runs root that know
    /// neither that runs root nor a track folder holding it: exit 2, whole.
    /// </summary>
    [Fact]
    public async Task An_index_resolved_run_dir_in_no_known_runs_root_is_refusedAsync()
    {
        string repo = await ContinueFromTrustTests.NewRepoAsync(_dirs.Create("lw-cr-repo"));
        string state = _dirs.Create("lw-cr-state");
        ContinueFrom.ValidatedRun run = Indexed(ResolvedPath.Of(_dirs.Create("lw-cr-root")), state);
        string otherRoot = _dirs.Create("lw-cr-root2");

        LaunchException given = await Assert.ThrowsAsync<LaunchException>(async () => await ContinueRoot.PlaceAsync(run.Path, run, otherRoot, repo, EnvOf(state)));
        LaunchException byDefault = await Assert.ThrowsAsync<LaunchException>(async () => await ContinueRoot.PlaceAsync(run.Path, run, runsRoot: null, repo, EnvOf(state)));

        Assert.Equal(Unplaced(run.Path, repo), given.Message);
        Assert.Equal(Unplaced(run.Path, repo), byDefault.Message);
    }

    // ---- a run dir given as a path ----

    /// <summary>
    /// A run dir given as a path (nothing pinned): in a known runs root the same rule (the repository, a marker
    /// refused); elsewhere git's root of its path as before (another repository; the launcher's workspace outside git);
    /// under a <c>.git</c> file git cannot follow, the unknown verdict refused.
    /// </summary>
    [Theory]
    [InlineData("in the runs root")]
    [InlineData("in the runs root, a .git folder in runs/")]
    [InlineData("in another repository")]
    [InlineData("outside git")]
    [InlineData("under a broken gitdir: file")]
    public async Task A_run_dir_given_as_a_path_keeps_its_rule_and_an_unknown_verdict_is_refusedAsync(string row)
    {
        string repo = await ContinueFromTrustTests.NewRepoAsync(_dirs.Create("lw-cr-repo"));
        string state = _dirs.Create("lw-cr-state");
        string runDir;
        string expectedRoot = repo;
        string? floor = null;
        if (row.StartsWith("in the runs root", StringComparison.Ordinal))
        {
            runDir = ContinueFromTrustTests.Forge(RunId, "the task", repo, ".lean-worker", "runs", RunId);
            floor = repo;
        }
        else if (row is "in another repository")
        {
            expectedRoot = await ContinueFromTrustTests.NewRepoAsync(_dirs.Create("lw-cr-other"));
            runDir = ContinueFromTrustTests.Forge(RunId, "the task", expectedRoot, "sub", RunId);
        }
        else if (row is "outside git")
        {
            runDir = ContinueFromTrustTests.Forge(RunId, "the task", ResolvedPath.Of(_dirs.Create("lw-cr-plain")), RunId);
            Assert.Null(await RepoToken.RootAsync(runDir));
        }
        else
        {
            string broken = ResolvedPath.Of(_dirs.Create("lw-cr-broken"));
            _ = Plant(broken, "a .git file");
            runDir = ContinueFromTrustTests.Forge(RunId, "the task", broken, "sub", RunId);
        }

        if (row is "under a broken gitdir: file")
        {
            LaunchException unknown = await Assert.ThrowsAsync<LaunchException>(async () => await ContinueRoot.PlaceAsync(runDir, pinned: null, runsRoot: null, repo, EnvOf(state)));
            Assert.Equal(UnknownVerdict("the run dir", runDir), unknown.Message);
            return;
        }

        if (row is "in the runs root, a .git folder in runs/")
        {
            string marker = Plant(Path.GetDirectoryName(runDir)!, "a .git folder")!;
            LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await ContinueRoot.PlaceAsync(runDir, pinned: null, runsRoot: null, repo, EnvOf(state)));
            Assert.Equal(MarkerRefusal(runDir, repo, repo, marker), ex.Message);
            return;
        }

        Assert.Equal(new ContinueRoot.Placed(expectedRoot, runDir, floor), await ContinueRoot.PlaceAsync(runDir, pinned: null, runsRoot: null, repo, EnvOf(state)));
    }

    // ---- the cwd's verdict unknown ----

    /// <summary>
    /// The launcher's working directory under a <c>.git</c> file git cannot follow, or holding a <c>HEAD</c> (a bare-style
    /// repository): git's verdict on it is unknown, so the workspace root is: exit 2, whole, before the run is placed.
    /// </summary>
    [Theory]
    [InlineData("a .git file")]
    [InlineData("HEAD")]
    public async Task The_cwds_unknown_git_verdict_is_refusedAsync(string kind)
    {
        string state = _dirs.Create("lw-cr-state");
        ContinueFrom.ValidatedRun run = Indexed(ResolvedPath.Of(_dirs.Create("lw-cr-root")), state);
        string cwd = ResolvedPath.Of(_dirs.Create("lw-cr-cwd"));
        _ = Plant(cwd, kind);

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await ContinueRoot.PlaceAsync(run.Path, run, Path.GetDirectoryName(Path.GetDirectoryName(run.Path)), cwd, EnvOf(state)));

        Assert.Equal(UnknownVerdict("the launcher's working directory", cwd), ex.Message);
    }

    // ---- the re-check ----

    /// <summary>
    /// A marker planted after the scan (between <see cref="ContinueRoot.PlaceAsync"/> and the re-check a later gate round
    /// runs, <see cref="ContinueRoot.Check"/>) is refused by the re-check; with nothing changed the re-check returns the
    /// same placing. A run dir given as a path that resolves elsewhere by the re-check is refused as moved.
    /// </summary>
    [Fact]
    public async Task A_marker_planted_after_the_scan_is_refused_by_the_recheck_and_a_moved_path_tooAsync()
    {
        (string repo, string runsRoot, string state, ContinueFrom.ValidatedRun run) = await InRepoAsync();
        ContinueRoot.Placed placed = await ContinueRoot.PlaceAsync(run.Path, run, runsRoot: null, repo, EnvOf(state));
        Assert.Same(placed, ContinueRoot.Check(run.Path, run, placed));

        string marker = Plant(Path.Combine(runsRoot, "runs"), "a .git file")!;

        Assert.Equal(MarkerRefusal(run.Path, repo, repo, marker), Assert.Throws<LaunchException>(() => ContinueRoot.Check(run.Path, run, placed)).Message);

        File.Delete(marker);
        string given = ContinueFromTrustTests.Forge(RunId, "the task", repo, "given", RunId);
        ContinueRoot.Placed byPath = await ContinueRoot.PlaceAsync(given, pinned: null, runsRoot: null, repo, EnvOf(state));
        Assert.Equal(new ContinueRoot.Placed(repo, given, Floor: null), byPath);
        string elsewhere = ContinueFromTrustTests.Forge(RunId, "another task", ResolvedPath.Of(_dirs.Create("lw-cr-else")), RunId);
        Directory.Delete(given, recursive: true);
        _ = Directory.CreateSymbolicLink(given, elsewhere);

        Assert.Equal(Moved(given, elsewhere), Assert.Throws<LaunchException>(() => ContinueRoot.Check(given, pinned: null, byPath)).Message);
    }

    /// <summary>
    /// MAJOR 2 through the options a gate chain shares: round 1 resolves the run id (pinned) and places the run; a later
    /// round keeps the very same validated run though the index no longer resolves the run id, keeps round 1's root
    /// though it runs from another repository, and refuses a marker planted since.
    /// </summary>
    [Fact]
    public async Task A_later_round_keeps_round_ones_validated_run_and_root_and_checks_the_markers_againAsync()
    {
        (string repo, string runsRoot, string state, ContinueFrom.ValidatedRun indexed) = await InRepoAsync();
        string other = await ContinueFromTrustTests.NewRepoAsync(_dirs.Create("lw-cr-other"));
        using StateDirScope scope = new(state);
        Options o = new() { ContinueFrom = RunId, RunsRoot = runsRoot };

        await o.ResolveContinueFromRunAsync(repo);
        ContinueFrom.ValidatedRun first = Assert.IsType<ContinueFrom.ValidatedRun>(o.ContinueFromRun);
        Assert.Equal(indexed.Path, first.Path);
        Assert.Equal(repo, await o.ContinueFromWorkspaceAsync(repo));

        foreach (string pointer in scope.Pointers())
        {
            File.Delete(Path.Combine(scope.Index, pointer));
        }

        await o.ResolveContinueFromRunAsync(other);
        Assert.Same(first, o.ContinueFromRun);
        Assert.Equal(indexed.Path, o.ContinueFrom);
        Assert.Equal(repo, await o.ContinueFromWorkspaceAsync(other));

        string marker = Plant(indexed.Path, "a .git folder")!;
        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await o.ContinueFromWorkspaceAsync(other));
        Assert.Equal(MarkerRefusal(indexed.Path, repo, repo, marker), ex.Message);
    }

    // ---- RunsRootOwnersAsync ----

    /// <summary>
    /// The runs roots known from the cwd, each with the workspace owning it: no runs root given, the cwd's
    /// <c>.lean-worker</c> and the workspace's, both owned by the workspace, and every worktree's (that exists) owned by
    /// that worktree; a relative one from the cwd and from the workspace; an absolute one alone.
    /// </summary>
    [Fact]
    public async Task RunsRootOwnersAsync_names_the_owning_workspace_of_every_known_runs_rootAsync()
    {
        string repo = await ContinueFromTrustTests.NewRepoAsync(_dirs.Create("lw-cr-repo"));
        string sub = Directory.CreateDirectory(Path.Combine(repo, "sub")).FullName;
        string wt = Path.Combine(_dirs.Create("lw-cr-wt"), "wt");
        await GitAsync(repo, "worktree", "add", "-b", "lw-cr-owners", wt);
        wt = ResolvedPath.Of(wt);
        _ = Directory.CreateDirectory(Path.Combine(wt, ".lean-worker"));
        string absolute = _dirs.Create("lw-cr-abs");

        IReadOnlyList<(string Root, string Owner)> byDefault = await ContinueFrom.RunsRootOwnersAsync(runsRoot: null, sub, repo);
        IReadOnlyList<(string Root, string Owner)> relative = await ContinueFrom.RunsRootOwnersAsync("rr", sub, repo);
        IReadOnlyList<(string Root, string Owner)> given = await ContinueFrom.RunsRootOwnersAsync(absolute, sub, repo);

        Assert.Equal((Path.Combine(sub, ".lean-worker"), repo), byDefault[0]);
        Assert.Equal((Path.Combine(repo, ".lean-worker"), repo), byDefault[1]);
        Assert.Contains((Path.Combine(wt, ".lean-worker"), wt), byDefault);
        Assert.All(byDefault, o => Assert.True(o.Owner == repo || o.Owner == wt, o.ToString()));
        Assert.Equal(new (string, string)[] { (Path.Combine(sub, "rr"), repo), (Path.Combine(repo, "rr"), repo) }, relative);
        Assert.Equal(new (string, string)[] { (absolute, repo) }, given);
    }
}
