using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// Golden tests of Launcher.RunAsync against a stub "claude" executable (mode bare, Anthropic model, dummy key).
/// /// They pin the printed result block, summary.json, the runs.jsonl row and the run dir's files, so a refactor
/// of /// RunAsync cannot change behaviour unnoticed. Only volatile parts (paths, durations, timestamps) are
/// normalized.
/// </summary>
internal static partial class RunAsyncGolden
{
    public const string Notes = "golden notes";

    public const string SuccessStream = """
        printf '%s\n' '{"type":"result","subtype":"success","terminal_reason":"completed","is_error":false,"result":"DONE","session_id":"s1","total_cost_usd":0.01,"num_turns":1,"permission_denials":[]}'
        """;

    public const string ErrorStream = """
        printf '%s\n' '{"type":"result","subtype":"error_during_execution","is_error":true,"result":"it broke","session_id":"s2","total_cost_usd":0.0002,"num_turns":1,"permission_denials":[]}'
        """;

    /// <summary>
    /// Writes &lt;root&gt;/profiles.json with one profile, so a LaunchRun under test resolves a profile (and its
    /// "gate" key) without going through --profile defaults.
    /// </summary>
    public static void WriteProfile(string root, string name, JsonObject profile)
    {
        JsonObject doc = new() { ["defaultProfile"] = name, ["profiles"] = new JsonObject { [name] = profile } };
        File.WriteAllText(Path.Combine(root, "profiles.json"), doc.ToJsonString());
    }

    public static readonly string[] SummaryKeys =
    [
        "schema_version", "timestamp", "name", "run_dir", "profile", "runtime", "provider", "model", "model_reason", "effort",
        "mode", "billing", "cache_ttl", "hooks", "status", "subtype", "terminal_reason", "exit_code", "num_turns", "api_calls",
        "duration_ms", "total_cost_usd", "reported_cost_usd", "budget_usd", "wrap_up_usd", "wrapped_up", "hook_checks",
        "continued_from", "escalate_to", "worktree", "gate", "model_traits", "tokens", "context_first_call", "first_call_cache_read",
        "first_call_cache_read_share", "context_peak", "permission_denials", "write_scope", "changed_files", "out_of_scope",
        "session_id", "quota_before", "quota_after", "quota_used_pct", "notes", "base_commit", "base_diff_stat", "continuesFrom", "generation", "owner_track", "fill", "fill_max", "no_usage_steps_max", "evidence_lines",
    ];

    /// <summary>
    /// The report.md a run writes: the worker's text, then the evidence block built from the summary's own
    /// <c>evidence_lines</c>. A crashed run has no worker text, so the block stands alone.
    /// </summary>
    public static string ReportWithEvidence(string workerText, JsonObject summary) =>
        EvidenceBlock.Render(workerText, summary["evidence_lines"]!.AsArray().Select(n => n!.GetValue<string>()).ToList());

    public const string BareWrapUpNote = "bare mode skips hooks, so wrap-up is off; the budget is still enforced";

    private static string Sha12(string content) =>
        Convert.ToHexString(SHA256.HashData(new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(content)), 0, 6).ToLowerInvariant();

    public static string SystemPath(string root) => Path.Combine(root, "system", $"{Sha12(Notes)}.md");

    /// <summary>
    /// The user context-line.json of every launch through <see cref="RunAsync"/> (in a config dir of the call's own,
    /// so the machine's own file never reaches a test): windows for the fictional models the tests run, which the
    /// shipped file does not list (spec C5 refuses a launch without a known limit).
    /// </summary>
    internal const string TestWindows =
        """{"schema": 1, "models": {"anthropic/claude-sonnet-9-9": {"window": 200000}, "minimax/MiniMax-M3": {"window": 200000}, "mmx/m1": {"window": 200000}, "mmx/m2": {"window": 200000}, "plain/p1": {"window": 200000}}}""";

    private static string Stub(string script, string name = "claude")
    {
        string dir = Directory.CreateTempSubdirectory("lw-stub").FullName;
        string path = Path.Combine(dir, name);
        File.WriteAllText(path, "#!/bin/sh\ncat >/dev/null\n" + script);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        return dir;
    }

    public static string NewRoot()
    {
        string root = Directory.CreateTempSubdirectory("lw-runs").FullName;
        File.WriteAllText(Path.Combine(root, "project.md"), Notes, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.WriteAllText(Path.Combine(root, "task.md"), "do nothing");
        return root;
    }

    /// <summary>
    /// The stub's script: <paramref name="shell"/> first (in the launcher's working directory), then <paramref name="stream"/>.
    /// </summary>
    public static string Worker(string shell, string stream = SuccessStream) => shell + "\n" + stream;

    /// <summary>
    /// The options hook that tracks the run's working directory for cleanup, then runs <paramref name="prepare"/> inside it
    /// (so it can create the files the worker will tamper with) and <paramref name="configure"/> on the options.
    /// </summary>
    public static Action<Options> Tracking(TempDirs dirs, Action? prepare = null, Action<Options>? configure = null)
    {
        return o =>
        {
            dirs.Track(Directory.GetCurrentDirectory());
            prepare?.Invoke();
            configure?.Invoke(o);
        };
    }

    /// <summary>
    /// Runs RunAsync with the stub on PATH; returns the exit code and stdout, or rethrows what RunAsync throws. The
    /// run index points at <paramref name="stateDir"/> (LEAN_WORKER_STATE_DIR) or, without one, at a temp directory
    /// of this call. <paramref name="environment"/> sets (or, with a null value, removes) more variables for the
    /// call, after the index folder is set, so a test can move or remove the index variable too; HOME and the XDG
    /// folders are then moved into a temp folder unless they already point into one (<see cref="IsolatedHome"/>);
    /// <paramref name="stubName"/> is the executable the script is written as (claude, or opencode).
    /// </summary>
    public static async Task<(int Code, string Stdout)> RunAsync(string root, string script, Action<Options>? configure = null, string? apiKey = "dummy-test-key",
        GateContext? gateContext = null, string? stateDir = null, (string Name, string? Value)[]? environment = null, string stubName = "claude")
    {
        using StateDirScope state = new(stateDir);
        string configDir = Directory.CreateTempSubdirectory("lw-config").FullName;
        await File.WriteAllTextAsync(Path.Combine(configDir, ContextLine.FileName), TestWindows, TestContext.Current.CancellationToken);
        using EnvScope config = new((ConfigDir.OverrideVariable, configDir));
        using EnvScope extra = new(environment ?? []);
        // Review m7: HOME and the cache in temp folders too, so no run reads the real runtime.json or v1 folders.
        using IsolatedHome home = new();
        string? oldPath = Environment.GetEnvironmentVariable("PATH");
        string? oldKey = Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY");
        string oldCwd = Directory.GetCurrentDirectory();
        string cleanCwd = Directory.CreateTempSubdirectory("lw-cwd").FullName;
        await using StringWriter outWriter = new();
        TextWriter oldOut = Console.Out;
        try
        {
            Environment.SetEnvironmentVariable("PATH", Stub(script, stubName) + Path.PathSeparator + oldPath);
            Environment.SetEnvironmentVariable("ANTHROPIC_API_KEY", apiKey);
            Directory.SetCurrentDirectory(cleanCwd);
            Console.SetOut(outWriter);
            // NOTE (s3fr3): this default Model (--model) is a chain of one and BYPASSES a role's chain (Z50); a row meant to
            // exercise a role chain must clear it (o.Model = null) in its configure callback.
            Options o = new() { TaskFile = Path.Combine(root, "task.md"), RunsRoot = root, Model = "anthropic/claude-haiku-4-5", Mode = "bare", Name = "golden" };
            // P3-09: a v2 run's wake is sent once with no wait and never through a real msg-relay; a test may set its own.
            WakeSeams.NoWait(o);
            configure?.Invoke(o);
            // A gate context runs that one round directly (as the launcher's loop would build it), so a test can
            // hand a later round a spec that differs from what profiles.json now says.
            int code = gateContext is null ? await Launcher.RunAsync(o) : await new LaunchRun(o, gateContext).RunAsync();
            return (code, outWriter.ToString());
        }
        finally
        {
            Console.SetOut(oldOut);
            Directory.SetCurrentDirectory(oldCwd);
            Environment.SetEnvironmentVariable("PATH", oldPath);
            Environment.SetEnvironmentVariable("ANTHROPIC_API_KEY", oldKey);
            // Each folder in its own try: a cwd that cannot be deleted must not leak the config dir too.
            DeleteTempDir(cleanCwd);
            DeleteTempDir(configDir);
        }
    }

    /// <summary>
    /// Deletes a temp folder of a call; a leftover must not fail the test that already finished.
    /// </summary>
    internal static void DeleteTempDir(string dir)
    {
        try
        {
            Directory.Delete(dir, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A leftover temp directory must not fail the test that already finished.
        }
    }

    public static string RunDirFrom(string stdout) =>
        stdout.Split('\n').First(l => l.StartsWith("run:", StringComparison.Ordinal)).Split("run:", 2)[1].Trim();

    /// <summary>
    /// Paths become &lt;ROOT&gt; / &lt;RUN&gt;, the "0m00s" duration &lt;DUR&gt;, a run dir's timestamp &lt;TS&gt;, and the number on
    /// the evidence block's "- duration_ms: N" line &lt;MS&gt;.
    /// </summary>
    public static string Normalize(string text, string root)
    {
        string t = text.Replace("\r\n", "\n", StringComparison.Ordinal);
        t = Regex.Replace(t, Regex.Escape(Path.Combine(root, "runs")) + @"/\d{8}-\d{6}-([A-Za-z0-9._-]+)", "<RUN:$1>", RegexOptions.None, TimeSpan.FromSeconds(5));
        t = t.Replace(root, "<ROOT>", StringComparison.Ordinal);
        return MaskMs(DurationPattern().Replace(t, "<DUR>"));
    }

    /// <summary>
    /// The evidence block's "- duration_ms: N" number becomes &lt;MS&gt; (it differs between runs).
    /// </summary>
    private static string MaskMs(string text) => DurationMsPattern().Replace(text, "${head}<MS>");

    [GeneratedRegex(@"\b\d+m\d{2}s\b", RegexOptions.None, matchTimeoutMilliseconds: 5000)]
    private static partial Regex DurationPattern();

    [GeneratedRegex(@"(?m)^(?<head>\s*- duration_ms: )\d+", RegexOptions.None, matchTimeoutMilliseconds: 5000)]
    private static partial Regex DurationMsPattern();

    public static string Lines(params string[] lines) => string.Join('\n', lines) + "\n";

    /// <summary>
    /// The expected stdout: the given lines, then the evidence block the launcher prints last (heading and the
    /// run's own <c>evidence_lines</c>, read from that run's summary.json).
    /// </summary>
    public static string LinesWithEvidence(string stdout, params string[] lines)
    {
        JsonObject summary = Summary(RunDirFrom(stdout));
        IEnumerable<string> evidence = summary["evidence_lines"]!.AsArray().Select(n => n!.GetValue<string>());
        return MaskMs(Lines([.. lines, EvidenceBlock.Heading, .. evidence]));
    }

    public static JsonObject Summary(string runDir) => JsonNode.Parse(File.ReadAllText(Path.Combine(runDir, "summary.json")))!.AsObject();

    public static void AssertSummaryKeys(JsonObject summary) =>
        Assert.Equal(SummaryKeys, summary.Select(kv => kv.Key), StringComparer.Ordinal);

    public static void AssertFiles(string runDir, params string[] expected) =>
        Assert.Equal(expected, Directory.GetFiles(runDir).Select(f => Path.GetFileName(f)).Order(StringComparer.Ordinal), StringComparer.Ordinal);

    public static void AssertLedgerHasOneRowEqualTo(string root, JsonObject summary)
    {
        string[] rows = File.ReadAllLines(Path.Combine(root, "runs.jsonl"));
        string row = Assert.Single(rows);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(row), summary), row);
    }

    public static string[] Notes_(JsonObject s) => [.. s["notes"]!.AsArray().Select(n => n!.GetValue<string>())];

    public static string BareCommand(string root, string maxBudget = "2")
    {
        return
            "claude -p --bare --model claude-haiku-4-5 --effort medium --append-system-prompt-file " + SystemPath(root) +
            " --tools Read,Edit,Write,Glob,Grep,Bash --disallowedTools " + string.Join(' ', Launcher.DeniedFloor.Select(e => Runtimes.Quote(e))) +
            " --strict-mcp-config --permission-mode acceptEdits --max-budget-usd " + maxBudget +
            " --no-session-persistence --output-format stream-json --verbose --include-partial-messages";
    }
}
