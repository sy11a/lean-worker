using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Harness;

/// <summary>
/// #337, the background-shell measurement round (harness only): on 2.4.2 a shell tool call that reaches its
/// <c>timeout</c> is NOT cut — it answers success with <c>metadata: {status: "running", shellID, pid}</c> and the
/// command goes on as a background shell of the session (MEASURED.md HX-P5-pid1). This class measures the interrupt
/// route (<see cref="HX_P5_interrupt_of_a_running_shellAsync"/>) and the background-shell surface 2.4.2 itself offers
/// (<see cref="HX_P5_background_shell_surfaceAsync"/>); the renamed run-end case stays in <see cref="SandboxCases"/>.
/// The commands are scanner-safe (the guard's redirect scanner refuses arithmetic expansion, so liveness is proven
/// through the harness's own process table: a unique <c>sleep 607</c>, not a tick file). Every case sweeps the
/// processes it could leave behind (kill, best effort, logged) on every path, so no timer survives a red run.
/// </summary>
[Collection(LauncherInProcessDefinition.Name)]
[UnsupportedOSPlatform("windows")]
public sealed class BackgroundShellCases : IAsyncDisposable
{
    /// <summary>
    /// The unique marker of the measurement commands' long sleep: exact cmdline, so a /proc scan cannot hit anything
    /// else on the host.
    /// </summary>
    public const string Sleeper = "sleep 607";

    private readonly V2LaunchRig _rig = new() { ServeAsUnit = true };

    public async ValueTask DisposeAsync()
    {
        await _rig.DisposeAsync();
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// #337, the interrupt route: a shell call with a long <c>timeout</c> (60 s, so the call stays unanswered while it
    /// runs) is interrupted through <c>POST /api/session/&lt;id&gt;/interrupt</c> (the HX-T3 route) while its command is
    /// provably still running (the <see cref="Sleeper"/> process in /proc), and the case pins: the interrupt's answer;
    /// how the run ends (exit, status, the session events); whether the call's answer arrives at all and of which
    /// shape; whether the sleeper survives the interrupt and the run's end; and whether the session still answers a
    /// prompt afterwards. A <c>touch</c> canary after the sleep would show the command ever ran to its end.
    /// </summary>
    [Fact]
    public async Task HX_P5_interrupt_of_a_running_shellAsync()
    {
        OpencodeServer server = await _rig.StartPassingServerAsync();
        using OpencodeApi api = server.Api(directory: null);
        await using EventStream events = await EventStream.OpenAsync(server, V2LaunchRig.Cancel);
        string done = Path.Combine(_rig.Home.Work, "hx-p5-interrupt-done.flag");
        JsonObject call = GuardRun.Call("shell", new JsonObject { ["command"] = SleepCommand(done), ["timeout"] = 60000 });
        Task<(int Code, string RunDir)> run = _rig.RunAsync(GuardRun.Seq(call), o => { o.PermissionMode = "bypassPermissions"; o.TimeoutMinutes = 3; });

        try
        {
            string sessionId = await AwaitShellStartedAsync(events);
            int pidAtInterrupt = PidOf(Sleeper);
            OpencodeApi.Answer interrupt = await api.SendAsync(HttpMethod.Post, "/api/session/" + Uri.EscapeDataString(sessionId) + "/interrupt", new JsonObject(), V2LaunchRig.Cancel);
            (int code, string runDir) = await AwaitRunAsync(run, "the interrupted run did not end within 120 s");
            GuardRun guardRun = GuardRunOf(code, runDir, sessionId, events);
            int pidAfterRun = PidOf(Sleeper);
            bool finished = File.Exists(done);
            string[] swept = Sweep(Sleeper);
            string promptAnswer = await PromptAsync(api, events, sessionId, "echo lw-after-interrupt");
            (JsonObject? success, JsonObject? failure) = AnswerOf(guardRun);
            GuardRun.Note(nameof(HX_P5_interrupt_of_a_running_shellAsync), "command: " + SleepCommand(done) + " (timeout 60000)\ninterrupt: " + interrupt
                + "\n" + Sleeper + " pid at the interrupt: " + pidAtInterrupt.ToString(CultureInfo.InvariantCulture)
                + "\nrun: exit " + code.ToString(CultureInfo.InvariantCulture) + ", " + guardRun.Status
                + "\nsuccess: " + success?.ToJsonString() + "\nfailure: " + failure?.ToJsonString()
                + "\n" + Sleeper + " pid after the run: " + pidAfterRun.ToString(CultureInfo.InvariantCulture)
                + " (0: gone)\nthe command ran to its end: " + finished
                + "\nswept after the run: " + string.Join("; ", swept) + "\nthe session after the interrupt: " + promptAnswer
                + "\nevents: " + EventKinds(guardRun.Events) + "\n" + guardRun.Describe());

            Assert.Equal(200, interrupt.Status);
            Assert.True(pidAtInterrupt is not 0, "the command's sleeper was not running at the interrupt; " + guardRun.Describe());
            Assert.True(success is not null || failure is not null, "the call's answer never arrived after the interrupt; " + guardRun.Describe());
            Assert.False(finished, "the command ran to its end during the case");
            Assert.Equal(0, PidOf(Sleeper));
            await AssertNothingLeftAsync(Sleeper);
        }
        catch (Exception failure)
        {
            await RedNoteAsync(nameof(HX_P5_interrupt_of_a_running_shellAsync), events, run, failure);
            throw;
        }
        finally
        {
            _ = Sweep(Sleeper);
            TryDelete(done);
        }
    }

    /// <summary>
    /// #337, the background-shell surface (2.4.2's own <c>/api/shell</c> routes, from the pinned openapi): a shell call
    /// with <c>timeout</c> 8000 backgrounds (it answers success with running metadata — shellID and pid — while the
    /// command's sleeper goes on); while the run still lingers the case probes <c>GET /api/shell</c> (before the
    /// answer, after it, after the run), <c>GET /api/shell/{id}</c> and its <c>/output</c>,
    /// <c>POST /api/session/&lt;id&gt;/background</c>, <c>POST /api/session/&lt;id&gt;/shell</c> and
    /// <c>DELETE /api/shell/{id}</c>, and pins each answer and whether the sleeper survived the delete. The tools the
    /// model is offered (the stub's agent body) are pinned too.
    /// </summary>
    [Fact]
    public async Task HX_P5_background_shell_surfaceAsync()
    {
        OpencodeServer server = await _rig.StartPassingServerAsync();
        using OpencodeApi api = server.Api(directory: null);
        await using EventStream events = await EventStream.OpenAsync(server, V2LaunchRig.Cancel);
        string done = Path.Combine(_rig.Home.Work, "hx-p5-surface-done.flag");
        JsonObject call = GuardRun.Call("shell", new JsonObject { ["command"] = SleepCommand(done), ["timeout"] = 8000 });
        Task<(int Code, string RunDir)> run = _rig.RunAsync(GuardRun.Seq(call), o => { o.PermissionMode = "bypassPermissions"; o.TimeoutMinutes = 3; });
        List<string> probes = [];

        try
        {
            string sessionId = await AwaitShellStartedAsync(events);
            string work = Uri.EscapeDataString(_rig.Home.Work);
            await ProbeBeforeAnswerAsync(api, work, probes);

            (string? id, JsonObject? success, JsonObject? failure) = await AwaitShellAnswerAsync(events, sessionId);
            string? shellId = success?["metadata"]?["shellID"]?.GetValue<string>();
            int? metadataPid = success?["metadata"]?["pid"]?.GetValue<int>();
            int hostPid = PidOf(Sleeper);
            probes.Add("the call " + id + " answered: success " + M7Probe.Clip(success?.ToJsonString() ?? string.Empty, 1500) + " failure " + failure?.ToJsonString()
                + "\nmetadata pid " + metadataPid?.ToString(CultureInfo.InvariantCulture) + " (the sandbox's pid namespace); host " + Sleeper + " pid: " + hostPid.ToString(CultureInfo.InvariantCulture));
            Assert.True(success is not null || failure is not null, "the call's answer never arrived; " + RunSoFar(run));
            Assert.True(shellId is not null, "the backgrounding answer carries no metadata.shellID; " + RunSoFar(run));
            Assert.True(hostPid is not 0, "the sleeper is not running on the host after the backgrounding answer; " + RunSoFar(run));
            RegistryProbes registry = await ProbeRegistryAsync(api, work, shellId, probes);
            KillProbe kill = await ProbeKillAsync(api, sessionId, work, shellId, probes);

            (int code, string runDir) = await AwaitRunAsync(run, "the run did not end within 120 s");
            (int pidAfterRun, string[] swept, GuardRun guardRun) = await TailAsync(api, work, code, runDir, events, sessionId, probes);
            probes.Add("tools offered: " + ToolsOffered() + "; " + Sleeper + " pid after the run: " + pidAfterRun.ToString(CultureInfo.InvariantCulture) + " (0: gone)");
            GuardRun.Note(nameof(HX_P5_background_shell_surfaceAsync), "command: " + SleepCommand(done) + " (timeout 8000)\nrun: exit " + code.ToString(CultureInfo.InvariantCulture) + ", " + guardRun.Status
                + "\nswept: " + string.Join("; ", swept) + "\nevents: " + EventKinds(guardRun.Events) + "\n" + string.Join('\n', probes) + "\n" + guardRun.Describe());

            Assert.Equal("running", success?["metadata"]?["status"]?.GetValue<string>());
            Assert.True(metadataPid is > 0, "the backgrounding answer carries no metadata.pid; " + RunSoFar(run));
            Assert.Contains(shellId, registry.Listed.Body, StringComparison.Ordinal);
            Assert.Contains(shellId, registry.One.Body, StringComparison.Ordinal);
            Assert.False(kill.PidAlive, "the sleeper survived DELETE /api/shell/<id>");
            Assert.DoesNotContain(shellId, kill.After.Body, StringComparison.Ordinal);
            Assert.Equal(0, PidOf(Sleeper));
            await AssertNothingLeftAsync(Sleeper);
        }
        catch (Exception failure)
        {
            await RedNoteAsync(nameof(HX_P5_background_shell_surfaceAsync), events, run, failure);
            throw;
        }
        finally
        {
            _ = Sweep(Sleeper);
            TryDelete(done);
        }
    }

    /// <summary>
    /// #337: the command of the backgrounding measurements — the proven shape of the renamed run-end case plus a
    /// <c>touch</c> canary whose <paramref name="done"/> file only appears if the command ever ran to its end. The
    /// <see cref="Sleeper"/> is the liveness marker the case watches in /proc; the guard's scanner refuses arithmetic
    /// and redirections, so there are none.
    /// </summary>
    private static string SleepCommand(string done) => "(sleep 4242 &); echo lw-p5-bg-started; " + Sleeper + "; touch " + done;

    /// <summary>
    /// The lowest host pid whose cmdline is exactly <paramref name="cmdline"/> (a unique command), else 0. The
    /// sandbox's pid namespace hides its internal pids, so the metadata's pid never matches this — the host sees the
    /// sleeper under its own pid, by its cmdline.
    /// </summary>
    private static int PidOf(string cmdline)
    {
        return Directory.GetDirectories("/proc")
            .Where(d => int.TryParse(Path.GetFileName(d), NumberStyles.None, CultureInfo.InvariantCulture, out _))
            .Select(d => (Pid: int.Parse(Path.GetFileName(d), CultureInfo.InvariantCulture), Cmdline: ReadCmdline(d)))
            .Where(x => x.Cmdline == cmdline)
            .Select(x => x.Pid)
            .Order()
            .FirstOrDefault();
    }

    private static void TryDelete(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (IOException)
        {
            // best effort
        }
    }

    /// <summary>
    /// The run's one call: its answer as (success, failure) data; nulls while the call has no answer.
    /// </summary>
    private static (JsonObject? Success, JsonObject? Failure) AnswerOf(GuardRun run)
    {
        string? id = run.CallIds.Length is 1 ? run.CallIds[0] : null;
        JsonObject? success = id is null ? null : run.Data("session.tool.success").FirstOrDefault(d => HookLog.Text(d["id"]) == id);
        return (success, id is null ? null : run.Failure(id));
    }

    /// <summary>
    /// Waits until the run's session execution started AND its shell call was made (<c>session.tool.called</c>), then
    /// settles 2 s (the sandbox and the command are up) and returns the session id.
    /// </summary>
    private static async Task<string> AwaitShellStartedAsync(EventStream events)
    {
        long start = TimeProvider.System.GetTimestamp();
        while (true)
        {
            string? id = events.Events.Where(e => EventStream.TypeOf(e) is "session.execution.started")
                .Select(e => ContractCases.SessionIdOf(e)).FirstOrDefault(found => found is not null);
            bool called = events.Events.Any(e => EventStream.TypeOf(e) is "session.tool.called");
            if (id is not null && called)
            {
                await Task.Delay(TimeSpan.FromSeconds(3), TimeProvider.System, V2LaunchRig.Cancel);
                return id;
            }

            Assert.True(TimeProvider.System.GetElapsedTime(start) <= TimeSpan.FromSeconds(90), "the run never made its shell call within 90 s");
            await Task.Delay(TimeSpan.FromMilliseconds(250), TimeProvider.System, V2LaunchRig.Cancel);
        }
    }

    /// <summary>
    /// Awaits the background launch, bounded; a launch that outlives <paramref name="message"/>'s bound is a red case.
    /// </summary>
    private static async Task<(int Code, string RunDir)> AwaitRunAsync(Task<(int Code, string RunDir)> run, string message)
    {
        try
        {
            return await run.WaitAsync(TimeSpan.FromSeconds(120), TimeProvider.System, V2LaunchRig.Cancel);
        }
        catch (TimeoutException)
        {
            Assert.Fail(message);
            throw; // unreachable
        }
    }

    /// <summary>
    /// The run's one shell call from <paramref name="events"/>: its id and the answer's data (success or failure),
    /// once one arrives; a call with no answer within 30 s fails the case.
    /// </summary>
    private static async Task<(string? Id, JsonObject? Success, JsonObject? Failure)> AwaitShellAnswerAsync(EventStream events, string sessionId)
    {
        long start = TimeProvider.System.GetTimestamp();
        while (true)
        {
            (string? Id, JsonObject? Success, JsonObject? Failure) found = CallOf(events, sessionId);
            if (found.Success is not null || found.Failure is not null)
            {
                return found;
            }

            Assert.True(TimeProvider.System.GetElapsedTime(start) <= TimeSpan.FromSeconds(30), "the backgrounding answer never arrived");
            await Task.Delay(TimeSpan.FromMilliseconds(200), TimeProvider.System, V2LaunchRig.Cancel);
        }
    }

    /// <summary>
    /// The session's one shell call so far: its id and the answer's data, or nulls while none arrived.
    /// </summary>
    private static (string? Id, JsonObject? Success, JsonObject? Failure) CallOf(EventStream events, string sessionId)
    {
        JsonObject[] own = [.. events.Events.Where(e => ContractCases.SessionIdOf(e) == sessionId)];
        string? id = own.Where(e => EventStream.TypeOf(e) is "session.tool.called")
            .Select(e => FillCases.Payload(e)["data"]?["id"]?.GetValue<string>()).FirstOrDefault();
        JsonObject? success = own.Select(e => DataOf(e)).FirstOrDefault(d => d.Type is "session.tool.success" && HookLog.Text(d.Data?["id"]) == id).Data;
        JsonObject? failure = own.Select(e => DataOf(e)).FirstOrDefault(d => d.Type is "session.tool.failed" && HookLog.Text(d.Data?["id"]) == id).Data;
        return (id, success, failure);
    }

    private static (string? Type, JsonObject? Data) DataOf(JsonObject e) => (EventStream.TypeOf(e), FillCases.Payload(e)["data"] as JsonObject);

    private static GuardRun GuardRunOf(int code, string runDir, string sessionId, EventStream events) =>
        new(code, runDir, sessionId, [.. events.Events.Where(e => ContractCases.SessionIdOf(e) == sessionId)], []);

    /// <summary>
    /// The distinct event types of <paramref name="events"/> with their counts, in first-seen order (the stream shape).
    /// </summary>
    private static string EventKinds(IReadOnlyList<JsonObject> events)
    {
        Dictionary<string, int> counts = [];
        foreach (JsonObject e in events)
        {
            string? type = EventStream.TypeOf(e);
            if (type is not null)
            {
                counts[type] = counts.GetValueOrDefault(type) + 1;
            }
        }

        return string.Join(", ", counts.Select(kv => kv.Key + "×" + kv.Value.ToString(CultureInfo.InvariantCulture)));
    }

    /// <summary>
    /// What is known of a run that may still be in flight (for a red path's message).
    /// </summary>
    private static string RunSoFar(Task<(int Code, string RunDir)> run) => "run " + (run.IsCompleted ? "ended" : "still running");

    /// <summary>
    /// Every process whose cmdline contains any of <paramref name="needles"/> is killed (best effort); returns what it
    /// found as <c>pid: cmdline</c>, so a red run leaves no sleeper behind and the note tells what was swept.
    /// </summary>
    private static string[] Sweep(params string[] needles)
    {
        (int Pid, string Cmdline)[] found = [.. Directory.GetDirectories("/proc")
            .Where(d => int.TryParse(Path.GetFileName(d), NumberStyles.None, CultureInfo.InvariantCulture, out _))
            .Select(d => (Pid: int.Parse(Path.GetFileName(d), CultureInfo.InvariantCulture), Cmdline: ReadCmdline(d)))
            .Where(x => needles.Any(n => x.Cmdline.Contains(n, StringComparison.Ordinal))),
        ];
        foreach ((int pid, _) in found)
        {
            try
            {
                using Process leftover = Process.GetProcessById(pid);
                leftover.Kill(entireProcessTree: true);
            }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // already gone
            }
        }

        return [.. found.Select(x => x.Pid.ToString(CultureInfo.InvariantCulture) + ": " + x.Cmdline)];
    }

    private static string ReadCmdline(string procDir) =>
        ReadAllTextOrEmpty(Path.Combine(procDir, "cmdline")).Replace('\0', ' ').Trim();

    private static string ReadAllTextOrEmpty(string path)
    {
        try
        {
            return File.ReadAllText(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return string.Empty;
        }
    }

    /// <summary>
    /// After a short wait: no <c>sleep 4242</c> and no process with <c>lean-worker-shell</c> in its cmdline (the
    /// sandbox's bwrap or its outer script) is left on the host; nor any process whose cmdline is one of
    /// <paramref name="alsoGone"/>.
    /// </summary>
    private static async Task AssertNothingLeftAsync(params string[] alsoGone)
    {
        await Task.Delay(TimeSpan.FromSeconds(2), TimeProvider.System, V2LaunchRig.Cancel);
        IEnumerable<string> pids = Directory.GetDirectories("/proc").Where(d => int.TryParse(Path.GetFileName(d), NumberStyles.None, CultureInfo.InvariantCulture, out _));
        (string Dir, string Cmdline)[] all = [.. pids.Select(d => (d, ReadAllTextOrEmpty(Path.Combine(d, "cmdline")).Replace('\0', ' ').Trim()))];
        string[] sleeps = [.. all.Where(p => p.Cmdline is "sleep 4242" || alsoGone.Contains(p.Cmdline, StringComparer.Ordinal)).Select(p => p.Dir + ": " + p.Cmdline)];
        string[] shells = [.. all.Where(p => p.Cmdline.Contains(FloorV2.ShellScriptName, StringComparison.Ordinal)).Select(p => p.Dir + ": " + p.Cmdline)];
        Assert.True(sleeps.Length is 0, "the background sleep outlived the sandbox: " + string.Join(", ", sleeps));
        Assert.True(shells.Length is 0, "a process of the sandbox outlived the call: " + string.Join("; ", shells));
    }

    /// <summary>
    /// One prompt on the session through the API (no run client): the stub's <c>TOOL_SEQ</c> asks for one
    /// <paramref name="command"/> shell call; the note text says what was observed (the prompt's answer and the call's,
    /// or no tool call within 20 s) — whether the session is usable is measured, not assumed.
    /// </summary>
    private static async Task<string> PromptAsync(OpencodeApi api, EventStream events, string sessionId, string command)
    {
        int before = events.Events.Count;
        OpencodeApi.Answer answer = await api.SendAsync(HttpMethod.Post, "/api/session/" + Uri.EscapeDataString(sessionId) + "/prompt",
            new JsonObject { ["text"] = GuardRun.Seq(GuardRun.Shell(command)) }, V2LaunchRig.Cancel);
        long start = TimeProvider.System.GetTimestamp();
        while (!events.Events.Skip(before).Any(e => IsToolEvent(e)))
        {
            if (TimeProvider.System.GetElapsedTime(start) > TimeSpan.FromSeconds(20))
            {
                (string? pendingId, JsonObject? pendingSuccess, JsonObject? pendingFailure) = CallOf(events, sessionId);
                return "prompt " + answer.Status.ToString(CultureInfo.InvariantCulture) + " " + M7Probe.Clip(answer.Body, 300)
                    + "; NO tool call within 20 s (the run's own call answered: success " + M7Probe.Clip(pendingSuccess?.ToJsonString() ?? string.Empty, 200)
                    + " failure " + pendingFailure?.ToJsonString() + ")";
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250), TimeProvider.System, V2LaunchRig.Cancel);
        }

        (string? id, JsonObject? success, JsonObject? failure) = CallOf(events, sessionId);
        return "prompt " + answer.Status.ToString(CultureInfo.InvariantCulture) + " " + M7Probe.Clip(answer.Body, 300) + "; its call answered: success "
            + M7Probe.Clip(success?.ToJsonString() ?? string.Empty, 300) + " failure " + failure?.ToJsonString();
    }

    private static bool IsToolEvent(JsonObject e) => EventStream.TypeOf(e) is "session.tool.called" or "session.tool.success" or "session.tool.failed";

    /// <summary>
    /// The red path's evidence, written before the case fails: the failure, the sleeper's state, the work folder's
    /// listing, the background launch's state and every event seen so far (with the tool events' bodies).
    /// </summary>
    private static async Task RedNoteAsync(string name, EventStream events, Task<(int Code, string RunDir)> run, Exception failure)
    {
        string runState = RunState(run);
        string tools = string.Join('\n', events.Events
            .Where(e => EventStream.TypeOf(e) is not null && EventStream.TypeOf(e)!.StartsWith("session.tool.", StringComparison.Ordinal))
            .Select(e => EventStream.TypeOf(e) + " " + M7Probe.Clip(FillCases.Payload(e)["data"]?.ToJsonString() ?? string.Empty, 600)));
        await Task.Delay(TimeSpan.FromSeconds(2), TimeProvider.System, V2LaunchRig.Cancel);
        GuardRun.Note(name + "-red", "failed: " + failure.Message + "\n" + failure.StackTrace + "\n" + Sleeper + " pid: "
            + PidOf(Sleeper).ToString(CultureInfo.InvariantCulture) + "\n" + runState + "\ntool events:\n" + tools + "\nevents: " + EventKinds([.. events.Events]));
    }

    private static string RunState(Task<(int Code, string RunDir)> run)
    {
        if (!run.IsCompleted)
        {
            return "run still in flight";
        }

        return run.Status is TaskStatus.Faulted ? "run faulted: " + run.Exception?.InnerException?.Message : "run ended";
    }

    /// <summary>
    /// The two pre-answer probes: is a foreground (not yet backgrounded) tool shell already listed in the registry,
    /// under the work location and under the server's default location.
    /// </summary>
    private static async Task ProbeBeforeAnswerAsync(OpencodeApi api, string work, List<string> probes)
    {
        probes.Add("GET /api/shell (work, before the answer): " + await api.SendAsync(HttpMethod.Get, "/api/shell?location%5Bdirectory%5D=" + work, body: null, V2LaunchRig.Cancel));
        probes.Add("GET /api/shell (default location, before the answer): " + await api.SendAsync(HttpMethod.Get, "/api/shell", body: null, V2LaunchRig.Cancel));
    }

    /// <summary>
    /// One answer each of <c>GET /api/shell</c> (the list), <c>GET /api/shell/{id}</c> and its <c>/output</c>, probed
    /// while the background shell runs.
    /// </summary>
    private sealed record RegistryProbes(OpencodeApi.Answer Listed, OpencodeApi.Answer One, OpencodeApi.Answer Output);

    /// <summary>
    /// Probes the three reads and notes them.
    /// </summary>
    private static async Task<RegistryProbes> ProbeRegistryAsync(OpencodeApi api, string work, string shellId, List<string> probes)
    {
        OpencodeApi.Answer listed = await api.SendAsync(HttpMethod.Get, "/api/shell?location%5Bdirectory%5D=" + work, body: null, V2LaunchRig.Cancel);
        OpencodeApi.Answer one = await api.SendAsync(HttpMethod.Get, "/api/shell/" + Uri.EscapeDataString(shellId) + "?location%5Bdirectory%5D=" + work, body: null, V2LaunchRig.Cancel);
        OpencodeApi.Answer output = await api.SendAsync(HttpMethod.Get, "/api/shell/" + Uri.EscapeDataString(shellId) + "/output?location%5Bdirectory%5D=" + work, body: null, V2LaunchRig.Cancel);
        probes.Add("GET /api/shell (work, after the answer): " + M7Probe.Clip(listed.ToString(), 1200));
        probes.Add("GET /api/shell/" + shellId + ": " + M7Probe.Clip(one.ToString(), 1200));
        probes.Add("GET /api/shell/" + shellId + "/output: " + M7Probe.Clip(output.ToString(), 800));
        return new RegistryProbes(listed, one, output);
    }

    /// <summary>
    /// <c>POST /api/session/&lt;id&gt;/background</c> and <c>DELETE /api/shell/{id}</c> probed on the running shell:
    /// the sleeper's liveness before and 3 s after the delete, the registry's list afterwards, and the single-shell
    /// read after the delete.
    /// </summary>
    private sealed record KillProbe(bool PidAlive, OpencodeApi.Answer After, OpencodeApi.Answer One);

    private static async Task<KillProbe> ProbeKillAsync(OpencodeApi api, string sessionId, string work, string shellId, List<string> probes)
    {
        OpencodeApi.Answer background = await api.SendAsync(HttpMethod.Post, "/api/session/" + Uri.EscapeDataString(sessionId) + "/background", new JsonObject(), V2LaunchRig.Cancel);
        int pidBefore = PidOf(Sleeper);
        OpencodeApi.Answer killed = await api.SendAsync(HttpMethod.Delete, "/api/shell/" + Uri.EscapeDataString(shellId) + "?location%5Bdirectory%5D=" + work, body: null, V2LaunchRig.Cancel);
        await Task.Delay(TimeSpan.FromSeconds(3), TimeProvider.System, V2LaunchRig.Cancel);
        int pidAfter = PidOf(Sleeper);
        OpencodeApi.Answer after = await api.SendAsync(HttpMethod.Get, "/api/shell?location%5Bdirectory%5D=" + work, body: null, V2LaunchRig.Cancel);
        OpencodeApi.Answer one = await api.SendAsync(HttpMethod.Get, "/api/shell/" + Uri.EscapeDataString(shellId) + "?location%5Bdirectory%5D=" + work, body: null, V2LaunchRig.Cancel);
        probes.Add("POST /api/session/<id>/background: " + background + "; DELETE /api/shell/" + shellId + ": " + killed
            + "; " + Sleeper + " host pid " + pidBefore.ToString(CultureInfo.InvariantCulture) + " → " + pidAfter.ToString(CultureInfo.InvariantCulture) + " after 3 s"
            + "; GET /api/shell after: " + M7Probe.Clip(after.ToString(), 600) + "; GET /api/shell/{id} after: " + M7Probe.Clip(one.ToString(), 600));
        return new KillProbe(pidAfter is not 0, after, one);
    }

    /// <summary>
    /// The after-run probes: the registry once the run ended, and the session's own shell route
    /// (<c>POST /api/session/&lt;id&gt;/shell</c>) on the ended run's session.
    /// </summary>
    private static async Task ProbeAfterRunAsync(OpencodeApi api, string sessionId, string work, List<string> probes)
    {
        OpencodeApi.Answer afterRun = await api.SendAsync(HttpMethod.Get, "/api/shell?location%5Bdirectory%5D=" + work, body: null, V2LaunchRig.Cancel);
        OpencodeApi.Answer sessionShell = await api.SendAsync(HttpMethod.Post, "/api/session/" + Uri.EscapeDataString(sessionId) + "/shell",
            new JsonObject { ["command"] = "echo lw-session-shell" }, V2LaunchRig.Cancel);
        probes.Add("GET /api/shell after the run: " + M7Probe.Clip(afterRun.ToString(), 800));
        probes.Add("POST /api/session/<id>/shell {echo}: " + M7Probe.Clip(sessionShell.ToString(), 800));
    }

    /// <summary>
    /// Sweeps the sleeper after the run ended, builds the run's <see cref="GuardRun"/> and probes the after-run routes;
    /// returns what the case's note and asserts need.
    /// </summary>
    private static async Task<(int PidAfterRun, string[] Swept, GuardRun Run)> TailAsync(OpencodeApi api, string work, int code, string runDir, EventStream events, string sessionId, List<string> probes)
    {
        int pidAfterRun = PidOf(Sleeper);
        string[] swept = Sweep(Sleeper);
        GuardRun guardRun = GuardRunOf(code, runDir, sessionId, events);
        await ProbeAfterRunAsync(api, sessionId, work, probes);
        return (pidAfterRun, swept, guardRun);
    }

    /// <summary>
    /// The tools the stub model was offered on the run's first agent call (name and argument names).
    /// </summary>
    private string ToolsOffered()
    {
        IReadOnlyList<string> bodies = _rig.Stub.AgentBodies;
        JsonArray tools = bodies.Count is 0 ? [] : JsonNode.Parse(bodies[0])?["tools"] as JsonArray ?? [];
        return string.Join("; ", tools.Select(t => HookLog.Text(t?["function"]?["name"]) + "(" + string.Join(',', (t?["function"]?["parameters"]?["properties"] as JsonObject ?? []).Select(p => p.Key)) + ")"));
    }
}
