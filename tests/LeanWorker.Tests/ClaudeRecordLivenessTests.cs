using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// A Claude record's liveness (spec T5; P3-10 review M5) over a fake /proc with a boot time and a fixed tick rate: a
/// live pid is running only when its process started no later than the record's startedAt (2 s of slack); a process
/// started after it holds a reused pid (lost); without startedAt, without a boot time or without a tick rate the start
/// cannot be compared (stale, never running unverified); a pid that is gone is lost. A record with startTicks and bootId
/// (P3-11, #268) is compared with them directly: same boot and ticks running, other ticks or another boot lost, a wall-clock
/// step changes nothing; without both it keeps the startedAt rule. The fill (C4) of a running record comes from its
/// transcript (none for a missing, non-regular or linked path), and a refused session's <c>.taken.</c> file is a row
/// marked <c>track-taken (held by &lt;id&gt;)</c>.
/// </summary>
public sealed class ClaudeRecordLivenessTests : IDisposable
{
    private const int Pid = 4242;

    private static readonly DateTimeOffset _startedAt = StatusDocs.Now - TimeSpan.FromMinutes(10);

    private static readonly DateTimeOffset _boot = _startedAt - TimeSpan.FromHours(1);

    /// <summary>
    /// The start ticks of a ticked record's process (P3-11): it started exactly at the record's startedAt.
    /// </summary>
    private static readonly long _ticks = FakeProcRoot.TicksAt(_boot, _startedAt);

    private readonly TempDirs _dirs = new();

    /// <summary>
    /// The reader's clock: now, unless a test steps it.
    /// </summary>
    private readonly FakeClock _clock = new(StatusDocs.Now);

    public void Dispose() => _dirs.Dispose();

    /// <summary>
    /// The one record of a state directory holding it, read as `status` reads it.
    /// </summary>
    private ClaudeRecordSource.Record ReadOne(ProcFs fs, bool withStartedAt = true)
    {
        JsonObject record = new() { ["schema"] = 1, ["track"] = "repo", ["sessionId"] = "c0ffee", ["pid"] = Pid };
        if (withStartedAt)
        {
            record["startedAt"] = StatusDocs.Stamp(_startedAt);
        }

        return Assert.Single(ReadAll(fs, [("repo.json", record)]));
    }

    /// <summary>
    /// The records of a state directory holding <paramref name="files"/>, read as `status` reads them with the reader's
    /// clock (<see cref="_clock"/>) and the context line <paramref name="lines"/> (default: none).
    /// </summary>
    private List<ClaudeRecordSource.Record> ReadAll(ProcFs fs, (string Name, JsonObject Content)[] files, Func<ContextLine?>? lines = null,
        string? currentBoot = FakeProcRoot.DefaultBoot)
    {
        string state = _dirs.Create("lw-records");
        string folder = Path.Combine(state, ClaudeRecordSource.FolderName);
        _ = Directory.CreateDirectory(folder);
        foreach ((string name, JsonObject content) in files)
        {
            File.WriteAllText(Path.Combine(folder, name), content.ToJsonString());
        }

        StatusReader reader = new(fs, _clock, currentBoot);
        (_, List<ClaudeRecordSource.Record> records) = new StatusSources(connect: null, state, configProblem: null) { ContextLines = lines ?? (() => null) }.ReadFiles(reader);
        return records;
    }

    [Theory]
    [InlineData(-3600, StatusStates.Running)]
    [InlineData(-60, StatusStates.Running)]
    [InlineData(0, StatusStates.Running)]
    [InlineData(1, StatusStates.Running)]
    [InlineData(5, StatusStates.Lost)]
    [InlineData(60, StatusStates.Lost)]
    public void A_live_pid_is_running_only_when_its_process_started_before_the_record(int startedSecondsAfterRecord, string state)
    {
        using FakeProcRoot proc = new();
        proc.Boot(_boot);
        proc.Add(Pid, FakeProcRoot.TicksAt(_boot, _startedAt + TimeSpan.FromSeconds(startedSecondsAfterRecord)));

        ClaudeRecordSource.Record record = ReadOne(proc.Fs);

        Assert.Equal(state, record.State);
        if (state is StatusStates.Lost)
        {
            Assert.Contains("pid reused", record.Problem, StringComparison.Ordinal);
        }
        else
        {
            Assert.Null(record.Problem);
        }
    }

    [Theory]
    [InlineData("no startedAt", "the record has no startedAt")]
    [InlineData("no boot time", "its process's start time cannot be read")]
    [InlineData("no tick rate", "its process's start time cannot be read")]
    public void A_start_that_cannot_be_compared_is_stale_never_running(string why, string problem)
    {
        using FakeProcRoot proc = new();
        if (why is not "no boot time")
        {
            proc.Boot(_boot);
        }

        proc.Add(Pid, FakeProcRoot.TicksAt(_boot, _startedAt - TimeSpan.FromMinutes(1)));
        ProcFs fs = why is "no tick rate" ? new ProcFs(proc.Root) { TicksPerSecond = null } : proc.Fs;

        ClaudeRecordSource.Record record = ReadOne(fs, withStartedAt: why is not "no startedAt");

        Assert.Equal(StatusStates.Stale, record.State);
        Assert.StartsWith(problem, record.Problem, StringComparison.Ordinal);
    }

    [Fact]
    public void A_pid_that_is_gone_is_lost()
    {
        using FakeProcRoot proc = new();
        proc.Boot(_boot);

        ClaudeRecordSource.Record record = ReadOne(proc.Fs);

        Assert.Equal(StatusStates.Lost, record.State);
    }

    // ---- start ticks and boot id (P3-11, #268)

    private static JsonObject Ticked(long? ticks = null, string? boot = FakeProcRoot.DefaultBoot, string? transcript = null, string? takenBy = null, string session = "c0ffee")
    {
        JsonObject o = new()
        {
            ["schema"] = 1,
            ["track"] = "repo",
            ["sessionId"] = session,
            ["pid"] = Pid,
            ["startedAt"] = StatusDocs.Stamp(_startedAt),
            ["startTicks"] = ticks ?? _ticks,
        };
        if (boot is not null)
        {
            o["bootId"] = boot;
        }

        if (transcript is not null)
        {
            o["transcriptPath"] = transcript;
        }

        if (takenBy is not null)
        {
            o["takenBy"] = takenBy;
        }

        return o;
    }

    private static FakeProcRoot LiveProc()
    {
        FakeProcRoot proc = new();
        proc.Boot(_boot);
        proc.Add(Pid, _ticks);
        return proc;
    }

    [Theory]
    [InlineData("same boot and ticks", StatusStates.Running, null)]
    [InlineData("other ticks", StatusStates.Lost, "its pid now belongs to another process (pid reused)")]
    [InlineData("other boot", StatusStates.Lost, "the record is from an earlier boot")]
    [InlineData("pid gone", StatusStates.Lost, null)]
    public void A_record_with_ticks_and_boot_id_is_compared_with_them_directly(string how, string state, string? problem)
    {
        using FakeProcRoot proc = LiveProc();
        if (how is "pid gone")
        {
            proc.Remove(Pid);
        }

        JsonObject record = how switch
        {
            "other ticks" => Ticked(_ticks + 1),
            "other boot" => Ticked(boot: "boot-B"),
            _ => Ticked(),
        };

        ClaudeRecordSource.Record read = Assert.Single(ReadAll(proc.Fs, [("repo.json", record)]));

        Assert.Equal((state, problem), (read.State, read.Problem));
        Assert.Equal((_ticks + (how is "other ticks" ? 1 : 0), how is "other boot" ? "boot-B" : FakeProcRoot.DefaultBoot), (read.StartTicks!.Value, read.BootId));
    }

    [Fact]
    public void A_ticked_record_without_a_current_boot_id_is_stale()
    {
        using FakeProcRoot proc = LiveProc();

        ClaudeRecordSource.Record read = Assert.Single(ReadAll(proc.Fs, [("repo.json", Ticked())], currentBoot: null));

        Assert.Equal((StatusStates.Stale, "the current boot id cannot be read"), (read.State, read.Problem));
    }

    [Theory]
    [InlineData(3600)]
    [InlineData(60)]
    [InlineData(3)]
    [InlineData(-3600)]
    public void A_wall_clock_step_does_not_turn_a_live_ticked_record_lost(int stepSeconds)
    {
        // A wall-clock step moves the boot time /proc/stat reports (btime) and the reader's clock; the ticks and the boot
        // id stay. The startedAt rule would read the process as started stepSeconds after the record.
        using FakeProcRoot proc = new();
        proc.Boot(_boot + TimeSpan.FromSeconds(stepSeconds));
        proc.Add(Pid, _ticks);
        _clock.StepWall(TimeSpan.FromSeconds(stepSeconds));

        ClaudeRecordSource.Record read = Assert.Single(ReadAll(proc.Fs, [("repo.json", Ticked())]));

        Assert.Equal(StatusStates.Running, read.State);
        Assert.Null(read.Problem);
    }

    [Theory]
    [InlineData("no ticks")]
    [InlineData("no boot id")]
    public void A_record_without_both_ticks_and_boot_id_keeps_the_startedAt_rule(string how)
    {
        using FakeProcRoot proc = new();
        proc.Boot(_boot);
        // Started a minute after the record: a reused pid by the startedAt rule, whatever ticks the record holds.
        long later = FakeProcRoot.TicksAt(_boot, _startedAt + TimeSpan.FromMinutes(1));
        proc.Add(Pid, later);
        JsonObject record = Ticked(later, boot: how is "no boot id" ? null : FakeProcRoot.DefaultBoot);
        if (how is "no ticks")
        {
            _ = record.Remove("startTicks");
        }

        ClaudeRecordSource.Record read = Assert.Single(ReadAll(proc.Fs, [("repo.json", record)]));

        Assert.Equal(StatusStates.Lost, read.State);
        Assert.Equal("its pid now belongs to a process started after the record (pid reused)", read.Problem);
    }

    // ---- the fill (C4)

    private static ContextLineFiles Lines()
    {
        return new ContextLineFiles().WriteShipped(new JsonObject
        {
            ["schema"] = 1,
            ["default"] = 0.40,
            ["models"] = new JsonObject { ["anthropic/claude-test-1"] = new JsonObject { ["window"] = 1000 } },
        }.ToJsonString());
    }

    private static string WriteTranscript(string folder, long tokens)
    {
        string path = Path.Combine(folder, "t.jsonl");
        File.WriteAllText(path, ClaudeTranscriptFillTests.CallOf("a", tokens, "claude-test-1") + "\n");
        return path;
    }

    [Theory]
    [InlineData(250, "25%")]
    [InlineData(399, "40%")]
    [InlineData(400, "40%!")]
    [InlineData(900, "90%!")]
    public void A_running_record_shows_the_fill_of_its_transcript(long tokens, string fill)
    {
        using ContextLineFiles files = Lines();
        using FakeProcRoot proc = LiveProc();
        string transcript = WriteTranscript(files.Root, tokens);

        ClaudeRecordSource.Record read = Assert.Single(ReadAll(proc.Fs, [("repo.json", Ticked(transcript: transcript))], lines: () => files.Load()));

        Assert.Equal(StatusStates.Running, read.State);
        Assert.Equal(transcript, read.TranscriptPath);
        Assert.Equal(fill, read.Fill);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("a folder")]
    [InlineData("a link")]
    [InlineData("relative")]
    [InlineData("lost record")]
    [InlineData("no context line")]
    [InlineData("no call")]
    public void No_fill_without_a_running_record_and_a_readable_regular_transcript(string how)
    {
        using ContextLineFiles files = Lines();
        using FakeProcRoot proc = LiveProc();
        string written = WriteTranscript(files.Root, 250);
        string link = Path.Combine(files.Root, "link.jsonl");
        _ = File.CreateSymbolicLink(link, written);
        string transcript = how switch
        {
            "missing" => Path.Combine(files.Root, "none.jsonl"),
            "a folder" => Directory.CreateDirectory(Path.Combine(files.Root, "folder.jsonl")).FullName,
            "a link" => link,
            "relative" => "t.jsonl",
            _ => written,
        };
        if (how is "lost record")
        {
            proc.Remove(Pid);
        }
        else if (how is "no call")
        {
            File.WriteAllText(written, "{\"type\":\"user\"}\n");
        }

        Func<ContextLine?> lines = how is "no context line" ? () => null : () => files.Load();

        ClaudeRecordSource.Record read = Assert.Single(ReadAll(proc.Fs, [("repo.json", Ticked(transcript: transcript))], lines: lines));

        Assert.Null(read.Fill);
        Assert.Equal(how is "lost record" ? StatusStates.Lost : StatusStates.Running, read.State);
        Assert.Null(read.Problem);
    }

    [Fact]
    public void The_context_line_is_read_once_and_only_for_a_running_record_with_a_transcript()
    {
        using ContextLineFiles files = Lines();
        using FakeProcRoot proc = LiveProc();
        string transcript = WriteTranscript(files.Root, 250);
        ContextLine line = files.Load();
        int asked = 0;

        List<ClaudeRecordSource.Record> two = ReadAll(proc.Fs, [("a.json", Ticked(transcript: transcript, session: "s1")), ("b.json", Ticked(transcript: transcript, session: "s2"))],
            lines: () => ++asked > 0 ? line : null);
        Assert.Equal(["25%", "25%"], two.Select(r => r.Fill), StringComparer.Ordinal);
        Assert.Equal(1, asked);

        _ = ReadAll(proc.Fs, [("a.json", Ticked(session: "s1"))], lines: () => ++asked > 0 ? line : null);
        Assert.Equal(1, asked);
    }

    // ---- a refused session's file (plan G8)

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_taken_file_is_a_marked_row_of_its_track_with_the_pid_rule(bool live)
    {
        using FakeProcRoot proc = LiveProc();
        if (!live)
        {
            proc.Remove(Pid);
        }

        ClaudeRecordSource.Record read = Assert.Single(ReadAll(proc.Fs, [("repo.taken.0123abcd.json", Ticked(takenBy: "sess-holder", session: "sess-refused"))]));
        Assert.Equal("sess-holder", read.TakenBy);
        Assert.Equal(live ? StatusStates.Running : StatusStates.Lost, read.State);

        StatusMerge.Inputs inputs = StatusMergeTests.Inputs(server: null, wakes: null, read);
        StatusScope.Listing merged = StatusMerge.Merge(StatusMergeTests.Listing(since: null), inputs, new StatusMerge.Scope(ExtraRows: true, Track: null));
        if (!live)
        {
            // #271: a lost .taken. file is no row; it is counted in the header instead (the hook removes the file).
            Assert.Empty(merged.Rows);
            Assert.Equal("1 lost track-taken records not shown", merged.Note);
            Assert.True(StatusMerge.DeadTaken(read));
            return;
        }

        StatusRow row = Assert.Single(merged.Rows);
        Assert.Equal("claude sess-refused", row.Name);
        Assert.Equal([StatusMerge.TakenMark + " (held by sess-holder)"], row.Marks, StringComparer.Ordinal);
        Assert.Equal("track-taken", StatusMerge.TakenMark);
        Assert.True(row.Attention);
        StatusMerge.Cells cells = Assert.Single(StatusMerge.Fill(merged.Rows, inputs)).Unified!;
        Assert.Equal(("repo", "claude"), (cells.Track, cells.Role));
        Assert.StartsWith("! track-taken (held by sess-holder); ", cells.Note, StringComparison.Ordinal);
    }

    [Fact]
    public void A_plain_record_has_no_mark()
    {
        using FakeProcRoot proc = LiveProc();

        ClaudeRecordSource.Record read = Assert.Single(ReadAll(proc.Fs, [("repo.json", Ticked())]));
        StatusMerge.Inputs inputs = StatusMergeTests.Inputs(server: null, wakes: null, read);
        StatusRow row = Assert.Single(StatusMerge.Merge(StatusMergeTests.Listing(since: null), inputs, new StatusMerge.Scope(ExtraRows: true, Track: null)).Rows);

        Assert.Null(read.TakenBy);
        Assert.Empty(row.Marks);
        Assert.False(row.Attention);
    }
}
