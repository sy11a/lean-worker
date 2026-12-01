using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// Spec W4 (P3-07), the unit seams of <see cref="ContinueFrom"/>: a <c>--continue-from</c> value names a run dir, or a
/// run id the run index resolves through its pointers, whichever record layout they name (T6:
/// <c>&lt;runs-root&gt;/runs/&lt;run&gt;/</c> or <c>&lt;state&gt;/runs/&lt;track@&gt;/&lt;run&gt;/</c>); two run dirs under one id are
/// refused (exit 2); a run without report.md is refused (exit 2); the report is copied as previous-report.md; the
/// generation is the previous one's + 1; a v2 worker session's metadata carries the generation.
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

    // ---- Resolve

    [Fact]
    public void A_run_id_resolves_through_a_pointer_of_the_runs_root_layout()
    {
        string state = _dirs.Create("lw-cf-state");
        string runDir = MakeRun(_dirs.Create("lw-cf-root"), "runs", RunId);
        Point(state, runDir);

        Assert.Equal(runDir, ContinueFrom.Resolve(RunId, EnvOf(state)));
    }

    [Fact]
    public void A_run_id_resolves_through_a_pointer_of_the_v2_state_layout()
    {
        string state = _dirs.Create("lw-cf-state");
        string runDir = MakeRun(state, "runs", "repo@oc2", RunId);
        Point(state, runDir);

        Assert.Equal(runDir, ContinueFrom.Resolve(RunId, EnvOf(state)));
    }

    [Fact]
    public void Two_pointers_of_one_run_dir_are_one_run_dir()
    {
        string state = _dirs.Create("lw-cf-state");
        string runDir = MakeRun(_dirs.Create("lw-cf-root"), "runs", RunId);
        Point(state, runDir, round: 1);
        Point(state, runDir, round: 2);

        Assert.Equal(runDir, ContinueFrom.Resolve(RunId, EnvOf(state)));
    }

    [Fact]
    public void Two_run_dirs_under_one_run_id_are_refused_and_named()
    {
        string state = _dirs.Create("lw-cf-state");
        string v1 = MakeRun(_dirs.Create("lw-cf-root"), "runs", RunId);
        string v2 = MakeRun(state, "runs", "repo@oc2", RunId);
        Point(state, v1, round: 1);
        Point(state, v2, round: 2);

        LaunchException ex = Assert.Throws<LaunchException>(() => ContinueFrom.Resolve(RunId, EnvOf(state)));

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

    [Theory]
    [InlineData("20261201-999999-nobody")]
    [InlineData("not/a run id")]
    [InlineData("..")]
    public void A_value_no_pointer_names_comes_back_unchanged(string value)
    {
        string state = _dirs.Create("lw-cf-state");
        Point(state, MakeRun(_dirs.Create("lw-cf-root"), "runs", RunId));

        Assert.Equal(value, ContinueFrom.Resolve(value, EnvOf(state)));
    }

    [Fact]
    public void Without_a_state_directory_the_value_comes_back_unchanged() => Assert.Equal(RunId, ContinueFrom.Resolve(RunId, _ => null));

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
