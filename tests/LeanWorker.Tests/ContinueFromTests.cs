using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// Spec W4 (P3-07), the unit seams of <see cref="ContinueFrom"/>: a <c>--continue-from</c> value names a run dir, or a
/// run id the run index resolves through its pointers, whichever record layout they name (T6:
/// <c>&lt;runs-root&gt;/runs/&lt;run&gt;/</c> or <c>&lt;state&gt;/runs/&lt;track@&gt;/&lt;run&gt;/</c>); two run dirs under one id are
/// refused (exit 2); a run without report.md is refused (exit 2); the report is copied as previous-report.md; the
/// generation is the previous one's + 1; a v2 worker session's metadata carries the generation. A pointer is untrusted:
/// the run dir it names is used only when it is a real folder named for the run id, directly in a known runs root's
/// runs/ or a track folder of &lt;state&gt;/runs/, whose own status.json names the run id; any other pointer is skipped.
/// #372: a run id no accepted pointer names, or with no state directory, is refused (exit 2) with the whole message.
/// The report is handed on only as a regular file, not a link, of at most 1 MiB; else exit 2 with the reason.
/// </summary>
public sealed class ContinueFromTests : IDisposable
{
    private const string RunId = "20261201-120000-job";

    private static readonly DateTimeOffset _started = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly TempDirs _dirs = new();

    public void Dispose() => _dirs.Dispose();

    private static Func<string, string?> EnvOf(string state) =>
        name => name == StatusIndex.StateDirVariable ? state : null;

    /// <summary>
    /// A pointer in <paramref name="state"/>'s index naming <paramref name="runDir"/>, under round <paramref name="round"/>
    /// (so two pointers of one second get two names).
    /// </summary>
    private static void Point(string state, string runDir, int round = 1)
    {
        string folder = StatusIndex.Folder(EnvOf(state))!;
        JsonObject pointer = StatusIndex.Pointer(_started, runDir, "chain-1", parentRun: null, ["claude-session:s1"],
            new JsonObject { ["pid"] = 41233, ["start_ticks"] = 7432110, ["boot_id"] = "b" });
        _ = StatusIndex.Write(folder, StatusIndex.FileName(_started, 41233, round), pointer);
    }

    private static string MakeRun(params string[] parts)
    {
        string dir = Path.Combine(parts);
        _ = Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>
    /// The run dir <paramref name="parts"/> names, made, with a status.json whose run.id is <paramref name="id"/> (an
    /// index pointer is accepted only for a run dir whose own status.json names the run id).
    /// </summary>
    private static string Recorded(string id, params string[] parts)
    {
        string dir = MakeRun(parts);
        File.WriteAllText(Path.Combine(dir, RunStatus.FileName), new JsonObject { ["run"] = new JsonObject { ["id"] = id } }.ToJsonString());
        return dir;
    }

    private const string OtherRunId = "20261201-120000-other";

    /// <summary>
    /// #372: the whole refusal of a run id <paramref name="run"/> the run index does not resolve to one run dir, for
    /// <paramref name="why"/> (by default: no accepted pointer).
    /// </summary>
    internal static string NotIndexed(string run, string why = "the run index knows no run dir for that run id (a pointer that fails the checks is skipped)")
    {
        return "--continue-from " + run + ": " + why + ". A value without a '/' is a run id and is looked up in the run index only (#372: a folder named " + run +
               " is never taken for it); to continue a run dir by its path, give the path (--continue-from ./" + run + ", or its absolute path)";
    }

    /// <summary>
    /// #372: the refusal of <see cref="NotIndexed"/> when there is no state directory at all.
    /// </summary>
    internal static string NoStateDir(string run) => NotIndexed(run, "there is no run index to look it up in (no state directory)");

    /// <summary>
    /// #372: the whole refusal of a bare run id <paramref name="run"/> read with nothing pinned (RunFileText, MissingReport).
    /// </summary>
    internal static string UnpinnedRead(string run)
    {
        return "--continue-from " + run + ": a run id is read only through the run dir the run index resolved (#372), never as a folder of the current directory; " +
               "give the run dir as a path (./" + run + ", or its absolute path) to read it there";
    }

    private static void AssertNotIndexed(Func<string> resolve, string run = RunId) =>
        Assert.Equal(NotIndexed(run), Assert.Throws<LaunchException>(() => resolve()).Message);

    // ---- Resolve

    [Fact]
    public void A_run_id_resolves_through_a_pointer_of_the_runs_root_layout()
    {
        string state = _dirs.Create("lw-cf-state");
        string root = _dirs.Create("lw-cf-root");
        string runDir = Recorded(RunId, root, "runs", RunId);
        Point(state, runDir);

        Assert.Equal(runDir, ContinueFrom.Resolve(RunId, EnvOf(state), [root]));
    }

    [Fact]
    public void A_run_id_resolves_through_a_pointer_of_the_v2_state_layout()
    {
        string state = _dirs.Create("lw-cf-state");
        string runDir = Recorded(RunId, state, "runs", "repo@oc2", RunId);
        Point(state, runDir);

        Assert.Equal(runDir, ContinueFrom.Resolve(RunId, EnvOf(state)));
    }

    [Fact]
    public void Two_pointers_of_one_run_dir_are_one_run_dir()
    {
        string state = _dirs.Create("lw-cf-state");
        string root = _dirs.Create("lw-cf-root");
        string runDir = Recorded(RunId, root, "runs", RunId);
        Point(state, runDir, round: 1);
        Point(state, runDir, round: 2);

        Assert.Equal(runDir, ContinueFrom.Resolve(RunId, EnvOf(state), [root]));
    }

    [Fact]
    public void Two_run_dirs_under_one_run_id_are_refused_and_named()
    {
        string state = _dirs.Create("lw-cf-state");
        string root = _dirs.Create("lw-cf-root");
        string v1 = Recorded(RunId, root, "runs", RunId);
        string v2 = Recorded(RunId, state, "runs", "repo@oc2", RunId);
        Point(state, v1, round: 1);
        Point(state, v2, round: 2);

        LaunchException ex = Assert.Throws<LaunchException>(() => ContinueFrom.Resolve(RunId, EnvOf(state), [root]));

        Assert.StartsWith("--continue-from " + RunId + ": the run index names 2 run dirs for that run id (", ex.Message, StringComparison.Ordinal);
        Assert.Contains(v1, ex.Message, StringComparison.Ordinal);
        Assert.Contains(v2, ex.Message, StringComparison.Ordinal);
        Assert.EndsWith("); pass the run dir instead", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void An_existing_directory_is_taken_as_given_and_the_index_is_not_read()
    {
        string state = _dirs.Create("lw-cf-state");
        string other = MakeRun(state, "runs", "repo@oc2", RunId);
        Point(state, other);
        string given = MakeRun(_dirs.Create("lw-cf-root"), RunId);

        Assert.Equal(given, ContinueFrom.Resolve(given, EnvOf(state)));
    }

    /// <summary>
    /// #372: a path (a '/', "..") comes back unchanged; a run id no pointer names is refused with the whole message.
    /// </summary>
    [Theory]
    [InlineData("20261201-999999-nobody", true)]
    [InlineData("not/a run id", false)]
    [InlineData("..", false)]
    public void A_path_comes_back_unchanged_and_a_run_id_no_pointer_names_is_refused(string value, bool runId)
    {
        string state = _dirs.Create("lw-cf-state");
        Point(state, MakeRun(_dirs.Create("lw-cf-root"), "runs", RunId));

        if (runId)
        {
            AssertNotIndexed(() => ContinueFrom.Resolve(value, EnvOf(state)), value);
        }
        else
        {
            Assert.Equal(value, ContinueFrom.Resolve(value, EnvOf(state)));
        }
    }

    [Fact]
    public void Without_a_state_directory_a_run_id_is_refused() =>
        Assert.Equal(NoStateDir(RunId), Assert.Throws<LaunchException>(() => ContinueFrom.Resolve(RunId, _ => null)).Message);

    // ---- Resolve: a pointer is untrusted, so the run dir it names is checked; a pointer that fails is skipped

    [Fact]
    public void A_pointer_whose_run_dir_is_a_link_is_skipped_even_when_the_link_leads_into_a_known_runs_root()
    {
        string state = _dirs.Create("lw-cf-state");
        string realRoot = _dirs.Create("lw-cf-real");
        _ = Recorded(RunId, realRoot, "runs", RunId);
        string root = _dirs.Create("lw-cf-root");
        string link = Path.Combine(MakeRun(root, "runs"), RunId);
        _ = Directory.CreateSymbolicLink(link, Path.Combine(realRoot, "runs", RunId));
        Point(state, link);

        AssertNotIndexed(() => ContinueFrom.Resolve(RunId, EnvOf(state), [root, realRoot]));
    }

    [Fact]
    public void A_run_dir_not_named_for_the_run_id_is_not_accepted()
    {
        string state = _dirs.Create("lw-cf-state");
        string root = _dirs.Create("lw-cf-root");
        string folder = StatusIndex.Folder(EnvOf(state))!;
        // Both name RunId in their status.json; only the folder name differs.
        string named = Recorded(RunId, root, "runs", RunId);
        string misnamed = Recorded(RunId, root, "runs", OtherRunId);

        Assert.True(ContinueFrom.Accepted(named, RunId, folder, [root]));
        Assert.False(ContinueFrom.Accepted(misnamed, RunId, folder, [root]));
    }

    /// <summary>
    /// A real run dir named for the run id, with a status.json naming it, that lies outside every known runs root's
    /// <c>runs/</c> and every track folder of <c>&lt;state&gt;/runs/</c>.
    /// </summary>
    [Theory]
    [InlineData("an unknown runs root")]
    [InlineData("below a run dir of a known runs root")]
    [InlineData("a runs root given relative")]
    [InlineData("a folder of <state>/runs that is no track")]
    [InlineData("<state>/runs itself")]
    [InlineData("<state> outside runs")]
    public void A_pointer_whose_run_dir_lies_outside_the_known_places_is_skipped(string where)
    {
        string state = _dirs.Create("lw-cf-state");
        string root = _dirs.Create("lw-cf-root");
        Assert.False(RunRecords.TryTrackOf("a@b@c", out _));
        (string RunDir, string[] Roots) pick = where switch
        {
            "an unknown runs root" => (Recorded(RunId, _dirs.Create("lw-cf-stranger"), "runs", RunId), [root]),
            "below a run dir of a known runs root" => (Recorded(RunId, root, "runs", OtherRunId, RunId), [root]),
            "a runs root given relative" => (Recorded(RunId, root, "runs", RunId), [Path.GetRelativePath(Environment.CurrentDirectory, root)]),
            "a folder of <state>/runs that is no track" => (Recorded(RunId, state, "runs", "a@b@c", RunId), []),
            "<state>/runs itself" => (Recorded(RunId, state, "runs", RunId), []),
            _ => (Recorded(RunId, state, "elsewhere", "repo@oc2", RunId), []),
        };
        Point(state, pick.RunDir);

        AssertNotIndexed(() => ContinueFrom.Resolve(RunId, EnvOf(state), pick.Roots));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("""{"run":{"id":"20261201-120000-other"}}""")]
    [InlineData("""{"run":{}}""")]
    [InlineData("""{"id":"20261201-120000-job"}""")]
    [InlineData("""{"run":{"id":"20261201-120000-job"}""")]
    [InlineData("""["20261201-120000-job"]""")]
    public void A_pointer_whose_run_dirs_status_json_does_not_name_the_run_id_is_skipped(string? status)
    {
        string state = _dirs.Create("lw-cf-state");
        string root = _dirs.Create("lw-cf-root");
        string v1 = MakeRun(root, "runs", RunId);
        string v2 = MakeRun(state, "runs", "repo@oc2", RunId);
        if (status is not null)
        {
            File.WriteAllText(Path.Combine(v1, RunStatus.FileName), status);
            File.WriteAllText(Path.Combine(v2, RunStatus.FileName), status);
        }

        Point(state, v1, round: 1);
        Point(state, v2, round: 2);

        AssertNotIndexed(() => ContinueFrom.Resolve(RunId, EnvOf(state), [root]));
    }

    [Fact]
    public void A_pointer_whose_status_json_is_a_link_is_skipped()
    {
        string state = _dirs.Create("lw-cf-state");
        string root = _dirs.Create("lw-cf-root");
        string elsewhere = Recorded(RunId, _dirs.Create("lw-cf-stranger"), RunId);
        string runDir = MakeRun(root, "runs", RunId);
        _ = File.CreateSymbolicLink(Path.Combine(runDir, RunStatus.FileName), Path.Combine(elsewhere, RunStatus.FileName));
        Point(state, runDir);

        AssertNotIndexed(() => ContinueFrom.Resolve(RunId, EnvOf(state), [root]));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_skipped_pointer_beside_an_accepted_one_neither_counts_as_a_second_run_dir_nor_is_chosen(bool acceptedIsV1)
    {
        string state = _dirs.Create("lw-cf-state");
        string root = _dirs.Create("lw-cf-root");
        string v1 = Recorded(acceptedIsV1 ? RunId : OtherRunId, root, "runs", RunId);
        string v2 = Recorded(acceptedIsV1 ? OtherRunId : RunId, state, "runs", "repo@oc2", RunId);
        Point(state, v1, round: 1);
        Point(state, v2, round: 2);

        Assert.Equal(acceptedIsV1 ? v1 : v2, ContinueFrom.Resolve(RunId, EnvOf(state), [root]));
    }

    [Fact]
    public void The_two_argument_resolve_knows_no_runs_root_so_a_runs_root_pointer_is_skipped()
    {
        string state = _dirs.Create("lw-cf-state");
        Point(state, Recorded(RunId, _dirs.Create("lw-cf-root"), "runs", RunId));

        AssertNotIndexed(() => ContinueFrom.Resolve(RunId, EnvOf(state)));
    }

    // ---- the report, the run id, the generation

    [Fact]
    public void A_run_without_report_md_is_refused_with_its_path()
    {
        string runDir = MakeRun(_dirs.Create("lw-cf-root"), RunId);

        string? missing = ContinueFrom.MissingReport(runDir);

        Assert.Equal("--continue-from needs the previous run's report.md, and " + Path.Combine(runDir, "report.md") +
                     " does not exist (W4): that run left no report to continue from; start a fresh run with --task instead", missing);
        File.WriteAllText(Path.Combine(runDir, "report.md"), "r");
        Assert.Null(ContinueFrom.MissingReport(runDir));
    }

    [Fact]
    public void The_report_is_copied_byte_for_byte_into_a_new_inbox_and_replaces_an_earlier_copy()
    {
        string runDir = MakeRun(_dirs.Create("lw-cf-root"), RunId);
        File.WriteAllText(Path.Combine(runDir, "report.md"), "DONE\n- Remaining: b\n");
        string inbox = Path.Combine(_dirs.Create("lw-cf-inbox"), "inbox", "job");

        string copy = ContinueFrom.CopyReport(runDir, inbox);

        Assert.Equal(Path.Combine(inbox, ContinueFrom.PreviousReportFile), copy);
        Assert.Equal("previous-report.md", ContinueFrom.PreviousReportFile);
        Assert.Equal("DONE\n- Remaining: b\n", File.ReadAllText(copy));

        File.WriteAllText(Path.Combine(runDir, "report.md"), "second");
        _ = ContinueFrom.CopyReport(runDir, inbox);
        Assert.Equal("second", File.ReadAllText(copy));
    }

    /// <summary>
    /// Makes <paramref name="runDir"/>'s report.md one the W4 rule refuses: a link to a regular file in
    /// <paramref name="scratch"/>, a folder, or a regular file one byte over <see cref="ContinueFrom.ReportLimit"/>.
    /// Returns the reason the refusal names.
    /// </summary>
    internal static string SpoilReport(string runDir, string kind, string scratch)
    {
        string report = Path.Combine(runDir, "report.md");
        File.Delete(report);
        if (kind is "link")
        {
            string target = Path.Combine(scratch, "elsewhere.md");
            File.WriteAllText(target, "a report from elsewhere");
            _ = File.CreateSymbolicLink(report, target);
            return "is a symbolic link";
        }

        if (kind is "folder")
        {
            _ = Directory.CreateDirectory(report);
            return "is not a regular file";
        }

        File.WriteAllBytes(report, new byte[ContinueFrom.ReportLimit + 1]);
        return "is larger than 1 MiB";
    }

    [Theory]
    [InlineData("link")]
    [InlineData("folder")]
    [InlineData("over the cap")]
    public void A_report_md_that_is_a_link_a_folder_or_over_the_cap_is_refused_with_the_reason_and_nothing_is_copied(string kind)
    {
        string runDir = MakeRun(_dirs.Create("lw-cf-root"), RunId);
        string reason = SpoilReport(runDir, kind, _dirs.Create("lw-cf-scratch"));
        string inbox = Path.Combine(_dirs.Create("lw-cf-inbox"), "inbox", "job");

        string? problem = ContinueFrom.MissingReport(runDir);

        Assert.Equal("--continue-from: the previous run's " + Path.Combine(runDir, "report.md") + " " + reason +
                     " (W4: the report is handed on only when it is a regular file, not a link, directly in the run dir, of at most 1048576 bytes); " +
                     "look at that run dir, or start a fresh run with --task instead", problem);
        Assert.Equal(problem, Assert.Throws<LaunchException>(() => ContinueFrom.CopyReport(runDir, inbox)).Message);
        Assert.False(Directory.Exists(inbox), "an inbox was made");
        Options o = new() { ContinueFrom = runDir };
        Assert.Equal(problem, Assert.Throws<LaunchException>(() => o.ResolveContinuation([], firstRound: true)).Message);
        Assert.Null(o.ContinuesFrom);
        Assert.Equal(problem, Assert.Throws<LaunchException>(() => o.PreviousReportText()).Message);
    }

    [Fact]
    public void The_report_cap_is_one_MiB() => Assert.Equal(1_048_576, ContinueFrom.ReportLimit);

    [Fact]
    public void A_regular_report_of_exactly_the_cap_is_still_copied_byte_for_byte()
    {
        string runDir = MakeRun(_dirs.Create("lw-cf-root"), RunId);
        byte[] bytes = new byte[ContinueFrom.ReportLimit];
        for (int i = 0; i < bytes.Length; i++)
        {
            bytes[i] = (byte)((i * 31) + 7);
        }

        bytes[0] = 0xEF;
        bytes[1] = 0xBB;
        bytes[2] = 0xBF;
        File.WriteAllBytes(Path.Combine(runDir, "report.md"), bytes);
        string inbox = Path.Combine(_dirs.Create("lw-cf-inbox"), "inbox", "job");

        Assert.Null(ContinueFrom.MissingReport(runDir));
        string copy = ContinueFrom.CopyReport(runDir, inbox);

        Assert.Equal(bytes, File.ReadAllBytes(copy));
    }

    [Fact]
    public void An_empty_regular_report_is_an_empty_report_not_a_refusal()
    {
        string runDir = MakeRun(_dirs.Create("lw-cf-root"), RunId);
        File.WriteAllBytes(Path.Combine(runDir, "report.md"), []);
        string inbox = Path.Combine(_dirs.Create("lw-cf-inbox"), "inbox", "job");

        Assert.Null(ContinueFrom.MissingReport(runDir));
        Assert.Empty(File.ReadAllBytes(ContinueFrom.CopyReport(runDir, inbox)));
        Assert.Equal(string.Empty, new Options { ContinueFrom = runDir }.PreviousReportText());
    }

    [Fact]
    public void The_run_id_is_the_run_dirs_name_with_or_without_a_trailing_separator()
    {
        string runDir = MakeRun(_dirs.Create("lw-cf-root"), RunId);

        Assert.Equal(RunId, ContinueFrom.RunOf(runDir));
        Assert.Equal(RunId, ContinueFrom.RunOf(runDir + Path.DirectorySeparatorChar));
    }

    [Theory]
    [InlineData(null, 2)]
    [InlineData("{}", 2)]
    [InlineData("""{"generation":1}""", 2)]
    [InlineData("""{"generation":2}""", 3)]
    [InlineData("""{"generation":7}""", 8)]
    [InlineData("""{"generation":0}""", 2)]
    [InlineData("""{"generation":-4}""", 2)]
    [InlineData("""{"generation":"3"}""", 2)]
    [InlineData("""{"generation":2.5}""", 2)]
    [InlineData("""{"generation":null}""", 2)]
    public void The_generation_is_the_previous_ones_plus_one_and_a_summary_without_a_valid_one_counts_as_one(string? summary, int expected)
    {
        JsonObject? previous = summary is null ? null : JsonNode.Parse(summary)!.AsObject();

        Assert.Equal(expected, ContinueFrom.Generation(previous));
    }

    [Fact]
    public void The_generation_does_not_overflow() => Assert.Equal(int.MaxValue, ContinueFrom.Generation(new JsonObject { ["generation"] = int.MaxValue }));

    [Fact]
    public void A_run_that_continues_nothing_is_generation_one()
    {
        Assert.Equal(1, ContinueFrom.FirstGeneration);
        Assert.Equal(1, new Options().Generation);
        Assert.Null(new Options().ContinuesFrom);
    }

    // ---- Options: the continuation of round 1 and of a later gate round

    [Fact]
    public void Round_one_records_the_run_it_continues_and_its_generation()
    {
        string runDir = MakeRun(_dirs.Create("lw-cf-root"), RunId);
        File.WriteAllText(Path.Combine(runDir, "report.md"), "r");
        Options o = new() { ContinueFrom = runDir };

        o.ResolveContinuation(new JsonObject { ["generation"] = 2 }, firstRound: true);

        Assert.Equal(RunId, o.ContinuesFrom);
        Assert.Equal(3, o.Generation);
    }

    [Fact]
    public void A_later_gate_round_continues_nothing_itself_and_keeps_the_chains_generation_and_copies_nothing()
    {
        string runDir = MakeRun(_dirs.Create("lw-cf-root"), RunId);
        File.WriteAllText(Path.Combine(runDir, "report.md"), "r");
        Options o = new() { ContinueFrom = runDir };
        string inbox = Path.Combine(_dirs.Create("lw-cf-inbox"), "job");

        o.ResolveContinuation(new JsonObject { ["generation"] = 2 }, firstRound: false);

        Assert.Null(o.ContinuesFrom);
        Assert.Equal(3, o.Generation);
        Assert.Null(o.CopyPreviousReport(inbox));
        Assert.False(Directory.Exists(inbox));
    }

    [Fact]
    public void A_continuation_of_a_run_without_report_md_is_a_launch_error()
    {
        string runDir = MakeRun(_dirs.Create("lw-cf-root"), RunId);
        Options o = new() { ContinueFrom = runDir };

        LaunchException ex = Assert.Throws<LaunchException>(() => o.ResolveContinuation([], firstRound: true));

        Assert.Equal(ContinueFrom.MissingReport(runDir), ex.Message);
        Assert.Null(o.ContinuesFrom);
        Assert.Equal(1, o.Generation);
    }

    [Fact]
    public void Round_one_copies_the_report_and_says_so_in_one_note()
    {
        string runDir = MakeRun(_dirs.Create("lw-cf-root"), RunId);
        File.WriteAllText(Path.Combine(runDir, "report.md"), "the handoff");
        Options o = new() { ContinueFrom = runDir };
        o.ResolveContinuation([], firstRound: true);
        string inbox = Path.Combine(_dirs.Create("lw-cf-inbox"), "job");

        string? note = o.CopyPreviousReport(inbox);

        string copy = Path.Combine(inbox, "previous-report.md");
        Assert.Equal("continues " + RunId + " (generation 2); its report is in " + copy, note);
        Assert.Equal("the handoff", File.ReadAllText(copy));
    }

    // ---- the v2 worker session's metadata

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public void The_v2_worker_sessions_metadata_carries_the_generation(int generation)
    {
        string runDir = MakeRun(_dirs.Create("lw-cf-root"), RunId);

        SessionMeta meta = Opencode2Runtime.WorkerMeta("repo/oc2", runDir, generation);

        Assert.Equal(generation, meta.Generation);
        Assert.Equal(generation, meta.ToJson()["generation"]!.GetValue<int>());
        // The session id is the track's and the run's only: a generation does not change it.
        Assert.Equal(Opencode2Runtime.WorkerMeta("repo/oc2", runDir).SessionId(), meta.SessionId());
    }

    [Fact]
    public async Task The_v2_worker_session_is_created_with_the_runs_generationAsync()
    {
        string runDir = MakeRun(_dirs.Create("lw-cf-root"), RunId);
        using FakeV2Server server = new();
        V2Connection connection = V2Connection.ForTest(new Uri(FakeV2Server.Url), "pw", "lean-worker-opencode2.service", "2.4.2", server);

        _ = await Opencode2Runtime.CreateWorkerSessionAsync(connection, "repo/oc2", runDir, _dirs.Create("lw-cf-wt"), worker: null, instructions: null,
            generation: 3, TestContext.Current.CancellationToken);

        JsonObject body = JsonNode.Parse(Assert.Single(server.Creates).Body!)!.AsObject();
        Assert.Equal(3, body["metadata"]!["generation"]!.GetValue<int>());
        Assert.Equal(RunId, body["metadata"]!["run"]!.GetValue<string>());
    }
}
