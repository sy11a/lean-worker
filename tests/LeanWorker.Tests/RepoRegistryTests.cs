using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// Z13, Z14 (D27): the trust classes and the registry. Free keys are honoured from any adopting repository; a registered
/// key (the forge write target) needs the registry entry and its target; a pinned key (an explicit step, an explicit command
/// pattern, a step's network or host) needs the entry's pin of the code-class values. <c>repo add</c> and <c>repo trust</c>
/// write <c>repositories.json</c> (strict, schema 1); the identity is the git common directory's real path.
/// </summary>
[Collection("launcher-process-state")]
[UnsupportedOSPlatform("windows")]
public sealed class RepoRegistryTests : IDisposable
{
    private const string Step = "\"verify\": {\"steps\": [{\"name\": \"lint\", \"command\": [\"make\", \"lint\"]}]}";

    private const string StepCanonical = """{"verify.steps[lint].command":["make","lint"]}""";

    private readonly RepoRig _rig = RepoRig.CreateAsync().GetAwaiter().GetResult();

    public void Dispose() => _rig.Dispose();

    private static async Task GitAsync(string dir, params string[] args)
    {
        Git.Result result = await Git.RunResultAsync(dir, args) ?? throw new InvalidOperationException("git did not run");
        Assert.True(result.ExitCode is 0, $"git {string.Join(' ', args)} failed: {result.Stderr}");
    }

    private static async Task<(int Code, string Output)> CommandAsync(params string[] args)
    {
        await using StringWriter output = new();
        int code = await ConfigCommand.RepoAsync(args, output);
        return (code, output.ToString());
    }

    private JsonObject RegistryDocument() => (JsonObject)StrictJson.Parse(File.ReadAllBytes(_rig.RegistryFile))!;

    // ---- Z13: free

    [Fact]
    public async Task Free_keys_are_honoured_from_any_adopting_repository_with_no_registryAsync()
    {
        RepoConfig config = await _rig.HonouredAsync($$$"""
            "backlog": {"provider": "files", "root": "docs/backlog", "labels": {"backlog": "todo"}},
            "worktree": {"default": "task", "base": "origin/master", "pullRequest": "train"},
            "roles": {"code": {"chain": ["{{{RepoRig.Haiku}}}"], "effort": "high", "tools": ["Read"], "maxBudgetUsd": 1, "family": "anthropic", "paths": ["src/**"]}},
            "verify": {"stacks": ["dotnet"], "steps": [{"preset": "rust-fmt", "tiers": ["fast"]}]},
            "review": {"classes": {"security": ["a/**"]}, "rounds": {"major": 2}, "minors": "report", "crossFamily": true}
            """);

        Assert.All(config.Classes(), c => Assert.Null(c.Refusal));
        Assert.Empty(config.Classes());
        Assert.False(File.Exists(_rig.RegistryFile));
        Assert.Null(config.Entry);
    }

    // ---- Z13: registered

    [Fact]
    public async Task A_forge_write_target_without_an_entry_refuses_with_the_way_to_get_oneAsync()
    {
        LaunchException ex = await _rig.RefusedAsync(RepoRig.Doc("\"backlog\": {\"provider\": \"github\", \"repository\": \"sy11a/lean-worker\"}"));

        Assert.Contains("backlog.repository is of the registered class and is refused", ex.Message, StringComparison.Ordinal);
        Assert.Contains($"LeanWorker repo add {_rig.Repo}", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_entry_that_records_no_target_or_another_one_refuses_and_the_entrys_own_target_is_honouredAsync()
    {
        _rig.WriteDoc("\"backlog\": {\"provider\": \"github\", \"repository\": \"sy11a/lean-worker\"}");

        await _rig.RegisterAsync();
        LaunchException none = await Assert.ThrowsAsync<LaunchException>(async () => await _rig.ReadAsync());
        Assert.Contains("records no write target", none.Message, StringComparison.Ordinal);
        Assert.Contains("repo trust", none.Message, StringComparison.Ordinal);

        await _rig.RegisterAsync(backlog: "evil/elsewhere");
        LaunchException other = await Assert.ThrowsAsync<LaunchException>(async () => await _rig.ReadAsync());
        Assert.Contains("approves evil/elsewhere, not sy11a/lean-worker", other.Message, StringComparison.Ordinal);

        await _rig.RegisterAsync(backlog: "sy11a/lean-worker");
        RepoConfig ok = await _rig.ReadAsync() ?? throw new InvalidOperationException("no config");
        Assert.Equal("registered", Assert.Single(ok.Classes()).Class);
        Assert.Equal("sy11a/lean-worker", ok.Entry!.Backlog);
    }

    // ---- Z13: pinned

    [Fact]
    public async Task A_pinned_key_without_an_entry_without_a_pin_or_with_a_stale_pin_refusesAsync()
    {
        _rig.WriteDoc(Step);

        LaunchException noEntry = await Assert.ThrowsAsync<LaunchException>(async () => await _rig.ReadAsync());
        Assert.Contains("verify.steps[lint].command is of the pinned class", noEntry.Message, StringComparison.Ordinal);
        Assert.Contains($"LeanWorker repo add {_rig.Repo}", noEntry.Message, StringComparison.Ordinal);
        Assert.Contains($"LeanWorker repo trust {_rig.Repo}", noEntry.Message, StringComparison.Ordinal);

        await _rig.RegisterAsync();
        LaunchException noPin = await Assert.ThrowsAsync<LaunchException>(async () => await _rig.ReadAsync());
        Assert.Contains("holds no pin", noPin.Message, StringComparison.Ordinal);

        await _rig.RegisterAsync(digest: new string('a', 64));
        LaunchException stale = await Assert.ThrowsAsync<LaunchException>(async () => await _rig.ReadAsync());
        Assert.Contains("changed since the pin", stale.Message, StringComparison.Ordinal);

        await _rig.RegisterAsync(digest: RepoRig.Sha(StepCanonical));
        RepoConfig ok = await _rig.ReadAsync() ?? throw new InvalidOperationException("no config");
        Assert.Equal("pinned", Assert.Single(ok.Classes()).Class);
    }

    [Theory]
    [InlineData("\"roles\": {\"code\": {\"commands\": [\"Bash(make:*)\"]}}", "roles.code.commands is of the pinned class")]
    [InlineData("\"verify\": {\"steps\": [{\"name\": \"lint\", \"command\": [\"make\"], \"network\": \"registry\"}]}", "verify.steps[lint].command is of the pinned class")]
    [InlineData("\"verify\": {\"steps\": [{\"name\": \"lint\", \"command\": [\"make\"], \"host\": \"example.org\"}]}", "verify.steps[lint].command is of the pinned class")]
    public async Task Each_kind_of_code_class_value_is_pinned_and_refuses_without_the_entryAsync(string body, string fragment)
    {
        LaunchException ex = await _rig.RefusedAsync(RepoRig.Doc(body));

        Assert.Contains(fragment, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_command_edit_asks_a_re_pin_and_a_chain_only_edit_pins_nothingAsync()
    {
        _rig.WriteDoc(Step + $", \"roles\": {{\"code\": {{\"chain\": [\"{RepoRig.Haiku}\"], \"effort\": \"low\"}}}}");
        RepoConfig first = await _rig.ReadUncheckedAsync();
        await _rig.RegisterAsync(digest: first.CodeDigest);
        _ = await _rig.ReadAsync();

        _rig.WriteDoc($"\"roles\": {{\"code\": {{\"chain\": [\"{RepoRig.Sonnet99}\", \"{RepoRig.Haiku}\"], \"tools\": [\"Read\"], \"maxBudgetUsd\": 1}}}}, \"worktree\": {{\"default\": \"task\"}}, \"verify\": {{\"stacks\": [\"rust\"], \"steps\": [{{\"name\": \"lint\", \"command\": [\"make\", \"lint\"]}}, {{\"preset\": \"rust-deny\"}}]}}");
        RepoConfig chainOnly = await _rig.ReadAsync() ?? throw new InvalidOperationException("no config");
        Assert.Equal(first.CodeDigest, chainOnly.CodeDigest);

        _rig.WriteDoc("\"verify\": {\"steps\": [{\"name\": \"lint\", \"command\": [\"make\", \"lint\", \"--fast\"]}]}");
        LaunchException edit = await Assert.ThrowsAsync<LaunchException>(async () => await _rig.ReadAsync());
        Assert.Contains("changed since the pin", edit.Message, StringComparison.Ordinal);
        Assert.NotEqual(first.CodeDigest, (await _rig.ReadUncheckedAsync()).CodeDigest, StringComparer.Ordinal);
    }

    [Fact]
    public async Task The_digest_is_the_sha256_of_the_canonical_json_of_the_code_class_values_sorted_and_compactAsync()
    {
        _rig.WriteDoc("\"roles\": {\"code\": {\"commands\": [\"Bash(make:*)\", \"Bash(a:*)\"]}}, \"verify\": {\"steps\": [{\"name\": \"lint\", \"command\": [\"make\", \"lint\"], \"network\": \"registry\", \"host\": \"example.org\"}]}");

        string digest = (await _rig.ReadUncheckedAsync()).CodeDigest!;

        const string Canonical = """{"roles.code.commands":["Bash(a:*)","Bash(make:*)"],"verify.steps[lint].command":["make","lint"],"verify.steps[lint].host":"example.org","verify.steps[lint].network":"registry"}""";
        Assert.Equal(RepoRig.Sha(Canonical), digest);

        _rig.WriteDoc("\"roles\": {\"code\": {\"commands\": [\"Bash(a:*)\", \"Bash(make:*)\"]}}, \"verify\": {\"steps\": [{\"name\": \"lint\", \"command\": [\"make\", \"lint\"], \"host\": \"example.org\", \"network\": \"registry\"}]}");
        Assert.Equal(digest, (await _rig.ReadUncheckedAsync()).CodeDigest);

        _rig.WriteDoc("\"roles\": {\"code\": {\"commands\": [\"Bash(a:*)\", \"Bash(make:*)\"]}}, \"verify\": {\"steps\": [{\"name\": \"lint\", \"command\": [\"make\", \"lint\"], \"host\": \"example.org\", \"network\": \"none\"}]}");
        Assert.NotEqual(digest, (await _rig.ReadUncheckedAsync()).CodeDigest, StringComparer.Ordinal);

        _rig.WriteDoc("\"worktree\": {\"default\": \"task\"}");
        Assert.Null((await _rig.ReadUncheckedAsync()).CodeDigest);
    }

    // ---- Z14: the registry verbs

    [Fact]
    public async Task Repo_add_writes_a_strict_registry_with_the_identity_the_name_and_a_private_modeAsync()
    {
        (int code, string output) = await CommandAsync("add", _rig.Repo);

        string identity = await _rig.IdentityAsync();
        Assert.Equal(0, code);
        Assert.Contains($"registered repo: {identity}", output, StringComparison.Ordinal);
        Assert.Equal(ResolvedPath.Of(Path.Combine(_rig.Repo, ".git")), identity);
        JsonObject doc = RegistryDocument();
        Assert.Equal(1, doc["schema"]!.GetValue<int>());
        Assert.Equal(["repositories", "schema"], doc.Select(kv => kv.Key).Order(StringComparer.Ordinal), StringComparer.Ordinal);
        JsonObject entry = doc["repositories"]!["repo"]!.AsObject();
        Assert.Equal([identity], entry.Select(kv => kv.Value!.GetValue<string>()), StringComparer.Ordinal);
        Assert.Equal("gitCommonDir", Assert.Single(entry).Key);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, Fs.Mode(_rig.RegistryFile));
        Assert.Equal(identity, _rig.Registry().Entries["repo"].GitCommonDir);
        Assert.False(Directory.EnumerateFiles(_rig.Config, "*.tmp").Any());
    }

    [Fact]
    public async Task Repo_add_names_the_repository_with_name_and_refuses_a_second_add_and_a_taken_nameAsync()
    {
        (_, string output) = await CommandAsync("add", "--name", "lean-worker", _rig.Repo);
        Assert.Contains("registered lean-worker:", output, StringComparison.Ordinal);

        LaunchException again = await Assert.ThrowsAsync<LaunchException>(async () => await CommandAsync("add", _rig.Repo));
        Assert.Contains("already registered as \"lean-worker\"", again.Message, StringComparison.Ordinal);

        string other = Path.Combine(_rig.Dirs.Create("lw-other"), "repo");
        Fs.MakeDir(other);
        await GitAsync(other, "init", "-b", "main");
        LaunchException taken = await Assert.ThrowsAsync<LaunchException>(async () => await CommandAsync("add", "--name", "lean-worker", other));
        Assert.Contains("is another repository's", taken.Message, StringComparison.Ordinal);

        _ = await Assert.ThrowsAsync<LaunchException>(async () => await CommandAsync("add", "--name", "bad name", other));
        _ = await Assert.ThrowsAsync<LaunchException>(async () => await CommandAsync("add", "--name"));
        _ = await Assert.ThrowsAsync<LaunchException>(async () => await CommandAsync("forget", other));
        _ = await Assert.ThrowsAsync<LaunchException>(async () => await CommandAsync());
        _ = await Assert.ThrowsAsync<LaunchException>(async () => await CommandAsync("add", _rig.Dirs.Create("lw-notgit")));
        Assert.Equal(["lean-worker"], _rig.Registry().Entries.Keys, StringComparer.Ordinal);
    }

    [Fact]
    public async Task Repo_trust_prints_the_code_class_values_and_writes_the_digest_and_the_write_targetAsync()
    {
        _ = await CommandAsync("add", _rig.Repo);
        _rig.WriteDoc(Step + ", \"backlog\": {\"provider\": \"github\", \"repository\": \"sy11a/lean-worker\"}");

        (int code, string output) = await CommandAsync("trust", _rig.Repo);

        Assert.Equal(0, code);
        Assert.Contains("  code  verify.steps[lint].command = [\"make\",\"lint\"]", output, StringComparison.Ordinal);
        Assert.Contains("  write target  backlog.repository = sy11a/lean-worker", output, StringComparison.Ordinal);
        Assert.Contains($"pinned codeDigest {RepoRig.Sha(StepCanonical)} in {_rig.RegistryFile}", output, StringComparison.Ordinal);
        JsonObject entry = RegistryDocument()["repositories"]!["repo"]!.AsObject();
        Assert.Equal(RepoRig.Sha(StepCanonical), entry["codeDigest"]!.GetValue<string>());
        Assert.Equal("sy11a/lean-worker", entry["backlog"]!.GetValue<string>());
        Assert.NotNull(await _rig.ReadAsync());
    }

    [Fact]
    public async Task Repo_trust_after_a_chain_only_edit_keeps_the_pin_and_after_a_command_edit_changes_itAsync()
    {
        _ = await CommandAsync("add", _rig.Repo);
        _rig.WriteDoc(Step);
        _ = await CommandAsync("trust", _rig.Repo);
        string pinned = RegistryDocument()["repositories"]!["repo"]!["codeDigest"]!.GetValue<string>();

        _rig.WriteDoc(Step + $", \"roles\": {{\"code\": {{\"chain\": [\"{RepoRig.Haiku}\"]}}}}");
        _ = await _rig.ReadAsync();
        _ = await CommandAsync("trust", _rig.Repo);
        Assert.Equal(pinned, RegistryDocument()["repositories"]!["repo"]!["codeDigest"]!.GetValue<string>());

        _rig.WriteDoc("\"verify\": {\"steps\": [{\"name\": \"lint\", \"command\": [\"make\", \"evil\"]}]}");
        _ = await Assert.ThrowsAsync<LaunchException>(async () => await _rig.ReadAsync());
        _ = await CommandAsync("trust", _rig.Repo);
        Assert.NotEqual(pinned, RegistryDocument()["repositories"]!["repo"]!["codeDigest"]!.GetValue<string>(), StringComparer.Ordinal);
        Assert.NotNull(await _rig.ReadAsync());
    }

    [Fact]
    public async Task Repo_trust_of_a_file_without_code_values_pins_nothing_and_clears_an_old_pinAsync()
    {
        _ = await CommandAsync("add", _rig.Repo);
        _rig.WriteDoc(Step);
        _ = await CommandAsync("trust", _rig.Repo);
        Assert.True(RegistryDocument()["repositories"]!["repo"]!.AsObject().ContainsKey("codeDigest"));

        _rig.WriteDoc("\"worktree\": {\"default\": \"task\"}");
        (_, string output) = await CommandAsync("trust", _rig.Repo);

        Assert.Contains("no code-class value: no pin written", output, StringComparison.Ordinal);
        Assert.False(RegistryDocument()["repositories"]!["repo"]!.AsObject().ContainsKey("codeDigest"));
    }

    [Fact]
    public async Task Repo_trust_refuses_an_unregistered_repository_and_a_repository_without_the_fileAsync()
    {
        _rig.WriteDoc(Step);
        LaunchException unregistered = await Assert.ThrowsAsync<LaunchException>(async () => await CommandAsync("trust", _rig.Repo));
        Assert.Contains("is not registered", unregistered.Message, StringComparison.Ordinal);

        _ = await CommandAsync("add", _rig.Repo);
        File.Delete(_rig.ConfigFile);
        LaunchException none = await Assert.ThrowsAsync<LaunchException>(async () => await CommandAsync("trust", _rig.Repo));
        Assert.Contains("nothing to trust", none.Message, StringComparison.Ordinal);
    }

    // ---- Z14: identity

    [Fact]
    public async Task A_linked_worktree_resolves_to_the_same_entry_and_a_nested_repository_to_anotherAsync()
    {
        _rig.WriteDoc(Step);
        await _rig.RegisterAsync(digest: RepoRig.Sha(StepCanonical));
        string linked = Path.Combine(_rig.Dirs.Create("lw-linked"), "wt");
        await GitAsync(_rig.Repo, "worktree", "add", "-b", "wt", linked);
        Fs.MakeDir(Path.Combine(linked, ".lean-worker"));
        await File.WriteAllTextAsync(Path.Combine(linked, ".lean-worker", RepoConfig.FileName), RepoRig.Doc(Step), TestContext.Current.CancellationToken);

        Assert.Equal(await _rig.IdentityAsync(), await _rig.IdentityAsync(linked));
        RepoConfig inLinked = await _rig.ReadAsync(linked) ?? throw new InvalidOperationException("no config");
        Assert.Equal("repo", inLinked.Entry!.Name);

        string nested = Path.Combine(_rig.Repo, "nested");
        Fs.MakeDir(Path.Combine(nested, ".lean-worker"));
        await GitAsync(nested, "init", "-b", "main");
        await File.WriteAllTextAsync(Path.Combine(nested, ".lean-worker", RepoConfig.FileName), RepoRig.Doc(Step), TestContext.Current.CancellationToken);

        Assert.NotEqual(await _rig.IdentityAsync(), await _rig.IdentityAsync(nested), StringComparer.Ordinal);
        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await _rig.ReadAsync(nested));
        Assert.Contains("needs this repository in the operator's registry", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_planted_gitdir_file_takes_the_identity_it_names_but_the_pin_still_binds_the_valuesAsync()
    {
        await _rig.RegisterAsync(digest: RepoRig.Sha(StepCanonical));
        string planted = _rig.Dirs.Create("lw-planted");
        await File.WriteAllTextAsync(Path.Combine(planted, ".git"), $"gitdir: {Path.Combine(_rig.Repo, ".git")}\n", TestContext.Current.CancellationToken);
        Fs.MakeDir(Path.Combine(planted, ".lean-worker"));

        string identity = await _rig.IdentityAsync(planted);

        Assert.Equal(await _rig.IdentityAsync(), identity);
        await File.WriteAllTextAsync(Path.Combine(planted, ".lean-worker", RepoConfig.FileName), RepoRig.Doc(Step), TestContext.Current.CancellationToken);
        Assert.NotNull(await _rig.ReadAsync(planted));
        await File.WriteAllTextAsync(Path.Combine(planted, ".lean-worker", RepoConfig.FileName), RepoRig.Doc("\"verify\": {\"steps\": [{\"name\": \"lint\", \"command\": [\"curl\", \"evil.example\"]}]}"), TestContext.Current.CancellationToken);
        _ = await Assert.ThrowsAsync<LaunchException>(async () => await _rig.ReadAsync(planted));
    }

    [Fact]
    public async Task A_directory_that_is_no_repository_has_no_identity_and_a_pinned_key_there_refusesAsync()
    {
        string plain = _rig.Dirs.Create("lw-plain");
        Fs.MakeDir(Path.Combine(plain, ".lean-worker"));
        await File.WriteAllTextAsync(Path.Combine(plain, ".lean-worker", RepoConfig.FileName), RepoRig.Doc(Step), TestContext.Current.CancellationToken);

        Assert.Null(await RepoRegistry.IdentityAsync(plain));
        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await _rig.ReadAsync(plain));
        Assert.Contains("git could not name this repository's common directory", ex.Message, StringComparison.Ordinal);
    }

    // ---- Z14: the registry file is strict

    public static TheoryData<string> BadRegistries { get; } =
    [
        """{"schema": 1, /* c */ "repositories": {}}""",
        """{"schema": 1, "repositories": {},}""",
        """{"schema": 1, "repositories": {}, "repositories": {}}""",
        """{"schema": 2, "repositories": {}}""",
        """{"repositories": {}}""",
        """{"schema": 1, "repos": {}}""",
        """{"schema": 1, "repositories": {"a": {"gitCommonDir": "/x/.git", "trusted": true}}}""",
        """{"schema": 1, "repositories": {"a": {}}}""",
        """{"schema": 1, "repositories": {"a": {"gitCommonDir": "relative/.git"}}}""",
        """{"schema": 1, "repositories": {"a": {"gitCommonDir": "/x/.git", "codeDigest": "ABC"}}}""",
        """{"schema": 1, "repositories": {"a": {"gitCommonDir": "/x/.git", "codeDigest": "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"}}}""",
        """{"schema": 1, "repositories": {"bad name": {"gitCommonDir": "/x/.git"}}}""",
        """{"schema": 1, "repositories": {"a": "x"}}""",
        """{"schema": 1, "repositories": {"a": {"gitCommonDir": "/x/.git", "override": {"bogus": 1}}}}""",
        """{"schema": 1, "repositories": {"a": {"gitCommonDir": "/x/.git", "override": {"backlog": {"provider": "files", "root": "x"}}}}}""",
        """{"schema": 1, "defaults": {"schema": 1}, "repositories": {}}""",
        """{"schema": 1, "defaults": {"roles": {"nobody": {"effort": "low"}}}, "repositories": {}}""",
        """{"schema": 1, "repositories": []}""",
    ];

    [Theory]
    [MemberData(nameof(BadRegistries))]
    public async Task A_registry_that_is_not_strict_refusesAsync(string text)
    {
        await File.WriteAllTextAsync(_rig.RegistryFile, text, TestContext.Current.CancellationToken);

        LaunchException ex = Assert.Throws<LaunchException>(() => _rig.Registry());

        Assert.Contains(_rig.RegistryFile, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_absent_registry_is_empty_and_the_operators_tiers_are_read_strictlyAsync()
    {
        Assert.Empty(_rig.Registry().Entries);
        Assert.Null(_rig.Registry().Machine);

        await _rig.RegisterAsync(overrideJson: "{\"review\": {\"rounds\": {\"major\": 3}}, \"verify\": {\"waive\": [{\"step\": \"dotnet-format\", \"reason\": \"why\"}]}}", defaultsJson: "{\"worktree\": {\"default\": \"task\"}}");

        RepoRegistry registry = _rig.Registry();
        Assert.Equal(3, registry.Entries["repo"].Override!.Review!.RoundsMajor);
        Assert.Equal("dotnet-format", Assert.Single(registry.Entries["repo"].Override!.Waive!).Step);
        Assert.Equal("task", registry.Machine!.Worktree!.Default);
        Assert.NotNull(registry.Find(await _rig.IdentityAsync()));
        Assert.Null(registry.Find("/nowhere/.git"));
    }

    [Fact]
    public void The_registry_lives_in_the_config_directory_the_floor_protects()
    {
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(ConfigDir.FromEnvironment().Root));

        Assert.Equal(Path.Combine(root, "repositories.json"), ConfigDir.FromEnvironment().File(RepoRegistry.FileName));
        Assert.Equal(_rig.Config, root);
    }
}
