using System.Globalization;
using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Harness;

/// <summary>
/// P3-08 (spec W2, W3, plan G12, G16): full v2 launches against the real 2.4.2 server, the real floor and the real
/// <c>lean-worker-guard</c>, the stub model calling tools through <c>TOOL_SEQ</c>/<c>NEXT_SEQ</c>.
/// HX-W2-budget-cap: the first step reaches the budget; the launcher blocks the session (metadata, then permissions),
/// steers it once; every tool after that is refused but the write of <c>&lt;runDir&gt;/report.md</c>, which must pass
/// (deviation 4 of the P3-08 report: the lock's <c>external_directory</c> allow and the guard's acceptance of it,
/// measured here); the run ends <c>budget-exceeded</c> with the worker's report.
/// HX-W3-permission-denied: a refused shell call makes the run <c>permission-denied</c>; with a passing gate and a report
/// whose <c>## Refused actions</c> names it, <c>success</c>; with a section missing the action, <c>permission-denied</c>.
/// </summary>
[Collection(LauncherInProcessDefinition.Name)]
[UnsupportedOSPlatform("windows")]
public sealed class FinalTurnCases : IAsyncDisposable
{
    private const string ReportText = "HX REPORT: the budget ran out; HANDOFF.";

    private readonly V2LaunchRig _rig = new() { ServeAsUnit = true };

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

    private static string Text(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static string Answer(string text) => "ANSWER=" + JsonValue.Create(text).ToJsonString();

    /// <summary>
    /// <paramref name="call"/> with its own id: the stub numbers the calls of each turn from <c>call_seq_1_1</c>, and the
    /// guard refuses an id the session used before, so the steered turn's calls need ids of their own.
    /// </summary>
    private static JsonObject WithId(JsonObject call, string id)
    {
        call["id"] = id;
        return call;
    }

    private static JsonObject WriteReport() => GuardRun.Call("write", new JsonObject { ["path"] = "{REPORT_PATH}", ["content"] = ReportText + "\n" });

    /// <summary>
    /// HX-W2-budget-cap. The first step (20,000 prompt tokens, $0.01 at the stub's price) reaches the $0.005 budget; each
    /// model call of the turn takes 3 s (<c>SLOW</c>), so the lock lands before the next tool call runs. Whether the
    /// steer reaches the model before the second step or a later one, the turn then calls the shell (refused) and writes
    /// the report (<c>NEXT_SEQ</c> after the steer, the rest of <c>TOOL_SEQ</c> before it).
    /// </summary>
    [Fact]
    public async Task HX_W2_budget_capAsync()
    {
        string task = GuardRun.Seq(GuardRun.Shell("echo one"), GuardRun.Shell("echo two"), WriteReport())
                      + " NEXT_SEQ=" + new JsonArray(WithId(GuardRun.Shell("echo three"), "call_next_1"), WithId(WriteReport(), "call_next_2")).ToJsonString()
                      + " PROMPT_TOKENS=20000 SLOW=3 work until the budget runs out";

        GuardRun run = await GuardRun.RunAsync(_rig, task, o =>
        {
            Profile("Read,Edit,Write,Bash", "Bash(echo:*)")(o);
            o.MaxBudgetUsd = 0.005m;
        });

        string why = run.Describe();
        GuardRun.Note(nameof(HX_W2_budget_capAsync), why);
        Assert.True(run.Status is "budget-exceeded", why);
        Assert.True(run.Code is 1, why);

        // The session was blocked and locked: metadata.blocked, then the floor, {*,*,deny} and the report allows.
        using OpencodeApi api = _rig.Server!.Api(directory: null);
        JsonObject session = (await api.SendAsync(HttpMethod.Get, "/api/session/" + run.SessionId, body: null, V2LaunchRig.Cancel)).Json?["data"] as JsonObject ?? [];
        Assert.Equal("budget", HookLog.Text(session["metadata"]?["blocked"]));
        JsonArray rules = session["permissions"] as JsonArray ?? [];
        int denyAll = rules.Select(r => r?.ToJsonString()).ToList().LastIndexOf("{\"action\":\"*\",\"resource\":\"*\",\"effect\":\"deny\"}");
        Assert.True(denyAll > 0, "no deny-all after the floor: " + rules.ToJsonString());
        Assert.All(rules.Skip(denyAll + 1), r => Assert.Equal("allow", HookLog.Text(r?["effect"])));

        // One steer: the model saw the steer's text once in its last conversation.
        string last = _rig.Stub.AgentBodies[^1];
        int steers = CountOf(last, "The dollar budget of this run is spent.");
        Assert.True(steers is 1, "the steer is in the last model call " + Text(steers) + " times; " + why);
        Assert.Contains("one steer sent", V2LaunchRig.LauncherLog(run.RunDir), StringComparison.Ordinal);

        // After the cap every shell call is refused; the report write passes (deviation 4: measured here).
        string[] ids = run.CallIds;
        string[] names = [.. run.Called.Select(c => ToolOf(c))];
        int write = Array.LastIndexOf(names, "write");
        Assert.True(write > 0, "no write call; " + why);
        Assert.True(run.Failure(ids[write]) is null, "the report write was refused: " + run.Failure(ids[write])?.ToJsonString() + "; " + why);
        int[] shellsAfterFirst = [.. Enumerable.Range(1, ids.Length - 1).Where(i => names[i] is "shell")];
        Assert.NotEmpty(shellsAfterFirst);
        Assert.All(shellsAfterFirst, i => Assert.True(run.Failure(ids[i]) is not null, "shell call " + Text(i) + " after the cap ran; " + why));

        // The report is the worker's own report.md, with the launcher's evidence after it.
        string report = await File.ReadAllTextAsync(Path.Combine(run.RunDir, "report.md"), V2LaunchRig.Cancel);
        Assert.StartsWith(ReportText, report, StringComparison.Ordinal);
        // The notes' string elements, not their JSON text (which escapes the apostrophe as ').
        string?[] notes = [.. (run.Summary["notes"] as JsonArray ?? []).Select(n => HookLog.Text(n))];
        Assert.True(notes.Contains("the report is the worker's own report.md (W2)", StringComparer.Ordinal), "no W2 report note in the notes " + run.Summary["notes"]?.ToJsonString() + "; " + why);
        await _rig.FinishAsync();
    }

    /// <summary>
    /// The line of the shipped guard that reads the blocked mode (W2's metadata.blocked, W1's wrapup.json marker).
    /// </summary>
    private const string BlockedLine = "const blocked = (meta.blocked !== undefined && meta.blocked !== null && meta.blocked !== false) || wrapUpMarked(meta.runDir)";

    /// <summary>
    /// #252: a harness-only copy of the shipped guard whose blocked mode is out of play (a session is never blocked);
    /// everything else as shipped. Fails when the shipped guard no longer has <see cref="BlockedLine"/> exactly once.
    /// </summary>
    private static List<PluginFile> UnblockedGuardFiles()
    {
        List<PluginFile> files = [];
        foreach (PluginFile file in V2GuardSetup.GuardFiles())
        {
            if (file.RelativePath is not "index.ts")
            {
                files.Add(file);
                continue;
            }

            string text = System.Text.Encoding.UTF8.GetString(file.Content);
            int at = text.IndexOf(BlockedLine, StringComparison.Ordinal);
            Assert.True(at >= 0 && text.IndexOf(BlockedLine, at + 1, StringComparison.Ordinal) < 0, "the guard's blocked line is not there exactly once");
            files.Add(new PluginFile(file.RelativePath, System.Text.Encoding.UTF8.GetBytes(text.Replace(BlockedLine, "const blocked = false", StringComparison.Ordinal))));
        }

        Assert.Contains(files, f => f.RelativePath is "index.ts");
        return files;
    }

    /// <summary>
    /// #252, HX-W2-lock-alone: the permissions lock holds on its own. The guard is the harness copy without its blocked
    /// mode (<see cref="UnblockedGuardFiles"/>); the floor allows <c>echo</c> (the first call, before the cap, runs). As
    /// in <see cref="HX_W2_budget_capAsync"/> the first step reaches the budget; every shell call after it is refused all
    /// the same, by the server (permission.rejected or "No tool named", HX-M7 a/b), never by the guard's blocked mode,
    /// and the refusals are counted in summary.json.
    /// </summary>
    [Fact]
    public async Task HX_W2_lock_aloneAsync()
    {
        _rig.ListNoPlugin();
        _rig.PinPlugin(V2WorkerChecks.GuardName, UnblockedGuardFiles());
        string task = GuardRun.Seq(GuardRun.Shell("echo one"), GuardRun.Shell("echo two"), WriteReport())
                      + " NEXT_SEQ=" + new JsonArray(WithId(GuardRun.Shell("echo three"), "call_next_1"), WithId(WriteReport(), "call_next_2")).ToJsonString()
                      + " PROMPT_TOKENS=20000 SLOW=3 work until the budget runs out";

        GuardRun run = await GuardRun.RunAsync(_rig, task, o =>
        {
            Profile("Read,Edit,Write,Bash", "Bash(echo:*)")(o);
            o.MaxBudgetUsd = 0.005m;
        });

        string why = run.Describe();
        GuardRun.Note(nameof(HX_W2_lock_aloneAsync), why);
        Assert.True(run.Status is "budget-exceeded", why);

        // The floor allows echo: the first call, before the cap, ran.
        string[] ids = run.CallIds;
        string[] names = [.. run.Called.Select(c => ToolOf(c))];
        Assert.True(ids.Length > 0 && names[0] is "shell" && run.Failure(ids[0]) is null, "the first echo did not run; " + why);

        // No failure is the guard's blocked mode: it is out of play.
        JsonObject[] failed = run.Data("session.tool.failed");
        Assert.DoesNotContain(failed, f => HookLog.Text(f["error"]?["message"])?.Contains("the run is blocked", StringComparison.Ordinal) is true);

        // Every shell call after the first is refused, and there is at least one: a called shell with a failure, or a
        // call of a tool the lock removed ("No tool named", which may carry no session.tool.called).
        int[] shellsAfterFirst = [.. Enumerable.Range(1, ids.Length - 1).Where(i => names[i] is "shell")];
        Assert.All(shellsAfterFirst, i => Assert.True(run.Failure(ids[i]) is not null, "shell call " + Text(i) + " after the cap ran; " + why));
        int removed = failed.Count(f => HookLog.Text(f["error"]?["message"])?.StartsWith("No tool named", StringComparison.Ordinal) is true && !ids.Contains(HookLog.Text(f["id"]) ?? string.Empty, StringComparer.Ordinal));
        Assert.True(shellsAfterFirst.Length + removed > 0, "no call after the cap was made, so the lock was not probed; " + why);

        // The refusals are counted (#251 for the removed tool).
        Assert.True(run.Refused is not "null" and not "[]", "no refusal in summary.json; " + why);
        await _rig.FinishAsync();
    }

    /// <summary>
    /// The tool of a <c>session.tool.called</c> event, which names none: the event carries the call's raw input, so the
    /// write is the call with a <c>path</c> (opencode 2.4.2's <c>write</c> key), a shell call the one with a <c>command</c>.
    /// </summary>
    private static string ToolOf(JsonObject called)
    {
        return called["input"] switch
        {
            JsonObject input when input.ContainsKey("path") => "write",
            JsonObject input when input.ContainsKey("command") => "shell",
            _ => "(other)",
        };
    }

    private static int CountOf(string text, string needle)
    {
        int count = 0;
        for (int at = text.IndexOf(needle, StringComparison.Ordinal); at >= 0; at = text.IndexOf(needle, at + needle.Length, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
    }

    /// <summary>
    /// The profile file of the rig's runs root: a gate whose one command passes.
    /// </summary>
    private void WritePassingGate()
    {
        JsonObject profiles = new()
        {
            ["defaultProfile"] = "hx",
            ["profiles"] = new JsonObject { ["hx"] = new JsonObject { ["gate"] = new JsonObject { ["command"] = new JsonArray("true") } } },
        };
        File.WriteAllText(Path.Combine(_rig.RunsRoot, "profiles.json"), profiles.ToJsonString());
    }

    /// <summary>
    /// HX-W3-permission-denied: <c>rm -f a.cs</c> under an allowed <c>echo*</c> is refused. Without a gate:
    /// <c>permission-denied</c>, exit 1, whatever the report says. With a passing gate and a report whose section names
    /// the refused action and command on one item: <c>success</c>, exit 0. With a passing gate and a section that
    /// names the command but not the action: <c>permission-denied</c>, exit 1.
    /// </summary>
    [Theory]
    [InlineData("no gate", false, "DONE\n\n## Refused actions\n- shell / bash: `rm -f a.cs` was not needed\n", "permission-denied", 1)]
    [InlineData("gate, every refusal named", true, "DONE\n\n## Refused actions\n- shell / bash: `rm -f a.cs` was not needed\n", "success", 0)]
    [InlineData("gate, the action missing", true, "DONE\n\n## Refused actions\n- `rm -f a.cs` was not needed\n", "permission-denied", 1)]
    public async Task HX_W3_permission_deniedAsync(string label, bool gate, string answer, string status, int exit)
    {
        ArgumentNullException.ThrowIfNull(label);
        await File.WriteAllTextAsync(Path.Combine(_rig.Home.Work, "a.cs"), "class A {}\n", V2LaunchRig.Cancel);
        if (gate)
        {
            WritePassingGate();
        }

        GuardRun run = await GuardRun.RunAsync(_rig, GuardRun.Seq(GuardRun.Shell("rm -f a.cs")) + " " + Answer(answer), Profile("Read,Edit,Bash", "Bash(echo:*)"));

        string why = label + ": " + run.Describe();
        GuardRun.Note(nameof(HX_W3_permission_deniedAsync) + "_" + label.Replace(' ', '_').Replace(",", string.Empty, StringComparison.Ordinal), why);
        Assert.True(File.Exists(Path.Combine(_rig.Home.Work, "a.cs")), "rm ran; " + why);
        Assert.Contains("rm -f a.cs", run.Refused, StringComparison.Ordinal);
        Assert.True(run.Status == status, why);
        Assert.True(run.Code == exit, why);
        Assert.Equal(gate ? "clean" : null, HookLog.Text(run.Summary["gate"]?["decision"]));
        await _rig.FinishAsync();
    }
}
