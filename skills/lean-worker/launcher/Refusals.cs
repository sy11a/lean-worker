// The refused actions of a v2 run (spec P5, plan G16), read from the event stream on every path a refusal takes, each
// refusal counted once, on its tool call's failure (M6):
// - deny: a floor rule (or the guard's permission.hook("evaluate")) says deny: no request, only session.tool.failed
//   with error.type "permission.rejected";
// - ask: permission.asked, then permission.replied with reply "reject" (the run client rejects every ask); an ask only
//   fills in the action and resources of the call it belongs to. That call is the one its source.id names when that id
//   is a tool call this run saw (not measured: what a rejected ask's tool.failed carries); else the next refusal
//   failure that no ask was joined to (asks come before their call's failure). The call's failure then counts the
//   refusal, whatever its error type. The join also runs the other way: an ask that names no known call and arrives
//   after a refusal failure no ask was joined to belongs to the most recent such failure, which already counted it. A
//   rejected ask whose call never fails counts once, under its request id, when the refusals are first read (after the
//   follower stopped), and only if no failure for that call arrived by then;
// - the guard's throw (its execute.before fallback): session.tool.failed with error.type "unknown" and a message that
//   starts with the guard's prefix "lean-worker-guard: ";
// - the cap's permissions lock (#251; only once LockActive was called, V2FinalTurn): session.tool.failed with
//   error.type "tool.execution" and a message "No tool named X ..." (HX-M7 a/b: the lock removed the tool), a refusal
//   of X. Before the lock such a failure is the floor's (the tool was never offered) and is not counted.
// Each refusal is itemised by action (the ask's action, else the tool's name) and resources (the ask's resources, else
// the call's input as session.tool.called carried it: the model's own command for a shell call, the path for a file
// tool), counted, and written to the result block and summary.json's "refused" as {action, resources, count}. Every
// string from the server is escaped and cut to a bound; at most MaxItems items are kept (the count of the rest is still
// added to Total). The counted keys are never dropped (m10), so a call is never counted twice. The run's status becomes
// permission-denied in LaunchRun.Status() (W3), not here; Itemised gives it the pairs a report must name.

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

    // Rejected asks not yet joined to a failure, in arrival order: (request id, action, resources, call id).
    private readonly List<(string Request, string Action, string[] Resources, string? CallId)> _rejected = [];
    private readonly HashSet<string> _counted = new(StringComparer.Ordinal);

    // Call ids of refusal failures counted with no ask joined, in arrival order (the ask may still come, M6).
    private readonly List<string> _unjoined = [];
    private readonly List<(string Action, string[] Resources, int Count)> _items = [];
    private long _total;

    /// <summary>
    /// The refusals counted so far, while the run goes on (no rejected ask is settled).
    /// </summary>
    public long Counted
    {
        get
        {
            lock (_gate)
            {
                return _total;
            }
        }
    }

    /// <summary>
    /// Every refusal counted, the ones beyond <see cref="MaxItems"/> included; read only after the follower stopped,
    /// as it counts each rejected ask no failure joined (see the file's header).
    /// </summary>
    public long Total
    {
        get
        {
            lock (_gate)
            {
                Settle();
                return _total;
            }
        }
    }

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
                        Track(_asks, request, (Json.Str(data, "action") ?? UnknownTool, Strings(data["resources"] as JsonArray), Json.Str(data["source"] as JsonObject, "id")));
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
            Settle();
            return [.. _items.Select(i => (JsonNode)new JsonObject
            {
                ["action"] = i.Action,
                ["resources"] = new JsonArray([.. i.Resources.Select(r => (JsonNode)r)]),
                ["count"] = i.Count,
            }),];
        }
    }

    /// <summary>
    /// W3 (G16): the refused <c>{action, resources}</c> pairs, in the order first seen, and whether they name every
    /// refusal exactly: false when a refusal was counted beyond <see cref="MaxItems"/> (not itemised) or a text was cut
    /// at <see cref="MaxText"/>, or an item's real pair is unknown (a placeholder action, <see cref="UnknownAsk"/> or
    /// <see cref="UnknownTool"/>, or no resource: review P3-08 m4), so no report can be checked against them (W3's "on
    /// any doubt, not covered"). Read only after the follower stopped, as <see cref="Total"/>.
    /// </summary>
    public (IReadOnlyList<(string Action, IReadOnlyList<string> Resources)> Items, bool Exact) Itemised()
    {
        lock (_gate)
        {
            Settle();
            bool exact = _items.Sum(i => (long)i.Count) == _total
                         && _items.TrueForAll(i => !Cut(i.Action) && !i.Resources.Any(r => Cut(r)) && Known(i.Action, i.Resources));
            return ([.. _items.Select(i => (i.Action, (IReadOnlyList<string>)i.Resources))], exact);
        }

        static bool Cut(string text) => text.Length == MaxText + 3 && text.EndsWith("...", StringComparison.Ordinal);

        static bool Known(string action, IReadOnlyCollection<string> resources) =>
            action is not (UnknownAsk or UnknownTool) && resources.Count > 0;
    }

    /// <summary>
    /// The action of a rejected ask no <c>permission.asked</c> was matched to (its pair is unknown).
    /// </summary>
    internal const string UnknownAsk = "permission";

    /// <summary>
    /// The action of a refused call whose tool name was never seen (its pair is unknown).
    /// </summary>
    internal const string UnknownTool = "?";

    /// <summary>
    /// One line per item for the result block: <c>&lt;action&gt; &lt;resources&gt; (xN)</c>.
    /// </summary>
    public IReadOnlyList<string> Lines()
    {
        lock (_gate)
        {
            Settle();
            List<string> lines = [.. _items.Select(i => (i.Action + " " + string.Join(", ", i.Resources)
                + (i.Count > 1 ? " (x" + i.Count.ToString(CultureInfo.InvariantCulture) + ")" : string.Empty)).TrimEnd()),];
            long rest = _total - _items.Sum(i => (long)i.Count);
            if (rest > 0)
            {
                lines.Add("... and " + rest.ToString(CultureInfo.InvariantCulture) + " more (not itemised)");
            }

            return lines;
        }
    }

    private void OnRejectedAsk(string request)
    {
        (string Action, string[] Resources, string? CallId) ask = _asks.Remove(request, out (string Action, string[] Resources, string? CallId) asked)
            ? asked
            : (UnknownAsk, [], null);

        // Its call already failed (and was counted): nothing more to count.
        if (ask.CallId is { } call && _counted.Contains("call:" + call))
        {
            _ = _unjoined.Remove(call);
            return;
        }

        // The other direction of the join (M6): an ask that names no known call, arriving after a refusal failure that
        // no ask was joined to, belongs to the most recent such failure, which already counted the refusal.
        if (!KnownCall(ask.CallId) && _unjoined.Count > 0)
        {
            _unjoined.RemoveAt(_unjoined.Count - 1);
            return;
        }

        if (_rejected.Count < MaxTracked)
        {
            _rejected.Add((request, ask.Action, ask.Resources, ask.CallId));
        }
        else
        {
            // Beyond the bound it is counted now, under its request id (a later failure of its call may count again).
            Count(Text(ask.Action), [.. ask.Resources.Select(r => Text(r))], key: "ask:" + request);
        }
    }

    private void OnToolFailed(string callId, JsonObject? error)
    {
        string? message = Json.Str(error, "message");
        (bool refusal, bool missing, string? removedTool) = Refusal(Json.Str(error, "type"), message);
        if (missing)
        {
            CountMissingTool(callId, removedTool);
            return;
        }

        // The ask of this call: by call id when the ask named a call this run saw, else (a refusal failure only) the
        // oldest rejected ask that names no known call.
        int at = _rejected.FindIndex(r => string.Equals(r.CallId, callId, StringComparison.Ordinal));
        if (at < 0 && refusal)
        {
            at = _rejected.FindIndex(r => !KnownCall(r.CallId));
        }

        if (at < 0 && !refusal)
        {
            return;
        }

        string action;
        string[] resources;
        if (at >= 0)
        {
            (_, action, resources, _) = _rejected[at];
            _rejected.RemoveAt(at);
        }
        else
        {
            action = removedTool ?? (_toolNames.TryGetValue(callId, out string? name) ? name : UnknownTool);
            resources = _toolInputs.TryGetValue(callId, out string[]? input) ? input : [];
        }

        bool counted = !_counted.Contains("call:" + callId);
        Count(Text(action), [.. resources.Select(r => Text(r))], key: "call:" + callId);
        if (at >= 0 || !counted)
        {
            return;
        }

        // A refusal counted with no ask joined: a call-id-less ask that arrives later joins it (OnRejectedAsk).
        if (_unjoined.Count >= MaxTracked)
        {
            _unjoined.RemoveAt(0);
        }

        _unjoined.Add(callId);
    }

    /// <summary>
    /// #251 (minor 3): a tool the lock removed never has an ask: no ask is searched, and it never joins the unmatched
    /// failures a later call-id-less ask would be absorbed by. Counted under its call (X, else the call's tool name).
    /// </summary>
    private void CountMissingTool(string callId, string? removedTool)
    {
        string action = removedTool ?? (_toolNames.TryGetValue(callId, out string? name) ? name : UnknownTool);
        string[] resources = _toolInputs.TryGetValue(callId, out string[]? input) ? input : [];
        Count(Text(action), [.. resources.Select(r => Text(r))], key: "call:" + callId);
    }

    /// <summary>
    /// Whether a tool failure of error <paramref name="type"/> with <paramref name="message"/> is a refusal: a
    /// permission.rejected, the guard's throw (type unknown, its prefix), or (#251) while the cap's permissions lock is
    /// active a tool it removed ("No tool named X", HX-M7 a/b; outside the lock such a failure is the floor's, the tool
    /// was never offered, and not counted: Missing); and for the last, X (null when it cannot be read from the message).
    /// </summary>
    private (bool Refusal, bool Missing, string? RemovedTool) Refusal(string? type, string? message)
    {
        if (type is "permission.rejected")
        {
            return (true, false, null);
        }

        if (message is null)
        {
            return (false, false, null);
        }

        if (type is "unknown")
        {
            return (message.StartsWith(GuardPrefix, StringComparison.Ordinal), false, null);
        }

        return _lockActive && type is MissingToolType && message.StartsWith(MissingToolPrefix, StringComparison.Ordinal)
            ? (true, true, MissingToolName(message))
            : (false, false, null);
    }

    /// <summary>
    /// The error type of a call to a tool the session does not offer (HX-M7 a/b).
    /// </summary>
    internal const string MissingToolType = "tool.execution";

    /// <summary>
    /// The start of that error's message: <c>No tool named "X" is currently available...</c> (HX-M7 a/b).
    /// </summary>
    internal const string MissingToolPrefix = "No tool named ";

    /// <summary>
    /// #251: the cap's permissions lock is active from now on (V2FinalTurn, just before its permissions PATCH); a
    /// <see cref="MissingToolType"/> failure "No tool named X" counts as a refusal of X from then on. Never undone.
    /// </summary>
    public void LockActive()
    {
        lock (_gate)
        {
            _lockActive = true;
        }
    }

    private bool _lockActive;

    /// <summary>
    /// X of <c>No tool named "X" ...</c> (quoted, up to the closing quote) or <c>No tool named X ...</c> (up to the
    /// next whitespace); null when there is none (the call's own tool name, else <see cref="UnknownTool"/>, is used).
    /// </summary>
    internal static string? MissingToolName(string message)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (!message.StartsWith(MissingToolPrefix, StringComparison.Ordinal))
        {
            return null;
        }

        string rest = message[MissingToolPrefix.Length..];
        string name;
        if (rest.StartsWith('"'))
        {
            int close = rest.IndexOf('"', 1);
            if (close < 0)
            {
                return null;
            }

            name = rest[1..close];
        }
        else
        {
            int end = 0;
            while (end < rest.Length && !char.IsWhiteSpace(rest[end]))
            {
                end++;
            }

            name = rest[..end];
        }

        return name.Length is 0 ? null : name;
    }

    /// <summary>
    /// Whether <paramref name="callId"/> names a tool call this run saw (its input start or its call event).
    /// </summary>
    private bool KnownCall(string? callId) => callId is not null && (_toolNames.ContainsKey(callId) || _toolInputs.ContainsKey(callId));

    /// <summary>
    /// Counts each rejected ask no failure joined, once, under its request id (the file's header).
    /// </summary>
    private void Settle()
    {
        foreach ((string request, string action, string[] resources, string? callId) in _rejected)
        {
            if (callId is not null && _counted.Contains("call:" + callId))
            {
                continue;
            }

            Count(Text(action), [.. resources.Select(r => Text(r))], key: "ask:" + request);
        }

        _rejected.Clear();
    }

    private void Count(string action, string[] resources, string key)
    {
        if (!_counted.Add(key))
        {
            return;
        }

        _total++;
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
