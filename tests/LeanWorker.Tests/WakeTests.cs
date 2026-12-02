using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// P3-09 (spec K1, K2, plan G13, G16): the wake of a v2 run. Its id is <c>msg_lw</c> + the first 24 hex digits (lower
/// case) of SHA-256 of <c>&lt;track&gt;/&lt;run&gt;</c> (a fixed vector, and the same digits recomputed here), the same on
/// every call and per round (the run is the run dir's folder name); its text is exactly the run line, the report line and
/// the refused actions, cut at <see cref="Wake.MaxText"/> with <see cref="Wake.CutLine"/>, and holds nothing else (no
/// environment value, no task text).
/// </summary>
public sealed class WakeTests
{
    private const string Track = "repo/oc2";
    private const string Run = "20261202-101936-p3-09t";
    private const string RunDir = "/work/repo/.lean-worker/runs/" + Run;

    /// <summary>
    /// The id of <see cref="Track"/>/<see cref="Run"/>: SHA-256("repo/oc2/20261202-101936-p3-09t"), its first 24 hex
    /// digits.
    /// </summary>
    private const string KnownId = "msg_lw93e73a1fe04fda5504401664";

    private static string Recomputed(string track, string run) =>
        "msg_lw" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(track + "/" + run)))[..24].ToLowerInvariant();

    [Fact]
    public void K2_the_id_is_msg_lw_and_24_lowercase_hex_of_sha256_of_track_slash_run()
    {
        string id = Wake.IdOf(Track, Run);

        Assert.Equal(KnownId, id);
        Assert.Equal(Recomputed(Track, Run), id);
        Assert.Matches("^msg_lw[0-9a-f]{24}$", id);
    }

    [Fact]
    public void K2_the_id_is_the_same_on_every_call_and_for_every_wake_of_the_run()
    {
        Wake first = Wake.For(Track, RunDir, "success", 0, []);
        Wake again = Wake.For(Track, RunDir + "/", "error", 2, ["shell / bash: `rm`"]);

        Assert.Equal(first.Id, again.Id);
        Assert.Equal(first.Id, Wake.IdOf(Track, Run));
        Assert.Equal(Run, first.Run);
        Assert.Equal(Track, first.Track);
    }

    [Theory]
    [InlineData("repo/oc2", "20261202-101936-p3-09u")]
    [InlineData("repo/other", Run)]
    [InlineData("repo", Run)]
    public void K2_another_run_or_track_has_another_id(string track, string run)
    {
        Assert.NotEqual(Wake.IdOf(Track, Run), Wake.IdOf(track, run), StringComparer.Ordinal);
        Assert.Equal(Recomputed(track, run), Wake.IdOf(track, run));
    }

    [Fact]
    public void K2_the_wake_id_differs_from_the_worker_session_id_and_the_budget_steer_id()
    {
        string id = Wake.IdOf(Track, Run);

        Assert.Equal(SessionMeta.SessionId(Track, Run)["ses_lw".Length..], id["msg_lw".Length..]);
        Assert.NotEqual(SessionMeta.BudgetSteerId(Track, Run), id, StringComparer.Ordinal);
    }

    [Fact]
    public void K1_the_text_is_the_run_line_and_the_report_path_and_nothing_else_without_refusals()
    {
        Wake wake = Wake.For(Track, RunDir, "success", 0, []);

        Assert.Equal(
            "lean-worker run " + Run + " (track " + Track + ") ended: success, exit 0\nreport: " + RunDir + "/report.md",
            wake.Text());
        Assert.Equal(RunDir + "/report.md", wake.ReportPath);
    }

    [Fact]
    public void K1_the_text_names_the_status_the_exit_code_and_each_refused_line()
    {
        string[] refused = ["shell / bash: `rm -f a.cs`", "edit / write: `/etc/passwd`"];
        Wake wake = Wake.For(Track, RunDir, "permission-denied", 1, refused);

        Assert.Equal(
            [
                "lean-worker run " + Run + " (track " + Track + ") ended: permission-denied, exit 1",
                "report: " + RunDir + "/report.md",
                "refused actions:",
                "- shell / bash: `rm -f a.cs`",
                "- edit / write: `/etc/passwd`",
            ],
            wake.Text().Split('\n'));
    }

    [Fact]
    public void K1_a_text_over_32_KiB_is_cut_on_a_whole_line_and_ends_with_the_cut_line()
    {
        string[] refused = [.. Enumerable.Range(0, 200).Select(i => i.ToString("D3", CultureInfo.InvariantCulture) + " " + new string('x', 296))];
        Wake wake = Wake.For(Track, RunDir, "permission-denied", 1, refused);

        string text = wake.Text();
        string[] lines = text.Split('\n');

        Assert.Equal(32 * 1024, Wake.MaxText);
        Assert.True(text.Length <= Wake.MaxText, "length " + text.Length.ToString(CultureInfo.InvariantCulture));
        Assert.Equal(Wake.CutLine, lines[^1]);
        string[] items = [.. lines[3..^1]];
        Assert.InRange(items.Length, 100, 199);
        Assert.Equal(refused.Take(items.Length).Select(r => "- " + r), items, StringComparer.Ordinal);
        // The cut is not early: the next item and the cut line would not have fitted.
        string kept = text[..^Wake.CutLine.Length];
        Assert.True(kept.Length + ("- " + refused[items.Length] + "\n").Length + Wake.CutLine.Length + 1 > Wake.MaxText, "cut early at " + kept.Length.ToString(CultureInfo.InvariantCulture));
    }

    [Fact]
    public void K1_a_text_that_fits_is_not_cut()
    {
        string[] refused = [.. Enumerable.Range(0, 100).Select(i => i.ToString("D3", CultureInfo.InvariantCulture) + " " + new string('y', 296))];
        Wake wake = Wake.For(Track, RunDir, "success", 0, refused);

        string text = wake.Text();

        Assert.DoesNotContain(Wake.CutLine, text, StringComparison.Ordinal);
        Assert.Equal(103, text.Split('\n').Length);
    }

    [Theory]
    [InlineData("repo/oc2\nreport: /elsewhere", "repo/oc2\\u000Areport: /elsewhere")]
    [InlineData("repo/oc2\r\u001b[2J", "repo/oc2\\u000D\\u001B[2J")]
    [InlineData("repo/oc2<LS>x<RLO>y", "repo/oc2\\u2028x\\u202Ey")]
    public void Review_P3_09_m8_a_track_with_control_characters_or_a_newline_is_escaped_in_the_text(string spelled, string escaped)
    {
        // <LS> and <RLO> stand for U+2028 and U+202E (kept out of the source text).
        string track = spelled.Replace("<LS>", ((char)0x2028).ToString(), StringComparison.Ordinal).Replace("<RLO>", ((char)0x202E).ToString(), StringComparison.Ordinal);
        Wake wake = Wake.For(track, RunDir, "success", 0, []);

        string text = wake.Text();

        Assert.Equal("lean-worker run " + Run + " (track " + escaped + ") ended: success, exit 0\nreport: " + RunDir + "/report.md", text);
        Assert.Equal(2, text.Split('\n').Length);
        Assert.Equal(track, wake.Track);
    }

    [Fact]
    public void Review_P3_09_m8_a_report_path_with_control_characters_or_a_newline_is_escaped_in_the_text()
    {
        const string Root = "/work/re\npo\u001b]0;x\u0007/.lean-worker/runs/";
        Wake wake = Wake.For(Track, Root + Run, "error", 134, ["shell / bash: `rm`"]);

        string[] lines = wake.Text().Split('\n');

        Assert.Equal(
            [
                "lean-worker run " + Run + " (track " + Track + ") ended: error, exit 134",
                "report: /work/re\\u000Apo\\u001B]0;x\\u0007/.lean-worker/runs/" + Run + "/report.md",
                "refused actions:",
                "- shell / bash: `rm`",
            ],
            lines);
    }

    [Fact]
    public void G16_the_text_holds_no_environment_value_and_no_task_text()
    {
        Wake wake = Wake.For(Track, RunDir, "success", 0, ["shell / bash: `echo`"]);
        string text = wake.Text();

        foreach (string name in (string[])["HOME", "PATH", "USER", "OPENCODE_PASSWORD", "ANTHROPIC_API_KEY", "MSG_RELAY_NAME"])
        {
            string? value = Environment.GetEnvironmentVariable(name);
            Assert.False(value is { Length: > 3 } && text.Contains(value, StringComparison.Ordinal), name + "'s value is in the wake");
        }

        Assert.DoesNotContain("task", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("password", text, StringComparison.OrdinalIgnoreCase);
        // The run line, the report line, the heading and the one refused line.
        Assert.Equal(4, text.Split('\n').Length);
    }
}
