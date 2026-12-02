using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// A Claude record's liveness (spec T5; P3-10 review M5) over a fake /proc with a boot time and a fixed tick rate: a
/// live pid is running only when its process started no later than the record's startedAt (2 s of slack); a process
/// started after it holds a reused pid (lost); without startedAt, without a boot time or without a tick rate the start
/// cannot be compared (stale, never running unverified); a pid that is gone is lost.
/// </summary>
public sealed class ClaudeRecordLivenessTests : IDisposable
{
    private const int Pid = 4242;

    private static readonly DateTimeOffset _startedAt = StatusDocs.Now - TimeSpan.FromMinutes(10);

    private static readonly DateTimeOffset _boot = _startedAt - TimeSpan.FromHours(1);

    private readonly TempDirs _dirs = new();

    public void Dispose() => _dirs.Dispose();

    /// <summary>
    /// The one record of a state directory holding it, read as `status` reads it.
    /// </summary>
    private ClaudeRecordSource.Record ReadOne(ProcFs fs, bool withStartedAt = true)
    {
        string state = _dirs.Create("lw-records");
        string folder = Path.Combine(state, ClaudeRecordSource.FolderName);
        _ = Directory.CreateDirectory(folder);
        JsonObject record = new() { ["schema"] = 1, ["track"] = "repo", ["sessionId"] = "c0ffee", ["pid"] = Pid };
        if (withStartedAt)
        {
            record["startedAt"] = StatusDocs.Stamp(_startedAt);
        }

        File.WriteAllText(Path.Combine(folder, "repo@.json"), record.ToJsonString());
        StatusReader reader = new(fs, new FakeClock(StatusDocs.Now), FakeProcRoot.DefaultBoot);
        (_, List<ClaudeRecordSource.Record> records) = new StatusSources(connect: null, state, configProblem: null).ReadFiles(reader);
        return Assert.Single(records);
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
}
