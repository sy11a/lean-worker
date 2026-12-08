// Runtimes: how a worker is started and how its output stream is read. Claude Code (`claude -p`) and
// opencode (`opencode run`) are supported; both stream JSON lines the launcher meters live.

using System.Text.Json.Nodes;

namespace LeanWorker;

internal sealed class ClaudeRuntime : IRuntime
{
    public string Name => "claude";

    public Prepared Prepare(RunSpec s)
    {
        string claude = Launcher.FindOnPath("claude") ?? throw new LaunchException("'claude' is not on PATH.");
        Dictionary<string, string?> env = BaseEnv(s);
        List<string> a = ["-p"];
        if (s.Mode is "bare")
        {
            a.Add("--bare");
        }

        a.AddRange(["--model", s.Model, "--effort", s.Effort]);
        if (s.SystemFile is not null)
        {
            a.AddRange([s.ReplaceSystemPrompt ? "--system-prompt-file" : "--append-system-prompt-file", s.SystemFile]);
        }

        a.AddRange(["--tools", string.Join(',', s.Tools)]);
        if (s.Allowed.Count > 0)
        {
            a.Add("--allowedTools");
            a.AddRange(s.Allowed);
        }
        if (s.Denied.Count > 0)
        {
            a.Add("--disallowedTools");
            a.AddRange(s.Denied);
        }
        if (s.Mode is "lean")
        {
            AddLeanSettings(s, env, a);
        }
        else if (s.ClaudeSettings is not null)
        {
            a.AddRange(["--settings", Path.GetFullPath(s.ClaudeSettings)]);
        }
        a.Add("--strict-mcp-config");
        if (s.McpConfig is not null)
        {
            a.AddRange(["--mcp-config", Path.GetFullPath(s.McpConfig)]);
        }

        a.AddRange(["--permission-mode", s.PermissionMode]);
        // Claude Code prices only Claude models correctly, so its own cap is a second net for them only;
        // the launcher's meter enforces the budget for every model.
        if (s.Provider is "anthropic")
        {
            a.AddRange(["--max-budget-usd", s.Budget.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
        }
        // Partial messages carry each API call's final output tokens (message_delta); the assistant events only
        // repeat the count from the start of the message, which undercounts output.
        a.AddRange(["--no-session-persistence", "--output-format", "stream-json", "--verbose", "--include-partial-messages"]);
        return new Prepared(claude, a, env, "claude " + string.Join(' ', a.Select(arg => Runtimes.Quote(arg))), ScratchDirectory: null, WorkingDirectory: s.WorkspaceRoot);
    }

    private static Dictionary<string, string?> BaseEnv(RunSpec s)
    {
        Dictionary<string, string?> env = new(StringComparer.Ordinal)
        {
            // The run dir and id for the worker's shell: a launcher started inside the worker records
            // this run as its parent (status's nesting), as an opencode worker's does.
            ["LEAN_WORKER_RUN_DIR"] = Path.GetFullPath(s.RunDir),
            [OwnerKeys.RunIdVariable] = Runtimes.RunId(s.RunDir),
        };
        if (s.CacheTtl is not "default")
        {
            env["CLAUDE_CODE_PROMPT_CACHE_TTL"] = s.CacheTtl;
        }

        if (s.Provider is not "anthropic")
        {
            // Another provider's Anthropic-compatible endpoint. The key goes through the environment, never to disk.
            string url = s.ProviderInfo.AnthropicBaseUrl
                      ?? throw new LaunchException($"provider '{s.Provider}' has no anthropicBaseUrl in prices.json; use --runtime opencode");
            env["ANTHROPIC_BASE_URL"] = url;
            env["ANTHROPIC_AUTH_TOKEN"] = Runtimes.ProviderKey(s.ProviderInfo);
            env["ANTHROPIC_API_KEY"] = null;
            foreach (string? tier in new[] { "HAIKU", "SONNET", "OPUS" })
            {
                env[$"ANTHROPIC_DEFAULT_{tier}_MODEL"] = s.Model;
            }
        }

        return env;
    }

    private static void AddLeanSettings(RunSpec s, Dictionary<string, string?> env, List<string> a)
    {
        // Without --bare Claude Code would load CLAUDE.md / AGENTS.md / rules, the user's settings, hooks and
        // plugins. --setting-sources "" loads no user/project/local settings at all (managed settings and
        // --settings still apply), so personal hooks and plugins stay out while the injected hook runs.
        JsonObject settings = s.ClaudeSettings is not null
            ? Json.ParseLenient(File.ReadAllText(s.ClaudeSettings)).AsObject()
            : [];
        if (!s.KeepClaudeMd)
        {
            settings["claudeMdExcludes"] = new JsonArray("**/CLAUDE.md", "**/CLAUDE.local.md", "**/AGENTS.md", "**/.claude/rules/**");
        }

        if (!s.KeepMemory)
        {
            settings["autoMemoryEnabled"] = false;
        }

        settings["outputStyle"] = "default"; // a personal output style would otherwise shape the worker's prompt
        if (!s.KeepHooks && s.KeepUserEnv && UserSettingsEnv() is { } userEnv)
        {
            // Settings sources are off, so carry the user's env block (proxies, for example) over explicitly,
            // through the process environment: it may hold tokens, which must not land in the run dir.
            // What the launcher sets itself (another provider's endpoint and key) wins.
            CopyUserEnv(userEnv, env);
        }
        if (s.WrapUp)
        {
            AddWrapUpHook(settings, s.RunDir);
        }
        string settingsPath = Path.GetFullPath(Path.Combine(s.RunDir, "settings.json"));
        File.WriteAllText(settingsPath, settings.ToJsonString(Json.Indented), Json.Utf8);
        a.AddRange(["--settings", settingsPath, "--disable-slash-commands"]);
        if (s.KeepHooks)
        {
            return;
        }

        a.AddRange(["--setting-sources", string.Empty]);
    }

    private static void CopyUserEnv(JsonObject userEnv, Dictionary<string, string?> env)
    {
        foreach ((string? k, JsonNode? v) in userEnv)
        {
            if (!env.ContainsKey(k) && v is JsonValue jv && jv.TryGetValue(out string? value))
            {
                env[k] = value;
            }
        }
    }

    private static void AddWrapUpHook(JsonObject settings, string runDir)
    {
        if (settings["hooks"] is not JsonObject hooks)
        {
            JsonObject n = [];
            settings["hooks"] = n;
            hooks = n;
        }

        if (hooks["PreToolUse"] is not JsonArray pre)
        {
            JsonArray m = [];
            hooks["PreToolUse"] = m;
            pre = m;
        }

        pre.Add(new JsonObject
        {
            ["matcher"] = ".*",
            ["hooks"] = new JsonArray(new JsonObject { ["type"] = "command", ["command"] = Runtimes.HookCommand(runDir) }),
        });
    }

    private static JsonObject? UserSettingsEnv()
    {
        string dir = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR") is { Length: > 0 } d ? d
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");
        string path = Path.Combine(dir, "settings.json");
        try { return File.Exists(path) ? Json.ParseLenient(File.ReadAllText(path))["env"] as JsonObject : null; }
        catch (System.Text.Json.JsonException) { return null; }
    }

    private readonly Dictionary<string, Usage> _calls = [];
    private string? _streaming;

    public bool Record(string line)
    {
        if (!line.StartsWith("{\"type\":\"stream_event\"", StringComparison.Ordinal))
        {
            return true;
        }

        return line.Contains("\"message_start\"", StringComparison.Ordinal)
            || line.Contains("\"message_delta\"", StringComparison.Ordinal);
    }

    public static Usage FromApiUsage(string id, string model, JsonObject u)
    {
        JsonObject? cc = u["cache_creation"] as JsonObject;
        long w1h = Json.Count(cc?["ephemeral_1h_input_tokens"]);
        long w5m = cc?["ephemeral_5m_input_tokens"] is not null
            ? Json.Count(cc["ephemeral_5m_input_tokens"])
            : Json.Count(u["cache_creation_input_tokens"]) - w1h;
        return new Usage(id, model, Json.Count(u["input_tokens"]), Json.Count(u["output_tokens"]), 0,
            Json.Count(u["cache_read_input_tokens"]), Math.Max(0, w5m), w1h);
    }

    // One API call is reported several times (message_start, one assistant event per content block, message_delta).
    // Anthropic has final input and cache counts at the start and the final output count only in message_delta;
    // other providers' Anthropic-compatible endpoints (z.ai) send zeros at the start and everything in the delta.
    // Every count only grows, so the largest value of each field is the final one.
    private Usage Merge(Usage u)
    {
        if (_calls.TryGetValue(u.Id, out Usage? p))
        {
            string model = u.Model.Length > 0 ? u.Model : p.Model;
            long input = Math.Max(u.Input, p.Input);
            long output = Math.Max(u.Output, p.Output);
            long cacheRead = Math.Max(u.CacheRead, p.CacheRead);
            long cacheWrite5m = Math.Max(u.CacheWrite5m, p.CacheWrite5m);
            long cacheWrite1h = Math.Max(u.CacheWrite1h, p.CacheWrite1h);
            u = new Usage(u.Id, model, input, output, 0, cacheRead, cacheWrite5m, cacheWrite1h);
        }

        return _calls[u.Id] = u;
    }

    // The context fill (spec C1) of the main chain only: a line with a non-null parent_tool_use_id is a
    // subagent's. Each main-chain call's step tokens are merged the way Merge merges its usage (the largest
    // value of each field), and the call feeds the gauge once, when it finishes: at its message_delta, or at its
    // first assistant event when the call was never streamed.
    private readonly Dictionary<string, StepTokens?> _steps = [];
    private readonly HashSet<string> _streamedSteps = [];
    private readonly HashSet<string> _finishedSteps = [];
    private string? _streamingMain;

    private static bool MainChain(JsonObject line) => line["parent_tool_use_id"] is null;

    private void MergeStep(string id, JsonObject usage)
    {
        StepTokens? t = StepTokens.FromClaudeUsage(usage);
        _steps[id] = _steps.TryGetValue(id, out StepTokens? p) ? Larger(p, t) : t;
    }

    private static StepTokens? Larger(StepTokens? a, StepTokens? b)
    {
        if (a is null || b is null)
        {
            return a ?? b;
        }

        return new StepTokens(Math.Max(a.Input, b.Input), Math.Max(a.Output, b.Output), Math.Max(a.Reasoning, b.Reasoning),
            Math.Max(a.CacheRead, b.CacheRead), Math.Max(a.CacheWrite, b.CacheWrite));
    }

    private void FinishStep(string id, Outcome o)
    {
        if (o.Fill is not { } gauge || !_finishedSteps.Add(id))
        {
            return;
        }

        _ = gauge.Step(_steps.GetValueOrDefault(id));
    }

    // A main-chain message_start opens the call the next main-chain message_delta finishes.
    private void StartStep(JsonObject line, string id, JsonObject usage, Outcome o)
    {
        if (!MainChain(line))
        {
            return;
        }

        _streamingMain = id;
        _ = _streamedSteps.Add(id);
        // #121a: a new call is a new step — the previous call's stop reason no longer decides the
        // run's end; only the final step's own reason does (Outcome.Truncated).
        o.LastStepReason = null;
        MergeStep(id, usage);
    }

    private void DeltaStep(JsonObject line, JsonObject ev, Outcome o)
    {
        if (!MainChain(line) || _streamingMain is not { } id || ev["usage"] is not JsonObject usage)
        {
            return;
        }

        MergeStep(id, usage);
        FinishStep(id, o);
        // #121a: the call's own stop_reason is the step's finish reason, in the API's vocabulary
        // ("max_tokens" when the output limit cut it off). The last one written belongs to the
        // final step; it is mapped into the runtime's own vocabulary ("length"), which is what
        // Outcome.Truncated and the run's terminal reason read.
        if (ev["delta"] is not JsonObject delta || Json.Str(delta, "stop_reason") is not { } reason)
        {
            return;
        }

        o.LastStepReason = MapStopReason(reason);
    }

    /// <summary>
    /// A claude stop reason in the runtime's own vocabulary: the API's <c>max_tokens</c> (the output limit) is
    /// <c>length</c> — the shape a truncated final step carries, on the <c>message_delta</c> events'
    /// <c>delta.stop_reason</c> and on the result line's <c>stop_reason</c> (#121a). Every other reason is kept as
    /// the API spells it.
    /// </summary>
    private static string MapStopReason(string reason) => reason is "max_tokens" ? "length" : reason;

    /// <summary>
    /// The model Claude Code names on an assistant message it made up itself (an API error, an interruption):
    /// not an API call, so not a step.
    /// </summary>
    internal const string SyntheticModel = "<synthetic>";

    // An assistant event of a call that was never streamed finishes it at once. A synthetic message is no step.
    private void AssistantStep(JsonObject line, JsonObject message, string id, JsonObject usage, Outcome o)
    {
        if (!MainChain(line) || Json.Str(message, "model") is SyntheticModel)
        {
            return;
        }

        MergeStep(id, usage);
        if (_streamedSteps.Contains(id))
        {
            return;
        }

        FinishStep(id, o);
    }

    private Usage? ParseStreamEvent(JsonObject line, JsonObject ev, Outcome o)
    {
        string? evType = Json.Str(ev, "type");
        if (evType is "message_start" && ev["message"] is JsonObject start && start["usage"] is JsonObject su)
        {
            _streaming = Json.Str(start, "id") ?? Guid.NewGuid().ToString();
            StartStep(line, _streaming, su, o);
            return Merge(FromApiUsage(_streaming, Json.Str(start, "model") ?? string.Empty, su));
        }

        if (evType is not "message_delta")
        {
            return null;
        }

        DeltaStep(line, ev, o);
        return _streaming is not null && ev["usage"] is JsonObject du ? Merge(FromApiUsage(_streaming, string.Empty, du)) : null;
    }

    public Usage? Parse(JsonObject line, Outcome o)
    {
        string? type = Json.Str(line, "type");
        if (type is "stream_event" && line["event"] is JsonObject ev)
        {
            return ParseStreamEvent(line, ev, o);
        }
        if (type is "assistant" && line["message"] is JsonObject msg && msg["usage"] is JsonObject u)
        {
            string id = Json.Str(msg, "id") ?? Guid.NewGuid().ToString();
            AssistantStep(line, msg, id, u, o);
            return Merge(FromApiUsage(id, Json.Str(msg, "model") ?? string.Empty, u));
        }

        return type is "result" ? ParseResult(line, o) : null;
    }

    /// <summary>
    /// The result line, the run's last: the report, the cost and the usage of the run — and the
    /// final step's own stop reason (#121a, <see cref="ParseStreamEvent"/>), which decides whether
    /// the run was truncated (<see cref="Outcome.Truncated"/>).
    /// </summary>
    private static Usage? ParseResult(JsonObject line, Outcome o)
    {
        o.HasResult = true;
        o.IsError = Json.Bool(line, "is_error");
        // The harness's own error report (the cap gate reads it, not the exit-code-derived IsError): on claude
        // the two are the same signal, the result line's is_error.
        o.UpstreamErrorReported = o.IsError;
        o.Report = Json.Str(line, "result") ?? string.Empty;
        o.SessionId = Json.Str(line, "session_id");
        o.Subtype = Json.Str(line, "subtype");
        o.TerminalReason = Json.Str(line, "terminal_reason");
        // #121a: the result line carries the final step's stop_reason (the same API vocabulary the
        // message_delta events carry; "max_tokens" when the output limit cut the final call off).
        // It is what tells the run truncated (Outcome.Truncated), and "length" is the provider's
        // stop reason the summary records for it.
        string? stop = Json.Str(line, "stop_reason");
        o.LastStepReason = stop is null ? o.LastStepReason : MapStopReason(stop);
        if (stop is not null && o.LastStepReason is "length")
        {
            o.TerminalReason = "length";
        }

        // The run's output tokens, as the result line reports them: claude has no per-step stop
        // reason of its own, so the result's usage is what tells whether the run produced
        // anything (Outcome.Truncated).
        o.LastStepOutput = OutputTokens(line);
        o.ReportedCost = Json.Dec(line, "total_cost_usd");
        o.Turns = Json.Count(line["num_turns"]);
        o.Denials = line["permission_denials"] is JsonArray d ? d.Count : 0;
        o.Thinking = Json.Count(line["usage"]?["output_tokens_details"]?["thinking_tokens"]);
        return null;
    }

    /// <summary>
    /// The output tokens the result line reports for the run: zero when the line carries no
    /// usage. The run's own usage is what claude offers in place of a per-step stop reason.
    /// </summary>
    private static long OutputTokens(JsonObject line) => Json.Count(line["usage"]?["output_tokens"]);

    public void Finish(Outcome o, int exitCode)
    {
        // #121a: a run whose final step never reached a result line still carries the step's own
        // stop reason (from its last message_delta): it is the run's terminal reason, so a run cut
        // off by the output limit says so in the summary even when the CLI died before the result.
        if (o.LastStepReason is not "length")
        {
            return;
        }

        o.TerminalReason = "length";
    }

    /// <summary>
    /// claude counts its turns only on the result line, so there is no live count before it.
    /// </summary>
    public long? LiveTurns(Outcome o) => o.HasResult ? o.Turns : null;

    /// <summary>
    /// The live status's view of a stream line: an assistant message's tool_use blocks start a
    /// tool call (the last one named wins), a user message's tool_result block finishes the call
    /// its tool_use_id names, and a system/api_retry event is a retry.
    /// </summary>
    public StreamActivity? Activity(JsonObject line)
    {
        string? type = Json.Str(line, "type");
        if (type is "system")
        {
            return Json.Str(line, "subtype") is "api_retry" ? StreamActivity.Problem : null;
        }

        if (type is not ("assistant" or "user") || line["message"] is not JsonObject msg || msg["content"] is not JsonArray content)
        {
            return null;
        }

        StreamActivity? last = null;
        foreach (JsonObject block in content.OfType<JsonObject>())
        {
            last = ContentActivity(type, block) ?? last;
        }

        return last;
    }

    private static StreamActivity? ContentActivity(string type, JsonObject block)
    {
        return (type, Json.Str(block, "type")) switch
        {
            ("assistant", "tool_use") => StreamActivity.ToolStart(Json.Str(block, "name") ?? "?", Json.Str(block, "id")),
            ("user", "tool_result") => StreamActivity.ToolEnd(tool: null, Json.Str(block, "tool_use_id"),
                Json.Bool(block, "is_error") ? StreamActivity.Error : StreamActivity.Completed),
            _ => null,
        };
    }
}