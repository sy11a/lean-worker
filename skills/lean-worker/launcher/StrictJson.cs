// Strict parsing for every JSON answer of an opencode 2 server (Opencode2Api, so SessionInfo, SessionPage and
// TrackSessions; ServerProbe's /api/info): an object with a duplicate key, at any depth, is refused at parse time
// (JsonException, which each caller turns into its LaunchException), never later at a read. net8.0 has no
// duplicate-property option, so one eager reader pass checks every object before the document is built.

using System.Text.Json;
using System.Text.Json.Nodes;

namespace LeanWorker;

internal static class StrictJson
{
    /// <summary>
    /// The parsed document; <see cref="JsonException"/> when it is not JSON or any object repeats a key.
    /// </summary>
    public static JsonNode? Parse(byte[] utf8)
    {
        Check(utf8);
        return JsonNode.Parse(utf8);
    }

    /// <summary>
    /// Throws <see cref="JsonException"/> when <paramref name="utf8"/> is not one JSON document or any object in it
    /// repeats a key (names compared after unescaping, ordinal).
    /// </summary>
    public static void Check(ReadOnlySpan<byte> utf8)
    {
        Utf8JsonReader reader = new(utf8);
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
            else if (token is JsonTokenType.PropertyName && scopes.Peek() is { } names && !names.Add(reader.GetString()!))
            {
                throw new JsonException($"duplicate key {ContextLine.Escape(reader.GetString()!)}");
            }
        }
    }
}
