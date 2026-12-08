using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// Issue #401 through whole launches: an error end of a quota-billed run whose after-reading has a window at or over
/// its maxPercent is classified (<c>quota_cap</c>, the evidence line), the escalate line skips the capped provider and
/// the resume line waits for the reset; every other end has no <c>quota_cap</c> and today's escalate line.
/// </summary>
[Collection("launcher-process-state")]
public sealed partial class QuotaCapLaunchTests : IDisposable
{
    [GeneratedRegex("^escalate: --continue-from \"(?<v>[^\"]+)\" ", RegexOptions.None, matchTimeoutMilliseconds: 5000)]
    private static partial Regex EscalateValue();

    private const string KeyEnv = "LW_TEST_CAP_KEY";
    private const long FiveHourReset = 1_796_749_200_000;
    private const long WeeklyReset = 1_797_267_600_000;
    private const string DefaultLimits = """{"5h":90,"weekly":85}""";
    private const string Chain = """["mmx/m1","mmx/m2","anthropic/claude-haiku-4-5"]""";
    private const string Other = "anthropic/claude-haiku-4-5";

    private readonly TempDirs _dirs = new();

    public void Dispose() => _dirs.Dispose();

    private static readonly string _low = QuotaServer.MinimaxUsed(10, 10);

    private sealed record Launched(string Stdout, JsonObject Summary, int Requests)
    {
        public string[] Lines => Stdout.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');

        public string[] EvidenceLines => [.. Summary["evidence_lines"]!.AsArray().Select(n => n!.GetValue<string>())];
    }

    /// <summary>
    /// One launch of the profile chain: the quota reads <paramref name="before"/> when the model is picked and
    /// <paramref name="after"/> (null: HTTP 500) once the worker ended.
    /// </summary>
    private async Task<Launched> LaunchAsync(string script, string? after, string? limits = DefaultLimits, string chain = Chain,
                                             string? before = null, Action<Options>? configure = null, string stubName = "claude")
    {
        await using QuotaServer server = new(before ?? _low, after);
        string root = RunAsyncGolden.NewRoot();
        string xdg = _dirs.Create("lw-cap-xdg");
        _ = Directory.CreateDirectory(Path.Combine(xdg, "lean-worker"));
        string maxPercent = limits is null ? string.Empty : ",\"maxPercent\":" + limits;
        await File.WriteAllTextAsync(Path.Combine(xdg, "lean-worker", "prices.json"), """
            {"rates":{"USD":1},
             "providers":{"mmx":{"billing":"subscription","anthropicBaseUrl":"http://127.0.0.1:1","keyEnv":"@KEY@","quota":{"adapter":"minimax","url":"@URL@"@MAX@}}},
             "models":{"mmx/m1":{"input":1,"output":1},"mmx/m2":{"input":1,"output":1},"anthropic/claude-haiku-4-5":{"input":1,"output":1}}}
            """.Replace("@KEY@", KeyEnv, StringComparison.Ordinal).Replace("@URL@", server.Url, StringComparison.Ordinal)
               .Replace("@MAX@", maxPercent, StringComparison.Ordinal), TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(root, "profiles.json"), "{\"profiles\":{\"p\":{\"model\":" + chain + "}}}", TestContext.Current.CancellationToken);

        (_, string stdout) = await RunAsyncGolden.RunAsync(root, script, o =>
        {
            o.Model = null;
            o.Profile = "p";
            o.Mode = "auto";
            configure?.Invoke(o);
        }, environment: [("XDG_CONFIG_HOME", xdg), ("XDG_CACHE_HOME", _dirs.Create("lw-cap-cache")), (KeyEnv, "k")], stubName: stubName);
        return new Launched(stdout, RunAsyncGolden.Summary(RunAsyncGolden.RunDirFrom(stdout)), server.Requests);
    }

    private static DateTimeOffset Local(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms).ToLocalTime();

    private static string Minute(long ms) => Local(ms).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    /// <summary>
    /// The run value the escalate line names: the run id or the run dir, whichever the launcher printed.
    /// </summary>
    private static (string Line, string Value) Escalate(Launched run)
    {
        string line = Assert.Single(run.Lines, l => l.StartsWith("escalate:", StringComparison.Ordinal));
        Match m = EscalateValue().Match(line);
        Assert.True(m.Success, line);
        string value = m.Groups["v"].Value;
        string runDir = RunAsyncGolden.RunDirFrom(run.Stdout);
        Assert.Contains(value, new[] { runDir, Path.GetFileName(runDir) }, StringComparer.Ordinal);
        return (line, value);
    }

    private static void AssertUnclassified(Launched run, string status)
    {
        Assert.Equal(status, run.Summary["status"]!.GetValue<string>());
        Assert.False(run.Summary.ContainsKey("quota_cap"), run.Summary.ToJsonString());
        Assert.DoesNotContain(run.EvidenceLines, l => l.StartsWith("- quota cap:", StringComparison.Ordinal));
        Assert.DoesNotContain(run.Lines, l => l.StartsWith("resume after reset:", StringComparison.Ordinal));
        Assert.DoesNotContain("capped", run.Stdout, StringComparison.Ordinal);
    }

    private static void AssertTodaysEscalate(Launched run)
    {
        (string line, string value) = Escalate(run);
        Assert.Equal($"escalate: --continue-from \"{value}\" --model mmx/m2 (next in the profile's chain; ask the operator first)", line);
        Assert.Equal("mmx/m2", Json.Str(run.Summary, "escalate_to"));
    }

    [Fact]
    public async Task A_cap_end_is_classified_skips_the_capped_provider_and_prints_the_resume_lineAsync()
    {
        Launched run = await LaunchAsync(RunAsyncGolden.ErrorStream, QuotaServer.MinimaxUsed(92, 10, FiveHourReset, WeeklyReset));

        Assert.Equal("error", Json.Str(run.Summary, "status"));
        Assert.Equal("m1", Json.Str(run.Summary, "model"));
        Assert.Equal(2, run.Requests);
        JsonObject cap = run.Summary["quota_cap"]!.AsObject();
        Assert.Equal(["window", "percent", "resets_at"], cap.Select(kv => kv.Key), StringComparer.Ordinal);
        Assert.Equal("5h", Json.Str(cap, "window"));
        Assert.Equal(92m, Json.Dec(cap, "percent"));
        Assert.Equal(Local(FiveHourReset).ToString("o"), Json.Str(cap, "resets_at"));
        Assert.Equal(1, run.Summary["schema_version"]!.GetValue<int>());
        Assert.Contains($"- quota cap: 5h at 92% (resets {Minute(FiveHourReset)})", run.EvidenceLines, StringComparer.Ordinal);

        Assert.Equal(Other, Json.Str(run.Summary, "escalate_to"));
        (string line, string value) = Escalate(run);
        Assert.Equal($"escalate: --continue-from \"{value}\" --model {Other} (skipped mmx: 5h at 92% capped (resets {Minute(FiveHourReset)}); ask the operator first)", line);

        int at = Array.IndexOf(run.Lines, line);
        string resume = run.Lines[at + 1];
        string when = Local(FiveHourReset).AddMinutes(2).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        Assert.StartsWith($"resume after reset: systemd-run --user --on-calendar \"{when}\" bash -c 'exec \"", resume, StringComparison.Ordinal);
        Assert.EndsWith($"\" --continue-from \"{value}\" --model {Other}' (print only, the launcher never relaunches itself; ask the operator first)", resume, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_cap_without_a_reset_time_has_no_resets_at_no_parenthetical_and_no_resume_lineAsync()
    {
        Launched run = await LaunchAsync(RunAsyncGolden.ErrorStream, QuotaServer.MinimaxUsed(92, 10));

        JsonObject cap = run.Summary["quota_cap"]!.AsObject();
        Assert.Equal(["window", "percent"], cap.Select(kv => kv.Key), StringComparer.Ordinal);
        Assert.Contains("- quota cap: 5h at 92%", run.EvidenceLines, StringComparer.Ordinal);
        (string line, string value) = Escalate(run);
        Assert.Equal($"escalate: --continue-from \"{value}\" --model {Other} (skipped mmx: 5h at 92% capped; ask the operator first)", line);
        Assert.DoesNotContain(run.Lines, l => l.StartsWith("resume after reset:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_capped_weekly_window_is_named_with_its_own_reset_timeAsync()
    {
        Launched run = await LaunchAsync(RunAsyncGolden.ErrorStream, QuotaServer.MinimaxUsed(10, 86, FiveHourReset, WeeklyReset));

        JsonObject cap = run.Summary["quota_cap"]!.AsObject();
        Assert.Equal("weekly", Json.Str(cap, "window"));
        Assert.Equal(86m, Json.Dec(cap, "percent"));
        Assert.Equal(Local(WeeklyReset).ToString("o"), Json.Str(cap, "resets_at"));
        Assert.Contains($"(skipped mmx: weekly at 86% capped (resets {Minute(WeeklyReset)}); ", Escalate(run).Line, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_cap_with_no_other_provider_in_the_chain_is_classified_and_offers_no_escalationAsync()
    {
        Launched run = await LaunchAsync(RunAsyncGolden.ErrorStream, QuotaServer.MinimaxUsed(92, 10, FiveHourReset), chain: """["mmx/m1","mmx/m2"]""");

        Assert.True(run.Summary.ContainsKey("quota_cap"));
        Assert.Null(run.Summary["escalate_to"]);
        Assert.DoesNotContain(run.Lines, l => l.StartsWith("escalate:", StringComparison.Ordinal) || l.StartsWith("resume after reset:", StringComparison.Ordinal));
    }

    [Theory]
    // The configured threshold decides, not a fixed 90: the same 60% and 92% readings fall either side of it.
    [InlineData("""{"5h":50}""", 60, true)]
    [InlineData("""{"5h":99}""", 92, false)]
    // No maxPercent at all: every window caps at 95.
    [InlineData(null, 94, false)]
    [InlineData(null, 95, true)]
    public async Task The_providers_own_maxPercent_decides_the_classificationAsync(string? limits, int used, bool capped)
    {
        Launched run = await LaunchAsync(RunAsyncGolden.ErrorStream, QuotaServer.MinimaxUsed(used, 10), limits);

        Assert.Equal("error", Json.Str(run.Summary, "status"));
        Assert.Equal(capped, run.Summary.ContainsKey("quota_cap"));
        if (capped)
        {
            Assert.Equal(Other, Json.Str(run.Summary, "escalate_to"));
        }
        else
        {
            AssertTodaysEscalate(run);
        }
    }

    [Fact]
    public async Task A_reading_below_the_thresholds_is_not_classified_and_keeps_todays_escalate_lineAsync()
    {
        Launched run = await LaunchAsync(RunAsyncGolden.ErrorStream, QuotaServer.MinimaxUsed(89, 84, FiveHourReset, WeeklyReset));

        Assert.NotNull(run.Summary["quota_after"]);
        AssertUnclassified(run, "error");
        AssertTodaysEscalate(run);
    }

    [Fact]
    public async Task A_failed_after_reading_is_not_classified_and_keeps_todays_escalate_lineAsync()
    {
        // The reading before the run is over the threshold, so only the missing after-reading keeps it unclassified.
        Launched run = await LaunchAsync(RunAsyncGolden.ErrorStream, after: null, chain: """["mmx/m1","mmx/m2"]""",
            before: QuotaServer.MinimaxUsed(99, 99), configure: o => o.Model = "mmx/m1");

        Assert.NotNull(run.Summary["quota_before"]);
        Assert.Null(run.Summary["quota_after"]);
        Assert.Equal(2, run.Requests);
        AssertUnclassified(run, "error");
    }

    [Fact]
    public async Task A_failed_after_reading_on_a_chain_keeps_todays_escalate_lineAsync()
    {
        Launched run = await LaunchAsync(RunAsyncGolden.ErrorStream, after: null);

        AssertUnclassified(run, "error");
        AssertTodaysEscalate(run);
    }

    [Theory]
    [InlineData(RunAsyncGolden.SuccessStream, "success")]
    [InlineData("exit 3", "crashed")]
    [InlineData("exit 0", "no-result")]
    public async Task An_end_that_is_not_the_harness_error_report_is_not_classified_on_a_capped_poolAsync(string script, string status)
    {
        Launched run = await LaunchAsync(script, QuotaServer.MinimaxUsed(99, 99, FiveHourReset, WeeklyReset));

        Assert.NotNull(run.Summary["quota_after"]);
        AssertUnclassified(run, status);
        if (status is "success")
        {
            Assert.DoesNotContain(run.Lines, l => l.StartsWith("escalate:", StringComparison.Ordinal));
        }
        else
        {
            AssertTodaysEscalate(run);
        }
    }

    [Fact]
    public async Task A_budget_end_is_not_classified_on_a_capped_poolAsync()
    {
        const string spend = """
            printf '%s\n' '{"type":"stream_event","event":{"type":"message_start","message":{"id":"m1","model":"m1","usage":{"input_tokens":1000000,"output_tokens":0,"cache_read_input_tokens":0,"cache_creation_input_tokens":0}}}}'
            printf '%s\n' '{"type":"result","subtype":"error_during_execution","is_error":true,"result":"it broke","session_id":"s2","num_turns":1,"permission_denials":[]}'
            sleep 30
            """;
        Launched run = await LaunchAsync(spend, QuotaServer.MinimaxUsed(99, 99), configure: o => o.MaxBudgetUsd = 0.01m);

        Assert.NotNull(run.Summary["quota_after"]);
        AssertUnclassified(run, "budget-exceeded");
        AssertTodaysEscalate(run);
    }

    [Fact]
    public async Task A_provider_with_no_quota_block_is_never_classifiedAsync()
    {
        Launched run = await LaunchAsync(RunAsyncGolden.ErrorStream, QuotaServer.MinimaxUsed(99, 99), configure: o => o.Model = Other);

        Assert.Equal("anthropic", Json.Str(run.Summary, "provider"));
        Assert.Null(run.Summary["quota_after"]);
        Assert.Equal(0, run.Requests);
        AssertUnclassified(run, "error");
    }
}
