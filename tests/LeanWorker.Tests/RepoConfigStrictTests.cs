using System.Runtime.Versioning;
using System.Text;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// Z1, Z3 (D24, D29): the repository's file is one strict document. A comment, a trailing comma, a duplicate key, a wrong
/// schema, an unknown key at any level, a wrong type, an unknown preset, stack, role, model or family, a number over its
/// ceiling and a path that is not relative and plain each refuse (exit 2), naming the path; an absent file or section is the
/// only thing ignored, and nothing is warned.
/// </summary>
[Collection("launcher-process-state")]
[UnsupportedOSPlatform("windows")]
public sealed class RepoConfigStrictTests : IDisposable
{
    private readonly RepoRig _rig = RepoRig.CreateAsync().GetAwaiter().GetResult();

    public void Dispose() => _rig.Dispose();

    public static TheoryData<string, string> NotStrict { get; } = new()
    {
        { """{"schema": 1, /* no */ "worktree": {}}""", "not valid strict JSON" },
        { "{\"schema\": 1, // no\n \"worktree\": {}}", "not valid strict JSON" },
        { """{"schema": 1, "worktree": {},}""", "not valid strict JSON" },
        { """{"schema": 1, "worktree": {"default": "task",}}""", "not valid strict JSON" },
        { """{"schema": 1, "schema": 1}""", "not valid strict JSON" },
        { """{"schema": 1, "roles": {"code": {"effort": "low", "effort": "high"}}}""", "not valid strict JSON" },
        { """{"schema": 1, "review": {"classes": {"a": ["x"], "a": ["y"]}}}""", "not valid strict JSON" },
        { "[1]", "must be a JSON object" },
        { string.Empty, "not valid strict JSON" },
    };

    [Theory]
    [MemberData(nameof(NotStrict))]
    public async Task A_file_that_is_not_strict_JSON_refusesAsync(string text, string fragment)
    {
        LaunchException ex = await _rig.RefusedAsync(text);

        Assert.Contains(fragment, ex.Message, StringComparison.Ordinal);
        Assert.Contains(_rig.ConfigFile, ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"schema": 2}""")]
    [InlineData("""{"schema": "1"}""")]
    [InlineData("""{"schema": 1.5}""")]
    [InlineData("""{"schema": null}""")]
    public async Task A_schema_other_than_the_number_1_refusesAsync(string text)
    {
        LaunchException ex = await _rig.RefusedAsync(text);

        Assert.Contains("schema is required and must be the number 1", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Bytes_that_are_not_UTF8_or_a_file_over_the_limit_refuseAsync()
    {
        _ = Directory.CreateDirectory(_rig.Folder);
        await File.WriteAllBytesAsync(_rig.ConfigFile, [.. Encoding.UTF8.GetBytes("""{"schema": 1, "worktree": {"base": "a"""), 0xFF, 0xFE, .. Encoding.UTF8.GetBytes("\"}}")], TestContext.Current.CancellationToken);
        _ = await Assert.ThrowsAsync<LaunchException>(async () => await _rig.ReadAsync());

        await File.WriteAllTextAsync(_rig.ConfigFile, """{"schema": 1, "worktree": {"base": "a"}}""" + new string(' ', (int)ConfigShape.MaxBytes), TestContext.Current.CancellationToken);
        LaunchException big = await Assert.ThrowsAsync<LaunchException>(async () => await _rig.ReadAsync());
        Assert.Contains("larger than", big.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_folder_or_a_fifo_where_the_file_belongs_refuses_and_does_not_hangAsync()
    {
        Fs.MakeDir(_rig.ConfigFile);
        LaunchException folder = await Assert.ThrowsAsync<LaunchException>(async () => await _rig.ReadAsync());
        Assert.Contains("is not a regular file", folder.Message, StringComparison.Ordinal);

        Directory.Delete(_rig.ConfigFile);
        await Fifo.MakeAsync(_rig.ConfigFile);
        LaunchException fifo = await Assert.ThrowsAsync<LaunchException>(async () => await _rig.ReadAsync());
        Assert.Contains("is not a regular file", fifo.Message, StringComparison.Ordinal);
    }

    public static TheoryData<string, string> UnknownKeys { get; } = new()
    {
        { """{"schema": 1, "extra": 1}""", "unknown key extra" },
        { """{"schema": 1, "backlog": {"provider": "files", "root": "docs/b", "foo": 1}}""", "unknown key backlog.foo" },
        { """{"schema": 1, "backlog": {"provider": "files", "root": "docs/b", "labels": {"foo": "x"}}}""", "unknown key backlog.labels.foo" },
        { """{"schema": 1, "worktree": {"foo": 1}}""", "unknown key worktree.foo" },
        { """{"schema": 1, "roles": {"code": {"foo": 1}}}""", "unknown key roles.code.foo" },
        { """{"schema": 1, "roles": {"code": {"chain": [{"runtime": "claude", "model": "x", "foo": 1}]}}}""", "unknown key roles.code.chain[0].foo" },
        { """{"schema": 1, "verify": {"foo": 1}}""", "unknown key verify.foo" },
        { """{"schema": 1, "verify": {"steps": [{"preset": "dotnet-build", "foo": 1}]}}""", "unknown key verify.steps[0].foo" },
        { """{"schema": 1, "verify": {"steps": [{"name": "a", "command": ["x"], "foo": 1}]}}""", "unknown key verify.steps[0].foo" },
        { """{"schema": 1, "review": {"foo": 1}}""", "unknown key review.foo" },
        { """{"schema": 1, "review": {"rounds": {"foo": 1}}}""", "unknown key review.rounds.foo" },
    };

    [Theory]
    [MemberData(nameof(UnknownKeys))]
    public async Task An_unknown_key_at_any_level_refuses_and_names_its_pathAsync(string text, string fragment)
    {
        LaunchException ex = await _rig.RefusedAsync(text);

        Assert.Contains(fragment, ex.Message, StringComparison.Ordinal);
    }

    public static TheoryData<string, string> WrongTypes { get; } = new()
    {
        { """{"worktree": []}""", "worktree must be an object" },
        { """{"worktree": {"default": 3}}""", "worktree.default must be a non-empty string" },
        { """{"worktree": {"default": "sideways"}}""", "worktree.default is \"sideways\", not one of checkout | task" },
        { """{"roles": {"code": "x"}}""", "roles.code must be an object" },
        { """{"roles": {"code": {"tools": "Read"}}}""", "roles.code.tools must be an array of strings" },
        { """{"roles": {"code": {"tools": ["Read", 3]}}}""", "roles.code.tools[1] must be a non-empty string" },
        { """{"roles": {"code": {"maxBudgetUsd": "2"}}}""", "roles.code.maxBudgetUsd must be a positive number" },
        { """{"roles": {"code": {"maxBudgetUsd": 0}}}""", "roles.code.maxBudgetUsd must be a positive number" },
        { """{"roles": {"code": {"maxBudgetUsd": -1}}}""", "roles.code.maxBudgetUsd must be a positive number" },
        { """{"roles": {"code": {"effort": "extreme"}}}""", "roles.code.effort is \"extreme\"" },
        { """{"roles": {"code": {"chain": "sonnet"}}}""", "roles.code.chain must be an array of models" },
        { """{"roles": {"code": {"chain": []}}}""", "roles.code.chain holds 0 entries" },
        { """{"roles": {"code": {"chain": [3]}}}""", "roles.code.chain[0] must be a model" },
        { """{"roles": {"code": {"chain": [{"runtime": "gpt", "model": "x"}]}}}""", "roles.code.chain[0].runtime is \"gpt\"" },
        { """{"verify": {"stacks": "dotnet"}}""", "verify.stacks must be an array of strings" },
        { """{"verify": {"steps": {}}}""", "verify.steps must be an array of steps" },
        { """{"verify": {"steps": [{"name": "a"}]}}""", "a step needs a preset or a command" },
        { """{"review": {"crossFamily": "yes"}}""", "review.crossFamily must be true or false" },
        { """{"review": {"rounds": {"major": 1.5}}}""", "review.rounds.major must be a whole number" },
        { """{"review": {"minors": "ignore"}}""", "review.minors is \"ignore\"" },
        { """{"review": {"classes": {"security": "none"}}}""", "review.classes.security must be an array of strings" },
        { """{"backlog": {"provider": "github"}}""", "backlog.repository must be owner/name" },
        { """{"backlog": {"provider": "files"}}""", "backlog.root is required for the files provider" },
        { """{"backlog": {"provider": "github", "repository": "a/b", "root": "x"}}""", "backlog.root belongs to the files provider" },
        { """{"backlog": {"provider": "files", "root": "x", "repository": "a/b"}}""", "backlog.repository belongs to the github provider" },
        { """{"backlog": {"provider": "jira", "root": "x"}}""", "backlog.provider is \"jira\"" },
    };

    [Theory]
    [MemberData(nameof(WrongTypes))]
    public async Task A_wrong_type_or_value_refuses_and_names_the_pathAsync(string body, string fragment)
    {
        LaunchException ex = await _rig.RefusedAsync(RepoRig.Doc(body.Trim()[1..^1]));

        Assert.Contains(fragment, ex.Message, StringComparison.Ordinal);
    }

    public static TheoryData<string, string> UnknownNames { get; } = new()
    {
        { """{"roles": {"nobody": {"effort": "low"}}}""", "roles.nobody: unknown role" },
        { """{"verify": {"stacks": ["cobol"]}}""", "unknown stack \"cobol\"" },
        { """{"verify": {"steps": [{"preset": "nope"}]}}""", "verify.steps[0].preset: unknown preset \"nope\"" },
        { """{"verify": {"steps": [{"preset": "dotnet-build", "affected": true}]}}""", "has no affected-only form" },
        { """{"verify": {"steps": [{"preset": "rust-deny", "tiers": ["fast"]}]}}""", "runs only in full" },
        { """{"verify": {"steps": [{"preset": "dotnet-build"}, {"preset": "dotnet-build"}]}}""", "repeats the step \"dotnet-build\"" },
    };

    [Theory]
    [MemberData(nameof(UnknownNames))]
    public async Task An_unknown_preset_stack_or_role_refuses_and_names_the_pathAsync(string body, string fragment)
    {
        LaunchException ex = await _rig.RefusedAsync(RepoRig.Doc(body.Trim()[1..^1]));

        Assert.Contains(fragment, ex.Message, StringComparison.Ordinal);
    }

    public static TheoryData<string, string> OverCeilings { get; } = new()
    {
        { """{"roles": {"code": {"maxBudgetUsd": 5.01}}}""", "roles.code.maxBudgetUsd is 5.01, over its ceiling 5" },
        { """{"roles": {"research": {"maxBudgetUsd": 3}}}""", "roles.research.maxBudgetUsd is 3, over its ceiling 2" },
        { """{"review": {"rounds": {"major": 4}}}""", "review.rounds.major is 4, over its ceiling 3" },
    };

    [Theory]
    [MemberData(nameof(OverCeilings))]
    public async Task A_number_over_its_ceiling_refuses_and_names_the_ceilingAsync(string body, string fragment)
    {
        LaunchException ex = await _rig.RefusedAsync(RepoRig.Doc(body.Trim()[1..^1]));

        Assert.Contains(fragment, ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/etc/passwd")]
    [InlineData("../outside")]
    [InlineData("a/../b")]
    [InlineData("a/./b")]
    [InlineData("a//b")]
    [InlineData("a/")]
    [InlineData("a\\b")]
    [InlineData("~/x")]
    [InlineData("C:\\x")]
    public async Task A_path_that_is_not_relative_and_plain_refuses_in_every_path_keyAsync(string path)
    {
        string p = System.Text.Json.JsonSerializer.Serialize(path);
        foreach (string body in new[]
        {
            $$$$"""{"roles": {"tests": {"paths": [{{{{p}}}}]}}}""",
            $$$$"""{"backlog": {"provider": "files", "root": {{{{p}}}}}}""",
            $$$$"""{"review": {"classes": {"security": [{{{{p}}}}]}}}""",
        })
        {
            LaunchException ex = await _rig.RefusedAsync(RepoRig.Doc(body[1..^1]));

            Assert.Contains("not a relative, plain path", ex.Message, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("tests/**")]
    [InlineData("docs/backlog")]
    [InlineData("**/Wake*.cs")]
    [InlineData("a.b/c-d_e")]
    public async Task A_relative_plain_path_or_glob_is_honouredAsync(string path)
    {
        RepoConfig config = await _rig.HonouredAsync($$$"""
            "roles": {"tests": {"paths": ["{{{path}}}"]}}, "review": {"classes": {"security": ["{{{path}}}"]}}
            """);

        Assert.Equal([path], config.Role("tests").Paths);
    }

    [Theory]
    [InlineData("""{"worktree": {"base": "-x"}}""")]
    [InlineData("""{"worktree": {"base": "a..b"}}""")]
    [InlineData("""{"worktree": {"base": "a/"}}""")]
    [InlineData("""{"worktree": {"base": "a.lock"}}""")]
    [InlineData("""{"worktree": {"base": "a b"}}""")]
    [InlineData("""{"worktree": {"base": "$(id)"}}""")]
    [InlineData("""{"roles": {"code": {"chain": ["-m x"]}}}""")]
    [InlineData("""{"roles": {"code": {"chain": ["a;b"]}}}""")]
    [InlineData("""{"backlog": {"provider": "github", "repository": "a/b;c"}}""")]
    [InlineData("""{"verify": {"steps": [{"name": "a b", "command": ["x"]}]}}""")]
    [InlineData("""{"verify": {"steps": [{"name": "a", "command": ["x"], "host": "-evil;x"}]}}""")]
    public async Task A_value_that_could_not_be_a_plain_name_refuses_before_it_reaches_anythingAsync(string body)
    {
        LaunchException refusal = await _rig.RefusedAsync(RepoRig.Doc(body.Trim()[1..^1]));
        Assert.NotEmpty(refusal.Message);
    }

    [Fact]
    public async Task An_absent_file_and_absent_sections_are_the_only_thing_ignored_and_nothing_is_warnedAsync()
    {
        await using StringWriter err = new();
        TextWriter old = Console.Error;
        Console.SetError(err);
        try
        {
            Assert.Null(await _rig.ReadAsync());

            _rig.WriteDoc();
            RepoConfig bare = await _rig.ReadAsync() ?? throw new InvalidOperationException("no config");
            Assert.Null(bare.Repo.Backlog);
            Assert.Empty(bare.Repo.Roles);
            Assert.Null(bare.CodeDigest);

            _rig.Write("""{"schema": 1, "backlog": {"provider": "files", "root": "docs/b"}, "worktree": {"default": "task"}, "review": {"minors": "report"}}""");
            RepoConfig some = await _rig.ReadAsync() ?? throw new InvalidOperationException("no config");
            Assert.Equal("task", some.Repo.Worktree!.Default);
        }
        finally
        {
            Console.SetError(old);
        }

        Assert.Equal(string.Empty, err.ToString());
    }

    [Fact]
    public async Task A_model_the_machine_does_not_know_or_a_family_that_is_no_provider_refusesAsync()
    {
        PriceBook prices = PriceBook.Load(_rig.Folder, explicitFile: null, adopting: true);
        ModelChain models = ModelChain.Load(runtimeOption: null, profile: null);
        RepoConfig known = await _rig.HonouredAsync($$$"""
            "roles": {"code": {"chain": ["{{{RepoRig.Haiku}}}", "{{{RepoRig.Sonnet99}}}"], "family": "anthropic"}}
            """);
        known.CheckModels(prices, models);

        foreach ((string body, string fragment) in new[]
        {
            ("""{"roles": {"code": {"chain": ["anthropic/claude-nope-1"]}}}""", "roles.code.chain names \"anthropic/claude-nope-1\""),
            ("""{"roles": {"code": {"chain": [{"runtime": "claude", "model": "nowhere/zz-1"}]}}}""", "roles.code.chain names \"nowhere/zz-1\""),
            ("""{"roles": {"code": {"family": "nowhere"}}}""", "roles.code.family \"nowhere\" is not a provider"),
        })
        {
            RepoConfig config = await _rig.HonouredAsync(body.Trim()[1..^1]);
            LaunchException ex = Assert.Throws<LaunchException>(() => config.CheckModels(prices, models));

            Assert.Contains(fragment, ex.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_family_and_a_chain_the_operators_tiers_name_are_checked_tooAsync()
    {
        await _rig.RegisterAsync(overrideJson: """{"roles": {"code": {"chain": ["anthropic/claude-nope-2"]}}}""");
        RepoConfig config = await _rig.HonouredAsync("\"worktree\": {\"default\": \"task\"}");

        LaunchException ex = Assert.Throws<LaunchException>(() => config.CheckModels(PriceBook.Load(_rig.Folder, explicitFile: null, adopting: true), ModelChain.Load(runtimeOption: null, profile: null)));

        Assert.Contains("anthropic/claude-nope-2", ex.Message, StringComparison.Ordinal);
        Assert.Contains(_rig.RegistryFile, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_chain_entry_is_a_string_or_a_runtime_and_a_model_and_the_forms_are_keptAsync()
    {
        RepoConfig config = await _rig.HonouredAsync($$$"""
            "roles": {"code": {"chain": ["{{{RepoRig.Haiku}}}", {"runtime": "opencode", "model": "{{{RepoRig.Sonnet99}}}"}]}}
            """);

        Assert.Equal([new ChainEntry(Runtime: null, Model: RepoRig.Haiku), new ChainEntry("opencode", RepoRig.Sonnet99)], config.Role("code").Chain);
    }
}
