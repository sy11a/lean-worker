using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LeanWorker.Harness;

/// <summary>
/// One chat completion request to the <see cref="StubModel"/> and the answer it gets: a tool call when the last user
/// message asks for one and no tool result came back yet (with <c>TOOL_STEPS=&lt;n&gt;</c>: fewer than n tool results
/// follow the last user message), else <see cref="StubModel.AnswerText"/>; usage unless <c>NO_USAGE</c>.
/// <see cref="FailureKey"/> groups the requests a <c>FAIL_TIMES</c> marker counts: the same last user message and the
/// same kind (an agent turn with tools, or a side call such as a title request). <see cref="ToolCallNumber"/> numbers
/// the tool call of this turn (its id is <c>call_stub_&lt;n&gt;</c>).
/// </summary>
internal sealed partial record StubRequest(StubMarkers Markers, bool CallTool, bool Stream, string Model, string Id, string FailureKey, int ToolCallNumber = 1, JsonArray? Sequenced = null)
{
    /// <summary>
    /// Reads a request body; null when it is not a JSON object.
    /// </summary>
    public static StubRequest? Parse(string body, int call)
    {
        JsonObject? request;
        try
        {
            request = JsonNode.Parse(body) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }

        if (request is null)
        {
            return null;
        }

        JsonArray messages = request["messages"] as JsonArray ?? [];
        JsonNode? lastUser = messages.LastOrDefault(message => StringOf(message?["role"]) is "user");
        string userText = TextOf(lastUser?["content"]);
        StubMarkers markers = StubMarkers.Parse(userText);
        bool afterTool = StringOf(messages.LastOrDefault()?["role"]) is "tool";
        int toolResults = ToolResultsAfterLastUser(messages);
        bool stream = request["stream"] is JsonValue s && s.TryGetValue(out bool streamed) && streamed;
        bool tools = request["tools"] is JsonArray { Count: > 0 };
        bool again = markers.ToolSteps is int steps ? toolResults < steps : !afterTool;
        string? sequence = TurnSequence(markers, messages, lastUser);
        if (sequence is not null)
        {
            int turns = ToolTurnsAfterLastUser(messages);
            JsonArray? step = SequenceStep(WithReportPath(sequence, messages), turns);
            return new StubRequest(markers, CallTool: step is not null, stream, StringOf(request["model"]) ?? HarnessHome.StubModelId,
                "chatcmpl-stub-" + call.ToString(CultureInfo.InvariantCulture), FailureKey: (tools ? "agent\n" : "side\n") + userText, ToolCallNumber: turns + 1, Sequenced: step);
        }

        return new StubRequest(
            markers,
            CallTool: markers.ToolName is not null && again,
            stream,
            StringOf(request["model"]) ?? HarnessHome.StubModelId,
            "chatcmpl-stub-" + call.ToString(CultureInfo.InvariantCulture),
            FailureKey: (tools ? "agent\n" : "side\n") + userText,
            ToolCallNumber: toolResults + 1);
    }

    /// <summary>
    /// The turn's <c>TOOL_SEQ</c>; P3-08: a last user message without a tool marker (the launcher's steer) takes the
    /// <c>NEXT_SEQ</c> of an earlier one. Null: no sequence.
    /// </summary>
    private static string? TurnSequence(StubMarkers markers, JsonArray messages, JsonNode? lastUser) =>
        markers.ToolSequence ?? (markers.ToolName is null ? EarlierNextSequence(messages, lastUser) : null);

    [System.Text.RegularExpressions.GeneratedRegex(@"(?<path>/[^\s""'`<>]*?/report\.md)", System.Text.RegularExpressions.RegexOptions.None, matchTimeoutMilliseconds: 5000)]
    private static partial System.Text.RegularExpressions.Regex ReportPathPattern();

    /// <summary>
    /// The <c>NEXT_SEQ</c> of the latest user message before <paramref name="lastUser"/> that has one, or null.
    /// </summary>
    private static string? EarlierNextSequence(JsonArray messages, JsonNode? lastUser)
    {
        int last = lastUser is null ? -1 : messages.IndexOf(lastUser);
        for (int i = last - 1; i >= 0; i--)
        {
            if (StringOf(messages[i]?["role"]) is "user" && StubMarkers.NextSequence(TextOf(messages[i]?["content"])) is { } next)
            {
                return next;
            }
        }

        return null;
    }

    /// <summary>
    /// <paramref name="sequence"/> with every <c>{REPORT_PATH}</c> replaced by the first absolute path ending in
    /// <c>/report.md</c> that a message of the request names, latest message first (the launcher's steer names
    /// <c>&lt;runDir&gt;/report.md</c>); unchanged when none does.
    /// </summary>
    private static string WithReportPath(string sequence, JsonArray messages)
    {
        const string Placeholder = "{REPORT_PATH}";
        if (!sequence.Contains(Placeholder, StringComparison.Ordinal))
        {
            return sequence;
        }

        for (int i = messages.Count - 1; i >= 0; i--)
        {
            System.Text.RegularExpressions.Match m = ReportPathPattern().Match(TextOf(messages[i]?["content"]));
            if (m.Success)
            {
                string escaped = JsonValue.Create(m.Groups["path"].Value).ToJsonString();
                return sequence.Replace(Placeholder, escaped[1..^1], StringComparison.Ordinal);
            }
        }

        return sequence;
    }

    /// <summary>
    /// The assistant messages with tool calls after the last user message: the tool steps of this turn so far.
    /// </summary>
    private static int ToolTurnsAfterLastUser(JsonArray messages)
    {
        int count = 0;
        for (int i = messages.Count - 1; i >= 0 && StringOf(messages[i]?["role"]) is not "user"; i--)
        {
            count += StringOf(messages[i]?["role"]) is "assistant" && messages[i]?["tool_calls"] is JsonArray { Count: > 0 } ? 1 : 0;
        }

        return count;
    }

    /// <summary>
    /// The calls of step <paramref name="turn"/> of a <c>TOOL_SEQ</c> array (one call object or an array of them), or
    /// null when the array is used up or is not an array.
    /// </summary>
    private static JsonArray? SequenceStep(string sequence, int turn)
    {
        JsonNode? parsed;
        try
        {
            parsed = JsonNode.Parse(sequence);
        }
        catch (JsonException)
        {
            return null;
        }

        if (parsed is not JsonArray steps || turn >= steps.Count)
        {
            return null;
        }

        return steps[turn] switch
        {
            JsonArray parallel => (JsonArray)parallel.DeepClone(),
            JsonObject one => new JsonArray(one.DeepClone()),
            _ => null,
        };
    }

    /// <summary>
    /// The tool results (<c>role: "tool"</c> messages) after the last user message: the tool steps of this turn so far.
    /// </summary>
    private static int ToolResultsAfterLastUser(JsonArray messages)
    {
        int count = 0;
        for (int i = messages.Count - 1; i >= 0 && StringOf(messages[i]?["role"]) is not "user"; i--)
        {
            if (StringOf(messages[i]?["role"]) is "tool")
            {
                count++;
            }
        }

        return count;
    }

    /// <summary>
    /// The non-streaming answer (<c>chat.completion</c>).
    /// </summary>
    public JsonObject Completion()
    {
        JsonObject message = CallTool
            ? new JsonObject { ["role"] = "assistant", ["content"] = null, ["tool_calls"] = ToolCalls() }
            : new JsonObject { ["role"] = "assistant", ["content"] = Markers.Answer ?? StubModel.AnswerText };
        JsonObject completion = Envelope("chat.completion");
        completion["choices"] = new JsonArray(new JsonObject { ["index"] = 0, ["message"] = message, ["finish_reason"] = Finish });
        if (!Markers.NoUsage)
        {
            completion["usage"] = Usage();
        }

        return completion;
    }

    /// <summary>
    /// The streamed answer (<c>chat.completion.chunk</c> events, without the closing <c>[DONE]</c>).
    /// </summary>
    public IEnumerable<JsonObject> Chunks()
    {
        yield return Chunk(new JsonObject { ["role"] = "assistant", ["content"] = string.Empty }, finish: null);
        yield return CallTool
            ? Chunk(new JsonObject { ["tool_calls"] = ToolCalls() }, finish: null)
            : Chunk(new JsonObject { ["content"] = Markers.Answer ?? StubModel.AnswerText }, finish: null);
        yield return Chunk([], Finish);
        if (Markers.NoUsage)
        {
            yield break;
        }

        JsonObject usage = Envelope("chat.completion.chunk");
        usage["choices"] = new JsonArray();
        usage["usage"] = Usage();
        yield return usage;
    }

    private string Finish => CallTool ? "tool_calls" : "stop";

    private static string? StringOf(JsonNode? node) => node is JsonValue value && value.TryGetValue(out string? text) ? text : null;

    private static string TextOf(JsonNode? content)
    {
        return content switch
        {
            JsonValue => StringOf(content) ?? string.Empty,
            JsonArray parts => string.Join('\n', parts.Select(part => StringOf(part?["text"]) ?? string.Empty)),
            _ => string.Empty,
        };
    }

    private JsonObject Envelope(string kind)
    {
        return new JsonObject
        {
            ["id"] = Id,
            ["object"] = kind,
            ["created"] = TimeProvider.System.GetUtcNow().ToUnixTimeSeconds(),
            ["model"] = Model,
        };
    }

    private JsonObject Chunk(JsonObject delta, string? finish)
    {
        JsonObject chunk = Envelope("chat.completion.chunk");
        chunk["choices"] = new JsonArray(new JsonObject { ["index"] = 0, ["delta"] = delta, ["finish_reason"] = finish });
        return chunk;
    }

    private JsonObject Usage()
    {
        return new JsonObject
        {
            ["prompt_tokens"] = Markers.PromptTokens,
            ["completion_tokens"] = StubModel.CompletionTokens,
            ["total_tokens"] = Markers.PromptTokens + StubModel.CompletionTokens,
            ["prompt_tokens_details"] = new JsonObject { ["cached_tokens"] = Markers.CachedTokens },
        };
    }

    /// <summary>
    /// The tool calls of this answer: the <c>TOOL_SEQ</c> step's calls (ids <c>call_seq_&lt;step&gt;_&lt;k&gt;</c> unless
    /// a call names its own <c>id</c>, arguments as JSON text), else the one <c>USE_TOOL</c> call.
    /// </summary>
    private JsonArray ToolCalls()
    {
        if (Sequenced is null)
        {
            return new JsonArray(ToolCall());
        }

        JsonArray calls = [];
        for (int k = 0; k < Sequenced.Count; k++)
        {
            JsonNode? arguments = Sequenced[k]?["arguments"];
            calls.Add(new JsonObject
            {
                ["index"] = k,
                ["id"] = Sequenced[k]?["id"]?.DeepClone() ?? ("call_seq_" + ToolCallNumber.ToString(CultureInfo.InvariantCulture) + "_" + (k + 1).ToString(CultureInfo.InvariantCulture)),
                ["type"] = "function",
                ["function"] = new JsonObject { ["name"] = Sequenced[k]?["name"]?.DeepClone(), ["arguments"] = arguments?.ToJsonString() ?? "{}" },
            });
        }

        return calls;
    }

    private JsonObject ToolCall()
    {
        return new JsonObject
        {
            ["index"] = 0,
            ["id"] = "call_stub_" + ToolCallNumber.ToString(CultureInfo.InvariantCulture),
            ["type"] = "function",
            ["function"] = new JsonObject { ["name"] = Markers.ToolName, ["arguments"] = Markers.ToolArguments },
        };
    }
}
