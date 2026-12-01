using System.Diagnostics;

namespace LeanWorker.Tests;

/// <summary>
/// A clock with timers that moves only when a test moves it: <see cref="RunAsync(Func{Task}, TimeSpan?)"/> waits a few real
/// milliseconds for the code under test to settle, then jumps to the earliest pending timer and fires it, until the
/// work completes. So a 30 s wait of the code under test takes milliseconds, and every step happens at an exact time
/// (<see cref="Now"/>). <c>Task.Delay</c>, <c>WaitAsync</c> and <c>CancellationTokenSource</c> on this provider all
/// use its timers. Safe to use from several threads.
/// </summary>
internal sealed class TimerClock : TimeProvider
{
    private static readonly DateTimeOffset _epoch = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan _settle = TimeSpan.FromMilliseconds(5);
    private readonly object _gate = new();
    private readonly List<FakeTimer> _timers = [];
    private long _ticks;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

    /// <summary>
    /// The time passed since the clock was made.
    /// </summary>
    public TimeSpan Now => TimeSpan.FromTicks(GetTimestamp());

    public override long GetTimestamp()
    {
        lock (_gate)
        {
            return _ticks;
        }
    }

    public override DateTimeOffset GetUtcNow() => _epoch + Now;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        FakeTimer timer = new(this, callback, state);
        _ = timer.Change(dueTime, period);
        return timer;
    }

    /// <summary>
    /// Jumps to the earliest pending timer and fires it; false when no timer is pending.
    /// </summary>
    public bool AdvanceToNext()
    {
        FakeTimer? due;
        lock (_gate)
        {
            due = _timers.Where(t => t.Due is not null).MinBy(t => t.Due!.Value);
            if (due is null)
            {
                return false;
            }

            _ticks = Math.Max(_ticks, due.Due!.Value);
            due.Fired();
        }

        due.Fire();
        return true;
    }

    /// <summary>
    /// Starts <paramref name="work"/> and moves the clock until it completes; fails when it needs more than
    /// <paramref name="limit"/> of fake time (default 1 h) or 60 s of real time.
    /// </summary>
    public async Task RunAsync(Func<Task> work, TimeSpan? limit = null)
    {
        ArgumentNullException.ThrowIfNull(work);
        Task task = work();
        TimeSpan max = limit ?? TimeSpan.FromHours(1);
        Stopwatch real = Stopwatch.StartNew();
        while (!task.IsCompleted)
        {
            _ = await Task.WhenAny(task, Task.Delay(_settle, TimeProvider.System, CancellationToken.None));
            if (task.IsCompleted)
            {
                break;
            }

            if (Now > max || real.Elapsed > TimeSpan.FromSeconds(60))
            {
                throw new TimeoutException($"the task did not complete within {max} of fake time ({Now} passed, {real.Elapsed} real)");
            }

            _ = AdvanceToNext();
        }

        await task;
    }

    private sealed class FakeTimer(TimerClock clock, TimerCallback callback, object? state) : ITimer
    {
        private TimeSpan _period = Timeout.InfiniteTimeSpan;

        /// <summary>
        /// When it fires next (clock ticks), or null.
        /// </summary>
        public long? Due { get; private set; }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (clock._gate)
            {
                _period = period;
                Due = dueTime == Timeout.InfiniteTimeSpan ? null : clock._ticks + Math.Max(dueTime.Ticks, 0);
                if (!clock._timers.Contains(this))
                {
                    clock._timers.Add(this);
                }
            }

            return true;
        }

        /// <summary>
        /// Under the clock's lock: the next due time after a fire.
        /// </summary>
        public void Fired() => Due = _period == Timeout.InfiniteTimeSpan || _period <= TimeSpan.Zero ? null : Due + _period.Ticks;

        public void Fire() => callback(state);

        public void Dispose() => Remove();

        public ValueTask DisposeAsync()
        {
            Remove();
            return ValueTask.CompletedTask;
        }

        private void Remove()
        {
            lock (clock._gate)
            {
                Due = null;
                _ = clock._timers.Remove(this);
            }
        }
    }
}
