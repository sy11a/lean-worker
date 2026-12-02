using System.Collections.Concurrent;
using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Harness;

/// <summary>
/// P3-10 (spec T1-T4): `status` in-process against the real 2.4.2 server of a <see cref="V2LaunchRig"/> (served as the
/// unit serves it), read through the launcher's own Opencode2Api with the verified connection (the listener check
/// expects the harness server's process, as the launch path's <c>Options.ServerListener</c> seam does) and the rig's
/// index and state directory. Sessions are made through the API on the stub's model (SLOW= and HANG hold a model call).
/// HX-T1-status-live: a finished worker run (indexed, its session recorded) and an orchestrator session of the same
/// track: one table, the run joined to its session, the orchestrator a row of its own, --json rows with their table
/// objects.
/// HX-T3-states-table: a slow step and a hung model call read running, the hung call interrupted reads interrupted, a
/// finished session idle; the server stopped: the run's row and the note say stale, nothing lost. Left out: a killed
/// run client and a SIGTERM to the launcher (the rig runs the launcher in-process, so neither its client nor its own
/// process can be signalled apart from the test host; their states are the session's interrupted or failed outcome,
/// which the interrupt and the unit cases cover).
/// HX-T4-watch-actions: --watch on a scripted terminal: i then y on a running session ends it interrupted; m, a message,
/// Enter and y on an idle session start exactly one turn holding the message; the same with the session archived while
/// the confirmation is open sends nothing ("not sent: target changed", no turn: the M2 re-check against the real
/// server). HX-T1 also checks the run joins its session by metadata.run (no "session mismatch") and that no session
/// reads "waiting not checked" when every read answered.
/// </summary>
[Collection(LauncherInProcessDefinition.Name)]
[UnsupportedOSPlatform("windows")]
public sealed class StatusCases : IAsyncDisposable
{
    private static readonly TimeSpan _end = TimeSpan.FromSeconds(30);

    private readonly V2LaunchRig _rig = new() { ServeAsUnit = true };

    public async ValueTask DisposeAsync()
    {
        await _rig.DisposeAsync();
        GC.SuppressFinalize(this);
    }

    private static CancellationToken Cancel => V2LaunchRig.Cancel;

    /// <summary>
    /// A terminal the case scripts: its keys are read in order, it is never redirected, and its signals are ignored.
    /// </summary>
    private sealed class ScriptTerminal : IStatusTerminal
    {
        private readonly ConcurrentQueue<ConsoleKeyInfo> _keys = new();

        public bool OutputRedirected => false;

        public int Width => 200;

        public int Height => 40;

        public void Press(char c)
        {
            ConsoleKey key = char.IsAsciiLetterOrDigit(c) ? (ConsoleKey)char.ToUpperInvariant(c) : ConsoleKey.Spacebar;
            _keys.Enqueue(new ConsoleKeyInfo(c, key, shift: false, alt: false, control: false));
        }

        public void Type(string text)
        {
            foreach (char c in text)
            {
                Press(c);
            }
        }

        public void Enter() => _keys.Enqueue(new ConsoleKeyInfo('\r', ConsoleKey.Enter, shift: false, alt: false, control: false));

        public bool Drained => _keys.IsEmpty;

        public ConsoleKeyInfo? ReadKey()
        {
            if (!_keys.TryDequeue(out ConsoleKeyInfo key))
            {
                return null;
            }

            return key;
        }

        public IDisposable OnSignals(Func<bool> stop, Action resize) => new Nothing();

        private sealed class Nothing : IDisposable
        {
            public void Dispose()
            {
                // No signal handler was registered.
            }
        }
    }

    /// <summary>
    /// The sources `status` reads: the harness server through the launcher's verified connection (the listener expected
    /// is the server's process), the rig's accepted versions, and the rig's state directory.
    /// </summary>
    private StatusSources Sources(OpencodeServer server)
    {
        return new StatusSources(async token =>
        {
            V2Connection connection = await new ServerProbe(listener: ListenerIdentity.Process(server.ProcessId)).ConnectAsync(server.Url, _rig.Home.Password, V2LaunchRig.Unit, token);
            ServerProbe.CheckVersion(connection.Version, _rig.Accepted, server.Url);
            return new Opencode2Api(connection);
        }, _rig.State, configProblem: null);
    }

    private StatusEnvironment EnvOf(StatusSources sources) =>
        new(name => name == StatusIndex.StateDirVariable ? _rig.State : null, _rig.Records) { Sources = sources };

    /// <summary>
    /// One one-shot call of `status` with <paramref name="args"/>: its exit code and output.
    /// </summary>
    private async Task<(int Code, string Output)> StatusAsync(OpencodeServer server, params string[] args)
    {
        await using StringWriter output = new();
        int code = await StatusCommand.RunAsync(args, output, StatusReader.Host(), _rig.Home.Work, EnvOf(Sources(server)));
        string text = output.ToString();
        GuardRun.Note("status " + string.Join(' ', args), text);
        return (code, text);
    }

    /// <summary>
    /// A root session of the rig's track (<paramref name="role"/> metadata) on the stub's model, prompted with
    /// <paramref name="prompt"/> (null: not prompted).
    /// </summary>
    private async Task<string> SessionAsync(OpencodeApi api, string role, string run, string? prompt)
    {
        string id = MeasureRig.NewId("ses_");
        JsonObject metadata = role is SessionMeta.Orchestrator
            ? SessionMeta.ForOrchestrator(V2LaunchRig.Track, run, 1, Path.Combine(_rig.RunsRoot, "handoff.md")).ToJson()
            : SessionMeta.ForWorker(V2LaunchRig.Track, run, 1, Path.Combine(_rig.RunsRoot, run)).ToJson();
        JsonObject body = new()
        {
            ["id"] = id,
            ["metadata"] = metadata,
            ["model"] = new JsonObject { ["id"] = V2LaunchRig.ModelId, ["providerID"] = V2LaunchRig.Provider },
        };
        OpencodeApi.Answer created = await api.SendAsync(HttpMethod.Post, "/api/session", body, Cancel);
        Assert.True(created.Status is 200, "create the session: " + created);
        if (prompt is not null)
        {
            OpencodeApi.Answer prompted = await api.SendAsync(HttpMethod.Post, "/api/session/" + id + "/prompt", new JsonObject { ["text"] = prompt }, Cancel);
            Assert.True(prompted.Status is 200, "prompt the session: " + prompted);
        }

        return id;
    }

    private static async Task WaitActiveAsync(OpencodeApi api, string id)
    {
        long start = TimeProvider.System.GetTimestamp();
        while (await MeasureRig.ActiveAsync(api, id, Cancel) is null)
        {
            Assert.True(TimeProvider.System.GetElapsedTime(start) < _end, "session " + id + " did not become active within 30 s");
            await Task.Delay(TimeSpan.FromMilliseconds(250), TimeProvider.System, Cancel);
        }
    }

    private static string Row(string output, string part) =>
        Assert.Single(output.Split('\n'), l => l.Contains(part, StringComparison.Ordinal));

    [Fact]
    public async Task HX_T1_status_liveAsync()
    {
        OpencodeServer server = await _rig.StartPassingServerAsync();
        using OpencodeApi api = server.Api(directory: null);
        string orchestrator = await SessionAsync(api, SessionMeta.Orchestrator, "20261202-000000-hxt1-orch", "PROMPT_TOKENS=4 orchestrator step");
        Assert.True(await MeasureRig.WaitOutcomeAsync(api, orchestrator, "succeeded", _end, Cancel), "the orchestrator's step did not succeed");
        (int launched, string runDir) = await _rig.RunAsync("say hi");
        await _rig.EndLauncherAsync(runDir);
        string worker = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(runDir, "status.json"), Cancel))?["session_id"]?.GetValue<string>() ?? "(none)";
        // The wake of the run's end gives the orchestrator a turn: wait for it to be idle again.
        await Task.Delay(TimeSpan.FromSeconds(3), TimeProvider.System, Cancel);
        _ = await MeasureRig.WaitOutcomeAsync(api, orchestrator, "succeeded", _end, Cancel);

        (int code, string plain) = await StatusAsync(server);
        (int jsonCode, string json) = await StatusAsync(server, "--json");

        string runId = Path.GetFileName(runDir);
        Assert.True(launched is 0, "the run: exit " + launched.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal((0, 0), (code, jsonCode));
        string[] lines = plain.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Contains("whole machine", lines[0], StringComparison.Ordinal);
        Assert.StartsWith("TRACK", lines[1], StringComparison.Ordinal);
        string run = Row(plain, "hx-run");
        Assert.StartsWith(V2LaunchRig.Track, run, StringComparison.Ordinal);
        Assert.Contains(" idle ", run, StringComparison.Ordinal);
        Assert.Contains("success", run, StringComparison.Ordinal);
        // m9: the launcher's worker session carries the run's id in metadata.run, so the run joins it; M1: every waiting
        // read of the real server answered, so nothing reads "not checked".
        Assert.DoesNotContain(StatusMerge.MismatchNote, run, StringComparison.Ordinal);
        Assert.DoesNotContain(StatusMerge.UncheckedNote, plain, StringComparison.Ordinal);
        Assert.Contains(" orch ", Row(plain, "20261202-000000-hxt1-orch"), StringComparison.Ordinal);
        Assert.DoesNotContain(plain.Split('\n'), l => l.Contains("session " + worker, StringComparison.Ordinal));
        List<JsonObject> rows = [.. JsonNode.Parse(json)!["runs"]!.AsArray().Select(r => r!.AsObject())];
        JsonObject runRow = Assert.Single(rows, r => r["run"]?["id"]?.GetValue<string>() == runId);
        Assert.Equal(("index", "idle"), (runRow["table"]!["source"]!.GetValue<string>(), runRow["table"]!["state"]!.GetValue<string>()));
        JsonObject orchRow = Assert.Single(rows, r => r["table"]?["session_id"]?.GetValue<string>() == orchestrator);
        Assert.Equal(("server", "orchestrator"), (orchRow["table"]!["source"]!.GetValue<string>(), orchRow["table"]!["role"]!.GetValue<string>()));
        Assert.DoesNotContain(_rig.Home.Password, plain + json, StringComparison.Ordinal);
        await _rig.FinishAsync();
    }

    [Fact]
    public async Task HX_T3_states_tableAsync()
    {
        OpencodeServer server = await _rig.StartPassingServerAsync();
        using OpencodeApi api = server.Api(directory: null);
        (int launched, string runDir) = await _rig.RunAsync("say hi");
        await _rig.EndLauncherAsync(runDir);
        string done = await SessionAsync(api, SessionMeta.Worker, "20261202-000000-hxt3-done", "PROMPT_TOKENS=4 a quick step");
        Assert.True(await MeasureRig.WaitOutcomeAsync(api, done, "succeeded", _end, Cancel), "the quick step did not succeed");
        string slow = await SessionAsync(api, SessionMeta.Worker, "20261202-000000-hxt3-slow", "PROMPT_TOKENS=4 SLOW=120 a slow step");
        string hung = await SessionAsync(api, SessionMeta.Worker, "20261202-000000-hxt3-hung", "PROMPT_TOKENS=4 HANG a hung model call");
        await WaitActiveAsync(api, slow);
        await WaitActiveAsync(api, hung);

        (_, string running) = await StatusAsync(server);
        OpencodeApi.Answer interrupt = await api.SendAsync(HttpMethod.Post, "/api/session/" + hung + "/interrupt", new JsonObject(), Cancel);
        Assert.True(await MeasureRig.WaitOutcomeAsync(api, hung, "interrupted", _end, Cancel), "the hung call was not interrupted: " + interrupt);
        (_, string interrupted) = await StatusAsync(server);
        await server.StopAsync(Cancel);
        (int staleCode, string stale) = await StatusAsync(server);

        Assert.True(launched is 0, "the run did not succeed");
        Assert.Contains(" running ", Row(running, "20261202-000000-hxt3-slow"), StringComparison.Ordinal);
        Assert.Contains(" running ", Row(running, "20261202-000000-hxt3-hung"), StringComparison.Ordinal);
        Assert.Contains(" idle ", Row(running, "20261202-000000-hxt3-done"), StringComparison.Ordinal);
        Assert.Contains(" interrupted ", Row(interrupted, "20261202-000000-hxt3-hung"), StringComparison.Ordinal);
        Assert.Contains(" running ", Row(interrupted, "20261202-000000-hxt3-slow"), StringComparison.Ordinal);
        Assert.Equal(0, staleCode);
        Assert.Contains("opencode 2 server stale", stale, StringComparison.Ordinal);
        Assert.Contains(" stale ", Row(stale, "hx-run"), StringComparison.Ordinal);
        Assert.Contains(Path.GetFileName(runDir), stale, StringComparison.Ordinal);
        Assert.DoesNotContain(" lost ", stale, StringComparison.Ordinal);
        await _rig.FinishAsync();
    }

    [Theory]
    [InlineData("interrupt")]
    [InlineData("message")]
    public async Task HX_T4_watch_actionsAsync(string action)
    {
        OpencodeServer server = await _rig.StartPassingServerAsync();
        using OpencodeApi api = server.Api(directory: null);
        const string Message = "PROMPT_TOKENS=4 hello from the watch";
        string target = action is "interrupt"
            ? await SessionAsync(api, SessionMeta.Worker, "20261202-000000-hxt4-hung", "PROMPT_TOKENS=4 HANG a hung model call")
            : await SessionAsync(api, SessionMeta.Orchestrator, "20261202-000000-hxt4-idle", "PROMPT_TOKENS=4 orchestrator step");
        if (action is "interrupt")
        {
            await WaitActiveAsync(api, target);
        }
        else
        {
            Assert.True(await MeasureRig.WaitOutcomeAsync(api, target, "succeeded", _end, Cancel), "the orchestrator's step did not succeed");
        }

        int before = _rig.Stub.AgentBodies.Count(b => b.Contains(Message, StringComparison.Ordinal));
        ScriptTerminal terminal = new();
        await using StringWriter text = new();
        await using TextWriter output = TextWriter.Synchronized(text);
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(Cancel);
        StatusHost host = new(async (d, t) => await Task.Delay(d, TimeProvider.System, t), terminal, stop.Token);
        Task<int> watch = Task.Run(async () => await StatusCommand.RunAsync(["--watch", "--interval", "1"], output, StatusReader.Host(), _rig.Home.Work, EnvOf(Sources(server)), host), Cancel);

        // The table has one row, the target session; give the first snapshot time to land.
        await Task.Delay(TimeSpan.FromSeconds(3), TimeProvider.System, Cancel);
        if (action is "interrupt")
        {
            terminal.Press('i');
        }
        else
        {
            terminal.Press('m');
            terminal.Type(Message);
            terminal.Enter();
        }

        terminal.Press('y');
        bool ended = action is "interrupt"
            ? await MeasureRig.WaitOutcomeAsync(api, target, "interrupted", _end, Cancel)
            : await MeasureRig.WaitOutcomeAsync(api, target, "succeeded", _end, Cancel) && await TurnsAsync(Message) > before;
        await Task.Delay(TimeSpan.FromSeconds(3), TimeProvider.System, Cancel);
        terminal.Press('q');
        int code = await watch.WaitAsync(_end, TimeProvider.System, Cancel);
        string seen = action + ": exit " + code.ToString(System.Globalization.CultureInfo.InvariantCulture) + "\n" + text;
        GuardRun.Note(nameof(HX_T4_watch_actionsAsync) + "_" + action, seen);

        Assert.True(ended, seen);
        Assert.Equal(0, code);
        Assert.True(terminal.Drained, "keys left unread: " + seen);
        if (action is "message")
        {
            Assert.Equal(before + 1, _rig.Stub.AgentBodies.Count(b => b.Contains(Message, StringComparison.Ordinal)));
        }

        await _rig.FinishAsync();
    }

    [Fact]
    public async Task HX_T4_watch_archived_targetAsync()
    {
        // M2: the target is archived (as a successor archives its predecessor) while the message's confirmation is open:
        // the y reads the session again and sends nothing (K3: a message to an archived session runs a turn unseen).
        OpencodeServer server = await _rig.StartPassingServerAsync();
        using OpencodeApi api = server.Api(directory: null);
        const string Message = "PROMPT_TOKENS=4 hello to an archived session";
        string target = await SessionAsync(api, SessionMeta.Orchestrator, "20261202-000000-hxt4-arch", "PROMPT_TOKENS=4 orchestrator step");
        Assert.True(await MeasureRig.WaitOutcomeAsync(api, target, "succeeded", _end, Cancel), "the orchestrator's step did not succeed");
        int before = CallsHolding(Message);
        ScriptTerminal terminal = new();
        await using StringWriter text = new();
        await using TextWriter output = TextWriter.Synchronized(text);
        StatusHost host = new(async (d, t) => await Task.Delay(d, TimeProvider.System, t), terminal, Cancel);
        Task<int> watch = Task.Run(async () => await StatusCommand.RunAsync(["--watch", "--interval", "1"], output, StatusReader.Host(), _rig.Home.Work, EnvOf(Sources(server)), host), Cancel);

        await Task.Delay(TimeSpan.FromSeconds(3), TimeProvider.System, Cancel);
        terminal.Press('m');
        terminal.Type(Message);
        terminal.Enter();
        await WaitDrainedAsync(terminal);
        await ArchiveAsync(api, target);
        terminal.Press('y');
        // Time for a turn the message would have started.
        await Task.Delay(TimeSpan.FromSeconds(10), TimeProvider.System, Cancel);
        terminal.Press('q');
        int code = await watch.WaitAsync(_end, TimeProvider.System, Cancel);
        string seen = "archived: exit " + code.ToString(System.Globalization.CultureInfo.InvariantCulture) + "\n" + text;
        GuardRun.Note(nameof(HX_T4_watch_archived_targetAsync), seen);

        Assert.Equal(0, code);
        Assert.True(terminal.Drained, "keys left unread: " + seen);
        Assert.Equal(before, CallsHolding(Message));
        Assert.Contains("not sent: target changed (the session is archived)", seen, StringComparison.Ordinal);
        await _rig.FinishAsync();
    }

    private static async Task ArchiveAsync(OpencodeApi api, string id)
    {
        OpencodeApi.Answer archive = await api.SendAsync(HttpMethod.Patch, "/api/session/" + id, new JsonObject { ["archived"] = true }, Cancel);
        Assert.True(archive.Status is 204, "archive: " + archive);
    }

    // The stub calls holding `marker` so far.
    private int CallsHolding(string marker) => _rig.Stub.AgentBodies.Count(b => b.Contains(marker, StringComparison.Ordinal));

    /// <summary>
    /// Waits until the watch read every key pressed (up to 30 s), then a moment for the draw loop to handle the last.
    /// </summary>
    private static async Task WaitDrainedAsync(ScriptTerminal terminal)
    {
        long start = TimeProvider.System.GetTimestamp();
        while (!terminal.Drained)
        {
            Assert.True(TimeProvider.System.GetElapsedTime(start) < _end, "the watch did not read the keys within 30 s");
            await Task.Delay(TimeSpan.FromMilliseconds(100), TimeProvider.System, Cancel);
        }

        await Task.Delay(TimeSpan.FromMilliseconds(500), TimeProvider.System, Cancel);
    }

    /// <summary>
    /// The stub calls holding <paramref name="marker"/>, once one is there (up to 30 s).
    /// </summary>
    private async Task<int> TurnsAsync(string marker)
    {
        long start = TimeProvider.System.GetTimestamp();
        int Count() => _rig.Stub.AgentBodies.Count(b => b.Contains(marker, StringComparison.Ordinal));
        while (Count() is 0 && TimeProvider.System.GetElapsedTime(start) < _end)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(250), TimeProvider.System, Cancel);
        }

        return Count();
    }
}
