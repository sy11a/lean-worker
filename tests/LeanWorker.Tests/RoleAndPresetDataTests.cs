using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// Z15 (D34, D35): the shipped <c>roles.json</c> and <c>verify-presets.json</c> load; the four built-in roles are there; the
/// operator's roles.json replaces a role wholesale and may add one; the operator's verify-presets.json only adds families,
/// presets and named locks (a name both files hold refuses); malformed data, shipped or the operator's, is refused loudly.
/// </summary>
[Collection("launcher-process-state")]
[UnsupportedOSPlatform("windows")]
public sealed class RoleAndPresetDataTests : IDisposable
{
    private const string ValidPreset = """{"argv": ["a"], "tiers": ["fast"], "affected": null, "failure": "blocking", "report": "exit-code", "commands": ["Bash(a:*)"], "lock": "l", "sandbox": {"network": "none", "writes": []}}""";

    private const string ValidRole = """{"tools": ["Read"], "commands": ["Bash(git diff:*)"], "permissionMode": "plan", "maxBudgetUsd": 1}""";

    private readonly TempDirs _dirs = new();

    public void Dispose() => _dirs.Dispose();

    private string File_(string text, string name = "data.json")
    {
        string path = Path.Combine(_dirs.Create("lw-data"), name);
        File.WriteAllText(path, text);
        return path;
    }

    private string Missing(string name) => Path.Combine(_dirs.Create("lw-data"), name);

    private static string Roles(string roles) => "{\"schema\": 1, \"roles\": " + roles + "}";

    private static string Presets(string preset = ValidPreset, string family = "f", string lockName = "l") =>
        "{\"schema\": 1, \"locks\": {\"" + lockName + "\": {\"scope\": \"machine\"}}, \"families\": {\"" + family + "\": {\"required\": [\"p\"], \"presets\": {\"p\": " + preset + "}}}}";

    private static string Mutated(string json, Action<JsonObject> change)
    {
        JsonObject o = JsonNode.Parse(json)!.AsObject();
        change(o);
        return o.ToJsonString();
    }

    // ---- roles.json

    [Fact]
    public void The_shipped_roles_load_and_the_four_built_in_roles_are_there()
    {
        Assert.True(File.Exists(Path.Combine(AppContext.BaseDirectory, "roles.json")));

        RoleTable table = RoleTable.Load(RepoRig.Shipped("roles.json"), Missing("roles.json"));

        Assert.Equal(["code", "research", "review", "tests"], table.Names, StringComparer.Ordinal);
        Role code = table.Get("code");
        Assert.Equal(["Read", "Edit", "Write", "Glob", "Grep", "Bash"], code.Tools);
        Assert.Equal(["Bash(git diff:*)", "Bash(git status:*)", "Bash(git log:*)", "Bash(git show:*)"], code.Commands);
        Assert.Equal("acceptEdits", code.PermissionMode);
        Assert.Equal(5m, code.MaxBudgetUsd);
        Assert.Equal(["Read", "Edit", "Write", "Glob", "Grep", "Bash"], table.Get("tests").Tools);
        Assert.Equal(["Read", "Glob", "Grep", "Bash"], table.Get("review").Tools);
        Assert.Equal(("dontAsk", 3m), (table.Get("review").PermissionMode, table.Get("review").MaxBudgetUsd));
        Assert.Equal(("dontAsk", 2m), (table.Get("research").PermissionMode, table.Get("research").MaxBudgetUsd));
        Assert.All(table.Names, n => Assert.DoesNotContain("WebFetch", table.Get(n).Tools, StringComparer.Ordinal));
        Assert.Null(typeof(Role).GetProperty("Chain"));
    }

    [Fact]
    public void An_unknown_role_refuses_naming_the_roles_and_where_to_add_one()
    {
        RoleTable table = RoleTable.Load(RepoRig.Shipped("roles.json"), Missing("roles.json"));

        LaunchException ex = Assert.Throws<LaunchException>(() => table.Get("nobody"));

        Assert.Contains("unknown role \"nobody\"", ex.Message, StringComparison.Ordinal);
        Assert.Contains("code, research, review, tests", ex.Message, StringComparison.Ordinal);
        Assert.False(table.Has("nobody"));
    }

    [Fact]
    public void The_operators_copy_replaces_a_role_wholesale_and_may_add_a_role()
    {
        string user = File_(Roles("{\"code\": " + ValidRole + ", \"docs\": " + ValidRole + "}"), "roles.json");

        RoleTable table = RoleTable.Load(RepoRig.Shipped("roles.json"), user);

        Assert.Equal(["code", "docs", "research", "review", "tests"], table.Names, StringComparer.Ordinal);
        Role code = table.Get("code");
        Assert.Equal(["Read"], code.Tools);
        Assert.Equal(["Bash(git diff:*)"], code.Commands);
        Assert.Equal("plan", code.PermissionMode);
        Assert.Equal(1m, code.MaxBudgetUsd);
        Assert.Equal(["Read", "Glob", "Grep", "Bash"], table.Get("review").Tools);
        Assert.Equal(5m, table.Get("tests").MaxBudgetUsd);
    }

    [Fact]
    public void The_operator_may_raise_a_ceiling_up_to_the_limit_and_no_further()
    {
        string high = File_(Roles("{\"code\": " + Mutated(ValidRole, o => o["maxBudgetUsd"] = 100) + "}"), "roles.json");
        Assert.Equal(100m, RoleTable.Load(RepoRig.Shipped("roles.json"), high).Get("code").MaxBudgetUsd);

        string over = File_(Roles("{\"code\": " + Mutated(ValidRole, o => o["maxBudgetUsd"] = 101) + "}"), "roles.json");
        LaunchException ex = Assert.Throws<LaunchException>(() => RoleTable.Load(RepoRig.Shipped("roles.json"), over));
        Assert.Contains("over its ceiling 100", ex.Message, StringComparison.Ordinal);
    }

    public static TheoryData<string, string> BadRoles { get; } = new()
    {
        { "{\"schema\": 1, \"roles\": {} /* c */}", "not valid strict JSON" },
        { """{"schema": 1, "roles": {},}""", "not valid strict JSON" },
        { """{"schema": 2, "roles": {}}""", "schema is required" },
        { """{"schema": 1}""", "roles is required" },
        { """{"schema": 1, "roles": [], "extra": 1}""", "unknown key extra" },
        { """{"schema": 1, "roles": {"a": 1}}""", "roles.a must be an object" },
        { """{"schema": 1, "roles": {"bad name": {}}}""", "which is not a name" },
        { """{"schema": 1, "roles": {"a": {"tools": ["Read"], "commands": [], "permissionMode": "plan", "maxBudgetUsd": 1, "chain": ["x"]}}}""", "unknown key roles.a.chain" },
        { """{"schema": 1, "roles": {"a": {"commands": [], "permissionMode": "plan", "maxBudgetUsd": 1}}}""", "roles.a.tools is required" },
        { """{"schema": 1, "roles": {"a": {"tools": ["Read"], "permissionMode": "plan", "maxBudgetUsd": 1}}}""", "roles.a.commands is required" },
        { """{"schema": 1, "roles": {"a": {"tools": ["Read"], "commands": [], "maxBudgetUsd": 1}}}""", "roles.a.permissionMode is required" },
        { """{"schema": 1, "roles": {"a": {"tools": ["Read"], "commands": [], "permissionMode": "plan"}}}""", "roles.a.maxBudgetUsd is required" },
        { """{"schema": 1, "roles": {"a": {"tools": ["Read"], "commands": [], "permissionMode": "yolo", "maxBudgetUsd": 1}}}""", "roles.a.permissionMode is \"yolo\"" },
        { """{"schema": 1, "roles": {"a": {"tools": ["Read"], "commands": [], "permissionMode": "plan", "maxBudgetUsd": 0}}}""", "roles.a.maxBudgetUsd must be a positive number" },
        { """{"schema": 1, "roles": {"a": {"tools": "Read", "commands": [], "permissionMode": "plan", "maxBudgetUsd": 1}}}""", "roles.a.tools must be an array of strings" },
        { """{"schema": 1, "roles": {"a": {"tools": ["Read", "Read"], "commands": [], "permissionMode": "plan", "maxBudgetUsd": 1}}}""", "repeats \"Read\"" },
    };

    [Theory]
    [MemberData(nameof(BadRoles))]
    public void Malformed_shipped_or_operator_role_data_is_refused_loudly_at_load(string text, string fragment)
    {
        string bad = File_(text, "roles.json");

        LaunchException shipped = Assert.Throws<LaunchException>(() => RoleTable.Load(bad, Missing("roles.json")));
        Assert.Contains(fragment, shipped.Message, StringComparison.Ordinal);
        Assert.Contains(bad, shipped.Message, StringComparison.Ordinal);

        LaunchException user = Assert.Throws<LaunchException>(() => RoleTable.Load(RepoRig.Shipped("roles.json"), bad));
        Assert.Contains(fragment, user.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_missing_shipped_roles_file_refuses_and_a_link_or_a_folder_is_no_data_file()
    {
        LaunchException missing = Assert.Throws<LaunchException>(() => RoleTable.Load(Missing("roles.json"), Missing("u.json")));
        Assert.Contains("no roles.json found", missing.Message, StringComparison.Ordinal);

        string real = File_(Roles("{}"), "roles.json");
        string link = Missing("link.json");
        Fs.FileLink(link, real);
        LaunchException linked = Assert.Throws<LaunchException>(() => RoleTable.Load(link, Missing("u.json")));
        Assert.Contains("is not a regular file", linked.Message, StringComparison.Ordinal);

        LaunchException folder = Assert.Throws<LaunchException>(() => RoleTable.Load(RepoRig.Shipped("roles.json"), _dirs.Create("lw-folder")));
        Assert.Contains("is not a regular file", folder.Message, StringComparison.Ordinal);
    }

    // ---- verify-presets.json

    [Fact]
    public void The_shipped_presets_load_with_the_families_locks_and_presets_the_spec_names()
    {
        Assert.True(File.Exists(Path.Combine(AppContext.BaseDirectory, "verify-presets.json")));

        VerifyPresets presets = VerifyPresets.Load(RepoRig.Shipped("verify-presets.json"), Missing("verify-presets.json"));

        Assert.Equal(["dotnet", "rust"], presets.FamilyNames, StringComparer.Ordinal);
        Assert.True(presets.HasLock("dotnet"));
        Assert.True(presets.HasLock("cargo"));
        Assert.False(presets.HasLock("npm"));
        Assert.Equal(["dotnet-build", "dotnet-test", "dotnet-format"], presets.GetFamily("dotnet").Required);
        Assert.Equal(["rust-fmt", "rust-clippy", "rust-test", "rust-deny"], presets.GetFamily("rust").Presets);
        Preset build = presets.Find("dotnet-build")!;
        Assert.Equal(["dotnet", "build", "--nologo"], build.Argv);
        Assert.Equal(["fast", "full"], build.Tiers);
        Assert.Equal(("blocking", "exit-code", "dotnet"), (build.Failure, build.Report, build.Lock));
        Assert.Equal(["Bash(dotnet build:*)"], build.Commands);
        Assert.Equal("registry", build.Sandbox.Network);
        Assert.Null(build.AffectedArgv);
        Assert.Equal(["dotnet", "format", "--verify-no-changes", "--include", "{files}"], presets.Find("dotnet-format")!.AffectedArgv);
        Assert.Equal("trx", presets.Find("dotnet-test")!.Report);
        Preset deny = presets.Find("rust-deny")!;
        Assert.Equal(["full"], deny.Tiers);
        Assert.Equal("warning", deny.Failure);
        Assert.Null(presets.Find("nope"));
        Assert.False(presets.HasFamily("go"));
    }

    [Fact]
    public void The_operators_copy_adds_families_presets_and_locks_and_changes_no_shipped_one()
    {
        string user = File_("""
            {"schema": 1,
             "locks": {"npm": {"scope": "repository"}},
             "families": {"node": {"required": ["node-test"], "presets": {
                "node-test": {"argv": ["npm", "test"], "tiers": ["fast", "full"], "affected": null, "failure": "blocking", "report": "junit-xml",
                              "commands": ["Bash(npm test:*)"], "lock": "npm", "sandbox": {"network": "none", "writes": ["coverage/**"]}},
                "node-audit": {"argv": ["npm", "audit"], "tiers": ["full"], "failure": "warning", "report": "text", "commands": ["Bash(npm audit:*)"],
                               "lock": "dotnet", "sandbox": {"network": "registry", "writes": []}}}}}}
            """, "verify-presets.json");

        VerifyPresets presets = VerifyPresets.Load(RepoRig.Shipped("verify-presets.json"), user);

        Assert.Equal(["dotnet", "node", "rust"], presets.FamilyNames, StringComparer.Ordinal);
        Assert.True(presets.HasLock("npm"));
        Assert.True(presets.HasLock("dotnet"));
        Assert.Equal("junit-xml", presets.Find("node-test")!.Report);
        Assert.Equal("dotnet", presets.Find("node-audit")!.Lock);
        Assert.Equal(["node-test"], presets.GetFamily("node").Required);
        Assert.Equal(["dotnet", "build", "--nologo"], presets.Find("dotnet-build")!.Argv);
    }

    [Theory]
    [InlineData("family")]
    [InlineData("preset")]
    [InlineData("lock")]
    public void A_name_both_files_hold_refuses_the_operator_adds_and_never_replaces(string kind)
    {
        string doc = kind switch
        {
            "family" => Presets(family: "dotnet").Replace("\"p\"", "\"unique-p\"", StringComparison.Ordinal),
            "preset" => Presets().Replace("\"p\"", "\"dotnet-build\"", StringComparison.Ordinal),
            _ => Presets(lockName: "dotnet"),
        };
        string user = File_(doc, "verify-presets.json");

        LaunchException ex = Assert.Throws<LaunchException>(() => VerifyPresets.Load(RepoRig.Shipped("verify-presets.json"), user));

        Assert.Contains("is already defined", ex.Message, StringComparison.Ordinal);
        Assert.Contains(user, ex.Message, StringComparison.Ordinal);
    }

    public static TheoryData<string, string> BadPresets { get; } = new()
    {
        { Presets("""{"argv": ["a"], "tiers": ["fast"], "failure": "blocking", "report": "exit-code", "commands": [], "lock": "nolock", "sandbox": {"network": "none", "writes": []}}"""), "names \"nolock\", which no verify-presets.json defines" },
        { Mutated(Presets(), o => o["families"]!["f"]!["presets"]!["p"]!.AsObject().Remove("argv")), "argv is required" },
        { Mutated(Presets(), o => o["families"]!["f"]!["presets"]!["p"]!.AsObject().Remove("tiers")), "tiers is required" },
        { Mutated(Presets(), o => o["families"]!["f"]!["presets"]!["p"]!.AsObject().Remove("failure")), "failure is required" },
        { Mutated(Presets(), o => o["families"]!["f"]!["presets"]!["p"]!.AsObject().Remove("report")), "report is required" },
        { Mutated(Presets(), o => o["families"]!["f"]!["presets"]!["p"]!.AsObject().Remove("commands")), "commands is required" },
        { Mutated(Presets(), o => o["families"]!["f"]!["presets"]!["p"]!.AsObject().Remove("sandbox")), "sandbox is required" },
        { Mutated(Presets(), o => o["families"]!["f"]!["presets"]!["p"]!["tiers"] = new JsonArray("fast", "nightly")), "must be fast or full" },
        { Mutated(Presets(), o => o["families"]!["f"]!["presets"]!["p"]!["failure"] = "loud"), "failure is \"loud\"" },
        { Mutated(Presets(), o => o["families"]!["f"]!["presets"]!["p"]!["report"] = "html"), "report is \"html\"" },
        { Mutated(Presets(), o => o["families"]!["f"]!["presets"]!["p"]!["sandbox"]!["network"] = "any"), "sandbox.network is \"any\"" },
        { Mutated(Presets(), o => o["families"]!["f"]!["presets"]!["p"]!["sandbox"]!["writes"] = new JsonArray("../x")), "not a relative, plain path" },
        { Mutated(Presets(), o => o["families"]!["f"]!["presets"]!["p"]!["bogus"] = 1), "unknown key families.f.presets.p.bogus" },
        { Mutated(Presets(), o => o["families"]!["f"]!["presets"]!["p"]!["affected"] = new JsonObject()), "affected.argv is required" },
        { Mutated(Presets(), o => o["families"]!["f"]!["presets"]!["p"]!["affected"] = 3), "must be an object or null" },
        { Mutated(Presets(), o => o["families"]!["f"]!["required"] = new JsonArray("ghost")), "names \"ghost\", which is not one of the family's presets" },
        { Mutated(Presets(), o => o["families"]!["f"]!["presets"] = new JsonObject { ["p"] = 3 }), "must be an object" },
        { Mutated(Presets(), o => o["locks"]!["l"]!["scope"] = "world"), "locks.l.scope is \"world\"" },
        { Mutated(Presets(), o => o["families"]!["f"]!.AsObject().Remove("presets")), "presets is required" },
        { Mutated(Presets(), o => o["schema"] = 2), "schema is required" },
        { Mutated(Presets(), o => o["bogus"] = 1), "unknown key bogus" },
        { Presets().Replace("\"fast\"", "\"fast\" /* c */", StringComparison.Ordinal), "not valid strict JSON" },
    };

    [Theory]
    [MemberData(nameof(BadPresets))]
    public void Malformed_shipped_or_operator_preset_data_is_refused_loudly_at_load(string text, string fragment)
    {
        string bad = File_(text, "verify-presets.json");

        LaunchException shipped = Assert.Throws<LaunchException>(() => VerifyPresets.Load(bad, Missing("verify-presets.json")));
        Assert.Contains(fragment, shipped.Message, StringComparison.Ordinal);

        LaunchException user = Assert.Throws<LaunchException>(() => VerifyPresets.Load(RepoRig.Shipped("verify-presets.json"), bad));
        Assert.Contains(fragment, user.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_missing_shipped_presets_file_refuses()
    {
        LaunchException ex = Assert.Throws<LaunchException>(() => VerifyPresets.Load(Missing("verify-presets.json"), Missing("u.json")));

        Assert.Contains("no verify-presets.json found", ex.Message, StringComparison.Ordinal);
    }
}
