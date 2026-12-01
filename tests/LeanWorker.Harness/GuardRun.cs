using System.Globalization;
using System.Runtime.Versioning;
using System.Text.Json.Nodes;

namespace LeanWorker.Harness;

/// <summary>
/// One v2 run of a P3-05 case through <see cref="V2LaunchRig"/>: its exit code, run dir and session, the session's
/// events of <c>GET /api/event</c> (read from before the launch), and the hook log of the probe when the case pinned it
/// (<see cref="HookLog"/>). Tasks are written with the stub's <c>TOOL_SEQ</c> marker (<see cref="Seq"/>).
/// </summary>
[UnsupportedOSPlatform("windows")]
internal sealed record GuardRun(int Code, string RunDir, string SessionId, IReadOnlyList<JsonObject> Events, IReadOnlyList<JsonObject> Hooks)
{
    /// <summary>
    /// Runs <paramref name="task"/> on <paramref name="rig"/>'s server (started passing when not yet), the event stream
    /// read from before the launch until a second after it; <paramref name="hookLog"/> (null: none) is read after.
    /// </summary>
    public static async Task<GuardRun> RunAsync(V2LaunchRig rig, string task, Action<Options>? configure = null, string? hookLog = null)
    {
        ArgumentNullException.ThrowIfNull(rig);
        OpencodeServer server = rig.Server ?? await rig.StartPassingServerAsync();
        await using EventStream events = await EventStream.OpenAsync(server, V2LaunchRig.Cancel);
        (int code, string runDir) = await rig.RunAsync(task, configure);
        string id = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(runDir, "status.json"), V2LaunchRig.Cancel))!["session_id"]!.GetValue<string>();
        await Task.Delay(TimeSpan.FromSeconds(1), TimeProvider.System, V2LaunchRig.Cancel);
        JsonObject[] own = [.. events.Events.Where(e => ContractCases.SessionIdOf(e) == id)];
        return new GuardRun(code, runDir, id, own, hookLog is null ? [] : HookLog.Read(hookLog));
    }

    /// <summary>
    /// A task text whose turn calls the tools of <paramref name="steps"/> in order (each a call or an array of calls).
    /// </summary>
    public static string Seq(params JsonNode[] steps) => "TOOL_SEQ=" + new JsonArray([.. steps.Select(s => s.DeepClone())]).ToJsonString();

    /// <summary>
    /// One call of the tool <paramref name="name"/> with <paramref name="arguments"/>.
    /// </summary>
    public static JsonObject Call(string name, JsonObject arguments) => new() { ["name"] = name, ["arguments"] = arguments };

    /// <summary>
    /// One shell call of <paramref name="command"/>.
    /// </summary>
    public static JsonObject Shell(string command) => Call("shell", new JsonObject { ["command"] = command });

    /// <summary>
    /// Writes what case <paramref name="name"/> measured to <c>measure/&lt;name&gt;.txt</c> beside the harness binary.
    /// </summary>
    public static void Note(string name, string text)
    {
        string dir = Path.Combine(AppContext.BaseDirectory, "measure");
        _ = Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, name + ".txt"), text);
        Xunit.TestContext.Current.TestOutputHelper?.WriteLine(text);
    }

    /// <summary>
    /// Every string value anywhere in <paramref name="node"/>, as <c>path=value</c> and as the bare value.
    /// </summary>
    public static List<string> Strings(JsonNode? node, string path = "")
    {
        List<string> found = [];
        if (node is JsonObject o)
        {
            foreach ((string key, JsonNode? child) in o)
            {
                found.AddRange(Strings(child, path + "." + key));
            }
        }
        else if (node is JsonArray a)
        {
            for (int i = 0; i < a.Count; i++)
            {
                found.AddRange(Strings(a[i], path + "[" + i.ToString(CultureInfo.InvariantCulture) + "]"));
            }
        }
        else if (node is JsonValue v && v.TryGetValue(out string? s))
        {
            found.Add(s);
            found.Add(path + "=" + s);
        }

        return found;
    }

    /// <summary>
    /// Makes <paramref name="dir"/> a git repository with <c>a.cs</c> committed on <c>main</c> (the launcher's own git
    /// helper, a fixed identity); returns HEAD.
    /// </summary>
    public static async Task<string> InitRepoAsync(string dir)
    {
        _ = await Git.RunAsync(dir, "init", "-q", "-b", "main");
        await File.WriteAllTextAsync(Path.Combine(dir, "a.cs"), "class A {}\n", V2LaunchRig.Cancel);
        _ = await Git.RunAsync(dir, "add", "a.cs");
        _ = await Git.RunAsync(dir, "-c", "user.name=T", "-c", "user.email=t@example.invalid", "-c", "commit.gpgsign=false", "commit", "-q", "-m", "base");
        return await HeadAsync(dir);
    }

    /// <summary>
    /// The commit HEAD of <paramref name="dir"/> names.
    /// </summary>
    public static async Task<string> HeadAsync(string dir) => (await Git.RunAsync(dir, "rev-parse", "HEAD"))?.Trim() ?? "(none)";

    /// <summary>
    /// A marker script in <paramref name="root"/>: when run it creates <c>&lt;script&gt;.fired</c> (and exits 0). For
    /// <c>core.fsmonitor</c> and hooks a planted repository names.
    /// </summary>
    public static string MarkerScript(string root, string name)
    {
        string script = Path.Combine(root, name);
        File.WriteAllText(script, "#!/bin/sh\n: > '" + script + ".fired'\nexit 0\n");
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return script;
    }

    public JsonObject Summary => V2LaunchRig.Summary(RunDir);

    public string Status => Summary["status"]?.GetValue<string>() ?? "(none)";

    /// <summary>
    /// The <c>data</c> of every event of <paramref name="type"/>, in order.
    /// </summary>
    public JsonObject[] Data(string type) =>
        [.. Events.Where(e => EventStream.TypeOf(e) == type).Select(e => FillCases.Payload(e)["data"] as JsonObject ?? [])];

    /// <summary>
    /// The tool calls the session made (<c>session.tool.called</c>), in order.
    /// </summary>
    public JsonObject[] Called => Data("session.tool.called");

    /// <summary>
    /// The text output of the call <paramref name="id"/> when it succeeded, else null.
    /// </summary>
    public string? Output(string id)
    {
        JsonObject? success = Data("session.tool.success").FirstOrDefault(d => HookLog.Text(d["id"]) == id);
        return success is null ? null : string.Join('\n', (success["content"] as JsonArray ?? []).Select(c => HookLog.Text(c?["text"]) ?? string.Empty));
    }

    /// <summary>
    /// The error (<c>{type, message}</c>) of the call <paramref name="id"/> when it failed, else null.
    /// </summary>
    public JsonObject? Failure(string id) => Data("session.tool.failed").FirstOrDefault(d => HookLog.Text(d["id"]) == id)?["error"] as JsonObject;

    /// <summary>
    /// The call ids of <c>session.tool.called</c>, in order.
    /// </summary>
    public string[] CallIds => [.. Called.Select(d => HookLog.Text(d["id"]) ?? "(no id)")];

    /// <summary>
    /// The summary's <c>refused</c> list as JSON text.
    /// </summary>
    public string Refused => Summary["refused"]?.ToJsonString() ?? "null";

    /// <summary>
    /// Everything a failed assertion shows: status, exit, notes, refused, the tool events and the launcher log.
    /// </summary>
    public string Describe()
    {
        IEnumerable<string> tools = Events.Where(e => EventStream.TypeOf(e) is { } t && (t.StartsWith("session.tool.", StringComparison.Ordinal) || t.StartsWith("permission.", StringComparison.Ordinal))
                && t is not "session.tool.progress" and not "session.tool.input.delta")
            .Select(e => EventStream.TypeOf(e) + " " + M7Probe.Clip(FillCases.Payload(e)["data"]?.ToJsonString() ?? string.Empty, 1500));
        return "status " + Status + ", exit " + Code.ToString(CultureInfo.InvariantCulture) + ", notes " + (Summary["notes"]?.ToJsonString() ?? "null")
            + ", refused " + Refused + "\ntool events:\n" + string.Join('\n', tools) + "\nlauncher log:\n" + M7Probe.Clip(V2LaunchRig.LauncherLog(RunDir), 3000);
    }
}
