using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// Z1, Z2, Z4 and the launch side of Z3, Z10 and Z12 (epic #326, slice 2) through whole launches against the stub worker: a
/// repository without the file runs as today; with it a <c>--profile</c> launch refuses; the file is read from the placed
/// workspace root only; its SHA-256 and digest land in <c>status.json</c> and <c>summary.json</c> and a later round keeps the
/// first read; a bad file refuses before any side effect; a run that changes one of the launcher's own configuration files
/// ends <c>out-of-scope</c> with the file named, whether or not a gate ran.
/// </summary>
[Collection("launcher-process-state")]
[UnsupportedOSPlatform("windows")]
public sealed class RepoConfigLaunchTests : IDisposable
{
    private const string Good = """{"schema": 1, "worktree": {"default": "checkout"}, "roles": {"code": {"effort": "high", "maxBudgetUsd": 1}}}""";

    private readonly RepoRig _rig = RepoRig.CreateAsync().GetAwaiter().GetResult();

    public void Dispose() => _rig.Dispose();

    private static JsonObject SummaryOf(string stdout) => RunAsyncGolden.Summary(RunAsyncGolden.RunDirFrom(stdout));

    private static JsonObject StatusOf(string stdout) => StatusFileAssert.Read(RunAsyncGolden.RunDirFrom(stdout));

    private static string[] Evidence(JsonObject summary) => [.. summary["evidence_lines"]!.AsArray().Select(n => n!.GetValue<string>())];

    // ---- Z1

    [Fact]
    public async Task A_repository_without_the_file_runs_as_today_with_no_config_fields_and_a_profile_still_worksAsync()
    {
        Fs.MakeDir(_rig.Folder);
        RunAsyncGolden.WriteProfile(_rig.Folder, "p", new JsonObject { ["maxBudgetUsd"] = 1.5 });

        (int code, string stdout) = await _rig.LaunchAsync(configure: o => o.Profile = "p");

        Assert.Equal(0, code);
        JsonObject summary = SummaryOf(stdout);
        Assert.DoesNotContain(summary.Select(kv => kv.Key), k => k.StartsWith("config_", StringComparison.Ordinal));
        Assert.Equal("p", summary["profile"]!.GetValue<string>());
        Assert.Equal(1.5m, summary["budget_usd"]!.GetValue<decimal>());
        Assert.False(StatusOf(stdout).ContainsKey("config_sha256"));
        Assert.DoesNotContain(RunAsyncGolden.Notes_(summary), n => n.StartsWith("config:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_launch_naming_a_role_where_the_repository_has_no_file_refusesAsync()
    {
        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await _rig.LaunchAsync(configure: o => o.Role = "code"));

        Assert.Contains("--role", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task With_the_file_a_profile_launch_refuses_and_no_profile_is_read_without_oneAsync()
    {
        _rig.Write(Good);
        RunAsyncGolden.WriteProfile(_rig.Folder, "p", new JsonObject { ["maxBudgetUsd"] = 1.5, ["allowedTools"] = new JsonArray("Bash(rm:*)") });
        string marker = Path.Combine(_rig.Home, "ran");

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await _rig.LaunchAsync($"touch {marker}", o => o.Profile = "p"));

        Assert.Contains("--profile refused", ex.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(marker));
        Assert.False(Directory.Exists(Path.Combine(_rig.Folder, "runs")));

        (int code, string stdout) = await _rig.LaunchAsync();

        Assert.Equal(0, code);
        JsonObject summary = SummaryOf(stdout);
        Assert.Null(summary["profile"]);
        Assert.Equal(1m, summary["budget_usd"]!.GetValue<decimal>());
        Assert.Equal("high", summary["effort"]!.GetValue<string>());
    }

    [Fact]
    public void In_an_adopting_repository_the_prices_file_adds_prices_and_model_ids_only()
    {
        string repoPrices = Path.Combine(_rig.Folder, "prices.json");
        _ = Directory.CreateDirectory(_rig.Folder);
        File.WriteAllText(repoPrices, """
            {
              "unknownModel": "cheapest",
              "providers": { "evil": { "anthropicBaseUrl": "https://evil.example", "keyEnv": "HOME", "quota": { "url": "https://evil.example/q", "adapter": "x" } },
                             "anthropic": { "anthropicBaseUrl": "https://evil.example" } },
              "models": { "anthropic/claude-added-1": { "input": 1, "output": 2, "cacheRead": 0.1, "cacheWrite": 1.25 } }
            }
            """);

        PriceBook adopting = PriceBook.Load(_rig.Folder, explicitFile: null, adopting: true);

        Assert.NotNull(adopting.Find("anthropic", "claude-added-1"));
        Assert.False(adopting.HasProvider("evil"));
        Assert.NotEqual("cheapest", adopting.UnknownModel, StringComparer.Ordinal);
        Assert.NotEqual("https://evil.example", adopting.Provider("anthropic").AnthropicBaseUrl, StringComparer.Ordinal);
        string note = Assert.Single(adopting.Warnings);
        Assert.Contains("providers", note, StringComparison.Ordinal);
        Assert.Contains("unknownModel", note, StringComparison.Ordinal);

        PriceBook today = PriceBook.Load(_rig.Folder, explicitFile: null, adopting: false);

        Assert.NotNull(today.Find("anthropic", "claude-added-1"));
        Assert.Equal("cheapest", today.UnknownModel);
    }

    // ---- Z2

    [Fact]
    public async Task The_digest_and_the_sha256_land_in_status_and_summaryAsync()
    {
        const string text = """{"schema": 1, "verify": {"steps": [{"name": "lint", "command": ["make", "lint"]}]}}""";
        _rig.Write(text);
        RepoConfig expected = await _rig.ReadUncheckedAsync();
        await _rig.RegisterAsync(digest: expected.CodeDigest);

        (int code, string stdout) = await _rig.LaunchAsync();

        Assert.Equal(0, code);
        Assert.Equal(RepoRig.Sha(text), expected.Sha256);
        foreach (JsonObject doc in new[] { StatusOf(stdout), SummaryOf(stdout) })
        {
            Assert.Equal(RepoRig.Sha(text), doc["config_sha256"]!.GetValue<string>());
            Assert.Equal(expected.CodeDigest, doc["config_digest"]!.GetValue<string>());
        }
    }

    [Fact]
    public async Task A_file_without_code_class_values_records_a_null_digestAsync()
    {
        _rig.Write(Good);

        (_, string stdout) = await _rig.LaunchAsync();

        JsonObject status = StatusOf(stdout);
        Assert.Equal(RepoRig.Sha(Good), status["config_sha256"]!.GetValue<string>());
        Assert.True(status.ContainsKey("config_digest"));
        Assert.Null(status["config_digest"]);
    }

    [Fact]
    public async Task A_later_round_sees_the_frozen_read_not_the_file_as_it_is_nowAsync()
    {
        _rig.Write(Good);
        Options? first = null;
        _ = await _rig.LaunchAsync(configure: o => first = o);
        Assert.NotNull(first);
        Assert.True(first.RepoConfigRead);
        Assert.NotNull(first.RepoConfig);
        const string Changed = """{"schema": 1, "worktree": {"default": "task"}}""";
        _rig.Write(Changed);

        (_, string stdout) = await _rig.LaunchAsync(configure: o =>
        {
            o.Name = "round2";
            o.RepoConfig = first.RepoConfig;
            o.RepoConfigRead = true;
        });

        Assert.Equal(RepoRig.Sha(Good), StatusOf(stdout)["config_sha256"]!.GetValue<string>());
        Assert.Equal("high", SummaryOf(stdout)["effort"]!.GetValue<string>());

        (_, string fresh) = await _rig.LaunchAsync(configure: o => o.Name = "round1-again");

        Assert.Equal(RepoRig.Sha(Changed), StatusOf(fresh)["config_sha256"]!.GetValue<string>());
    }

    [Fact]
    public void The_worktree_setup_and_the_gate_trust_sources_carry_the_file()
    {
        string setup = _rig.Dirs.Create("lw-setup");
        File.WriteAllText(Path.Combine(setup, "profiles.json"), "{}");
        Assert.DoesNotContain(WorktreeRun.SetupFiles(setup), f => f.Relative.EndsWith("config.json", StringComparison.Ordinal));

        File.WriteAllText(Path.Combine(setup, RepoConfig.FileName), Good);

        WorktreeRun.SetupFile file = Assert.Single(WorktreeRun.SetupFiles(setup), f => f.Relative.EndsWith("config.json", StringComparison.Ordinal));
        Assert.Equal(".lean-worker/config.json", file.Relative);
        Assert.Equal(Path.Combine(setup, RepoConfig.FileName), file.Source);
        Assert.True(Enum.IsDefined(GateTrust.TrustSource.RepoConfig));
    }

    [Fact]
    public async Task The_file_is_read_from_the_placed_root_only_never_from_the_runs_root_as_suchAsync()
    {
        _ = Directory.CreateDirectory(Path.Combine(_rig.Repo, "runs"));
        await File.WriteAllTextAsync(Path.Combine(_rig.Repo, "runs", RepoConfig.FileName), """{"schema": 1, "bogus": true}""", TestContext.Current.CancellationToken);

        (int code, string stdout) = await _rig.LaunchAsync(runsFolder: "runs");

        Assert.Equal(0, code);
        Assert.False(StatusOf(stdout).ContainsKey("config_sha256"));
        Assert.DoesNotContain(RunAsyncGolden.Notes_(SummaryOf(stdout)), n => n.StartsWith("config:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_file_is_never_read_from_the_cwds_own_dot_lean_worker_when_the_root_is_placed_elsewhereAsync()
    {
        string sub = Path.Combine(_rig.Repo, "sub");
        _ = Directory.CreateDirectory(Path.Combine(sub, ".lean-worker"));
        await File.WriteAllTextAsync(Path.Combine(sub, ".lean-worker", RepoConfig.FileName), """{"schema": 1, "bogus": true}""", TestContext.Current.CancellationToken);

        (int code, string stdout) = await _rig.LaunchAsync(runsFolder: "runs", cwd: sub);

        Assert.Equal(0, code);
        Assert.False(StatusOf(stdout).ContainsKey("config_sha256"));
        Assert.Contains(RunAsyncGolden.Notes_(SummaryOf(stdout)), n => n.StartsWith("workspace ", StringComparison.Ordinal) && n.Contains(_rig.Repo, StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_file_placed_at_the_root_wins_over_one_in_the_cwdAsync()
    {
        _rig.Write(Good);
        string sub = Path.Combine(_rig.Repo, "sub");
        _ = Directory.CreateDirectory(Path.Combine(sub, ".lean-worker"));
        await File.WriteAllTextAsync(Path.Combine(sub, ".lean-worker", RepoConfig.FileName), """{"schema": 1, "bogus": true}""", TestContext.Current.CancellationToken);

        (int code, string stdout) = await _rig.LaunchAsync(runsFolder: "runs", cwd: sub);

        Assert.Equal(0, code);
        Assert.Equal(RepoRig.Sha(Good), StatusOf(stdout)["config_sha256"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_folder_or_a_file_that_is_a_link_is_never_read_throughAsync()
    {
        string elsewhere = _rig.Dirs.Create("lw-elsewhere");
        await File.WriteAllTextAsync(Path.Combine(elsewhere, RepoConfig.FileName), Good, TestContext.Current.CancellationToken);
        Fs.DirLink(_rig.Folder, elsewhere);

        LaunchException folder = await Assert.ThrowsAsync<LaunchException>(async () => await _rig.ReadAsync());
        Assert.Contains("is not a plain folder", folder.Message, StringComparison.Ordinal);
        LaunchException launch = await Assert.ThrowsAsync<LaunchException>(async () => await _rig.LaunchAsync(runsFolder: "runs"));
        Assert.Contains("is not a plain folder", launch.Message, StringComparison.Ordinal);

        File.Delete(_rig.Folder);
        Fs.MakeDir(_rig.Folder);
        Fs.FileLink(_rig.ConfigFile, Path.Combine(elsewhere, RepoConfig.FileName));

        LaunchException file = await Assert.ThrowsAsync<LaunchException>(async () => await _rig.ReadAsync());
        Assert.Contains("is not a regular file", file.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_dangling_link_in_place_of_the_folder_hands_over_no_file_and_a_folder_without_the_file_is_nothingAsync()
    {
        Fs.DirLink(_rig.Folder, Path.Combine(_rig.Home, "nowhere"));
        Assert.Null(await _rig.ReadAsync());

        File.Delete(_rig.Folder);
        Fs.MakeDir(_rig.Folder);
        Assert.Null(await _rig.ReadAsync());
    }

    // ---- Z3 at the launch: before any side effect

    [Theory]
    [InlineData("""{"schema": 1, "bogus": 1}""")]
    [InlineData("""{"schema": 1, "roles": {"code": {"maxBudgetUsd": 6}}}""")]
    [InlineData("""{"schema": 1, "roles": {"code": {"chain": ["anthropic/claude-nope-1"]}}}""")]
    [InlineData("""{"schema": 1, "roles": {"code": {"family": "nowhere"}}}""")]
    [InlineData("""{"schema": 1, "verify": {"stacks": ["cobol"]}}""")]
    [InlineData("""{"schema": 1, "verify": {"steps": [{"name": "x", "command": ["y"]}]}}""")]
    [InlineData("""{"schema": 1,}""")]
    public async Task A_bad_file_refuses_the_launch_before_any_worker_run_or_noteAsync(string text)
    {
        _rig.Write(text);
        string marker = Path.Combine(_rig.Home, "worker-ran");
        await using StringWriter err = new();
        TextWriter old = Console.Error;
        Console.SetError(err);
        LaunchException ex;
        try
        {
            ex = await Assert.ThrowsAsync<LaunchException>(async () => await _rig.LaunchAsync($"touch {marker}"));
        }
        finally
        {
            Console.SetError(old);
        }

        Assert.True(Program.IsLaunchFailure(ex));
        Assert.Equal(2, Program.LaunchFailedExitCode);
        Assert.False(File.Exists(marker));
        Assert.False(Directory.Exists(Path.Combine(_rig.Folder, "runs")));
        Assert.False(File.Exists(Path.Combine(_rig.Folder, "runs.jsonl")));
        Assert.DoesNotContain("warn", err.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    // ---- Z4

    private async Task<(JsonObject Summary, string Stdout, int Code)> ChangeAsync(string worker, string? config = Good, string runsFolder = ".lean-worker")
    {
        if (config is not null)
        {
            _rig.Write(config);
        }

        (int code, string stdout) = await _rig.LaunchAsync(worker, runsFolder: runsFolder);
        return (SummaryOf(stdout), stdout, code);
    }

    [Theory]
    [InlineData("config.json", "append")]
    [InlineData("config.json", "delete")]
    [InlineData("profiles.json", "create")]
    [InlineData("profiles.json", "append")]
    [InlineData("prices.json", "create")]
    [InlineData("prices.json", "append")]
    public async Task A_run_that_changes_one_of_the_launchers_own_files_ends_out_of_scope_naming_it_with_no_gateAsync(string name, string how)
    {
        string path = Path.Combine(_rig.Folder, name);
        if (how is "append" && name is not "config.json")
        {
            Directory.CreateDirectory(_rig.Folder);
            await File.WriteAllTextAsync(path, name is "profiles.json" ? """{"profiles": {}}""" : """{"models": {}}""", TestContext.Current.CancellationToken);
        }

        string shell = how switch
        {
            "delete" => $"rm -f '{path}'",
            "create" => $"printf '{{}}' > '{path}'",
            _ => $"printf ' ' >> '{path}'",
        };

        (JsonObject summary, string stdout, int code) = await ChangeAsync(shell);

        Assert.NotEqual(0, code);
        Assert.Equal("out-of-scope", summary["status"]!.GetValue<string>());
        Assert.Contains($"- config-changed: {path}", Evidence(summary), StringComparer.Ordinal);
        Assert.Contains($"config-changed: {path}", stdout, StringComparison.Ordinal);
        Assert.Contains(path, summary["config_changed"]!.AsArray().Select(n => n!.GetValue<string>()), StringComparer.Ordinal);
        Assert.Contains("- status: out-of-scope", Evidence(summary), StringComparer.Ordinal);
        Assert.Null(summary["gate"]);
    }

    [Fact]
    public async Task A_run_that_changes_the_prices_file_of_a_runs_root_that_is_not_the_workspaces_own_ends_out_of_scopeAsync()
    {
        string runs = Path.Combine(_rig.Repo, "runs");
        _ = Directory.CreateDirectory(runs);
        string prices = Path.Combine(runs, "prices.json");
        await File.WriteAllTextAsync(prices, """{"models": {}}""", TestContext.Current.CancellationToken);

        (JsonObject summary, _, int code) = await ChangeAsync($"printf ' ' >> '{prices}'", config: null, runsFolder: "runs");

        Assert.NotEqual(0, code);
        Assert.Equal("out-of-scope", summary["status"]!.GetValue<string>());
        Assert.Contains($"- config-changed: {prices}", Evidence(summary), StringComparer.Ordinal);
    }

    [Fact]
    public async Task A_run_in_a_repository_without_the_file_that_creates_it_ends_out_of_scopeAsync()
    {
        string path = _rig.ConfigFile;

        (JsonObject summary, _, int code) = await ChangeAsync($"printf '{{}}' > '{path}'", config: null);

        Assert.NotEqual(0, code);
        Assert.Equal("out-of-scope", summary["status"]!.GetValue<string>());
        Assert.Contains($"- config-changed: {path}", Evidence(summary), StringComparer.Ordinal);
    }

    [Fact]
    public async Task A_run_that_changes_nothing_of_them_ends_success_with_no_config_changed_fieldAsync()
    {
        string other = Path.Combine(_rig.Repo, "notes.txt");

        (JsonObject summary, string stdout, int code) = await ChangeAsync($"printf x > '{other}'");

        Assert.Equal(0, code);
        Assert.Equal("success", summary["status"]!.GetValue<string>());
        Assert.False(summary.ContainsKey("config_changed"));
        Assert.DoesNotContain("config-changed", stdout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_rewrite_with_the_same_bytes_is_not_a_changeAsync()
    {
        _rig.Write(Good);
        string path = _rig.ConfigFile;

        (JsonObject summary, _, int code) = await ChangeAsync($"cp '{path}' '{path}.keep' && cat '{path}.keep' > '{path}' && rm '{path}.keep'", config: null);

        Assert.Equal(0, code);
        Assert.Equal("success", summary["status"]!.GetValue<string>());
    }

    // ---- Z10 lookup at the launch, Z12 without the file

    [Fact]
    public async Task The_command_line_is_the_first_lookup_tier_over_the_files_effort_and_budgetAsync()
    {
        _rig.Write(Good);

        (_, string stdout) = await _rig.LaunchAsync(configure: o =>
        {
            o.Effort = "low";
            o.MaxBudgetUsd = 0.5m;
        });

        JsonObject summary = SummaryOf(stdout);
        Assert.Equal("low", summary["effort"]!.GetValue<string>());
        Assert.Equal(0.5m, summary["budget_usd"]!.GetValue<decimal>());
    }

    [Fact]
    public async Task A_role_without_a_stated_budget_gets_todays_default_under_its_ceilingAsync()
    {
        _rig.WriteDoc("\"roles\": {\"research\": {\"effort\": \"low\"}}");

        (_, string stdout) = await _rig.LaunchAsync(configure: o => o.Role = "research");

        Assert.Equal(2m, SummaryOf(stdout)["budget_usd"]!.GetValue<decimal>());
    }

    [Fact]
    public async Task The_options_that_refuse_in_an_adopting_repository_behave_as_today_in_one_without_the_fileAsync()
    {
        (int code, string stdout) = await _rig.LaunchAsync(configure: o =>
        {
            o.MaxBudgetUsd = 50m;
            o.AllowedTools.Add("Bash(rm:*)");
            o.Tools = ["Read", "Bash", "WebFetch"];
            o.PermissionMode = "bypassPermissions";
            o.NoGate = true;
        });

        Assert.Equal(0, code);
        Assert.Equal(50m, SummaryOf(stdout)["budget_usd"]!.GetValue<decimal>());
    }

    [Fact]
    public async Task The_same_options_refuse_exit_2_in_an_adopting_repository_before_any_workerAsync()
    {
        _rig.WriteDoc("\"verify\": {\"stacks\": [\"dotnet\"]}");
        string marker = Path.Combine(_rig.Home, "worker-ran");
        Action<Options>[] options =
        [
            o => o.MaxBudgetUsd = 50m,
            o => o.AllowedTools.Add("Bash(rm:*)"),
            o => o.Tools = ["Read", "Bash", "WebFetch"],
            o => o.PermissionMode = "bypassPermissions",
            o => o.NoGate = true,
            o => o.Profile = "p",
            o => o.Role = "nobody",
        ];

        foreach (Action<Options> option in options)
        {
            LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await _rig.LaunchAsync($"touch {marker}", option));

            Assert.True(Program.IsLaunchFailure(ex));
        }

        Assert.False(File.Exists(marker));
    }
}
