using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// `status` and its watch at the edges of the status pack, through the command with a fake server and a fake terminal:
/// #266, the launch path's password-inside-home and V3 pin checks run read-only and a failure is a header line while
/// `status` still lists its rows; #269 N1-a, an exception out of the one table's draw loop still restores the terminal,
/// prints the final line and ends the call in flight; N1-b, a stop signal during a wait q started abandons it at once;
/// N3-a, a run that ended while the v1 line mode handed over to the one table's lines is a `running -> ` change.
/// </summary>
[Collection("launcher-process-state")]
public sealed class StatusServerWatchPackTests : IAsyncDisposable
{
    private const string Abandoned = "lean-worker status: outcome unknown: the interrupt of joined";

    private readonly StatusServerRig _rig = new();

    private readonly TempDirs _dirs = new();

    public async ValueTask DisposeAsync()
    {
        await _rig.DisposeAsync();
        _dirs.Dispose();
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // ---- #266

    private Opencode2Config Config(bool passwordInside)
    {
        string home = _dirs.Create("lw-pack-v2home");
        string outside = _dirs.Create("lw-pack-secret");
        string password = Path.Combine(passwordInside ? home : outside, "server.password");
        File.WriteAllText(password, "secret");
        return new Opencode2Config(home, new Uri("http://127.0.0.1:4096"), password, "lean-worker-opencode2.service");
    }

    [Fact]
    public void The_launch_check_names_a_password_inside_the_home_and_passes_one_outside()
    {
        string? inside = StatusSources.LaunchCheck(Config(passwordInside: true), version: null);
        string? outside = StatusSources.LaunchCheck(Config(passwordInside: false), version: null);

        Assert.StartsWith("v2 launches would refuse (as of the last connection): the opencode 2 password file ", inside, StringComparison.Ordinal);
        Assert.Contains("is inside the v2 home", inside, StringComparison.Ordinal);
        Assert.Null(outside);
    }

    [Fact]
    public void The_launch_check_names_a_version_without_pins()
    {
        string? problem = StatusSources.LaunchCheck(Config(passwordInside: false), version: "0.0.0-not-shipped");

        Assert.StartsWith("v2 launches would refuse (as of the last connection): opencode-versions.json has no entry for the accepted version", problem, StringComparison.Ordinal);
    }

    [Fact]
    public void A_launch_check_that_throws_other_than_a_launch_error_is_header_text_not_thrown()
    {
        // A config without a home: V2Home.Create throws ArgumentNullException, not a LaunchException.
        Opencode2Config config = Config(passwordInside: false) with { Home = null! };

        string? problem = StatusSources.LaunchCheck(config, version: null);

        Assert.StartsWith("v2 launches would refuse (as of the last connection): ", problem, StringComparison.Ordinal);
        Assert.Contains("root", problem, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_connect_that_fails_keeps_its_own_error_and_notes_the_launch_checkAsync()
    {
        // The real sources: a password file inside the v2 home (the launch check fails) and a port nobody listens on.
        string config = _dirs.Create("lw-pack-config");
        string home = Path.Combine(config, "v2home");
        _ = Directory.CreateDirectory(home);
        string password = Path.Combine(home, "server.password");
        await File.WriteAllTextAsync(password, "secret\n", Token);
        JsonObject runtime = new()
        {
            ["schema"] = 1,
            ["opencodeDefault"] = "v1",
            ["opencode2"] = new JsonObject { ["url"] = "http://127.0.0.1:1", ["home"] = home, ["passwordFile"] = password },
        };
        await File.WriteAllTextAsync(Path.Combine(config, RuntimeConfig.FileName), runtime.ToJsonString(), Token);
        using EnvScope env = EnvScope.Clean((ConfigDir.OverrideVariable, config), (StatusIndex.StateDirVariable, _rig.Idx.State));
        StatusSources sources = StatusSources.Host(name => Environment.GetEnvironmentVariable(name));

        (IStatusServer? server, string? problem) = await sources.OpenAsync(Token);

        Assert.True(sources.ServerConfigured);
        Assert.Null(server);
        Assert.NotNull(problem);
        Assert.DoesNotContain("v2 launches would refuse", problem, StringComparison.Ordinal);
        Assert.StartsWith("v2 launches would refuse (as of the last connection): the opencode 2 password file ", sources.LaunchProblem, StringComparison.Ordinal);
        Assert.Contains("is inside the v2 home", sources.LaunchProblem, StringComparison.Ordinal);
    }

    /// <summary>
    /// Sources whose connect gives <paramref name="server"/> and, as the host's connect does, first notes what the launch
    /// checks of <paramref name="config"/> find.
    /// </summary>
    private StatusSources CheckedSources(FakeStatusServer server, Opencode2Config config)
    {
        StatusSources? sources = null;
        sources = new StatusSources(_ =>
        {
            sources!.NoteLaunchProblem(StatusSources.LaunchCheck(config, version: null));
            return Task.FromResult<IStatusServer>(server);
        }, _rig.Idx.State, configProblem: null);
        return sources;
    }

    [Fact]
    public async Task A_failing_launch_check_is_a_header_line_and_status_still_lists_its_rowsAsync()
    {
        using FakeStatusServer server = StatusServerRig.JoinedOnly(_rig.AddJoined());

        StatusServerRig.Call call = await _rig.CallAsync(CheckedSources(server, Config(passwordInside: true)), terminal: null);

        string[] lines = StatusIndexRig.Lines(call.Output);
        Assert.Equal(0, call.Code);
        Assert.Contains("v2 launches would refuse (as of the last connection): the opencode 2 password file ", lines[0], StringComparison.Ordinal);
        Assert.Contains(lines[2..], l => l.Contains("joined", StringComparison.Ordinal) && l.Contains("running", StringComparison.Ordinal));
    }

    // ---- #269 N1-a, N1-b

    /// <summary>
    /// The server of the run "joined" alone whose list call hangs and whose interrupt waits until its token ends;
    /// <paramref name="seen"/> gets that token once the call started.
    /// </summary>
    private static FakeStatusServer HungInterrupt(string joined, TaskCompletionSource<CancellationToken> seen)
    {
        FakeStatusServer server = StatusServerRig.JoinedOnly(joined);
        server.Hang("/api/session?", TimeProvider.System);
        server.OnInterrupt = async (session, token) =>
        {
            _ = seen.TrySetResult(token);
            await Task.Delay(Timeout.InfiniteTimeSpan, TimeProvider.System, token);
            return session.Length > 0;
        };
        return server;
    }

    // The text after the last restore of the terminal.
    private static string AfterRestore(string output)
    {
        int restored = output.LastIndexOf(StatusWatch.Leave, StringComparison.Ordinal);
        Assert.True(restored >= 0, "the terminal was not restored");
        return output[(restored + StatusWatch.Leave.Length)..];
    }

    [Theory]
    [InlineData("a closed terminal")]
    [InlineData("any other failure")]
    public async Task An_exception_out_of_the_draw_loop_prints_the_final_line_and_ends_the_call_in_flightAsync(string failure)
    {
        TaskCompletionSource<CancellationToken> seen = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using FakeStatusServer server = HungInterrupt(_rig.AddJoined(), seen);
        FakeStatusTerminal terminal = new() { Width = 160, Height = 30 };
        Task<StatusServerRig.Call> watch = _rig.CallAsync(_rig.SourcesOf(server), terminal, "--watch");
        await RealTime.UntilAsync(() => server.Asked.Any(a => a.StartsWith("/api/session?", StringComparison.Ordinal)), "the hung list call");
        terminal.Press('i');
        terminal.Press('y');
        CancellationToken call = await seen.Task.WaitAsync(TimeSpan.FromSeconds(15), TimeProvider.System, Token);

        terminal.ReadFails = failure is "a closed terminal" ? new IOException("harness: the tty is gone") : new InvalidOperationException("harness: the terminal broke");
        if (failure is "a closed terminal")
        {
            StatusServerRig.Call result = await watch.WaitAsync(TimeSpan.FromSeconds(15), TimeProvider.System, Token);
            Assert.Equal(0, result.Code);
            Assert.StartsWith(Abandoned, AfterRestore(result.Output), StringComparison.Ordinal);
        }
        else
        {
            _ = await Assert.ThrowsAsync<InvalidOperationException>(async () => await watch.WaitAsync(TimeSpan.FromSeconds(15), TimeProvider.System, Token));
        }

        await RealTime.UntilAsync(() => call.IsCancellationRequested, "the end of the call in flight");
        Assert.Equal(1, terminal.Unregistered);
    }

    [Fact]
    public async Task A_stop_signal_during_a_wait_q_started_abandons_it_at_onceAsync()
    {
        TaskCompletionSource<CancellationToken> seen = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using FakeStatusServer server = HungInterrupt(_rig.AddJoined(), seen);
        FakeStatusTerminal terminal = new() { Width = 160, Height = 30 };
        Task<StatusServerRig.Call> watch = _rig.CallAsync(_rig.SourcesOf(server), terminal, "--watch");
        await RealTime.UntilAsync(() => server.Asked.Any(a => a.StartsWith("/api/session?", StringComparison.Ordinal)), "the hung list call");
        terminal.Press('i');
        terminal.Press('y');
        CancellationToken call = await seen.Task.WaitAsync(TimeSpan.FromSeconds(15), TimeProvider.System, Token);
        terminal.Press('q');
        await RealTime.UntilAsync(() => terminal.KeysRead is 3, "the q");
        // The draw loop marks the actions quitting right after it reads the q.
        await Task.Delay(TimeSpan.FromMilliseconds(200), TimeProvider.System, Token);

        bool first = terminal.FireStop();
        StatusServerRig.Call result = await watch.WaitAsync(TimeSpan.FromSeconds(10), TimeProvider.System, Token);

        Assert.True(first, "the first signal did not cancel the default action");
        Assert.Equal(0, result.Code);
        Assert.StartsWith(Abandoned, AfterRestore(result.Output), StringComparison.Ordinal);
        await RealTime.UntilAsync(() => call.IsCancellationRequested, "the end of the abandoned call");
    }

    // ---- #269 N3-a

    [Fact]
    public async Task A_run_that_ended_at_the_hand_over_is_a_change_from_running_in_the_one_tables_linesAsync()
    {
        StatusIndexRig.Added run = _rig.Idx.Add("fixrun", ["k:1"]);
        FakeStatusTerminal terminal = new() { OutputRedirected = true };
        Task<StatusServerRig.Call> watch = _rig.CallAsync(new StatusSources(connect: null, _rig.Idx.State, configProblem: null), terminal, "--watch", "--all");
        await Task.Delay(TimeSpan.FromMilliseconds(300), TimeProvider.System, Token);

        // A wake appears (the hand-over) and the run ends with an error.
        string log = UndeliveredLog.PathIn(_rig.Idx.State);
        _ = Directory.CreateDirectory(Path.GetDirectoryName(log)!);
        await File.WriteAllTextAsync(log, StatusMergeTests.WakeLine("20261202-000000-gone", "undelivered") + "\n", Token);
        JsonObject ended = run.Status.DeepClone().AsObject();
        ended["phase"] = "done";
        ended["launcher"]!["pid"] = 900;
        ended["end"] = StatusDocs.End("error", StatusDocs.Now);
        string file = Path.Combine(run.Dir, "status.json");
        await File.WriteAllTextAsync(file + ".new", ended.ToJsonString(), Token);
        File.Move(file + ".new", file, overwrite: true);
        await Task.Delay(TimeSpan.FromSeconds(1.5), TimeProvider.System, Token);
        _rig.EndWatches();
        StatusServerRig.Call call = await watch;

        string[] lines = [.. StatusIndexRig.Lines(call.Output).Where(l => l.Contains("fixrun", StringComparison.Ordinal))];
        Assert.Equal(0, call.Code);
        Assert.True(lines.Length is 2, "the run's lines: " + string.Join(" | ", lines));
        Assert.DoesNotContain(" -> ", lines[0], StringComparison.Ordinal);
        Assert.Contains("running -> ", lines[1], StringComparison.Ordinal);
    }
}
