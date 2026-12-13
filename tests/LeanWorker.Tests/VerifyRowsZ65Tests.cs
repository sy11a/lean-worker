using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// Spec row Z65 (epic #326, slice 4): <c>LeanWorker verify --tier fast|full [--base &lt;ref&gt;] [--out &lt;path&gt;]</c> is the
/// one reader — exit 0 clean, 1 findings, 2 refusal; its report carries schema, tier, changes, steps and findings; the gate
/// calls it (the fast tier) after a worker, reading the report from the last line and counting <c>findings</c>; a
/// <c>blocking</c> failure is a finding, a <c>warning</c> failure warns; a step that cannot start refuses (not a finding).
/// </summary>
[Collection("launcher-process-state")]
[UnsupportedOSPlatform("windows")]
public sealed class VerifyRowsZ65Tests : IDisposable
{
    private const string Haiku = "\"" + RepoRig.Haiku + "\"";

    private readonly VerifyPipelineRig _rig = VerifyPipelineRig.CreateAsync().GetAwaiter().GetResult();

    public void Dispose() => _rig.Dispose();

    private static string Stack(params string[] steps) =>
        "\"verify\": {\"steps\": [" + string.Join(", ", steps.Select(s => $"{{\"preset\": \"{s}\"}}")) + "]}";

    private static JsonObject StepOf(JsonObject report, string step) =>
        report["steps"]!.AsArray().Single(s => string.Equals(s!["step"]!.GetValue<string>(), step, StringComparison.Ordinal))!.AsObject();

    private async Task<RepoConfig> UncheckedAsync(string body)
    {
        _rig.Rig.WriteDoc(body);
        return await RepoConfig.ReadAsync(_rig.Repo, _rig.Rig.Roles, _rig.Presets, _rig.Registry(), checkClasses: false) ?? throw new InvalidOperationException();
    }

    // ---- exit codes: 0 clean, 1 findings

    [Fact]
    public async Task A_clean_pipeline_exits_0_and_says_clean_without_a_report_pathAsync()
    {
        RepoConfig config = await _rig.ReadAsync(Stack("probe-ok"));

        VerifyResult run = await _rig.RunAsync(config, "fast", report: false);

        Assert.Equal(0, run.Code);
        Assert.Equal("verify: clean", run.Lines[^1]);
        Assert.Contains("verify: probe-ok pass (exit 0)", run.Lines, StringComparer.Ordinal);
    }

    [Fact]
    public async Task A_blocking_failure_is_a_finding_and_the_exit_is_1Async()
    {
        RepoConfig config = await _rig.ReadAsync(Stack("probe-ok", "probe-fail"));

        VerifyResult run = await _rig.RunAsync(config, "fast", report: false);

        Assert.Equal(1, run.Code);
        Assert.Equal("verify: 1 finding(s)", run.Lines[^1]);
        Assert.Contains("verify: probe-fail finding (exit 3)", run.Lines, StringComparer.Ordinal);
        Assert.Contains("verify:   boom-output", run.Lines, StringComparer.Ordinal);
    }

    [Fact]
    public async Task A_warning_failure_warns_and_is_not_a_findingAsync()
    {
        RepoConfig config = await _rig.ReadAsync(Stack("probe-warn"));

        VerifyResult run = await _rig.RunAsync(config, "fast");

        Assert.Equal(0, run.Code);
        Assert.Equal("warning", StepOf(run.Report!, "probe-warn")["outcome"]!.GetValue<string>());
        Assert.Empty(run.Report!["findings"]!.AsArray());
        Assert.Contains(run.Report["warnings"]!.AsArray(), w => w!.GetValue<string>().StartsWith("probe-warn warns (exit 4)", StringComparison.Ordinal));
        Assert.Contains(run.Lines, l => l.Contains("verify: note: probe-warn warns", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_warning_beside_a_blocking_failure_counts_only_the_blocking_oneAsync()
    {
        RepoConfig config = await _rig.ReadAsync(Stack("probe-warn", "probe-fail", "probe-ok"));

        VerifyResult run = await _rig.RunAsync(config, "fast");

        Assert.Equal(1, run.Code);
        JsonObject finding = Assert.IsType<JsonObject>(Assert.Single(run.Report!["findings"]!.AsArray()));
        Assert.Equal("probe-fail", finding["step"]!.GetValue<string>());
        Assert.Equal(3, finding["exit_code"]!.GetValue<int>());
        Assert.Equal("blocking", finding["failure"]!.GetValue<string>());
        Assert.Equal(3, run.Report["steps"]!.AsArray().Count);
    }

    [Fact]
    public async Task An_explicit_step_fails_as_blocking_unless_it_says_warningAsync()
    {
        RepoConfig config = await UncheckedAsync("\"verify\": {\"steps\": [{\"name\": \"soft\", \"command\": [\"sh\", \"-c\", \"exit 5\"], \"failure\": \"warning\"}, {\"name\": \"hard\", \"command\": [\"sh\", \"-c\", \"exit 6\"]}]}");

        VerifyResult run = await _rig.RunAsync(config, "fast");

        Assert.Equal(1, run.Code);
        Assert.Equal("warning", StepOf(run.Report!, "soft")["outcome"]!.GetValue<string>());
        Assert.Equal("finding", StepOf(run.Report!, "hard")["outcome"]!.GetValue<string>());
        Assert.Equal("explicit", StepOf(run.Report!, "hard")["kind"]!.GetValue<string>());
        Assert.Equal(["hard"], run.Report!["findings"]!.AsArray().Select(f => f!["step"]!.GetValue<string>()), StringComparer.Ordinal);
    }

    // ---- exit 2: a refusal

    [Fact]
    public async Task A_step_that_cannot_start_refuses_and_is_not_a_findingAsync()
    {
        RepoConfig config = await _rig.ReadAsync(Stack("probe-nostart"));

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await _rig.RunAsync(config, "fast"));

        Assert.True(Program.IsLaunchFailure(ex));
        Assert.Equal(2, Program.LaunchFailedExitCode);
        Assert.Contains("probe-nostart", ex.Message, StringComparison.Ordinal);
        Assert.Contains("could not start", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_explicit_step_that_cannot_start_refuses_tooAsync()
    {
        RepoConfig config = await UncheckedAsync("\"verify\": {\"steps\": [{\"name\": \"ghost\", \"command\": [\"/nonexistent-lw-dir/ghost\"]}]}");

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await _rig.RunAsync(config, "fast"));

        Assert.Contains("could not start", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("--tier", "nightly")]
    [InlineData("--tier")]
    [InlineData("--out", "x")]
    public async Task A_missing_or_unknown_tier_refusesAsync(params string[] args)
    {
        _ = await _rig.ReadAsync(Stack("probe-ok"));

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await _rig.VerbAsync(args));

        Assert.True(Program.IsLaunchFailure(ex));
        Assert.False(_rig.Ran("probe-ok"));
    }

    [Fact]
    public async Task The_verb_reads_the_repository_it_stands_in_and_exits_0_and_1_by_what_it_findsAsync()
    {
        _ = await _rig.ReadAsync(Stack("probe-ok"));
        (int clean, string cleanOut) = await _rig.VerbAsync("--tier", "fast");
        Assert.Equal(0, clean);
        Assert.EndsWith("verify: clean\n", cleanOut, StringComparison.Ordinal);

        _ = await _rig.ReadAsync(Stack("probe-ok", "probe-fail"));
        string outFile = Path.Combine(_rig.Rig.Dirs.Create("lw-verb"), "report.json");
        (int found, string foundOut) = await _rig.VerbAsync("--tier", "full", "--out", outFile);
        Assert.Equal(1, found);
        Assert.EndsWith($"verify: {outFile}\n", foundOut, StringComparison.Ordinal);
        _ = Assert.Single(JsonNode.Parse(await File.ReadAllTextAsync(outFile, TestContext.Current.CancellationToken))!["findings"]!.AsArray());
    }

    [Fact]
    public async Task The_verb_runs_from_a_folder_below_the_repository_rootAsync()
    {
        _ = await _rig.ReadAsync(Stack("probe-ok"));
        string below = Path.Combine(_rig.Repo, "src", "deep");
        _ = Directory.CreateDirectory(below);
        Directory.SetCurrentDirectory(below);

        await using StringWriter output = new();
        int code = await VerifyCommand.RunAsync(["--tier", "fast"], output);

        Assert.Equal(0, code);
        Assert.Equal(["fine"], _rig.Args("probe-ok"));
    }

    // ---- the report

    [Fact]
    public async Task The_report_carries_the_schema_the_tier_the_changes_the_steps_and_the_findingsAsync()
    {
        _rig.WriteFile("a/one.txt");
        await _rig.CommitAllAsync("seed");
        _rig.WriteFile("a/two.txt");
        RepoConfig config = await _rig.ReadAsync(Stack("probe-ok", "probe-fail", "probe-warn", "probe-full-only"));

        VerifyResult run = await _rig.RunAsync(config, "fast");

        JsonObject report = run.Report!;
        Assert.Equal(1, report["schema"]!.GetValue<int>());
        Assert.Equal("fast", report["tier"]!.GetValue<string>());
        Assert.Equal("uncommitted", report["changes"]!["source"]!.GetValue<string>());
        Assert.Equal(["a/two.txt"], report["changes"]!["paths"]!.AsArray().Select(p => p!.GetValue<string>()), StringComparer.Ordinal);
        Assert.Equal(_rig.Repo, report["repository"]!.GetValue<string>());
        Assert.Equal(config.Sha256, report["config_sha256"]!.GetValue<string>());
        Assert.Equal(["probe-ok", "probe-fail", "probe-warn", "probe-full-only"], report["steps"]!.AsArray().Select(s => s!["step"]!.GetValue<string>()), StringComparer.Ordinal);

        JsonObject ok = StepOf(report, "probe-ok");
        Assert.Equal("pass", ok["outcome"]!.GetValue<string>());
        Assert.Equal(0, ok["exit_code"]!.GetValue<int>());
        Assert.Equal("probe-ok", ok["kind"]!.GetValue<string>());
        Assert.Equal("exit-code", ok["report"]!.GetValue<string>());
        Assert.True(ok.ContainsKey("duration_ms"));

        JsonObject fail = StepOf(report, "probe-fail");
        Assert.Equal("finding", fail["outcome"]!.GetValue<string>());
        Assert.Contains("boom-output", fail["tail"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal("text", StepOf(report, "probe-warn")["report"]!.GetValue<string>());

        JsonObject skipped = StepOf(report, "probe-full-only");
        Assert.Equal("skipped", skipped["outcome"]!.GetValue<string>());
        Assert.Null(skipped["exit_code"]);
        _ = Assert.Single(report["findings"]!.AsArray());
    }

    [Fact]
    public async Task No_out_path_writes_no_report_fileAsync()
    {
        RepoConfig config = await _rig.ReadAsync(Stack("probe-ok"));

        VerifyResult run = await _rig.RunAsync(config, "fast", report: false);

        Assert.Null(run.Report);
        Assert.Null(run.ReportPath);
    }

    // ---- the gate path

    [Fact]
    public async Task The_gate_spec_calls_the_fast_tier_with_its_report_under_the_runs_roots_inboxAsync()
    {
        RepoConfig config = await _rig.ReadAsync(Stack("probe-ok"));
        string runs = Path.Combine(_rig.Rig.Dirs.Create("lw-runs"), "runs");

        GateSpec spec = GateSpec.FromPipeline(config, runs)!;

        string report = Path.Combine(runs, "inbox", "verify-report.json");
        Assert.Equal(["verify", "--tier", "fast", "--out", report], spec.Command.Skip(1), StringComparer.Ordinal);
        Assert.Equal("findings", spec.CountPath);
        Assert.Equal([report], spec.Outputs);
        Assert.Empty(spec.Trust!);
        Assert.Equal("verify", spec.Name);
        Assert.Equal(Opencode2Command.LauncherPath(), spec.Command[0]);
    }

    [Fact]
    public async Task The_gates_regex_reads_the_report_from_the_last_line_and_the_count_path_counts_the_findingsAsync()
    {
        RepoConfig config = await _rig.ReadAsync(Stack("probe-fail", "probe-ok", "probe-warn"));
        string runs = Path.Combine(_rig.Rig.Dirs.Create("lw-runs"), "runs");
        GateSpec spec = GateSpec.FromPipeline(config, runs)!;
        string report = spec.Outputs![0];
        await using StringWriter output = new();

        int code = await VerifyCommand.RunAsync(config, _rig.Repo, "fast", baseRef: null, report, output);

        string last = output.ToString().TrimEnd('\n').Split('\n')[^1];
        Assert.Equal(1, code);
        Assert.True(spec.ReportFromLastLine.IsMatch(last), last);
        Assert.Equal(report, spec.ReportFromLastLine.Match(last).Groups["report"].Value);
        Assert.True(File.Exists(report));
        JsonArray findings = Assert.IsType<JsonArray>(Gate.ResolveCountPath(JsonNode.Parse(await File.ReadAllTextAsync(report, TestContext.Current.CancellationToken))!, spec.CountPath));
        _ = Assert.Single(findings);
    }

    [Fact]
    public async Task A_clean_run_counts_zero_findings_through_the_same_pathAsync()
    {
        RepoConfig config = await _rig.ReadAsync(Stack("probe-ok"));
        string runs = Path.Combine(_rig.Rig.Dirs.Create("lw-runs"), "runs");
        GateSpec spec = GateSpec.FromPipeline(config, runs)!;
        await using StringWriter output = new();

        int code = await VerifyCommand.RunAsync(config, _rig.Repo, "fast", baseRef: null, spec.Outputs![0], output);

        Assert.Equal(0, code);
        JsonArray findings = Assert.IsType<JsonArray>(Gate.ResolveCountPath(JsonNode.Parse(await File.ReadAllTextAsync(spec.Outputs[0], TestContext.Current.CancellationToken))!, "findings"));
        Assert.Empty(findings);
    }

    [Fact]
    public async Task The_report_regex_does_not_take_a_step_line_for_the_report_lineAsync()
    {
        RepoConfig config = await _rig.ReadAsync(Stack("probe-ok"));
        GateSpec spec = GateSpec.FromPipeline(config, Path.Combine(_rig.Rig.Dirs.Create("lw-runs"), "runs"))!;

        // The reader's step lines are `verify: <step> ...`: only the LAST line is read, and it is the report's path.
        Assert.DoesNotMatch(spec.ReportFromLastLine, "verify: ");
        Assert.DoesNotMatch(spec.ReportFromLastLine, "probe-ok pass");
    }

    [Fact]
    public async Task The_verify_gate_is_the_launches_gate_only_when_the_repository_config_is_activeAsync()
    {
        string plain = _rig.Rig.Dirs.Create("lw-plain");
        LaunchConfig inactive = new();
        await inactive.ReadAsync(Options.Parse(["--task", "x"]), plain, []);
        Assert.False(inactive.Active);
        Assert.Null(inactive.VerifyGate(plain, ".lean-worker"));

        _rig.Rig.WriteDoc(Stack("probe-ok") + ", \"roles\": {\"code\": {\"chain\": [" + Haiku + "]}}");
        LaunchConfig active = new();
        await active.ReadAsync(Options.Parse(["--task", "x"]), _rig.Repo, []);
        Assert.True(active.Active);
        GateSpec gate = active.VerifyGate(_rig.Repo, ".lean-worker")!;
        Assert.Equal("verify", gate.Name);
        Assert.Equal(Path.Combine(_rig.Repo, ".lean-worker", "inbox", "verify-report.json"), gate.Outputs![0]);
    }

    [Fact]
    public async Task A_relative_runs_root_is_made_absolute_against_the_workspaceAsync()
    {
        _rig.Rig.WriteDoc(Stack("probe-ok") + ", \"roles\": {\"code\": {\"chain\": [" + Haiku + "]}}");
        LaunchConfig active = new();
        await active.ReadAsync(Options.Parse(["--task", "x"]), _rig.Repo, []);

        GateSpec gate = active.VerifyGate(_rig.Repo, "runs-here")!;

        Assert.True(Path.IsPathFullyQualified(gate.Outputs![0]));
        Assert.Equal(Path.Combine(_rig.Repo, "runs-here", "inbox", "verify-report.json"), gate.Outputs[0]);
    }

    [Fact]
    public async Task A_launch_gated_by_a_clean_pipeline_succeeds_with_the_gate_recordedAsync()
    {
        _rig.Rig.WriteDoc(Stack("probe-ok") + ", \"roles\": {\"code\": {\"chain\": [" + Haiku + "]}}");

        (int code, string stdout) = await _rig.Rig.LaunchAsync();

        Assert.Equal(0, code);
        JsonObject gate = RunAsyncGolden.Summary(RunAsyncGolden.RunDirFrom(stdout))["gate"]!.AsObject();
        Assert.Equal(0, gate["count"]!.GetValue<int>());
        Assert.Equal(["fine"], _rig.Args("probe-ok"));
    }

    // ---- the lock the step runs under (Z60: the named lock, held for the run)

    [Fact]
    public async Task A_step_runs_under_its_named_lock_a_machine_one_and_a_repository_oneAsync()
    {
        RepoConfig config = await _rig.ReadAsync("\"verify\": {\"stacks\": [\"probe\"]}");

        VerifyResult run = await _rig.RunAsync(config, "full");

        Assert.Equal(0, run.Code);
        Assert.True(File.Exists(Path.Combine(_rig.Rig.Config, "locks", "dotnet.lock")));
        string repoLock = Assert.Single(Directory.GetFiles(Path.Combine(_rig.Rig.Config, "locks"), "probe-lock.lock", SearchOption.AllDirectories));
        Assert.StartsWith("repo-", Path.GetFileName(Path.GetDirectoryName(repoLock)), StringComparison.Ordinal);
        Assert.Empty(Directory.GetFiles(Path.Combine(_rig.Repo, ".lean-worker"), "*.lock", SearchOption.AllDirectories));
    }
}
