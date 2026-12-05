namespace LeanWorker.Tests;

/// <summary>
/// <paramref name="inner"/>, calling <paramref name="release"/> once (the test's hold of a lock ends) when a timer is made
/// at or after <paramref name="at"/> on it: a lock released at an exact time of a waiter's clock (#273).
/// </summary>
internal sealed class ReleaseAtClock(TimerClock inner, TimeSpan at, Action release) : TimeProvider
{
    private int _released;

    public bool Released => Volatile.Read(ref _released) is 1;

    public override long TimestampFrequency => inner.TimestampFrequency;

    public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

    public override long GetTimestamp() => inner.GetTimestamp();

    public override DateTimeOffset GetUtcNow() => inner.GetUtcNow();

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        if (inner.Now >= at && Interlocked.Exchange(ref _released, 1) is 0)
        {
            release();
        }

        return inner.CreateTimer(callback, state, dueTime, period);
    }
}
