using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Harness;

/// <summary>
/// HX-H3-contract (spec H3, L2): records, from the real binary of each version against the stub model, the shapes the
/// launcher and the plugins read, and compares them field by field with <c>fixtures/&lt;version&gt;/</c>. The runs:
/// a plain text answer, one shell tool call, one answer with 30000 prompt tokens of which 20000 cached, one shell call
/// the permission floor denies; opencode 2 also one it asks for (the run client rejects it), a 429 retried once, a
/// usage limit (issue #186) and one hung model call interrupted through the API. Opencode 2 runs them through <c>run --server</c> while <c>GET /api/event</c> is read,
/// then reads the bodies of the endpoints the launcher uses; opencode 1 runs <c>run --format json</c> alone with its
/// v1 config. Every case ends with the v1 sentinel and the real-home listing.
/// </summary>
public sealed class ContractCases : IAsyncDisposable
{
    private static readonly TimeSpan _runLimit = TimeSpan.FromSeconds(120);

    private readonly V1Sentinel _sentinel = new();
    private readonly RealHomeListing _realHome = new();
    private readonly HarnessHome _home;
    private readonly StubModel _stub;
    private readonly ContractFixture _recorded = new();
    private OpencodeServer? _server;
    private EventStream? _events;

    /// <summary>
    /// A fresh temp home and a fresh stub model; the config is written by the case for its version.
    /// </summary>
    public ContractCases()
    {
        _home = HarnessHome.Create();
        _stub = StubModel.Start();
    }

    /// <summary>
    /// Spec H3: the recorded shapes of <paramref name="version"/> match its fixture; an unknown line or event type
    /// fails with its name.
    /// </summary>
    [Theory]
    [InlineData("1.19.6")]
    [InlineData("2.4.2")]
    public async Task HX_H3_contractAsync(string version)
    {
        ArgumentNullException.ThrowIfNull(version);
        string binary = OpencodeBinary.Require(version);
        if (version.StartsWith("1.", StringComparison.Ordinal))
        {
            await RecordV1Async(binary);
        }
        else
        {
            await RecordV2Async(binary);
        }

        if (_events is not null)
        {
            await _events.DisposeAsync();
            _events = null;
        }

        if (_server is not null)
        {
            await _server.StopAsync(TestContext.Current.CancellationToken);
        }

        _ = _sentinel.Report();
        _ = _realHome.Report();

        (IReadOnlyList<string> differences, IReadOnlyList<string> written) = _recorded.Compare(version);
        Assert.True(differences.Count is 0, "opencode " + version + " differs from its contract fixture:\n" + string.Join('\n', differences));
        Assert.True(written.Count is 0, "no fixture existed; recorded " + string.Join(", ", written) + " under " + ContractFixture.Folder + ": review them and run again");
    }

    /// <summary>
    /// Stops what the case started.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (_events is not null)
        {
            await _events.DisposeAsync();
        }

        if (_server is not null)
        {
            await _server.DisposeAsync();
        }

        await _stub.DisposeAsync();
        _home.Dispose();
    }

    private static string ToolPrompt(string tool, string word = "hi") => "USE_TOOL=" + tool + ":{\"command\":\"echo " + word + "\"}";

    /// <summary>
    /// The v1 <c>bash</c> tool also requires a <c>description</c>. v1 <c>run</c> wraps a message argument that holds a
    /// space in quotes and escapes its inner quotes, which breaks the stub's JSON; the spaces are therefore written as
    /// the JSON escape <c> </c>.
    /// </summary>
    private static string V1ToolPrompt(string word) => "USE_TOOL=bash:{\"command\":\"echo\\u0020" + word + "\",\"description\":\"Print\\u0020a\\u0020word\"}";

    /// <summary>
    /// The first <c>sessionID</c> found in <paramref name="node"/>, depth first; null when there is none.
    /// </summary>
    internal static string? SessionIdOf(JsonNode? node)
    {
        if (node is JsonObject obj)
        {
            return obj["sessionID"] is JsonValue v && v.TryGetValue(out string? id)
                ? id
                : obj.Select(pair => SessionIdOf(pair.Value)).FirstOrDefault(found => found is not null);
        }

        return node is JsonArray array ? array.Select(item => SessionIdOf(item)).FirstOrDefault(found => found is not null) : null;
    }

    /// <summary>
    /// An empty body, or one whose <c>data</c> is empty (<c>GET /api/session/active</c> answers <c>{"data": {}}</c> when
    /// nothing runs).
    /// </summary>
    private static bool IsEmptyBody(JsonNode? body)
    {
        return body switch
        {
            null => true,
            JsonArray array => array.Count is 0,
            JsonObject obj when obj.ContainsKey("data") => IsEmptyBody(obj["data"]),
            JsonObject obj => obj.Count is 0,
            _ => false,
        };
    }

    /// <summary>
    /// One rule of the v2 <c>permissions</c> array (<c>Permission.Rule</c> of <c>/openapi.json</c>) for the shell tool.
    /// </summary>
    private static JsonObject Rule(string resource, string effect) => new() { ["action"] = "shell", ["resource"] = resource, ["effect"] = effect };

    private static JsonNode? ParseBody(string request, (int Status, string Body) answer)
    {
        Assert.True(answer.Status is 200, request + " answered " + answer.Status.ToString(CultureInfo.InvariantCulture) + ": " + answer.Body);
        try
        {
            return JsonNode.Parse(answer.Body);
        }
        catch (JsonException ex)
        {
            Assert.Fail(request + " did not answer JSON (" + ex.Message + "): " + answer.Body);
            throw;
        }
    }

    private async Task RecordV1Async(string binary)
    {
        // "echo denied" is refused by the v1 floor's form (later keys win), so the error variant of tool_use the
        // launcher reads (OpencodeRuntime: a permission error in state.error) is recorded too.
        _home.WriteV1Config(_stub.BaseUrl, new JsonObject { ["bash"] = new JsonObject { ["*"] = "allow", ["echo denied*"] = "deny" } });
        foreach (string prompt in new[] { "hi", V1ToolPrompt("hi"), V1ToolPrompt("denied"), "PROMPT_TOKENS=30000 CACHED=20000 hi" })
        {
            _ = await RunAsync(binary, ["run", "--format", "json", prompt]);
        }
    }

    private async Task RecordV2Async(string binary)
    {
        CancellationToken cancel = TestContext.Current.CancellationToken;

        // The ordered v2 permissions array (later rules win, spec P1): "echo denied" is refused without a request
        // (session.tool.failed), "echo asked" asks and the run client rejects it (permission.asked, .replied; P5).
        _home.WriteConfig(_stub.BaseUrl, [Rule("*", "allow"), Rule("echo asked*", "ask"), Rule("echo denied*", "deny")]);
        _server = OpencodeServer.Start(_home, binary);
        await _server.WaitUntilAnsweringAsync(cancel);
        _events = await EventStream.OpenAsync(_server, cancel);
        string url = _server.Url.ToString().TrimEnd('/');

        // The plain run is slowed by the stub so GET /api/session/active is read while it is busy.
        Task<IReadOnlyList<JsonObject>> plain = RunAsync(binary, ["run", "--server", url, "--format", "json", "SLOW=3 hi"]);
        JsonNode? busy = null;
        while (!plain.IsCompleted)
        {
            JsonNode? active = await GetJsonAsync("/api/session/active");
            if (busy is null && !IsEmptyBody(active))
            {
                busy = active;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(200), TimeProvider.System, cancel);
        }

        _ = await plain;
        if (busy is not null)
        {
            _recorded.AddApi("GET /api/session/active (busy)", busy);
        }

        _ = await RunAsync(binary, ["run", "--server", url, "--format", "json", ToolPrompt("shell")]);
        IReadOnlyList<JsonObject> usage = await RunAsync(binary, ["run", "--server", url, "--format", "json", "PROMPT_TOKENS=30000 CACHED=20000 hi"]);
        _ = await RunAsync(binary, ["run", "--server", url, "--format", "json", ToolPrompt("shell", "denied")]);
        _ = await RunAsync(binary, ["run", "--server", url, "--format", "json", ToolPrompt("shell", "asked")]);

        // Issue #186: a 429 the stub answers once with Retry-After (a retry line, session.retry.scheduled), and a
        // usage limit with z.ai's body (an error line, session.step.failed, session.execution.failed).
        _ = await RunAsync(binary, ["run", "--server", url, "--format", "json", "FAIL_STATUS=429 RETRY_AFTER=1 FAIL_TIMES=1 retried"]);
        _ = await RunAsync(binary, ["run", "--server", url, "--format", "json", "FAIL_STATUS=429 FAIL_BODY=" + LimitCases.ZaiUsageLimitBody + " usage limit"], requireSuccess: false);
        await RecordInterruptAsync(binary, url);
        await _events.WaitQuietAsync(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(15), cancel);

        string sessionId = usage.Select(line => SessionIdOf(line)).FirstOrDefault(id => id is not null)
            ?? throw new InvalidOperationException("no sessionID in the lines of the last run");
        string directory = Uri.EscapeDataString(_home.Work);
        _recorded.AddApi("GET /api/info", await GetJsonAsync("/api/info"));
        _recorded.AddApi("GET /api/session/<id>", await GetJsonAsync("/api/session/" + Uri.EscapeDataString(sessionId)));
        _recorded.AddApi("GET /api/session/active (idle)", await GetJsonAsync("/api/session/active"));
        _recorded.AddApi("GET /api/model?location[directory]=<work>", await GetJsonAsync("/api/model?location%5Bdirectory%5D=" + directory));

        foreach (JsonObject e in _events.Events)
        {
            _recorded.AddEvent(e);
        }

        Assert.True(_events.Unparsed.Length is 0, "GET /api/event sent data that is not a JSON object:\n" + _events.Unparsed);
    }

    /// <summary>
    /// Spec L4: a run whose model call never returns is interrupted with <c>POST /api/session/&lt;id&gt;/interrupt</c>
    /// once it is active; the run client then ends (with any exit code) and <c>session.execution.interrupted</c> is sent.
    /// </summary>
    private async Task RecordInterruptAsync(string binary, string url)
    {
        CancellationToken cancel = TestContext.Current.CancellationToken;
        int startedBefore = _events!.Events.Count(e => EventStream.TypeOf(e) is "session.execution.started");
        Task<IReadOnlyList<JsonObject>> hung = RunAsync(binary, ["run", "--server", url, "--format", "json", "HANG hi"], requireSuccess: false);
        long start = TimeProvider.System.GetTimestamp();
        string? sessionId = null;
        while (sessionId is null)
        {
            Assert.False(hung.IsCompleted, "the HANG run ended before it was interrupted");
            Assert.True(TimeProvider.System.GetElapsedTime(start) < TimeSpan.FromSeconds(30), "the HANG run did not start a session execution within 30 s");
            await Task.Delay(TimeSpan.FromMilliseconds(200), TimeProvider.System, cancel);
            sessionId = _events.Events.Where(e => EventStream.TypeOf(e) is "session.execution.started").Skip(startedBefore).Select(e => SessionIdOf(e)).FirstOrDefault();
        }

        // The model call is under way only once the stub got it; interrupting earlier tests another path.
        while (!_stub.Bodies.Any(body => body.Contains("HANG hi", StringComparison.Ordinal)))
        {
            Assert.True(TimeProvider.System.GetElapsedTime(start) < TimeSpan.FromSeconds(30), "the HANG run did not reach the stub within 30 s");
            await Task.Delay(TimeSpan.FromMilliseconds(200), TimeProvider.System, cancel);
        }

        _recorded.AddApi("POST /api/session/<id>/interrupt", await PostJsonAsync("/api/session/" + Uri.EscapeDataString(sessionId) + "/interrupt"));
        _ = await hung;
    }

    private async Task<JsonNode?> GetJsonAsync(string pathAndQuery) => ParseBody("GET " + pathAndQuery, await _server!.GetAsync(pathAndQuery, TestContext.Current.CancellationToken));

    private async Task<JsonNode?> PostJsonAsync(string pathAndQuery) => ParseBody("POST " + pathAndQuery, await _server!.PostAsync(pathAndQuery, TestContext.Current.CancellationToken));

    private async Task<IReadOnlyList<JsonObject>> RunAsync(string binary, string[] args, bool requireSuccess = true)
    {
        int callsBefore = _stub.AgentBodies.Count;
        OpencodeClient.Result run = await OpencodeClient.RunAsync(_home, binary, args, _runLimit, TestContext.Current.CancellationToken);
        string seen = "exit " + run.ExitCode.ToString(CultureInfo.InvariantCulture) + "\nstdout:\n" + run.Stdout + "\nstderr:\n" + run.Stderr
            + (_server is null ? string.Empty : "\nserver:\n" + _server.Output);
        Assert.True(run.ExitCode is 0 || !requireSuccess, "opencode " + args[^1] + " failed: " + seen);
        Assert.True(_stub.AgentBodies.Count > callsBefore, "opencode " + args[^1] + " did not reach the stub: " + seen);

        List<JsonObject> lines = [];
        foreach (string text in run.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            JsonObject? line;
            try
            {
                line = JsonNode.Parse(text) as JsonObject;
            }
            catch (JsonException)
            {
                line = null;
            }

            Assert.True(line is not null, "a run --format json line is not a JSON object: " + text + "\n" + seen);
            _recorded.AddLine(line);
            lines.Add(line);
        }

        Assert.True(lines.Count > 0 || !requireSuccess, "opencode " + args[^1] + " printed no line: " + seen);
        return lines;
    }
}
