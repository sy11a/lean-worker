using System.Globalization;
using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// Spec T6 (plan P3-06): <c>LeanWorker sweep-runs [--older-than-days N] [--apply]</c> over hand-made v2 records in
/// <c>&lt;state&gt;/runs/&lt;track@&gt;/&lt;run&gt;/</c>, through <see cref="SweepRunsCommand.Run"/> with the state directory, the
/// clock and /proc as seams (<see cref="SweepRunsCommand.Host"/>). The clock stands 60 days after the real time, so a
/// record folder made now is old by its own write time; a <c>summary.json</c>'s <c>ended_at</c> gives an exact age.
/// Launcher 100 (start ticks 5000, boot A) is alive in the fake /proc; launcher 900 is not there.
/// </summary>
[UnsupportedOSPlatform("windows")]
public sealed class SweepRunsTests : IDisposable
{
    private const string Track = "repo/x";
    private const string TrackFolder = "repo@x";

    private readonly TempDirs _dirs = new();
    private readonly FakeProcRoot _proc = new();
    private readonly FakeClock _clock = new(DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds()).AddDays(60));
    private readonly string _state;

    public SweepRunsTests()
    {
        _state = _dirs.Create("lw-sweep-state");
        _proc.Add(StatusDocs.LauncherPid, StatusDocs.LauncherTicks);
    }

    public void Dispose()
    {
        _proc.Dispose();
        _dirs.Dispose();
    }

    private DateTimeOffset Now => _clock.GetUtcNow();

    private string Runs => Path.Combine(_state, "runs");

    private string Verdicts => Path.Combine(_state, SweepRunsCommand.VerdictsFile);

    private static string Id(int n) => "20260101-000000-run" + n.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// A status.json of a run that ended (phase done, launcher 900 gone) with <paramref name="status"/>.
    /// </summary>
    private JsonObject Ended(TimeSpan ago, string status = "success") =>
        StatusDocs.Make("job", phase: "done", launcherPid: 900, end: StatusDocs.End(status, Now - ago));

    /// <summary>
    /// A summary.json that ended <paramref name="ago"/> before the clock.
    /// </summary>
    private JsonObject Summary(TimeSpan ago, string status = "success")
    {
        return new JsonObject
        {
            ["status"] = status,
            ["ended_at"] = RunStatus.Stamp(Now - ago),
            ["model"] = "summary-model",
            ["total_cost_usd"] = 0.25m,
        };
    }

    /// <summary>
    /// A record folder <c>&lt;state&gt;/runs/&lt;trackFolder&gt;/&lt;run&gt;</c> with the given files (null: none).
    /// </summary>
    private string Record(string run, JsonObject? status, JsonObject? summary, string trackFolder = TrackFolder)
    {
        string dir = Path.Combine(Runs, trackFolder, run);
        _ = Directory.CreateDirectory(dir);
        if (status is not null)
        {
            File.WriteAllText(Path.Combine(dir, "status.json"), status.ToJsonString());
        }

        if (summary is not null)
        {
            File.WriteAllText(Path.Combine(dir, "summary.json"), summary.ToJsonString());
        }

        return dir;
    }

    /// <summary>
    /// An old ended record (40 days).
    /// </summary>
    private string OldRecord(int n, string trackFolder = TrackFolder) =>
        Record(Id(n), Ended(TimeSpan.FromDays(40)), Summary(TimeSpan.FromDays(40)), trackFolder);

    private sealed record Result(int Code, string Out, string Err);

    private Result Sweep(params string[] args)
    {
        using StringWriter output = new(CultureInfo.InvariantCulture);
        using StringWriter error = new(CultureInfo.InvariantCulture);
        SweepRunsCommand.Host host = new(StatusIndexRig.Env((StateDirScope.Variable, _state)), _clock, _proc.Fs);
        int code = SweepRunsCommand.Run(args, output, error, host);
        return new Result(code, output.ToString(), error.ToString());
    }

    private string[] VerdictLines() => File.Exists(Verdicts) ? File.ReadAllLines(Verdicts) : [];

    private static string Show(Result r) => "exit " + r.Code.ToString(CultureInfo.InvariantCulture) + "\nout:\n" + r.Out + "\nerr:\n" + r.Err;

    // ---- dry run and apply ----

    [Fact]
    public void A_dry_run_reports_what_it_would_remove_and_changes_nothing()
    {
        string old = OldRecord(1);
        string[] before = StatusIndexRig.Snapshot(_state);

        Result r = Sweep();

        Assert.True(r.Code is 0, Show(r));
        Assert.Contains("would remove " + old, r.Out, StringComparison.Ordinal);
        Assert.Contains("sweep-runs: would remove 1,", r.Out, StringComparison.Ordinal);
        Assert.Equal(before, StatusIndexRig.Snapshot(_state));
        Assert.False(File.Exists(Verdicts), "a dry run made verdicts.jsonl");
    }

    [Fact]
    public void Apply_appends_the_verdict_line_with_each_field_from_its_source_then_removes_the_record()
    {
        JsonObject status = Ended(TimeSpan.FromDays(41), status: "failed");
        status["end"]!["exit_code"] = 3;
        status["owner"] = new JsonObject { ["keys"] = new JsonArray("has space", "claude-session:s1", "second-key") };
        string dir = Record(Id(1), status, Summary(TimeSpan.FromDays(40), status: "budget_exceeded"));

        Result r = Sweep("--apply");

        Assert.True(r.Code is 0, Show(r));
        Assert.False(Directory.Exists(dir), "the record was not removed");
        Assert.Contains("removed " + dir, r.Out, StringComparison.Ordinal);
        JsonObject line = JsonNode.Parse(Assert.Single(VerdictLines()))!.AsObject();
        Assert.Equal(["run", "track", "owner", "status", "exit", "endedAt", "model", "cost"], line.Select(kv => kv.Key), StringComparer.Ordinal);
        Assert.Equal(Id(1), line["run"]!.GetValue<string>());
        Assert.Equal(Track, line["track"]!.GetValue<string>());
        Assert.Equal("claude-session:s1", line["owner"]!.GetValue<string>());
        Assert.Equal("budget_exceeded", line["status"]!.GetValue<string>());
        Assert.Equal(3, line["exit"]!.GetValue<int>());
        Assert.Equal(RunStatus.Stamp(Now - TimeSpan.FromDays(40)), line["endedAt"]!.GetValue<string>());
        Assert.Equal("summary-model", line["model"]!.GetValue<string>());
        Assert.Equal(0.25m, line["cost"]!.GetValue<decimal>());
    }

    [Fact]
    public void Without_summary_json_the_verdict_takes_status_json_s_end_and_spec_and_a_run_without_a_track_has_track_null()
    {
        string dir = Record(Id(2), Ended(TimeSpan.FromDays(35), status: "timeout"), summary: null, trackFolder: RunRecords.NoTrackFolder);

        Result r = Sweep("--apply");

        Assert.True(r.Code is 0, Show(r));
        Assert.False(Directory.Exists(dir));
        JsonObject line = JsonNode.Parse(Assert.Single(VerdictLines()))!.AsObject();
        Assert.Null(line["track"]);
        Assert.Null(line["owner"]);
        Assert.Equal("timeout", line["status"]!.GetValue<string>());
        Assert.Equal(1, line["exit"]!.GetValue<int>());
        Assert.Equal(RunStatus.Stamp(Now - TimeSpan.FromDays(35)), line["endedAt"]!.GetValue<string>());
        Assert.Equal("MiniMax-M3", line["model"]!.GetValue<string>());
        Assert.Null(line["cost"]);
    }

    [Fact]
    public void A_crash_between_the_append_and_the_removal_is_finished_without_a_second_line()
    {
        string dir = OldRecord(1);
        string earlier = new JsonObject { ["run"] = Id(1), ["track"] = Track, ["status"] = "success" }.ToJsonString();
        File.WriteAllText(Verdicts, earlier + "\n");

        Result r = Sweep("--apply");

        Assert.True(r.Code is 0, Show(r));
        Assert.False(Directory.Exists(dir), "the record was not removed");
        Assert.Equal([earlier], VerdictLines());
    }

    [Fact]
    public void The_same_run_id_under_another_track_is_another_run()
    {
        _ = OldRecord(1, trackFolder: "repo@y");
        File.WriteAllText(Verdicts, new JsonObject { ["run"] = Id(1), ["track"] = Track }.ToJsonString() + "\n");

        Result r = Sweep("--apply");

        Assert.True(r.Code is 0, Show(r));
        Assert.Equal(2, VerdictLines().Length);
        Assert.Equal("repo/y", JsonNode.Parse(VerdictLines()[1])!["track"]!.GetValue<string>());
    }

    [Fact]
    public void A_second_sweep_changes_nothing()
    {
        _ = OldRecord(1);
        _ = OldRecord(2);
        Result first = Sweep("--apply");
        string[] before = StatusIndexRig.Snapshot(_state);

        Result second = Sweep("--apply");

        Assert.True(first.Code is 0, Show(first));
        Assert.True(second.Code is 0, Show(second));
        Assert.Equal(2, VerdictLines().Length);
        Assert.Contains("sweep-runs: removed 0,", second.Out, StringComparison.Ordinal);
        Assert.Equal(before, StatusIndexRig.Snapshot(_state));
    }

    [Fact]
    public void A_torn_last_line_gets_its_newline_before_the_next_line()
    {
        const string torn = "{\"run\":\"half";
        File.WriteAllText(Verdicts, torn);
        _ = OldRecord(1);

        Result r = Sweep("--apply");

        Assert.True(r.Code is 0, Show(r));
        string text = File.ReadAllText(Verdicts);
        Assert.StartsWith(torn + "\n{", text, StringComparison.Ordinal);
        Assert.EndsWith("}\n", text, StringComparison.Ordinal);
        string[] lines = VerdictLines();
        Assert.Equal(2, lines.Length);
        Assert.Equal(Id(1), JsonNode.Parse(lines[1])!["run"]!.GetValue<string>());
    }

    [Fact]
    public void Verdicts_jsonl_is_made_with_mode_0600()
    {
        _ = OldRecord(1);

        Result r = Sweep("--apply");

        Assert.True(r.Code is 0, Show(r));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Verdicts));
    }

    // ---- live and crashed ----

    /// <summary>
    /// A status.json whose phase is not ended (worker), with the launcher <paramref name="pid"/> and its identity.
    /// </summary>
    private static JsonObject Running(int pid = StatusDocs.LauncherPid, long ticks = StatusDocs.LauncherTicks, string boot = FakeProcRoot.DefaultBoot) =>
        StatusDocs.Make("job", phase: "worker", boot: boot, launcherPid: pid, launcherTicks: ticks, worker: StatusDocs.Worker());

    [Fact]
    public void A_record_whose_launcher_is_alive_with_the_same_start_ticks_is_kept()
    {
        string dir = Record(Id(1), Running(), summary: null);

        Result r = Sweep("--apply");

        Assert.True(r.Code is 0, Show(r));
        Assert.True(Directory.Exists(dir));
        Assert.Contains("kept " + dir + ": status.json's phase is worker, not ended, and its launcher (pid 100) is alive", r.Out, StringComparison.Ordinal);
        Assert.Empty(VerdictLines());
    }

    [Fact]
    public void A_record_whose_launcher_cannot_be_probed_is_kept()
    {
        _proc.Remove(StatusDocs.LauncherPid);
        _proc.AddUnreadable(StatusDocs.LauncherPid);
        string dir = Record(Id(1), Running(), summary: null);

        Result r = Sweep("--apply");

        Assert.True(r.Code is 0, Show(r));
        Assert.True(Directory.Exists(dir));
        Assert.Contains("its launcher (pid 100) cannot be probed", r.Out, StringComparison.Ordinal);
    }

    [Fact]
    public void A_non_ended_record_without_a_launcher_pid_is_kept()
    {
        JsonObject status = Running();
        status["launcher"] = null;
        string dir = Record(Id(1), status, summary: null);

        Result r = Sweep("--apply");

        Assert.True(r.Code is 0, Show(r));
        Assert.True(Directory.Exists(dir));
        Assert.Contains("no launcher identity is recorded", r.Out, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(900, StatusDocs.LauncherTicks, FakeProcRoot.DefaultBoot)]
    [InlineData(StatusDocs.LauncherPid, 4999, FakeProcRoot.DefaultBoot)]
    [InlineData(StatusDocs.LauncherPid, StatusDocs.LauncherTicks, "boot-B")]
    public void A_non_ended_record_whose_launcher_is_gone_is_swept_as_crashed(int pid, long ticks, string boot)
    {
        string dir = Record(Id(1), Running(pid, ticks, boot), summary: null);

        Result r = Sweep("--apply");

        Assert.True(r.Code is 0, Show(r));
        Assert.False(Directory.Exists(dir), "a crashed run's record was kept");
        JsonObject line = JsonNode.Parse(Assert.Single(VerdictLines()))!.AsObject();
        Assert.Equal("crashed", line["status"]!.GetValue<string>());
        Assert.Null(line["exit"]);
        Assert.Null(line["endedAt"]);
        Assert.Equal("MiniMax-M3", line["model"]!.GetValue<string>());
    }

    [Fact]
    public void A_crashed_record_is_still_kept_while_it_is_younger_than_the_age()
    {
        string dir = Record(Id(1), Running(pid: 900), summary: null);

        Result r = Sweep("--apply", "--older-than-days", "36500");

        Assert.True(r.Code is 0, Show(r));
        Assert.True(Directory.Exists(dir));
        Assert.Empty(VerdictLines());
    }

    [Fact]
    public void An_unusable_status_json_keeps_the_record()
    {
        string dir = Record(Id(1), status: null, Summary(TimeSpan.FromDays(40)));
        File.WriteAllText(Path.Combine(dir, "status.json"), "{not json");

        Result r = Sweep("--apply");

        Assert.True(r.Code is 0, Show(r));
        Assert.True(Directory.Exists(dir));
        Assert.Contains("kept " + dir + ": status.json ", r.Out, StringComparison.Ordinal);
        Assert.Empty(VerdictLines());
    }

    [Fact]
    public void A_status_json_that_is_a_link_keeps_the_record_and_its_target()
    {
        string outside = Path.Combine(_dirs.Create("lw-sweep-out"), "status.json");
        File.WriteAllText(outside, Ended(TimeSpan.FromDays(40)).ToJsonString());
        string dir = Record(Id(1), status: null, Summary(TimeSpan.FromDays(40)));
        _ = File.CreateSymbolicLink(Path.Combine(dir, "status.json"), outside);

        Result r = Sweep("--apply");

        Assert.True(r.Code is 0, Show(r));
        Assert.True(Directory.Exists(dir));
        Assert.True(File.Exists(outside));
    }

    [Fact]
    public void A_record_without_status_json_or_summary_json_is_kept()
    {
        string dir = Record(Id(1), status: null, summary: null);

        Result r = Sweep("--apply");

        Assert.True(r.Code is 0, Show(r));
        Assert.True(Directory.Exists(dir));
        Assert.Contains("neither status.json nor summary.json is there", r.Out, StringComparison.Ordinal);
    }

    [Fact]
    public void A_record_with_summary_json_only_has_ended_and_is_swept()
    {
        string dir = Record(Id(1), status: null, Summary(TimeSpan.FromDays(40)));

        Result r = Sweep("--apply");

        Assert.True(r.Code is 0, Show(r));
        Assert.False(Directory.Exists(dir));
        Assert.Equal("success", JsonNode.Parse(Assert.Single(VerdictLines()))!["status"]!.GetValue<string>());
    }

    // ---- links ----

    [Fact]
    public void A_track_folder_that_is_a_link_is_refused_and_reported_and_its_target_survives()
    {
        string elsewhere = _dirs.Create("lw-sweep-track");
        string target = Path.Combine(elsewhere, Id(9));
        _ = Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "summary.json"), Summary(TimeSpan.FromDays(40)).ToJsonString());
        string swept = OldRecord(1);
        string link = Path.Combine(Runs, "repo@linked");
        _ = Directory.CreateSymbolicLink(link, elsewhere);

        Result r = Sweep("--apply");

        Assert.True(r.Code is 1, Show(r));
        Assert.Contains("refused " + link + ": the track folder is a symbolic link", r.Out, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(target, "summary.json")), "the link's target was swept");
        Assert.NotNull(new DirectoryInfo(link).LinkTarget);
        Assert.False(Directory.Exists(swept), "the rest was not swept");
        _ = Assert.Single(VerdictLines());
    }

    [Fact]
    public void A_record_that_is_a_link_is_refused_and_reported_and_its_target_survives()
    {
        string target = _dirs.Create("lw-sweep-rec");
        File.WriteAllText(Path.Combine(target, "summary.json"), Summary(TimeSpan.FromDays(40)).ToJsonString());
        _ = Directory.CreateDirectory(Path.Combine(Runs, TrackFolder));
        string link = Path.Combine(Runs, TrackFolder, Id(1));
        _ = Directory.CreateSymbolicLink(link, target);

        Result r = Sweep("--apply");

        Assert.True(r.Code is 1, Show(r));
        Assert.Contains("refused " + link + ": the record is a symbolic link", r.Out, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(target, "summary.json")));
        Assert.NotNull(new DirectoryInfo(link).LinkTarget);
        Assert.Empty(VerdictLines());
    }

    [Fact]
    public void Links_inside_a_record_are_removed_as_links_and_never_followed()
    {
        string outside = _dirs.Create("lw-sweep-outside");
        string kept = Path.Combine(outside, "keep.txt");
        File.WriteAllText(kept, "keep");
        string dir = OldRecord(1);
        _ = Directory.CreateSymbolicLink(Path.Combine(dir, "folder-link"), outside);
        _ = File.CreateSymbolicLink(Path.Combine(dir, "file-link"), kept);
        string sandbox = Path.Combine(dir, "sandbox", "deep");
        _ = Directory.CreateDirectory(sandbox);
        _ = Directory.CreateSymbolicLink(Path.Combine(sandbox, "up"), outside);
        File.WriteAllText(Path.Combine(sandbox, "f.txt"), "x");
        File.SetUnixFileMode(sandbox, UnixFileMode.UserRead | UnixFileMode.UserExecute);

        Result r = Sweep("--apply");

        Assert.True(r.Code is 0, Show(r));
        Assert.False(Directory.Exists(dir), "the record was not removed");
        Assert.Equal("keep", File.ReadAllText(kept));
        Assert.Equal(["keep.txt"], Directory.GetFileSystemEntries(outside).Select(e => Path.GetFileName(e)), StringComparer.Ordinal);
    }

    [Fact]
    public void A_runs_folder_that_is_a_link_is_exit_2()
    {
        string elsewhere = _dirs.Create("lw-sweep-runs");
        _ = Directory.CreateDirectory(Path.Combine(elsewhere, TrackFolder, Id(1)));
        File.WriteAllText(Path.Combine(elsewhere, TrackFolder, Id(1), "summary.json"), Summary(TimeSpan.FromDays(40)).ToJsonString());
        _ = Directory.CreateSymbolicLink(Runs, elsewhere);

        Result r = Sweep("--apply");

        Assert.True(r.Code is 2, Show(r));
        Assert.Contains("is a symbolic link", r.Err, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(elsewhere, TrackFolder, Id(1), "summary.json")));
        Assert.False(File.Exists(Verdicts));
    }

    [Fact]
    public void A_verdicts_jsonl_that_is_a_link_is_exit_2_and_its_target_is_untouched()
    {
        string dir = OldRecord(1);
        string target = Path.Combine(_dirs.Create("lw-sweep-verdicts"), "elsewhere.jsonl");
        File.WriteAllText(target, "before\n");
        _ = File.CreateSymbolicLink(Verdicts, target);

        Result r = Sweep("--apply");

        Assert.True(r.Code is 2, Show(r));
        Assert.Contains("the verdict file", r.Err, StringComparison.Ordinal);
        Assert.Equal("before\n", File.ReadAllText(target));
        Assert.True(Directory.Exists(dir));
    }

    // ---- what is never looked at ----

    [Fact]
    public void The_index_pointers_other_entries_and_the_v1_layout_are_untouched()
    {
        string v1Root = _dirs.Create("lw-sweep-v1");
        string v1Run = Path.Combine(v1Root, "runs", Id(5));
        _ = Directory.CreateDirectory(v1Run);
        File.WriteAllText(Path.Combine(v1Run, "status.json"), Ended(TimeSpan.FromDays(400)).ToJsonString());
        File.WriteAllText(Path.Combine(v1Run, "summary.json"), Summary(TimeSpan.FromDays(400)).ToJsonString());
        _ = Directory.CreateDirectory(Runs);
        File.WriteAllText(Path.Combine(Runs, "20260101-000000-1-r1.json"), StatusIndexRig.Pointer(v1Run, Id(5), parent: null, [], [], Now - TimeSpan.FromDays(400)).ToJsonString());
        File.WriteAllText(Path.Combine(Runs, ".tmp-0123456789abcdef"), "{}");
        string hidden = Path.Combine(Runs, ".hidden", Id(6));
        _ = Directory.CreateDirectory(hidden);
        File.WriteAllText(Path.Combine(hidden, "summary.json"), Summary(TimeSpan.FromDays(400)).ToJsonString());
        string odd = Path.Combine(Runs, "a@b@c", Id(7));
        _ = Directory.CreateDirectory(odd);
        File.WriteAllText(Path.Combine(odd, "summary.json"), Summary(TimeSpan.FromDays(400)).ToJsonString());
        File.WriteAllText(Path.Combine(Runs, "repo@file"), "a file with a track folder's name");
        string swept = OldRecord(1);
        string[] v1Before = StatusIndexRig.Snapshot(v1Root);

        Result r = Sweep("--apply");

        Assert.True(r.Code is 0, Show(r));
        Assert.False(Directory.Exists(swept));
        Assert.Equal(v1Before, StatusIndexRig.Snapshot(v1Root));
        Assert.Equal([".hidden", ".tmp-0123456789abcdef", "20260101-000000-1-r1.json", "a@b@c", "repo@file", TrackFolder],
            Directory.GetFileSystemEntries(Runs).Select(e => Path.GetFileName(e)).Order(StringComparer.Ordinal), StringComparer.Ordinal);
        Assert.True(File.Exists(Path.Combine(hidden, "summary.json")));
        Assert.True(File.Exists(Path.Combine(odd, "summary.json")));
        _ = Assert.Single(VerdictLines());
    }

    [Fact]
    public void Without_a_records_folder_there_is_nothing_to_sweep()
    {
        Result r = Sweep("--apply");

        Assert.True(r.Code is 0, Show(r));
        Assert.Contains("nothing to sweep", r.Out, StringComparison.Ordinal);
        Assert.False(File.Exists(Verdicts));
    }

    // ---- the age and the command line ----

    [Fact]
    public void The_default_age_is_30_days_and_a_record_of_exactly_that_age_is_kept()
    {
        string younger = Record(Id(1), Ended(TimeSpan.FromDays(29)), Summary(TimeSpan.FromDays(30) - TimeSpan.FromMinutes(1)));
        string exact = Record(Id(2), Ended(TimeSpan.FromDays(29)), Summary(TimeSpan.FromDays(30)));
        string older = Record(Id(3), Ended(TimeSpan.FromDays(29)), Summary(TimeSpan.FromDays(30) + TimeSpan.FromMinutes(1)));

        Result r = Sweep("--apply");

        Assert.True(r.Code is 0, Show(r));
        Assert.True(Directory.Exists(younger));
        Assert.True(Directory.Exists(exact));
        Assert.False(Directory.Exists(older));
        Assert.Contains("kept 0 live and 2 younger", r.Out, StringComparison.Ordinal);
    }

    [Fact]
    public void Older_than_days_0_sweeps_a_run_that_ended_a_minute_ago_and_36500_keeps_a_run_of_99_years()
    {
        string recent = Record(Id(1), Ended(TimeSpan.FromMinutes(1)), Summary(TimeSpan.FromMinutes(1)));
        string ancient = Record(Id(2), Ended(TimeSpan.FromDays(36000)), Summary(TimeSpan.FromDays(36000)));

        Result keep = Sweep("--apply", "--older-than-days", "36500");
        Result zero = Sweep("--older-than-days", "0", "--apply");

        Assert.True(keep.Code is 0, Show(keep));
        Assert.True(zero.Code is 0, Show(zero));
        Assert.False(Directory.Exists(recent));
        Assert.False(Directory.Exists(ancient));
        Assert.Contains("removed 0,", keep.Out, StringComparison.Ordinal);
        Assert.Contains("removed 2,", zero.Out, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("--older-than-days", "36501")]
    [InlineData("--older-than-days", "-1")]
    [InlineData("--older-than-days", "+5")]
    [InlineData("--older-than-days", " 5")]
    [InlineData("--older-than-days", "1.5")]
    [InlineData("--older-than-days", "ten")]
    [InlineData("--older-than-days", "")]
    [InlineData("--older-than-days", "99999999999")]
    [InlineData("--older-than-days")]
    [InlineData("--bogus")]
    [InlineData("apply")]
    public void A_bad_command_line_is_exit_2_and_sweeps_nothing(params string[] args)
    {
        string dir = OldRecord(1);

        Result r = Sweep([.. args, "--apply"]);

        Assert.True(r.Code is 2, Show(r));
        Assert.StartsWith("lean-worker sweep-runs: ", r.Err, StringComparison.Ordinal);
        Assert.True(Directory.Exists(dir));
        Assert.False(File.Exists(Verdicts));
    }

    [Fact]
    public void Parse_takes_the_bounds_and_defaults_to_30_days_without_apply()
    {
        Assert.Equal(new SweepRunsCommand.Settings(30, Apply: false), SweepRunsCommand.Parse([]));
        Assert.Equal(new SweepRunsCommand.Settings(0, Apply: true), SweepRunsCommand.Parse(["--older-than-days", "0", "--apply"]));
        Assert.Equal(new SweepRunsCommand.Settings(36500, Apply: false), SweepRunsCommand.Parse(["--older-than-days", "36500"]));
        Assert.Equal(new SweepRunsCommand.Settings(7, Apply: false), SweepRunsCommand.Parse(["--older-than-days", "007"]));
    }

    [Fact]
    public void Without_a_state_directory_the_sweep_is_exit_2()
    {
        using StringWriter output = new(CultureInfo.InvariantCulture);
        using StringWriter error = new(CultureInfo.InvariantCulture);

        int code = SweepRunsCommand.Run(["--apply"], output, error, new SweepRunsCommand.Host(StatusIndexRig.Env(), _clock, _proc.Fs));

        Assert.Equal(2, code);
        Assert.Contains("no state directory", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void A_second_sweep_while_one_holds_verdicts_jsonl_is_exit_2()
    {
        string dir = OldRecord(1);
        FileStreamOptions exclusive = new() { Mode = FileMode.OpenOrCreate, Access = FileAccess.ReadWrite, Share = FileShare.None };
        using FileStream held = new(Verdicts, exclusive);

        Result r = Sweep("--apply");

        Assert.True(r.Code is 2, Show(r));
        Assert.Contains("another sweep may hold it", r.Err, StringComparison.Ordinal);
        Assert.True(Directory.Exists(dir));
        Assert.Equal(0, held.Length);
    }
}
