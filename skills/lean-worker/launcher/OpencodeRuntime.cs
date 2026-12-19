// Runtimes: how a worker is started and how its output stream is read. Claude Code (`claude -p`) and
// opencode (`opencode run`) are supported; both stream JSON lines the launcher meters live.

using System.Text.Json.Nodes;

namespace LeanWorker;

internal sealed class OpencodeRuntime : IRuntime
{
    public string Name => "opencode";

    // Claude Code tool names (the profile vocabulary) -> opencode permission keys.
    private static readonly Dictionary<string, string[]> _toolKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Read"] = ["read", "list"],
        ["Edit"] = ["edit"],
        ["Write"] = ["edit"],
        ["Glob"] = ["glob"],
        ["Grep"] = ["grep"],
        ["Bash"] = ["bash"],
        ["WebFetch"] = ["webfetch"],
        ["WebSearch"] = ["websearch"],
    };

    public Prepared Prepare(RunSpec s)
    {
        string opencode = Launcher.FindOnPath("opencode") ?? throw new LaunchException("'opencode' is not on PATH.");
        if (s.McpConfig is not null)
        {
            throw new LaunchException("--mcp-config is supported by the claude runtime only");
        }

        JsonObject permission = Permissions(s);

        JsonObject config = new()
        {
            ["autoupdate"] = false,
            ["share"] = "disabled",
            ["permission"] = permission,
            ["agent"] = new JsonObject
            {
                ["lean-worker"] = new JsonObject { ["mode"] = "primary", ["model"] = $"{s.Provider}/{s.Model}", ["permission"] = permission.DeepClone() },
            },
        };
        if (s.SystemFile is not null)
        {
            config["instructions"] = new JsonArray(s.SystemFile);
        }

        (bool providerFromUser, JsonObject? providerBlock) = AddProviderConfig(s, config);
        string xdg = InstallPlugin(s.RunDir);
        StageAgentFile(s);
        Dictionary<string, string?> env = WorkerEnv(s, xdg, config);
        WriteRecordedConfig(s, config, providerFromUser, providerBlock);

        List<string> a = ["run", "--format", "json", "--agent", "lean-worker", "-m", $"{s.Provider}/{s.Model}"];
        if (s.Variant is not null)
        {
            a.AddRange(["--variant", s.Variant]);
        }

        return new Prepared(opencode, a, env, "opencode " + string.Join(' ', a.Select(x => Runtimes.Quote(x))), ScratchDirectory: xdg, WorkingDirectory: s.WorkspaceRoot);
    }

    // A clean config home: a unique temporary directory under the system temp path (TMPDIR is
    // followed, Path.GetTempPath is what CreateTempSubdirectory builds under), outside the
    // repository, removed after the run (LaunchRun.RemoveScratch). No global instructions,
    // plugins, skills or MCP servers reach the worker. Logins stay in the data directory, which
    // is not moved. The plugin is looked up BEFORE the directory is made (#66): a missing plugin
    // must not leave a fresh temporary directory behind.
    private static string InstallPlugin(string runDir)
    {
        string plugin = Path.Combine(AppContext.BaseDirectory, "opencode-plugin.ts");
        if (!File.Exists(plugin))
        {
            throw new LaunchException($"opencode plugin not found next to the launcher: {plugin}");
        }

        string xdg = Directory.CreateTempSubdirectory($"lean-worker-{Path.GetFileName(Path.GetFullPath(runDir))}-").FullName;
        string pluginDir = Path.Combine(xdg, "opencode", "plugins");
        _ = Directory.CreateDirectory(pluginDir);
        File.Copy(plugin, Path.Combine(pluginDir, "lean-worker.ts"), overwrite: true);
        return xdg;
    }

    /// <summary>
    /// The v1 bash deny of every command naming a project plugin folder (<c>.opencode/plugin</c>, <c>plugins</c>).
    /// </summary>
    internal const string ProjectPluginDeny = "*.opencode/plugin*";

    private static JsonObject Permissions(RunSpec s)
    {
        JsonObject permission = new() { ["*"] = "deny" };
        AllowTools(s, permission);
        // Edit/Write both map to opencode's `edit`. Deny `.git/**`, `**/.git/**`, `.git` and `**/.git` so a worker
        // cannot replace `.git/config` and turn a later `git diff` (diff.external) or `git status` (core.fsmonitor)
        // into a command runner; the plain `.git` / `**/.git` entries cover a linked worktree, where `.git` is a
        // file whose contents `gitdir: <dir the worker wrote>` make git read that dir's config. opencode's last
        // matching rule wins, so the deny entries come after `*`.
        if (s.Tools.Contains("Edit", StringComparer.OrdinalIgnoreCase) || s.Tools.Contains("Write", StringComparer.OrdinalIgnoreCase))
        {
            ApplyEditGuard(permission);
        }
        // The bash object is emitted in every permission mode so the deny floor holds everywhere.
        // opencode uses last matching rule wins; the per-pattern allow entries come first, then the per-pattern
        // deny entries so they win. An allow entry whose inner pattern ends in `:*` (Claude Code's "or with any
        // args") is split into two keys, the bare command and "<command> *": opencode's `*` has no word boundary,
        // so the old `od*` would also match `odX`. Any other allow entry is emitted with `:*` replaced by `*` as
        // before. Deny entries stay as-is (`rm*`): narrowing them to `rm` / `rm *` would let `rmdir` slip through
        // in bypass mode. In a non-bypass mode a leading `"*": "deny"` makes every unlisted command denied (an
        // "ask" is impossible: `opencode run` auto-rejects a prompt and ends the session); in bypass mode the
        // leading `"*": "allow"` lets the worker run anything except the deny entries.
        if (s.Tools.Contains("Bash", StringComparer.OrdinalIgnoreCase))
        {
            ApplyBashRules(s, permission);
        }
        return permission;
    }

    private static void AllowTools(RunSpec s, JsonObject permission)
    {
        foreach (string tool in s.Tools)
        {
            if (!_toolKeys.TryGetValue(tool, out string[]? keys))
            {
                throw new LaunchException($"tool '{tool}' has no opencode equivalent");
            }

            foreach (string k in keys)
            {
                permission[k] = "allow";
            }
        }
    }

    private static void ApplyEditGuard(JsonObject permission)
    {
        JsonObject edit = new() { ["*"] = "allow" };
        edit[".git/**"] = "deny";
        edit["**/.git/**"] = "deny";
        edit[".git"] = "deny";
        edit["**/.git"] = "deny";

        // m8 (spec P2, D16): a v1 worker may not write a project plugin folder, which an opencode 2 server running in
        // the same repository hot-loads (HX-M7-plugin-load); v2 also checks its plugin list again after each run.
        edit[".opencode/**"] = "deny";
        edit["**/.opencode/**"] = "deny";
        edit[".opencode"] = "deny";
        edit["**/.opencode"] = "deny";
        permission["edit"] = edit;
    }

    private static void ApplyBashRules(RunSpec s, JsonObject permission)
    {
        JsonObject bash = new() { ["*"] = s.PermissionMode is "bypassPermissions" ? "allow" : "deny" };
        if (s.PermissionMode is not "bypassPermissions")
        {
            AllowBashPatterns(s.Allowed, bash);
        }

        DenyBashPatterns(s.Denied, bash);

        // m8: a command naming a project plugin folder (a list, not a boundary: v2's check after each run is).
        _ = bash.Remove(ProjectPluginDeny);
        bash[ProjectPluginDeny] = "deny";

        permission["bash"] = bash;
    }

    private static void AllowBashPatterns(IEnumerable<string> allowed, JsonObject bash)
    {
        foreach (string pattern in allowed)
        {
            if (pattern.StartsWith("Bash(", StringComparison.Ordinal) && pattern.EndsWith(')'))
            {
                string inner = pattern[5..^1];
                if (inner.EndsWith(":*", StringComparison.Ordinal))
                {
                    string bare = inner[..^2];
                    bash[bare] = "allow";
                    bash[bare + " *"] = "allow";
                }
                else
                {
                    bash[inner.Replace(":*", "*", StringComparison.Ordinal)] = "allow";
                }
            }
        }
    }

    private static void DenyBashPatterns(IEnumerable<string> denied, JsonObject bash)
    {
        foreach (string pattern in denied)
        {
            if (pattern.StartsWith("Bash(", StringComparison.Ordinal) && pattern.EndsWith(')'))
            {
                // Remove-then-add so the deny moves after every allow: JsonObject keeps a key's original position on reassignment, so without this an earlier allow of the same glob would win.
                string key = pattern[5..^1].Replace(":*", "*", StringComparison.Ordinal);
                _ = bash.Remove(key);
                bash[key] = "deny";
            }
        }
    }

    // opencode sends x-session-affinity / X-Session-Id on every request, which z.ai routes by: a fresh worker
    // lands on a node without its prefix cached (first call 42-51% read). Force both to a fixed value so
    // every worker reuses the cached one (99% read). Set on provider.models.<model>.headers, the only level
    // opencode merges after its own (provider options.headers are overridden and do not work). Only zai
    // providers are touched; non-zai entries pass through as-is, and a zai entry that isn't an object
    // (a string, array, ...) falls through to the minimal block below.
    private static (bool FromUser, JsonObject? Block) AddProviderConfig(RunSpec s, JsonObject config)
    {
        bool providerFromUser = false;
        JsonObject? providerBlock = null;
        JsonNode? passthroughNode = null;
        if (UserProviderBlock(s.Provider) is { } provider)
        {
            if (s.Provider.StartsWith("zai", StringComparison.OrdinalIgnoreCase))
            {
                if (provider is JsonObject obj)
                {
                    providerFromUser = true;
                    providerBlock = obj;
                }
            }
            else
            {
                providerFromUser = true;
                passthroughNode = provider;
            }
        }
        if (s.Provider.StartsWith("zai", StringComparison.OrdinalIgnoreCase))
        {
            providerBlock ??= [];
            ApplyZaiSessionAffinityHeaders(providerBlock, s.Model);
            config["provider"] = new JsonObject { [s.Provider] = providerBlock };
        }
        else if (passthroughNode is not null)
        {
            config["provider"] = new JsonObject { [s.Provider] = passthroughNode };
        }
        return (providerFromUser, providerBlock);
    }

    // The opencode 2 server registers file-form agents per project directory ("Agent not found: lean-worker",
    // measured 2026-12-19): a run whose workspace root is a repository dies unless <workspace>/.opencode/agent/<name>.md
    // exists there — a file in the server home's own scope does not serve it. Stage the run's agent into the workspace
    // root the run itself works in (the same root as Prepared.WorkingDirectory; a missing or unwritable root refuses the
    // launch, exit 2, naming the path), and keep the verified home's restage for home-scoped runs. The run's scratch XDG
    // agent folder is not read by the server and is no longer written; the config-inline block stays for surfaces that
    // still honor it. The staged file is left in place after the run (idempotent overwrite on the next launch): a
    // repository carrying opencode legs keeps a .opencode/agent/lean-worker.md marker. A failed stage is a launch
    // refusal (exit 2), never a run that dies seconds in with an opaque server-side error.
    private static void StageAgentFile(RunSpec s)
    {
        if (s.WorkspaceRoot is not { Length: > 0 } root)
        {
            throw new LaunchException("the run has no workspace root, so the agent file cannot be staged in the project (the opencode 2 server reads file-form agents from <workspace>/.opencode/agent)");
        }

        if (!Directory.Exists(root))
        {
            throw new LaunchException($"the workspace root {ContextLine.Escape(root)} does not exist, so the agent file cannot be staged in the project: the opencode 2 server reads file-form agents from <workspace>/.opencode/agent");
        }

        string path = Path.Combine(root, ".opencode", PluginPins.AgentFolder, V2AgentFile.Name + ".md");
        // The one text of the agent file (the model line is charset-checked there; a refusal is a LaunchException).
        string text = V2AgentFile.Text(s.Provider, s.Model);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text, Json.Utf8);
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException))
        {
            throw new LaunchException($"the agent file {ContextLine.Escape(path)} could not be staged in the workspace root ({ex.GetType().Name}): the opencode 2 server reads file-form agents from <workspace>/.opencode/agent — make the root writable and retry");
        }

        // Only a run the launcher itself drives against the v2 server (Options.Opencode2Server set) touches the live v2
        // home; any other Prepare (v1 runs, test rigs resolving the machine's runtime.json) stages nothing there.
        StageInV2Home(s.Provider, s.Model, s.StageV2Home);
    }

    // The server reads file-form agents per project scope, and the v2 home's own scope is one of them:
    // <v2 home>/.config/opencode/agent/<name>.md serves home-scoped runs (kept), the workspace staging above serves a
    // run whose root is a repository. The home is the one the launch itself verified (RunSpec.StageV2Home, not a second
    // read of runtime.json). A launch with no such home (v1 runs, test rigs) stages nothing there; a verified home whose
    // staging fails is a refusal, never a silent skip.
    private static void StageInV2Home(string provider, string model, V2Home? home)
    {
        if (home is null || !OperatingSystem.IsLinux())
        {
            return;
        }

        if (PluginPins.Entry(Path.GetDirectoryName(home.ConfigFile)!)?.Type is not EntryType.Directory)
        {
            throw new LaunchException($"the v2 home {ContextLine.Escape(home.Root)} has no config folder, so the agent file cannot be staged: run LeanWorker opencode2 install");
        }

        try
        {
            V2AgentFile.Stage(home, provider, model);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new LaunchException($"the agent file {V2AgentFile.PathIn(home)} could not be staged in the v2 home ({ex.GetType().Name}): the server reads file-form agents there");
        }
    }

    private static Dictionary<string, string?> WorkerEnv(RunSpec s, string xdg, JsonObject config)
    {
        Dictionary<string, string?> env = new(StringComparer.Ordinal)
        {
            ["XDG_CONFIG_HOME"] = xdg,
            // The plugin puts the user's own value back for the worker's shell commands (git, gh and others).
            ["LEAN_WORKER_XDG_CONFIG_HOME"] = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") ?? string.Empty,
            ["LEAN_WORKER_RUN_DIR"] = Path.GetFullPath(s.RunDir),
            // A launcher started inside the worker records this run as its parent (status's nesting).
            [OwnerKeys.RunIdVariable] = Runtimes.RunId(s.RunDir),
            ["LEAN_WORKER_WRAPUP"] = s.WrapUp ? "1" : "0",
            ["OPENCODE_CONFIG_CONTENT"] = config.ToJsonString(),
            ["OPENCODE_DISABLE_EXTERNAL_SKILLS"] = "1",
            ["OPENCODE_DISABLE_CLAUDE_CODE_SKILLS"] = "1",
            ["OPENCODE_DISABLE_AUTOUPDATE"] = "1",
        };
        if (!s.KeepClaudeMd)
        {
            env["OPENCODE_DISABLE_PROJECT_CONFIG"] = "1";
            env["OPENCODE_DISABLE_CLAUDE_CODE"] = "1";
        }
        return env;
    }

    // The config may carry a provider's key, so the record keeps it without the provider block. A block the
    // launcher built itself contains only the affinity headers, no key, so it is safe to keep verbatim.
    private static void WriteRecordedConfig(RunSpec s, JsonObject config, bool providerFromUser, JsonObject? providerBlock)
    {
        JsonObject recorded = (JsonObject)config.DeepClone();
        if (recorded.ContainsKey("provider"))
        {
            if (providerFromUser)
            {
                recorded["provider"] = "(copied from the user's opencode config; not recorded)";
            }
            else
            {
                JsonObject b = new()
                {
                    [s.Provider] = providerBlock!.DeepClone(),
                };
                recorded["provider"] = b;
            }
        }

        File.WriteAllText(Path.Combine(s.RunDir, "opencode-config.json"), recorded.ToJsonString(Json.Indented), Json.Utf8);
    }

    /// <summary>
    /// The model entry <c>provider.&lt;provider&gt;.models.&lt;model&gt;</c> of the user's opencode config (where
    /// its <c>limit</c> lives, spec C1); null when the provider block or the entry is missing or not an object.
    /// </summary>
    internal static JsonObject? UserModelEntry(string provider, string model) =>
        UserProviderBlock(provider) is JsonObject block && block["models"] is JsonObject models ? models[model] as JsonObject : null;

    /// <summary>
    /// A custom provider defined in the user's opencode config, carried into the clean config home.
    /// </summary>
    private static JsonNode? UserProviderBlock(string provider)
    {
        string dir = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } x ? x
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
        foreach (string? name in new[] { "opencode.jsonc", "opencode.json", "config.json" })
        {
            string path = Path.Combine(dir, "opencode", name);
            if (!File.Exists(path))
            {
                continue;
            }

            try
            {
                if (Json.ParseLenient(File.ReadAllText(path))["provider"]?[provider] is JsonNode n)
                {
                    return n.DeepClone();
                }
            }
            catch (System.Text.Json.JsonException) { }
        }
        return null;
    }

    /// <summary>
    /// Adds the two headers that pin every worker to the same z.ai node, keeping any the user set.
    /// </summary>
    private static void ApplyZaiSessionAffinityHeaders(JsonObject provider, string model)
    {
        if (provider["models"] is not JsonObject models)
        {
            models = [];
            provider["models"] = models;
        }

        if (models[model] is not JsonObject m)
        {
            m = [];
            models[model] = m;
        }

        if (m["headers"] is not JsonObject headers)
        {
            headers = [];
            m["headers"] = headers;
        }

        bool hasAffinity = false;
        bool hasSessionId = false;
        foreach (string? k in headers.Select(h => h.Key))
        {
            if (string.Equals(k, "x-session-affinity", StringComparison.OrdinalIgnoreCase))
            {
                hasAffinity = true;
            }

            if (string.Equals(k, "X-Session-Id", StringComparison.OrdinalIgnoreCase))
            {
                hasSessionId = true;
            }
        }
        if (!hasAffinity)
        {
            headers["x-session-affinity"] = "lean-worker";
        }

        if (hasSessionId)
        {
            return;
        }

        headers["X-Session-Id"] = "lean-worker";
    }

    public Usage? Parse(JsonObject line, Outcome o)
    {
        o.SessionId ??= Json.Str(line, "sessionID");
        JsonObject? part = line["part"] as JsonObject;
        string? type = Json.Str(line, "type");
        FeedFill(type, line, o);
        switch (type)
        {
            case "text":
                {
                    if (part is not null)
                    {
                        string? messageId = Json.Str(part, "messageID");
                        if (messageId != o.LastMessageId) { o.Texts.Clear(); o.LastMessageId = messageId; }
                        if (Json.Str(part, "text") is { Length: > 0 } t)
                        {
                            o.Texts.Add(t);
                        }
                    }

                    break;
                }
            case "error":
                {
                    o.IsError = true;
                    // The harness's own error report (the cap gate reads it): an error event, never the
                    // exit-code-derived IsError that Finish sets on any non-zero exit.
                    o.UpstreamErrorReported = true;
                    o.Texts.Add(line["error"]?.ToJsonString() ?? "error");
                    break;
                }
            case "tool_use" when (part?["state"]) is JsonObject state && Json.Str(state, "status") is "error"
                                 && Json.Str(state, "error") is { } err && IsPermissionError(err):
                {
                    o.Denials++;
                    break;
                }
            case "step_finish" when (part?["tokens"] is JsonObject tok):
                {
                    o.Turns++;
                    o.LastStepReason = Json.Str(part, "reason");
                    // The step's own output tokens: zero means the step produced nothing.
                    o.LastStepOutput = Json.Count(tok["output"]);
                    o.Thinking += Json.Count(tok["reasoning"]);
                    JsonObject? cache = tok["cache"] as JsonObject;
                    return new Usage(Json.Str(part, "id") ?? Guid.NewGuid().ToString(), Json.Str(part, "modelID") ?? string.Empty,
                        Json.Count(tok["input"]), Json.Count(tok["output"]), Json.Count(tok["reasoning"]),
                        Json.Count(cache?["read"]), Json.Count(cache?["write"]), 0);
                }
        }
        return null;
    }

    /// <summary>
    /// Feeds the run's fill gauge with a finished step (spec C1): every step_finish counts, one without token
    /// numbers included (C6 counts it).
    /// </summary>
    private static void FeedFill(string? type, JsonObject line, Outcome o)
    {
        if (type is not "step_finish" || o.Fill is not { } gauge)
        {
            return;
        }

        _ = gauge.Step(StepTokens.FromV1StepFinish(line));
    }

    /// <summary>
    /// The live status's view of a stream line: a tool_use event is a finished tool call (opencode
    /// emits it on completion or error), with the tool's name (part.tool), its call id
    /// (part.callID) and its state (part.state.status); an error event is an error.
    /// </summary>
    public StreamActivity? Activity(JsonObject line)
    {
        switch (Json.Str(line, "type"))
        {
            case "error":
                return StreamActivity.Problem;
            case "tool_use" when line["part"] is JsonObject part:
                {
                    string state = Json.Str(part["state"] as JsonObject, "status") ?? StreamActivity.Completed;
                    return StreamActivity.ToolEnd(Json.Str(part, "tool") ?? "?", Json.Str(part, "callID"), state);
                }
            default:
                return null;
        }
    }

    // opencode's messages for a rule that denies the call and for a rejected permission prompt.
    private static bool IsPermissionError(string error)
    {
        return error.Contains("specified a rule which prevents", StringComparison.Ordinal)
        || error.Contains("rejected permission", StringComparison.Ordinal);
    }

    public void Finish(Outcome o, int exitCode)
    {
        // opencode has no final result event: the run ends when the session goes idle. A last step that asked for
        // tools means the session was cut off before the model could answer (an auto-rejected permission prompt).
        // #121b: the final step's own reason decides — a step that finished on the provider's error reasons
        // produced nothing usable, so text an earlier step of the message left is not a result, whatever it says.
        bool failed = o.LastStepReason is "error" or "content-filter" or "other" or "unknown" && o.LastStepOutput is 0;
        o.HasResult = !failed && o.Texts.Count > 0 && o.LastStepReason is not "tool-calls";
        // The provider's finish reason of the final step is the run's terminal reason (#115, #121b): "length"
        // (the output limit) makes the run truncated (Outcome.Truncated); the provider's error reasons are
        // recorded so the summary never reports a failed finish as a plain success.
        if (o.LastStepReason is "length" or "error" or "content-filter" or "other" or "unknown")
        {
            o.TerminalReason = o.LastStepReason;
        }

        if (exitCode is not 0)
        {
            o.IsError = true;
        }

        o.Report = string.Join('\n', o.Texts).Trim();
        o.Subtype = o.IsError ? "error" : "success";
    }
}
