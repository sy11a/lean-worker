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
    public void Reports_the_cap_once_and_spending_past_half_the_budget_no_longer_wraps_up()
    {
        string dir = Directory.CreateTempSubdirectory().FullName;
        Meter meter = new(Book(), "anthropic", dir, budget: 10, wrapUp: true, "HANDOFF please", Gauge());
        Assert.False(meter.Add(new Usage("1", "m", 4, 0, 0, 0, 0, 0)));
        Assert.False(meter.Add(new Usage("2", "m", 2, 0, 0, 0, 0, 0)));
        Assert.False(meter.CheckLine());
        Assert.False(meter.WrappedUp);
        Assert.False(File.Exists(meter.WrapUpFile));
        Assert.True(meter.Add(new Usage("3", "m", 5, 0, 0, 0, 0, 0)));
        Assert.False(meter.Add(new Usage("4", "m", 1, 0, 0, 0, 0, 0)));
        Assert.Equal(12m, meter.Spent);
        Assert.False(meter.WrappedUp);
    }

    // ---- the W1 wrap-up on the context line (Meter.CheckLine)

    private static Meter Lined(FillGauge? gauge, bool wrapUp = true, decimal budget = 10) =>
        new(Book(), "anthropic", Directory.CreateTempSubdirectory().FullName, budget, wrapUp, "HANDOFF please", gauge);

    [Fact]
    public void W1_a_step_below_the_line_writes_no_marker()
    {
        FillGauge gauge = Gauge();
        Meter meter = Lined(gauge);
        _ = gauge.Step(Numbers(39_999));

        Assert.False(meter.CheckLine());
        Assert.False(meter.WrappedUp);
        Assert.False(File.Exists(meter.WrapUpFile));
    }

    [Fact]
    public void W1_a_step_at_the_line_writes_the_marker_once_and_later_steps_over_it_do_not_again()
    {
        FillGauge gauge = Gauge();
        Meter meter = Lined(gauge);
        _ = gauge.Step(Numbers(10_000));
        Assert.False(meter.CheckLine());

        _ = gauge.Step(Numbers(40_000));
        Assert.True(meter.CheckLine());
        Assert.True(meter.WrappedUp);
        string first = File.ReadAllText(meter.WrapUpFile);

        _ = gauge.Step(Numbers(90_000));
        Assert.False(meter.CheckLine());
        _ = gauge.Step(tokens: null);
        Assert.False(meter.CheckLine());
        Assert.True(meter.WrappedUp);
        Assert.Equal(first, File.ReadAllText(meter.WrapUpFile));
    }

    [Fact]
    public void W1_a_step_over_the_line_wraps_up_even_when_earlier_steps_never_reached_it()
    {
        FillGauge gauge = Gauge();
        Meter meter = Lined(gauge);
        _ = gauge.Step(Numbers(75_000));

        Assert.True(meter.CheckLine());
        Assert.True(meter.WrappedUp);
        Assert.False(meter.CapReached);
    }

    [Fact]
    public void W1_the_marker_carries_the_fill_the_spend_the_budget_and_the_handoff_reason()
    {
        FillGauge gauge = Gauge();
        Meter meter = Lined(gauge, budget: 10);
        Assert.False(meter.Add(new Usage("1", "m", 3, 0, 0, 0, 0, 0)));
        _ = gauge.Step(Numbers(45_000));
        Assert.True(meter.CheckLine());

        JsonObject marker = JsonNode.Parse(File.ReadAllText(meter.WrapUpFile))!.AsObject();
        Assert.Equal(["at", "fill", "spent_usd", "budget_usd", "reason"], marker.Select(kv => kv.Key), StringComparer.Ordinal);
        Assert.True(DateTimeOffset.TryParse(marker["at"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture, out _));
        JsonObject fill = marker["fill"]!.AsObject();
        Assert.Equal(0.45, fill["share"]!.GetValue<double>());
        Assert.Equal(45_000, fill["tokens"]!.GetValue<long>());
        Assert.Equal(100_000, fill["divisor"]!.GetValue<long>());
        Assert.Equal(0.4, fill["line"]!.GetValue<double>());
        Assert.Equal("server", fill["source"]!.GetValue<string>());
        Assert.Equal(3m, marker["spent_usd"]!.GetValue<decimal>());
        Assert.Equal(10m, marker["budget_usd"]!.GetValue<decimal>());
        Assert.Equal("Context nearly full (45 % of the window; the line is 40 %). Tool calls are now blocked. HANDOFF please", marker["reason"]!.GetValue<string>());
    }

    /// <summary>
    /// The state follows the marker: when wrapup.json cannot be written (its path is a folder), the failure goes up as
    /// an exception both callers take as a metering failure, the run claims no wrap-up, and a later step over the line,
    /// once the file can be written, wraps up after all.
    /// </summary>
    [Fact]
    public void W1_when_wrapup_json_cannot_be_written_the_run_claims_no_wrap_up_and_the_failure_goes_up()
    {
        FillGauge gauge = Gauge();
        Meter meter = Lined(gauge);
        _ = Directory.CreateDirectory(meter.WrapUpFile);
        _ = gauge.Step(Numbers(45_000));

        Exception? ex = Record.Exception(() => meter.CheckLine());

        Assert.True(ex is IOException or UnauthorizedAccessException, $"not a metering failure the callers catch: {ex}");
        Assert.False(meter.WrappedUp);

        Directory.Delete(meter.WrapUpFile);
        _ = gauge.Step(Numbers(46_000));
        Assert.True(meter.CheckLine());
        Assert.True(meter.WrappedUp);
        Assert.True(File.Exists(meter.WrapUpFile));
    }

    [Fact]
    public void W1_a_bare_run_never_wraps_up_however_full_the_context()
    {
        FillGauge gauge = Gauge();
        Meter meter = Lined(gauge, wrapUp: false);
        _ = gauge.Step(Numbers(99_000));

        Assert.False(meter.CheckLine());
        Assert.False(meter.WrappedUp);
        Assert.False(File.Exists(meter.WrapUpFile));
    }

    [Fact]
    public void W1_a_meter_without_a_gauge_or_with_steps_without_numbers_never_wraps_up()
    {
        Meter bare = Lined(gauge: null);
        Assert.False(bare.CheckLine());

        FillGauge gauge = Gauge();
        Meter meter = Lined(gauge);
        _ = gauge.Step(tokens: null);
        Assert.False(meter.CheckLine());
        Assert.False(File.Exists(meter.WrapUpFile));
    }

    [Fact]
    public void A_call_reported_twice_counts_once()
    {
        Meter meter = new(Book(), "anthropic", Directory.CreateTempSubdirectory().FullName, 100, wrapUp: false, string.Empty);
        _ = meter.Add(new Usage("1", "m", 1, 0, 0, 0, 0, 0));
        _ = meter.Add(new Usage("1", "m", 3, 0, 0, 0, 0, 0));
        Assert.Equal(3m, meter.Spent);
        _ = Assert.Single(meter.Calls());
    }

    // ---- the no-usage stop (spec C6, W6; issue #185)

    private static FillGauge Gauge() => new(new ModelLimit(Input: null, 100000, "server"), "anthropic/m", 0.4);

    private static Meter WithGauge(FillGauge gauge, decimal budget = 100) =>
        new(Book(), "anthropic", Directory.CreateTempSubdirectory().FullName, budget, wrapUp: false, string.Empty, gauge);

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
        Meter meter = new(Book(), "anthropic", Directory.CreateTempSubdirectory().FullName, 100, wrapUp: false, string.Empty);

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

    // ---- G12: the cap's final turn on v1 and Claude (Meter.MeterLine, WriteBudgetMarker, FinalStepOver)

    private static Usage Call(string id, long input) => new(id, "m", input, 0, 0, 0, 0, 0);

    /// <summary>
    /// A wrap-up-on meter with a budget of 10 (one input token costs $1) and its gauge.
    /// </summary>
    private static (Meter Meter, FillGauge Gauge) Capped(bool wrapUp = true)
    {
        FillGauge gauge = Gauge();
        return (Lined(gauge, wrapUp, budget: 10), gauge);
    }

    // A line that finishes a step of the gauge (opencode v1's step_finish), then is metered.
    private static bool StepLine(Meter meter, FillGauge gauge, Usage? u)
    {
        _ = gauge.Step(Numbers(1000));
        return meter.MeterLine(u);
    }

    [Fact]
    public void G12_at_the_cap_wrapup_json_is_written_once_with_the_budget_reason_and_the_worker_is_not_stopped()
    {
        (Meter meter, _) = Capped();
        Assert.False(meter.MeterLine(Call("a", 4)));
        Assert.False(File.Exists(meter.WrapUpFile));

        Assert.False(meter.MeterLine(Call("b", 7)));

        Assert.True(meter.CapReached);
        Assert.True(meter.CapFinalTurn);
        JsonObject marker = JsonNode.Parse(File.ReadAllText(meter.WrapUpFile))!.AsObject();
        Assert.Equal(["at", "spent_usd", "budget_usd", "reason"], marker.Select(kv => kv.Key), StringComparer.Ordinal);
        Assert.Equal(11m, marker["spent_usd"]!.GetValue<decimal>());
        Assert.Equal(10m, marker["budget_usd"]!.GetValue<decimal>());
        Assert.Equal(Meter.BudgetReason + "HANDOFF please", marker["reason"]!.GetValue<string>());
        Assert.StartsWith("The dollar budget of this run is spent. Tool calls are now blocked.", Meter.BudgetReason, StringComparison.Ordinal);
        string first = File.ReadAllText(meter.WrapUpFile);

        // The same call reported again past the budget writes nothing more.
        Assert.False(meter.MeterLine(Call("b", 9)));
        Assert.Equal(first, File.ReadAllText(meter.WrapUpFile));
    }

    [Fact]
    public void G12_after_the_cap_no_W1_marker_is_written_however_full_the_context()
    {
        (Meter meter, FillGauge gauge) = Capped();
        Assert.False(meter.MeterLine(Call("a", 11)));
        string budget = File.ReadAllText(meter.WrapUpFile);

        _ = gauge.Step(Numbers(95_000));
        Assert.False(meter.CheckLine());

        Assert.False(meter.WrappedUp);
        Assert.Equal(budget, File.ReadAllText(meter.WrapUpFile));
        Assert.Contains(Meter.BudgetReason, budget, StringComparison.Ordinal);
    }

    [Fact]
    public void G12_Claude_the_final_call_runs_and_the_second_new_call_after_the_cap_is_stopped_at_its_start()
    {
        // Claude reports a call at its start (no gauge step on those lines) and again as it streams.
        (Meter meter, _) = Capped();
        Assert.False(meter.MeterLine(Call("a", 4)));
        Assert.False(meter.MeterLine(Call("b", 7)));    // the cap, at b's start
        Assert.False(meter.MeterLine(Call("b", 7)));    // b again
        Assert.False(meter.MeterLine(Call("c", 1)));    // the final call starts
        Assert.False(meter.MeterLine(Call("c", 2)));    // and streams

        Assert.True(meter.MeterLine(Call("d", 1)));     // a second new call: stopped at its start
        Assert.True(meter.MeterLine(Call("e", 1)));     // and any line after it
    }

    [Fact]
    public void G12_Claude_the_caps_own_call_and_the_final_call_finishing_a_step_do_not_stop()
    {
        (Meter meter, FillGauge gauge) = Capped();
        Assert.False(meter.MeterLine(Call("b", 11)));   // the cap, at b's start

        Assert.False(StepLine(meter, gauge, Call("b", 11)));   // the cap's own call ends its step
        Assert.False(meter.MeterLine(Call("c", 1)));           // the final call starts
        Assert.False(StepLine(meter, gauge, Call("c", 1)));    // and ends its step on a later line
    }

    [Fact]
    public void G12_v1_the_final_step_is_stopped_on_the_line_that_ends_it()
    {
        // opencode v1 reports a call only at its end: each line with usage finishes a step.
        (Meter meter, FillGauge gauge) = Capped();
        Assert.False(StepLine(meter, gauge, Call("a", 4)));
        Assert.False(StepLine(meter, gauge, Call("b", 7)));    // the cap, on b's end

        Assert.True(StepLine(meter, gauge, Call("c", 1)));     // the final step: stopped as it ends
    }

    [Fact]
    public void G12_a_finished_step_without_usage_after_the_cap_stops()
    {
        (Meter meter, FillGauge gauge) = Capped();
        Assert.False(StepLine(meter, gauge, Call("a", 11)));

        _ = gauge.Step(tokens: null);
        Assert.True(meter.MeterLine(priced: null));
    }

    [Fact]
    public void G12_a_line_without_usage_that_finished_no_step_does_not_stop()
    {
        (Meter meter, _) = Capped();
        Assert.False(meter.MeterLine(Call("a", 11)));

        Assert.False(meter.MeterLine(priced: null));
        Assert.False(meter.MeterLine(priced: null));
    }

    [Fact]
    public void G12_a_finished_step_of_a_call_known_before_the_cap_stops()
    {
        (Meter meter, FillGauge gauge) = Capped();
        Assert.False(meter.MeterLine(Call("old", 4)));
        Assert.False(meter.MeterLine(Call("b", 7)));    // the cap

        Assert.True(StepLine(meter, gauge, Call("old", 4)));
    }

    [Fact]
    public void G12_FinalStepOver_is_false_before_the_cap()
    {
        (Meter meter, _) = Capped();
        Assert.False(meter.MeterLine(Call("a", 1)));

        Assert.False(meter.FinalStepOver(u: null, finishedStep: true));
        Assert.False(meter.FinalStepOver(Call("x", 1), finishedStep: true));
    }

    [Fact]
    public void G12_with_wrap_up_off_the_cap_stops_at_once_and_writes_no_marker()
    {
        (Meter meter, _) = Capped(wrapUp: false);
        Assert.False(meter.CapFinalTurn);
        Assert.False(meter.MeterLine(Call("a", 4)));

        Assert.True(meter.MeterLine(Call("b", 7)));

        Assert.True(meter.CapReached);
        Assert.False(File.Exists(meter.WrapUpFile));
    }

    [Fact]
    public void G12_a_marker_that_cannot_be_written_is_a_metering_failure_with_a_note()
    {
        (Meter meter, _) = Capped();
        _ = Directory.CreateDirectory(meter.WrapUpFile);

        Exception? ex = Record.Exception(() => meter.MeterLine(Call("a", 11)));

        Assert.True(ex is IOException or UnauthorizedAccessException, $"not a metering failure the callers catch: {ex}");
        Assert.True(meter.CapReached);
        string note = Assert.Single(meter.Notes, n => n.Contains("wrapup.json", StringComparison.Ordinal));
        Assert.StartsWith("the budget cap's final turn: writing wrapup.json failed, so the worker was stopped at once (G12): ", note, StringComparison.Ordinal);
        Assert.DoesNotContain('\n', note);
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
