// Spec Z3 (#326): the strict shape helpers every per-repository configuration reader shares: the shipped data files
// (roles.json, verify-presets.json), the operator's copies, repositories.json and the repository's .lean-worker/config.json.
// A file is read as bytes of a regular file, never through a link, parsed by StrictJson (no comment, no trailing comma, no
// duplicate key at any depth, valid UTF-8), and each object is checked key by key: an unknown key, a wrong type or a value
// out of its range is a LaunchException (exit 2) naming the file and the key's path. Nothing is warned and nothing ignored.

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LeanWorker;

internal static class ConfigShape
{
    /// <summary>
    /// The largest configuration file read; a larger one refuses.
    /// </summary>
    internal const long MaxBytes = 256 * 1024;

    /// <summary>
    /// The bytes of the regular file <paramref name="file"/> (not a link, not a folder, at most <see cref="MaxBytes"/>);
    /// null only when <paramref name="optional"/> and nothing is there. Any other failure is a
    /// <see cref="LaunchException"/> naming the file.
    /// </summary>
    internal static byte[]? ReadBytes(string file, bool optional, string what)
    {
        if (PluginPins.Entry(file) is not { } entry)
        {
            return optional ? null : throw new LaunchException($"no {what} found (expected: {ContextLine.Escape(file)})");
        }

        if (entry.Type is not EntryType.Regular)
        {
            throw new LaunchException($"{ContextLine.Escape(file)} is not a regular file (a folder, a symbolic link, a FIFO or a device)");
        }

        try
        {
            using FileStream stream = new(file, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length > MaxBytes)
            {
                throw new LaunchException($"{ContextLine.Escape(file)} is larger than {MaxBytes.ToString(CultureInfo.InvariantCulture)} bytes");
            }

            byte[] bytes = new byte[(int)stream.Length];
            stream.ReadExactly(bytes);
            return bytes;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            throw new LaunchException($"{ContextLine.Escape(file)} could not be read: {ContextLine.Escape(ex.Message)}");
        }
    }

    /// <summary>
    /// The bytes as one JSON object by <see cref="StrictJson"/>, <c>schema</c> 1 required, its top-level keys within
    /// <paramref name="topKeys"/> (plus <c>schema</c>).
    /// </summary>
    internal static JsonObject Document(byte[] bytes, string file, params string[] topKeys)
    {
        JsonNode? node;
        try
        {
            node = StrictJson.Parse(bytes);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
        {
            throw new LaunchException($"{ContextLine.Escape(file)} is not valid strict JSON (no comment, no trailing comma, no duplicate key): {ContextLine.Escape(ex.Message)}");
        }

        JsonObject doc = node as JsonObject ?? throw new LaunchException($"{ContextLine.Escape(file)}: the document must be a JSON object, got {ContextLine.Kind(node)}");
        Keys(doc, file, "the top level", ["schema", .. topKeys]);
        if (doc["schema"] is not JsonValue sv || sv.GetValueKind() is not JsonValueKind.Number || !sv.TryGetValue(out int schema) || schema is not 1)
        {
            throw new LaunchException($"{ContextLine.Escape(file)}: schema is required and must be the number 1, got {ContextLine.Shown(doc["schema"])}");
        }

        return doc;
    }

    /// <summary>
    /// Refuses a key of <paramref name="obj"/> that is not in <paramref name="allowed"/>, naming its path.
    /// </summary>
    internal static void Keys(JsonObject obj, string file, string path, params string[] allowed)
    {
        foreach ((string key, _) in obj)
        {
            if (!allowed.Contains(key, StringComparer.Ordinal))
            {
                throw new LaunchException($"{ContextLine.Escape(file)}: unknown key {ContextLine.Escape(Join(path, key))} (allowed here: {string.Join(", ", allowed)})");
            }
        }
    }

    /// <summary>
    /// The object at <paramref name="key"/>; null when the key is absent; a non-object refuses.
    /// </summary>
    internal static JsonObject? Object(JsonObject parent, string key, string file, string path)
    {
        return !parent.ContainsKey(key)
            ? null
            : parent[key] as JsonObject ?? throw Wrong(file, Join(path, key), "an object", parent[key]);
    }

    /// <summary>
    /// The string at <paramref name="key"/>, non-empty and without control characters; null when absent.
    /// </summary>
    internal static string? Str(JsonObject parent, string key, string file, string path)
    {
        if (!parent.ContainsKey(key))
        {
            return null;
        }

        if (parent[key] is JsonValue v && v.GetValueKind() is JsonValueKind.String && v.TryGetValue(out string? s) && s.Length > 0 && !s.Any(c => char.IsControl(c)))
        {
            return s;
        }

        throw Wrong(file, Join(path, key), "a non-empty string", parent[key]);
    }

    /// <summary>
    /// The string at <paramref name="key"/> when it is one of <paramref name="allowed"/>; null when absent.
    /// </summary>
    internal static string? Enum(JsonObject parent, string key, string file, string path, params string[] allowed)
    {
        string? s = Str(parent, key, file, path);
        return s is null || allowed.Contains(s, StringComparer.Ordinal)
            ? s
            : throw new LaunchException($"{ContextLine.Escape(file)}: {ContextLine.Escape(Join(path, key))} is \"{ContextLine.Escape(s)}\", not one of {string.Join(" | ", allowed)}");
    }

    /// <summary>
    /// The boolean at <paramref name="key"/>; null when absent.
    /// </summary>
    internal static bool? Bool(JsonObject parent, string key, string file, string path)
    {
        if (!parent.ContainsKey(key))
        {
            return null;
        }

        return parent[key] is JsonValue v && v.GetValueKind() is JsonValueKind.True or JsonValueKind.False && v.TryGetValue(out bool b)
            ? b
            : throw Wrong(file, Join(path, key), "true or false", parent[key]);
    }

    /// <summary>
    /// The number at <paramref name="key"/> in (0, <paramref name="max"/>]; null when absent. A number over its ceiling
    /// refuses naming the ceiling.
    /// </summary>
    internal static decimal? Number(JsonObject parent, string key, string file, string path, decimal max)
    {
        if (!parent.ContainsKey(key))
        {
            return null;
        }

        if (parent[key] is not JsonValue v || v.GetValueKind() is not JsonValueKind.Number || !v.TryGetValue(out decimal d) || d <= 0m)
        {
            throw Wrong(file, Join(path, key), "a positive number", parent[key]);
        }

        return d <= max
            ? d
            : throw new LaunchException($"{ContextLine.Escape(file)}: {ContextLine.Escape(Join(path, key))} is {d.ToString(CultureInfo.InvariantCulture)}, over its ceiling {max.ToString(CultureInfo.InvariantCulture)}");
    }

    /// <summary>
    /// The array of non-empty strings at <paramref name="key"/> (at most <paramref name="limit"/> entries, no duplicate,
    /// each passing <paramref name="each"/> when given); null when absent.
    /// </summary>
    internal static List<string>? StrList(JsonObject parent, string key, string file, string path, int limit = 64, Action<string, string>? each = null)
    {
        if (!parent.ContainsKey(key))
        {
            return null;
        }

        if (parent[key] is not JsonArray array)
        {
            throw Wrong(file, Join(path, key), "an array of strings", parent[key]);
        }

        List<string> list = [];
        for (int i = 0; i < array.Count; i++)
        {
            string at = $"{Join(path, key)}[{i.ToString(CultureInfo.InvariantCulture)}]";
            if (array[i] is not JsonValue v || v.GetValueKind() is not JsonValueKind.String || !v.TryGetValue(out string? s) || s.Length is 0 || s.Any(c => char.IsControl(c)))
            {
                throw Wrong(file, at, "a non-empty string", array[i]);
            }

            each?.Invoke(s, $"{ContextLine.Escape(file)}: {ContextLine.Escape(at)}");
            if (list.Contains(s, StringComparer.Ordinal))
            {
                throw new LaunchException($"{ContextLine.Escape(file)}: {ContextLine.Escape(at)} repeats \"{ContextLine.Escape(s)}\"");
            }

            list.Add(s);
        }

        return list.Count > limit
            ? throw new LaunchException($"{ContextLine.Escape(file)}: {ContextLine.Escape(Join(path, key))} holds {list.Count.ToString(CultureInfo.InvariantCulture)} entries, over {limit.ToString(CultureInfo.InvariantCulture)}")
            : list;
    }

    /// <summary>
    /// Refuses <paramref name="value"/> unless it is a relative, plain path or glob (<paramref name="where"/> names the key):
    /// not rooted, no backslash, no empty, <c>.</c> or <c>..</c> segment, at most 200 characters. Z3.
    /// </summary>
    internal static void PlainPath(string value, string where)
    {
        string[] parts = value.Split('/');
        bool plain = value.Length <= 200 && !value.StartsWith('/') && !value.Contains('\\', StringComparison.Ordinal) && !value.Contains('~', StringComparison.Ordinal)
            && !parts.Any(p => p.Length is 0 || p is "." or "..");
        _ = plain ? 0 : throw new LaunchException($"{where} is \"{ContextLine.Escape(value)}\", which is not a relative, plain path (no leading /, no ., .. or empty segment, no backslash, no ~)");
    }

    /// <summary>
    /// The name rule of a role, a stack, a preset, a lock, a step or a class: <c>[A-Za-z0-9._-]{1,64}</c>.
    /// </summary>
    internal static void Name(string value, string where)
    {
        bool valid = value.Length is not (0 or > 64) && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');
        _ = valid ? 0 : throw new LaunchException($"{where} is \"{ContextLine.Escape(value)}\", which is not a name of [A-Za-z0-9._-]{{1,64}}");
    }

    /// <summary>
    /// The <paramref name="key"/> under <paramref name="path"/> as one dotted path.
    /// </summary>
    internal static string Join(string path, string key) => path.Length is 0 || path.StartsWith("the ", StringComparison.Ordinal) ? key : path + "." + key;

    internal static LaunchException Wrong(string file, string path, string expected, JsonNode? got) =>
        new($"{ContextLine.Escape(file)}: {ContextLine.Escape(path)} must be {expected}, got {ContextLine.Shown(got)}");

    /// <summary>
    /// The SHA-256 of <paramref name="bytes"/>, lower-case hex.
    /// </summary>
    internal static string Sha256(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    /// <summary>
    /// The SHA-256 of the compact JSON text of <paramref name="node"/> (the canonical form: the caller builds its objects
    /// with sorted keys), lower-case hex.
    /// </summary>
    internal static string Sha256(JsonNode node) => Sha256(Encoding.UTF8.GetBytes(node.ToJsonString()));
}
