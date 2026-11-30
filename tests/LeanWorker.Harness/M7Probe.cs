using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LeanWorker.Harness;

/// <summary>
/// What the HX-M7 measurements (<see cref="SessionConfigCases"/>, phase 3 slice P3-00) share: the stub config with
/// extra keys, the server's <c>/openapi.json</c> (recorded as <c>fixtures/2.4.2/openapi.json</c> when missing) and
/// reading request bodies out of it, shell-tool prompts for the stub, waiting for a turn's end on the event stream,
/// and short descriptions of what the events and files show.
/// </summary>
internal static class M7Probe
{
    /// <summary>
    /// How long one turn may take before the case notes it as unfinished.
    /// </summary>
    public static readonly TimeSpan Turn = TimeSpan.FromSeconds(60);

    private static readonly JsonSerializerOptions _indented = new() { WriteIndented = true, RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true };

    /// <summary>
    /// One v2 rule array: the shell tool, every resource, <paramref name="effect"/> (<c>allow</c>, <c>deny</c>).
    /// </summary>
    public static JsonArray ShellRules(string effect) => [new JsonObject { ["action"] = "shell", ["resource"] = "*", ["effect"] = effect }];

    /// <summary>
    /// A stub prompt that makes the model call the shell tool with <paramref name="command"/>, after the markers
    /// <paramref name="markers"/>.
    /// </summary>
    public static string ToolPrompt(string command, string markers) =>
        (markers + " USE_TOOL=shell:" + new JsonObject { ["command"] = command }.ToJsonString()).Trim();

    /// <summary>
    /// Writes the stub config with the shell tool allowed (the harness's config, spec P1's array) and the keys of
    /// <paramref name="extra"/> added on top.
    /// </summary>
    public static async Task WriteConfigAsync(MeasureRig rig, JsonObject? extra, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(rig);
        rig.Home.WriteConfig(rig.Stub.BaseUrl, ShellRules("allow"));
        JsonObject config = JsonNode.Parse(await File.ReadAllTextAsync(rig.Home.ConfigFile, cancel)) as JsonObject ?? [];
        foreach ((string key, JsonNode? value) in extra ?? [])
        {
            config[key] = value?.DeepClone();
        }

        rig.Home.WriteConfig(config);
        rig.Note("config: " + Clip(config.ToJsonString(), 2000));
    }

    /// <summary>
    /// <c>GET /openapi.json</c>; written as <c>fixtures/&lt;version&gt;/openapi.json</c> when that file is missing. Fails
    /// the case unless it answers 200 with a JSON object.
    /// </summary>
    public static async Task<JsonObject> OpenapiAsync(MeasureRig rig, OpencodeApi api, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(rig);
        ArgumentNullException.ThrowIfNull(api);
        OpencodeApi.Answer answer = await api.SendAsync(HttpMethod.Get, "/openapi.json", body: null, cancel);
        rig.Note("GET /openapi.json: " + Num(answer.Status) + ", " + Num(answer.Body.Length) + " chars");
        if (answer.Json is not JsonObject doc)
        {
            Xunit.Assert.Fail("GET /openapi.json: " + Clip(answer.ToString(), 2000) + "\n" + rig.Seen);
            return [];
        }

        string fixture = Path.Combine(ContractFixture.Folder, OpencodeBinary.Version, "openapi.json");
        if (!File.Exists(fixture))
        {
            await File.WriteAllTextAsync(fixture, doc.ToJsonString(_indented).ReplaceLineEndings("\n") + "\n", cancel);
            rig.Note("recorded " + fixture);
        }

        return doc;
    }

    /// <summary>
    /// Every path of the document with its methods, one per line.
    /// </summary>
    public static string Paths(JsonObject doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        return string.Join('\n', (doc["paths"] as JsonObject ?? []).Select(pair => string.Join(' ', (pair.Value as JsonObject ?? []).Select(m => m.Key.ToUpperInvariant())) + " " + pair.Key));
    }

    /// <summary>
    /// The operation <paramref name="method"/> (lower case) of the first path that <paramref name="path"/> accepts.
    /// </summary>
    public static JsonObject? Operation(JsonObject doc, Func<string, bool> path, string method)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(path);
        return (doc["paths"] as JsonObject ?? []).Where(pair => path(pair.Key)).Select(pair => pair.Value?[method] as JsonObject).FirstOrDefault(op => op is not null);
    }

    /// <summary>
    /// Whether <paramref name="path"/> is one session's own path, <c>/api/session/{&lt;param&gt;}</c>.
    /// </summary>
    public static bool IsSessionPath(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        const string Prefix = "/api/session/{";
        return path.StartsWith(Prefix, StringComparison.Ordinal) && path.EndsWith('}') && path.IndexOf('/', Prefix.Length) < 0;
    }

    /// <summary>
    /// The JSON request body schema of <paramref name="operation"/> (null when it has none).
    /// </summary>
    public static JsonNode? BodySchema(JsonObject? operation) => operation?["requestBody"]?["content"]?["application/json"]?["schema"];

    /// <summary>
    /// <paramref name="schema"/> with its <c>$ref</c> chain followed inside <paramref name="doc"/>.
    /// </summary>
    public static JsonNode? Resolve(JsonObject doc, JsonNode? schema)
    {
        for (int hops = 0; hops < 8 && schema is JsonObject o && MeasureRig.Text(o["$ref"]) is { } reference && reference.StartsWith("#/", StringComparison.Ordinal); hops++)
        {
            JsonNode? at = doc;
            foreach (string part in reference[2..].Split('/'))
            {
                at = at?[part.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal)];
            }

            schema = at;
        }

        return schema;
    }

    /// <summary>
    /// The property names of <paramref name="schema"/> (through <c>$ref</c>, <c>allOf</c>, <c>anyOf</c>, <c>oneOf</c>).
    /// </summary>
    public static IReadOnlyList<string> PropertyNames(JsonObject doc, JsonNode? schema) => [.. Properties(doc, schema, 0).Select(p => p.Name).Distinct(StringComparer.Ordinal)];

    /// <summary>
    /// What a request body takes: each property with its type or schema name, and the resolved schema, clipped.
    /// </summary>
    public static string Describe(JsonObject doc, string label, JsonObject? operation)
    {
        ArgumentNullException.ThrowIfNull(doc);
        if (operation is null)
        {
            return label + ": no such operation in /openapi.json";
        }

        JsonNode? schema = BodySchema(operation);
        IEnumerable<string> props = Properties(doc, schema, 0).Select(p => p.Name + ": " + p.Kind);
        return label + " body properties: " + string.Join(", ", props) + "\n" + label + " body schema: " + Clip(Resolve(doc, schema)?.ToJsonString() ?? "(none)", 4000);
    }

    /// <summary>
    /// Every schema property anywhere in <paramref name="node"/> whose name <paramref name="match"/> accepts, with its
    /// JSON path and schema (clipped), at most 40.
    /// </summary>
    public static IReadOnlyList<string> FindProperties(JsonNode? node, Func<string, bool> match)
    {
        ArgumentNullException.ThrowIfNull(match);
        List<string> found = [];
        Walk(node, "$", match, found);
        return found;
    }

    /// <summary>
    /// The number of <c>session.execution.*</c> end events (succeeded, failed, interrupted) of session
    /// <paramref name="id"/> so far.
    /// </summary>
    public static int Ends(EventStream events, string id)
    {
        ArgumentNullException.ThrowIfNull(events);
        return events.Events.Count(e => ContractCases.SessionIdOf(e) == id && EventStream.TypeOf(e) is "session.execution.succeeded" or "session.execution.failed" or "session.execution.interrupted");
    }

    /// <summary>
    /// Waits until session <paramref name="id"/> has more than <paramref name="before"/> end events (true) or
    /// <see cref="Turn"/> passes (false).
    /// </summary>
    public static async Task<bool> WaitEndAsync(EventStream events, string id, int before, CancellationToken cancel)
    {
        long start = TimeProvider.System.GetTimestamp();
        while (Ends(events, id) <= before)
        {
            if (TimeProvider.System.GetElapsedTime(start) > Turn)
            {
                return false;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250), TimeProvider.System, cancel);
        }

        return true;
    }

    /// <summary>
    /// Prompts session <paramref name="id"/> through the API and waits for the turn's end; a turn still running after
    /// <see cref="Turn"/> is interrupted. Notes the session's tool events under <paramref name="label"/>.
    /// </summary>
    public static async Task<bool> TurnAsync(MeasureRig rig, OpencodeApi api, EventStream events, string id, string text, string label, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(rig);
        ArgumentNullException.ThrowIfNull(api);
        int before = Ends(events, id);
        await rig.PromptAsync(api, id, text, cancel);
        bool ended = await WaitEndAsync(events, id, before, cancel);
        if (!ended)
        {
            OpencodeApi.Answer interrupt = await api.SendAsync(HttpMethod.Post, "/api/session/" + id + "/interrupt", new JsonObject(), cancel);
            rig.Note(label + ": the turn did not end within 60 s; interrupt: " + interrupt);
        }

        rig.Note(label + ": turn ended " + (ended ? "yes" : "no") + "; tool events: " + ToolEvents(events, id));
        return ended;
    }

    /// <summary>
    /// The <c>session.tool.*</c> and <c>permission.*</c> events of session <paramref name="id"/>: type and, for a
    /// failure, <c>data.error</c>.
    /// </summary>
    public static string ToolEvents(EventStream events, string id)
    {
        ArgumentNullException.ThrowIfNull(events);
        IEnumerable<string> lines = events.Events
            .Where(e => ContractCases.SessionIdOf(e) == id
                && EventStream.TypeOf(e) is { } t
                && (t.StartsWith("session.tool.", StringComparison.Ordinal) || t.StartsWith("permission.", StringComparison.Ordinal))
                && t is not ("session.tool.input.started" or "session.tool.input.ended" or "session.tool.progress"))
            .Select(e => EventStream.TypeOf(e) + (FillCases.Payload(e)["data"]?["error"] is JsonNode error ? " " + error.ToJsonString() : string.Empty));
        string joined = string.Join("; ", lines);
        return joined.Length is 0 ? "(none)" : joined;
    }

    /// <summary>
    /// The distinct event types of session <paramref name="id"/>, in order of first arrival.
    /// </summary>
    public static string Types(EventStream events, string id)
    {
        ArgumentNullException.ThrowIfNull(events);
        return string.Join(", ", events.Events.Where(e => ContractCases.SessionIdOf(e) == id).Select(e => EventStream.TypeOf(e) ?? "(no type)").Distinct(StringComparer.Ordinal));
    }

    /// <summary>
    /// The full JSON of the events of session <paramref name="id"/> whose type is <paramref name="type"/>, clipped.
    /// </summary>
    public static string EventsOf(EventStream events, string id, string type)
    {
        ArgumentNullException.ThrowIfNull(events);
        return Clip(string.Join('\n', events.Events.Where(e => ContractCases.SessionIdOf(e) == id && EventStream.TypeOf(e) == type).Select(e => e.ToJsonString())), 4000);
    }

    /// <summary>
    /// The text of <paramref name="path"/>, or <c>(no file)</c>.
    /// </summary>
    public static async Task<string> ReadAsync(string path, CancellationToken cancel) =>
        File.Exists(path) ? await File.ReadAllTextAsync(path, cancel) : "(no file)";

    /// <summary>
    /// The number of sessions <c>GET /api/session&lt;query&gt;</c> lists (-1 when the answer is not a list).
    /// </summary>
    public static async Task<int> CountSessionsAsync(OpencodeApi api, string query, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(api);
        OpencodeApi.Answer answer = await api.SendAsync(HttpMethod.Get, "/api/session" + query, body: null, cancel);
        return answer.Json?["data"] is JsonArray list ? list.Count : -1;
    }

    /// <summary>
    /// <paramref name="text"/>, cut to <paramref name="max"/> characters with a marker.
    /// </summary>
    public static string Clip(string text, int max)
    {
        ArgumentNullException.ThrowIfNull(text);
        return text.Length <= max ? text : text[..max] + "...(" + Num(text.Length - max) + " more)";
    }

    /// <summary>
    /// The text around each of the first <paramref name="max"/> occurrences of <paramref name="needle"/> in
    /// <paramref name="haystack"/> (bytes outside printable ASCII shown as dots), and the number of occurrences.
    /// </summary>
    public static string Around(byte[] haystack, string needle, int max, int before, int after)
    {
        ArgumentNullException.ThrowIfNull(haystack);
        byte[] pattern = Encoding.UTF8.GetBytes(needle);
        StringBuilder text = new();
        _ = text.Append("=== ").Append(needle).Append('\n');
        int shown = 0;
        int total = 0;
        int at = 0;
        while (haystack.AsSpan(at).IndexOf(pattern) is var hit and >= 0)
        {
            int pos = at + hit;
            total++;
            if (shown < max)
            {
                shown++;
                int start = Math.Max(0, pos - before);
                int end = Math.Min(haystack.Length, pos + pattern.Length + after);
                _ = text.Append("--- @").Append(Num(pos)).Append('\n');
                foreach (byte b in haystack.AsSpan(start, end - start))
                {
                    _ = text.Append(b is (>= 32 and < 127) or (byte)'\n' ? (char)b : '.');
                }

                _ = text.Append('\n');
            }

            at = pos + pattern.Length;
        }

        return text.Append('(').Append(Num(total)).Append(" occurrences)\n").ToString();
    }

    /// <summary>
    /// Invariant text of <paramref name="value"/>.
    /// </summary>
    public static string Num(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static List<(string Name, string Kind)> Properties(JsonObject doc, JsonNode? schema, int depth)
    {
        List<(string Name, string Kind)> found = [];
        if (depth > 4 || Resolve(doc, schema) is not JsonObject resolved)
        {
            return found;
        }

        if (resolved["properties"] is JsonObject props)
        {
            found.AddRange(props.Select(pair => (pair.Key, Kind(doc, pair.Value))));
        }

        foreach (string combination in new[] { "allOf", "anyOf", "oneOf" })
        {
            foreach (JsonNode? part in resolved[combination] as JsonArray ?? [])
            {
                found.AddRange(Properties(doc, part, depth + 1));
            }
        }

        return found;
    }

    private static string Kind(JsonObject doc, JsonNode? property)
    {
        if (property is JsonObject o && MeasureRig.Text(o["$ref"]) is { } reference)
        {
            return reference[(reference.LastIndexOf('/') + 1)..];
        }

        JsonNode? resolved = Resolve(doc, property);
        string? type = MeasureRig.Text(resolved?["type"]);
        if (type is "array")
        {
            return "array of " + Kind(doc, resolved?["items"]);
        }

        return type ?? Clip(resolved?.ToJsonString() ?? "?", 200);
    }

    private static void Walk(JsonNode? node, string path, Func<string, bool> match, List<string> found)
    {
        if (found.Count >= 40)
        {
            return;
        }

        if (node is JsonObject o)
        {
            foreach ((string name, JsonNode? property) in o["properties"] as JsonObject ?? [])
            {
                if (match(name) && found.Count < 40)
                {
                    found.Add(path + ".properties." + name + " = " + Clip(property?.ToJsonString() ?? "null", 400));
                }
            }

            foreach ((string key, JsonNode? child) in o)
            {
                Walk(child, path + "." + key, match, found);
            }
        }
        else if (node is JsonArray a)
        {
            for (int i = 0; i < a.Count; i++)
            {
                Walk(a[i], path + "[" + Num(i) + "]", match, found);
            }
        }
    }
}
