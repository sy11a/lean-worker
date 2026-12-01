using System.Collections;
using System.Globalization;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Harness;

/// <summary>
/// P3-04 (spec L1-L4, W5, S6): a v2 run driven end to end against the real opencode 2.4.2 server and the stub model in a
/// temp home, through <see cref="V2LaunchRig"/>: HX-L1-client, HX-L2-unknown-event, HX-L3-client-dies-follow,
/// HX-W5-timeout-interrupt and HX-S6-restart-cut. The cases that need to see or change the event stream (L2) or a server
/// that changes process (S6) reach the real server through <see cref="ForwardingHandler"/> (Options.ServerHandler), so
/// the server's identity is its <c>/api/info</c> pid and the process's start time.
/// </summary>
[Collection(LauncherInProcessDefinition.Name)]
[UnsupportedOSPlatform("windows")]
public sealed class ClientDriveCases : IAsyncDisposable
{
    private readonly V2LaunchRig _rig = new();

    private static CancellationToken Cancel => V2LaunchRig.Cancel;

    public async ValueTask DisposeAsync()
    {
        await _rig.DisposeAsync();
        GC.SuppressFinalize(this);
    }

    private static string Text(JsonObject summary, string key) => summary[key]?.ToJsonString() ?? "null";

    private static string Describe(string runDir)
    {
        JsonObject summary = V2LaunchRig.Summary(runDir);
        string runLog = Path.Combine(runDir, "run.log");
        return "status " + Text(summary, "status") + ", notes " + Text(summary, "notes") + "\nrun.log:\n"
               + (File.Exists(runLog) ? File.ReadAllText(runLog) : "(none)") + "\nlauncher log:\n" + V2LaunchRig.LauncherLog(runDir);
    }

    private static string SessionIdOf(string runDir) =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(runDir, "status.json")))!["session_id"]!.GetValue<string>();

    /// <summary>
    /// Spec L1: one worker session, confirmed before the client runs (the launcher's log: the event stream open, then
    /// the client), driven by <c>&lt;v2 home&gt;/bin/opencode run --server</c> to <c>success</c>; the turns the run
    /// counted from the events equal the session's finished assistant messages. It also measures the stated limit of
    /// L1: the launcher's own environment holds both password variables, the client's (<see
    /// cref="Opencode2Runtime.ClientEnvironment"/>) holds neither, so the client has to find the password through the
    /// v2 home's <c>service.json</c>. If 2.4.2's <c>run --server</c> does not, the case fails saying so.
    /// </summary>
    [Fact]
    public async Task HX_L1_clientAsync()
    {
        OpencodeServer server = await _rig.StartPassingServerAsync();
        (string, string?)[] passwords = [.. Opencode2Runtime.PasswordVariables.Select(v => (v, (string?)_rig.Home.Password))];
        Hashtable launcher = new() { ["PATH"] = Environment.GetEnvironmentVariable("PATH"), ["LANG"] = "C.UTF-8" };
        foreach ((string name, string? value) in passwords)
        {
            launcher[name] = value;
        }

        Dictionary<string, string?> client = Opencode2Runtime.ClientEnvironment(V2Home.Create(_rig.Home.Home, []), launcher);
        Assert.All(Opencode2Runtime.PasswordVariables, v => Assert.True(!client.TryGetValue(v, out string? set) || set is null, v + " reaches the run client"));

        (int code, string runDir) = await _rig.RunAsync("say hi", configure: null, passwords);

        JsonObject summary = V2LaunchRig.Summary(runDir);
        string status = summary["status"]!.GetValue<string>();
        TestContext.Current.TestOutputHelper?.WriteLine("HX-L1-client: with no password variable the run ended " + status + " (exit " + code.ToString(CultureInfo.InvariantCulture) + ")");
        if (status is not "success")
        {
            Assert.Fail("HX-L1-client: 2.4.2's run --server did not find the server password through the v2 home (service.json) with no password variable in its environment (Opencode2Runtime.ClientEnvironment removes them); " + Describe(runDir));
        }

        string id = SessionIdOf(runDir);
        (int got, string body) = await server.GetAsync("/api/session/" + id, Cancel);
        Assert.True(got is 200, "GET /api/session/" + id + ": " + body);
        string log = V2LaunchRig.LauncherLog(runDir);
        Assert.Contains("GET /api/event open", log, StringComparison.Ordinal);
        (int listed, string messages) = await server.GetAsync("/api/session/" + id + "/message?order=asc&limit=200", Cancel);
        Assert.True(listed is 200, messages);
        int finished = JsonNode.Parse(messages)!["data"]!.AsArray().OfType<JsonObject>()
            .Count(m => m["type"]?.GetValue<string>() is "assistant" && m["finish"] is not null);
        Assert.Equal(finished, summary["num_turns"]!.GetValue<int>());
        Assert.False(File.Exists(_rig.Marker), "the v1 opencode on PATH ran");
        await _rig.FinishAsync();
    }

    /// <summary>
    /// Spec L2: an event type outside 2.4.2's known set on the run's session (a fixture shape with an unknown
    /// <c>session.*</c> type, put in front of the real stream) is a metering failure: the run ends <c>error</c>, never
    /// <c>success</c>, with the reason in its notes.
    /// </summary>
    [Fact]
    public async Task HX_L2_unknown_eventAsync()
    {
        _ = await _rig.StartPassingServerAsync();
        using ForwardingHandler handler = new() { Unknown = "session.lw-probe-unknown" };

        (int code, string runDir) = await _rig.RunAsync("say hi", o => o.ServerHandler = handler);

        JsonObject summary = V2LaunchRig.Summary(runDir);
        Assert.True(summary["status"]!.GetValue<string>() is "error", Describe(runDir));
        Assert.NotEqual(0, code);
        Assert.Contains("unknown opencode 2 event type session.lw-probe-unknown", Text(summary, "notes"), StringComparison.Ordinal);
        Assert.True(handler.Injected, "the unknown event was never put into the stream");
        await _rig.FinishAsync();
    }

    /// <summary>
    /// Spec L3: a SIGKILL of the run client in the middle of the model call (the stub answers after 8 s) leaves the
    /// session running; the launcher follows it on and ends <c>success</c> with the step's tokens.
    /// </summary>
    [Fact]
    public async Task HX_L3_client_dies_followAsync()
    {
        _ = await _rig.StartPassingServerAsync();
        Task<(int Code, string RunDir)> run = Task.Run(async () => await _rig.RunAsync("SLOW=8 say hi"), Cancel);

        string id = await SessionIdWhenRunningAsync();
        await Task.Delay(TimeSpan.FromSeconds(2), TimeProvider.System, Cancel);
        IReadOnlyList<int> clients = ClientProcesses(id);
        Assert.NotEmpty(clients);
        foreach (int pid in clients)
        {
            await Signals.SendAsync(pid, "KILL", Cancel);
        }

        (_, string runDir) = await run;

        JsonObject summary = V2LaunchRig.Summary(runDir);
        Assert.True(summary["status"]!.GetValue<string>() is "success", Describe(runDir));
        Assert.True(summary["num_turns"]!.GetValue<int>() >= 1, Describe(runDir));
        Assert.True(summary["api_calls"]!.GetValue<int>() >= 1, Describe(runDir));
        await _rig.FinishAsync();
    }

    /// <summary>
    /// Spec W5: a model call that never answers (HANG) under a 1-minute timeout: the stop interrupts the session through
    /// the API and it ends there; the run is <c>timed-out</c> and the launcher's log shows the interrupt and no SIGKILL.
    /// </summary>
    [Fact]
    public async Task HX_W5_timeout_interruptAsync()
    {
        _ = await _rig.StartPassingServerAsync();

        (_, string runDir) = await _rig.RunAsync("HANG", o => o.TimeoutMinutes = 1);

        JsonObject summary = V2LaunchRig.Summary(runDir);
        string log = V2LaunchRig.LauncherLog(runDir);
        Assert.True(summary["status"]!.GetValue<string>() is "timed-out", Describe(runDir));
        Assert.Contains("stop (timeout): POST /api/session/", log, StringComparison.Ordinal);
        Assert.DoesNotContain("SIGKILL", log, StringComparison.Ordinal);
        await _rig.FinishAsync();
    }

    /// <summary>
    /// Spec S6: a plain <c>serve</c> restarted under a run (another process on the same port) cuts the session, which
    /// stays busy without idle and not active: the run ends <c>crashed</c> with the note <c>server restarted</c>.
    /// </summary>
    [Fact]
    public async Task HX_S6_restart_cutAsync()
    {
        _ = await _rig.StartPassingServerAsync();
        using ForwardingHandler handler = new();
        Task<(int Code, string RunDir)> run = Task.Run(async () => await _rig.RunAsync("SLOW=30 say hi", o => o.ServerHandler = handler), Cancel);

        _ = await SessionIdWhenRunningAsync();
        await Task.Delay(TimeSpan.FromSeconds(3), TimeProvider.System, Cancel);
        OpencodeServer restarted = await _rig.RestartServerAsync();

        (_, string runDir) = await run;

        JsonObject summary = V2LaunchRig.Summary(runDir);
        Assert.True(summary["status"]!.GetValue<string>() is "crashed", Describe(runDir));
        Assert.Contains(SessionFollower.RestartedNote, Text(summary, "notes"), StringComparison.Ordinal);
        Assert.False(restarted.HasExited, "the restarted server stopped:\n" + restarted.Output);
        await _rig.FinishAsync();
    }

    /// <summary>
    /// The session id once status.json records it and its run client runs (up to 60 s).
    /// </summary>
    private async Task<string> SessionIdWhenRunningAsync()
    {
        for (int i = 0; i < 600; i++)
        {
            string? id = Directory.GetFiles(_rig.RunsRoot, "status.json", SearchOption.AllDirectories)
                .Select(f => JsonNode.Parse(File.ReadAllText(f))?["session_id"]?.GetValue<string>()).FirstOrDefault(s => s is not null);
            if (id is not null && ClientProcesses(id).Count > 0)
            {
                return id;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100), TimeProvider.System, Cancel);
        }

        throw new TimeoutException("the run client of the v2 run never ran");
    }

    /// <summary>
    /// The processes whose command line is a run client of session <paramref name="id"/>.
    /// </summary>
    private static List<int> ClientProcesses(string id)
    {
        List<int> pids = [];
        foreach (string dir in Directory.GetDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(dir), NumberStyles.None, CultureInfo.InvariantCulture, out int pid))
            {
                continue;
            }

            string[] args;
            try
            {
                args = Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(dir, "cmdline"))).Split('\0');
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            if (args.Contains("--server", StringComparer.Ordinal) && args.Contains(id, StringComparer.Ordinal) && args.Contains("run", StringComparer.Ordinal))
            {
                pids.Add(pid);
            }
        }

        return pids;
    }

    /// <summary>
    /// The launcher's connection to the real server as a fake handler (no listener check): every request goes to the
    /// server as sent. With <see cref="Unknown"/> set, <c>GET /api/event</c> gets one event of that type on the run's
    /// session (the id the create asked for) in front of the real stream, built from the fixture shape of
    /// <c>session.execution.started</c>.
    /// </summary>
    private sealed class ForwardingHandler : HttpMessageHandler
    {
        private readonly SocketsHttpHandler _socket = new() { UseProxy = false, AllowAutoRedirect = false, UseCookies = false };
        private readonly HttpMessageInvoker _server;
        private string? _session;

        public ForwardingHandler() => _server = new HttpMessageInvoker(_socket, disposeHandler: false);

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _server.Dispose();
                _socket.Dispose();
            }

            base.Dispose(disposing);
        }

        public string? Unknown { get; init; }

        public bool Injected { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Post && path is "/api/session" && request.Content is not null)
            {
                _session = JsonNode.Parse(await request.Content.ReadAsStringAsync(cancellationToken))?["id"]?.GetValue<string>();
            }

            HttpResponseMessage response = await _server.SendAsync(request, cancellationToken);
            if (Unknown is null || _session is null || path is not "/api/event" || !response.IsSuccessStatusCode)
            {
                return response;
            }

            Stream real = await response.Content.ReadAsStreamAsync(cancellationToken);
            JsonObject evt = FixtureEvent(Unknown, _session);
            response.Content = new StreamContent(new PrefixStream(Encoding.UTF8.GetBytes("data: " + evt.ToJsonString() + "\n\n"), real));
            Injected = true;
            return response;
        }

        private static JsonObject FixtureEvent(string type, string session)
        {
            JsonObject shapes = JsonNode.Parse(File.ReadAllText(Path.Combine(ContractFixture.Folder, OpencodeBinary.Version, "events.json")))!.AsObject();
            JsonObject evt = Instance(shapes["session.execution.started"])!.AsObject();
            evt["type"] = type;
            evt["data"]!["sessionID"] = session;
            return evt;
        }

        private static JsonNode? Instance(JsonNode? shape)
        {
            return shape switch
            {
                JsonObject o => new JsonObject(o.Select(kv => KeyValuePair.Create(kv.Key, Instance(kv.Value)))),
                JsonValue v when v.TryGetValue(out string? kind) && kind is "number" => JsonValue.Create(0),
                JsonValue v when v.TryGetValue(out string? kind) && kind is "boolean" => JsonValue.Create(value: false),
                JsonValue => JsonValue.Create("x"),
                _ => null,
            };
        }
    }

    /// <summary>
    /// <paramref name="prefix"/>, then <paramref name="rest"/>.
    /// </summary>
    private sealed class PrefixStream(byte[] prefix, Stream rest) : Stream
    {
        private int _at;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_at >= prefix.Length)
            {
                return await rest.ReadAsync(buffer, cancellationToken);
            }

            int n = Math.Min(buffer.Length, prefix.Length - _at);
            prefix.AsMemory(_at, n).CopyTo(buffer);
            _at += n;
            return n;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                rest.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
