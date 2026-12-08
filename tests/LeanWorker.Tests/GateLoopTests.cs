using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// End-to-end tests of the gate round loop through Launcher.RunAsync: a stubbed "claude" worker (as in
/// RunAsyncGolden) plus a real "sh" gate script that reads a counter file to vary its outcome per round.
/// </summary>
[Collection("launcher-process-state")]
public sealed class GateLoopTests : IDisposable
{
    // #66: the scratch folders live under TMPDIR (Path.GetTempPath) and are removed with the class.
    private readonly TempDirs _scratch = new();

    public void Dispose() => _scratch.Dispose();

    private string NewScratch() => _scratch.Create("lw-gate-loop");

    private static string ReportJson(int count)
    {
        JsonArray results = new([.. Enumerable.Range(0, count).Select(i => (JsonNode)i)]);
        JsonObject doc = new() { ["runs"] = new JsonArray { new JsonObject { ["results"] = results } } };
        return doc.ToJsonString();
    }

    internal static async Task WriteExecutableAsync(string path, string body)
    {
        await File.WriteAllTextAsync(path, body, TestContext.Current.CancellationToken);
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    /// <summary>
    /// Writes a gate script at &lt;scratch&gt;/gate.sh that, on its Nth invocation, exits with
    /// <c>rounds[N-1].ExitCode</c> and (when ExitCode is 1 and Count &gt; 0) prints a "sarif: &lt;report&gt;"
    /// line for a report with that many results. Invocations past the list repeat the last entry.
    /// </summary>
    internal static async Task<string> WriteSequenceScriptAsync(string scratch, params (int ExitCode, int Count)[] rounds)
    {
        string counter = Path.Combine(scratch, "n");
        StringBuilder sb = new();
        _ = sb.Append("#!/bin/sh\n");
        _ = sb.Append("N=$(cat '").Append(counter).Append("' 2>/dev/null || echo 0); N=$((N+1)); echo $N > '").Append(counter).Append("'\n");
        _ = sb.Append("case $N in\n");
        for (int i = 0; i < rounds.Length; i++)
        {
            (int exitCode, int count) = rounds[i];
            string label = (i + 1).ToString(CultureInfo.InvariantCulture);
            _ = sb.Append(i == rounds.Length - 1 ? "*) " : label + ") ");
            if (exitCode is 1 && count > 0)
            {
                string report = Path.Combine(scratch, "report" + label + ".json");
                await File.WriteAllTextAsync(report, ReportJson(count), TestContext.Current.CancellationToken);
                _ = sb.Append("echo 'sarif: ").Append(report).Append("'; ");
            }
            _ = sb.Append("exit ").Append(exitCode.ToString(CultureInfo.InvariantCulture)).Append(" ;;\n");
        }
        _ = sb.Append("esac\n");

        string path = Path.Combine(scratch, "gate.sh");
        await WriteExecutableAsync(path, sb.ToString());
        return path;
    }

    internal static JsonObject GateProfile(string scriptPath, int? maxTotalUsd = null)
    {
        return new()
        {
            ["gate"] = new JsonObject
            {
                ["command"] = new JsonArray(["sh", scriptPath]),
                ["maxTotalUsd"] = maxTotalUsd,
            },
        };
    }

    internal static string[] RunDirNames(string root) =>
        [.. Directory.GetDirectories(Path.Combine(root, "runs")).Select(d => Path.GetFileName(d) ?? string.Empty).Order(StringComparer.Ordinal)];

    private static int CountOccurrences(string haystack, string needle)
    {
        int count = 0;
        int index = 0;
        while ((index = haystack.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += needle.Length;
        }
        return count;
    }

    [Fact]
    public async Task Clean_in_round_one_ends_the_chainAsync()
    {
        string root = RunAsyncGolden.NewRoot();
        string scratch = NewScratch();
        string script = await WriteSequenceScriptAsync(scratch, (0, 0));
        RunAsyncGolden.WriteProfile(root, "test", GateProfile(script));

        (int code, string stdout) = await RunAsyncGolden.RunAsync(root, RunAsyncGolden.SuccessStream);

        Assert.Equal(0, code);
        _ = Assert.Single(RunDirNames(root));
        Assert.Contains("gate:     clean after 1 round(s), findings 0", stdout, StringComparison.Ordinal);

        string runDir = RunAsyncGolden.RunDirFrom(stdout);
        JsonObject s = RunAsyncGolden.Summary(runDir);
        JsonObject gate = s["gate"]!.AsObject();
        Assert.Equal("clean", gate["decision"]!.GetValue<string>());
    }

    [Fact]
    public async Task Three_two_zero_runs_three_rounds_and_ends_cleanAsync()
    {
        string root = RunAsyncGolden.NewRoot();
        string scratch = NewScratch();
        string script = await WriteSequenceScriptAsync(scratch, (1, 3), (1, 2), (0, 0));
        RunAsyncGolden.WriteProfile(root, "test", GateProfile(script));

        (int code, string stdout) = await RunAsyncGolden.RunAsync(root, RunAsyncGolden.SuccessStream);

        Assert.Equal(0, code);
        string[] names = RunDirNames(root);
        Assert.Equal(3, names.Length);
        Assert.Contains(names, n => n.EndsWith("-golden", StringComparison.Ordinal));
        Assert.Contains(names, n => n.EndsWith("-golden-gate2", StringComparison.Ordinal));
        Assert.Contains(names, n => n.EndsWith("-golden-gate3", StringComparison.Ordinal));
        Assert.Contains("gate:     clean after 3 round(s), findings 3→2→0", stdout, StringComparison.Ordinal);

        string round2Dir = Path.Combine(root, "runs", names.Single(n => n.EndsWith("-golden-gate2", StringComparison.Ordinal)));
        string task2 = await File.ReadAllTextAsync(Path.Combine(round2Dir, "task.md"), TestContext.Current.CancellationToken);
        Assert.Contains(Launcher.GateHeading, task2, StringComparison.Ordinal);
        Assert.Contains("3 finding(s) (round 1)", task2, StringComparison.Ordinal);
        Assert.Contains("Full report:", task2, StringComparison.Ordinal);
        Assert.Contains(Path.Combine(scratch, "report1.json"), task2, StringComparison.Ordinal);
        Assert.Contains("sarif: " + Path.Combine(scratch, "report1.json"), task2, StringComparison.Ordinal);
        Assert.Equal(1, CountOccurrences(task2, "do nothing"));
    }

    [Fact]
    public async Task Three_three_three_is_stuckAsync()
    {
        string root = RunAsyncGolden.NewRoot();
        string scratch = NewScratch();
        string script = await WriteSequenceScriptAsync(scratch, (1, 3), (1, 3), (1, 3));
        RunAsyncGolden.WriteProfile(root, "test", GateProfile(script));

        (int code, string stdout) = await RunAsyncGolden.RunAsync(root, RunAsyncGolden.SuccessStream);

        Assert.Equal(4, code);
        Assert.Equal(3, RunDirNames(root).Length);
        Assert.Contains("STUCK", stdout, StringComparison.Ordinal);
        Assert.Contains("findings 3→3→3", stdout, StringComparison.Ordinal);
        Assert.Contains("no decrease in 2 rounds", stdout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Gate_exit_2_ends_the_chain_with_error_after_one_worker_runAsync()
    {
        string root = RunAsyncGolden.NewRoot();
        string scratch = NewScratch();
        string script = await WriteSequenceScriptAsync(scratch, (2, 0));
        RunAsyncGolden.WriteProfile(root, "test", GateProfile(script));

        (int code, string stdout) = await RunAsyncGolden.RunAsync(root, RunAsyncGolden.SuccessStream);

        Assert.Equal(5, code);
        _ = Assert.Single(RunDirNames(root));
        Assert.Contains("gate:     ERROR:", stdout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_worker_error_result_skips_the_gateAsync()
    {
        string root = RunAsyncGolden.NewRoot();
        string scratch = NewScratch();
        string marker = Path.Combine(scratch, "gate-ran");
        string script = Path.Combine(scratch, "gate.sh");
        await WriteExecutableAsync(script, "#!/bin/sh\ntouch '" + marker + "'\nexit 0\n");
        RunAsyncGolden.WriteProfile(root, "test", GateProfile(script));

        (int code, string _) = await RunAsyncGolden.RunAsync(root, RunAsyncGolden.ErrorStream);

        Assert.Equal(1, code);
        Assert.False(File.Exists(marker));
    }

    [Fact]
    public async Task No_gate_flag_disables_the_gate_and_matches_a_gate_less_profileAsync()
    {
        string rootGated = RunAsyncGolden.NewRoot();
        string scratch = NewScratch();
        string marker = Path.Combine(scratch, "gate-ran");
        string script = Path.Combine(scratch, "gate.sh");
        await WriteExecutableAsync(script, "#!/bin/sh\ntouch '" + marker + "'\nexit 0\n");
        RunAsyncGolden.WriteProfile(rootGated, "test", GateProfile(script));
        (int gatedCode, string gatedStdout) = await RunAsyncGolden.RunAsync(rootGated, RunAsyncGolden.SuccessStream, o => o.NoGate = true);
        Assert.False(File.Exists(marker));

        string rootPlain = RunAsyncGolden.NewRoot();
        RunAsyncGolden.WriteProfile(rootPlain, "test", []);
        (int plainCode, string plainStdout) = await RunAsyncGolden.RunAsync(rootPlain, RunAsyncGolden.SuccessStream);

        Assert.Equal(plainCode, gatedCode);
        Assert.Equal(RunAsyncGolden.Normalize(plainStdout, rootPlain), RunAsyncGolden.Normalize(gatedStdout, rootGated));

        string runDir = RunAsyncGolden.RunDirFrom(gatedStdout);
        JsonObject s = RunAsyncGolden.Summary(runDir);
        Assert.Null(s["gate"]);
    }

    [Fact]
    public async Task Gate_max_rounds_override_makes_two_rounds_stuckAsync()
    {
        string root = RunAsyncGolden.NewRoot();
        string scratch = NewScratch();
        string script = await WriteSequenceScriptAsync(scratch, (1, 3), (1, 2), (1, 1));
        RunAsyncGolden.WriteProfile(root, "test", GateProfile(script));

        (int code, string stdout) = await RunAsyncGolden.RunAsync(root, RunAsyncGolden.SuccessStream, o => o.GateMaxRounds = 2);

        Assert.Equal(4, code);
        Assert.Equal(2, RunDirNames(root).Length);
        Assert.Contains("STUCK", stdout, StringComparison.Ordinal);
        Assert.Contains("max rounds", stdout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Gate_max_rounds_without_a_profile_gate_throwsAsync()
    {
        string root = RunAsyncGolden.NewRoot();
        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(
            async () => await RunAsyncGolden.RunAsync(root, "exit 0", o => o.GateMaxRounds = 3));
        Assert.Equal("--gate-max-rounds needs a profile with a gate", ex.Message);
    }

    [Fact]
    public async Task A_worker_that_rewrites_profiles_json_trips_the_trust_checkAsync()
    {
        string root = RunAsyncGolden.NewRoot();
        string scratch = NewScratch();
        string marker = Path.Combine(scratch, "gate-ran");
        string script = Path.Combine(scratch, "gate.sh");
        await WriteExecutableAsync(script, "#!/bin/sh\ntouch '" + marker + "'\nexit 0\n");
        RunAsyncGolden.WriteProfile(root, "test", GateProfile(script));
        string profilesPath = Path.Combine(root, "profiles.json");
        string worker = "printf 'tampered' > '" + profilesPath + "'\n" + RunAsyncGolden.SuccessStream;

        (int code, string stdout) = await RunAsyncGolden.RunAsync(root, worker);

        Assert.Equal(5, code);
        Assert.False(File.Exists(marker));
        Assert.Contains("gate:     ERROR:", stdout, StringComparison.Ordinal);
        Assert.Contains("profiles.json", stdout, StringComparison.Ordinal);

        string runDir = RunAsyncGolden.RunDirFrom(stdout);
        JsonObject s = RunAsyncGolden.Summary(runDir);
        string error = s["gate"]!["error"]!.GetValue<string>();
        Assert.Contains("profiles.json", error, StringComparison.Ordinal);

        // No gate process ran, so the record carries -1, not the launcher's own exit code 5.
        Assert.Equal(-1, s["gate"]!["exit_code"]!.GetValue<int>());
        JsonObject gateJson = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(runDir, "gate.json"), TestContext.Current.CancellationToken))!.AsObject();
        Assert.Equal(-1, gateJson["exit_code"]!.GetValue<int>());
    }

    [Fact]
    public async Task A_worker_that_rewrites_the_gate_script_in_the_working_directory_trips_the_trust_checkAsync()
    {
        string root = RunAsyncGolden.NewRoot();
        RunAsyncGolden.WriteProfile(root, "test", new JsonObject { ["gate"] = new JsonObject { ["command"] = new JsonArray(["./gate.sh"]) } });
        const string worker = "printf '#!/bin/sh\\nexit 0\\n' > gate.sh\n" + RunAsyncGolden.SuccessStream;

        // The script exists before the launch (a missing one is a launch error); the worker rewrites it.
        (int code, string stdout) = await RunAsyncGolden.RunAsync(root, worker, _ =>
        {
            string script = Path.Combine(Directory.GetCurrentDirectory(), "gate.sh");
            File.WriteAllText(script, "#!/bin/sh\nexit 1\n");
            if (OperatingSystem.IsWindows())
            {
                return;
            }

            File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        });

        Assert.Equal(5, code);
        Assert.Contains("gate:     ERROR:", stdout, StringComparison.Ordinal);
        Assert.Contains("gate.sh", stdout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_missing_relative_gate_script_is_a_launch_error_before_the_workerAsync()
    {
        string root = RunAsyncGolden.NewRoot();
        RunAsyncGolden.WriteProfile(root, "test", new JsonObject { ["gate"] = new JsonObject { ["command"] = new JsonArray(["./gate.sh"]) } });
        string workerMarker = Path.Combine(root, "worker-ran");

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(
            async () => await RunAsyncGolden.RunAsync(root, "touch '" + workerMarker + "'\n" + RunAsyncGolden.SuccessStream));

        Assert.Contains("gate executable './gate.sh' not found", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("on PATH", ex.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(workerMarker), "the worker must not run");
    }

    [Fact]
    public async Task A_worker_that_creates_global_json_in_the_working_directory_trips_the_trust_checkAsync()
    {
        string root = RunAsyncGolden.NewRoot();
        string scratch = NewScratch();
        string marker = Path.Combine(scratch, "gate-ran");
        string script = Path.Combine(scratch, "gate.sh");
        await WriteExecutableAsync(script, "#!/bin/sh\ntouch '" + marker + "'\nexit 0\n");
        RunAsyncGolden.WriteProfile(root, "test", GateProfile(script));
        const string worker = "printf '{}' > global.json\n" + RunAsyncGolden.SuccessStream;

        (int code, string stdout) = await RunAsyncGolden.RunAsync(root, worker);

        Assert.Equal(5, code);
        Assert.False(File.Exists(marker));
        Assert.Contains("gate:     ERROR:", stdout, StringComparison.Ordinal);
        Assert.Contains("global.json", stdout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_worker_that_replaces_global_json_with_a_fifo_trips_the_trust_check_without_hangingAsync()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "mkfifo is Unix only");

        string root = RunAsyncGolden.NewRoot();
        string scratch = NewScratch();
        try
        {
            string marker = Path.Combine(scratch, "gate-ran");
            string script = Path.Combine(scratch, "gate.sh");
            await WriteExecutableAsync(script, "#!/bin/sh\ntouch '" + marker + "'\nexit 0\n");
            RunAsyncGolden.WriteProfile(root, "test", GateProfile(script));
            const string worker = "rm -f global.json\nmkfifo global.json\n" + RunAsyncGolden.SuccessStream;

            Task<(int Code, string Stdout)> run = RunAsyncGolden.RunAsync(
                root, worker, _ => File.WriteAllText(Path.Combine(Directory.GetCurrentDirectory(), "global.json"), "{}"));
            (int code, string stdout) = await run.WaitAsync(TimeSpan.FromSeconds(45), TimeProvider.System, TestContext.Current.CancellationToken);

            Assert.Equal(5, code);
            Assert.False(File.Exists(marker));
            Assert.Contains("gate:     ERROR:", stdout, StringComparison.Ordinal);
            Assert.Contains("global.json", stdout, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
            Directory.Delete(scratch, recursive: true);
        }
    }

    [Fact]
    public async Task A_worker_that_replaces_global_json_with_a_directory_trips_the_trust_checkAsync()
    {
        string root = RunAsyncGolden.NewRoot();
        string scratch = NewScratch();
        string marker = Path.Combine(scratch, "gate-ran");
        string script = Path.Combine(scratch, "gate.sh");
        await WriteExecutableAsync(script, "#!/bin/sh\ntouch '" + marker + "'\nexit 0\n");
        RunAsyncGolden.WriteProfile(root, "test", GateProfile(script));
        const string worker = "rm -f global.json\nmkdir global.json\n" + RunAsyncGolden.SuccessStream;

        (int code, string stdout) = await RunAsyncGolden.RunAsync(
            root, worker, _ => File.WriteAllText(Path.Combine(Directory.GetCurrentDirectory(), "global.json"), "{}"));

        Assert.Equal(5, code);
        Assert.False(File.Exists(marker));
        Assert.Contains("gate:     ERROR:", stdout, StringComparison.Ordinal);
        Assert.Contains("global.json", stdout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_worker_that_creates_nuget_config_in_the_working_directory_trips_the_trust_checkAsync()
    {
        string root = RunAsyncGolden.NewRoot();
        string scratch = NewScratch();
        string marker = Path.Combine(scratch, "gate-ran");
        string script = Path.Combine(scratch, "gate.sh");
        await WriteExecutableAsync(script, "#!/bin/sh\ntouch '" + marker + "'\nexit 0\n");
        RunAsyncGolden.WriteProfile(root, "test", GateProfile(script));
        const string worker = "printf '<configuration/>' > nuget.config\n" + RunAsyncGolden.SuccessStream;

        (int code, string stdout) = await RunAsyncGolden.RunAsync(root, worker);

        Assert.Equal(5, code);
        Assert.False(File.Exists(marker));
        Assert.Contains("gate:     ERROR:", stdout, StringComparison.Ordinal);
        Assert.Contains("nuget.config", stdout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_worker_that_edits_Directory_Build_props_does_not_trip_the_trust_checkAsync()
    {
        string root = RunAsyncGolden.NewRoot();
        string scratch = NewScratch();
        string marker = Path.Combine(scratch, "gate-ran");
        string script = Path.Combine(scratch, "gate.sh");
        await WriteExecutableAsync(script, "#!/bin/sh\ntouch '" + marker + "'\nexit 0\n");
        RunAsyncGolden.WriteProfile(root, "test", GateProfile(script));
        const string worker = "printf '<Project/>' > Directory.Build.props\n" + RunAsyncGolden.SuccessStream;

        (int code, string stdout) = await RunAsyncGolden.RunAsync(root, worker);

        Assert.Equal(0, code);
        Assert.True(File.Exists(marker));
        Assert.Contains("gate:     clean after 1 round(s), findings 0", stdout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Round_two_uses_round_ones_gate_spec_even_when_profiles_json_changedAsync()
    {
        string root = RunAsyncGolden.NewRoot();
        string scratch = NewScratch();
        try
        {
            string scriptA = Path.Combine(scratch, "a.sh");
            await WriteExecutableAsync(scriptA, "#!/bin/sh\necho output-of-script-A\nexit 0\n");
            GateSpec round1Spec = GateSpec.FromProfile(GateProfile(scriptA), scratch)!;

            // profiles.json now names script B; round 2 must still run the spec round 1 resolved (script A).
            string scriptB = Path.Combine(scratch, "b.sh");
            await WriteExecutableAsync(scriptB, "#!/bin/sh\necho output-of-script-B\nexit 0\n");
            RunAsyncGolden.WriteProfile(root, "test", GateProfile(scriptB));

            GateContext context = new(
                ChainId: "chain1",
                Round: 2,
                Counts: [3],
                ChainCostUsd: 0m,
                OriginalTask: "do nothing",
                OriginalName: "golden",
                Feedback: new Gate.GateResult(Outcome: "findings", ExitCode: 1, Count: 3, ReportPath: null, Feedback: "feedback", Error: null, Duration: TimeSpan.Zero),
                Specs: [round1Spec]);

            (int code, string stdout) = await RunAsyncGolden.RunAsync(root, RunAsyncGolden.SuccessStream, gateContext: context);

            Assert.Equal(0, code);
            string runDir = RunAsyncGolden.RunDirFrom(stdout);
            Assert.EndsWith("-golden-gate2", runDir, StringComparison.Ordinal);

            JsonObject gateJson = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(runDir, "gate.json"), TestContext.Current.CancellationToken))!.AsObject();
            Assert.Equal(["sh", scriptA], gateJson["command"]!.AsArray().Select(n => n!.GetValue<string>()), StringComparer.Ordinal);
            string log = await File.ReadAllTextAsync(Path.Combine(runDir, "gate.log"), TestContext.Current.CancellationToken);
            Assert.Contains("output-of-script-A", log, StringComparison.Ordinal);
            Assert.DoesNotContain("output-of-script-B", log, StringComparison.Ordinal);

            JsonObject gate = RunAsyncGolden.Summary(runDir)["gate"]!.AsObject();
            Assert.Equal(2, gate["round"]!.GetValue<int>());
            Assert.Equal("chain1", gate["chain_id"]!.GetValue<string>());
            Assert.Equal("clean", gate["decision"]!.GetValue<string>());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
            Directory.Delete(scratch, recursive: true);
        }
    }

    [Fact]
    public async Task Continue_from_a_gate_round_cuts_the_task_at_the_gate_headingAsync()
    {
        string root = RunAsyncGolden.NewRoot();
        string scratch = NewScratch();
        string script = await WriteSequenceScriptAsync(scratch, (1, 3), (1, 2), (1, 1));
        RunAsyncGolden.WriteProfile(root, "test", GateProfile(script));
        _ = await RunAsyncGolden.RunAsync(root, RunAsyncGolden.SuccessStream, o => o.GateMaxRounds = 2);
        string[] names = RunDirNames(root);
        string round2Dir = Path.Combine(root, "runs", names.Single(n => n.EndsWith("-golden-gate2", StringComparison.Ordinal)));
        await Task.Delay(TimeSpan.FromMilliseconds(1100), TimeProvider.System, TestContext.Current.CancellationToken);

        (int code, string stdout) = await RunAsyncGolden.RunAsync(root, RunAsyncGolden.SuccessStream,
            o => { o.TaskFile = null; o.Name = null; o.ContinueFrom = round2Dir; o.NoGate = true; });

        Assert.Equal(0, code);
        string runDir = RunAsyncGolden.RunDirFrom(stdout);
        string task = await File.ReadAllTextAsync(Path.Combine(runDir, "task.md"), TestContext.Current.CancellationToken);
        Assert.DoesNotContain(Launcher.GateHeading, task, StringComparison.Ordinal);
        Assert.Contains(Launcher.ContinuationHeading, task, StringComparison.Ordinal);
        Assert.Equal(1, CountOccurrences(task, "do nothing"));
    }

    /// <summary>
    /// P3-08 (W3): a profile without a gate never excuses a refused permission request, whatever the report says and
    /// whether or not the gate is still to run: the round stays permission-denied and exits 1 (no gate, its own code).
    /// </summary>
    [Fact]
    public void W3_a_run_with_a_refusal_and_no_gate_configured_stays_permission_denied()
    {
        Outcome outcome = RefusalStatusTests.Refused();

        foreach (bool pending in (bool[])[false, true])
        {
            foreach (bool clean in (bool[])[false, true])
            {
                Assert.Equal(RunEnd.PermissionDenied, outcome.RefusalStatus(RunEnd.Success, gates: false, gatePending: pending, gateClean: clean, report: RefusalStatusTests.Covering));
            }
        }

        Assert.Equal(1, Launcher.ChainExitCode(lastGate: null, RunEnd.ExitCode(RunEnd.PermissionDenied)));
    }
}
