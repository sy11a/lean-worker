using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// Spec row Z60 (epic #326, slice 4): a preset is shipped data (<c>verify-presets.json</c>) — argv template, tiers
/// (<c>fast</c>, <c>full</c>), an affected-only form or none, what a failure means (<c>blocking</c>, <c>warning</c>), how its
/// report is read, the command patterns it implies, the lock and sandbox its step needs; Z66's <c>sandboxed</c> decision
/// rides the same shape (the shipped default: the host).
/// </summary>
[UnsupportedOSPlatform("windows")]
public sealed class VerifyRowsZ60Tests : IDisposable
{
    private readonly TempDirs _dirs = new();

    public void Dispose() => _dirs.Dispose();

    private static VerifyPresets Shipped() => VerifyPresets.Load(RepoRig.Shipped(VerifyPresets.FileName), Path.Combine(Path.GetTempPath(), "lw-no-such-" + Guid.NewGuid().ToString("N")));

    // ---- the shipped shape, preset by preset

    [Theory]
    [InlineData("dotnet-build", "dotnet", "dotnet build --nologo", "fast,full", "blocking", "exit-code", "Bash(dotnet build:*)", "dotnet")]
    [InlineData("dotnet-test", "dotnet", "dotnet test --nologo --no-build", "fast,full", "blocking", "trx", "Bash(dotnet test:*)", "dotnet")]
    [InlineData("dotnet-format", "dotnet", "dotnet format --verify-no-changes", "fast,full", "blocking", "exit-code", "Bash(dotnet format:*)", "dotnet")]
    [InlineData("rust-fmt", "rust", "cargo fmt --check", "fast,full", "blocking", "exit-code", "Bash(cargo fmt:*)", "cargo")]
    [InlineData("rust-clippy", "rust", "cargo clippy --all-targets -- -D warnings", "fast,full", "blocking", "exit-code", "Bash(cargo clippy:*)", "cargo")]
    [InlineData("rust-test", "rust", "cargo test", "fast,full", "blocking", "exit-code", "Bash(cargo test:*)", "cargo")]
    [InlineData("rust-deny", "rust", "cargo deny check", "full", "warning", "exit-code", "Bash(cargo deny:*)", "cargo")]
    public void A_shipped_preset_reads_exactly_its_shape(string id, string family, string argv, string tiers, string failure, string report, string command, string? lockName)
    {
        Preset preset = Shipped().Find(id)!;

        Assert.NotNull(preset);
        Assert.Equal(family, preset.Family);
        Assert.Equal(argv, string.Join(' ', preset.Argv));
        Assert.Equal(tiers, string.Join(',', preset.Tiers));
        Assert.Equal(failure, preset.Failure);
        Assert.Equal(report, preset.Report);
        Assert.Equal([command], preset.Commands);
        Assert.Equal(lockName, preset.Lock);
        Assert.False(preset.Sandboxed);
    }

    [Fact]
    public void Only_dotnet_format_has_an_affected_only_form_and_it_takes_the_changed_paths()
    {
        VerifyPresets presets = Shipped();

        Preset format = presets.Find("dotnet-format")!;
        Assert.Equal("dotnet format --verify-no-changes --include {files}", string.Join(' ', format.AffectedArgv!));
        foreach (string id in new[] { "dotnet-build", "dotnet-test", "rust-fmt", "rust-clippy", "rust-test", "rust-deny" })
        {
            Assert.Null(presets.Find(id)!.AffectedArgv);
        }
    }

    [Fact]
    public void The_sandbox_a_shipped_step_needs_is_read_per_preset()
    {
        VerifyPresets presets = Shipped();

        Assert.Equal("registry", presets.Find("dotnet-build")!.Sandbox.Network);
        Assert.Equal(["bin/**", "obj/**"], presets.Find("dotnet-build")!.Sandbox.Writes);
        Assert.Equal("none", presets.Find("dotnet-test")!.Sandbox.Network);
        Assert.Equal(["bin/**", "obj/**", "TestResults/**"], presets.Find("dotnet-test")!.Sandbox.Writes);
        Assert.Empty(presets.Find("rust-fmt")!.Sandbox.Writes);
        Assert.Equal("registry", presets.Find("rust-clippy")!.Sandbox.Network);
    }

    [Fact]
    public void The_families_name_their_required_set_and_the_locks_their_scope()
    {
        VerifyPresets presets = Shipped();

        Assert.Equal(["dotnet", "rust"], presets.FamilyNames, StringComparer.Ordinal);
        Assert.Equal(["dotnet-build", "dotnet-test", "dotnet-format"], presets.GetFamily("dotnet").Required);
        Assert.Equal(["rust-fmt", "rust-clippy", "rust-test"], presets.GetFamily("rust").Required);
        Assert.DoesNotContain("rust-deny", presets.GetFamily("rust").Required, StringComparer.Ordinal);
        Assert.Equal("machine", presets.LockScope("dotnet"));
        Assert.Equal("machine", presets.LockScope("cargo"));
        Assert.Null(presets.Find("no-such-preset"));
    }

    [Fact]
    public void Every_shipped_preset_carries_all_nine_fields_in_the_data_file()
    {
        JsonObject doc = JsonNode.Parse(File.ReadAllText(RepoRig.Shipped(VerifyPresets.FileName)))!.AsObject();
        string[] fields = ["argv", "tiers", "affected", "failure", "report", "commands", "lock", "sandbox", "sandboxed"];
        int seen = 0;

        foreach ((_, JsonNode? family) in doc["families"]!.AsObject())
        {
            foreach ((string id, JsonNode? preset) in family!["presets"]!.AsObject())
            {
                seen++;
                foreach (string field in fields)
                {
                    Assert.True(preset!.AsObject().ContainsKey(field), $"{id} lacks {field}");
                }
            }
        }

        Assert.Equal(7, seen);
    }

    // ---- the shape is strict (a negative side: the data file refuses what it does not read)

    private string Write(Action<JsonObject>? mutate = null, string name = "p.json")
    {
        JsonObject preset = JsonNode.Parse("""
            {
              "argv": ["tool", "run"], "tiers": ["fast"], "affected": null, "failure": "blocking", "report": "exit-code",
              "commands": ["Bash(tool:*)"], "lock": "l", "sandbox": { "network": "none", "writes": [] }, "sandboxed": false
            }
            """)!.AsObject();
        mutate?.Invoke(preset);
        JsonObject doc = new()
        {
            ["schema"] = 1,
            ["locks"] = new JsonObject { ["l"] = new JsonObject { ["scope"] = "machine" } },
            ["families"] = new JsonObject { ["f"] = new JsonObject { ["required"] = new JsonArray("p"), ["presets"] = new JsonObject { ["p"] = preset } } },
        };
        string file = Path.Combine(_dirs.Create("lw-presets"), name);
        File.WriteAllText(file, doc.ToJsonString());
        return file;
    }

    private static VerifyPresets LoadUser(string file) => VerifyPresets.Load(RepoRig.Shipped(VerifyPresets.FileName), file);

    [Fact]
    public void An_operator_family_is_read_in_the_same_shape_and_adds_to_the_shipped_ones()
    {
        VerifyPresets presets = LoadUser(Write());

        Preset p = presets.Find("p")!;
        Assert.Equal("f", p.Family);
        Assert.Equal(["tool", "run"], p.Argv);
        Assert.Equal(["fast"], p.Tiers);
        Assert.Equal("l", p.Lock);
        Assert.NotNull(presets.Find("dotnet-build"));
    }

    [Fact]
    public void The_sandboxed_decision_defaults_to_the_host_when_a_file_omits_it_and_reads_true_when_it_says_so()
    {
        Assert.False(LoadUser(Write(p => p.Remove("sandboxed"))).Find("p")!.Sandboxed);
        Assert.True(LoadUser(Write(p => p["sandboxed"] = true)).Find("p")!.Sandboxed);
    }

    [Theory]
    [InlineData("failure", "\"fatal\"")]
    [InlineData("report", "\"xml\"")]
    [InlineData("tiers", "[\"slow\"]")]
    [InlineData("sandboxed", "\"yes\"")]
    [InlineData("lock", "\"no-such-lock\"")]
    [InlineData("argv", "\"not-an-array\"")]
    [InlineData("commands", "[7]")]
    [InlineData("bogus", "1")]
    public void A_value_outside_the_shape_refuses(string field, string json)
    {
        string file = Write(p => p[field] = JsonNode.Parse(json));

        LaunchException ex = Assert.Throws<LaunchException>(() => LoadUser(file));

        Assert.True(Program.IsLaunchFailure(ex));
        Assert.Contains(field, ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("argv")]
    [InlineData("tiers")]
    [InlineData("failure")]
    [InlineData("report")]
    [InlineData("commands")]
    [InlineData("sandbox")]
    public void A_preset_missing_a_required_field_refuses_naming_it(string field)
    {
        string file = Write(p => p.Remove(field));

        LaunchException ex = Assert.Throws<LaunchException>(() => LoadUser(file));

        Assert.Contains(field, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_operators_file_adds_it_never_replaces_a_shipped_preset_or_family()
    {
        JsonObject doc = new()
        {
            ["schema"] = 1,
            ["locks"] = new JsonObject(),
            ["families"] = new JsonObject { ["dotnet"] = new JsonObject { ["required"] = new JsonArray(), ["presets"] = new JsonObject() } },
        };
        string file = Path.Combine(_dirs.Create("lw-presets"), "dup.json");
        File.WriteAllText(file, doc.ToJsonString());

        LaunchException ex = Assert.Throws<LaunchException>(() => LoadUser(file));

        Assert.Contains("already defined", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void An_affected_form_that_is_not_an_object_with_argv_refuses()
    {
        _ = Assert.Throws<LaunchException>(() => LoadUser(Write(p => p["affected"] = "dotnet format")));
        _ = Assert.Throws<LaunchException>(() => LoadUser(Write(p => p["affected"] = new JsonObject { ["command"] = new JsonArray("x") }, name: "q.json")));
        Assert.Equal(["tool", "{files}"], LoadUser(Write(p => p["affected"] = new JsonObject { ["argv"] = new JsonArray("tool", "{files}") }, name: "r.json")).Find("p")!.AffectedArgv);
    }
}
