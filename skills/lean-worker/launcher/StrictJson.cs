// Strict parsing for every JSON answer of an opencode 2 server (Opencode2Api, so SessionInfo, SessionPage and
// TrackSessions; ServerProbe's /api/info): an object with a duplicate key, at any depth, is refused at parse time
// (JsonException, which each caller turns into its LaunchException), never later at a read. net8.0 has no
// duplicate-property option, so one eager reader pass checks every object before the document is built. The same
// pass decodes every property name and every string value, so a string that is not valid UTF-8 or UTF-16 (a lone
// surrogate escape such as "\ud800") is refused here too, as a JsonException, and no later GetString or
// GetValue<string> on a checked document can fail. Check and the parse share one set of options (no comments, no
// trailing commas, depth 64), so what the check accepts and what the parse builds cannot drift apart.

using System.Text.Json;
using System.Text.Json.Nodes;

namespace LeanWorker;

internal static class StrictJson
{
    private const int MaxDepth = 64;

    /// <summary>
    /// The reader options of <see cref="Check"/>: no comments, no trailing commas, depth 64.
    /// </summary>
    private static readonly JsonReaderOptions _readerOptions = new()
    {
        CommentHandling = JsonCommentHandling.Disallow,
        AllowTrailingCommas = false,
        MaxDepth = MaxDepth,
    };

    /// <summary>
    /// The document options of every parse after the check; the same rules as <see cref="_readerOptions"/>.
    /// </summary>
    private static readonly JsonDocumentOptions _documentOptions = new()
    {
        CommentHandling = JsonCommentHandling.Disallow,
        AllowTrailingCommas = false,
        MaxDepth = MaxDepth,
    };

    /// <summary>
    /// The parsed node; <see cref="JsonException"/> when it is not JSON, any object repeats a key, or any string is
    /// not valid UTF-8 or UTF-16.
    /// </summary>
    public static JsonNode? Parse(byte[] utf8)
    {
        Check(utf8);
        return JsonNode.Parse(utf8, nodeOptions: null, _documentOptions);
    }

    /// <summary>
    /// The parsed document (the caller disposes it); <see cref="JsonException"/> on the same grounds as
    /// <see cref="Parse"/>.
    /// </summary>
    public static JsonDocument ParseDocument(byte[] utf8)
    {
        Check(utf8);
        return JsonDocument.Parse(utf8, _documentOptions);
    }

    /// <summary>
    /// Throws only <see cref="JsonException"/>, for any input: when <paramref name="utf8"/> is not one JSON document,
    /// any object in it repeats a key (names compared after unescaping, ordinal), or any property name or string
    /// value does not decode (invalid UTF-8, or a lone surrogate escape).
    /// </summary>
    public static void Check(ReadOnlySpan<byte> utf8)
    {
        try
        {
            CheckCore(utf8);
        }
        catch (InvalidOperationException e)
        {
            throw new JsonException("invalid UTF-8 or UTF-16 in a string", e);
        }
    }

    private static void CheckCore(ReadOnlySpan<byte> utf8)
    {
        Utf8JsonReader reader = new(utf8, _readerOptions);
        Stack<HashSet<string>?> scopes = new();
        while (reader.Read())
        {
            JsonTokenType token = reader.TokenType;
            if (token is JsonTokenType.StartObject)
            {
                scopes.Push(new HashSet<string>(StringComparer.Ordinal));
            }
            else if (token is JsonTokenType.StartArray)
            {
                scopes.Push(item: null);
            }
            else if (token is JsonTokenType.EndObject or JsonTokenType.EndArray)
            {
                _ = scopes.Pop();
            }
            else if (token is JsonTokenType.String)
            {
                _ = reader.GetString();
            }
            else if (token is JsonTokenType.PropertyName)
            {
                string name = reader.GetString()!;
                if (scopes.Peek() is { } names && !names.Add(name))
                {
                    throw new JsonException($"duplicate key {ContextLine.Escape(name)}");
                }
            }
        }
    }
}
