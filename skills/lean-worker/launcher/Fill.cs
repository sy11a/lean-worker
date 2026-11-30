using System.Text.Json.Nodes;

namespace LeanWorker;

/// <summary>
/// A context fill (spec C1): <paramref name="Tokens"/> (the last step's sum) over <paramref name="Divisor"/> (the
/// model's limit), with the limit's source.
/// </summary>
internal sealed record Fill(double Share, long Tokens, long Divisor, string Source)
{
    /// <summary>
    /// The record's form (status.json <c>live.fill</c>, summary.json <c>fill</c> and <c>fill_max</c>): the share
    /// rounded to 4 places, the tokens, the divisor, the run's <paramref name="line"/> and the limit's source.
    /// </summary>
    public JsonObject ToJson(double line)
    {
        return new JsonObject
        {
            ["share"] = Math.Round(Share, 4, MidpointRounding.AwayFromZero),
            ["tokens"] = Tokens,
            ["divisor"] = Divisor,
            ["line"] = line,
            ["source"] = Source,
        };
    }
}
