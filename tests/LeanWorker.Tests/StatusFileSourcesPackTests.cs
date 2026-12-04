using System.Globalization;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The file sources of `status` at their limits (#265, #275): m6, a wake-log tail cut at ReadLimit and open wakes dropped
/// past MaxOpen are header problems; m7, an open refused while a writer holds the log is tried again, a read that still
/// fails is marked failed and the watch shows it with the last good set; m8, records past MaxRecords are a header
/// problem; #275, a transcript's read is kept per (path, size, mtime) in the watch's bounded cache.
/// </summary>
[UnsupportedOSPlatform("windows")]
public sealed class StatusFileSourcesPackTests : IDisposable
{
    private const int Pid = 4242;

    private static readonly DateTimeOffset _startedAt = StatusDocs.Now - TimeSpan.FromMinutes(10);

    private static readonly DateTimeOffset _boot = _startedAt - TimeSpan.FromHours(1);

    private readonly TempDirs _dirs = new();

    public void Dispose() => _dirs.Dispose();

    private static StatusReader Reader(FakeProcRoot proc) => new(proc.Fs, new FakeClock(StatusDocs.Now), FakeProcRoot.DefaultBoot);

    private (string State, string Log) NewLog(string text)
    {
        string state = _dirs.Create("lw-pack-files");
        string log = UndeliveredLog.PathIn(state);
        _ = Directory.CreateDirectory(Path.GetDirectoryName(log)!);
        File.WriteAllText(log, text);
        return (state, log);
    }

    private static string WakeOf(int n) => StatusMergeTests.WakeLine("run-" + n.ToString(CultureInfo.InvariantCulture), "undelivered", "msg_lw" + n.ToString("D4", CultureInfo.InvariantCulture));

    private static StatusSources.Files Read(string state, FakeProcRoot proc, ClaudeRecordSource.FillCache? cache = null, Func<ContextLine?>? lines = null) =>
        new StatusSources(connect: null, state, configProblem: null) { ContextLines = lines ?? (() => null) }.ReadAll(Reader(proc), cache);

    // ---- #265 m6: the wake log's limits

    [Fact]
    public void A_wake_log_over_ReadLimit_says_its_tail_was_cut()
    {
        StringBuilder text = new();
        string pad = "{\"pad\":\"" + new string('x', 1000) + "\"}\n";
        while (text.Length <= UndeliveredWakes.ReadLimit)
        {
            _ = text.Append(pad);
        }

        _ = text.Append(WakeOf(1)).Append('\n');
        (string state, _) = NewLog(text.ToString());
        using FakeProcRoot proc = new();

        UndeliveredWakes wakes = Read(state, proc).Wakes;

        _ = Assert.Single(wakes.Open);
        Assert.Equal("undelivered.jsonl is over 1 MiB: only its last 1 MiB read, older open wakes may be missing", wakes.Problem);
        Assert.False(wakes.Failed);
    }

    [Fact]
    public void Open_wakes_past_MaxOpen_are_counted_in_the_problem()
    {
        (string state, _) = NewLog(string.Join('\n', Enumerable.Range(0, UndeliveredWakes.MaxOpen + 2).Select(n => WakeOf(n))) + "\n");
        using FakeProcRoot proc = new();

        UndeliveredWakes wakes = Read(state, proc).Wakes;

        Assert.Equal(UndeliveredWakes.MaxOpen, wakes.Open.Count);
        Assert.Equal("2 older open wakes of undelivered.jsonl not shown (at most 1000)", wakes.Problem);
    }

    [Fact]
    public void A_wake_log_within_its_limits_has_no_problem()
    {
        (string state, _) = NewLog(WakeOf(1) + "\n" + WakeOf(2) + "\n");
        using FakeProcRoot proc = new();

        UndeliveredWakes wakes = Read(state, proc).Wakes;

        Assert.Equal(2, wakes.Open.Count);
        Assert.Null(wakes.Problem);
    }

    // ---- #265 m7: the open retried, the last good set kept

    [Fact]
    public void An_open_refused_while_a_writer_holds_the_log_for_a_moment_is_tried_again()
    {
        (string state, string log) = NewLog(WakeOf(1) + "\n");
        using FakeProcRoot proc = new();
        // A writer's lock (FileShare.None is an exclusive lock here), let go 10 ms later: within the retries' ~75 ms.
        using FileStream held = new(log, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Thread release = new(() =>
        {
            Thread.Sleep(10);
            held.Dispose();
        });
        release.Start();

        UndeliveredWakes wakes = Read(state, proc).Wakes;
        release.Join();

        _ = Assert.Single(wakes.Open);
        Assert.Null(wakes.Problem);
        Assert.False(wakes.Failed);
    }

    [Fact]
    public void A_read_that_still_fails_is_marked_failed_and_shown_with_the_last_good_set()
    {
        (string state, string log) = NewLog(WakeOf(1) + "\n");
        using FakeProcRoot proc = new();
        UndeliveredWakes good = Read(state, proc).Wakes;
        UndeliveredWakes failed;
        using (new FileStream(log, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            failed = Read(state, proc).Wakes;
        }

        UndeliveredWakes shown = failed.KeepingLast(good);

        Assert.False(good.Failed);
        Assert.True(failed.Failed);
        Assert.Empty(failed.Open);
        Assert.Equal("undelivered.jsonl cannot be read", failed.Problem);
        Assert.Equal(good.Open, shown.Open);
        Assert.Equal("undelivered.jsonl cannot be read; its last good read shown", shown.Problem);
        // A good read is shown as it is, never with an older set.
        Assert.Same(good, good.KeepingLast(failed));
    }

    // ---- #265 m8: the records' limit

    [Fact]
    public void Records_past_MaxRecords_are_a_header_problem()
    {
        string state = _dirs.Create("lw-pack-records");
        string folder = Path.Combine(state, ClaudeRecordSource.FolderName);
        _ = Directory.CreateDirectory(folder);
        for (int i = 0; i <= ClaudeRecordSource.MaxRecords; i++)
        {
            File.WriteAllText(Path.Combine(folder, "r" + i.ToString("D3", CultureInfo.InvariantCulture) + ".json"), "{}");
        }

        using FakeProcRoot proc = new();

        StatusSources.Files files = Read(state, proc);
        StatusMerge.Inputs inputs = StatusMergeTests.Inputs(server: null, files.Wakes, [.. files.Records]) with { RecordsProblem = files.RecordsProblem };
        StatusScope.Listing merged = StatusMerge.Merge(StatusMergeTests.Listing(since: null), inputs, new StatusMerge.Scope(ExtraRows: true, Track: null));

        Assert.Equal(ClaudeRecordSource.MaxRecords, files.Records.Count);
        Assert.Equal("1 Claude records not read (at most 200)", files.RecordsProblem);
        Assert.Contains("1 Claude records not read (at most 200)", merged.Note, StringComparison.Ordinal);
    }

    // ---- #275: the transcript's read cached per (path, size, mtime)

    private (string State, string Transcript, ContextLineFiles Lines) RunningRecord(long tokens)
    {
        ContextLineFiles files = new ContextLineFiles().WriteShipped(new JsonObject
        {
            ["schema"] = 1,
            ["default"] = 0.40,
            ["models"] = new JsonObject { ["anthropic/claude-test-1"] = new JsonObject { ["window"] = 1000 } },
        }.ToJsonString());
        string transcript = Path.Combine(files.Root, "t.jsonl");
        File.WriteAllText(transcript, ClaudeTranscriptFillTests.CallOf("a", tokens, "claude-test-1") + "\n");
        string state = _dirs.Create("lw-pack-fill");
        string folder = Path.Combine(state, ClaudeRecordSource.FolderName);
        _ = Directory.CreateDirectory(folder);
        JsonObject record = new()
        {
            ["schema"] = 1,
            ["track"] = "repo",
            ["sessionId"] = "c0ffee",
            ["pid"] = Pid,
            ["startedAt"] = StatusDocs.Stamp(_startedAt),
            ["startTicks"] = FakeProcRoot.TicksAt(_boot, _startedAt),
            ["bootId"] = FakeProcRoot.DefaultBoot,
            ["transcriptPath"] = transcript,
        };
        File.WriteAllText(Path.Combine(folder, "repo.json"), record.ToJsonString());
        return (state, transcript, files);
    }

    private static FakeProcRoot LiveProc()
    {
        FakeProcRoot proc = new();
        proc.Boot(_boot);
        proc.Add(Pid, FakeProcRoot.TicksAt(_boot, _startedAt));
        return proc;
    }

    [Fact]
    public void An_unchanged_transcript_is_not_read_again_and_a_changed_one_is()
    {
        (string state, string transcript, ContextLineFiles lines) = RunningRecord(250);
        using ContextLineFiles owned = lines;
        using FakeProcRoot proc = LiveProc();
        ClaudeRecordSource.FillCache cache = new();
        string? first = Read(state, proc, cache, () => lines.Load()).Records.Single().Fill;
        // The same size and mtime with other content: the kept read is used (it is not read again).
        DateTime mtime = File.GetLastWriteTimeUtc(transcript);
        File.WriteAllText(transcript, ClaudeTranscriptFillTests.CallOf("a", 900, "claude-test-1") + "\n");
        File.SetLastWriteTimeUtc(transcript, mtime);
        string? kept = Read(state, proc, cache, () => lines.Load()).Records.Single().Fill;
        string? uncached = Read(state, proc, cache: null, () => lines.Load()).Records.Single().Fill;
        File.SetLastWriteTimeUtc(transcript, mtime + TimeSpan.FromSeconds(1));
        string? changed = Read(state, proc, cache, () => lines.Load()).Records.Single().Fill;

        Assert.Equal(("25%", "25%", "90%!", "90%!"), (first, kept, uncached, changed));
        Assert.Equal(1, cache.Count);
    }

    [Fact]
    public void The_fill_cache_holds_at_most_MaxRecords_paths_and_drops_the_least_recently_used()
    {
        ClaudeRecordSource.FillCache cache = new();
        DateTime mtime = new(2026, 11, 22, 12, 0, 0, DateTimeKind.Utc);
        for (int i = 0; i < ClaudeRecordSource.MaxRecords; i++)
        {
            cache.Put("/t/" + i.ToString(CultureInfo.InvariantCulture), 10, mtime, fill: null);
        }

        // Path 0 used again: path 1 is the least recently used.
        bool usedAgain = cache.TryGet("/t/0", 10, mtime, out _);
        cache.Put("/t/new", 10, mtime, fill: null);

        Assert.True(usedAgain);
        Assert.Equal(ClaudeRecordSource.MaxRecords, cache.Count);
        Assert.True(cache.TryGet("/t/0", 10, mtime, out _));
        Assert.False(cache.TryGet("/t/1", 10, mtime, out _));
        Assert.True(cache.TryGet("/t/new", 10, mtime, out _));
        Assert.False(cache.TryGet("/t/0", 11, mtime, out _));
        Assert.False(cache.TryGet("/t/0", 10, mtime + TimeSpan.FromTicks(1), out _));
    }
}
