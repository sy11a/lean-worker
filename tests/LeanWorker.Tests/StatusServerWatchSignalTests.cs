using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// `status --watch` and its stop signals and table hand-over (P3-10 follow-up review N1, N3), through the command with a
/// fake server (or none) and a fake terminal, its sleeps taking a few real milliseconds. N1: a stop signal (Ctrl+C is
/// SIGINT on Unix) with an interrupt or a send in flight does not end the watch or cut the call: it waits as q does,
/// with the quitting footer, and the answer, a second signal or the end of the wait (CallWait on the watch's clock) ends
/// it, the final line printed after the terminal is restored; a third signal lets the process end; with no action in
/// flight the first signal ends the watch at once. N3: a v1 watch (no server, no wake, no record at its start) hands
/// over to the one table once an open wake or a Claude record appears, in the table and in line mode.
/// </summary>
[Collection("launcher-process-state")]
public sealed class StatusServerWatchSignalTests : IAsyncDisposable
{
    private const string Quitting = "quitting: waiting up to 20 s for the answer of the action in flight; q again to abandon it";

    private readonly StatusServerRig _rig = new();

    public async ValueTask DisposeAsync() => await _rig.DisposeAsync();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public static TheoryData<char, string> SignalEnds
    {
        get
        {
            return new TheoryData<char, string>
            {
                { 'i', "the answer" },
                { 'i', "a second signal" },
                { 'i', "the wait is over" },
                { 'm', "the answer" },
                { 'm', "a second signal" },
                { 'm', "the wait is over" },
            };
        }
    }

    /// <summary>
    /// The server of the run "joined" alone whose list call hangs (the table keeps its row) and whose interrupt and
    /// steer wait for <paramref name="release"/>; <paramref name="seen"/> gets the call's token once it started.
    /// </summary>
    private static FakeStatusServer HungServer(string joined, TaskCompletionSource release, TaskCompletionSource<CancellationToken> seen)
    {
        FakeStatusServer server = StatusServerRig.JoinedOnly(joined);
        server.Hang("/api/session?", TimeProvider.System);
        server.OnInterrupt = async (session, token) =>
        {
            _ = seen.TrySetResult(token);
            await release.Task.WaitAsync(token);
            return session.Length > 0;
        };
        server.OnSteer = async (_, _, _, token) =>
        {
            _ = seen.TrySetResult(token);
            await release.Task.WaitAsync(token);
        };
        return server;
    }

    // Starts the action on the one row: i y, or m with the text "hi", Enter, y.
    private static void Start(FakeStatusTerminal terminal, char action)
    {
        terminal.Press(action);
        if (action is 'm')
        {
            terminal.Press('h');
            terminal.Press('i');
            terminal.Press('\r');
        }

        terminal.Press('y');
    }

    [Theory]
    [MemberData(nameof(SignalEnds))]
    public async Task A_stop_signal_with_an_action_in_flight_waits_for_its_answer_and_prints_it_after_the_terminal_is_restoredAsync(char action, string end)
    {
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<CancellationToken> seen = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using FakeStatusServer server = HungServer(_rig.AddJoined(), release, seen);
        FakeStatusTerminal terminal = new() { Width = 160, Height = 30 };
        Task<StatusServerRig.Call> watch = _rig.CallAsync(_rig.SourcesOf(server), terminal, "--watch");

        await RealTime.UntilAsync(() => server.Asked.Any(a => a.StartsWith("/api/session?", StringComparison.Ordinal)), "the hung list call");
        Start(terminal, action);
        CancellationToken call = await seen.Task.WaitAsync(TimeSpan.FromSeconds(15), TimeProvider.System, Token);
        bool first = terminal.FireStop();
        // The watch waits for the action's answer: a few draws later it is still on, and the call was not cut.
        await Task.Delay(TimeSpan.FromMilliseconds(300), TimeProvider.System, Token);
        bool endedAtSignal = watch.IsCompleted;
        bool cutAtSignal = call.IsCancellationRequested;
        bool? second = null;
        if (end is "the answer")
        {
            release.SetResult();
        }
        else if (end is "a second signal")
        {
            second = terminal.FireStop();
        }
        else
        {
            _rig.Idx.Clock.Advance(WatchActions.CallWait);
        }

        StatusServerRig.Call result = await watch;
        if (end is not "the answer")
        {
            // Abandoned: once its final line is fixed, the call is ended.
            await RealTime.UntilAsync(() => call.IsCancellationRequested, "the end of the abandoned call");
        }

        Assert.True(first, "the first signal did not cancel the default action");
        Assert.False(endedAtSignal, "the signal ended the watch with the action in flight");
        Assert.False(cutAtSignal, "the signal cancelled the call");
        AssertFinalLine(action, end, result, server);
        if (second is not { } again)
        {
            return;
        }

        Assert.True(again, "the second signal did not cancel the default action");
        // A third signal restores the terminal and lets the default action end the process.
        Assert.False(terminal.FireStop(), "the third signal cancelled the default action");
    }

    // The watch exited 0 after its quitting footer, and printed the final line after the terminal was restored.
    private static void AssertFinalLine(char action, string end, StatusServerRig.Call result, FakeStatusServer server)
    {
        Assert.Equal(0, result.Code);
        Assert.Contains(Quitting, result.Output, StringComparison.Ordinal);
        int restored = result.Output.LastIndexOf(StatusWatch.Leave, StringComparison.Ordinal);
        Assert.True(restored >= 0, "the terminal was not restored");
        string after = result.Output[(restored + StatusWatch.Leave.Length)..];
        Assert.DoesNotContain("\u001b", after, StringComparison.Ordinal);
        Assert.StartsWith(Expected(action, end), after, StringComparison.Ordinal);
        if (action is 'i')
        {
            Assert.Equal(["ses_w"], server.Interrupted, StringComparer.Ordinal);
            return;
        }

        (string id, string inputId, string text) = Assert.Single(server.Steered);
        Assert.Equal(("ses_w", "hi"), (id, text));
        Assert.Contains(inputId, after, StringComparison.Ordinal);
    }

    // The final line after the terminal is restored.
    private static string Expected(char action, string end)
    {
        if (end is "the answer")
        {
            return action is 'i' ? "lean-worker status: interrupted joined" : "lean-worker status: message msg_lw";
        }

        return action is 'i' ? "lean-worker status: outcome unknown: the interrupt of joined" : "lean-worker status: outcome unknown (msg_lw";
    }

    [Fact]
    public async Task A_stop_signal_with_no_action_in_flight_ends_the_watch_at_onceAsync()
    {
        using FakeStatusServer server = StatusServerRig.JoinedOnly(_rig.AddJoined());
        FakeStatusTerminal terminal = new() { Width = 160, Height = 30 };
        Task<StatusServerRig.Call> watch = _rig.CallAsync(_rig.SourcesOf(server), terminal, "--watch");

        await RealTime.UntilAsync(() => server.Asked.Contains("/api/session/active", StringComparer.Ordinal), "the first snapshot");
        bool first = terminal.FireStop();
        StatusServerRig.Call result = await watch.WaitAsync(TimeSpan.FromSeconds(10), TimeProvider.System, Token);

        Assert.True(first);
        Assert.Equal(0, result.Code);
        Assert.DoesNotContain("quitting:", result.Output, StringComparison.Ordinal);
        Assert.EndsWith(StatusWatch.Leave, result.Output, StringComparison.Ordinal);
        Assert.Equal(1, terminal.Unregistered);
    }

    // What appears while the v1 watch runs: an open wake of a run the index does not list (a row of its own), or a
    // Claude record of a live process.
    private async Task AppearAsync(string what)
    {
        if (what is "wake")
        {
            string log = UndeliveredLog.PathIn(_rig.Idx.State);
            _ = Directory.CreateDirectory(Path.GetDirectoryName(log)!);
            await File.WriteAllTextAsync(log, StatusMergeTests.WakeLine("20261202-000000-gone", "undelivered") + "\n", Token);
            return;
        }

        string folder = Path.Combine(_rig.Idx.State, ClaudeRecordSource.FolderName);
        _ = Directory.CreateDirectory(folder);
        JsonObject record = new()
        {
            ["schema"] = 1,
            ["track"] = "repo",
            ["sessionId"] = "c0ffee",
            ["pid"] = StatusDocs.LauncherPid,
            ["startedAt"] = StatusDocs.Stamp(StatusDocs.Now),
        };
        await File.WriteAllTextAsync(Path.Combine(folder, "repo@.json"), record.ToJsonString(), Token);
    }

    private StatusSources FilesOnly() => new(connect: null, _rig.Idx.State, configProblem: null);

    [Theory]
    [InlineData("wake")]
    [InlineData("record")]
    public async Task The_v1_table_hands_over_to_the_one_table_when_a_wake_or_a_record_appearsAsync(string what)
    {
        _ = _rig.AddJoined();
        // The record's pid is a process started (an hour ago, 50 s after the boot) before the record's startedAt.
        _rig.Idx.Proc.Boot(StatusDocs.Now - TimeSpan.FromHours(1));
        FakeStatusTerminal terminal = new() { Width = 200, Height = 30 };
        Task<StatusServerRig.Call> watch = _rig.CallAsync(FilesOnly(), terminal, "--watch", "--all");

        await RealTime.UntilAsync(() => terminal.Registered > 0, "the v1 watch");
        // One interval of the v1 table (on the watch's clock) with nothing to hand over for.
        _rig.Idx.Clock.Advance(StatusWait.DefaultInterval);
        await Task.Delay(TimeSpan.FromMilliseconds(300), TimeProvider.System, Token);
        int before = terminal.Registered;
        await AppearAsync(what);
        _rig.Idx.Clock.Advance(StatusWait.DefaultInterval);
        await RealTime.UntilAsync(() => terminal.Registered is 2, "the hand-over to the one table after one interval");
        // The one table's first frame may come before its feed read the files; its next frames carry them.
        await Task.Delay(TimeSpan.FromSeconds(1), TimeProvider.System, Token);
        terminal.Press('q');
        StatusServerRig.Call call = await watch;

        Assert.Equal(1, before);
        Assert.Equal(0, call.Code);
        Assert.Equal(2, terminal.Unregistered);
        int cut = call.Output.IndexOf(StatusWatch.Leave, StringComparison.Ordinal);
        Assert.True(cut > 0, "the v1 table did not restore the terminal before the hand-over");
        string v1 = call.Output[..cut];
        string unified = call.Output[(cut + StatusWatch.Leave.Length)..];
        Assert.Contains("joined", v1, StringComparison.Ordinal);
        Assert.DoesNotContain("TRACK", v1, StringComparison.Ordinal);
        Assert.StartsWith(StatusWatch.Enter, unified, StringComparison.Ordinal);
        Assert.Contains("TRACK", unified, StringComparison.Ordinal);
        if (what is "wake")
        {
            Assert.Contains(StatusMerge.WakeMark, unified, StringComparison.Ordinal);
            Assert.Contains(" !", unified, StringComparison.Ordinal);
        }
        else
        {
            Assert.Contains("claude c0ffee", unified, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("wake")]
    [InlineData("record")]
    public async Task The_v1_line_mode_hands_over_to_the_one_tables_lines_when_a_wake_or_a_record_appearsAsync(string what)
    {
        _ = _rig.AddJoined();
        _rig.Idx.Proc.Boot(StatusDocs.Now - TimeSpan.FromHours(1));
        FakeStatusTerminal terminal = new() { OutputRedirected = true };
        Task<StatusServerRig.Call> watch = _rig.CallAsync(FilesOnly(), terminal, "--watch", "--all");

        await Task.Delay(TimeSpan.FromMilliseconds(300), TimeProvider.System, Token);
        await AppearAsync(what);
        await Task.Delay(TimeSpan.FromSeconds(1.5), TimeProvider.System, Token);
        _rig.EndWatches();
        StatusServerRig.Call call = await watch;

        string[] lines = StatusIndexRig.Lines(call.Output);
        Assert.Equal(0, call.Code);
        Assert.DoesNotContain("\u001b", call.Output, StringComparison.Ordinal);
        Assert.Contains(lines, l => l.Contains("joined", StringComparison.Ordinal));
        string expected = what is "wake" ? StatusMerge.WakeMark : "claude c0ffee";
        Assert.Contains(lines, l => l.Contains(expected, StringComparison.Ordinal));
    }
}
