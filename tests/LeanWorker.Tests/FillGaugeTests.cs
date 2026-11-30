using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// FillGauge (spec C1, C6): the fill of one session step by step. A step with numbers sets the fill and resets the
/// streak; a step without numbers keeps the last fill, marks it stale and extends the streak; the highest fill and
/// the longest streak are kept; many threads feeding it lose no update.
/// </summary>
public sealed class FillGaugeTests
{
    private const long Window = 100000;

    private static FillGauge Gauge() => new(new ModelLimit(Input: null, Window, "server"), "p/m", 0.4);

    private static StepTokens Tokens(long input) => new(input, 0, 0, 0, 0);

    [Fact]
    public void A_new_gauge_has_no_fill_nothing_stale_and_no_streak()
    {
        FillGauge gauge = Gauge();

        Assert.Null(gauge.Last);
        Assert.False(gauge.Stale);
        Assert.Equal(0, gauge.NoUsageSteps);
        Assert.False(gauge.NoUsageRun);
        Assert.Equal(FillReading.None, gauge.Reading);
        Assert.Equal(0.4, gauge.Line);
        Assert.Equal("p/m", gauge.Model);
    }

    [Fact]
    public void A_step_with_numbers_sets_the_fill_and_the_last_step_replaces_the_one_before()
    {
        FillGauge gauge = Gauge();

        FillReading first = gauge.Step(Tokens(30000));
        FillReading second = gauge.Step(Tokens(20000));

        Assert.Equal(0.3, first.Last!.Fill!.Share);
        Assert.Equal(0.2, second.Last!.Fill!.Share);
        Assert.Equal(20000, gauge.Last!.Fill!.Tokens);
        Assert.Equal(Window, gauge.Last.Fill.Divisor);
        Assert.False(second.Stale);
        Assert.Equal(0, second.NoUsageSteps);
    }

    [Fact]
    public void A_step_without_tokens_before_any_fill_is_stale_with_no_fill()
    {
        FillGauge gauge = Gauge();

        FillReading r = gauge.Step(tokens: null);

        Assert.Null(r.Last);
        Assert.True(r.Stale);
        Assert.Equal(1, r.NoUsageSteps);
        Assert.Null(r.Max);
    }

    [Fact]
    public void A_step_without_numbers_keeps_the_last_fill_and_marks_it_stale()
    {
        FillGauge gauge = Gauge();
        _ = gauge.Step(Tokens(30000));

        FillReading r = gauge.Step(tokens: null);

        Assert.Equal(0.3, r.Last!.Fill!.Share);
        Assert.True(r.Stale);
        Assert.True(gauge.Stale);
        Assert.Equal(1, gauge.NoUsageSteps);
    }

    [Fact]
    public void A_step_with_all_fields_zero_counts_like_one_without_tokens()
    {
        FillGauge gauge = Gauge();
        _ = gauge.Step(Tokens(30000));

        FillReading r = gauge.Step(new StepTokens(0, 0, 0, 0, 0));

        Assert.Equal(0.3, r.Last!.Fill!.Share);
        Assert.True(r.Stale);
        Assert.Equal(1, r.NoUsageSteps);
    }

    [Fact]
    public void The_streak_counts_steps_in_a_row_and_a_step_with_numbers_resets_it_and_the_stale_mark()
    {
        FillGauge gauge = Gauge();
        _ = gauge.Step(Tokens(10000));
        _ = gauge.Step(tokens: null);
        _ = gauge.Step(tokens: null);
        Assert.Equal(2, gauge.NoUsageSteps);

        FillReading r = gauge.Step(Tokens(40000));

        Assert.Equal(0, r.NoUsageSteps);
        Assert.False(r.Stale);
        Assert.Equal(0.4, r.Last!.Fill!.Share);
        Assert.Equal(2, r.NoUsageStepsMax);
    }

    [Fact]
    public void The_run_is_a_no_usage_run_at_3_steps_in_a_row_and_not_before_nor_after_a_reset()
    {
        FillGauge gauge = Gauge();
        _ = gauge.Step(Tokens(1000));

        Assert.False(gauge.Step(tokens: null).NoUsageRun);
        Assert.False(gauge.Step(tokens: null).NoUsageRun);
        FillReading third = gauge.Step(tokens: null);
        FillReading fourth = gauge.Step(tokens: null);
        FillReading reset = gauge.Step(Tokens(1000));

        Assert.True(third.NoUsageRun);
        Assert.Equal(3, third.NoUsageSteps);
        Assert.True(fourth.NoUsageRun);
        Assert.False(gauge.Reading.NoUsageRun);
        Assert.False(reset.NoUsageRun);
        Assert.Equal(3, NoUsageRule.Steps);
    }

    [Fact]
    public void A_no_usage_run_ends_the_run_the_rule_is_switched_on_at_three_steps()
    {
        const bool EndRun = NoUsageRule.EndRun;

        Assert.True(EndRun);
        Assert.Equal(3, NoUsageRule.Steps);
    }

    [Fact]
    public void Every_step_counts_in_the_step_count_one_with_numbers_or_without()
    {
        FillGauge gauge = Gauge();
        Assert.Equal(0, gauge.Steps);

        _ = gauge.Step(Tokens(1000));
        _ = gauge.Step(tokens: null);
        _ = gauge.Step(new StepTokens(0, 0, 0, 0, 0));

        Assert.Equal(3, gauge.Steps);
    }

    [Fact]
    public void The_property_views_match_the_reading()
    {
        FillGauge gauge = Gauge();
        _ = gauge.Step(Tokens(5000));
        _ = gauge.Step(tokens: null);
        _ = gauge.Step(tokens: null);
        _ = gauge.Step(tokens: null);

        Assert.True(gauge.NoUsageRun);
        Assert.Equal(3, gauge.NoUsageSteps);
        Assert.True(gauge.Stale);
        Assert.Equal(0.05, gauge.Last!.Fill!.Share);
    }

    [Fact]
    public void The_max_fill_is_the_highest_seen_and_the_max_streak_the_longest()
    {
        FillGauge gauge = Gauge();
        _ = gauge.Step(Tokens(50000));
        _ = gauge.Step(tokens: null);
        _ = gauge.Step(tokens: null);
        _ = gauge.Step(Tokens(20000));
        _ = gauge.Step(tokens: null);
        FillReading r = gauge.Step(Tokens(30000));

        Assert.Equal(0.3, r.Last!.Fill!.Share);
        Assert.Equal(0.5, r.Max!.Share);
        Assert.Equal(50000, r.Max.Tokens);
        Assert.Equal(2, r.NoUsageStepsMax);

        FillReading higher = gauge.Step(Tokens(70000));
        Assert.Equal(0.7, higher.Max!.Share);
        Assert.Equal(2, higher.NoUsageStepsMax);
    }

    [Fact]
    public void An_equal_fill_keeps_the_first_max()
    {
        FillGauge gauge = Gauge();
        FillReading a = gauge.Step(Tokens(25000));

        FillReading b = gauge.Step(Tokens(25000));

        Assert.Same(a.Max, b.Max);
    }

    [Fact]
    public void Output_reasoning_and_cache_count_in_the_gauge_too()
    {
        FillGauge gauge = Gauge();

        FillReading r = gauge.Step(new StepTokens(1000, 200, 30, 4000, 500));

        Assert.Equal(5730, r.Last!.Fill!.Tokens);
    }

    [Fact]
    public void The_live_and_summary_records_carry_the_fill_the_stale_mark_and_the_streaks()
    {
        FillGauge gauge = Gauge();
        _ = gauge.Step(Tokens(50000));
        _ = gauge.Step(Tokens(30000));
        FillReading r = gauge.Step(tokens: null);
        JsonObject live = [];
        JsonObject summary = [];

        r.AddLive(live, 0.4);
        r.AddSummary(summary, 0.4);

        Assert.Equal(["fill", "fill_stale", "no_usage_steps"], live.Select(kv => kv.Key), StringComparer.Ordinal);
        Assert.Equal(0.3, live["fill"]!["share"]!.GetValue<double>());
        Assert.Equal(0.4, live["fill"]!["line"]!.GetValue<double>());
        Assert.True(live["fill_stale"]!.GetValue<bool>());
        Assert.Equal(1, live["no_usage_steps"]!.GetValue<int>());
        Assert.Equal(["fill", "fill_max", "no_usage_steps_max"], summary.Select(kv => kv.Key), StringComparer.Ordinal);
        Assert.Equal(0.3, summary["fill"]!["share"]!.GetValue<double>());
        Assert.Equal(0.5, summary["fill_max"]!["share"]!.GetValue<double>());
        Assert.Equal(1, summary["no_usage_steps_max"]!.GetValue<int>());
    }

    [Fact]
    public void Before_a_fill_the_records_hold_null()
    {
        JsonObject live = [];
        JsonObject summary = [];

        FillReading.None.AddLive(live, 0.4);
        FillReading.None.AddSummary(summary, 0.4);

        Assert.Null(live["fill"]);
        Assert.False(live["fill_stale"]!.GetValue<bool>());
        Assert.Equal(0, live["no_usage_steps"]!.GetValue<int>());
        Assert.Null(summary["fill"]);
        Assert.Null(summary["fill_max"]);
        Assert.Equal(0, summary["no_usage_steps_max"]!.GetValue<int>());
    }

    [Fact]
    public void A_gauge_with_an_unknown_limit_holds_the_error_and_no_max()
    {
        FillGauge gauge = new(ModelLimit.Unknown("none"), "p/m", 0.4);

        FillReading r = gauge.Step(Tokens(100));

        Assert.True(r.Last!.IsError);
        Assert.Equal("no context limit for p/m", r.Last.Error);
        Assert.Null(r.Max);
        Assert.False(r.Stale);
    }

    [Fact]
    public async Task Many_threads_stepping_without_numbers_lose_no_updateAsync()
    {
        const int Threads = 16;
        const int Each = 2000;
        FillGauge gauge = Gauge();

        await RunTogetherAsync(Threads, thread =>
        {
            for (int i = 0; i < Each; i++)
            {
                Assert.NotNull(gauge.Step(tokens: null));
            }

            Assert.InRange(thread, 0, Threads - 1);
        });

        FillReading r = gauge.Reading;
        Assert.Equal(Threads * Each, r.NoUsageSteps);
        Assert.Equal(Threads * Each, r.NoUsageStepsMax);
        Assert.True(r.Stale);
        Assert.True(r.NoUsageRun);
        Assert.Null(r.Last);
    }

    [Fact]
    public async Task Many_threads_stepping_with_numbers_keep_the_highest_fill_whatever_the_orderAsync()
    {
        const int Threads = 16;
        const int Each = 500;
        FillGauge gauge = Gauge();

        await RunTogetherAsync(Threads, t =>
        {
            for (int i = 0; i < Each; i++)
            {
                _ = gauge.Step(Tokens((t + 1) * 1000));
            }
        });

        FillReading r = gauge.Reading;
        Assert.Equal(16000, r.Max!.Tokens);
        Assert.Equal(0.16, r.Max.Share);
        Assert.Equal(0, r.NoUsageSteps);
        Assert.False(r.Stale);
        Assert.Equal(0, r.NoUsageStepsMax);
        Assert.Contains(r.Last!.Fill!.Tokens, Enumerable.Range(1, Threads).Select(t => (long)t * 1000));
    }

    [Fact]
    public async Task Readers_see_whole_snapshots_while_writers_feed_the_gaugeAsync()
    {
        const int Threads = 8;
        const int Each = 3000;
        FillGauge gauge = Gauge();
        ConcurrentBag<string> torn = [];
        using CancellationTokenSource stop = new();
        Task reader = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                FillReading r = gauge.Reading;
                if (r.NoUsageSteps > r.NoUsageStepsMax || r.NoUsageRun != (r.NoUsageSteps >= NoUsageRule.Steps) || (r.NoUsageSteps > 0 && !r.Stale))
                {
                    torn.Add(string.Create(CultureInfo.InvariantCulture, $"{r.NoUsageSteps}/{r.NoUsageStepsMax} run {r.NoUsageRun} stale {r.Stale}"));
                }
            }
        }, TestContext.Current.CancellationToken);

        await RunTogetherAsync(Threads, t =>
        {
            for (int i = 0; i < Each; i++)
            {
                _ = gauge.Step(i % 5 is 4 ? Tokens(1000 + t) : null);
            }
        });

        await stop.CancelAsync();
        await reader;
        Assert.Empty(torn);
        Assert.True(gauge.Reading.NoUsageStepsMax >= 1);
    }

    /// <summary>
    /// Starts <paramref name="threads"/> threads at the same moment, each running <paramref name="work"/> with its
    /// index, and waits for all.
    /// </summary>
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
