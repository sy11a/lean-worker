using System.Text.Json;
using System.Text.Json.Nodes;

namespace LeanWorker.Harness;

/// <summary>
/// The shape of JSON values (spec H3): field names, nesting and JSON types, never the values. A leaf is the type name
/// (<c>"string"</c>, <c>"number"</c>, <c>"boolean"</c>, <c>"null"</c>; several types of one field are joined with
/// <c>|</c>), an object is an object of its fields' shapes, an array is an array of at most one shape (the merge of its
/// items), and a field that held values of different kinds is <c>{"$union": [...]}</c>. Object keys that are ids or
/// paths (a map keyed by session id or directory) are replaced by <c>&lt;id&gt;</c> or <c>&lt;path&gt;</c>, so a
/// shape holds nothing of the machine it was recorded on.
/// </summary>
internal static class JsonShape
{
    /// <summary>
    /// The key of a union of shapes of different kinds.
    /// </summary>
    public const string UnionKey = "$union";

    private static readonly string[] _kinds = ["leaf", "object", "array"];

    /// <summary>
    /// The shape of <paramref name="value"/>.
    /// </summary>
    public static JsonNode Of(JsonNode? value)
    {
        return value switch
        {
            null => JsonValue.Create("null"),
            JsonObject obj => OfObject(obj),
            JsonArray array => OfArray(array),
            _ => JsonValue.Create(value.GetValueKind() switch
            {
                JsonValueKind.String => "string",
                JsonValueKind.Number => "number",
                JsonValueKind.True or JsonValueKind.False => "boolean",
                _ => "null",
            }),
        };
    }

    /// <summary>
    /// One shape that covers both <paramref name="a"/> and <paramref name="b"/>: the fields of both objects, the merged
    /// items of both arrays, the joined types of two leaves, else a union. Neither argument is changed.
    /// </summary>
    public static JsonNode Merge(JsonNode a, JsonNode b)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);
        SortedSet<string> leaves = new(StringComparer.Ordinal);
        JsonObject? obj = null;
        JsonArray? array = null;
        foreach (JsonNode alternative in Alternatives(a).Concat(Alternatives(b)))
        {
            if (alternative is JsonObject o)
            {
                obj = obj is null ? (JsonObject)o.DeepClone() : MergeObjects(obj, o);
            }
            else if (alternative is JsonArray arr)
            {
                array = array is null ? (JsonArray)arr.DeepClone() : MergeArrays(array, arr);
            }
            else
            {
                leaves.UnionWith(alternative.GetValue<string>().Split('|'));
            }
        }

        List<JsonNode> kinds = [];
        if (leaves.Count > 0)
        {
            kinds.Add(JsonValue.Create(string.Join('|', leaves)));
        }

        if (obj is not null)
        {
            kinds.Add(obj);
        }

        if (array is not null)
        {
            kinds.Add(array);
        }

        return kinds.Count is 1 ? kinds[0] : new JsonObject { [UnionKey] = new JsonArray([.. kinds]) };
    }

    /// <summary>
    /// Every difference between the shape <paramref name="expected"/> (a fixture) and <paramref name="actual"/> (this
    /// run), one line each, with the path of the field: a missing field, a new field, another type or kind.
    /// </summary>
    public static void Diff(string path, JsonNode? expected, JsonNode? actual, ICollection<string> differences)
    {
        ArgumentNullException.ThrowIfNull(differences);
        if (expected is null || actual is null)
        {
            if (expected is not null)
            {
                differences.Add(path + ": field missing, the fixture has " + Describe(expected));
            }
            else if (actual is not null)
            {
                differences.Add(path + ": new field, " + Describe(actual));
            }

            return;
        }

        if (expected is JsonObject e && actual is JsonObject a && e.ContainsKey(UnionKey) == a.ContainsKey(UnionKey))
        {
            DiffObjects(path, e, a, differences);
        }
        else if (expected is JsonArray ea && actual is JsonArray aa)
        {
            DiffArrays(path, ea, aa, differences);
        }
        else if (expected is JsonValue ev && actual is JsonValue av)
        {
            if (!string.Equals(ev.GetValue<string>(), av.GetValue<string>(), StringComparison.Ordinal))
            {
                differences.Add(path + ": type " + ev.GetValue<string>() + " in the fixture, " + av.GetValue<string>() + " in this run");
            }
        }
        else
        {
            differences.Add(path + ": the fixture has " + Describe(expected) + ", this run " + Describe(actual));
        }
    }

    private static JsonObject OfObject(JsonObject obj)
    {
        JsonObject shape = [];
        foreach ((string key, JsonNode? field) in obj)
        {
            string name = ScrubKey(key);
            shape[name] = shape[name] is JsonNode seen ? Merge(seen, Of(field)) : Of(field);
        }

        return Sorted(shape);
    }

    private static JsonArray OfArray(JsonArray array)
    {
        JsonNode? items = null;
        foreach (JsonNode? item in array)
        {
            items = items is null ? Of(item) : Merge(items, Of(item));
        }

        return items is null ? [] : [items];
    }

    private static void DiffObjects(string path, JsonObject expected, JsonObject actual, ICollection<string> differences)
    {
        if (expected[UnionKey] is JsonArray expectedUnion)
        {
            JsonArray actualUnion = (JsonArray)actual[UnionKey]!;
            foreach (string kind in _kinds)
            {
                Diff(path + "<" + kind + ">", KindOf(expectedUnion, kind), KindOf(actualUnion, kind), differences);
            }

            return;
        }

        foreach ((string key, JsonNode? field) in expected)
        {
            Diff(path + "." + key, field, actual[key], differences);
        }

        foreach ((string key, JsonNode? field) in actual)
        {
            if (!expected.ContainsKey(key))
            {
                Diff(path + "." + key, expected: null, field, differences);
            }
        }
    }

    private static void DiffArrays(string path, JsonArray expected, JsonArray actual, ICollection<string> differences)
    {
        if ((expected.Count is 0) != (actual.Count is 0))
        {
            differences.Add(path + ": the fixture has " + Describe(expected) + ", this run " + Describe(actual));
        }
        else if (expected.Count > 0)
        {
            Diff(path + "[]", expected[0], actual[0], differences);
        }
    }

    private static JsonNode? KindOf(JsonArray union, string kind)
    {
        return union.FirstOrDefault(node => kind switch
        {
            "object" => node is JsonObject,
            "array" => node is JsonArray,
            _ => node is JsonValue,
        });
    }

    private static string Describe(JsonNode shape)
    {
        return shape switch
        {
            JsonValue v => "type " + v.GetValue<string>(),
            JsonArray { Count: 0 } => "an empty array",
            JsonArray => "an array",
            JsonObject o when o.ContainsKey(UnionKey) => "a union " + o.ToJsonString(),
            _ => "an object",
        };
    }

    private static IEnumerable<JsonNode> Alternatives(JsonNode shape) => shape is JsonObject o && o[UnionKey] is JsonArray union ? union.Select(node => node!) : [shape];

    private static JsonObject MergeObjects(JsonObject into, JsonObject other)
    {
        foreach ((string key, JsonNode? field) in other)
        {
            into[key] = into[key] is JsonNode seen ? Merge(seen, field!) : field!.DeepClone();
        }

        return Sorted(into);
    }

    private static JsonArray MergeArrays(JsonArray into, JsonArray other)
    {
        if (other.Count is 0)
        {
            return into;
        }

        return into.Count is 0 ? (JsonArray)other.DeepClone() : [Merge(into[0]!, other[0]!)];
    }

    private static JsonObject Sorted(JsonObject shape)
    {
        List<KeyValuePair<string, JsonNode?>> fields = [.. shape.OrderBy(pair => pair.Key, StringComparer.Ordinal)];
        shape.Clear();
        return new JsonObject(fields);
    }

    /// <summary>
    /// A key that is a path (starts with / or ~) or an id (2 to 5 lower-case letters, an underscore, then 8 or more
    /// letters and digits, as <c>ses_…</c>, <c>msg_…</c>) is not a field name but a map key, replaced by a placeholder.
    /// </summary>
    private static string ScrubKey(string key)
    {
        if (key.StartsWith('/') || key.StartsWith('~'))
        {
            return "<path>";
        }

        int underscore = key.IndexOf('_', StringComparison.Ordinal);
        bool isId = underscore is >= 2 and <= 5
            && key.AsSpan(0, underscore).ToString().All(c => c is >= 'a' and <= 'z')
            && key.Length - underscore - 1 >= 8
            && key.AsSpan(underscore + 1).ToString().All(c => char.IsAsciiLetterOrDigit(c));
        return isId ? "<id>" : key;
    }
}
