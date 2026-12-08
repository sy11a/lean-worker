// Subscription quota: how much of a coding plan's usage windows is used. Read before a subscription-billed
// run (to pick a model with headroom) and after it (to record what the task used). Adapters per provider;
// z.ai's GLM Coding Plan is the one verified so far.

using System.Globalization;
using System.Text.Json.Nodes;

namespace LeanWorker;

internal sealed record QuotaReading(string Provider, string? Level, List<QuotaWindow> Windows, DateTimeOffset ReadAt)
{
    /// <summary>
    /// The quota of <paramref name="provider"/> read again after the run (<see cref="Quota.Read"/>); a read failure is
    /// noted in <paramref name="notes"/> and gives null.
    /// </summary>
    public static QuotaReading? ReadAfter(Provider provider, List<string> notes)
    {
        ArgumentNullException.ThrowIfNull(notes);
        try
        {
            return Quota.Read(provider);
        }
        catch (Exception ex) when (Quota.IsReadFailure(ex))
        {
            notes.Add($"quota re-read failed: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// The first window of the reading that sits at or over its maxPercent — the threshold the
    /// provider's own quota config gives (<see cref="Quota.MaxPercent"/>), the same window
    /// <see cref="Quota.Headroom"/> would name — as its name, percent and reset time (issue #401's
    /// cap classification). Null when no window is over its threshold.
    /// </summary>
    public (string Name, decimal Percent, DateTimeOffset? Reset)? CappedParts(Provider provider)
    {
        foreach (QuotaWindow w in Windows)
        {
            if (Quota.MaxPercent(provider, w) is { } max && w.Percent >= max)
            {
                return (w.Name, w.Percent, w.ResetsAt);
            }
        }

        return null;
    }

    public JsonObject ToJson()
    {
        return new()
        {
            ["provider"] = Provider,
            ["level"] = Level,
            ["read_at"] = ReadAt.ToString("o"),
            ["windows"] = new JsonArray([.. Windows.Select(w => (JsonNode)new JsonObject
            {
                ["name"] = w.Name,
                ["percent"] = w.Percent,
                ["resets_at"] = w.ResetsAt?.ToString("o"),
                ["detail"] = w.Detail,
            }),]),
        };
    }

    public static QuotaReading FromJson(JsonObject o)
    {
        return new(
            Json.Str(o, "provider") ?? string.Empty, Json.Str(o, "level"),
            [.. (o["windows"] as JsonArray ?? []).OfType<JsonObject>().Select(w => new QuotaWindow(
                Json.Str(w, "name") ?? string.Empty, Json.Dec(w, "percent") ?? 0,
                Json.Str(w, "resets_at") is { } r ? DateTimeOffset.Parse(r, System.Globalization.CultureInfo.InvariantCulture) : null,
                Json.Str(w, "detail"))),],
            DateTimeOffset.Parse(Json.Str(o, "read_at") ?? DateTimeOffset.MinValue.ToString("o"), CultureInfo.InvariantCulture));
    }

    public string Line(QuotaReading? before = null)
    {
        return string.Join(", ", Windows.Select(w =>
        {
            QuotaWindow? prev = before?.Windows.Find(b => b.Name == w.Name);
            string pct = prev is null || prev.Percent == w.Percent ? string.Create(CultureInfo.InvariantCulture, $"{w.Percent:0.#}%") : string.Create(CultureInfo.InvariantCulture, $"{prev.Percent:0.#}% -> {w.Percent:0.#}%");
            return $"{w.Name} {pct}{(w.ResetsAt is { } r ? $" (resets in {Until(r)})" : string.Empty)}";
        }));
    }

    private static string Until(DateTimeOffset t)
    {
        TimeSpan d = t - DateTimeOffset.Now;
        if (d < TimeSpan.Zero)
        {
            return "0m";
        }

        if (d.TotalDays >= 1)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{(int)d.TotalDays}d{d.Hours}h");
        }

        if (d.TotalHours >= 1)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{(int)d.TotalHours}h{d.Minutes:00}m");
        }

        return string.Create(CultureInfo.InvariantCulture, $"{d.Minutes}m");
    }
}