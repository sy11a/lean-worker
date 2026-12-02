using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// Waits in real time for what code under test does on tasks of its own (a watch's action, a feed's loop).
/// </summary>
internal static class RealTime
{
    /// <summary>
    /// Polls <paramref name="done"/> every 10 ms; fails naming <paramref name="what"/> after <paramref name="seconds"/>.
    /// </summary>
    public static async Task UntilAsync(Func<bool> done, string what, int seconds = 20)
    {
        ArgumentNullException.ThrowIfNull(done);
        long start = TimeProvider.System.GetTimestamp();
        while (!done())
        {
            Assert.True(TimeProvider.System.GetElapsedTime(start) < TimeSpan.FromSeconds(seconds), "timed out waiting for " + what);
            await Task.Delay(TimeSpan.FromMilliseconds(10), TimeProvider.System, TestContext.Current.CancellationToken);
        }
    }
}
