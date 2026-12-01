// The refused actions of a v2 run (spec P5, plan G16), read from the event stream on every path a refusal takes:
// - deny: a floor rule (or the guard's permission.hook("evaluate")) says deny: no request, only session.tool.failed
//   with error.type "permission.rejected";
// - ask: permission.asked (its source.id is the tool call), then permission.replied with reply "reject" (the run
//   client rejects every ask); the tool's session.tool.failed that follows carries the same call id, so the two are
//   joined by call id and one refusal counts once, in whichever order they arrive;
// - the guard's throw (its execute.before fallback): session.tool.failed with error.type "unknown" and a message that
//   starts with the guard's prefix "lean-worker-guard: ".
// Each refusal is itemised by action (the tool's name, or the ask's action) and resources (the call's input as
// session.tool.called carried it: the model's own command for a shell call, the path for a file tool; the ask's
// resources), counted, and written to the result block and summary.json's "refused" as {action, resources, count}.
// Every string from the server is escaped and cut to a bound; at most MaxItems items are kept (the count of the rest
// is still added to Total). The run's status becomes permission-denied in P3-08, not here.

using System.Globalization;
using System.Text.Json.Nodes;

namespace LeanWorker;

internal sealed class Refusals
{
    /// <summary>
    /// The prefix of every message the guard refuses with (lean-worker-guard/index.ts).
    /// </summary>
    public const string GuardPrefix = "lean-worker-guard: ";

    /// <summary>
    /// The most distinct items kept; refusals beyond them only count in <see cref="Total"/>.
    /// </summary>
    public const int MaxItems = 100;

    /// <summary>
    /// The longest action or resource text kept (longer ones are cut and end in "...").
    /// </summary>
    public const int MaxText = 300;

    private const int MaxTracked = 10_000;

    private readonly object _gate = new();
    private readonly Dictionary<string, string> _toolNames = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string[]> _toolInputs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string Action, string[] Resources, string? CallId)> _asks = new(StringComparer.Ordinal);
    private readonly HashSet<string> _counted = new(StringComparer.Ordinal);
    private readonly List<(string Action, string[] Resources, int Count)> _items = [];

    /// <summary>
    /// Every refusal counted, the ones beyond <see cref="MaxItems"/> included.
    /// </summary>
    public long Total { get; private set; }

    /// <summary>
    /// The event in <paramref name="type"/> with <paramref name="data"/>; any other type is ignored.
    /// </summary>
    public void OnEvent(string type, JsonObject data)
    {
        ArgumentNullException.ThrowIfNull(type);
        ArgumentNullException.ThrowIfNull(data);
        lock (_gate)
        {
            switch (type)
            {
                case "session.tool.input.started" when Json.Str(data, "id") is { } id && Json.Str(data, "name") is { } name:
                    {
                        Track(_toolNames, id, name);
                        break;
                    }

                case "session.tool.called" when Json.Str(data, "id") is { } id:
                    {
                        Track(_toolInputs, id, InputResources(data["input"] as JsonObject));
                        break;
                    }

                case "permission.asked" when Json.Str(data, "id") is { } request:
                    {
                        Track(_asks, request, (Json.Str(data, "action") ?? "?", Strings(data["resources"] as JsonArray), Json.Str(data["source"] as JsonObject, "id")));
                        break;
                    }

                case "permission.replied" when Json.Str(data, "requestID") is { } request && Json.Str(data, "reply") is "reject":
                    {
                        OnRejectedAsk(request);
                        break;
                    }

                case "session.tool.failed" when Json.Str(data, "id") is { } id:
                    {
                        OnToolFailed(id, data["error"] as JsonObject);
                        break;
                    }
            }
        }
    }

    /// <summary>
    /// The items, in the order first seen: <c>[{action, resources, count}]</c>.
    /// </summary>
    public JsonArray ToJson()
    {
        lock (_gate)
        {
            return [.. _items.Select(i => (JsonNode)new JsonObject
            {
                ["action"] = i.Action,
                ["resources"] = new JsonArray([.. i.Resources.Select(r => (JsonNode)r)]),
                ["count"] = i.Count,
            }),];
        }
    }

    /// <summary>
    /// One line per item for the result block: <c>&lt;action&gt; &lt;resources&gt; (xN)</c>.
    /// </summary>
    public IReadOnlyList<string> Lines()
    {
        lock (_gate)
        {
            List<string> lines = [.. _items.Select(i => (i.Action + " " + string.Join(", ", i.Resources)
                + (i.Count > 1 ? " (x" + i.Count.ToString(CultureInfo.InvariantCulture) + ")" : string.Empty)).TrimEnd()),];
            long rest = Total - _items.Sum(i => (long)i.Count);
            if (rest > 0)
            {
                lines.Add("... and " + rest.ToString(CultureInfo.InvariantCulture) + " more (not itemised)");
            }

            return lines;
        }
    }

    private void OnRejectedAsk(string request)
    {
        if (!_asks.Remove(request, out (string Action, string[] Resources, string? CallId) ask))
        {
            Count("permission", [Text(request)], key: "ask:" + request);
            return;
        }

        Count(Text(ask.Action), [.. ask.Resources.Select(r => Text(r))], key: ask.CallId is { } call ? "call:" + call : "ask:" + request);
    }

    private void OnToolFailed(string callId, JsonObject? error)
    {
        string? type = Json.Str(error, "type");
        bool rejected = type is "permission.rejected";
        bool guard = type is "unknown" && Json.Str(error, "message") is { } message && message.StartsWith(GuardPrefix, StringComparison.Ordinal);
        if (!rejected && !guard)
        {
            return;
        }

        string action = _toolNames.TryGetValue(callId, out string? name) ? name : "?";
        string[] resources = _toolInputs.TryGetValue(callId, out string[]? input) ? input : [];
        Count(Text(action), [.. resources.Select(r => Text(r))], key: "call:" + callId);
    }

    private void Count(string action, string[] resources, string key)
    {
        if (_counted.Count >= MaxTracked)
        {
            _counted.Clear();
        }

        if (!_counted.Add(key))
        {
            return;
        }

        Total++;
        int at = _items.FindIndex(i => i.Action == action && i.Resources.SequenceEqual(resources, StringComparer.Ordinal));
        if (at >= 0)
        {
            _items[at] = (_items[at].Action, _items[at].Resources, _items[at].Count + 1);
        }
        else if (_items.Count < MaxItems)
        {
            _items.Add((action, resources, 1));
        }
    }

    /// <summary>
    /// The resources of a tool call's input: its <c>command</c> (a shell call), else every path-like field
    /// (<c>filePath</c>, <c>path</c>, <c>file_path</c>, <c>file</c>, <c>pattern</c>, <c>url</c>) that is a string.
    /// </summary>
    private static string[] InputResources(JsonObject? input)
    {
        if (input is null)
        {
            return [];
        }

        if (Json.Str(input, "command") is { } command)
        {
            return [command];
        }

        return [.. ((string[])["filePath", "path", "file_path", "file", "pattern", "url"]).Select(k => Json.Str(input, k)).OfType<string>()];
    }

    private static string[] Strings(JsonArray? array) =>
        array is null ? [] : [.. array.Select(n => n is JsonValue v && v.TryGetValue(out string? s) ? s : null).OfType<string>()];

    private static string Text(string text)
    {
        string escaped = ContextLine.Escape(text.ReplaceLineEndings(" "));
        return escaped.Length > MaxText ? escaped[..MaxText] + "..." : escaped;
    }

    private static void Track<T>(Dictionary<string, T> map, string key, T value)
    {
        if (map.Count >= MaxTracked)
        {
            map.Clear();
        }

        map[key] = value;
    }
}
