using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// Issue #401's two rules on their own: which window of a reading caps (<see cref="QuotaReading.CappedParts"/>) and
/// which chain entry follows when a provider is skipped (<see cref="Launcher.NextInChainSkippingProvider"/>).
/// </summary>
public class QuotaCapRuleTests
{
    [Theory]
    [InlineData("""{"5h":90,"weekly":85}""", 89, 84, null)]
    [InlineData("""{"5h":90,"weekly":85}""", 90, 10, "5h")]
    [InlineData("""{"5h":90,"weekly":85}""", 10, 85, "weekly")]
    [InlineData("""{"5h":90,"weekly":85}""", 95, 99, "5h")]
    // A window the maxPercent object does not name is never capped.
    [InlineData("""{"5h":90}""", 10, 100, null)]
    [InlineData(null, 94, 94, null)]
    [InlineData(null, 10, 95, "weekly")]
    public void The_first_window_at_or_over_its_own_maxPercent_caps(string? limits, int fiveHour, int weekly, string? expected)
    {
        string max = limits is null ? string.Empty : ",\"maxPercent\":" + limits;
        Provider p = new("mmx", JsonNode.Parse("{\"quota\":{\"adapter\":\"minimax\"" + max + "}}")!.AsObject());
        QuotaReading reading = Quota.ParseMinimax("mmx", QuotaServer.MinimaxUsed(fiveHour, weekly));

        (string Name, decimal Percent, DateTimeOffset? Reset)? capped = reading.CappedParts(p);

        Assert.Equal(expected, capped?.Name);
        decimal? percent = expected switch { "5h" => fiveHour, "weekly" => weekly, _ => null };
        Assert.Equal(percent, capped?.Percent);
        Assert.Null(capped?.Reset);
    }

    [Theory]
    [InlineData("a/1 a/2 b/1 c/1", "a", "1", "b/1")]
    [InlineData("a/1 b/1 a/2", "a", "1", "b/1")]
    // Entries before the run's own are never offered.
    [InlineData("b/1 a/1 a/2", "a", "1", null)]
    [InlineData("a/1", "a", "1", null)]
    [InlineData("b/1 c/1", "a", "1", null)]
    public void The_next_entry_is_the_first_later_one_of_another_provider(string chain, string provider, string model, string? expected) =>
        Assert.Equal(expected, Launcher.NextInChainSkippingProvider([.. chain.Split(' ')], provider, model, provider));
}
