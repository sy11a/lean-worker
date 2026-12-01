using System.Globalization;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// Spec T6, S1 (plan P3-06): <c>LeanWorker opencode2 unit --sweep-timer</c> prints the daily sweep's timer and service
/// (<see cref="SweepTimerText"/>) from its inputs only: the timer is daily and <c>Persistent=true</c>, the service a
/// oneshot running <c>&lt;launcher&gt; sweep-runs --apply</c> with the state directory pinned.
/// </summary>
public sealed class SweepTimerTextTests
{
    private const string Launcher = "/opt/lean-worker/LeanWorker";
    private const string State = "/home/u/.local/state/lean-worker";

    private static readonly SweepTimerText.Inputs _inputs = new(Launcher, State);

    private static string[] Lines(string text) => text.Split('\n');

    [Fact]
    public void The_timer_is_daily_and_persistent_and_starts_the_service()
    {
        string[] lines = Lines(SweepTimerText.Timer());

        Assert.Contains("[Timer]", lines, StringComparer.Ordinal);
        Assert.Contains("OnCalendar=daily", lines, StringComparer.Ordinal);
        Assert.Contains("Persistent=true", lines, StringComparer.Ordinal);
        Assert.Contains("Unit=lean-worker-sweep-runs.service", lines, StringComparer.Ordinal);
        Assert.Contains("WantedBy=timers.target", lines, StringComparer.Ordinal);
        Assert.EndsWith("\n", SweepTimerText.Timer(), StringComparison.Ordinal);
    }

    [Fact]
    public void The_service_is_a_oneshot_of_sweep_runs_apply_with_the_state_directory_pinned()
    {
        string[] lines = Lines(SweepTimerText.Service(_inputs));

        Assert.Contains("[Service]", lines, StringComparer.Ordinal);
        Assert.Contains("Type=oneshot", lines, StringComparer.Ordinal);
        Assert.Contains("ExecStart=" + Launcher + " sweep-runs --apply", lines, StringComparer.Ordinal);
        Assert.Contains("Environment=LEAN_WORKER_STATE_DIR=" + State, lines, StringComparer.Ordinal);
        _ = Assert.Single(lines, l => l.StartsWith("ExecStart=", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, l => l.Contains("--older-than-days", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("relative/LeanWorker", State)]
    [InlineData("/opt/has space/LeanWorker", State)]
    [InlineData("/opt/../LeanWorker", State)]
    [InlineData(Launcher, "/home/u/state;rm")]
    [InlineData(Launcher, "/home/u/./state")]
    [InlineData(Launcher, "state")]
    public void A_path_that_is_not_plain_and_absolute_is_refused(string launcher, string state) =>
        _ = Assert.Throws<LaunchException>(() => SweepTimerText.Service(new SweepTimerText.Inputs(launcher, state)));

    [Fact]
    public async Task Opencode2_unit_sweep_timer_prints_the_service_then_the_timer_and_writes_nothingAsync()
    {
        await using StringWriter output = new(CultureInfo.InvariantCulture);
        await using StringWriter error = new(CultureInfo.InvariantCulture);

        int code = await Opencode2Command.RunAsync(["unit", "--sweep-timer"], output, error,
            unit: () => throw new InvalidOperationException("the server's unit inputs were read"), sweepTimer: () => _inputs);

        Assert.Equal(0, code);
        Assert.Equal(string.Empty, error.ToString());
        string text = output.ToString();
        Assert.Equal(SweepTimerText.Build(_inputs), text);
        Assert.StartsWith("# lean-worker-sweep-runs.service\n", text, StringComparison.Ordinal);
        int service = text.IndexOf("Type=oneshot", StringComparison.Ordinal);
        int timer = text.IndexOf("# lean-worker-sweep-runs.timer\n", StringComparison.Ordinal);
        Assert.True(service > 0 && timer > service, text);
        Assert.Contains("OnCalendar=daily", text[timer..], StringComparison.Ordinal);
    }
}
