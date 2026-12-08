using System.Net;
using System.Reflection;
using System.Runtime.Versioning;
using System.Text;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// #351: one tick of the run's guard re-check (<c>V2Client.SweepAsync</c>) for each kind of answer. The sweep has no
/// seam for its delay, so it is started by reflection and the three answers wait out one real
/// <see cref="V2Client.SweepStep"/> side by side (about 30 s). The blind-tick cap waits out four.
/// </summary>
[UnsupportedOSPlatform("windows")]
public sealed class V2SweepTests : IDisposable
{
    private readonly TempDirs _dirs = new();

    public void Dispose() => _dirs.Dispose();

    /// <summary>
    /// Answers every request the same way and says when the first one came.
    /// </summary>
    private sealed class OneAnswer(Func<HttpResponseMessage> answer) : HttpMessageHandler
    {
        public SemaphoreSlim Asked { get; } = new(0);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            _ = Asked.Release();
            return Task.FromResult(answer());
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Asked.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed record Tick(V2Client Client, OneAnswer Server, List<WorkerStop> Stops, Task Sweep);

    private Tick Start(OneAnswer server, CancellationToken cancellationToken)
    {
        string home = ResolvedPath.Of(_dirs.Create("lw-sweep-home"));
        string work = ResolvedPath.Of(_dirs.Create("lw-sweep-wt"));
        string runDir = ResolvedPath.Of(_dirs.Create("lw-sweep-run"));
        Options o = new()
        {
            Opencode2Server = V2Connection.ForTest(new Uri(FakeV2Server.Url), "pw", "lean-worker-opencode2.service", "2.4.2", server),
            OwnerTrack = "repo/sweep",
            Opencode2Home = V2Home.Create(home, []),
            Opencode2Entry = new OpencodeVersion("2.4.2", string.Empty, string.Empty, string.Empty, new Dictionary<string, string>(StringComparer.Ordinal) { [V2WorkerChecks.GuardName] = "sha256-x" }),
            Opencode2PasswordFile = Path.Combine(home, "server.password"),
        };
        RunSpec spec = new(
            RunDir: runDir, Provider: "anthropic", Model: "claude-haiku-4-5", Effort: "medium", Variant: null, Tools: ["Read"],
            Allowed: [], Denied: [], Budget: 2m, WrapUp: false, PermissionMode: "acceptEdits",
            McpConfig: null, SystemFile: null, ReplaceSystemPrompt: false, Mode: "bare", CacheTtl: "5m", KeepClaudeMd: true,
            KeepMemory: true, KeepHooks: false, KeepUserEnv: false, ClaudeSettings: null, ProviderInfo: new Provider("anthropic", o: null));
        V2Client client = V2Client.For(o, spec, work, Path.Combine(runDir, "stderr.txt"))!;
        List<WorkerStop> stops = [];
        MethodInfo sweep = typeof(V2Client).GetMethod("SweepAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Task running = (Task)sweep.Invoke(client, [(Action<WorkerStop>)stops.Add, cancellationToken])!;
        return new Tick(client, server, stops, running);
    }

    [Fact]
    public async Task One_sweep_tick_rides_out_a_dead_server_and_a_5xx_and_stops_the_run_on_a_definitive_refusalAsync()
    {
        using CancellationTokenSource end = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using OneAnswer down = new(() => throw new HttpRequestException("connection refused"));
        using OneAnswer failing = new(() => Json(HttpStatusCode.ServiceUnavailable, "{}"));
        // 200 for the asked location, with no plugin at all: the guard is gone.
        string? location = null;
        using OneAnswer gone = new(() => Json(HttpStatusCode.OK, "{\"location\":{\"directory\":\"" + location + "\"},\"data\":[]}"));
        Tick ridesDown = Start(down, end.Token);
        Tick rides5xx = Start(failing, end.Token);
        location = "/nonexistent";
        Tick lost = Start(gone, end.Token);

        TimeSpan limit = V2Client.SweepStep + TimeSpan.FromSeconds(20);
        Assert.True(await down.Asked.WaitAsync(limit, TestContext.Current.CancellationToken), "no tick reached the dead server");
        Assert.True(await failing.Asked.WaitAsync(limit, TestContext.Current.CancellationToken), "no tick reached the 5xx server");
        await lost.Sweep.WaitAsync(limit, TimeProvider.System, TestContext.Current.CancellationToken);
        // The ride-outs handle their answer before they wait for the next tick.
        await Task.Delay(TimeSpan.FromSeconds(1), TimeProvider.System, TestContext.Current.CancellationToken);

        Assert.False(ridesDown.Sweep.IsCompleted, "the sweep ended on a server that did not answer");
        Assert.False(rides5xx.Sweep.IsCompleted, "the sweep ended on a 5xx");
        Assert.Null(ridesDown.Client.GuardLost);
        Assert.Null(rides5xx.Client.GuardLost);
        Assert.Empty(ridesDown.Stops);
        Assert.Empty(rides5xx.Stops);
        Assert.StartsWith("the guard re-check failed during the run", lost.Client.GuardLost, StringComparison.Ordinal);
        Assert.Equal([WorkerStop.MeteringFailure], lost.Stops);

        await end.CancelAsync();
        await Task.WhenAll(ridesDown.Sweep, rides5xx.Sweep).WaitAsync(limit, TimeProvider.System, TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// The ride-out's bound (<see cref="V2Client.MaxBlindTicks"/>): three consecutive ticks without an answer leave the
    /// run going, the fourth stops it. Four real ticks, about two minutes.
    /// </summary>
    [Fact]
    public async Task The_fourth_consecutive_tick_without_an_answer_stops_the_run_and_the_third_does_notAsync()
    {
        using CancellationTokenSource end = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        int asked = 0;
        // A dead server and a 5xx in turn: both count to the same run of blind ticks.
        using OneAnswer silent = new(() => ++asked % 2 is 1 ? throw new HttpRequestException("connection refused") : Json(HttpStatusCode.ServiceUnavailable, "{}"));
        Tick tick = Start(silent, end.Token);
        TimeSpan limit = V2Client.SweepStep + TimeSpan.FromSeconds(20);

        for (int i = 1; i <= 3; i++)
        {
            Assert.True(await silent.Asked.WaitAsync(limit, TestContext.Current.CancellationToken), "no tick " + i.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        // The third answer is handled before the sweep waits for the next tick.
        await Task.Delay(TimeSpan.FromSeconds(1), TimeProvider.System, TestContext.Current.CancellationToken);
        Assert.False(tick.Sweep.IsCompleted, "the sweep ended after three blind ticks");
        Assert.Null(tick.Client.GuardLost);
        Assert.Empty(tick.Stops);

        await tick.Sweep.WaitAsync(limit, TimeProvider.System, TestContext.Current.CancellationToken);

        Assert.Equal(4, asked);
        Assert.StartsWith("the guard re-check got no answer from the opencode 2 server for 4 consecutive ticks", tick.Client.GuardLost, StringComparison.Ordinal);
        Assert.Equal([WorkerStop.MeteringFailure], tick.Stops);
    }
}
