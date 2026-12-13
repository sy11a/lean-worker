// The JSON row builder the reports share: the run statistics' groups (Commands.Stats) and the verify pipeline's
// per-step records (VerifyCommand.RecordNode) have the same key -> value shape. Every field goes through the
// JsonObject indexer exactly as the object initializers it replaced did, so key order and nulls behave identically.

using System.Text.Json.Nodes;

namespace LeanWorker;

internal sealed class ReportRow
{
    private readonly JsonObject _row = [];

    internal ReportRow()
    {
    }

    /// <summary>
    /// A row built at once from its (key, value) fields, in order.
    /// </summary>
    internal ReportRow(params (string Key, JsonNode? Value)[] fields)
    {
        foreach ((string key, JsonNode? value) in fields)
        {
            _row[key] = value;
        }
    }

    /// <summary>
    /// Adds one field, in order, and returns the row for chaining.
    /// </summary>
    internal ReportRow Put(string key, JsonNode? value)
    {
        _row[key] = value;
        return this;
    }

    internal JsonObject Build() => _row;
}
