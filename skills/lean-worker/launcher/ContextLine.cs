// The context line (spec C2, C3, section 13): the share of a model's context window at which a run wraps up or an
// orchestrator reloads. The shipped context-line.json (next to the binary) holds the defaults; the user's file in
// the config directory overlays it per model. Both are validated by the same rules, and an invalid file fails
// every reader loudly instead of falling back to the default.

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LeanWorker;

internal sealed class ContextLine
{
    public const string FileName = "context-line.json";
    public const string Shipped = "shipped";
    public const string User = "user";

    /// <summary>
    /// The default line when neither file sets one (the spec's 0.40).
    /// </summary>
    public const double BuiltInDefault = 0.40;

    /// <summary>
    /// A line above this needs a reason and the operator's signature (C3).
    /// </summary>
    public const double SignedAbove = 0.40;

    private static readonly string[] _topKeys = ["schema", "default", "models"];
    private static readonly string[] _entryKeys = ["line", "window", "reason", "signedBy", "date"];

    private ContextLine(string shippedFile, string userFile, bool userFilePresent, double @default, string defaultSource,
                        IReadOnlyDictionary<string, ContextLineModel> models)
    {
        ShippedFile = shippedFile;
        UserFile = userFile;
        UserFilePresent = userFilePresent;
        Default = @default;
        DefaultSource = defaultSource;
        Models = models;
    }

    public string ShippedFile { get; }
    public string UserFile { get; }
    public bool UserFilePresent { get; }
    public double Default { get; }

    /// <summary>
    /// <c>default (user)</c>, <c>default (shipped)</c> or <c>default (built-in)</c>.
    /// </summary>
    public string DefaultSource { get; }

    /// <summary>
    /// The merged model entries, keyed by "provider/model".
    /// </summary>
    public IReadOnlyDictionary<string, ContextLineModel> Models { get; }

    /// <summary>
    /// The shipped defaults, copied next to the launcher by the build.
    /// </summary>
    public static string ShippedPath() => Path.Combine(AppContext.BaseDirectory, FileName);

    /// <summary>
    /// Loads the shipped file next to the launcher and the user's file in <paramref name="dir"/>.
    /// </summary>
    public static ContextLine Load(ConfigDir dir) => Load(dir, ShippedPath());

    /// <summary>
    /// Loads <paramref name="shippedFile"/> and overlays the user's file in <paramref name="dir"/> per model:
    /// a user entry's line (with its reason, signer and date) and window each replace the shipped ones. A missing
    /// user file means the shipped defaults alone; a missing shipped file, or an unreadable, malformed or invalid
    /// file of either kind, throws <see cref="LaunchException"/> naming the file and the rule.
    /// </summary>
    public static ContextLine Load(ConfigDir dir, string shippedFile)
    {
        if (!File.Exists(shippedFile))
        {
            throw new LaunchException($"no {FileName} found (expected one next to the launcher: {shippedFile})");
        }

        (double? shippedDefault, Dictionary<string, ContextLineEntry> shippedModels) = Parse(Read(shippedFile), shippedFile);
        string userFile = dir.File(FileName);
        bool userPresent = File.Exists(userFile);
        (double? userDefault, Dictionary<string, ContextLineEntry> userModels) = userPresent
            ? Parse(Read(userFile), userFile)
            : (null, new Dictionary<string, ContextLineEntry>(StringComparer.Ordinal));

        Dictionary<string, ContextLineModel> merged = new(StringComparer.Ordinal);
        foreach ((string key, ContextLineEntry e) in shippedModels)
        {
            merged[key] = new ContextLineModel(e, e.Line is null ? null : Shipped, e.Window is null ? null : Shipped);
        }

        foreach ((string key, ContextLineEntry u) in userModels)
        {
            merged[key] = merged.TryGetValue(key, out ContextLineModel? s) ? Overlay(s, u) : new ContextLineModel(u, u.Line is null ? null : User, u.Window is null ? null : User);
        }

        (double def, string defSource) = (BuiltInDefault, "default (built-in)");
        if (userDefault is { } ud)
        {
            (def, defSource) = (ud, $"default ({User})");
        }
        else if (shippedDefault is { } sd)
        {
            (def, defSource) = (sd, $"default ({Shipped})");
        }

        return new ContextLine(Path.GetFullPath(shippedFile), Path.GetFullPath(userFile), userPresent, def, defSource, merged);
    }

    private static ContextLineModel Overlay(ContextLineModel shipped, ContextLineEntry user)
    {
        ContextLineEntry s = shipped.Entry;
        bool userLine = user.Line is not null;
        bool userWindow = user.Window is not null;
        ContextLineEntry entry = userLine
            ? new ContextLineEntry(user.Line, userWindow ? user.Window : s.Window, user.Reason, user.SignedBy, user.Date)
            : s with { Window = userWindow ? user.Window : s.Window };
        return new ContextLineModel(entry, userLine ? User : shipped.LineSource, userWindow ? User : shipped.WindowSource);
    }

    /// <summary>
    /// The line and window for "provider/model": the entry's line, else the default; the entry's window, else null.
    /// The key matches exactly.
    /// </summary>
    public ContextLineResolution Resolve(string providerModel)
    {
        if (!Models.TryGetValue(providerModel, out ContextLineModel? m))
        {
            return new ContextLineResolution(providerModel, Default, Window: null, DefaultSource, WindowSource: null);
        }

        return m.Entry.Line is { } line
            ? new ContextLineResolution(providerModel, line, m.Entry.Window, m.LineSource ?? User, m.WindowSource)
            : new ContextLineResolution(providerModel, Default, m.Entry.Window, DefaultSource, m.WindowSource);
    }

    private static string Read(string file)
    {
        try { return File.ReadAllText(file); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw new LaunchException($"{file} could not be read: {ex.Message}"); }
    }

    /// <summary>
    /// Parses and validates one file's text (C3): strict JSON, known keys only, schema 1, lines in (0, 1),
    /// windows positive integers, a line above 0.40 with a reason and signedBy "operator", no type coercion.
    /// </summary>
    internal static (double? Default, Dictionary<string, ContextLineEntry> Models) Parse(string text, string file)
    {
        JsonObject doc = Document(text, file);
        RejectUnknown(doc.Select(kv => kv.Key), _topKeys, file, "top level");
        if (!doc.ContainsKey("schema"))
        {
            throw new LaunchException($"{file}: schema is required and must be 1");
        }

        if (doc["schema"] is not JsonValue sv || sv.GetValueKind() is not JsonValueKind.Number || !sv.TryGetValue(out int schema) || schema is not 1)
        {
            throw new LaunchException($"{file}: schema must be the number 1, got {Shown(doc["schema"])}");
        }

        double? def = null;
        if (doc.ContainsKey("default"))
        {
            def = Line(doc["default"], file, "default");
            // The top level has no reason or signedBy key (unknown keys are refused above), so a default above
            // 0.40 can never be signed: the operator raises one model's line in its entry, not every model's.
            if (def.Value > SignedAbove)
            {
                throw new LaunchException($"{AboveText(file, "default", def.Value)}; the default cannot carry the reason and signedBy \"operator\" it needs, so raise a model's line in its entry instead");
            }
        }

        Dictionary<string, ContextLineEntry> models = new(StringComparer.Ordinal);
        if (doc.ContainsKey("models"))
        {
            if (doc["models"] is not JsonObject ms)
            {
                throw new LaunchException($"{file}: models must be an object, got {Kind(doc["models"])}");
            }

            foreach ((string key, JsonNode? value) in ms)
            {
                models[key] = Entry(key, value, file);
            }
        }

        return (def, models);
    }

    /// <summary>
    /// The text as a JSON object, with a duplicate key at any depth refused first: a JsonObject finds a duplicate
    /// only when it is first enumerated, which for a nested object would be outside this method's try.
    /// </summary>
    private static JsonObject Document(string text, string file)
    {
        try
        {
            if (DuplicateKey(text) is { } dup)
            {
                throw new LaunchException($"{file} is not valid JSON: duplicate key \"{dup.Key}\" at {dup.Where}");
            }

            JsonNode? node = JsonNode.Parse(text);
            return node as JsonObject ?? throw new LaunchException($"{file}: the document must be a JSON object, got {Kind(node)}");
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        {
            throw new LaunchException($"{file} is not valid JSON: {ex.Message}");
        }
    }

    private sealed class Container(string path, HashSet<string>? keys)
    {
        public string Path { get; } = path;

        /// <summary>
        /// The keys seen so far in an object; null for an array.
        /// </summary>
        public HashSet<string>? Keys { get; } = keys;

        public string? Property { get; set; }

        public int Index { get; set; }
    }

    /// <summary>
    /// The first key that appears twice in one object, at any depth, with the object's path ("top level",
    /// "models", "models[\"a/b\"]"); null when every object's keys are distinct. Malformed text throws
    /// JsonException; the caller reports it as invalid JSON.
    /// </summary>
    private static (string Key, string Where)? DuplicateKey(string text)
    {
        Utf8JsonReader reader = new(System.Text.Encoding.UTF8.GetBytes(text));
        Stack<Container> open = new();
        while (reader.Read())
        {
            JsonTokenType t = reader.TokenType;
            if (t is JsonTokenType.PropertyName)
            {
                Container obj = open.Peek();
                string key = reader.GetString()!;
                if (!obj.Keys!.Add(key))
                {
                    return (key, obj.Path.Length is 0 ? "top level" : obj.Path);
                }

                obj.Property = key;
            }
            else if (t is JsonTokenType.StartObject or JsonTokenType.StartArray)
            {
                string path = open.Count is 0 ? string.Empty : ChildPath(open.Peek());
                open.Push(new Container(path, t is JsonTokenType.StartObject ? new HashSet<string>(StringComparer.Ordinal) : null));
            }
            else if (t is JsonTokenType.EndObject or JsonTokenType.EndArray)
            {
                _ = open.Pop();
            }
            else if (open.Count > 0 && open.Peek().Keys is null)
            {
                open.Peek().Index++;
            }
        }

        return null;
    }

    private static string ChildPath(Container parent)
    {
        if (parent.Keys is null)
        {
            return $"{parent.Path}[{parent.Index++.ToString(CultureInfo.InvariantCulture)}]";
        }

        return parent.Path.Length is 0 ? parent.Property! : $"{parent.Path}[\"{parent.Property}\"]";
    }

    private static ContextLineEntry Entry(string key, JsonNode? value, string file)
    {
        string where = $"models[\"{key}\"]";
        if (key.Length is 0)
        {
            throw new LaunchException($"{file}: a model key must not be empty");
        }

        if (value is not JsonObject e)
        {
            throw new LaunchException($"{file}: {where} must be an object, got {Kind(value)}");
        }

        RejectUnknown(e.Select(kv => kv.Key), _entryKeys, file, where);
        double? line = e.ContainsKey("line") ? Line(e["line"], file, $"{where}.line") : null;
        long? window = e.ContainsKey("window") ? Window(e["window"], file, $"{where}.window") : null;
        string? reason = Optional(e, "reason", file, where);
        string? signedBy = Optional(e, "signedBy", file, where);
        string? date = Optional(e, "date", file, where);
        if (line is { } l)
        {
            CheckSigned(l, reason, signedBy, file, $"{where}.line");
        }

        return new ContextLineEntry(line, window, reason, signedBy, date);
    }

    private static void RejectUnknown(IEnumerable<string> keys, string[] allowed, string file, string where)
    {
        string? unknown = keys.FirstOrDefault(k => !allowed.Contains(k, StringComparer.Ordinal));
        if (unknown is null)
        {
            return;
        }

        throw new LaunchException($"{file}: unknown key \"{unknown}\" at {where} (allowed: {string.Join(", ", allowed)})");
    }

    private static double Line(JsonNode? node, string file, string where)
    {
        if (node is not JsonValue v || v.GetValueKind() is not JsonValueKind.Number || !v.TryGetValue(out double d) || !double.IsFinite(d))
        {
            throw new LaunchException($"{file}: {where} must be a number, got {Shown(node)}");
        }

        if (d is <= 0 or >= 1)
        {
            throw new LaunchException($"{file}: {where} must be above 0 and below 1, got {d.ToString(CultureInfo.InvariantCulture)}");
        }

        return d;
    }

    private static long Window(JsonNode? node, string file, string where)
    {
        if (node is not JsonValue v || v.GetValueKind() is not JsonValueKind.Number || !v.TryGetValue(out long n) || n <= 0)
        {
            throw new LaunchException($"{file}: {where} must be a positive integer (tokens), got {Shown(node)}");
        }

        return n;
    }

    private static string AboveText(string file, string where, double line) =>
        $"{file}: {where} is {line.ToString(CultureInfo.InvariantCulture)}, above {SignedAbove.ToString("0.00", CultureInfo.InvariantCulture)}";

    private static void CheckSigned(double line, string? reason, string? signedBy, string file, string where)
    {
        if (line <= SignedAbove)
        {
            return;
        }

        string above = AboveText(file, where, line);
        if (string.IsNullOrWhiteSpace(reason))
        {
            throw new LaunchException($"{above}, and needs a non-empty \"reason\"");
        }

        if (signedBy is "operator")
        {
            return;
        }

        throw new LaunchException($"{above}, and needs \"signedBy\": \"operator\" (got {(signedBy is null ? "none" : $"\"{signedBy}\"")})");
    }

    private static string? Optional(JsonObject o, string key, string file, string where)
    {
        if (!o.ContainsKey(key))
        {
            return null;
        }

        JsonNode? node = o[key];
        return node is JsonValue v && v.GetValueKind() is JsonValueKind.String && v.TryGetValue(out string? s)
            ? s
            : throw new LaunchException($"{file}: {where}.{key} must be a string, got {Shown(node)}");
    }

    private static string Kind(JsonNode? node)
    {
        if (node is null)
        {
            return "null";
        }

        return node.GetValueKind() switch
        {
            JsonValueKind.Object => "an object",
            JsonValueKind.Array => "an array",
            JsonValueKind.String => "a string",
            JsonValueKind.Number => "a number",
            JsonValueKind.True or JsonValueKind.False => "a boolean",
            _ => "null",
        };
    }

    private static string Shown(JsonNode? node) => node is JsonValue ? $"{Kind(node)} {node.ToJsonString()}" : Kind(node);

    /// <summary>
    /// The merged file as the command's JSON shows it: schema, default and the model entries (absent fields left out).
    /// </summary>
    public JsonObject ToJson()
    {
        JsonObject models = [];
        foreach ((string key, ContextLineModel m) in Models.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            JsonObject e = [];
            ContextLineEntry x = m.Entry;
            if (x.Line is { } l) { e["line"] = l; }
            if (x.Window is { } w) { e["window"] = w; }
            if (x.Reason is { } r) { e["reason"] = r; }
            if (x.SignedBy is { } s) { e["signedBy"] = s; }
            if (x.Date is { } d) { e["date"] = d; }
            models[key] = e;
        }

        return new JsonObject { ["schema"] = 1, ["default"] = Default, ["models"] = models };
    }
}
