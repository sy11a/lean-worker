using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// #271 through the `status` command: a refused session's <c>.taken.</c> file whose pid is provably not live (lost) is no
/// row and is counted in the header; a stale one (its pid cannot be checked) and a running one are still rows; a plain
/// record that is lost is still a row; and `status` writes nothing in the records folder (the hook removes the file).
/// </summary>
[Collection("launcher-process-state")]
public sealed class StatusLostTakenTests : IAsyncDisposable
{
    private const int GonePid = 31_337;

    private readonly StatusServerRig _rig = new();

    public async ValueTask DisposeAsync() => await _rig.DisposeAsync();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private StatusIndexRig Idx => _rig.Idx;

    private static JsonObject Record(string session, int pid, string? takenBy, bool startedAt)
    {
        JsonObject o = new() { ["schema"] = 1, ["track"] = "repo", ["sessionId"] = session, ["pid"] = pid };
        if (startedAt)
        {
            o["startedAt"] = StatusDocs.Stamp(StatusDocs.Now);
        }

        if (takenBy is not null)
        {
            o["takenBy"] = takenBy;
        }

        return o;
    }

    /// <summary>
    /// Every entry of <paramref name="folder"/>: its name, content and write time.
    /// </summary>
    private static string[] Snapshot(string folder)
    {
        return
        [
            .. Directory.EnumerateFileSystemEntries(folder).Order(StringComparer.Ordinal)
                .Select(f => Path.GetFileName(f) + "|" + File.ReadAllText(f) + "|" + File.GetLastWriteTimeUtc(f).Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture)),
        ];
    }

    [Fact]
    public async Task Lost_taken_rows_are_hidden_and_counted_stale_ones_kept_and_nothing_is_writtenAsync()
    {
        _ = _rig.AddJoined();
        // The launcher's pid is a process started 50 s after a boot an hour ago (before every startedAt below).
        Idx.Proc.Boot(StatusDocs.Now - TimeSpan.FromHours(1));
        string folder = Path.Combine(Idx.State, ClaudeRecordSource.FolderName);
        _ = Directory.CreateDirectory(folder);
        (string Name, JsonObject Content)[] files =
        [
            ("repo.json", Record("sess-holder", StatusDocs.LauncherPid, takenBy: null, startedAt: true)),
            ("repo.taken.0000000a.json", Record("sess-lost-a", GonePid, "sess-holder", startedAt: true)),
            ("repo.taken.0000000b.json", Record("sess-lost-b", GonePid, "sess-holder", startedAt: true)),
            // Live pid, no startedAt or ticks: its start cannot be compared (stale), so it may be live: a row.
            ("repo.taken.0000000c.json", Record("sess-stale", StatusDocs.LauncherPid, "sess-holder", startedAt: false)),
            ("repo.taken.0000000d.json", Record("sess-running", StatusDocs.LauncherPid, "sess-holder", startedAt: true)),
            // A plain record of another track whose pid is gone: lost, but no .taken. file, so still a row.
            ("other.json", new JsonObject { ["schema"] = 1, ["track"] = "other", ["sessionId"] = "sess-plain-lost", ["pid"] = GonePid, ["startedAt"] = StatusDocs.Stamp(StatusDocs.Now) }),
        ];
        foreach ((string name, JsonObject content) in files)
        {
            await File.WriteAllTextAsync(Path.Combine(folder, name), content.ToJsonString(), Token);
        }

        string[] before = Snapshot(folder);

        StatusServerRig.Call call = await _rig.CallAsync(new StatusSources(connect: null, Idx.State, configProblem: null), terminal: null, "--all");

        string[] lines = StatusIndexRig.Lines(call.Output);
        Assert.Equal(0, call.Code);
        Assert.Contains("2 lost track-taken records not shown", lines[0], StringComparison.Ordinal);
        Assert.DoesNotContain("sess-lost-", call.Output, StringComparison.Ordinal);
        Assert.Contains(lines, l => l.Contains("claude sess-stale", StringComparison.Ordinal) && l.Contains("track-taken", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.Contains("claude sess-running", StringComparison.Ordinal) && l.Contains("track-taken", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.Contains("claude sess-holder", StringComparison.Ordinal) && l.Contains("running", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.Contains("claude sess-plain-lost", StringComparison.Ordinal));
        Assert.Equal(before, Snapshot(folder), StringComparer.Ordinal);
    }

    [Fact]
    public async Task Lost_taken_files_of_the_new_and_the_old_name_are_both_hidden_and_a_running_new_name_one_is_a_marked_rowAsync()
    {
        // #352: <track@>+taken.<8 hex>.json now, <track@>.taken.<8 hex>.json before (still read).
        _ = _rig.AddJoined();
        Idx.Proc.Boot(StatusDocs.Now - TimeSpan.FromHours(1));
        string folder = Path.Combine(Idx.State, ClaudeRecordSource.FolderName);
        _ = Directory.CreateDirectory(folder);
        (string Name, JsonObject Content)[] files =
        [
            ("repo.json", Record("sess-holder", StatusDocs.LauncherPid, takenBy: null, startedAt: true)),
            ("repo+taken.0000000a.json", Record("sess-lost-new", GonePid, "sess-holder", startedAt: true)),
            ("repo.taken.0000000b.json", Record("sess-lost-old", GonePid, "sess-holder", startedAt: true)),
            ("repo+taken.0000000c.json", Record("sess-running-new", StatusDocs.LauncherPid, "sess-holder", startedAt: true)),
        ];
        foreach ((string name, JsonObject content) in files)
        {
            await File.WriteAllTextAsync(Path.Combine(folder, name), content.ToJsonString(), Token);
        }

        string[] before = Snapshot(folder);

        StatusServerRig.Call call = await _rig.CallAsync(new StatusSources(connect: null, Idx.State, configProblem: null), terminal: null, "--all");

        string[] lines = StatusIndexRig.Lines(call.Output);
        Assert.Equal(0, call.Code);
        Assert.Contains("2 lost track-taken records not shown", lines[0], StringComparison.Ordinal);
        Assert.DoesNotContain("sess-lost-", call.Output, StringComparison.Ordinal);
        Assert.Contains(lines, l => l.Contains("claude sess-running-new", StringComparison.Ordinal) && l.Contains("track-taken", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.Contains("claude sess-holder", StringComparison.Ordinal) && l.Contains("running", StringComparison.Ordinal));
        Assert.Equal(before, Snapshot(folder), StringComparer.Ordinal);
    }

    [Fact]
    public void A_lost_taken_file_of_either_name_is_hidden()
    {
        static ClaudeRecordSource.Record Read(string name, string state, string? takenBy) =>
            new("/state/orchestrators/" + name, "repo", "c0ffee", 4242, StatusDocs.Now, state, Problem: null) { TakenBy = takenBy };

        Assert.True(StatusMerge.DeadTaken(Read("repo+taken.0123abcd.json", StatusStates.Lost, "sess-holder")));
        Assert.True(StatusMerge.DeadTaken(Read("repo@feat+taken.0123abcd.json", StatusStates.Lost, "sess-holder")));
        Assert.True(StatusMerge.DeadTaken(Read("repo.taken.0123abcd.json", StatusStates.Lost, "sess-holder")));
        Assert.False(StatusMerge.DeadTaken(Read("repo+taken.0123abcd.json", StatusStates.Stale, "sess-holder")));
        Assert.False(StatusMerge.DeadTaken(Read("repo+taken.0123abcd.json", StatusStates.Running, "sess-holder")));
        Assert.False(StatusMerge.DeadTaken(Read("repo+taken.0123abcd.json", StatusStates.Lost, takenBy: null)));
    }

    [Fact]
    public void Only_a_lost_taken_file_with_its_holder_is_hidden()
    {
        static ClaudeRecordSource.Record Read(string name, string state, string? takenBy) =>
            new("/state/orchestrators/" + name, "repo", "c0ffee", 4242, StatusDocs.Now, state, Problem: null) { TakenBy = takenBy };

        Assert.True(StatusMerge.DeadTaken(Read("repo.taken.0123abcd.json", StatusStates.Lost, "sess-holder")));
        Assert.False(StatusMerge.DeadTaken(Read("repo.taken.0123abcd.json", StatusStates.Stale, "sess-holder")));
        Assert.False(StatusMerge.DeadTaken(Read("repo.taken.0123abcd.json", StatusStates.Running, "sess-holder")));
        Assert.False(StatusMerge.DeadTaken(Read("repo.taken.0123abcd.json", StatusStates.Lost, takenBy: null)));
        Assert.False(StatusMerge.DeadTaken(Read("repo.json", StatusStates.Lost, "sess-holder")));
    }
}
