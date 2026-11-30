using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Harness;

/// <summary>
/// What one measuring case (issue #181, <see cref="MeasureCases"/>) starts and checks: a temp home whose config points
/// at a fresh stub model, the servers and clients it started, and a log of what it saw (kept beside the test binary as
/// <c>measure/&lt;case&gt;.txt</c> and quoted in failure messages). The v1 sentinel and the real-home listing are
/// recorded before anything starts and reported by <see cref="FinishAsync"/>.
/// </summary>
internal sealed class MeasureRig : IAsyncDisposable
{
    private static readonly TimeSpan _poll = TimeSpan.FromMilliseconds(250);

    private readonly V1Sentinel _sentinel = new();
    private readonly RealHomeListing _realHome = new();
    private readonly List<OpencodeServer> _servers = [];
    private readonly List<RunningClient> _clients = [];
    private readonly StringBuilder _seen = new();
    private readonly string _case;

    /// <summary>
    /// A fresh temp home and stub model for the case <paramref name="caseName"/>.
    /// </summary>
    public MeasureRig(string caseName)
    {
        _case = caseName;
        Home = HarnessHome.Create();
        Stub = StubModel.Start();
        Home.WriteConfig(Stub.BaseUrl);
        Binary = OpencodeBinary.Require(OpencodeBinary.Version);
    }

    /// <summary>
    /// The case's temp home.
    /// </summary>
    public HarnessHome Home { get; }

    /// <summary>
    /// The case's stub model.
    /// </summary>
    public StubModel Stub { get; }

    /// <summary>
    /// The opencode binary of the pinned version.
    /// </summary>
    public string Binary { get; }

    /// <summary>
    /// The agent calls the stub has seen so far (title calls not counted).
    /// </summary>
    public int AgentCalls => Stub.AgentBodies.Count;

    /// <summary>
    /// What the case saw so far, for a failure message.
    /// </summary>
    public string Seen
    {
        get
        {
            lock (_seen)
            {
                return _seen.ToString();
            }
        }
    }

    /// <summary>
    /// A launcher-style id: <paramref name="prefix"/> (<c>ses_</c> or <c>msg_</c>) + <c>lw</c> + 24 hex digits.
    /// </summary>
    public static string NewId(string prefix) => prefix + "lw" + RandomNumberGenerator.GetHexString(24, lowercase: true);

    /// <summary>
    /// The string value of <paramref name="node"/>; null when it is absent or not a string.
    /// </summary>
    public static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue(out string? text) ? text : null;

    /// <summary>
    /// Reads the stub's agent call count every 250 ms until it is above <paramref name="calls"/> (true) or
    /// <paramref name="limit"/> passes (false).
    /// </summary>
    public async Task<bool> WaitAgentCallsAboveAsync(int calls, TimeSpan limit, CancellationToken cancel)
    {
        long start = TimeProvider.System.GetTimestamp();
        while (AgentCalls <= calls)
        {
            if (TimeProvider.System.GetElapsedTime(start) > limit)
            {
                return false;
            }

            await Task.Delay(_poll, TimeProvider.System, cancel);
        }

        return true;
    }

    /// <summary>
    /// Starts <c>serve --port &lt;port&gt;</c> or <c>serve --service</c> with the port in the home's service settings,
    /// and waits until it answers.
    /// </summary>
    public async Task<OpencodeServer> StartAsync(int port, bool service, CancellationToken cancel)
    {
        OpencodeServer server = service ? OpencodeServer.StartService(Home, Binary, port) : OpencodeServer.StartOnPort(Home, Binary, port);
        _servers.Add(server);
        await server.WaitUntilAnsweringAsync(cancel);
        Note("server started (" + (service ? "serve --service" : "serve --port") + ") pid " + Num(server.ProcessId) + " at " + server.Url);
        return server;
    }

    /// <summary>
    /// Starts <c>run --server &lt;url&gt; -s &lt;id&gt; --format json &lt;prompt&gt;</c> and leaves it running.
    /// </summary>
    public RunningClient Run(OpencodeServer server, string sessionId, string prompt)
    {
        ArgumentNullException.ThrowIfNull(server);
        RunningClient client = RunningClient.Start(Home, Binary, ["run", "--server", server.Url.ToString().TrimEnd('/'), "-s", sessionId, "--format", "json", prompt]);
        _clients.Add(client);
        Note("client started: run -s " + sessionId + " \"" + prompt + "\"");
        return client;
    }

    /// <summary>
    /// Starts <c>serve --port &lt;free port&gt;</c> and waits up to 60 s for <c>GET /api/info</c>; unlike
    /// <see cref="StartAsync"/> a server that exits or does not answer is noted with its output, not a failure: the
    /// server and null (HX-M7, a config whose keys are being measured).
    /// </summary>
    public async Task<OpencodeServer?> TryStartAsync(CancellationToken cancel)
    {
        OpencodeServer? server = await TryStartAsync(OpencodeServer.StartOnPort(Home, Binary, LoopbackPort.Free()), cancel);
        return server;
    }

    /// <summary>
    /// <see cref="TryStartAsync(CancellationToken)"/> for a server already started some other way
    /// (<see cref="OpencodeServer.StartWith"/>); the rig stops it at the end like its own.
    /// </summary>
    public async Task<OpencodeServer?> TryStartAsync(OpencodeServer server, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(server);
        _servers.Add(server);
        long start = TimeProvider.System.GetTimestamp();
        while (TimeProvider.System.GetElapsedTime(start) <= TimeSpan.FromSeconds(60))
        {
            if (server.HasExited)
            {
                Note("server exited before /api/info answered:\n" + server.Output);
                return null;
            }

            (int status, string? version) = await server.InfoAsync(withPassword: true, cancel);
            if (status is 200 && version is { Length: > 0 })
            {
                Note("server started (serve --port) pid " + Num(server.ProcessId) + " at " + server.Url + ", version " + version);
                return server;
            }

            await Task.Delay(_poll, TimeProvider.System, cancel);
        }

        Note("server did not answer /api/info within 60 s:\n" + server.Output);
        server.Kill();
        return null;
    }

    /// <summary>
    /// Starts the opencode client command <paramref name="args"/> with <paramref name="extra"/> added to the home's
    /// environment (none when null) and leaves it running.
    /// </summary>
    public RunningClient Client(IReadOnlyList<string> args, IReadOnlyDictionary<string, string>? extra)
    {
        ArgumentNullException.ThrowIfNull(args);
        RunningClient client = extra is null ? RunningClient.Start(Home, Binary, args) : RunningClient.Start(Home, Binary, args, extra);
        _clients.Add(client);
        Note("client started: " + string.Join(' ', args) + (extra is null ? string.Empty : " with " + string.Join(", ", extra.Keys)));
        return client;
    }

    /// <summary>
    /// <c>POST /api/session</c> with <paramref name="id"/> and optional <paramref name="metadata"/>; fails unless 200.
    /// </summary>
    public async Task<JsonNode?> CreateSessionAsync(OpencodeApi api, string id, JsonObject? metadata, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(api);
        JsonObject body = new() { ["id"] = id };
        if (metadata is not null)
        {
            body["metadata"] = metadata;
        }

        OpencodeApi.Answer answer = await api.SendAsync(HttpMethod.Post, "/api/session", body, cancel);
        Note("create " + id + ": " + answer);
        Assert.True(answer.Status is 200, "POST /api/session: " + answer + "\n" + Seen);
        return answer.Json?["data"];
    }

    /// <summary>
    /// <c>POST /api/session/&lt;id&gt;/prompt</c> <c>{text}</c>; fails unless 200.
    /// </summary>
    public async Task PromptAsync(OpencodeApi api, string id, string text, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(api);
        OpencodeApi.Answer answer = await api.SendAsync(HttpMethod.Post, "/api/session/" + id + "/prompt", new JsonObject { ["text"] = text }, cancel);
        Note("prompt " + id + " \"" + text + "\": " + answer.Status.ToString(CultureInfo.InvariantCulture));
        Assert.True(answer.Status is 200, "POST prompt: " + answer + "\n" + Seen);
    }

    /// <summary>
    /// <c>GET /api/session/&lt;id&gt;</c>: the status and the session (the <c>data</c> field; null when absent).
    /// </summary>
    public static async Task<(int Status, JsonNode? Session)> SessionAsync(OpencodeApi api, string id, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(api);
        OpencodeApi.Answer answer = await api.SendAsync(HttpMethod.Get, "/api/session/" + id, body: null, cancel);
        return (answer.Status, answer.Json?["data"]);
    }

    /// <summary>
    /// The session's <c>outcome</c> (null while it has none or when the server does not answer).
    /// </summary>
    public static async Task<string?> OutcomeAsync(OpencodeApi api, string id, CancellationToken cancel) => Text((await SessionAsync(api, id, cancel)).Session?["outcome"]);

    /// <summary>
    /// The session's entry type in <c>GET /api/session/active</c> (for example <c>running</c>); null when it is not
    /// listed.
    /// </summary>
    public static async Task<string?> ActiveAsync(OpencodeApi api, string id, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(api);
        OpencodeApi.Answer answer = await api.SendAsync(HttpMethod.Get, "/api/session/active", body: null, cancel);
        return Text(answer.Json?["data"]?[id]?["type"]);
    }

    /// <summary>
    /// Waits until the session is listed as <c>running</c> and the stub has seen at least <paramref name="calls"/>
    /// agent calls; fails the case after 30 s.
    /// </summary>
    public async Task WaitRunningAsync(OpencodeApi api, string id, int calls, CancellationToken cancel)
    {
        long start = TimeProvider.System.GetTimestamp();
        while (AgentCalls < calls || await ActiveAsync(api, id, cancel) is not "running")
        {
            Assert.True(
                TimeProvider.System.GetElapsedTime(start) <= TimeSpan.FromSeconds(30),
                "session " + id + " did not run with " + Num(calls) + " agent call(s) within 30 s\n" + Seen);
            await Task.Delay(_poll, TimeProvider.System, cancel);
        }
    }

    /// <summary>
    /// Reads the session every 250 ms until its outcome is <paramref name="outcome"/> and it is not listed as active
    /// (true), or <paramref name="limit"/> passes (false).
    /// </summary>
    public static async Task<bool> WaitOutcomeAsync(OpencodeApi api, string id, string outcome, TimeSpan limit, CancellationToken cancel)
    {
        long start = TimeProvider.System.GetTimestamp();
        while (await OutcomeAsync(api, id, cancel) != outcome || await ActiveAsync(api, id, cancel) is not null)
        {
            if (TimeProvider.System.GetElapsedTime(start) > limit)
            {
                return false;
            }

            await Task.Delay(_poll, TimeProvider.System, cancel);
        }

        return true;
    }

    /// <summary>
    /// Adds a line to what the case saw.
    /// </summary>
    public void Note(string text)
    {
        lock (_seen)
        {
            _ = _seen.AppendLine(text);
        }
    }

    /// <summary>
    /// Notes the session's current answer and its active entry under <paramref name="label"/>.
    /// </summary>
    public async Task NoteSessionAsync(OpencodeApi api, string id, string label, CancellationToken cancel)
    {
        (int status, JsonNode? session) = await SessionAsync(api, id, cancel);
        string? active = await ActiveAsync(api, id, cancel);
        Note(label + ": GET session " + Num(status) + " " + (session?.ToJsonString() ?? "(none)") + "; active " + (active ?? "(not listed)") + "; agent calls " + Num(AgentCalls));
    }

    /// <summary>
    /// Ends the case: the clients are killed, the servers stopped, what the case saw is written, then the v1 sentinel
    /// and the real-home listing report what differs (issue #181).
    /// </summary>
    public async Task FinishAsync(CancellationToken cancel)
    {
        foreach (RunningClient client in _clients)
        {
            client.Dispose();
        }

        foreach (OpencodeServer server in _servers)
        {
            await server.StopAsync(cancel);
        }

        WriteSeen();
        _ = _sentinel.Report();
        _ = _realHome.Report();
    }

    /// <summary>
    /// Kills what still runs, stops the stub and deletes the temp home.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        foreach (RunningClient client in _clients)
        {
            client.Dispose();
        }

        foreach (OpencodeServer server in _servers)
        {
            await server.DisposeAsync();
        }

        WriteSeen();
        await Stub.DisposeAsync();
        Home.Dispose();
    }

    private static string Num(int value) => value.ToString(CultureInfo.InvariantCulture);

    private void WriteSeen()
    {
        string dir = Path.Combine(AppContext.BaseDirectory, "measure");
        _ = Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, _case + ".txt"), Seen + "\nservers:\n" + string.Join('\n', _servers.Select(s => s.Output)));
    }
}
