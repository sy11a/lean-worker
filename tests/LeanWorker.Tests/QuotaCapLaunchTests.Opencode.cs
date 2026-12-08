using System.Globalization;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The same classification on the v1 opencode runtime, whose <c>IsError</c> is also set by any non-zero exit: only the
/// stream's own error event is the harness's error report, so a local crash on a busy pool is not a cap death.
/// </summary>
public sealed partial class QuotaCapLaunchTests
{
    private const string OpencodeText = """{"type":"text","sessionID":"ses_1","part":{"messageID":"a","text":"partly done"}}""";

    private const string OpencodeStep = """{"type":"step_finish","sessionID":"ses_1","part":{"id":"p1","type":"step-finish","reason":"stop","cost":0,"tokens":{"input":100,"output":10,"reasoning":0,"cache":{"read":0,"write":0}}}}""";

    private const string OpencodeError = """{"type":"error","sessionID":"ses_1","error":{"name":"APIError","data":{"message":"usage limit reached"}}}""";

    private async Task<Launched> LaunchOpencodeAsync(int exitCode, bool errorEvent, string after)
    {
        string[] lines = errorEvent ? [OpencodeText, OpencodeStep, OpencodeError] : [OpencodeText, OpencodeStep];
        string script = "cat <<'EOF'\n" + string.Join('\n', lines) + "\nEOF\nexit " + exitCode.ToString(CultureInfo.InvariantCulture) + "\n";
        Launched run = await LaunchAsync(script, after, configure: o => o.Runtime = "opencode", stubName: "opencode");
        Assert.Equal("opencode", Json.Str(run.Summary, "runtime"));
        Assert.Equal(exitCode, run.Summary["exit_code"]!.GetValue<int>());
        return run;
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    public async Task An_opencode_error_event_on_a_capped_pool_is_classified_whatever_the_exit_codeAsync(int exitCode)
    {
        Launched run = await LaunchOpencodeAsync(exitCode, errorEvent: true, QuotaServer.MinimaxUsed(92, 10, FiveHourReset, WeeklyReset));

        Assert.Equal("error", Json.Str(run.Summary, "status"));
        Assert.Equal(2, run.Requests);
        JsonObject cap = run.Summary["quota_cap"]!.AsObject();
        Assert.Equal(["window", "percent", "resets_at"], cap.Select(kv => kv.Key), StringComparer.Ordinal);
        Assert.Equal("5h", Json.Str(cap, "window"));
        Assert.Equal(92m, Json.Dec(cap, "percent"));
        Assert.Equal(Local(FiveHourReset).ToString("o"), Json.Str(cap, "resets_at"));
        Assert.Contains($"- quota cap: 5h at 92% (resets {Minute(FiveHourReset)})", run.EvidenceLines, StringComparer.Ordinal);
        Assert.Equal(Other, Json.Str(run.Summary, "escalate_to"));
        Assert.Contains($"(skipped mmx: 5h at 92% capped (resets {Minute(FiveHourReset)}); ", Escalate(run).Line, StringComparison.Ordinal);
        _ = Assert.Single(run.Lines, l => l.StartsWith("resume after reset:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_opencode_error_event_without_a_reset_time_is_classified_with_window_and_percent_onlyAsync()
    {
        Launched run = await LaunchOpencodeAsync(0, errorEvent: true, QuotaServer.MinimaxUsed(92, 10));

        JsonObject cap = run.Summary["quota_cap"]!.AsObject();
        Assert.Equal(["window", "percent"], cap.Select(kv => kv.Key), StringComparer.Ordinal);
        Assert.Contains("- quota cap: 5h at 92%", run.EvidenceLines, StringComparer.Ordinal);
        Assert.DoesNotContain(run.Lines, l => l.StartsWith("resume after reset:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_opencode_crash_after_a_text_step_is_not_classified_on_a_capped_poolAsync()
    {
        // The twin of the exit-3 error-event row above, minus the event: the exit code alone sets IsError, and the
        // text step gives the run a result, so it ends "error" with every other gate condition met.
        Launched run = await LaunchOpencodeAsync(3, errorEvent: false, QuotaServer.MinimaxUsed(99, 99, FiveHourReset, WeeklyReset));

        Assert.NotNull(run.Summary["quota_after"]);
        AssertUnclassified(run, "error");
        AssertTodaysEscalate(run);
    }
}
