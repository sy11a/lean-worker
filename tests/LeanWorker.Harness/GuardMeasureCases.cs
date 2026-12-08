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
    /// #238: after <c>lw-env</c> in <paramref name="output"/>, the tool shell's <c>env</c> names the allow-list, bwrap's
    /// <c>--setenv</c> pairs and bash's own variables, and nothing of the server's.
    /// </summary>
    private static void AssertToolEnvironment(string output, string v2Home)
    {
        const string marker = "lw-env\n";
        string[] env = output[(output.IndexOf(marker, StringComparison.Ordinal) + marker.Length)..].Split('\n', StringSplitOptions.RemoveEmptyEntries);
        string[] names = [.. env.Select(line => line.Split('=')[0])];
        string[] bashOwn = ["PWD", "SHLVL", "_"];
        string[] set = ["HOME", "TMPDIR", "XDG_CONFIG_HOME", "XDG_DATA_HOME", "XDG_STATE_HOME", "XDG_CACHE_HOME"];
        string[] expected = [.. FloorV2.SandboxEnvironment(v2Home).Select(pair => pair.Split('=')[0]), .. set];

        Assert.Empty(names.Except(expected.Concat(bashOwn), StringComparer.Ordinal));
        Assert.Empty(expected.Except(names, StringComparer.Ordinal));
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
        const string Command = "echo lw-ran; echo \"shell=$0 bash=${BASH_VERSION:-none} SHELL=$SHELL\"; readlink /proc/$$/exe; ls -l /proc/self/fd; echo \"home=$HOME tmp=$TMPDIR\"; ls /proc | grep -c '^[0-9]'; echo lw-env; env";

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
        // #238: the head clears the environment before bwrap.
        Assert.StartsWith(FloorV2.EnvPath + " -i PATH=", issued, StringComparison.Ordinal);
        Assert.Contains(" " + FloorV2.BwrapPath + " --new-session ", issued, StringComparison.Ordinal);
        Assert.Equal("allow", HookLog.Text(asked["effect"]));
        Assert.Contains(id, GuardRun.Strings(asked), StringComparer.Ordinal);
        Assert.Equal("success", run.Status);
        string output = run.Output(id)!;
        Assert.Contains("shell=/bin/bash", output, StringComparison.Ordinal);
        Assert.DoesNotContain(" 4 -> ", output, StringComparison.Ordinal);
        Assert.Contains("home=" + Path.Combine(run.RunDir, "sandbox", "home") + " tmp=/tmp", output, StringComparison.Ordinal);
        // #334: bwrap consumed the filter's descriptor.
        Assert.DoesNotContain(" 35 -> ", output, StringComparison.Ordinal);
        AssertToolEnvironment(output, _rig.Home.Home);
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
    /// #239 (2.4.2 itself, the guard unloaded, only the <see cref="HookLog"/> probe listed): the key of the request,
    /// what the floor alone refuses and what it does not, pinned so a change in 2.4.2's behaviour turns it red. Each
    /// target is a worktree of the work folder's project made by 2.4.2 itself (the tool removes no other), holding an
    /// untracked file; the call is <c>{directory: target, force: true}</c> (the tool's two parameters; a model may set
    /// force). Each session is prompted through a run client (<c>run --server -s</c>, which rejects every ask).
    /// (a), (c) and (d) use a worktree made with an explicit <c>directory</c> inside the session's location, a route
    /// that takes the server password; (b) uses one made by 2.4.2's default (no <c>directory</c>, as
    /// <c>worktree_create</c> does: a model names only the worktree), under the v2 home's
    /// <c>.local/share/opencode/worktree</c>.
    /// (a) Rules only <c>{*, *, ask}</c>: the call raises exactly one request, action <c>edit</c> on the worktree's
    /// path relative to the location (none of <see cref="FloorV2.WorktreeActions"/>), rejected; the worktree stays.
    /// (c) The production floor of a bypass profile without Edit or Write (its <c>edit</c> not allowed): 2.4.2
    /// withholds the tool, the call is rejected before any permission request and the worktree stays.
    /// (b) The model-reachable route under the production floor of a bypass profile (<see cref="FloorV2.Build"/>; Read,
    /// Edit, Write, Bash): the floor alone refuses (its file denies of the v2 home, the worktree base among them) —
    /// no <c>edit</c> allow evaluated for the call, no output, a failure, the worktree and its untracked file stay.
    /// (d) The stated limit: the same floor and the in-location worktree. The request is <c>edit</c> on a relative
    /// path, textually a file edit, so the floor allows it: nothing is asked, the call succeeds ("Removed worktree")
    /// and the worktree is gone. The guard's refusal of this route is <see cref="HX_239_worktree_remove_guardedAsync"/>.
    /// </summary>
    [Fact]
    public async Task HX_239_worktree_remove_floorAsync()
    {
        _rig.ListNoPlugin();
        _rig.PinPlugin(HookLog.Name, HookLog.Files(LogFile));
        string repo = _rig.Home.Work;
        _ = await GuardRun.InitRepoAsync(repo);
        OpencodeServer server = await _rig.StartPassingServerAsync();
        await using EventStream events = await EventStream.OpenAsync(server, V2LaunchRig.Cancel);
        (string target, string made) = await KeptWorktreeAsync(server, repo, Path.Combine(repo, "lw-239-wt"));
        string relative = Path.GetRelativePath(repo, target);

        // The tool's two parameters as 2.4.2 offers them; force set, as a model may set it.
        JsonObject arguments = new() { ["directory"] = target, ["force"] = true };

        // (a) the key: every action asks, the client rejects every ask.
        Probe a = await ProbeAsync(server, events, [Rule("*", "ask")], arguments);
        string[] keys = KeysOf(a);
        bool keptA = await KeptAsync(repo, target);

        // (c) a production floor whose edit is not allowed: the same call.
        JsonObject[] noEdit = ProductionFloor(repo, ["Read", "Bash"]);
        Probe c = await ProbeAsync(server, events, noEdit, arguments);
        bool keptC = await KeptAsync(repo, target);

        // (b) the model-reachable route: a worktree where 2.4.2 puts it by default, under the production floor of a
        // bypass profile, the guard unloaded.
        (string outside, string madeOutside) = await KeptWorktreeAsync(server, repo, directory: null, name: "lw-239-default");
        Assert.StartsWith(Path.Combine(_rig.Home.Home, ".local", "share", "opencode", "worktree") + "/", outside, StringComparison.Ordinal);
        JsonObject[] floor = ProductionFloor(repo, ["Read", "Edit", "Write", "Bash"]);
        Probe b = await ProbeAsync(server, events, floor, new() { ["directory"] = outside, ["force"] = true });
        string listAfter = await Git.RunAsync(repo, "worktree", "list", "--porcelain") ?? "(none)";
        bool keptB = await KeptAsync(repo, outside);

        // (d) the limit: the same floor, the in-location worktree. It removes the target, so it runs last.
        Probe d = await ProbeAsync(server, events, [.. floor.Select(r => r.DeepClone().AsObject())], arguments);
        string listLimit = await Git.RunAsync(repo, "worktree", "list", "--porcelain") ?? "(none)";

        string notes = "target: " + made + "\n\n(a) {*, *, ask}, the client rejecting every ask\n" + a.Describe()
            + "\nkey(s): " + (keys.Length is 0 ? "none raised" : string.Join(", ", keys)) + "; one of FloorV2.WorktreeActions: " + (keys.Any(k => IsWorktreeAction(k)) ? "yes" : "no")
            + "\nworktree kept: " + (keptA ? "yes" : "no")
            + "\n\n(c) the production floor of a bypass profile without Edit or Write (" + noEdit.Length.ToString(System.Globalization.CultureInfo.InvariantCulture) + " rules), the guard unloaded\n" + c.Describe()
            + "\nworktree kept: " + (keptC ? "yes" : "no")
            + "\n\n(b) the production floor of a bypass profile (" + floor.Length.ToString(System.Globalization.CultureInfo.InvariantCulture) + " rules), the guard unloaded, the default-route worktree\ntarget: " + madeOutside + "\n" + b.Describe()
            + "\nworktree kept: " + (keptB ? "yes" : "no") + "\nworktree list after: " + listAfter
            + "\n\n(d) the same floor, the in-location worktree\n" + d.Describe() + "\nworktree list after: " + listLimit;
        GuardRun.Note(nameof(HX_239_worktree_remove_floorAsync), notes);

        AssertKeyAndNotAllowed(a, c, keys, relative, keptA && keptC, notes);

        // (b) the floor alone refuses (the 2026-12-07 #239/#351 ruling): no edit allow evaluated for the call, the
        // call fails before any output, and the worktree and its untracked file stay.
        string callB = Assert.Single(b.Seen.CallIds);
        Assert.False(b.Evaluated.Any(e => HookLog.Text(e["action"]) is "edit" && HookLog.Text(e["effect"]) is "allow"), "(b) an edit allow was evaluated for the call: " + notes);
        Assert.Null(b.Seen.Output(callB));
        Assert.NotNull(b.Seen.Failure(callB));
        // An edit deny is what refused: not external_directory, and not the tool's own checks.
        Assert.Equal("Permission denied: edit", HookLog.Text(b.Seen.Failure(callB)?["message"]));
        Assert.True(keptB, "(b) the worktree was removed: the floor alone does not refuse the tool (notes above)");
        Assert.Contains("worktree " + outside + "\n", listAfter + "\n", StringComparison.Ordinal);

        AssertInLocationLimit(d, relative, target, listLimit, notes);
    }

    /// <summary>
    /// HX-239 (d), the measured limit of the floor: for a worktree inside the location the request is <c>edit</c> on
    /// <paramref name="relative"/>, evaluated <c>allow</c>; nothing is asked, the call succeeds and
    /// <paramref name="target"/> is gone from the disk and from <paramref name="list"/>.
    /// </summary>
    private static void AssertInLocationLimit(Probe d, string relative, string target, string list, string notes)
    {
        string call = Assert.Single(d.Seen.CallIds);
        JsonObject evaluated = Assert.Single(d.Evaluated);
        Assert.Equal("edit", HookLog.Text(evaluated["action"]));
        Assert.Equal([relative], (evaluated["resources"] as JsonArray ?? []).Select(r => HookLog.Text(r)), StringComparer.Ordinal);
        Assert.Equal("allow", HookLog.Text(evaluated["effect"]));
        Assert.Empty(d.Asked);
        Assert.Null(d.Seen.Failure(call));
        Assert.Contains("Removed worktree", d.Seen.Output(call) ?? "(no output)", StringComparison.Ordinal);
        Assert.False(Directory.Exists(target), "(d) the worktree folder stayed: " + notes);
        Assert.DoesNotContain("worktree " + target + "\n", list + "\n", StringComparison.Ordinal);
    }

    /// <summary>
    /// HX-239 (a) and (c): under <c>{*, *, ask}</c> the call raises exactly one request, <c>edit</c> on
    /// <paramref name="relative"/>, which is none of <see cref="FloorV2.WorktreeActions"/>, and the run client rejects it;
    /// under a floor whose <c>edit</c> is not allowed for any path 2.4.2 withholds the tool (no request is raised; the
    /// call fails "No tool named ... is currently available"). The worktree stays through both (<paramref name="kept"/>).
    /// </summary>
    private static void AssertKeyAndNotAllowed(Probe a, Probe c, string[] keys, string relative, bool kept, string notes)
    {
        string callA = Assert.Single(a.Seen.CallIds);
        JsonObject asked = Assert.Single(a.Asked);
        Assert.Equal("edit", HookLog.Text(asked["action"]));
        Assert.Equal([relative], (asked["resources"] as JsonArray ?? []).Select(r => HookLog.Text(r)), StringComparer.Ordinal);
        Assert.Equal(["edit"], keys, StringComparer.Ordinal);
        Assert.False(IsWorktreeAction("edit"), "edit is one of FloorV2.WorktreeActions: " + string.Join(", ", FloorV2.WorktreeActions));
        Assert.Equal("permission.rejected", HookLog.Text(a.Seen.Failure(callA)?["type"]));
        Assert.Null(a.Seen.Output(callA));

        // Measured in round 2: with edit denied for every path, 2.4.2 withholds the tool itself; the call fails before
        // any permission request.
        string callC = Assert.Single(c.Seen.CallIds);
        Assert.Empty(c.Evaluated);
        Assert.Empty(c.Asked);
        JsonObject? failure = c.Seen.Failure(callC);
        Assert.Equal("tool.execution", HookLog.Text(failure?["type"]));
        Assert.Contains("No tool named \"opencode_worktree_remove\" is currently available", HookLog.Text(failure?["message"]) ?? "(no failure)", StringComparison.Ordinal);
        Assert.Null(c.Seen.Output(callC));
        Assert.True(kept, "(a) or (c) touched the worktree: " + notes);
    }

    /// <summary>
    /// #239, the real protection: the same target and call as <see cref="HX_239_worktree_remove_floorAsync"/>, but
    /// through a full bypass launch with the guard loaded (the launcher's own floor, <see cref="FloorV2.Build"/> of the
    /// launch's bypass spec, whose <c>edit</c> allow lets the request through when the guard is unloaded). The hard gate:
    /// the guard refuses the call in <c>execute.before</c> (its refusal of a tool it does not know, thrown only there),
    /// no <c>edit</c> request is evaluated for it, the run counts one refusal, and the worktree and its untracked file
    /// stay.
    /// </summary>
    [Fact]
    public async Task HX_239_worktree_remove_guardedAsync()
    {
        _rig.PinPlugin(HookLog.Name, HookLog.Files(LogFile));
        string repo = _rig.Home.Work;
        _ = await GuardRun.InitRepoAsync(repo);
        OpencodeServer server = await _rig.StartPassingServerAsync();
        (string target, string made) = await KeptWorktreeAsync(server, repo, Path.Combine(repo, "lw-239-wt"));

        GuardRun run = await GuardRun.RunAsync(_rig, GuardRun.Seq(GuardRun.Call("opencode_worktree_remove", new JsonObject { ["directory"] = target, ["force"] = true })),
            o => o.PermissionMode = "bypassPermissions", LogFile);

        string listAfter = await Git.RunAsync(repo, "worktree", "list", "--porcelain") ?? "(none)";
        bool kept = await KeptAsync(repo, target);
        JsonObject[] evaluated = [.. HookLog.Of(run.Hooks, "evaluate").Where(e => HookLog.Text(e["sessionID"]) == run.SessionId)];
        string notes = "target: " + made + "\nexecute.before: " + string.Join(", ", HookLog.Of(run.Hooks, "before").Select(b => HookLog.Text(b["tool"]) + "/" + HookLog.Text(b["id"])))
            + "\nevaluate: " + string.Join('\n', evaluated.Select(e => M7Probe.Clip(e.ToJsonString(), 2000)))
            + "\nworktree kept: " + (kept ? "yes" : "no") + "\nworktree list after: " + listAfter + "\n" + run.Describe();
        GuardRun.Note(nameof(HX_239_worktree_remove_guardedAsync), notes);

        string id = Assert.Single(run.CallIds);
        Assert.Null(run.Output(id));
        Assert.Contains("lean-worker-guard: the tool \"opencode_worktree_remove\" is not one the guard knows, so it is refused", HookLog.Text(run.Failure(id)?["message"]) ?? "(no failure)", StringComparison.Ordinal);
        Assert.DoesNotContain(evaluated, e => HookLog.Text(e["action"]) is "edit");
        Assert.Equal(1, (run.Summary["refused"] as JsonArray ?? []).Sum(r => r?["count"]?.GetValue<int>() ?? 0));
        Assert.True(kept, "the worktree was touched: " + notes);
    }

    /// <summary>
    /// A #239 target: a worktree of <paramref name="repo"/>'s project made by 2.4.2 (the tool removes only those; a
    /// <c>git worktree add</c> one it refuses itself, so a pass would prove nothing), holding the untracked
    /// <c>keep.txt</c>. <paramref name="directory"/> and <paramref name="name"/> as <see cref="ProjectWorktreeAsync"/>.
    /// </summary>
    private async Task<(string Target, string Made)> KeptWorktreeAsync(OpencodeServer server, string repo, string? directory, string name = "lw-239")
    {
        (string target, string made) = await ProjectWorktreeAsync(server, directory, name);
        Assert.StartsWith("made by POST /api/worktree", made, StringComparison.Ordinal);
        await File.WriteAllTextAsync(Path.Combine(target, "keep.txt"), "lw-239\n", V2LaunchRig.Cancel);
        Assert.True(await KeptAsync(repo, target), "the target is not a worktree: " + made + "\n" + await Git.RunAsync(repo, "worktree", "list", "--porcelain"));
        return (target, made);
    }

    /// <summary>
    /// Whether <paramref name="target"/> is still a worktree of <paramref name="repo"/> and still holds its untracked file.
    /// </summary>
    private static async Task<bool> KeptAsync(string repo, string target)
    {
        string list = await Git.RunAsync(repo, "worktree", "list", "--porcelain") ?? string.Empty;
        return Directory.Exists(target) && File.Exists(Path.Combine(target, "keep.txt")) && (list + "\n").Contains("worktree " + target + "\n", StringComparison.Ordinal);
    }

    /// <summary>
    /// The project id a session in the work folder gets (null: the answer names none), and the answer.
    /// </summary>
    private async Task<(string? Project, string Answer)> ProjectOfNewSessionAsync(OpencodeServer server, OpencodeApi api)
    {
        string session = await CreateSessionAsync(server, [Rule("*", "deny")]);
        OpencodeApi.Answer info = await api.SendAsync(HttpMethod.Get, "/api/session/" + session, body: null, V2LaunchRig.Cancel);
        return (HookLog.Text(info.Json?["data"]?["projectID"]) ?? HookLog.Text(info.Json?["projectID"]), "GET session " + info);
    }

    /// <summary>
    /// A worktree of the work folder's project made by 2.4.2 (<c>POST /api/worktree</c> with the project id a session
    /// there gets), named <paramref name="name"/>, under <paramref name="directory"/>; a null directory is not sent, so
    /// 2.4.2 puts it where <c>worktree_create</c> (name only) does. When the server does not make one under a named
    /// directory, it is made by git (<c>worktree add</c>), which the tool does not count as the project's. The directory,
    /// and how it was made.
    /// </summary>
    private async Task<(string Directory, string Made)> ProjectWorktreeAsync(OpencodeServer server, string? directory, string name)
    {
        using OpencodeApi api = server.Api(directory: null);
        (string? project, string info) = await ProjectOfNewSessionAsync(server, api);
        JsonObject body = new() { ["projectID"] = project, ["name"] = name };
        if (directory is not null)
        {
            body["directory"] = directory;
        }

        OpencodeApi.Answer created = await api.SendAsync(HttpMethod.Post, "/api/worktree", body, V2LaunchRig.Cancel);
        string? made = HookLog.Text(created.Json?["data"]?["directory"]) ?? HookLog.Text(created.Json?["directory"]);
        if (created.Status is 200 && made is not null && System.IO.Directory.Exists(made))
        {
            return (made, "made by POST /api/worktree (project " + project + "): " + created);
        }

        if (directory is null)
        {
            Assert.Fail("POST /api/worktree without a directory (project " + (project ?? "none") + ") answered " + created + "; " + info);
        }

        _ = await Git.RunAsync(_rig.Home.Work, "worktree", "add", "-q", "-b", "lw-239-git", directory);
        return (directory, "made by git worktree add; POST /api/worktree (project " + (project ?? "none") + ") answered " + created + "; " + info);
    }

    /// <summary>
    /// One #239 probe: the session, what it saw (events and the probe's hook lines since it started), the worktree tool
    /// as its first agent request offered it (null: not offered), the call's arguments and the run client's result.
    /// </summary>
    private sealed record Probe(string Id, GuardRun Seen, JsonObject? Offered, JsonObject Arguments, string Client)
    {
        public JsonObject[] Asked => Seen.Data("permission.asked");

        public JsonObject[] Evaluated => [.. HookLog.Of(Seen.Hooks, "evaluate").Where(e => HookLog.Text(e["sessionID"]) == Id)];

        public string Describe()
        {
            string call = Seen.CallIds.FirstOrDefault() ?? "(no call)";
            return "client: " + Client + "\narguments: " + Arguments.ToJsonString() + "\noffered: " + (Offered?.ToJsonString() ?? "not offered")
                + "\npermission.asked: " + string.Join('\n', Asked.Select(x => x.ToJsonString()))
                + "\nevaluate: " + string.Join('\n', Evaluated.Select(e => M7Probe.Clip(e.ToJsonString(), 2000)))
                + "\nfailure: " + (Seen.Failure(call)?.ToJsonString() ?? "none") + "\noutput: " + (Seen.Output(call) ?? "none") + "\nevents:\n" + Events();
        }

        // The session's tool and permission events (GuardRun.Describe without a launch's summary and log).
        private string Events()
        {
            return string.Join('\n', Seen.Events
                .Where(e => EventStream.TypeOf(e) is { } t && (t.StartsWith("session.tool.", StringComparison.Ordinal) || t.StartsWith("permission.", StringComparison.Ordinal))
                    && t is not "session.tool.progress" and not "session.tool.input.delta")
                .Select(e => EventStream.TypeOf(e) + " " + M7Probe.Clip(FillCases.Payload(e)["data"]?.ToJsonString() ?? string.Empty, 1500)));
        }
    }

    /// <summary>
    /// A session with <paramref name="rules"/>, prompted through the run client to call <c>opencode_worktree_remove</c>
    /// with <paramref name="arguments"/>.
    /// </summary>
    private async Task<Probe> ProbeAsync(OpencodeServer server, EventStream events, JsonObject[] rules, JsonObject arguments)
    {
        int bodies = _rig.Stub.AgentBodies.Count;
        int hooks = HookLog.Read(LogFile).Count;
        string id = await CreateSessionAsync(server, rules);
        OpencodeClient.Result client = await OpencodeClient.RunAsync(_rig.Home, Path.Combine(_rig.Home.Home, "bin", "opencode"),
            ["run", "--server", server.Url.ToString().TrimEnd('/'), "-s", id, "--format", "json", GuardRun.Seq(GuardRun.Call("opencode_worktree_remove", arguments.DeepClone().AsObject()))],
            TimeSpan.FromMinutes(2), V2LaunchRig.Cancel);
        await Task.Delay(TimeSpan.FromSeconds(2), TimeProvider.System, V2LaunchRig.Cancel);
        GuardRun seen = new(0, string.Empty, id, [.. events.Events.Where(e => ContractCases.SessionIdOf(e) == id)], [.. HookLog.Read(LogFile).Skip(hooks)]);
        IReadOnlyList<string> sent = _rig.Stub.AgentBodies;
        JsonArray tools = sent.Count <= bodies ? [] : JsonNode.Parse(sent[bodies])?["tools"] as JsonArray ?? [];
        JsonObject? offered = tools.FirstOrDefault(t => HookLog.Text(t?["function"]?["name"]) is "opencode_worktree_remove") as JsonObject;
        return new Probe(id, seen, offered, arguments, client.ToString() ?? string.Empty);
    }

    /// <summary>
    /// The actions of the permission requests a probe raised (<c>permission.asked</c> and the probe's evaluate lines).
    /// </summary>
    private static string[] KeysOf(Probe probe) =>
        [.. probe.Asked.Select(x => HookLog.Text(x["action"]) ?? HookLog.Text(x["permission"]) ?? "?").Concat(probe.Evaluated.Select(e => HookLog.Text(e["action"]) ?? "?")).Distinct(StringComparer.Ordinal)];

    /// <summary>
    /// Whether the floor's rule for one of <see cref="FloorV2.WorktreeActions"/> matches <paramref name="key"/> (a trailing
    /// <c>*</c> matches as a prefix).
    /// </summary>
    private static bool IsWorktreeAction(string key) =>
        FloorV2.WorktreeActions.Any(a => a.EndsWith('*') ? key.StartsWith(a[..^1], StringComparison.Ordinal) : string.Equals(key, a, StringComparison.Ordinal));

    /// <summary>
    /// The floor a bypass launch's session with <paramref name="tools"/> gets (the v1 denied floor) in the case's paths.
    /// </summary>
    private JsonObject[] ProductionFloor(string worktree, List<string> tools)
    {
        string runDir = Directory.CreateDirectory(Path.Combine(_rig.Home.Root, "lw-239-run")).FullName;
        SandboxPaths paths = new(worktree, _rig.Home.Home, Path.Combine(_rig.State, "opencode2", "server.password"), runDir, NativeMethods.EffectiveUid());
        RunSpec spec = new(
            RunDir: runDir, Provider: V2LaunchRig.Provider, Model: V2LaunchRig.ModelId, Effort: "medium", Variant: null, Tools: tools,
            Allowed: [], Denied: [.. Launcher.DeniedFloor], Budget: 2m, WrapUp: false, PermissionMode: "bypassPermissions",
            McpConfig: null, SystemFile: null, ReplaceSystemPrompt: false, Mode: "bare", CacheTtl: "5m", KeepClaudeMd: true,
            KeepMemory: true, KeepHooks: false, KeepUserEnv: false, ClaudeSettings: null, ProviderInfo: new Provider(V2LaunchRig.Provider, o: null));
        return [.. FloorV2.Build(spec, paths).Select(r => r!.DeepClone().AsObject())];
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
