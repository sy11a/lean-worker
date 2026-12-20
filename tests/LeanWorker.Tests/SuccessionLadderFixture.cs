using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The shared rig of the succeed verb's spawn-ladder tests (spec R7 slice 3, design §3.3-3.4), run through
/// <see cref="SuccessionCommand.RunAsync"/> with its in-process host, on the fake-server pattern: a
/// <see cref="FakeV2Server"/> serves the writes (create, steer, archive, interrupt) and the reads (sessions, messages,
/// active) through its <c>Before</c> seam, and the decision runs over a read model that delegates to the same server,
/// with only the context line, the models list, the handoff read and the registry scripted. The clock is a
/// <see cref="ScaledClock"/>, so the design's real waits (5 s, 30 s, 10 s, 10 minutes) run in milliseconds.
/// </summary>
public abstract class SuccessionLadderFixture : IDisposable
{
    internal const string Track = "repo/main";
    internal const string Predecessor = "ses_pred";
    internal const string PromptText = "succeeds orchestrator session ses_pred";

    internal readonly TempDirs _dirs = new();
    internal readonly string _base;
    internal readonly string _state;
    internal readonly string _work;
    internal readonly FakeV2Server _server = new() { AnswersPatch = true };
    internal readonly ScaledClock _clock = new();
    internal readonly long _now;
    internal readonly Opencode2Api _readClient;
    internal readonly SuccessionLadderServerApi _read;
    internal readonly Dictionary<string, List<JsonObject>> _messages = new(StringComparer.Ordinal);
    internal readonly HashSet<string> _active = new(StringComparer.Ordinal);
    internal readonly List<string> _steps = [];
    internal readonly string _successor = SessionMeta.SuccessorId(Track, "r1", 2);
    internal readonly string _prompt;
    internal bool _steerAccepted;
    internal int _createAttempts;
    internal int _steerAttempts;

    // The scripts a test sets before the run; each answers null to let the fake server's own route answer.
    internal Func<int, string?, HttpResponseMessage?> _createScript = (_, _) => null;
    internal Action? _onCreate;
    internal Func<int, Task<HttpResponseMessage?>> _steerScript = _ => Task.FromResult<HttpResponseMessage?>(null);
    internal Action? _afterSteer;
    internal Func<HttpResponseMessage>? _interruptAnswer;
    internal Func<string, bool> _messagesFail = _ => false;
    internal bool _activeFails;
    internal List<JsonObject> _firstStep;

    protected SuccessionLadderFixture()
    {
        _base = ResolvedPath.Of(_dirs.Create("lw-ladder"));
        _state = Path.Combine(_base, "state");
        _work = Path.Combine(_base, "work");
        _ = Directory.CreateDirectory(_state);
        _ = Directory.CreateDirectory(_work);
        _ = Directory.CreateDirectory(Path.Combine(_base, "realhome"));
        _now = _clock.GetUtcNow().ToUnixTimeMilliseconds();
        _prompt = SessionMeta.SuccessionSteerId(_successor);
        _firstStep = [FinishedStep("msg_first")];
        _readClient = new Opencode2Api(Connection());
        _read = new SuccessionLadderServerApi(_readClient, Handoff);
        SeedPredecessor();
        _server.Before = async (request, token) => await BeforeAsync(request, token);
    }

    /// <summary>
    /// The rig's own check, run once per ladder test class: one live predecessor is seeded and no server call has been made.
    /// </summary>
    [Fact]
    public void The_rig_seeds_one_live_predecessor_and_has_made_no_server_call()
    {
        Assert.False(IsArchived(PredecessorSession));
        Assert.Null(SuccessorSession);
        Assert.Empty(_server.Requests);
    }

    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (!disposing)
        {
            return;
        }

        _readClient.Dispose();
        _server.Dispose();
        _dirs.Dispose();
    }

    internal string Handoff => Path.Combine(_work, ".lean-worker", "handoff.md");

    internal string RowPath => Path.Combine(_state, "succession", "repo@main.json");

    internal string LockPath => Path.Combine(_state, "tracks", "repo@main.succession.lock");

    internal string AgentPath => Path.Combine(_work, ".opencode", "agent", "lean-worker.md");

    internal V2Connection Connection() => V2Connection.ForTest(new Uri(FakeV2Server.Url), "pw", "lean-worker-opencode2.service", "2.4.2", _server);

    internal SuccessionCommand.Host HostFor(TimeProvider clock)
    {
        return new(_ => Task.FromResult((Connection(), V2Home.Create(Path.Combine(_base, "v2"), Path.Combine(_base, "realhome")))),
            name => name == StatusIndex.StateDirVariable ? _state : null,
            clock)
        {
            Read = _read,
        };
    }

    internal async Task<(int Exit, string Output, string Error)> RunAsync(params string[] extra)
    {
        (int Exit, string Output, string Error) result = await RunWithAsync(_clock, extra);
        return result;
    }

    internal async Task<(int Exit, string Output, string Error)> RunWithAsync(TimeProvider clock, params string[] extra)
    {
        await using StringWriter output = new();
        await using StringWriter error = new();
        int exit = await SuccessionCommand.RunAsync(["--track", Track, .. extra], output, error, HostFor(clock));
        return (exit, output.ToString(), error.ToString());
    }

    // ---- the rig: the predecessor, the messages, the server's routes ---------------------------------------------

    internal static string I(long value) => value.ToString(CultureInfo.InvariantCulture);

    internal static JsonObject Obj(string json) => (JsonObject)JsonNode.Parse(json)!;

    internal long Ago(TimeSpan by) => _now - (long)by.TotalMilliseconds;

    internal static JsonObject Step(string id, long sum, long at) =>
        Obj($$$"""{"type":"assistant","id":"{{{id}}}","finish":"stop","model":"anthropic/m","tokens":{"input":{{{I(sum)}}},"output":0,"reasoning":0,"cache":{"read":0,"write":0}},"time":{"created":{{{I(at)}}}}}""");

    internal static JsonObject Idle(long at) => Obj($$$"""{"type":"idle","id":"msg_idle","time":{"created":{{{I(at)}}}}}""");

    internal JsonObject HandoffWrite()
    {
        string input = new JsonObject { ["filePath"] = Handoff }.ToJsonString();
        return Obj($$$"""{"type":"assistant","id":"msg_write","finish":"tool-calls","model":"anthropic/m","tokens":{"input":650,"output":0,"reasoning":0,"cache":{"read":0,"write":0}},"time":{"created":{{{I(Ago(TimeSpan.FromMinutes(20)))}}}},"content":[{"type":"tool","name":"write","state":{"status":"completed","input":{{{input}}}}}]}""");
    }

    internal static JsonObject FinishedStep(string id) => Obj($$$"""{"type":"assistant","id":"{{{id}}}","finish":"stop","time":{"created":1700000050000}}""");

    internal static JsonObject FailedStep(string id) => Obj($$$"""{"type":"assistant","id":"{{{id}}}","finish":"error","time":{"created":1700000050000}}""");

    internal static JsonObject FailedIdle() => Obj("""{"type":"idle","id":"msg_failed_idle","outcome":"failed","time":{"created":1700000060000}}""");

    internal void SeedPredecessor()
    {
        _server.Sessions.Add(FakeV2Server.Session(Predecessor, _work, SessionMeta.ForOrchestrator(Track, "r1", 1, Handoff).ToJson()));
        List<JsonObject> messages = [];
        for (int i = 0; i < 10; i++)
        {
            messages.Add(Step("msg_s" + I(i), 100, Ago(TimeSpan.FromMinutes(100 - i))));
        }

        messages.Add(Step("msg_cross", 600, Ago(TimeSpan.FromMinutes(40))));
        messages.Add(HandoffWrite());
        messages.Add(Idle(Ago(TimeSpan.FromMinutes(10))));
        _messages[Predecessor] = messages;
    }

    internal JsonObject PredecessorSession => _server.Find(Predecessor)!;

    internal JsonObject? SuccessorSession => _server.Find(_successor);

    internal static bool IsArchived(JsonObject? session) => session?["time"]?["archived"] is not null;

    /// <summary>
    /// The successor as the ladder's create makes it (the plan's metadata), for a test that has it there already.
    /// </summary>
    internal JsonObject SeedSuccessor(JsonObject? metadata = null)
    {
        JsonObject s = FakeV2Server.Session(_successor, _work, metadata ?? SessionMeta.ForOrchestrator(Track, "r1", 2, Handoff, predecessor: Predecessor).ToJson());
        _server.Sessions.Add(s);
        return s;
    }

    internal void ListPrompt()
    {
        if (!_messages.TryGetValue(_successor, out List<JsonObject>? list))
        {
            list = [];
            _messages[_successor] = list;
        }

        if (list.Exists(m => Json.Str(m, "id") == _prompt))
        {
            return;
        }

        list.Add(Obj($$$"""{"type":"user","id":"{{{_prompt}}}","time":{"created":1700000040000}}"""));
    }

    internal static HttpResponseMessage Down() => FakeV2Server.Answer(HttpStatusCode.InternalServerError, "{\"error\":\"down\"}");

    internal async Task<HttpResponseMessage?> BeforeAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        SnapshotRow();
        string path = request.RequestUri!.AbsolutePath;
        string method = request.Method.Method;
        if (method is "GET")
        {
            return AnswerRead(path);
        }

        if (method is not "POST")
        {
            return null;
        }

        string? body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        return await AnswerPostAsync(path, body);
    }

    internal HttpResponseMessage? AnswerRead(string path)
    {
        if (path is "/api/session/active")
        {
            JsonObject active = [];
            foreach (string id in _active)
            {
                active[id] = new JsonObject();
            }

            return _activeFails ? Down() : FakeV2Server.Answer(HttpStatusCode.OK, new JsonObject { ["data"] = active }.ToJsonString());
        }

        string? messagesOf = MessagesSessionId(path);
        if (messagesOf is null)
        {
            return null;
        }

        if (_messagesFail(messagesOf))
        {
            return Down();
        }

        JsonArray data = [.. (_messages.GetValueOrDefault(messagesOf) ?? []).Select(x => x.DeepClone())];
        return FakeV2Server.Answer(HttpStatusCode.OK, new JsonObject { ["data"] = data, ["cursor"] = new JsonObject { ["next"] = null } }.ToJsonString());
    }

    internal static string? MessagesSessionId(string path)
    {
        const string Prefix = "/api/session/";
        const string Suffix = "/message";
        if (!path.StartsWith(Prefix, StringComparison.Ordinal) || !path.EndsWith(Suffix, StringComparison.Ordinal) || path.Length <= Prefix.Length + Suffix.Length)
        {
            return null;
        }

        string id = path[Prefix.Length..^Suffix.Length];
        return id.Contains('/', StringComparison.Ordinal) ? null : Uri.UnescapeDataString(id);
    }

    internal async Task<HttpResponseMessage?> AnswerPostAsync(string path, string? body)
    {
        if (path.EndsWith("/interrupt", StringComparison.Ordinal))
        {
            if (_interruptAnswer is { } answer)
            {
                return answer();
            }

            return FakeV2Server.Answer(HttpStatusCode.OK, "{\"interrupted\":true}");
        }

        if (path.EndsWith("/synthetic", StringComparison.Ordinal))
        {
            _steerAttempts++;
            if (await _steerScript(_steerAttempts) is { } scripted)
            {
                return scripted;
            }

            _steerAccepted = true;
            ListPrompt();
            _messages[_successor].AddRange(_firstStep);
            _afterSteer?.Invoke();
            return FakeV2Server.Answer(HttpStatusCode.OK, "{\"data\":{}}");
        }

        if (path is not "/api/session")
        {
            return null;
        }

        _createAttempts++;
        _onCreate?.Invoke();
        return _createScript(_createAttempts, body);
    }

    internal void SnapshotRow()
    {
        if (!File.Exists(RowPath) || SuccessionState.ReadFile(RowPath) is not { } row || (_steps.Count is not 0 && _steps[^1] == row.Step))
        {
            return;
        }

        _steps.Add(row.Step);
    }

    /// <summary>
    /// A create the server refused after it landed: the session is there, the answer is a 500 (the plugin's m4).
    /// </summary>
    internal HttpResponseMessage LandedButRefused(string? body)
    {
        JsonObject asked = (JsonObject)JsonNode.Parse(body!)!;
        _ = _server.Sessions.RemoveAll(s => s["id"]!.GetValue<string>() == _successor);
        _server.Sessions.Add(FakeV2Server.Session(_successor, asked["location"]!["directory"]!.GetValue<string>(), asked["metadata"]!.DeepClone().AsObject()));
        return Down();
    }

    internal IReadOnlyList<FakeV2Server.Seen> Posts(string suffix) =>
        [.. _server.Requests.Where(r => r.Method is "POST" && r.PathAndQuery.EndsWith(suffix, StringComparison.Ordinal))];

    internal IReadOnlyList<FakeV2Server.Seen> Steers => Posts("/synthetic");

    internal IReadOnlyList<FakeV2Server.Seen> Interrupts => Posts("/interrupt");

    internal IReadOnlyList<FakeV2Server.Seen> Patches => [.. _server.Requests.Where(r => r.Method is "PATCH")];

    internal int IndexOf(Func<FakeV2Server.Seen, bool> match) => _server.Requests.ToList().FindIndex(r => match(r));

    internal JsonObject Row() => (JsonObject)JsonNode.Parse(File.ReadAllText(RowPath))!;
}
