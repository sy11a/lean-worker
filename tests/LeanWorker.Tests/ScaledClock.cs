namespace LeanWorker.Tests;

/// <summary>
/// A clock for code that runs on real threads (a whole launch), where <see cref="TimerClock"/>'s drive loop does not
/// exist: its timers fire after the real delay divided by <c>scale</c> (default 1000: a 10 s timer fires after 10 ms),
/// and its monotonic time (<see cref="GetTimestamp"/>, so <c>GetElapsedTime</c>) advances in step when they fire, to the
/// timer's due time. So <c>Task.Delay(.., clock)</c>, <c>WaitAsync(.., clock)</c> and <c>GetElapsedTime</c> bounds all
/// collapse together, a timer never fires before one due earlier on the clock, and nothing reads the wall clock. Time
/// stands still between fires. Safe to use from several threads.
/// </summary>
internal sealed class ScaledClock(int scale = 1000) : TimeProvider
{
    private static readonly DateTimeOffset _epoch = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
    private readonly object _gate = new();
    private long _ticks;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

    /// <summary>
    /// The time passed on the clock since it was made.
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
        ArgumentNullException.ThrowIfNull(callback);
        ScaledTimer timer = new(this, callback, state);
        _ = timer.Change(dueTime, period);
        return timer;
    }

    private TimeSpan Real(TimeSpan span)
    {
        if (span == Timeout.InfiniteTimeSpan)
        {
            return span;
        }

        return span <= TimeSpan.Zero ? TimeSpan.Zero : TimeSpan.FromTicks(span.Ticks / scale);
    }

    private sealed class ScaledTimer : ITimer
    {
        private readonly ScaledClock _clock;
        private readonly TimerCallback _callback;
        private readonly object? _state;
        private readonly ITimer _inner;
        private TimeSpan _period = Timeout.InfiniteTimeSpan;
        private long? _due;
        private bool _disposed;

        public ScaledTimer(ScaledClock clock, TimerCallback callback, object? state)
        {
            _clock = clock;
            _callback = callback;
            _state = state;
            _inner = TimeProvider.System.CreateTimer(_ => Fire(), state: null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            TimeSpan again = period <= TimeSpan.Zero ? Timeout.InfiniteTimeSpan : period;
            lock (_clock._gate)
            {
                if (_disposed)
                {
                    return false;
                }

                _period = again;
                _due = dueTime == Timeout.InfiniteTimeSpan ? null : _clock._ticks + Math.Max(dueTime.Ticks, 0);
            }

            return _inner.Change(_clock.Real(dueTime), _clock.Real(again));
        }

        public void Dispose()
        {
            Stop();
            _inner.Dispose();
        }

        public async ValueTask DisposeAsync()
        {
            Stop();
            await _inner.DisposeAsync();
        }

        private void Stop()
        {
            lock (_clock._gate)
            {
                _disposed = true;
                _due = null;
            }
        }

        private void Fire()
        {
            lock (_clock._gate)
            {
                if (_disposed || _due is not { } due)
                {
                    return;
                }

                _clock._ticks = Math.Max(_clock._ticks, due);
                _due = _period == Timeout.InfiniteTimeSpan ? null : due + _period.Ticks;
            }

            _callback(_state);
        }
    }
}
