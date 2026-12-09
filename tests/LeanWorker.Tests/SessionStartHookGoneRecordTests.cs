using System.Reflection;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// #366, the transient-stat race of the session-start hook: a record that was there at the hook's own check and reads as
/// not there is replaced only when a real stat answers that the path names nothing; an entry that is there, or a stat that
/// failed, refuses (the content was never read). The window between the hook's check and the read has no host seam, so
/// the rows call the hook's own decision (<c>RefusalOf</c>) with the record the reader gives in that window and set the
/// path as the recheck is to find it.
/// </summary>
[UnsupportedOSPlatform("windows")]
public sealed class SessionStartHookGoneRecordTests : IDisposable
{
    private const string Other = "sess-other";
    private const int OtherPid = 650;
    private const long OtherTicks = 65_000;
    private const string Holder = "ses_oc1";

    private const string CheckIt = "check the entry by hand, remove it when no live session holds the track, then start this session again, or start it with another track";

    private readonly SessionStartRig _rig = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        // A row leaves the folder unsearchable until it has asserted; it must be removable again.
        if (Directory.Exists(_rig.Folder))
        {
            File.SetUnixFileMode(_rig.Folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        _rig.Dispose();
    }

    private ClaudeRecordSource.Record Read(string file) =>
        ClaudeRecordSource.ReadFile(file, _rig.Proc.Fs, FakeProcRoot.DefaultBoot, ReadBudget.Default());

    /// <summary>
    /// The record the reader gives for an entry that is not there at its lstat.
    /// </summary>
    private ClaudeRecordSource.Record NotThere(string file)
    {
        ClaudeRecordSource.Record record = Read(file);
        Assert.Equal("the record is not there", record.Problem);
        Assert.Equal((false, false), (record.ReadFailed, record.Unparseable));
        Assert.Null(record.Pid);
        return record;
    }

    /// <summary>
    /// <c>SessionStartHook.RefusalOf</c> of this session's plan for the track's record path, and the plan's record.
    /// </summary>
    private (string? Refusal, JsonObject Record) RefusalOf(ClaudeRecordSource.Record? existing, string? opencodeHolder = null)
    {
        Type planType = typeof(SessionStartHook).GetNestedType("Plan", BindingFlags.NonPublic)!;
        using MemoryStream stdin = new(Encoding.UTF8.GetBytes(SessionStartRig.Input()));
        SessionStartInput input = SessionStartInput.Read(stdin, _ => { });
        JsonObject record = new() { ["sessionId"] = SessionStartRig.Session };
        object plan = Activator.CreateInstance(planType, input, SessionStartRig.Track, _rig.Folder, _rig.RecordFile(), record, FakeProcRoot.DefaultBoot)!;
        MethodInfo method = typeof(SessionStartHook).GetMethod("RefusalOf", BindingFlags.NonPublic | BindingFlags.Static)!;
        return ((string?)method.Invoke(obj: null, [plan, existing, opencodeHolder]), record);
    }

    private static string NotProvablyGone(string file) =>
        $"track repo has an orchestrator record file that read as not there but is not provably gone ({file}: the record is not there; its content was never read); this session is not that track's orchestrator: {CheckIt}";

    private void MakeUnsearchable()
    {
        Assert.SkipWhen(Environment.UserName is "root", "root searches a folder of mode 0000");
        File.SetUnixFileMode(_rig.Folder, UnixFileMode.None);
    }

    [Theory]
    [InlineData("nothing at the path")]
    [InlineData("the folder is gone")]
    [InlineData("the folder is now a file")]
    public async Task A_record_that_genuinely_vanished_takes_the_gone_pathAsync(string how)
    {
        string file = _rig.RecordFile();
        _ = Directory.CreateDirectory(_rig.Folder);
        ClaudeRecordSource.Record vanished = NotThere(file);
        if (how is not "nothing at the path")
        {
            Directory.Delete(_rig.Folder);
        }

        if (how is "the folder is now a file")
        {
            await File.WriteAllTextAsync(_rig.Folder, "x", Token);
        }

        Assert.False(StatusFile.Exists(file));

        (string? refusal, JsonObject record) = RefusalOf(vanished);

        Assert.Null(refusal);
        Assert.False(record.ContainsKey("takenBy"));
    }

    /// <summary>
    /// A vanished record names no holder, so the opencode check still decides.
    /// </summary>
    [Fact]
    public void A_vanished_record_still_leaves_the_opencode_holder_to_refuse()
    {
        _ = Directory.CreateDirectory(_rig.Folder);

        (string? refusal, JsonObject record) = RefusalOf(NotThere(_rig.RecordFile()), Holder);

        Assert.StartsWith($"track repo already has a live orchestrator (opencode session {Holder});", refusal, StringComparison.Ordinal);
        Assert.Equal(Holder, record["takenBy"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("the stat fails")]
    [InlineData("the entry is there")]
    public void A_record_that_reads_as_not_there_but_is_not_provably_gone_refuses(string how)
    {
        string file = _rig.RecordFile();
        _ = Directory.CreateDirectory(_rig.Folder);
        ClaudeRecordSource.Record vanished = NotThere(file);
        _rig.WriteRecord(file, Other, OtherPid, OtherTicks);
        if (how is "the stat fails")
        {
            // EACCES stands for any failed stat (EIO, ESTALE): no answer, so not "gone".
            MakeUnsearchable();
            Assert.Null(StatusFile.Exists(file));
        }

        (string? refusal, JsonObject record) = RefusalOf(vanished);

        Assert.Equal(NotProvablyGone(file), refusal);
        Assert.Equal("unknown", record["takenBy"]!.GetValue<string>());
    }

    /// <summary>
    /// The reader itself under a failing stat: whatever it says of the record, the hook does not take it for missing.
    /// </summary>
    [Fact]
    public void A_record_read_while_its_stat_fails_is_never_taken_for_missing()
    {
        string file = _rig.RecordFile();
        _rig.WriteRecord(file, Other, OtherPid, OtherTicks);
        MakeUnsearchable();

        (string? refusal, JsonObject record) = RefusalOf(Read(file));

        Assert.NotNull(refusal);
        Assert.Contains(file, refusal, StringComparison.Ordinal);
        Assert.EndsWith(CheckIt, refusal, StringComparison.Ordinal);
        Assert.Equal("unknown", record["takenBy"]!.GetValue<string>());
    }

    /// <summary>
    /// A record present throughout whose holder is provably gone (lost) is replaced, as before.
    /// </summary>
    [Fact]
    public async Task A_lost_record_present_throughout_is_replacedAsync()
    {
        _rig.WriteRecord(_rig.RecordFile(), Other, OtherPid, OtherTicks);

        SessionStartRig.Result result = await _rig.RunAsync();

        Assert.Empty(result.Output);
        Assert.Equal(SessionStartRig.Session, _rig.ReadRecord()["sessionId"]!.GetValue<string>());
        Assert.False(File.Exists(_rig.TakenFile(SessionStartRig.Session)));
    }
}
