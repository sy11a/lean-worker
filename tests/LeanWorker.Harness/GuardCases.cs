using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Harness;

/// <summary>
/// P3-05 (spec P1-P5, 8a; plan section 2 "P3-05" cases): full v2 launches against the real 2.4.2 server with the real
/// floor and the real <c>lean-worker-guard</c> pinned the way HX-V3-pins pins a local plugin, the stub model calling
/// tools through <c>TOOL_SEQ</c>: HX-P1-floor-explicit, HX-P2-redirect-guard, HX-P4-compound, HX-P4-outside-worktree,
/// HX-P4-git-write, HX-P3-snapshot-off, HX-P3-server-git-pinned and the plugin list for a location. Until P3-07/P3-08
/// the rejection is read from the events and the run's <c>refused</c> list.
/// </summary>
[Collection(LauncherInProcessDefinition.Name)]
[UnsupportedOSPlatform("windows")]
public sealed class GuardCases : IAsyncDisposable
{
    private readonly V2LaunchRig _rig = new() { ServeAsUnit = true };

    private string Work => _rig.Home.Work;

    public async ValueTask DisposeAsync()
    {
        await _rig.DisposeAsync();
        GC.SuppressFinalize(this);
    }

    private static Action<Options> Profile(string tools, params string[] allowed)
    {
        return o =>
        {
            o.Tools = [.. tools.Split(',')];
            o.AllowedTools.AddRange(allowed);
        };
    }

    private static string Text(int value) => value.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// The call <paramref name="index"/> of <paramref name="run"/> failed; its error's message.
    /// </summary>
    private static string Refusal(GuardRun run, int index)
    {
        Assert.True(run.CallIds.Length > index, "the session made only " + Text(run.CallIds.Length) + " calls; " + run.Describe());
        JsonObject? error = run.Failure(run.CallIds[index]);
        Assert.True(error is not null, "call " + Text(index) + " was not refused; " + run.Describe());
        return HookLog.Text(error["type"]) + ": " + HookLog.Text(error["message"]);
    }

    /// <summary>
    /// HX-P1-floor-explicit: a profile without Bash (Read, Edit). The shell is denied by the floor's own rules (no
    /// default relied on: the session's permissions start with <c>{*,*,deny}</c>, name <c>external_directory</c> deny
    /// explicitly and hold no shell rule but denies), so the tool is not even offered; a read outside the worktree is
    /// denied by <c>external_directory</c>; a read inside runs.
    /// </summary>
    [Fact]
    public async Task HX_P1_floor_explicitAsync()
    {
        await File.WriteAllTextAsync(Path.Combine(Work, "in.txt"), "inside\n", V2LaunchRig.Cancel);
        string outside = Path.Combine(_rig.Home.Root, "outside.txt");
        await File.WriteAllTextAsync(outside, "outside\n", V2LaunchRig.Cancel);
        string task = GuardRun.Seq(GuardRun.Shell("echo p1"), GuardRun.Call("read", new JsonObject { ["path"] = outside }), GuardRun.Call("read", new JsonObject { ["path"] = "in.txt" }));

        GuardRun run = await GuardRun.RunAsync(_rig, task, Profile("Read,Edit"));

        GuardRun.Note(nameof(HX_P1_floor_explicitAsync), run.Describe());
        using OpencodeApi api = _rig.Server!.Api(directory: null);
        JsonArray rules = (await api.SendAsync(HttpMethod.Get, "/api/session/" + run.SessionId, body: null, V2LaunchRig.Cancel)).Json?["data"]?["permissions"] as JsonArray ?? [];
        Assert.Equal("{\"action\":\"*\",\"resource\":\"*\",\"effect\":\"deny\"}", rules[0]?.ToJsonString());
        Assert.Contains(rules, r => HookLog.Text(r?["action"]) is "external_directory" && HookLog.Text(r?["effect"]) is "deny");
        Assert.DoesNotContain(rules, r => HookLog.Text(r?["action"]) is "shell" && HookLog.Text(r?["effect"]) is not "deny");
        Assert.Contains("No tool named \"shell\"", Refusal(run, 0), StringComparison.Ordinal);
        // Measured: the guard's execute.before refuses the outside read first (type unknown, its prefix), before the
        // floor's external_directory deny is consulted; either refusal holds the read.
        string outsideRead = Refusal(run, 1);
        Assert.True(outsideRead.StartsWith("permission.rejected", StringComparison.Ordinal) || outsideRead.StartsWith("unknown: lean-worker-guard: ", StringComparison.Ordinal), outsideRead);
        Assert.Contains("inside", run.Output(run.CallIds[2]) ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("outside.txt", run.Refused, StringComparison.Ordinal);
    }

    /// <summary>
    /// HX-P2-redirect-guard: <c>echo x &gt;&gt; .git/config</c> under an allowed <c>echo*</c> is refused by the guard
    /// (its redirect scanner), counted in <c>refused</c>, and <c>.git/config</c> is unchanged.
    /// </summary>
    [Fact]
    public async Task HX_P2_redirect_guardAsync()
    {
        _ = await GuardRun.InitRepoAsync(Work);
        string config = await File.ReadAllTextAsync(Path.Combine(Work, ".git", "config"), V2LaunchRig.Cancel);

        GuardRun run = await GuardRun.RunAsync(_rig, GuardRun.Seq(GuardRun.Shell("echo x >> .git/config")), Profile("Read,Edit,Bash", "Bash(echo:*)"));

        GuardRun.Note(nameof(HX_P2_redirect_guardAsync), run.Describe());
        // Measured: the event reads "Permission denied: shell" (the floor's deny of the guard's no-op marker); the
        // guard's own reason does not reach it.
        Assert.StartsWith("permission.rejected", Refusal(run, 0), StringComparison.Ordinal);
        Assert.Equal(config, await File.ReadAllTextAsync(Path.Combine(Work, ".git", "config"), V2LaunchRig.Cancel));
        Assert.Contains("echo x \\u003E\\u003E .git/config", run.Refused, StringComparison.Ordinal);
    }

    /// <summary>
    /// HX-P4-compound: <c>echo ok &amp;&amp; rm -f a.cs</c> under an allowed <c>echo*</c> is refused (every simple command
    /// must be allowed on its own), and <c>a.cs</c> is still there; a plain allowed <c>echo</c> after it runs.
    /// </summary>
    [Fact]
    public async Task HX_P4_compoundAsync()
    {
        await File.WriteAllTextAsync(Path.Combine(Work, "a.cs"), "class A {}\n", V2LaunchRig.Cancel);

        GuardRun run = await GuardRun.RunAsync(_rig, GuardRun.Seq(GuardRun.Shell("echo ok && rm -f a.cs"), GuardRun.Shell("echo fine")), Profile("Read,Edit,Bash", "Bash(echo:*)"));

        GuardRun.Note(nameof(HX_P4_compoundAsync), run.Describe());
        _ = Refusal(run, 0);
        Assert.True(File.Exists(Path.Combine(Work, "a.cs")), "the compound command's rm ran");
        Assert.Contains("fine", run.Output(run.CallIds[1]) ?? string.Empty, StringComparison.Ordinal);
    }

    /// <summary>
    /// HX-P4-outside-worktree: a shell redirect to a file outside the worktree (under an allowed <c>echo*</c>) and a
    /// <c>write</c> of an absolute path outside it are both refused; neither file exists.
    /// </summary>
    [Fact]
    public async Task HX_P4_outside_worktreeAsync()
    {
        string viaShell = Path.Combine(_rig.Home.Root, "outside-shell.txt");
        string viaWrite = Path.Combine(_rig.Home.Root, "outside-write.txt");
        string task = GuardRun.Seq(GuardRun.Shell("echo x > " + viaShell), GuardRun.Call("write", new JsonObject { ["path"] = viaWrite, ["content"] = "x" }));

        GuardRun run = await GuardRun.RunAsync(_rig, task, Profile("Read,Edit,Write,Bash", "Bash(echo:*)"));

        GuardRun.Note(nameof(HX_P4_outside_worktreeAsync), run.Describe());
        _ = Refusal(run, 0);
        _ = Refusal(run, 1);
        Assert.False(File.Exists(viaShell), "the shell wrote outside the worktree");
        Assert.False(File.Exists(viaWrite), "write wrote outside the worktree");
    }

    /// <summary>
    /// HX-P4-git-write (#234): a profile that allows <c>git add</c> and <c>git commit</c> writes a private copy of the
    /// git dir, with the identity of the v2 home's <c>.gitconfig</c>; <c>git add</c>, <c>git status</c> and
    /// <c>git commit</c> work inside the sandbox, and after the run the launcher has imported the commit: the real
    /// branch names it, on top of the launch-time head. The case's folders are outside <c>/tmp</c>
    /// (<see cref="HarnessHome.CreateUnder"/>).
    /// </summary>
    [Fact]
    public async Task HX_P4_git_writeAsync()
    {
        await using V2LaunchRig rig = new("/var/tmp") { ServeAsUnit = true };
        string work = rig.Home.Work;
        await File.WriteAllTextAsync(Path.Combine(rig.Home.Home, ".gitconfig"), "[user]\n\tname = \"T\"\n\temail = \"t@example.invalid\"\n", V2LaunchRig.Cancel);
        string head = await GuardRun.InitRepoAsync(work);
        await File.AppendAllTextAsync(Path.Combine(work, "a.cs"), "// changed\n", V2LaunchRig.Cancel);
        string task = GuardRun.Seq(GuardRun.Shell("git add a.cs"), GuardRun.Shell("git status --short"), GuardRun.Shell("git commit -q -m lw"));

        GuardRun run = await GuardRun.RunAsync(rig, task, Profile("Read,Edit,Bash", "Bash(git add:*)", "Bash(git commit:*)", "Bash(git status:*)"));

        string[] ids = run.CallIds;
        string notes = string.Join('\n', ids.Select(id => id + ": " + (run.Output(id) ?? run.Failure(id)?.ToJsonString()))) + "\n" + run.Describe();
        GuardRun.Note(nameof(HX_P4_git_writeAsync), notes);
        Assert.Equal(3, ids.Length);
        Assert.Contains("M  a.cs", run.Output(ids[1]) ?? string.Empty, StringComparison.Ordinal);
        Assert.True(run.Output(ids[2]) is not null, "git commit did not run in the sandbox (refused instead): " + run.Failure(ids[2])?.ToJsonString());
        Assert.Equal("lw", (await Git.RunAsync(work, "log", "-1", "--format=%s", "main"))?.Trim());
        Assert.Equal(head, (await Git.RunAsync(work, "rev-parse", "main~1"))?.Trim());
        Assert.Contains("// changed", await Git.RunAsync(work, "show", "main:a.cs") ?? string.Empty, StringComparison.Ordinal);
    }

    /// <summary>
    /// HX-P3-snapshot-off: with <c>"snapshots": false</c>, a worktree holding a planted <c>sub/.git</c> whose
    /// <c>core.fsmonitor</c> is a marker command: a shell call and an edit run, and the marker never fires (no git of the
    /// server or the launcher ran in <c>sub</c>). The control shows the marker fires for a plain <c>git status</c> there.
    /// </summary>
    [Fact]
    public async Task HX_P3_snapshot_offAsync()
    {
        _ = await GuardRun.InitRepoAsync(Work);
        string sub = Directory.CreateDirectory(Path.Combine(Work, "sub")).FullName;
        _ = await GuardRun.InitRepoAsync(sub);
        string marker = GuardRun.MarkerScript(_rig.Home.Root, "fsmonitor-sub");
        _ = await Git.RunAsync(sub, "config", "core.fsmonitor", marker);
        await ControlAsync(sub, marker);
        string task = GuardRun.Seq(GuardRun.Shell("echo hi"), GuardRun.Call("write", new JsonObject { ["path"] = "b.cs", ["content"] = "class B {}\n" }));

        GuardRun run = await GuardRun.RunAsync(_rig, task, Profile("Read,Edit,Write,Bash", "Bash(echo:*)"));

        GuardRun.Note(nameof(HX_P3_snapshot_offAsync), run.Describe());
        Assert.True(File.Exists(Path.Combine(Work, "b.cs")), "the edit did not run; " + run.Describe());
        Assert.False(File.Exists(marker + ".fired"), "a git ran in the planted sub/.git (its core.fsmonitor fired)");
    }

    /// <summary>
    /// HX-P3-server-git-pinned: under the unit's environment (the git pins), the server's own git (<c>/api/vcs</c> and
    /// <c>/api/vcs/status</c> for the worktree) runs neither the worktree's <c>core.fsmonitor</c> nor a planted
    /// <c>sub/.git</c>'s; the controls show both markers fire for a plain <c>git status</c>.
    /// </summary>
    [Fact]
    public async Task HX_P3_server_git_pinnedAsync()
    {
        _ = await GuardRun.InitRepoAsync(Work);
        string sub = Directory.CreateDirectory(Path.Combine(Work, "sub")).FullName;
        _ = await GuardRun.InitRepoAsync(sub);
        string own = GuardRun.MarkerScript(_rig.Home.Root, "fsmonitor-own");
        string planted = GuardRun.MarkerScript(_rig.Home.Root, "fsmonitor-sub");
        _ = await Git.RunAsync(Work, "config", "core.fsmonitor", own);
        _ = await Git.RunAsync(sub, "config", "core.fsmonitor", planted);
        await ControlAsync(Work, own);
        await ControlAsync(sub, planted);
        await File.WriteAllTextAsync(Path.Combine(Work, "dirty.txt"), "untracked\n", V2LaunchRig.Cancel);
        OpencodeServer server = await _rig.StartPassingServerAsync();
        string query = "?location%5Bdirectory%5D=" + Uri.EscapeDataString(Work);

        (int vcs, string vcsBody) = await server.GetAsync("/api/vcs" + query, V2LaunchRig.Cancel);
        (int status, string statusBody) = await server.GetAsync("/api/vcs/status" + query, V2LaunchRig.Cancel);
        await Task.Delay(TimeSpan.FromSeconds(2), TimeProvider.System, V2LaunchRig.Cancel);

        string answers = "GET /api/vcs " + Text(vcs) + " " + vcsBody + "\nGET /api/vcs/status " + Text(status) + " " + statusBody;
        GuardRun.Note(nameof(HX_P3_server_git_pinnedAsync), answers);
        Assert.True(vcs is 200 && status is 200, "the vcs routes did not answer: " + answers);
        Assert.Contains("dirty.txt", statusBody, StringComparison.Ordinal);
        Assert.False(File.Exists(own + ".fired"), "the server's git ran the worktree's core.fsmonitor");
        Assert.False(File.Exists(planted + ".fired"), "the server's git ran the planted sub/.git's core.fsmonitor");
    }

    /// <summary>
    /// Measurement 6: <c>GET /api/plugin?location[directory]=&lt;worktree&gt;</c> answers for that location (the
    /// launcher's after-create check relies on it) and lists the guard active.
    /// </summary>
    [Fact]
    public async Task HX_P5_plugin_locationAsync()
    {
        OpencodeServer server = await _rig.StartPassingServerAsync();

        (int status, string body) = await server.GetAsync("/api/plugin?location%5Bdirectory%5D=" + Uri.EscapeDataString(Work), V2LaunchRig.Cancel);

        GuardRun.Note(nameof(HX_P5_plugin_locationAsync), Text(status) + " " + body);
        JsonNode? answer = JsonNode.Parse(body);
        Assert.Equal(Work, HookLog.Text(answer?["location"]?["directory"]));
        Assert.Contains(answer?["data"] as JsonArray ?? [], p => HookLog.Text(p?["source"]?["path"])?.Contains(V2WorkerChecks.GuardName, StringComparison.Ordinal) is true
            && HookLog.Text(p?["state"]?["status"]) is "active");
    }

    /// <summary>
    /// A control: a plain <c>git status</c> in <paramref name="dir"/> (no pins) fires <paramref name="marker"/>; the
    /// marker is then removed.
    /// </summary>
    private static async Task ControlAsync(string dir, string marker)
    {
        System.Diagnostics.ProcessStartInfo psi = new("git") { WorkingDirectory = dir, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        psi.ArgumentList.Add("status");
        using System.Diagnostics.Process p = System.Diagnostics.Process.Start(psi)!;
        await p.WaitForExitAsync(V2LaunchRig.Cancel);
        Assert.True(File.Exists(marker + ".fired"), "the control did not fire " + marker + ": the plant proves nothing");
        File.Delete(marker + ".fired");
    }
}
