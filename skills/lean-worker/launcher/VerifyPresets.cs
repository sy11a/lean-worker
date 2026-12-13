// Spec Z15, Z60, Z66 (#326, D35): a verify preset is shipped data (verify-presets.json next to the launcher, changed by pull
// request): its argv template, its tiers (fast, full), an affected-only form or none, what a failure means (blocking,
// warning), how its report is read, the command patterns it implies, and the lock and sandbox its step needs. Z66's
// `sandboxed` is the per-preset decision whether a v2 step runs inside the tool-shell sandbox — a measured decision
// (HX-Q-gate-sandboxed), not a guessed one: the shipped default is false (the step runs on the host as v1 does), and the
// verify runner refuses a preset whose value is true until the measurement decides it. The shipped families are dotnet and
// rust. The operator's copy in the lean-worker config directory ADDS families, presets and named locks (it never replaces
// or removes a shipped one: a name both files hold refuses). No chain is built in. Strict (StrictJson, schema 1).

using System.Text.Json.Nodes;

namespace LeanWorker;

internal sealed class VerifyPresets
{
    public const string FileName = "verify-presets.json";

    private readonly Dictionary<string, Preset> _presets = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Family> _families = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _locks = new(StringComparer.Ordinal);

    private VerifyPresets()
    {
    }

    public static VerifyPresets ForHost() => Load(Path.Combine(AppContext.BaseDirectory, FileName), ConfigDir.FromEnvironment().File(FileName));

    /// <summary>
    /// Loads <paramref name="shippedFile"/> (required) and adds the operator's <paramref name="userFile"/> (optional).
    /// </summary>
    public static VerifyPresets Load(string shippedFile, string userFile)
    {
        VerifyPresets all = new();
        all.Parse(ConfigShape.ReadBytes(shippedFile, optional: false, FileName)!, shippedFile);
        if (ConfigShape.ReadBytes(userFile, optional: true, FileName) is { } user)
        {
            all.Parse(user, userFile);
        }

        return all;
    }

    public bool HasFamily(string name) => _families.ContainsKey(name);

    public bool HasLock(string name) => _locks.ContainsKey(name);

    /// <summary>
    /// The scope a named lock was declared with (<c>machine</c> or <c>repository</c>) — what the verify runner places
    /// the lock by (Z60: "the lock and sandbox its step needs"). A lock no file defined refuses.
    /// </summary>
    public string LockScope(string name)
    {
        return _locks.TryGetValue(name, out string? scope)
            ? scope
            : throw new LaunchException($"the lock \"{ContextLine.Escape(name)}\" is not one verify-presets.json defines");
    }

    public IEnumerable<string> FamilyNames => _families.Keys.Order(StringComparer.Ordinal);

    public Family GetFamily(string name) => _families[name];

    public Preset? Find(string id) => _presets.GetValueOrDefault(id);

    private void Parse(byte[] bytes, string file)
    {
        JsonObject doc = ConfigShape.Document(bytes, file, "locks", "families");
        foreach ((string name, JsonNode? value) in ConfigShape.Object(doc, "locks", file, string.Empty) ?? [])
        {
            ConfigShape.Name(name, $"{ContextLine.Escape(file)}: the lock");
            JsonObject l = value as JsonObject ?? throw ConfigShape.Wrong(file, $"locks.{name}", "an object", value);
            ConfigShape.Keys(l, file, $"locks.{name}", "scope");
            _ = ConfigShape.Enum(l, "scope", file, $"locks.{name}", "machine", "repository");
            if (!_locks.TryAdd(name, l["scope"]!.GetValue<string>()))
            {
                throw new LaunchException($"{ContextLine.Escape(file)}: the lock \"{ContextLine.Escape(name)}\" is already defined (the operator's file adds locks, it does not replace one)");
            }
        }

        foreach ((string name, JsonNode? value) in ConfigShape.Object(doc, "families", file, string.Empty) ?? [])
        {
            ConfigShape.Name(name, $"{ContextLine.Escape(file)}: the family");
            string path = $"families.{name}";
            JsonObject f = value as JsonObject ?? throw ConfigShape.Wrong(file, path, "an object", value);
            ConfigShape.Keys(f, file, path, "required", "presets");
            if (_families.ContainsKey(name))
            {
                throw new LaunchException($"{ContextLine.Escape(file)}: the family \"{ContextLine.Escape(name)}\" is already defined (the operator's file adds families, it does not replace one)");
            }

            List<string> ids = [];
            foreach ((string id, JsonNode? p) in ConfigShape.Object(f, "presets", file, path) ?? throw new LaunchException($"{ContextLine.Escape(file)}: {path}.presets is required"))
            {
                ConfigShape.Name(id, $"{ContextLine.Escape(file)}: the preset");
                if (_presets.ContainsKey(id))
                {
                    throw new LaunchException($"{ContextLine.Escape(file)}: the preset \"{ContextLine.Escape(id)}\" is already defined");
                }

                _presets[id] = ParsePreset(id, name, p as JsonObject ?? throw ConfigShape.Wrong(file, $"{path}.presets.{id}", "an object", p), file, $"{path}.presets.{id}");
                ids.Add(id);
            }

            List<string> required = ConfigShape.StrList(f, "required", file, path) ?? [];
            foreach (string r in required.Where(r => !ids.Contains(r, StringComparer.Ordinal)))
            {
                throw new LaunchException($"{ContextLine.Escape(file)}: {path}.required names \"{ContextLine.Escape(r)}\", which is not one of the family's presets");
            }

            _families[name] = new Family(name, required, ids);
        }
    }

    private Preset ParsePreset(string id, string family, JsonObject p, string file, string path)
    {
        ConfigShape.Keys(p, file, path, "argv", "tiers", "affected", "failure", "report", "commands", "lock", "sandbox", "sandboxed");
        List<string> argv = ConfigShape.StrList(p, "argv", file, path) ?? throw new LaunchException($"{ContextLine.Escape(file)}: {path}.argv is required");
        List<string> tiers = ConfigShape.StrList(p, "tiers", file, path, 2, (t, w) => _ = t is "fast" or "full" ? 0 : throw new LaunchException($"{w} must be fast or full")) ?? throw new LaunchException($"{ContextLine.Escape(file)}: {path}.tiers is required");
        List<string>? affected = ParseAffected(p, file, path);
        string failure = ConfigShape.Enum(p, "failure", file, path, "blocking", "warning") ?? throw new LaunchException($"{ContextLine.Escape(file)}: {path}.failure is required");
        string report = ConfigShape.Enum(p, "report", file, path, "exit-code", "trx", "junit-xml", "text") ?? throw new LaunchException($"{ContextLine.Escape(file)}: {path}.report is required");
        List<string> commands = ConfigShape.StrList(p, "commands", file, path) ?? throw new LaunchException($"{ContextLine.Escape(file)}: {path}.commands is required");
        string? lockName = p["lock"] is null ? null : ConfigShape.Str(p, "lock", file, path);
        if (lockName is not null && !_locks.ContainsKey(lockName))
        {
            throw new LaunchException($"{ContextLine.Escape(file)}: {path}.lock names \"{ContextLine.Escape(lockName)}\", which no verify-presets.json defines under locks");
        }

        // Z66: the v2 sandbox decision is measured per preset (HX-Q-gate-sandboxed). The field is present with the
        // shipped default (false: the step runs on the host, as v1 does); the verify runner refuses a preset whose
        // value is true until the measurement decides one — the data parses, the behaviour waits.
        bool sandboxed = ConfigShape.Bool(p, "sandboxed", file, path) ?? false;

        return new Preset(id, family, argv, tiers, affected, failure, report, commands, lockName, ParseSandbox(p, file, path), sandboxed);
    }

    private static List<string>? ParseAffected(JsonObject p, string file, string path)
    {
        if (p["affected"] is not { } node)
        {
            return null;
        }

        JsonObject obj = node as JsonObject ?? throw ConfigShape.Wrong(file, path + ".affected", "an object or null", node);
        ConfigShape.Keys(obj, file, path + ".affected", "argv");
        return ConfigShape.StrList(obj, "argv", file, path + ".affected") ?? throw new LaunchException($"{ContextLine.Escape(file)}: {path}.affected.argv is required");
    }

    private static PresetSandbox ParseSandbox(JsonObject p, string file, string path)
    {
        JsonObject sandbox = ConfigShape.Object(p, "sandbox", file, path) ?? throw new LaunchException($"{ContextLine.Escape(file)}: {path}.sandbox is required");
        ConfigShape.Keys(sandbox, file, path + ".sandbox", "network", "writes");
        string network = ConfigShape.Enum(sandbox, "network", file, path + ".sandbox", "none", "registry") ?? throw new LaunchException($"{ContextLine.Escape(file)}: {path}.sandbox.network is required");
        List<string> writes = ConfigShape.StrList(sandbox, "writes", file, path + ".sandbox", 64, (w, where) => ConfigShape.PlainPath(w, where)) ?? [];
        return new PresetSandbox(network, writes);
    }
}
