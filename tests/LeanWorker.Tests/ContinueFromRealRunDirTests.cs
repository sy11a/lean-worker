using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// Spec W4 (P3-07, fix round 2): <c>--continue-from</c> by run id uses the real run dir it validated, never the
/// pointer's own path. A pointer whose path reaches the run dir through a linked parent that is itself accepted (a runs
/// root, or its runs folder, given through a link) resolves to the real run dir; two pointers of one real run dir are one
/// run dir; two real run dirs stay the exit-2 refusal; and a linked parent swapped for another run dir after the check is
/// not followed: the report handed on is the validated one.
/// </summary>
public sealed class ContinueFromRealRunDirTests : IDisposable
{
    private const string RunId = "20261201-120000-job";

    private static readonly DateTimeOffset _started = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly TempDirs _dirs = new();

    public void Dispose() => _dirs.Dispose();

    private static Func<string, string?> EnvOf(string state) =>
        name => name == StatusIndex.StateDirVariable ? state : null;

    private static void Point(string state, string runDir, int round = 1)
    {
        string folder = StatusIndex.Folder(EnvOf(state))!;
        JsonObject pointer = StatusIndex.Pointer(_started, runDir, "chain-1", parentRun: null, ["claude-session:s1"],
            new JsonObject { ["pid"] = 41233, ["start_ticks"] = 7432110, ["boot_id"] = "b" });
        _ = StatusIndex.Write(folder, StatusIndex.FileName(_started, 41233, round), pointer);
    }

    /// <summary>
    /// The run dir <paramref name="parts"/> names, made, with a status.json naming <see cref="RunId"/> and a report.md
    /// holding <paramref name="report"/>.
    /// </summary>
    private static string Recorded(string report, params string[] parts)
    {
        string dir = Path.Combine(parts);
        _ = Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, RunStatus.FileName), new JsonObject { ["run"] = new JsonObject { ["id"] = RunId } }.ToJsonString());
        File.WriteAllText(Path.Combine(dir, ContinueFrom.ReportFile), report);
        return dir;
    }

    /// <summary>
    /// A runs root reached through a link (<c>&lt;link&gt;</c> → <c>&lt;real&gt;</c>), with a recorded run dir in the real
    /// root's runs folder. Returns the link, the pointer path through it and the real run dir.
    /// </summary>
    private (string Link, string Pointer, string Real) LinkedRoot(string report = "r")
    {
        string real = _dirs.Create("lw-cfr-real");
        string runDir = Recorded(report, real, "runs", RunId);
        string link = Path.Combine(_dirs.Create("lw-cfr-links"), "root");
        _ = Directory.CreateSymbolicLink(link, real);
        return (link, Path.Combine(link, "runs", RunId), ResolvedPath.Of(runDir));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_pointer_through_a_linked_runs_root_resolves_to_the_real_run_dir(bool rootGivenAsLink)
    {
        string state = _dirs.Create("lw-cfr-state");
        (string link, string pointer, string real) = LinkedRoot();
        Point(state, pointer);
        string root = rootGivenAsLink ? link : Path.GetDirectoryName(Path.GetDirectoryName(real))!;

        string resolved = ContinueFrom.Resolve(RunId, EnvOf(state), [root]);

        Assert.Equal(real, resolved);
        Assert.NotEqual(pointer, resolved, StringComparer.Ordinal);
    }

    [Fact]
    public void A_pointer_through_a_linked_track_folder_resolves_to_the_real_run_dir()
    {
        string state = _dirs.Create("lw-cfr-state");
        string runDir = Recorded("r", state, "runs", "real@oc2", RunId);
        string linkedTrack = Path.Combine(state, "runs", "repo@oc2");
        _ = Directory.CreateSymbolicLink(linkedTrack, Path.Combine(state, "runs", "real@oc2"));
        Point(state, Path.Combine(linkedTrack, RunId));

        Assert.Equal(ResolvedPath.Of(runDir), ContinueFrom.Resolve(RunId, EnvOf(state)));
    }

    [Fact]
    public void AcceptedRun_returns_the_validated_real_path_and_Accepted_is_true_exactly_when_it_is_not_null()
    {
        string state = _dirs.Create("lw-cfr-state");
        string folder = StatusIndex.Folder(EnvOf(state))!;
        (string link, string pointer, string real) = LinkedRoot();
        string stranger = Recorded("r", _dirs.Create("lw-cfr-stranger"), "runs", RunId);

        Assert.Equal(real, ContinueFrom.AcceptedRun(pointer, RunId, folder, [link]));
        Assert.Equal(real, ContinueFrom.AcceptedRun(real, RunId, folder, [link]));
        Assert.True(ContinueFrom.Accepted(pointer, RunId, folder, [link]));
        Assert.Null(ContinueFrom.AcceptedRun(stranger, RunId, folder, [link]));
        Assert.False(ContinueFrom.Accepted(stranger, RunId, folder, [link]));
        Assert.Null(ContinueFrom.AcceptedRun(pointer, "20261201-120000-other", folder, [link]));
        Assert.False(ContinueFrom.Accepted(pointer, "20261201-120000-other", folder, [link]));
    }

    [Fact]
    public void Two_pointers_whose_paths_differ_but_share_one_real_run_dir_are_one_run_dir()
    {
        string state = _dirs.Create("lw-cfr-state");
        (string link, string pointer, string real) = LinkedRoot();
        Point(state, pointer, round: 1);
        Point(state, real, round: 2);

        Assert.Equal(real, ContinueFrom.Resolve(RunId, EnvOf(state), [link]));
    }

    [Fact]
    public void Two_different_real_run_dirs_stay_refused_when_one_is_reached_through_a_link()
    {
        string state = _dirs.Create("lw-cfr-state");
        (string link, string pointer, string real) = LinkedRoot();
        string v2 = ResolvedPath.Of(Recorded("r", state, "runs", "repo@oc2", RunId));
        Point(state, pointer, round: 1);
        Point(state, v2, round: 2);

        LaunchException ex = Assert.Throws<LaunchException>(() => ContinueFrom.Resolve(RunId, EnvOf(state), [link]));

        Assert.StartsWith("--continue-from " + RunId + ": the run index names 2 run dirs for that run id (", ex.Message, StringComparison.Ordinal);
        Assert.Contains(real, ex.Message, StringComparison.Ordinal);
        Assert.Contains(v2, ex.Message, StringComparison.Ordinal);
        Assert.EndsWith("); pass the run dir instead", ex.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// The pointer reaches run dir A through a link (the runs root itself, or its runs folder); after Resolve the link is
    /// swapped for one to run dir B, whose report.md differs. The report handed on is A's.
    /// </summary>
    [Theory]
    [InlineData("the runs root")]
    [InlineData("its runs folder")]
    public void A_linked_parent_swapped_after_the_check_is_not_followed_and_the_validated_report_is_handed_on(string linked)
    {
        string state = _dirs.Create("lw-cfr-state");
        string a = _dirs.Create("lw-cfr-a");
        string b = _dirs.Create("lw-cfr-b");
        _ = Recorded("the validated report", a, "runs", RunId);
        _ = Recorded("a swapped-in report", b, "runs", RunId);
        string root = linked is "the runs root" ? Path.Combine(_dirs.Create("lw-cfr-links"), "root") : _dirs.Create("lw-cfr-root");
        string link = linked is "the runs root" ? root : Path.Combine(root, "runs");
        string from = linked is "the runs root" ? string.Empty : "runs";
        _ = Directory.CreateSymbolicLink(link, Path.Combine(a, from));
        Point(state, Path.Combine(root, "runs", RunId));

        string resolved = ContinueFrom.Resolve(RunId, EnvOf(state), [root]);
        File.Delete(link);
        _ = Directory.CreateSymbolicLink(link, Path.Combine(b, from));
        string inbox = Path.Combine(_dirs.Create("lw-cfr-inbox"), "inbox", "job");

        Assert.Equal(ResolvedPath.Of(Path.Combine(a, "runs", RunId)), resolved);
        Assert.Equal("the validated report", File.ReadAllText(ContinueFrom.CopyReport(resolved, inbox)));
        Assert.Equal("the validated report", new Options { ContinueFrom = resolved }.PreviousReportText());
    }
}
