// Spec Z15 (#326, D34): a role's tools, command patterns, permission mode and budget ceiling come from roles.json next to
// the launcher (the four built-in roles: code, tests, review, research); the operator's roles.json in the lean-worker
// config directory replaces a role wholesale (provider-origins.json's pattern) and may name a role the launcher does not
// ship. A repository's file narrows these and never adds one (Z11): the table is the ceiling it is checked against.
// Strict (StrictJson, schema 1); a missing shipped file or a broken one refuses the launch.

using System.Text.Json.Nodes;

namespace LeanWorker;

internal sealed class RoleTable
{
    public const string FileName = "roles.json";

    /// <summary>
    /// The largest ceiling a role's budget may have: a pull request changes it, never a file.
    /// </summary>
    internal const decimal BudgetLimit = 100m;

    private readonly Dictionary<string, Role> _roles;

    private RoleTable(Dictionary<string, Role> roles) => _roles = roles;

    /// <summary>
    /// The table of this host: the shipped file with the operator's over it.
    /// </summary>
    public static RoleTable ForHost() => Load(Path.Combine(AppContext.BaseDirectory, FileName), ConfigDir.FromEnvironment().File(FileName));

    /// <summary>
    /// Loads <paramref name="shippedFile"/> (required) and overlays <paramref name="userFile"/> (optional): a role there
    /// replaces the shipped one of its name wholesale.
    /// </summary>
    public static RoleTable Load(string shippedFile, string userFile)
    {
        Dictionary<string, Role> roles = new(StringComparer.Ordinal);
        Parse(ConfigShape.ReadBytes(shippedFile, optional: false, FileName)!, shippedFile, roles);
        if (ConfigShape.ReadBytes(userFile, optional: true, FileName) is { } user)
        {
            Parse(user, userFile, roles);
        }

        return new RoleTable(roles);
    }

    public bool Has(string name) => _roles.ContainsKey(name);

    public IEnumerable<string> Names => _roles.Keys.Order(StringComparer.Ordinal);

    public Role Get(string name)
    {
        return _roles.TryGetValue(name, out Role? role)
            ? role
            : throw new LaunchException($"unknown role \"{ContextLine.Escape(name)}\" (the roles: {string.Join(", ", Names)}); the operator adds one in {FileName} of the config directory");
    }

    private static void Parse(byte[] bytes, string file, Dictionary<string, Role> into)
    {
        JsonObject doc = ConfigShape.Document(bytes, file, "roles");
        JsonObject all = ConfigShape.Object(doc, "roles", file, string.Empty) ?? throw new LaunchException($"{ContextLine.Escape(file)}: roles is required");
        foreach ((string name, JsonNode? value) in all)
        {
            ConfigShape.Name(name, $"{ContextLine.Escape(file)}: the role");
            JsonObject r = value as JsonObject ?? throw ConfigShape.Wrong(file, $"roles.{name}", "an object", value);
            string path = $"roles.{name}";
            ConfigShape.Keys(r, file, path, "tools", "commands", "permissionMode", "maxBudgetUsd");
            List<string> tools = ConfigShape.StrList(r, "tools", file, path) ?? throw new LaunchException($"{ContextLine.Escape(file)}: {path}.tools is required");
            List<string> commands = ConfigShape.StrList(r, "commands", file, path) ?? throw new LaunchException($"{ContextLine.Escape(file)}: {path}.commands is required");
            string mode = ConfigShape.Enum(r, "permissionMode", file, path, Launcher.PermissionModes) ?? throw new LaunchException($"{ContextLine.Escape(file)}: {path}.permissionMode is required");
            decimal budget = ConfigShape.Number(r, "maxBudgetUsd", file, path, BudgetLimit) ?? throw new LaunchException($"{ContextLine.Escape(file)}: {path}.maxBudgetUsd is required");
            into[name] = new Role(name, tools, commands, mode, budget);
        }
    }
}
