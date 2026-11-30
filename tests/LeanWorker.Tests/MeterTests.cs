using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

public class MeterTests
{
    private const string BookJson = """
        { "rates": {"USD": 1}, "models": { "anthropic/m": { "input": 1000000, "output": 0 } } }
        """;

    private static PriceBook Book() => PriceBook.FromJson(JsonNode.Parse(BookJson)!.AsObject());

    [Fact]
    public void Wraps_up_at_the_share_and_reports_the_cap_once()
    {
        string dir = Directory.CreateTempSubdirectory().FullName;
        Meter meter = new(Book(), "anthropic", dir, budget: 10, wrapUpAt: 0.5m, "HANDOFF please");
        Assert.False(meter.Add(new Usage("1", "m", 4, 0, 0, 0, 0, 0)));
        Assert.False(meter.WrappedUp);
        Assert.False(meter.Add(new Usage("2", "m", 2, 0, 0, 0, 0, 0)));
        Assert.True(meter.WrappedUp);
        Assert.Contains("HANDOFF please", File.ReadAllText(meter.WrapUpFile), StringComparison.Ordinal);
        Assert.True(meter.Add(new Usage("3", "m", 5, 0, 0, 0, 0, 0)));
        Assert.False(meter.Add(new Usage("4", "m", 1, 0, 0, 0, 0, 0)));
        Assert.Equal(12m, meter.Spent);
    }

    [Fact]
    public void A_call_reported_twice_counts_once()
    {
        Meter meter = new(Book(), "anthropic", Directory.CreateTempSubdirectory().FullName, 100, wrapUpAt: null, string.Empty);
        _ = meter.Add(new Usage("1", "m", 1, 0, 0, 0, 0, 0));
        _ = meter.Add(new Usage("1", "m", 3, 0, 0, 0, 0, 0));
        Assert.Equal(3m, meter.Spent);
        _ = Assert.Single(meter.Calls());
    }

    // ---- the no-usage stop (spec C6, W6; issue #185)

    private static FillGauge Gauge() => new(new ModelLimit(Input: null, 100000, "server"), "anthropic/m", 0.4);

    private static Meter WithGauge(FillGauge gauge, decimal budget = 100) =>
        new(Book(), "anthropic", Directory.CreateTempSubdirectory().FullName, budget, wrapUpAt: null, string.Empty, gauge);

    private static StepTokens Numbers(long input) => new(input, 0, 0, 0, 0);

    [Fact]
    public void The_no_usage_stop_fires_once_at_the_third_step_in_a_row_and_not_before()
    {
        FillGauge gauge = Gauge();
        Meter meter = WithGauge(gauge);
        _ = gauge.Step(Numbers(1000));

        List<bool> stops = [];
        foreach (StepTokens? step in new[] { null, new StepTokens(0, 0, 0, 0, 0), null, null })
        {
            _ = gauge.Step(step);
            stops.Add(meter.StopForNoUsage());
        }

        Assert.Equal([false, false, true, false], stops);
        Assert.True(meter.NoUsageStopped);
        Assert.False(meter.CapReached);
    }

    [Fact]
    public void Two_steps_without_numbers_then_one_with_then_two_more_do_not_stop()
    {
        FillGauge gauge = Gauge();
        Meter meter = WithGauge(gauge);

        List<bool> stops = [];
        foreach (StepTokens? step in new[] { null, null, Numbers(500), null, null })
        {
            _ = gauge.Step(step);
            stops.Add(meter.StopForNoUsage());
        }

        Assert.DoesNotContain(true, stops);
        Assert.False(meter.NoUsageStopped);
        Assert.Equal(2, gauge.Reading.NoUsageStepsMax);
    }

    [Fact]
    public void W6_once_the_cap_is_reached_the_no_usage_stop_does_not_fire()
    {
        FillGauge gauge = Gauge();
        Meter meter = WithGauge(gauge, budget: 1);
        Assert.True(meter.Add(new Usage("1", "m", 1, 0, 0, 0, 0, 0)));

        for (int i = 0; i < 3; i++)
        {
            _ = gauge.Step(tokens: null);
        }

        Assert.True(gauge.NoUsageRun);
        Assert.False(meter.StopForNoUsage());
        Assert.False(meter.NoUsageStopped);
    }

    [Fact]
    public void A_meter_without_a_gauge_never_stops_for_no_usage()
    {
        Meter meter = new(Book(), "anthropic", Directory.CreateTempSubdirectory().FullName, 100, wrapUpAt: null, string.Empty);

        Assert.False(meter.StopForNoUsage());
        Assert.False(meter.NoUsageStopped);
    }

    /// <summary>
    /// The stream thread completes the streak and asks for the stop while status writes read the gauge and the meter:
    /// many threads each take a step without numbers and ask, the writers read in a fixed number of rounds, and all
    /// start at one signal (no sleeps). The stop is granted exactly once whatever the interleaving; each writer's
    /// reads of the live <c>no_usage_steps</c> never go down (a streak without a step with numbers only grows); and
    /// a writer that sees the stop granted then reads a streak of at least <see cref="NoUsageRule.Steps"/> (the stop
    /// is granted only after the step that completes the streak). The last two hold for every interleaving, so a
    /// gauge that published a step in two writes, or a meter that granted the stop early, can fail them.
    /// </summary>
    [Fact]
    public async Task The_stop_fires_once_when_stream_steps_and_status_writes_raceAsync()
    {
        const int Steppers = 16;
        const int Writers = 4;
        const int Reads = 2000;
        FillGauge gauge = Gauge();
        Meter meter = WithGauge(gauge);
        int granted = 0;
        int wentDown = 0;
        int stoppedEarly = 0;

        await RunTogetherAsync(Steppers + Writers, thread =>
        {
            if (thread < Steppers)
            {
                _ = gauge.Step(tokens: null);
                if (meter.StopForNoUsage())
                {
                    _ = Interlocked.Increment(ref granted);
                }

                return;
            }

            int last = 0;
            for (int i = 0; i < Reads; i++)
            {
                JsonObject live = [];
                meter.AddLiveFillTo(live);
                int steps = live["no_usage_steps"]!.GetValue<int>();
                if (steps < last)
                {
                    _ = Interlocked.Increment(ref wentDown);
                }

                last = steps;
                // The stop flag first, the streak after it: the streak only grows, so a granted stop must see >= 3.
                if (meter.NoUsageStopped && meter.FillReading.NoUsageSteps < NoUsageRule.Steps)
                {
                    _ = Interlocked.Increment(ref stoppedEarly);
                }
            }
        });

        Assert.Equal(1, granted);
        Assert.Equal(0, wentDown);
        Assert.Equal(0, stoppedEarly);
        Assert.True(meter.NoUsageStopped);
        Assert.Equal(Steppers, gauge.NoUsageSteps);
        Assert.False(meter.StopForNoUsage());
    }

    private static async Task RunTogetherAsync(int threads, Action<int> work)
    {
        using ManualResetEventSlim go = new(initialState: false);
        List<Task> tasks = [];
        for (int thread = 0; thread < threads; thread++)
        {
            int index = thread;
            tasks.Add(Task.Factory.StartNew(
                () =>
                {
                    go.Wait(TestContext.Current.CancellationToken);
                    work(index);
                },
                TestContext.Current.CancellationToken,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default));
        }

        go.Set();
        await Task.WhenAll(tasks);
    }
}
