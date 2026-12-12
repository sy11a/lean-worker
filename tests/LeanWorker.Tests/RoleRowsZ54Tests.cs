using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// Spec row Z54 (epic #326, slice 3): never a fallback — a refused server or version check (exit 8, 9), a failed gate, a
/// poor report, a permission denial, the budget cap, a wrap-up. (D34) Whole launches over a two-entry role chain: each
/// terminal case ends with its own verdict, the model of the first pick, and the worker run once — nothing re-picks
/// down the chain. The <c>doc</c> clause (a mid-run hand-over, #127, reads this chain) is the review's, not proven here;
/// "a poor report" has no production end state of its own (the report is the worker's text; no rule judges it), so it is
/// covered only as the success-with-a-thin-report case: a successful end that names no other model.
/// </summary>
[Collection("launcher-process-state")]
[UnsupportedOSPlatform("windows")]
public sealed class RoleRowsZ54Tests : IDisposable
{
    private const string Haiku = RepoRig.Haiku;

    private static readonly string[] _builtIn = ["code", "tests", "review", "research"];

    private readonly RepoRig _rig = RepoRig.CreateAsync().GetAwaiter().GetResult();
    private readonly TempDirs _dirs = new();

    public void Dispose()
    {
        _rig.Dispose();
        _dirs.Dispose();
    }

    private string Marker => Path.Combine(_rig.Home, "worker-ran");

    private static string Chain => $"\"chain\": [\"{Haiku}\", \"{RepoRig.Sonnet99}\"]";

    private void WriteRepo()
    {
        string roles = string.Join(", ", _builtIn.Select(r => $"\"{r}\": {{{Chain}}}"));
        _rig.WriteDoc($"\"roles\": {{{roles}}}");
    }

    private static string Print(params string[] lines) =>
        string.Join('\n', lines.Select(l => "printf '%s\\n' '" + l + "'")) + "\n";

    private static string Result(string denials = "[]", string cost = "0.01") =>
        $$"""{"type":"result","subtype":"success","terminal_reason":"completed","is_error":false,"result":"DONE","session_id":"s1","total_cost_usd":{{cost}},"num_turns":2,"permission_denials":{{denials}}}""";

    private static string Call(string id, long input)
    {
        JsonObject Usage(long output) => new() { ["input_tokens"] = input, ["output_tokens"] = output, ["cache_read_input_tokens"] = 0, ["cache_creation_input_tokens"] = 0 };
        JsonObject message = new() { ["id"] = id, ["model"] = "claude-haiku-4-5", ["usage"] = Usage(0) };
        return new JsonObject { ["type"] = "stream_event", ["parent_tool_use_id"] = null, ["event"] = new JsonObject { ["type"] = "message_start", ["message"] = message } }.ToJsonString();
    }

    private static string Delta(long input)
    {
        return new JsonObject
        {
            ["type"] = "stream_event",
            ["parent_tool_use_id"] = null,
            ["event"] = new JsonObject { ["type"] = "message_delta", ["usage"] = new JsonObject { ["input_tokens"] = input, ["output_tokens"] = 50, ["cache_read_input_tokens"] = 0, ["cache_creation_input_tokens"] = 0 } },
        }.ToJsonString();
    }

    /// <summary>
    /// A launch of the rig's repository over a claude stub that counts its runs in <see cref="Marker"/> then prints
    /// <paramref name="stream"/>.
    /// </summary>
    private async Task<(int Code, string Stdout)> LaunchAsync(string stream, Action<Options>? configure = null)
    {
        string runs = Path.Combine(_rig.Repo, ".lean-worker");
        _ = Directory.CreateDirectory(runs);
        await File.WriteAllTextAsync(Path.Combine(runs, "task.md"), "do nothing", TestContext.Current.CancellationToken);
        return await RunAsyncGolden.RunAsync(runs, "echo ran >> '" + Marker + "'\n" + stream, o =>
        {
            Directory.SetCurrentDirectory(_rig.Repo);
            o.Model = null; // the golden default pins a chain of one; the role's two-entry chain must be the pick's
            configure?.Invoke(o);
        }, environment: [(ConfigDir.OverrideVariable, _rig.Config)]);
    }

    private int WorkerRuns() => File.Exists(Marker) ? File.ReadAllLines(Marker).Length : 0;

    private static string ModelOf(string runDir) => RunAsyncGolden.Summary(runDir)["model"]!.GetValue<string>();

    /// <summary>
    /// The terminal end kept the first entry: one worker run, the first entry's model, no fallback anywhere.
    /// </summary>
    private void AssertNeverFellBack(string stdout)
    {
        Assert.Equal(1, WorkerRuns());
        Assert.Equal("claude-haiku-4-5", ModelOf(RunAsyncGolden.RunDirFrom(stdout)));
        Assert.DoesNotContain("fallback:", stdout, StringComparison.Ordinal);
        Assert.DoesNotContain("sonnet-9-9", stdout, StringComparison.Ordinal);
    }

    // ---- a permission denial

    [Fact]
    public async Task A_permission_denial_ends_the_run_with_its_own_verdict_and_never_re_runs_the_chainAsync()
    {
        WriteRepo();

        (int code, string stdout) = await LaunchAsync(Print(Result(denials: """[{"tool_name":"Bash"}]""")));

        // A Claude run keeps its verdict (the refused list is a v2 run's, W3); the point is that the denial re-picks nothing.
        Assert.Equal(0, code);
        Assert.Equal(RunEnd.Success, RunAsyncGolden.Summary(RunAsyncGolden.RunDirFrom(stdout))["status"]!.GetValue<string>());
        AssertNeverFellBack(stdout);
    }

    // ---- the budget cap

    [Fact]
    public async Task The_budget_cap_ends_the_run_budget_exceeded_and_never_re_runs_the_chainAsync()
    {
        WriteRepo();

        (int code, string stdout) = await LaunchAsync(Print(Call("m1", 90000), Delta(90000), Result(cost: "5")), o => o.MaxBudgetUsd = 0.0001m);

        Assert.Equal(1, code);
        Assert.Equal(RunEnd.BudgetExceeded, RunAsyncGolden.Summary(RunAsyncGolden.RunDirFrom(stdout))["status"]!.GetValue<string>());
        // A budget-exceeded end is not quota-capped, so it keeps the chain's escalate invitation (#401):
        // print-only, "ask the operator first" — the run itself re-picked nothing (one run, haiku, no fallback).
        Assert.Equal(1, WorkerRuns());
        Assert.Equal("claude-haiku-4-5", ModelOf(RunAsyncGolden.RunDirFrom(stdout)));
        Assert.DoesNotContain("fallback:", stdout, StringComparison.Ordinal);
        Assert.Matches("(?s)escalate: --continue-from \".*\" --model anthropic/claude-sonnet-9-9 \\(next in the profile's chain; ask the operator first\\)", stdout);
    }

    // ---- a wrap-up

    [Fact]
    public async Task A_wrap_up_ends_the_run_wrapped_up_and_never_re_runs_the_chainAsync()
    {
        WriteRepo();

        (int code, string stdout) = await LaunchAsync(Print(Call("m1", 90000), Delta(90000), Result()), o => o.Mode = "lean");

        Assert.Equal(3, code);
        Assert.Equal(RunEnd.WrappedUp, RunAsyncGolden.Summary(RunAsyncGolden.RunDirFrom(stdout))["status"]!.GetValue<string>());
        AssertNeverFellBack(stdout);
    }

    // ---- a failed gate

    [Fact]
    public async Task A_failed_gate_ends_the_chain_with_its_verdict_and_every_round_keeps_the_first_modelAsync()
    {
        // The roles model refuses a profile, so the gate case runs the profile's own chain (a "model" list).
        string runs = Path.Combine(_rig.Repo, ".lean-worker");
        string script = Path.Combine(_dirs.Create("lw-z54-gate"), "gate.sh");
        await File.WriteAllTextAsync(script, "exit 1\n", TestContext.Current.CancellationToken);
        JsonObject profile = GateLoopTests.GateProfile(script);
        profile["model"] = new JsonArray(Haiku, RepoRig.Sonnet99);
        _ = Directory.CreateDirectory(runs);
        RunAsyncGolden.WriteProfile(runs, "test", profile);

        (int code, string stdout) = await LaunchAsync(Print(Result()), o => o.Profile = "test");

        Assert.NotEqual(0, code);
        Assert.DoesNotContain("fallback:", stdout, StringComparison.Ordinal);
        string[] runDirs = Directory.GetDirectories(Path.Combine(runs, "runs"));
        Assert.NotEmpty(runDirs);
        Assert.All(runDirs, d => Assert.Equal("claude-haiku-4-5", ModelOf(d)));
        Assert.Equal(runDirs.Length, WorkerRuns());
    }

    // ---- a thin report

    [Fact]
    public async Task A_successful_run_with_a_thin_report_keeps_its_verdict_and_never_re_runs_the_chainAsync()
    {
        WriteRepo();

        (int code, string stdout) = await LaunchAsync(Print("""{"type":"result","subtype":"success","terminal_reason":"completed","is_error":false,"result":"","session_id":"s1","total_cost_usd":0.01,"num_turns":1,"permission_denials":[]}"""));

        Assert.Equal(0, code);
        AssertNeverFellBack(stdout);
    }

    // ---- exit 8 and 9

    private async Task<LaunchRefusedException> RefusedAsync(string version, int status)
    {
        (string _, string root) = await RunHardeningOpencode2Tests.NewRepoAsync(_dirs);
        string roles = string.Join(", ", _builtIn.Select(r => $"\"{r}\": {{{Chain}}}"));
        await File.WriteAllTextAsync(Path.Combine(root, RepoConfig.FileName), RepoRig.Doc($"\"roles\": {{{roles}}}"), TestContext.Current.CancellationToken);
        (string config, string state, _) = RunHardeningOpencode2Tests.Opencode2Files(_dirs, RunHardeningOpencode2Tests.RuntimeJson());
        await File.WriteAllTextAsync(Path.Combine(config, ContextLine.FileName), RunAsyncGolden.TestWindows, TestContext.Current.CancellationToken);
        using RunHardeningOpencode2Tests.InfoHandler server = status is 0
            ? RunHardeningOpencode2Tests.Version(version)
            : new(System.Net.HttpStatusCode.Unauthorized, "{}");

        LaunchRefusedException ex = await Assert.ThrowsAsync<LaunchRefusedException>(async () => await RunHardeningOpencode2Tests.LaunchAsync(root,
            "echo ran >> '" + Marker + "'\n" + RunHardeningOpencode2Tests.OpencodeSuccess, (config, state), o =>
            {
                o.Model = null; // the role's chain is the pick's, not the golden one-entry --model chain
                o.Opencode = "v2";
                o.ServerHandler = server;
            }));

        Assert.Equal(1, server.Calls);
        Assert.Equal(0, WorkerRuns());
        Assert.False(File.Exists(Path.Combine(root, "runs.jsonl")), "a ledger line was written");
        Assert.Empty(Directory.GetFiles(root, "status.json", SearchOption.AllDirectories));
        return ex;
    }

    [Fact]
    public async Task A_refused_server_exits_8_and_the_chain_never_runs_a_second_entryAsync()
    {
        LaunchRefusedException ex = await RefusedAsync(version: "2.4.2", status: 401);

        Assert.Equal(LaunchRefused.ServerDown, ex.ExitCode);
    }

    [Fact]
    public async Task An_entry_that_moves_a_claude_run_to_v2_is_checked_after_the_pick_and_refused_before_any_run_recordAsync()
    {
        // s3fr2 M2/N2: the run starts as claude (no server asked), the pick lands on an opencode entry, and the v2 check
        // then runs; its refusal is final (exit 8) with no run dir claimed in either records folder. The success path
        // of the flip (the records folder recomputed to the state dir) needs a full v2 worker stack and is not run
        // here: RoleRowsChainCarryTests asserts the folder's dependence on the v2 state, the recompute is the review's.
        (string _, string root) = await RunHardeningOpencode2Tests.NewRepoAsync(_dirs);
        string chain = $"[{{\"runtime\": \"opencode\", \"model\": \"{Haiku}\"}}]";
        await File.WriteAllTextAsync(Path.Combine(root, RepoConfig.FileName), RepoRig.Doc($"\"roles\": {{\"code\": {{\"chain\": {chain}}}}}"), TestContext.Current.CancellationToken);
        (string config, string state, _) = RunHardeningOpencode2Tests.Opencode2Files(_dirs, RunHardeningOpencode2Tests.RuntimeJson());
        await File.WriteAllTextAsync(Path.Combine(config, ContextLine.FileName), RunAsyncGolden.TestWindows, TestContext.Current.CancellationToken);
        using RunHardeningOpencode2Tests.InfoHandler server = new(System.Net.HttpStatusCode.Unauthorized, "{}");

        LaunchRefusedException ex = await Assert.ThrowsAsync<LaunchRefusedException>(async () => await RunHardeningOpencode2Tests.LaunchAsync(root,
            "echo ran >> '" + Marker + "'\n" + RunHardeningOpencode2Tests.OpencodeSuccess, (config, state), o =>
            {
                o.Model = null; // the golden default pins a claude chain of one; the role's chain must be the pick's
                o.Opencode = "v2";
                o.ServerHandler = server;
            }, runtime: "claude"));

        Assert.Equal(LaunchRefused.ServerDown, ex.ExitCode);
        Assert.Equal(1, server.Calls);
        Assert.Equal(0, WorkerRuns());
        Assert.False(Directory.Exists(Path.Combine(root, "runs")), "a run dir was claimed under the runs root");
        Assert.False(File.Exists(Path.Combine(root, "runs.jsonl")), "a ledger line was written");
        Assert.Empty(Directory.GetFiles(root, "status.json", SearchOption.AllDirectories));
        string index = Path.Combine(state, "runs"); // the state records folder a v2 run would have moved to
        Assert.True(!Directory.Exists(index) || !Directory.EnumerateFileSystemEntries(index).Any(), "an index entry exists in " + index);
    }

    [Fact]
    public async Task A_refused_version_exits_9_and_the_chain_never_runs_a_second_entryAsync()
    {
        LaunchRefusedException ex = await RefusedAsync(version: "0.0.1", status: 0);

        Assert.Equal(LaunchRefused.VersionRefused, ex.ExitCode);
    }
}
