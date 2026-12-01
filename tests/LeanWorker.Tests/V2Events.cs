using System.Globalization;
using System.Text.Json.Nodes;

namespace LeanWorker.Tests;

/// <summary>
/// opencode 2.4.2 events for the follower's tests, each built from its shape in
/// <c>tests/LeanWorker.Harness/fixtures/2.4.2/events.json</c> (every string <c>"x"</c>, every number 0, every flag
/// false) with the fields a test names set; and the messages of an L3 re-read.
/// </summary>
internal static class V2Events
{
    public const string Root = "ses_root";
    public const string Model = "m";

    private static readonly Lazy<JsonObject> _shapes = new(() => JsonNode.Parse(File.ReadAllText(FixturePath()))!.AsObject());
    private static int _next;

    /// <summary>
    /// The fixture file, found above the test assembly.
    /// </summary>
    public static string FixturePath()
    {
        DirectoryInfo? d = new(AppContext.BaseDirectory);
        while (d is not null)
        {
            string path = Path.Combine(d.FullName, "tests", "LeanWorker.Harness", "fixtures", "2.4.2", "events.json");
            if (File.Exists(path))
            {
                return path;
            }

            d = d.Parent;
        }

        throw new InvalidOperationException("no tests/LeanWorker.Harness/fixtures/2.4.2/events.json above " + AppContext.BaseDirectory);
    }

    private static JsonNode? Instance(JsonNode? shape)
    {
        return shape switch
        {
            JsonObject o => new JsonObject(o.Select(kv => KeyValuePair.Create(kv.Key, Instance(kv.Value)))),
            JsonArray a => new JsonArray([.. a.Select(n => Instance(n))]),
            JsonValue v when v.TryGetValue(out string? kind) => kind switch
            {
                "number" => JsonValue.Create(0),
                "boolean" => JsonValue.Create(value: false),
                _ => JsonValue.Create("x"),
            },
            _ => null,
        };
    }

    /// <summary>
    /// The event <paramref name="type"/> of the fixture's shape <paramref name="shape"/> (the type itself by default) on
    /// <paramref name="session"/>, with <paramref name="data"/>'s fields set in its data.
    /// </summary>
    public static JsonObject Of(string type, string session, JsonObject? data = null, string? shape = null)
    {
        JsonObject evt = Instance(_shapes.Value[shape ?? type] ?? throw new InvalidOperationException("no fixture shape for " + type))!.AsObject();
        evt["type"] = type;
        evt["id"] = "evt_" + Interlocked.Increment(ref _next).ToString(CultureInfo.InvariantCulture);
        JsonObject d = evt["data"]!.AsObject();
        d["sessionID"] = session;
        foreach ((string key, JsonNode? value) in data ?? [])
        {
            d[key] = value?.DeepClone();
        }

        return Parsed(evt);
    }

    /// <summary>
    /// <paramref name="o"/> as the stream gives it: parsed from its JSON text (a number read back from text, as the
    /// follower reads every event, not a value of a .NET type).
    /// </summary>
    private static JsonObject Parsed(JsonObject o) => JsonNode.Parse(o.ToJsonString())!.AsObject();

    public static JsonObject Connected() => new() { ["type"] = "server.connected", ["properties"] = new JsonObject() };

    public static JsonObject Started(string session = Root) => Of("session.execution.started", session);

    public static JsonObject Succeeded(string session = Root) => Of("session.execution.succeeded", session);

    public static JsonObject StepStarted(string session, string message, string model = Model) =>
        Of("session.step.started", session, new JsonObject { ["assistantMessageID"] = message, ["model"] = new JsonObject { ["id"] = model, ["providerID"] = "anthropic" } });

    public static JsonObject Tokens(long input, long output = 0)
    {
        return new JsonObject
        {
            ["input"] = input,
            ["output"] = output,
            ["reasoning"] = 0,
            ["cache"] = new JsonObject { ["read"] = 0, ["write"] = 0 },
        };
    }

    public static JsonObject StepEnded(string session, string message, long input, string finish = "stop") =>
        Of("session.step.ended", session, new JsonObject { ["assistantMessageID"] = message, ["finish"] = finish, ["tokens"] = Tokens(input) });

    public static JsonObject TextEnded(string session, string message, string text) =>
        Of("session.text.ended", session, new JsonObject { ["assistantMessageID"] = message, ["text"] = text });

    public static JsonObject Created(string child, string parent) =>
        Of("session.created", child, new JsonObject { ["parentID"] = parent });

    public static JsonObject Forked(string child, string parent) =>
        Of("session.forked", child, new JsonObject { ["parentID"] = parent }, shape: "session.created");

    public static JsonObject ToolStarted(string session, string callId, string name) =>
        Of("session.tool.input.started", session, new JsonObject { ["id"] = callId, ["name"] = name, ["assistantMessageID"] = "a" });

    public static JsonObject ToolSucceeded(string session, string callId) =>
        Of("session.tool.success", session, new JsonObject { ["id"] = callId, ["assistantMessageID"] = "a" });

    /// <summary>
    /// A failed tool call whose error has <paramref name="errorType"/> (<c>permission.rejected</c>: a denial).
    /// </summary>
    public static JsonObject ToolFailed(string session, string callId, string errorType) =>
        Of("session.tool.failed", session, new JsonObject { ["id"] = callId, ["assistantMessageID"] = "a", ["error"] = new JsonObject { ["type"] = errorType, ["message"] = "m" } });

    /// <summary>
    /// A finished assistant message of the re-read (<c>GET /api/session/&lt;id&gt;/message</c>), with
    /// <paramref name="input"/> tokens (null: no tokens) and its text.
    /// </summary>
    public static JsonObject Message(string id, long? input, string? text = null)
    {
        JsonObject message = new()
        {
            ["id"] = id,
            ["type"] = "assistant",
            ["finish"] = "stop",
            ["model"] = new JsonObject { ["id"] = Model, ["providerID"] = "anthropic" },
            ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text ?? ("text of " + id) }),
        };
        if (input is { } n)
        {
            message["tokens"] = Tokens(n);
        }

        return Parsed(message);
    }
}
