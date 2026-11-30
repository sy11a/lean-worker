using System.Text.Json;
using System.Text.Json.Nodes;

namespace LeanWorker;

/// <summary>
/// Where a model's context limit comes from (spec C1, C5): the server's <c>GET /api/model</c> answer (opencode 2)
/// or the model entry of the user's opencode provider block (opencode 1), else the <c>window</c> of the model's
/// <c>context-line.json</c> entry, else unknown.
/// </summary>
internal static class ModelLimits
{
    public const string Server = "server";
    public const string OpencodeConfig = "opencode config";

    /// <summary>
    /// The limit of "provider/model" in a <c>GET /api/model</c> answer (opencode 2.4.2: a <c>data</c> array of
    /// models, each with <c>providerID</c>, <c>modelID</c> and <c>limit.{context, input?, output}</c>, matched on
    /// providerID + "/" + modelID). A model absent from the answer is unknown, never
    /// zero: the catalog fills in stages after a server start, and some models (MiniMax-M3) are never listed.
    /// </summary>
    public static ModelLimit FromApiModel(JsonNode? answer, string providerModel)
    {
        if (answer is not JsonObject { } doc || doc["data"] is not JsonArray data)
        {
            return ModelLimit.Unknown($"{Server}: no model list in the answer");
        }

        foreach (JsonNode? node in data)
        {
            if (node is JsonObject m && Text(m["providerID"]) is { } p && Text(m["modelID"]) is { } id
                && string.Equals($"{p}/{id}", providerModel, StringComparison.Ordinal))
            {
                return Limit(m["limit"] as JsonObject, Server);
            }
        }

        return ModelLimit.Unknown($"{Server}: {providerModel} not listed");
    }

    /// <summary>
    /// The <c>limit</c> of a model entry of a provider block in the user's opencode config
    /// (<c>provider.&lt;p&gt;.models.&lt;m&gt;</c>, the block <c>OpencodeRuntime</c> copies into a worker's
    /// config). Unknown when the entry or its <c>limit</c> is missing.
    /// </summary>
    public static ModelLimit FromV1ProviderBlock(JsonObject? modelEntry) => Limit(modelEntry?["limit"] as JsonObject, OpencodeConfig);

    /// <summary>
    /// The precedence: <paramref name="runtime"/> (the server's or the opencode config's limit) when known, else
    /// the <c>window</c> of the model's <c>context-line.json</c> entry, else unknown.
    /// </summary>
    public static ModelLimit Resolve(ModelLimit? runtime, ContextLineResolution line)
    {
        if (runtime is { IsKnown: true })
        {
            return runtime;
        }

        if (line.Window is > 0 and var window)
        {
            return new ModelLimit(Input: null, window, $"{ContextLine.FileName} window ({line.WindowSource ?? ContextLine.User})");
        }

        string why = runtime is null ? "no runtime limit" : runtime.Source;
        return ModelLimit.Unknown($"{why}; no {ContextLine.FileName} window");
    }

    /// <summary>
    /// <see cref="Resolve(ModelLimit?, ContextLineResolution)"/> with the line resolved for "provider/model".
    /// </summary>
    public static ModelLimit Resolve(ModelLimit? runtime, ContextLine line, string providerModel) =>
        Resolve(runtime, line.Resolve(providerModel));

    private static ModelLimit Limit(JsonObject? limit, string source)
    {
        if (limit is null)
        {
            return ModelLimit.Unknown($"{source}: no limit");
        }

        ModelLimit found = new(Count(limit["input"]), Count(limit["context"]), source);
        return found.IsKnown ? found : ModelLimit.Unknown($"{source}: no context limit");
    }

    /// <summary>
    /// A positive integer, else null (absent, 0, negative, not a number).
    /// </summary>
    private static long? Count(JsonNode? node) =>
        node is JsonValue v && v.GetValueKind() is JsonValueKind.Number && v.TryGetValue(out long n) && n > 0 ? n : null;

    private static string? Text(JsonNode? node) =>
        node is JsonValue v && v.GetValueKind() is JsonValueKind.String && v.TryGetValue(out string? s) ? s : null;
}
