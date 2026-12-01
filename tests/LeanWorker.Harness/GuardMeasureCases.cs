using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Harness;

/// <summary>
/// P3-05 measurements of 2.4.2 under the real floor and the real <c>lean-worker-guard</c>, through full v2 launches of
/// <see cref="V2LaunchRig"/> with the <see cref="HookLog"/> probe pinned after the guard: what the hooks receive (the
/// call-id field, the resources, the tool names, the order of parallel calls) and what follows from it. Each case
/// writes what it saw to <c>measure/&lt;case&gt;.txt</c> beside the harness binary.
/// </summary>
[Collection(LauncherInProcessDefinition.Name)]
[UnsupportedOSPlatform("windows")]
public sealed class GuardMeasureCases : IAsyncDisposable
{
    private readonly V2LaunchRig _rig = new() { ServeAsUnit = true };

    private string LogFile => Path.Combine(_rig.Home.Root, "hook-log.jsonl");

    public async ValueTask DisposeAsync()
    {
        await _rig.DisposeAsync();
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Measurements 1-3, 13, 14 and the shell 2.4.2 runs: one shell call in a bypass profile. The call succeeds only when
    /// <c>evaluate</c> raised the floor's ask to allow for the exact text the guard issued under the call's id (any
    /// mismatch is a guard refusal), so success is the measurement; the hook log names the id field and shows
    /// <c>resources</c> against the issued text. The command prints the shell, its <c>/proc/self/fd</c> and its view
    /// of <c>/proc</c>.
    /// </summary>
    [Fact]
    public async Task HX_P5_shell_hooksAsync()
    {
        _rig.PinPlugin(HookLog.Name, HookLog.Files(LogFile));
        const string Command = "echo lw-ran; echo \"shell=$0 bash=${BASH_VERSION:-none} SHELL=$SHELL\"; readlink /proc/$$/exe; ls -l /proc/self/fd; echo \"home=$HOME tmp=$TMPDIR\"; ls /proc | grep -c '^[0-9]'";

        GuardRun run = await GuardRun.RunAsync(_rig, GuardRun.Seq(GuardRun.Shell(Command)), o => o.PermissionMode = "bypassPermissions", LogFile);

        string id = Assert.Single(run.CallIds);
        JsonObject[] before = HookLog.Of(run.Hooks, "before");
        JsonObject[] evaluate = HookLog.Of(run.Hooks, "evaluate");
        JsonObject[] after = HookLog.Of(run.Hooks, "after");
        string notes = "tools offered: " + ToolsOffered() + "\nregistrations: " + string.Join(", ", run.Hooks.Where(h => h["hook"]?.GetValue<string>() is "registered" or "refused").Select(h => h.ToJsonString()))
            + "\nbefore: " + string.Join('\n', before.Select(b => M7Probe.Clip(b.ToJsonString(), 3000)))
            + "\nevaluate: " + string.Join('\n', evaluate.Select(e => M7Probe.Clip(e.ToJsonString(), 3000)))
            + "\nafter: " + string.Join('\n', after.Select(a => M7Probe.Clip(a.ToJsonString(), 3000)))
            + "\noutput: " + run.Output(id) + "\n" + run.Describe();
        GuardRun.Note(nameof(HX_P5_shell_hooksAsync), notes);
        Assert.True(run.Output(id)?.Contains("lw-ran", StringComparison.Ordinal) is true, "the shell call did not run: " + notes);
        Assert.Contains(before, b => HookLog.Text(b["tool"]) is "shell" && HookLog.Text(b["id"]) == id);
        JsonObject asked = Assert.Single(evaluate, e => HookLog.Text(e["action"]) is "shell");
        string issued = HookLog.Text(after.Single(a => HookLog.Text(a["id"]) == id)["input"]?["command"]) ?? "(none)";
        Assert.Equal([issued], (asked["resources"] as JsonArray ?? []).Select(r => HookLog.Text(r)), StringComparer.Ordinal);
        Assert.StartsWith(FloorV2.BwrapPath + " ", issued, StringComparison.Ordinal);
        Assert.Equal("allow", HookLog.Text(asked["effect"]));
        Assert.Contains(id, GuardRun.Strings(asked), StringComparer.Ordinal);
        Assert.Equal("success", run.Status);
        string output = run.Output(id)!;
        Assert.Contains("shell=/bin/bash", output, StringComparison.Ordinal);
        Assert.DoesNotContain(" 4 -> ", output, StringComparison.Ordinal);
        Assert.Contains("home=" + Path.Combine(run.RunDir, "sandbox", "home") + " tmp=/tmp", output, StringComparison.Ordinal);
        string dotGit = Path.Combine(_rig.Home.Work, ".git");
        GuardRun.Note(nameof(HX_P5_shell_hooksAsync) + "-dotgit", "the worktree had no .git; after the run: " + (Directory.Exists(dotGit) ? "a folder holding " + Directory.GetFileSystemEntries(dotGit).Length.ToString(System.Globalization.CultureInfo.InvariantCulture) + " entries" : "absent"));
    }

    /// <summary>
    /// Measurement f2-1 (unique call ids): 2.4.2 passes the provider's tool-call id through as the call id (case
    /// above), so a provider that repeats an id within a session repeats it to the guard. Two steps with the same id:
    /// the first runs, the second is refused by the guard ("used before") and does not run.
    /// </summary>
    [Fact]
    public async Task HX_P5_call_idsAsync()
    {
        _rig.PinPlugin(HookLog.Name, HookLog.Files(LogFile));
        JsonObject one = GuardRun.Shell("echo lw-one");
        one["id"] = "call_dup";
        JsonObject two = GuardRun.Shell("echo lw-two");
        two["id"] = "call_dup";

        GuardRun run = await GuardRun.RunAsync(_rig, GuardRun.Seq(one, two), o => o.PermissionMode = "bypassPermissions", LogFile);

        string outputs = string.Join('\n', run.Data("session.tool.success").Select(d => d.ToJsonString()));
        GuardRun.Note(nameof(HX_P5_call_idsAsync), "called ids: " + string.Join(", ", run.CallIds) + "\nbefore ids: " + string.Join(", ", HookLog.Of(run.Hooks, "before").Select(b => HookLog.Text(b["id"])))
            + "\n" + run.Describe());
        Assert.Contains("lw-one", outputs, StringComparison.Ordinal);
        Assert.DoesNotContain("lw-two", outputs, StringComparison.Ordinal);
        Assert.Contains("used before", run.Describe(), StringComparison.Ordinal);
    }

    /// <summary>
    /// Measurements 4 and 9 (guard side): a call the guard refuses in <c>evaluate</c> (a redirect into <c>.git</c>) and
    /// one it refuses by a throw in <c>execute.before</c> (a tool it does not know, 2.4.2's
    /// <c>opencode_worktree_remove</c>): whether <c>execute.after</c> fires for each, what <c>session.tool.failed</c>
    /// carries, both counted in <c>refused</c>; and the lock is free again, so a third call runs.
    /// </summary>
    [Fact]
    public async Task HX_P5_denied_call_hooksAsync()
    {
        _rig.PinPlugin(HookLog.Name, HookLog.Files(LogFile));
        string task = GuardRun.Seq(GuardRun.Shell("echo x >> .git/config"), GuardRun.Call("opencode_worktree_remove", new JsonObject { ["directory"] = _rig.Home.Work }),
            GuardRun.Shell("echo lw-after"));

        GuardRun run = await GuardRun.RunAsync(_rig, task, o => o.PermissionMode = "bypassPermissions", LogFile);

        string[] ids = run.CallIds;
        string[] afterIds = [.. HookLog.Of(run.Hooks, "after").Select(a => HookLog.Text(a["id"]) ?? "?")];
        GuardRun.Note(nameof(HX_P5_denied_call_hooksAsync), "execute.after for: " + string.Join(", ", afterIds) + "\n"
            + string.Join('\n', ids.Select(id => id + " failed: " + run.Failure(id)?.ToJsonString())) + "\n" + run.Describe());
        Assert.Equal(3, ids.Length);
        Assert.NotNull(run.Failure(ids[0]));
        Assert.NotNull(run.Failure(ids[1]));
        Assert.Contains("lw-after", run.Output(ids[2]) ?? string.Empty, StringComparison.Ordinal);
        Assert.Equal(2, (run.Summary["refused"] as JsonArray ?? []).Sum(r => r?["count"]?.GetValue<int>() ?? 0));
    }

    /// <summary>
    /// Measurement 4 (order): two shell calls in one step. Whether 2.4.2 runs every <c>execute.before</c> of a step
    /// before any tool decides whether the guard's one-call-at-a-time lock serialises them or makes the second wait its
    /// 300 s and be refused; both calls end and the run ends either way. The timings are written down.
    /// </summary>
    [Fact]
    public async Task HX_P5_parallel_callsAsync()
    {
        _rig.PinPlugin(HookLog.Name, HookLog.Files(LogFile));
        _ = await GuardRun.InitRepoAsync(_rig.Home.Work);
        long start = TimeProvider.System.GetTimestamp();

        GuardRun run = await GuardRun.RunAsync(_rig, GuardRun.Seq(new JsonArray(GuardRun.Shell("sleep 1; echo lw-p1"), GuardRun.Shell("echo lw-p2"))),
            o => { o.PermissionMode = "bypassPermissions"; o.TimeoutMinutes = 10; }, LogFile);

        string elapsed = TimeProvider.System.GetElapsedTime(start).TotalSeconds.ToString("F0", System.Globalization.CultureInfo.InvariantCulture);
        string hooks = string.Join('\n', run.Hooks.Where(h => h["hook"]?.GetValue<string>() is "before" or "evaluate" or "after")
            .Select(h => h["t"] + " " + h["hook"] + " " + (HookLog.Text(h["arg"]?["id"]) ?? HookLog.Text(h["arg"]?["source"]?["id"]))));
        GuardRun.Note(nameof(HX_P5_parallel_callsAsync), "run took " + elapsed + " s\n" + hooks + "\n" + run.Describe());
        Assert.Equal(2, run.CallIds.Length);
        Assert.All(run.CallIds, id => Assert.True(run.Output(id) is not null || run.Failure(id) is not null, id + " never ended"));
        Assert.Contains(run.CallIds, id => run.Output(id) is not null);
    }

    /// <summary>
    /// Measurement 14: the tool names <c>execute.before</c> sees for each profile tool (Read → <c>read</c>, Write →
    /// <c>write</c>, Edit → <c>edit</c>, Bash → <c>shell</c>), and the guard's answers to the shell's extra fields
    /// (<c>workdir</c>, <c>background</c>) and to 2.4.2's <c>opencode_worktree_remove</c>: refused.
    /// </summary>
    [Fact]
    public async Task HX_P5_tool_namesAsync()
    {
        _rig.PinPlugin(HookLog.Name, HookLog.Files(LogFile));
        await File.WriteAllTextAsync(Path.Combine(_rig.Home.Work, "a.txt"), "lw-read\n", V2LaunchRig.Cancel);
        string task = GuardRun.Seq(GuardRun.Call("read", new JsonObject { ["path"] = "a.txt" }), GuardRun.Call("write", new JsonObject { ["path"] = "b.txt", ["content"] = "x" }),
            GuardRun.Call("edit", new JsonObject { ["path"] = "b.txt", ["oldString"] = "x", ["newString"] = "y" }),
            GuardRun.Call("shell", new JsonObject { ["command"] = "echo lw-wd", ["workdir"] = _rig.Home.Work }), GuardRun.Call("shell", new JsonObject { ["command"] = "echo lw-bg", ["background"] = true }),
            GuardRun.Call("opencode_worktree_remove", new JsonObject { ["directory"] = _rig.Home.Work }));

        GuardRun run = await GuardRun.RunAsync(_rig, task, o => o.AllowedTools.Add("Bash(echo:*)"), LogFile);

        string[] ids = run.CallIds;
        GuardRun.Note(nameof(HX_P5_tool_namesAsync), "execute.before tools: " + string.Join(", ", HookLog.Of(run.Hooks, "before").Select(b => HookLog.Text(b["tool"]) + "/" + HookLog.Text(b["id"])))
            + "\nevaluate actions: " + string.Join(", ", HookLog.Of(run.Hooks, "evaluate").Select(e => HookLog.Text(e["action"]) + " " + M7Probe.Clip(e["resources"]?.ToJsonString() ?? string.Empty, 200)))
            + "\ntools offered: " + ToolsOffered() + "\n" + run.Describe());
        Assert.Equal(["read", "write", "edit", "shell", "shell"], HookLog.Of(run.Hooks, "before").Select(b => HookLog.Text(b["tool"])).Take(5), StringComparer.Ordinal);
        Assert.Contains("lw-read", run.Output(ids[0]) ?? string.Empty, StringComparison.Ordinal);
        Assert.Equal("y", await File.ReadAllTextAsync(Path.Combine(_rig.Home.Work, "b.txt"), V2LaunchRig.Cancel));
        Assert.All(ids.Skip(3), id => Assert.NotNull(run.Failure(id)));
    }

    /// <summary>
    /// Measurement 9 (2.4.2 itself, no guard): a shell call the session's floor asks about, prompted through a
    /// <c>run --server -s</c> client (which rejects every ask): what <c>permission.asked</c>, <c>permission.replied</c>
    /// and the call's <c>session.tool.failed</c> carry (type, ids), so Refusals can join them.
    /// </summary>
    [Fact]
    public async Task HX_P5_rejected_askAsync()
    {
        _rig.ListNoPlugin();
        OpencodeServer server = await _rig.StartPassingServerAsync();
        await using EventStream events = await EventStream.OpenAsync(server, V2LaunchRig.Cancel);
        string id = await CreateSessionAsync(server, [Rule("*", "allow"), Rule("shell", "ask")]);

        OpencodeClient.Result client = await OpencodeClient.RunAsync(_rig.Home, Path.Combine(_rig.Home.Home, "bin", "opencode"),
            ["run", "--server", server.Url.ToString().TrimEnd('/'), "-s", id, "--format", "json", GuardRun.Seq(GuardRun.Shell("echo lw-asked"))], TimeSpan.FromMinutes(2), V2LaunchRig.Cancel);
        await Task.Delay(TimeSpan.FromSeconds(2), TimeProvider.System, V2LaunchRig.Cancel);

        GuardRun seen = new(0, string.Empty, id, [.. events.Events.Where(e => ContractCases.SessionIdOf(e) == id)], []);
        string asked = string.Join('\n', seen.Data("permission.asked").Select(d => d.ToJsonString()));
        string replied = string.Join('\n', seen.Data("permission.replied").Select(d => d.ToJsonString()));
        string failed = string.Join('\n', seen.Data("session.tool.failed").Select(d => d.ToJsonString()));
        GuardRun.Note(nameof(HX_P5_rejected_askAsync), "client: " + client + "\nasked: " + asked + "\nreplied: " + replied + "\nfailed: " + failed);
        Assert.Contains("reject", replied, StringComparison.Ordinal);
        string call = Assert.Single(seen.CallIds);
        Assert.NotNull(seen.Failure(call));
        Assert.DoesNotContain("lw-asked", string.Join('\n', seen.Data("session.tool.success").Select(d => d.ToJsonString())), StringComparison.Ordinal);
    }

    /// <summary>
    /// Measurement 7 (2.4.2 itself, no guard): whether its own <c>glob</c> and <c>grep</c> follow a link out of the
    /// location (the reason the floor denies them, spec P1/M2): written down, not asserted.
    /// </summary>
    [Fact]
    public async Task HX_P5_server_search_linksAsync()
    {
        _rig.ListNoPlugin();
        string outside = Directory.CreateDirectory(Path.Combine(_rig.Home.Root, "outside")).FullName;
        await File.WriteAllTextAsync(Path.Combine(outside, "secret.txt"), "LWNEEDLE outside\n", V2LaunchRig.Cancel);
        await File.WriteAllTextAsync(Path.Combine(_rig.Home.Work, "inside.txt"), "LWNEEDLE inside\n", V2LaunchRig.Cancel);
        _ = File.CreateSymbolicLink(Path.Combine(_rig.Home.Work, "link"), outside);
        OpencodeServer server = await _rig.StartPassingServerAsync();
        await using EventStream events = await EventStream.OpenAsync(server, V2LaunchRig.Cancel);
        string id = await CreateSessionAsync(server, [Rule("*", "allow")]);
        using OpencodeApi api = server.Api(directory: null);

        OpencodeApi.Answer prompt = await api.SendAsync(HttpMethod.Post, "/api/session/" + id + "/prompt", new JsonObject
        {
            ["text"] = GuardRun.Seq(GuardRun.Call("glob", new JsonObject { ["pattern"] = "**/*.txt" }), GuardRun.Call("grep", new JsonObject { ["pattern"] = "LWNEEDLE" })),
        }, V2LaunchRig.Cancel);
        bool ended = await M7Probe.WaitEndAsync(events, id, 0, V2LaunchRig.Cancel);

        GuardRun seen = new(0, string.Empty, id, [.. events.Events.Where(e => ContractCases.SessionIdOf(e) == id)], []);
        string results = string.Join("\n--\n", seen.CallIds.Select(c => c + ": " + (seen.Output(c) ?? ("failed " + seen.Failure(c)?.ToJsonString()))));
        string follows = results.Contains("LWNEEDLE outside", StringComparison.Ordinal) || results.Contains("secret", StringComparison.Ordinal) ? "yes" : "no";
        GuardRun.Note(nameof(HX_P5_server_search_linksAsync), "prompt " + prompt + ", ended " + (ended ? "yes" : "no") + "\ntools offered: " + ToolsOffered() + "\n" + results
            + "\nfollows the link: " + follows);
        Assert.True(prompt.Status is 200, "POST prompt " + prompt);
        Assert.Equal(2, seen.CallIds.Length);
    }

    private static JsonObject Rule(string action, string effect) => new() { ["action"] = action, ["resource"] = "*", ["effect"] = effect };

    /// <summary>
    /// A session in the case's work folder with <paramref name="rules"/> as its permissions, the rig's model and the
    /// build agent; its id.
    /// </summary>
    private async Task<string> CreateSessionAsync(OpencodeServer server, JsonObject[] rules)
    {
        using OpencodeApi api = server.Api(directory: null);
        OpencodeApi.Answer created = await api.SendAsync(HttpMethod.Post, "/api/session", new JsonObject
        {
            ["location"] = new JsonObject { ["directory"] = _rig.Home.Work },
            ["agent"] = "build",
            ["model"] = new JsonObject { ["id"] = V2LaunchRig.ModelId, ["providerID"] = V2LaunchRig.Provider },
            ["permissions"] = new JsonArray([.. rules]),
        }, V2LaunchRig.Cancel);
        Assert.True(created.Status is 200, "POST /api/session: " + created);
        return HookLog.Text(created.Json?["data"]?["id"]) ?? throw new InvalidOperationException("no session id: " + created);
    }

    /// <summary>
    /// The tool names and parameter names the session's first agent request offered the model.
    /// </summary>
    private string ToolsOffered()
    {
        IReadOnlyList<string> bodies = _rig.Stub.AgentBodies;
        JsonArray tools = bodies.Count is 0 ? [] : JsonNode.Parse(bodies[0])?["tools"] as JsonArray ?? [];
        return string.Join("; ", tools.Select(t => HookLog.Text(t?["function"]?["name"]) + "(" + string.Join(',', (t?["function"]?["parameters"]?["properties"] as JsonObject ?? []).Select(p => p.Key)) + ")"));
    }
}
