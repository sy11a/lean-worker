// Spec Z1, Z3, Z13 (#326, D25, D27, D29): one tier of the configuration, parsed strictly into types. The repository's
// .lean-worker/config.json, the operator's override for a repository and the operator's machine-wide default (the last two
// are sections of repositories.json) share one shape and one parser: the optional sections backlog (the repository's file
// only), worktree, roles, verify and review, and no other key at any level. A wrong type, an unknown preset, stack, role or
// lock, a number over its ceiling, or a path that is not relative and plain refuses with the key's path (exit 2). Models and
// families are checked against the price book and the context line afterwards (RepoPolicy.CheckModels). The operator's
// tiers may also set a role's permissionMode and waive a verify step with a reason; the repository's file may not.
// The repository's file alone may give verify.units, the path-to-unit map (Z64).

using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace LeanWorker;

internal sealed partial record TierConfig(string Tier, string File, BacklogSetting? Backlog, WorktreeSetting? Worktree, Dictionary<string, RoleSetting> Roles,
    List<string>? Stacks, List<StepSetting>? Steps, List<Waiver>? Waive, ReviewSetting? Review, List<UnitMap>? Units = null)
{
    public const string RepositoryTier = "repository";
    public const string OverrideTier = "override";
    public const string MachineTier = "machine";

    /// <summary>
    /// The most review rounds on a MAJOR a file may ask for (D36's ceiling; the operator's tiers may lower it).
    /// </summary>
    internal const int MajorRoundsCeiling = 3;

    [GeneratedRegex(@"^[A-Za-z0-9._-]{1,100}/[A-Za-z0-9._-]{1,100}\z", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Forge();

    [GeneratedRegex(@"^[A-Za-z0-9._][A-Za-z0-9._/-]{0,99}\z", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex GitRef();

    [GeneratedRegex(@"^[A-Za-z0-9._:/@+-]{1,100}\z", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex ModelId();

    [GeneratedRegex(@"^Bash\([^()\r\n]{1,200}\)\z", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Pattern();

    [GeneratedRegex(@"^[A-Za-z0-9]([A-Za-z0-9.-]{0,251}[A-Za-z0-9])?\z", RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Host();

    /// <summary>
    /// Parses <paramref name="doc"/> (already past <see cref="ConfigShape.Document"/> for a file; the section's object for
    /// an operator tier). A <paramref name="tier"/> other than the repository's is the operator's own (permissionMode, waive; no backlog).
    /// </summary>
    internal static TierConfig Parse(JsonObject doc, string file, string tier, RoleTable roles, VerifyPresets presets)
    {
        bool op = tier is not RepositoryTier;
        string top = op ? "the section" : "the top level";
        ConfigShape.Keys(doc, file, top, op ? ["worktree", "roles", "verify", "review"] : ["schema", "backlog", "worktree", "roles", "verify", "review"]);
        JsonObject? verify = ConfigShape.Object(doc, "verify", file, string.Empty);
        List<string>? stacks = null;
        List<StepSetting>? steps = null;
        List<Waiver>? waive = null;
        List<UnitMap>? units = null;
        if (verify is not null)
        {
            ConfigShape.Keys(verify, file, "verify", op ? ["stacks", "steps", "waive"] : ["stacks", "steps", "units"]);
            stacks = ConfigShape.StrList(verify, "stacks", file, "verify", 16, (s, w) =>
            {
                ConfigShape.Name(s, w);
                _ = presets.HasFamily(s) ? 0 : throw new LaunchException($"{w}: unknown stack \"{ContextLine.Escape(s)}\" (the stacks: {string.Join(", ", presets.FamilyNames)}); the operator adds a family in {VerifyPresets.FileName}");
            });
            steps = ParseSteps(verify, file, presets);
            waive = op ? Waivers(verify, file) : null;
            units = op ? null : ParseUnits(verify, file, presets);
        }

        return new TierConfig(tier, file, op ? null : ParseBacklog(doc, file), ParseWorktree(doc, file), ParseRoles(doc, file, op, roles), stacks, steps, waive, ParseReview(doc, file), units);
    }

    /// <summary>
    /// The top-level section <paramref name="key"/> of the tier document, its keys checked when present; null when the
    /// section is absent. The one reader behind backlog, worktree and review, which share the section shape.
    /// </summary>
    private static JsonObject? Section(JsonObject doc, string file, string key, params string[] allowed)
    {
        JsonObject? section = ConfigShape.Object(doc, key, file, string.Empty);
        if (section is null)
        {
            return null;
        }

        ConfigShape.Keys(section, file, key, allowed);
        return section;
    }

    private static BacklogSetting? ParseBacklog(JsonObject doc, string file)
    {
        if (Section(doc, file, "backlog", "provider", "repository", "root", "labels") is not { } b)
        {
            return null;
        }

        string provider = ConfigShape.Enum(b, "provider", file, "backlog", "github", "files") ?? throw new LaunchException($"{ContextLine.Escape(file)}: backlog.provider is required (github | files)");
        string? repository = ConfigShape.Str(b, "repository", file, "backlog");
        string? root = ConfigShape.Str(b, "root", file, "backlog");
        if (provider is "github")
        {
            _ = repository is not null && Forge().IsMatch(repository) ? 0 : throw new LaunchException($"{ContextLine.Escape(file)}: backlog.repository must be owner/name for the github provider, got {(repository is null ? "nothing" : $"\"{ContextLine.Escape(repository)}\"")}");
            _ = root is null ? 0 : throw new LaunchException($"{ContextLine.Escape(file)}: backlog.root belongs to the files provider, not github");
        }
        else
        {
            _ = root is not null ? 0 : throw new LaunchException($"{ContextLine.Escape(file)}: backlog.root is required for the files provider");
            ConfigShape.PlainPath(root, $"{ContextLine.Escape(file)}: backlog.root");
            _ = repository is null ? 0 : throw new LaunchException($"{ContextLine.Escape(file)}: backlog.repository belongs to the github provider, not files");
        }

        Dictionary<string, string>? labels = null;
        if (ConfigShape.Object(b, "labels", file, "backlog") is { } l)
        {
            ConfigShape.Keys(l, file, "backlog.labels", "backlog", "type", "needs-decision");
            labels = l.ToDictionary(kv => kv.Key, kv => ConfigShape.Str(l, kv.Key, file, "backlog.labels")!, StringComparer.Ordinal);
        }

        return new BacklogSetting(provider, repository, root, labels);
    }

    private static WorktreeSetting? ParseWorktree(JsonObject doc, string file)
    {
        if (Section(doc, file, "worktree", "default", "base", "pullRequest") is not { } w)
        {
            return null;
        }

        string? baseRef = ConfigShape.Str(w, "base", file, "worktree");
        if (baseRef is not null && (!GitRef().IsMatch(baseRef) || baseRef.Contains("..", StringComparison.Ordinal) || baseRef.EndsWith('/') || baseRef.EndsWith(".lock", StringComparison.Ordinal)))
        {
            throw new LaunchException($"{ContextLine.Escape(file)}: worktree.base is \"{ContextLine.Escape(baseRef)}\", which is not a plain git ref name");
        }

        return new WorktreeSetting(ConfigShape.Enum(w, "default", file, "worktree", "checkout", "task"), baseRef, ConfigShape.Enum(w, "pullRequest", file, "worktree", "train", "task"));
    }

    private static Dictionary<string, RoleSetting> ParseRoles(JsonObject doc, string file, bool op, RoleTable table)
    {
        Dictionary<string, RoleSetting> roles = new(StringComparer.Ordinal);
        foreach ((string name, JsonNode? value) in ConfigShape.Object(doc, "roles", file, string.Empty) ?? [])
        {
            string path = $"roles.{name}";
            // Z50: a tier may ADD a role (the repository's file too); the shape checks a definition must satisfy
            // (the tools, commands and budget of one tier, as roles.json's are; permissionMode stays the operator's)
            // are RepoConfig.ValidateRole's and RepoRegistry's, which see the tiers together.
            bool builtin = table.Has(name);
            JsonObject r = value as JsonObject ?? throw ConfigShape.Wrong(file, path, "an object", value);
            ConfigShape.Keys(r, file, path, op ? ["chain", "effort", "tools", "maxBudgetUsd", "permissionMode", "family", "paths", "commands"] : ["chain", "effort", "tools", "maxBudgetUsd", "family", "paths", "commands"]);
            Role role = builtin ? table.Get(name) : new Role(name, [], [], Launcher.PermissionModes[0], RoleTable.BudgetLimit);
            string where = $"{ContextLine.Escape(file)}: {path}";
            roles[name] = new RoleSetting(
                Chain(r, file, path),
                ConfigShape.Enum(r, "effort", file, path, Launcher.Efforts),
                ConfigShape.StrList(r, "tools", file, path, 16, (t, w) => ConfigShape.Name(t, w)),
                ConfigShape.Number(r, "maxBudgetUsd", file, path, op ? RoleTable.BudgetLimit : role.MaxBudgetUsd),
                op ? ConfigShape.Enum(r, "permissionMode", file, path, Launcher.PermissionModes) : null,
                ConfigShape.Str(r, "family", file, path) is { } family && Check(() => ConfigShape.Name(family, where + ".family")) ? family : null,
                ConfigShape.StrList(r, "paths", file, path, 64, (p, w) => ConfigShape.PlainPath(p, w)),
                ConfigShape.StrList(r, "commands", file, path, 64, (c, w) => _ = Pattern().IsMatch(c) ? 0 : throw new LaunchException($"{w} is \"{ContextLine.Escape(c)}\", which is not a Bash(<command>) pattern")));
        }

        return roles;
    }

    private static bool Check(Action check)
    {
        check();
        return true;
    }

    private static List<ChainEntry>? Chain(JsonObject r, string file, string path)
    {
        if (!r.ContainsKey("chain"))
        {
            return null;
        }

        JsonArray array = r["chain"] as JsonArray ?? throw ConfigShape.Wrong(file, path + ".chain", "an array of models", r["chain"]);
        if (array.Count is 0 or > 8)
        {
            throw new LaunchException($"{ContextLine.Escape(file)}: {path}.chain holds {array.Count.ToString(CultureInfo.InvariantCulture)} entries (1 to 8)");
        }

        List<ChainEntry> chain = [];
        for (int i = 0; i < array.Count; i++)
        {
            string at = $"{path}.chain[{i.ToString(CultureInfo.InvariantCulture)}]";
            ChainEntry entry;
            if (array[i] is JsonObject o)
            {
                ConfigShape.Keys(o, file, at, "runtime", "model");
                string runtime = ConfigShape.Enum(o, "runtime", file, at, "claude", "opencode") ?? throw new LaunchException($"{ContextLine.Escape(file)}: {at}.runtime is required");
                entry = new ChainEntry(runtime, ConfigShape.Str(o, "model", file, at) ?? throw new LaunchException($"{ContextLine.Escape(file)}: {at}.model is required"));
            }
            else
            {
                entry = new ChainEntry(Runtime: null, Model: array[i] is JsonValue v && v.TryGetValue(out string? s) && s.Length > 0 ? s : throw ConfigShape.Wrong(file, at, "a model (provider/model) or {runtime, model}", array[i]));
            }

            if (!ModelId().IsMatch(entry.Model) || entry.Model.StartsWith('-') || entry.Model.Contains("..", StringComparison.Ordinal))
            {
                throw new LaunchException($"{ContextLine.Escape(file)}: {at} is \"{ContextLine.Escape(entry.Model)}\", which is not a model id");
            }

            chain.Add(entry);
        }

        return chain;
    }

    /// <summary>
    /// The optional <c>verify</c> sub-key <paramref name="key"/> as a <typeparamref name="TNode"/>, or null when the
    /// key is absent; a present-but-wrong shape refuses naming the key's path. The one reader behind steps, units and
    /// waive, which share the guard shape.
    /// </summary>
    private static TNode? Optional<TNode>(JsonObject verify, string file, string key, string expected) where TNode : JsonNode
    {
        if (!verify.ContainsKey(key))
        {
            return null;
        }

        return verify[key] as TNode ?? throw ConfigShape.Wrong(file, $"verify.{key}", expected, verify[key]);
    }

    private static JsonObject Element(JsonArray array, int i, string file, string at) =>
        array[i] as JsonObject ?? throw ConfigShape.Wrong(file, at, "an object", array[i]);

    private static List<StepSetting>? ParseSteps(JsonObject verify, string file, VerifyPresets presets)
    {
        JsonArray? array = Optional<JsonArray>(verify, file, "steps", "an array of steps");
        if (array is null)
        {
            return null;
        }

        List<StepSetting> steps = [];
        for (int i = 0; i < array.Count; i++)
        {
            string at = $"verify.steps[{i.ToString(CultureInfo.InvariantCulture)}]";
            JsonObject s = Element(array, i, file, at);
            string where = $"{ContextLine.Escape(file)}: {at}";
            StepSetting step = s.ContainsKey("preset") ? PresetStep(s, file, at, presets) : ExplicitStep(s, file, at);
            _ = steps.Exists(o => o.Id == step.Id) ? throw new LaunchException($"{where} repeats the step \"{ContextLine.Escape(step.Id)}\"") : 0;
            steps.Add(step);
        }

        return steps;
    }

    private static StepSetting PresetStep(JsonObject s, string file, string at, VerifyPresets presets)
    {
        string where = $"{ContextLine.Escape(file)}: {at}";
        ConfigShape.Keys(s, file, at, "preset", "affected", "tiers");
        string id = ConfigShape.Str(s, "preset", file, at)!;
        Preset preset = presets.Find(id) ?? throw new LaunchException($"{where}.preset: unknown preset \"{ContextLine.Escape(id)}\" (the operator adds one in {VerifyPresets.FileName})");
        bool affected = ConfigShape.Bool(s, "affected", file, at) ?? false;
        _ = !affected || preset.AffectedArgv is not null ? 0 : throw new LaunchException($"{where}.affected: the preset \"{ContextLine.Escape(id)}\" has no affected-only form");
        List<string>? tiers = Tiers(s, file, at);
        _ = tiers?.TrueForAll(tier => preset.Tiers.Contains(tier, StringComparer.Ordinal)) is not false ? 0 : throw new LaunchException($"{where}.tiers: the preset \"{ContextLine.Escape(id)}\" runs only in {string.Join(", ", preset.Tiers)}");
        return new StepSetting(Preset: id, Affected: affected, Name: null, Command: null, Tiers: tiers, Failure: null, Network: null, Host: null);
    }

    private static StepSetting ExplicitStep(JsonObject s, string file, string at)
    {
        string where = $"{ContextLine.Escape(file)}: {at}";
        ConfigShape.Keys(s, file, at, "name", "command", "tiers", "failure", "network", "host");
        string name = ConfigShape.Str(s, "name", file, at) ?? throw new LaunchException($"{where}: an explicit step needs a name (or name a preset)");
        ConfigShape.Name(name, where + ".name");
        List<string> command = ConfigShape.StrList(s, "command", file, at, 32) ?? throw new LaunchException($"{where}: a step needs a preset or a command");
        string? host = ConfigShape.Str(s, "host", file, at);
        _ = host is null || Host().IsMatch(host) ? 0 : throw new LaunchException($"{where}.host is \"{ContextLine.Escape(host)}\", which is not a host name");
        return new StepSetting(Preset: null, Affected: false, Name: name, Command: command, Tiers: Tiers(s, file, at), Failure: ConfigShape.Enum(s, "failure", file, at, "blocking", "warning"),
            Network: ConfigShape.Enum(s, "network", file, at, "none", "registry"), Host: host);
    }

    private static List<string>? Tiers(JsonObject s, string file, string at) =>
        ConfigShape.StrList(s, "tiers", file, at, 2, (t, w) => _ = t is "fast" or "full" ? 0 : throw new LaunchException($"{w} must be fast or full"));

    private static List<Waiver>? Waivers(JsonObject verify, string file)
    {
        if (Optional<JsonArray>(verify, file, "waive", "an array of {step, reason}") is not { } array)
        {
            return null;
        }

        List<Waiver> waivers = [];
        for (int i = 0; i < array.Count; i++)
        {
            string at = $"verify.waive[{i.ToString(CultureInfo.InvariantCulture)}]";
            JsonObject w = array[i] as JsonObject ?? throw ConfigShape.Wrong(file, at, "an object", array[i]);
            ConfigShape.Keys(w, file, at, "step", "reason");
            string step = ConfigShape.Str(w, "step", file, at) ?? throw new LaunchException($"{ContextLine.Escape(file)}: {at}.step is required");
            ConfigShape.Name(step, $"{ContextLine.Escape(file)}: {at}.step");
            waivers.Add(new Waiver(step, ConfigShape.Str(w, "reason", file, at) ?? throw new LaunchException($"{ContextLine.Escape(file)}: {at}.reason is required (a waiver says why)")));
        }

        return waivers;
    }

    /// <summary>
    /// Z64: the repository's path-to-unit map (<c>verify.units</c>), the repository's file only (the operator's tiers
    /// refuse the key). Each entry names a preset and maps changed-path globs to the argv pieces that select the unit:
    /// the map narrows the preset's fast tier only, so a preset that has an affected-only form of its own refuses the
    /// map (the affected form is the narrowing there), and an unknown preset refuses (Z61).
    /// </summary>
    private static List<UnitMap>? ParseUnits(JsonObject verify, string file, VerifyPresets presets)
    {
        if (Optional<JsonObject>(verify, file, "units", "an object of preset -> glob -> argv pieces") is not JsonObject units)
        {
            return null;
        }

        List<UnitMap> maps = [];
        foreach ((string preset, JsonNode? value) in units)
        {
            string at = $"verify.units.{preset}";
            Preset known = presets.Find(preset) ?? throw new LaunchException($"{ContextLine.Escape(file)}: {at}: unknown preset \"{ContextLine.Escape(preset)}\" (the operator adds one in {VerifyPresets.FileName})");
            _ = known.AffectedArgv is null ? 0 : throw new LaunchException($"{ContextLine.Escape(file)}: {at} maps \"{ContextLine.Escape(preset)}\", which has an affected-only form; the units map is where a stack has none (Z64)");
            JsonObject globs = value as JsonObject ?? throw ConfigShape.Wrong(file, at, "an object of glob -> argv pieces", value);
            _ = globs.Count is > 0 and <= 64 ? 0 : throw new LaunchException($"{ContextLine.Escape(file)}: {at} holds {globs.Count.ToString(CultureInfo.InvariantCulture)} globs (1 to 64)");
            List<UnitEntry> entries = [];
            foreach ((string glob, JsonNode? piecesNode) in globs)
            {
                string where = $"{ContextLine.Escape(file)}: {at}.{glob}";
                ConfigShape.PlainPath(glob, where);
                entries.Add(new UnitEntry(glob, ConfigShape.StrList(globs, glob, file, at, 32) ?? throw ConfigShape.Wrong(file, ConfigShape.Join(at, glob), "an array of argv pieces", piecesNode)));
            }

            maps.Add(new UnitMap(preset, entries));
        }

        _ = maps.Count is 0 ? throw new LaunchException($"{ContextLine.Escape(file)}: verify.units is empty (name a preset or remove the key)") : 0;
        return maps;
    }

    private static ReviewSetting? ParseReview(JsonObject doc, string file)
    {
        if (Section(doc, file, "review", "classes", "rounds", "minors", "crossFamily") is not { } rv)
        {
            return null;
        }

        Dictionary<string, List<string>>? classes = null;
        if (ConfigShape.Object(rv, "classes", file, "review") is { } c)
        {
            classes = [];
            foreach ((string name, _) in c)
            {
                ConfigShape.Name(name, $"{ContextLine.Escape(file)}: the review class");
                classes[name] = ConfigShape.StrList(c, name, file, "review.classes", 64, (g, w) => ConfigShape.PlainPath(g, w)) ?? [];
            }
        }

        int? major = null;
        if (ConfigShape.Object(rv, "rounds", file, "review") is { } rounds)
        {
            ConfigShape.Keys(rounds, file, "review.rounds", "major");
            decimal? m = ConfigShape.Number(rounds, "major", file, "review.rounds", MajorRoundsCeiling);
            if (m is { } whole)
            {
                major = whole % 1m is 0m ? (int)whole : throw new LaunchException($"{ContextLine.Escape(file)}: review.rounds.major must be a whole number");
            }
        }

        return new ReviewSetting(classes, major, ConfigShape.Enum(rv, "minors", file, "review", "backlog", "report"), ConfigShape.Bool(rv, "crossFamily", file, "review"));
    }

    /// <summary>
    /// The code-class values of this tier (Z13: an explicit step's command, network and host, an explicit command
    /// pattern), keyed by what they are, in key order. A chain, a preset step or a tool list is not among them, so editing
    /// those asks no re-pin; adding or changing a command does.
    /// </summary>
    internal SortedDictionary<string, JsonNode> CodeValues()
    {
        SortedDictionary<string, JsonNode> values = new(StringComparer.Ordinal);
        foreach (StepSetting step in Steps ?? [])
        {
            if (step.Command is null)
            {
                continue;
            }

            values[$"verify.steps[{step.Name}].command"] = new JsonArray([.. step.Command.Select(a => (JsonNode)a)]);
            if (step.Network is not null)
            {
                values[$"verify.steps[{step.Name}].network"] = step.Network;
            }

            if (step.Host is not null)
            {
                values[$"verify.steps[{step.Name}].host"] = step.Host;
            }
        }

        foreach ((string role, RoleSetting setting) in Roles.OrderBy(r => r.Key, StringComparer.Ordinal))
        {
            if (setting.Commands is { Count: > 0 } commands)
            {
                values[$"roles.{role}.commands"] = new JsonArray([.. commands.Order(StringComparer.Ordinal).Select(c => (JsonNode)c)]);
            }
        }

        return values;
    }

    /// <summary>
    /// The SHA-256 of the canonical JSON of <see cref="CodeValues"/> (sorted keys, compact), or null when the tier has none.
    /// </summary>
    internal string? CodeDigest()
    {
        SortedDictionary<string, JsonNode> values = CodeValues();
        if (values.Count is 0)
        {
            return null;
        }

        JsonObject canonical = [];
        foreach ((string key, JsonNode value) in values)
        {
            canonical[key] = value;
        }

        return ConfigShape.Sha256(canonical);
    }
}
