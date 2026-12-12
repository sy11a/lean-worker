using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// Spec row Z50 (epic #326, slice 3): <c>code</c>, <c>tests</c>, <c>review</c> and <c>research</c> are built in; a repository
/// may add roles; <c>--role &lt;name&gt;</c> selects one (else <c>code</c>); the role goes into the run record
/// (<c>summary.json</c>'s <c>role</c>, the <c>runs.jsonl</c> row), never into the session's metadata (D34).
/// </summary>
[Collection("launcher-process-state")]
[UnsupportedOSPlatform("windows")]
public sealed class RoleRowsZ50Tests : IDisposable
{
    private static readonly string[] _builtIn = ["code", "tests", "review", "research"];

    private readonly RepoRig _rig = RepoRig.CreateAsync().GetAwaiter().GetResult();

    public void Dispose() => _rig.Dispose();

    private static string Chain => $"\"chain\": [\"{RepoRig.Haiku}\"]";

    /// <summary>
    /// A repository that configures all four built-in roles with a chain (Z51), plus whatever <paramref name="more"/> adds.
    /// </summary>
    private void WriteRepo(string more = "")
    {
        string roles = string.Join(", ", _builtIn.Select(r => $"\"{r}\": {{{Chain}}}"));
        _rig.WriteDoc($"\"roles\": {{{roles}{(more.Length is 0 ? string.Empty : ", " + more)}}}");
    }

    private static string Extra(string name = "extra") =>
        $"\"{name}\": {{\"tools\": [\"Read\"], \"commands\": [], \"maxBudgetUsd\": 1, {Chain}}}";

    private static JsonObject Ledger(string stdout)
    {
        string runDir = RunAsyncGolden.RunDirFrom(stdout);
        string root = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetFullPath(runDir).TrimEnd(Path.DirectorySeparatorChar)))!;
        string id = Path.GetFileName(Path.GetFullPath(runDir).TrimEnd(Path.DirectorySeparatorChar));
        string[] rows = File.ReadAllLines(Path.Combine(root, "runs.jsonl"));
        string row = rows.Last(r => r.Contains(id, StringComparison.Ordinal));
        return JsonNode.Parse(row)!.AsObject();
    }

    // ---- built in, selectable

    [Theory]
    [InlineData("code")]
    [InlineData("tests")]
    [InlineData("review")]
    [InlineData("research")]
    public async Task Each_built_in_role_is_selectable_with_the_flag_and_lands_in_the_summary_and_the_ledgerAsync(string role)
    {
        WriteRepo();

        (int code, string stdout) = await _rig.LaunchAsync(configure: o => o.Role = role);

        Assert.Equal(0, code);
        Assert.Equal(role, RunAsyncGolden.Summary(RunAsyncGolden.RunDirFrom(stdout))["role"]!.GetValue<string>());
        Assert.Equal(role, Ledger(stdout)["role"]!.GetValue<string>());
    }

    [Fact]
    public void The_shipped_table_has_exactly_the_four_built_in_roles()
    {
        Assert.All(_builtIn, r => Assert.True(_rig.Roles.Has(r), r));
        Assert.Equal(_builtIn.Order(StringComparer.Ordinal), _rig.Roles.Names.Order(StringComparer.Ordinal));
    }

    // ---- default code

    [Fact]
    public async Task Without_the_flag_the_role_is_codeAsync()
    {
        WriteRepo();

        (int code, string stdout) = await _rig.LaunchAsync();

        Assert.Equal(0, code);
        Assert.Equal("code", RunAsyncGolden.Summary(RunAsyncGolden.RunDirFrom(stdout))["role"]!.GetValue<string>());
        Assert.Equal("code", Ledger(stdout)["role"]!.GetValue<string>());
    }

    [Fact]
    public void The_flag_is_parsed_into_the_options_and_is_null_when_absent()
    {
        Assert.Null(Options.Parse(["--task", "x"]).Role);
        Assert.Equal("tests", Options.Parse(["--task", "x", "--role", "tests"]).Role);
    }

    // ---- unknown refuses

    [Fact]
    public async Task An_unknown_role_refuses_naming_the_roles_and_runs_nothingAsync()
    {
        WriteRepo();
        string marker = Path.Combine(_rig.Home, "ran");

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await _rig.LaunchAsync($"touch {marker}", o => o.Role = "nonesuch"));

        Assert.Contains("--role nonesuch", ex.Message, StringComparison.Ordinal);
        Assert.Contains("unknown role", ex.Message, StringComparison.Ordinal);
        foreach (string r in _builtIn)
        {
            Assert.Contains(r, ex.Message, StringComparison.Ordinal);
        }

        Assert.False(File.Exists(marker));
    }

    // ---- a repository adds a role

    [Fact]
    public async Task A_repository_added_role_is_accepted_whole_and_selectable_and_lands_in_the_recordAsync()
    {
        WriteRepo(Extra());

        RepoConfig config = await _rig.ReadAsync() ?? throw new InvalidOperationException("no config");
        Assert.Equal("extra", config.Role("extra").Name);
        Assert.Contains("extra", config.RoleNamesAll(), StringComparer.Ordinal);

        (int code, string stdout) = await _rig.LaunchAsync(configure: o => o.Role = "extra");

        Assert.Equal(0, code);
        Assert.Equal("extra", RunAsyncGolden.Summary(RunAsyncGolden.RunDirFrom(stdout))["role"]!.GetValue<string>());
        Assert.Equal("extra", Ledger(stdout)["role"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("\"extra\": {\"commands\": [], \"maxBudgetUsd\": 1}", "tools")]
    [InlineData("\"extra\": {\"tools\": [\"Read\"], \"maxBudgetUsd\": 1}", "commands")]
    [InlineData("\"extra\": {\"tools\": [\"Read\"], \"commands\": []}", "maxBudgetUsd")]
    public async Task A_repository_added_role_without_the_shape_of_a_built_in_refusesAsync(string added, string expected)
    {
        string roles = string.Join(", ", _builtIn.Select(r => $"\"{r}\": {{{Chain}}}"));
        _rig.WriteDoc($"\"roles\": {{{roles}, {added}}}");

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await _rig.ReadAsync());

        Assert.Contains("unknown role", ex.Message, StringComparison.Ordinal);
        Assert.Contains(expected, ex.Message, StringComparison.Ordinal);
    }

    // ---- no shadowing of a built-in

    [Theory]
    [InlineData("code", "\"tools\": [\"Read\", \"Edit\", \"Write\", \"Glob\", \"Grep\", \"Bash\", \"WebFetch\"]")]
    [InlineData("review", "\"tools\": [\"Read\", \"Edit\"]")]
    [InlineData("research", "\"maxBudgetUsd\": 50")]
    [InlineData("tests", "\"permissionMode\": \"bypassPermissions\"")]
    public async Task A_repository_cannot_widen_or_replace_a_built_in_roleAsync(string role, string setting)
    {
        _rig.WriteDoc($"\"roles\": {{\"{role}\": {{{setting}, {Chain}}}}}");

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await _rig.ReadAsync());

        Assert.Contains($"roles.{role}", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_repository_narrowing_a_built_in_keeps_it_the_built_in_with_its_own_ceilingAsync()
    {
        _rig.WriteDoc($"\"roles\": {{\"code\": {{\"tools\": [\"Read\"], \"maxBudgetUsd\": 1, {Chain}}}}}");

        RepoConfig config = await _rig.ReadAsync() ?? throw new InvalidOperationException("no config");
        EffectiveRole code = config.Role("code");

        Assert.Equal(["Read"], code.Tools);
        Assert.Equal(_rig.Roles.Get("code").MaxBudgetUsd, code.Ceiling);
        _ = Assert.Single(config.RoleNamesAll(), n => string.Equals(n, "code", StringComparison.Ordinal));
    }

    // ---- D34: the role is the run's, not the session's

    [Fact]
    public void The_session_metadata_carries_no_launch_role_key_and_its_role_stays_worker()
    {
        JsonObject meta = SessionMeta.ForWorker("owner", "run1", 1, "/tmp/run1").ToJson();

        Assert.Equal(["track", "role", "run", "owner", "generation", "runDir"], meta.Select(kv => kv.Key), StringComparer.Ordinal);
        Assert.Equal(SessionMeta.Worker, meta["role"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("launchRole")]
    [InlineData("lwRole")]
    [InlineData("runRole")]
    public void Session_metadata_with_a_further_role_key_is_refused(string key)
    {
        JsonObject meta = SessionMeta.ForWorker("owner", "run1", 1, "/tmp/run1").ToJson();
        meta[key] = "review";

        _ = Assert.Throws<LaunchException>(() => SessionMeta.Read(meta, "ses_x"));
    }
}
